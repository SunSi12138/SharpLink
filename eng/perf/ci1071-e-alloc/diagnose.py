import array
import statistics
import json
import os
from pathlib import Path
import platform
import selectors
import shutil
import struct
import subprocess
import sys
import time

PILOT_RATES = (360,)
CPU_SECONDS, TAIL_SECONDS, SLICE, WARM_SECONDS, SLOTS = 30, 30, 15, 8, 32
MAX_PENDING_DIFFERENCE = .01
IDENTITY = ("Mode", "Kind", "OfferRate", "ControlIsThreadPoolThread", "Mask", "Processors", "Runtime", "Architecture", "ServerGC", "Tiering",
            "Transport", "Frequency", "Protocol", "Capabilities", "NegotiatedMaxFramePayloadBytes",
            "StreamReceiveWindowBytes", "ConnectionReceiveWindowBytes", "MeterInstruments")


def require(ok, problem):
    if not ok:
        raise RuntimeError(problem)


def save(path, data):
    path.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def check_output(*args):
    return subprocess.check_output(args, text=True).strip()


def discover_placement(out):
    allowed = sorted(os.sched_getaffinity(0))
    topology = []
    for cpu in allowed:
        root = Path(f"/sys/devices/system/cpu/cpu{cpu}/topology")
        topology.append({"cpu": cpu, "core": int((root/"core_id").read_text()),
                         "package": int((root/"physical_package_id").read_text()),
                         "siblings": (root/"thread_siblings_list").read_text().strip()})
    # Affinity readback and the kernel's sibling lists, not CPU-number parity,
    # establish independent cores. A four-vCPU x64 VM may expose just two cores.
    groups = {}
    for row in topology:
        if row["cpu"] < 63:
            groups.setdefault(row["siblings"], row["cpu"])
    physical = list(groups.values())
    placement = None
    if len(physical) >= 2:
        count = 2 if len(physical) >= 4 else 1
        placement = {"client": physical[:2*count:2], "server": physical[1:2*count:2]}
    save(out/"host.json", {"platform": platform.platform(), "machine": platform.machine(),
                          "allowed": allowed, "topology": topology, "placement": placement,
                          "runner_image": os.getenv("ImageOS"), "image_version": os.getenv("ImageVersion"),
                          "cpu_readback": check_output("lscpu"),
                          "sdk": check_output("dotnet", "--version"),
                          "runtimes": check_output("dotnet", "--list-runtimes")})
    if placement is None:
        return None
    return {role: sum(1 << cpu for cpu in cpus) for role, cpus in placement.items()}


def build_arm(repo, harness, scratch, out, name, commit, tree):
    checkout = scratch/f"tree-{name}"
    subprocess.run(["git", "-C", repo, "worktree", "add", "--detach", checkout, commit], check=True)
    require(check_output("git", "-C", checkout, "rev-parse", "HEAD^{tree}") == tree, "Wrong isolated product tree")
    fixture = checkout/"test/SharpLink.CI03PacedStream"
    shutil.copytree(harness/"fixture", fixture)
    with (out/f"build-{name}.log").open("wb") as log:
        ret = subprocess.run(["dotnet", "build", fixture/"SharpLink.LocalAllocation.csproj",
                              "-c", "Release", "-f", "net10.0", "--disable-build-servers"],
                             cwd=checkout, stdout=log, stderr=subprocess.STDOUT)
    if ret.returncode:
        print((out/f"build-{name}.log").read_text(errors="replace")[-8000:], flush=True)
        raise RuntimeError(f"Peer fixture could not build: {name}")
    require(not check_output("git", "-C", checkout, "status", "--porcelain", "--untracked-files=no"),
            "Fixture unexpectedly changed tracked tree")
    executable = fixture/"bin/Release/net10.0/SharpLink.Benchmarks"
    require(executable.is_file(), f"Missing executable: {executable}")
    return checkout, executable


