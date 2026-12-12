using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using static SharpLink.Benchmarks.RpcFeaturePeer;
using Rss = SharpLink.Benchmarks.RpcSplitResourceSampler;

namespace SharpLink.Benchmarks;

// The observer starts the client, which owns its normal server child. Only the
// instrumented resource pass uses these pipes. No messages in the logical window.
internal static partial class RpcUnarySplitFeatureRunner
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static void WriteFrame<T>(Stream output, T frame)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(frame, JsonOptions);
        SendInt(output, data.Length);
        output.Write(data);
        output.Flush();
    }

    private static T ReadFrame<T>(Stream input)
    {
        var length = ReceiveInt(input);
        if (length is <= 0 or > 65536)
            throw new IOException("Invalid resource frame length.");
        var bytes = new byte[(int)length];
        input.ReadExactly(bytes);
        return JsonSerializer.Deserialize<T>(bytes, JsonOptions) ?? throw new IOException("Empty resource frame.");
    }

    private static void WarmIdentity(Guid session, bool server)
    {
        var id = Rss.Identify(session, server);
        _ = JsonSerializer.Deserialize<Rss.Identity>(JsonSerializer.SerializeToUtf8Bytes(id, JsonOptions), JsonOptions);
    }

    private static void RelayBinding(Stream input, Stream observer, string profile, Guid session, long serverPid)
    {
        var server = ReadFrame<Rss.Identity>(input);
        if (server.Pid != serverPid || server.Session != session)
            throw new InvalidDataException("Resource peer changed before the Session check.");
        WriteFrame(observer, new Rss.Binding(profile, Rss.Identify(session, false), server));
    }

    private static async Task ObserveResourceAsync(Cell cell, string path)
    {
        var start = CreatePeerStart(Entry, cell.Profile);
        start.ArgumentList.Add("resource-client");
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot start resource client.");
        await RunWithPeerAsync(child, PeerWatchdog, async guard =>
        {
            var diagnostics = child.StandardError.ReadToEndAsync();
            using var input = child.StandardOutput.BaseStream;
            using var output = child.StandardInput.BaseStream;
            var initial = ReadFrame<Rss.Binding>(input);
            if (initial.Profile != cell.Profile || initial.Client.Pid != child.Id)
                throw new InvalidDataException("Unexpected resource client or profile.");
            guard.CancelAfter(PeerWatchdog);
            var ready = Stopwatch.GetTimestamp();
            // One dedicated blocking reader, independent of observation cadence.
            var markers = Task.Factory.StartNew(() => new Rss.Boundaries(ready, ReceiveInt(input), ReceiveInt(input),
                ReceiveInt(input), ReceiveInt(input)), guard.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var resources = Rss.Observe(initial, 10, 250, () => Ack(output), markers, () =>
            {
                Ack(output);
                return ReadFrame<Rss.Binding>(input);
            }, guard.Token);
            var rpc = ReadFrame<JsonElement>(input);
            await child.WaitForExitAsync(guard.Token).ConfigureAwait(false);
            if (child.ExitCode != 0)
                throw new InvalidOperationException("Resource client failed: " + await diagnostics.ConfigureAwait(false));
            guard.CancelAfter(Timeout.InfiniteTimeSpan);
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await JsonSerializer.SerializeAsync(file, new
            {
                schemaVersion = 1,
                featureProfile = cell.Profile,
                mode = "resource",
                instrumented = true,
                measure = "working-set-bytes",
                interpretation = "Per-process sampled lower bounds; paired sum is sequential, shared pages may count twice.",
                rpc,
                resources
            }, JsonOptions).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }
}
