using System.IO.Pipelines;

namespace SharpLink.Transport.Quic.Tests;

internal static class SessionAdapterSmoke
{
    internal static async Task VerifyReaderAsync(CancellationToken token)
    {
        foreach (var pending in new[] { false, true })
        {
            var pipe = new Pipe();
            var reader = new QuicSessionConnection.SessionReader(pipe.Reader);
            if (reader.TryRead(out _))
                throw new InvalidDataException("Unexpected data in an empty pipe.");

            // Close with either a borrowed result or a read waiting for data.
            Task<ReadResult> read;
            if (pending)
                read = reader.ReadAsync(token).AsTask();
            else
            {
                await pipe.Writer.WriteAsync(new byte[] { 42 }, token);
                if (!reader.TryRead(out var buffered))
                    throw new InvalidDataException("Lost a buffered read.");
                read = Task.FromResult(buffered);
            }
            try
            {
                reader.TryRead(out _);
                throw new InvalidDataException("Accepted overlapping reads.");
            }
            catch (InvalidOperationException)
            {
            }

            var close = reader.CompleteAsync().AsTask();
            var again = reader.CompleteAsync().AsTask();
            var data = await read.WaitAsync(token);
            try
            {
                if (close.IsCompleted || again.IsCompleted || data.IsCanceled != pending ||
                    (!pending && (data.Buffer.Length != 1 || data.Buffer.FirstSpan[0] != 42)))
                    throw new InvalidDataException("Reader completed before the lease was returned.");
                try
                {
                    reader.TryRead(out _);
                    throw new InvalidDataException("Reader admitted a read during shutdown.");
                }
                catch (ObjectDisposedException)
                {
                }
            }
            finally
            {
                reader.AdvanceTo(data.Buffer.End);
            }
            await Task.WhenAll(close, again).WaitAsync(token);
            await pipe.Writer.CompleteAsync();
        }

        // A fault returns the lease immediately, without an AdvanceTo from the parser.
        var broken = new Pipe();
        var input = new QuicSessionConnection.SessionReader(broken.Reader);
        var error = new IOException("Read failed.");
        var faulted = input.ReadAsync(token);
        await broken.Writer.CompleteAsync(error);
        try
        {
            await faulted;
            throw new InvalidDataException("Missing read failure.");
        }
        catch (IOException ex) when (ex == error)
        {
        }
        await input.CompleteAsync().AsTask().WaitAsync(token);
    }
}
