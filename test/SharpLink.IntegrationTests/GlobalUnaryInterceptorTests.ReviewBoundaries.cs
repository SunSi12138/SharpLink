namespace SharpLink.IntegrationTests;

public sealed partial class GlobalUnaryInterceptorTests
{
    [Test]
    [NotInParallel]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NonmatchingPoliciesDoNotConstructExplicitRequestsOrSuppressMessageHooks(bool sharedMemory)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        ProjectionOperands.Reset();
        var wrongRequest = SharpLinkInterceptorRegistration.Request<string>(new ExactRequest<string>(
            static _ => throw new InvalidOperationException("a string request policy must not run")).OnRequest);
        var wrongResponse = SharpLinkInterceptorRegistration.Response<string>(new ExactResponse<string>(
            static _ => throw new InvalidOperationException("a string response policy must not run")).OnResponse);
        var clientMessages = new ExactResponse<int>(static x => x + 1);
        var serverMessages = new ExactResponse<int>(static x => x * 2);
        var cb = SharpLinkClientBuilder.Create().DisableRequestTimeout()
            .AddInterceptor(wrongRequest).AddInterceptor(wrongResponse)
            .AddInterceptor(SharpLinkInterceptorRegistration.ResponseMessages<int>(clientMessages.OnResponse));
        var sb = SharpLinkServerBuilder.Create().ReplaceService<IProjectionProbe>(new ProjectionProbe())
            .AddInterceptor(wrongRequest).AddInterceptor(wrongResponse)
            .AddInterceptor(SharpLinkInterceptorRegistration.ResponseMessages<int>(serverMessages.OnResponse));
        ConnectTransports(sb, cb, sharedMemory);
        await using var server = sb.Build();
        await using var client = cb.Build();
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var proxy = client.CreateProxy<IProjectionProbe>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);

        // Negative x is legal on the wire. Only the explicitly chosen projection would throw.
        Check(await proxy.Service.AddAsync(-7, 12, guard.Token) == 5, "unmatched Unary policies leave the wire request alone");
        var stream = await ReadItemsAsync(proxy.Service.WatchAsync(-7, 12, guard.Token), guard.Token);
        Check(stream.SequenceEqual([11]) && clientMessages.Hits == 1 && serverMessages.Hits == 1,
            "unmatched whole-call policies leave the request alone without skipping actual message hooks");
        Check(ProjectionOperands.Created == 0 && ProjectionOperands.MemberReads == 0,
            "neither endpoint constructs or reads a projection for nonmatching policies");

        var match = SharpLinkInterceptorRegistration.Request<ProjectionOperands>(new ExactRequest<ProjectionOperands>(static x => x).OnRequest);
        ((ISharpLinkTypedInterceptorRegistryProvider)client).TypedInterceptors.Add(match);
        ((ISharpLinkTypedInterceptorRegistryProvider)server).TypedInterceptors.Add(match);
        Check(await proxy.Service.AddAsync(7, 12, guard.Token) == 19 &&
              ProjectionOperands.Created == 2 && ProjectionOperands.MemberReads == 4,
            "a matching route still constructs its declared type and reads each replacement member on both endpoints");
    }

    [Test]
    [NotInParallel]
    public async Task MessageHooksDoNotReadmitAnAcceptedStreamWhenCredentialsExpire()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var identity = new TaskCompletionSource<SharpLinkAuthenticationContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new TypedShapeProbe { HoldSecondDownload = true };
        var items = new ExactResponse<int>(static x => x + 100);
        var sb = SharpLinkServerBuilder.Create().RequireAuthentication().ReplaceService<ITypedShapeProbe>(probe)
            .UseAuthenticator(SharpLinkAuthenticator.CreateServer((_, _) =>
            {
                var authenticated = new SharpLinkAuthenticationContext("typed-stream", expiresAt: DateTimeOffset.UtcNow.AddSeconds(5));
                identity.TrySetResult(authenticated);
                return ValueTask.FromResult(SharpLinkAuthenticationResult.Authenticate(authenticated));
            }))
            .AddInterceptor(SharpLinkInterceptorRegistration.ResponseMessages<int>(items.OnResponse));
        var cb = SharpLinkClientBuilder.Create().DisableRequestTimeout().UseAuthenticator(SharpLinkAuthenticator.CreateClient(
            static _ => ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[] { 1 })));
        ConnectTransports(sb, cb, sharedMemory: false);
        await using var server = sb.Build();
        await using var client = cb.Build();
        await server.StartAsync(guard.Token);
        await client.ConnectAsync(guard.Token);
        var proxy = client.CreateProxy<ITypedShapeProbe>();
        await proxy.PrepareAsync(TimeSpan.FromSeconds(5), guard.Token);
        var credential = await identity.Task.WaitAsync(guard.Token);

        await using var reader = proxy.Service.DownloadAsync(50, 2, guard.Token).GetAsyncEnumerator();
        try
        {
            Check(await reader.MoveNextAsync() && reader.Current == 150 && !credential.IsExpired(),
                "the old stream was admitted while the credential was valid");
            await probe.SecondDownloadEntered.Task.WaitAsync(guard.Token);

            while (!credential.IsExpired())
            {
                var delay = credential.ExpiresAt!.Value - DateTimeOffset.UtcNow;
                await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.FromMilliseconds(1), guard.Token);
            }
            try
            {
                _ = await proxy.Service.EchoAsync(3, guard.Token);
                throw new InvalidOperationException("a new RPC must not admit an expired credential");
            }
            catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.AuthenticationExpired) { }
        }
        finally { probe.ReleaseDownload.TrySetResult(); }

        Check(await reader.MoveNextAsync() && reader.Current == 151 && !await reader.MoveNextAsync() && items.Hits == 2,
            "both messages of the accepted stream reach the hook and drain; messages are not new calls");
    }
}

public readonly struct ProjectionOperands
{
    private readonly int _x;
    private readonly int _y;
    private static int s_created;
    private static int s_memberReads;

    public ProjectionOperands(int x, int y)
    {
        Interlocked.Increment(ref s_created);
        if (x < 0)
            throw new InvalidOperationException("negative x is valid on the wire but not in this user projection");
        (_x, _y) = (x, y);
    }

    public int X { get { Interlocked.Increment(ref s_memberReads); return _x; } }
    public int Y { get { Interlocked.Increment(ref s_memberReads); return _y; } }
    internal static int Created => Volatile.Read(ref s_created);
    internal static int MemberReads => Volatile.Read(ref s_memberReads);
    internal static void Reset()
    {
        Volatile.Write(ref s_created, 0);
        Volatile.Write(ref s_memberReads, 0);
    }
}

[RpcContract]
public interface IProjectionProbe : IService
{
    [RpcRequest(typeof(ProjectionOperands))]
    ValueTask<int> AddAsync(int x, int y, CancellationToken cancellationToken);

    [RpcRequest(typeof(ProjectionOperands))]
    IAsyncEnumerable<int> WatchAsync(int x, int y, CancellationToken cancellationToken);
}

[RpcService]
public sealed class ProjectionProbe : IProjectionProbe
{
    public ValueTask<int> AddAsync(int x, int y, CancellationToken cancellationToken) => ValueTask.FromResult(x + y);

    public async IAsyncEnumerable<int> WatchAsync(int x, int y,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        yield return x + y;
    }
}
