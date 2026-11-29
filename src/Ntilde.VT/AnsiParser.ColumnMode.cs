using System;
using System.Collections.Generic;

namespace Ntilde.VT;

/// <summary>A host's decision at a recorded DECCOLM request. Zero rows means refusal.</summary>
public readonly record struct RecordedColumnResize(int Columns, int Rows, bool InitiallyAllowed);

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
    private char _discardRecordedFinal;

    private bool RecognizesColumnModes => RequestColumnResize is not null || _recordedColumnResizes is not null;

    /// <summary>
    /// Queue a decision immediately before the original CSI final byte. A bounded flight
    /// recording may start at the decision, in which case the CSI prefix has been evicted.
    /// </summary>
    public void QueueRecordedColumnResize(RecordedColumnResize decision)
    {
        if (decision.Columns is not (NarrowColumnModeWidth or WideColumnModeWidth) || decision.Rows < 0)
            throw new ArgumentOutOfRangeException(nameof(decision));

        _recordedColumnResizes ??= new();
        if (_state == State.Csi)
        {
            if (_recordedColumnResizes.Count == 0)
                _buffer.Modes.AllowsColumnModeSwitch = decision.InitiallyAllowed;
            _recordedColumnResizes.Enqueue(decision);
            return;
        }

        _discardRecordedFinal = decision.Columns == WideColumnModeWidth ? 'h' : 'l';
        if (decision.Rows > 0) _buffer.Resize(decision.Columns, decision.Rows);
        _buffer.EnterBatchWrite();
        try
        {
            // Only requests that reach the enabled gate produce a host decision.
            // Mode 40 may have been enabled by another parameter in the lost CSI.
            _buffer.Modes.AllowsColumnModeSwitch = true;
            if (decision.Rows > 0) _buffer.ApplyColumnMode(decision.Columns == WideColumnModeWidth);
        }
        finally { _buffer.ExitBatchWrite(); }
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
        _recordColumnResize?.Invoke(_columnFinalByteOffset,
            new RecordedColumnResize(columns, accepted ? _buffer.Rows : 0, _columnModeInitiallyAllowed));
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
