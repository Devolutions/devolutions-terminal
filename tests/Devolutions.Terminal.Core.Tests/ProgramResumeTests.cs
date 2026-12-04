using System.Security.Cryptography;
using System.Text;
using Devolutions.Terminal.Core;
using Xunit;

namespace Devolutions.Terminal.Core.Tests;

public sealed class ProgramResumeTests
{
    private const string Token = "dummy-token-replace-me";
    private const long Now = 1795543200;

    [Fact]
    public void AcceptsAReportTerminatedByStOrBel()
    {
        using var engine = CreateEngine(out _);
        engine.Feed(Report($"pid=74877:time={Now}:argv={B64("nvim")},{B64("-S")},{B64("/home/user/.local/state/nvim/s.vim")}"));
        var record = Assert.Single(engine.ProgramResume.Records);
        Assert.Equal(74877, record.ProcessId);
        Assert.Equal(["nvim", "-S", "/home/user/.local/state/nvim/s.vim"], record.Arguments);

        engine.Feed(Report($"pid=74878:time={Now}:argv={B64("lazygit")}:cwd={B64(Absolute("src"))}", bel: true));
        Assert.Equal(2, engine.ProgramResume.Records.Count);
        var lazygit = engine.ProgramResume.Records.Single(record => record.ProcessId == 74878);
        Assert.Equal(Absolute("src"), lazygit.WorkingDirectory);
        Assert.True(lazygit.WorkingDirectoryFromReport);
    }

    [Fact]
    public void AReportSplitAcrossChunksIsDispatchedOnce()
    {
        using var engine = CreateEngine(out _);
        var report = Report($"pid=12:time={Now}:argv={B64("htop")}");
        foreach (var piece in report.Chunk(7))
        {
            engine.Feed(new string(piece));
        }

        Assert.Equal(["htop"], Assert.Single(engine.ProgramResume.Records).Arguments);
    }

    [Fact]
    public void ClearRemovesTheRecordOfItsOwner()
    {
        using var engine = CreateEngine(out _);
        engine.Feed(Report($"pid=74877:time={Now}:argv={B64("nvim")}"));
        engine.Feed(Report($"pid=99:time={Now}:argv={B64("top")}"));
        engine.Feed(Report($"pid=74877:time={Now}:clear=1"));
        Assert.Equal(99, Assert.Single(engine.ProgramResume.Records).ProcessId);
    }

    [Fact]
    public void TheSpecificationMacExampleHashesTheBodyThenTheToken()
    {
        var body = "pid=74877:time=1795543200:clear=1"u8.ToArray();
        var mac = Mac(body);
        Assert.Equal(
            Convert.ToHexStringLower(SHA256.HashData("pid=74877:time=1795543200:clear=1:dummy-token-replace-me"u8)),
            mac);
    }

