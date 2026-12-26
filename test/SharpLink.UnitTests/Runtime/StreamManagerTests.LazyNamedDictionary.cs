using System;
using System.Buffers;
using System.Reflection;
using System.Threading.Tasks;

namespace SharpLink.UnitTests.Runtime;

// These run against the shipping (non-resolved, non-B3) request router.
// The private field is inspected only to prove the allocation boundary;
// all routing and cleanup calls below use StreamManager's real API.
public partial class StreamManagerTests
{
    [Test]
    public async Task DefaultOnlyRouteMustNeverMaterializeNamedDictionary()
    {
        var manager = new StreamManager();
        var dispatcher = new RecordingDispatcher();
        manager.Register(7001, 0, dispatcher);
        var routes = NamedDictionaryRoutes(manager, 7001);
        NamedDictionaryEnsure(!NamedDictionaryExists(routes),
            "registering stream 0 unexpectedly allocated named-route storage");
        await manager.DispatchChunkAsync(7001, 0, new ReadOnlySequence<byte>(new byte[] { 1 }));
        NamedDictionaryEnsure(dispatcher.DispatchCount == 1, "default stream failed to dispatch");
        manager.Unregister(7001, 0);
        NamedDictionaryEnsure(!NamedDictionaryExists(routes),
            "removing a default stream materialized named-route storage");
        manager.AssertAccountingInvariant();
    }

    [Test]
    public async Task MissingNamedRouteOperationsMustNotMaterializeTheDictionary()
    {
        var manager = new StreamManager();
        manager.Register(7002, 0, new RecordingDispatcher());
        var routes = NamedDictionaryRoutes(manager, 7002);
        await manager.DispatchChunkAsync(7002, 7, new ReadOnlySequence<byte>(new byte[] { 2 }));
        manager.Unregister(7002, 7);
        manager.CompleteStream(7002, 7, exception: null);
        manager.CompletePeerStream(7002, 7, exception: null);
        NamedDictionaryEnsure(!NamedDictionaryExists(routes),
            "a missing named route allocated a dictionary");
        manager.CompleteRequestStreams(7002, null);
        NamedDictionaryEnsure(!NamedDictionaryExists(routes),
            "default-only request cleanup allocated named-route storage");
        manager.AssertAccountingInvariant();
    }

    [Test]
    public async Task FirstInputRouteStaysInlineAndKeepsItsIdentityWhenPromoted()
    {
        var manager = new StreamManager();
        var defaultStream = new RecordingDispatcher();
        var first = new RecordingDispatcher();
        var second = new RecordingDispatcher();
        var sibling = new RecordingDispatcher();
        manager.Register(7003, 0, defaultStream);
        var routes = NamedDictionaryRoutes(manager, 7003);
        NamedDictionaryEnsure(!NamedDictionaryExists(routes), "pre-named registry was not lazy");
        manager.Register(7003, 1, first);
        NamedDictionaryEnsure(!NamedDictionaryExists(routes), "a single generated input created a dictionary");
        manager.Register(7003, 2, second);
        NamedDictionaryEnsure(!NamedDictionaryExists(routes), "two generated inputs created a dictionary");
        await manager.DispatchChunkAsync(7003, 1, new ReadOnlySequence<byte>(new byte[] { 1 }));
        await manager.DispatchChunkAsync(7003, 2, new ReadOnlySequence<byte>(new byte[] { 2 }));
        manager.Register(7003, 7, sibling);
        NamedDictionaryEnsure(NamedDictionaryExists(routes), "a third or non-contiguous named route did not create its map");
        await manager.DispatchChunkAsync(7003, 1, new ReadOnlySequence<byte>(new byte[] { 1 }));
        await manager.DispatchChunkAsync(7003, 2, new ReadOnlySequence<byte>(new byte[] { 2 }));
        await manager.DispatchChunkAsync(7003, 7, new ReadOnlySequence<byte>(new byte[] { 7 }));
        await manager.DispatchChunkAsync(7003, 0, new ReadOnlySequence<byte>(new byte[] { 0 }));
        NamedDictionaryEnsure(
            first.DispatchCount == 2 && second.DispatchCount == 2 &&
            sibling.DispatchCount == 1 && defaultStream.DispatchCount == 1,
            "promotion changed a default or named route identity");
        manager.Unregister(7003, 7);
        manager.Unregister(7003, 2);
        manager.Unregister(7003, 1);
        manager.Unregister(7003, 0);
        manager.AssertAccountingInvariant();
    }

