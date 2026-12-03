using System;
using System.Collections.Generic;
using SkiaSharp;

namespace Ntilde.Rendering
{
    /// <summary>
    /// Where glyphs go in a paged atlas, with no pixels: <see cref="GlyphAtlas"/> creates a surface for each new page
    /// this reports. Kept free of Skia surfaces so its capacity can be checked for every glyph size and mix.
    /// </summary>
    /// <remarks>
    /// The atlas used to be one 1024² surface per type, shelf-packed. Pages make glyph additions cheap, but a fixed
    /// page size wastes the ends of shelves differently from one big surface, so a working set the old surface held
    /// could overflow the pages (and a working set between the two re-rasterizes every pass). Two limits stop that
    /// and still bound memory: the padded glyph pixels a type may hold, <see cref="GlyphAreaBudget"/>, and the page
    /// pixels it may allocate, <see cref="PageAreaCap"/>. Both carry headroom over the old surface instead of
    /// matching it exactly, because a packer that differs from the old one can always be beaten by some mix of
    /// sizes: the glyph budget covers colour sprites' wider gutter, and the page cap covers shelf waste, which for
    /// two widths alternating on one shelf height reaches 2.4 times the old surface's area. Neither limit costs
    /// memory until a working set needs it; at the cap a type holds 10 MiB of pages, against the old 4 MiB.
    /// The capacity tests check a seeded random set of mixes against a model of the old surface.
    ///
    /// A glyph over half a page in either dimension goes on a strip instead: one shelf of the old surface,
    /// <see cref="StripWidth"/> wide and a quarter taller than the first glyph placed there (a glyph over half that
    /// width has a page of exactly its size). A page of its own would waste
    /// nothing, but every glyph would then be a separate image, and a row of large text (zoomed, or on a high-DPI
    /// display) a separate <c>DrawAtlas</c> call per glyph where the old surface drew it in one.
    /// </remarks>
    internal sealed class AtlasPacker
    {
        public const int PageSize = GlyphAtlas.PageSize;

        /// <summary>
        /// Padded glyph pixels a type may hold: half as much again as the old 1024² surface's area, which covers the
        /// extra gutter of colour sprites down to the smallest (a 6×7 sprite pads to 1.29 times its old area).
        /// </summary>
        public const long GlyphAreaBudget = (long)GlyphAtlas.AtlasSize * GlyphAtlas.AtlasSize * 3 / 2;

        /// <summary>
        /// Page pixels a type may allocate, which is what bounds its memory: 2.5 times the old surface, 10 MiB.
        /// </summary>
        public const long PageAreaCap = (long)GlyphAtlas.AtlasSize * GlyphAtlas.AtlasSize * 5 / 2;

        /// <summary>Width of a strip for large glyphs: a whole shelf of the old surface.</summary>
        public const int StripWidth = GlyphAtlas.AtlasSize;

        public readonly record struct Placement(int Page, SKRect Rect, bool NewPage, int PageWidth, int PageHeight);

        private sealed class Page(int width, int height)
        {
            public readonly int Width = width;
            public readonly int Height = height;
            public int NextX;
            public int ShelfY;
            public int MaxShelfHeight;
        }

        private sealed class TypeState
        {
            public readonly List<Page> Pages = new();
            public long GlyphArea;
            public long PageArea;

            // The ordinary page being filled, or -1.
            public int Open = -1;

            // Every strip, as page indexes: a large glyph goes on the first with room for it.
            public readonly List<int> Strips = new();

            // What the last Pack changed when it added a page, so a page whose surface could not be made is undone.
            public (long GlyphArea, long PageArea, int Open, int Strips)? BeforeNewPage;
        }

        private readonly TypeState _alpha = new();
        private readonly TypeState _color = new();

        public int PageCount(AtlasType type) => State(type).Pages.Count;

        public long PageArea(AtlasType type) => State(type).PageArea;

        /// <summary>
        /// Transparent pixels kept on the top and left of a sprite. Every sprite has one on its right and bottom,
        /// which is the left or top one of its neighbour, so alpha sprites (drawn unfiltered, at the cell's exact
        /// size) need nothing more. Colour sprites are drawn with linear filtering and may be scaled: at a page's
        /// top or left edge Skia would clamp to the sprite's own edge pixels where an interior sprite samples the
        /// gutter, so where the packer put it would change the pixels drawn.
        /// </summary>
        public static int Inset(AtlasType type) => type == AtlasType.Color ? 1 : 0;

