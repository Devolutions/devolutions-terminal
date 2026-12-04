using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;

namespace Devolutions.Terminal.Core;

public sealed class VtParser
{
    private const int MaxParameters = 32;
    private const int MaxStringBytes = 1024 * 1024;
    // A 768-KiB inline image expands to exactly 1 MiB of base64; leave
    // bounded room for the OSC command and its metadata as well.
    private const int MaxOscStringBytes = MaxStringBytes + (16 * 1024);
    private const int MaxDcsPayloadBytes = TerminalImageLimits.MaximumDcsPayloadBytes;
    private const int MaxDcsIntermediates = 2;
    private const int MaxEscIntermediates = 3;

    private static readonly SearchValues<byte> StringControlBytes = SearchValues.Create(
    [
        0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07,
        0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F,
        0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17,
        0x18, 0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F,
        0x7F,
    ]);

    private enum State
    {
        Ground,
        Escape,
        EscapeIntermediate,
        CsiEntry,
        CsiParam,
        CsiIntermediate,
        CsiIgnore,
        DcsEntry,
        DcsParam,
        DcsIntermediate,
        DcsPassthrough,
        DcsEscape,
        DcsIgnore,
        Vt52CursorRow,
        Vt52CursorColumn,
        OscString,
        OscEscape,
        ApcString,
        ApcEscape,
        StringIgnore,
        StringEscape,
    }

    private readonly IVtDispatch _dispatch;
    private readonly TerminalEngine? _engine;
    private readonly int[] _parameters = new int[MaxParameters];
    private readonly bool[] _subparameters = new bool[MaxParameters];
    private readonly int[] _csiParameters = new int[MaxParameters];
    private readonly bool[] _csiSubparameters = new bool[MaxParameters];
    private int _csiDispatchDepth;
    private readonly Rune[] _runeScratch = new Rune[256];
    private int _printRunesDepth;
    private bool _nextIsSubparameter;
    private readonly List<byte> _osc = [];
    private int _oscSequenceLength;
    private bool _oscHasSeparator;
    // Byte limit of an OSC dispatched as raw bytes (7501, 7577); 0 for other commands.
    private int _oscRawLimit;
    private readonly List<byte> _apc = [];
    private List<byte> _dcs = [];
    private List<byte> _dcsDispatchScratch = [];
    private int _dcsDispatchDepth;
    private readonly byte[] _dcsIntermediates = new byte[MaxDcsIntermediates];
    private readonly byte[] _escIntermediates = new byte[MaxEscIntermediates];
    private State _state;
    private int _parameterCount;
    private int _currentParameter = -1;
    private byte _intermediate;
    private byte _privateMarker;
    private byte _dcsFinal;
    private int _dcsIntermediateCount;
    private int _escIntermediateCount;
    private bool _dcsEscapeCanDispatch;
    private byte _vt52Row;
    private bool _ansiMode = true;
    private bool _stringIgnoreAllowsBel;
    private int _utf8Needed;
    private int _utf8Accumulator;
    private int _utf8Minimum;

    internal bool IsInDcs =>
        _state is State.DcsEntry or State.DcsParam or State.DcsIntermediate or State.DcsPassthrough or State.DcsIgnore;

    public VtParser(IVtDispatch dispatch)
    {
        _dispatch = dispatch;
        _engine = dispatch as TerminalEngine;
    }

    public void Process(ReadOnlySpan<byte> data)
    {
        var index = 0;
        while (index < data.Length)
        {
            if (_state == State.Ground && _utf8Needed == 0 && IsPrintableAscii(data[index]))
            {
                // Hand whole printable-ASCII runs to the dispatcher. Single characters
                // between escape sequences are common, so only start the vectorized
                // scan once a second printable byte follows.
                var run = 1;
                if (index + 1 < data.Length && IsPrintableAscii(data[index + 1]))
                {
                    run = data[index..].IndexOfAnyExceptInRange((byte)0x20, (byte)0x7E);
                    run = run < 0 ? data.Length - index : run;
                }

                _dispatch.PrintAscii(data.Slice(index, run));
                index += run;
                continue;
            }

            if (_state == State.DcsPassthrough)
            {
                var remaining = data[index..];
                var run = remaining.IndexOfAny(StringControlBytes);
                if (run < 0)
                {
                    run = remaining.Length;
                }

                if (run > 0)
                {
                    if (_dcs.Count + run <= MaxDcsPayloadBytes)
                    {
                        _dcs.AddRange(remaining[..run]);
                    }
                    else
                    {
                        _dcs.Clear();
                        _state = State.DcsIgnore;
                    }

                    index += run;
                    continue;
                }
            }
            else if (_state == State.ApcString)
            {
                var remaining = data[index..];
                var run = remaining.IndexOfAny(StringControlBytes);
                if (run < 0)
                {
                    run = remaining.Length;
                }

                if (run > 0)
                {
                    if (_apc.Count + run <= MaxStringBytes)
                    {
                        _apc.AddRange(remaining[..run]);
                    }
                    else
                    {
                        _apc.Clear();
                        _stringIgnoreAllowsBel = false;
                        _state = State.StringIgnore;
                    }

                    index += run;
                    continue;
                }
            }

            if (data[index] >= 0xC2 && _state == State.Ground && _utf8Needed == 0)
            {
                var consumed = DecodePrintableRun(data[index..]);
                if (consumed > 0)
                {
                    index += consumed;
                    continue;
                }
            }

            if (data[index] == 0x1B && _state == State.Ground && _utf8Needed == 0)
            {
                var consumed = TryProcessCsi(data[index..]);
                if (consumed > 0)
                {
                    index += consumed;
                    continue;
                }
            }

            if (data[index] < 0x20 && data[index] is not (0x18 or 0x1A or 0x1B) &&
                _state == State.Ground && _utf8Needed == 0)
            {
                // What ProcessByte does with a C0 control in ground state with no
                // UTF-8 pending, without its string-state checks: CR and LF end
                // every line.
                _dispatch.ExecuteC0(data[index++]);
                continue;
            }

            ProcessByte(data[index++]);
        }
    }

