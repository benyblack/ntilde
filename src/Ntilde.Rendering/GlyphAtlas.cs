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
    /// With pages, glyphs only ever go into the newest ordinary page of a type, or onto a page of their own when
    /// large. A full page is never drawn into again, so its snapshot stays valid and every picture shares it, and a
    /// new glyph copies and uploads only the open page (<see cref="PageSize"/>² × 4 bytes). Where glyphs go, and the
    /// budget that keeps capacity at least that of the old surface for every glyph size, is <see cref="AtlasPacker"/>.
    /// </remarks>
    public class GlyphAtlas : IDisposable
    {
        /// <summary>
        /// The old single surface's side: per type, the atlas holds at most AtlasSize² padded glyph pixels, and no
        /// glyph may reach AtlasSize in either dimension (a glyph that large is never cached).
        /// </summary>
        public const int AtlasSize = 1024;

        /// <summary>Side of an ordinary page. A glyph over half of it in either dimension gets a page of its own.</summary>
        public const int PageSize = 256;

        private readonly AtlasPacker _packer = new();
        private readonly Func<SKImageInfo, SKSurface?> _createSurface;
        private readonly List<SKSurface> _alphaPages = new();
        private readonly List<SKSurface> _colorPages = new();

        public GlyphAtlas()
            : this(info => SKSurface.Create(info))
        {
        }

        /// <summary>For tests: how a page's surface is made, so a failed allocation can be simulated.</summary>
        internal GlyphAtlas(Func<SKImageInfo, SKSurface?> createSurface)
        {
            _createSurface = createSurface;
        }

        /// <summary>Number of pages currently allocated for <paramref name="type"/>.</summary>
        public int PageCount(AtlasType type) => Pages(type).Count;

        /// <summary>Bytes of page surface allocated now, both types (each page is RGBA8888).</summary>
        public long AllocatedBytes => (_packer.PageArea(AtlasType.Alpha8) + _packer.PageArea(AtlasType.Color)) * 4;

        /// <summary>
        /// Reserves room for a <paramref name="width"/> × <paramref name="height"/> glyph, or returns null when the
        /// type's budget is spent (the caller evicts and retries). A glyph that is empty or reaches
        /// <see cref="AtlasSize"/> in either dimension is never packed.
        /// </summary>
        public AtlasSlot? Pack(int width, int height, AtlasType type)
        {
            if (_packer.Pack(width, height, type) is not { } placement) return null;
            if (placement.NewPage)
            {
                // Rgba8888 for both types: DrawAtlas with SKBlendMode.Modulate multiplies texture RGB (must be
                // white=255) by vertex color to tint glyphs. Alpha8 would give RGB=(0,0,0), so every glyph would
                // render black.
                var surface = _createSurface(new SKImageInfo(placement.PageWidth, placement.PageHeight, SKColorType.Rgba8888));
                if (surface is null)
                {
                    // Undo the reservation first, or a later glyph is placed on a page with no surface.
                    _packer.UndoNewPage(type);
                    throw new InvalidOperationException($"Could not create a {placement.PageWidth}x{placement.PageHeight} glyph atlas page.");
                }

                surface.Canvas.Clear(SKColors.Transparent);
                Pages(type).Add(surface);
            }

            return new AtlasSlot(placement.Page, placement.Rect);
        }

        public void DrawGlyph(AtlasSlot slot, Action<SKCanvas> drawAction, AtlasType type)
        {
            var canvas = Pages(type)[slot.Page].Canvas;
            canvas.Save();
            canvas.ClipRect(slot.Rect);
            canvas.Translate(slot.Rect.Left, slot.Rect.Top);
            drawAction(canvas);
            canvas.Restore();
        }

        /// <summary>An immutable image of one page; Skia shares the pixels until the page is next drawn into.</summary>
        public SKImage GeneratePageImage(AtlasType type, int page) => Pages(type)[page].Snapshot();

        /// <summary>
        /// A copy of one region of a page, grown by a pixel and clipped to the page; <paramref name="bounds"/> becomes the
        /// region actually copied. Unlike a whole-page image, later draws never copy the page for it.
        /// </summary>
        public SKImage GenerateRegionImage(AtlasType type, int page, ref SKRectI bounds)
        {
            var surface = Pages(type)[page];
            // Sampling can reach a pixel past a sprite's rect. On the page that is the transparent gutter (or a
            // neighbour's), so keep it in the copy: a tight crop would clamp to the glyph's edge pixels instead.
            bounds.Inflate(1, 1);
            var info = surface.Canvas.DeviceClipBounds;
            bounds.Intersect(new SKRectI(0, 0, info.Width, info.Height));
            return surface.Snapshot(bounds);
        }

        /// <summary>
        /// Drops every page. Images already taken of them stay valid: each holds its own reference to
        /// the pixels, which is what keeps pictures recorded against them correct.
        /// </summary>
        public void Reset()
        {
            DisposePages(_alphaPages);
            DisposePages(_colorPages);
            _packer.Reset();
        }

        private List<SKSurface> Pages(AtlasType type) => type == AtlasType.Alpha8 ? _alphaPages : _colorPages;

        private static void DisposePages(List<SKSurface> pages)
        {
            foreach (var page in pages) page.Dispose();
            pages.Clear();
        }

        public void Dispose()
        {
            Reset();
            GC.SuppressFinalize(this);
        }
    }
}
