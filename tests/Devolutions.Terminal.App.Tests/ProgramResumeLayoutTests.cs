using System.Text.Json.Nodes;
using Devolutions.Terminal.App.Models;
using Devolutions.Terminal.Core;
using Devolutions.Terminal.Settings;
using Xunit;

namespace Devolutions.Terminal.App.Tests;

public sealed class ProgramResumeLayoutTests
{
    [Fact]
    public void SavedLayoutsKeepTheResumeCommandOfAPane()
    {
        var record = new TerminalProgramResumeRecord(
            42, ["nvim", "-S", Absolute("s.vim")], Absolute("src"), true, false, 2, 7, 0, 3);
        var session = new TerminalSessionDescriptor
        {
            ProfileName = "Shell",
            Commandline = "pwsh.exe",
            ProgramResume = ProgramResumeLayout.ToDescriptor(record),
        };
        var layout = new TerminalWindowLayoutDescriptor
        {
            Tabs =
            [
                new TabLayoutDescriptor
                {
                    ActiveSessionId = session.SessionId,
                    Root = new PaneLayoutDescriptor { Session = session },
                },
            ],
        };

        var json = TerminalLayoutSerializer.SerializeTabs(layout);
        Assert.Contains("\"programResume\"", json.ToJsonString(), StringComparison.Ordinal);
        var restored = TerminalLayoutSerializer.DeserializeTabs(JsonNode.Parse(json.ToJsonString())!.AsArray())!;
        var resume = restored.Tabs[0].Root.Session!.ProgramResume!;
        Assert.Equal(session.ProgramResume!.Id, resume.Id);
        Assert.Equal(["nvim", "-S", Absolute("s.vim")], resume.Arguments);
        Assert.Equal(Absolute("src"), resume.WorkingDirectory);
        Assert.True(resume.WorkingDirectoryFromReport);
        Assert.Equal(Environment.UserName, resume.User);
        Assert.True(ProgramResumeLayout.CanResume(resume));

        var started = ProgramResumeLayout.ToRecord(resume);
        Assert.Equal(resume.Arguments, started.Arguments);
        Assert.Equal(resume.WorkingDirectory, started.WorkingDirectory);
        Assert.False(started.IsFirstProcess);
    }

    [Fact]
    public void LayoutsWithoutAResumeCommandOmitIt()
    {
        var session = new TerminalSessionDescriptor { ProfileName = "Shell", Commandline = "pwsh.exe" };
        Assert.Null(ProgramResumeLayout.ToDescriptor(null));
        var layout = new TerminalWindowLayoutDescriptor
        {
            Tabs = [new TabLayoutDescriptor { ActiveSessionId = session.SessionId, Root = new() { Session = session } }],
        };
        Assert.DoesNotContain("programResume", TerminalLayoutSerializer.SerializeTabs(layout).ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void RecordsOfAnotherUserOrThatBreakTheReportRulesAreNotResumed()
    {
        ProgramResumeDescriptor Valid() => new()
        {
            Arguments = ["vim"],
            WorkingDirectory = Absolute("src"),
            User = Environment.UserName,
        };

        Assert.True(ProgramResumeLayout.CanResume(Valid()));
        Assert.False(ProgramResumeLayout.CanResume(null));
        Assert.False(ProgramResumeLayout.CanResume(With(Valid(), d => d.User = "someone-else")));
        Assert.False(ProgramResumeLayout.CanResume(With(Valid(), d => d.Arguments = [])));
        Assert.False(ProgramResumeLayout.CanResume(With(Valid(), d => d.Arguments = ["-x"])));
        Assert.False(ProgramResumeLayout.CanResume(With(Valid(), d => d.Arguments = ["vim", "a\nb"])));
        Assert.False(ProgramResumeLayout.CanResume(With(Valid(), d => d.WorkingDirectory = "relative")));
        Assert.False(ProgramResumeLayout.CanResume(With(Valid(), d => d.Id = Guid.Empty)));
    }

    private static ProgramResumeDescriptor With(ProgramResumeDescriptor descriptor, Action<ProgramResumeDescriptor> change)
    {
        change(descriptor);
        return descriptor;
    }

    private static string Absolute(string name) =>
        OperatingSystem.IsWindows() ? $@"C:\Users\user\{name}" : $"/home/user/{name}";
}
