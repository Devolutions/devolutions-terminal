using Devolutions.Terminal.App.Models;
using Devolutions.Terminal.Core;
using Xunit;

namespace Devolutions.Terminal.App.Tests;

public sealed class ProgramActivityTests
{
    [Fact]
    public void FinishedAndFailedRecordsStopShowingOnceSeenUntilTheyChange()
    {
        using var engine = new TerminalEngine();
        var pane = new PanePresentationState { Title = "Build" };
        Assert.Single(Report(engine, pane, "state=done:app=cargo:msg=T2s"));
        var activity = ProgramActivity.Select([pane]);
        Assert.Equal(ProgramActivityKind.Done, activity.Kind);
        Assert.True(activity.NeedsAttention);

        Assert.True(pane.MarkProgramStatusSeen());
        Assert.False(pane.MarkProgramStatusSeen());
        Assert.Equal(ProgramActivityKind.None, ProgramActivity.Select([pane]).Kind);

        // An identical report is not news; a changed one is.
        Assert.Empty(Report(engine, pane, "state=done:app=cargo:msg=T2s"));
        Assert.Equal(ProgramActivityKind.None, ProgramActivity.Select([pane]).Kind);
        Assert.Single(Report(engine, pane, "state=error:app=cargo:msg=RmFpbGVk"));
        activity = ProgramActivity.Select([pane]);
        Assert.Equal(ProgramActivityKind.Error, activity.Kind);
        Assert.Equal("Build: Failed (cargo): Failed", activity.Describe());
    }

    [Fact]
    public void BlockedRecordsKeepShowingAfterBeingSeenExceptOnTheFocusedTab()
    {
        using var engine = new TerminalEngine();
        var pane = new PanePresentationState { Title = "Deploy" };
        Report(engine, pane, "state=blocked:kind=auth");
        pane.MarkProgramStatusSeen();

        var unfocused = ProgramActivity.Select([pane]);
        Assert.Equal(ProgramActivityKind.Blocked, unfocused.Kind);
        Assert.False(unfocused.IsUnseen);
        Assert.True(unfocused.NeedsAttention);
        Assert.Equal("Needs sign-in", ProgramActivity.Describe(unfocused.Record!));
        Assert.Equal(ProgramActivityKind.None, ProgramActivity.Select([pane], includeWorking: false).Kind);
    }

    [Fact]
    public void WorkingShowsOnlyOnUnfocusedTabsAndPrefersTheRootRecord()
    {
        using var engine = new TerminalEngine();
        var pane = new PanePresentationState { Title = "Deploy" };
        Assert.Empty(Report(engine, pane, "state=working:id=us-east:progress=40"));
        Assert.Empty(Report(engine, pane, "state=working:progress=75"));

        var activity = ProgramActivity.Select([pane]);
        Assert.Equal(ProgramActivityKind.Working, activity.Kind);
        Assert.Equal(string.Empty, activity.Record!.Id);
        Assert.Equal(75, activity.Progress);
        Assert.False(activity.NeedsAttention);
        Assert.Equal(ProgramActivityKind.None, ProgramActivity.Select([pane], includeWorking: false).Kind);
    }

    [Fact]
    public void AttentionStatesOutrankWorkingAcrossPanes()
    {
        using var buildEngine = new TerminalEngine();
        using var testEngine = new TerminalEngine();
        var build = new PanePresentationState { Title = "Build" };
        var test = new PanePresentationState { Title = "Test" };
        Report(buildEngine, build, "state=working");
        Report(testEngine, test, "state=done");
        Report(testEngine, test, "state=error:id=lint");

        var activity = ProgramActivity.Select([build, test]);
        Assert.Equal(ProgramActivityKind.Error, activity.Kind);
        Assert.Same(test, activity.Pane);

        test.MarkProgramStatusSeen();
        Assert.Equal(ProgramActivityKind.Working, ProgramActivity.Select([build, test]).Kind);
    }

    [Fact]
    public void ClearedRecordsAreForgottenSoTheyAreNewWhenReportedAgain()
    {
        using var engine = new TerminalEngine();
        var pane = new PanePresentationState();
        Report(engine, pane, "state=done");
        pane.MarkProgramStatusSeen();
        Report(engine, pane, "state=clear");
        Assert.Single(Report(engine, pane, "state=done"));
        Assert.Equal(ProgramActivityKind.Done, ProgramActivity.Select([pane]).Kind);
    }

    [Fact]
    public void SanitizeRemovesControlAndInvisibleFormattingCharacters() =>
        Assert.Equal("abc", ProgramActivity.Sanitize("a‮b​c\u0085"));

    private static IReadOnlyList<TerminalProgramStatusRecord> Report(
        TerminalEngine engine,
        PanePresentationState pane,
        string body)
    {
        engine.Feed($"\u001b]7501;{body}\u0007");
        return pane.UpdateProgramStatus(engine.ProgramStatus);
    }
}
