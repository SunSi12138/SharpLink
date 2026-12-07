"""Keep the deliberately separate queued dispatch resource skeletons in sync.

Immediate dispatch retains its own preparation/admission guards. Both paths
must perform identical resource work after reserving the server call, except
that the immediate path records early input at pre-decode state creation
and may reuse the permit for plain unary calls.
"""
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parents[2]
SERVER = ROOT / 'src' / 'SharpLink.Server'


def method(source: str, name: str) -> str:
    start = re.search(r'^    private[^\n]*\b' + name + r'\(', source, re.M).start()
    # The resource skeleton is compared as source, including all strings/comments.
    # Both members end at their own four-space closing brace.
    end = source.index('\n    }', start) + len('\n    }')
    return source[start:end]


def resource_skeleton(source: str, name: str, start: str = '            var admission = TryReserveCall') -> str:
    body = method(source, name)
    return body[body.index(start):]


class AdmittedDispatchParityTests(unittest.TestCase):
    def test_queued_and_decode_preparation_share_the_byte_owner(self):
        for suffix, dispatch in (
            ('AdmissionDispatch', 'DispatchOneWayRpc'),
            ('InvocationDispatch', 'DispatchRpcCore'),
            ('PersistentDecodeDispatch', 'DispatchRpcWithPersistentDecodeAsync'),
        ):
            with self.subTest(dispatch=dispatch):
                source = (SERVER / f'SharpLinkServer.{suffix}.cs').read_text()
                self.assertIn('TryCopyAdmissionPayload(payload, flags, out ', method(source, dispatch))

    def test_one_way_resource_skeleton(self):
        self.assert_pair('AdmissionDispatch', 'AdmittedOneWayDispatch', 'DispatchOneWayRpc')

    def test_rpc_resource_skeleton(self):
        immediate = (SERVER / 'SharpLinkServer.InvocationDispatch.cs').read_text()
        admitted = (SERVER / 'SharpLinkServer.AdmittedRpcDispatch.cs').read_text()
        entry = method(immediate, 'DispatchRpcCore')
        inline_reservation = (
            '            var reusePlainPermit = !isCompressed && admissionProgram is null && facts.Descriptor.Kind == RpcMethodKind.Unary;\n'
            '            var admission = _callAdmission.TryReserveDispatchCall(\n'
            '                connection, mayDecode: isCompressed, reusePlainPermit, out var requestOwner);\n'
            '            if (admission != ServerCallAdmissionResult.Acquired)\n'
        )
        queued_reservation = (
            '            var admission = TryReserveCall(connection, mayDecode: isCompressed, out var requestPermit);\n'
            '            if (admission != ServerCallAdmissionResult.Acquired || requestPermit is null)\n'
        )
        queued_wrap = '            var requestOwner = new ServerDispatchPermit(requestPermit);\n'
        inline = resource_skeleton(immediate, 'DispatchRpcCore', inline_reservation)
        queued = resource_skeleton(admitted, 'DispatchAdmittedRpcAsync', queued_reservation)
        # Reservation API, heap-to-dispatch owner conversion and the read-loop-only
        # detached handoff differ. Compare the full remaining resource skeleton.
        self.assertEqual(queued.count(queued_wrap), 1)
        queued = queued.replace(queued_reservation, inline_reservation, 1).replace(queued_wrap, '', 1)
        early_input = ('                    if (facts.Descriptor.HasClientStreams)\n'
                       '                        admittedCallState.SetEarlyInputStreamCount(facts.Descriptor.ClientStreamCount);\n')
        pre_decode = '                    if (!TryPrepareCompressedRequestDecode('
        queue_handoff = ('                if (descriptor.HasClientStreams)\n'
                         '                    admittedCallState.SetEarlyInputStreamCount(descriptor.ClientStreamCount);\n')

        # The shared queued dispatcher already receives the tracked count from admission.
        # Record it there before the controller can defer the request, and inline just
        # before compressed decode preparation, which can end the request.
        self.assertEqual(entry.count('SetEarlyInputStreamCount('), 2)
        self.assertIn(queue_handoff, entry[:entry.index('admissionTask = admissionProgram.Controller.AcquireAsync(')])
        self.assertEqual(inline.count(early_input + pre_decode), 1)
        self.assertNotIn('SetEarlyInputStreamCount(', queued)
        runtime_gate = (
            '            handoff.MayDeferRuntimeScope = handoff.Enabled && !isCompressed &&\n'
            '                admissionProgram is null && moduleCancellation.CanBeCanceled;\n'
        )
        self.assertEqual(entry.count(runtime_gate), 1)
        self.assertLess(entry.index(runtime_gate), entry.index(inline_reservation))
        self.assertNotIn('MayDeferRuntimeScope', queued)
        detach_gate = '            handoff.Enabled &= reusePlainPermit && !moduleCancellation.CanBeCanceled;\n'
        detach_call = '            return ContinueRpcDispatchCore(\n'
        detach_argument = '                decodedRequestOwner,\n                ref handoff);'
        self.assertEqual(inline.count(detach_gate), 1)
        self.assertEqual(inline.count(detach_call), 1)
        self.assertEqual(inline.count(detach_argument), 1)
        inline = (inline.replace(detach_gate, '', 1)
                  .replace(detach_call, '            return ContinueRpcDispatch(\n', 1)
                  .replace(detach_argument, '                decodedRequestOwner);', 1))
        self.assertEqual(inline.replace(early_input + pre_decode, pre_decode, 1), queued)

    def test_awaited_wrappers_do_not_enable_detached_handoff(self):
        immediate = (SERVER / 'SharpLinkServer.InvocationDispatch.cs').read_text()
        continuation = (SERVER / 'SharpLinkServer.InvocationContinuation.cs').read_text()
        for source, name, core in (
            (immediate, 'DispatchRpcAsync', 'DispatchRpcCore'),
            (continuation, 'ContinueRpcDispatch', 'ContinueRpcDispatchCore'),
        ):
            with self.subTest(wrapper=name):
                wrapper = method(source, name)
                self.assertEqual(wrapper.count('DetachedResponseHandoff handoff = default;'), 1)
                self.assertEqual(wrapper.count('return ' + core + '('), 1)
                self.assertEqual(wrapper.count('ref handoff'), 1)
                self.assertNotIn('handoff.Enabled', wrapper)
                self.assertNotIn('handoff.MayDeferRuntimeScope', wrapper)

        self.assert_payload_scoped_handoffs(continuation)

    def assert_payload_scoped_handoffs(self, continuation: str):
        body = method(continuation, 'ContinueRpcDispatchCore')
        payload = body[body.index('var responseCallContext = '):]
        self.assertIn(
            'var mayHandoff = handoff.Enabled || (handoff.MayDeferRuntimeScope && method.Kind == RpcMethodKind.Unary);',
            payload,
        )
        self.assertIn(
            'allowScopedContinuation: mayHandoff &&\n'
            '                    responseCallContext is not (null or SharpLinkServerInvocationContext)',
            payload,
        )

        invocation_source = (SERVER / 'SharpLinkServer.Interceptors.cs').read_text()
        invocation = method(invocation_source, 'InvokeServiceWithResponseHandoffAsync')
        self.assertIn(
            'allowScopedContinuation && registration.Module is null &&\n'
            '            registration.Lifetime == SharpLinkServiceLifetime.Call && lease.RequiresDisposal &&\n'
            '            !hasRequestStreams && inputDrain.IsEmpty && !ExecutionContext.IsFlowSuppressed() &&\n'
            '            !registration.ContractType.IsCollectible && !lease.Service.GetType().IsCollectible)',
            invocation,
        )
        self.assertLess(invocation.index('var started = StartStaticCallWithLeaseAsync('),
                        invocation.index('handoff.DeferredStaticScope = started.Scope;'))
        self.assertIn('handoff.HasStaticCallScope = started.Scope.Context is not null || !started.Invocation.IsCompleted;',
                      invocation)
        self.assertIn(
            'allowScopedContinuation && executionLease.IsAcquired &&\n'
            '            registration.Lifetime == SharpLinkServiceLifetime.Call && lease.RequiresDisposal &&\n'
            '            registration.Module is { Assembly.IsCollectible: false } &&\n'
            '            !hasRequestStreams && inputDrain.IsEmpty && !ExecutionContext.IsFlowSuppressed() &&\n'
            '            !registration.ContractType.IsCollectible && !lease.Service.GetType().IsCollectible && callState is not null)',
            invocation,
        )
        self.assertLess(invocation.index('var invocation = StartRuntimeCallWithLeaseAsync('),
                        invocation.index('handoff.HasDeferredServiceScope = callState.HasDeferredServiceScope;'))
        self.assertLess(invocation.index('handoff.HasRuntimeCallScope = handoff.HasDeferredServiceScope || !invocation.IsCompleted;'),
                        invocation.index('var scopedInvocation = InvokeAcquiredServiceAsync('))

        runtime_probe = (
            'var runtimeReadyContext = invocationHandoff.HasRuntimeCallScope &&\n'
            '                        (hasDeferredScope || (!supportsCooperativeCancellation && !invokeTask.IsCompleted))\n'
            '                            ? ExecutionContext.Capture() : null;'
        )
        armed_when = (
            'if (runtimeReadyContext is not null ||\n'
            '                        (handoff.Enabled && (staticScope.Context is not null ||\n'
            '                            !supportsCooperativeCancellation && !invokeTask.IsCompleted)))'
        )
        self.assertIn(runtime_probe, payload)
        self.assertIn(armed_when, payload)
        self.assertIn('runtimeReadyContext ?? ExecutionContext.Capture()', payload)
        arm = payload.index('callState.ArmDetachedResponse();')
        prepare = payload.index('callState.PrepareReadyInvocation(')
        self.assertLess(payload.index('callState.DeferServiceScope(staticScope.Lease, scopeContext);'), arm)
        self.assertLess(payload.index(armed_when), arm)
        self.assertLess(arm, payload.index('handoff.State = callState;'))
        self.assertLess(payload.index('handoff.State = callState;'), prepare)
        self.assertLess(prepare, payload.index('handoff.ReadyInvocation = true;'))
        restore = payload.index('invokeTask = callState.RestoreDeferredServiceScope(invokeTask);')
        self.assertLess(payload.index('handoff.ReadyInvocation = true;'), restore)
        self.assertLess(restore, payload.index('return AwaitDispatchRpcAsync('))


    def assert_pair(self, immediate_file, admitted_file, name):
        immediate = (SERVER / f'SharpLinkServer.{immediate_file}.cs').read_text()
        admitted = (SERVER / f'SharpLinkServer.{admitted_file}.cs').read_text()
        self.assertEqual(resource_skeleton(immediate, name),
                         resource_skeleton(admitted, name.replace('Dispatch', 'DispatchAdmitted', 1)))


if __name__ == '__main__':
    unittest.main()
