#!/usr/bin/env python3
"""External consumer compilation gate for the current TCP, Builder and logger APIs.

This compiles a fresh project *outside* the repository against the real production
projects. The negative compilations must fail for the removed Server overloads;
the positive compilation must continue to accept Server IPAddress, Client string
IP and standalone RuntimeContext. Endpoint builders must expose Create() as their sole construction path.
External subclasses must fail specifically with CS0509.
Explicit logger configuration and Hosting registration remain public, while each
Host-only logger fallback must be inaccessible to the external consumer.
Opt in to both shipping TFMs with --packages DIR --commit SHA --audit-hashes FILE --dependencies DIR
for the actual candidate feed and an offline dependency feed. No source fallback.
The package lane also checks explicit context and rejects ambient access and implicit authorization.
No runtime socket or benchmark workload runs.
"""

import argparse
import json
from pathlib import Path
import re
import runpy
import subprocess
import tempfile
from xml.sax.saxutils import quoteattr

ROOT = Path(__file__).resolve().parents[1]

CLIENT = ROOT / "src/SharpLink.Client/SharpLink.Client.csproj"
SERVER = ROOT / "src/SharpLink.Server/SharpLink.Server.csproj"
RUNTIME = ROOT / "src/SharpLink.Runtime/SharpLink.Runtime.csproj"
HOSTING = ROOT / "src/SharpLink.Hosting/SharpLink.Hosting.csproj"
SERVER_SOURCE = ROOT / "src/SharpLink.Server/TransportExtensions.cs"
CLIENT_SOURCE = ROOT / "src/SharpLink.Client/TransportExtensions.cs"
RELEASE = json.loads((ROOT / "eng/release-versions.json").read_text(encoding="utf-8"))["release"]

PREFIX = """
using System.Net;
using System.Net.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SharpLink.Client;
using SharpLink.Hosting;
using SharpLink.Runtime;
using SharpLink.Server;
public static class ConsumerProbe
{
    public static void Probe()
    {
"""
SUFFIX = """
    }
}
"""