    /// <summary>
    /// Decodes a run that starts with a well-formed UTF-8 sequence and continues
    /// with well-formed sequences and short printable-ASCII stretches, and hands it
    /// to <see cref="IVtDispatch.PrintRunes"/>. Each well-formed sequence is exactly
    /// what the byte path would decode into one Print, and each printable ASCII byte
    /// one Print too. The run stops before controls, malformed or split input, and
    /// long ASCII stretches (left to the ASCII path). Returns the bytes consumed.
    /// </summary>
    private int DecodePrintableRun(ReadOnlySpan<byte> data)
    {
        // A handler that feeds this parser again must not overwrite the run the
        // outer call is still printing.
        var runes = _printRunesDepth == 0 ? _runeScratch : new Rune[_runeScratch.Length];
        var count = 0;
        var index = 0;
        while (index < data.Length && count < runes.Length)
        {
            var value = data[index];
            if (IsPrintableAscii(value))
            {
                // One look per ASCII stretch: 16 or more printable bytes go to the
                // ASCII path, a shorter stretch joins the run whole. Stretches inside
                // non-ASCII text are short, so a scalar count beats a vector search.
                var limit = Math.Min(16, data.Length - index);
                var stretch = 1;
                while (stretch < limit && IsPrintableAscii(data[index + stretch]))
                {
                    stretch++;
                }

                if (stretch == 16)
                {
                    break;
                }

                stretch = Math.Min(stretch, runes.Length - count);
                for (var offset = 0; offset < stretch; offset++)
                {
                    runes[count++] = new Rune(data[index + offset]);
                }

                index += stretch;
                continue;
            }

            // CJK and emoji text is long runs of 3- or 4-byte sequences: take four
            // at a time when the next 16 bytes allow.
            if (value >= 0xE0 && data.Length - index >= 16 && runes.Length - count >= 4)
            {
                var consumed = DecodeWideBlock(data[index..], ref runes[count]);
                if (consumed > 0)
                {
                    index += consumed;
                    count += 4;
                    continue;
                }
            }

            // Two- to four-byte sequences, decoded inline with the validity rules
            // of the byte path (no overlong forms, no surrogates, nothing past
            // U+10FFFF); everything else goes through the general decoder.
            if (value <= 0xDF && value >= 0xC2 && index + 1 < data.Length && (data[index + 1] & 0xC0) == 0x80)
            {
                runes[count++] = new Rune(((value & 0x1F) << 6) | (data[index + 1] & 0x3F));
                index += 2;
                continue;
            }

            if (value is >= 0xE0 and <= 0xEF && index + 2 < data.Length &&
                (data[index + 1] & 0xC0) == 0x80 && (data[index + 2] & 0xC0) == 0x80)
            {
                var scalar = ((value & 0x0F) << 12) | ((data[index + 1] & 0x3F) << 6) | (data[index + 2] & 0x3F);
                if (scalar >= 0x800 && scalar is < 0xD800 or > 0xDFFF)
                {
                    runes[count++] = new Rune(scalar);
                    index += 3;
                    continue;
                }
            }

            if (value is >= 0xF0 and <= 0xF4 && index + 3 < data.Length &&
                (data[index + 1] & 0xC0) == 0x80 && (data[index + 2] & 0xC0) == 0x80 && (data[index + 3] & 0xC0) == 0x80)
            {
                var scalar = ((value & 0x07) << 18) | ((data[index + 1] & 0x3F) << 12) |
                             ((data[index + 2] & 0x3F) << 6) | (data[index + 3] & 0x3F);
                if (scalar is >= 0x10000 and <= 0x10FFFF)
                {
                    runes[count++] = new Rune(scalar);
                    index += 4;
                    continue;
                }
            }

            if (value < 0xC2 ||
                Rune.DecodeFromUtf8(data[index..], out var rune, out var length) != OperationStatus.Done)
            {
                break;
            }

            runes[count++] = rune;
            index += length;
        }

        if (count > 0)
        {
            _printRunesDepth++;
            try
            {
                _dispatch.PrintRunes(runes.AsSpan(0, count));
            }
            finally
            {
                _printRunesDepth--;
            }
        }

        return index;
    }

