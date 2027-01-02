namespace SharpLink.Server;

// The standalone builder must give generated factories distinct scopes even when
// the application has no DI container. Only Hosting supplies service registrations.
internal sealed class StandaloneServiceScope : IServiceProvider, IServiceProviderIsService,
    IServiceScope, IServiceScopeFactory, IAsyncDisposable
{
    private bool _disposed;

    public IServiceProvider ServiceProvider => this;

    public bool IsService(Type serviceType)
        => serviceType == typeof(IServiceProvider) ||
           serviceType == typeof(IServiceProviderIsService) ||
           serviceType == typeof(IServiceScopeFactory);

    public object? GetService(Type serviceType)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return IsService(serviceType) ? this : null;
    }

    public IServiceScope CreateScope()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new StandaloneServiceScope();
    }

    public void Dispose() => _disposed = true;

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
