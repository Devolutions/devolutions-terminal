using Devolutions.Terminal;
using Devolutions.Terminal.Core;
using Avalonia.Input;
using Xunit;

namespace Devolutions.Terminal.Control.Tests;

public sealed class TermControlActionTests
{
    [Fact]
    public void SelectionActionsUpdateState()
    {
        var control = new TermControl();
        control.Engine.Feed("hello");

        control.SelectAll();
        Assert.True(control.HasSelection);

        control.ClearSelection();
        Assert.False(control.HasSelection);
    }

    [Fact]
    public void FindSelectsVisibleMatch()
    {
        var control = new TermControl();
        control.Engine.Feed("hello terminal");

        Assert.True(control.Find("terminal"));
        Assert.True(control.HasSelection);
        Assert.False(control.Find("missing"));
    }

    [Fact]
    public void FontActionsClampAndReset()
    {
        var control = new TermControl();

        control.AdjustFontSize(100);
        Assert.Equal(72, control.FontSize);

        control.ResetFontSize();
        Assert.Equal(12, control.FontSize);
    }

    [Fact]
    public void ScrollActionsUpdateViewport()
    {
        var control = new TermControl();
        control.Engine.Resize(10, 3);
        control.Engine.Feed("one\r\ntwo\r\nthree\r\nfour\r\nfive");

        control.ScrollToTop();
        Assert.Equal(control.Engine.Buffer.HistoryCount, control.Engine.Buffer.ScrollOffset);

        control.ScrollToBottom();
        Assert.Equal(0, control.Engine.Buffer.ScrollOffset);

        control.ScrollBy(1);
        Assert.Equal(1, control.Engine.Buffer.ScrollOffset);
    }

    [Fact]
    public void KittyKeyEventSuppressesItsPairedRawTextInput()
    {
        var control = new TermControl();
        var mode = new TerminalInputMode(
            true,
            false,
            false,
            KittyKeyboardFlags.ReportAllKeysAsEscapeCodes |
            KittyKeyboardFlags.ReportAssociatedText,
            0,
            false);

        Assert.Equal(
            "\u001b[97;2;65u",
            control.ProcessKeyDownInput(
                Key.A,
                KeyModifiers.Shift,
                PhysicalKey.A,
                "A",
                mode));
        Assert.Null(control.ProcessTextInput("A", mode));
    }

