using System;
using System.Collections.Generic;
using SkiaSharp;

namespace Ntilde.Rendering
{
    public enum AtlasType
    {
        Alpha8, // For monochromatic text (grayscale/alpha)
        Color   // For color emojis (RGBA)
    }

    /// <summary>Where a glyph was packed: which page of its atlas, and the rectangle within that page.</summary>
    public readonly record struct AtlasSlot(int Page, SKRect Rect);

    /// <summary>
    /// The glyph atlas: per <see cref="AtlasType"/>, a list of small raster pages filled one after another.
    /// </summary>
    /// <remarks>
    /// The atlas used to be one 1024² surface per type. Every batch flush after a new glyph had to
    /// <c>Snapshot()</c> it, and the next glyph drawn into it made Skia copy all 4 MiB (copy-on-write),
    /// so colour-dense or CJK output made hundreds of 4 MiB copies a second. The row pictures that
    /// recorded <c>DrawAtlas</c> against those snapshots kept the CPU copies alive, and each one was
    /// uploaded to the GPU as its own texture: GBs after one <c>cat</c>
    /// (docs/perf/2026-12-leaders-comparison.md, Gap 1).
    ///
    /// With pages, glyphs only ever go into the newest page of a type. A full page is never drawn into
    /// again, so its snapshot stays valid and every picture shares it, and a new glyph copies and
    /// uploads only the open page (<see cref="PageSize"/>² × 4 bytes). The total area per type is
    /// still <see cref="AtlasSize"/>², so eviction triggers at the same fill level as before.
    /// </remarks>
    public class GlyphAtlas : IDisposable
    {
        /// <summary>
        /// The pixel budget per type is AtlasSize², and no glyph may reach AtlasSize in either
        /// dimension (a glyph that large is never cached).
        /// </summary>
        public const int AtlasSize = 1024;

        /// <summary>Side of an ordinary page. A glyph too big for one gets a page of its own.</summary>
        public const int PageSize = 256;

        private const long PixelBudgetPerType = (long)AtlasSize * AtlasSize;

        /// <summary>Oversized pages are rounded up to this many pixels in each dimension.</summary>
        private const int OversizedPageGranularity = 16;

        private sealed class Page
        {
            public readonly SKSurface Surface;
            public readonly int Width;
            public readonly int Height;
            public int NextX;
            public int ShelfY;
            public int MaxShelfHeight;

