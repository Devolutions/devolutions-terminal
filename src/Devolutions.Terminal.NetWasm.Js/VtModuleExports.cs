using System.Runtime.InteropServices.JavaScript;
using Devolutions.Terminal.Core;

namespace Devolutions.Terminal.NetWasm;

/// <summary>
/// JavaScript API over <see cref="TerminalEngine"/>. Each terminal is an
/// integer handle so no managed object crosses the boundary. Exports are
/// prefixed with <c>vt</c> because all NetWasm exports share one namespace.
/// </summary>
public static partial class VtModuleExports
{
    private const int MaxColumns = 2000;
    private const int MaxRows = 1000;
    private const int MaxHistory = 1_000_000;

    private static readonly Dictionary<int, Session> Sessions = [];
    private static int _nextHandle;

    /// <summary>Creates a terminal and returns its handle.</summary>
    [JSExport("vtCreate")]
    public static int Create(int columns, int rows, int historySize)
    {
        ValidateSize(columns, rows);
        if (historySize < 0 || historySize > MaxHistory)
        {
            throw new ArgumentOutOfRangeException(nameof(historySize));
        }

        var session = new Session(new TerminalEngine(columns, rows, historySize));
        var handle = ++_nextHandle;
        Sessions.Add(handle, session);
        return handle;
    }

    /// <summary>Feeds raw bytes from the application (PTY output) to the terminal.</summary>
    [JSExport("vtFeed")]
    public static void Feed(int handle, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        Get(handle).Engine.Feed(data);
    }

    /// <summary>Feeds a string (encoded as UTF-8) to the terminal.</summary>
    [JSExport("vtFeedText")]
    public static void FeedText(int handle, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Get(handle).Engine.Feed(text);
    }

    [JSExport("vtResize")]
    public static void Resize(int handle, int columns, int rows)
    {
        ValidateSize(columns, rows);
        Get(handle).Engine.Resize(columns, rows);
    }

    /// <summary>Returns the screen (and optionally scrollback) as plain text.</summary>
    [JSExport("vtText")]
    public static string Text(int handle, bool includeHistory) =>
        TerminalBufferExport.ToPlainText(Get(handle).Engine.CreateSnapshot(includeHistory).Buffer);

    /// <summary>Returns the screen, cursor, title and modes as a JSON string.</summary>
    [JSExport("vtSnapshot")]
    public static string Snapshot(int handle, bool includeHistory) =>
        TerminalSnapshotJson.Write(Get(handle).Engine.CreateSnapshot(includeHistory));

    [JSExport("vtTitle")]
    public static string Title(int handle) => Get(handle).Engine.Title;

    /// <summary>
    /// Returns and clears the bytes the terminal wants to send back to the
    /// application (device attribute and status reports and similar).
    /// </summary>
    [JSExport("vtTakeResponses")]
    public static byte[] TakeResponses(int handle)
    {
        var session = Get(handle);
        var bytes = session.Responses.ToArray();
        session.Responses.SetLength(0);
        return bytes;
    }

    /// <summary>Returns and clears the number of BEL characters seen.</summary>
    [JSExport("vtTakeBellCount")]
    public static int TakeBellCount(int handle)
    {
        var session = Get(handle);
        var count = session.BellCount;
        session.BellCount = 0;
        return count;
    }

    [JSExport("vtDispose")]
    public static void Dispose(int handle)
    {
        if (Sessions.Remove(handle, out var session))
        {
            session.Detach();
        }
    }

    private static Session Get(int handle) =>
        Sessions.TryGetValue(handle, out var session)
            ? session
            : throw new ArgumentException($"Unknown terminal handle {handle}.", nameof(handle));

    private static void ValidateSize(int columns, int rows)
    {
        if (columns < 1 || columns > MaxColumns)
        {
            throw new ArgumentOutOfRangeException(nameof(columns));
        }

        if (rows < 1 || rows > MaxRows)
        {
            throw new ArgumentOutOfRangeException(nameof(rows));
        }
    }

    private sealed class Session
    {
        public Session(TerminalEngine engine)
        {
            Engine = engine;
            Engine.ResponseReady += OnResponse;
            Engine.Bell += OnBell;
        }

        public TerminalEngine Engine { get; }
        public MemoryStream Responses { get; } = new();
        public int BellCount { get; set; }

        public void Detach()
        {
            Engine.ResponseReady -= OnResponse;
            Engine.Bell -= OnBell;
            Responses.Dispose();
        }

        private void OnResponse(object? sender, byte[] bytes) => Responses.Write(bytes, 0, bytes.Length);

        private void OnBell(object? sender, EventArgs e) => BellCount++;
    }
}