    [Test]
    public async Task GeneratedInputPairKeepsBothRoutesThroughRemovalAndPromotion()
    {
        foreach (ushort removed in new ushort[] { 1, 2 })
        {
            const long requestId = 7007;
            var manager = new StreamManager();
            var inputs = new[] { new RecordingDispatcher(), new RecordingDispatcher() };
            manager.Register(requestId, 1, inputs[0]);
            manager.Register(requestId, 2, inputs[1]);
            var routes = NamedDictionaryRoutes(manager, requestId);
            NamedDictionaryEnsure(!NamedDictionaryExists(routes), "the generated input pair allocated a map");

            var original = inputs[removed - 1];
            manager.CompleteStream(requestId, removed, null);
            await manager.DispatchChunkAsync(requestId, removed, default);
            NamedDictionaryEnsure(manager.DroppedStreamFrames == 1 && original.CompleteCount == 1 &&
                manager.ActiveStreamCount == 1, "removing one input changed the other route");
            var sibling = (ushort)(3 - removed);
            await manager.DispatchChunkAsync(requestId, sibling, default);
            inputs[removed - 1] = new RecordingDispatcher();
            manager.Register(requestId, removed, inputs[removed - 1]);
            NamedDictionaryEnsure(!NamedDictionaryExists(routes), "replacing an input allocated a map");

            var third = new RecordingDispatcher();
            manager.Register(requestId, 3, third);
            NamedDictionaryEnsure(NamedDictionaryExists(routes), "third input did not promote the pair");
            await manager.DispatchChunkAsync(requestId, removed, default);
            await manager.DispatchChunkAsync(requestId, sibling, default);
            await manager.DispatchChunkAsync(requestId, 3, default);
            manager.CompleteRequestStreams(requestId, null);
            NamedDictionaryEnsure(inputs[removed - 1].DispatchCount == 1 && inputs[sibling - 1].DispatchCount == 2 &&
                third.DispatchCount == 1 && original.DispatchCount == 0 && original.CompleteCount == 1 &&
                inputs[0].CompleteCount == 1 && inputs[1].CompleteCount == 1 && third.CompleteCount == 1 &&
                manager.ActiveStreamCount == 0, "map promotion lost or resurrected a route");
        }
    }

    [Test]
    public async Task InputPairDrainRetiresOnlyRemainingEntriesAlongsideDefault()
    {
        foreach (var terminate in new[] { false, true })
        {
            var manager = new StreamManager();
            var output = new RecordingDispatcher();
            var first = new RecordingDispatcher();
            var second = new RecordingDispatcher();
            manager.Register(7008, 0, output);
            manager.Register(7008, 2, second);
            var routes = NamedDictionaryRoutes(manager, 7008);
            await manager.DispatchChunkAsync(7008, 1, default);
            await manager.DispatchChunkAsync(7008, 2, default);
            NamedDictionaryEnsure(second.DispatchCount == 1 && manager.DroppedStreamFrames == 1 &&
                !NamedDictionaryExists(routes), "the second input alone must not occupy the first slot");
            manager.Register(7008, 1, first);
            await manager.DispatchChunkAsync(7008, 1, default);
            manager.Unregister(7008, 1);
            await manager.DispatchChunkAsync(7008, 1, default);
            await manager.DispatchChunkAsync(7008, 2, default);
            NamedDictionaryEnsure(first.DispatchCount == 1 && second.DispatchCount == 2 &&
                manager.DroppedStreamFrames == 2 && !NamedDictionaryExists(routes),
                "reverse input registration or removal changed the surviving second route");
            if (terminate)
                manager.CompleteAll(null);
            else
                await manager.CompleteRequestStreamsAfterDispatchesAsync(7008, null);
            NamedDictionaryEnsure(first.CompleteCount == 0 && second.CompleteCount == 1 &&
                output.CompleteCount == 1 && manager.ActiveStreamCount == 0,
                "request drain did not preserve the surviving second input and default output");
        }
    }

