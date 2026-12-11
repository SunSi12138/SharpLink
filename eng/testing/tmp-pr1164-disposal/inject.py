import sys
from pathlib import Path

root = Path(sys.argv[1])
src = root / "src/SharpLink.Server/SharpLinkServer.CallTracking.cs"
tests = root / "test/SharpLink.IntegrationTests/ServiceLifetimeIntegrationTests.cs"
snippet = Path(sys.argv[2]).read_text()

def unique(text, old, new):
    assert text.count(old) == 1, old
    return text.replace(old, new)

text = src.read_text()
start = text.index("    private ServerCallCancellationState EnsureTrackedCallState(")
text = text[:start] + "    internal static Action? TemporaryTrackingFailure;\n    internal static Action? TemporaryPostPublicationTrackingFailure;\n\n" + unique(
    text[start:],
    "        if (callState is not null)\n            return callState;\n",
    "        if (callState is not null)\n            return callState;\n\n"
    "        Interlocked.Exchange(ref TemporaryTrackingFailure, null)?.Invoke();\n",
)
text = unique(text,
    "            requestCancellationMap.Set(requestId, callState);\n            connection.DeadlineScheduler.Register(callState);",
    "            requestCancellationMap.Set(requestId, callState);\n"
    "            Interlocked.Exchange(ref TemporaryPostPublicationTrackingFailure, null)?.Invoke();\n"
    "            connection.DeadlineScheduler.Register(callState);")
src.write_text(text)

text = tests.read_text()
text = unique(text, "    private sealed class LeaseTailExceptionMapper :", snippet + "    private sealed class LeaseTailExceptionMapper :")
text = unique(text, "    ValueTask AcknowledgeAsync(CancellationToken token = default);",
    "    ValueTask AcknowledgeAsync(CancellationToken token = default);\n\n"
    "    [NonCancellable]\n    ValueTask TemporaryAcknowledgeWithoutCancellationAsync();")
text = unique(text, "    private async ValueTask<int> RunGatedAsync(CancellationToken token, bool failInHandler = true)",
    "    public async ValueTask TemporaryAcknowledgeWithoutCancellationAsync()\n"
    "        => _ = await RunGatedAsync(default, failInHandler: false).ConfigureAwait(false);\n\n"
    "    private async ValueTask<int> RunGatedAsync(CancellationToken token, bool failInHandler = true)")
text = unique(text, "        tail.HandlerEntered.TrySetResult(context);",
    "        tail.HandlerEntered.TrySetResult(context);\n        tail.TemporaryBeforeHandlerWait?.Invoke();")
text = unique(text, "        tail.DisposalEntered.TrySetResult(context);",
    "        tail.DisposalEntered.TrySetResult(context);\n        tail.TemporaryBeforeDisposalWait?.Invoke();")
text = unique(text, "        if (tail.Fault)\n            throw new InvalidOperationException(\"gated disposal failed\");",
    "        if (tail.TemporaryDisposalFailure is { } fault)\n            throw fault;\n"
    "        if (tail.Fault)\n            throw new InvalidOperationException(\"gated disposal failed\");")
text = unique(text, "        internal bool SynchronousHandler { get; } = synchronousHandler;",
    "        internal bool SynchronousHandler { get; } = synchronousHandler;\n"
    "        internal Action? TemporaryBeforeDisposalWait;\n"
    "        internal Action? TemporaryBeforeHandlerWait;\n"
    "        internal Exception? TemporaryDisposalFailure;")
tests.write_text(text)
