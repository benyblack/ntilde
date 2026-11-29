using System;
using System.Collections.Generic;

namespace Ntilde.VT;

/// <summary>A host's decision at a recorded DECCOLM request. Zero rows means refusal.</summary>
public readonly record struct RecordedColumnResize(int Columns, int Rows, bool InitiallyAllowed, string? CsiParameters = null);

public partial class AnsiParser
{
    internal const int WideColumnModeWidth = 132;
    private const int NarrowColumnModeWidth = 80;

    /// <summary>
    /// Optional host operation for DECCOLM. The parser calls it outside the buffer write batch.
    /// Success means both the buffer and the child are already on the requested grid.
    /// The host must serialize parser calls until the operation returns.
    /// </summary>
    public Func<int, bool>? RequestColumnResize { get; set; }

    /// <summary>Start a newly attached child with a closed gate, preserving the current layout.</summary>
    public void ResetColumnMode()
    {
        _buffer.EnterBatchWrite();
        try
        {
            _buffer.Modes.AllowsColumnModeSwitch = false;
            _buffer.Modes.Is132ColumnMode = false;
        }
        finally { _buffer.ExitBatchWrite(); }
    }

    private Action<int, RecordedColumnResize?>? _recordColumnResize;
    private int _columnFinalByteOffset;
    private bool _columnModeInitiallyAllowed;
    private Queue<RecordedColumnResize>? _recordedColumnResizes;
    private bool _columnParametersRecorded;

    private bool RecognizesColumnModes => RequestColumnResize is not null || _recordedColumnResizes is not null;

    /// <summary>
    /// Queue a decision immediately before the original CSI final byte. A bounded flight
    /// recording may start at the decision, in which case the CSI prefix has been evicted.
    /// </summary>
    public void QueueRecordedColumnResize(RecordedColumnResize decision)
    {
        if (decision.Columns is not (NarrowColumnModeWidth or WideColumnModeWidth) || decision.Rows < 0)
            throw new ArgumentOutOfRangeException(nameof(decision));

        if (_state != State.Csi)
        {
            // The leading chunk is outside the retained window. Restore its CSI
            // parameters so the original final still dispatches the whole mode list.
            if (decision.CsiParameters is not { Length: > 0 and <= MaxCsiParamChars } parameters ||
                parameters[0] != '?' || parameters.AsSpan().IndexOfAnyExceptInRange(' ', '?') >= 0 ||
                !EnsureCsiParamCapacity(parameters.Length))
                throw new ArgumentException("Missing or invalid recorded DEC private mode parameters.", nameof(decision));

            BeginCsi();
            parameters.AsSpan().CopyTo(_paramBuffer);
            _paramLen = parameters.Length;
        }

        _recordedColumnResizes ??= new();
        if (_recordedColumnResizes.Count == 0)
        {
            _buffer.EnterBatchWrite();
            try { _buffer.Modes.AllowsColumnModeSwitch = decision.InitiallyAllowed; }
            finally { _buffer.ExitBatchWrite(); }
        }
        _recordedColumnResizes.Enqueue(decision);
    }

    private void SetColumnMode(bool wide)
    {
        if (!_buffer.Modes.AllowsColumnModeSwitch || !RecognizesColumnModes) return;

        int columns = wide ? WideColumnModeWidth : NarrowColumnModeWidth;
        _recordColumnResize?.Invoke(_columnFinalByteOffset, null);
        _buffer.ExitBatchWrite();
        bool accepted;
        try { accepted = TryColumnResize(columns); }
        finally { _buffer.EnterBatchWrite(); }

        accepted &= _buffer.Cols == columns;
        if (accepted) _buffer.ApplyColumnMode(wide);
        if (_recordColumnResize is { } record)
        {
            // The first decision carries the CSI prefix for a clipped recording.
            // Repeated mode 3 parameters in the same CSI share this prefix.
            string? parameters = _columnParametersRecorded ? null : new string(_paramBuffer, 0, _paramLen);
            _columnParametersRecorded = true;
            record(_columnFinalByteOffset,
                new RecordedColumnResize(columns, accepted ? _buffer.Rows : 0, _columnModeInitiallyAllowed, parameters));
        }
    }

    private bool TryColumnResize(int columns)
    {
        if (RequestColumnResize is { } resize) return resize(columns);
        if (_recordedColumnResizes?.TryDequeue(out var decision) != true ||
            decision.Rows == 0 || decision.Columns != columns) return false;
        _buffer.Resize(columns, decision.Rows);
        return true;
    }
}
