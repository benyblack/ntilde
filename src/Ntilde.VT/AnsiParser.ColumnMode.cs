using System;

namespace Ntilde.VT;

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

    private void SetColumnMode(bool wide)
    {
        if (!_buffer.Modes.AllowsColumnModeSwitch || RequestColumnResize is not { } resize) return;

        int columns = wide ? WideColumnModeWidth : NarrowColumnModeWidth;
        _buffer.ExitBatchWrite();
        bool accepted;
        try { accepted = resize(columns); }
        finally { _buffer.EnterBatchWrite(); }

        if (!accepted || _buffer.Cols != columns) return;
        _buffer.ApplyColumnMode(wide);
    }
}
