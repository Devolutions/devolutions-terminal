using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Devolutions.Terminal.Connection;
using Devolutions.Terminal.Core;
using Xunit;

namespace Devolutions.Terminal.Connection.Tests;

public sealed partial class ProgramResumeConnectionTests
{
    public static bool IsWindows => OperatingSystem.IsWindows();

    [Fact(Skip = "CommandLineToArgvW is Windows-only.", SkipUnless = nameof(IsWindows))]
    public void WindowsCommandLinesSplitBackIntoTheSameArguments()
    {
        string[] arguments =
        [
            @"C:\Program Files\Tool\tool.exe",
            string.Empty,
            "plain",
            "two words",
            "quote\"inside",
            @"trailing\",
            @"trailing slash and space\ ",
            @"back\\""slashes",
            @"\\server\share\dir with space\",
            "tab\there",
            "$(reboot)",
            "a; b",
            "%PATH%",
            "&|<>^",
        ];

        var commandLine = ArgumentVectorLaunch.BuildWindowsCommandLine(arguments);
        Assert.Equal(arguments, SplitWindowsCommandLine(commandLine));
    }

    [Fact]
    public void ProgramNamesThatCouldBeOptionsOrSourceAreRefused()
    {
        Assert.Throws<ArgumentException>(() => ArgumentVectorLaunch.Validate([]));
        Assert.Throws<ArgumentException>(() => ArgumentVectorLaunch.Validate([string.Empty]));
        Assert.Throws<ArgumentException>(() => ArgumentVectorLaunch.Validate(["-c"]));
        Assert.Throws<ArgumentException>(() => ArgumentVectorLaunch.Validate(["vim", "a\0b"]));
        Assert.Throws<ArgumentException>(() => ArgumentVectorLaunch.BuildWindowsCommandLine(["a\"b.exe"]));
    }

