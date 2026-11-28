using System.Text;
using Devolutions.Terminal.Core;

namespace Devolutions.Terminal.NetWasm;

/// <summary>
/// dt-vt: the Devolutions Terminal VT engine as a WASI 0.3 command, compiled
/// with NetWasm. It reads a VT byte stream (or an asciicast recording), runs
/// it through <see cref="TerminalEngine"/>, and prints the resulting screen.
/// </summary>
public static class Program
{
    private const string Usage =
        """
        Usage: dt-vt [options] [file]

        Feeds a VT byte stream through the Devolutions Terminal engine and prints
        the final screen. Reads standard input when no file (or "-") is given.

        Options:
          --cols <n>       Screen width (default 80, or the recording's width)
          --rows <n>       Screen height (default 24, or the recording's height)
          --history <n>    Scrollback lines kept by the engine (default 1000)
          --scrollback     Include scrollback in the output
          --cast           Treat the input as an asciicast v2/v3 recording
          --format <f>     text (default) or json
          -h, --help       Show this help
        """;

    public static int Main(string[] args)
    {
        Options options;
        try
        {
            options = Options.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"dt-vt: {ex.Message}");
            Console.Error.WriteLine(Usage);
            return 2;
        }

        if (options.ShowHelp)
        {
            Console.WriteLine(Usage);
            return 0;
        }

        byte[] input;
        try
        {
            input = ReadInput(options.Path);
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"dt-vt: cannot read input: {ex.Message}");
            return 1;
        }
        catch (UnauthorizedAccessException ex)
        {
            Console.Error.WriteLine($"dt-vt: cannot read input: {ex.Message}");
            return 1;
        }

        TerminalEngine engine;
        try
        {
            engine = options.Cast ? Replay(input, options) : Render(input, options);
        }
        catch (FormatException ex)
        {
            Console.Error.WriteLine($"dt-vt: {ex.Message}");
            return 1;
        }

        var snapshot = engine.CreateSnapshot(options.Scrollback);
        var output = options.Json
            ? TerminalSnapshotJson.Write(snapshot)
            : TerminalBufferExport.ToPlainText(snapshot.Buffer);
        var stdout = Console.OpenStandardOutput();
        var bytes = Encoding.UTF8.GetBytes(output + "\n");
        stdout.Write(bytes, 0, bytes.Length);
        stdout.Flush();
        return 0;
    }

    private static TerminalEngine Render(byte[] input, Options options)
    {
        var engine = new TerminalEngine(options.Columns ?? 80, options.Rows ?? 24, options.History);
        engine.Feed(input);
        return engine;
    }

    private static TerminalEngine Replay(byte[] input, Options options)
    {
        AsciicastRecording recording;
        try
        {
            recording = AsciicastRecording.FromJson(Encoding.UTF8.GetString(input));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.Text.Json.JsonException)
        {
            throw new FormatException($"invalid asciicast recording: {ex.Message}", ex);
        }

        var engine = new TerminalEngine(
            options.Columns ?? recording.Width,
            options.Rows ?? recording.Height,
            options.History);
        foreach (var frame in recording.Frames)
        {
            engine.Feed(frame.Data);
        }

        return engine;
    }

    private static byte[] ReadInput(string? path)
    {
        if (path is not null && path != "-")
        {
            // WASI has no file locking, so open without requesting a share lock.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return ReadAll(file);
        }

        using var stdin = Console.OpenStandardInput();
        return ReadAll(stdin);
    }

    private static byte[] ReadAll(Stream stream)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private sealed class Options
    {
        public int? Columns { get; private set; }
        public int? Rows { get; private set; }
        public int History { get; private set; } = 1000;
        public bool Scrollback { get; private set; }
        public bool Cast { get; private set; }
        public bool Json { get; private set; }
        public bool ShowHelp { get; private set; }
        public string? Path { get; private set; }

        public static Options Parse(string[] args)
        {
            var options = new Options();
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                switch (arg)
                {
                    case "-h":
                    case "--help":
                        options.ShowHelp = true;
                        break;
                    case "--cols":
                        options.Columns = ReadPositive(args, ref i, arg, 1, 2000);
                        break;
                    case "--rows":
                        options.Rows = ReadPositive(args, ref i, arg, 1, 1000);
                        break;
                    case "--history":
                        options.History = ReadPositive(args, ref i, arg, 0, 1_000_000);
                        break;
                    case "--scrollback":
                        options.Scrollback = true;
                        break;
                    case "--cast":
                        options.Cast = true;
                        break;
                    case "--format":
                        options.Json = ReadValue(args, ref i, arg) switch
                        {
                            "text" => false,
                            "json" => true,
                            var other => throw new ArgumentException($"unknown format '{other}'"),
                        };
                        break;
                    default:
                        if (arg.StartsWith("--", StringComparison.Ordinal))
                        {
                            throw new ArgumentException($"unknown option '{arg}'");
                        }

                        if (options.Path is not null)
                        {
                            throw new ArgumentException("only one input file may be given");
                        }

                        options.Path = arg;
                        break;
                }
            }

            return options;
        }

        private static string ReadValue(string[] args, ref int i, string name)
        {
            if (i + 1 >= args.Length)
            {
                throw new ArgumentException($"{name} needs a value");
            }

            return args[++i];
        }

        private static int ReadPositive(string[] args, ref int i, string name, int min, int max)
        {
            var text = ReadValue(args, ref i, name);
            if (!int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) ||
                value < min || value > max)
            {
                throw new ArgumentException($"{name} must be an integer from {min} to {max}");
            }

            return value;
        }
    }
}