    /// <summary>
    /// Decodes four well-formed 3-byte sequences (12 bytes) or four well-formed
    /// 4-byte sequences (16 bytes) at the start of <paramref name="data"/> into
    /// <paramref name="destination"/> and the three runes after it, with the
    /// validity rules of the scalar decode: no overlong forms, no surrogates,
    /// nothing past U+10FFFF. Returns the bytes consumed, or 0 for anything else
    /// (mixed lengths, ASCII, malformed input), which the scalar decode then takes.
    /// </summary>
    private static int DecodeWideBlock(ReadOnlySpan<byte> data, ref Rune destination)
    {
        if (!Vector128.IsHardwareAccelerated || data.Length < 16)
        {
            return 0;
        }

        var block = Vector128.LoadUnsafe(ref MemoryMarshal.GetReference(data));
        ref var output = ref Unsafe.As<Rune, int>(ref destination);

        // Lead bytes E0-EF at 0, 3, 6 and 9, continuation bytes (10xxxxxx) between.
        var threeByte = Vector128.Create((byte)0xF0, 0xC0, 0xC0, 0xF0, 0xC0, 0xC0, 0xF0, 0xC0, 0xC0, 0xF0, 0xC0, 0xC0, 0, 0, 0, 0);
        var threeLeads = Vector128.Create((byte)0xE0, 0x80, 0x80, 0xE0, 0x80, 0x80, 0xE0, 0x80, 0x80, 0xE0, 0x80, 0x80, 0, 0, 0, 0);
        if (Vector128.EqualsAll(block & threeByte, threeLeads))
        {
            // Each sequence into an int lane as lead << 16 | second << 8 | third.
            var lanes = Vector128.Shuffle(
                block,
                Vector128.Create((byte)2, 1, 0, 0xFF, 5, 4, 3, 0xFF, 8, 7, 6, 0xFF, 11, 10, 9, 0xFF)).AsInt32();
            var scalars = ((lanes & Vector128.Create(0x0F0000)) >>> 4) |
                          ((lanes & Vector128.Create(0x3F00)) >>> 2) |
                          (lanes & Vector128.Create(0x3F));
            var invalid = Vector128.LessThan(scalars, Vector128.Create(0x800)) |
                          Vector128.Equals(scalars & Vector128.Create(0xF800), Vector128.Create(0xD800));
            if (invalid != Vector128<int>.Zero)
            {
                return 0;
            }

            scalars.StoreUnsafe(ref output);
            return 12;
        }

        // Lead bytes F0-F7 at 0, 4, 8 and 12; the range check below rejects F5-F7.
        var fourByte = Vector128.Create((byte)0xF8, 0xC0, 0xC0, 0xC0, 0xF8, 0xC0, 0xC0, 0xC0, 0xF8, 0xC0, 0xC0, 0xC0, 0xF8, 0xC0, 0xC0, 0xC0);
        var fourLeads = Vector128.Create((byte)0xF0, 0x80, 0x80, 0x80, 0xF0, 0x80, 0x80, 0x80, 0xF0, 0x80, 0x80, 0x80, 0xF0, 0x80, 0x80, 0x80);
        if (Vector128.EqualsAll(block & fourByte, fourLeads))
        {
            // Each sequence into an int lane, lead byte highest.
            var lanes = Vector128.Shuffle(
                block,
                Vector128.Create((byte)3, 2, 1, 0, 7, 6, 5, 4, 11, 10, 9, 8, 15, 14, 13, 12)).AsInt32();
            var scalars = ((lanes >>> 6) & Vector128.Create(0x1C0000)) |
                          ((lanes >>> 4) & Vector128.Create(0x3F000)) |
                          ((lanes >>> 2) & Vector128.Create(0xFC0)) |
                          (lanes & Vector128.Create(0x3F));
            // U+10000-U+10FFFF: one unsigned compare after the subtraction.
            var outOfRange = Vector128.GreaterThan(
                (scalars - Vector128.Create(0x10000)).AsUInt32(),
                Vector128.Create(0xFFFFFu));
            if (outOfRange != Vector128<uint>.Zero)
            {
                return 0;
            }

            scalars.StoreUnsafe(ref output);
            return 16;
        }

        return 0;
    }

