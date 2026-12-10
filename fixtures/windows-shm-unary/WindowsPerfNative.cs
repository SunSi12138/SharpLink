using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

public static class WindowsPerfNative
{
    public sealed class Relation
    {
        public string Type { get; set; }
        public int Group { get; set; }
        public ulong Mask { get; set; }
        public int Level { get; set; }
        public int SizeBytes { get; set; }
    }

    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern bool GetLogicalProcessorInformationEx(uint relation, IntPtr data, ref int length);

    public static Relation[] Topology()
    {
        int size = 0;
        if (GetLogicalProcessorInformationEx(0xffff, IntPtr.Zero, ref size) ||
            Marshal.GetLastWin32Error() != 122 || size <= 0 || IntPtr.Size != 8)
            throw new InvalidOperationException("Cannot size 64-bit Win32 topology.");
        IntPtr p = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetLogicalProcessorInformationEx(0xffff, p, ref size))
                throw new Win32Exception();
            var result = new List<Relation>();
            for (int offset = 0; offset < size;)
            {
                IntPtr item = IntPtr.Add(p, offset);
                int kind = Marshal.ReadInt32(item), length = Marshal.ReadInt32(item, 4);
                if (length < 8 || offset + length > size) throw new InvalidOperationException("Bad Win32 topology record.");
                offset += length;
                if (kind != 0 && kind != 2 && kind != 3) continue;
                int maskOffset = kind == 2 ? 40 : 32;
                int count = Marshal.ReadInt16(item, maskOffset - 2);
                if (kind == 2 && count == 0) count = 1; // Pre-multigroup CACHE_RELATIONSHIP layout.
                if (count <= 0 || maskOffset + count * 16 > length) throw new InvalidOperationException("Bad topology masks.");
                for (int i = 0; i < count; i++)
                {
                    int b = maskOffset + i * 16;
                    result.Add(new Relation {
                        Type = kind == 0 ? "Core" : kind == 2 ? "Cache" : "Package",
                        Group = Marshal.ReadInt16(item, b + 8),
                        Mask = unchecked((ulong)Marshal.ReadInt64(item, b)),
                        Level = kind == 2 ? Marshal.ReadByte(item, 8) : 0,
                        SizeBytes = kind == 2 ? Marshal.ReadInt32(item, 12) : 0 });
                }
            }
            return result.ToArray();
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    private struct StartInfo
    {
        public int Size;
        public string Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCount, YCount, Fill, Flags;
        public short Show, Reserved2;
        public IntPtr ReservedPtr, StdIn, StdOut, StdErr;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcInfo
    {
        public IntPtr Proc, Thread;
        public uint Pid, Tid;
    }

    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern bool CreateProcessW(string app, StringBuilder command, IntPtr pa, IntPtr ta, bool inherit,
        uint flags, IntPtr environment, string workdir, ref StartInfo si, out ProcInfo pi);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern bool SetProcessAffinityMask(IntPtr p, UIntPtr mask);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern bool GetProcessAffinityMask(IntPtr p, out UIntPtr mask, out UIntPtr system);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern uint WaitForSingleObject(IntPtr p, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern bool GetExitCodeProcess(IntPtr p, out uint code);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr p, uint code);

    // No managed code in a peer runs until Windows accepted and read back its assigned mask.
    public static PinnedProcess Launch(string exe, string[] args, string cwd, ulong affinity)
    {
        var cmd = new StringBuilder(Quote(exe));
        foreach (string arg in args) cmd.Append(' ').Append(Quote(arg));
        var si = new StartInfo { Size = Marshal.SizeOf(typeof(StartInfo)) };
        ProcInfo pi;
        if (!CreateProcessW(exe, cmd, IntPtr.Zero, IntPtr.Zero, false, 0x08000004, IntPtr.Zero, cwd, ref si, out pi))
            throw new Win32Exception();
        bool resumed = false;
        try
        {
            UIntPtr mask, system;
            if (!SetProcessAffinityMask(pi.Proc, new UIntPtr(affinity)) ||
                !GetProcessAffinityMask(pi.Proc, out mask, out system))
                throw new Win32Exception();
            if (mask.ToUInt64() != affinity) throw new InvalidOperationException("Affinity readback mismatch.");
            if (ResumeThread(pi.Thread) != 1)
                throw new Win32Exception();
            resumed = true;
            return new PinnedProcess(pi.Proc, pi.Pid);
        }
        finally
        {
            if (!resumed)
            {
                TerminateProcess(pi.Proc, 1);
                WaitForSingleObject(pi.Proc, 0xffffffff);
                CloseHandle(pi.Proc);
            }
            CloseHandle(pi.Thread);
        }
    }

    public sealed class PinnedProcess : IDisposable
    {
        private IntPtr handle;
        public uint Pid { get; }
        internal PinnedProcess(IntPtr handle, uint pid) { this.handle = handle; Pid = pid; }
        public bool HasExited { get { return WaitForExit(0); } }
        public uint ExitCode {
            get {
                uint code;
                if (!HasExited || !GetExitCodeProcess(handle, out code)) throw new InvalidOperationException("No exit receipt.");
                return code;
            }
        }
        public bool WaitForExit(int milliseconds)
        {
            uint r = WaitForSingleObject(handle, milliseconds == -1 ? 0xffffffff : checked((uint)milliseconds));
            if (r == 0) return true;
            if (r == 258) return false;
            throw new Win32Exception();
        }
        public void Dispose()
        {
            if (handle == IntPtr.Zero) return;
            try {
                if (!HasExited)
                {
                    if (!TerminateProcess(handle, 1) && !HasExited) throw new Win32Exception();
                    WaitForExit(-1);
                }
            } finally { CloseHandle(handle); handle = IntPtr.Zero; }
        }
    }

    private static string Quote(string value)
    {
        if (value.Contains("\"") || value.EndsWith("\\")) throw new ArgumentException("Invalid launch argument.");
        return "\"" + value + "\"";
    }
}
