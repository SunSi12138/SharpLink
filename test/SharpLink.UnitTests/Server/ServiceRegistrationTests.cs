using System.Collections.Generic;
using System.IO.Pipelines;
using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using SharpLink.RollbackPlugin;
using SharpLink.Server;
using SharpLink.Sdk;
using SharpLink.UnitTests.Runtime;

namespace SharpLink.UnitTests.Server;

public partial class ServiceRegistrationTests
{
    [Test]
    public async Task ScopedRegistrationsShouldNotAllocateSingletonGates()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var stub = new StubMarker();
        var call = ServiceRegistration.CreatePerCall(
            typeof(object), stub, scopeFactory, static _ => new object(), disposeService: false);
        var connection = ServiceRegistration.CreateConnection(
            typeof(object), stub, scopeFactory, static _ => new object(), disposeService: false);
        var instance = new object();
        var singleton = ServiceRegistration.CreateSingleton(
            typeof(object), stub, instance, ownsService: false);
        var singletonFactory = ServiceRegistration.CreateSingletonFactory(
            typeof(object), stub, provider, static _ => new object(), ownsService: false);
        var gateField = typeof(ServiceRegistration).GetField(
            "_singletonGate", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new Exception("missing singleton gate");

        Ensure(gateField.GetValue(call) is null, "call-lifetime registration must not allocate a Lock");
        Ensure(gateField.GetValue(connection) is null,
            "connection-lifetime registration must not allocate a Lock");
        Ensure(gateField.GetValue(singleton) is Lock && gateField.GetValue(singletonFactory) is Lock,
            "singleton registration must retain the gate for disposal and lazy activation");

        Ensure(!call.TryGetStaticSingleton(out _),
            "call-lifetime registration must not take the singleton dispatch path");
        Ensure(!connection.TryGetStaticSingleton(out _),
            "connection-lifetime registration must not take the singleton dispatch path");
        Ensure(!call.TryAcquireDynamicSingleton(isStream: false, out _, out _),
            "non-module call registration must not take the dynamic singleton path");
        Ensure(singleton.TryGetStaticSingleton(out var resolved) && ReferenceEquals(instance, resolved),
            "instance-backed singleton must be resolved before falling back to AcquireAsync");
        Ensure(singletonFactory.TryGetStaticSingleton(out _),
            "factory-backed singleton must be resolved before falling back to AcquireAsync");

        var lease = await call.AcquireAsync(null!, isStream: false);
        Ensure(lease.Service is not null,
            "root-provider-free call registration must use per-call acquisition");
        await lease.DisposeAsync();
        await call.DisposeAsync();
        await connection.DisposeAsync();
        await singleton.DisposeAsync();
        await singletonFactory.DisposeAsync();
    }

    [Test]
    public async Task DynamicInstanceSingletonShouldBeAcquiredBeforeFallbackPath()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build(includeGeneratedAssemblyCatalog: false);
        var manifest = new EmptyManifest(typeof(ServiceRegistrationTests).Assembly);
        using var codecRegistration = context.PrepareGeneratedManifest(manifest);
        var module = new SharpLinkDynamicModule(
            typeof(ServiceRegistrationTests).Assembly, manifest, codecRegistration);
        var instance = new object();
        var registration = ServiceRegistration.CreateSingleton(
            typeof(object), new StubMarker(), instance, ownsService: false, module);