    [Fact(Skip = "Windows program lookup is Windows-only.", SkipUnless = nameof(IsWindows))]
    public void WindowsLookupFindsOnlyExecutablesOnPath()
    {
        var root = Directory.CreateTempSubdirectory("dt-resume-");
        try
        {
            var first = Directory.CreateDirectory(Path.Combine(root.FullName, "first"));
            var second = Directory.CreateDirectory(Path.Combine(root.FullName, "second"));
            File.WriteAllText(Path.Combine(first.FullName, "tool.bat"), "@echo off");
            File.WriteAllText(Path.Combine(first.FullName, "script.cmd"), "@echo off");
            File.WriteAllText(Path.Combine(second.FullName, "tool.exe"), string.Empty);
            var path = $"relative;{first.FullName};\"{second.FullName}\"";
            const string pathExt = ".COM;.EXE;.BAT;.CMD";

            Assert.Equal(
                Path.Combine(second.FullName, "tool.exe"),
                ArgumentVectorLaunch.ResolveWindowsProgram("tool", path, pathExt),
                ignoreCase: true);
            Assert.Equal(
                Path.Combine(second.FullName, "tool.exe"),
                ArgumentVectorLaunch.ResolveWindowsProgram("tool.exe", path, pathExt),
                ignoreCase: true);
            // cmd.exe would read the arguments of a batch file as source.
            Assert.Null(ArgumentVectorLaunch.ResolveWindowsProgram("script", path, pathExt));
            Assert.Null(ArgumentVectorLaunch.ResolveWindowsProgram(Path.Combine(first.FullName, "tool.bat"), path, pathExt));
            Assert.Null(ArgumentVectorLaunch.ResolveWindowsProgram(@"first\tool.exe", path, pathExt));
            Assert.Equal(
                Path.Combine(second.FullName, "tool.exe"),
                ArgumentVectorLaunch.ResolveWindowsProgram(Path.Combine(second.FullName, "tool"), null, null),
                ignoreCase: true);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact(Skip = "ConPTY is Windows-only.", SkipUnless = nameof(IsWindows))]
    [SupportedOSPlatform("windows")]
    public async Task ConPtyStartsAnArgumentVectorFoundOnPath()
    {
        await using var connection = new ConPtyConnection();
        var exited = new TaskCompletionSource<TerminalExitInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.SessionExited += (_, exit) => exited.TrySetResult(exit);
        await connection.StartAsync(new TerminalLaunchOptions
        {
            CommandLine = "cmd /d /c exit 9",
            Arguments = ["cmd", "/d", "/c", "exit 9"],
            WorkingDirectory = Environment.SystemDirectory,
            Columns = 80,
            Rows = 24,
            CloseOnExit = TerminalCloseOnExitPolicy.Always,
        });

        var result = await exited.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(9, result.ExitCode);
        Assert.Equal(TerminalExitReason.ProcessExited, result.Reason);
    }

    [Fact(Skip = "ConPTY is Windows-only.", SkipUnless = nameof(IsWindows))]
    [SupportedOSPlatform("windows")]
    public async Task ConPtyRefusesAProgramThatIsNotAnExecutable()
    {
        await using var connection = new ConPtyConnection();
        await Assert.ThrowsAsync<FileNotFoundException>(() => connection.StartAsync(new TerminalLaunchOptions
        {
            CommandLine = "missing",
            Arguments = ["dt-resume-program-that-does-not-exist"],
            Columns = 80,
            Rows = 24,
        }));
    }

    [Fact]
    public void TokensAreLongRandomAndUseTheTokenAlphabet()
    {
        var first = ProgramResumeHost.CreateToken();
        var second = ProgramResumeHost.CreateToken();
        Assert.True(ProgramResumeHost.IsValidToken(first));
        Assert.NotEqual(first, second);
        Assert.False(ProgramResumeHost.IsValidToken("short"));
        Assert.False(ProgramResumeHost.IsValidToken(new string('a', 21)));
        Assert.False(ProgramResumeHost.IsValidToken(new string('a', 65)));
        Assert.False(ProgramResumeHost.IsValidToken(new string('a', 30) + "!"));
        Assert.Throws<ArgumentException>(() => new ProgramResumeHost("short", 1, false));
    }

    [Fact]
    public void TheHostVerifiesTheMacWithItsOwnToken()
    {
        const string token = "dummy-token-replace-me";
        var body = "pid=74877:time=1795543200:clear=1"u8;
        var expected = SHA256.HashData("pid=74877:time=1795543200:clear=1:dummy-token-replace-me"u8);
        Assert.Equal(Convert.ToHexStringLower(expected), ProgramResumeHost.ComputeMac(body, token));

        var host = new ProgramResumeHost(token, 1, false, static _ => null);
        Assert.True(host.VerifyMac(body, expected));
        var other = new ProgramResumeHost(ProgramResumeHost.CreateToken(), 1, false, static _ => null);
        Assert.False(other.VerifyMac(body, expected));
    }

    [Fact]
    public void OwnersMustDescendFromTheFirstProcessOnThePty()
    {
        var processes = new Dictionary<int, TerminalProcessInfo>
        {
            [100] = new(100, 1, 10, null, null),
            [200] = new(200, 100, 20, null, @"/home/user/project"),
            [300] = new(300, 200, 30, null, null),
            [400] = new(400, 999, 40, null, null),
            // Parent 500 started after its child: pid 500 was reused.
            [500] = new(500, 100, 60, null, null),
            [600] = new(600, 500, 50, null, null),
        };
        var host = new ProgramResumeHost(
            ProgramResumeHost.CreateToken(),
            100,
            rootIsPtyHelper: false,
            pid => processes.GetValueOrDefault(pid));

        var first = host.ValidateOwner(100);
        Assert.Equal(TerminalProgramResumeOwnerStatus.Valid, first.Status);
        Assert.True(first.IsFirstProcess);
        Assert.Equal(0, first.Depth);

        var nested = host.ValidateOwner(300);
        Assert.Equal(TerminalProgramResumeOwnerStatus.Valid, nested.Status);
        Assert.False(nested.IsFirstProcess);
        Assert.Equal(2, nested.Depth);
        Assert.Equal(30, nested.StartTime);

        Assert.Equal(TerminalProgramResumeOwnerStatus.Invalid, host.ValidateOwner(400).Status);
        Assert.Equal(TerminalProgramResumeOwnerStatus.Invalid, host.ValidateOwner(600).Status);
        Assert.Equal(TerminalProgramResumeOwnerStatus.Invalid, host.ValidateOwner(12345).Status);

        Assert.True(host.IsOwnerRunning(300, 30));
        Assert.False(host.IsOwnerRunning(300, 31));
        Assert.False(host.IsOwnerRunning(12345, null));
    }

    [Fact]
    public void UnderAPtyHelperTheFirstProcessIsTheHelpersChild()
    {
        var processes = new Dictionary<int, TerminalProcessInfo>
        {
            [100] = new(100, 1, 10, null, null),
            [200] = new(200, 100, 20, null, "/home/user"),
            [300] = new(300, 200, 30, null, null),
        };
        var host = new ProgramResumeHost(
            ProgramResumeHost.CreateToken(),
            100,
            rootIsPtyHelper: true,
            pid => processes.GetValueOrDefault(pid));

        Assert.Equal(TerminalProgramResumeOwnerStatus.Invalid, host.ValidateOwner(100).Status);
        var shell = host.ValidateOwner(200);
        Assert.True(shell.IsFirstProcess);
        Assert.Equal("/home/user", shell.WorkingDirectory);
        Assert.Equal(1, host.ValidateOwner(300).Depth);
    }

    [Fact]
    public void BeforeTheRootIsKnownOwnersAreNotChecked()
    {
        var host = new ProgramResumeHost(ProgramResumeHost.CreateToken(), 0, false, static _ => null);
        Assert.Equal(TerminalProgramResumeOwnerStatus.Unknown, host.ValidateOwner(42).Status);
        host.RootProcessId = 7;
        Assert.Equal(TerminalProgramResumeOwnerStatus.Invalid, host.ValidateOwner(42).Status);
    }

    [Fact]
    public void TheInspectorSeesTheCurrentProcessAndItsParent()
    {
        if (!TerminalProcessInspector.IsSupported)
        {
            Assert.Skip("Process inspection is not supported on this platform.");
        }

        var current = TerminalProcessInspector.TryGet(Environment.ProcessId);
        Assert.NotNull(current);
        Assert.Equal(Environment.ProcessId, current.ProcessId);
        Assert.True(current.ParentProcessId > 0);
        var parent = TerminalProcessInspector.TryGet(current.ParentProcessId);
        if (parent is not null)
        {
            Assert.True(parent.StartTime <= current.StartTime);
        }

        Assert.Null(TerminalProcessInspector.TryGet(-1));
    }

    [Fact]
    public void AStartedProcessIsAnOwnerOfItsOwnRoot()
    {
        if (!TerminalProcessInspector.IsSupported)
        {
            Assert.Skip("Process inspection is not supported on this platform.");
        }

        var host = new ProgramResumeHost(ProgramResumeHost.CreateToken(), Environment.ProcessId, false);
        var owner = host.ValidateOwner(Environment.ProcessId);
        Assert.Equal(TerminalProgramResumeOwnerStatus.Valid, owner.Status);
        Assert.True(owner.IsFirstProcess);
        Assert.True(host.IsOwnerRunning(Environment.ProcessId, owner.StartTime));
    }

    private static string[] SplitWindowsCommandLine(string commandLine)
    {
        var pointer = CommandLineToArgvW(commandLine, out var count);
        Assert.NotEqual(0, pointer);
        try
        {
            var result = new string[count];
            for (var index = 0; index < count; index++)
            {
                result[index] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(pointer, index * IntPtr.Size))!;
            }

            return result;
        }
        finally
        {
            LocalFree(pointer);
        }
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint CommandLineToArgvW(string commandLine, out int count);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint memory);
}
