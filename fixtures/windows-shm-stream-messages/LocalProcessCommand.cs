using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

// Inspect only potential dotnet/python benchmark launchers under normal local
// process query permissions. An inaccessible live process is not treated as idle.
public static class LocalProcessCommand
{
    private const int CommandLineInformation = 60;
    private const uint QueryLimitedInformation = 0x1000;
    private const uint StillActive = 259;
    private const int InvalidParameter = 87;

    public static string Read(int pid)
    {
        var process = OpenProcess(QueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero)
        {
            int error = Marshal.GetLastWin32Error();
            if (error == InvalidParameter) return null; // Process exited after enumeration.
            throw new Win32Exception(error, $"Cannot inspect potential benchmark launcher PID {pid}.");
        }
        try
        {
            NtQueryInformationProcess(process, CommandLineInformation, IntPtr.Zero, 0, out uint needed);
            if (needed < 16 || needed > 65568)
                return IsExited(process) ? null : throw new InvalidOperationException($"Invalid command-line query length for PID {pid}: {needed}.");
            var buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                var status = NtQueryInformationProcess(process, CommandLineInformation, buffer, needed, out _);
                if (status != 0)
                    return IsExited(process) ? null : throw new InvalidOperationException($"Command-line query for PID {pid} returned 0x{status:X8}.");
                var length = (ushort)Marshal.ReadInt16(buffer);
                if (length == 0) return string.Empty;
                var source = Marshal.ReadIntPtr(buffer, 8);
                var offset = source.ToInt64() - buffer.ToInt64();
                if ((length & 1) != 0 || offset < 16 || offset + length > needed)
                    throw new InvalidOperationException($"Malformed command-line reply for PID {pid}.");
                return Marshal.PtrToStringUni(source, length / 2);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { CloseHandle(process); }
    }

    private static bool IsExited(IntPtr handle) => GetExitCodeProcess(handle, out uint code) && code != StillActive;

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr handle, out uint exitCode);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQueryInformationProcess(IntPtr process, int informationClass, IntPtr buffer, uint size, out uint resultSize);
}