POSITIVE = """
        _ = SharpLinkServerBuilder.Create().UseTcp(0, IPAddress.Loopback);
        _ = SharpLinkServerBuilder.Create().UseTcp(
            0, new SslServerAuthenticationOptions(), IPAddress.Loopback,
            tlsHandshakeTimeout: System.TimeSpan.FromSeconds(2));
        _ = SharpLinkServerBuilder.Create().UseTransport(new SocketServerTransportListener(
            new IPEndPoint(IPAddress.Loopback, 0), options: new SocketTransportOptions(),
            tlsOptions: new SslServerAuthenticationOptions(), tlsHandshakeTimeout: System.TimeSpan.FromSeconds(2)));
        _ = SharpLinkClientBuilder.Create().UseTcp("127.0.0.1", 19090);
        _ = SharpLinkClientBuilder.Create().UseTcp(
            "127.0.0.1", 19090, new SslClientAuthenticationOptions());
        _ = SharpLinkClientBuilder.Create().UseRequestTimeout().UseTcp("127.0.0.1", 19090);
        System.Func<SharpLink.Abstractions.ISharpLinkServer> build = SharpLinkServerBuilder.Create().Build;
        _ = SharpLinkMultiClusterClientBuilder.Create().UseRequestTimeout()
            .AddCluster("one", client => client.UseRetry())
            .AddCluster("two", client => client.UseRetry(null), slot => slot.AllowDynamicContracts = true);
        _ = SharpLinkServerBuilder.Create().UsePeerRetry().UsePeerRetry(null);
        static System.Threading.Tasks.Task RegisterAsync(SharpLink.Abstractions.IPeerSession peer)
            => System.Threading.Tasks.Task.CompletedTask;
        _ = SharpLinkServerBuilder.Create().OnPeerConnected(peer => System.Threading.Tasks.ValueTask.CompletedTask);
        _ = SharpLinkServerBuilder.Create().OnPeerConnected(async peer => await RegisterAsync(peer));
        static System.Threading.Tasks.ValueTask<SharpLink.Abstractions.SharpLinkEndpointSnapshot> Resolve(
            System.Threading.CancellationToken token) => throw new System.NotImplementedException();
        static System.Collections.Generic.IAsyncEnumerable<SharpLink.Abstractions.SharpLinkEndpointSnapshot> Watch(
            System.Threading.CancellationToken token) => throw new System.NotImplementedException();
        _ = new DelegateSharpLinkEndpointResolver(Resolve);
        _ = new DelegateSharpLinkEndpointResolver(Resolve, null);
        _ = new DelegateSharpLinkEndpointResolver(Resolve, Watch);
        _ = new DelegateSharpLinkEndpointResolver(Resolve, pollingInterval: System.TimeSpan.FromSeconds(2));
        _ = SharpLinkClientBuilder.Create().UseRetryPolicy(null!);
        _ = SharpLinkServerBuilder.Create().UseTransport(
            new SocketServerTransportListener(new IPEndPoint(IPAddress.Loopback, 0)));
        SharpLink.Abstractions.SharpLinkEndpoint endpoint = null!;
        _ = SharpLinkClientBuilder.Create().UseEndpoints([endpoint], SharpLinkTransportFactories.Sockets());
        _ = SharpLinkClientBuilder.Create().UseRpcSessionFlush(16384, System.TimeSpan.FromMilliseconds(1));
        _ = SharpLinkServerBuilder.Create().UseRpcSessionFlush(16384, System.TimeSpan.FromMilliseconds(1));
        using var runtime = new SharpLinkRuntimeContextBuilder().Build();
        _ = runtime.Codecs.GetCodec<int>();
        _ = SharpLinkClientBuilder.Create().UseLoggerFactory(NullLoggerFactory.Instance);
        _ = SharpLinkServerBuilder.Create().UseLoggerFactory(NullLoggerFactory.Instance);
        _ = SharpLinkMultiClusterClientBuilder.Create().UseLoggerFactory(NullLoggerFactory.Instance);
        var services = new ServiceCollection();
        _ = services.AddSharpLinkClient(builder => builder.UseLoggerFactory(NullLoggerFactory.Instance));
        _ = services.AddSharpLinkServer(builder => builder.UseLoggerFactory(NullLoggerFactory.Instance));
        _ = services.AddSharpLinkMultiClusterClient(builder => builder.UseLoggerFactory(NullLoggerFactory.Instance));
"""
# Compile-only consumers of the 4.0 channel, authorization and generated bridge contracts.
EXPLICIT_CONTEXT = """
namespace ExplicitContextProbe
{
    using SharpLink.Abstractions;
    using SharpLink.Abstractions.Generated;

    internal static class Consumer
    {
        public static void Check<TStreams>(SharpLinkCallContextSnapshot snapshot,
            IRpcContractChannel channel, IRpcGeneratedServerBridge bridge,
            RpcMethodDescriptor method, IRpcCodec<int> codec, TStreams streams)
            where TStreams : struct, IRpcClientStreamWriter
        {
            SharpLinkCallContextValue call = snapshot.Call;
            SharpLinkParentDeadline deadline = call.ParentDeadline;
            _ = SharpLinkAuthorization.GetRequiredAuthentication(in call);
            _ = SharpLinkAuthorization.RequireActiveToken(in call);
            _ = SharpLinkAuthorization.RequireScope(in call, "read");
            _ = SharpLinkAuthorization.RequireTenant(in call, "tenant");

            int request = 1;
            _ = channel.InvokeChildUnaryAsync(method, in request, codec, codec, in call);
            _ = channel.InvokeUnaryAsync(method, in request, codec, codec, null, parentDeadline: deadline);
            _ = channel.InvokeOneWayAsync(method, in request, codec, in streams, null, parentDeadline: deadline);
            _ = channel.InvokeServerStreamingAsync(method, in request, codec, codec, null, parentDeadline: deadline);
            _ = channel.InvokeClientStreamingAsync(method, in request, codec, codec, in streams, null, parentDeadline: deadline);
            _ = channel.InvokeDuplexStreamingAsync(method, in request, codec, codec, in streams, null, parentDeadline: deadline);

            bridge.EnsureUserCodeEntry(1, callContext: snapshot);
            var input = bridge.CreateInboundStream(1, 1, codec, false, default, callContext: snapshot);
            _ = bridge.PumpOutboundStreamAsync(1, 0, input, codec, method, default, callContext: snapshot);
        }
    }
}
"""
NEGATIVE_PLAIN = '        _ = SharpLinkServerBuilder.Create().UseTcp(0, "127.0.0.1");'
NEGATIVE_TLS = """
        _ = SharpLinkServerBuilder.Create().UseTcp(
            0, new SslServerAuthenticationOptions(), "127.0.0.1");
"""


