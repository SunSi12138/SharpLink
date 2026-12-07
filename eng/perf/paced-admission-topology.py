"""Select distinct Linux cores for the two SharpLink proof peers.

The Linux guest proves its visible topology, not what a cloud hypervisor does
behind it. Never infer a physical core from a vCPU ID alone.
"""
import json
import os
import pathlib
import platform

SYS = pathlib.Path("/sys/devices/system/cpu")
allowed = sorted(os.sched_getaffinity(0))

def cpu_list(spec):
    result = set()
    for item in spec.split(","):
        lo, sep, hi = item.strip().partition("-")
        if not lo:
            continue
        low = int(lo)
        high = int(hi) if sep else low
        result.update(range(low, high + 1))
    return result

def read_optional(path):
    try:
        return path.read_text().strip()
    except FileNotFoundError:
        return None

receipt = {
    "Allowed": allowed,
    "Kernel": platform.release(),
    "Machine": platform.machine(),
    "CpuMax": read_optional(pathlib.Path("/sys/fs/cgroup/cpu.max")),
    "Policy": "Use one logical CPU per distinct exposed core; prefer two cores per peer.",
    "Eligible": False,
    "Topology": [],
}
try:
    if platform.machine() not in ("x86_64", "aarch64"):
        raise ValueError("This LP64 Linux fixture has not been validated on this architecture.")
    allowed_set = set(allowed)
    groups = {}
    exposed = {}
    for cpu in allowed:
        root = SYS / f"cpu{cpu}" / "topology"
        package = int((root / "physical_package_id").read_text())
        raw_die = read_optional(root / "die_id")
        die = int(raw_die) if raw_die is not None else None
        core = int((root / "core_id").read_text())
        siblings = cpu_list((root / "thread_siblings_list").read_text())
        if package < 0 or core < 0 or cpu not in siblings:
            raise ValueError(f"CPU {cpu} has incomplete package/core/SMT identity.")
        identity = (package, die, core)
        if identity in exposed and exposed[identity] != siblings:
            raise ValueError(f"CPU {cpu} disagrees about its core's SMT siblings.")
        exposed[identity] = siblings
        groups.setdefault(identity, []).append(cpu)
        receipt["Topology"].append({"Cpu": cpu, "Package": package, "Die": die,
                                    "Core": core, "ThreadSiblings": sorted(siblings)})
    seen = set()
    cores = []
    for identity, cpus in groups.items():
        siblings = exposed[identity]
        if seen & siblings or (siblings & allowed_set) != set(cpus):
            raise ValueError("The per-CPU core identities and sibling groups disagree.")
        seen.update(siblings)
        cores.append(cpus[0])
    receipt["ExposedDistinctCores"] = len(cores)
    if len(cores) < 2:
        raise ValueError("Fewer than two non-SMT-sibling cores are exposed to this job.")
    per_peer = 2 if len(cores) >= 4 else 1
    receipt.update({
        "Eligible": True, "CoresPerPeer": per_peer,
        "ServerCpus": cores[:per_peer], "ClientCpus": cores[per_peer:2 * per_peer],
        "UnassignedLogicalCpus": sorted(allowed_set - set(cores[:2 * per_peer])),
        "Limit": "Only guest-exposed physical topology is observable on a hosted VM.",
    })
except (OSError, ValueError) as error:
    receipt["Reason"] = str(error)

print(json.dumps(receipt, indent=2))
