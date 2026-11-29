using System.IO.Pipelines;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Threading;
using SharpLink.Benchmarks;

namespace SharpLink.UnitTests.Runtime;

public class SharedMemoryReaderPendingTests
{
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(5);

    [Test]
    public async Task PendingReadsShouldPreserveCancellationAndBufferOwnership()
    {
        var nonce = RandomNumberGenerator.GetBytes(SharedMemoryLayout.NonceBytes);
        await using var mapping = SharedMemoryMapping.CreateServer(64 * 1024, nonce, out _);
        var direction = SharedMemoryLayout.GetDirection(mapping, clientToServer: true);
        await using var control = new SharedMemoryControlChannel(new InMemoryControlPipe());
        var probe = new AllocationReadProbe();
        var reader = probe.Observe(new SharedMemoryPipeReader(direction, control, spinCount: 0));
        await Assert.That(probe.HasPendingRead).IsFalse();

        using var caller = new CancellationTokenSource();
        var callerCanceled = ObserveAsync(StartPendingRead(reader, probe, caller.Token));
        caller.Cancel();
        try
        {
            await callerCanceled.WaitAsync(Watchdog);
            throw new InvalidOperationException("The pending read did not observe caller cancellation.");
        }
        catch (OperationCanceledException error) when (error.CancellationToken == caller.Token)
        {
        }

        await Assert.That(probe.HasPendingRead).IsFalse();

        var locallyCanceled = StartPendingRead(reader, probe).AsTask();
        reader.CancelPendingRead();
        await Assert.That(probe.HasPendingRead).IsFalse();
        var canceled = await locallyCanceled.WaitAsync(Watchdog);
        await Assert.That(canceled.IsCanceled).IsTrue();
        await Assert.That(canceled.IsCompleted).IsFalse();
        await Assert.That(probe.HasPendingRead).IsFalse();

        var next = ObserveAsync(StartPendingRead(reader, probe));
        direction.Memory.Span[0] = 42;
        direction.PublishWritePosition(1);
        control.PulseDataWaiter();
        var result = await next.WaitAsync(Watchdog);

        Task? completion = null;
        try
        {
            await Assert.That(probe.HasPendingRead).IsFalse();
            await Assert.That(result.Buffer.Length).IsEqualTo(1L);
            await Assert.That(result.Buffer.FirstSpan[0]).IsEqualTo((byte)42);
            await Assert.That(direction.ReadReadPosition()).IsEqualTo(0L);
            try
            {
                await reader.ReadAsync();
                throw new ApplicationException("A second read succeeded without AdvanceTo.");
            }
            catch (InvalidOperationException)
            {
                // The completed read still owns its buffer until AdvanceTo.
            }
            completion = reader.CompleteAsync().AsTask();
            await Assert.That(completion.IsCompleted).IsFalse();
        }
        finally
        {
            reader.AdvanceTo(result.Buffer.End);
        }

        await completion!.WaitAsync(Watchdog);
        var eof = await reader.ReadAsync();
        await Assert.That(eof.IsCompleted).IsTrue();
        await Assert.That(probe.HasPendingRead).IsFalse();
    }

    private static ValueTask<ReadResult> StartPendingRead(
        PipeReader reader, AllocationReadProbe probe, CancellationToken cancellationToken = default)
    {
        var read = reader.ReadAsync(cancellationToken);
        if (read.IsCompleted || !probe.HasPendingRead)
            throw new InvalidOperationException("Expected an actually suspended read from the empty ring.");
        return read;
    }

    private static async Task<ReadResult> ObserveAsync(ValueTask<ReadResult> read)
        => await read.ConfigureAwait(false);

    // No live IPC: test the reader contract against a controlled control channel,
    // as in the existing control channel unit tests.
    private sealed class InMemoryControlPipe() : PipeStream(PipeDirection.InOut, bufferSize: 1)
    {
        private readonly TaskCompletionSource<int> _read =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default) => new(_read.Task);

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public override ValueTask DisposeAsync()
        {
            _read.TrySetResult(0);
            return ValueTask.CompletedTask;
        }
    }
}
