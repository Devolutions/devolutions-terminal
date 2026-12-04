using System.Globalization;
using System.Text;
using Devolutions.Terminal.Core;

namespace Devolutions.Terminal.App.Models;

public enum ProgramActivityKind
{
    None,
    Working,
    Blocked,
    Error,
    Done,
}

/// <summary>
/// What a tab shows for the OSC 7501 program status records of its panes.
/// Mirrors Rex: working dots or a progress pie for running programs, and a
/// needs-attention dot for blocked, failed, and finished programs. Failed and
/// finished records stop showing once seen; blocked records keep showing
/// until the program reports otherwise.
/// </summary>
public readonly record struct ProgramActivity(
    ProgramActivityKind Kind,
    PanePresentationState? Pane,
    TerminalProgramStatusRecord? Record,
    bool IsUnseen)
{
    public static ProgramActivity None { get; } = new(ProgramActivityKind.None, null, null, false);

    public int? Progress => Kind is ProgramActivityKind.Working or ProgramActivityKind.Blocked ? Record?.Progress : null;

    public bool NeedsAttention => Kind is ProgramActivityKind.Blocked ||
        (IsUnseen && Kind is ProgramActivityKind.Error or ProgramActivityKind.Done);

    /// <summary>
    /// Picks the record a tab should show. Attention states outrank running
    /// ones; among records of one state, a pane's root record comes first.
    /// </summary>
    /// <param name="panes">The tab's panes.</param>
    /// <param name="includeWorking">
    /// False for the tab the user is looking at, where only attention states
    /// that have not been seen yet are shown.
    /// </param>
    public static ProgramActivity Select(IEnumerable<PanePresentationState> panes, bool includeWorking = true)
    {
        var best = None;
        var bestRank = int.MaxValue;
        foreach (var pane in panes)
        {
            if (pane.ProgramStatus is not { } snapshot) continue;
            foreach (var record in snapshot.Records.Values
                .OrderBy(static record => record.Id, StringComparer.Ordinal))
            {
                var unseen = !pane.IsProgramStatusSeen(record);
                var (kind, rank) = record.State switch
                {
                    TerminalProgramState.Blocked when unseen => (ProgramActivityKind.Blocked, 0),
                    TerminalProgramState.Error when unseen => (ProgramActivityKind.Error, 1),
                    TerminalProgramState.Done when unseen => (ProgramActivityKind.Done, 2),
                    TerminalProgramState.Blocked when includeWorking => (ProgramActivityKind.Blocked, 3),
                    TerminalProgramState.Working when includeWorking => (ProgramActivityKind.Working, 4),
                    _ => (ProgramActivityKind.None, int.MaxValue),
                };
                if (rank < bestRank)
                {
                    best = new ProgramActivity(kind, pane, record, unseen);
                    bestRank = rank;
                }
            }
        }

        return best;
    }

    /// <summary>Short state label, e.g. "Needs approval" or "Finished".</summary>
    public static string Describe(TerminalProgramStatusRecord record) => record.State switch
    {
        TerminalProgramState.Blocked => record.Kind switch
        {
            TerminalProgramBlockKind.Permission => "Needs approval",
            TerminalProgramBlockKind.Question => "Needs input",
            TerminalProgramBlockKind.Auth => "Needs sign-in",
            _ => "Blocked",
        },
        TerminalProgramState.Error => "Failed",
        TerminalProgramState.Done => "Finished",
        TerminalProgramState.Working => "Working",
        _ => "Idle",
    };

    /// <summary>
    /// Full description naming the source pane, for tooltips, screen readers,
    /// and notifications.
    /// </summary>
    public string Describe()
    {
        if (Record is not { } record || Pane is not { } pane) return string.Empty;
        var description = new StringBuilder();
        description.Append(Sanitize(pane.Title)).Append(": ").Append(Describe(record));
        if (record.Id.Length > 0) description.Append(" [").Append(record.Id).Append(']');
        if (pane.ProgramStatus?.GetEffectiveApp(record.Id) is { } app) description.Append(" (").Append(app).Append(')');
        if (Progress is { } progress) description.Append(' ').Append(progress.ToString(CultureInfo.InvariantCulture)).Append('%');
        if (!string.IsNullOrEmpty(record.Title)) description.Append(" — ").Append(Sanitize(record.Title));
        if (!string.IsNullOrEmpty(record.Message)) description.Append(": ").Append(Sanitize(record.Message));
        return description.ToString();
    }

    /// <summary>
    /// Removes control and invisible formatting characters (including bidi
    /// overrides) from program-supplied text shown outside the terminal grid.
    /// </summary>
    public static string Sanitize(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Format or UnicodeCategory.Control))
            {
                result.Append(rune.ToString());
            }
        }

        return result.ToString();
    }
}
