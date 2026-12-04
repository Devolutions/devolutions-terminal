using System.Text;
using System.Text.Unicode;
using System.Globalization;
using System.Collections.ObjectModel;

namespace Devolutions.Terminal.Core;

public sealed record TerminalSnapshot(
    TextBufferSnapshot Buffer,
    string Title,
    string? WorkingDirectory,
    bool AlternateBufferActive,
    bool CursorVisible,
    bool ApplicationCursorKeys,
    bool BracketedPaste,
    bool MouseTracking,
    bool SgrMouse,
    bool AutoWrap,
    bool InsertMode,
    bool ReverseVideo)
{
    public IReadOnlyList<TerminalImageOverlay> Images { get; init; } = [];
    public IReadOnlyDictionary<int, DrcsGlyph> DrcsGlyphs { get; init; } =
        ReadOnlyDictionary<int, DrcsGlyph>.Empty;
}

public sealed record TerminalNotification(string? Title, string Body);

public enum TerminalMouseTrackingMode
{
    None,
    Button,
    ButtonEvent,
    AllMotion,
}

public sealed class TerminalEngine : ITerminalEngine, IVtDispatch
{
    private readonly VtParser _parser;
    private readonly SixelDecoder _sixelDecoder = new();
    private readonly TextBuffer _primary;
    private readonly TextBuffer _alternate;
    private readonly List<TerminalImageOverlay> _images = [];
    private readonly Dictionary<uint, KittyImageData> _kittyImages = [];
    private readonly LinkedList<uint> _kittyImageOrder = new();
    private readonly List<byte> _kittyChunkPayload = [];
    private readonly char[] _kittyChunkCarry = new char[3];
    private int _kittyChunkCarryLength;
    private KittyGraphicsCommand? _kittyChunkControl;
    private long _kittyImageStoreBytes;
    private readonly Dictionary<int, DrcsGlyph> _drcsGlyphs = [];
    private readonly ReadOnlyDictionary<int, DrcsGlyph> _readOnlyDrcsGlyphs;
    private readonly byte[]?[] _macros = new byte[VtResourceLimits.MaximumMacros][];
    private readonly string?[] _gsets = ["B", "B", "B", "B"];
    private TextBuffer _active;
    private CellAttributes _sgr = CellAttributes.Default;
    private ColorScheme _scheme;
    private ColorScheme _defaultScheme;
    private Rune _lastPrintedRune;
    private bool _hasLastPrintedRune;
    private long _nextImageId;
    private long _retainedImageBytes;
    private long _lastPrunedPrimaryLayoutVersion = -1;
    private long _lastPrunedAlternateLayoutVersion = -1;
    private bool _vt52Graphics;
    private bool _rectangularAttributeExtent;
    private string? _drcsDesignator;
    private bool _drcsIs96Character;
    private int _gl;
    private int _gr = 2;
    private int _singleShift = -1;
    private int _macroBytes;
    private int _macroDepth;
    private int _macroExpandedBytes;
    private static readonly byte[][] KittyKeyboardQueryResponses = CreateKittyKeyboardQueryResponses();

    private static byte[][] CreateKittyKeyboardQueryResponses()
    {
        var table = new byte[32][];
        for (var i = 0; i < table.Length; i++)
        {
            table[i] = Encoding.ASCII.GetBytes($"\u001b[?{i}u");
        }

        return table;
    }

    private readonly List<KittyKeyboardFlags> _primaryKittyKeyboardStack = new(16);
    private readonly List<KittyKeyboardFlags> _alternateKittyKeyboardStack = new(16);
    private KittyKeyboardFlags _primaryKittyKeyboardFlags;
    private KittyKeyboardFlags _alternateKittyKeyboardFlags;
    private int _modifyOtherKeys;
    private bool _win32InputMode;
    private bool _allowKittyKeyboard = true;
    private bool _sixelDisplayMode;
    private bool _sixelPrivateColorRegisters;
    private bool _sixelScrollingLeavesCursorRight;
    private double _cellWidth = 10;
    private double _cellHeight = 20;
    private int _cursorStyle;
    private int _synchronizedOutputDepth;
    private bool _alternateScroll;
    private bool _inBandResize;
    private readonly Stack<string> _titleStack = new(16);
    private readonly TerminalProgramStatusStore _programStatus = new();
    private readonly TerminalProgramResumeStore _programResume = new();

    public TerminalEngine(int columns = 120, int rows = 30, int historySize = 9001)
    {
        _primary = new TextBuffer(columns, rows, historySize, hasHistory: true);
        _alternate = new TextBuffer(columns, rows, 0, hasHistory: false);
        _active = _primary;
        _parser = new VtParser(this);
        _readOnlyDrcsGlyphs = new ReadOnlyDictionary<int, DrcsGlyph>(_drcsGlyphs);
        _scheme = ColorScheme.Campbell;
        _defaultScheme = _scheme;
        CursorVisible = true;
        CursorBlinking = true;
        AutoWrap = true;
    }

