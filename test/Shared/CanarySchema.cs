using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace CanarySchema;

public sealed class Row
{
#if CANDIDATE
    [RpcMember(1)] public string? Name { get; set; }
#else
    [RpcMember(1)] public string Name { get; set; } = "R1";
#endif
}

public sealed class Tags
{
#if CANDIDATE
    [RpcMember(1)] public List<string?> Names { get; set; } = [null];
#else
    [RpcMember(1)] public List<string> Names { get; set; } = ["R1"];
#endif
}

public sealed class Input
{
#if CANDIDATE
    [RpcMember(1)] public string Name { get; set; } = "R2";
#else
    [RpcMember(1)] public string? Name { get; set; }
#endif
}

[RpcContract, SharpLinkDiscoverable]
public interface IRows : IService
{
    [NonCancellable] ValueTask<Row> ReadAsync();
#if CANDIDATE
    [NonCancellable] ValueTask<int> AddedAsync();
#endif
}

[RpcService]
public sealed class Rows : IRows
{
    public ValueTask<Row> ReadAsync() => ValueTask.FromResult(new Row());
#if CANDIDATE
    public ValueTask<int> AddedAsync() => ValueTask.FromResult(2);
#endif
}

[RpcContract, SharpLinkDiscoverable]
public interface ITags : IService
{
    [NonCancellable] ValueTask<Tags> ReadAsync();
}

[RpcService]
public sealed class TagService : ITags
{
    public ValueTask<Tags> ReadAsync() => ValueTask.FromResult(new Tags());
}

[RpcContract, SharpLinkDiscoverable]
public interface IInput : IService
{
    [NonCancellable] ValueTask<int> WriteAsync(Input input);
}

[RpcService]
public sealed class InputService : IInput
{
    public ValueTask<int> WriteAsync(Input input) => ValueTask.FromResult(input.Name?.Length ?? 0);
}

[RpcContract, SharpLinkDiscoverable]
public interface IUpload : IService
{
    ValueTask<int> WriteAsync(IAsyncEnumerable<Input> items, CancellationToken cancellationToken);
}

[RpcService]
public sealed class Upload : IUpload
{
    public async ValueTask<int> WriteAsync(IAsyncEnumerable<Input> items, CancellationToken cancellationToken)
    {
        var count = 0;
        await foreach (var item in items.WithCancellation(cancellationToken))
            count++;
        return count;
    }
}

// Both changes are safe for old clients. The candidate accepts a superset
// of the input values and emits a subset of the original result values.
[RpcContract, SharpLinkDiscoverable]
public interface ICompatible : IService
{
    [NonCancellable] ValueTask<Input> ConvertAsync(Row input);
#if CANDIDATE
    [NonCancellable] ValueTask<Row> AddedAsync();
#endif
}

[RpcService]
public sealed class Compatible : ICompatible
{
    public ValueTask<Input> ConvertAsync(Row input) => ValueTask.FromResult(new Input());
#if CANDIDATE
    public ValueTask<Row> AddedAsync() => ValueTask.FromResult(new Row());
#endif
}
