using System.Text;

namespace Devolutions.Terminal.Connection;

// Starts a program from an argument vector (TerminalLaunchOptions.Arguments)
// without letting any element be read as shell source.
public static class ArgumentVectorLaunch
{
    // The fixed script dt-pty-host runs with "sh -lc" when Arguments is set.
    // The vector arrives as positional parameters, so it is data the shell
    // never parses. A POSIX login shell first runs the user's startup files
    // on the pty, then exec replaces it with the program: exec runs only an
    // external program found on PATH, never a function, alias or builtin.
    public const string UnixBootstrapScript =
        "case \"${SHELL##*/}\" in bash|zsh|ksh|mksh|dash|sh) " +
        "exec \"$SHELL\" -l -i -c 'exec \"$@\"' \"$0\" \"$@\";; esac; exec \"$@\"";

    // $0 of the bootstrap shells.
    public const string UnixBootstrapName = "dt-resume";

    public static void Validate(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (arguments.Count == 0 || string.IsNullOrEmpty(arguments[0]))
        {
            throw new ArgumentException("The argument vector must name a program.", nameof(arguments));
        }

        if (arguments[0][0] == '-')
        {
            throw new ArgumentException("The program name must not start with '-'.", nameof(arguments));
        }

        foreach (var argument in arguments)
        {
            ArgumentNullException.ThrowIfNull(argument);
            if (argument.Contains('\0'))
            {
                throw new ArgumentException("An argument must not contain NUL.", nameof(arguments));
            }
        }
    }

    // A command line that CommandLineToArgvW and the Microsoft C runtime split
    // back into exactly these arguments.
    public static string BuildWindowsCommandLine(IReadOnlyList<string> arguments)
    {
        Validate(arguments);
        var builder = new StringBuilder();
        for (var index = 0; index < arguments.Count; index++)
        {
            if (index > 0)
            {
                builder.Append(' ');
            }

            if (index == 0)
            {
                // argv[0] follows simpler rules: it ends at the closing quote
                // and backslashes are literal. A path cannot contain '"'.
                if (arguments[0].Contains('"'))
                {
                    throw new ArgumentException("The program path must not contain '\"'.", nameof(arguments));
                }

                builder.Append('"').Append(arguments[0]).Append('"');
                continue;
            }

            AppendQuotedWindowsArgument(builder, arguments[index]);
        }

        return builder.ToString();
    }

    // Finds the executable a bare name or absolute path refers to on Windows.
    // Only .exe and .com run: CreateProcess would hand .bat and .cmd files to
    // cmd.exe, which would parse the arguments as shell source. The current
    // directory and the application directory are never searched.
    public static string? ResolveWindowsProgram(string program, string? path, string? pathExt)
    {
        ArgumentException.ThrowIfNullOrEmpty(program);
        var extensions = (pathExt ?? ".COM;.EXE")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(IsRunnableWindowsExtension)
            .DefaultIfEmpty(".EXE")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (Path.IsPathFullyQualified(program))
        {
            return FindWindowsCandidate(program, extensions);
        }

        if (program.IndexOfAny(['\\', '/', ':']) >= 0 || program is "." or "..")
        {
            return null;
        }

        foreach (var directory in (path ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = directory.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(trimmed))
            {
                continue;
            }

            if (FindWindowsCandidate(Path.Combine(trimmed, program), extensions) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static string? FindWindowsCandidate(string candidate, IReadOnlyList<string> extensions)
    {
        if (IsRunnableWindowsExtension(Path.GetExtension(candidate)))
        {
            return File.Exists(candidate) ? Path.GetFullPath(candidate) : null;
        }

        foreach (var extension in extensions)
        {
            var withExtension = candidate + extension.ToLowerInvariant();
            if (File.Exists(withExtension))
            {
                return Path.GetFullPath(withExtension);
            }
        }

        return null;
    }

    private static bool IsRunnableWindowsExtension(string extension) =>
        extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".com", StringComparison.OrdinalIgnoreCase);

    private static void AppendQuotedWindowsArgument(StringBuilder builder, string argument)
    {
        if (argument.Length > 0 && argument.AsSpan().IndexOfAny(" \t\n\v\"") < 0)
        {
            builder.Append(argument);
            return;
        }

        builder.Append('"');
        var backslashes = 0;
        foreach (var character in argument)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            if (character == '"')
            {
                builder.Append('\\', (backslashes * 2) + 1).Append('"');
            }
            else
            {
                builder.Append('\\', backslashes).Append(character);
            }

            backslashes = 0;
        }

        builder.Append('\\', backslashes * 2).Append('"');
    }
}
