using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Devolutions.Terminal.Connection;

// StartTime is an opaque, OS-specific stamp: equal stamps mean the same
// process, and a parent never has a later stamp than its child.
public sealed record TerminalProcessInfo(
    int ProcessId,
    int ParentProcessId,
    long StartTime,
    uint? UserId,
    string? WorkingDirectory);

public static partial class TerminalProcessInspector
{
    private static readonly Lazy<bool> Supported = new(static () =>
        (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) &&
        // If the OS interface misbehaves here, owners go unchecked rather than all rejected.
        TryGet(Environment.ProcessId) is { } self &&
        self.ProcessId == Environment.ProcessId);

    public static bool IsSupported => Supported.Value;

    // Null when the process does not exist, has exited, or cannot be read.
    public static TerminalProcessInfo? TryGet(int processId)
    {
        if (processId <= 0)
        {
            return null;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                return TryGetWindows(processId);
            }

            if (OperatingSystem.IsLinux())
            {
                return TryGetLinux(processId);
            }

            if (OperatingSystem.IsMacOS())
            {
                return TryGetMacOs(processId);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            DllNotFoundException or EntryPointNotFoundException or FormatException or OverflowException)
        {
        }

        return null;
    }

    public static uint? CurrentUserId
    {
        get
        {
            if (OperatingSystem.IsLinux())
            {
                return TryGetLinux(Environment.ProcessId)?.UserId;
            }

            if (OperatingSystem.IsMacOS())
            {
                return MacOs.getuid();
            }

            return null;
        }
    }

    [SupportedOSPlatform("linux")]
    private static TerminalProcessInfo? TryGetLinux(int processId)
    {
        var directory = $"/proc/{processId.ToString(CultureInfo.InvariantCulture)}";
        var stat = File.ReadAllText($"{directory}/stat");
        // The command name may contain spaces and parentheses: fields follow the last ')'.
        var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
        if (fields.Length < 20 || fields[0] is "Z" or "X" or "x")
        {
            return null;
        }

        uint? userId = null;
        foreach (var line in File.ReadLines($"{directory}/status"))
        {
            if (line.StartsWith("Uid:", StringComparison.Ordinal))
            {
                userId = uint.Parse(
                    line[4..].Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries)[0],
                    CultureInfo.InvariantCulture);
                break;
            }
        }

        string? workingDirectory = null;
        try
        {
            workingDirectory = new DirectoryInfo($"{directory}/cwd").LinkTarget;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }

        return new TerminalProcessInfo(
            processId,
            int.Parse(fields[1], CultureInfo.InvariantCulture),
            long.Parse(fields[19], CultureInfo.InvariantCulture),
            userId,
            workingDirectory);
    }

    [SupportedOSPlatform("macos")]
    private static unsafe TerminalProcessInfo? TryGetMacOs(int processId)
    {
        // struct proc_bsdinfo from <sys/proc_info.h>.
        const int procPidTbsdInfo = 3;
        const int size = 136;
        var buffer = stackalloc byte[size];
        if (MacOs.proc_pidinfo(processId, procPidTbsdInfo, 0, buffer, size) != size)
        {
            return null;
        }

        var reportedId = *(uint*)(buffer + 12);
        var status = *(uint*)(buffer + 4);
        const uint zombie = 5;
        if (reportedId != (uint)processId || status == zombie)
        {
            return null;
        }

        var startSeconds = *(ulong*)(buffer + 120);
        var startMicroseconds = *(ulong*)(buffer + 128);
        return new TerminalProcessInfo(
            processId,
            (int)*(uint*)(buffer + 16),
            checked((long)((startSeconds * 1_000_000) + startMicroseconds)),
            *(uint*)(buffer + 20),
            null);
    }

    [SupportedOSPlatform("windows")]
    private static TerminalProcessInfo? TryGetWindows(int processId)
    {
        const uint processQueryLimitedInformation = 0x1000;
        const uint stillActive = 259;
        var handle = Windows.OpenProcess(processQueryLimitedInformation, false, (uint)processId);
        if (handle == 0)
        {
            return null;
        }

        try
        {
            if (!Windows.GetExitCodeProcess(handle, out var exitCode) || exitCode != stillActive ||
                !Windows.GetProcessTimes(handle, out var creation, out _, out _, out _))
            {
                return null;
            }

            var information = default(Windows.ProcessBasicInformation);
            if (Windows.NtQueryInformationProcess(
                    handle,
                    0,
                    ref information,
                    Marshal.SizeOf<Windows.ProcessBasicInformation>(),
                    out _) != 0)
            {
                return null;
            }

            return new TerminalProcessInfo(
                processId,
                (int)information.InheritedFromUniqueProcessId,
                creation,
                null,
                null);
        }
        finally
        {
            Windows.CloseHandle(handle);
        }
    }

    [SupportedOSPlatform("macos")]
    private static unsafe partial class MacOs
    {
        [LibraryImport("/usr/lib/libSystem.dylib")]
        internal static partial int proc_pidinfo(int pid, int flavor, ulong arg, void* buffer, int bufferSize);

        [LibraryImport("/usr/lib/libSystem.dylib")]
        internal static partial uint getuid();
    }

    [SupportedOSPlatform("windows")]
    private static partial class Windows
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct ProcessBasicInformation
        {
            public nint ExitStatus;
            public nint PebBaseAddress;
            public nint AffinityMask;
            public nint BasePriority;
            public nuint UniqueProcessId;
            public nuint InheritedFromUniqueProcessId;
        }

        [LibraryImport("kernel32.dll", SetLastError = true)]
        internal static partial nint OpenProcess(
            uint desiredAccess,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
            uint processId);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool GetExitCodeProcess(nint process, out uint exitCode);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool GetProcessTimes(
            nint process,
            out long creationTime,
            out long exitTime,
            out long kernelTime,
            out long userTime);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool CloseHandle(nint handle);

        [LibraryImport("ntdll.dll")]
        internal static partial int NtQueryInformationProcess(
            nint process,
            int informationClass,
            ref ProcessBasicInformation information,
            int informationLength,
            out int returnLength);
    }
}
