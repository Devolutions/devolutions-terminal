using System.Globalization;
using System.Text;
using System.Text.Unicode;

namespace Devolutions.Terminal.Core;

// Program Resume Protocol (OSC 7577): a program that holds the terminal's
// OSC7577_TOKEN tells the terminal how to start it again after a restart.
// https://www.superlogical.com/rex/docs/build/program-resume
//
// Core verifies and parses reports and keeps the records. The token, the clock
// and process lookups belong to the host, so Core stays free of cryptography
// and process APIs (it also compiles to WebAssembly).

public enum TerminalProgramResumeOwnerStatus
{
    // The host cannot look up processes; the report is accepted without a pid check.
    Unknown,
    Valid,
    Invalid,
}

public sealed record TerminalProgramResumeOwner(
    TerminalProgramResumeOwnerStatus Status,
    long? StartTime = null,
    string? WorkingDirectory = null,
    int? Depth = null,
    bool IsFirstProcess = false)
{
    public static TerminalProgramResumeOwner Unknown { get; } = new(TerminalProgramResumeOwnerStatus.Unknown);

    public static TerminalProgramResumeOwner Invalid { get; } = new(TerminalProgramResumeOwnerStatus.Invalid);
}

public interface ITerminalProgramResumeHost
{
    DateTimeOffset UtcNow { get; }

    // Hashes signedBody, ":" and the token with SHA-256 and compares the
    // digest with mac (32 bytes) in constant time.
    bool VerifyMac(ReadOnlySpan<byte> signedBody, ReadOnlySpan<byte> mac);

    // Checks that pid belongs to this terminal: alive, same user, started
    // from the terminal's first process.
    TerminalProgramResumeOwner ValidateOwner(int processId);

    // Whether the owner is still the process that reported: false when it
    // exited or its pid now belongs to a process with another start time,
    // null when the host cannot tell.
    bool? IsOwnerRunning(int processId, long? startTime);
}

public sealed record TerminalProgramResumeRecord(
    int ProcessId,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory,
    bool WorkingDirectoryFromReport,
    bool IsFirstProcess,
    int? Depth,
    long? OwnerStartTime,
    long ReportTime,
    long Sequence)
{
    public DateTimeOffset? OwnerExitedAt { get; init; }
}

public enum TerminalProgramResumeOutcome
{
    // No effect at all: no token, bad mac, stale time, or a truncated report.
    Ignored,
    // Verified but not accepted; every record of the owner was removed.
    Rejected,
    Accepted,
    Cleared,
}

public readonly record struct TerminalProgramResumeResult(
    TerminalProgramResumeOutcome Outcome,
    string Reason,
    bool Changed);

public sealed class TerminalProgramResumeStore
{
    public const int Command = 7577;
    public const string TokenEnvironmentVariable = "OSC7577_TOKEN";
    // The spec's minimums are 2048 bytes and 64 elements; accept more.
    public const int MaximumSequenceLength = 16 * 1024;
    public const int MaximumArguments = 256;
    public static readonly TimeSpan TimeWindow = TimeSpan.FromSeconds(60);
    // An owner that exited this shortly before the terminal ended still counts as running.
    public static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(2);

    private const int MacHexLength = 64;
    private const int MaximumRecords = 16;
    private const int MaximumTrackedProcesses = 64;
    private static readonly string[] SupportedKeys = ["pid", "time", "mac", "argv", "cwd", "clear", "need"];

    private readonly Dictionary<int, TerminalProgramResumeRecord> _records = [];
    private readonly Dictionary<int, long> _lastAcceptedTimes = [];
    private readonly Queue<int> _lastAcceptedOrder = new();
    // A record carried over from a resume whose new owner pid is not known
    // (the first process on the pty). Any accepted report supersedes it.
    private TerminalProgramResumeRecord? _carried;
    private long _sequence;

    public ITerminalProgramResumeHost? Host { get; set; }

    public bool HasRecords => _records.Count > 0 || _carried is not null;

    public IReadOnlyCollection<TerminalProgramResumeRecord> Records =>
        _carried is null ? [.. _records.Values] : [.. _records.Values, _carried];

