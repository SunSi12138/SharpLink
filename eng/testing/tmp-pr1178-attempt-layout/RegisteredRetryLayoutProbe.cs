using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SharpLink.Client;

namespace SharpLink.Benchmarks;

internal static class RegisteredRetryLayoutProbe
{
    internal static void Run()
    {
        var retry = typeof(SharpLinkClient).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(method => method.Name == "InvokeUnaryWithRetryAsync");
        var type = retry.GetCustomAttribute<AsyncStateMachineAttribute>()!.StateMachineType;
        var sizeOf = typeof(Unsafe).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(method => method.Name == nameof(Unsafe.SizeOf));
        foreach (var (request, response) in new[] { (typeof(int), typeof(int)), (typeof(int), typeof(string)) })
        {
            var closed = type.MakeGenericType(request, response);
            var fields = closed.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .ToDictionary(field => field.Name, field => field.FieldType.ToString());
            Console.WriteLine("RETRY_LAYOUT " + JsonSerializer.Serialize(new
            {
                Request=request.FullName, Response=response.FullName, Size=(int)sizeOf.MakeGenericMethod(closed).Invoke(null,null)!,
                Fields=fields,
            }));
        }
    }
}
