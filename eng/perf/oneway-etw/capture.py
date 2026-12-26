"""Capture a single diagnostic SharpLink feature-matrix cell on Windows x64."""
import argparse
import ctypes as ct
from contextlib import contextmanager
import hashlib
import json
from pathlib import Path
import runpy
import shutil
import subprocess
import sys
from types import SimpleNamespace
import uuid


# Windows SDK evntrace.h, evntprov.h. Keep the ABI explicit and check sizes before use.
U32, U64, GUID = ct.c_uint32, ct.c_uint64, ct.c_ubyte * 16
CLR = GUID.from_buffer_copy(uuid.UUID("e13c0d23-ccbc-4e12-931b-d9cc2eee27e4").bytes_le)
KEYWORDS = 0x40000000 | 0x20 | 0x10 | 0x08 | 0x01  # Stack, NGen, JIT, Loader, GC
EVENT_FILTER_TYPE_EXECUTABLE_NAME = 0x80000008


class Properties(ct.Structure):
    _fields_ = [
        ("size", U32), ("provider", U32), ("context", U64), ("timestamp", U64),
        ("guid", GUID), ("clock", U32), ("flags", U32),  # WNODE_HEADER
        ("buffer_kib", U32), ("minimum", U32), ("maximum", U32), ("file_mib", U32),
        ("mode", U32), ("flush", U32), ("enable", U32), ("age", U32),
        ("buffers", U32), ("free", U32), ("lost", U32), ("written", U32),
        ("log_lost", U32), ("realtime_lost", U32), ("thread", ct.c_void_p),
        ("file_offset", U32), ("name_offset", U32),
        ("name", ct.c_wchar * 1024), ("file", ct.c_wchar * 1024),
    ]


class Filter(ct.Structure):
    _fields_ = [("address", U64), ("size", U32), ("type", U32)]


class EnableParameters(ct.Structure):
    _fields_ = [("version", U32), ("property", U32), ("flags", U32), ("source", GUID),
                ("filters", ct.POINTER(Filter)), ("count", U32)]


def check(status):
    if status:
        raise ct.WinError(status)


@contextmanager
def trace(directory, image, session):
    if Properties.name.offset != 120 or ct.sizeof(EnableParameters) != 48:
        raise RuntimeError("Unexpected ETW structure layout")
    api = ct.WinDLL("advapi32")
    api.StartTraceW.argtypes = [ct.POINTER(U64), ct.c_wchar_p, ct.POINTER(Properties)]
    api.EnableTraceEx2.argtypes = [U64, ct.POINTER(GUID), U32, ct.c_ubyte, U64, U64, U32,
                                   ct.POINTER(EnableParameters)]
    api.ControlTraceW.argtypes = [U64, ct.c_wchar_p, ct.POINTER(Properties), U32]
    properties = Properties(size=ct.sizeof(Properties), clock=1, flags=0x20000,  # QPC, traced GUID
                            buffer_kib=64, minimum=8, maximum=128, file_mib=128,
                            mode=1, name_offset=Properties.name.offset, file_offset=Properties.file.offset,
                            file=str(directory / "capture.etl"))
    # The kernel applies the image scope before the apphost or its peer is launched.
    # Never retry without a filter. An image name includes the .exe extension.
    name = ct.create_unicode_buffer(image)
    descriptor = Filter(ct.addressof(name), ct.sizeof(name), EVENT_FILTER_TYPE_EXECUTABLE_NAME)
    options = EnableParameters(version=2, filters=ct.pointer(descriptor), count=1)
    handle = U64()
    check(api.StartTraceW(ct.byref(handle), session, ct.byref(properties)))
    try:
        check(api.EnableTraceEx2(handle, ct.byref(CLR), 1, 5, KEYWORDS, 0, 5000, ct.byref(options)))
        yield
    finally:
        check(api.ControlTraceW(handle, None, ct.byref(properties), 1))  # stop only this session
        if properties.lost or properties.log_lost or properties.realtime_lost:
            raise RuntimeError("ETW dropped events or buffers. Discard this diagnostic run.")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("cell", choices=("tcp-oneway-plain", "tcp-ack-plain"))
    parser.add_argument("output", type=Path, help="new directory outside the build output")
    parser.add_argument("--checkout", type=Path, help="pinned benchmark checkout when running from a separate tooling tree")
    args = parser.parse_args()
    if sys.platform != "win32" or sys.getwindowsversion().major < 10 or ct.sizeof(ct.c_void_p) != 8:
        parser.error("Requires 64-bit Python and Windows 10 or later")
    eng = args.checkout.resolve() / "eng" if args.checkout else Path(__file__).resolve().parents[2]
    matrix = runpy.run_path(str(eng / "feature-matrix.py"))
    plan = matrix["make_plan"](SimpleNamespace(mode="allocation", feature_profile=[args.cell]))
    dll = matrix["BENCHMARK"]
    apphost = dll.with_suffix(".exe")
    if not apphost.is_file() or not dll.is_file():
        parser.error(f"Release apphost and DLL required in {dll.parent}")
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    raw = output / "diagnostic.json"
    token = uuid.uuid4().hex
    session = "SharpLink-" + token
    # RpcFeaturePeer.CreatePeerStart uses Environment.ProcessPath. The two processes
    # execute this one byte-identical temporary apphost next to its original DLL.
    target = apphost.with_name(f"sl{token}.exe")
    print(f"Session {session}, image {target}", flush=True)
    copy = target.open("xb")
    try:
        with copy, apphost.open("rb") as source:
            shutil.copyfileobj(source, copy)
        with trace(output, target.name, session), (output / "runner.log").open("xb") as log:
            with subprocess.Popen([target, "--rpc-feature-oneway-allocation", args.cell, raw],
                                  cwd=eng.parent, stdout=log, stderr=subprocess.STDOUT) as client:
                try:
                    code = client.wait(timeout=90)
                except BaseException:
                    if client.poll() is None:
                        try:
                            subprocess.run(["taskkill.exe", "/T", "/F", "/PID", str(client.pid)], timeout=10)
                        finally:
                            if client.poll() is None:
                                client.kill()
                    raise
                if code:
                    raise RuntimeError(f"Benchmark exited {code}. See {log.name}")
    finally:
        target.unlink()
    report = json.loads(raw.read_bytes())
    matrix["validate_raw"](plan["profiles"][0], report, fresh=True)
    if report["clientPid"] != client.pid:
        raise RuntimeError("Unexpected client PID")
    meta = dict(session=session, image=target.name, keywords=hex(KEYWORDS), cell=args.cell,
                clientPid=client.pid, serverPid=report["serverPid"], runtime=report["runtimePatch"],
                manifestSha256=plan["manifestSha256"], benchmarkSha256=hashlib.sha256(dll.read_bytes()).hexdigest())
    (output / "validated.json").write_text(json.dumps(meta, indent=2), encoding="utf-8")
    print(json.dumps(meta))


if __name__ == "__main__":
    main()
