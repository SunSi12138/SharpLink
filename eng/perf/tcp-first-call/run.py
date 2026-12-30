"""Build two local revisions, then compare fresh TCP connections on Linux."""

import argparse
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess
import tempfile
from xml.etree import ElementTree


HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
PROJECT = Path("test/SharpLink.LoadTest")

# unshare must succeed before either network command can run. The namespace
# has no mount/name to clean up and disappears with the last process.
SETUP = r"""
case "$1" in 0|10|20) ;; *) exit 2 ;; esac
current=$(/usr/bin/readlink /proc/self/ns/net)
[ "$current" != "$7" ] && [ "$SUDO_UID" -gt 0 ] || exit 2
/usr/sbin/ip link set dev lo up
if [ "$1" != 0 ]; then
    /usr/sbin/tc qdisc add dev lo root netem delay "${1}ms"
fi
exec /usr/bin/setpriv --reuid="$SUDO_UID" --regid="$SUDO_GID" --clear-groups \
    --no-new-privs --bounding-set=-all --inh-caps=-all --ambient-caps=-all --reset-env \
    /usr/bin/timeout -k 5s 300s /usr/bin/python3 -I "$2" "$1" "$3" "$4" "$5" "$6"
"""


def snapshot(revision, tree, baseline):
    sha = subprocess.check_output(
        ["git", "rev-parse", "--verify", "--end-of-options", revision + "^{commit}"],
        cwd=ROOT, text=True).strip()
    tree.mkdir()
    with tempfile.TemporaryFile() as archive:
        subprocess.run(["git", "archive", sha, "Directory.Build.props", "Directory.Packages.props",
                        "global.json", "src", str(PROJECT), "test/SharpLink.LoadTestBase"],
                       cwd=ROOT, stdout=archive, check=True)
        archive.seek(0)
        subprocess.run(["tar", "-xf", "-"], cwd=tree, stdin=archive, check=True)
    version = ElementTree.parse(tree / "Directory.Build.props").findtext(".//VersionPrefix", "")
    if not (version == "3.3.0" if baseline else version.startswith("4.")):
        raise ValueError(f"Unexpected SharpLink version {version} for {revision}")

    # Give the unchanged LoadTest project a second entry point in the temporary export only.
    project = tree / PROJECT
    (project / "ColdStart.cs").write_text(
        ("#define BASELINE\n" if baseline else "") + (HERE / "ColdStart.cs").read_text())
    (project / "Directory.Build.targets").write_text(
        "<Project><PropertyGroup><StartupObject>SharpLink.LoadTest.ColdStart</StartupObject>"
        "</PropertyGroup></Project>")
    return {"commit": sha, "version": version}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--baseline", default="v3.3.0")
    parser.add_argument("--candidate", default="HEAD")
    parser.add_argument("--rounds", type=int, default=24, help="Balanced triplets per delay (6 to 120, multiple of 6)")
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    if not 6 <= args.rounds <= 120 or args.rounds % 6:
        parser.error("--rounds must be a multiple of 6 between 6 and 120")
    if platform.system() != "Linux" or os.geteuid() == 0:
        parser.error("Run as an ordinary Linux user with noninteractive sudo for unshare")
    if args.output.exists():
        parser.error("Choose a new output file")
    executable = shutil.which("dotnet")
    if not executable:
        parser.error("dotnet is required")
    dotnet = Path(executable).resolve()

    with tempfile.TemporaryDirectory() as directory:
        old, new = Path(directory) / "baseline", Path(directory) / "candidate"
        report = {
            "baseline": snapshot(args.baseline, old, True),
            "candidate": snapshot(args.candidate, new, False),
            "kernel": platform.release(), "architecture": platform.machine(), "profiles": [],
        }
        service = PROJECT / "LoadTestService.cs"
        if (old / service).read_bytes() != (new / service).read_bytes():
            raise ValueError("LoadTest service sources differ between revisions")
        workers = []
        for tree, role in ((old, "baseline"), (new, "candidate")):
            report[role]["sdk"] = subprocess.check_output([dotnet, "--version"], cwd=tree, text=True).strip()
            subprocess.run([dotnet, "build", PROJECT, "-c", "Release", "--nologo",
                            "-p:SharpLinkBuildRoot=", "-p:EnableSourceLink=false",
                            "-p:EnableSourceControlManagerQueries=false", "-p:ContinuousIntegrationBuild=false"],
                           cwd=tree, check=True)
            workers.append(tree / PROJECT / "bin/Release/net10.0/SharpLink.LoadTest.dll")
        for delay in (0, 10, 20):
            result = subprocess.check_output([
                "sudo", "-n", "--", "/usr/bin/unshare", "--net", "--", "/bin/sh", "-ec", SETUP,
                "netem", str(delay), HERE / "measure.py", str(args.rounds), dotnet, *workers,
                os.readlink("/proc/self/ns/net"),
            ], text=True)
            profile = json.loads(result)
            report["profiles"].append(profile)
            print(f"{delay} ms each way, paired medians (ms)", profile["median_paired_difference_ms"])

    args.output.parent.mkdir(parents=True, exist_ok=True)
    with args.output.open("x") as output:
        json.dump(report, output, indent=2, allow_nan=False)
        output.write("\n")


if __name__ == "__main__":
    main()
