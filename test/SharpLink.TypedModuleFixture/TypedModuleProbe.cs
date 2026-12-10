using System;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;
using SharpLink.Sdk;

namespace SharpLink.TypedModuleFixture;

[RpcContract]
public interface ITypedModuleProbe : IService
{
    [RpcTypedInterception]
    ValueTask<int> ReadAsync(CancellationToken cancellationToken);
}

[RpcService(Lifetime = SharpLinkServiceLifetime.Call)]
public sealed class TypedModuleProbe : ITypedModuleProbe, IDisposable
{
    private static int s_stageEntries, s_handlerEntries, s_disposals;

    public static int StageEntries => Volatile.Read(ref s_stageEntries);
    public static int HandlerEntries => Volatile.Read(ref s_handlerEntries);
    public static int Disposals => Volatile.Read(ref s_disposals);
    public static SharpLinkTypedMethod<RpcEmptyRequest, int> Method => ITypedModuleProbeSharpLinkMethods.ReadAsync;
    public static ISharpLinkTypedInterceptor<RpcEmptyRequest, int> CreateStage(int adjustment) => new Stage(adjustment);

    public ValueTask<int> ReadAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref s_handlerEntries);
        return ValueTask.FromResult(1);
    }

    public void Dispose() => Interlocked.Increment(ref s_disposals);

    private sealed class Stage(int adjustment) : ISharpLinkTypedInterceptor<RpcEmptyRequest, int>
    {
        public async ValueTask<int> InvokeAsync(SharpLinkTypedInvocation<RpcEmptyRequest, int> call,
            SharpLinkTypedNext<RpcEmptyRequest, int> next)
        {
            Interlocked.Increment(ref s_stageEntries);
            return adjustment + await next.InvokeAsync().ConfigureAwait(false);
        }
    }
}
