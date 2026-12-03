using System.Collections.Generic;
using SkiaSharp;

namespace Ntilde.Rendering
{
    /// <summary>
    /// Where glyphs go in a paged atlas, with no pixels: <see cref="GlyphAtlas"/> creates a surface for each new page
    /// this reports. Kept free of Skia surfaces so its capacity can be checked for every glyph size.
    /// </summary>
    /// <remarks>
    /// The atlas used to be one 1024² surface per type, shelf-packed. Pages make glyph additions cheap, but a fixed
    /// page size wastes the ends of shelves differently from one big surface, so counting the budget in page area
    /// held fewer glyphs of some sizes than the old surface did (and a working set between the two re-rasterized
    /// every pass). So the budget is the glyph area the old surface could hold, <see cref="GlyphAtlas.AtlasSize"/>²
    /// padded pixels per type: for any uniform glyph size, as many fit as fitted before. A separate cap on page area
    /// bounds the memory that shelf waste costs; the worst uniform size (86×86 padded) needs 1.94 times the old
    /// surface's area to hold the old count, so the cap is twice it.
    /// </remarks>
    internal sealed class AtlasPacker
    {
        public const int PageSize = GlyphAtlas.PageSize;

        /// <summary>Padded glyph pixels a type may hold: what the old 1024² surface held at most.</summary>
        public const long GlyphAreaBudget = (long)GlyphAtlas.AtlasSize * GlyphAtlas.AtlasSize;

        /// <summary>Page pixels a type may allocate: the glyph budget plus room for shelf waste.</summary>
        public const long PageAreaCap = 2 * GlyphAreaBudget;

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

            // The ordinary page being filled, or -1. A page of its own for a large glyph never becomes it.
            public int Open = -1;
        }

        private readonly TypeState _alpha = new();
        private readonly TypeState _color = new();

        public int PageCount(AtlasType type) => State(type).Pages.Count;

        public long PageArea(AtlasType type) => State(type).PageArea;

        /// <summary>
        /// Room for a <paramref name="width"/> × <paramref name="height"/> glyph, or null when it can never fit or the
        /// type's budget is spent (the caller evicts and retries).
        /// </summary>
        public Placement? Pack(int width, int height, AtlasType type)
        {
            // Before any padding, which would overflow for dimensions near int.MaxValue.
            if (width < 1 || height < 1 || width >= GlyphAtlas.AtlasSize || height >= GlyphAtlas.AtlasSize) return null;

            var state = State(type);
            int pw = width + 1; // a one-pixel gutter against bleeding
            int ph = height + 1;
            long area = (long)pw * ph;
            if (state.GlyphArea + area > GlyphAreaBudget) return null;

            // More than half a page either way would go one per shelf, or one shelf per page: a page of exactly its
            // padded size wastes nothing.
            if (pw > PageSize / 2 || ph > PageSize / 2)
            {
                if (state.PageArea + area > PageAreaCap) return null;
                state.Pages.Add(new Page(pw, ph));
                state.PageArea += area;
                state.GlyphArea += area;
                return new Placement(state.Pages.Count - 1, SKRect.Create(0, 0, width, height), true, pw, ph);
            }

            bool newPage = false;
            if (state.Open < 0 || !TryPlace(state.Pages[state.Open], pw, ph, out _))
            {
                long pageArea = (long)PageSize * PageSize;
                if (state.PageArea + pageArea > PageAreaCap) return null;
                state.Pages.Add(new Page(PageSize, PageSize));
                state.PageArea += pageArea;
                state.Open = state.Pages.Count - 1; // the previous ordinary page is full: nothing goes there again
                newPage = true;
            }

            var page = state.Pages[state.Open];
            TryPlace(page, pw, ph, out SKRect rect);
            Commit(page, rect, pw, ph);
            state.GlyphArea += area;
            return new Placement(state.Open, rect, newPage, page.Width, page.Height);
        }

        /// <summary>Where the glyph would go on <paramref name="page"/>, without moving its cursor.</summary>
        private static bool TryPlace(Page page, int pw, int ph, out SKRect rect)
        {
            int x = page.NextX;
            int y = page.ShelfY;
            int shelfHeight = page.MaxShelfHeight;
            if (x + pw > page.Width)
            {
                y += shelfHeight; // would overflow this shelf: start the next one
                x = 0;
            }

            if (y + ph > page.Height)
            {
                rect = default;
                return false;
            }

            rect = SKRect.Create(x, y, pw - 1, ph - 1);
            return true;
        }

        private static void Commit(Page page, SKRect rect, int pw, int ph)
        {
            int x = (int)rect.Left;
            int y = (int)rect.Top;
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
            }
        }

        private TypeState State(AtlasType type) => type == AtlasType.Alpha8 ? _alpha : _color;
    }
}
