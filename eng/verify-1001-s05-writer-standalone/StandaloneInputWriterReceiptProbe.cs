using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SharpLink.Abstractions;

namespace SharpLink.UnitTests.Client;

public sealed class StandaloneInputWriterReceiptProbe
{
    [Test]
    public async Task PublicLegacySinkKeepsOriginalTaskAndCancellation()
    {
        var stream = Empty();
        var codec = new EmptyCodec();
        using var cancellation = new CancellationTokenSource();
        for (var outcome = 0; outcome < 3; outcome++)
        {
            var sink = new LegacySink(stream, codec, cancellation.Token);
            var pending = RpcGeneratedClientStream.SendSingleAsync(sink, 83, stream, codec, cancellation.Token);
            Require(sink.Calls == 1 && !pending.IsCompleted, "Legacy sink must start once and own physical completion");
            var task = pending.AsTask();
            Require(ReferenceEquals(task, sink.Receipt.Task), "Legacy sink must return the exact repeatable Task");
            var fault = new InvalidOperationException("legacy failure");
            if (outcome == 0) sink.Receipt.SetResult();
            else if (outcome == 1) sink.Receipt.SetException(fault);
            else { cancellation.Cancel(); sink.Receipt.SetCanceled(cancellation.Token); }
            for (var read = 0; read < 2; read++)
            {
                try { await task; Require(outcome == 0, "Legacy terminal outcome changed"); }
                catch (Exception ex) when (outcome == 1 && ReferenceEquals(ex, fault)) { }
                catch (OperationCanceledException ex) when (outcome == 2 && ex.CancellationToken == cancellation.Token) { }
            }
            Require(sink.Calls == 1, "Reading the legacy result must not start another physical send");
        }
        Require(typeof(IRpcClientStreamSink).GetMethod("SendClientStreamAsync")?.ReturnType == typeof(Task),
            "Public legacy interface ABI must remain Task");
        Require(typeof(RpcGeneratedClientStream).GetMethod("SendSingleAsync")?.ReturnType == typeof(ValueTask),
            "Generated helper ABI must be public ValueTask");
    }

    private static async IAsyncEnumerable<int> Empty() { await Task.CompletedTask; yield break; }

    private static void Require(bool value, string message)
    { if (!value) throw new InvalidOperationException(message); }

    private sealed class LegacySink(object source, object codec, CancellationToken token) : IRpcClientStreamSink
    {
        internal readonly TaskCompletionSource Receipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;

        public Task SendClientStreamAsync<T>(long requestId, ushort streamId, IAsyncEnumerable<T> stream,
            IRpcCodec<T> itemCodec, CancellationToken cancellationToken = default)
        {
            Calls++;
            Require(requestId == 83 && streamId == 1 && ReferenceEquals(source, stream) &&
                ReferenceEquals(codec, itemCodec) && token == cancellationToken, "Legacy call lost its original inputs");
            return Receipt.Task;
        }
    }

    private sealed class EmptyCodec : IRpcCodec<int>
    {
        public void Serialize(in int value, IBufferWriter<byte> writer) => throw new InvalidOperationException();
        public int Deserialize(in ReadOnlySequence<byte> source) => throw new InvalidOperationException();
    }
}
