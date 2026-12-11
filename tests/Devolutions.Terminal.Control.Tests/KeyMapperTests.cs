using Avalonia.Input;
using Devolutions.Terminal;
using Devolutions.Terminal.Core;
using Xunit;

namespace Devolutions.Terminal.Control.Tests;

public sealed class KeyMapperTests
{
    [Theory]
    [InlineData(Key.Return)]
    [InlineData(Key.LineFeed)]
    public void MapsEveryEnterKeyToCarriageReturn(Key key)
    {
        var sequence = KeyMapper.ToVt(
            key,
            KeyModifiers.None,
            PhysicalKey.None,
            null,
            applicationCursorKeys: false);

        Assert.Equal("\r", sequence);
    }

    [Theory]
    [InlineData(PhysicalKey.Enter)]
    [InlineData(PhysicalKey.NumPadEnter)]
    public void MapsPhysicalEnterWhenLogicalKeyIsUnavailable(PhysicalKey physicalKey)
    {
        var sequence = KeyMapper.ToVt(
            Key.None,
            KeyModifiers.None,
            physicalKey,
            null,
            applicationCursorKeys: false);

        Assert.Equal("\r", sequence);
    }

    [Theory]
    [InlineData(PhysicalKey.ArrowUp, "\u001b[A")]
    [InlineData(PhysicalKey.ArrowDown, "\u001b[B")]
    [InlineData(PhysicalKey.ArrowLeft, "\u001b[D")]
    [InlineData(PhysicalKey.ArrowRight, "\u001b[C")]
    public void MapsPhysicalCursorKeysWhenLogicalKeyIsUnavailable(
        PhysicalKey physicalKey,
        string expected)
    {
        var sequence = KeyMapper.ToVt(
            Key.None,
            KeyModifiers.None,
            physicalKey,
            null,
            applicationCursorKeys: false);

        Assert.Equal(expected, sequence);
    }

    [Fact]
    public void PhysicalAltEnterPreservesEscapePrefix()
    {
        var sequence = KeyMapper.ToVt(
            Key.None,
            KeyModifiers.Alt,
            PhysicalKey.Enter,
            null,
            applicationCursorKeys: false);

        Assert.Equal("\u001b\r", sequence);
    }

    [Fact]
    public void ApplicationKeypadMapsEnterToSs3M()
    {
        var sequence = KeyMapper.ToVt(
            Key.Return,
            KeyModifiers.None,
            PhysicalKey.Enter,
            null,
            new TerminalInputMode(true, false, true, KittyKeyboardFlags.None, 0, false));

        Assert.Equal("\u001bOM", sequence);
    }

    [Fact]
    public void MapsApplicationCursorKey()
    {
        var sequence = KeyMapper.ToVt(
            Key.Up,
            KeyModifiers.None,
            PhysicalKey.ArrowUp,
            null,
            applicationCursorKeys: true);

        Assert.Equal("\u001bOA", sequence);
    }

    [Theory]
    [InlineData(Key.Up, "\u001bA")]
    [InlineData(Key.F1, "\u001bP")]
    [InlineData(Key.F4, "\u001bS")]
    public void MapsVt52CursorAndPfKeys(Key key, string expected)
    {
        var sequence = KeyMapper.ToVt(
            key,
            KeyModifiers.None,
            PhysicalKey.None,
            null,
            new TerminalInputMode(false, false, false, KittyKeyboardFlags.None, 0, false));

        Assert.Equal(expected, sequence);
    }

    [Fact]
    public void MapsVt52AndAnsiApplicationKeypad()
    {
        var vt52 = KeyMapper.ToVt(
            Key.NumPad3,
            KeyModifiers.None,
            PhysicalKey.None,
            null,
            new TerminalInputMode(false, false, true, KittyKeyboardFlags.None, 0, false));
        var ansi = KeyMapper.ToVt(
            Key.NumPad3,
            KeyModifiers.None,
            PhysicalKey.None,
            null,
            new TerminalInputMode(true, false, true, KittyKeyboardFlags.None, 0, false));

        Assert.Equal("\u001b?s", vt52);
        Assert.Equal("\u001bOs", ansi);
    }