    /// <summary>
    /// Parses a complete, plain CSI sequence (<c>ESC [</c>, optional private
    /// marker, digits, ';' and ':' separators, final byte) in one pass instead of
    /// feeding each byte through the state machine. Parameters go through the same
    /// helpers and <see cref="DispatchCsi"/> as the byte path. Anything else
    /// (intermediates, embedded controls, ignored or overflowing sequences, or a
    /// sequence that continues in the next chunk) returns 0 without consuming
    /// input, and the state machine handles it.
    /// </summary>
    private int TryProcessCsi(ReadOnlySpan<byte> data)
    {
        if (!_ansiMode || data.Length < 3 || data[1] != (byte)'[')
        {
            return 0;
        }

        var start = 2;
        var privateMarker = data[2] is >= 0x3C and <= 0x3F ? data[2] : (byte)0;
        if (privateMarker != 0)
        {
            start = 3;
        }

        var final = -1;
        var separators = 0;
        for (var index = start; index < data.Length; index++)
        {
            var value = data[index];
            if (value is >= (byte)'0' and <= (byte)'9')
            {
                continue;
            }

            if (value is (byte)';' or (byte)':')
            {
                separators++;
                continue;
            }

            if (IsFinal(value))
            {
                final = index;
            }

            break;
        }

        // A separator pushing past the limit puts the byte path in CsiIgnore and
        // drops the sequence. An overflowing final push behaves the same in both
        // paths (DispatchCsi still dispatches), so only that case is excluded.
        if (final < 0 || separators > MaxParameters)
        {
            return 0;
        }

        if (_csiDispatchDepth > 0)
        {
            // A handler feeding this parser again must not overwrite the outer
            // sequence's dispatch arrays: take the state machine's copying path,
            // from the state after ESC and '[' (and the private marker, if any).
            ClearSequence();
            _state = State.CsiParam;
            _privateMarker = privateMarker;
            for (var index = start; index < final; index++)
            {
                var value = data[index];
                if (value == (byte)';')
                {
                    PushParameter();
                    _nextIsSubparameter = false;
                }
                else if (value == (byte)':')
                {
                    PushParameter();
                    _nextIsSubparameter = true;
                }
                else
                {
                    _currentParameter = _currentParameter < 0 ? 0 : _currentParameter;
                    _currentParameter = Math.Min((_currentParameter * 10) + (value - '0'), 65535);
                }
            }

            DispatchCsi(data[final]);
            return final + 1;
        }

        // Parse straight into the dispatch arrays with the pushes the state machine
        // would make, writing every flag below the count. The sequence fields are
        // untouched: ground state never reads them before ESC or CSI clears them.
        var parameters = _csiParameters;
        var subparameters = _csiSubparameters;
        var count = 0;
        var current = -1;
        var nextIsSubparameter = false;
        for (var index = start; index < final; index++)
        {
            var value = data[index];
            if (value is (byte)';' or (byte)':')
            {
                // At most MaxParameters separators, so this push always fits.
                subparameters[count] = nextIsSubparameter;
                parameters[count++] = current;
                current = -1;
                nextIsSubparameter = value == (byte)':';
            }
            else
            {
                current = Math.Min((Math.Max(current, 0) * 10) + (value - '0'), 65535);
            }
        }

        // The final push; one past the limit is dropped and the sequence still
        // dispatches, as in DispatchCsi.
        if ((current >= 0 || count > 0) && count < MaxParameters)
        {
            subparameters[count] = nextIsSubparameter;
            parameters[count++] = current;
        }

        InvokeCsi(data[final], parameters, subparameters, count, 0, privateMarker);
        return final + 1;
    }

    public void Reset()
    {
        _state = State.Ground;
        ClearSequence();
        _osc.Clear();
        _apc.Clear();
        ClearDcs();
        ResetUtf8();
        _ansiMode = true;
        _stringIgnoreAllowsBel = false;
    }

    private void ProcessByte(byte value)
    {
        if (_state is State.DcsEntry or State.DcsParam or State.DcsIntermediate or
            State.DcsPassthrough or State.DcsEscape or State.DcsIgnore)
        {
            ProcessDcs(value);
            return;
        }

        if (_state == State.OscString)
        {
            ProcessOsc(value);
            return;
        }

        if (_state == State.OscEscape)
        {
            if (value is 0x18 or 0x1A)
            {
                _osc.Clear();
                _state = State.Ground;
                _dispatch.ExecuteC0(value);
            }
            else if (value == (byte)'\\')
            {
                _oscSequenceLength++;
                FinishOsc();
            }
            else
            {
                // ESC not followed by '\' aborts the string and starts a new
                // sequence (VT500 parser), as DCS does; otherwise an unterminated
                // string would swallow all following output.
                _osc.Clear();
                _state = State.Escape;
                ClearSequence();
                ProcessByte(value);
            }

            return;
        }

        if (_state == State.ApcString)
        {
            ProcessApc(value);
            return;
        }

        if (_state == State.ApcEscape)
        {
            if (value is 0x18 or 0x1A)
            {
                _apc.Clear();
                _state = State.Ground;
                _dispatch.ExecuteC0(value);
            }
            else if (value == (byte)'\\')
            {
                FinishApc();
            }
            else
            {
                // ESC not followed by '\' aborts the string and starts a new
                // sequence (VT500 parser), as DCS does; otherwise an unterminated
                // string would swallow all following output.
                _apc.Clear();
                _state = State.Escape;
                ClearSequence();
                ProcessByte(value);
            }

            return;
        }

        if (_state == State.StringIgnore)
        {
            if (value is 0x18 or 0x1A)
            {
                _state = State.Ground;
                _dispatch.ExecuteC0(value);
            }
            else if (value == 0x1B)
            {
                _state = State.StringEscape;
            }
            else if (_stringIgnoreAllowsBel && value == 0x07)
            {
                _state = State.Ground;
            }

            return;
        }

        if (_state == State.StringEscape)
        {
            if (value is 0x18 or 0x1A)
            {
                _state = State.Ground;
                _dispatch.ExecuteC0(value);
            }
            else if (value == (byte)'\\')
            {
                _state = State.Ground;
            }
            else
            {
                _state = State.Escape;
                ClearSequence();
                ProcessByte(value);
            }

            return;
        }

        if (value is 0x18 or 0x1A)
        {
            _state = State.Ground;
            ClearSequence();
            ResetUtf8();
            return;
        }

        if (value == 0x1B)
        {
            EmitIncompleteUtf8();
            _state = State.Escape;
            ClearSequence();
            return;
        }

        if (value < 0x20)
        {
            EmitIncompleteUtf8();
            _dispatch.ExecuteC0(value);
            return;
        }

        if (value == 0x7F)
        {
            EmitIncompleteUtf8();
            return;
        }

        switch (_state)
        {
            case State.Ground:
                ProcessGround(value);
                break;
            case State.Escape:
                ProcessEscape(value);
                break;
            case State.EscapeIntermediate:
                ProcessEscapeIntermediate(value);
                break;
            case State.CsiEntry:
                ProcessCsiEntry(value);
                break;
            case State.CsiParam:
                ProcessCsiParam(value);
                break;
            case State.CsiIntermediate:
                ProcessCsiIntermediate(value);
                break;
            case State.CsiIgnore:
                if (IsFinal(value))
                {
                    _state = State.Ground;
                }

                break;
            case State.Vt52CursorRow:
                _vt52Row = value;
                _state = State.Vt52CursorColumn;
                break;
            case State.Vt52CursorColumn:
                _state = State.Ground;
                _dispatch.Vt52Dispatch('Y', _vt52Row, value);
                break;
        }
    }