class Lane:
    def __init__(self, parent, name, arm, rounds, mode, masks, rate):
        self.processes = {}
        self.path = parent/"peers"/name
        self.mode, self.masks, self.rate = mode, masks, rate
        self.path.mkdir(parents=True)
        self.rounds = iter(rounds)
        self.physical = None
        self.done = False
        (self.path/"rounds.txt").write_text("\n".join(["cold", *rounds])+"\n", encoding="utf-8")
        path = self.path/"control.sock"
        require(len(os.fsencode(path)) < 104, "IPC socket path too long")
        checkout, executable = arm
        env = dict(os.environ, CI1071_OFFER_RATE=str(rate))
        try:
            for role in ("server", "client"):
                mask = masks[role]
                args = ["taskset", hex(mask), executable, role, mode, self.path, path, str(mask), "hosted"]
                options = {"stdin": subprocess.PIPE, "stdout": subprocess.PIPE} if role == "client" else {}
                with (self.path/f"{role}.stderr.log").open("w", encoding="utf-8") as log:
                    proc = subprocess.Popen(args, cwd=checkout, env=env, text=True, bufsize=1, stderr=log, **options)
                self.processes[role] = proc
                if role == "server":
                    deadline = time.monotonic() + 22
                    while not (self.path/"port.txt").exists():
                        require(proc.poll() is None and time.monotonic() < deadline,
                                f"No server port in {self.path}")
                        time.sleep(.04)
            self.marker("attached", 25)
        except BaseException:
            self.cleanup()
            raise

    def marker(self, wanted, seconds):
        client = self.processes["client"]
        with selectors.DefaultSelector() as poller:
            poller.register(client.stdout, selectors.EVENT_READ)
            deadline = time.monotonic() + seconds
            while (left := deadline-time.monotonic()) > 0 and poller.select(left):
                line = client.stdout.readline()
                if not line:
                    break
                if line.strip() == wanted:
                    return
                with (self.path/"client-console.log").open("a", encoding="utf-8") as out:
                    out.write(line)
        raise RuntimeError(f"Missing {wanted} in {self.path}; see peer receipts")

    def round(self, tag):
        if tag != "cold":
            require(next(self.rounds) == tag, f"Unexpected round {tag}")
        print(f"{self.mode}:{self.path.name}:{tag}", flush=True)
        client = self.processes["client"]
        client.stdin.write(tag+"\n")
        client.stdin.flush()
        self.marker("saved:"+tag, 138 if tag != "cold" else 22)
        folder = self.path/tag
        c, s = (read(folder/f"{r}.json") for r in ("client", "server"))
        for role, data in (("client", c), ("server", s)):
            m = data["Meta"]
            mask = self.masks[role]
            require(m["Pid"] == self.processes[role].pid and m["Mask"] == data["EndMask"] == mask
                    and m["Processors"] == mask.bit_count() and m["Mode"] == self.mode and m["Architecture"] == "X64"
                    and m["OfferRate"] == self.rate and not m["ControlIsThreadPoolThread"]
                    and m["Kind"] == {"server":"ServerStreaming","duplex":"DuplexStreaming"}[
                        os.environ["CI1071_STREAM_KIND"]]
                    and m["Runtime"].startswith("10.0.") and m["Tiering"] == "0"
                    and m["Transport"] == "TCP loopback", f"Incorrect runtime or topology in {folder}: {role}")
        cm, sm = c["Meta"], s["Meta"]
        physical = cm["PhysicalSession"]
        require(physical == sm["PhysicalSession"] and physical and physical != "00000000-0000-0000-0000-000000000000"
                and cm["LocalEndPoint"] == sm["RemoteEndPoint"] and cm["RemoteEndPoint"] == sm["LocalEndPoint"]
                and cm["Frequency"] == sm["Frequency"] and cm["Runtime"] == sm["Runtime"]
                and c["PeerPidForCpuSamples"] == sm["Pid"], f"Physical TCP identity differs at {folder}")
        if self.physical is None:
            require(tag == "cold", "Missing first RPC")
            self.physical = physical
        require(physical == self.physical, "Resident TCP session changed")
        names = (["cold"] if tag == "cold" else ["warmup", "cpu"] if tag == "pilot"
                 else ["warmup", "cpu", "tail"])
        require([w["Kind"] for w in c["Windows"]] == [w["Kind"] for w in s["Windows"]] == names,
                f"Bad separated measurement windows at {folder}")
        frequency = cm["Frequency"]
        result = {}
        for cw, sw in zip(c["Windows"], s["Windows"]):
            result[cw["Kind"]] = read_window(self.mode, cw, sw, frequency, self.rate)
        result["Identity"] = [[m[key] for key in IDENTITY] for m in (cm, sm)]
        result["Physical"] = physical
        result["Path"] = str(folder)
        result["Frequency"] = frequency
        if tag not in ("cold","pilot"):
            result["tail"]["latency_us"] = tails(folder/"tail-ticks.bin", result["tail"], frequency)
        return result

    def close(self):
        proc = self.processes["client"]
        proc.stdin.write("close\n")
        proc.stdin.flush()
        for p in self.processes.values():
            require(p.wait(timeout=14) == 0, f"Peer exit error in {self.path}")
        self.done = True

    def cleanup(self):
        for p in reversed(list(self.processes.values())):
            if p.poll() is None:
                p.terminate()
                try:
                    p.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    p.kill()
                    p.wait(timeout=5)
            for stream in (p.stdin, p.stdout):
                if stream is not None:
                    stream.close()