    public TerminalProgramResumeResult Apply(ReadOnlySpan<byte> body, int sequenceLength)
    {
        var host = Host;
        if (host is null)
        {
            return Ignore("Program resume is not enabled for this terminal.");
        }

        if (sequenceLength > MaximumSequenceLength)
        {
            return Ignore("The report is longer than the terminal accepts.");
        }

        // Verify the mac over the exact bytes before decoding anything else.
        var macIndex = body.LastIndexOf(":mac="u8);
        if (macIndex < 0)
        {
            return Ignore("The report has no mac, or mac is not the last key.");
        }

        var macHex = body[(macIndex + 5)..];
        Span<byte> mac = stackalloc byte[MacHexLength / 2];
        if (!TryDecodeLowerHex(macHex, mac))
        {
            return Ignore("The mac is not 64 lowercase hexadecimal digits.");
        }

        var signed = body[..macIndex];
        if (!host.VerifyMac(signed, mac))
        {
            return Ignore("The mac does not match.");
        }

        var pairs = new List<KeyValuePair<string, string>>();
        var malformed = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var duplicate = false;
        foreach (var range in Split(signed, (byte)':'))
        {
            var pair = signed[range];
            var equals = pair.IndexOf((byte)'=');
            if (equals <= 0 || !IsKey(pair[..equals]) || !IsValue(pair[(equals + 1)..]))
            {
                malformed = true;
                continue;
            }

            var key = Encoding.ASCII.GetString(pair[..equals]);
            if (!seen.Add(key))
            {
                duplicate = true;
            }

            pairs.Add(new(key, Encoding.ASCII.GetString(pair[(equals + 1)..])));
        }

        var times = pairs.Where(static pair => pair.Key == "time").ToArray();
        if (times.Length != 1 ||
            !TryParsePositive(times[0].Value, long.MaxValue, out var time))
        {
            return Ignore("The report has no usable time.");
        }

        var now = host.UtcNow.ToUnixTimeSeconds();
        if (time > now + (long)TimeWindow.TotalSeconds || time < now - (long)TimeWindow.TotalSeconds)
        {
            return Ignore("The report time is outside the terminal's time window.");
        }

        var pids = pairs.Where(static pair => pair.Key == "pid").ToArray();
        int? pid = pids.Length == 1 && TryParsePositive(pids[0].Value, int.MaxValue, out var parsedPid)
            ? (int)parsedPid
            : null;
        if (pid is { } knownPid &&
            _lastAcceptedTimes.TryGetValue(knownPid, out var lastTime) &&
            time < lastTime)
        {
            return Ignore("The report is older than the last accepted report of its owner.");
        }

        // The mac and the time passed: from here an unusable report is
        // rejected, which removes every record of its owner.
        if (pid is null)
        {
            return Reject(null, "The report has no usable pid.");
        }

        if (malformed)
        {
            return Reject(pid, "The report is not a list of key=value pairs.");
        }

        if (duplicate || seen.Contains("mac"))
        {
            return Reject(pid, "The report repeats a key.");
        }

        var values = pairs.ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
        if (values.TryGetValue("need", out var need))
        {
            foreach (var name in need.Split(','))
            {
                if (!IsKey(Encoding.ASCII.GetBytes(name)) || !SupportedKeys.Contains(name))
                {
                    return Reject(pid, $"The report needs '{name}', which this terminal does not implement.");
                }
            }
        }

        var hasArgv = values.TryGetValue("argv", out var argvValue);
        var hasClear = values.TryGetValue("clear", out var clearValue);
        if (hasArgv == hasClear)
        {
            return Reject(pid, "The report must carry exactly one of argv and clear.");
        }

        if (hasClear && clearValue != "1")
        {
            return Reject(pid, "clear must be 1.");
        }

        string[] arguments = [];
        if (hasArgv && !TryDecodeArguments(argvValue!, out arguments, out var argvError))
        {
            return Reject(pid, argvError);
        }

        string? reportedDirectory = null;
        if (values.TryGetValue("cwd", out var cwdValue))
        {
            if (!TryDecodeText(cwdValue, out reportedDirectory) || !IsAbsolutePath(reportedDirectory))
            {
                return Reject(pid, "cwd must be the base64 of an absolute path.");
            }
        }

        var owner = host.ValidateOwner(pid.Value);
        if (owner.Status == TerminalProgramResumeOwnerStatus.Invalid)
        {
            return Reject(pid, "The pid does not belong to a program running in this terminal.");
        }

        RememberAcceptedTime(pid.Value, time);
        var supersededCarried = _carried is not null;
        _carried = null;
        if (hasClear)
        {
            var removed = _records.Remove(pid.Value);
            return new(TerminalProgramResumeOutcome.Cleared, "The record was cleared.", removed || supersededCarried);
        }

        if (!_records.ContainsKey(pid.Value) && _records.Count >= MaximumRecords)
        {
            var oldest = _records.Values.MinBy(static record => record.Sequence)!;
            _records.Remove(oldest.ProcessId);
        }

        var workingDirectory = reportedDirectory ??
            (owner.WorkingDirectory is { } ownerDirectory && IsAbsolutePath(ownerDirectory) ? ownerDirectory : null);
        _records[pid.Value] = new TerminalProgramResumeRecord(
            pid.Value,
            arguments,
            workingDirectory,
            reportedDirectory is not null,
            owner.IsFirstProcess,
            owner.Depth,
            owner.StartTime,
            time,
            ++_sequence);
        return new(TerminalProgramResumeOutcome.Accepted, "The record was saved.", true);
    }

