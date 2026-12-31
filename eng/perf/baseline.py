"""Source identity contract shared by the 5.0 performance runners."""
from pathlib import Path
import re
import subprocess
import sys
from xml.etree import ElementTree

ROOT = Path(__file__).resolve().parents[2]
VERSION = "3.3.0"
TAG = "refs/tags/v" + VERSION
COMMIT = "a21e0a4ef2da74cc54bdf19fa9ed173e3b34b867"


def git(root, *args):
    return subprocess.check_output(["git", *args], cwd=root, text=True).strip()


def verify_version(commit, version, baseline):
    if baseline:
        if commit != COMMIT or version != VERSION:
            raise ValueError(f"Only v{VERSION} ({COMMIT}) is a performance baseline")
    elif commit == COMMIT or not re.fullmatch(r"5\.0\.\d+(?:-[.\w-]+)?", version):
        raise ValueError("Expected a distinct SharpLink 5.0 candidate")


def resolve(revision, baseline=False, root=ROOT):
    commit = git(root, "rev-parse", "--verify", "--end-of-options", revision + "^{commit}")
    if baseline and git(root, "rev-parse", "--verify", TAG + "^{commit}") != COMMIT:
        raise ValueError(f"{TAG} does not resolve to the reviewed commit")
    props = git(root, "show", commit + ":Directory.Build.props")
    version = ElementTree.fromstring(props).findtext(".//VersionPrefix", "")
    verify_version(commit, version, baseline)
    return {"commit": commit, "version": version}


if __name__ == "__main__":
    if len(sys.argv) != 2:
        raise SystemExit("usage: baseline.py CANDIDATE")
    resolve(sys.argv[1])
    print(resolve(TAG, True)["commit"])
