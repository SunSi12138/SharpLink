namespace SharpLink.Runtime;

/// <summary>
/// Built-in cleanup for a quiescent pump failure: the sole output producer has stopped
/// and all of its output operations have physically terminated. This is not a general abort API.
/// </summary>
internal interface IQuiescentPumpFaultDisposal
{
    ValueTask DisposeAfterPumpFaultAsync(Exception exception);
}

internal class StreamTransportConnection : ITransportConnection, IQuiescentPumpFaultDisposal
{
    internal const int ReadBufferBytes = 16 * 1024;

    private readonly Stream _stream;
    private readonly Lock _disposeGate = new();
    private Task? _disposeTask;

    public StreamTransportConnection(Stream stream, EndPoint? localEndPoint = null, EndPoint? remoteEndPoint = null)
    {
        _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        Id = Guid.NewGuid().ToString("N");
        LocalEndPoint = localEndPoint;
        RemoteEndPoint = remoteEndPoint;
        Input = new ReadOwnershipPipeReader(stream is NetworkStream socket && localEndPoint is IPEndPoint
            ? TcpReadStream.CreateReader(socket)
            : PipeReader.Create(stream, new StreamPipeReaderOptions(bufferSize: ReadBufferBytes, leaveOpen: true)));
        Output = IsWindowsNamedPipe
            ? new WindowsNamedPipeWriter(stream)
            : PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true));
    }

    public string Id { get; }
    public PipeReader Input { get; }
    public PipeWriter Output { get; }
    public EndPoint? LocalEndPoint { get; }
    public EndPoint? RemoteEndPoint { get; }
    internal bool IsNamedPipe => _stream is NamedPipeClientStream or NamedPipeServerStream
        or UnixPipeSocketStream { UnderlyingPipe: NamedPipeClientStream or NamedPipeServerStream };
    internal bool IsWindowsNamedPipe => OperatingSystem.IsWindows() &&
        (_stream.GetType() == typeof(NamedPipeClientStream) || _stream.GetType() == typeof(NamedPipeServerStream));
    internal bool IsPlainTcp => _stream is System.Net.Sockets.NetworkStream &&
        LocalEndPoint is System.Net.IPEndPoint && RemoteEndPoint is System.Net.IPEndPoint;

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
            return new ValueTask(_disposeTask ??= DisposeCoreAsync(outputException: null));
    }

    ValueTask IQuiescentPumpFaultDisposal.DisposeAfterPumpFaultAsync(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        lock (_disposeGate)
            return new ValueTask(_disposeTask ??= DisposeCoreAsync(exception));
    }

    private async Task DisposeCoreAsync(Exception? outputException)
    {
        Exception? cleanupException = null;
        var interrupted = false;
        if (outputException is null && Output is WindowsNamedPipeWriter pipe &&
            pipe.CaptureCanceledPump(out interrupted) is { } pumpStopped)
        {
            if (interrupted)
            {
                // Only close the native handle early. Publish single-flight
                // disposal first in case native completion runs callbacks inline.
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                cleanupException = await DisposeStreamAsync(null).ConfigureAwait(false);
                outputException = new OperationCanceledException("The pipe was closed to interrupt a pending write.");
            }

            // Stop seals admission but a successful in-flight flush can still
            // lead to GetSpan for queued bytes. Join the sole producer before
            // releasing the buffer. Session disposal owns any pump exception.
            await pumpStopped.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        try
        {
            await CompleteWriterAsync(Output, outputException).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            cleanupException = CombineCleanupExceptions(cleanupException, exception);
        }
        try
        {
            await CompleteReaderAsync(Input).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            cleanupException = CombineCleanupExceptions(cleanupException, exception);
        }
        if (!interrupted)
            cleanupException = await DisposeStreamAsync(cleanupException).ConfigureAwait(false);
        ReleaseOutputResources();
        if (cleanupException is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupException).Throw();
    }

    protected virtual void ReleaseOutputResources() { }

    private async ValueTask<Exception?> DisposeStreamAsync(Exception? cleanupException)
    {
        try
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (IsExpectedDisposeException(ex))
        {
        }
        catch (Exception exception)
        {
            return CombineCleanupExceptions(cleanupException, exception);
        }
        return cleanupException;
    }

    internal static async ValueTask CompleteWriterAsync(PipeWriter writer, Exception? exception = null)
    {
        try
        {
            await writer.CompleteAsync(exception).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsExpectedDisposeException(ex))
        {
        }
    }

    internal static async ValueTask CompleteReaderAsync(PipeReader reader)
    {
        try
        {
            await reader.CompleteAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (IsExpectedDisposeException(ex))
        {
        }
    }

    internal static bool IsExpectedDisposeException(Exception ex)
        => ex is IOException or ObjectDisposedException or InvalidOperationException or SocketException or ArgumentException;

    internal static Exception CombineCleanupExceptions(Exception? first, Exception next)
        => first is null ? next : new AggregateException(first, next);
}

/// <summary>
/// Keeps completion of a stream-backed reader behind release of its current
/// <see cref="ReadResult"/>. <see cref="PipeReader.CompleteAsync(Exception?)"/> may otherwise
/// return pooled segments while the single protocol consumer is still dispatching a frame.
/// </summary>
internal sealed class ReadOwnershipPipeReader(PipeReader inner) : PipeReader
{
    private readonly Lock _gate = new();
    private TaskCompletionSource? _readReleased;
    private Task? _completionTask;
    // A normal read owns the reader from before the inner read through
    // AdvanceTo (or a read failure). Only shutdown needs the gate.
    private const int Idle = 0, Reading = 1, Completing = 2;
    private int _state;

    internal bool CompletionRequested => Volatile.Read(ref _state) == Completing;

    public override void AdvanceTo(SequencePosition consumed)
        => AdvanceTo(consumed, consumed);

    public override void AdvanceTo(SequencePosition consumed, SequencePosition examined)
    {
        try
        {
            inner.AdvanceTo(consumed, examined);
        }
        finally
        {
            ReleaseRead();
        }
    }

    // Once any direct cancellation has been requested, always give the
    // underlying reader the next opportunity to report it between frames.
    private int _interrupted;
    internal bool CanBatch => Volatile.Read(ref _interrupted) == 0 && !CompletionRequested;

    public override void CancelPendingRead()
    {
        Volatile.Write(ref _interrupted, 1);
        inner.CancelPendingRead();
    }

    public override void Complete(Exception? exception = null)
        => _ = CompleteAsync(exception);

    public override ValueTask CompleteAsync(Exception? exception = null)
    {
        lock (_gate)
        {
            if (_completionTask is not null)
                return new ValueTask(_completionTask);

            Task? release = null;
            // Seal admission and observe any outstanding owner atomically.
            // An owner racing this exchange joins the gate below before
            // signaling, so it cannot miss publication of _readReleased.
            if (Interlocked.Exchange(ref _state, Completing) == Reading)
            {
                _readReleased = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                release = _readReleased.Task;
            }
            _completionTask = CompleteAfterReadReleaseAsync(release, exception);
            return new ValueTask(_completionTask);
        }
    }

    public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (!TryAcquireRead())
        {
            return ValueTask.FromException<ReadResult>(new InvalidOperationException(
                "The transport reader is completing."));
        }

        ValueTask<ReadResult> read;
        try
        {
            read = inner.ReadAsync(cancellationToken);
        }
        catch
        {
            ReleaseRead();
            throw;
        }

        return read.IsCompletedSuccessfully
            ? read
            : AwaitReadAsync(read);
    }

    public override bool TryRead(out ReadResult result)
    {
        if (!TryAcquireRead())
        {
            result = default;
            return false;
        }

        try
        {
            if (inner.TryRead(out result))
                return true;
        }
        catch
        {
            ReleaseRead();
            throw;
        }

        ReleaseRead();
        return false;
    }

    private bool TryAcquireRead()
        => Interlocked.CompareExchange(ref _state, Reading, Idle) switch
        {
            Idle => true,
            Completing => false,
            _ => throw new InvalidOperationException("Concurrent PipeReader reads are not supported.")
        };

    private void ReleaseRead()
    {
        if (Interlocked.CompareExchange(ref _state, Idle, Reading) != Completing)
            return;

        TaskCompletionSource? released;
        lock (_gate)
        {
            released = _readReleased;
            _readReleased = null;
        }
        released?.TrySetResult();
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<ReadResult> AwaitReadAsync(ValueTask<ReadResult> read)
    {
        try
        {
            return await read.ConfigureAwait(false);
        }
        catch
        {
            ReleaseRead();
            throw;
        }
    }

    private async Task CompleteAfterReadReleaseAsync(Task? release, Exception? exception)
    {
        // CompleteAsync can be entered while the state gate is still held. Move transport
        // cancellation to a later turn so an implementation that completes its pending read
        // inline cannot run the consumer's AdvanceTo continuation under this gate.
        await Task.Yield();
        try
        {
            inner.CancelPendingRead();
        }
        catch (Exception ex) when (StreamTransportConnection.IsExpectedDisposeException(ex))
        {
        }

        if (release is not null)
            await release.ConfigureAwait(false);
        await inner.CompleteAsync(exception).ConfigureAwait(false);
    }
}

internal sealed class AnonymousPipeTransportConnection : ITransportConnection, IQuiescentPumpFaultDisposal
{
    private readonly PipeStream _inputStream;
    private readonly PipeStream _outputStream;
    private readonly Lock _disposeGate = new();
    private Task? _disposeTask;

    public AnonymousPipeTransportConnection(PipeStream inputStream, PipeStream outputStream)
    {
        _inputStream = inputStream ?? throw new ArgumentNullException(nameof(inputStream));
        _outputStream = outputStream ?? throw new ArgumentNullException(nameof(outputStream));
        Id = Guid.NewGuid().ToString("N");
        Input = new ReadOwnershipPipeReader(
            PipeReader.Create(inputStream, new StreamPipeReaderOptions(leaveOpen: true)));
        Output = PipeWriter.Create(outputStream, new StreamPipeWriterOptions(leaveOpen: true));
    }

    public string Id { get; }
    public PipeReader Input { get; }
    public PipeWriter Output { get; }
    public EndPoint? LocalEndPoint => null;
    public EndPoint? RemoteEndPoint => null;

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
            return new ValueTask(_disposeTask ??= DisposeCoreAsync(outputException: null));
    }

    ValueTask IQuiescentPumpFaultDisposal.DisposeAfterPumpFaultAsync(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        lock (_disposeGate)
            return new ValueTask(_disposeTask ??= DisposeCoreAsync(exception));
    }

    private async Task DisposeCoreAsync(Exception? outputException)
    {
        Exception? cleanupException = null;
        try
        {
            await StreamTransportConnection.CompleteWriterAsync(Output, outputException).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            cleanupException = exception;
        }
        try
        {
            await StreamTransportConnection.CompleteReaderAsync(Input).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            cleanupException = StreamTransportConnection.CombineCleanupExceptions(cleanupException, exception);
        }
        try
        {
            await _outputStream.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (StreamTransportConnection.IsExpectedDisposeException(ex))
        {
        }
        catch (Exception exception)
        {
            cleanupException = StreamTransportConnection.CombineCleanupExceptions(cleanupException, exception);
        }

        try
        {
            await _inputStream.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (StreamTransportConnection.IsExpectedDisposeException(ex))
        {
        }
        catch (Exception exception)
        {
            cleanupException = StreamTransportConnection.CombineCleanupExceptions(cleanupException, exception);
        }

        if (cleanupException is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupException).Throw();
    }
}
