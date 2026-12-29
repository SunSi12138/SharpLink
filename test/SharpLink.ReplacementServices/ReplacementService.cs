namespace SharpLink.DynamicPlugin;

public sealed partial class DynamicPluginService
{
    public ValueTask<int> AddedAsync(int value, CancellationToken cancellationToken)
        => ValueTask.FromResult(value + 2);
}

public sealed partial class RetiredConnectionService
{
    public ValueTask<int> AddedAsync(int value, CancellationToken cancellationToken)
        => ValueTask.FromResult(value + 90);
}