    [Theory]
    [InlineData(Key.Escape, KeyModifiers.None, "\u001b[27u")]
    [InlineData(Key.W, KeyModifiers.Control, "\u001b[119;5u")]
    public void KittyRepeatWithoutEventTypesIsReportedAsPress(
        Key key,
        KeyModifiers modifiers,
        string expected)
    {
        var mode = new TerminalInputMode(
            true,
            false,
            false,
            KittyKeyboardFlags.DisambiguateEscapeCodes,
            0,
            false);

        Assert.Equal(
            expected,
            KeyMapper.ToVt(key, modifiers, PhysicalKey.None, null, mode, TerminalKeyEventType.Press));
        Assert.Equal(
            expected,
            KeyMapper.ToVt(key, modifiers, PhysicalKey.None, null, mode, TerminalKeyEventType.Repeat));
        Assert.Null(
            KeyMapper.ToVt(key, modifiers, PhysicalKey.None, null, mode, TerminalKeyEventType.Release));
    }

    [Fact]
    public void KittyCsiUReportsPressRepeatAndRelease()
    {
        var mode = new TerminalInputMode(
            true,
            false,
            false,
            KittyKeyboardFlags.DisambiguateEscapeCodes | KittyKeyboardFlags.ReportEventTypes,
            0,
            false);

        // Up is a legacy-representable key, so it keeps its "CSI [1;]mods A"
        // form (with an event-type subfield) instead of switching to the
        // numeric "CSI codepoint u" encoding.
        Assert.Equal(
            "\u001b[1;7A",
            KeyMapper.ToVt(Key.Up, KeyModifiers.Alt | KeyModifiers.Control, PhysicalKey.None, null, mode));
        Assert.Equal(
            "\u001b[1;1:2A",
            KeyMapper.ToVt(
                Key.Up,
                KeyModifiers.None,
                PhysicalKey.None,
                null,
                mode,
                TerminalKeyEventType.Repeat));
        Assert.Equal(
            "\u001b[1;1:3A",
            KeyMapper.ToVt(
                Key.Up,
                KeyModifiers.None,
                PhysicalKey.None,
                null,
                mode,
                TerminalKeyEventType.Release));
    }

    [Theory]
    [InlineData(Key.Up, "\u001b[A")]
    [InlineData(Key.Down, "\u001b[B")]
    [InlineData(Key.Left, "\u001b[D")]
    [InlineData(Key.Right, "\u001b[C")]
    public void KittyDisambiguateKeepsLegacyArrowSequences(Key key, string expected)
    {
        // This is the exact scenario that broke arrow-key navigation in
        // Ink-based CLI prompts (e.g. Claude Code's workspace-trust menu):
        // the app enables only the "disambiguate escape codes" flag, and
        // arrow keys must still be reported using their bare legacy form.
        var mode = new TerminalInputMode(
            true,
            false,
            false,
            KittyKeyboardFlags.DisambiguateEscapeCodes,
            0,
            false);

        Assert.Equal(
            expected,
            KeyMapper.ToVt(key, KeyModifiers.None, PhysicalKey.None, null, mode));
    }

    [Fact]
    public void KittyModeTakesPrecedenceOverWin32InputMode()
    {
        var mode = new TerminalInputMode(
            true,
            false,
            false,
            KittyKeyboardFlags.DisambiguateEscapeCodes,
            0,
            true);
        var sequence = KeyMapper.ToVt(
            Key.Up,
            KeyModifiers.Control,
            PhysicalKey.ArrowUp,
            null,
            mode);
        var shiftedText = KeyMapper.ToVt(
            Key.A,
            KeyModifiers.Shift,
            PhysicalKey.A,
            "A",
            mode);

        Assert.Equal("\u001b[1;5A", sequence);
        Assert.Null(shiftedText);
    }

