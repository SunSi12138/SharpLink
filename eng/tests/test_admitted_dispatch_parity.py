"""Keep the deliberately separate queued dispatch resource skeletons in sync.

Immediate dispatch retains its own preparation/admission guards. Both paths
share the same resource work except for the queued input transfer immediately
after successful call reservation. The immediate path records early input at
pre-decode state creation. Both paths reuse
plain unary permits, but admission must still exclude detached response handoff.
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


def resource_skeleton(source: str, name: str, start: str = '            var admission = _callAdmission.TryReserveDispatchCall(') -> str:
    body = method(source, name)
    return body[body.index(start):]


class AdmittedDispatchParityTests(unittest.TestCase):
    def test_queued_and_decode_preparation_share_the_retained_owner(self):
        for suffix, dispatch in (
            ('AdmissionDispatch', 'DispatchOneWayRpc'),
            ('InvocationDispatch', 'DispatchRpcCore'),
        ):
            with self.subTest(dispatch=dispatch):
                source = (SERVER / f'SharpLinkServer.{suffix}.cs').read_text()
                self.assertIn('TryCopyQueuedAdmissionPayload(payload, flags, canUsePlainOwner,', method(source, dispatch))

        queue = (SERVER / 'SharpLinkServer.QueuedAdmission.cs').read_text()
        detached = (SERVER / 'SharpLinkServer.PersistentDecodeDispatch.cs').read_text()
        copy = method(queue, 'TryCopyQueuedAdmissionPayload')
        self.assertIn('canUsePlainOwner && metadata is null', copy)
        self.assertIn('TryCopyAdmissionPayload(payload, flags, out var retained, metadata)', copy)
        self.assertIn('TryCopyAdmissionPayload(payload, flags, out retainedPayload)',
                      method(detached, 'DispatchRpcWithPersistentDecodeAsync'))

    def check_queued_input_transfer(self, immediate, admitted, skeleton, comment, next_line):
        # Only queued dispatch owns this input. Transfer it at the successful
        # reservation boundary before either inline or persistent decode.
        self.assertNotIn('ReleaseQueuedInput', immediate)
        self.assertEqual(admitted.count('ReleaseQueuedInput'), 1)
        transfer = (f'            // {comment}\n'
                    '            ReleaseQueuedInput(ref inputOwner);\n')
        guard = '            if (admission != ServerCallAdmissionResult.Acquired)\n            {\n'
        self.assertEqual(skeleton.count(guard), 1)
        end = '\n            }\n\n'
        offset = skeleton.index(end, skeleton.index(guard)) + len(end)
        self.assertTrue(skeleton.startswith(transfer + '            ' + next_line + '\n', offset))
        before, after = admitted.split(transfer)
        for token in ('TryPrepareCompressedRequestDecode(', 'DecodeInboundPayload(',
                      'ShouldUsePersistentDecode(', 'DispatchRpcWithPersistentDecodeAsync('):
            self.assertNotIn(token, before)
        self.assertIn('DecodeInboundPayload(', after)
        return skeleton.replace(transfer, '', 1)

    def test_one_way_resource_skeleton(self):
        queued = (SERVER / 'SharpLinkServer.AdmittedOneWayDispatch.cs').read_text()
        self.assertIn('            const bool reusePlainPermit = false;\n'
                      '            var admission = _callAdmission.TryReserveDispatchCall(\n'
                      '                connection, mayDecode: isCompressed, reusePlainPermit, out var requestOwner);',
                      method(queued, 'DispatchAdmittedOneWayRpc'))
        immediate = (SERVER / 'SharpLinkServer.AdmissionDispatch.cs').read_text()
        skeleton = self.check_queued_input_transfer(
            method(immediate, 'DispatchOneWayRpc'), method(queued, 'DispatchAdmittedOneWayRpc'),
            resource_skeleton(queued, 'DispatchAdmittedOneWayRpc'),
            'The reserved call owns the input before any external decoder can run.',
            'IRpcByteBufferWriter? decodedRequestOwner = null;')
        self.assertEqual(resource_skeleton(immediate, 'DispatchOneWayRpc'), skeleton)

    def test_rpc_resource_skeleton(self):
        immediate = (SERVER / 'SharpLinkServer.InvocationDispatch.cs').read_text()
        admitted = (SERVER / 'SharpLinkServer.AdmittedRpcDispatch.cs').read_text()
        entry = method(immediate, 'DispatchRpcCore')
        # Do not normalize different eligibility predicates: both paths must
        # reserve the same physical permit under exactly the same conditions.
        reservation = (
            '            var reusePlainPermit = !isCompressed && facts.Descriptor.Kind == RpcMethodKind.Unary;\n'
            '            var admission = _callAdmission.TryReserveDispatchCall(\n'
            '                connection, mayDecode: isCompressed, reusePlainPermit, out var requestOwner);\n'
            '            if (admission != ServerCallAdmissionResult.Acquired)\n'
        )
        inline = resource_skeleton(immediate, 'DispatchRpcCore', reservation)
        queued = resource_skeleton(admitted, 'DispatchAdmittedRpcAsync', reservation)
        queued = self.check_queued_input_transfer(
            entry, method(admitted, 'DispatchAdmittedRpcAsync'), queued,
            'The reserved call owns the input before either decode path can run.',
            'if (isCompressed && ShouldUsePersistentDecode(flags, payload))')
        self.assertNotIn('var requestOwner = new ServerDispatchPermit(', queued)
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
        detach_gate = (
            '            // Reusing a slot must not opt admitted calls into response handoff.\n'
            '            handoff.Enabled &= admissionProgram is null && (reusePlainPermit ||\n'
            '                (!isCompressed && (flags & ProtocolV2FrameFlags.HasReturn) == 0)) &&\n'
            '                !moduleCancellation.CanBeCanceled;\n'
        )
        detach_call = '            return ContinueRpcDispatchCore(\n'
        detach_argument = '                decodedRequestOwner,\n                ref handoff);'
        self.assertEqual(inline.count('handoff.Enabled'), 1)
        self.assertEqual(inline.count(detach_gate + detach_call), 1)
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

    def test_queued_admission_consumes_completed_pooled_dispatch(self):
        queue = (SERVER / 'SharpLinkServer.QueuedAdmission.cs').read_text()
        self.assertEqual(queue.count('if (!TryConsumeCompletedDispatch(dispatchTask))'), 2)
        self.assertNotIn('if (!dispatchTask.IsCompletedSuccessfully)', queue)


if __name__ == '__main__':
    unittest.main()