    [Fact]
    public void KittyTextInputPreservesImeCommitsAndNormalFallback()
    {
        var control = new TermControl();
        var associatedMode = new TerminalInputMode(
            true,
            false,
            false,
            KittyKeyboardFlags.ReportAllKeysAsEscapeCodes |
            KittyKeyboardFlags.ReportAssociatedText,
            0,
            false);
        var reportAllOnly = associatedMode with
        {
            KittyFlags = KittyKeyboardFlags.ReportAllKeysAsEscapeCodes,
        };

        Assert.Equal(
            "\u001b[0;;28450:233:128578u",
            control.ProcessTextInput("漢é🙂", associatedMode));
        Assert.Equal("normal", control.ProcessTextInput("normal", reportAllOnly));
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    public void ExtendedKeyEncodingSuppressesPairedRawTextInput(
        bool win32Input,
        int modifyOtherKeys)
    {
        var control = new TermControl();
        var mode = new TerminalInputMode(
            true,
            false,
            false,
            KittyKeyboardFlags.None,
            modifyOtherKeys,
            win32Input);

        Assert.NotNull(control.ProcessKeyDownInput(
            Key.A,
            KeyModifiers.Control,
            PhysicalKey.A,
            "a",
            mode));
        Assert.Null(control.ProcessTextInput("a", mode));
    }

    [Fact]
    public void DeadKeyComposesUnderModifyOtherKeys()
    {
        // Portuguese layout, '´' then 'e', in the mode coding-agent CLIs ask
        // for: the program must get 'é' once, as text.
        var control = new TermControl();
        var agentMode = new TerminalInputMode(
            true, false, false, KittyKeyboardFlags.DisambiguateEscapeCodes, 2, true);

        Assert.Null(control.ProcessKeyDownInput(
            Key.OemSemicolon, KeyModifiers.None, PhysicalKey.BracketRight, "´", agentMode));
        Assert.Null(control.ProcessKeyDownInput(
            Key.E, KeyModifiers.None, PhysicalKey.E, "e", agentMode));
        Assert.Equal("é", control.ProcessTextInput("é", agentMode));

        Assert.Null(control.ProcessKeyDownInput(
            Key.Oem3, KeyModifiers.None, PhysicalKey.Semicolon, "ç", agentMode));
        Assert.Equal("ç", control.ProcessTextInput("ç", agentMode));
    }

    [Fact]
    public void AltGrBracketIsTextUnderKitty()
    {
        SkipUnlessAltGrIsCtrlAlt();

        // Portuguese layout, AltGr+8, in the mode coding-agent CLIs ask for: the
        // program must get '[', not Ctrl+Alt+8 (ESC[56;7u).
        var control = new TermControl();
        var agentMode = new TerminalInputMode(
            true, false, false, KittyKeyboardFlags.DisambiguateEscapeCodes, 2, true);

        Assert.Null(control.ProcessKeyDownInput(
            Key.D8, KeyModifiers.Control | KeyModifiers.Alt, PhysicalKey.Digit8, "[", agentMode));
        Assert.Equal("[", control.ProcessTextInput("[", agentMode));
    }

    [Fact]
    public void AltGrUnderReportAllKeysSendsItsCharacter()
    {
        SkipUnlessAltGrIsCtrlAlt();

        // With every key an escape code, AltGr+8 is '[' (91), not the '8' key
        // under it (ESC[56u), and its text is not sent a second time.
        var control = new TermControl();
        var allKeys = new TerminalInputMode(
            true,
            false,
            false,
            KittyKeyboardFlags.DisambiguateEscapeCodes | KittyKeyboardFlags.ReportAllKeysAsEscapeCodes,
            0,
            false);

        Assert.Equal(
            "\u001b[91u",
            control.ProcessKeyDownInput(
                Key.D8, KeyModifiers.Control | KeyModifiers.Alt, PhysicalKey.Digit8, "[", allKeys));
        Assert.Null(control.ProcessTextInput("[", allKeys));
    }

    [Fact]
    public void AltGrReleaseMatchesItsPress()
    {
        SkipUnlessAltGrIsCtrlAlt();

        // The press of AltGr+8 types '['; its release (which has no symbol) must
        // be the release of '[' too, never of a Ctrl+Alt+8 that was not pressed.
        var control = new TermControl();
        var events = new TerminalInputMode(
            true,
            false,
            false,
            KittyKeyboardFlags.DisambiguateEscapeCodes | KittyKeyboardFlags.ReportEventTypes,
            0,
            false);

        Assert.Null(control.ProcessKeyDownInput(
            Key.D8, KeyModifiers.Control | KeyModifiers.Alt, PhysicalKey.Digit8, "[", events));
        Assert.Equal("[", control.ProcessTextInput("[", events));
        Assert.Equal(
            "\u001b[91;1:3u",
            control.ProcessKeyUpInput(
                Key.D8, KeyModifiers.Control | KeyModifiers.Alt, PhysicalKey.Digit8, null, events));
    }

    private static void SkipUnlessAltGrIsCtrlAlt()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Only Windows reports AltGr as Ctrl+Alt.");
        }
    }

    [Fact]
    public void AltGrInWin32InputModeStillSendsTheKeyRecord()
    {
        var control = new TermControl();
        var win32 = new TerminalInputMode(true, false, false, KittyKeyboardFlags.None, 0, true);

        Assert.Equal(
            "\u001b[56;0;91;1;10;1_",
            control.ProcessKeyDownInput(
                Key.D8, KeyModifiers.Control | KeyModifiers.Alt, PhysicalKey.Digit8, "[", win32));
    }

    [Fact]
    public void EncodedKeyWithoutTextInputCannotSuppressALaterKey()
    {
        var control = new TermControl();
        var encoded = new TerminalInputMode(
            true,
            false,
            false,
            KittyKeyboardFlags.None,
            2,
            false);
        var normal = encoded with { ModifyOtherKeys = 0 };

        Assert.NotNull(control.ProcessKeyDownInput(
            Key.A,
            KeyModifiers.Alt,
            PhysicalKey.A,
            "a",
            encoded));
        Assert.Null(control.ProcessKeyDownInput(
            Key.B,
            KeyModifiers.None,
            PhysicalKey.B,
            "b",
            normal));
        Assert.Equal("a", control.ProcessTextInput("a", normal));
    }

    [Fact]
    public void OptionAsMetaSuppressesOnlyTheImmediateTextInput()
    {
        var control = new TermControl();
        var mode = new TerminalInputMode(
            true,
            false,
            false,
            KittyKeyboardFlags.None,
            0,
            false);

        Assert.NotNull(control.ProcessKeyDownInput(
            Key.A,
            KeyModifiers.Alt,
            PhysicalKey.A,
            "å",
            mode));

        if (OperatingSystem.IsMacOS())
        {
            Assert.Null(control.ProcessTextInput("å", mode));
        }
        else
        {
            Assert.Equal("å", control.ProcessTextInput("å", mode));
        }

        Assert.Equal("b", control.ProcessTextInput("b", mode));
    }

    [Fact]
    public void KittyTextInputRequiresReportAllKeysAndUnpressedKeyUpIsSuppressed()
    {
        var control = new TermControl();
        var disambiguateWithText = new TerminalInputMode(
            true,
            false,
            false,
            KittyKeyboardFlags.DisambiguateEscapeCodes |
            KittyKeyboardFlags.ReportEventTypes |
            KittyKeyboardFlags.ReportAssociatedText,
            0,
            false);

        // Plain 'a' must remain plain "a" when ReportAllKeysAsEscapeCodes is not set.
        Assert.Equal("a", control.ProcessTextInput("a", disambiguateWithText));

        // Orphan KeyUp (e.g. shortcut consumed KeyDown) does not emit a release sequence.
        Assert.Null(control.ProcessKeyUpInput(Key.C, KeyModifiers.None, PhysicalKey.C, "c", disambiguateWithText));

        // Pressed key emits release once, and distinct physical keys with Key.None do not collide.
        Assert.Equal("\u001b[27u", control.ProcessKeyDownInput(Key.Escape, KeyModifiers.None, PhysicalKey.Escape, null, disambiguateWithText));
        Assert.Equal("\u001b[27;1:3u", control.ProcessKeyUpInput(Key.Escape, KeyModifiers.None, PhysicalKey.Escape, null, disambiguateWithText));
    }

    [Fact]
    public void KittyModifierKeyAndReleasedCtrlShortcutDoNotSwallowSubsequentImeTextInput()
    {
        var control = new TermControl();
        var allAndText = new TerminalInputMode(
            true,
            false,
            false,
            KittyKeyboardFlags.ReportAllKeysAsEscapeCodes |
            KittyKeyboardFlags.ReportEventTypes |
            KittyKeyboardFlags.ReportAssociatedText,
            0,
            false);

        // Bare LeftCtrl press does not suppress standalone IME commit.
        Assert.Equal(
            "\u001b[57442;5u",
            control.ProcessKeyDownInput(Key.LeftCtrl, KeyModifiers.Control, PhysicalKey.ControlLeft, null, allAndText));
        Assert.Equal("\u001b[0;;28450u", control.ProcessTextInput("漢", allAndText));
        Assert.Equal(
            "\u001b[57442;1:3u",
            control.ProcessKeyUpInput(Key.LeftCtrl, KeyModifiers.None, PhysicalKey.ControlLeft, null, allAndText));

        // Ctrl+C with no OS TextInput clears suppression upon KeyUp so subsequent IME commit succeeds.
        Assert.Equal(
            "\u001b[99;5u",
            control.ProcessKeyDownInput(Key.C, KeyModifiers.Control, PhysicalKey.C, "c", allAndText));
        Assert.Equal(
            "\u001b[99;5:3u",
            control.ProcessKeyUpInput(Key.C, KeyModifiers.Control, PhysicalKey.C, "c", allAndText));
        Assert.Equal("\u001b[0;;233u", control.ProcessTextInput("é", allAndText));
    }
}