    [Fact]
    public void KittyDisambiguationLeavesShiftOnlyPrintableTextUnencoded()
    {
        var sequence = KeyMapper.ToVt(
            Key.A,
            KeyModifiers.Shift,
            PhysicalKey.A,
            "A",
            new TerminalInputMode(
                true,
                false,
                false,
                KittyKeyboardFlags.DisambiguateEscapeCodes,
                0,
                false));

        Assert.Null(sequence);
    }

    [Theory]
    [InlineData(Key.A, KeyModifiers.None, "a", "\u001b[97;;97u")]
    [InlineData(Key.A, KeyModifiers.Shift, "A", "\u001b[97;2;65u")]
    [InlineData(Key.D1, KeyModifiers.Shift, "!", "\u001b[49;2;33u")]
    public void KittyAssociatedTextUsesTheThirdParameter(
        Key key,
        KeyModifiers modifiers,
        string text,
        string expected)
    {
        var sequence = KeyMapper.ToVt(
            key,
            modifiers,
            PhysicalKey.None,
            text,
            new TerminalInputMode(
                true,
                false,
                false,
                KittyKeyboardFlags.ReportAllKeysAsEscapeCodes |
                KittyKeyboardFlags.ReportAssociatedText,
                0,
                false));

        Assert.Equal(expected, sequence);
    }

    [Theory]
    [InlineData(Key.OemMinus, PhysicalKey.Minus, "_", "\u001b[45;2;95u")]
    [InlineData(Key.OemPlus, PhysicalKey.Equal, "+", "\u001b[61;2;43u")]
    [InlineData(Key.OemOpenBrackets, PhysicalKey.BracketLeft, "{", "\u001b[91;2;123u")]
    [InlineData(Key.OemQuestion, PhysicalKey.Slash, "?", "\u001b[47;2;63u")]
    public void KittyShiftedPunctuationUsesUnshiftedPhysicalCode(
        Key key,
        PhysicalKey physicalKey,
        string text,
        string expected)
    {
        var sequence = KeyMapper.ToVt(
            key,
            KeyModifiers.Shift,
            physicalKey,
            text,
            new TerminalInputMode(
                true,
                false,
                false,
                KittyKeyboardFlags.ReportAllKeysAsEscapeCodes |
                KittyKeyboardFlags.ReportAssociatedText,
                0,
                false));

        Assert.Equal(expected, sequence);
    }

    [Fact]
    public void KittyTextOnlyInputUsesAssociatedTextCodepoints()
    {
        Assert.Equal(
            "\u001b[0;;233:128578u",
            KeyMapper.EncodeKittyTextInput(
                "é🙂",
                KittyKeyboardFlags.ReportAssociatedText));
    }

    [Fact]
    public void ModifyOtherKeysUsesEventResolvedSymbolForShiftedKeys()
    {
        // US layout: Ctrl+Shift+/ produces '?'. The encoded rune must come from the
        // routed event's own symbol (63 = '?'), never from the unshifted key
        // (47 = '/') — translating against a keyboard-state snapshot instead of the
        // event is exactly the mix-up winterm-ghostty hit with their translator.
        var question = KeyMapper.ToVt(
            Key.OemQuestion,
            KeyModifiers.Control | KeyModifiers.Shift,
            PhysicalKey.Slash,
            "?",
            new TerminalInputMode(true, false, false, KittyKeyboardFlags.None, 2, false));

        Assert.Equal("\u001b[27;6;63~", question);
    }

    [Fact]
    public void KittyAssociatedTextUsesEventResolvedShiftedSymbol()
    {
        var encoded = KeyMapper.EncodeKittyTextInput(
            "?",
            KittyKeyboardFlags.ReportAssociatedText);

        Assert.Equal("\u001b[0;;63u", encoded);
    }

