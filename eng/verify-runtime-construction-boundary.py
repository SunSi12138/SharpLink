#!/usr/bin/env python3
"""Check runtime construction across partial declarations and repository consumers."""

from pathlib import Path
import re
import subprocess

ROOT = Path(__file__).resolve().parents[1]
FACTORIES = {
    "Client": "src/SharpLink.Client/ClientRuntimeMaterializer.cs",
    "Server": "src/SharpLink.Server/SharpLinkServerBuilder.cs",
}
TOPOLOGIES = {
    "Fixed": "_fixedEndpoint = fixedTopology.Endpoint;",
    "Static": "_cluster = new StaticClusterRuntime(this, staticTopology);",
    "Dynamic": "_cluster = new DynamicClusterRuntime(this, dynamicTopology);",
}


def verify_constructor(role, sources):
    name = f"SharpLink{role}"
    directory = f"src/SharpLink.{role}/"
    parts = {path: source for path, source in sources.items() if path.startswith(directory)}
    constructors = re.compile(
        rf"^[ \t]*(?:(?:public|private|protected|internal|static|unsafe|extern)\s+)*{name}\s*\(", re.M)
    primary = re.compile(rf"\bclass\s+{name}\s*\(")
    if any(primary.search(source) for source in parts.values()):
        raise ValueError(f"{name} must not declare a primary constructor")
    sites = [path for path, source in parts.items() for _ in constructors.finditer(source)]
    expected = f"{directory}{name}.cs"
    if sites != [expected]:
        raise ValueError(f"Expected one {name} constructor in {expected}, found {sites}")

    # Require the composition-only signature and its complete body in the main partial.
    signature = f"internal {name}({role}RuntimeComposition composition)"
    match = re.search(rf"^    {re.escape(signature)}\s*\{{(.*?)^    \}}", parts[expected], re.M | re.S)
    if not match:
        raise ValueError(f"Expected {signature} with a block body")
    body = " ".join(match.group(1).split())
    if re.search(r"\b(?:new\s+(?:[\w.:]+\.)?FrameworkTaskSupervisor|CreateFrameworkTaskSupervisor)\s*\(", body):
        raise ValueError(f"{name} constructor must not create its own task supervisor")
    if "_frameworkTasks = composition.FrameworkTasks;" not in body:
        raise ValueError(f"{name} must use the task supervisor supplied by its composition")

    if role == "Client":
        for kind, binding in TOPOLOGIES.items():
            case = f"case {kind}ClientRuntimeTopologyComposition {kind.lower()}Topology:"
            if body.count(case) != 1 or binding not in body.partition(case)[2].partition("break;")[0]:
                raise ValueError(f"Client constructor is missing the {kind} topology binding")
        retired = re.compile(r"Attach(?:ClientBound|Fixed|Static|Dynamic)Topology|_topologyAttached|_clientBoundTopologyAttached")
        for path, source in parts.items():
            if retired.search(source):
                raise ValueError(f"Client topology must not require post-construction attachment in {path}")


def verify(sources):
    for role, factory in FACTORIES.items():
        verify_constructor(role, sources)
        creation = re.compile(rf"\bnew\s+(?:(?:global::)?SharpLink\.{role}\.)?SharpLink{role}\s*\(")
        sites = [path for path, source in sources.items() for _ in creation.finditer(source)]
        if sites != [factory]:
            raise ValueError(f"Expected one SharpLink{role} construction in {factory}, found {sites}")


def main():
    # Include new untracked source files and respect repository build-output exclusions.
    paths = subprocess.check_output(
        ["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard", "--", "*.cs"],
        cwd=ROOT).decode("utf-8").split("\0")
    sources = {path: (ROOT / path).read_text(encoding="utf-8-sig")
               for path in paths if path and (ROOT / path).is_file()}
    verify(sources)
    print("Runtime construction boundary verified.")


if __name__ == "__main__":
    main()