def run(*command: str, cwd: Path) -> subprocess.CompletedProcess[str]:
    return subprocess.run(command, cwd=cwd, text=True, capture_output=True, timeout=420)


def verify_static_contract() -> None:
    server = SERVER_SOURCE.read_text(encoding="utf-8")
    client = CLIENT_SOURCE.read_text(encoding="utf-8")
    assert "UseTcp(int port, string ip" not in server, "Legacy plain Server method was restored"
    assert "SslServerAuthenticationOptions tlsOptions,\n            string ip" not in server, (
        "Legacy TLS Server method was restored"
    )
    # Check the original removal as well as the API shipped by the candidate.
    for version in ("3.0.0", RELEASE):
        baseline = (ROOT / "eng/public-api" / version / "SharpLink.Server.api.txt").read_text(encoding="utf-8")
        for prefix in ("UseTcp(int port, ", "UseTcp(int port, System.Net.Security.SslServerAuthenticationOptions tlsOptions, "):
            if prefix + "string " in baseline:
                raise AssertionError(f"{version} restored the Server string overload for {prefix}")
            if prefix + "System.Net.IPAddress " not in baseline:
                raise AssertionError(f"{version} is missing the Server IPAddress overload for {prefix}")
    assert "UseTcp(int port, IPAddress address" in server, "Typed Server method disappeared"
    assert "public SharpLinkClientBuilder UseTcp(string ip, int port)" in client, (
        "The independent Client string-IP API must remain"
    )



def verify_no_legacy_server_calls_in_checkout() -> None:
    """Exhaustively scan checked-in C# sources, including files absent from code-search indexing.

    This lexical check complements the actual positive/negative compiler probes.
    """
    import re

    matcher = re.compile(r"\.UseTcp\s*\(")
    for source_file in ROOT.rglob("*.cs"):
        if set(source_file.parts) & {"bin", "obj", ".git"}:
            continue
        source = source_file.read_text(encoding="utf-8-sig")
        for call in matcher.finditer(source):
            depth = 1
            braces = brackets = 0
            quoted = ""
            argument_start = call.end()
            arguments = []
            at = call.end()
            while at < len(source):
                ch = source[at]
                previous = source[at - 1] if at else ""
                if quoted:
                    if ch == quoted and previous != "\\":
                        quoted = ""
                    at += 1
                    continue
                if ch in ("'", '"'):
                    quoted = ch
                elif ch == "(":
                    depth += 1
                elif ch == ")":
                    depth -= 1
                    if depth == 0:
                        arguments.append(source[argument_start:at].strip())
                        break
                elif ch == "{":
                    braces += 1
                elif ch == "}":
                    braces -= 1
                elif ch == "[":
                    brackets += 1
                elif ch == "]":
                    brackets -= 1
                elif ch == "," and depth == 1 and braces == 0 and brackets == 0:
                    arguments.append(source[argument_start:at].strip())
                    argument_start = at + 1
                at += 1
            for index in (1, 2):
                if index >= len(arguments):
                    continue
                value = arguments[index]
                if (
                    (value.startswith('"') and value.endswith('"'))
                    or value.endswith(".ToString()")
                    or (value.startswith("ip:") and '"' in value)
                ):
                    lineno = source.count("\n", 0, call.start()) + 1
                    raise AssertionError(
                        f"Legacy string TCP binding argument at {source_file.relative_to(ROOT)}:"
                        f"{lineno}: {value}. Use IPAddress or IPAddress.Parse explicitly."
                    )