def read_window(mode, c, s, frequency, rate):
    n, p = c["Completed"], c["Pace"]
    counts = s["Handler"]
    expected_sample = n if mode == "sampled" else 0
    expected_input = 0 if os.environ["CI1071_STREAM_KIND"] == "server" else n
    later, pending = c["LaterMoves"], c["LaterPending"]
    require(n > 0 and n == c["Success"] == c["ClientPending"] == c["Expected"] == s["Expected"] == p["Sent"]
            and n == c["InnerEntered"] == c["Interceptor"]["Entered"] == c["Interceptor"]["Resumed"]
            and n == counts["Calls"] == counts["Items"] == p["GateRegistered"] == p["GateConsumed"]
            and expected_input == p["InputOpened"] == p["InputDisposed"]
            and counts["Checksum"] == p["SentOrdinalSum"] and counts["Invalid"] == 0
            and counts["Emitted"] == 3*n and later == 2*n and 0 <= pending <= later
            and len(c["Activity"]) == 4 and all(x == expected_sample for x in c["Activity"].values())
            and s["Activity"]["Started"] == 0 and c["Valid"] and s["Valid"],
            f"Broken actual stream, interceptor or activity census: {c['Kind']}")
    for role in (c, s):
        raw = role["Raw"]
        require(raw["Initial"]["Empty"] and raw["Final"]["Empty"] and raw["Final"]["SendIdle"]
                and 0 <= raw["LogicalBytes"] <= raw["Bytes"], "Call / transport not drained")
    if c["Kind"] == "cold":
        require(n == 1 and p["Seconds"] == 0, "Wrong cold first call")
        return {"n":n, "client_b":c["Raw"]["Bytes"], "server_b":s["Raw"]["Bytes"],
                "later_moves":later, "pending_later_moves":pending}
    seconds = {"warmup":WARM_SECONDS, "cpu":CPU_SECONDS, "tail":TAIL_SECONDS}[c["Kind"]]
    expected = seconds*rate
    require((p["Rate"], p["Seconds"], p["Planned"], p["InFlightLimit"]) == (rate, seconds, expected, SLOTS)
            and p["Sent"]+p["NoWorker"]+p["Late"] == expected, "Clock plan changed")
    sent, busy, late, done = (p[k] for k in ("SentPerSecond","BusyPerSecond","LatePerSecond","CompletedPerSecond"))
    require(len(sent) == len(busy) == len(late) == seconds and len(done) == seconds+1
            and sum(sent) == sum(done) == n and sum(busy) == p["NoWorker"] and sum(late) == p["Late"]
            and all(sum(v) == rate for v in zip(sent,busy,late)), "Missing or duplicated offers")
    rc, rs = c["Raw"], s["Raw"]
    result = {"n":n, "rate":n/seconds, "client_b":rc["Bytes"]/n, "server_b":rs["Bytes"]/n,
              "total_b":(rc["Bytes"]+rs["Bytes"])/n, "client_us":rc["CpuTicks"]/(10*n),
              "server_us":rs["CpuTicks"]/(10*n), "total_us":(rc["CpuTicks"]+rs["CpuTicks"])/(10*n),
              "late":p["Late"], "busy":p["NoWorker"], "worst_second":min(done[:-1]),
              "later_moves":later, "pending_later_moves":pending, "pending_fraction":pending/later,
              "max_wake_us":p["MaxWakeDelayTicks"]*1e6/frequency,
              "eligible": n >= .99*expected and p["NoWorker"] <= .001*expected and min(done[:-1]) >= .97*rate
              and done[-1] <= SLOTS and p["LastCompletionAfterWindowTicks"] <= .05*frequency
              and all(seconds*frequency <= t <= (seconds+.25)*frequency
                      for t in (c["LogicalTicks"], rc["WallTicks"], rs["WallTicks"]))}
    if c["Kind"] == "cpu":
        moments = p["CpuBoundaries"]
        require(not p["Tail"] and len(moments) == CPU_SECONDS//SLICE+1
                and 0 <= p["PacerCpuTicks"] < rc["CpuTicks"] and rs["CpuTicks"] > 0,
                "CPU window mixed with tails or receipt incomplete")
        intervals = []
        def role(stamp, name):
            return stamp[name+"Kernel"]+stamp[name+"User"]
        first = moments[0]
        for i, moment in enumerate(moments):
            require(moment["Second"] == i*SLICE and moment["TargetTicks"]-first["TargetTicks"] == i*SLICE*frequency
                    and moment["TargetTicks"] <= moment["BeforeTicks"] <= moment["AfterTicks"], "Bad native CPU boundary")
            if i:
                previous = moments[i-1]
                doses = {k:(role(moment,k)-role(previous,k))/(SLICE*1e7) for k in ("Client","Server")}
                require(min(doses.values()) >= 0, "CPU counters ran backwards")
                intervals.append(doses)
        aligned = all(q["AfterTicks"]-q["TargetTicks"] <= .010*frequency for q in moments)
        drained_matches = all(abs((role(moments[-1],k)-role(first,k)) - raw["CpuTicks"]) <= 1e6
                              for k,raw in (("Client",rc),("Server",rs)))
        result.update(eligible=result["eligible"] and aligned and drained_matches, aligned=aligned,
                      native_matches_drained=drained_matches, raw_cpu_intervals=intervals,
                      headroom=max(max(q.values()) for q in intervals), pacer_cpu_us=p["PacerCpuTicks"]/(10*n))
    elif c["Kind"] == "tail":
        require(not p["CpuBoundaries"] and p["Tail"]["Count"] == n, "Tail window has the wrong denominator")
        result["reported"] = p["Tail"]
    return result


