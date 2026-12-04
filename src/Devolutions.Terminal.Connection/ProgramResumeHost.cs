using System.Security.Cryptography;
using System.Text;
using Devolutions.Terminal.Core;

namespace Devolutions.Terminal.Connection;

// The terminal side of OSC 7577 for one pty session: its token, the clock,
// and the process checks that tie a reported pid to this terminal.
public sealed class ProgramResumeHost : ITerminalProgramResumeHost
{
    private const int MaximumAncestorDepth = 64;
    private readonly byte[] _token;
    private readonly Func<int, TerminalProcessInfo?> _inspect;
    private int _rootProcessId;

    // rootProcessId is the process the connection started: the first process
    // on the pty (ConPTY), or the helper that forked it (Unix PTY host, where
    // the first process is the helper's child).
    public ProgramResumeHost(
        string token,
        int rootProcessId,
        bool rootIsPtyHelper,
        Func<int, TerminalProcessInfo?>? inspect = null,
        TimeProvider? timeProvider = null)
    {
        if (!IsValidToken(token))
        {
            throw new ArgumentException("The token must be 22 to 64 characters of [A-Za-z0-9_-].", nameof(token));
        }

        _token = Encoding.ASCII.GetBytes(token);
        RootProcessId = rootProcessId;
        RootIsPtyHelper = rootIsPtyHelper;
        _inspect = inspect ?? TerminalProcessInspector.TryGet;
        TimeProvider = timeProvider ?? TimeProvider.System;
        CanInspect = inspect is not null || TerminalProcessInspector.IsSupported;
    }

    // 0 until the connection has started; reports are then accepted without
    // a pid check, since only a process holding the token can send one.
    public int RootProcessId
    {
        get => Volatile.Read(ref _rootProcessId);
        set => Volatile.Write(ref _rootProcessId, value);
    }

    public bool RootIsPtyHelper { get; }

    public TimeProvider TimeProvider { get; }

    public DateTimeOffset UtcNow => TimeProvider.GetUtcNow();

    private bool CanInspect { get; }

    // 32 characters from a 64-character alphabet: 192 bits from a CSPRNG.
    public static string CreateToken() =>
        RandomNumberGenerator.GetString(
            "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-",
            32);

    public static bool IsValidToken(string? token) =>
        token is { Length: >= 22 and <= 64 } &&
        token.All(static character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');

    public static string ComputeMac(ReadOnlySpan<byte> signedBody, string token)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        HashSigned(signedBody, Encoding.ASCII.GetBytes(token), digest);
        return Convert.ToHexStringLower(digest);
    }

    public bool VerifyMac(ReadOnlySpan<byte> signedBody, ReadOnlySpan<byte> mac)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        HashSigned(signedBody, _token, digest);
        return CryptographicOperations.FixedTimeEquals(digest, mac);
    }

    public TerminalProgramResumeOwner ValidateOwner(int processId)
    {
        var rootProcessId = RootProcessId;
        if (!CanInspect || rootProcessId <= 0)
        {
            return TerminalProgramResumeOwner.Unknown;
        }

        if (processId == rootProcessId && RootIsPtyHelper)
        {
            return TerminalProgramResumeOwner.Invalid;
        }

        var owner = _inspect(processId);
        if (owner is null ||
            (owner.UserId is { } userId && TerminalProcessInspector.CurrentUserId is { } currentUser && userId != currentUser))
        {
            return TerminalProgramResumeOwner.Invalid;
        }

        // Walk up to the first process on the pty. A parent that started after
        // its child is a reused pid, so the chain is broken there.
        var current = owner;
        for (var depth = 0; depth <= MaximumAncestorDepth; depth++)
        {
            var isFirstProcess = RootIsPtyHelper
                ? current.ParentProcessId == rootProcessId
                : current.ProcessId == rootProcessId;
            if (isFirstProcess)
            {
                return new TerminalProgramResumeOwner(
                    TerminalProgramResumeOwnerStatus.Valid,
                    owner.StartTime,
                    owner.WorkingDirectory,
                    depth,
                    depth == 0);
            }

            if (current.ParentProcessId <= 0 || current.ParentProcessId == current.ProcessId)
            {
                break;
            }

            var parent = _inspect(current.ParentProcessId);
            if (parent is null || parent.StartTime > current.StartTime)
            {
                break;
            }

            current = parent;
        }

        return TerminalProgramResumeOwner.Invalid;
    }

    public bool? IsOwnerRunning(int processId, long? startTime)
    {
        if (!CanInspect)
        {
            return null;
        }

        var process = _inspect(processId);
        return process is not null && (startTime is null || process.StartTime == startTime);
    }

    private static void HashSigned(ReadOnlySpan<byte> signedBody, ReadOnlySpan<byte> token, Span<byte> digest)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(signedBody);
        hash.AppendData(":"u8);
        hash.AppendData(token);
        hash.GetHashAndReset(digest);
    }
}