def compile_project(code: str, path: Path, *, declarations: str = "") -> subprocess.CompletedProcess[str]:
    (path / "Probe.cs").write_text(PREFIX + code + SUFFIX + declarations, encoding="utf-8")
    return run("dotnet", "build", str(path / "Consumer.csproj"),
               "-c", "Release", "--no-restore", "--verbosity", "minimal", cwd=path)


def verify_sealed_builders(folder: Path) -> None:
    for builder in ("SharpLinkClientBuilder", "SharpLinkServerBuilder", "SharpLinkMultiClusterClientBuilder"):
        rejected = compile_project(
            "", folder, declarations=f"\npublic class ExternalSubclass : {builder} {{ }}\n"
        )
        details = rejected.stdout + rejected.stderr
        errors = re.findall(r"(?m)^.*\berror\s+[A-Z]+\d+.*$", details)
        if rejected.returncode == 0 or not errors or any(
            not re.search(r"Probe\.cs\(\d+,\d+\): error CS0509:", error)
            or "ExternalSubclass" not in error
            or builder not in error
            for error in errors
        ):
            raise RuntimeError(
                f"Expected external inheritance of {builder} to fail only with CS0509:\n"
                + details
            )
        print(f"PASS: external {builder} inheritance rejected with CS0509")


def verify_builder_entry_points(folder: Path) -> None:
    removed = (
        ("new SharpLinkClientBuilder()", "SharpLinkClientBuilder", "CS(?:1729|0122)"),
        ("new SharpLinkServerBuilder()", "SharpLinkServerBuilder", "CS(?:1729|0122)"),
        ("new SharpLinkMultiClusterClientBuilder()", "SharpLinkMultiClusterClientBuilder", "CS(?:1729|0122)"),
        ("typeof(ISharpLinkServerBuilder)", "ISharpLinkServerBuilder", "CS0246"),
        ("typeof(RpcSessionFlushOptions)", "RpcSessionFlushOptions", "CS(?:0122|0246)"),
        ("SharpLinkClientBuilder.Create().UseRetry(policy: null!)", "policy", "CS1739"),
        ("SharpLinkServerBuilder.Create().UseTcp(0).ListenOn(IPAddress.Any)", "ListenOn", "CS1061"),
        ("SharpLinkServerBuilder.Create().UseTcp(0).UseTls(new SslServerAuthenticationOptions())", "UseTls", "CS1061"),
        ("SharpLinkServerBuilder.Create().ListenOnLoopback()", "ListenOnLoopback", "CS1061"),
        ("SharpLinkServerBuilder.Create().ListenOnAnyAddress()", "ListenOnAnyAddress", "CS1061"),
        ("SharpLinkClientBuilder.Create().UseEndpoint(null!, null!)", "UseEndpoint", "CS1061"),
    )
    # A single compilation must reject every old entry point for the expected reason.
    rejected = compile_project("\n".join(f"        _ = {expr};" for expr, _, _ in removed), folder)
    details = rejected.stdout + rejected.stderr
    errors = re.findall(r"(?m)^.*\berror\s+[A-Z]+\d+.*$", details)
    expected = [rf"Probe\.cs\(\d+,\d+\): error {diagnostic}:.*\b{symbol}\b" for _, symbol, diagnostic in removed]
    if (rejected.returncode == 0
            or any(not any(re.search(pattern, error) for error in errors) for pattern in expected)
            or any(not any(re.search(pattern, error) for pattern in expected) for error in errors)):
        raise RuntimeError("Expected only removed builder entry points to fail compilation:\n" + details)
    print("PASS: legacy builder entry points rejected")


def verify_peer_callback(folder: Path) -> None:
    # An Action overload silently discards the task and any failure from RegisterAsync.
    rejected = compile_project("""
        static System.Threading.Tasks.Task RegisterAsync(SharpLink.Abstractions.IPeerSession peer)
            => System.Threading.Tasks.Task.CompletedTask;
        _ = SharpLinkServerBuilder.Create().OnPeerConnected(peer => RegisterAsync(peer));
""", folder)
    details = rejected.stdout + rejected.stderr
    errors = re.findall(r"(?m)^.*\berror\s+[A-Z]+\d+.*$", details)
    if (rejected.returncode == 0
            or not any(re.search(r"error CS0029:.*\bTask\b.*\bValueTask\b", error) for error in errors)
            or any(not re.search(r"Probe\.cs\(\d+,\d+\): error CS(?:0029|1662):", error) for error in errors)):
        raise RuntimeError("Expected an unawaited peer callback to fail Task-to-ValueTask conversion:\n" + details)
    print("PASS: a peer connection callback cannot silently discard a Task")