    [Test]
    public void DefaultOnlyCompleteAllMustNotAllocateNamedDictionary()
    {
        var manager = new StreamManager();
        var first = new RecordingDispatcher();
        var second = new RecordingDispatcher();
        manager.Register(7004, 0, first);
        manager.Register(7005, 0, second);
        var firstRoutes = NamedDictionaryRoutes(manager, 7004);
        var secondRoutes = NamedDictionaryRoutes(manager, 7005);
        manager.CompleteAll(new OperationCanceledException("connection terminated"));
        NamedDictionaryEnsure(!NamedDictionaryExists(firstRoutes) && !NamedDictionaryExists(secondRoutes),
            "default-only CompleteAll created a named-route map");
        NamedDictionaryEnsure(first.CompleteCount == 1 && second.CompleteCount == 1,
            "default-only CompleteAll did not complete both streams");
        manager.AssertAccountingInvariant();
    }

    [Test]
    public async Task NamedRouteCleanupMustLeaveDefaultRouteLive()
    {
        var manager = new StreamManager();
        var defaultStream = new RecordingDispatcher();
        var named = new RecordingDispatcher();
        manager.Register(7006, 0, defaultStream);
        manager.Register(7006, 8, named);
        manager.CompleteStream(7006, 8, new OperationCanceledException("named route closed"));
        await manager.DispatchChunkAsync(7006, 0, new ReadOnlySequence<byte>(new byte[] { 1 }));
        NamedDictionaryEnsure(defaultStream.DispatchCount == 1 &&
            named.CompleteCount == 1 && named.DispatchCount == 0,
            "named cleanup damaged the default route");
        manager.Unregister(7006, 0);
        manager.AssertAccountingInvariant();
    }

    [Test]
    public async Task ConcurrentDefaultAndNamedRegistrationMustPreserveBothRoutes()
    {
        for (var round = 0; round < 64; round++)
        {
            var manager = new StreamManager();
            var defaultStream = new RecordingDispatcher();
            var named = new RecordingDispatcher();
            await Task.WhenAll(
                Task.Run(() => manager.Register(9000 + round, 0, defaultStream)),
                Task.Run(() => manager.Register(9000 + round, 7, named)));
            NamedDictionaryEnsure(manager.ActiveStreamCount == 2 &&
                NamedDictionaryExists(NamedDictionaryRoutes(manager, 9000 + round)),
                "parallel default/named registration lost a route or the named map");
            await manager.DispatchChunkAsync(9000 + round, 0, new ReadOnlySequence<byte>(new byte[] { 0 }));
            await manager.DispatchChunkAsync(9000 + round, 7, new ReadOnlySequence<byte>(new byte[] { 7 }));
            NamedDictionaryEnsure(defaultStream.DispatchCount == 1 && named.DispatchCount == 1,
                "parallel registration changed stream identity");
            manager.CompleteAll(exception: null);
            manager.AssertAccountingInvariant();
        }
    }

    private static object NamedDictionaryRoutes(StreamManager manager, long requestId)
    {
        var field = typeof(StreamManager).GetField(
            "_dispatchersByRequestId", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var map = field.GetValue(manager) ??
            throw new InvalidOperationException("The request-id route map was not initialized.");
        var get = map.GetType().GetMethod("TryGetValue",
            BindingFlags.Instance | BindingFlags.Public)!;
        object?[] args = [requestId, null];
        var found = (bool)get.Invoke(map, args)!;
        if (!found || args[1] is null)
            throw new InvalidOperationException("Cannot inspect an existing request route.");
        return args[1]!;
    }

    private static bool NamedDictionaryExists(object routes)
    {
        var field = routes.GetType().GetField(
            "_namedRoutes", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return field.GetValue(routes) is System.Collections.IDictionary;
    }

    private static void NamedDictionaryEnsure(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