    private void ProcessGround(byte value)
    {
        if (_utf8Needed > 0)
        {
            if ((value & 0xC0) != 0x80)
            {
                EmitReplacement();
                ResetUtf8();
                ProcessGround(value);
                return;
            }

            _utf8Accumulator = (_utf8Accumulator << 6) | (value & 0x3F);
            _utf8Needed--;
            if (_utf8Needed == 0)
            {
                var scalar = _utf8Accumulator;
                if (scalar >= _utf8Minimum && Rune.IsValid(scalar))
                {
                    _dispatch.Print(new Rune(scalar));
                }
                else
                {
                    EmitReplacement();
                }

                ResetUtf8();
            }

            return;
        }

        if (value < 0x80)
        {
            _dispatch.Print(new Rune(value));
            return;
        }

        if (!_ansiMode && value is >= 0x80 and <= 0x9F)
        {
            return;
        }

        if (value is 0x9B)
        {
            EnterCsi();
            return;
        }

        if (value is 0x9D)
        {
            EnterOsc(1);
            return;
        }

        if (value == 0x90)
        {
            EnterDcs();
            return;
        }

        if (value is 0x9F)
        {
            EnterApc();
            return;
        }

        if (value is 0x98 or 0x9E)
        {
            _stringIgnoreAllowsBel = false;
            _state = State.StringIgnore;
            return;
        }

        if (value is 0x8E or 0x8F)
        {
            _dispatch.ExecuteC0(value);
            return;
        }

        if (value is >= 0xC2 and <= 0xDF)
        {
            StartUtf8(value & 0x1F, 1, 0x80);
        }
        else if (value is >= 0xE0 and <= 0xEF)
        {
            StartUtf8(value & 0x0F, 2, 0x800);
        }
        else if (value is >= 0xF0 and <= 0xF4)
        {
            StartUtf8(value & 0x07, 3, 0x10000);
        }
        else
        {
            EmitReplacement();
        }
    }

    private void ProcessEscape(byte value)
    {
        if (!_ansiMode)
        {
            if (value == (byte)'Y')
            {
                _state = State.Vt52CursorRow;
            }
            else
            {
                _state = State.Ground;
                if (value == (byte)'<')
                {
                    _ansiMode = true;
                }

                if (value is >= 0x30 and <= 0x7E)
                {
                    _dispatch.Vt52Dispatch((char)value);
                }
            }

            return;
        }

        switch (value)
        {
            case (byte)'[':
                EnterCsi();
                break;
            case (byte)']':
                EnterOsc(2);
                break;
            case (byte)'P':
                EnterDcs();
                break;
            case (byte)'X':
            case (byte)'^':
                _stringIgnoreAllowsBel = false;
                _state = State.StringIgnore;
                break;
            case (byte)'_':
                EnterApc();
                break;
            case >= 0x20 and <= 0x2F:
                AppendEscIntermediate(value);
                _state = State.EscapeIntermediate;
                break;
            case >= 0x30 and <= 0x7E:
                _state = State.Ground;
                _dispatch.EscDispatch((char)value, 0);
                break;
            default:
                _state = State.Ground;
                break;
        }
    }

    private void ProcessEscapeIntermediate(byte value)
    {
        if (value is >= 0x20 and <= 0x2F)
        {
            AppendEscIntermediate(value);
        }
        else if (value is >= 0x30 and <= 0x7E)
        {
            _state = State.Ground;
            _dispatch.EscDispatch((char)value, _escIntermediates.AsSpan(0, _escIntermediateCount));
        }
        else
        {
            _state = State.Ground;
        }
    }

    private void ProcessCsiEntry(byte value)
    {
        if (value is >= 0x3C and <= 0x3F)
        {
            _privateMarker = value;
            _state = State.CsiParam;
        }
        else
        {
            ProcessCsiParam(value);
        }
    }

    private void ProcessCsiParam(byte value)
    {
        if (value is >= (byte)'0' and <= (byte)'9')
        {
            _currentParameter = _currentParameter < 0 ? 0 : _currentParameter;
            _currentParameter = Math.Min((_currentParameter * 10) + (value - '0'), 65535);
            _state = State.CsiParam;
        }
        else if (value == (byte)';')
        {
            PushParameter();
            _nextIsSubparameter = false;
        }
        else if (value == (byte)':')
        {
            PushParameter();
            _nextIsSubparameter = true;
        }
        else if (value is >= 0x20 and <= 0x2F)
        {
            PushParameterIfNeeded();
            _intermediate = value;
            _state = State.CsiIntermediate;
        }
        else if (IsFinal(value))
        {
            DispatchCsi(value);
        }
        else if (value is >= 0x3C and <= 0x3F)
        {
            _state = State.CsiIgnore;
        }
    }