def verify_host_only_logger_fallbacks(folder: Path) -> None:
    for builder in ("SharpLinkClientBuilder", "SharpLinkServerBuilder", "SharpLinkMultiClusterClientBuilder"):
        rejected = compile_project(
            f"        {builder}.Create().UseLoggerFactoryIfUnset(NullLoggerFactory.Instance);", folder
        )
        details = rejected.stdout + rejected.stderr
        errors = re.findall(r"(?m)^.*\berror\s+[A-Z]+\d+.*$", details)
        if rejected.returncode == 0 or not errors or any(
            not re.search(r"Probe\.cs\(\d+,\d+\): error CS(?:1061|0122):", error)
            or "UseLoggerFactoryIfUnset" not in error
            or builder not in error
            for error in errors
        ):
            raise RuntimeError(
                f"Expected external {builder} logger fallback access to fail only with CS1061/CS0122:\n"
                + details
            )
        print(f"PASS: external {builder}.UseLoggerFactoryIfUnset access rejected")


def verify_no_ambient_context(folder: Path) -> None:
    for expression, diagnostic, symbol in (
        ("SharpLink.Abstractions.SharpLinkCallContext.Current", "CS0234", "SharpLinkCallContext"),
        ("SharpLink.Abstractions.SharpLinkAuthorization.GetRequiredAuthentication()", "CS7036", "GetRequiredAuthentication"),
    ):
        rejected = compile_project(f"        _ = {expression};", folder)
        details = rejected.stdout + rejected.stderr
        errors = re.findall(r"(?m)^.*\berror\s+[A-Z]+\d+.*$", details)
        if rejected.returncode == 0 or not errors or any(
            not re.search(rf"Probe\.cs\(\d+,\d+\): error {diagnostic}:", error) or symbol not in error
            for error in errors
        ):
            raise RuntimeError(f"Expected only {diagnostic} for {expression}:\n" + details)
        print(f"PASS: {expression} rejected with {diagnostic}")


