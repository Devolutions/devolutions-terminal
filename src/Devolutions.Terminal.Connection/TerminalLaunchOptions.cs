namespace Devolutions.Terminal.Connection;

public sealed record TerminalLaunchOptions
{
    public required string CommandLine { get; init; }

    /// <summary>
    /// When set, the connection starts this argument vector and
    /// <see cref="CommandLine"/> only describes the session. Each element
    /// reaches the program as one unchanged argument and is never parsed as
    /// shell source. Element 0 is an absolute path, or a bare name looked up
    /// on PATH of the environment the program starts in.
    /// </summary>
    public IReadOnlyList<string>? Arguments { get; init; }

    public string? WorkingDirectory { get; init; }

    public int Columns { get; init; } = 80;

    public int Rows { get; init; } = 30;

    /// <summary>
    /// Copies the host process environment into the child block. Ignored when
    /// <see cref="ReloadEnvironmentVariables"/> is set, which takes precedence.
    /// </summary>
    public bool InheritEnvironment { get; init; } = true;

    /// <summary>
    /// Regenerates the Windows environment from identity, session, and
    /// registry state instead of inheriting the host process environment.
    /// </summary>
    public bool ReloadEnvironmentVariables { get; init; }

    /// <summary>
    /// Profile overrides applied last. Values are expanded against the
    /// constructed environment, an empty value is a no-op, and a
    /// <see langword="null"/> value deletes the variable.
    /// </summary>
    public IReadOnlyDictionary<string, string?> EnvironmentVariables { get; init; } =
        new Dictionary<string, string?>();

    public TerminalCloseOnExitPolicy CloseOnExit { get; init; } =
        TerminalCloseOnExitPolicy.Automatic;

    public bool IsDefaultTerminalSession { get; init; }

    public bool Elevate { get; init; }
}