        Ensure(registration.HasModule, "dynamic registration must cache module presence");
        Ensure(registration.ModuleCancellation == module.ForcedCancellation,
            "dynamic registration must expose the module cancellation token");
        Ensure(registration.AcceptsCalls, "running dynamic module must accept calls");
        Ensure(!registration.TryGetStaticSingleton(out _),
            "dynamic singleton cannot take the static singleton path");
        Ensure(registration.TryAcquireDynamicSingleton(
                isStream: false, out var resolved, out var lease),
            "dynamic singleton must be acquired before the fallback path");
        try
        {
            Ensure(ReferenceEquals(instance, resolved), "dynamic singleton instance identity");
            Ensure(module.RemainingCalls == 1, "dynamic invocation must hold a module lease");
        }
        finally
        {
            lease.Dispose();
        }
        Ensure(module.RemainingCalls == 0, "dynamic module lease must be released");
        module.TryBeginDraining();
        Ensure(!registration.AcceptsCalls, "draining dynamic module must reject calls");
        await registration.DisposeAsync();
    }

    [Test]
    [Arguments(SharpLinkServiceLifetime.Singleton)]
    [Arguments(SharpLinkServiceLifetime.Connection)]
    [Arguments(SharpLinkServiceLifetime.Call)]
    public async Task RetiredSelectedRegistrationShouldRejectBeforeDisposedAccess(SharpLinkServiceLifetime lifetime)
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build(includeGeneratedAssemblyCatalog: false);
        var manifest = new EmptyManifest(typeof(ServiceRegistrationTests).Assembly);
        using var codecRegistration = context.PrepareGeneratedManifest(manifest);
        var module = new SharpLinkDynamicModule(
            typeof(ServiceRegistrationTests).Assembly, manifest, codecRegistration);
        using var provider = new ServiceCollection().BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var stub = new StubMarker();
        var registration = lifetime switch
        {
            SharpLinkServiceLifetime.Singleton => ServiceRegistration.CreateSingleton(
                typeof(object), stub, new object(), ownsService: false, module),
            SharpLinkServiceLifetime.Connection => ServiceRegistration.CreateConnection(
                typeof(object), stub, scopeFactory, static _ => new object(), disposeService: false, module),
            _ => ServiceRegistration.CreatePerCall(
                typeof(object), stub, scopeFactory, static _ => new object(), disposeService: false, module)
        };
        Ensure(registration.AcceptsCalls, "capture a running registration before the retirement race");
        module.TryBeginDraining();
        await registration.DisposeAsync();
        module.MarkReleased();
        try
        {
            if (lifetime == SharpLinkServiceLifetime.Singleton)
                _ = registration.TryAcquireDynamicSingleton(isStream: false, out _, out _);
            else
                _ = await registration.AcquireAsync(null!, isStream: false);
            throw new Exception("assert failed: retired registration must reject acquisition");
        }
        catch (SharpLinkException exception)
        {
            Ensure(exception.Code == SharpLinkErrorCode.Unavailable,
                "normal retirement must not surface disposed-object Internal");
        }
        Ensure(module.RemainingCalls == 0, "retirement rejection must not leak a module lease");
    }

    [Test]
    public async Task DynamicServiceDispatchShouldLookupMethodDescriptorOnlyOnce()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build(includeGeneratedAssemblyCatalog: false);
        var manifest = new EmptyManifest(typeof(ServiceRegistrationTests).Assembly);
        using var codecRegistration = context.PrepareGeneratedManifest(manifest);
        var module = new SharpLinkDynamicModule(
            typeof(ServiceRegistrationTests).Assembly, manifest, codecRegistration);

        await using var server = CreateServer();
        var input = new Pipe();
        var output = new Pipe();
        await using var session = new RpcSession(
            RpcSessionTestFixture.Transport(
                Guid.NewGuid().ToString("N"), input.Reader, output.Writer),
            RpcSessionTestFixture.ServerOptions());
        RpcSessionTestFixture.CompleteHandshake(session);
        var connection = new ServerConnectionState(
            session,
            new RpcSessionGeneratedServerBridge(session),
            new StripedLongMap<ServerCallCancellationState>(
                RpcSessionTestFixture.RuntimeContext.Concurrency),
            CancellationToken.None,
            RpcSessionTestFixture.RuntimeContext.TimeProvider);
        Ensure(connection.MarkReady(null), "test connection ready");
        try
        {
            var successfulStub = new StubMarker(RpcMethodKind.Unary);
            var singleton = ServiceRegistration.CreateSingleton(
                typeof(object), successfulStub, new object(), ownsService: false, module);
            PreparedServerDispatchFixture.PrepareRegistration(singleton, successfulStub.DeclareMethod(17));
            Ensure(successfulStub.DescriptorLookups == 1, "prepare must probe the generated descriptor exactly once");
            await InvokeRegisteredServiceAsync(server, singleton, connection, requestId: 101);
            Ensure(successfulStub.DescriptorLookups == 1,
                "successful dynamic singleton invocation must use the already prepared descriptor");
            Ensure(module.RemainingCalls == 0, "successful invocation releases its module lease");
            await singleton.DisposeAsync();

            var failingStub = new StubMarker(RpcMethodKind.Unary);
            var call = ServiceRegistration.CreatePerCall(
                typeof(object), failingStub, new ThrowingScopeFactory("scope cleanup failed"),
                static _ => throw new InvalidOperationException("activation failed"),
                disposeService: true, module);
            PreparedServerDispatchFixture.PrepareRegistration(call, failingStub.DeclareMethod(17));
            Ensure(failingStub.DescriptorLookups == 1, "prepare must probe the failing registration descriptor exactly once");
            var failure = await CaptureAsync(() =>
                InvokeRegisteredServiceAsync(server, call, connection, requestId: 102));
            Ensure(ContainsMessage(failure, "activation failed"),
                "failed dynamic call must preserve its activation error");
            Ensure(ContainsMessage(failure, "scope cleanup failed"),
                "failed dynamic call must preserve its cleanup error");
            Ensure(failingStub.DescriptorLookups == 1,
                "failed asynchronous acquisition must reuse its descriptor for telemetry");
            Ensure(module.RemainingCalls == 0, "failed acquisition releases its module lease");
            await call.DisposeAsync();
        }
        finally
        {
            await connection.CloseAsync();
        }
    }

    private static async ValueTask InvokeRegisteredServiceAsync(
        SharpLinkServer server,
        ServiceRegistration registration,
        ServerConnectionState connection,
        long requestId)
    {
        var method = typeof(SharpLinkServer).GetMethod(
            "InvokeServiceAsync", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(nameof(SharpLinkServer), "InvokeServiceAsync");
        if (!registration.TryGetNStudyMethod(17, out var facts))
            throw new InvalidOperationException("the registration must have the prepared method facts");
        var table = connection.NStudyBindings;
        Ensure(table.TryInstall(registration, out var id), "fixture installs the exact service binding");
        try
        {
            Ensure(table.TryBorrow(id, out var selected, out var binding) && ReferenceEquals(selected, registration),
                "fixture holds the original binding through physical dispatch");
            using (binding)
            {
                using var callState = ServerCallCancellationState.Rent(requestId, default,
                    TimeProvider.System, CancellationToken.None, CancellationToken.None, registration.ModuleCancellation,
                    supportsCooperativeCancellation: false);
                await (ValueTask)(method.Invoke(server,
                [
                    connection,
                    connection.Session,
                    facts,
                    binding,
                    callState,
                    requestId,
                    ReadOnlySequence<byte>.Empty,
                    null,
                    CancellationToken.None,
                    new SharpLinkCallContextSnapshot(connection.Session.Id, authentication: null),
                    default(RpcDeadline), null
                ]) ?? throw new InvalidOperationException("server invocation did not return a ValueTask"));
            }
        }
        finally
        {
            table.Release(id);
        }
    }

    [Test]
    public async Task ActivationRollbackShouldPreserveActivationAndScopeFailures()
    {
        var registration = ServiceRegistration.CreatePerCall(
            typeof(object),
            new StubMarker(),
            new ThrowingScopeFactory("scope cleanup failed"),
            static _ => throw new InvalidOperationException("activation failed"),
            disposeService: true);

        var failure = await CaptureAsync(() => registration.AcquireAsync(null!, isStream: false));

        Ensure(ContainsMessage(failure, "activation failed"),
            "activation rollback must retain the primary activation failure");
        Ensure(ContainsMessage(failure, "scope cleanup failed"),
            "activation rollback must retain the scope cleanup failure");
    }

    [Test]
    public async Task FailedDynamicCallActivationHoldsLeaseThroughAsyncScopeCleanup()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build(includeGeneratedAssemblyCatalog: false);
        var manifest = new EmptyManifest(typeof(ServiceRegistrationTests).Assembly);
        using var codecs = context.PrepareGeneratedManifest(manifest);
        var module = new SharpLinkDynamicModule(typeof(ServiceRegistrationTests).Assembly, manifest, codecs);
        var scopeFactory = new GatedFailingScopeFactory();
        await using var registration = ServiceRegistration.CreatePerCall(
            typeof(object), new StubMarker(), scopeFactory,
            static _ => throw new InvalidOperationException("activation failed"), disposeService: true, module);
        var bindings = new NStudyServerBindings();
        Ensure(bindings.TryInstall(registration, out var id), "the module is published on this binding");
        Ensure(bindings.TryBorrow(id, out _, out var binding), "the request borrows its exact binding");
        using var bindingUse = binding;
        Ensure(binding.TryEnterExecution(isStream: false, out var selected, out var lease) &&
               ReferenceEquals(selected, registration), "execution obtains the original module lease");
        var failing = CaptureAsync(() => registration.AcquireAdmittedServiceAsync(null!, null, 102, lease));
        Exception? result = null;
        try
        {
            await scopeFactory.Disposing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(module.TryBeginDraining() && bindings.Seal(registration.NStudyTarget),
                "the normal module cut prevents later execution");
            Ensure(module.RemainingCalls == 1 && !module.WaitForDrainAsync().IsCompleted && !failing.IsCompleted,
                "the failed activation's async scope cleanup still owns the old module");
        }
        finally
        {
            scopeFactory.Release.TrySetResult();
            result = await failing.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Ensure(result is AggregateException && ContainsMessage(result, "activation failed") &&
               ContainsMessage(result, "scope cleanup failed"), "both original failures propagate");
        Ensure(module.RemainingCalls == 0 && module.WaitForDrainAsync().IsCompletedSuccessfully,
            "physical scope exit allows module retirement to finish");
    }

    [Test]
    public async Task ScopeCreationFailureShouldReleaseDynamicPerCallLease()
    {
        using var context = new SharpLinkRuntimeContextBuilder().Build(includeGeneratedAssemblyCatalog: false);
        var manifest = new EmptyManifest(typeof(ServiceRegistrationTests).Assembly);
        using var codecRegistration = context.PrepareGeneratedManifest(manifest);
        var module = new SharpLinkDynamicModule(
            typeof(ServiceRegistrationTests).Assembly,
            manifest,
            codecRegistration);
        var registration = ServiceRegistration.CreatePerCall(
            typeof(object),
            new StubMarker(),
            new ScopeCreationThrowingFactory(),
            static _ => new object(),
            disposeService: true,
            module);

        var failure = await CaptureAsync(() => registration.AcquireAsync(null!, isStream: false));

        Ensure(ContainsMessage(failure, "scope creation failed"), "scope creation failure preserved");
        Ensure(module.RemainingCalls == 0, "failed scope creation must release its module call lease");
    }

    [Test]
    public async Task ConnectionActivationRollbackShouldPreserveActivationAndScopeFailures()
    {
        var registration = ServiceRegistration.CreateConnection(
            typeof(object),
            new StubMarker(),
            new ThrowingScopeFactory("connection activation scope cleanup failed"),
            static _ => throw new InvalidOperationException("connection activation failed"),
            disposeService: true);

        var failure = await CaptureAsync(registration.CreateConnectionServiceAsync);

        Ensure(ContainsMessage(failure, "connection activation failed"),
            "connection activation rollback must retain the primary activation failure");
        Ensure(ContainsMessage(failure, "connection activation scope cleanup failed"),
            "connection activation rollback must retain the scope cleanup failure");
    }

    [Test]
    public async Task ServiceLeaseShouldPreserveServiceAndScopeDisposalFailures()
    {
        var lease = new ServiceLease(
            new ThrowingAsyncDisposable("service disposal failed"),
            new ThrowingScope("scope disposal failed"),
            disposeService: true);

        var failure = await CaptureAsync(lease.DisposeAsync);

        Ensure(ContainsMessage(failure, "service disposal failed"),
            "lease cleanup must retain the service disposal failure");
        Ensure(ContainsMessage(failure, "scope disposal failed"),
            "lease cleanup must retain the scope disposal failure");

        var serviceGate = new GatedFailingScopeFactory("gated service disposal failed");
        var scopeGate = new GatedFailingScopeFactory("gated provider disposal failed");
        var asyncLease = new ServiceLease(serviceGate.CreateScope(), scopeGate.CreateScope(), disposeService: true);
        var pending = CaptureAsync(asyncLease.DisposeAsync);
        try
        {
            await serviceGate.Disposing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(!pending.IsCompleted && !scopeGate.Disposing.Task.IsCompleted,
                "the provider scope must not dispose before the service exits");
            serviceGate.Release.SetResult();
            await scopeGate.Disposing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Ensure(!pending.IsCompleted,
                "the lease must still own the provider scope while its disposal is pending");
        }
        finally
        {
            serviceGate.Release.TrySetResult();
            scopeGate.Release.TrySetResult();
            failure = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Ensure(failure is AggregateException
        {
            InnerExceptions: [
            { Message: "gated service disposal failed" }, { Message: "gated provider disposal failed" }]
        },
            "the asynchronous cleanup must preserve both failures in service-before-provider order");
    }

    [Test]
    public async Task ConnectionServiceShouldPreserveServiceAndScopeDisposalFailures()
    {
        var instance = new ConnectionServiceInstance(
            new ThrowingAsyncDisposable("connection service disposal failed"),
            new ThrowingScope("connection scope disposal failed"),
            disposeService: true);

        var failure = await CaptureAsync(instance.DisposeAsync);

        Ensure(ContainsMessage(failure, "connection service disposal failed"),
            "connection cleanup must retain the service disposal failure");
        Ensure(ContainsMessage(failure, "connection scope disposal failed"),
            "connection cleanup must retain the scope cleanup failure");
    }

    [Test]
    public async Task ServerServiceCleanupShouldPreserveEveryRegistrationAndProviderFailure()
    {
        var first = ServiceRegistration.CreateSingleton(
            typeof(object), new StubMarker(),
            new ThrowingAsyncDisposable("first singleton cleanup failed"), ownsService: true);
        var second = ServiceRegistration.CreateSingleton(
            typeof(string), new StubMarker(),
            new ThrowingAsyncDisposable("second singleton cleanup failed"), ownsService: true);
        var cleanup = new ServerServiceCleanup(
            [first, second],
            new ThrowingAsyncDisposable("provider cleanup failed"));

        var failure = await CaptureAsync(cleanup.DisposeAsync);

        Ensure(ContainsMessage(failure, "first singleton cleanup failed"),
            "server cleanup must retain the first registration failure");
        Ensure(ContainsMessage(failure, "second singleton cleanup failed"),
            "server cleanup must retain the second registration failure");
        Ensure(ContainsMessage(failure, "provider cleanup failed"),
            "server cleanup must retain the owned provider failure");
    }

    [Test]
    public async Task DynamicModuleReleaseShouldPreserveEveryServiceFailure()
    {
        var server = CreateServer();
        var module = AddDynamicModule(server, "module-release",
            CreateThrowingRegistration(typeof(object), "first module cleanup failed"),
            CreateThrowingRegistration(typeof(string), "second module cleanup failed"));

        try
        {
            module.TryBeginDraining();
            var failure = await CaptureAsync(() => InvokePrivateAsync(
                server,
                "ReleaseModuleAsync",
                module.Assembly,
                module));

            Ensure(ContainsMessage(failure, "first module cleanup failed"),
                "module release must retain its first service failure");
            Ensure(ContainsMessage(failure, "second module cleanup failed"),
                "module release must retain its second service failure");
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Test]
    public async Task DynamicModuleShutdownShouldPreserveEveryModuleFailure()
    {
        var server = CreateServer();
        AddDynamicModule(server, "first-module",
            CreateThrowingRegistration(typeof(object), "first dynamic module failed"));
        AddDynamicModule(server, "second-module",
            CreateThrowingRegistration(typeof(string), "second dynamic module failed"));

        try
        {
            var failure = await CaptureAsync(() => InvokePrivateAsync(
                server,
                "ReleaseDrainedDynamicModulesAsync"));

            Ensure(ContainsMessage(failure, "first dynamic module failed"),
                "dynamic shutdown must retain its first module failure");
            Ensure(ContainsMessage(failure, "second dynamic module failed"),
                "dynamic shutdown must retain its second module failure");
        }
        finally
        {
            await server.DisposeAsync();
        }
    }

    [Test]
    // The scenario owns both a generated-catalog identity and RollbackState process state.
    [NotInParallel(new[] { "generated-catalog", "rollback-plugin" })]
    public async Task RegisteredServiceCleanupShouldPreserveDynamicAndFrameworkOwnedStaticFailures()
    {
        await RollbackState.TestIsolation.WaitAsync();
        var manifest = new StaticCleanupManifest();
        SharpLinkGeneratedAssemblyCatalog.Register(manifest);
        SharpLinkServer? server = null;
        var stopAttempted = false;
        try
        {
            var staticService = new ThrowingStaticCleanupService("static ownership cleanup failed");
            var builder = SharpLinkServerBuilder.Create()
                .UseTransport(new NoopListener())
                .DisableAutomaticServiceRegistration()
                .UseServiceProvider(new EmptyServiceProvider())
                .ReplaceService<IStaticCleanupContract>(staticService);
            MarkReplacementFrameworkOwned(builder, typeof(IStaticCleanupContract));
            server = (SharpLinkServer)builder.Build();
            AddDynamicModule(server, "dynamic-ownership",
                CreateThrowingRegistration(typeof(string), "dynamic ownership cleanup failed"));

            stopAttempted = true;
            var failure = await CaptureAsync(server.DisposeAsync);

            Ensure(ContainsMessage(failure, "dynamic ownership cleanup failed"),
                "server cleanup must retain its dynamic-module failure");
            Ensure(ContainsMessage(failure, "static ownership cleanup failed"),
                "server cleanup must retain its framework-owned static-service failure");
            Ensure(staticService.DisposeCount == 1,
                "server cleanup must dispose the framework-owned static replacement exactly once");
        }
        finally
        {
            if (!stopAttempted && server is not null)
            {
                try
                {
                    await server.DisposeAsync();
                }
                catch
                {
                }
            }
            RollbackTestIsolation.RemoveManifestFromCatalog(manifest);
            RollbackState.TestIsolation.Release();
            GC.KeepAlive(manifest);
        }
    }

    private static async Task<Exception> CaptureAsync(Func<ValueTask> action)
    {
        try
        {
            await action();
            throw new Exception("expected operation to fail");
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static async Task<Exception> CaptureAsync(Func<Task> action)
    {
        try
        {
            await action();
            throw new Exception("expected operation to fail");
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static async Task InvokePrivateAsync(object target, string methodName, params object[] arguments)
    {
        var method = target.GetType().GetMethod(
            methodName,
            BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new MissingMethodException(target.GetType().FullName, methodName);
        await ((Task?)method.Invoke(target, arguments) ??
            throw new InvalidOperationException($"{methodName} did not return a Task."));
    }

    private static SharpLinkServer CreateServer()
        => (SharpLinkServer)SharpLinkServerBuilder.Create()
            .UseTransport(new NoopListener())
            .DisableAutomaticServiceRegistration()
            .UseServiceProvider(new EmptyServiceProvider())
            .Build();

    private static void MarkReplacementFrameworkOwned(SharpLinkServerBuilder builder, Type contractType)
    {
        var definitionsField = typeof(SharpLinkServerBuilder).GetField(
            "_replacementServices",
            BindingFlags.Instance | BindingFlags.NonPublic) ??
            throw new Exception("cannot find Server Builder replacement services");
        var definitions = (System.Collections.IDictionary)(definitionsField.GetValue(builder) ??
            throw new Exception("cannot read Server Builder replacement services"));
        var replacement = definitions[contractType] ??
            throw new Exception($"cannot find replacement for '{contractType.FullName}'");
        var replacementType = replacement.GetType();
        var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var instance = replacementType.GetProperty("Instance", flags)?.GetValue(replacement);
        var factory = replacementType.GetProperty("Factory", flags)?.GetValue(replacement);
        var lifetime = replacementType.GetProperty("Lifetime", flags)?.GetValue(replacement);
        ConstructorInfo? constructor = null;
        foreach (var candidate in replacementType.GetConstructors(flags))
        {
            if (candidate.GetParameters().Length == 4)
            {
                constructor = candidate;
                break;
            }
        }
        if (constructor is null || lifetime is null)
            throw new Exception("cannot construct framework-owned Server Builder replacement");

        definitions[contractType] = constructor.Invoke([instance, factory, lifetime, false]);
    }

    private static SharpLinkDynamicModule AddDynamicModule(
        SharpLinkServer server,
        string name,
        params ServiceRegistration[] registrations)
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName($"SharpLink.UnitTests.{name}.{Guid.NewGuid():N}"),
            AssemblyBuilderAccess.Run);
        var locatorConstructor = typeof(SharpLinkGeneratedAssemblyManifestAttribute).GetConstructor(
            [typeof(Type), typeof(int), typeof(int), typeof(string), typeof(string)]) ??
            throw new Exception("cannot find current SharpLink manifest locator constructor");
        assembly.SetCustomAttribute(new CustomAttributeBuilder(
            locatorConstructor,
            [
                typeof(EmptyManifest),
                SharpLinkGeneratedManifestVersions.Api,
                SharpLinkGeneratedManifestVersions.Protocol,
                "test",
                SharpLinkGeneratedManifestVersions.AbiIdentity
            ]));
        var manifest = new EmptyManifest(assembly);
        var runtime = (SharpLinkRuntimeContext)GetPrivateField(server, "_runtimeContext");
        var codecRegistration = runtime.PrepareGeneratedManifest(manifest);
        runtime.AdoptGeneratedManifest(codecRegistration);
        var module = new SharpLinkDynamicModule(assembly, manifest, codecRegistration);

        var registry = (ServerServiceModuleRegistry)GetPrivateField(server, "_serviceModuleRegistry");
        lock (registry.Gate)
        {
            registry.DynamicModules.Add(assembly, module);
            registry.DetachedModuleServices.Add(module, registrations);
        }
        return module;
    }

    private static object GetPrivateField(object target, string fieldName)
        => target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(target) ??
           throw new MissingFieldException(target.GetType().FullName, fieldName);

    private static ServiceRegistration CreateThrowingRegistration(Type contractType, string message)
        => ServiceRegistration.CreateSingleton(
            contractType,
            new StubMarker(),
            new ThrowingAsyncDisposable(message),
            ownsService: true);

    private static async Task<Exception> CaptureAsync<T>(Func<ValueTask<T>> action)
    {
        try
        {
            await action();
            throw new Exception("expected operation to fail");
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static bool ContainsMessage(Exception exception, string message)
    {
        if (exception.Message == message)
            return true;
        if (exception is AggregateException aggregate)
        {
            foreach (var inner in aggregate.InnerExceptions)
            {
                if (ContainsMessage(inner, message))
                    return true;
            }
            return false;
        }
        return exception.InnerException is { } nested && ContainsMessage(nested, message);
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private sealed class ThrowingScopeFactory(string message) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new ThrowingScope(message);
    }

    private sealed class GatedFailingScopeFactory(string message = "scope cleanup failed") : IServiceScopeFactory
    {
        internal TaskCompletionSource Disposing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IServiceScope CreateScope() => new Scope(this, message);

        private sealed class Scope(GatedFailingScopeFactory owner, string message) : IServiceScope, IAsyncDisposable
        {
            public IServiceProvider ServiceProvider { get; } = new EmptyServiceProvider();

            public void Dispose() => throw new InvalidOperationException("use asynchronous scope disposal");

            public async ValueTask DisposeAsync()
            {
                owner.Disposing.TrySetResult();
                await owner.Release.Task.ConfigureAwait(false);
                throw new InvalidOperationException(message);
            }
        }
    }

    private sealed class ScopeCreationThrowingFactory : IServiceScopeFactory
    {
        public IServiceScope CreateScope()
            => throw new InvalidOperationException("scope creation failed");
    }

    private sealed class ThrowingScope(string message) : IServiceScope, IAsyncDisposable
    {
        public IServiceProvider ServiceProvider { get; } = new EmptyServiceProvider();

        public void Dispose() => throw new InvalidOperationException(message);

        public ValueTask DisposeAsync()
            => ValueTask.FromException(new InvalidOperationException(message));
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class ThrowingAsyncDisposable(string message) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
            => ValueTask.FromException(new InvalidOperationException(message));
    }

    private interface IStaticCleanupContract : IService;

    private sealed class ThrowingStaticCleanupService(string message) : IStaticCleanupContract, IAsyncDisposable
    {
        public int DisposeCount { get; private set; }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.FromException(new InvalidOperationException(message));
        }
    }

    private sealed class NoopListener : IServerTransportListener
    {
        public EndPoint? LocalEndPoint => null;

        public ValueTask<ITransportConnection> AcceptAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromException<ITransportConnection>(new NotSupportedException());

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class EmptyManifest(Assembly ownerAssembly) : ISharpLinkGeneratedAssemblyManifest
    {
        public int ApiVersion => SharpLinkGeneratedManifestVersions.Api;
        public int ProtocolVersion => SharpLinkGeneratedManifestVersions.Protocol;
        public string GeneratorVersion => "test";
        public Assembly OwnerAssembly { get; } = ownerAssembly;
        public RpcHash128 RpcAssemblyHash => new(0x736572766963652dUL, 0x656d7074792d7631UL);
        public string CompileTimeDescriptor => "test";
        public IReadOnlyList<SharpLinkGeneratedContractDescriptor> Contracts => [];
        public IReadOnlyList<SharpLinkGeneratedServiceDescriptor> Services => [];
        public IReadOnlyList<IRpcGeneratedCodecFactory> Codecs => [];
        public IReadOnlyList<string> Dependencies => [];
    }

    private sealed class StaticCleanupManifest : ISharpLinkGeneratedAssemblyManifest
    {
        public int ApiVersion => SharpLinkGeneratedManifestVersions.Api;
        public int ProtocolVersion => SharpLinkGeneratedManifestVersions.Protocol;
        public string GeneratorVersion => "test";
        public Assembly OwnerAssembly => typeof(StaticCleanupManifest).Assembly;
        public RpcHash128 RpcAssemblyHash => new(0x736572766963652dUL, 0x636c65616e75702dUL);
        public string CompileTimeDescriptor => "service-cleanup";
        public IReadOnlyList<SharpLinkGeneratedContractDescriptor> Contracts { get; } =
        [
            new SharpLinkGeneratedContractDescriptor(
                typeof(IStaticCleanupContract),
                typeof(IStaticCleanupContract).FullName!,
                91_004,
                new string('c', 64),
                [],
                static (_, _) => throw new NotSupportedException(),
                static _ => new StubMarker())
        ];
        public IReadOnlyList<SharpLinkGeneratedServiceDescriptor> Services => [];
        public IReadOnlyList<IRpcGeneratedCodecFactory> Codecs => [];
        public IReadOnlyList<string> Dependencies => [];
    }

    private sealed class StubMarker(RpcMethodKind? descriptorKind = null) : IRpcStub
    {
        private int _descriptorLookups;
        internal int DescriptorLookups => Volatile.Read(ref _descriptorLookups);

        public bool TryPrepareMethod(long methodId, out RpcGeneratedPreparedMethod method)
        {
            Interlocked.Increment(ref _descriptorLookups);
            if (!descriptorKind.HasValue)
            {
                method = default;
                return false;
            }

            method = new(DeclareMethod(methodId), Execute);
            return true;
        }

        internal RpcMethodDescriptor DeclareMethod(long methodId)
            => new(InterfaceHash, methodId, descriptorKind ?? throw new InvalidOperationException("no method declaration"),
                HasResponsePayload: false, HasClientStreams: false, HasMethodTimeout: false, MethodTimeout: null);

        public long InterfaceHash => 1;

        private static ValueTask Execute(object service, IRpcGeneratedServerBridge bridge, in RpcMethodDescriptor method,
            long requestId, ReadOnlySequence<byte> args, IBufferWriter<byte>? output, CancellationToken cancellationToken, in RpcGeneratedEntryDeadline entryDeadline)
            => ValueTask.CompletedTask;
    }
}