def run_consumer(tfm: str, options, manifest=None) -> None:
    with tempfile.TemporaryDirectory(prefix="sharplink-external-tcp-") as location:
        folder = Path(location).resolve()
        if manifest is not None and ROOT in folder.parents:
            raise ValueError("Use a temporary root outside the source checkout for package checks")
        (folder / "global.json").write_bytes((ROOT / "global.json").read_bytes())
        paths = (CLIENT, SERVER, RUNTIME, HOSTING)
        restore_args = []
        if manifest is None:
            references = [f'    <ProjectReference Include={quoteattr(str(path))} />' for path in paths]
        else:
            version, inventory, verify_assets = manifest
            names = {path.stem for path in paths} | {"SharpLink.Sdk", "SharpLink.Abstractions"}
            if int(version.split(".")[0]) >= 5:
                names.difference_update({"SharpLink.Client", "SharpLink.Server"})
                names.add("SharpLink.Core")
            references = [f'    <PackageReference Include="{name}" Version="[{version}]" />'
                          for name in sorted(names)]
            cache = folder / "obj" / "packages"
            config = folder / "NuGet.config"
            config.write_text(f"""<configuration>
  <packageSources><clear/>
    <add key="release" value={quoteattr(str(options.packages.resolve()))}/>
    <add key="deps" value={quoteattr(str(options.dependencies.resolve()))}/>
  </packageSources>
  <packageSourceMapping>
    <packageSource key="release"><package pattern="SharpLink"/><package pattern="SharpLink.*"/></packageSource>
    <packageSource key="deps"><package pattern="Microsoft.*"/><package pattern="System.*"/></packageSource>
  </packageSourceMapping>
</configuration>""", encoding="utf-8")
            restore_args = ["--configfile", str(config), "--packages", str(cache),
                            "--no-cache", "-p:DisableImplicitNuGetFallbackFolder=true"]
        print(f"Consumer: {tfm}, {'packages' if manifest else 'projects'}")
        (folder / "Consumer.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk">\n'
            '  <PropertyGroup>\n'
            f'    <TargetFramework>{tfm}</TargetFramework>\n'
            '    <Nullable>enable</Nullable>\n'
            '    <ImplicitUsings>enable</ImplicitUsings>\n'
            '  </PropertyGroup>\n'
            '  <ItemGroup>\n'
            + "\n".join(references) + "\n"
            '  </ItemGroup>\n'
            '</Project>\n',
            encoding="utf-8",
        )
        restored = run("dotnet", "restore", str(folder / "Consumer.csproj"),
                       *restore_args, "--verbosity", "minimal", cwd=folder)
        if restored.returncode:
            raise RuntimeError("External consumer restore failed:\n" + restored.stdout + restored.stderr)

        if manifest is not None:
            assets = json.loads((folder / "obj/project.assets.json").read_text(encoding="utf-8-sig"))
            verify_assets(assets, cache, inventory, version, expected=names)
            for name in names:
                target = assets["targets"][tfm][f"{name}/{version}"]
                if list(target["compile"]) != [f"lib/{tfm}/{name}.dll"]:
                    raise ValueError(f"Unexpected compile asset for {name} on {tfm}")

        passed = compile_project(POSITIVE, folder, declarations=EXPLICIT_CONTEXT if manifest else "")
        if passed.returncode:
            raise RuntimeError("Typed Server, Client and standalone Context API compile failed:\n"
                               + passed.stdout + passed.stderr)
        print("PASS: positive Server typed TLS/plain, Client string IP, standalone Context")
        print("PASS: public Client/Server/MultiCluster logger configuration and Hosting registration")

        for name, source in (("plain", NEGATIVE_PLAIN), ("tls", NEGATIVE_TLS)):
            rejected = compile_project(source, folder)
            details = rejected.stdout + rejected.stderr
            errors = re.findall(r"(?m)^.*\berror\s+[A-Z]+\d+.*$", details)
            if rejected.returncode == 0 or not errors or any(
                not re.search(r"Probe\.cs\(\d+,\d+\): error CS(?:1503|1929):", error)
                for error in errors
            ):
                raise RuntimeError(
                    f"Expected only the removed Server {name} string IP API to fail compilation:\n"
                    + details
                )
            print(f"PASS: Server {name} string IP rejected by C# compiler")
        verify_sealed_builders(folder)
        verify_builder_entry_points(folder)
        verify_peer_callback(folder)
        verify_host_only_logger_fallbacks(folder)
        if manifest is not None:
            print("PASS: explicit context, authorization, parent deadlines and server bridge")
            verify_no_ambient_context(folder)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--packages", type=Path)
    parser.add_argument("--dependencies", type=Path)
    parser.add_argument("--commit")
    parser.add_argument("--audit-hashes", type=Path, help="The trusted SHA256SUMS used for verify-public-api")
    options = parser.parse_args()
    if all(value is None for value in vars(options).values()):
        verify_static_contract()
        verify_no_legacy_server_calls_in_checkout()
        run_consumer("net10.0", options)
    else:
        if not (options.packages and options.audit_hashes and options.dependencies and options.dependencies.is_dir()
                and re.fullmatch(r"[0-9a-f]{40}", options.commit or "")):
            parser.error("Supply --packages, --audit-hashes, --dependencies (local feed) and --commit (full SHA)")
        pairs = runpy.run_path(str(ROOT / "eng/verify-package-pairs.py"))
        inventory = pairs["smoke"]["package_manifest"](options.packages, RELEASE, options.commit)
        pairs["check_pins"](options.audit_hashes, inventory)
        for tfm in ("net10.0", "net11.0"):
            run_consumer(tfm, options, (RELEASE, inventory, pairs["verify_assets"]))
    print(f"PASS: {RELEASE} TCP, Builder and logger external-API contracts")


if __name__ == "__main__":
    main()