def tails(path, receipt, frequency):
    raw = path.read_bytes()
    count, = struct.unpack_from("<i", raw)
    require(count == receipt["n"] and len(raw) == 4+24*count, "The exact tail vectors were not saved")
    data = array.array("q")
    data.frombytes(raw[4:])
    if sys.byteorder != "little":
        data.byteswap()
    observed = {}
    for i, dimension in enumerate(("Offer", "Api", "Launch")):
        values = data[i*count:(i+1)*count]
        require(values[0] > 0 and all(a <= b for a, b in zip(values,values[1:])), "Invalid timer distribution")
        for percentile in (500,950,990,999):
            key = dimension+"P"+{500:"50",950:"95",990:"99",999:"999"}[percentile]
            ticks = values[(count*percentile+999)//1000-1]
            require(percentile < 990 or receipt["reported"][key] == ticks, "Tail receipt does not match raw samples")
            observed[key] = ticks*1e6/frequency
    return observed



def correlate(peer_root, tag, taps):
    raw = read(peer_root/tag/"client.json")
    data = {}
    for w in raw["Windows"]:
        marks = w["Allocation"]
        snapshots = marks["Paced"]
        jumps = [b["Bytes"]-a["Bytes"] for a,b in zip(snapshots,snapshots[1:])]
        typical = statistics.median(jumps)
        overlap = []
        for second,(start,end,delta) in enumerate(zip(snapshots,snapshots[1:],jumps)):
            if delta - typical < 256*1024:
                continue
            # The runtime EventPipe event time, not dispatcher arrival, is
            # compared with the client ledger. Never infer source from arrival.
            close_events = [event for event in taps["Large"]
                            if start["UtcTicks"] - 200000 <= event["EventUtcTicks"] <= end["UtcTicks"] + 200000]
            overlap.append({"second":second,"delta_bytes":delta,"excess_over_median":delta-typical,
                            "start":start,"end":end,"large_events":close_events})
        winning = [event for event in taps["Large"]
                   if marks["Start"]["UtcTicks"] <= event["EventUtcTicks"] <= marks["End"]["UtcTicks"]]
        data[w["Kind"]] = {"typical_bytes_per_second":typical,"largest_delta_bytes":max(jumps),
                           "larger_than_typical_seconds":overlap,"in_window_large_events":winning,
                           "client_window_bytes":w["Raw"]["Bytes"],"completed":w["Completed"]}
    return data


def main():
    require(platform.system() == "Linux" and platform.machine() == "x86_64"
            and os.getenv("CI1071_RUNNER_ENVIRONMENT") == "github-hosted"
            and os.getenv("GITHUB_ACTIONS") == "true", "Separate Linux x64 hosted runner only")
    harness = Path(__file__).resolve().parent
    repo, scratch = Path(os.environ["GITHUB_WORKSPACE"]), Path(os.environ["RUNNER_TEMP"])
    out = scratch/"ci1071-e-alloc"
    out.mkdir()
    pins = read(harness/"pins.json")
    os.environ.update(DOTNET_TieredCompilation="0", CI1071_CPU_SECONDS=str(CPU_SECONDS))
    rate, = PILOT_RATES
    plan = [("server","none"), ("duplex","sampled"), ("server","sampled"),
            ("duplex","none"), ("server","none"), ("duplex","sampled")]
    result = {"status":"SETUP", "pins":pins, "rate":rate, "slots":SLOTS,
              "schedule":plan, "valid_for_qualification":False, "tiles":{}}
    try:
        require(check_output("dotnet","--version") == pins["SDK"], "Wrong SDK")
        masks = discover_placement(out)
        require(masks, "No independent peer placement")
        stock = build_arm(repo,harness,scratch,out,"a",pins["Stock"],pins["StockTree"])
        with (out/"tap-positive-control.json").open("wb") as log:
            rc = subprocess.run([stock[1],"allocation-tap-check"], cwd=stock[0],
                                stdout=log, stderr=subprocess.STDOUT)
        require(rc.returncode == 0, "Neither instrument is considered valid until positive controls pass")
        physical_ids = set()
        for i,(kind,mode) in enumerate(plan, 1):
            os.environ["CI1071_STREAM_KIND"] = kind
            tag = f"pair-diagnostic-{i}"
            lane = Lane(out,f"d{i}",stock,[tag],mode,masks,rate)
            try:
                cold = lane.round("cold")
                require(lane.physical not in physical_ids, "Not a new physical session")
                physical_ids.add(lane.physical)
                windows = lane.round(tag)
                lane.close()
                taps = read(lane.path/"allocation-events.json")
                require(taps["GcAllocationTickCount"] > 0 and taps["ArrayPoolProviderEnabled"] and not taps["Overflow"],
                        "Stock tap is incomplete")
                tile = {"kind":kind,"mode":mode,"physical":lane.physical,"windows":windows,"cold":cold,
                        "tap_census":{k:v for k,v in taps.items() if k != "Large"},
                        "correlation":correlate(lane.path,tag,taps)}
                result["tiles"][tag] = tile
                save(out/"progress.json",result)
                print(f"{tag}: largest client allocation step " +
                      str(max(w["largest_delta_bytes"]-w["typical_bytes_per_second"]
                              for w in tile["correlation"].values())) + " B above per-second median",flush=True)
            finally:
                lane.cleanup()
        result["status"] = "STOCK_ONLY_DIAGNOSTIC"
    except BaseException as exc:
        result.update(status="INVALID",error=repr(exc))
        raise
    finally:
        save(out/"diagnostic.json",result)


if __name__ == "__main__":
    main()
