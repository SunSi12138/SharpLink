using System.Runtime.Loader;

internal static partial class Matrix
{
    private static async Task<object> Replay(string pipe, SharpLinkNode server, Store service,
        RpcService<IMatrix> handle, CancellationToken ct)
    {
        await using var client = Client(pipe);
        await client.StartAsync(ct);
        await using (var guest = Client(pipe, true))
        {
            await guest.StartAsync(ct);
            await using var denied = await guest.OpenSessionAsync("out", ct);
            Check((await denied.ListSchemasAsync(ct)).Count == 0, "Unauthorized discovery.");
            await ExpectCode(denied.GetProxy<IMatrix>().ProductAsync(ct).AsTask(), SharpLinkErrorCode.NotFound);
            Check(service.Products == 0, "Unauthorized dispatch.");
        }

        var results = new Dictionary<string, object>();
        foreach (string backend in new[] { "static", "interpreted", "emit" })
        {
            await using var peer = await client.OpenSessionAsync("out", ct);
            var view = await SharpLinkDynamicClient.CreateAsync(peer, nameof(IMatrix), ct);
            var remote = server.Peers.Sessions.Single(p => p.IsActive);
            await view.PrepareAsync(TimeSpan.FromSeconds(5), ct);
            try
            {
                using var invalid = view.CreatePlan(DynamicExecutionPolicy.EmitRequired);
                throw new InvalidDataException("EmitRequired accepted a missing provider.");
            }
            catch (NotSupportedException e) when (e.Message.Contains("No Emit provider")) { }
            var next = new Store();
            var scope = new Scope(server, peer, remote, service, handle, next, ct);
            if (backend == "static")
                results.Add(backend, await Exercise(scope, Static(peer.GetProxy<IMatrix>()), null));
            else
            {
                var emitted = backend == "emit";
                using var plan = emitted
                    ? view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider())
                    : view.CreatePlan();
                var methods = new Methods(plan, emitted ? DynamicBackend.Emit : DynamicBackend.Interpreted);
                if (emitted)
                {
                    using var other = view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider());
                    var args = other.BindMethod(nameof(IMatrix.RowsAsync)).CreateArguments(1);
                    try
                    {
                        _ = methods.Rows.InvokeServerStreamingAsync(args, ct);
                        throw new InvalidDataException("Accepted an argument DTO from another plan.");
                    }
                    catch (SharpLinkException e) when (e.Code == SharpLinkErrorCode.InvalidArgument) { }
                    Check(service.Rows == 0, "Foreign arguments reached dispatch.");
                    results.Add(backend, await Exercise(scope, Emitted(methods), plan));
                }
                else results.Add(backend, await Exercise(scope, Interpreted(methods), plan));
            }
            service = next;
        }
        var disconnects = new List<string>();
        foreach (string backend in results.Keys)
        {
            await using var peer = await client.OpenSessionAsync("out", ct);
            var view = await SharpLinkDynamicClient.CreateAsync(peer, nameof(IMatrix), ct);
            using var plan = backend == "emit"
                ? view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider()) : view.CreatePlan();
            var remote = server.Peers.Sessions.Single(s => s.IsActive);
            if (backend == "static") await Disconnect(Static(peer.GetProxy<IMatrix>()));
            else if (backend == "emit") await Disconnect(Emitted(new Methods(plan, DynamicBackend.Emit)));
            else await Disconnect(Interpreted(new Methods(plan, DynamicBackend.Interpreted)));
            disconnects.Add(backend);

            async Task Disconnect<T, R, P>(Calls<T, R, P> calls)
            {
                int before = service.Rows;
                await using var reader = calls.Rows(3, ct).GetAsyncEnumerator(ct);
                Check(await reader.MoveNextAsync() && calls.ReadStock(reader.Current) == 0, "Missing disconnect prefix.");
                await peer.DisposeAsync();
                await ExpectCode(reader.MoveNextAsync().AsTask(), SharpLinkErrorCode.Unavailable);
                while (remote.IsActive || server.AdmissionSnapshot.Active != 0) await Task.Delay(1, ct);
                Check(peer.ReservedStreamBytes == 0 && remote.ReservedStreamBytes == 0 &&
                    service.Rows == before + 1, "Disconnect leaked credit or replayed.");
            }
        }
        return new { results, disconnects, unload = await Unload(client, ct) };
    }

    private static async Task ExpectCode(Task task, SharpLinkErrorCode code)
    {
        try { await task; }
        catch (SharpLinkException e) when (e.Code == code) { return; }
        throw new InvalidDataException($"Expected {code}.");
    }

    private sealed record Scope(SharpLinkNode Server, PeerSession Peer, PeerSession Remote, Store Current,
        RpcService<IMatrix> Handle, Store Next, CancellationToken Guard);

    private static async Task<object> Exercise<T, R, P>(Scope scope, Calls<T, R, P> calls, DynamicExecutionPlan? plan)
    {
        var (server, peer, remote, service, handle, next, ct) = scope;
        var traces = new List<string>();
        int joins = 0;
        async Task Drained(string name)
        {
            while (server.AdmissionSnapshot.Active != 0 || server.AdmissionSnapshot.Queued != 0 ||
                peer.ReservedStreamBytes != 0 || remote.ReservedStreamBytes != 0)
                await Task.Delay(1, ct);
            Check(service.Joins == joins && service.JoinExits == joins && peer.IsActive && remote.IsActive,
                $"{name}: unbalanced service, unexpected replay or session loss. {Counts(service)}");
            traces.Add(name);
        }

        Check(calls.ReadStock(await calls.Product(ct)) == null, "Incorrect nullable stock.");
        Check(await calls.Sum(calls.Items(1, 2), calls.Items(3, 4), ct) == 73, "Named inputs were reordered.");
        await calls.Post(calls.Items(6, 7), ct);
        Check(await service.Posted.Task.WaitAsync(ct) == 13, "OneWay did not reach the host.");
        await Drained("uploads");

        foreach (int count in new[] { 0, -1, -2 })
        {
            await using var reader = calls.Rows(count, ct).GetAsyncEnumerator(ct);
            if (count == -1) Check(await reader.MoveNextAsync() && calls.ReadStock(reader.Current) == 0, "Lost prefix.");
            var code = count == -2 ? SharpLinkErrorCode.ResourceExhausted : SharpLinkErrorCode.RemoteError;
            await ExpectCode(reader.MoveNextAsync().AsTask(), code);
            await Drained(count == 0 ? "fault-before" : count == -1 ? "fault-after" : "oversize");
        }

        var empty = calls.Join(calls.Items(), calls.Items(), ct);
        await using (var reader = empty.GetAsyncEnumerator(ct))
        {
            try
            {
                await using var duplicate = empty.GetAsyncEnumerator(ct);
                throw new InvalidDataException("Second consumer admitted.");
            }
            catch (InvalidOperationException e) when (e is not ObjectDisposedException) { }
            Check(service.Joins == 0, "Eager dispatch.");
            joins++;
            Check(!await reader.MoveNextAsync(), "Unexpected empty-stream output.");
        }
        await Drained("single-reader-empty");

        var earlyFault = new InvalidOperationException("Failed before any input.");
        async IAsyncEnumerable<T> FailFirst()
        {
            await Task.Yield();
            if (!ct.IsCancellationRequested) throw earlyFault;
            yield break;
        }
        joins++;
        await using (var reader = calls.Join(FailFirst(), calls.Items(), ct).GetAsyncEnumerator(ct))
        {
            try { _ = await reader.MoveNextAsync(); throw new InvalidDataException("Missing early fault."); }
            catch (InvalidOperationException e) when (ReferenceEquals(e, earlyFault)) { }
        }
        await Drained("producer-before");

        foreach (var mode in new[] { "half-close", "producer-fault", "cancel", "dispose" })
        {
            joins++;
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var started = Signal();
            var release = Signal();
            var sent = Signal();
            var exited = Signal();
            int pulls = 0, exits = 0;
            var fault = new InvalidOperationException("Intentional producer failure.");
            async IAsyncEnumerable<T> Right([EnumeratorCancellation] CancellationToken token = default)
            {
                started.SetResult();
                try
                {
                    await release.Task.WaitAsync(token);
                    if (mode == "producer-fault") throw fault;
                    Interlocked.Increment(ref pulls);
                    sent.SetResult();
                    yield return calls.Encode(8);
                    Interlocked.Increment(ref pulls);
                    yield return calls.Encode(9);
                }
                finally
                {
                    Interlocked.Increment(ref exits);
                    exited.SetResult();
                }
            }

            var output = calls.Join(calls.Items(3, 4), Right(), cancel.Token);
            await using var reader = output.GetAsyncEnumerator(cancel.Token);
            Check(await reader.MoveNextAsync() && calls.Decode(reader.Current) == 7, "Wrong join prefix.");
            await started.Task.WaitAsync(ct);
            if (mode == "dispose")
            {
                await Task.WhenAll(reader.DisposeAsync().AsTask(), reader.DisposeAsync().AsTask());
            }
            else if (mode == "half-close")
            {
                release.SetResult();
                await sent.Task.WaitAsync(ct);
                // A second completed call supplies a progress barrier without sleeping.
                Check(calls.ReadStock(await calls.Product(ct)) == null && pulls == 1, "Unbounded prefetch.");
                foreach (int n in new[] { -8, -9 })
                    Check(await reader.MoveNextAsync() && calls.Decode(reader.Current) == n, "Lost or reordered input.");
                Check(!await reader.MoveNextAsync() && pulls == 2, "Unexpected duplex tail.");
            }
            else
            {
                var move = reader.MoveNextAsync().AsTask();
                if (mode == "producer-fault")
                {
                    release.SetResult();
                    try { _ = await move; throw new InvalidDataException("Producer fault became success."); }
                    catch (InvalidOperationException e) when (ReferenceEquals(e, fault)) { }
                }
                else
                {
                    await cancel.CancelAsync();
                    try { _ = await move; throw new InvalidDataException("Missing cancellation."); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                }
            }
            await exited.Task.WaitAsync(ct);
            Check(exits == 1, "Wrong producer exit count.");
            await Drained(mode);
        }

        joins++;
        var creditRace = await CreditRace(scope, calls, cancelFirst: false);
        await Drained("credit-race");
        joins++;
        var cancelBeforeCredit = await CreditRace(scope, calls, cancelFirst: true);
        await Drained("cancel-before-credit");

        await using (var reader = calls.Rows(3, ct).GetAsyncEnumerator(ct))
        {
            Check(await reader.MoveNextAsync() && calls.ReadStock(reader.Current) == 0, "Missing old generation.");
            var receipt = await handle.ReplaceServiceAsync(next, cancellationToken: ct);
            Check(receipt.Retirement.RemainingStreams != 0 && !receipt.Retirement.ReferencesReleased,
                "Premature generation retirement.");
            plan?.Dispose();
            foreach (int n in new[] { 1, 2 })
                Check(await reader.MoveNextAsync() && calls.ReadStock(reader.Current) == n, "Truncated retired reader.");
            Check(!await reader.MoveNextAsync(), "Unexpected generation tail.");
            await receipt.Retirement.WaitAsync(ct);
            Check(receipt.Retirement.ReferencesReleased && receipt.Retirement.RemainingCalls == 0 &&
                receipt.Retirement.RemainingStreams == 0 && next.Rows == 0, "Leaked or rebound generation.");
        }
        await Drained("retire");
        Check(service.Products == 2 && service.Rows == 4 && service.Sums == 1 && service.Posts == 1,
            $"Unexpected dispatch counts: {Counts(service)}");
        var admission = server.AdmissionSnapshot;
        return new
        {
            traces, creditRace, cancelBeforeCredit, counts = Counts(service),
            admission.Active, admission.Queued, peer.ReservedStreamBytes, remoteBytes = remote.ReservedStreamBytes
        };
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed record Probe(WeakReference Type, WeakReference Assembly, WeakReference Context, Task Unloading);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<Probe> Generation(SharpLinkDynamicClient view, CancellationToken ct)
    {
        using var plan = view.CreatePlan(DynamicExecutionPolicy.EmitRequired, new SharpLinkEmitProvider());
        var methods = new Methods(plan, DynamicBackend.Emit);
        var type = methods.Product.GetValueType(methods.Product.Schema.ResponseTypeIndex);
        var context = AssemblyLoadContext.GetLoadContext(type.Assembly)!;
        Check(context.IsCollectible && type.Assembly.IsCollectible, "Permanent emitted assembly.");
        var unload = Signal();
        context.Unloading += _ => unload.SetResult();
        var probe = new Probe(new(type), new(type.Assembly), new(context), unload.Task);
        var calls = Emitted(methods);
        await using var reader = calls.Rows(2, ct).GetAsyncEnumerator(ct);
        Check(await reader.MoveNextAsync() && calls.ReadStock(reader.Current) == 0, "Missing first DTO.");
        plan.Dispose();
        Check(!unload.Task.IsCompleted, "Active stream did not pin the plan.");
        Check(await reader.MoveNextAsync() && calls.ReadStock(reader.Current) == 1 && !await reader.MoveNextAsync(),
            "Closed plan lost the admitted reader.");
        return probe;
    }

    private static async Task<object> Unload(SharpLinkNode client, CancellationToken ct)
    {
        await using var session = await client.OpenSessionAsync("out", ct);
        var view = await SharpLinkDynamicClient.CreateAsync(session, nameof(IMatrix), ct);
        var probes = new List<Probe>();
        for (int i = 0; i < 8; i++) probes.Add(await Generation(view, ct));
        await Task.WhenAll(probes.Select(p => p.Unloading)).WaitAsync(ct);
        int cycles = 0;
        while (cycles < 20 && probes.Any(p => p.Type.IsAlive || p.Assembly.IsAlive || p.Context.IsAlive))
        {
            await Task.Delay(10, ct);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            cycles++;
        }
        int types = probes.Count(p => p.Type.IsAlive), assemblies = probes.Count(p => p.Assembly.IsAlive);
        int contexts = probes.Count(p => p.Context.IsAlive);
        Check(types + assemblies + contexts == 0, $"Live types={types}, assemblies={assemblies}, contexts={contexts}.");
        GC.KeepAlive(view);
        return new { generations = probes.Count, cycles, types, assemblies, contexts };
    }
}
