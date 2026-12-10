using System.Buffers;
using System.Text;

namespace Ntilde.VT;

public partial class AnsiParser
{
    private enum OutputCoding { Automatic, Latin1, Utf8 }
    private OutputCoding _outputCoding;
    private readonly byte[] _outputTail = new byte[3];
    private int _outputTailLength;

    /// <summary>Whether the parser is decoding child output as single-byte Latin-1.</summary>
    public bool UsesLatin1OutputCoding => _outputCoding == OutputCoding.Latin1;

    /// <summary>Complete snapshots pair these held bytes with the parser and buffer at the same cut.</summary>
    public ReadOnlySpan<byte> PendingOutputBytes => _outputTail.AsSpan(0, _outputTailLength);

    /// <summary>Adopts the incomplete UTF-8 prefix for a new output stream position.</summary>
    public void RestoreOutputTail(ReadOnlySpan<byte> tail)
    {
        ValidateOutputTail(tail);
        tail.CopyTo(_outputTail);
        _outputTailLength = tail.Length;
    }

    internal static void ValidateOutputTail(ReadOnlySpan<byte> tail)
    {
        if (!tail.IsEmpty && (tail.Length > 3 || Rune.DecodeFromUtf8(tail, out _, out _) != OperationStatus.NeedMoreData))
            throw StateTransferValidation.Reject("output decoder tail", "expected an incomplete UTF-8 prefix");
    }

    /// <summary>Parses original terminal output, using UTF-8 unless legacy coding or a graphic shift applies.</summary>
    /// <returns>Whether a character or control was delivered to the parser.</returns>
    public bool ProcessBytes(ReadOnlySpan<byte> bytes) =>
        !bytes.IsEmpty && ProcessOutput(default, bytes, fromBytes: true);

    /// <summary>Observe the raw byte cut before each decision and the end of the processed chunk.</summary>
    public bool ProcessBytes(ReadOnlySpan<byte> bytes, Action<int, RecordedColumnResize?> record) =>
        !bytes.IsEmpty && ProcessOutput(default, bytes, fromBytes: true, record);

    /// <summary>
    /// Whether runs of printable ASCII go to the buffer straight from the output bytes (<see cref="TryWriteAsciiRun"/>).
    /// On except in the tests that compare the two paths.
    /// </summary>
    internal bool BulkAsciiWrite { get; set; } = true;

    /// <summary>The longest run <see cref="TryWriteAsciiRun"/> takes; a longer one goes through the text run.</summary>
    private const int MaxAsciiRun = 16 * 1024;

    private char[] _asciiRun = new char[1024];

    /// <summary>
    /// Writes the run of printable ASCII at the head of <paramref name="bytes"/> to the buffer and consumes it, when
    /// each of those bytes would otherwise have been read, mapped through an ASCII GL set unchanged, appended to the
    /// text run and flushed with it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The run is taken only when it is, start to end, what one <see cref="FlushText"/> would have written, and it
    /// goes to the buffer in one write as that flush does. It starts where the text run is empty (after a control, a
    /// sequence or the start of the chunk) and ends where the text run would be flushed: at a C0 control or DEL, or
    /// at the end of the chunk. The buffer does work once per write (it extends a clickable prompt through the rows
    /// the write covered), so text handed over in more or other pieces than the flush is not the same output.
    /// </para>
    /// <para>
    /// A run that ends at a byte outside ASCII is therefore left alone, whole: that byte may be a character that
    /// continues the text, and the flush then covers both. Such a character may also join the one before it in a
    /// grapheme cluster (a combining mark, a variation selector), which segmentation has to see together.
    /// </para>
    /// <para>
    /// The effects of <see cref="FlushText"/> are kept: a pending post-image newline swallow ends, and REP repeats the
    /// run's last character.
    /// </para>
    /// </remarks>
    private bool TryWriteAsciiRun(ref ReadOnlySpan<byte> bytes)
    {
        // The caller has checked that the parser is between sequences and that the first byte is printable ASCII.
        if (!BulkAsciiWrite || _textBuffer.Length != 0 || _outputTailLength != 0) return false;
        // With these, DEL is a control too (IsLatin1LeftGraphic is false), so every byte below 0x80 that ends the
        // run flushes the text.
        if (_singleShift != 0 || _buffer.Modes.IsVt52 || ResolveCharset(_gl) != Charset.Ascii) return false;

        int run = bytes.IndexOfAnyExceptInRange((byte)0x20, (byte)0x7E);
        if (run < 0) run = bytes.Length;
        else if (bytes[run] >= 0x80) return false;
        if (run > MaxAsciiRun) return false;

        _swallowNextNewline = false;
        // A field, not stackalloc: a cell-by-cell repaint makes a run of one character per SGR, and clearing a stack
        // buffer for each of those cost more than the run saved.
        if (run > _asciiRun.Length) _asciiRun = new char[Math.Min(MaxAsciiRun, Math.Max(run, _asciiRun.Length * 2))];
        Span<char> chars = _asciiRun.AsSpan(0, run);
        if (run <= 16)
        {
            for (int i = 0; i < run; i++) chars[i] = (char)bytes[i];
        }
        else
        {
            Encoding.Latin1.GetChars(bytes[..run], chars);
        }

        _buffer.WriteContent(chars);
        _lastGraphicChar = (char)bytes[run - 1];
        bytes = bytes[run..];
        return true;
    }

