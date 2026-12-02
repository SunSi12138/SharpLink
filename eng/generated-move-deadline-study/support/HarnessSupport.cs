global using System;
global using System.Buffers;
global using System.Collections.Generic;
global using System.IO;
global using System.Threading;
global using System.Threading.Tasks;
global using SharpLink.Abstractions;
global using SharpLink.Runtime;
global using TUnit.Core;

// This restricted harness invokes the repository test methods directly. These
// attributes carry only discovery data; they do not implement TUnit execution.
namespace TUnit.Core
{
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class TestAttribute : Attribute;

    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
    public sealed class ArgumentsAttribute(params object?[] values) : Attribute
    {
        public object?[] Values { get; } = values;
    }

    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
    public sealed class NotInParallelAttribute : Attribute;
}
