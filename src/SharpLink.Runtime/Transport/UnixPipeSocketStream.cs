using Microsoft.Win32.SafeHandles;

namespace SharpLink.Runtime;

/// <summary>
/// On Unix, wraps a connected <see cref="PipeStream"/> with an owned duplicated
/// <see cref="NetworkStream"/> over the same underlying Unix-domain socket so steady-state
/// async reads and writes use <see cref="Socket"/>'s pooled zero-allocation I/O path instead
/// of <see cref="PipeStream"/>'s unpooled async wrapper. The original <see cref="PipeStream"/>
/// stays alive until disposal so server instance accounting and cleanup remain intact.
/// </summary>
internal sealed class UnixPipeSocketStream : Stream
{
    private readonly NetworkStream _networkStream;
    private readonly PipeStream _pipe;
    private readonly Lock _disposeGate = new();
    private Task? _disposeTask;

    private UnixPipeSocketStream(NetworkStream networkStream, PipeStream pipe)
    {
        _networkStream = networkStream;
        _pipe = pipe;
    }

    internal PipeStream UnderlyingPipe => _pipe;

    internal static Stream WrapOrReturn(PipeStream pipe)
    {
        ArgumentNullException.ThrowIfNull(pipe);
        if (OperatingSystem.IsWindows())
            return pipe;

        return WrapOrReturnCore(pipe, DuplicateNativeHandle, CloseNativeHandle);
    }

    internal static Stream WrapOrReturnCore(
        PipeStream pipe,
        Func<SafePipeHandle, (nint Handle, bool UseLibPrefix)> duplicateHandle,
        Action<nint, bool> closeHandle)
    {
        ArgumentNullException.ThrowIfNull(pipe);

        SafePipeHandle pipeHandle;
        try
        {
            pipeHandle = pipe.SafePipeHandle;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or NotSupportedException)
        {
            return pipe;
        }

        if (pipeHandle.IsInvalid || pipeHandle.IsClosed)
            return pipe;

        nint duplicatedFd;
        bool useLibPrefix;
        try
        {
            (duplicatedFd, useLibPrefix) = duplicateHandle(pipeHandle);
        }
        catch (Exception ex) when (IsNativeDupUnavailable(ex))
        {
            return pipe;
        }

        if (duplicatedFd < 0)
            return pipe;

        SafeSocketHandle? socketHandle = null;
        Socket? socket = null;
        NetworkStream? networkStream = null;
        try
        {
            socketHandle = new SafeSocketHandle(duplicatedFd, ownsHandle: true);
            duplicatedFd = -1;
            socket = new Socket(socketHandle);
            socketHandle = null;
            networkStream = new NetworkStream(socket, ownsSocket: true);
            socket = null;
            return new UnixPipeSocketStream(networkStream, pipe);
        }
        catch
        {
            networkStream?.Dispose();
            socket?.Dispose();
            socketHandle?.Dispose();
            if (duplicatedFd >= 0)
                closeHandle(duplicatedFd, useLibPrefix);
            return pipe;
        }
    }

    private static bool IsNativeDupUnavailable(Exception exception)
        => exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    private static (nint Handle, bool UseLibPrefix) DuplicateNativeHandle(SafePipeHandle pipeHandle)
    {
        // Linux single-file CoreCLR static-matches "libSystem.Native"; fall back to "System.Native"
        // for runtimes that expose the unprefixed name.
        try
        {
            return (LibSystemNativeDup(pipeHandle), true);
        }
        catch (Exception ex) when (IsNativeDupUnavailable(ex))
        {
            return (SystemNativeDup(pipeHandle), false);
        }
    }

    private static void CloseNativeHandle(nint fd, bool useLibPrefix)
    {
        try
        {
            if (useLibPrefix)
                _ = LibSystemNativeClose(fd);
            else
                _ = SystemNativeClose(fd);
        }
        catch (Exception ex) when (IsNativeDupUnavailable(ex))
        {
        }
    }

    public override bool CanRead => _networkStream.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => _networkStream.CanWrite;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => _networkStream.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken)
        => _networkStream.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count)
        => _networkStream.Read(buffer, offset, count);

    public override int Read(Span<byte> buffer)
        => _networkStream.Read(buffer);

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
        => _networkStream.ReadAsync(buffer, offset, count, cancellationToken);

    public override ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
        => _networkStream.ReadAsync(buffer, cancellationToken);

    public override void Write(byte[] buffer, int offset, int count)
        => _networkStream.Write(buffer, offset, count);

    public override void Write(ReadOnlySpan<byte> buffer)
        => _networkStream.Write(buffer);

    public override Task WriteAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
        => _networkStream.WriteAsync(buffer, offset, count, cancellationToken);

    public override ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
        => _networkStream.WriteAsync(buffer, cancellationToken);

    public override long Seek(long offset, SeekOrigin origin)
        => throw new NotSupportedException();

    public override void SetLength(long value)
        => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            var disposeTask = DisposeAsync();
            if (!disposeTask.IsCompleted)
                disposeTask.AsTask().GetAwaiter().GetResult();
            else
                disposeTask.GetAwaiter().GetResult();
        }
        base.Dispose(disposing);
    }

    public override ValueTask DisposeAsync()
    {
        lock (_disposeGate)
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        Exception? cleanupException = null;
        try
        {
            _networkStream.Dispose();
        }
        catch (Exception ex) when (StreamTransportConnection.IsExpectedDisposeException(ex))
        {
        }
        catch (Exception exception)
        {
            cleanupException = exception;
        }

        try
        {
            await _pipe.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (StreamTransportConnection.IsExpectedDisposeException(ex))
        {
        }
        catch (Exception exception)
        {
            cleanupException = StreamTransportConnection.CombineCleanupExceptions(
                cleanupException,
                exception);
        }

        if (cleanupException is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(cleanupException).Throw();
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Dup", SetLastError = true)]
    private static extern nint LibSystemNativeDup(SafeHandle oldFd);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("libSystem.Native", EntryPoint = "SystemNative_Close", SetLastError = true)]
    private static extern int LibSystemNativeClose(nint fd);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("System.Native", EntryPoint = "SystemNative_Dup", SetLastError = true)]
    private static extern nint SystemNativeDup(SafeHandle oldFd);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("System.Native", EntryPoint = "SystemNative_Close", SetLastError = true)]
    private static extern int SystemNativeClose(nint fd);
}