    // Marks owners that exited and drops records whose owner exited more than
    // ExitGrace ago. Returns whether a record was removed.
    public bool RefreshOwners()
    {
        var host = Host;
        if (host is null || _records.Count == 0)
        {
            return false;
        }

        var now = host.UtcNow;
        var removed = false;
        foreach (var record in _records.Values.ToArray())
        {
            if (record.OwnerExitedAt is { } exitedAt)
            {
                if (now - exitedAt > ExitGrace)
                {
                    _records.Remove(record.ProcessId);
                    removed = true;
                }

                continue;
            }

            if (host.IsOwnerRunning(record.ProcessId, record.OwnerStartTime) == false)
            {
                _records[record.ProcessId] = record with { OwnerExitedAt = now };
            }
        }

        return removed;
    }

    // The record to restore for this terminal: at most one, since a pty has
    // one foreground job. The first process wins, then the outermost owner
    // (an ancestor over its descendants), then the latest report.
    public TerminalProgramResumeRecord? Capture()
    {
        var now = Host?.UtcNow;
        if (Host is not null)
        {
            foreach (var record in _records.Values.ToArray())
            {
                if (record.OwnerExitedAt is null &&
                    Host.IsOwnerRunning(record.ProcessId, record.OwnerStartTime) == false)
                {
                    _records[record.ProcessId] = record with { OwnerExitedAt = now };
                }
            }
        }

        return Records
            .Where(record => record.OwnerExitedAt is not { } exitedAt ||
                now is null ||
                now.Value - exitedAt <= ExitGrace)
            .OrderByDescending(static record => record.IsFirstProcess)
            .ThenBy(static record => record.Depth ?? int.MaxValue)
            .ThenByDescending(static record => record.Sequence)
            .FirstOrDefault();
    }

    // After a resume the record belongs to the started process until it
    // reports, clears or exits. processId is null when the host does not know
    // the pid of the resumed program.
    public void CarryOver(TerminalProgramResumeRecord record, int? processId, long? startTime)
    {
        ArgumentNullException.ThrowIfNull(record);
        Clear();
        var carried = record with
        {
            ProcessId = processId ?? 0,
            IsFirstProcess = true,
            Depth = 0,
            OwnerStartTime = startTime,
            Sequence = ++_sequence,
            OwnerExitedAt = null,
        };
        if (processId is { } pid)
        {
            _records[pid] = carried;
        }
        else
        {
            _carried = carried;
        }
    }

    public bool Clear()
    {
        var changed = HasRecords;
        _records.Clear();
        _lastAcceptedTimes.Clear();
        _lastAcceptedOrder.Clear();
        _carried = null;
        return changed;
    }

    public static bool IsAbsolutePath(string path) =>
        path.Length > 0 && Path.IsPathFullyQualified(path);

    private TerminalProgramResumeResult Reject(int? pid, string reason)
    {
        var removed = pid is { } owner && _records.Remove(owner);
        return new(TerminalProgramResumeOutcome.Rejected, reason, removed);
    }

    private static TerminalProgramResumeResult Ignore(string reason) =>
        new(TerminalProgramResumeOutcome.Ignored, reason, false);

    private void RememberAcceptedTime(int pid, long time)
    {
        if (!_lastAcceptedTimes.ContainsKey(pid))
        {
            while (_lastAcceptedOrder.Count >= MaximumTrackedProcesses)
            {
                var evicted = _lastAcceptedOrder.Dequeue();
                if (!_records.ContainsKey(evicted))
                {
                    _lastAcceptedTimes.Remove(evicted);
                }
                else
                {
                    _lastAcceptedOrder.Enqueue(evicted);
                    break;
                }
            }

            _lastAcceptedOrder.Enqueue(pid);
        }

        _lastAcceptedTimes[pid] = time;
    }

