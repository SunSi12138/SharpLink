# Project-reference boundaries

The [production reference policy](project-reference-boundaries.yml) lists every project and every permitted direct `ProjectReference` in SharpLink 5.0. The [guard](../eng/check-project-reference-boundaries.py) denies all other production references. The YAML is authoritative.

## Scope

The guard enumerates `src/**/*.csproj` and compares normalized repository-relative paths with `projects`. Either an extra project or a missing registered project fails the check. There are **15 production projects** in 5.0, comprising thirteen library assemblies in twelve packages, the compiler generator and the CLI tool.

Production projects cannot reference tests, samples, demos or other projects outside the registry. References originating in tests and samples are outside this policy. Test-project topology is tracked separately in #431. See [NuGet package and consumer boundaries](nuget-package-boundaries.md) for package dependencies, framework references and shipped assets.

## Canonical graph

Each arrow points from a project to a direct dependency. Dashed arrows carry the stated restrictions.

```mermaid
graph LR
    Runtime[SharpLink.Runtime] --> Abstractions[SharpLink.Abstractions]
    Compression[SharpLink.Compression.Zstd] --> Runtime
    Client[SharpLink.Client] --> Runtime
    Client --> Abstractions
    Server[SharpLink.Server] --> Runtime
    Server --> Abstractions
    Server --> Client
    Server --> Sdk
    Quic[SharpLink.Transport.Quic] --> Server
    Hosting[SharpLink.Hosting]
    Hosting -. temporary exception .-> Client
    Hosting -. temporary exception .-> Server
    Serializer[SharpLink.Serializer.SharpPack] --> Abstractions
    Sdk[SharpLink.Sdk] --> Abstractions
    Sdk -. analyzer only .-> Generator[SharpLink.Generator]
    Schema[SharpLink.Schema] --> Abstractions
    Dynamic[SharpLink.DynamicClient] --> Client
    Emit[SharpLink.DynamicClient.Emit] --> Dynamic
    Dynamic --> Server
    Dynamic --> Schema
    JsonRpc[SharpLink.Interop.JsonRpc] --> Schema
    JsonRpc --> Server
    JsonRpc --> Client
    Cli[SharpLink.Cli] --> Abstractions
    Cli --> Client
    Cli --> Schema
    Cli --> Dynamic
```

## Exact allowed edges

The 26 declarations below include one conditioned analyzer reference and two temporary Hosting exceptions. All remaining entries use assembly mode. Project names omit the common `SharpLink.` prefix.

| Project | Direct assembly references | Other references |
| --- | --- | --- |
| Abstractions | None | None |
| Runtime | Abstractions | None |
| Compression.Zstd | Runtime | None |
| Client | Abstractions, Runtime | None |
| Server | Abstractions, Client, Runtime, Sdk | None |
| Hosting | Client and Server (by exception) | None |
| Generator | None | None |
| Sdk | Abstractions | Generator, analyzer only |
| Serializer.SharpPack | Abstractions | None |
| Schema | Abstractions | None |
| DynamicClient | Client, Server, Schema | None |
| DynamicClient.Emit | DynamicClient | None |
| Interop.JsonRpc | Client, Server, Schema | None |
| Transport.Quic | Server | None |
| Cli | Abstractions, Client, Schema, DynamicClient | None |

The [Peer RPC listener](../src/SharpLink.Server/PeerRpc/SharpLinkServer.Peer.cs) uses client proxies to issue reverse calls, which requires `Server -> Client`. The reverse project reference stays forbidden. Runtime and Abstractions remain independent of both endpoints. Schema and the JSON-RPC bridge are optional, so the native Server has no project reference to either one. The CLI is a leaf consumer.

Namespace imports do not define project edges. For example, [IService](../src/SharpLink.Abstractions/Sdk/IService.cs) uses the `SharpLink.Sdk` namespace and [IRpcContractChannel](../src/SharpLink.Abstractions/IRpcContractChannel.cs) uses `SharpLink.Abstractions.Generated`. Both compile into `SharpLink.Abstractions.dll`.

## Reference mode semantics

| Mode | Effective `ReferenceOutputAssembly` | Effective `OutputItemType` |
| --- | --- | --- |
| `assembly` | `true` (default when omitted) | Any value except `Analyzer`, including omission |
| `analyzer` | Explicit `false` | `Analyzer` |

The guard normalizes MSBuild booleans and compares the analyzer token case-insensitively. It rejects malformed or conflicting mode metadata. Both fields must be literal on the reference whenever present. Conditions, property expansion, item definitions, updates and metadata filters cannot change the mode. Other metadata, such as `GlobalPropertiesToRemove` on the SDK analyzer, may vary.

## ProjectReference discovery and condition semantics

The guard performs two checks.

1. It reads each project and its repository-owned import closure, including automatic build props and targets, central package props and statically resolvable imports. It follows repository imports regardless of conditions. Every declared `ProjectReference Include` must resolve from a literal path. Wildcards, property expressions, transforms and unresolved paths fail. Each declaration must match a permitted pair and its mode, even when its condition is false.
2. It asks MSBuild for active `ProjectReference` items, including imported items, and checks their resolved paths and effective metadata. This catches changes introduced by evaluation and external SDK inputs.

For example, `PublishAot=true` can omit the SDK analyzer from active items. The declaration still requires analyzer mode. An inactive conditional `Client -> Server` declaration still fails. Direct references such as `Server -> Abstractions` require an explicit entry even when another permitted path reaches the same project.

## Temporary exceptions and technical debt

`Hosting -> Client` and `Hosting -> Server` remain separate assembly-mode exceptions. The Hosting extensions expose both endpoint builders. Issue #337 records the maintainability roadmap for this debt and grants no additional edges. Remove an exception together with the corresponding project reference. A new exception needs a reason and tracking provenance in the YAML.

## Tests and validation evidence

Run the full guard from the repository root with the repository SDK installed.

```sh
python3 eng/check-project-reference-boundaries.py
```

The following offline tests inspect the checked-in declarations and use fixtures for imported and condition-hidden dependencies, metadata mutations, mode mismatches and mocked MSBuild results.

```sh
python3 -B eng/test-project-reference-boundaries.py
python3 -B eng/test-project-reference-boundary-metadata-filters.py
```

The checked-in graph test requires each policy edge to match one declaration, including the analyzer and both exceptions. Active item counts can vary with build properties. The full guard evaluates the actual MSBuild items.

## Changing the boundary

Update the YAML, this inventory and the graph tests together when adding, removing or changing projects or direct dependencies. Review the [NuGet boundaries](nuget-package-boundaries.md) separately when a change affects shipping assets.