    private void ProcessCsiIntermediate(byte value)
    {
        if (value is >= 0x20 and <= 0x2F)
        {
            _intermediate = value;
        }
        else if (IsFinal(value))
        {
            DispatchCsi(value);
        }
        else
        {
            _state = State.CsiIgnore;
        }
    }

    private void DispatchCsi(byte final)
    {
        if (_state != State.CsiIntermediate)
        {
            PushParameterIfNeeded();
        }

        _state = State.Ground;
        var parameterCount = _parameterCount;
        var intermediate = _intermediate;
        var privateMarker = _privateMarker;
        // Copies keep the dispatched values stable if the handler resets the
        // parser. Reused scratch arrays avoid per-sequence heap arrays and the
        // zeroing a stackalloc pays; a handler that feeds this parser again
        // gets fresh copies so it cannot overwrite the outer sequence.
        var nested = _csiDispatchDepth > 0;
        var parameters = nested ? new int[parameterCount] : _csiParameters;
        var subparameters = nested ? new bool[parameterCount] : _csiSubparameters;
        // Usually a handful of values: a loop beats a Memmove call.
        for (var index = 0; index < parameterCount; index++)
        {
            parameters[index] = _parameters[index];
            subparameters[index] = _subparameters[index];
        }
        ClearSequence();
        InvokeCsi(final, parameters, subparameters, parameterCount, intermediate, privateMarker);
    }

    private void InvokeCsi(
        byte final,
        int[] parameters,
        bool[] subparameters,
        int count,
        byte intermediate,
        byte privateMarker)
    {
        var enterVt52 = final == (byte)'l' &&
                        privateMarker == (byte)'?' &&
                        count == 1 &&
                        parameters[0] == 2;
        _csiDispatchDepth++;
        try
        {
            // The engine is sealed: call it directly rather than through the
            // interface and its explicit implementation.
            if (_engine is not null)
            {
                _engine.DispatchCsi(
                    (char)final,
                    parameters.AsSpan(0, count),
                    subparameters.AsSpan(0, count),
                    intermediate,
                    privateMarker);
            }
            else
            {
                _dispatch.CsiDispatch(
                    (char)final,
                    parameters.AsSpan(0, count),
                    subparameters.AsSpan(0, count),
                    intermediate,
                    privateMarker);
            }
        }
        finally
        {
            _csiDispatchDepth--;
        }

        if (enterVt52)
        {
            _ansiMode = false;
        }
    }

    private void ProcessOsc(byte value)
    {
        if (_oscSequenceLength < int.MaxValue)
        {
            _oscSequenceLength++;
        }

        if (value is 0x18 or 0x1A)
        {
            _osc.Clear();
            _state = State.Ground;
            _dispatch.ExecuteC0(value);
        }
        else if (value == 0x07)
        {
            FinishOsc();
        }
        else if (value == 0x1B)
        {
            _state = State.OscEscape;
        }
        else if (_oscRawLimit > 0 && _oscSequenceLength >= _oscRawLimit)
        {
            _osc.Clear();
            _stringIgnoreAllowsBel = true;
            _state = State.StringIgnore;
        }
        else if (value >= 0x20 || value == 0x09)
        {
            AppendOsc(value);
        }
    }

    private void AppendOsc(byte value)
    {
        if (_osc.Count < MaxOscStringBytes)
        {
            if (value == ';' && !_oscHasSeparator)
            {
                _oscHasSeparator = true;
                _oscRawLimit = int.TryParse(
                    Encoding.UTF8.GetString(CollectionsMarshal.AsSpan(_osc)),
                    out var command)
                    ? command switch
                    {
                        7501 => 4096,
                        TerminalProgramResumeStore.Command => TerminalProgramResumeStore.MaximumSequenceLength,
                        _ => 0,
                    }
                    : 0;
            }
            _osc.Add(value);
            if (_oscRawLimit > 0 && _oscSequenceLength >= _oscRawLimit)
            {
                _osc.Clear();
                _stringIgnoreAllowsBel = true;
                _state = State.StringIgnore;
            }
        }
        else
        {
            _osc.Clear();
            _stringIgnoreAllowsBel = true;
            _state = State.StringIgnore;
        }
    }

    private void FinishOsc()
    {
        var osc = CollectionsMarshal.AsSpan(_osc);
        var separator = osc.IndexOf((byte)';');
        if (separator > 0 &&
            (osc[..separator].SequenceEqual("7501"u8) || osc[..separator].SequenceEqual("7577"u8)))
        {
            // Dispatched as the exact bytes received: OSC 7577 verifies a mac over them.
            _dispatch.OscDispatch(
                osc[..separator].SequenceEqual("7501"u8) ? 7501 : TerminalProgramResumeStore.Command,
                osc[(separator + 1)..],
                _oscSequenceLength);
            _osc.Clear();
            _state = State.Ground;
            return;
        }

        var text = Encoding.UTF8.GetString(_osc.ToArray());
        var textSeparator = text.IndexOf(';');
        var command = -1;
        ReadOnlySpan<char> data = [];
        if (textSeparator >= 0)
        {
            if (int.TryParse(text.AsSpan(0, textSeparator), out var parsed))
            {
                command = parsed;
            }

            data = text.AsSpan(textSeparator + 1);
        }
        else if (int.TryParse(text, out var bare))
        {
            command = bare;
        }

        if (command >= 0)
        {
            _dispatch.OscDispatch(command, data, _oscSequenceLength);
        }

        _osc.Clear();
        _state = State.Ground;
    }

