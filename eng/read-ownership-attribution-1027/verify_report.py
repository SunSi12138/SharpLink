#!/usr/bin/env python3
"""Validate exact callback/stack ledgers without equating them to GC counters."""
import argparse
import collections
import json
import pathlib

def inspect(objects_path, stacks_path, expected_windows=3, window_metadata_path=None):
    objects = [json.loads(s) for s in pathlib.Path(objects_path).read_text().splitlines() if s]
    stacks = [json.loads(s) for s in pathlib.Path(stacks_path).read_text().splitlines() if s]
    coverage = [r for r in objects if r['kind'] == 'coverage']
    stack_coverage = [r for r in stacks if r['kind'] == 'stack-coverage']
    assert len(coverage) == len(stack_coverage) == 1, 'missing/duplicate coverage record'
    c, sc = coverage[0], stack_coverage[0]
    assert c['failures'] == sc['failures'] == 0, 'callback, metadata or stack coverage failure'
    assert (c['objects'], c['bytes']) == (sc['objects'], sc['bytes']), 'stack totals disagree'
    windows = [r for r in objects if r['kind'] == 'window']
    assert [r['index'] for r in windows] == list(range(expected_windows)), 'missing/reordered windows'
    assert c['windows'] == expected_windows
    assert all(r['callerThread'] > 0 for r in windows), 'missing caller CLR thread identity'
    frames = {r['functionId']: r['name'] for r in stacks if r['kind'] == 'frame'}
    types = {r['classId']: r['type'] for r in objects if r['kind'] == 'type'}
    wt = {(r['index'], r['classId']): (r['objects'], r['bytes']) for r in objects if r['kind'] == 'window-type'}
    st = collections.defaultdict(lambda: [0, 0])
    by_thread = collections.defaultdict(lambda: [0, 0])
    allocation_rows = [r for r in stacks if r['kind'] == 'allocation-stack']
    unresolved_frames = set()
    for r in allocation_rows:
        assert 0 <= r['index'] < expected_windows and r['thread'] > 0
        assert r['classId'] in types and r['snapshotResult'] == 0 and r['frames']
        assert all(fid in frames for fid in r['frames']), 'unresolved frame identity'
        assert r['objects'] > 0 and r['bytes'] > 0
        st[(r['index'], r['classId'])][0] += r['objects']
        st[(r['index'], r['classId'])][1] += r['bytes']
        by_thread[(r['index'], r['thread'])][0] += r['objects']
        by_thread[(r['index'], r['thread'])][1] += r['bytes']
        unresolved_frames.update(frames[fid] for fid in r['frames'] if 'unresolved' in frames[fid])
    assert dict(st) == {k: list(v) for k, v in wt.items()}, 'per-window/class stack mismatch'
    assert not unresolved_frames, 'unresolved managed frame names'
    assert sum(r['objects'] for r in windows) == c['objects']
    assert sum(r['bytes'] for r in windows) == c['bytes']
    aggregate = collections.defaultdict(lambda: [0, 0])
    for (index, class_id), (count, size) in wt.items():
        aggregate[class_id][0] += count
        aggregate[class_id][1] += size
    expected_aggregate = {r['classId']: [r['objects'], r['bytes']] for r in objects if r['kind'] == 'type'}
    assert dict(aggregate) == expected_aggregate, 'window totals disagree with aggregate'
    summary = []
    for w in windows:
        records = [r for r in objects if r['kind'] == 'window-type' and r['index'] == w['index']]
        assert sum(r['objects'] for r in records) == w['objects']
        assert sum(r['bytes'] for r in records) == w['bytes']
        own = by_thread.get((w['index'], w['callerThread']), [0, 0])
        own_stacks = []
        for r in allocation_rows:
            if r['index'] == w['index'] and r['thread'] == w['callerThread']:
                own_stacks.append({'type': types[r['classId']], 'objects': r['objects'], 'bytes': r['bytes'], 'frames': [frames[f] for f in r['frames']]})
        summary.append({**w, 'callerObjects': own[0], 'callerObjectBytes': own[1],
                        'byThread': [{'thread': t, 'objects': v[0], 'bytes': v[1]} for (i, t), v in by_thread.items() if i == w['index']],
                        'callerStacks': own_stacks})
    controls = None
    if window_metadata_path is not None:
        metadata = json.loads(pathlib.Path(window_metadata_path).read_text())
        assert expected_windows == 3, 'metadata validation requires original/positive/empty envelopes'
        assert metadata['prepareError'] is None, 'managed profiler preparation failed'
        assert all(metadata[key] == 1 for key in
                   ('firstCheckpoint', 'positiveCheckpoint', 'emptyCheckpoint', 'endStatus')), 'native marker failed'
        caller = metadata['callerThread']
        assert caller > 0 and caller == metadata['nativeEndThread'], 'caller CLR thread changed'
        assert metadata['managedThread'] > 0 and metadata['managedThread'] == metadata['endThread'], 'managed thread changed'
        assert all(window['callerThread'] == caller for window in windows), 'checkpoint caller thread changed'
        assert [window['measured'] for window in windows] == [metadata['measured'], metadata['positiveBytes'], metadata['emptyBytes']], 'counter metadata differs from native checkpoints'
        positive = summary[1]
        assert metadata['positiveBytes'] == 88, 'byte[64] positive counter is not exactly 88 B'
        assert positive['callerObjects'] == 1 and positive['callerObjectBytes'] == 88, 'positive caller capture must contain exactly one 88 B object'
        assert len(positive['callerStacks']) == 1 and positive['callerStacks'][0]['type'] in ('System.Byte[rank=1]', '<primitive:5>[rank=1]'), 'positive caller object is not byte[]'
        assert summary[2]['callerObjects'] == 0 and summary[2]['callerObjectBytes'] == 0, 'empty caller envelope contains managed allocations'
        controls = {'positiveCounterAndObjectBytes': 88, 'positiveObjects': 1,
                    'emptyCallerObjects': 0, 'emptyCounterBytes': metadata['emptyBytes'],
                    'emptyCounterIsZero': metadata['emptyBytes'] == 0,
                    'originalGen2Stable': metadata['originalGen2Before'] == metadata['originalGen2After'],
                    'callerThread': caller, 'managedThread': metadata['managedThread']}
    return {'valid': True, 'coverage': c, 'stackCoverage': sc, 'unresolvedFrameNames': sorted(unresolved_frames),
            'windows': summary, 'controls': controls,
            'scopeNote': 'Index 0 is a native marker envelope around the original counter interval and includes boundary work. Callback object bytes and GC counter bytes are distinct quantities; no subtraction or equality requirement. A nonzero empty counter with zero exact caller allocations is retained as an observation, not rejected.'}

if __name__ == '__main__':
    p = argparse.ArgumentParser()
    p.add_argument('objects'); p.add_argument('stacks'); p.add_argument('--windows', type=int, default=3)
    p.add_argument('--window-metadata')
    a = p.parse_args()
    print(json.dumps(inspect(a.objects, a.stacks, a.windows, a.window_metadata), indent=2))
