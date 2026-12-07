using System.Threading;

namespace SharpLink.UnitTests.Server;

public sealed class SharpLinkCallContextScopeTests
{
    [Test]
    public void LoggedUnaryScopeShouldRestoreOnlyItsOwnAmbientState()
    {
        var initial = ExecutionContext.Capture()!;
        var outer = new SharpLinkCallContextSnapshot("outer", authentication: null);
        var inner = new SharpLinkCallContextSnapshot("inner", authentication: null);
        var transitions = 0;
        var marker = new AsyncLocal<string?>(change =>
        {
            if (change.ThreadContextChanged)
                transitions++;
        });

        try
        {
            using var outerScope = SharpLinkCallContext.Push(outer);
            marker.Value = "request";
            var parent = ExecutionContext.Capture();
            ExecutionContext installed;
            using (SharpLinkCallContext.PushDirectUnary(inner, restoreRequestLogParent: true))
            {
                Require(ReferenceEquals(SharpLinkCallContext.Current, inner) && marker.Value == "request",
                    "the user sees both the call snapshot and the outer marker");
                installed = ExecutionContext.Capture()!;
            }

            Require(ReferenceEquals(ExecutionContext.Capture(), parent) &&
                    ReferenceEquals(SharpLinkCallContext.Current, outer), "an unchanged scope restores the exact parent");
            ExecutionContext.Run(installed, static expected =>
                Require(ReferenceEquals(SharpLinkCallContext.Current, expected),
                    "a continuation that captured the call still sees its original snapshot"), inner);

            using (SharpLinkCallContext.PushDirectUnary(inner, restoreRequestLogParent: true))
                marker.Value = "handler";
            Require(marker.Value == "handler" && ReferenceEquals(SharpLinkCallContext.Current, outer) && transitions == 0,
                "popping the call does not erase or signal unrelated AsyncLocal values");

            using (ExecutionContext.SuppressFlow())
            {
                using (SharpLinkCallContext.PushDirectUnary(inner, restoreRequestLogParent: true))
                    Require(ExecutionContext.IsFlowSuppressed() && ReferenceEquals(SharpLinkCallContext.Current, inner),
                        "a suppressed scope still exposes the call without enabling flow");
                Require(ExecutionContext.IsFlowSuppressed() && ReferenceEquals(SharpLinkCallContext.Current, outer),
                    "popping a suppressed scope does not enable flow");
            }
        }
        finally
        {
            ExecutionContext.Restore(initial);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
