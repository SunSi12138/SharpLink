using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace SchemaModes;

[RpcContract, SharpLinkDiscoverable(Version = "1")]
public interface IStore : IService
{
    [NonCancellable] ValueTask<TinyDto> TinyAsync(TinyDto value);
    [NonCancellable] ValueTask<OrderDto> OrderAsync(OrderDto value);
    [NonCancellable] ValueTask<BulkDto> BulkAsync(BulkDto value);
    [NonCancellable] ValueTask<ProductDto> ProductAsync();
    IAsyncEnumerable<int> CombineAsync(IAsyncEnumerable<int> left, IAsyncEnumerable<int> right,
        CancellationToken cancellationToken);
    IAsyncEnumerable<int> ProbeAsync(bool fail, IAsyncEnumerable<int> left, IAsyncEnumerable<int> right,
        CancellationToken cancellationToken);
}

public sealed class TinyDto
{
    [RpcMember(1)] public int A { get; set; }
    [RpcMember(2)] public int B { get; set; }
    [RpcMember(3)] public long Timestamp { get; set; }
}

public sealed class Address
{
    [RpcMember(1)] public string City { get; set; } = "";
    [RpcMember(2)] public int Zone { get; set; }
}

public sealed class OrderDto
{
    [RpcMember(1)] public long Id { get; set; }
    [RpcMember(2)] public string Customer { get; set; } = "";
    [RpcMember(3)] public double Total { get; set; }
    [RpcMember(4)] public Address ShipTo { get; set; } = new();
    [RpcMember(5)] public List<string> Items { get; set; } = [];
}

public sealed class ReceiptInfo
{
    [RpcMember(1)] public string Tag { get; set; } = "";
    [RpcMember(2)] public int Revision { get; set; }
}

public sealed class BulkDto
{
    [RpcMember(1)] public long Seq { get; set; }
    [RpcMember(2)] public ReceiptInfo Info { get; set; } = new();
    [RpcMember(3)] public byte[] Payload { get; set; } = [];
}

public sealed class ProductDto
{
    [RpcMember(1)] public int? Stock { get; set; }
    [RpcMember(2)] public Dictionary<string, string> Labels { get; set; } = [];
}