    [Fact]
    public void ModifyOtherKeysAndWin32InputHaveDistinctEncodings()
    {
        var modified = KeyMapper.ToVt(
            Key.A,
            KeyModifiers.Control,
            PhysicalKey.A,
            "a",
            new TerminalInputMode(true, false, false, KittyKeyboardFlags.None, 2, false));
        var win32Release = KeyMapper.ToVt(
            Key.A,
            KeyModifiers.Control,
            PhysicalKey.A,
            "a",
            new TerminalInputMode(true, false, false, KittyKeyboardFlags.None, 0, true),
            TerminalKeyEventType.Release,
            repeatCount: 2);

        Assert.Equal("\u001b[27;5;97~", modified);
        Assert.Equal("\u001b[65;0;1;0;8;2_", win32Release);
    }

    // The mode coding-agent CLIs ask for under ConPTY (kitty disambiguate,
    // modifyOtherKeys level 2 and win32-input-mode at once), and plain
    // modifyOtherKeys level 2 as xterm-style programs ask for it.
    // Keys with neither Ctrl, Alt nor Meta are text in xterm at every
    // modifyOtherKeys level: encoding them as "CSI 27;1;<rune>~" marks the key
    // handled, so the composed text never arrives (dead keys: '´' then 'e'
    // reach the program as two keys, never 'é'), and a program that decodes
    // only ASCII drops 'ç' altogether.
    [Theory]
    [InlineData(Key.Oem3, KeyModifiers.None, PhysicalKey.Semicolon, "ç")]
    [InlineData(Key.OemSemicolon, KeyModifiers.None, PhysicalKey.BracketRight, "´")]
    [InlineData(Key.OemQuestion, KeyModifiers.Shift, PhysicalKey.Backslash, "^")]
    [InlineData(Key.E, KeyModifiers.None, PhysicalKey.E, "e")]
    [InlineData(Key.A, KeyModifiers.Shift, PhysicalKey.A, "A")]
    public void ModifyOtherKeysLeavesUnmodifiedTextKeysToTextInput(
        Key key,
        KeyModifiers modifiers,
        PhysicalKey physicalKey,
        string symbol)
    {
        var agentMode = new TerminalInputMode(
            true, false, false, KittyKeyboardFlags.DisambiguateEscapeCodes, 2, true);
        var modifyOtherKeys = new TerminalInputMode(
            true, false, false, KittyKeyboardFlags.None, 2, false);

        Assert.Null(KeyMapper.ToVt(key, modifiers, physicalKey, symbol, modifyOtherKeys));
        Assert.Null(KeyMapper.ToVt(key, modifiers, physicalKey, symbol, agentMode));
    }

    // Kitty's key code is the key in the active layout. A key whose symbol is a
    // non-ASCII letter ('ç' on the Portuguese layout, at the US ';' position)
    // must not report the US character of its position: Alt+ç is not Alt+;.
    [Theory]
    [InlineData(KeyModifiers.Alt, "ç", "\u001b[231;3u")]
    [InlineData(KeyModifiers.Alt | KeyModifiers.Shift, "Ç", "\u001b[231;4u")]
    [InlineData(KeyModifiers.Control, "ç", "\u001b[231;5u")]
    public void KittyUsesLayoutLetterForNonAsciiKeys(
        KeyModifiers modifiers,
        string symbol,
        string expected)
    {
        var agentMode = new TerminalInputMode(
            true, false, false, KittyKeyboardFlags.DisambiguateEscapeCodes, 2, true);

        Assert.Equal(
            expected,
            KeyMapper.ToVt(Key.Oem3, modifiers, PhysicalKey.Semicolon, symbol, agentMode));
    }

