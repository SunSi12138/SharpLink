using SharpLink.Client;

namespace SharpLink.UnitTests.Runtime;

public sealed class PendingGoAwayTests
{
    [Test]
    public async Task BoundFiltersInlineAndPagedCallsAndSurvivesLateRegistration()
    {
        using var table = PendingRequestTableTestFixture.Create(capacity: 8);
        var first = table.Rent<int>(out var accepted).AsValueTask().AsTask();
        var second = table.Rent<int>(out _).AsValueTask().AsTask();
        var health = table.Rent(Int32Codec.Instance, PendingCallKind.Health, default,
            CancellationToken.None, out var healthId).AsValueTask().AsTask();
        var error = new SharpLinkException(SharpLinkErrorCode.Unavailable, "draining");
        table.ApplyGoAway(unchecked((ulong)accepted), error);
        await ExpectRejectionAsync(second);
        await ExpectRejectionAsync(table.Rent<int>(out _).AsValueTask().AsTask());
        if (first.IsCompleted || health.IsCompleted || table.Count != 2)
            throw new InvalidOperationException("A request below the bound or a health check was discarded.");
        try
        {
            table.ApplyGoAway(unchecked((ulong)accepted + 2), error);
            throw new InvalidOperationException("A second GoAway enlarged the bound.");
        }
        catch (SharpLinkException violation) when (violation.Code == SharpLinkErrorCode.ProtocolViolation) { }
        table.ApplyGoAway(0, error);
        await ExpectRejectionAsync(first);
        table.DispatchError(healthId, error);
        await ExpectRejectionAsync(health);
        if (table.Count != 0)
            throw new InvalidOperationException("A retired call still owns pending capacity.");
    }

    private static async Task ExpectRejectionAsync(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (SharpLinkException error) when (error.Code == SharpLinkErrorCode.Unavailable) { return; }
        throw new InvalidOperationException("Expected GoAway rejection.");
    }
}
