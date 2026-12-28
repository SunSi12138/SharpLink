namespace SharpLink.IntegrationTests;

public sealed partial class GlobalUnaryInterceptorTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NullGeneratedInputsFailBeforePublicationOrSiblingEnumeration(bool interceptItems)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = guard.Token;
        var sb = SharpLinkServerBuilder.Create().ReplaceService<ITypedShapeProbe>(new TypedShapeProbe());
        var cb = SharpLinkClientBuilder.Create().DisableRequestTimeout();
        if (interceptItems)
            cb.AddInterceptor(SharpLinkInterceptorRegistration.RequestMessages<int>(
                new ExactRequest<int>(static item => item).OnRequest));
        ConnectTransports(sb, cb, sharedMemory: false);
        await using var server = (SharpLinkServer)sb.Build();
        await using var client = cb.Build();
        await server.StartAsync(ct);
        await client.ConnectAsync(ct);
        var rpc = await client.PrepareTestServiceAsync<ITypedShapeProbe>();
        var peer = ServerRegistryTestAccessor.ActiveConnections(server).Values.Single();
        Check(await rpc.EchoAsync(1, ct) == 1, "establish the initial request on the prepared connection");
        var before = peer.LastAcceptedRequestId;

        // Start outside the exception observer. A synchronous argument throw would change the proxy API.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upload = rpc.UploadAsync(0, HeldInput(), null!, default).AsTask();
        try
        {
            await Task.WhenAny(entered.Task, upload).WaitAsync(ct);
            Check(!entered.Task.IsCompleted, "a missing second input must not start the first producer");
        }
        finally
        {
            release.TrySetResult();
            await ExpectNullAsync(upload);
        }

        await ExpectNullAsync(rpc.UploadSingleAsync(0, null!, default).AsTask());
        await ExpectNullAsync(rpc.TellInputAsync(0, null!).AsTask());
        var duplex = rpc.DuplexAsync(0, null!, default);
        await using (var reader = duplex.GetAsyncEnumerator())
            await ExpectNullAsync(reader.MoveNextAsync().AsTask());
        var claimed = false;
        try { _ = duplex.GetAsyncEnumerator(); }
        catch (InvalidOperationException) { claimed = true; }
        Check(claimed, "a failed duplex invocation cannot be enumerated twice");

        using var cancellation = new CancellationTokenSource();
        var canceled = rpc.DuplexAsync(0, null!, cancellation.Token);
        cancellation.Cancel();
        await using (var reader = canceled.GetAsyncEnumerator())
        {
            var move = reader.MoveNextAsync();
            try
            {
                await move;
                throw new InvalidOperationException("expected cancellation on the first move");
            }
            catch (OperationCanceledException error) when (error.CancellationToken == cancellation.Token) { }
        }

        // A completed response fences the same connection's request sequence without a timing window.
        Check(await rpc.UploadAsync(1, Items(2), Items("abc"), ct) == 6 &&
            (before & 1) == 1 && peer.LastAcceptedRequestId == before + 2, "invalid calls must not allocate or publish a request");

        async IAsyncEnumerable<int> HeldInput()
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            yield break;
        }

        async Task ExpectNullAsync(Task call)
        {
            try
            {
                await call.WaitAsync(ct);
                throw new InvalidOperationException("expected a null input failure");
            }
            catch (ArgumentNullException) { }
        }
    }
}