    // Kitty's key code must be the same with and without Shift. Only a letter
    // with case is known unshifted, so a key whose symbol has no case ('«' and
    // '»' on the Portuguese layout, 'º' and 'ª', German 'ß' and '?') reports its
    // key position both ways.
    [Theory]
    [InlineData(PhysicalKey.Equal, KeyModifiers.Alt, "«", "\u001b[61;3u")]
    [InlineData(PhysicalKey.Equal, KeyModifiers.Alt | KeyModifiers.Shift, "»", "\u001b[61;4u")]
    [InlineData(PhysicalKey.Backquote, KeyModifiers.Alt, "º", "\u001b[96;3u")]
    [InlineData(PhysicalKey.Backquote, KeyModifiers.Alt | KeyModifiers.Shift, "ª", "\u001b[96;4u")]
    [InlineData(PhysicalKey.Minus, KeyModifiers.Alt, "ß", "\u001b[45;3u")]
    [InlineData(PhysicalKey.Minus, KeyModifiers.Alt | KeyModifiers.Shift, "?", "\u001b[45;4u")]
    public void KittyKeyCodeDoesNotChangeWithShift(
        PhysicalKey physicalKey,
        KeyModifiers modifiers,
        string symbol,
        string expected)
    {
        var agentMode = new TerminalInputMode(
            true, false, false, KittyKeyboardFlags.DisambiguateEscapeCodes, 2, true);

        Assert.Equal(
            expected,
            KeyMapper.ToVt(Key.Oem6, modifiers, physicalKey, symbol, agentMode));
    }

    // Windows reports AltGr as Ctrl+Alt. A Ctrl+Alt key that types a character
    // (AltGr+8 is '[' on the Portuguese layout) is that character; a real
    // Ctrl+Alt chord types nothing, so Avalonia gives it no symbol.
    [Theory]
    [InlineData(KeyModifiers.Control | KeyModifiers.Alt, "[", true, KeyModifiers.None)]
    [InlineData(KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift, "Ä", true, KeyModifiers.Shift)]
    [InlineData(KeyModifiers.Control | KeyModifiers.Alt, null, true, KeyModifiers.Control | KeyModifiers.Alt)]
    [InlineData(KeyModifiers.Control | KeyModifiers.Alt, "\u001b", true, KeyModifiers.Control | KeyModifiers.Alt)]
    [InlineData(KeyModifiers.Control | KeyModifiers.Alt, "[", false, KeyModifiers.Control | KeyModifiers.Alt)]
    [InlineData(KeyModifiers.Alt, "[", true, KeyModifiers.Alt)]
    [InlineData(KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta, "[", true, KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)]
    public void AltGrTextDropsCtrlAndAlt(
        KeyModifiers modifiers,
        string? symbol,
        bool altGrIsCtrlAlt,
        KeyModifiers expected)
    {
        Assert.Equal(expected, KeyMapper.NormalizeAltGrModifiers(modifiers, symbol, altGrIsCtrlAlt));
    }

    [Fact]
    public void ModifyOtherKeysSendsUnmodifiedEnterAsCarriageReturn()
    {
        var agentMode = new TerminalInputMode(
            true, false, false, KittyKeyboardFlags.DisambiguateEscapeCodes, 2, true);

        Assert.Equal("\r", KeyMapper.ToVt(Key.Return, KeyModifiers.None, PhysicalKey.Enter, "\r", agentMode));
    }

    [Fact]
    public void ModifyOtherKeysStillEncodesAltTextKeys()
    {
        var modifyOtherKeys = new TerminalInputMode(
            true, false, false, KittyKeyboardFlags.None, 2, false);

        Assert.Equal(
            "\u001b[27;3;231~",
            KeyMapper.ToVt(Key.Oem3, KeyModifiers.Alt, PhysicalKey.Semicolon, "ç", modifyOtherKeys));
    }

    // At level 2 xterm encodes Meta (Super) like Ctrl and Alt.
    [Fact]
    public void ModifyOtherKeysLevel2EncodesMetaTextKeys()
    {
        var modifyOtherKeys = new TerminalInputMode(
            true, false, false, KittyKeyboardFlags.None, 2, false);

        Assert.Equal(
            "\u001b[27;9;101~",
            KeyMapper.ToVt(Key.E, KeyModifiers.Meta, PhysicalKey.E, "e", modifyOtherKeys));
    }

