using System.Buffers;
using System.Globalization;
using System.Text;
using Avalonia.Input;
using Devolutions.Terminal.Core;

namespace Devolutions.Terminal;

public enum TerminalKeyEventType : byte
{
    Press = 1,
    Repeat = 2,
    Release = 3,
}

public static class KeyMapper
{
    public static string? ToVt(
        Key key,
        KeyModifiers modifiers,
        PhysicalKey physicalKey,
        string? keySymbol,
        bool applicationCursorKeys) =>
        ToVt(
            key,
            modifiers,
            physicalKey,
            keySymbol,
            new TerminalInputMode(true, applicationCursorKeys, false, KittyKeyboardFlags.None, 0, false));

    public static string? ToVt(
        Key key,
        KeyModifiers modifiers,
        PhysicalKey physicalKey,
        string? keySymbol,
        TerminalInputMode mode,
        TerminalKeyEventType eventType = TerminalKeyEventType.Press,
        ushort repeatCount = 1)
    {
        if (physicalKey is PhysicalKey.Enter or PhysicalKey.NumPadEnter)
        {
            key = Key.Return;
        }
        else
        {
            key = physicalKey switch
            {
                PhysicalKey.ArrowUp => Key.Up,
                PhysicalKey.ArrowDown => Key.Down,
                PhysicalKey.ArrowLeft => Key.Left,
                PhysicalKey.ArrowRight => Key.Right,
                _ => key,
            };
        }

        if (mode.KittyFlags != KittyKeyboardFlags.None)
        {
            var kitty = EncodeKitty(
                key,
                modifiers,
                physicalKey,
                keySymbol,
                mode.KittyFlags,
                eventType);
            if (kitty is not null)
            {
                return kitty;
            }
        }

        if (mode.Win32InputMode && mode.KittyFlags == KittyKeyboardFlags.None)
        {
            return EncodeWin32(key, modifiers, keySymbol, eventType, repeatCount);
        }

        if (!mode.AnsiMode)
        {
            return eventType == TerminalKeyEventType.Release
                ? null
                : EncodeVt52(key, modifiers, mode.ApplicationKeypad);
        }

        if (eventType == TerminalKeyEventType.Release)
        {
            return null;
        }

        var ctrl = modifiers.HasFlag(KeyModifiers.Control);
        var alt = modifiers.HasFlag(KeyModifiers.Alt);
        var shift = modifiers.HasFlag(KeyModifiers.Shift);

        // xterm sends a key with neither Ctrl, Alt nor Meta as its text at every
        // modifyOtherKeys level (Shift is already in the symbol). Encoding it here
        // would mark the key handled, so a dead key's composed text ('´' then 'e'
        // is 'é') would never arrive, and every letter would reach the program as
        // an escape sequence it has to decode.
        if (TrySingleRune(keySymbol, out var textRune) &&
            mode.ModifyOtherKeys > 0 &&
            (ctrl || alt || (mode.ModifyOtherKeys == 2 && modifiers.HasFlag(KeyModifiers.Meta))))
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"\u001b[27;{KittyModifiers(modifiers)};{textRune.Value}~");
        }

        if (ctrl && !alt && !shift && key is >= Key.A and <= Key.Z)
        {
            return ((char)(key - Key.A + 1)).ToString();
        }

        if (ctrl && key == Key.Space)
        {
            return "\0";
        }

        var sequence = key switch
        {
            Key.Return or Key.LineFeed => mode.ApplicationKeypad ? "\u001bOM" : "\r",
            Key.Tab => shift ? "\u001b[Z" : "\t",
            Key.Back => "\u007f",
            Key.Escape => "\u001b",
            Key.Up => mode.ApplicationCursorKeys ? "\u001bOA" : "\u001b[A",
            Key.Down => mode.ApplicationCursorKeys ? "\u001bOB" : "\u001b[B",
            Key.Right => mode.ApplicationCursorKeys ? "\u001bOC" : "\u001b[C",
            Key.Left => mode.ApplicationCursorKeys ? "\u001bOD" : "\u001b[D",
            Key.Home => mode.ApplicationCursorKeys ? "\u001bOH" : "\u001b[H",
            Key.End => mode.ApplicationCursorKeys ? "\u001bOF" : "\u001b[F",
            Key.Insert => "\u001b[2~",
            Key.Delete => "\u001b[3~",
            Key.PageUp => "\u001b[5~",
            Key.PageDown => "\u001b[6~",
            Key.F1 => "\u001bOP",
            Key.F2 => "\u001bOQ",
            Key.F3 => "\u001bOR",
            Key.F4 => "\u001bOS",
            Key.F5 => "\u001b[15~",
            Key.F6 => "\u001b[17~",
            Key.F7 => "\u001b[18~",
            Key.F8 => "\u001b[19~",
            Key.F9 => "\u001b[20~",
            Key.F10 => "\u001b[21~",
            Key.F11 => "\u001b[23~",
            Key.F12 => "\u001b[24~",
            >= Key.NumPad0 and <= Key.NumPad9 when mode.ApplicationKeypad =>
                $"\u001bO{(char)('p' + key - Key.NumPad0)}",
            Key.Decimal when mode.ApplicationKeypad => "\u001bOn",
            Key.Subtract when mode.ApplicationKeypad => "\u001bOm",
            Key.Add when mode.ApplicationKeypad => "\u001bOk",
            Key.Multiply when mode.ApplicationKeypad => "\u001bOj",
            Key.Divide when mode.ApplicationKeypad => "\u001bOo",
            _ => null,
        };

        if (sequence is not null)
        {
            var hasModifiers = ctrl || alt || shift || modifiers.HasFlag(KeyModifiers.Meta);
            if (hasModifiers && TryLegacyFunctionalKey(key, out var form))
            {
                return EncodeLegacyFunctionalKey(
                    form,
                    modifiers,
                    TerminalKeyEventType.Press,
                    reportEvents: false);
            }

            if ((ctrl || shift || modifiers.HasFlag(KeyModifiers.Meta)) &&
                TryModifiedEditingKey(key, modifiers, out var modified))
            {
                return modified;
            }

            return alt ? "\u001b" + sequence : sequence;
        }

        return !string.IsNullOrEmpty(keySymbol) && !ctrl && alt ? "\u001b" + keySymbol : null;
    }

    private static bool TryModifiedEditingKey(
        Key key,
        KeyModifiers modifiers,
        out string sequence)
    {
        sequence = null!;
        var code = key switch
        {
            Key.Return or Key.LineFeed => 13,
            Key.Escape => 27,
            Key.Back => 127,
            _ => 0,
        };
        if (code == 0)
        {
            return false;
        }

        sequence = string.Create(
            CultureInfo.InvariantCulture,
            $"\u001b[27;{KittyModifiers(modifiers)};{code}~");
        return true;
    }

    private static string? EncodeVt52(Key key, KeyModifiers modifiers, bool applicationKeypad)
    {
        var sequence = key switch
        {
            Key.Up => "\u001bA",
            Key.Down => "\u001bB",
            Key.Right => "\u001bC",
            Key.Left => "\u001bD",
            Key.F1 => "\u001bP",
            Key.F2 => "\u001bQ",
            Key.F3 => "\u001bR",
            Key.F4 => "\u001bS",
            >= Key.NumPad0 and <= Key.NumPad9 when applicationKeypad =>
                $"\u001b?{(char)('p' + key - Key.NumPad0)}",
            Key.Decimal when applicationKeypad => "\u001b?n",
            Key.Subtract when applicationKeypad => "\u001b?m",
            Key.Add when applicationKeypad => "\u001b?k",
            Key.Multiply when applicationKeypad => "\u001b?j",
            Key.Divide when applicationKeypad => "\u001b?o",
            Key.Return or Key.LineFeed => "\r",
            Key.Tab => "\t",
            Key.Back => "\b",
            Key.Escape => "\u001b",
            _ => null,
        };
        return sequence is not null && modifiers.HasFlag(KeyModifiers.Alt)
            ? "\u001b" + sequence
            : sequence;
    }

    private static string? EncodeKitty(
        Key key,
        KeyModifiers modifiers,
        PhysicalKey physicalKey,
        string? keySymbol,
        KittyKeyboardFlags flags,
        TerminalKeyEventType eventType)
    {
        if (!flags.HasFlag(KittyKeyboardFlags.ReportEventTypes))
        {
            // Without event-type reporting, releases are not sent and repeats are
            // reported exactly like presses (they must not fall back to legacy).
            if (eventType == TerminalKeyEventType.Release)
            {
                return null;
            }

            eventType = TerminalKeyEventType.Press;
        }

        // Cursor/navigation/function keys already have a well-known legacy escape
        // sequence (e.g. "\u001b[A" for Up, "\u001b[3~" for Delete) recognized by
        // virtually every terminal application. Per the kitty keyboard protocol
        // spec, these keys keep using that legacy-compatible form -- with an
        // added modifier/event-type subfield when needed -- even when the
        // "disambiguate escape codes" flag is set; they only ever switch to the
        // numeric "CSI codepoint u" form for keys with no legacy representation.
        // Sending the raw private-use codepoint here (as opposed to the legacy
        // form) is not recognized by applications such as Claude Code's Ink-based
        // prompts, which silently drop the key event -- breaking arrow-key
        // navigation entirely.
        if (TryLegacyFunctionalKey(key, out var legacyForm))
        {
            var reportEvents = flags.HasFlag(KittyKeyboardFlags.ReportEventTypes);
            if (!flags.HasFlag(KittyKeyboardFlags.ReportAllKeysAsEscapeCodes) &&
                !flags.HasFlag(KittyKeyboardFlags.DisambiguateEscapeCodes) &&
                !reportEvents)
            {
                return null;
            }

            return EncodeLegacyFunctionalKey(legacyForm, modifiers, eventType, reportEvents);
        }

        var codepoint = KittyCodepoint(key);
        var textKey = codepoint == 0;
        if (textKey)
        {
            codepoint = KittyTextBaseCodepoint(key, physicalKey, keySymbol);
        }

        if (codepoint == 0)
        {
            return null;
        }

        var allKeys = flags.HasFlag(KittyKeyboardFlags.ReportAllKeysAsEscapeCodes);
        var disambiguate = flags.HasFlag(KittyKeyboardFlags.DisambiguateEscapeCodes);
        var altOrControl = modifiers.HasFlag(KeyModifiers.Alt) ||
                           modifiers.HasFlag(KeyModifiers.Control) ||
                           modifiers.HasFlag(KeyModifiers.Meta);
        var disambiguated = disambiguate &&
            (key == Key.Escape ||
             (key is Key.Return or Key.LineFeed or Key.Tab or Key.Back &&
              modifiers != KeyModifiers.None) ||
             (textKey && altOrControl) ||
             (codepoint >= 57344 && !IsModifierKey(key)));
        var release = eventType == TerminalKeyEventType.Release &&
                      flags.HasFlag(KittyKeyboardFlags.ReportEventTypes);
        if (!allKeys && !disambiguated && !release)
        {
            return null;
        }

        var modifier = KittyModifiers(modifiers);
        var hasEventSuffix = flags.HasFlag(KittyKeyboardFlags.ReportEventTypes) &&
                             eventType != TerminalKeyEventType.Press;
        var canIncludeAssociatedText = allKeys &&
                                       flags.HasFlag(KittyKeyboardFlags.ReportAssociatedText) &&
                                       eventType != TerminalKeyEventType.Release &&
                                       !modifiers.HasFlag(KeyModifiers.Control) &&
                                       !string.IsNullOrEmpty(keySymbol);
        var hasModifierField = modifier != 1 || hasEventSuffix;
        if (!hasModifierField && !canIncludeAssociatedText)
        {
            switch (codepoint)
            {
                case 27: return "\u001b[27u";
                case 13: return "\u001b[13u";
                case 9: return "\u001b[9u";
                case 127: return "\u001b[127u";
            }
        }

        Span<char> associatedScratch = stackalloc char[64];
        var associatedWritten = 0;
        var hasAssociated = canIncludeAssociatedText &&
                            TryWriteAssociatedRunes(keySymbol!, associatedScratch, out associatedWritten);

        Span<char> buffer = stackalloc char[96];
        buffer[0] = '\u001b';
        buffer[1] = '[';
        var pos = 2;
        codepoint.TryFormat(buffer[pos..], out var cpChars, provider: CultureInfo.InvariantCulture);
        pos += cpChars;

        if (hasModifierField || hasAssociated)
        {
            buffer[pos++] = ';';
            if (hasModifierField)
            {
                modifier.TryFormat(buffer[pos..], out var modChars, provider: CultureInfo.InvariantCulture);
                pos += modChars;
                if (hasEventSuffix)
                {
                    buffer[pos++] = ':';
                    buffer[pos++] = (char)('0' + (int)eventType);
                }
            }

            if (hasAssociated)
            {
                buffer[pos++] = ';';
                associatedScratch[..associatedWritten].CopyTo(buffer[pos..]);
                pos += associatedWritten;
            }
        }

        buffer[pos++] = 'u';
        return new string(buffer[..pos]);
    }

    private static bool TryWriteAssociatedRunes(
        string text,
        Span<char> destination,
        out int charsWritten)
    {
        charsWritten = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (!IsKittyText(rune))
            {
                charsWritten = 0;
                return false;
            }

            if (charsWritten > 0)
            {
                if (charsWritten >= destination.Length)
                {
                    charsWritten = 0;
                    return false;
                }

                destination[charsWritten++] = ':';
            }

            if (!rune.Value.TryFormat(destination[charsWritten..], out var written, provider: CultureInfo.InvariantCulture))
            {
                charsWritten = 0;
                return false;
            }

            charsWritten += written;
        }

        return charsWritten > 0;
    }

    private readonly record struct LegacyFunctionalKeyForm(
        char? Letter,
        int? TildeNumber,
        bool UnmodifiedUsesSs3 = false);

    private static bool TryLegacyFunctionalKey(Key key, out LegacyFunctionalKeyForm form)
    {
        form = key switch
        {
            Key.Up => new LegacyFunctionalKeyForm('A', null),
            Key.Down => new LegacyFunctionalKeyForm('B', null),
            Key.Right => new LegacyFunctionalKeyForm('C', null),
            Key.Left => new LegacyFunctionalKeyForm('D', null),
            Key.Home => new LegacyFunctionalKeyForm('H', null),
            Key.End => new LegacyFunctionalKeyForm('F', null),
            Key.Insert => new LegacyFunctionalKeyForm(null, 2),
            Key.Delete => new LegacyFunctionalKeyForm(null, 3),
            Key.PageUp => new LegacyFunctionalKeyForm(null, 5),
            Key.PageDown => new LegacyFunctionalKeyForm(null, 6),
            Key.F1 => new LegacyFunctionalKeyForm('P', null, UnmodifiedUsesSs3: true),
            Key.F2 => new LegacyFunctionalKeyForm('Q', null, UnmodifiedUsesSs3: true),
            // F3 has no letter form: "CSI R" conflicts with Cursor Position Report.
            Key.F3 => new LegacyFunctionalKeyForm(null, 13),
            Key.F4 => new LegacyFunctionalKeyForm('S', null, UnmodifiedUsesSs3: true),
            Key.F5 => new LegacyFunctionalKeyForm(null, 15),
            Key.F6 => new LegacyFunctionalKeyForm(null, 17),
            Key.F7 => new LegacyFunctionalKeyForm(null, 18),
            Key.F8 => new LegacyFunctionalKeyForm(null, 19),
            Key.F9 => new LegacyFunctionalKeyForm(null, 20),
            Key.F10 => new LegacyFunctionalKeyForm(null, 21),
            Key.F11 => new LegacyFunctionalKeyForm(null, 23),
            Key.F12 => new LegacyFunctionalKeyForm(null, 24),
            _ => default,
        };
        return form.Letter is not null || form.TildeNumber is not null;
    }

    private static string EncodeLegacyFunctionalKey(
        LegacyFunctionalKeyForm form,
        KeyModifiers modifiers,
        TerminalKeyEventType eventType,
        bool reportEvents)
    {
        var modifier = KittyModifiers(modifiers);
        var hasEventSuffix = reportEvents && eventType != TerminalKeyEventType.Press;
        var hasModifierField = modifier != 1 || hasEventSuffix;

        if (!hasModifierField)
        {
            if (form.Letter is char unmodifiedLetter)
            {
                return form.UnmodifiedUsesSs3
                    ? unmodifiedLetter switch
                    {
                        'P' => "\u001bOP",
                        'Q' => "\u001bOQ",
                        'S' => "\u001bOS",
                        _ => $"\u001bO{unmodifiedLetter}",
                    }
                    : unmodifiedLetter switch
                    {
                        'A' => "\u001b[A",
                        'B' => "\u001b[B",
                        'C' => "\u001b[C",
                        'D' => "\u001b[D",
                        'H' => "\u001b[H",
                        'F' => "\u001b[F",
                        _ => $"\u001b[{unmodifiedLetter}",
                    };
            }

            return $"\u001b[{form.TildeNumber}~";
        }

        Span<char> buffer = stackalloc char[32];
        buffer[0] = '\u001b';
        buffer[1] = '[';
        var pos = 2;
        var prefixNum = form.Letter is not null ? 1 : form.TildeNumber!.Value;
        prefixNum.TryFormat(buffer[pos..], out var numChars, provider: CultureInfo.InvariantCulture);
        pos += numChars;
        buffer[pos++] = ';';
        modifier.TryFormat(buffer[pos..], out var modChars, provider: CultureInfo.InvariantCulture);
        pos += modChars;
        if (hasEventSuffix)
        {
            buffer[pos++] = ':';
            buffer[pos++] = (char)('0' + (int)eventType);
        }

        buffer[pos++] = form.Letter ?? '~';
        return new string(buffer[..pos]);
    }

    internal static string? EncodeKittyTextInput(string text, KittyKeyboardFlags flags)
    {
        if (!flags.HasFlag(KittyKeyboardFlags.ReportAssociatedText) ||
            string.IsNullOrEmpty(text))
        {
            return null;
        }

        var maxLength = 8 + (text.Length * 8);
        char[]? rented = null;
        Span<char> buffer = maxLength <= 256
            ? stackalloc char[maxLength]
            : (rented = ArrayPool<char>.Shared.Rent(maxLength));
        try
        {
            "\u001b[0;;".AsSpan().CopyTo(buffer);
            if (!TryWriteAssociatedRunes(text, buffer[5..^1], out var written))
            {
                return null;
            }

            var total = 5 + written;
            buffer[total++] = 'u';
            return new string(buffer[..total]);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    private static int KittyTextBaseCodepoint(
        Key key,
        PhysicalKey physicalKey,
        string? keySymbol)
    {
        if (key is >= Key.A and <= Key.Z)
        {
            return 'a' + key - Key.A;
        }

        if (key is >= Key.D0 and <= Key.D9)
        {
            return '0' + key - Key.D0;
        }

        // A key that types a non-ASCII letter in the active layout ("ç" on the
        // Portuguese layout) reports that letter, never the US character at its
        // position (";"), with or without Ctrl. Kitty's key code must not change
        // with Shift, and only a letter with case is known unshifted (its
        // lowercase); any other symbol ("«", "º", "ß") keeps its key position.
        if (TrySingleRune(keySymbol, out var layoutRune) &&
            layoutRune.Value > 0x7F &&
            IsKittyText(layoutRune) &&
            Rune.ToUpperInvariant(layoutRune) != Rune.ToLowerInvariant(layoutRune))
        {
            return Rune.ToLowerInvariant(layoutRune).Value;
        }

        var physicalCodepoint = physicalKey switch
        {
            >= PhysicalKey.A and <= PhysicalKey.Z => 'a' + physicalKey - PhysicalKey.A,
            >= PhysicalKey.Digit0 and <= PhysicalKey.Digit9 =>
                '0' + physicalKey - PhysicalKey.Digit0,
            PhysicalKey.Space => ' ',
            PhysicalKey.Backquote => '`',
            PhysicalKey.Backslash => '\\',
            PhysicalKey.BracketLeft => '[',
            PhysicalKey.BracketRight => ']',
            PhysicalKey.Comma => ',',
            PhysicalKey.Equal => '=',
            PhysicalKey.Minus => '-',
            PhysicalKey.Period => '.',
            PhysicalKey.Quote => '\'',
            PhysicalKey.Semicolon => ';',
            PhysicalKey.Slash => '/',
            _ => 0,
        };
        if (physicalCodepoint != 0)
        {
            return physicalCodepoint;
        }

        return TrySingleRune(keySymbol, out var rune) ? Rune.ToLowerInvariant(rune).Value : 0;
    }

    private static bool IsKittyText(Rune rune) =>
        rune.Value is > 0x1F and < 0x7F or > 0x9F;

    // Keys with a legacy escape sequence (arrows, Home/End, Insert/Delete,
    // PageUp/PageDown, F1-F12) are handled earlier by TryLegacyFunctionalKey /
    // EncodeLegacyFunctionalKey and never reach this codepoint table.
    private static int KittyCodepoint(Key key) => key switch
    {
        Key.Escape => 27,
        Key.Return or Key.LineFeed => 13,
        Key.Tab => 9,
        Key.Back => 127,
        Key.CapsLock => 57358,
        Key.Scroll => 57359,
        Key.NumLock => 57360,
        Key.PrintScreen or Key.Snapshot => 57361,
        Key.Pause => 57362,
        Key.Apps => 57363,
        >= Key.F13 and <= Key.F24 => 57376 + (key - Key.F13),
        >= Key.NumPad0 and <= Key.NumPad9 => 57399 + (key - Key.NumPad0),
        Key.Decimal => 57409,
        Key.Divide => 57410,
        Key.Multiply => 57411,
        Key.Subtract => 57412,
        Key.Add => 57413,
        Key.LeftShift => 57441,
        Key.LeftCtrl => 57442,
        Key.LeftAlt => 57443,
        Key.LWin => 57444,
        Key.RightShift => 57447,
        Key.RightCtrl => 57448,
        Key.RightAlt => 57449,
        Key.RWin => 57450,
        _ => 0,
    };

    private static string? EncodeWin32(
        Key key,
        KeyModifiers modifiers,
        string? keySymbol,
        TerminalKeyEventType eventType,
        ushort repeatCount)
    {
        // A modifier key-down has no character. ConPTY still turns that record
        // into a NUL on the PTY, so a shifted password arrives as "\0P\0@ss..."
        // and sudo rejects it. The character key carries the modifier state.
        if (IsModifierKey(key))
        {
            return null;
        }

        var virtualKey = VirtualKey(key);
        var unicode = key is Key.Return or Key.LineFeed
            ? (int)'\r'
            : ControlCharacter(key, modifiers)
                ?? (TrySingleRune(keySymbol, out var rune) ? rune.Value : LegacyCharacter(key));
        if (virtualKey == 0 && unicode == 0)
        {
            return null;
        }

        var keyDown = eventType == TerminalKeyEventType.Release ? 0 : 1;
        var controlState =
            (modifiers.HasFlag(KeyModifiers.Shift) ? 0x10 : 0) |
            (modifiers.HasFlag(KeyModifiers.Alt) ? 0x02 : 0) |
            (modifiers.HasFlag(KeyModifiers.Control) ? 0x08 : 0);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"\u001b[{virtualKey};0;{unicode};{keyDown};{controlState};{Math.Max(1, (int)repeatCount)}_");
    }

    // Ctrl+C must be U+0003, not 'c'. ConPTY writes the Unicode field to the
    // PTY; only ETX raises SIGINT while sudo is waiting for a password.
    private static int? ControlCharacter(Key key, KeyModifiers modifiers)
    {
        if (!modifiers.HasFlag(KeyModifiers.Control) ||
            modifiers.HasFlag(KeyModifiers.Alt) ||
            modifiers.HasFlag(KeyModifiers.Shift) ||
            key is < Key.A or > Key.Z)
        {
            return null;
        }

        return key - Key.A + 1;
    }

    private static bool IsModifierKey(Key key) => key is
        Key.LeftShift or Key.RightShift or
        Key.LeftCtrl or Key.RightCtrl or
        Key.LeftAlt or Key.RightAlt or
        Key.LWin or Key.RWin;

    // Browser hosts often omit KeySymbol for non-character keys. ConPTY's
    // Win32 input translator drops VK_RETURN when the character is 0, so
    // Command Prompt never sees Enter. PowerShell accepts the virtual key alone.
    private static int LegacyCharacter(Key key) => key switch
    {
        Key.Tab => '\t',
        Key.Back => '\b',
        Key.Escape => '\u001b',
        Key.Space => ' ',
        _ => 0,
    };

    private static int VirtualKey(Key key) => key switch
    {
        >= Key.A and <= Key.Z => 0x41 + key - Key.A,
        >= Key.D0 and <= Key.D9 => 0x30 + key - Key.D0,
        >= Key.NumPad0 and <= Key.NumPad9 => 0x60 + key - Key.NumPad0,
        Key.Return or Key.LineFeed => 0x0D,
        Key.Tab => 0x09,
        Key.Back => 0x08,
        Key.Escape => 0x1B,
        Key.Left => 0x25,
        Key.Up => 0x26,
        Key.Right => 0x27,
        Key.Down => 0x28,
        Key.Delete => 0x2E,
        Key.Insert => 0x2D,
        Key.Home => 0x24,
        Key.End => 0x23,
        Key.PageUp => 0x21,
        Key.PageDown => 0x22,
        >= Key.F1 and <= Key.F12 => 0x70 + key - Key.F1,
        Key.LeftShift or Key.RightShift => 0x10,
        Key.LeftCtrl or Key.RightCtrl => 0x11,
        Key.LeftAlt or Key.RightAlt => 0x12,
        Key.LWin or Key.RWin => 0x5B,
        Key.Space => 0x20,
        Key.OemSemicolon => 0xBA,
        Key.OemPlus => 0xBB,
        Key.OemComma => 0xBC,
        Key.OemMinus => 0xBD,
        Key.OemPeriod => 0xBE,
        Key.OemQuestion => 0xBF,
        Key.OemTilde => 0xC0,
        Key.OemOpenBrackets => 0xDB,
        Key.OemPipe => 0xDC,
        Key.OemCloseBrackets => 0xDD,
        Key.OemQuotes => 0xDE,
        Key.OemBackslash => 0xE2,
        _ => 0,
    };

    public static string? NormalizeOptionAsMetaSymbol(
        Key key,
        KeyModifiers modifiers,
        string? keySymbol,
        bool optionAsMeta)
    {
        if (!optionAsMeta ||
            !modifiers.HasFlag(KeyModifiers.Alt) ||
            modifiers.HasFlag(KeyModifiers.Control) ||
            modifiers.HasFlag(KeyModifiers.Meta))
        {
            return keySymbol;
        }

        if (key is >= Key.A and <= Key.Z)
        {
            var letter = (char)((modifiers.HasFlag(KeyModifiers.Shift) ? 'A' : 'a') + (key - Key.A));
            return letter.ToString();
        }

        if (key is >= Key.D0 and <= Key.D9)
        {
            return ((char)('0' + (key - Key.D0))).ToString();
        }

        return keySymbol;
    }

    // On Windows, Avalonia gives Alt+letter the key's uppercase letter ("X") whether
    // or not Shift is held, so Alt+X would reach the program as Alt+Shift+X: ESC X,
    // which vim reads as "X" (delete the letter before the cursor). Without Shift,
    // the letter is lowercase.
    public static string? NormalizeAltLetterSymbol(
        Key key,
        KeyModifiers modifiers,
        string? keySymbol)
    {
        if (!modifiers.HasFlag(KeyModifiers.Alt) ||
            modifiers.HasFlag(KeyModifiers.Control) ||
            modifiers.HasFlag(KeyModifiers.Shift) ||
            key is < Key.A or > Key.Z ||
            keySymbol is not [var letter] ||
            letter != (char)('A' + (key - Key.A)))
        {
            return keySymbol;
        }

        return char.ToLowerInvariant(letter).ToString();
    }

    // Windows reports AltGr as Ctrl+Alt. A Ctrl+Alt key that types a character
    // (AltGr+8 is "[" on the Portuguese layout) is that character, not a chord;
    // a real Ctrl+Alt chord types nothing, so it has no symbol and is kept.
    public static KeyModifiers NormalizeAltGrModifiers(
        KeyModifiers modifiers,
        string? keySymbol,
        bool altGrIsCtrlAlt)
    {
        const KeyModifiers ctrlAlt = KeyModifiers.Control | KeyModifiers.Alt;
        if (!altGrIsCtrlAlt ||
            (modifiers & ctrlAlt) != ctrlAlt ||
            modifiers.HasFlag(KeyModifiers.Meta) ||
            !TrySingleRune(keySymbol, out var rune) ||
            !IsKittyText(rune))
        {
            return modifiers;
        }

        return modifiers & ~ctrlAlt;
    }

    private static int KittyModifiers(KeyModifiers modifiers) =>
        1 +
        (modifiers.HasFlag(KeyModifiers.Shift) ? 1 : 0) +
        (modifiers.HasFlag(KeyModifiers.Alt) ? 2 : 0) +
        (modifiers.HasFlag(KeyModifiers.Control) ? 4 : 0) +
        (modifiers.HasFlag(KeyModifiers.Meta) ? 8 : 0);

    private static bool TrySingleRune(string? text, out Rune rune)
    {
        rune = default;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var status = Rune.DecodeFromUtf16(text, out rune, out var consumed);
        return status == System.Buffers.OperationStatus.Done && consumed == text.Length;
    }
}
