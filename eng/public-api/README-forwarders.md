# SDK type forwarding identity gate

The eight *.api.txt baselines preserve public declaration shapes, but a same-shaped
local type does not have the CLR identity of a type forwarded to another assembly.

The packed-DLL extractor now reads ECMA-335 ExportedType/AssemblyRef metadata via
System.Reflection.Metadata rather than relying on runtime GetType() resolution.
`eng/public-api/3.0.0/SharpLink.Sdk.forwarders.txt` is deliberately empty:
3.0 retired the 20 legacy SDK forwarders without moving or removing the contract
types from `SharpLink.Abstractions`. A new forwarder fails the package API gate
on either shipping target. The published 2.0.3 inventory remains historical.
Nested exported type scopes are resolved to their actual parent AssemblyRef.

Only the assembly's **simple name** is compared for forward targets. AssemblyRef
version, culture and token are intentionally ignored by this inventory to avoid
forcing a public API rebaseline for ordinary 3.x package servicing. The existing
package identity gate governs release package versions independently.

To explicitly review an intended forwarding change, run the package API checker
with `--update` against freshly built packages and inspect both the text API
and SDK forwarding inventory diff. Do not rewrite archived 2.0 baselines.

Negative control: add a forwarded type to either SDK TFM while keeping its public
declarations unchanged. The checker must reject the unexpected ExportedType row.