            public Page(int width, int height)
            {
                Width = width;
                Height = height;
                // Rgba8888 for both types: DrawAtlas with SKBlendMode.Modulate multiplies texture RGB
                // (must be white=255) by vertex color to tint glyphs. Alpha8 would give RGB=(0,0,0),
                // so every glyph would render black.
                Surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Rgba8888))
                    ?? throw new InvalidOperationException($"Could not create a {width}x{height} glyph atlas page.");
                Surface.Canvas.Clear(SKColors.Transparent);
            }
        }

        private readonly List<Page> _alphaPages = new();
        private readonly List<Page> _colorPages = new();
        private long _alphaPixels;
        private long _colorPixels;

        // The ordinary page each type is filling, or -1. A dedicated page for an oversized glyph never becomes it,
        // so adding one leaves the ordinary page open for the next small glyph.
        private int _alphaOpen = -1;
        private int _colorOpen = -1;

        /// <summary>Number of pages currently allocated for <paramref name="type"/>.</summary>
        public int PageCount(AtlasType type) => Pages(type).Count;

        /// <summary>Bytes of page surface allocated now, both types (each page is RGBA8888).</summary>
        public long AllocatedBytes => (_alphaPixels + _colorPixels) * 4;

        /// <summary>
        /// Reserves room for a <paramref name="width"/> × <paramref name="height"/> glyph, or returns
        /// null when the type's pixel budget is spent (the caller evicts and retries). A glyph that is
        /// empty or reaches <see cref="AtlasSize"/> in either dimension is never packed.
        /// </summary>
        public AtlasSlot? Pack(int width, int height, AtlasType type)
        {
            // Before any padding or rounding, which would overflow for dimensions near int.MaxValue.
            if (width < 1 || height < 1 || width >= AtlasSize || height >= AtlasSize) return null;

            var pages = Pages(type);

            // Add 1px padding to avoid bleeding.
            int pw = width + 1;
            int ph = height + 1;

            if (pw > PageSize || ph > PageSize)
            {
                return PackOversized(pages, type, width, height);
            }

            ref int open = ref type == AtlasType.Alpha8 ? ref _alphaOpen : ref _colorOpen;
            if (open >= 0 && TryPackOnPage(pages[open], pw, ph, out var rect))
            {
                return new AtlasSlot(open, rect);
            }

            if (!TryAddPage(pages, type, PageSize, PageSize, out int index)) return null;
            open = index; // the previous ordinary page is full: nothing is packed into it again
            TryPackOnPage(pages[index], pw, ph, out var placed);
            return new AtlasSlot(index, placed);
        }

        /// <summary>
        /// A page of its own, sized to the padded glyph (rounded up to <see cref="OversizedPageGranularity"/>), not a
        /// square: a long, narrow glyph must not spend the whole budget and evict the working set.
        /// </summary>
        private AtlasSlot? PackOversized(List<Page> pages, AtlasType type, int width, int height)
        {
            int pageWidth = Math.Min(AtlasSize, RoundUp(width + 1));
            int pageHeight = Math.Min(AtlasSize, RoundUp(height + 1));
            if (!TryAddPage(pages, type, pageWidth, pageHeight, out int index)) return null;
            return new AtlasSlot(index, SKRect.Create(0, 0, width, height)); // holds just this glyph
        }

        private static int RoundUp(int value) =>
            (value + OversizedPageGranularity - 1) / OversizedPageGranularity * OversizedPageGranularity;

        private bool TryAddPage(List<Page> pages, AtlasType type, int width, int height, out int index)
        {
            long area = (long)width * height;
            ref long used = ref type == AtlasType.Alpha8 ? ref _alphaPixels : ref _colorPixels;
            if (used + area > PixelBudgetPerType)
            {
                index = -1;
                return false;
            }

            pages.Add(new Page(width, height));
            used += area;
            index = pages.Count - 1;
            return true;
        }

        private static bool TryPackOnPage(Page page, int pw, int ph, out SKRect rect)
        {
            // Compute placement on local copies first, and only commit the cursor state if the
            // glyph actually fits. Mutating on failure would advance the shelf cursor even when
            // returning false.
            int x = page.NextX;
            int y = page.ShelfY;
            int shelfHeight = page.MaxShelfHeight;

            if (x + pw > page.Width)
            {
                // Would overflow this shelf — move to the next one.
                y += shelfHeight;
                x = 0;
                shelfHeight = 0;
            }

            if (y + ph > page.Height)
            {
                rect = default;
                return false;
            }

            rect = SKRect.Create(x, y, pw - 1, ph - 1);
            page.NextX = x + pw;
            page.ShelfY = y;
            page.MaxShelfHeight = ph > shelfHeight ? ph : shelfHeight;
            return true;
        }

        public void DrawGlyph(AtlasSlot slot, Action<SKCanvas> drawAction, AtlasType type)
        {
            var canvas = Pages(type)[slot.Page].Surface.Canvas;
            canvas.Save();
            canvas.ClipRect(slot.Rect);
            canvas.Translate(slot.Rect.Left, slot.Rect.Top);
            drawAction(canvas);
            canvas.Restore();
        }

        /// <summary>An immutable image of one page; Skia shares the pixels until the page is next drawn into.</summary>
        public SKImage GeneratePageImage(AtlasType type, int page) => Pages(type)[page].Surface.Snapshot();

        /// <summary>
        /// A copy of one region of a page, grown by a pixel and clipped to the page; <paramref name="bounds"/> becomes the
        /// region actually copied. Unlike a whole-page image, later draws never copy the page for it.
        /// </summary>
        public SKImage GenerateRegionImage(AtlasType type, int page, ref SKRectI bounds)
        {
            var p = Pages(type)[page];
            // Sampling can reach a pixel past a sprite's rect. On the page that is the transparent gutter (or a
            // neighbour's), so keep it in the copy: a tight crop would clamp to the glyph's edge pixels instead.
            bounds.Inflate(1, 1);
            bounds.Intersect(new SKRectI(0, 0, p.Width, p.Height));
            return p.Surface.Snapshot(bounds);
        }

        /// <summary>
        /// Drops every page. Images already taken of them stay valid: each holds its own reference to
        /// the pixels, which is what keeps pictures recorded against them correct.
        /// </summary>
        public void Reset()
        {
            DisposePages(_alphaPages);
            DisposePages(_colorPages);
            _alphaPixels = 0;
            _colorPixels = 0;
            _alphaOpen = -1;
            _colorOpen = -1;
        }

        private List<Page> Pages(AtlasType type) => type == AtlasType.Alpha8 ? _alphaPages : _colorPages;

        private static void DisposePages(List<Page> pages)
        {
            foreach (var page in pages) page.Surface.Dispose();
            pages.Clear();
        }

        public void Dispose()
        {
            Reset();
            GC.SuppressFinalize(this);
        }
    }
}
