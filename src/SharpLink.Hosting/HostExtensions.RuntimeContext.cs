using System.Linq;
using SharpLink.Runtime;

namespace SharpLink.Hosting;

public static partial class HostExtensions
{
    /// <summary>
    /// Registers one DI-owned runtime context for AddSharpLinkServer and AddSharpLinkClient.
    /// The order of these registrations does not matter. The hosted server exposes only
    /// explicitly enabled or replaced services. Multi-cluster children remain independent.
    /// </summary>
    public static IServiceCollection AddSharpLink(
        this IServiceCollection services, Action<SharpLinkRuntimeContextBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(static descriptor => !descriptor.IsKeyedService &&
            descriptor.ServiceType == typeof(SharpLinkRuntimeContext)))
            throw new InvalidOperationException("A SharpLink runtime context is already registered.");

        var builder = new SharpLinkRuntimeContextBuilder();
        configure?.Invoke(builder);
        var client = FindBuilder<SharpLinkClientBuilder>(services);
        var server = FindBuilder<SharpLinkServerBuilder>(services);
        // Validate both before reserving either, so a rejected combination leaves both intact.
        client?.ReserveHostedRuntime(validateOnly: true);
        server?.ReserveHostedRuntime(validateOnly: true);
        client?.ReserveHostedRuntime(validateOnly: false);
        server?.ReserveHostedRuntime(validateOnly: false);
        services.AddSingleton(static provider => new PendingHostEndpoints(
            provider.GetService<SharpLinkClientBuilder>(), provider.GetService<SharpLinkServerBuilder>()));
        services.AddSingleton(provider => provider.GetRequiredService<PendingHostEndpoints>().BuildRuntime(builder));
        services.AddSingleton(static provider =>
            new HostedRuntime(provider.GetServices<SharpLinkRuntimeContext>().Single()));
        return services;
    }

    private static TBuilder? FindBuilder<TBuilder>(IServiceCollection services) where TBuilder : class
    {
        var descriptor = services.SingleOrDefault(static item =>
            !item.IsKeyedService && item.ServiceType == typeof(TBuilder));
        if (descriptor is null)
            return null;
        return descriptor.ImplementationInstance as TBuilder ?? throw new InvalidOperationException(
            $"AddSharpLink requires an existing singleton instance of {typeof(TBuilder).Name}.");
    }

    private static void ReserveHostedRuntime<TBuilder>(IServiceCollection services, TBuilder builder)
    {
        if (!services.Any(static item => !item.IsKeyedService && item.ServiceType == typeof(HostedRuntime)))
            return;
        if (builder is SharpLinkClientBuilder client)
            client.ReserveHostedRuntime(validateOnly: false);
        else if (builder is SharpLinkServerBuilder server)
            server.ReserveHostedRuntime(validateOnly: false);
    }
}

// Only AddSharpLink installs this marker. An unrelated singleton context must never
// silently opt an endpoint into shared configuration.
internal sealed record HostedRuntime(SharpLinkRuntimeContext Context);

// UseTcp binds before Build. A failed singleton factory is never tracked for disposal
// by DI, so reserve both builders before invoking that factory and roll back immediately.
internal sealed class PendingHostEndpoints(SharpLinkClientBuilder? client, SharpLinkServerBuilder? server) : IDisposable
{
    internal SharpLinkRuntimeContext BuildRuntime(SharpLinkRuntimeContextBuilder builder)
    {
        try { return builder.Build(); }
        catch (Exception failure)
        {
            try { Dispose(); }
            catch (Exception cleanup) { throw new AggregateException(failure, cleanup); }
            throw;
        }
    }

    public void Dispose()
    {
        Exception? failure = null;
        try { client?.DisposeUnbuiltResources(); }
        catch (Exception error) { failure = error; }
        try { server?.DisposeUnbuiltResources(); }
        catch (Exception error) when (failure is not null) { throw new AggregateException(failure, error); }
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
