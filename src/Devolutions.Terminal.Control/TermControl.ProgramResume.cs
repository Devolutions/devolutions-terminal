using Avalonia.Threading;
using Devolutions.Terminal.Connection;
using Devolutions.Terminal.Core;
using Devolutions.Terminal.Settings;

namespace Devolutions.Terminal;

// Program Resume Protocol (OSC 7577): each pty session gets its own token in
// the first process's environment; programs that hold it report how to start
// them again, and a restored layout starts the reported command.
public sealed partial class TermControl
{
    private static readonly TimeSpan ProgramResumeRefreshInterval = TimeSpan.FromSeconds(2);
    private DispatcherTimer? _programResumeTimer;
    private ProgramResumeHost? _programResumeHost;
    // The session runs a restored command; when it ends, the profile's own
    // command starts in its place unless the command was the first process.
    private bool _runningResumedProgram;
    private bool _resumedProgramWasFirstProcess;

    /// <summary>
    /// Whether this terminal can ever be restored (a persisted layout or a
    /// named workspace). Programs are offered OSC7577_TOKEN only when it is.
    /// </summary>
    public bool ProgramResumeAvailable { get; set; }

    /// <summary>
    /// A record from a saved layout, started instead of the profile's command
    /// by the next <see cref="StartAsync(ProfileSettings, int, int)"/>.
    /// </summary>
    public TerminalProgramResumeRecord? PendingProgramResume { get; set; }

    /// <summary>The record a saved layout should restore for this terminal, if any.</summary>
    public TerminalProgramResumeRecord? CaptureProgramResume()
    {
        if (_programResumeHost is null)
        {
            return null;
        }

        lock (_outputLock)
        {
            return Engine.ProgramResume.Capture();
        }
    }

    private bool CanOfferProgramResume(ProfileSettings profile, IRestartableTerminalConnection connection) =>
        ProgramResumeAvailable &&
        profile.AllowProgramResume &&
        // Root and elevated terminals do not accept reports.
        !profile.Elevate &&
        !Environment.IsPrivilegedProcess &&
        (connection is ConPtyConnection || IsUnixPtyConnection(connection));

    private static bool IsUnixPtyConnection(IRestartableTerminalConnection connection) =>
        (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && connection is LinuxPtyConnection;

    // A fresh token for every session start; the engine forgets the records
    // of the previous session.
    private string? PrepareProgramResume(ProfileSettings profile, IRestartableTerminalConnection connection)
    {
        string? token = null;
        ProgramResumeHost? host = null;
        if (CanOfferProgramResume(profile, connection))
        {
            token = ProgramResumeHost.CreateToken();
            host = new ProgramResumeHost(token, 0, rootIsPtyHelper: connection is not ConPtyConnection);
        }

        _programResumeHost = host;
        _runningResumedProgram = false;
        lock (_outputLock)
        {
            Engine.ProgramResume.Clear();
            Engine.ProgramResume.Host = host;
        }

        UpdateProgramResumeTimer();
        return token;
    }

    // Reports that arrive before the process id is known are accepted
    // without the pid check; from here on they must come from this pty.
    private void SetProgramResumeRoot(IRestartableTerminalConnection connection)
    {
        if (_programResumeHost is { } host && connection.ProcessMetadata is { } metadata)
        {
            host.RootProcessId = metadata.ProcessId;
        }
    }

    private TerminalLaunchOptions CreateLaunchOptions(
        ProfileSettings profile,
        int columns,
        int rows,
        string? programResumeToken) =>
        new()
        {
            CommandLine = profile.ExpandCommandline(),
            WorkingDirectory = profile.ExpandStartingDirectory(),
            Columns = columns,
            Rows = rows,
            ReloadEnvironmentVariables = profile.ReloadEnvironmentVariables,
            EnvironmentVariables = BuildTerminalEnvironment(profile, programResumeToken),
            CloseOnExit = ToConnectionPolicy(profile.CloseOnExit),
            Elevate = profile.Elevate,
        };

    internal static TerminalLaunchOptions? CreateResumeLaunchOptions(
        TerminalProgramResumeRecord record,
        TerminalLaunchOptions defaults)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(defaults);
        if (record.Arguments.Count == 0 || defaults.Elevate)
        {
            return null;
        }

        // A directory that no longer exists means the command would run
        // somewhere else: start the profile's command instead.
        if (record.WorkingDirectory is { } directory && !Directory.Exists(directory))
        {
            return null;
        }

        return defaults with
        {
            Arguments = record.Arguments.ToArray(),
            CommandLine = string.Join(' ', record.Arguments),
            WorkingDirectory = record.WorkingDirectory ?? defaults.WorkingDirectory,
            CloseOnExit = record.IsFirstProcess ? defaults.CloseOnExit : TerminalCloseOnExitPolicy.Never,
        };
    }

