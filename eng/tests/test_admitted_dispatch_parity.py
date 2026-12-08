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
    def test_queued_and_decode_preparation_share_the_compressed_owner(self):
        for suffix, dispatch in (
            ('AdmissionDispatch', 'DispatchOneWayRpc'),
            ('InvocationDispatch', 'DispatchRpcCore'),
        ):
            with self.subTest(dispatch=dispatch):
                source = (SERVER / f'SharpLinkServer.{suffix}.cs').read_text()
                self.assertIn('TryCopyQueuedAdmissionPayload(payload, flags, out ', method(source, dispatch))

        queued = (SERVER / 'SharpLinkServer.QueuedAdmission.cs').read_text()
        detached_decode = (SERVER / 'SharpLinkServer.PersistentDecodeDispatch.cs').read_text()
        # The queued plain writer has one owner, but either route to compressed
        # decode must take the same retained-byte budget and borrowable owner.
        copy = method(queued, 'TryCopyQueuedAdmissionPayload')
        self.assertIn('TryCopyCompressedAdmissionPayload(payload, out var compressed)', copy)
        self.assertIn('new QueuedAdmissionPayload(compressed)', copy)
        self.assertIn('TryCopyCompressedAdmissionPayload(payload, out retainedPayload)',
                      method(detached_decode, 'DispatchRpcWithPersistentDecodeAsync'))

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
        detach_gate = (
            '            handoff.Enabled &= (reusePlainPermit ||\n'
            '                (!isCompressed && admissionProgram is null && (flags & ProtocolV2FrameFlags.HasReturn) == 0)) &&\n'
            '                !moduleCancellation.CanBeCanceled;\n'
        )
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


    def assert_pair(self, immediate_file, admitted_file, name):
        immediate = (SERVER / f'SharpLinkServer.{immediate_file}.cs').read_text()
        admitted = (SERVER / f'SharpLinkServer.{admitted_file}.cs').read_text()
        self.assertEqual(resource_skeleton(immediate, name),
                         resource_skeleton(admitted, name.replace('Dispatch', 'DispatchAdmitted', 1)))


if __name__ == '__main__':
    unittest.main()
