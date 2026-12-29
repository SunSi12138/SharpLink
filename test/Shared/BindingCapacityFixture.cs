using System.Reflection;
using SharpLink.Sdk;
using SharpLink.Server;

namespace SharpLink.Testing;

internal static class BindingCapacityFixture
{
    // Closed types give the normal registration pipeline independent contract identities
    // without generating hundreds of source files. Both peers use the same checked manifest.
    internal interface IProbe<T, U> : IService { }
    private sealed class Probe<T, U> : IProbe<T, U> { }

    internal sealed class BindingManifest : ISharpLinkGeneratedAssemblyManifest
    {
        internal BindingManifest(int count, int firstContractWidth = 1,
            (SharpLinkGeneratedContractDescriptor Contract, SharpLinkGeneratedServiceDescriptor Service)? last = null)
        {
            Type[] types = [typeof(int), typeof(byte), typeof(short), typeof(long), typeof(ushort),
                typeof(uint), typeof(ulong), typeof(sbyte), typeof(string), typeof(bool), typeof(char),
                typeof(float), typeof(double), typeof(decimal), typeof(DateTime), typeof(Guid), typeof(TimeSpan)];
            var contracts = new SharpLinkGeneratedContractDescriptor[count];
            var services = new SharpLinkGeneratedServiceDescriptor[count];
            for (var index = 0; index < count; index++)
            {
                // Allow one real generated proxy and executor to exercise the
                // last grant without a separate assembly or per-slot sources.
                if (index == count - 1 && last is { } terminal)
                {
                    contracts[index] = terminal.Contract;
                    services[index] = terminal.Service;
                    continue;
                }
                var first = types[index / types.Length];
                var second = types[index % types.Length];
                var contract = typeof(IProbe<,>).MakeGenericType(first, second);
                var service = typeof(Probe<,>).MakeGenericType(first, second);
                var id = index + 1;
                var fingerprint = id.ToString("x64");
                var methods = new SharpLinkGeneratedMethodDescriptor[index == 0 ? firstContractWidth : 1];
                for (var j = 0; j < methods.Length; j++)
                {
                    var method = new RpcMethodDescriptor(id, j + 1, RpcMethodKind.Unary, true, false, false, null);
                    methods[j] = new($"Invoke{j}", "test", "test", fingerprint, method) { SignatureHash = (ulong)j + 1 };
                }
                contracts[index] = new(contract, contract.FullName!, id, fingerprint, methods,
                    static (_, _) => throw new NotSupportedException(), _ => new Stub(methods));
                services[index] = new(contract, service, contract.FullName!, service.FullName!, id, fingerprint,
                    SharpLinkServiceLifetime.Singleton, [], _ => Activator.CreateInstance(service)!);
            }
            Contracts = contracts;
            Services = services;
        }

        internal ServiceRegistration Register(int index)
        {
            var contract = Contracts[index];
            var registration = ServiceRegistration.CreateSingleton(contract.ContractType,
                new Stub(contract.Methods), Activator.CreateInstance(Services[index].ImplementationType)!, ownsService: false);
            registration.PrepareContractMethods(this, contract);
            return registration;
        }

        public int ApiVersion => SharpLinkGeneratedManifestVersions.Api;
        public int ProtocolVersion => SharpLinkGeneratedManifestVersions.Protocol;
        public string GeneratorVersion => "binding-capacity-test";
        public Assembly OwnerAssembly => typeof(BindingManifest).Assembly;
        public RpcHash128 RpcAssemblyHash => new(1, (ulong)Contracts.Count);
        public string CompileTimeDescriptor => "binding-capacity-test";
        public IReadOnlyList<SharpLinkGeneratedContractDescriptor> Contracts { get; }
        public IReadOnlyList<SharpLinkGeneratedServiceDescriptor> Services { get; }
        public IReadOnlyList<IRpcGeneratedCodecFactory> Codecs => [];
        public IReadOnlyList<string> Dependencies => [];
    }

    private sealed class Stub(IReadOnlyList<SharpLinkGeneratedMethodDescriptor> methods) : IRpcStub
    {
        public long InterfaceHash => methods[0].Invocation.ContractId;

        public bool TryPrepareMethod(long methodId, out RpcGeneratedPreparedMethod method)
        {
            if (methodId <= 0 || methodId > methods.Count)
            {
                method = default;
                return false;
            }
            method = new(methods[(int)methodId - 1].Invocation, Execute);
            return true;
        }

        private static ValueTask Execute(object service, IRpcGeneratedServerBridge bridge, in RpcMethodDescriptor method,
            long requestId, ReadOnlySequence<byte> args, IBufferWriter<byte>? output, CancellationToken cancellationToken,
            in RpcGeneratedEntryDeadline entryDeadline) => ValueTask.CompletedTask;
    }
}
