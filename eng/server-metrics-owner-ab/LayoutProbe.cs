using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SharpLink.Server;

namespace SharpLink.Benchmarks;

internal static class ServerMetricsOwnerLayoutProbe
{
    internal static void Run()
    {
        var method = typeof(SharpLinkServer).GetMethod("AwaitDispatchRpcCoreAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Cannot find response continuation");
        var stateMachine = method.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType
            ?? throw new InvalidOperationException("Cannot find response state machine");
        var sizeOf = typeof(Unsafe).GetMethod(nameof(Unsafe.SizeOf), BindingFlags.Public | BindingFlags.Static)!;
        foreach (var owner in new[] { typeof(ServerDispatchPermit), typeof(ServerRequestPermit) })
        {
            var closed = stateMachine.MakeGenericType(owner);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                owner = owner.FullName,
                stateMachineBytes = (int)sizeOf.MakeGenericMethod(closed).Invoke(null, null)!,
                fields = closed.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .Select(static f => new { name = f.Name, type = f.FieldType.ToString() }).ToArray()
            }));
        }
    }
}
