import json
import pathlib
import re
import subprocess
import sys

source_test = (
    "test/SharpLink.IntegrationTests/RuntimeAssemblyIntegrationTests.NStudyServerStreamSite.cs")
old = """            Ensure(!retired.IsAlive && ReferenceEquals(NStudyClientSession(client), session) &&
                   session.CaptureNStudyBinding(aCid) == a2.BindingId &&
                   session.CaptureNStudyBinding(bCid) == bBinding.BindingId &&
                   await b.TouchAsync(4, ct) == 104,
                "the old local output context collects without invalidating the current two routes");"""
new = """            Ensure(!retired.IsAlive, "PreparedOutput diagnostic: old CLIENT ALC still alive");
            Ensure(ReferenceEquals(NStudyClientSession(client), session), "PreparedOutput diagnostic: physical Session changed");
            Ensure(session.CaptureNStudyBinding(aCid) == a2.BindingId, "PreparedOutput diagnostic: current A binding changed");
            Ensure(session.CaptureNStudyBinding(bCid) == bBinding.BindingId, "PreparedOutput diagnostic: sibling B binding changed");
            Ensure(await b.TouchAsync(4, ct) == 104, "PreparedOutput diagnostic: sibling B wrong return value");"""
proj = "test/SharpLink.IntegrationTests/SharpLink.IntegrationTests.csproj"

roots = {"A": pathlib.Path(sys.argv[1]), "B": pathlib.Path(sys.argv[2])}
out = pathlib.Path(sys.argv[3])
out.mkdir(parents=True, exist_ok=True)
for side, root in roots.items():
    file = root / source_test
    original = file.read_text()
    assert original.count(old) == 1, side
    file.write_text(original.replace(old, new))
    subprocess.run(["dotnet", "build", proj, "-c", "Release", "--framework", "net10.0"], cwd=root,
        check=True)

filters = {
    "empty-codec": "/*/*/GeneratedEmptyCollectionCodecTests/*",
    "prepared-output": "/*/*/RuntimeAssemblyIntegrationTests/NStudyPreparedOutputFreezesCallAndKeepsOriginalDecodeOwner",
}
ansi = re.compile(r"\x1b\[[0-9;]*m")
receipt = {}
for case, selector in filters.items():
    receipt[case] = []
    for index, side in enumerate("ABBAABBA"):
        p = subprocess.run(
            ["dotnet", "run", "-c", "Release", "--no-build", "--framework", "net10.0", "--project", proj,
             "--", "--maximum-parallel-tests", "1", "--timeout", "90s", "--treenode-filter", selector],
            cwd=roots[side], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=120)
        body = ansi.sub("", p.stdout)
        (out / f"{case}-{index}-{side}.log").write_text(body)
        row = {"arm": side, "index": index, "exit": p.returncode,
            "counts": [l.strip() for l in body.splitlines() if re.search(r"\b(?:total|failed|succeeded): \d+", l)],
            "failure": [l.strip() for l in body.splitlines() if "failed " in l or "[Test Failure]" in l]
        }
        if not row["counts"] or not any(re.search(r"total: [1-9]\d*", l) for l in row["counts"]):
            raise RuntimeError(f"{case}/{side} did not run its selected tests; {body[-6000:]}")
        receipt[case].append(row)
        print(json.dumps({"case": case, **row}), flush=True)
(out / "receipt.json").write_text(json.dumps(receipt, indent=2) + "\n")