    private bool TryReadOutputByte(ref ReadOnlySpan<byte> bytes, ref char lowSurrogate, out char c, out bool rawGraphic)
    {
        rawGraphic = false;
        if (lowSurrogate != '\0')
        {
            c = lowSurrogate;
            lowSurrogate = '\0';
            return true;
        }

        c = default;
        if (bytes.IsEmpty) return false;
        if (_outputTailLength == 0 && (bytes[0] < 0x80 || UsesLatin1OutputCoding))
        {
            c = (char)bytes[0];
            rawGraphic = bytes[0] >= 0xa0;
            bytes = bytes[1..];
            return true;
        }

        Span<byte> splice = stackalloc byte[4];
        scoped ReadOnlySpan<byte> candidate = bytes;
        if (_outputTailLength != 0)
        {
            int copied = Math.Min(bytes.Length, splice.Length - _outputTailLength);
            PendingOutputBytes.CopyTo(splice);
            bytes[..copied].CopyTo(splice[_outputTailLength..]);
            candidate = splice[..(_outputTailLength + copied)];
        }

        OperationStatus status = Rune.DecodeFromUtf8(candidate, out Rune rune, out int consumed);
        if (status == OperationStatus.NeedMoreData)
        {
            candidate.CopyTo(_outputTail);
            _outputTailLength = candidate.Length;
            bytes = default;
            return false;
        }

        if (status == OperationStatus.InvalidData && _outputCoding == OutputCoding.Automatic
            && _state == State.Normal && !_buffer.Modes.IsVt52)
        {
            byte first = candidate[0];
            rawGraphic = first >= 0xa0 && _gr != 0 && _charsets[_gr] != Charset.Ascii;
            // An isolated SS2 or SS3 can be an eight-bit control. A UTF-8 continuation is
            // never seen here on its own when it belongs to a valid scalar.
            if (rawGraphic || (first is 0x8e or 0x8f && _charsets[first - 0x8c] != Charset.Ascii))
            {
                rune = new Rune(first);
                consumed = 1;
            }
        }

        if (consumed < _outputTailLength)
        {
            _outputTail.AsSpan(consumed, _outputTailLength - consumed).CopyTo(_outputTail);
            _outputTailLength -= consumed;
        }
        else
        {
            bytes = bytes[(consumed - _outputTailLength)..];
            _outputTailLength = 0;
        }

        if (rune.IsBmp)
        {
            c = (char)rune.Value;
        }
        else
        {
            int supplementary = rune.Value - 0x10000;
            c = (char)(0xd800 + (supplementary >> 10));
            lowSurrogate = (char)(0xdc00 + (supplementary & 0x3ff));
        }
        return true;
    }
}