    private void EnterCsi()
    {
        ClearSequence();
        _state = State.CsiEntry;
    }

    private void EnterOsc(int introducerLength)
    {
        _osc.Clear();
        _oscSequenceLength = introducerLength;
        _oscHasSeparator = false;
        _oscRawLimit = 0;
        _state = State.OscString;
    }

    private void EnterApc()
    {
        _apc.Clear();
        _state = State.ApcString;
    }

    private void ProcessApc(byte value)
    {
        // ECMA-48: APC is terminated by ST only — BEL does not end it.
        if (value is 0x18 or 0x1A)
        {
            _apc.Clear();
            _state = State.Ground;
            _dispatch.ExecuteC0(value);
        }
        else if (value == 0x1B)
        {
            _state = State.ApcEscape;
        }
        else if (value is >= 0x20 and not 0x7F || value == 0x09)
        {
            AppendApc(value);
        }
    }

    private void AppendApc(byte value)
    {
        if (_apc.Count < MaxStringBytes)
        {
            _apc.Add(value);
        }
        else
        {
            _apc.Clear();
            _stringIgnoreAllowsBel = false;
            _state = State.StringIgnore;
        }
    }

    private void FinishApc()
    {
        var apcSpan = CollectionsMarshal.AsSpan(_apc);
        if (apcSpan.IsEmpty)
        {
            _state = State.Ground;
            _dispatch.ApcDispatch(ReadOnlySpan<char>.Empty);
            return;
        }

        var rented = ArrayPool<char>.Shared.Rent(apcSpan.Length);
        var charCount = Encoding.UTF8.GetChars(apcSpan, rented);
        _apc.Clear();
        _state = State.Ground;
        try
        {
            _dispatch.ApcDispatch(rented.AsSpan(0, charCount));
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    private void EnterDcs()
    {
        ClearSequence();
        ClearDcs();
        _state = State.DcsEntry;
    }

    private void ProcessDcs(byte value)
    {
        if (value is 0x18 or 0x1A)
        {
            CancelDcs();
            _dispatch.ExecuteC0(value);
            return;
        }

        if (_state == State.DcsEscape)
        {
            if (value == (byte)'\\')
            {
                TerminateDcs(_dcsEscapeCanDispatch);
            }
            else
            {
                CancelDcs();
                _state = State.Escape;
                ProcessByte(value);
            }

            return;
        }

        if (value == 0x1B)
        {
            _dcsEscapeCanDispatch = _state == State.DcsPassthrough;
            _state = State.DcsEscape;
            return;
        }

        if (value < 0x20)
        {
            _dispatch.ExecuteC0(value);
            return;
        }

        if (value == 0x7F)
        {
            return;
        }

        switch (_state)
        {
            case State.DcsEntry:
                ProcessDcsEntry(value);
                break;
            case State.DcsParam:
                ProcessDcsParam(value);
                break;
            case State.DcsIntermediate:
                ProcessDcsIntermediate(value);
                break;
            case State.DcsPassthrough:
                AppendDcs(value);
                break;
            case State.DcsIgnore:
                break;
        }
    }

    private void ProcessDcsEntry(byte value)
    {
        if (value is >= 0x3C and <= 0x3F)
        {
            _privateMarker = value;
            _state = State.DcsParam;
        }
        else if (value is >= (byte)'0' and <= (byte)'9' or (byte)';')
        {
            _state = State.DcsParam;
            ProcessDcsParam(value);
        }
        else if (value == (byte)':')
        {
            _state = State.DcsIgnore;
        }
        else if (value is >= 0x20 and <= 0x2F)
        {
            AppendDcsIntermediate(value);
        }
        else if (IsFinal(value))
        {
            StartDcsPassthrough(value);
        }
        else
        {
            _state = State.DcsIgnore;
        }
    }

    private void ProcessDcsParam(byte value)
    {
        if (value is >= (byte)'0' and <= (byte)'9')
        {
            _currentParameter = _currentParameter < 0 ? 0 : _currentParameter;
            _currentParameter = Math.Min((_currentParameter * 10) + (value - '0'), 65535);
        }
        else if (value == (byte)';')
        {
            PushDcsParameter();
        }
        else if (value == (byte)':' || value is >= 0x3C and <= 0x3F)
        {
            _state = State.DcsIgnore;
        }
        else if (value is >= 0x20 and <= 0x2F)
        {
            PushDcsParameterIfNeeded();
            if (_state != State.DcsIgnore)
            {
                AppendDcsIntermediate(value);
            }
        }
        else if (IsFinal(value))
        {
            PushDcsParameterIfNeeded();
            if (_state != State.DcsIgnore)
            {
                StartDcsPassthrough(value);
            }
        }
        else
        {
            _state = State.DcsIgnore;
        }
    }

    private void ProcessDcsIntermediate(byte value)
    {
        if (value is >= 0x20 and <= 0x2F)
        {
            AppendDcsIntermediate(value);
        }
        else if (IsFinal(value))
        {
            StartDcsPassthrough(value);
        }
        else
        {
            _state = State.DcsIgnore;
        }
    }

    private void AppendDcsIntermediate(byte value)
    {
        if (_dcsIntermediateCount == _dcsIntermediates.Length)
        {
            _state = State.DcsIgnore;
            return;
        }

        _dcsIntermediates[_dcsIntermediateCount++] = value;
        _state = State.DcsIntermediate;
    }

    private void StartDcsPassthrough(byte final)
    {
        _dcsFinal = final;
        _state = State.DcsPassthrough;
    }

    private void AppendDcs(byte value)
    {
        if (_dcs.Count == MaxDcsPayloadBytes)
        {
            _dcs.Clear();
            _state = State.DcsIgnore;
            return;
        }

        _dcs.Add(value);
    }

    private void TerminateDcs(bool dispatch)
    {
        if (!dispatch)
        {
            CancelDcs();
            return;
        }

        var final = (char)_dcsFinal;
        var parameterCount = _parameterCount;
        Span<int> parameters = stackalloc int[MaxParameters];
        _parameters.AsSpan(0, parameterCount).CopyTo(parameters);

        var intermediateCount = _dcsIntermediateCount;
        Span<byte> intermediates = stackalloc byte[MaxDcsIntermediates];
        _dcsIntermediates.AsSpan(0, intermediateCount).CopyTo(intermediates);

        var privateMarker = _privateMarker;
        if (_dcsDispatchDepth == 0)
        {
            var payloadList = _dcs;
            _dcs = _dcsDispatchScratch;
            _dcsDispatchScratch = payloadList;
            CancelDcs();
            _dcsDispatchDepth++;
            try
            {
                _dispatch.DcsDispatch(
                    final,
                    parameters[..parameterCount],
                    intermediates[..intermediateCount],
                    privateMarker,
                    CollectionsMarshal.AsSpan(payloadList));
            }
            finally
            {
                _dcsDispatchDepth--;
                payloadList.Clear();
                if (payloadList.Capacity > 256 * 1024)
                {
                    payloadList.TrimExcess();
                }
            }
        }
        else
        {
            var dcsSpan = CollectionsMarshal.AsSpan(_dcs);
            var dataLength = dcsSpan.Length;
            var rented = ArrayPool<byte>.Shared.Rent(dataLength);
            dcsSpan.CopyTo(rented);
            CancelDcs();
            _dcsDispatchDepth++;
            try
            {
                _dispatch.DcsDispatch(
                    final,
                    parameters[..parameterCount],
                    intermediates[..intermediateCount],
                    privateMarker,
                    rented.AsSpan(0, dataLength));
            }
            finally
            {
                _dcsDispatchDepth--;
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private void CancelDcs()
    {
        ClearDcs();
        ClearSequence();
        _state = State.Ground;
    }

    private void ClearDcs()
    {
        _dcs.Clear();
        _dcsFinal = 0;
        _dcsIntermediateCount = 0;
        _dcsEscapeCanDispatch = false;
    }

    private void PushDcsParameter()
    {
        if (_parameterCount >= _parameters.Length)
        {
            _state = State.DcsIgnore;
            return;
        }

        _parameters[_parameterCount++] = _currentParameter;
        _currentParameter = -1;
    }

    private void PushDcsParameterIfNeeded()
    {
        if (_currentParameter >= 0 || _parameterCount > 0)
        {
            PushDcsParameter();
        }
    }

    private void PushParameter()
    {
        if (_parameterCount >= _parameters.Length)
        {
            _state = State.CsiIgnore;
            return;
        }

        // Every push writes its flag, so the flags below the count always belong
        // to the current sequence and nothing needs to clear them.
        _subparameters[_parameterCount] = _nextIsSubparameter;
        _parameters[_parameterCount++] = _currentParameter;
        _currentParameter = -1;
    }

    private void PushParameterIfNeeded()
    {
        if (_currentParameter >= 0 || _parameterCount > 0)
        {
            PushParameter();
        }
    }

    private void ClearSequence()
    {
        _parameterCount = 0;
        _currentParameter = -1;
        _intermediate = 0;
        _privateMarker = 0;
        _escIntermediateCount = 0;
        _nextIsSubparameter = false;
    }

    private void AppendEscIntermediate(byte value)
    {
        if (_escIntermediateCount < _escIntermediates.Length)
        {
            _escIntermediates[_escIntermediateCount++] = value;
        }
    }

    private void StartUtf8(int accumulator, int needed, int minimum)
    {
        _utf8Accumulator = accumulator;
        _utf8Needed = needed;
        _utf8Minimum = minimum;
    }

    private void EmitIncompleteUtf8()
    {
        if (_utf8Needed > 0)
        {
            EmitReplacement();
            ResetUtf8();
        }
    }

    private void EmitReplacement() => _dispatch.Print(Rune.ReplacementChar);

    private void ResetUtf8()
    {
        _utf8Needed = 0;
        _utf8Accumulator = 0;
        _utf8Minimum = 0;
    }

    private static bool IsFinal(byte value) => value is >= 0x40 and <= 0x7E;

    private static bool IsPrintableAscii(byte value) => value is >= 0x20 and <= 0x7E;
}
