using SharpLink.Abstractions;

namespace SharpLink.DynamicPlugin;

public sealed class TypedInterceptorFixture(TaskCompletionSource entered, Task resume)
    : ISharpLinkTypedInterceptor<RpcEmptyRequest, int>
{
    public async ValueTask<int> InvokeAsync(SharpLinkTypedInvocation<RpcEmptyRequest, int> invocation,
        SharpLinkTypedNext<RpcEmptyRequest, int> next)
    {
        entered.TrySetResult();
        await resume.ConfigureAwait(false);
        if (invocation.Facts.Context.Metadata?[0].Value != "open")
            throw new InvalidOperationException("the retired stage lost its original invocation");
        return 1 + await next.InvokeAsync().ConfigureAwait(false);
    }
}