    private static bool TryDecodeArguments(string value, out string[] arguments, out string error)
    {
        arguments = [];
        var elements = value.Split(',');
        if (value.Length == 0)
        {
            error = "argv must contain at least one element.";
            return false;
        }

        if (elements.Length > MaximumArguments)
        {
            error = $"argv has more than {MaximumArguments} elements.";
            return false;
        }

        var decoded = new string[elements.Length];
        for (var index = 0; index < elements.Length; index++)
        {
            if (!TryDecodeText(elements[index], out decoded[index]))
            {
                error = "An argv element is not base64 of UTF-8 text without control characters.";
                return false;
            }
        }

        if (!IsProgram(decoded[0]))
        {
            error = "argv[0] must be a bare command name or an absolute path.";
            return false;
        }

        arguments = decoded;
        error = string.Empty;
        return true;
    }

    private static bool IsProgram(string program)
    {
        if (program.Length == 0)
        {
            return false;
        }

        if (IsAbsolutePath(program))
        {
            return true;
        }

        // A bare name is looked up on PATH; anything relative is rejected.
        return program[0] != '-' &&
            program is not ("." or "..") &&
            program.IndexOf('/') < 0 &&
            (!OperatingSystem.IsWindows() || program.IndexOfAny(['\\', ':']) < 0);
    }

    private static bool TryDecodeText(string value, out string text)
    {
        text = string.Empty;
        if (value.Length == 0)
        {
            return true;
        }

        var padding = value.IndexOf('=');
        if (padding >= 0)
        {
            // Padding is optional, but when present it must be correct.
            if (value.Length % 4 != 0 || value.AsSpan(padding).ContainsAnyExcept('='))
            {
                return false;
            }
        }
        else if (value.Length % 4 == 1)
        {
            return false;
        }
        else if (value.Length % 4 != 0)
        {
            value += new string('=', 4 - (value.Length % 4));
        }

        foreach (var character in value)
        {
            if (!(char.IsAsciiLetterOrDigit(character) || character is '+' or '/' or '='))
            {
                return false;
            }
        }

        var bytes = new byte[(value.Length / 4) * 3];
        if (!Convert.TryFromBase64String(value, bytes, out var written) ||
            !Utf8.IsValid(bytes.AsSpan(0, written)))
        {
            return false;
        }

        text = Encoding.UTF8.GetString(bytes, 0, written);
        foreach (var character in text)
        {
            if (character < 0x20 || character is >= '\u007f' and <= '\u009f')
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryParsePositive(string value, long maximum, out long result)
    {
        result = 0;
        if (value.Length == 0 || value[0] is < '1' or > '9')
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!char.IsAsciiDigit(character))
            {
                return false;
            }
        }

        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result) &&
            result <= maximum;
    }

    private static bool TryDecodeLowerHex(ReadOnlySpan<byte> hex, Span<byte> destination)
    {
        if (hex.Length != destination.Length * 2)
        {
            return false;
        }

        for (var index = 0; index < destination.Length; index++)
        {
            var high = LowerHexValue(hex[index * 2]);
            var low = LowerHexValue(hex[(index * 2) + 1]);
            if (high < 0 || low < 0)
            {
                return false;
            }

            destination[index] = (byte)((high << 4) | low);
        }

        return true;
    }

    private static int LowerHexValue(byte value) => value switch
    {
        >= (byte)'0' and <= (byte)'9' => value - '0',
        >= (byte)'a' and <= (byte)'f' => value - 'a' + 10,
        _ => -1,
    };

    private static bool IsKey(ReadOnlySpan<byte> key)
    {
        if (key.IsEmpty)
        {
            return false;
        }

        foreach (var value in key)
        {
            if (value is < (byte)'a' or > (byte)'z')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsValue(ReadOnlySpan<byte> value)
    {
        foreach (var character in value)
        {
            if (!(character is >= (byte)'A' and <= (byte)'Z' ||
                  character is >= (byte)'a' and <= (byte)'z' ||
                  character is >= (byte)'0' and <= (byte)'9' ||
                  character is (byte)'_' or (byte)'.' or (byte)',' or (byte)'+' or (byte)'/' or (byte)'=' or (byte)'-'))
            {
                return false;
            }
        }

        return true;
    }

    private static List<Range> Split(ReadOnlySpan<byte> value, byte separator)
    {
        var ranges = new List<Range>();
        var start = 0;
        for (var index = 0; index <= value.Length; index++)
        {
            if (index == value.Length || value[index] == separator)
            {
                ranges.Add(start..index);
                start = index + 1;
            }
        }

        return ranges;
    }
}