    [Theory]
    [InlineData("wrong-mac")]
    [InlineData("no-mac")]
    [InlineData("mac-not-last")]
    [InlineData("uppercase-mac")]
    [InlineData("stale-time")]
    [InlineData("future-time")]
    [InlineData("no-time")]
    [InlineData("huge-time")]
    [InlineData("query")]
    public void ReportsThatFailMacOrTimeChangeNothing(string kind)
    {
        using var engine = CreateEngine(out _);
        engine.Feed(Report($"pid=7:time={Now}:argv={B64("vim")}"));
        var before = Assert.Single(engine.ProgramResume.Records);
        var argv = $"argv={B64("./run.sh")}";
        var body = $"pid=7:time={Now}:{argv}";
        var sequence = kind switch
        {
            "wrong-mac" => $"\u001b]7577;{body}:mac={new string('0', 64)}\u001b\\",
            "no-mac" => $"\u001b]7577;{body}\u001b\\",
            "mac-not-last" => $"\u001b]7577;pid=7:mac={Mac(Encoding.ASCII.GetBytes($"pid=7:time={Now}:{argv}"))}:time={Now}:{argv}\u001b\\",
            "uppercase-mac" => $"\u001b]7577;{body}:mac={Mac(Encoding.ASCII.GetBytes(body)).ToUpperInvariant()}\u001b\\",
            "stale-time" => Report($"pid=7:time={Now - 61}:{argv}"),
            "future-time" => Report($"pid=7:time={Now + 61}:{argv}"),
            "no-time" => Report($"pid=7:{argv}"),
            "huge-time" => Report($"pid=7:time=99999999999999999999999:{argv}"),
            "query" => "\u001b]7577;?\u001b\\",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        engine.Feed(sequence);
        Assert.Same(before, Assert.Single(engine.ProgramResume.Records));
    }

    [Theory]
    [InlineData("relative-program")]
    [InlineData("dash-program")]
    [InlineData("empty-argv")]
    [InlineData("empty-program")]
    [InlineData("argv-and-clear")]
    [InlineData("neither")]
    [InlineData("relative-cwd")]
    [InlineData("unknown-need")]
    [InlineData("bad-clear")]
    [InlineData("repeated-key")]
    [InlineData("bad-base64")]
    [InlineData("bad-padding")]
    [InlineData("control-character")]
    [InlineData("invalid-utf8")]
    [InlineData("malformed-pair")]
    public void VerifiedButInvalidReportsRemoveTheOwnersRecord(string kind)
    {
        using var engine = CreateEngine(out _);
        engine.Feed(Report($"pid=7:time={Now}:argv={B64("vim")}"));
        engine.Feed(Report($"pid=8:time={Now}:argv={B64("top")}"));
        var head = $"pid=7:time={Now}";
        var body = kind switch
        {
            "relative-program" => $"{head}:argv={B64("./run.sh")}",
            "dash-program" => $"{head}:argv={B64("-rm")}",
            "empty-argv" => $"{head}:argv=",
            "empty-program" => $"{head}:argv=,{B64("x")}",
            "argv-and-clear" => $"{head}:argv={B64("vim")}:clear=1",
            "neither" => head,
            "relative-cwd" => $"{head}:argv={B64("vim")}:cwd={B64("project")}",
            "unknown-need" => $"{head}:argv={B64("vim")}:need=later",
            "bad-clear" => $"{head}:clear=yes",
            "repeated-key" => $"{head}:argv={B64("vim")}:argv={B64("vim")}",
            "bad-base64" => $"{head}:argv=v-m",
            "bad-padding" => $"{head}:argv=dmlt=",
            "control-character" => $"{head}:argv={B64("vim")},{B64("a\nb")}",
            "invalid-utf8" => $"{head}:argv={B64("vim")},{Convert.ToBase64String([0xC3, 0x28])}",
            "malformed-pair" => $"{head}:argv={B64("vim")}:Bad=1",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        engine.Feed(Report(body));
        Assert.Equal(8, Assert.Single(engine.ProgramResume.Records).ProcessId);
    }

    [Fact]
    public void UnknownKeysAreIgnoredAndKnownNeedsAreAccepted()
    {
        using var engine = CreateEngine(out _);
        engine.Feed(Report($"pid=7:time={Now}:argv={B64("vim")}:future=x:need=argv,cwd"));
        Assert.Equal(["vim"], Assert.Single(engine.ProgramResume.Records).Arguments);
    }

    [Fact]
    public void Base64PaddingIsOptionalButMustBeCorrectWhenPresent()
    {
        using var engine = CreateEngine(out _);
        engine.Feed(Report($"pid=7:time={Now}:argv=dmlt,YQ,YQ==,,eA"));
        Assert.Equal(["vim", "a", "a", "", "x"], Assert.Single(engine.ProgramResume.Records).Arguments);
    }

    [Fact]
    public void AReportOlderThanTheLastAcceptedOneOfItsOwnerIsIgnored()
    {
        using var engine = CreateEngine(out _);
        engine.Feed(Report($"pid=7:time={Now}:argv={B64("new")}"));
        engine.Feed(Report($"pid=7:time={Now - 5}:argv={B64("old")}"));
        Assert.Equal(["new"], Assert.Single(engine.ProgramResume.Records).Arguments);
        engine.Feed(Report($"pid=7:time={Now - 5}:clear=1"));
        Assert.Single(engine.ProgramResume.Records);
    }

    [Fact]
    public void AnOwnerThePtyDoesNotKnowIsRejected()
    {
        using var engine = CreateEngine(out var host);
        engine.Feed(Report($"pid=7:time={Now}:argv={B64("vim")}"));
        host.Owners[7] = TerminalProgramResumeOwner.Invalid;
        engine.Feed(Report($"pid=7:time={Now}:argv={B64("vim")},{B64("x")}"));
        Assert.Empty(engine.ProgramResume.Records);
    }

    [Fact]
    public void WithoutATokenReportsAreIgnored()
    {
        using var engine = new TerminalEngine();
        var diagnostics = new List<TerminalEngineDiagnostic>();
        engine.Diagnostic += (_, diagnostic) => diagnostics.Add(diagnostic);
        engine.Feed(Report($"pid=7:time={Now}:argv={B64("vim")}"));
        Assert.Empty(engine.ProgramResume.Records);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void TerminalResetsAndScreenChangesKeepRecords()
    {
        using var engine = CreateEngine(out _);
        engine.Feed(Report($"pid=7:time={Now}:argv={B64("vim")}"));
        engine.Feed("\u001bc\u001b[!p\u001b[?1049h\u001b[2J\u001b[3J\u001b[?1049l\u001b]133;A\u001b\\");
        engine.Reset();
        Assert.Single(engine.ProgramResume.Records);
    }

    [Fact]
    public void LimitsAcceptTheSpecificationMinimums()
    {
        using var engine = CreateEngine(out _);
        var arguments = Enumerable.Range(0, 64).Select(index => B64(index == 0 ? "prog" : $"argument-{index}"));
        var argv = string.Join(',', arguments);
        var padding = new string('a', Math.Max(0, 2048 - Report($"pid=7:time={Now}:argv={argv}:pad=").Length));
        var report = Report($"pid=7:time={Now}:argv={argv}:pad={padding}");
        Assert.True(report.Length >= 2048);
        engine.Feed(report);
        Assert.Equal(64, Assert.Single(engine.ProgramResume.Records).Arguments.Count);

        var tooMany = string.Join(',', Enumerable.Repeat(B64("x"), TerminalProgramResumeStore.MaximumArguments + 1));
        engine.Feed(Report($"pid=7:time={Now}:argv={tooMany}"));
        Assert.Empty(engine.ProgramResume.Records);
    }

    [Fact]
    public void AReportLongerThanTheParserHoldsIsIgnoredAndTheParserRecovers()
    {
        using var engine = CreateEngine(out _);
        engine.Feed(Report($"pid=7:time={Now}:argv={B64("vim")}"));
        var huge = new string('a', TerminalProgramResumeStore.MaximumSequenceLength);
        engine.Feed(Report($"pid=7:time={Now}:argv={B64("vim")},{B64(huge)}"));
        Assert.Equal(["vim"], Assert.Single(engine.ProgramResume.Records).Arguments);

        engine.Feed("after");
        Assert.Equal("after", engine.Buffer.GetVisibleText().Trim());
    }

    [Fact]
    public void CaptureChoosesTheFirstProcessThenTheOutermostThenTheLatest()
    {
        using var engine = CreateEngine(out var host);
        host.Owners[10] = new(TerminalProgramResumeOwnerStatus.Valid, 1, null, 2);
        host.Owners[11] = new(TerminalProgramResumeOwnerStatus.Valid, 1, null, 1);
        host.Owners[12] = new(TerminalProgramResumeOwnerStatus.Valid, 1, null, 3);
        engine.Feed(Report($"pid=10:time={Now}:argv={B64("a")}"));
        engine.Feed(Report($"pid=11:time={Now}:argv={B64("b")}"));
        engine.Feed(Report($"pid=12:time={Now}:argv={B64("c")}"));
        Assert.Equal(11, engine.ProgramResume.Capture()!.ProcessId);

        host.Owners[13] = new(TerminalProgramResumeOwnerStatus.Valid, 1, null, 0, IsFirstProcess: true);
        engine.Feed(Report($"pid=13:time={Now}:argv={B64("d")}"));
        Assert.Equal(13, engine.ProgramResume.Capture()!.ProcessId);
    }

    [Fact]
    public void TheOwnerDirectoryIsUsedWhenTheReportHasNoCwd()
    {
        using var engine = CreateEngine(out var host);
        host.Owners[7] = new(TerminalProgramResumeOwnerStatus.Valid, 1, Absolute("work"), 0, true);
        engine.Feed(Report($"pid=7:time={Now}:argv={B64("vim")}"));
        var record = Assert.Single(engine.ProgramResume.Records);
        Assert.Equal(Absolute("work"), record.WorkingDirectory);
        Assert.False(record.WorkingDirectoryFromReport);
        Assert.True(record.IsFirstProcess);
    }

    [Fact]
    public void RecordsOutliveTheirOwnerOnlyForTheExitGrace()
    {
        using var engine = CreateEngine(out var host);
        engine.Feed(Report($"pid=7:time={Now}:argv={B64("vim")}"));
        host.Running[7] = false;

        // An owner that exited just before the terminal ended still resumes.
        Assert.NotNull(engine.ProgramResume.Capture());
        host.Now = host.Now.AddSeconds(1);
        Assert.False(engine.ProgramResume.RefreshOwners());
        Assert.NotNull(engine.ProgramResume.Capture());

        host.Now = host.Now.AddSeconds(2);
        Assert.Null(engine.ProgramResume.Capture());
        Assert.True(engine.ProgramResume.RefreshOwners());
        Assert.Empty(engine.ProgramResume.Records);
    }

    [Fact]
    public void ACarriedOverRecordBelongsToTheResumedProgramUntilItReports()
    {
        using var engine = CreateEngine(out _);
        var saved = new TerminalProgramResumeRecord(0, ["vim", "-S", "/s.vim"], null, false, false, 2, null, 0, 0);
        engine.ProgramResume.CarryOver(saved, null, null);
        var carried = engine.ProgramResume.Capture()!;
        Assert.Equal(["vim", "-S", "/s.vim"], carried.Arguments);
        Assert.True(carried.IsFirstProcess);

        engine.Feed(Report($"pid=7:time={Now}:clear=1"));
        Assert.Null(engine.ProgramResume.Capture());
    }

    private static TerminalEngine CreateEngine(out FakeHost host)
    {
        var engine = new TerminalEngine();
        host = new FakeHost();
        engine.ProgramResume.Host = host;
        return engine;
    }

    private static string Report(string body, bool bel = false) =>
        $"\u001b]7577;{body}:mac={Mac(Encoding.ASCII.GetBytes(body))}{(bel ? "\u0007" : "\u001b\\")}";

    private static string Mac(byte[] body) =>
        Convert.ToHexStringLower(SHA256.HashData([.. body, (byte)':', .. Encoding.ASCII.GetBytes(Token)]));

    private static string B64(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=');

    private static string Absolute(string name) =>
        OperatingSystem.IsWindows() ? $@"C:\Users\user\{name}" : $"/home/user/{name}";

    private sealed class FakeHost : ITerminalProgramResumeHost
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.FromUnixTimeSeconds(ProgramResumeTests.Now);

        public Dictionary<int, TerminalProgramResumeOwner> Owners { get; } = [];

        public Dictionary<int, bool> Running { get; } = [];

        public DateTimeOffset UtcNow => Now;

        public bool VerifyMac(ReadOnlySpan<byte> signedBody, ReadOnlySpan<byte> mac) =>
            Convert.FromHexString(Mac(signedBody.ToArray())).AsSpan().SequenceEqual(mac);

        public TerminalProgramResumeOwner ValidateOwner(int processId) =>
            Owners.TryGetValue(processId, out var owner)
                ? owner
                : new(TerminalProgramResumeOwnerStatus.Valid, 1, null, 1);

        public bool? IsOwnerRunning(int processId, long? startTime) =>
            Running.TryGetValue(processId, out var running) ? running : true;
    }
}
