namespace SharpLink.IntegrationTests;

public partial class InterceptorIntegrationTests
{
    [Test]
    [NotInParallel]
    public async Task DetailedMapperShouldReplyAndRetainConnectionWhenMessageThrows()
    {
        // Use an existing singleton and an ordinary scalar method without
        // metadata, authentication or context parameters so dispatch can omit the snapshot.
        var failure = new UnreadableMessageException();
        await using var harness = await InterceptorHarness.CreateAsync(enableDetailedErrors: true,
            serviceOverride: new InterceptorTestService { UnaryFailure = failure });
        Ensure(harness.Client.GetVersionConnections().Single().TryGetConnection(out var original),
            "the prepared proxy has a connection");

        var error = await CaptureSharpLinkException(harness.Service.FailAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Ensure(failure.Reads > 0 && error.Code == SharpLinkErrorCode.Internal,
            "a throwing detail accessor must still produce a structured fallback");
        Ensure(await harness.Service.DescribeNumberAsync(41).AsTask().WaitAsync(TimeSpan.FromSeconds(5)) == 42 &&
            harness.Client.GetVersionConnections().Single().TryGetConnection(out var current) &&
            ReferenceEquals(original, current), "the next call must reuse the same physical connection");
    }

    private sealed class UnreadableMessageException : Exception
    {
        private int _reads;
        internal int Reads => Volatile.Read(ref _reads);

        public override string Message
        {
            get
            {
                Interlocked.Increment(ref _reads);
                throw new InvalidOperationException("service details unavailable");
            }
        }
    }
}