    [Fact]
    public void Win32EnterWithoutSymbolStillCarriesCarriageReturn()
    {
        var win32 = new TerminalInputMode(true, false, false, KittyKeyboardFlags.None, 0, true);

        Assert.Equal(
            "\u001b[13;0;13;1;0;1_",
            KeyMapper.ToVt(Key.Return, KeyModifiers.None, PhysicalKey.Enter, null, win32));
        Assert.Equal(
            "\u001b[13;0;13;1;0;1_",
            KeyMapper.ToVt(Key.Return, KeyModifiers.None, PhysicalKey.NumPadEnter, "\n", win32));
        Assert.Equal(
            "\u001b[67;0;3;1;8;1_",
            KeyMapper.ToVt(Key.C, KeyModifiers.Control, PhysicalKey.C, "c", win32));
    }

    [Fact]
    public void Win32ShiftLetterUsesShiftVkThenCharacter()
    {
        var win32 = new TerminalInputMode(true, false, false, KittyKeyboardFlags.None, 0, true);

        Assert.Null(KeyMapper.ToVt(Key.LeftShift, KeyModifiers.Shift, PhysicalKey.ShiftLeft, null, win32));
        Assert.Null(KeyMapper.ToVt(Key.LeftCtrl, KeyModifiers.Control, PhysicalKey.ControlLeft, null, win32));
        Assert.Equal(
            "\u001b[68;0;68;1;16;1_",
            KeyMapper.ToVt(Key.D, KeyModifiers.Shift, PhysicalKey.D, "D", win32));
        Assert.Equal(
            "\u001b[186;0;58;1;16;1_",
            KeyMapper.ToVt(Key.OemSemicolon, KeyModifiers.Shift, PhysicalKey.Semicolon, ":", win32));
    }

    [Fact]
    public void OptionAsMetaUsesUncomposedLetterInsteadOfDeadKey()
    {
        var symbol = KeyMapper.NormalizeOptionAsMetaSymbol(
            Key.E,
            KeyModifiers.Alt,
            "é",
            optionAsMeta: true);

        Assert.Equal("e", symbol);
        Assert.Equal(
            "\u001be",
            KeyMapper.ToVt(Key.E, KeyModifiers.Alt, PhysicalKey.E, symbol, applicationCursorKeys: false));
        Assert.Equal(
            "é",
            KeyMapper.NormalizeOptionAsMetaSymbol(Key.E, KeyModifiers.Alt, "é", optionAsMeta: false));
    }

    [Theory]
    [InlineData(Key.Up, KeyModifiers.Control, "\u001b[1;5A")]
    [InlineData(Key.Down, KeyModifiers.Shift, "\u001b[1;2B")]
    [InlineData(Key.Left, KeyModifiers.Alt, "\u001b[1;3D")]
    [InlineData(Key.Right, KeyModifiers.Control | KeyModifiers.Shift, "\u001b[1;6C")]
    [InlineData(Key.Home, KeyModifiers.Control, "\u001b[1;5H")]
    [InlineData(Key.Delete, KeyModifiers.Shift, "\u001b[3;2~")]
    public void EncodesXtermModifiersOnFunctionalKeys(
        Key key,
        KeyModifiers modifiers,
        string expected)
    {
        var sequence = KeyMapper.ToVt(
            key,
            modifiers,
            PhysicalKey.None,
            null,
            applicationCursorKeys: false);

        Assert.Equal(expected, sequence);
    }

    [Theory]
    [InlineData(KeyModifiers.Shift, "\u001b[27;2;13~")]
    [InlineData(KeyModifiers.Control, "\u001b[27;5;13~")]
    [InlineData(KeyModifiers.Control | KeyModifiers.Shift, "\u001b[27;6;13~")]
    public void EncodesModifiedEnterForTuiNewlines(KeyModifiers modifiers, string expected)
    {
        var sequence = KeyMapper.ToVt(
            Key.Return,
            modifiers,
            PhysicalKey.Enter,
            null,
            applicationCursorKeys: false);

        Assert.Equal(expected, sequence);
    }

