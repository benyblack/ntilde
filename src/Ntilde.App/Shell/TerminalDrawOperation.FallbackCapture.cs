using System.Collections.Generic;
using Ntilde.AgentHost.Contracts;
using SkiaSharp;

namespace Ntilde.Shell;

public sealed partial class TerminalDrawOperation
{
    // Render-mode capture draws from an isolated snapshot without a row-picture cache.
    private sealed class FallbackRunCapture
    {
        private const int MaxRuns = 64;
        private readonly List<CaptureFallbackRun> _runs = [];
        private readonly Dictionary<nint, Dictionary<string, string>> _tables = new();
        private bool _complete = true;

        internal void Record(int row, int column, int columns, SKTypeface? face, SKTypeface primary)
        {
            if (face is null || face.Handle == primary.Handle)
                return;
            if (_runs.Count == MaxRuns)
            {
                _complete = false;
                return;
            }

            if (!_tables.TryGetValue(face.Handle, out var tables))
            {
                tables = SnapshotRenderContext.FontTableFingerprints(face);
                _tables.Add(face.Handle, tables);
            }
            _runs.Add(new CaptureFallbackRun(row, column, columns, face.FamilyName, tables));
        }

        internal RenderedFallbackFrame Finish() => new(_complete, _runs.ToArray());
    }
}
