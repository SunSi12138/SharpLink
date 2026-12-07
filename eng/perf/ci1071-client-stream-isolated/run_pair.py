import array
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

RATE, CPU_SECONDS, TAIL_SECONDS, SLICE = 800, 15, 15, 15
STOCK_PAIRS, DIRECTION_PAIRS = 4, 3
IDENTITY = ("Mode", "Mask", "Processors", "Runtime", "Architecture", "ServerGC", "Tiering",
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
    no_siblings = [r for r in topology if str(r["cpu"]) == r["siblings"] and r["cpu"] < 63]
    keys = {(r["package"], r["core"]) for r in no_siblings[:4]}
    placement = None
    if len(keys) == 4:
        placement = {"client": [no_siblings[i]["cpu"] for i in (0, 2)],
                     "server": [no_siblings[i]["cpu"] for i in (1, 3)]}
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
    def __init__(self, parent, name, arm, rounds, mode, masks):
        self.processes = {}
        self.path = parent/"peers"/name
        self.mode, self.masks = mode, masks
        self.path.mkdir(parents=True)
        self.rounds = iter(rounds)
        self.physical = None
        self.done = False
        (self.path/"rounds.txt").write_text("\n".join(["cold", *rounds])+"\n", encoding="utf-8")
        path = self.path/"control.sock"
        require(len(os.fsencode(path)) < 104, "IPC socket path too long")
        checkout, executable = arm
        try:
            for role in ("server", "client"):
                mask = masks[role]
                args = ["taskset", hex(mask), executable, role, mode, self.path, path, str(mask), "hosted"]
                options = {"stdin": subprocess.PIPE, "stdout": subprocess.PIPE} if role == "client" else {}
                with (self.path/f"{role}.stderr.log").open("w", encoding="utf-8") as log:
                    proc = subprocess.Popen(args, cwd=checkout, text=True, bufsize=1, stderr=log, **options)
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
                    and m["Processors"] == 2 and m["Mode"] == self.mode and m["Architecture"] == "Arm64"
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
        names = ["cold"] if tag == "cold" else ["warmup", "cpu", "tail"]
        require([w["Kind"] for w in c["Windows"]] == [w["Kind"] for w in s["Windows"]] == names,
                f"Bad separated measurement windows at {folder}")
        frequency = cm["Frequency"]
        result = {}
        for cw, sw in zip(c["Windows"], s["Windows"]):
            result[cw["Kind"]] = read_window(self.mode, cw, sw, frequency)
        result["Identity"] = [[m[key] for key in IDENTITY] for m in (cm, sm)]
        result["Physical"] = physical
        result["Path"] = str(folder)
        result["Frequency"] = frequency
        if tag != "cold":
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



def read_window(mode, c, s, frequency):
    n, p = c["Completed"], c["Pace"]
    counts = s["Handler"]
    expected_sample = n if mode == "sampled" else 0
    require(n > 0 and n == c["Success"] == c["ClientPending"] == c["Expected"] == s["Expected"] == p["Sent"]
            and n == c["InnerEntered"] == c["Interceptor"]["Entered"] == c["Interceptor"]["Resumed"]
            and n == counts["Calls"] == counts["Items"] == p["GateRegistered"] == p["GateConsumed"]
            == p["InputOpened"] == p["InputDisposed"]
            and counts["Checksum"] == p["SentOrdinalSum"] and counts["Invalid"] == 0
            and len(c["Activity"]) == 4 and all(x == expected_sample for x in c["Activity"].values())
            and s["Activity"]["Started"] == 0 and c["Valid"] and s["Valid"],
            f"Broken actual stream, interceptor or activity census: {c['Kind']}")
    for role in (c, s):
        raw = role["Raw"]
        require(raw["Initial"]["Empty"] and raw["Final"]["Empty"] and raw["Final"]["SendIdle"]
                and 0 <= raw["LogicalBytes"] <= raw["Bytes"], "Call / transport not drained")
    if c["Kind"] == "cold":
        require(n == 1 and p["Seconds"] == 0, "Wrong cold first call")
        return {"n":n, "client_b":c["Raw"]["Bytes"], "server_b":s["Raw"]["Bytes"]}
    seconds = {"warmup":3, "cpu":CPU_SECONDS, "tail":TAIL_SECONDS}[c["Kind"]]
    expected = seconds*RATE
    require((p["Rate"], p["Seconds"], p["Planned"], p["InFlightLimit"]) == (RATE, seconds, expected, 8)
            and p["Sent"]+p["NoWorker"]+p["Late"] == expected, "Clock plan changed")
    sent, busy, late, done = (p[k] for k in ("SentPerSecond","BusyPerSecond","LatePerSecond","CompletedPerSecond"))
    require(len(sent) == len(busy) == len(late) == seconds and len(done) == seconds+1
            and sum(sent) == sum(done) == n and sum(busy) == p["NoWorker"] and sum(late) == p["Late"]
            and all(sum(v) == RATE for v in zip(sent,busy,late)), "Missing or duplicated offers")
    rc, rs = c["Raw"], s["Raw"]
    result = {"n":n, "rate":n/seconds, "client_b":rc["Bytes"]/n, "server_b":rs["Bytes"]/n,
              "total_b":(rc["Bytes"]+rs["Bytes"])/n, "client_us":rc["CpuTicks"]/(10*n),
              "server_us":rs["CpuTicks"]/(10*n), "total_us":(rc["CpuTicks"]+rs["CpuTicks"])/(10*n),
              "late":p["Late"], "busy":p["NoWorker"], "worst_second":min(done[:-1]),
              "max_wake_us":p["MaxWakeDelayTicks"]*1e6/frequency,
              "eligible": n >= .99*expected and p["NoWorker"] <= .001*expected and min(done[:-1]) >= .97*RATE
              and done[-1] <= 8 and p["LastCompletionAfterWindowTicks"] <= .05*frequency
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



def combine(windows):
    first = windows[0]
    require(all(w["Identity"] == first["Identity"] and w["Frequency"] == first["Frequency"] for w in windows),
            "Arms must keep the same runtime, frequency and affinity across tiles")
    cpu, tail = ([w[k] for w in windows] for k in ("cpu","tail"))
    nc, nt = sum(w["n"] for w in cpu), sum(w["n"] for w in tail)
    merged_cpu = {"eligible":all(w["eligible"] for w in cpu),"n":nc,
                  "rate":nc/(len(cpu)*CPU_SECONDS),"headroom":max(w["headroom"] for w in cpu)}
    for metric in ("client_us","server_us","total_us","client_b","server_b","total_b"):
        merged_cpu[metric] = sum(w[metric]*w["n"] for w in cpu)/nc
    vectors = [[],[],[]]
    for window in windows:
        raw = (Path(window["Path"])/"tail-ticks.bin").read_bytes()
        n, = struct.unpack_from("<i", raw)
        require(n == window["tail"]["n"] and len(raw) == 4+24*n, "Tail tile missing from the frozen group")
        values = array.array("q")
        values.frombytes(raw[4:])
        if sys.byteorder != "little":
            values.byteswap()
        for i in range(3):
            vectors[i].extend(values[i*n:(i+1)*n])
    merged_tail = {"eligible":all(w["eligible"] for w in tail),"n":nt,
                   "rate":nt/(len(tail)*TAIL_SECONDS),"latency_us":{}}
    for dimension,values in zip(("Offer","Api","Launch"),vectors):
        require(len(values) == nt, "Grouped tail sample count changed")
        values.sort()
        for percentile in (500,950,990,999):
            key = dimension+"P"+{500:"50",950:"95",990:"99",999:"999"}[percentile]
            value = values[(nt*percentile+999)//1000-1]*1e6/first["Frequency"]
            merged_tail["latency_us"][key] = value
    return {"Identity":first["Identity"],"cpu":merged_cpu,"tail":merged_tail,
            "paths":[w["Path"] for w in windows]}


def compare(stock, test, is_aa, floor=24):
    require(stock["Identity"] == test["Identity"], "Arm configuration is not identical")
    a,b = stock["cpu"],test["cpu"]
    at,bt = stock["tail"],test["tail"]
    eligible = (all(window["eligible"] for window in (a,b,at,bt))
                and all(abs(y["rate"]/x["rate"]-1) <= .005 for x,y in ((a,b),(at,bt))))
    cpu = {k:b[k]/a[k] for k in ("client_us","server_us","total_us")}
    tails = {k:bt["latency_us"][k]/v for k,v in at["latency_us"].items()
             if k in ("ApiP99","ApiP999","OfferP99","OfferP999")}
    savings = {k:a[k]-b[k] for k in ("client_b","total_b")}
    cpu_ok = all((not is_aa or r >= .97) and r <= 1.03 for r in cpu.values())
    tail_ok = all((not is_aa or r >= 1/1.10) and r <= 1.10 for r in tails.values())
    alloc_ok = all(abs(v) <= 8 if is_aa else v >= floor for v in savings.values())
    headroom = not is_aa or max(a["headroom"],b["headroom"]) <= .55
    return {"passed":eligible and cpu_ok and tail_ok and alloc_ok and headroom,
            "eligible":eligible, "cpu_ok":cpu_ok, "tail_ok":tail_ok, "alloc_ok":alloc_ok, "headroom":headroom,
            "cpu_ratios":cpu, "tail_ratios":tails, "saved_bytes":savings,
            "rates":[a["rate"],b["rate"],at["rate"],bt["rate"]]}



def main():
    require(platform.system() == "Linux" and platform.machine() == "aarch64"
            and os.getenv("CI1071_RUNNER_ENVIRONMENT") == "github-hosted"
            and os.getenv("GITHUB_ACTIONS") == "true", "Only the separate hosted ARM runner may use this entry")
    mode = os.environ["CI1071_PROFILE"]
    require(mode in ("none","sampled"), "Observation profile was not frozen")
    harness = Path(__file__).resolve().parent
    repo = Path(os.environ["GITHUB_WORKSPACE"])
    scratch = Path(os.environ["RUNNER_TEMP"])
    out = scratch/"ci1071-client-stream-isolated-arm"
    out.mkdir()
    pins = read(harness/"pins.json")
    os.environ.update(DOTNET_TieredCompilation="0", CI1071_OFFER_RATE=str(RATE),
                      CI1071_CPU_SECONDS=str(CPU_SECONDS))
    lanes = {}
    result = {"status":"SETUP","pins":pins,"mode":mode,"rate":RATE,
              "cpu_tile_seconds":CPU_SECONDS,"tail_tile_seconds":TAIL_SECONDS,
              "stock_pairs":STOCK_PAIRS,"direction_pairs":DIRECTION_PAIRS,"windows":{}}
    try:
        masks = discover_placement(out)
        if masks is None:
            result["status"] = "UNSUITABLE_TOPOLOGY"
            return
        baseline = build_arm(repo,harness,scratch,out,"a",pins["Stock"],pins["StockTree"])
        candidate = build_arm(repo,harness,scratch,out,"b",pins["Candidate"],pins["CandidateTree"])
        def start(name, arm, rounds):
            lane = Lane(out,name,arm,rounds,mode,masks)
            lanes[name] = lane
            cold = lane.round("cold")
            require(all(other is lane or other.physical != lane.physical for other in lanes.values()),
                    "Both measurements cannot use the same stale physical session")
            result.setdefault("cold",{})[name] = cold
            return lane

        leading_plan, direction_plan = [], []
        for i in range(1, STOCK_PAIRS+1):
            block = [(f"pair-aa1-{i}","a1","aa1"), (f"pair-aa2-{i}","a2","aa2")]
            leading_plan.extend(block if i % 2 else reversed(block))
        for i in range(1, DIRECTION_PAIRS+1):
            direction_plan.extend([(f"pair-ab-a-{i}","a1","ab_a"), (f"pair-ab-b-{i}","b","ab_b"),
                                   (f"pair-ba-b-{i}","b","ba_b"), (f"pair-ba-a-{i}","a1","ba_a")])
        schedule = leading_plan + direction_plan
        result["schedule"] = schedule
        def for_lane(k):
            return [tag for tag,lane,_ in schedule if lane == k]

        a1, a2 = (start(name,baseline,for_lane(name)) for name in ("a1","a2"))
        groups = {}
        def run_plan(plan):
            for key,k,group in plan:
                receipt = result["windows"][key] = lanes[k].round(key)
                groups.setdefault(group,[]).append(receipt)
                save(out/"progress.json",result)

        run_plan(leading_plan)
        summaries = result["groups"] = {k:combine(groups[k]) for k in ("aa1","aa2")}
        result["leading_stock"] = leading = compare(summaries["aa1"],summaries["aa2"],True)
        a2.close()
        if not leading["passed"]:
            result["status"] = "INCONCLUSIVE_STOCK_AA"
            return
        b = start("b",candidate,for_lane("b"))
        run_plan(direction_plan)
        b.close()
        a1.close()
        for k in ("ab_a","ab_b","ba_b","ba_a"):
            summaries[k] = combine(groups[k])
        ab_a,ab_b,ba_b,ba_a = (summaries[k] for k in ("ab_a","ab_b","ba_b","ba_a"))
        result["bracket_stock"] = bracket = compare(ab_a,ba_a,True)
        floor = max(24,3*max(abs(leading["saved_bytes"]["client_b"]),abs(bracket["saved_bytes"]["client_b"])))
        result["allocation_floor"] = floor
        result["forward"] = forward = compare(ab_a,ab_b,False,floor)
        result["reverse"] = reverse = compare(ba_a,ba_b,False,floor)
        result["status"] = ("INCONCLUSIVE_STOCK_DRIFT" if not bracket["passed"] else
                            "QUALIFIED_AT_FROZEN_LOAD" if forward["passed"] and reverse["passed"]
                            else "CANDIDATE_NOT_QUALIFIED")
    except BaseException as exc:
        result["status"] = "INVALID"
        result["error"] = repr(exc)
        raise
    finally:
        try:
            save(out/"batch.json",result)
            print(json.dumps({k:v for k,v in result.items() if k not in ("windows","cold","groups","schedule")},indent=2),flush=True)
        finally:
            for lane in lanes.values():
                lane.cleanup()


if __name__ == "__main__":
    main()