        /// <summary>
        /// Room for a <paramref name="width"/> × <paramref name="height"/> glyph, or null when it can never fit or the
        /// type's budget is spent (the caller evicts and retries).
        /// </summary>
        public Placement? Pack(int width, int height, AtlasType type)
        {
            // Before any padding, which would overflow for dimensions near int.MaxValue.
            if (width < 1 || height < 1 || width >= GlyphAtlas.AtlasSize || height >= GlyphAtlas.AtlasSize) return null;

            var state = State(type);
            state.BeforeNewPage = null;
            int inset = Inset(type);
            int pw = width + 1 + inset; // a one-pixel gutter against bleeding, and the inset
            int ph = height + 1 + inset;
            long area = (long)pw * ph;
            if (state.GlyphArea + area > GlyphAreaBudget) return null;

            // More than half a page either way would go one per shelf, or one shelf per page: on a strip instead.
            bool large = pw > PageSize / 2 || ph > PageSize / 2;
            int open = large ? FirstStripWithRoom(state, pw, ph) : state.Open;
            bool newPage = false;
            if (open < 0 || (!large && !TryPlace(state.Pages[open], pw, ph, out _, out _)))
            {
                // A glyph over half a strip wide could never share one, so it gets a page of exactly its size.
                // Otherwise the strip is a quarter taller than the glyph: glyphs of one size differ in height by a
                // few pixels, so a strip as tall as its first glyph would turn away the next, taller one, and a row
                // of large text would spread over a strip per glyph. No strip is taller than the old surface.
                bool alone = large && pw > StripWidth / 2;
                int pageWidth = !large ? PageSize : alone ? pw : StripWidth;
                int pageHeight = !large ? PageSize : alone ? ph : Math.Max(ph, Math.Min(ph + ph / 4, GlyphAtlas.AtlasSize));
                long pageArea = (long)pageWidth * pageHeight;
                if (state.PageArea + pageArea > PageAreaCap) return null;
                state.BeforeNewPage = (state.GlyphArea, state.PageArea, state.Open, state.Strips.Count);
                state.Pages.Add(new Page(pageWidth, pageHeight));
                state.PageArea += pageArea;
                open = state.Pages.Count - 1;
                if (large) state.Strips.Add(open);
                else state.Open = open; // the previous ordinary page is full: nothing goes there again
                newPage = true;
            }

            var page = state.Pages[open];
            TryPlace(page, pw, ph, out int x, out int y);
            Commit(page, x, y, pw, ph);
            state.GlyphArea += area;
            return new Placement(open, SKRect.Create(x + inset, y + inset, width, height), newPage, page.Width, page.Height);
        }

        /// <summary>
        /// The first strip with room for the glyph, or -1. A strip holds one shelf, so a glyph under half its height
        /// would waste the rest of its column there: it goes on a strip nearer its own height. This runs only when a
        /// large glyph is rasterized, never per frame.
        /// </summary>
        private static int FirstStripWithRoom(TypeState state, int pw, int ph)
        {
            foreach (int index in state.Strips)
            {
                var strip = state.Pages[index];
                if (2 * ph > strip.Height && TryPlace(strip, pw, ph, out _, out _)) return index;
            }

            return -1;
        }

        /// <summary>
        /// Undoes the last <see cref="Pack"/> of <paramref name="type"/>, which must have reported a new page: for
        /// when that page's surface could not be created, so no later placement points at a page that is not there.
        /// </summary>
        public void UndoNewPage(AtlasType type)
        {
            var state = State(type);
            if (state.BeforeNewPage is not { } before)
            {
                throw new InvalidOperationException("The last placement of this type did not add a page.");
            }

            state.Pages.RemoveAt(state.Pages.Count - 1);
            (state.GlyphArea, state.PageArea, state.Open, int strips) = before;
            if (state.Strips.Count > strips) state.Strips.RemoveAt(strips);
            state.BeforeNewPage = null;
        }

        /// <summary>Where a padded glyph would go on <paramref name="page"/>, without moving its cursor.</summary>
        private static bool TryPlace(Page page, int pw, int ph, out int x, out int y)
        {
            x = page.NextX;
            y = page.ShelfY;
            if (x + pw > page.Width)
            {
                y += page.MaxShelfHeight; // would overflow this shelf: start the next one
                x = 0;
            }

            return y + ph <= page.Height;
        }

        private static void Commit(Page page, int x, int y, int pw, int ph)
        {
            if (y != page.ShelfY) page.MaxShelfHeight = 0; // a new shelf
            page.NextX = x + pw;
            page.ShelfY = y;
            if (ph > page.MaxShelfHeight) page.MaxShelfHeight = ph;
        }

        public void Reset()
        {
            foreach (var state in new[] { _alpha, _color })
            {
                state.Pages.Clear();
                state.GlyphArea = 0;
                state.PageArea = 0;
                state.Open = -1;
                state.Strips.Clear();
                state.BeforeNewPage = null;
            }
        }

        private TypeState State(AtlasType type) => type == AtlasType.Alpha8 ? _alpha : _color;
    }
}