    [Fact]
    public void AltEnterStaysEscapeCarriageReturn()
    {
        var sequence = KeyMapper.ToVt(
            Key.Return,
            KeyModifiers.Alt,
            PhysicalKey.Enter,
            null,
            applicationCursorKeys: false);

        Assert.Equal("\u001b\r", sequence);
    }

    [Fact]
    public void ModifiedApplicationCursorKeysUseCsiNotSs3()
    {
        var sequence = KeyMapper.ToVt(
            Key.Up,
            KeyModifiers.Control,
            PhysicalKey.ArrowUp,
            null,
            applicationCursorKeys: true);

        Assert.Equal("\u001b[1;5A", sequence);
    }

    [Fact]
    public void KittyReportsSuperForMetaModifier()
    {
        var sequence = KeyMapper.ToVt(
            Key.A,
            KeyModifiers.Meta,
            PhysicalKey.A,
            "a",
            new TerminalInputMode(
                true,
                false,
                false,
                KittyKeyboardFlags.DisambiguateEscapeCodes,
                0,
                false));

        Assert.Equal("\u001b[97;9u", sequence);
    }

    [Theory]
    [InlineData(Key.F1, KeyModifiers.None, "\u001bOP")]
    [InlineData(Key.F2, KeyModifiers.None, "\u001bOQ")]
    [InlineData(Key.F4, KeyModifiers.None, "\u001bOS")]
    [InlineData(Key.F1, KeyModifiers.Control, "\u001b[1;5P")]
    public void KittyF1F2F4UseSs3WhenUnmodifiedAndCsiWhenModified(
        Key key,
        KeyModifiers modifiers,
        string expected)
    {
        var mode = new TerminalInputMode(
            true,
            false,
            false,
            KittyKeyboardFlags.DisambiguateEscapeCodes,
            0,
            false);

        Assert.Equal(expected, KeyMapper.ToVt(key, modifiers, PhysicalKey.None, null, mode));
    }

    [Fact]
    public void KittyEncodesExtendedFunctionalKeysLowercasesUnicodeBaseAndMultiRuneText()
    {
        var disambiguateOnly = new TerminalInputMode(
            true, false, false, KittyKeyboardFlags.DisambiguateEscapeCodes, 0, false);
        var allAndText = new TerminalInputMode(
            true,
            false,
            false,
            KittyKeyboardFlags.ReportAllKeysAsEscapeCodes | KittyKeyboardFlags.ReportAssociatedText,
            0,
            false);

        Assert.Equal("\u001b[57376u", KeyMapper.ToVt(Key.F13, KeyModifiers.None, PhysicalKey.None, null, disambiguateOnly));
        Assert.Equal("\u001b[57399u", KeyMapper.ToVt(Key.NumPad0, KeyModifiers.None, PhysicalKey.None, null, disambiguateOnly));
        // Bare modifier keys are not emitted in disambiguate-only mode, only with ReportAllKeysAsEscapeCodes.
        Assert.Null(KeyMapper.ToVt(Key.LeftShift, KeyModifiers.Shift, PhysicalKey.ShiftLeft, null, disambiguateOnly));
        Assert.Equal("\u001b[57441;2u", KeyMapper.ToVt(Key.LeftShift, KeyModifiers.Shift, PhysicalKey.ShiftLeft, null, allAndText));
        // Non-ASCII shifted 'Ä' (196) reports lowercase base 'ä' (228) and associated text 196.
        Assert.Equal("\u001b[228;2;196u", KeyMapper.ToVt(Key.None, KeyModifiers.Shift, PhysicalKey.None, "Ä", allAndText));
        // Multi-rune keySymbol ("e\u0301") colon-joins codepoints.
        Assert.Equal("\u001b[101;;101:769u", KeyMapper.ToVt(Key.E, KeyModifiers.None, PhysicalKey.E, "e\u0301", allAndText));
    }
}
