namespace SharpLink.UnitTests.Protocol;

public class ProtocolV2TimeBudgetCompatibilityTests
{
    [Test]
    public void PreTimeBudgetProtocolShouldBeRejectedAtFraming()
    {
        var frame = ProtocolV2ErrorCompatibilityTests.LegacyHandshake(ProtocolV2FrameType.HandshakeRequest, 3);
        var buffer = new ReadOnlySequence<byte>(frame);
        var failure = CaptureException(() => ProtocolV3FrameParser.TryReadFrame(ref buffer, new(), out _, out _));
        Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.Unimplemented },
            "minor 3 must be rejected instead of negotiating an absolute-deadline wire shape");
    }

    [Test]
    public void ClientShouldRejectServerResponseBelowTimeBudgetBoundary()
    {
        var frame = ProtocolV2ErrorCompatibilityTests.LegacyHandshake(ProtocolV2FrameType.HandshakeResponse, 3);
        var buffer = new ReadOnlySequence<byte>(frame);
        var failure = CaptureException(() => ProtocolV3FrameParser.TryReadFrame(ref buffer, new(), out _, out _));
        Ensure(failure is SharpLinkException { Code: SharpLinkErrorCode.Unimplemented },
            "client must reject a server that selects the legacy absolute-deadline minor");
    }

    private static Exception? CaptureException(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}
