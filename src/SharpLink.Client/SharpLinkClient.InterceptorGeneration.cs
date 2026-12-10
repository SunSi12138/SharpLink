namespace SharpLink.Client;

internal sealed partial class SharpLinkClient
{
    internal sealed class ClientInterceptorGeneration
    {
        private static readonly SharpLinkClientInvocationDelegate Terminal = InvokeTerminalAsync;

        private readonly ConditionalWeakTable<ClientProxyRegistration, FrozenDictionary<long, ClientTypedRoute>>? _typed;

        private ClientInterceptorGeneration(int count, SharpLinkClientInvocationDelegate entry,
            ConditionalWeakTable<ClientProxyRegistration, FrozenDictionary<long, ClientTypedRoute>>? typed = null)
        {
            Count = count;
            Entry = entry;
            _typed = typed;
        }

        public int Count { get; }
        public SharpLinkClientInvocationDelegate Entry { get; }
        internal ClientInterceptorGeneration WithTypedRoutesFrom(ClientInterceptorGeneration source)
            => ReferenceEquals(_typed, source._typed) ? this : new(Count, Entry, source._typed);

        internal ClientTypedRoute? FindTypedRoute(ClientProxyRegistration? registration, RpcMethodDescriptor method)
        {
            if (_typed is null || registration is null ||
                !_typed.TryGetValue(registration, out var methods) || !methods.TryGetValue(method.MethodId, out var route))
                return null;
            if (route.Method != method)
                throw new InvalidOperationException("The typed interceptor binding does not match the generated method.");
            return route;
        }

        internal ClientInterceptorGeneration WithTypedRoute(
            ClientProxyRegistration registration, long methodId, ClientTypedRoute? replacement)
            => CreateTyped(EnumerateTypedRoutes(registration, methodId, replacement));

        private IEnumerable<ClientTypedRoute> EnumerateTypedRoutes(
            ClientProxyRegistration registration, long methodId, ClientTypedRoute? replacement)
        {
            if (_typed is not null)
            {
                foreach (var entry in _typed)
                    foreach (var (id, route) in entry.Value)
                        if (!ReferenceEquals(registration, entry.Key) || id != methodId)
                            yield return route;
            }
            if (replacement is not null)
                yield return replacement;
        }

        internal static ClientInterceptorGeneration CreateTyped(IEnumerable<ClientTypedRoute> routes)
        {
            var byRegistration = new Dictionary<ClientProxyRegistration, Dictionary<long, ClientTypedRoute>>();
            foreach (var route in routes)
            {
                ArgumentNullException.ThrowIfNull(route);
                if (!byRegistration.TryGetValue(route.Registration, out var methods))
                    byRegistration.Add(route.Registration, methods = new());
                if (!methods.TryAdd(route.Method.MethodId, route))
                    throw new ArgumentException("A typed interceptor binding must be unique within a contract registration.", nameof(routes));
            }
            if (byRegistration.Count == 0)
                return new(0, Terminal);

            // Retired registrations and their generated types must not outlive their proxies
            // just because this client has not reconfigured its interceptor routes.
            var typed = new ConditionalWeakTable<ClientProxyRegistration, FrozenDictionary<long, ClientTypedRoute>>();
            foreach (var (registration, methods) in byRegistration)
                typed.Add(registration, methods.ToFrozenDictionary());
            return new(0, Terminal, typed);
        }

        public static ClientInterceptorGeneration Create(ISharpLinkClientInterceptor[] snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);
            SharpLinkClientInvocationDelegate next = Terminal;
            for (var index = snapshot.Length - 1; index >= 0; index--)
            {
                var node = new ClientInterceptorNode(snapshot[index], next);
                next = node.InvokeAsync;
            }
            return new ClientInterceptorGeneration(snapshot.Length, next);
        }

        private static ValueTask<SharpLinkClientInvocationResult> InvokeTerminalAsync(
            SharpLinkClientInvocationContext context)
            => GetState(context).InvokeComposedTerminalAsync(context);

        private static ClientInterceptorState GetState(SharpLinkClientInvocationContext context)
            => context.InterceptorPipelineState as ClientInterceptorState
                ?? throw new InvalidOperationException("The Client interceptor pipeline state is unavailable.");

        private sealed class ClientInterceptorNode(
            ISharpLinkClientInterceptor interceptor,
            SharpLinkClientInvocationDelegate next)
        {
            public ValueTask<SharpLinkClientInvocationResult> InvokeAsync(
                SharpLinkClientInvocationContext context)
                => GetState(context).InvokeComposedInterceptorAsync(interceptor, next, context);
        }
    }
}
