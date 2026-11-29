"""Fail-closed source/host checks for the D03 diagnostics, including under python -O."""
import difflib
import hashlib
import json
import os
from pathlib import Path
import platform
import re


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def read(path):
    return json.loads(Path(path).read_text())


def runtime_config(path, runtime):
    options = read(path)["runtimeOptions"]
    expected = {
        "System.GC.Concurrent": False,
        "System.GC.Server": False,
        "System.Runtime.TieredCompilation": False,
    }
    actual = options.get("configProperties", {})
    require(all(actual.get(k) is v for k, v in expected.items()),
            f"Missing or conflicting emitted RuntimeConfig switches: {actual}")
    framework = options.get("framework", {})
    require(framework.get("name") == "Microsoft.NETCore.App" and
            framework.get("version") == runtime.removeprefix(".NET "),
            f"Wrong exact emitted framework: {framework}")
    require(options.get("rollForward") == "Disable", "Emitted runtime roll-forward is not disabled.")
    return expected


def generated_delta(work):
    work = Path(work)
    roots = {arm: work / arm / "generated" for arm in ("base", "candidate")}
    maps = {arm: {p.relative_to(root).as_posix(): p.read_bytes()
                  for p in root.rglob("*.cs") if p.is_file()} for arm, root in roots.items()}
    base, cand = maps["base"], maps["candidate"]
    require(bool(base) and set(base) == set(cand), "Missing/wrong output inventory from the actual generators.")
    changed = [name for name in sorted(base) if base[name] != cand[name]]
    require(len(changed) == 1, f"Expected one exact generated source delta, got: {changed}")
    name = changed[0]
    node = base[name].decode("utf-8")
    needle = "        var items = new global::DecodeItem[count];"
    old_return = "        return ImmutableArray.CreateRange(items);"
    require(node.count(needle) == 1 and node.count(old_return) == 1,
            "Missing unique generated managed collection branch; no source substitution allowed.")
    # Read the exact generated return type from the enclosing real Deserialize declaration.
    prefix = node[:node.index(needle)]
    signature = re.findall(
        r"public (global::System\.Collections\.Immutable\.ImmutableArray<global::DecodeItem>) Deserialize\(",
        prefix,
    )
    require(len(signature) == 1, "Managed ImmutableArray decoder declaration was not uniquely identified.")
    newline = "\r\n" if "\r\n" in node else "\n"
    empty = newline.join([
        "        if (count == 0)", "        {", "            RpcGeneratedCodecWire.EnsureFullyConsumed(reader);",
        f"            return {signature[0]}.Empty;", "        }", "",
    ])
    transferred = "        return global::System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(items);"
    expected = node.replace(needle, empty + needle, 1).replace(old_return, transferred, 1).encode("utf-8")
    require(cand[name] == expected, "Generated candidate differs from the exact reviewed D03 template.")
    patch = "".join(difflib.unified_diff(node.splitlines(keepends=True),
            cand[name].decode("utf-8").splitlines(keepends=True),
            fromfile="base/" + name, tofile="candidate/" + name))
    m = {arm: {n: hashlib.sha256(x).hexdigest() for n, x in table.items()} for arm, table in maps.items()}
    return name, patch, m


def optional(path):
    try:
        return Path(path).read_text().strip()
    except OSError:
        return None


def cgroup_paths(membership):
    """Find mounted cgroup controls for this process (not unrelated jobs)."""
    mountinfo = optional("/proc/self/mountinfo") or ""
    entries = [line.split(":", 2) for line in membership.splitlines()]
    require(all(len(entry) == 3 for entry in entries), "Malformed self cgroup membership.")
    paths = set()
    for line in mountinfo.splitlines():
        left, _, right = line.partition(" - ")
        fields, fs = left.split(), right.split()
        if len(fields) < 5 or len(fs) < 3 or fs[0] not in {"cgroup", "cgroup2"}:
            continue
        root, mount = fields[3], fields[4]
        if "\\" in root or "\\" in mount:
            continue
        controllers = set(fs[2].split(","))
        for _, group, node in entries:
            if fs[0] == "cgroup2" and group or fs[0] == "cgroup" and not (
                set(group.split(",")) & controllers & {"cpu", "cpuacct", "cpuset"}
            ):
                continue
            if not node.startswith("/") or ".." in Path(node).parts:
                continue
            try:
                rel = Path(node).relative_to(root)
            except ValueError:
                if node != "/":
                    continue
                rel = Path(".")
            paths.add(Path(mount) / rel)
    if not paths and any(entry[2] == "/" for entry in entries):
        paths.add(Path("/sys/fs/cgroup"))
    return sorted(map(str, paths))


def host_snapshot(cpu):
    boot = optional("/proc/sys/kernel/random/boot_id")
    membership = optional("/proc/self/cgroup")
    affinity = sorted(os.sched_getaffinity(0))
    require(bool(boot) and bool(membership) and cpu in affinity, "Missing boot/cgroup identity or disallowed pin.")
    info = optional("/proc/cpuinfo") or ""
    node = next((block for block in info.split("\n\n") if re.search(
        rf"^processor\s*:\s*{cpu}$", block, re.M)), "")
    model = next((line.split(":", 1)[1].strip() for line in node.splitlines() if line.startswith("model name")), None)
    require(bool(model), "The selected logical CPU identity is not visible.")
    cpu_sys = Path(f"/sys/devices/system/cpu/cpu{cpu}")
    topology = {k: optional(cpu_sys / "topology" / k) for k in (
        "physical_package_id", "core_id", "thread_siblings_list"
    )}
    quotas = ("cpu.max", "cpu.max.burst", "cpu.weight", "cpuset.cpus.effective", "cpuset.cpus",
              "cpu.cfs_quota_us", "cpu.cfs_period_us", "cpu.shares")
    dynamic = ("cpu.stat", "cpuacct.usage", "cpu.pressure")
    mount_paths = cgroup_paths(membership)
    stats = optional("/proc/stat") or ""
    core = next((l.split()[1:] for l in stats.splitlines() if l.startswith(f"cpu{cpu} ")), None)
    require(bool(core), "Missing selected CPU counters.")
    static = {
        "bootId": boot, "uname": list(os.uname()), "machine": platform.machine(),
        "pin": cpu, "launcherAffinity": affinity, "cpuModel": model, "cpuTopology": topology,
        "clockSource": optional("/sys/devices/system/clocksource/clocksource0/current_clocksource"),
        "cpufreqGovernor": optional(cpu_sys / "cpufreq/scaling_governor"),
        "cpufreqMin": optional(cpu_sys / "cpufreq/scaling_min_freq"),
        "cpufreqMax": optional(cpu_sys / "cpufreq/scaling_max_freq"),
        "cgroupMembership": membership,
        "cgroupLimits": {d: {k: optional(Path(d) / k) for k in quotas} for d in mount_paths},
        "physicalCoreReservation": "NOT_ESTABLISHED",
    }
    return {"identity": static, "counters": {
        "coreTicks": [int(v) for v in core],
        "currentFrequencyKHz": optional(cpu_sys / "cpufreq/scaling_cur_freq"),
        "cgroupCounters": {d: {k: optional(Path(d) / k) for k in dynamic} for d in mount_paths},
    }}