    public TextBuffer Buffer => _active;
    public TerminalEngineCapabilities Capabilities =>
        TerminalEngineCapabilities.UnicodeGraphemeClusters |
        TerminalEngineCapabilities.RowRendition |
        TerminalEngineCapabilities.Vt52Keyboard |
        TerminalEngineCapabilities.DrcsGlyphs |
        TerminalEngineCapabilities.KittyKeyboard |
        TerminalEngineCapabilities.ModifyOtherKeys |
        TerminalEngineCapabilities.Win32Input |
        TerminalEngineCapabilities.SixelImages |
        TerminalEngineCapabilities.Iterm2Images |
        TerminalEngineCapabilities.ConEmuImages |
        TerminalEngineCapabilities.KittyImages;
    public ColorScheme Scheme
    {
        get => _scheme;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            _scheme = value;
            _defaultScheme = value;
        }
    }

    public string Title { get; private set; } = "Devolutions Terminal";
    public string? WorkingDirectory { get; private set; }
    public TerminalProgramStatusSnapshot ProgramStatus => _programStatus.Snapshot;

    // Records of OSC 7577 reports. RIS, DECSTR, screen switches, erases and
    // OSC 133 marks leave them alone: only token-protected reports change them.
    public TerminalProgramResumeStore ProgramResume => _programResume;
    public bool AlternateBufferActive => ReferenceEquals(_active, _alternate);
    public bool CursorVisible { get; private set; }
    public bool CursorBlinking { get; private set; }
    public int CursorStyle => _cursorStyle;
    public bool ApplicationCursorKeys { get; private set; }
    public bool BracketedPaste { get; private set; }
    public bool MouseTracking { get; private set; }
    public TerminalMouseTrackingMode MouseTrackingMode { get; private set; }
    public bool SgrMouse { get; private set; }
    public bool FocusTracking { get; private set; }
    public bool AutoWrap { get; private set; }
    public bool InsertMode { get; private set; }
    public bool NewLineMode { get; private set; }
    public bool ReverseVideo { get; private set; }
    public bool AnsiMode { get; private set; } = true;
    public bool ApplicationKeypad { get; private set; }
    public TerminalInputMode InputMode => new(
        AnsiMode,
        ApplicationCursorKeys,
        ApplicationKeypad,
        ActiveKittyKeyboardFlags,
        _modifyOtherKeys,
        _win32InputMode);

    private KittyKeyboardFlags ActiveKittyKeyboardFlags
    {
        get => AlternateBufferActive ? _alternateKittyKeyboardFlags : _primaryKittyKeyboardFlags;
        set
        {
            if (AlternateBufferActive)
            {
                _alternateKittyKeyboardFlags = value;
            }
            else
            {
                _primaryKittyKeyboardFlags = value;
            }
        }
    }

    private List<KittyKeyboardFlags> ActiveKittyKeyboardStack =>
        AlternateBufferActive ? _alternateKittyKeyboardStack : _primaryKittyKeyboardStack;

    private void ResetAllKittyKeyboardState()
    {
        _primaryKittyKeyboardFlags = KittyKeyboardFlags.None;
        _alternateKittyKeyboardFlags = KittyKeyboardFlags.None;
        _primaryKittyKeyboardStack.Clear();
        _alternateKittyKeyboardStack.Clear();
    }
    public bool AllowClipboardWrite { get; private set; }
    public bool AllowNotifications { get; private set; }
    public int Columns => Buffer.Columns;
    public int Rows => Buffer.Rows;
    public int CursorX => Buffer.CursorX;
    public int CursorY => Buffer.CursorY;
    public int HistoryCount => Buffer.HistoryCount;
    public int ScrollOffset => Buffer.ScrollOffset;
    public IReadOnlyList<TerminalImageOverlay> Images
    {
        get
        {
            PruneEvictedImages();
            return _images;
        }
    }
    public IReadOnlyDictionary<int, DrcsGlyph> DrcsGlyphs => _readOnlyDrcsGlyphs;
    public int MacroCount => _macros.Count(static macro => macro is not null);

    public event EventHandler? Invalidated;
    public event EventHandler<string>? TitleChanged;
    public event EventHandler<string?>? WorkingDirectoryChanged;
    public event EventHandler? ShellIntegrationChanged;
    public event EventHandler<TerminalProgramStatusSnapshot>? ProgramStatusChanged;
    public event EventHandler<string>? ClipboardWriteRequested;
    public event EventHandler<TerminalNotification>? NotificationRequested;
    public event EventHandler<TerminalEngineDiagnostic>? Diagnostic;
    public event EventHandler<TerminalImageOverlay>? ImageAdded;
    public event EventHandler? Bell;
    public event EventHandler<byte[]>? ResponseReady;

    public void Dispose()
    {
        GC.SuppressFinalize(this);
    }

    public void Feed(ReadOnlySpan<byte> data)
    {
        _parser.Process(data);
        PruneEvictedImages();
        if (_synchronizedOutputDepth == 0)
        {
            Invalidated?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Feed(string text) => Feed(Encoding.UTF8.GetBytes(text));

    public void Resize(int columns, int rows, double cellWidth = 1, double cellHeight = 1)
    {
        _cellWidth = Math.Max(0.1, cellWidth);
        _cellHeight = Math.Max(0.1, cellHeight);
        _primary.Resize(
            columns,
            rows,
            ExtractBufferAnchors(alternateBuffer: false));
        _alternate.Resize(
            columns,
            rows,
            ExtractBufferAnchors(alternateBuffer: true),
            reflow: false);
        PruneEvictedImages();
        if (_inBandResize)
        {
            var pixelWidth = Math.Max(1, (int)Math.Round(_cellWidth * columns));
            var pixelHeight = Math.Max(1, (int)Math.Round(_cellHeight * rows));
            Respond($"\u001b[48;{rows};{columns};{pixelHeight};{pixelWidth}t");
        }

        Invalidated?.Invoke(this, EventArgs.Empty);
    }

    public void SetScrollOffset(int offset) =>
        Buffer.ScrollOffset = Math.Clamp(offset, 0, Buffer.HistoryCount);

    public void Reset()
    {
        _parser.Reset();
        if (_programStatus.Clear())
        {
            ProgramStatusChanged?.Invoke(this, ProgramStatus);
        }
        _sgr = CellAttributes.Default;
        _active = _primary;
        CursorVisible = true;
        CursorBlinking = true;
        ApplicationCursorKeys = false;
        BracketedPaste = false;
        MouseTracking = false;
        MouseTrackingMode = TerminalMouseTrackingMode.None;
        SgrMouse = false;
        FocusTracking = false;
        AutoWrap = true;
        InsertMode = false;
        NewLineMode = false;
        ReverseVideo = false;
        AnsiMode = true;
        ApplicationKeypad = false;
        ResetAllKittyKeyboardState();
        _modifyOtherKeys = 0;
        _win32InputMode = false;
        _cursorStyle = 0;
        _synchronizedOutputDepth = 0;
        _alternateScroll = false;
        _inBandResize = false;
        _titleStack.Clear();
        _sixelDisplayMode = false;
        _sixelPrivateColorRegisters = false;
        _sixelScrollingLeavesCursorRight = false;
        _vt52Graphics = false;
        _rectangularAttributeExtent = false;
        _drcsDesignator = null;
        _drcsIs96Character = false;
        _drcsGlyphs.Clear();
        Array.Fill(_gsets, "B");
        _gl = 0;
        _gr = 2;
        _singleShift = -1;
        Array.Clear(_macros);
        _macroBytes = 0;
        _macroDepth = 0;
        _macroExpandedBytes = 0;
        _scheme = _defaultScheme;
        _hasLastPrintedRune = false;
        _sixelDecoder.Reset();
        foreach (var existingOverlay in _images)
        {
            if (existingOverlay.Kitty is { Data: var kittyData })
            {
                kittyData.OverlayReferenceCount = 0;
            }
        }

        _images.Clear();
        _retainedImageBytes = 0;
        _lastPrunedPrimaryLayoutVersion = -1;
        _lastPrunedAlternateLayoutVersion = -1;
        _kittyImages.Clear();
        _kittyImageOrder.Clear();
        _kittyImageStoreBytes = 0;
        _kittyChunkControl = null;
        _kittyChunkCarryLength = 0;
        _kittyChunkPayload.Clear();
        _primary.Reset(keepHistory: false);
        _alternate.Reset(keepHistory: false);
        Invalidated?.Invoke(this, EventArgs.Empty);
    }

    public void ProgramStatusProcessExited() => ClearTransientProgramStatus();

    private void ClearTransientProgramStatus()
    {
        if (_programStatus.ProcessExited())
        {
            ProgramStatusChanged?.Invoke(this, ProgramStatus);
        }
    }

    public void ConfigureOptionalFeatures(
        bool allowClipboardWrite,
        bool allowNotifications,
        bool allowKittyKeyboard = true)
    {
        AllowClipboardWrite = allowClipboardWrite;
        AllowNotifications = allowNotifications;
        _allowKittyKeyboard = allowKittyKeyboard;
        if (!allowKittyKeyboard)
        {
            ResetAllKittyKeyboardState();
        }
    }

    public TerminalSnapshot CreateSnapshot(bool includeHistory = false)
    {
        PruneEvictedImages();
        return new TerminalSnapshot(
            Buffer.CreateSnapshot(includeHistory),
            Title,
            WorkingDirectory,
            AlternateBufferActive,
            CursorVisible,
            ApplicationCursorKeys,
            BracketedPaste,
            MouseTracking,
            SgrMouse,
            AutoWrap,
            InsertMode,
            ReverseVideo)
        {
            Images = CreateSnapshotImages(includeHistory),
            DrcsGlyphs = _drcsGlyphs.Count == 0
                ? ReadOnlyDictionary<int, DrcsGlyph>.Empty
                : new ReadOnlyDictionary<int, DrcsGlyph>(
                    _drcsGlyphs.ToDictionary(
                        static item => item.Key,
                        static item => item.Value with
                        {
                            AlphaMask = item.Value.AlphaMask.ToArray(),
                        })),
        };
    }

    public string CopySelection(int x1, int y1, int x2, int y2) => Buffer.GetText(x1, y1, x2, y2);

    public string WrapPaste(string text)
    {
        if (!BracketedPaste)
        {
            return text;
        }

        return "\u001b[200~" + text.Replace("\u001b", string.Empty, StringComparison.Ordinal) + "\u001b[201~";
    }

    void IVtDispatch.Print(Rune rune)
    {
        var isGlCharacter = rune.Value is >= 0x20 and <= 0x7F;
        var isGrCharacter = rune.Value is >= 0xA0 and <= 0xFF;
        var activeGset = _singleShift >= 0
            ? _singleShift
            : isGrCharacter
                ? _gr
                : _gl;
        _singleShift = -1;
        if (!AnsiMode && _vt52Graphics && TryMapVt52Graphics(rune, out var mapped))
        {
            rune = mapped;
        }
        else if (AnsiMode &&
                 (isGlCharacter || isGrCharacter) &&
                 _drcsDesignator is not null &&
                 string.Equals(_gsets[activeGset], _drcsDesignator, StringComparison.Ordinal))
        {
            var character = isGrCharacter ? rune.Value - 0xA0 : rune.Value - 0x20;
            if ((_drcsIs96Character || character is >= 1 and <= 94) &&
                _drcsGlyphs.TryGetValue(character, out var glyph))
            {
                rune = glyph.PrivateUseRune;
            }
        }
        else if (AnsiMode &&
                 isGlCharacter &&
                 IsDecSpecialGraphics(_gsets[activeGset]) &&
                 TryMapVt52Graphics(rune, out var lineDrawing))
        {
            // DEC Special Graphics shares its glyph table with VT52 graphics mode.
            rune = lineDrawing;
        }

        if (!AutoWrap && Buffer.WrapPending)
        {
            Buffer.WrapPending = false;
        }

        int advance;
        if (InsertMode)
        {
            // IRM shifts the line by the advance before the glyph is stored.
            advance = Buffer.GetPrintAdvance(rune);
            if (advance > 0)
            {
                Buffer.InsertCharacters(advance);
            }

            Buffer.Print(rune, AutoWrap);
        }
        else
        {
            advance = Buffer.PrintAndGetAdvance(rune, AutoWrap);
        }

        if (advance > 0)
        {
            _lastPrintedRune = rune;
            _hasLastPrintedRune = true;
        }
    }

    // Differential tests turn this off to get the per-character reference path.
    internal bool BulkPrintEnabled { get; set; } = true;

    // The designator of DEC Special Graphics. Checked before every print, so it
    // compares inline rather than calling string equality.
    private static bool IsDecSpecialGraphics(string? designator) =>
        designator is { Length: 1 } && designator[0] == '0';

    void IVtDispatch.PrintAscii(ReadOnlySpan<byte> text)
    {
        // Bulk storage applies only when Print would store each byte unchanged: no
        // VT52 or DEC Special Graphics/DRCS remapping, single shift, insert mode or
        // DECAWM-off overwrite. A lone byte may still join a Prepend; the buffer
        // reports that so REP repeats the same rune as the per-byte path.
        var gset = _gsets[_gl];
        if (!BulkPrintEnabled ||
            !AnsiMode ||
            !AutoWrap ||
            InsertMode ||
            _singleShift >= 0 ||
            IsDecSpecialGraphics(gset) ||
            (_drcsDesignator is not null && string.Equals(gset, _drcsDesignator, StringComparison.Ordinal)))
        {
            foreach (var value in text)
            {
                ((IVtDispatch)this).Print(new Rune(value));
            }

            return;
        }

        if (Buffer.PrintAscii(text))
        {
            _lastPrintedRune = new Rune(text[^1]);
            _hasLastPrintedRune = true;
        }
    }

    void IVtDispatch.PrintRunes(ReadOnlySpan<Rune> runes)
    {
        // The same conditions as PrintAscii, plus DRCS on the GR set, which maps
        // the Latin-1 range: with none of them every rune is stored unchanged.
        var gl = _gsets[_gl];
        if (!BulkPrintEnabled ||
            !AnsiMode ||
            !AutoWrap ||
            InsertMode ||
            _singleShift >= 0 ||
            IsDecSpecialGraphics(gl) ||
            (_drcsDesignator is not null &&
             (string.Equals(gl, _drcsDesignator, StringComparison.Ordinal) ||
              string.Equals(_gsets[_gr], _drcsDesignator, StringComparison.Ordinal))))
        {
            foreach (var rune in runes)
            {
                ((IVtDispatch)this).Print(rune);
            }

            return;
        }

        if (Buffer.PrintRunes(runes, out var lastAdvanced))
        {
            _lastPrintedRune = lastAdvanced;
            _hasLastPrintedRune = true;
        }
    }

    void IVtDispatch.ExecuteC0(byte control)
    {
        if (_parser.IsInDcs)
        {
            return;
        }

        switch (control)
        {
            case 0x07:
                Bell?.Invoke(this, EventArgs.Empty);
                break;
            case 0x08:
                Buffer.Backspace();
                break;
            case 0x09:
                Buffer.Tab();
                break;
            case 0x0A:
            case 0x0B:
            case 0x0C:
                Buffer.LineFeed(alsoCarriageReturn: NewLineMode);
                break;
            case 0x0D:
                Buffer.CarriageReturn();
                break;
            case 0x0E:
                _gl = 1;
                break;
            case 0x0F:
                _gl = 0;
                break;
            case 0x8E:
                _singleShift = 2;
                break;
            case 0x8F:
                _singleShift = 3;
                break;
        }
    }

    void IVtDispatch.EscDispatch(char final, byte intermediate)
    {
        if (TryDesignateCharset(final, intermediate))
        {
            return;
        }

        if (intermediate == (byte)'#')
        {
            if (final is >= '3' and <= '6')
            {
                Buffer.SetCurrentLineRendition(final switch
                {
                    '3' => LineRendition.DoubleHeightTop,
                    '4' => LineRendition.DoubleHeightBottom,
                    '6' => LineRendition.DoubleWidth,
                    _ => LineRendition.SingleWidth,
                });
            }
            else if (final == '8')
            {
                Buffer.FillAlignmentPattern();
            }

            return;
        }

        switch (final)
        {
            case '7':
                Buffer.SaveCursor();
                break;
            case '8':
                Buffer.RestoreCursor();
                _sgr = Buffer.CurrentAttributes;
                break;
            case 'c':
                Reset();
                break;
            case 'D':
                Buffer.LineFeed();
                break;
            case 'E':
                Buffer.LineFeed(alsoCarriageReturn: true);
                break;
            case 'H':
                Buffer.SetTabStop();
                break;
            case 'M':
                Buffer.ReverseIndex();
                break;
            case 'N':
                _singleShift = 2;
                break;
            case 'O':
                _singleShift = 3;
                break;
            case 'n':
                _gl = 2;
                break;
            case 'o':
                _gl = 3;
                break;
            case '~':
                _gr = 1;
                break;
            case '}':
                _gr = 2;
                break;
            case '|':
                _gr = 3;
                break;
            case '=':
                ApplicationKeypad = true;
                break;
            case '>':
                ApplicationKeypad = false;
                break;
        }
    }

    void IVtDispatch.EscDispatch(char final, ReadOnlySpan<byte> intermediates)
    {
        if (TryDesignateCharset(final, intermediates))
        {
            return;
        }

        ((IVtDispatch)this).EscDispatch(
            final,
            intermediates.IsEmpty ? (byte)0 : intermediates[^1]);
    }

    void IVtDispatch.Vt52Dispatch(char final, byte row, byte column)
    {
        switch (final)
        {
            case '<':
                AnsiMode = true;
                _vt52Graphics = false;
                break;
            case 'A':
                Buffer.MoveCursor(0, -1);
                break;
            case 'B':
                Buffer.MoveCursor(0, 1);
                break;
            case 'C':
                Buffer.MoveCursor(1, 0);
                break;
            case 'D':
                Buffer.MoveCursor(-1, 0);
                break;
            case 'F':
                _vt52Graphics = true;
                break;
            case 'G':
                _vt52Graphics = false;
                break;
            case 'H':
                Buffer.SetCursor(0, 0, relativeToOrigin: false);
                break;
            case 'I':
                Buffer.ReverseIndex();
                break;
            case 'J':
                Buffer.EraseInDisplay(0);
                break;
            case 'K':
                Buffer.EraseInLine(0);
                break;
            case 'Y':
                Buffer.SetCursor(Math.Max(0, row - 32), Math.Max(0, column - 32), relativeToOrigin: false);
                break;
            case 'Z':
                Respond("\u001b/Z");
                break;
            case '=':
                ApplicationKeypad = true;
                break;
            case '>':
                ApplicationKeypad = false;
                break;
        }
    }

    void IVtDispatch.CsiDispatch(char final, ReadOnlySpan<int> parameters, byte intermediate, bool privateMarker) =>
        DispatchCsi(final, parameters, [], intermediate, privateMarker ? (byte)'?' : (byte)0);

    void IVtDispatch.CsiDispatch(char final, ReadOnlySpan<int> parameters, byte intermediate, byte privateMarker) =>
        DispatchCsi(final, parameters, [], intermediate, privateMarker);

    void IVtDispatch.CsiDispatch(
        char final,
        ReadOnlySpan<int> parameters,
        ReadOnlySpan<bool> subparameters,
        byte intermediate,
        byte privateMarker) =>
        DispatchCsi(final, parameters, subparameters, intermediate, privateMarker);

    void IVtDispatch.DcsDispatch(
        char final,
        ReadOnlySpan<int> parameters,
        ReadOnlySpan<byte> intermediates,
        byte privateMarker,
        ReadOnlySpan<byte> data)
    {
        if (privateMarker != 0)
        {
            return;
        }

        if (final == 'q' && intermediates.IsEmpty)
        {
            DispatchSixel(parameters, data);
        }
        else if (final == 'q' && intermediates.SequenceEqual([(byte)'$']))
        {
            DispatchRequestSetting(data);
        }
        else if (final == 'q' && intermediates.SequenceEqual([(byte)'+']))
        {
            DispatchTermcapRequest(data);
        }
        else if (final == '{' && intermediates.IsEmpty)
        {
            DispatchDrcs(parameters, data);
        }
        else if (final == 'z' && intermediates.SequenceEqual([(byte)'!']))
        {
            DefineMacro(parameters, data);
        }
        else if (final == 'p' && intermediates.SequenceEqual([(byte)'$']))
        {
            RestoreTerminalState(parameters, data);
        }
        else if (final == 't' && intermediates.SequenceEqual([(byte)'$']))
        {
            RestorePresentationState(parameters, data);
        }
    }

    void IVtDispatch.OscDispatch(int command, ReadOnlySpan<char> data)
        => DispatchOsc(command, data, int.MaxValue);

    void IVtDispatch.OscDispatch(int command, ReadOnlySpan<char> data, int sequenceLength)
        => DispatchOsc(command, data, sequenceLength);

    void IVtDispatch.OscDispatch(int command, ReadOnlySpan<byte> data, int sequenceLength)
    {
        if (command == TerminalProgramResumeStore.Command)
        {
            var result = _programResume.Apply(data, sequenceLength);
            if (result.Outcome != TerminalProgramResumeOutcome.Ignored || _programResume.Host is not null)
            {
                ReportDiagnostic(
                    $"resume.{result.Outcome.ToString().ToLowerInvariant()}",
                    result.Reason);
            }

            return;
        }

        if (command == 7501 && sequenceLength <= 4096)
        {
            if (data.SequenceEqual("?"u8))
            {
                RespondOsc("7501;?");
            }
            else if (_programStatus.Apply(data))
            {
                ProgramStatusChanged?.Invoke(this, ProgramStatus);
            }
        }
    }

    private void DispatchOsc(int command, ReadOnlySpan<char> data, int sequenceLength)
    {
        switch (command)
        {
            case 0:
            case 1:
            case 2:
                Title = data.ToString();
                TitleChanged?.Invoke(this, Title);
                break;
            case 4:
                DispatchColorTable(data);
                break;
            case 7:
                WorkingDirectory = data.ToString();
                WorkingDirectoryChanged?.Invoke(this, WorkingDirectory);
                break;
            case 8:
                DispatchHyperlink(data);
                break;
            case 9:
                if (data.StartsWith("4;st=", StringComparison.Ordinal))
                {
                    DispatchConEmuImage(data);
                }
                else if (data.StartsWith("4;", StringComparison.Ordinal) || data.SequenceEqual("4"))
                {
                    DispatchConEmuProgress(data);
                }
                else
                {
                    DispatchWindowsNotification(data);
                }
                break;
            case 10:
            case 11:
            case 12:
                DispatchDynamicColors(command, data);
                break;
            case 104:
                ResetColorTable(data);
                break;
            case 110:
                _scheme = _scheme.WithForeground(_defaultScheme.Foreground);
                break;
            case 111:
                _scheme = _scheme.WithBackground(_defaultScheme.Background);
                break;
            case 112:
                _scheme = _scheme.WithCursor(_defaultScheme.Cursor);
                break;
            case 52:
                DispatchClipboard(data);
                break;
            case 133:
                DispatchShellIntegration(data);
                break;
            case 1337:
                DispatchInlineImage(data);
                break;
            case 777:
                DispatchRxvtNotification(data);
                break;
        }
    }

    private void DispatchSixel(ReadOnlySpan<int> parameters, ReadOnlySpan<byte> data)
    {
        if (!_sixelDisplayMode && Buffer.CursorY > Buffer.ScrollBottom)
        {
            ReportDiagnostic(
                "image.sixel.rejected",
                "The Sixel origin was below the active scrolling margin.");
            return;
        }

        if (!_sixelDecoder.TryDecode(
                data,
                Param(parameters, 0, 0),
                Param(parameters, 1, 0),
                // P3 is the horizontal grid size, not a colour; the background
                // of a non-transparent image is colour register 0.
                backgroundColor: 0,
                usePrivatePalette: _sixelPrivateColorRegisters,
                out var image) ||
            image is null)
        {
            ReportDiagnostic("image.sixel.rejected", "The Sixel payload was malformed or exceeded image limits.");
            return;
        }

        if (!_sixelDisplayMode)
        {
            Buffer.ResolvePendingWrap(AutoWrap);
            if (Buffer.CursorY > Buffer.ScrollBottom)
            {
                ReportDiagnostic(
                    "image.sixel.rejected",
                    "The Sixel origin was below the active scrolling margin.");
                return;
            }
        }

        var anchorColumn = _sixelDisplayMode
            ? (Buffer.OriginMode ? Buffer.LeftBound : 0)
            : Buffer.CursorX;
        var anchorRow = _sixelDisplayMode
            ? (Buffer.OriginMode ? Buffer.ScrollTop : 0)
            : Buffer.CursorY;
        var logicalAnchor = Buffer.CreateImageAnchor(anchorColumn, anchorRow);

        if (!_sixelDisplayMode)
        {
            const int sixelCellHeight = 20;
            var finalCursorRows = image.FinalCursorRowPixels / sixelCellHeight;
            var extentRows = (image.Height + sixelCellHeight - 1) / sixelCellHeight;
            var availableRows = Buffer.ScrollBottom - anchorRow + 1;
            var overflowRows = Math.Max(0, extentRows - availableRows);
            var extentLineFeeds = overflowRows == 0
                ? 0
                : Buffer.ScrollBottom - anchorRow + overflowRows;
            var lineFeeds = Math.Max(finalCursorRows, extentLineFeeds);
            Buffer.AdvanceLines(lineFeeds);

            if (_sixelScrollingLeavesCursorRight)
            {
                const int sixelCellWidth = 10;
                var rightBound = Buffer.LeftRightMargins ? Buffer.MarginRight : Buffer.Columns - 1;
                var sixelColumns = (image.Width + sixelCellWidth - 1) / sixelCellWidth;
                Buffer.CursorX = Math.Clamp(anchorColumn + sixelColumns, Buffer.LeftBound, rightBound);
            }
        }

        if (!Buffer.TryResolveImageAnchor(logicalAnchor, out var resolvedRow, out var resolvedColumn))
        {
            return;
        }

        var overlay = new TerminalImageOverlay(
            ++_nextImageId,
            TerminalImageProtocol.Sixel,
            AlternateBufferActive,
            resolvedColumn,
            resolvedRow,
            image,
            null)
        {
            LogicalAnchor = logicalAnchor,
            CellGeometry = new TerminalImageCellGeometry(_cellWidth, _cellHeight),
        };
        AddImage(overlay);
    }

    private void DispatchRequestSetting(ReadOnlySpan<byte> data)
    {
        var request = Encoding.ASCII.GetString(data);
        var response = request switch
        {
            "m" => $"1$r{FormatSgrSetting()}m",
            "r" => $"1$r{Buffer.ScrollTop + 1};{Buffer.ScrollBottom + 1}r",
            "s" => $"1$r{Buffer.MarginLeft + 1};{Buffer.MarginRight + 1}s",
            " q" => $"1$r{_cursorStyle} q",
            "\"q" => "1$r0\"q",
            "*x" => $"1$r{(_rectangularAttributeExtent ? 2 : 1)}*x",
            _ => "0$r",
        };
        RespondDcs(response);
    }

    private void DispatchTermcapRequest(ReadOnlySpan<byte> data)
    {
        const int maximumRequests = 32;
        var offset = 0;
        for (var requestCount = 0; requestCount < maximumRequests && offset < data.Length; requestCount++)
        {
            var remaining = data[offset..];
            var separator = remaining.IndexOf((byte)';');
            var requestBytes = separator < 0 ? remaining : remaining[..separator];
            offset += separator < 0 ? remaining.Length : separator + 1;
            if (requestBytes.IsEmpty)
            {
                continue;
            }

            if (requestBytes.Length > 128)
            {
                RespondDcs("0+r");
                continue;
            }

            var request = Encoding.ASCII.GetString(requestBytes);
            if (!TryDecodeHexAscii(request, out var name))
            {
                RespondDcs($"0+r{request}");
                continue;
            }

            var value = name switch
            {
                "TN" => "xterm-256color",
                "Co" => "256",
                "RGB" or "Tc" => "1",
                _ => null,
            };
            RespondDcs(value is null
                ? $"0+r{request}"
                : $"1+r{request}={Convert.ToHexString(Encoding.ASCII.GetBytes(value))}");
        }
    }

    private void DispatchDrcs(ReadOnlySpan<int> parameters, ReadOnlySpan<byte> data)
    {
        if (!DrcsDecoder.TryDecode(
                parameters,
                data,
                out var designator,
                out var eraseControl,
                out var is96Character,
                out var glyphs))
        {
            return;
        }

        if (eraseControl is 0 or 2)
        {
            _drcsGlyphs.Clear();
        }

        foreach (var (character, glyph) in glyphs)
        {
            _drcsGlyphs[character] = glyph;
        }

        _drcsDesignator = designator;
        _drcsIs96Character = is96Character;
    }

    private void DefineMacro(ReadOnlySpan<int> parameters, ReadOnlySpan<byte> data)
    {
        if (_macroDepth != 0)
        {
            return;
        }

        var macroId = Param(parameters, 0, 0);
        var deleteControl = Param(parameters, 1, 0);
        var encoding = Param(parameters, 2, 0);
        if ((uint)macroId >= VtResourceLimits.MaximumMacros || deleteControl is < 0 or > 1)
        {
            return;
        }

        if (deleteControl == 1)
        {
            Array.Clear(_macros);
            _macroBytes = 0;
        }
        else
        {
            DeleteMacro(macroId);
        }

        if (!MacroDecoder.TryDecode(data, encoding, out var macro) ||
            _macroBytes + macro.Length > VtResourceLimits.MaximumMacroBytes)
        {
            return;
        }

        _macros[macroId] = macro;
        _macroBytes += macro.Length;
    }

    private void DeleteMacro(int macroId)
    {
        if (_macros[macroId] is { } existing)
        {
            _macroBytes -= existing.Length;
            _macros[macroId] = null;
        }
    }

    private void InvokeMacro(int macroId)
    {
        if ((uint)macroId >= VtResourceLimits.MaximumMacros ||
            _macros[macroId] is not { } macro ||
            _macroDepth >= VtResourceLimits.MaximumMacroRecursionDepth)
        {
            return;
        }

        var topLevel = _macroDepth == 0;
        if (topLevel)
        {
            _macroExpandedBytes = 0;
        }

        if (macro.Length > VtResourceLimits.MaximumMacroBytes - _macroExpandedBytes)
        {
            return;
        }

        _macroExpandedBytes += macro.Length;
        _macroDepth++;
        try
        {
            _parser.Process(macro);
        }
        finally
        {
            _macroDepth--;
            if (topLevel)
            {
                _macroExpandedBytes = 0;
            }
        }
    }

    private ushort MacroChecksum()
    {
        ushort checksum = 0;
        foreach (var macro in _macros)
        {
            if (macro is null)
            {
                continue;
            }

            foreach (var value in macro)
            {
                checksum = unchecked((ushort)(checksum - value));
            }
        }

        return checksum;
    }

    private bool TryDesignateCharset(char final, byte intermediate)
    {
        var gset = intermediate switch
        {
            (byte)'(' => 0,
            (byte)')' or (byte)'-' => 1,
            (byte)'*' or (byte)'.' => 2,
            (byte)'+' or (byte)'/' => 3,
            _ => -1,
        };
        if (gset < 0)
        {
            return false;
        }

        _gsets[gset] = final.ToString();
        return true;
    }

    private bool TryDesignateCharset(char final, ReadOnlySpan<byte> intermediates)
    {
        if (intermediates.IsEmpty)
        {
            return false;
        }

        var gset = intermediates[0] switch
        {
            (byte)'(' => 0,
            (byte)')' or (byte)'-' => 1,
            (byte)'*' or (byte)'.' => 2,
            (byte)'+' or (byte)'/' => 3,
            _ => -1,
        };
        if (gset < 0)
        {
            return false;
        }

        _gsets[gset] = intermediates.Length == 1
            ? final.ToString()
            : string.Concat((char)intermediates[1], final);
        return true;
    }

    private void ReportTerminalState(ReadOnlySpan<int> parameters)
    {
        if (Param(parameters, 0, 1) != 2)
        {
            return;
        }

        var model = Param(parameters, 1, 1);
        if (model is not (1 or 2))
        {
            return;
        }

        var response = new StringBuilder("2$s");
        for (var index = 0; index < 256; index++)
        {
            if (index > 0)
            {
                response.Append('/');
            }

            var color = _scheme.Resolve(index);
            var red = (byte)(color >> 16);
            var green = (byte)(color >> 8);
            var blue = (byte)color;
            response.Append(index).Append(';').Append(model).Append(';');
            if (model == 2)
            {
                response
                    .Append(ToPercent(red)).Append(';')
                    .Append(ToPercent(green)).Append(';')
                    .Append(ToPercent(blue));
            }
            else
            {
                var (hue, lightness, saturation) = RgbToHls(red, green, blue);
                response.Append(hue).Append(';').Append(lightness).Append(';').Append(saturation);
            }
        }

        RespondDcs(response.ToString());
    }

    private void RestoreTerminalState(ReadOnlySpan<int> parameters, ReadOnlySpan<byte> data)
    {
        if (Param(parameters, 0, 1) != 2 || data.Length > 32 * 1024)
        {
            return;
        }

        var entries = Encoding.ASCII.GetString(data).Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var entry in entries.Take(256))
        {
            var fields = entry.Split(';');
            if (fields.Length != 5 ||
                !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
                !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var model) ||
                !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var x) ||
                !int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var y) ||
                !int.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out var z) ||
                (uint)index >= 256)
            {
                continue;
            }

            uint color;
            if (model == 2 && x is >= 0 and <= 100 && y is >= 0 and <= 100 && z is >= 0 and <= 100)
            {
                color = PackRgb(FromPercent(x), FromPercent(y), FromPercent(z));
            }
            else if (model == 1 && x is >= 0 and <= 360 && y is >= 0 and <= 100 && z is >= 0 and <= 100)
            {
                var (red, green, blue) = HlsToRgb(x, y, z);
                color = PackRgb(red, green, blue);
            }
            else
            {
                continue;
            }

            _scheme = _scheme.WithColorTableEntry(index, color);
        }
    }

    private void ReportPresentationState(ReadOnlySpan<int> parameters)
    {
        switch (Param(parameters, 0, 1))
        {
            case 1:
                var rendition = '@';
                if ((_sgr.Flags & CellFlags.Bold) != 0)
                {
                    rendition += (char)1;
                }

                if ((_sgr.Flags & CellFlags.Underline) != 0)
                {
                    rendition += (char)2;
                }

                if ((_sgr.Flags & CellFlags.Blink) != 0)
                {
                    rendition += (char)4;
                }

                if ((_sgr.Flags & CellFlags.Inverse) != 0)
                {
                    rendition += (char)8;
                }

                if ((_sgr.Flags & CellFlags.Invisible) != 0)
                {
                    rendition += (char)16;
                }

                var flags = '@';
                if (Buffer.OriginMode)
                {
                    flags += (char)1;
                }

                if (_singleShift == 2)
                {
                    flags += (char)2;
                }
                else if (_singleShift == 3)
                {
                    flags += (char)4;
                }

                if (Buffer.WrapPending)
                {
                    flags += (char)8;
                }

                RespondDcs(
                    $"1$u{Buffer.CursorY + 1};{Buffer.CursorX + 1};1;{rendition};" +
                    $"{(Buffer.CurrentProtection ? 'A' : '@')};{flags};{_gl};{_gr};@;" +
                    string.Concat(_gsets.Select(static value => value ?? "B")));
                break;
            case 2:
                RespondDcs("2$u" + string.Join('/', Buffer.GetTabStops().Select(static column => column + 1)));
                break;
        }
    }

    private void RestorePresentationState(ReadOnlySpan<int> parameters, ReadOnlySpan<byte> data)
    {
        var format = Param(parameters, 0, 1);
        if (format == 2)
        {
            var tabs = ParseTabStops(data, Buffer.Columns);
            Buffer.ReplaceTabStops(tabs);
            return;
        }

        if (format != 1)
        {
            return;
        }

        var text = Encoding.ASCII.GetString(data);
        var fields = text.Split(';', 10);
        if (fields.Length != 10 ||
            !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var row) ||
            !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var column) ||
            !int.TryParse(fields[6], NumberStyles.None, CultureInfo.InvariantCulture, out var gl) ||
            !int.TryParse(fields[7], NumberStyles.None, CultureInfo.InvariantCulture, out var gr) ||
            fields[3].Length != 1 ||
            fields[4].Length != 1 ||
            fields[5].Length != 1 ||
            !TryParseCharsetDesignators(fields[9], out var gsets))
        {
            return;
        }

        var rendition = fields[3][0] - '@';
        _sgr.Flags &= ~(CellFlags.Bold | CellFlags.Underline | CellFlags.Blink | CellFlags.Inverse | CellFlags.Invisible);
        if ((rendition & 1) != 0) _sgr.Flags |= CellFlags.Bold;
        if ((rendition & 2) != 0) _sgr.Flags |= CellFlags.Underline;
        if ((rendition & 4) != 0) _sgr.Flags |= CellFlags.Blink;
        if ((rendition & 8) != 0) _sgr.Flags |= CellFlags.Inverse;
        if ((rendition & 16) != 0) _sgr.Flags |= CellFlags.Invisible;
        Buffer.CurrentAttributes = _sgr;
        Buffer.CurrentProtection = fields[4][0] == 'A';
        var flags = fields[5][0] - '@';
        Buffer.OriginMode = (flags & 1) != 0;
        _singleShift = (flags & 2) != 0 ? 2 : (flags & 4) != 0 ? 3 : -1;
        Buffer.SetCursor(Math.Max(0, row - 1), Math.Max(0, column - 1), relativeToOrigin: false);
        Buffer.WrapPending = (flags & 8) != 0 && Buffer.CursorX == Buffer.Columns - 1;
        _gl = Math.Clamp(gl, 0, 3);
        _gr = Math.Clamp(gr, 0, 3);
        for (var index = 0; index < 4; index++)
        {
            _gsets[index] = gsets[index];
        }
    }

    private static int[] ParseTabStops(ReadOnlySpan<byte> data, int maximumCount)
    {
        var tabs = new List<int>(Math.Min(maximumCount, 256));
        var value = 0;
        var hasDigits = false;
        var valid = true;

        for (var offset = 0; offset <= data.Length && tabs.Count < maximumCount; offset++)
        {
            var current = offset < data.Length ? data[offset] : (byte)'/';
            if (current is >= (byte)'0' and <= (byte)'9')
            {
                hasDigits = true;
                var digit = current - (byte)'0';
                value = value > (int.MaxValue - digit) / 10
                    ? int.MaxValue
                    : (value * 10) + digit;
            }
            else if (current == (byte)'/')
            {
                if (valid && hasDigits && value > 0)
                {
                    tabs.Add(value - 1);
                }

                value = 0;
                hasDigits = false;
                valid = true;
            }
            else
            {
                valid = false;
            }
        }

        return tabs.ToArray();
    }

    private static bool TryParseCharsetDesignators(string value, out string[] designators)
    {
        designators = new string[4];
        var offset = 0;
        for (var index = 0; index < designators.Length; index++)
        {
            if (offset >= value.Length)
            {
                return false;
            }

            var length = value[offset] is >= ' ' and <= '/' ? 2 : 1;
            if (offset + length > value.Length)
            {
                return false;
            }

            designators[index] = value.Substring(offset, length);
            offset += length;
        }

        return offset == value.Length;
    }

    private static int ToPercent(byte component) => (component * 100 + 127) / 255;

    private static byte FromPercent(int component) => (byte)((component * 255 + 50) / 100);

    private static uint PackRgb(byte red, byte green, byte blue) =>
        0xFF000000u | ((uint)red << 16) | ((uint)green << 8) | blue;

    private static (int Hue, int Lightness, int Saturation) RgbToHls(byte red, byte green, byte blue)
    {
        var r = red / 255d;
        var g = green / 255d;
        var b = blue / 255d;
        var maximum = Math.Max(r, Math.Max(g, b));
        var minimum = Math.Min(r, Math.Min(g, b));
        var lightness = (maximum + minimum) / 2;
        if (maximum == minimum)
        {
            return (0, (int)Math.Round(lightness * 100), 0);
        }

        var delta = maximum - minimum;
        var saturation = lightness > 0.5
            ? delta / (2 - maximum - minimum)
            : delta / (maximum + minimum);
        var hue = maximum == r
            ? (g - b) / delta + (g < b ? 6 : 0)
            : maximum == g
                ? (b - r) / delta + 2
                : (r - g) / delta + 4;
        return (
            (int)Math.Round(hue * 60) % 360,
            (int)Math.Round(lightness * 100),
            (int)Math.Round(saturation * 100));
    }

    private static (byte Red, byte Green, byte Blue) HlsToRgb(int hue, int lightness, int saturation)
    {
        var h = (hue % 360) / 360d;
        var l = lightness / 100d;
        var s = saturation / 100d;
        if (s == 0)
        {
            var gray = (byte)Math.Round(l * 255);
            return (gray, gray, gray);
        }

        var q = l < 0.5 ? l * (1 + s) : l + s - (l * s);
        var p = (2 * l) - q;
        static double Hue(double p, double q, double t)
        {
            if (t < 0) t++;
            if (t > 1) t--;
            if (t < 1d / 6) return p + ((q - p) * 6 * t);
            if (t < 1d / 2) return q;
            if (t < 2d / 3) return p + ((q - p) * (2d / 3 - t) * 6);
            return p;
        }

        return (
            (byte)Math.Round(Hue(p, q, h + (1d / 3)) * 255),
            (byte)Math.Round(Hue(p, q, h) * 255),
            (byte)Math.Round(Hue(p, q, h - (1d / 3)) * 255));
    }

    private string FormatSgrSetting()
    {
        var values = new List<string> { "0" };
        AddSgrFlag(values, CellFlags.Bold, "1");
        AddSgrFlag(values, CellFlags.Faint, "2");
        AddSgrFlag(values, CellFlags.Italic, "3");
        if ((_sgr.Flags & CellFlags.DoubleUnderline) != 0)
        {
            values.Add("4:2");
        }
        else if ((_sgr.Flags & CellFlags.CurlyUnderline) != 0)
        {
            values.Add("4:3");
        }
        else
        {
            AddSgrFlag(values, CellFlags.Underline, "4");
        }

        AddSgrFlag(values, CellFlags.Blink, "5");
        AddSgrFlag(values, CellFlags.Inverse, "7");
        AddSgrFlag(values, CellFlags.Invisible, "8");
        AddSgrFlag(values, CellFlags.Strikethrough, "9");
        AddSgrFlag(values, CellFlags.Overline, "53");
        AddSgrColor(values, _sgr.Foreground, foreground: true);
        AddSgrColor(values, _sgr.Background, foreground: false);
        return string.Join(';', values);
    }

    private void AddSgrFlag(List<string> values, CellFlags flag, string parameter)
    {
        if ((_sgr.Flags & flag) != 0)
        {
            values.Add(parameter);
        }
    }

    private static void AddSgrColor(List<string> values, TermColor color, bool foreground)
    {
        if (color.Kind == ColorKind.Indexed)
        {
            if (color.Index < 16)
            {
                values.Add((color.Index < 8
                    ? (foreground ? 30 : 40) + color.Index
                    : (foreground ? 90 : 100) + color.Index - 8).ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                values.Add($"{(foreground ? 38 : 48)}:5:{color.Index}");
            }
        }
        else if (color.Kind == ColorKind.Rgb)
        {
            values.Add($"{(foreground ? 38 : 48)}:2::{color.R}:{color.G}:{color.B}");
        }
    }

    private static bool TryDecodeHexAscii(ReadOnlySpan<char> value, out string decoded)
    {
        decoded = string.Empty;
        if (value.Length is 0 or > 128 || (value.Length & 1) != 0)
        {
            return false;
        }

        try
        {
            var bytes = Convert.FromHexString(value);
            if (bytes.Any(static value => value is < 0x20 or > 0x7E))
            {
                return false;
            }

            decoded = Encoding.ASCII.GetString(bytes);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private void DispatchInlineImage(ReadOnlySpan<char> data)
    {
        if (!data.StartsWith("File="))
        {
            ReportDiagnostic("image.osc1337.rejected", "The OSC 1337 image header was not recognized.");
            return;
        }

        var separator = data.IndexOf(':');
        if (separator < 0)
        {
            ReportDiagnostic("image.osc1337.rejected", "The OSC 1337 image did not contain a payload separator.");
            return;
        }

        var header = data[5..separator];
        var payload = data[(separator + 1)..];
        if (payload.Length > ((TerminalImageLimits.MaximumInlineImageBytes * 4 / 3) + 4) ||
            !IsStrictBase64(payload))
        {
            ReportDiagnostic("image.osc1337.rejected", "The OSC 1337 payload was malformed or exceeded image limits.");
            return;
        }

        string? name = null;
        long? declaredSize = null;
        var width = TerminalImageDimension.Auto;
        var height = TerminalImageDimension.Auto;
        var preserveAspectRatio = true;
        var inline = false;
        const int maximumMetadataItems = 32;
        var headerOffset = 0;
        for (var itemCount = 0; itemCount < maximumMetadataItems && headerOffset < header.Length; itemCount++)
        {
            var remaining = header[headerOffset..];
            var itemSeparator = remaining.IndexOf(';');
            var item = itemSeparator < 0 ? remaining : remaining[..itemSeparator];
            headerOffset += itemSeparator < 0 ? remaining.Length : itemSeparator + 1;
            if (item.IsEmpty)
            {
                continue;
            }

            var equals = item.IndexOf('=');
            if (equals < 0)
            {
                continue;
            }

            var key = item[..equals];
            var value = item[(equals + 1)..];
            if (key.SequenceEqual("inline"))
            {
                inline = value.SequenceEqual("1");
            }
            else if (key.SequenceEqual("name"))
            {
                name = DecodeInlineName(value);
            }
            else if (key.SequenceEqual("size"))
            {
                if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedSize))
                {
                    declaredSize = parsedSize;
                }
            }
            else if (key.SequenceEqual("width"))
            {
                width = ParseInlineDimension(value);
            }
            else if (key.SequenceEqual("height"))
            {
                height = ParseInlineDimension(value);
            }
            else if (key.SequenceEqual("preserveAspectRatio"))
            {
                preserveAspectRatio = !value.SequenceEqual("0");
            }
        }

        if (!inline)
        {
            ReportDiagnostic(
                "image.osc1337.non-inline-unsupported",
                "Non-inline OSC 1337 file transfer is disabled; no local or remote file was accessed.");
            return;
        }

        if (declaredSize is < 0 or > TerminalImageLimits.MaximumInlineImageBytes)
        {
            ReportDiagnostic("image.osc1337.rejected", "The declared OSC 1337 image size exceeded image limits.");
            return;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(payload.ToString());
        }
        catch (FormatException)
        {
            ReportDiagnostic("image.osc1337.rejected", "The OSC 1337 payload was not valid base64.");
            return;
        }

        if (bytes.Length == 0 ||
            bytes.Length > TerminalImageLimits.MaximumInlineImageBytes ||
            declaredSize is { } expectedSize && expectedSize != bytes.Length)
        {
            ReportDiagnostic("image.osc1337.rejected", "The OSC 1337 payload did not match its bounded declared size.");
            return;
        }

        var inlineImage = new InlineImage(
            new InlineImageMetadata(name, declaredSize, width, height, preserveAspectRatio),
            bytes);
        AddImage(new TerminalImageOverlay(
            ++_nextImageId,
            TerminalImageProtocol.Iterm2Inline,
            AlternateBufferActive,
            Buffer.CursorX,
            Buffer.ViewportStart + Buffer.CursorY,
            null,
            inlineImage)
        {
            LogicalAnchor = Buffer.CreateImageAnchor(Buffer.CursorX, Buffer.CursorY),
            CellGeometry = new TerminalImageCellGeometry(_cellWidth, _cellHeight),
        });
    }

    private void DispatchConEmuImage(ReadOnlySpan<char> data)
    {
        const string prefix = "4;st=0;sz=";
        if (!data.StartsWith(prefix, StringComparison.Ordinal))
        {
            ReportDiagnostic("image.conemu.rejected", "Only bounded single-part ConEmu image transfers are supported.");
            return;
        }

        var remainder = data[prefix.Length..];
        var separator = remainder.IndexOf(';');
        if (separator <= 0 ||
            !long.TryParse(
                remainder[..separator],
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var declaredSize) ||
            declaredSize is < 0 or > TerminalImageLimits.MaximumInlineImageBytes)
        {
            ReportDiagnostic("image.conemu.rejected", "The ConEmu image size was missing or exceeded image limits.");
            return;
        }

        var payload = remainder[(separator + 1)..];
        if (payload.Length > ((TerminalImageLimits.MaximumInlineImageBytes * 4 / 3) + 4) ||
            !IsStrictBase64(payload))
        {
            ReportDiagnostic("image.conemu.rejected", "The ConEmu image payload was malformed or exceeded image limits.");
            return;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(payload.ToString());
        }
        catch (FormatException)
        {
            ReportDiagnostic("image.conemu.rejected", "The ConEmu image payload was not valid base64.");
            return;
        }

        if (bytes.Length == 0 || bytes.Length != declaredSize)
        {
            ReportDiagnostic("image.conemu.rejected", "The ConEmu image payload did not match its declared size.");
            return;
        }

        var inlineImage = new InlineImage(
            new InlineImageMetadata(
                null,
                declaredSize,
                TerminalImageDimension.Auto,
                TerminalImageDimension.Auto,
                PreserveAspectRatio: true),
            bytes);
        AddImage(new TerminalImageOverlay(
            ++_nextImageId,
            TerminalImageProtocol.ConEmuInline,
            AlternateBufferActive,
            Buffer.CursorX,
            Buffer.ViewportStart + Buffer.CursorY,
            null,
            inlineImage)
        {
            LogicalAnchor = Buffer.CreateImageAnchor(Buffer.CursorX, Buffer.CursorY),
            CellGeometry = new TerminalImageCellGeometry(_cellWidth, _cellHeight),
        });
    }

    private static string? DecodeInlineName(ReadOnlySpan<char> value)
    {
        if (value.Length > 4096 || !IsStrictBase64(value))
        {
            return null;
        }

        try
        {
            return new UTF8Encoding(false, true).GetString(Convert.FromBase64String(value.ToString()));
        }
        catch (FormatException)
        {
            return null;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    void IVtDispatch.ApcDispatch(ReadOnlySpan<char> data)
    {
        if (data.StartsWith("G", StringComparison.Ordinal))
        {
            DispatchKittyImage(data[1..]);
        }
    }

    private void DispatchKittyImage(ReadOnlySpan<char> body)
    {
        var pendingControl = _kittyChunkControl;
        if (pendingControl is not null)
        {
            if (!KittyGraphicsDecoder.TryParseContinuationChunk(
                    body,
                    pendingControl.Action,
                    _kittyChunkCarry,
                    ref _kittyChunkCarryLength,
                    _kittyChunkPayload,
                    out var continuation,
                    out var contErrorId,
                    out var contErrorNumber,
                    out var contErrorQuiet,
                    out var contParseError))
            {
                var rejectedId = contErrorId != 0 ? contErrorId : pendingControl.ImageId;
                var rejectedNumber = contErrorNumber != 0 ? contErrorNumber : pendingControl.ImageNumber;
                var rejectedQuiet = contErrorQuiet != 0 ? contErrorQuiet : pendingControl.Quiet;
                ResetKittyChunkState();
                ReportDiagnostic("image.kitty.rejected", contParseError ?? "The kitty graphics control data was malformed.");
                RespondKitty(rejectedId, contParseError ?? "EINVAL: malformed control data", rejectedQuiet, isError: true, rejectedNumber);
                return;
            }

            if (continuation.IsNonContinuationAction)
            {
                ResetKittyChunkState();
                ReportDiagnostic("image.kitty.rejected", "An incomplete chunked kitty transmission was interrupted by another action.");
            }
            else
            {
                var effectiveQuiet = continuation.Quiet != 0 ? continuation.Quiet : pendingControl.Quiet;
                var effectiveNumber = continuation.ImageNumber != 0 ? continuation.ImageNumber : pendingControl.ImageNumber;
                if (continuation.ImageId != 0 &&
                    pendingControl.ImageId != 0 &&
                    continuation.ImageId != pendingControl.ImageId)
                {
                    var pendingId = pendingControl.ImageId;
                    ResetKittyChunkState();
                    ReportDiagnostic("image.kitty.rejected", "The kitty continuation image id did not match the first chunk.");
                    RespondKitty(pendingId, "EINVAL: mismatched chunk image id", effectiveQuiet, isError: true, effectiveNumber);
                    return;
                }

                if (_kittyChunkPayload.Count > TerminalImageLimits.MaximumKittyImageBytes * 2)
                {
                    var pendingId = pendingControl.ImageId;
                    ResetKittyChunkState();
                    ReportDiagnostic("image.kitty.rejected", "The chunked kitty image exceeded the size limit.");
                    RespondKitty(pendingId, "ETOOMANY: chunked image exceeds the size limit", effectiveQuiet, isError: true, effectiveNumber);
                    return;
                }

                if (continuation.MoreChunks)
                {
                    return;
                }

                var assembledCommand = pendingControl;
                if (continuation.ImageId != 0)
                {
                    assembledCommand.ImageId = continuation.ImageId;
                }

                if (continuation.ImageNumber != 0)
                {
                    assembledCommand.ImageNumber = continuation.ImageNumber;
                }

                if (continuation.Quiet != 0)
                {
                    assembledCommand.Quiet = continuation.Quiet;
                }

                var assembledPayload = _kittyChunkPayload.ToArray();
                ResetKittyChunkState();
                ExecuteKittyCommand(assembledCommand, assembledPayload);
                return;
            }
        }

        if (!KittyGraphicsDecoder.TryParseChunk(
                body,
                ReadOnlySpan<char>.Empty,
                out var parsed,
                out var errorImageId,
                out var errorImageNumber,
                out var errorQuiet,
                out var parseError) ||
            parsed is null)
        {
            ReportDiagnostic("image.kitty.rejected", parseError ?? "The kitty graphics control data was malformed.");
            RespondKitty(errorImageId, parseError ?? "EINVAL: malformed control data", errorQuiet, isError: true, errorImageNumber);
            return;
        }

        if (parsed.MoreChunks)
        {
            _kittyChunkControl = parsed;
            _kittyChunkCarryLength = parsed.TrailingBase64.Length;
            parsed.TrailingBase64.AsSpan().CopyTo(_kittyChunkCarry);
            _kittyChunkPayload.Clear();
            _kittyChunkPayload.AddRange(parsed.Payload);
            return;
        }

        ExecuteKittyCommand(parsed, parsed.Payload);
    }

    private void ResetKittyChunkState()
    {
        _kittyChunkControl = null;
        _kittyChunkCarryLength = 0;
        _kittyChunkPayload.Clear();
        if (_kittyChunkPayload.Capacity > 256 * 1024)
        {
            _kittyChunkPayload.TrimExcess();
        }
    }

    private void ExecuteKittyCommand(KittyGraphicsCommand command, byte[] payload)
    {
        switch (command.Action)
        {
            case KittyGraphicsAction.Delete:
                ExecuteKittyDelete(command);
                return;
            case KittyGraphicsAction.Unsupported:
                ReportDiagnostic("image.kitty.rejected", "The kitty graphics action is not supported.");
                RespondKitty(command.ImageId, "ENOTSUP: unsupported action", command.Quiet, isError: true, command.ImageNumber);
                return;
            case KittyGraphicsAction.Put:
                ExecuteKittyPut(command);
                return;
            default:
                ExecuteKittyTransmission(command, payload);
                return;
        }
    }

    private void ExecuteKittyTransmission(KittyGraphicsCommand command, byte[] payload)
    {
        if (!KittyGraphicsDecoder.TryDecodeImageData(command, payload, takePayloadOwnership: true, out var data, out var error) || data is null)
        {
            ReportDiagnostic("image.kitty.rejected", error ?? "The kitty image payload was rejected.");
            RespondKitty(command.ImageId, error ?? "EINVAL: rejected payload", command.Quiet, isError: true, command.ImageNumber);
            return;
        }

        if (command.Action == KittyGraphicsAction.Query)
        {
            // Support probe: validate and acknowledge without mutating id counters or store.
            RespondKitty(command.ImageId, "OK", command.Quiet, isError: false, command.ImageNumber);
            return;
        }

        var imageId = command.ImageId != 0 ? command.ImageId : NextKittyImageId();
        data.ImageNumber = command.ImageNumber;
        data.CreatedOnAlternateBuffer = AlternateBufferActive;
        StoreKittyImage(imageId, data);
        if (command.Action == KittyGraphicsAction.TransmitAndDisplay)
        {
            CreateKittyPlacement(command, imageId, data, moveCursor: !command.NoCursorMove);
        }

        RespondKitty(imageId, "OK", command.Quiet, isError: false, command.ImageNumber);
    }

    // Transmit-only images must survive until an explicit delete: clients transmit
    // with a=t and place later with a=p. The store is budgeted independently and
    // evicts oldest-insertion under pressure (placements keep their pixel data
    // alive through the overlay reference).
    private void StoreKittyImage(uint imageId, KittyImageData data)
    {
        if (_kittyImages.TryGetValue(imageId, out var existing))
        {
            _kittyImageStoreBytes -= existing.EstimatedByteSize;
            if (existing.StoreOrderNode is { } existingNode)
            {
                _kittyImageOrder.Remove(existingNode);
                existing.StoreOrderNode = null;
            }
        }

        data.StoreOrderNode = _kittyImageOrder.AddLast(imageId);
        _kittyImages[imageId] = data;
        _kittyImageStoreBytes += data.EstimatedByteSize;
        while (_kittyImageOrder.First is { } oldestNode && _kittyImageStoreBytes > TerminalImageLimits.MaximumRetainedImageBytes)
        {
            var oldest = oldestNode.Value;
            _kittyImageOrder.RemoveFirst();
            if (_kittyImages.Remove(oldest, out var removed))
            {
                removed.StoreOrderNode = null;
                _kittyImageStoreBytes -= removed.EstimatedByteSize;
            }
        }
    }

    private void RemoveKittyImage(uint imageId)
    {
        if (_kittyImages.Remove(imageId, out var removed))
        {
            _kittyImageStoreBytes -= removed.EstimatedByteSize;
            if (removed.StoreOrderNode is { } node)
            {
                _kittyImageOrder.Remove(node);
                removed.StoreOrderNode = null;
            }
        }
    }

    private uint ResolveKittyImageId(uint imageId, uint imageNumber)
    {
        if (imageId != 0 || imageNumber == 0)
        {
            return imageId;
        }

        for (var node = _kittyImageOrder.Last; node is not null; node = node.Previous)
        {
            var candidateId = node.Value;
            if (_kittyImages.TryGetValue(candidateId, out var data) && data.ImageNumber == imageNumber)
            {
                return candidateId;
            }
        }

        return 0;
    }

    private void ExecuteKittyPut(KittyGraphicsCommand command)
    {
        var imageId = ResolveKittyImageId(command.ImageId, command.ImageNumber);
        if (imageId == 0 || !_kittyImages.TryGetValue(imageId, out var data))
        {
            ReportDiagnostic("image.kitty.rejected", "The kitty put referenced an unknown image id.");
            RespondKitty(command.ImageId, "ENOENT: no image with that id", command.Quiet, isError: true, command.ImageNumber);
            return;
        }

        // Put leaves the cursor in place (kitty semantics).
        CreateKittyPlacement(command, imageId, data, moveCursor: false);
        RespondKitty(imageId, "OK", command.Quiet, isError: false, command.ImageNumber);
    }

    private void ExecuteKittyDelete(KittyGraphicsCommand command)
    {
        PruneEvictedImages();
        var targetImageId = ResolveKittyImageId(command.ImageId, command.ImageNumber);
        switch (command.DeleteWhat)
        {
            case 'a':
                RemoveKittyOverlays(activeBufferOnly: true);
                break;
            case 'A':
                RemoveKittyOverlays(activeBufferOnly: true);
                ReapUnplacedKittyImages();
                break;
            case 'i':
                if (targetImageId != 0)
                {
                    RemoveKittyOverlays(
                        activeBufferOnly: false,
                        imageId: targetImageId,
                        placementId: command.PlacementId,
                        matchPlacementId: command.PlacementId != 0);
                }

                break;
            case 'I':
                if (targetImageId != 0)
                {
                    RemoveKittyOverlays(
                        activeBufferOnly: false,
                        imageId: targetImageId,
                        placementId: command.PlacementId,
                        matchPlacementId: command.PlacementId != 0);
                    if (command.PlacementId == 0 || !HasAnyKittyPlacement(targetImageId))
                    {
                        RemoveKittyImage(targetImageId);
                    }
                }

                break;
            case 'p':
                if (targetImageId != 0)
                {
                    RemoveKittyOverlays(
                        activeBufferOnly: false,
                        imageId: targetImageId,
                        placementId: command.PlacementId,
                        matchPlacementId: true);
                }

                break;
            case 'P':
                if (targetImageId != 0)
                {
                    RemoveKittyOverlays(
                        activeBufferOnly: false,
                        imageId: targetImageId,
                        placementId: command.PlacementId,
                        matchPlacementId: true);
                    if (!HasAnyKittyPlacement(targetImageId))
                    {
                        RemoveKittyImage(targetImageId);
                    }
                }

                break;
            default:
                break;
        }
    }

    private bool HasAnyKittyPlacement(uint imageId)
    {
        for (var index = 0; index < _images.Count; index++)
        {
            if (_images[index].Kitty is { } kitty && kitty.ImageId == imageId)
            {
                return true;
            }
        }

        return false;
    }

    private void ReapUnplacedKittyImages(bool? onlyCreatedOnAlternateBuffer = null)
    {
        var count = _kittyImages.Count;
        if (count == 0)
        {
            return;
        }

        Span<uint> stale = count <= 128 ? stackalloc uint[count] : new uint[count];
        var staleCount = 0;
        foreach (var pair in _kittyImages)
        {
            if (onlyCreatedOnAlternateBuffer is { } requiredBuffer &&
                pair.Value.CreatedOnAlternateBuffer != requiredBuffer)
            {
                continue;
            }

            if (!HasAnyKittyPlacement(pair.Key))
            {
                stale[staleCount++] = pair.Key;
            }
        }

        for (var i = 0; i < staleCount; i++)
        {
            RemoveKittyImage(stale[i]);
        }
    }

    private void CreateKittyPlacement(
        KittyGraphicsCommand command,
        uint imageId,
        KittyImageData data,
        bool moveCursor)
    {
        if (moveCursor)
        {
            Buffer.ResolvePendingWrap(AutoWrap);
        }

        if (command.PlacementId != 0)
        {
            RemoveKittyOverlays(
                activeBufferOnly: true,
                imageId: imageId,
                placementId: command.PlacementId,
                matchPlacementId: true);
        }

        var kitty = new KittyImage(imageId, command.PlacementId, data)
        {
            Columns = Math.Clamp(command.Columns, 0, TerminalImageLimits.MaximumPixelDimension),
            Rows = Math.Clamp(command.Rows, 0, TerminalImageLimits.MaximumPixelDimension),
            PixelOffsetX = Math.Max(0, command.PixelOffsetX),
            PixelOffsetY = Math.Max(0, command.PixelOffsetY),
            CropX = Math.Max(0, command.CropX),
            CropY = Math.Max(0, command.CropY),
            CropWidth = Math.Max(0, command.CropWidth),
            CropHeight = Math.Max(0, command.CropHeight),
            ZIndex = command.ZIndex,
        };

        var logicalAnchor = Buffer.CreateImageAnchor(Buffer.CursorX, Buffer.CursorY);
        if (moveCursor)
        {
            // The cursor moves below the image (kitty semantics). Encoded payloads
            // (f=100) have no Core-known pixel height; without an explicit r the
            // cursor stays put — image clients always send c/r for those.
            Buffer.AdvanceLines(ComputeKittyCursorRows(kitty, data));
        }

        if (!Buffer.TryResolveImageAnchor(logicalAnchor, out var resolvedRow, out var resolvedColumn))
        {
            return;
        }

        AddImage(new TerminalImageOverlay(
            ++_nextImageId,
            TerminalImageProtocol.KittyGraphics,
            AlternateBufferActive,
            resolvedColumn,
            resolvedRow,
            null,
            null)
        {
            Kitty = kitty,
            LogicalAnchor = logicalAnchor,
            CellGeometry = new TerminalImageCellGeometry(_cellWidth, _cellHeight),
        });
    }

    private int ComputeKittyCursorRows(KittyImage kitty, KittyImageData data)
    {
        if (kitty.Rows > 0)
        {
            return kitty.Rows;
        }

        if (data.Width <= 0 || data.Height <= 0 || kitty.CropX >= data.Width || kitty.CropY >= data.Height)
        {
            return 0;
        }

        var srcWidth = kitty.CropWidth > 0
            ? Math.Min(kitty.CropWidth, data.Width - kitty.CropX)
            : data.Width - kitty.CropX;
        var srcHeight = kitty.CropHeight > 0
            ? Math.Min(kitty.CropHeight, data.Height - kitty.CropY)
            : data.Height - kitty.CropY;
        var displayHeightPx = kitty.Columns > 0
            ? srcHeight * ((kitty.Columns * _cellWidth) / Math.Max(1.0, srcWidth))
            : srcHeight;
        var clampedOffsetY = Math.Min(kitty.PixelOffsetY, Math.Max(0, (int)Math.Ceiling(_cellHeight) - 1));
        return (int)Math.Ceiling((clampedOffsetY + displayHeightPx) / _cellHeight);
    }

    private void RemoveKittyOverlays(
        bool activeBufferOnly,
        uint imageId = 0,
        uint placementId = 0,
        bool matchPlacementId = false)
    {
        var activeAlt = AlternateBufferActive;
        for (var index = _images.Count - 1; index >= 0; index--)
        {
            var image = _images[index];
            if (image.Kitty is not { } kitty)
            {
                continue;
            }

            if (activeBufferOnly && image.AlternateBuffer != activeAlt)
            {
                continue;
            }

            if (imageId != 0 && kitty.ImageId != imageId)
            {
                continue;
            }

            if (matchPlacementId && kitty.PlacementId != placementId)
            {
                continue;
            }

            ReleaseOverlayBytes(image);
            _images.RemoveAt(index);
        }
    }

    private uint _nextKittyImageIdValue;
    private uint NextKittyImageId()
    {
        do
        {
            _nextKittyImageIdValue = _nextKittyImageIdValue == uint.MaxValue ? 1 : _nextKittyImageIdValue + 1;
        }
        while (_kittyImages.ContainsKey(_nextKittyImageIdValue));

        return _nextKittyImageIdValue;
    }

    private void RespondKitty(uint imageId, string message, int quiet, bool isError, uint imageNumber = 0)
    {
        if ((isError ? quiet >= 2 : quiet >= 1) || ResponseReady is not { } handler)
        {
            return;
        }

        Span<byte> buffer = stackalloc byte[160];
        var written = imageNumber != 0
            ? Utf8.TryWrite(buffer, $"\u001b_Gi={imageId},I={imageNumber};{message}\u001b\\", out var lenWithNum)
                ? lenWithNum
                : -1
            : Utf8.TryWrite(buffer, $"\u001b_Gi={imageId};{message}\u001b\\", out var len)
                ? len
                : -1;
        if (written >= 0)
        {
            handler.Invoke(this, buffer[..written].ToArray());
            return;
        }

        Respond(imageNumber != 0
            ? $"\u001b_Gi={imageId},I={imageNumber};{message}\u001b\\"
            : $"\u001b_Gi={imageId};{message}\u001b\\");
    }

    private static TerminalImageDimension ParseInlineDimension(ReadOnlySpan<char> value)
    {
        if (value.SequenceEqual("auto"))
        {
            return TerminalImageDimension.Auto;
        }

        var kind = TerminalImageDimensionKind.Cells;
        if (value.EndsWith("px", StringComparison.Ordinal))
        {
            kind = TerminalImageDimensionKind.Pixels;
            value = value[..^2];
        }
        else if (value.EndsWith("%", StringComparison.Ordinal))
        {
            kind = TerminalImageDimensionKind.Percent;
            value = value[..^1];
        }

        var maximum = kind == TerminalImageDimensionKind.Percent
            ? 100
            : TerminalImageLimits.MaximumPixelDimension;
        return double.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
               double.IsFinite(number) &&
               number >= 0 &&
               number <= maximum
            ? new TerminalImageDimension(kind, number)
            : TerminalImageDimension.Auto;
    }

    private void AddImage(TerminalImageOverlay image)
    {
        var singleImageBytes = ImageByteSize(image);
        if (singleImageBytes > TerminalImageLimits.MaximumRetainedImageBytes)
        {
            return;
        }

        while (_images.Count > 0)
        {
            var incrementalBytes = IncrementalImageByteSize(image);
            if (_images.Count < TerminalImageLimits.MaximumRetainedImages &&
                _retainedImageBytes + incrementalBytes <= TerminalImageLimits.MaximumRetainedImageBytes)
            {
                break;
            }

            var removed = _images[0];
            ReleaseOverlayBytes(removed);
            _images.RemoveAt(0);
        }

        var addedBytes = IncrementalImageByteSize(image);
        if (image.Kitty is { Data: var kittyData })
        {
            kittyData.OverlayReferenceCount++;
        }

        _images.Add(image);
        _retainedImageBytes += addedBytes;
        _lastPrunedPrimaryLayoutVersion = -1;
        _lastPrunedAlternateLayoutVersion = -1;
        ImageAdded?.Invoke(this, image);
    }

    private IReadOnlyList<TerminalImageAnchor>? ExtractBufferAnchors(bool alternateBuffer)
    {
        var count = 0;
        for (var i = 0; i < _images.Count; i++)
        {
            if (_images[i].AlternateBuffer == alternateBuffer)
            {
                count++;
            }
        }

        if (count == 0)
        {
            return null;
        }

        var anchors = new TerminalImageAnchor[count];
        var writeIndex = 0;
        for (var i = 0; i < _images.Count; i++)
        {
            var image = _images[i];
            if (image.AlternateBuffer == alternateBuffer)
            {
                anchors[writeIndex++] = image.LogicalAnchor;
            }
        }

        return anchors;
    }

    private static long IncrementalImageByteSize(TerminalImageOverlay image) =>
        image.Kitty is { Data: var kittyData }
            ? (kittyData.OverlayReferenceCount == 0 ? kittyData.EstimatedByteSize : 0)
            : ImageByteSize(image);

    private void ReleaseOverlayBytes(TerminalImageOverlay image)
    {
        if (image.Kitty is { Data: var kittyData })
        {
            if (kittyData.OverlayReferenceCount > 0)
            {
                kittyData.OverlayReferenceCount--;
                if (kittyData.OverlayReferenceCount == 0)
                {
                    _retainedImageBytes -= kittyData.EstimatedByteSize;
                }
            }

            return;
        }

        _retainedImageBytes -= ImageByteSize(image);
    }

    private TerminalImageOverlay[] CreateSnapshotImages(bool includeHistory)
    {
        if (_images.Count == 0)
        {
            return [];
        }

        var result = new TerminalImageOverlay[_images.Count];
        for (var i = 0; i < _images.Count; i++)
        {
            var image = _images[i];
            var buffer = image.AlternateBuffer ? _alternate : _primary;
            var firstRow = includeHistory ? 0 : buffer.ViewportStart - buffer.ScrollOffset;
            result[i] = firstRow == 0
                ? image
                : image with { AnchorRow = image.AnchorRow - firstRow };
        }

        return result;
    }

    private void PruneEvictedImages()
    {
        if (_images.Count == 0)
        {
            return;
        }

        var primaryVersion = _primary.ImageAnchorLayoutVersion;
        var alternateVersion = _alternate.ImageAnchorLayoutVersion;
        if (_lastPrunedPrimaryLayoutVersion == primaryVersion &&
            _lastPrunedAlternateLayoutVersion == alternateVersion)
        {
            return;
        }

        for (var index = _images.Count - 1; index >= 0; index--)
        {
            var image = _images[index];
            var buffer = image.AlternateBuffer ? _alternate : _primary;
            if (buffer.TryResolveImageAnchor(
                    image.LogicalAnchor,
                    out var absoluteRow,
                    out var column))
            {
                if (image.AnchorRow != absoluteRow || image.AnchorColumn != column)
                {
                    _images[index] = image with
                    {
                        AnchorRow = absoluteRow,
                        AnchorColumn = column,
                    };
                }
                continue;
            }

            ReleaseOverlayBytes(image);
            _images.RemoveAt(index);
        }

        _lastPrunedPrimaryLayoutVersion = primaryVersion;
        _lastPrunedAlternateLayoutVersion = alternateVersion;
    }

    private static long ImageByteSize(TerminalImageOverlay image) =>
        image.Sixel?.EstimatedByteSize ??
        image.InlineImage?.EstimatedByteSize ??
        image.Kitty?.Data.EstimatedByteSize ??
        0;

    private void ReportDiagnostic(string code, string message) =>
        Diagnostic?.Invoke(this, new TerminalEngineDiagnostic(code, message));

    private void DispatchClipboard(ReadOnlySpan<char> data)
    {
        var separator = data.IndexOf(';');
        if (separator < 0)
        {
            return;
        }

        var payload = data[(separator + 1)..];
        if (payload.SequenceEqual("?"))
        {
            RespondOsc("52;c;");
            return;
        }

        if (!AllowClipboardWrite)
        {
            return;
        }

        const int maximumEncodedLength = (1024 * 1024 * 4 / 3) + 4;
        if (payload.Length > maximumEncodedLength)
        {
            return;
        }

        if (!IsStrictBase64(payload))
        {
            return;
        }

        string text;
        try
        {
            var bytes = Convert.FromBase64String(payload.ToString());
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes);
        }
        catch (FormatException)
        {
            return;
        }
        catch (DecoderFallbackException)
        {
            return;
        }

        ClipboardWriteRequested?.Invoke(this, text);
    }

    private static void DispatchConEmuProgress(ReadOnlySpan<char> data)
    {
        // OSC 9;4;st[;pr] — ConEmu/WT progress. Accept and ignore so it is
        // not shown as a toast. st=0 hide, 1 value, 2 error, 3 indeterminate, 4 paused.
        _ = data;
    }

    private void DispatchWindowsNotification(ReadOnlySpan<char> data)
    {
        if (data.StartsWith("9;"))
        {
            WorkingDirectory = data[2..].ToString();
            WorkingDirectoryChanged?.Invoke(this, WorkingDirectory);
            return;
        }

        if (AllowNotifications && !data.IsEmpty)
        {
            NotificationRequested?.Invoke(this, new TerminalNotification(null, data.ToString()));
        }
    }

    private void DispatchRxvtNotification(ReadOnlySpan<char> data)
    {
        if (!AllowNotifications || !data.StartsWith("notify;"))
        {
            return;
        }

        var content = data[7..];
        var separator = content.IndexOf(';');
        if (separator < 0)
        {
            return;
        }

        var title = content[..separator].ToString();
        var body = content[(separator + 1)..].ToString();
        NotificationRequested?.Invoke(this, new TerminalNotification(title, body));
    }

    private static bool IsStrictBase64(ReadOnlySpan<char> payload)
    {
        if (payload.IsEmpty)
        {
            return true;
        }

        if (payload.Length % 4 != 0)
        {
            return false;
        }

        var padding = 0;
        for (var index = 0; index < payload.Length; index++)
        {
            var value = payload[index];
            if (value == '=')
            {
                padding++;
                if (index < payload.Length - 2 || padding > 2)
                {
                    return false;
                }
            }
            else if (padding > 0 ||
                     !(value is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/'))
            {
                return false;
            }
        }

        return true;
    }

    private void DispatchShellIntegration(ReadOnlySpan<char> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        switch (data[0])
        {
            case 'A':
                if (_programStatus.BeginPrompt())
                {
                    ProgramStatusChanged?.Invoke(this, ProgramStatus);
                }
                Buffer.StartPrompt();
                break;
            case 'B':
                Buffer.StartCommand();
                break;
            case 'C':
                Buffer.StartOutput();
                break;
            case 'D':
                uint? exitCode = null;
                if (data.Length >= 2 && data[1] == ';')
                {
                    exitCode = uint.TryParse(
                        data[2..],
                        System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out var parsed)
                        ? parsed
                        : uint.MaxValue;
                }

                Buffer.EndCommand(exitCode);
                break;
            default:
                return;
        }

        ShellIntegrationChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void DispatchCsi(
        char final,
        ReadOnlySpan<int> parameters,
        ReadOnlySpan<bool> subparameters,
        byte intermediate,
        byte privateMarker)
    {
        // Nearly every sequence has neither a private marker nor an intermediate,
        // and none of the special cases below handles one of those.
        if ((privateMarker | intermediate) == 0)
        {
            DispatchPlainCsi(final, parameters, subparameters);
            return;
        }

        if (intermediate == 0 && final == 'u' && DispatchKittyKeyboard(parameters, privateMarker))
        {
            return;
        }

        if (intermediate == 0 && final == 'm' && DispatchModifyOtherKeys(parameters, privateMarker))
        {
            return;
        }

        if (privateMarker == 0 && intermediate == (byte)'*' && final == 'z')
        {
            InvokeMacro(Param(parameters, 0, 0));
            return;
        }

        bool DispatchKittyKeyboard(ReadOnlySpan<int> parameters, byte privateMarker)
        {
            if (!_allowKittyKeyboard)
            {
                if (privateMarker == (byte)'?')
                {
                    ResponseReady?.Invoke(this, (byte[])KittyKeyboardQueryResponses[0].Clone());
                }

                return privateMarker is (byte)'?' or (byte)'>' or (byte)'<' or (byte)'=';
            }

            const KittyKeyboardFlags supported =
                KittyKeyboardFlags.DisambiguateEscapeCodes |
                KittyKeyboardFlags.ReportEventTypes |
                KittyKeyboardFlags.ReportAllKeysAsEscapeCodes |
                KittyKeyboardFlags.ReportAssociatedText;
            switch (privateMarker)
            {
                case (byte)'?':
                    var flagIndex = (int)ActiveKittyKeyboardFlags;
                    if ((uint)flagIndex < (uint)KittyKeyboardQueryResponses.Length)
                    {
                        ResponseReady?.Invoke(this, (byte[])KittyKeyboardQueryResponses[flagIndex].Clone());
                    }
                    else
                    {
                        Respond($"\u001b[?{flagIndex}u");
                    }

                    return true;
                case (byte)'>':
                    var pushStack = ActiveKittyKeyboardStack;
                    if (pushStack.Count == 16)
                    {
                        pushStack.RemoveAt(0);
                    }

                    pushStack.Add(ActiveKittyKeyboardFlags);
                    ActiveKittyKeyboardFlags = (KittyKeyboardFlags)Param(parameters, 0, 0) & supported;
                    return true;
                case (byte)'<':
                    var popStack = ActiveKittyKeyboardStack;
                    var count = Math.Max(1, Param(parameters, 0, 1));
                    if (count > popStack.Count)
                    {
                        popStack.Clear();
                        ActiveKittyKeyboardFlags = KittyKeyboardFlags.None;
                    }
                    else
                    {
                        var newCount = popStack.Count - count;
                        ActiveKittyKeyboardFlags = popStack[newCount];
                        popStack.RemoveRange(newCount, count);
                    }

                    return true;
                case (byte)'=':
                    var flags = (KittyKeyboardFlags)Param(parameters, 0, 0) & supported;
                    switch (Param(parameters, 1, 1))
                    {
                        case 1:
                            ActiveKittyKeyboardFlags = flags;
                            break;
                        case 2:
                            ActiveKittyKeyboardFlags |= flags;
                            break;
                        case 3:
                            ActiveKittyKeyboardFlags &= ~flags;
                            break;
                    }

                    return true;
                default:
                    return false;
            }
        }

        bool DispatchModifyOtherKeys(ReadOnlySpan<int> parameters, byte privateMarker)
        {
            if (privateMarker == (byte)'?' && Param(parameters, 0, -1) == 4)
            {
                Respond($"\u001b[>4;{_modifyOtherKeys}m");
                return true;
            }

            if (privateMarker == (byte)'>' && Param(parameters, 0, -1) == 4)
            {
                _modifyOtherKeys = Math.Clamp(Param(parameters, 1, 0), 0, 2);
                return true;
            }

            return false;
        }

        if (privateMarker == 0 && intermediate == (byte)'$' && final == 'u')
        {
            ReportTerminalState(parameters);
            return;
        }

        if (privateMarker == 0 && intermediate == (byte)'$' && final == 'w')
        {
            ReportPresentationState(parameters);
            return;
        }

        if (privateMarker == (byte)'?' && intermediate == 0 && final is 'J' or 'K')
        {
            if (final == 'J')
            {
                Buffer.SelectiveEraseInDisplay(Param(parameters, 0, 0));
            }
            else
            {
                Buffer.SelectiveEraseInLine(Param(parameters, 0, 0));
            }

            return;
        }

        if (privateMarker == 0 && intermediate == (byte)'$' && DispatchRectangularOperation(final, parameters))
        {
            return;
        }

        if (privateMarker == 0 && intermediate == (byte)'*')
        {
            if (final == 'x')
            {
                _rectangularAttributeExtent = Param(parameters, 0, 0) == 2;
                return;
            }

            if (final == 'y')
            {
                ReportRectangleChecksum(parameters);
                return;
            }
        }

        if (privateMarker == 0 && intermediate == (byte)'"' && final == 'q')
        {
            Buffer.CurrentProtection = Param(parameters, 0, 0) == 1;
            return;
        }

        if (intermediate == (byte)'$' && final == 'p')
        {
            ReportMode(Param(parameters, 0, 0), privateMarker == (byte)'?');
            return;
        }

        if (privateMarker == 0 && intermediate == (byte)' ')
        {
            switch (final)
            {
                case 'q':
                    SetCursorStyle(Param(parameters, 0, 0));
                    return;
                case '@':
                    Buffer.ShiftColumns(-Count(parameters));
                    return;
                case 'A':
                    Buffer.ShiftColumns(Count(parameters));
                    return;
            }
        }

        if (privateMarker == 0 && intermediate == (byte)'!' && final == 'p')
        {
            SoftReset();
            return;
        }

        if (privateMarker == (byte)'?' && final is 'h' or 'l')
        {
            DispatchPrivateModes(final == 'h', parameters);
            return;
        }

        if (privateMarker == (byte)'?' && final == 'n')
        {
            var mode = Param(parameters, 0, 0);
            if (mode == 62)
            {
                Respond($"\u001b[{(VtResourceLimits.MaximumMacroBytes - _macroBytes) / 16}*{{");
            }
            else if (mode == 63)
            {
                RespondDcs($"{Math.Clamp(Param(parameters, 1, 0), 0, 65535)}!~{MacroChecksum():X4}");
            }
            else
            {
                DeviceStatus(mode, privateReport: true);
            }

            return;
        }

        if (privateMarker == (byte)'>' && final == 'q')
        {
            RespondDcs(">|{Devolutions.Terminal}");
            return;
        }

        if (final == 'c' && privateMarker == (byte)'>')
        {
            Respond("\u001b[>0;10;1c");
            return;
        }

        if (privateMarker == (byte)'?' && intermediate == 0 && final == 'S')
        {
            DispatchXtsmGraphics(parameters);
            return;
        }

        if (privateMarker != 0)
        {
            return;
        }

        DispatchPlainCsi(final, parameters, subparameters);
    }

    private void DispatchXtsmGraphics(ReadOnlySpan<int> parameters)
    {
        if (ResponseReady is not { } handler)
        {
            return;
        }

        var item = Param(parameters, 0, 0);
        var action = Param(parameters, 1, 0);
        Span<byte> buffer = stackalloc byte[48];
        int written;
        switch (item)
        {
            case 1:
                written = action is >= 1 and <= 4
                    ? CopyLiteral("\u001b[?1;0;256S"u8, buffer)
                    : CopyLiteral("\u001b[?1;2S"u8, buffer);
                break;
            case 2:
                if (action is >= 1 and <= 3)
                {
                    var width = Math.Clamp((int)Math.Round(_cellWidth * Columns), 1, TerminalImageLimits.MaximumPixelDimension);
                    var height = Math.Clamp((int)Math.Round(_cellHeight * Rows), 1, TerminalImageLimits.MaximumPixelDimension);
                    Utf8.TryWrite(buffer, $"\u001b[?2;0;{width};{height}S", out written);
                }
                else if (action == 4)
                {
                    Utf8.TryWrite(buffer, $"\u001b[?2;0;{TerminalImageLimits.MaximumPixelDimension};{TerminalImageLimits.MaximumPixelDimension}S", out written);
                }
                else
                {
                    written = CopyLiteral("\u001b[?2;2S"u8, buffer);
                }

                break;
            default:
                Utf8.TryWrite(buffer, $"\u001b[?{Math.Max(0, item)};1S", out written);
                break;
        }

        handler.Invoke(this, buffer[..written].ToArray());

        static int CopyLiteral(ReadOnlySpan<byte> literal, Span<byte> destination)
        {
            literal.CopyTo(destination);
            return literal.Length;
        }
    }

    // The sequences without a private marker. The ones with an intermediate that
    // DispatchCsi does not handle land here too, as they always have.
    private void DispatchPlainCsi(char final, ReadOnlySpan<int> parameters, ReadOnlySpan<bool> subparameters)
    {
        switch (final)
        {
            case 'A':
                Buffer.MoveCursor(0, -Count(parameters), respectMargins: true);
                break;
            case 'B':
            case 'e':
                Buffer.MoveCursor(0, Count(parameters), respectMargins: true);
                break;
            case 'C':
            case 'a':
                Buffer.MoveCursor(Count(parameters), 0);
                break;
            case 'D':
                Buffer.MoveCursor(-Count(parameters), 0);
                break;
            case 'E':
                Buffer.MoveCursor(0, Count(parameters), respectMargins: true);
                Buffer.CarriageReturn();
                break;
            case 'F':
                Buffer.MoveCursor(0, -Count(parameters), respectMargins: true);
                Buffer.CarriageReturn();
                break;
            case 'G':
            case '`':
                Buffer.SetCursor(Buffer.CursorY, OneBased(parameters, 0), relativeToOrigin: false);
                break;
            case 'H':
            case 'f':
                Buffer.SetCursor(OneBased(parameters, 0), OneBased(parameters, 1));
                break;
            case 'I':
                Buffer.Tab(Count(parameters));
                break;
            case 'J':
                var eraseMode = Param(parameters, 0, 0);
                Buffer.EraseInDisplay(eraseMode);
                RemoveErasedDisplayImages(eraseMode);
                break;
            case 'K':
                Buffer.EraseInLine(Param(parameters, 0, 0));
                break;
            case 'L':
                Buffer.InsertLines(Count(parameters));
                break;
            case 'M':
                Buffer.DeleteLines(Count(parameters));
                break;
            case 'P':
                Buffer.DeleteCharacters(Count(parameters));
                break;
            case 'S':
                Buffer.ScrollUp(Count(parameters));
                break;
            case 'T':
                Buffer.ScrollDown(Count(parameters));
                break;
            case 'X':
                Buffer.EraseCharacters(Count(parameters));
                break;
            case 'Z':
                Buffer.BackTab(Count(parameters));
                break;
            case '@':
                Buffer.InsertCharacters(Count(parameters));
                break;
            case 'b':
                RepeatLastCharacter(Count(parameters));
                break;
            case 'c':
                if (Param(parameters, 0, 0) == 0)
                {
                    Respond("\u001b[?61;4;6;7;14;21;22;23;24;28;32;42c");
                }

                break;
            case 'd':
                // SetCursor re-applies the origin-mode left margin to the column,
                // so pass the current column relative to it.
                Buffer.SetCursor(
                    OneBased(parameters, 0),
                    Buffer.OriginMode ? Buffer.CursorX - Buffer.LeftBound : Buffer.CursorX);
                break;
            case 'g':
                Buffer.ClearTabStop(Param(parameters, 0, 0) == 3);
                break;
            case 'h':
            case 'l':
                DispatchAnsiModes(final == 'h', parameters);
                break;
            case 'm':
                ApplySgr(parameters, subparameters);
                break;
            case 'n':
                DeviceStatus(Param(parameters, 0, 0), privateReport: false);
                break;
            case 'r':
                Buffer.SetScrollRegion(
                    OneBased(parameters, 0),
                    Math.Max(1, Param(parameters, 1, Buffer.Rows)) - 1);
                break;
            case 's':
                if (Buffer.LeftRightMargins)
                {
                    Buffer.SetLeftRightMargins(
                        OneBased(parameters, 0),
                        Math.Max(1, Param(parameters, 1, Buffer.Columns)) - 1);
                }
                else
                {
                    Buffer.SaveCursor();
                }

                break;
            case 't':
                DispatchWindowOps(parameters);
                break;
            case 'u':
                Buffer.RestoreCursor();
                _sgr = Buffer.CurrentAttributes;
                break;
        }
    }

    private bool DispatchRectangularOperation(char final, ReadOnlySpan<int> parameters)
    {
        var top = RectangleStart(parameters, 0, row: true);
        var left = RectangleStart(parameters, 1, row: false);
        var bottom = RectangleEnd(parameters, 2, row: true);
        var right = RectangleEnd(parameters, 3, row: false);
        switch (final)
        {
            case 'r':
                ReadOnlySpan<int> changeAttributes = parameters.Length > 4 ? parameters[4..] : [];
                Buffer.ChangeAttributesRectangle(
                    top,
                    left,
                    bottom,
                    right,
                    changeAttributes,
                    reverse: false,
                    rectangular: _rectangularAttributeExtent);
                return true;
            case 't':
                ReadOnlySpan<int> reverseAttributes = parameters.Length > 4 ? parameters[4..] : [];
                Buffer.ChangeAttributesRectangle(
                    top,
                    left,
                    bottom,
                    right,
                    reverseAttributes,
                    reverse: true,
                    rectangular: _rectangularAttributeExtent);
                return true;
            case 'v':
                if (Param(parameters, 4, 1) is 0 or 1 && Param(parameters, 7, 1) is 0 or 1)
                {
                    Buffer.CopyRectangle(
                        top,
                        left,
                        bottom,
                        right,
                        OneBased(parameters, 5),
                        OneBased(parameters, 6));
                }

                return true;
            case 'x':
                var character = Param(parameters, 0, 32);
                if (character is >= 32 and <= 126 or >= 160 and <= 255)
                {
                    Buffer.FillRectangle(
                        new Rune(character),
                        RectangleStart(parameters, 1, row: true),
                        RectangleStart(parameters, 2, row: false),
                        RectangleEnd(parameters, 3, row: true),
                        RectangleEnd(parameters, 4, row: false));
                }

                return true;
            case 'z':
                Buffer.EraseRectangle(top, left, bottom, right, selective: false);
                return true;
            case '{':
                Buffer.EraseRectangle(top, left, bottom, right, selective: true);
                return true;
            default:
                return false;
        }
    }

    private void ReportRectangleChecksum(ReadOnlySpan<int> parameters)
    {
        var identifier = Math.Clamp(Param(parameters, 0, 0), 0, 65535);
        var page = Param(parameters, 1, 1);
        if (page is not (0 or 1))
        {
            return;
        }

        var checksum = page == 0
            ? (ushort)0
            : Buffer.ChecksumRectangle(
                OneBased(parameters, 2),
                OneBased(parameters, 3),
                OneBased(parameters, 4),
                OneBased(parameters, 5));
        RespondDcs($"{identifier}!~{checksum:X4}");
    }

    private void DispatchAnsiModes(bool enable, ReadOnlySpan<int> parameters)
    {
        for (var i = 0; i < parameters.Length; i++)
        {
            switch (Param(parameters, i, 0))
            {
                case 4:
                    InsertMode = enable;
                    break;
                case 20:
                    NewLineMode = enable;
                    break;
            }
        }
    }

    private void DispatchPrivateModes(bool enable, ReadOnlySpan<int> parameters)
    {
        for (var i = 0; i < parameters.Length; i++)
        {
            var mode = Param(parameters, i, 0);
            switch (mode)
            {
                case 1:
                    ApplicationCursorKeys = enable;
                    break;
                case 2:
                    if (!enable)
                    {
                        AnsiMode = false;
                        _vt52Graphics = false;
                    }

                    break;
                case 5:
                    ReverseVideo = enable;
                    break;
                case 6:
                    Buffer.OriginMode = enable;
                    Buffer.SetCursor(0, 0);
                    break;
                case 7:
                    AutoWrap = enable;
                    Buffer.WrapPending = false;
                    break;
                case 45:
                    Buffer.ReverseWraparound = enable;
                    break;
                case 66:
                    ApplicationKeypad = enable;
                    break;
                case 12:
                    CursorBlinking = enable;
                    break;
                case 25:
                    CursorVisible = enable;
                    break;
                case 69:
                    Buffer.LeftRightMargins = enable;
                    if (!enable)
                    {
                        Buffer.SetLeftRightMargins(0, Buffer.Columns - 1);
                    }

                    break;
                case 47:
                    SetAlternateBuffer(enable, clearOnEnter: false, saveCursor: false);
                    break;
                case 80:
                    _sixelDisplayMode = enable;
                    break;
                case 1000:
                case 1002:
                case 1003:
                    var requestedMouseMode = mode switch
                    {
                        1002 => TerminalMouseTrackingMode.ButtonEvent,
                        1003 => TerminalMouseTrackingMode.AllMotion,
                        _ => TerminalMouseTrackingMode.Button,
                    };
                    if (enable)
                    {
                        MouseTrackingMode = requestedMouseMode;
                    }
                    else if (MouseTrackingMode == requestedMouseMode)
                    {
                        MouseTrackingMode = TerminalMouseTrackingMode.None;
                    }

                    MouseTracking = MouseTrackingMode != TerminalMouseTrackingMode.None;
                    break;
                case 1004:
                    FocusTracking = enable;
                    break;
                case 1006:
                    SgrMouse = enable;
                    break;
                case 1047:
                    SetAlternateBuffer(enable, clearOnEnter: true, saveCursor: false);
                    break;
                case 1048:
                    if (enable)
                    {
                        Buffer.SaveCursor();
                    }
                    else
                    {
                        Buffer.RestoreCursor();
                        _sgr = Buffer.CurrentAttributes;
                    }

                    break;
                case 1049:
                    SetAlternateBuffer(enable, clearOnEnter: true, saveCursor: true);
                    break;
                case 1007:
                    _alternateScroll = enable;
                    break;
                case 1070:
                    _sixelPrivateColorRegisters = enable;
                    break;
                case 8452:
                    _sixelScrollingLeavesCursorRight = enable;
                    break;
                case 2004:
                    BracketedPaste = enable;
                    break;
                case 2048:
                    _inBandResize = enable;
                    break;
                case 2026:
                    if (enable)
                    {
                        _synchronizedOutputDepth = Math.Min(_synchronizedOutputDepth + 1, 16);
                    }
                    else if (_synchronizedOutputDepth > 0)
                    {
                        _synchronizedOutputDepth--;
                        if (_synchronizedOutputDepth == 0)
                        {
                            Invalidated?.Invoke(this, EventArgs.Empty);
                        }
                    }

                    break;
                case 9001:
                    _win32InputMode = enable;
                    break;
            }
        }
    }

    private void SetAlternateBuffer(bool enable, bool clearOnEnter, bool saveCursor)
    {
        if (enable)
        {
            if (saveCursor)
            {
                _primary.SaveCursor();
            }

            _active = _alternate;
            if (clearOnEnter)
            {
                _alternate.Reset(keepHistory: false);
                _alternateKittyKeyboardFlags = KittyKeyboardFlags.None;
                _alternateKittyKeyboardStack.Clear();
                RemoveImages(alternateBuffer: true);
            }

            _alternate.CurrentAttributes = _sgr;
        }
        else
        {
            _active = _primary;
            if (saveCursor)
            {
                _primary.RestoreCursor();
                _sgr = _primary.CurrentAttributes;
            }
            else
            {
                // SGR state is global; keep the primary buffer in sync with it.
                _primary.CurrentAttributes = _sgr;
            }
        }
    }

    private void RemoveImages(bool alternateBuffer)
    {
        for (var index = _images.Count - 1; index >= 0; index--)
        {
            if (_images[index].AlternateBuffer != alternateBuffer)
            {
                continue;
            }

            var image = _images[index];
            ReleaseOverlayBytes(image);
            _images.RemoveAt(index);
        }

        ReapUnplacedKittyImages(onlyCreatedOnAlternateBuffer: alternateBuffer);
    }

    private void RemoveErasedDisplayImages(int eraseMode)
    {
        if (_images.Count == 0)
        {
            return;
        }

        PruneEvictedImages();
        if (eraseMode is not (0 or 1 or 2))
        {
            return;
        }

        var activeAlt = AlternateBufferActive;
        var viewportStart = Buffer.ViewportStart;
        var rows = Buffer.Rows;
        var cursorX = Buffer.CursorX;
        var cursorY = Buffer.CursorY;
        for (var index = _images.Count - 1; index >= 0; index--)
        {
            var image = _images[index];
            if (image.AlternateBuffer != activeAlt)
            {
                continue;
            }

            var viewportRow = image.AnchorRow - viewportStart;
            if (viewportRow < 0 || viewportRow >= rows)
            {
                continue;
            }

            var shouldRemove = eraseMode switch
            {
                2 => true,
                1 => viewportRow < cursorY || (viewportRow == cursorY && image.AnchorColumn <= cursorX),
                _ => viewportRow > cursorY || (viewportRow == cursorY && image.AnchorColumn >= cursorX),
            };
            if (!shouldRemove)
            {
                continue;
            }

            ReleaseOverlayBytes(image);
            _images.RemoveAt(index);
        }
    }

    private void RepeatLastCharacter(int count)
    {
        if (!_hasLastPrintedRune)
        {
            return;
        }

        for (var i = 0; i < count; i++)
        {
            ((IVtDispatch)this).Print(_lastPrintedRune);
        }
    }

    private void ApplySgr(ReadOnlySpan<int> parameters, ReadOnlySpan<bool> subparameters = default)
    {
        if (parameters.Length == 0)
        {
            _sgr = CellAttributes.Default;
            Buffer.CurrentAttributes = _sgr;
            return;
        }

        for (var i = 0; i < parameters.Length; i++)
        {
            if ((uint)i < (uint)subparameters.Length && subparameters[i])
            {
                continue;
            }

            var value = Param(parameters, i, 0);
            switch (value)
            {
                case 0:
                    _sgr = CellAttributes.Default;
                    break;
                case 1:
                    _sgr.Flags = (_sgr.Flags | CellFlags.Bold) & ~CellFlags.Faint;
                    break;
                case 2:
                    _sgr.Flags |= CellFlags.Faint;
                    break;
                case 3:
                    _sgr.Flags |= CellFlags.Italic;
                    break;
                case 4:
                    ApplyUnderlineStyle(NextSubparameter(parameters, subparameters, i, 1));
                    break;
                case 21:
                    SetUnderlineFlags(CellFlags.DoubleUnderline);
                    break;
                case 5:
                case 6:
                    _sgr.Flags |= CellFlags.Blink;
                    break;
                case 7:
                    _sgr.Flags |= CellFlags.Inverse;
                    break;
                case 8:
                    _sgr.Flags |= CellFlags.Invisible;
                    break;
                case 9:
                    _sgr.Flags |= CellFlags.Strikethrough;
                    break;
                case 22:
                    _sgr.Flags &= ~(CellFlags.Bold | CellFlags.Faint);
                    break;
                case 23:
                    _sgr.Flags &= ~CellFlags.Italic;
                    break;
                case 24:
                    _sgr.Flags &= ~UnderlineFlags;
                    break;
                case 53:
                    _sgr.Flags |= CellFlags.Overline;
                    break;
                case 55:
                    _sgr.Flags &= ~CellFlags.Overline;
                    break;
                case 25:
                    _sgr.Flags &= ~CellFlags.Blink;
                    break;
                case 27:
                    _sgr.Flags &= ~CellFlags.Inverse;
                    break;
                case 28:
                    _sgr.Flags &= ~CellFlags.Invisible;
                    break;
                case 29:
                    _sgr.Flags &= ~CellFlags.Strikethrough;
                    break;
                case 38:
                case 48:
                    i = ApplyExtendedColor(parameters, i, value == 38);
                    break;
                case 58:
                    // Underline colour is not rendered, but its colour operands must
                    // still be consumed so "58;2;r;g;b" isn't applied as other SGRs.
                    i = ApplyExtendedColor(parameters, i, foreground: null);
                    break;
                case 39:
                    _sgr.Foreground = TermColor.Default;
                    break;
                case 49:
                    _sgr.Background = TermColor.Default;
                    break;
                case >= 30 and <= 37:
                    _sgr.Foreground = TermColor.FromIndex(value - 30);
                    break;
                case >= 40 and <= 47:
                    _sgr.Background = TermColor.FromIndex(value - 40);
                    break;
                case >= 90 and <= 97:
                    _sgr.Foreground = TermColor.FromIndex(value - 90 + 8);
                    break;
                case >= 100 and <= 107:
                    _sgr.Background = TermColor.FromIndex(value - 100 + 8);
                    break;
            }
        }

        Buffer.CurrentAttributes = _sgr;
    }

    private const CellFlags UnderlineFlags =
        CellFlags.Underline | CellFlags.DoubleUnderline | CellFlags.CurlyUnderline;

    private void ApplyUnderlineStyle(int style)
    {
        switch (style)
        {
            case 0:
                _sgr.Flags &= ~UnderlineFlags;
                break;
            case 2:
                SetUnderlineFlags(CellFlags.DoubleUnderline);
                break;
            case 3:
            case 4:
            case 5:
                SetUnderlineFlags(CellFlags.CurlyUnderline);
                break;
            default:
                SetUnderlineFlags(CellFlags.Underline);
                break;
        }
    }

    private void SetUnderlineFlags(CellFlags style)
    {
        _sgr.Flags = (_sgr.Flags & ~UnderlineFlags) | style;
    }

    private static int NextSubparameter(
        ReadOnlySpan<int> parameters,
        ReadOnlySpan<bool> subparameters,
        int index,
        int fallback)
    {
        var next = index + 1;
        return (uint)next < (uint)parameters.Length &&
               (uint)next < (uint)subparameters.Length &&
               subparameters[next]
            ? Param(parameters, next, fallback)
            : fallback;
    }

    private int ApplyExtendedColor(ReadOnlySpan<int> parameters, int index, bool? foreground)
    {
        var mode = Param(parameters, index + 1, 0);
        if (mode == 5 && index + 2 < parameters.Length)
        {
            SetSgrColor(TermColor.FromIndex(Param(parameters, index + 2, 0)), foreground);
            return index + 2;
        }

        if (mode == 2)
        {
            var component = index + 2;
            if (component < parameters.Length && parameters[component] < 0)
            {
                component++;
            }

            if (component + 2 < parameters.Length)
            {
                SetSgrColor(
                    TermColor.FromRgb(
                        ClampByte(Param(parameters, component, 0)),
                        ClampByte(Param(parameters, component + 1, 0)),
                        ClampByte(Param(parameters, component + 2, 0))),
                    foreground);
                return component + 2;
            }
        }

        return Math.Min(index + 1, parameters.Length - 1);
    }

    private void SetSgrColor(TermColor color, bool? foreground)
    {
        if (foreground == true)
        {
            _sgr.Foreground = color;
        }
        else if (foreground == false)
        {
            _sgr.Background = color;
        }
    }

    private void SoftReset()
    {
        CursorVisible = true;
        CursorBlinking = true;
        ApplicationCursorKeys = false;
        ApplicationKeypad = false;
        BracketedPaste = false;
        MouseTracking = false;
        MouseTrackingMode = TerminalMouseTrackingMode.None;
        SgrMouse = false;
        FocusTracking = false;
        AutoWrap = true;
        InsertMode = false;
        NewLineMode = false;
        ReverseVideo = false;
        AnsiMode = true;
        ResetAllKittyKeyboardState();
        _modifyOtherKeys = 0;
        _win32InputMode = false;
        _cursorStyle = 0;
        _synchronizedOutputDepth = 0;
        _alternateScroll = false;
        _inBandResize = false;
        _sixelDisplayMode = false;
        _sixelPrivateColorRegisters = false;
        _sixelScrollingLeavesCursorRight = false;
        ResetKittyChunkState();
        _vt52Graphics = false;
        _rectangularAttributeExtent = false;
        _sgr = CellAttributes.Default;
        Buffer.CurrentAttributes = _sgr;
        Buffer.CurrentProtection = false;
        Buffer.CurrentHyperlinkUri = null;
        Buffer.ResetViewMargins();
        Buffer.SavedCursorX = 0;
        Buffer.SavedCursorY = 0;
        Buffer.SavedAttributes = CellAttributes.Default;
        Buffer.SavedProtection = false;
        Array.Fill(_gsets, "B");
        _gl = 0;
        _gr = 2;
        _singleShift = -1;
        _hasLastPrintedRune = false;
        Invalidated?.Invoke(this, EventArgs.Empty);
    }

    private void SetCursorStyle(int style)
    {
        _cursorStyle = Math.Clamp(style, 0, 6);
        if (_cursorStyle is 1 or 3 or 5)
        {
            CursorBlinking = true;
        }
        else if (_cursorStyle is 2 or 4 or 6)
        {
            CursorBlinking = false;
        }
    }

    private void DispatchWindowOps(ReadOnlySpan<int> parameters)
    {
        var pixelWidth = Math.Max(1, (int)Math.Round(_cellWidth * Columns));
        var pixelHeight = Math.Max(1, (int)Math.Round(_cellHeight * Rows));
        var cellWidth = Math.Max(1, (int)Math.Round(_cellWidth));
        var cellHeight = Math.Max(1, (int)Math.Round(_cellHeight));
        switch (Param(parameters, 0, 0))
        {
            case 14:
                Respond($"\u001b[4;{pixelHeight};{pixelWidth}t");
                break;
            case 16:
                Respond($"\u001b[6;{cellHeight};{cellWidth}t");
                break;
            case 18:
                Respond($"\u001b[8;{Rows};{Columns}t");
                break;
            case 11:
                Respond("\u001b[1t");
                break;
            case 19:
                Respond($"\u001b[9;{Rows};{Columns}t");
                break;
            case 21:
                RespondOsc($"l{Title}");
                break;
            case 22:
                if (_titleStack.Count < 16)
                {
                    _titleStack.Push(Title);
                }

                break;
            case 23:
                if (_titleStack.TryPop(out var restored) && restored != Title)
                {
                    Title = restored;
                    TitleChanged?.Invoke(this, Title);
                }

                break;
        }
    }

    private void DeviceStatus(int mode, bool privateReport)
    {
        if (!privateReport && mode == 5)
        {
            Respond("\u001b[0n");
        }
        else if (mode == 6)
        {
            var row = Buffer.CursorY + 1;
            if (Buffer.OriginMode)
            {
                row -= Buffer.ScrollTop;
            }

            Respond($"\u001b[{(privateReport ? "?" : string.Empty)}{row};{Buffer.CursorX + 1}R");
        }
    }

    private void ReportMode(int mode, bool privateMode)
    {
        var state = GetModeState(mode, privateMode);
        Respond($"\u001b[{(privateMode ? "?" : string.Empty)}{mode};{state}$y");
    }

    private int GetModeState(int mode, bool privateMode)
    {
        if (!privateMode)
        {
            return mode switch
            {
                4 => InsertMode ? 1 : 2,
                20 => NewLineMode ? 1 : 2,
                _ => 0,
            };
        }

        return mode switch
        {
            1 => ApplicationCursorKeys ? 1 : 2,
            5 => ReverseVideo ? 1 : 2,
            6 => Buffer.OriginMode ? 1 : 2,
            7 => AutoWrap ? 1 : 2,
            45 => Buffer.ReverseWraparound ? 1 : 2,
            66 => ApplicationKeypad ? 1 : 2,
            12 => CursorBlinking ? 1 : 2,
            25 => CursorVisible ? 1 : 2,
            69 => Buffer.LeftRightMargins ? 1 : 2,
            80 => _sixelDisplayMode ? 1 : 2,
            47 or 1047 or 1049 => AlternateBufferActive ? 1 : 2,
            1000 => MouseTrackingMode == TerminalMouseTrackingMode.Button ? 1 : 2,
            1002 => MouseTrackingMode == TerminalMouseTrackingMode.ButtonEvent ? 1 : 2,
            1003 => MouseTrackingMode == TerminalMouseTrackingMode.AllMotion ? 1 : 2,
            1004 => FocusTracking ? 1 : 2,
            1006 => SgrMouse ? 1 : 2,
            1007 => _alternateScroll ? 1 : 2,
            1070 => _sixelPrivateColorRegisters ? 1 : 2,
            8452 => _sixelScrollingLeavesCursorRight ? 1 : 2,
            2004 => BracketedPaste ? 1 : 2,
            2026 => _synchronizedOutputDepth > 0 ? 1 : 2,
            2048 => _inBandResize ? 1 : 2,
            9001 => _win32InputMode ? 1 : 2,
            _ => 0,
        };
    }

    private void DispatchColorTable(ReadOnlySpan<char> data)
    {
        var parts = data.ToString().Split(';');
        for (var i = 0; i + 1 < parts.Length; i += 2)
        {
            if (!int.TryParse(parts[i], out var index) || (uint)index >= 256)
            {
                continue;
            }

            if (parts[i + 1] == "?")
            {
                RespondOsc($"4;{index};{ColorScheme.FormatXtermColor(_scheme.Resolve(index))}");
            }
            else if (ColorScheme.TryParseXtermColor(parts[i + 1], out var color))
            {
                _scheme = _scheme.WithColorTableEntry(index, color);
            }
        }
    }

    private void DispatchDynamicColors(int firstResource, ReadOnlySpan<char> data)
    {
        var colors = data.ToString().Split(';');
        for (var i = 0; i < colors.Length && firstResource + i <= 12; i++)
        {
            var resource = firstResource + i;
            if (colors[i] == "?")
            {
                RespondOsc($"{resource};{ColorScheme.FormatXtermColor(GetDynamicColor(resource))}");
            }
            else if (ColorScheme.TryParseXtermColor(colors[i], out var color))
            {
                _scheme = resource switch
                {
                    10 => _scheme.WithForeground(color),
                    11 => _scheme.WithBackground(color),
                    12 => _scheme.WithCursor(color),
                    _ => _scheme,
                };
            }
        }
    }

    private uint GetDynamicColor(int resource) => resource switch
    {
        10 => _scheme.Foreground,
        11 => _scheme.Background,
        12 => _scheme.Cursor,
        _ => 0,
    };

    private void ResetColorTable(ReadOnlySpan<char> data)
    {
        if (data.IsEmpty)
        {
            _scheme = _defaultScheme;
            return;
        }

        foreach (var part in data.ToString().Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(part, out var index) && (uint)index < 256)
            {
                _scheme = _scheme.WithColorTableEntry(index, _defaultScheme.Resolve(index));
            }
        }
    }

    private void DispatchHyperlink(ReadOnlySpan<char> data)
    {
        var separator = data.IndexOf(';');
        if (separator < 0)
        {
            Buffer.CurrentHyperlinkUri = null;
            return;
        }

        var uri = data[(separator + 1)..];
        Buffer.CurrentHyperlinkUri = uri.IsEmpty ? null : uri.ToString();
    }

    private void RespondOsc(string payload) => Respond($"\u001b]{payload}\u001b\\");

    private void RespondDcs(string payload) => Respond($"\u001bP{payload}\u001b\\");

    private void Respond(string text) => ResponseReady?.Invoke(this, Encoding.UTF8.GetBytes(text));

    private static int Count(ReadOnlySpan<int> parameters) => Math.Max(1, Param(parameters, 0, 1));

    private static int OneBased(ReadOnlySpan<int> parameters, int index) =>
        Math.Max(1, Param(parameters, index, 1)) - 1;

    private int RectangleStart(ReadOnlySpan<int> parameters, int index, bool row)
    {
        var value = Math.Max(1, Param(parameters, index, 1)) - 1;
        if (row && Buffer.OriginMode)
        {
            value += Buffer.ScrollTop;
        }

        var maximum = row
            ? (Buffer.OriginMode ? Buffer.ScrollBottom : Buffer.Rows - 1)
            : Buffer.Columns - 1;
        return Math.Clamp(value, 0, maximum);
    }

    private int RectangleEnd(ReadOnlySpan<int> parameters, int index, bool row)
    {
        var offset = row && Buffer.OriginMode ? Buffer.ScrollTop : 0;
        var maximum = row
            ? (Buffer.OriginMode ? Buffer.ScrollBottom : Buffer.Rows - 1)
            : Buffer.Columns - 1;
        var raw = Param(parameters, index, 0);
        return raw <= 0 ? maximum : Math.Clamp(offset + raw - 1, 0, maximum);
    }

    private static byte ClampByte(int value) => (byte)Math.Clamp(value, 0, 255);

    private static int Param(ReadOnlySpan<int> parameters, int index, int defaultValue)
    {
        if ((uint)index >= (uint)parameters.Length)
        {
            return defaultValue;
        }

        return parameters[index] < 0 ? defaultValue : parameters[index];
    }

    private static bool TryMapVt52Graphics(Rune rune, out Rune mapped)
    {
        var value = rune.Value switch
        {
            0x5F => 0x20,
            0x60 => 0x25C6,
            0x61 => 0x2592,
            0x62 => 0x2409,
            0x63 => 0x240C,
            0x64 => 0x240D,
            0x65 => 0x240A,
            0x66 => 0x00B0,
            0x67 => 0x00B1,
            0x68 => 0x2424,
            0x69 => 0x240B,
            0x6A => 0x2518,
            0x6B => 0x2510,
            0x6C => 0x250C,
            0x6D => 0x2514,
            0x6E => 0x253C,
            0x6F or 0x70 or 0x71 or 0x72 or 0x73 => 0x2500,
            0x74 => 0x251C,
            0x75 => 0x2524,
            0x76 => 0x2534,
            0x77 => 0x252C,
            0x78 => 0x2502,
            0x79 => 0x2264,
            0x7A => 0x2265,
            0x7B => 0x03C0,
            0x7C => 0x2260,
            0x7D => 0x00A3,
            0x7E => 0x00B7,
            _ => -1,
        };
        mapped = value >= 0 ? new Rune(value) : rune;
        return value >= 0;
    }
}
