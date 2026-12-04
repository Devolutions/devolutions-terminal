using System.Text;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Devolutions.Terminal.Connection;
using Devolutions.Terminal.Core;
using Devolutions.Terminal.Settings;
using Xunit;

namespace Devolutions.Terminal.Control.Tests;

public sealed class TermControlProgramResumeTests
{
    [AvaloniaFact]
    public async Task AProgramSignsAReportWithTheTokenFromItsEnvironment()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("This end-to-end check runs PowerShell under ConPTY.");
        }

        if (Environment.IsPrivilegedProcess)
        {
            Assert.Skip("An elevated terminal never offers a token; see AnElevatedTerminalOffersNoToken.");
        }

        Assert.Null(Environment.GetEnvironmentVariable(TerminalProgramResumeStore.TokenEnvironmentVariable));
        const string script =
            "$b = 'pid=' + $PID + ':time=' + [DateTimeOffset]::UtcNow.ToUnixTimeSeconds() + " +
            "':argv=' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes('notepad')) + ',' + " +
            "[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes('a; b $(x)'));" +
            "$h = [Security.Cryptography.SHA256]::Create().ComputeHash(" +
            "[Text.Encoding]::ASCII.GetBytes($b + ':' + $env:OSC7577_TOKEN));" +
            "$m = -join ($h | ForEach-Object { $_.ToString('x2') });" +
            "[Console]::Out.Write([char]27 + ']7577;' + $b + ':mac=' + $m + [char]7);" +
            "[Console]::Out.Flush(); Start-Sleep -Seconds 60";
        var control = new TermControl { ProgramResumeAvailable = true };
        try
        {
            await control.StartAsync(PowerShell(script), 120, 30);
            var record = await WaitForAsync(control.CaptureProgramResume);
            Assert.Equal(["notepad", "a; b $(x)"], record.Arguments);
            Assert.True(record.IsFirstProcess);
            Assert.Equal(control.ProcessMetadata!.ProcessId, record.ProcessId);
        }
        finally
        {
            await control.CloseAsync();
        }
    }

    [AvaloniaFact]
    public async Task WithoutASavedLayoutNoTokenIsOffered()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("This end-to-end check runs PowerShell under ConPTY.");
        }

        await AssertNoTokenIsOfferedAsync(new TermControl());
    }

    [AvaloniaFact]
    public async Task AnElevatedTerminalOffersNoToken()
    {
        if (!OperatingSystem.IsWindows() || !Environment.IsPrivilegedProcess)
        {
            Assert.Skip("This check needs an elevated test run on Windows.");
        }

        await AssertNoTokenIsOfferedAsync(new TermControl { ProgramResumeAvailable = true });
    }

    [AvaloniaFact]
    public async Task ARestoredProgramReturnsToTheProfileCommandWhenItExits()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("This end-to-end check runs cmd.exe under ConPTY.");
        }

        var control = new TermControl
        {
            ProgramResumeAvailable = true,
            PendingProgramResume = new TerminalProgramResumeRecord(
                0, ["cmd", "/d", "/c", "exit 3"], Environment.SystemDirectory, true, false, 1, null, 0, 0),
        };
        var exits = 0;
        control.SessionExited += (_, _) => exits++;
        try
        {
            await control.StartAsync(new ProfileSettings { Commandline = "cmd.exe /d /k" }, 80, 24);
            Assert.Null(control.PendingProgramResume);
            var metadata = await WaitForAsync(() =>
                control.ProcessMetadata is { CommandLine: "cmd.exe /d /k" } current && control.IsRunning ? current : null);
            Assert.Equal("cmd.exe /d /k", metadata.CommandLine);
            Assert.Equal(0, exits);
            // The record ended with the restored program.
            Assert.Null(control.CaptureProgramResume());
        }
        finally
        {
            await control.CloseAsync();
        }
    }

    [Fact]
    public void ARecordWhoseDirectoryIsGoneIsNotResumed()
    {
        var defaults = new TerminalLaunchOptions
        {
            CommandLine = "shell",
            WorkingDirectory = Environment.CurrentDirectory,
            CloseOnExit = TerminalCloseOnExitPolicy.Graceful,
        };
        var missing = Path.Combine(Path.GetTempPath(), $"dt-resume-missing-{Guid.NewGuid():N}");
        Assert.Null(TermControl.CreateResumeLaunchOptions(
            new TerminalProgramResumeRecord(0, ["vim"], missing, true, false, 1, null, 0, 0),
            defaults));
        Assert.Null(TermControl.CreateResumeLaunchOptions(
            new TerminalProgramResumeRecord(0, ["vim"], null, false, false, 1, null, 0, 0),
            defaults with { Elevate = true }));

        var nested = TermControl.CreateResumeLaunchOptions(
            new TerminalProgramResumeRecord(0, ["vim", "-S", "x"], null, false, false, 1, null, 0, 0),
            defaults)!;
        Assert.Equal(["vim", "-S", "x"], nested.Arguments);
        Assert.Equal(Environment.CurrentDirectory, nested.WorkingDirectory);
        Assert.Equal(TerminalCloseOnExitPolicy.Never, nested.CloseOnExit);

        var first = TermControl.CreateResumeLaunchOptions(
            new TerminalProgramResumeRecord(0, ["ssh", "devbox"], Path.GetTempPath(), true, true, 0, null, 0, 0),
            defaults)!;
        Assert.Equal(Path.GetTempPath(), first.WorkingDirectory);
        Assert.Equal(TerminalCloseOnExitPolicy.Graceful, first.CloseOnExit);
    }

    private static async Task AssertNoTokenIsOfferedAsync(TermControl control)
    {
        try
        {
            await control.StartAsync(
                PowerShell("[Console]::Out.Write('token=[' + $env:OSC7577_TOKEN + ']'); Start-Sleep -Seconds 60"),
                120,
                30);
            await WaitForAsync(() => control.Engine.Buffer.GetVisibleText().Contains("token=[", StringComparison.Ordinal)
                ? control.Engine.Buffer.GetVisibleText()
                : null);
            Assert.Contains("token=[]", control.Engine.Buffer.GetVisibleText(), StringComparison.Ordinal);
            Assert.Null(control.CaptureProgramResume());
        }
        finally
        {
            await control.CloseAsync();
        }
    }

    private static ProfileSettings PowerShell(string script) => new()
    {
        Commandline = "powershell.exe -NoLogo -NoProfile -NonInteractive -EncodedCommand " +
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script)),
    };

    private static async Task<T> WaitForAsync<T>(Func<T?> probe)
        where T : class
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            Dispatcher.UIThread.RunJobs();
            if (probe() is { } value)
            {
                return value;
            }

            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the terminal.");
            await Task.Delay(50);
        }
    }
}
