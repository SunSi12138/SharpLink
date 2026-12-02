namespace SharpLink.Generator;

public partial class RpcGenerator
{
    // Limit this path to already-interface-bound codecs. Concrete generated/custom codecs
    // keep their exact bound member and must not be erased to an interface on suspension.
    private static bool CanPoolUnaryStubResult(
        RpcMethodModel method,
        IReadOnlyDictionary<string, string> concreteCodecTypes)
        => method.ReturnsValueTask && !method.IsVoid && !method.IsOneWay && !method.IsStreamReturn &&
           !method.Parameters.Any(static parameter => parameter.IsStream) &&
           !concreteCodecTypes.ContainsKey(GetResponseCodecLookupType(method));

    private static void AppendPooledUnaryStubResult(StringBuilder sb)
    {
        // One state-machine type per stub and closed result type, shared across its methods.
        // Checking the constructed type covers both the generated assembly and TResult.
        sb.AppendLine("""
                private static class __UnaryResultPool<TResult>
                {
                    internal static readonly bool Enabled = !typeof(__UnaryResultPool<TResult>).IsCollectible;

                    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
                    internal static async ValueTask WriteAsync(ValueTask<TResult> task, IRpcCodec<TResult> codec,
                        IBufferWriter<byte> output, bool responseNullable)
                    {
                        var result = await task.ConfigureAwait(false);
                        __ValidateResponse(result, responseNullable);
                        codec.Serialize(result!, output);
                    }
                }

            """);
    }
}
