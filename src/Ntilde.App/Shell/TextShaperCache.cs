using System;
using System.Collections.Generic;
using Ntilde.Rendering;
using SkiaSharp;

namespace Ntilde.Shell
{
    /// <summary>
    /// A view's <see cref="TextShaper"/>s, one per typeface, kept across frames.
    /// </summary>
    /// <remarks>
    /// Draw operations are built per frame and used to build and dispose their shapers every frame, so a frame
    /// with any shaped run (complex scripts, CJK fallbacks, ASCII ligatures) re-read the font's tables. A shaper
    /// keeps its typeface's tables, so it must not outlive the typeface: the view <see cref="Clear"/>s the cache
    /// whenever it lets go of its Skia font resources. Like the row cache, disposal is deferred to the next
    /// <see cref="DrainDisposals"/> at a frame start, so a frame already drawing with a shaper keeps it.
    /// Thread-safe.
    /// </remarks>
    public sealed class TextShaperCache : IDisposable
    {
        private readonly object _sync = new();
        private readonly Dictionary<SKTypeface, TextShaper> _shapers = new(ReferenceEqualityComparer.Instance);
        private readonly List<TextShaper> _pendingDispose = new();
        private bool _disposed;

        public int Count
        {
            get { lock (_sync) return _shapers.Count; }
        }

        public TextShaper GetOrCreate(SKTypeface typeface)
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!_shapers.TryGetValue(typeface, out var shaper))
                {
                    shaper = new TextShaper(typeface);
                    _shapers[typeface] = shaper;
                }

                return shaper;
            }
        }

        /// <summary>Forgets every shaper; they are disposed at the next <see cref="DrainDisposals"/>.</summary>
        public void Clear()
        {
            lock (_sync)
            {
                _pendingDispose.AddRange(_shapers.Values);
                _shapers.Clear();
            }
        }

        /// <summary>Frame start, on the render thread: disposes shapers dropped by <see cref="Clear"/>.</summary>
        public void DrainDisposals()
        {
            TextShaper[] toDispose;
            lock (_sync)
            {
                if (_pendingDispose.Count == 0) return;
                toDispose = _pendingDispose.ToArray();
                _pendingDispose.Clear();
            }

            foreach (var shaper in toDispose) shaper.Dispose();
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                foreach (var shaper in _shapers.Values) shaper.Dispose();
                foreach (var shaper in _pendingDispose) shaper.Dispose();
                _shapers.Clear();
                _pendingDispose.Clear();
            }
        }
    }
}
