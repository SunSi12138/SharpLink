# Runtime interceptor replacement

SharpLink has one ordered interceptor registry per built client or server. Both builders accept `AddInterceptor(ISharpLinkInterceptor)` for an around stage and `AddInterceptor(SharpLinkInterceptorRegistration)` for a selected stage. Call, request, response and stream-item registrations share that order. See the [typed examples](observability.md#全局强类型拦截器).

## Edit one registration

Check for `ISharpLinkTypedInterceptorRegistryProvider` to access a client or server registry. A decorator can forward the same registry as its underlying runtime.

```csharp
using SharpLink.Abstractions;
using SharpLink.Abstractions.Capabilities;

if (client is ISharpLinkTypedInterceptorRegistryProvider { TypedInterceptors: var registry })
{
    var id = registry.Add(SharpLinkInterceptorRegistration.Request<string?>(
        static (text, _) => text?.Trim()));
    registry.SetEnabled(id, false);
    registry.Move(id, 0);
    registry.SetEnabled(id, true);
}
```

`GetSnapshot()` includes disabled entries. Positions are zero-based. Adding the same definition twice creates two IDs. `Replace(id, registration)` keeps the ID, position and enabled state. `Remove`, `Move`, `SetEnabled` and single-entry `Replace` return `false` for a missing ID. An invalid position for an existing entry throws. Each edit publishes independently. Use one whole-list replacement if readers must see several changes together.

## Replace the whole chain

- Use `registry.Replace(registrations)` for an ordered mix of stage types. All entries receive fresh IDs and start enabled. `registry.Clear()` removes all entries.
- Use `client.TryReplaceInterceptors(interceptors)` or `server.TryReplaceInterceptors(interceptors)` for a lifecycle-checked replacement with an `IEnumerable<ISharpLinkInterceptor>`. Every element becomes an around stage. **This also removes existing transforms and stream-item registrations.** Pass an empty sequence to clear everything. Check `Succeeded` and `FailureCode` on the returned result.

```csharp
using SharpLink;
using SharpLink.Abstractions;
using SharpLink.Client;

static SharpLinkRuntimeConfigurationUpdateResult Install(
    ISharpLinkClient client, ISharpLinkInterceptor audit)
    => client.TryReplaceInterceptors([audit]);
```

Both extensions check for `ISharpLinkInterceptorReplacementControl`. An unsupported implementation returns `UnsupportedByImplementation` without enumerating the sequence. Built-in runtimes validate and copy the sequence before entering the lifecycle lock. Null inputs, null elements and enumeration failures throw without publishing a partial chain. A closed lifecycle returns `LifecycleClosed`. Direct registry edits check the same lifecycle at publication. They throw `InvalidOperationException` if the runtime has closed, including when shutdown starts while the caller is supplying registrations. A retained registry still exposes its last snapshot through `GetSnapshot()`. See [control-plane results](control-plane-results.md#live-replacement-of-the-original-interceptor-chain).

## In-flight calls and ownership

Each publication replaces one immutable configuration. Concurrent whole-list writers overwrite one another in publication order. Reading a snapshot and later replacing it is not an atomic edit.

A client captures once when the logical call is created, even for deferred output enumeration. Transport retries use the same call policy. A server captures at invocation setup, after admission. A queued request can therefore pick up a change made while it waited. Once captured, the configuration continues across awaits and stream messages. Removing an entry does not interrupt a running call.

Interceptors remain caller-owned. The runtime does not dispose removed instances. An old generation can still be executing after publication, including after the caller has stopped waiting. Coordinate disposal with completion of those invocations.