    private async Task StartSessionAsync(
        IRestartableTerminalConnection connection,
        ProfileSettings profile,
        int columns,
        int rows)
    {
        var token = PrepareProgramResume(profile, connection);
        var options = CreateLaunchOptions(profile, columns, rows, token);
        var record = PendingProgramResume;
        PendingProgramResume = null;
        if (record is not null &&
            _programResumeHost is not null &&
            CreateResumeLaunchOptions(record, options) is { } resumeOptions)
        {
            lock (_outputLock)
            {
                // Until the restored program reports, clears or exits, the
                // record is its own.
                Engine.ProgramResume.CarryOver(record, null, null);
            }

            try
            {
                await connection.StartAsync(resumeOptions).ConfigureAwait(true);
                _runningResumedProgram = true;
                _resumedProgramWasFirstProcess = record.IsFirstProcess;
                SetProgramResumeRoot(connection);
                return;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // A failed resume is not retried: the profile's command starts.
                lock (_outputLock)
                {
                    Engine.ProgramResume.Clear();
                }

                ReportInteractionError("Program resume", exception);
            }
        }

        await connection.StartAsync(options).ConfigureAwait(true);
        SetProgramResumeRoot(connection);
    }

    private async Task<bool> RestartSessionAsync(
        IRestartableTerminalConnection connection,
        CancellationToken cancellationToken)
    {
        if (Profile is not { } profile)
        {
            return false;
        }

        var token = PrepareProgramResume(profile, connection);
        await connection.RestartAsync(
                CreateLaunchOptions(profile, Engine.Columns, Engine.Rows, token),
                cancellationToken)
            .ConfigureAwait(true);
        SetProgramResumeRoot(connection);
        return true;
    }

    // Called under _outputLock when the session ends. A restored command that
    // was not the first process returns to the profile's command, as the shell
    // it ran in would have; so does one that could not be found (126, 127).
    private bool TryContinueAfterResumedProgram(IRestartableTerminalConnection connection, TerminalExitInfo exit)
    {
        if (!_runningResumedProgram ||
            exit.Reason != TerminalExitReason.ProcessExited ||
            (_resumedProgramWasFirstProcess && exit.ExitCode is not (126 or 127)))
        {
            return false;
        }

        _runningResumedProgram = false;
        Dispatcher.UIThread.Post(async () =>
        {
            if (!ReferenceEquals(_connection, connection))
            {
                return;
            }

            try
            {
                _connectionStarting = true;
                try
                {
                    await RestartSessionAsync(connection, CancellationToken.None).ConfigureAwait(true);
                }
                finally
                {
                    _connectionStarting = false;
                }

                FlushPtyResize();
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                ReportInteractionError("Terminal restart", exception);
                SessionExited?.Invoke(this, exit);
            }
        });
        return true;
    }

    private void UpdateProgramResumeTimer()
    {
        if (_programResumeHost is null)
        {
            _programResumeTimer?.Stop();
            return;
        }

        if (_programResumeTimer is null)
        {
            _programResumeTimer = new DispatcherTimer { Interval = ProgramResumeRefreshInterval };
            _programResumeTimer.Tick += (_, _) =>
            {
                lock (_outputLock)
                {
                    // Forget records whose owner exited while the terminal stays open.
                    Engine.ProgramResume.RefreshOwners();
                }
            };
        }

        _programResumeTimer.Start();
    }

    private void StopProgramResume()
    {
        _programResumeTimer?.Stop();
        _programResumeHost = null;
        _runningResumedProgram = false;
        lock (_outputLock)
        {
            Engine.ProgramResume.Clear();
            Engine.ProgramResume.Host = null;
        }
    }
}
