using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using SkiaSharp;

namespace Ntilde.Rendering
{
    /// <summary>
    /// A rasterized glyph in the atlas, and where to put it.
    /// </summary>
    /// <param name="Rect">The glyph's pixels within its atlas page.</param>
    /// <param name="Type">Which atlas — see <see cref="GlyphCache.WantsColorGlyph"/>.</param>
    /// <param name="OffsetX">
    /// Device-pixel X of the sprite's left edge relative to the pen origin. Usually 0, negative for a
    /// glyph whose ink starts left of the origin.
    /// </param>
    /// <param name="OffsetY">
    /// Device-pixel Y of the sprite's top edge relative to the baseline, so normally negative.
    /// </param>
    /// <param name="Page">Which page of that atlas.</param>
    /// <param name="Version">
    /// The page's draw count once this glyph was in it, which decides the image it is drawn from: see
    /// <see cref="GlyphCache.ResolveSpriteImage"/>.
    /// </param>
    /// <remarks>
    /// #172 item 2: the atlas used to pack every glyph into its <em>advance</em> box — advance width by
    /// font-wide ascent-to-descent — and the caller placed the sprite at (pen, baseline + ascent),
    /// which only works while ink stays inside that box. It frequently does not, so the offsets are
    /// now carried per glyph rather than assumed.
    /// </remarks>
    public readonly record struct GlyphSprite(SKRect Rect, AtlasType Type, int OffsetX, int OffsetY, int Page = 0, long Version = 0);

    public class GlyphCache : IDisposable
    {
        private class CacheEntry
        {
            public SKRect Rect;
            public AtlasType Type;
            public int Page;
            public long Version;
            public int OffsetX;
            public int OffsetY;
            public long LastUsed;
        }

        /// <remarks>
        /// Note the absence of a skew component. #172 reported that <c>Skew</c> was part of this key
        /// but never applied when rasterizing, and proposed setting <c>SkewX</c> on the raster font to
        /// match. That would have been wrong: synthetic italic is applied as a *canvas* transform at
        /// the draw site (<c>canvas.Skew(-0.22f, 0f)</c> in <c>TerminalDrawOperation</c>), so atlas
        /// glyphs are supposed to be upright and skewing them too would double the slant.
        ///
        /// The real defect was that <c>SkewX</c> is never set on any font in this codebase, so the key
        /// component was always 0 — dead weight in every hash and comparison. Removed rather than
        /// populated. If synthetic italic ever moves into the atlas (worth doing: it would stop the
        /// italic path having to flush the sprite batch), the skew has to come back into the key *and*
        /// the canvas transform has to go, and the ink-overhang fix becomes a prerequisite, since a
        /// slanted glyph overflows its advance width by construction.
        /// </remarks>
        private readonly struct GlyphKey : IEquatable<GlyphKey>
        {
            public readonly string Text;
            public readonly SKTypeface Typeface;
            public readonly float Size;
            public readonly float Scale;
            public readonly byte LuminanceClass;
            public readonly bool Embolden;

            public GlyphKey(string text, SKTypeface typeface, float size, float scale, byte luminanceClass, bool embolden)
            {
                Text = text;
                Typeface = typeface;
                Size = size;
                Scale = scale;
                LuminanceClass = luminanceClass;
                Embolden = embolden;
            }

            // Size and Scale compare by bit pattern: a cache key wants identity, and a tolerance
            // would break the Equals/GetHashCode contract the dictionary relies on.
            public bool Equals(GlyphKey other)
            {
                return Text == other.Text &&
                       Typeface == other.Typeface &&
                       BitConverter.SingleToInt32Bits(Size) == BitConverter.SingleToInt32Bits(other.Size) &&
                       BitConverter.SingleToInt32Bits(Scale) == BitConverter.SingleToInt32Bits(other.Scale) &&
                       LuminanceClass == other.LuminanceClass && Embolden == other.Embolden;
            }

            public override bool Equals(object? obj) => obj is GlyphKey other && Equals(other);

            public override int GetHashCode()
            {
                var hash = new HashCode();
                hash.Add(Text);
                hash.Add(Typeface);
                hash.Add(BitConverter.SingleToInt32Bits(Size));
                hash.Add(BitConverter.SingleToInt32Bits(Scale));
                hash.Add(LuminanceClass);
                hash.Add(Embolden);
                return hash.ToHashCode();
            }
        }

        private readonly object _lock = new();
        private readonly List<SKImage> _disposalQueue = new();
        private readonly GlyphAtlas _atlas;
        private readonly Dictionary<GlyphKey, CacheEntry> _entries = new();
        private long _usageCounter;

        // The exact colour is NOT part of the key for Alpha8, as it is tinted during DrawAtlas. Its
        // luminance class is: see LuminanceClassOf.
        private readonly List<LuminanceClass> _luminanceClasses = new();
        private readonly Dictionary<uint, byte> _luminanceClassByColor = new();
        private SKSurface? _probeSurface;
        private SKFont? _probeFont;
        private bool _probeUnusable;

        /// <summary>Colour glyphs are blitted untinted, so they share one key whatever the foreground.</summary>
        private const byte ColorGlyphClass = byte.MaxValue;

        /// <summary>
        /// Bound on the colour-to-class memo, which a truecolor gradient could otherwise grow without
        /// limit. Clearing it only costs one probe per colour the next time each is seen.
        /// </summary>
        private const int MaxMemoizedColors = 4096;

        private const string ProbeText = "@";
        private const float ProbeSize = 32f;
        private const int ProbeExtent = 48;

        private readonly record struct LuminanceClass(SKColor Representative, byte[] Probe);

        public int EntryCount => _entries.Count;

        /// <summary>Layouts kept for batches that straddled a rebuild, until the next drain. For tests.</summary>
        internal int RetiredLayoutCount { get { lock (_lock) return _retiredLayouts.Count; } }

        /// <summary>Whole-page images taken so far, for tests.</summary>
        internal int PagePublications { get { lock (_lock) return _pagePublications; } }

        private int _pagePublications;
        /// <summary>
        /// Bytes of atlas page surface allocated now (pages are created lazily, up to the per-type budget). Read without
        /// the cache lock, which an overflow rebuild holds while it re-rasterizes: the UI thread's memory log reads it.
        /// </summary>
        public long AllocatedAtlasBytes => Interlocked.Read(ref _allocatedAtlasBytes);

        private long _allocatedAtlasBytes;

        /// <summary>Republishes <see cref="AllocatedAtlasBytes"/> after pages were added or dropped. Under <c>_lock</c>.</summary>
        private void NoteAtlasBytes() => Interlocked.Exchange(ref _allocatedAtlasBytes, _atlas.AllocatedBytes);

        public GlyphCache()
        {
            _atlas = new GlyphAtlas();
        }

        /// <summary>Looks a glyph up as it would be drawn in white.</summary>
        public GlyphSprite? GetOrAdd(string text, SKFont font, float scale) =>
            GetOrAdd(text, font, scale, SKColors.White);

        /// <summary>
        /// Looks a glyph up as it will be drawn in <paramref name="foreground"/>. Alpha8 sprites are
        /// still tinted by the caller; the colour only selects which edge shaping the mask gets.
        /// </summary>
        public GlyphSprite? GetOrAdd(string text, SKFont font, float scale, SKColor foreground) =>
            GetOrAdd(text, font, scale, foreground, out _);

        /// <summary>
        /// As <see cref="GetOrAdd(string, SKFont, float, SKColor)"/>, also giving the <see cref="Epoch"/> the sprite
        /// belongs to, read under the same lock: a <see cref="Clear"/> on another thread just after this returns
        /// starts a new epoch, and the sprite must still be drawn against the layout it was packed into.
        /// </summary>
        public GlyphSprite? GetOrAdd(string text, SKFont font, float scale, SKColor foreground, out long epoch)
        {
            if (string.IsNullOrEmpty(text))
            {
                epoch = Epoch;
                return null;
            }

            lock (_lock)
            {
                epoch = _epoch;
                if (_disposed) return null; // a disposed atlas has no pages to add to
                byte luminanceClass = WantsColorGlyph(text) ? ColorGlyphClass : LuminanceClassOf(foreground);
                var key = new GlyphKey(text, font.Typeface, font.Size, scale, luminanceClass, font.Embolden);

                if (_entries.TryGetValue(key, out var entry))
                {
                    entry.LastUsed = ++_usageCounter;
                    epoch = _epoch;
                    return new GlyphSprite(entry.Rect, entry.Type, entry.OffsetX, entry.OffsetY, entry.Page, entry.Version);
                }

                var packed = RasterizeAndPack(key, out bool tooLargeForAtlas);
                if (packed == null)
                {
                    // A glyph bigger than the whole atlas will never fit, so evicting cannot help.
                    // Bailing out here matters more since #172 made the packed box the *ink* box,
                    // which can exceed the advance box: without this, one oversized glyph in the
                    // visible set would reset the atlas on every single frame, permanently.
                    if (tooLargeForAtlas) return null;

                    // Genuine overflow. Rather than wiping every cached glyph (the old behaviour,
                    // which forced the whole visible set to be re-rasterized next frame — #125),
                    // rebuild keeping the most-recently-used half so the hot working set stays
                    // warm. Fall back to a full wipe only if even that can't make room.
                    RebuildRetainingHotEntries();
                    packed = RasterizeAndPack(key, out _);
                    if (packed == null)
                    {
                        ClearInternal();
                        RendererStatistics.RecordGlyphAtlasReset();
                        packed = RasterizeAndPack(key, out _);
                        if (packed == null) return null;
                    }
                }

                var sprite = packed.Value;
                _entries[key] = new CacheEntry
                {
                    Rect = sprite.Rect,
                    Type = sprite.Type,
                    Page = sprite.Page,
                    Version = sprite.Version,
                    OffsetX = sprite.OffsetX,
                    OffsetY = sprite.OffsetY,
                    LastUsed = ++_usageCounter
                };
                epoch = _epoch; // an overflow rebuild above started a new epoch

                return sprite;
            }
        }

        /// <summary>
        /// True when a grapheme should be rasterized into the RGBA colour atlas rather than the
        /// Alpha8 one.
        /// </summary>
        /// <remarks>
        /// The two atlases are not interchangeable, and getting this wrong is lossy in *both*
        /// directions, which is why the checks below are deliberate rather than generous:
        ///
        /// <list type="bullet">
        /// <item>Alpha8 glyphs are tinted with the cell's foreground colour at draw time, so routing an
        /// emoji here renders it as a flat monochrome silhouette — the #172 symptom.</item>
        /// <item>Colour glyphs are blitted as-is, so routing ordinary text here would make it ignore
        /// the foreground colour entirely and always paint as rasterized. That is *worse*, so "when
        /// unsure, pick colour" is not a safe default.</item>
        /// </list>
        ///
        /// The previous test was two codepoint ranges — <c>1F300-1FAFF</c> and <c>2600-27BF</c> — which
        /// silently missed whole classes: regional-indicator flags sit at <c>1F1E6-1F1FF</c>, *below*
        /// the first range; keycap sequences are ASCII + <c>FE0F</c> + <c>20E3</c>; and singletons like
        /// <c>2B50</c> (star) fall between the two.
        ///
        /// Three of the four checks are structural — an explicit emoji-presentation selector, a
        /// regional-indicator pair, a keycap combiner — and those are exact. The fourth is a range
        /// table for codepoints whose *default* presentation is emoji, and a table is inherently a
        /// maintenance burden: it is how the original bug happened. The principled alternative is to
        /// ask the typeface whether the glyph has colour layers (COLR/CBDT), which SkiaSharp does not
        /// expose; recorded on #172 rather than pretended away.
        /// </remarks>
        internal static bool WantsColorGlyph(string text)
        {
            foreach (var rune in text.EnumerateRunes())
            {
                int cp = rune.Value;

                // VARIATION SELECTOR-16: an explicit request for emoji presentation, whatever the base
                // character's default is. Covers keycaps and text-default pictographs that an
                // application asked to be rendered in colour.
                if (cp == 0xFE0F) return true;

                // COMBINING ENCLOSING KEYCAP — the tail of a keycap sequence such as "1️⃣".
                if (cp == 0x20E3) return true;

                // Regional indicators. A pair forms a flag; a lone one still renders as a letter tile
                // from the emoji font rather than as text.
                if (cp >= 0x1F1E6 && cp <= 0x1F1FF) return true;

                if (IsEmojiPresentationByDefault(cp)) return true;
            }

            return false;
        }

        /// Codepoints whose default presentation is emoji (Unicode Emoji_Presentation=Yes), as ranges.
        /// Kept narrow on purpose: text-default pictographs are excluded so they keep foreground
        /// tinting, and a <c>FE0F</c> selector promotes them when an application does want colour.
        private static bool IsEmojiPresentationByDefault(int cp)
        {
            return cp switch
            {
                // Miscellaneous Symbols and Pictographs, Emoticons, Transport, Supplemental Symbols
                // and Pictographs, Symbols and Pictographs Extended-A — plus the skin-tone modifiers
                // at 1F3FB-1F3FF, which live inside this span.
                >= 0x1F300 and <= 0x1FAFF => true,

                // Mahjong tile red dragon, playing card black joker.
                0x1F004 or 0x1F0CF => true,

                // Enclosed alphanumeric supplement pictographs that are emoji by default.
                0x1F18E => true,
                >= 0x1F191 and <= 0x1F19A => true,

                // Enclosed Ideographic Supplement, enumerated rather than taken as a block. Most of
                // 1F200-1F2FF is unassigned or non-emoji, and two members - 1F202 (squared katakana
                // SA) and 1F237 (squared month) - are Emoji_Presentation=No, i.e. text by default.
                // A block-wide match would send those to the colour atlas and cost them their
                // foreground tint, which is the failure mode this predicate exists to avoid.
                0x1F201 or 0x1F21A or 0x1F22F => true,
                >= 0x1F232 and <= 0x1F236 => true,
                >= 0x1F238 and <= 0x1F23A => true,
                0x1F250 or 0x1F251 => true,

                // Miscellaneous Symbols / Dingbats. Kept as the original broad range: it is the one
                // span the previous code got right, and narrowing it now would be a behaviour change
                // beyond the scope of this fix.
                >= 0x2600 and <= 0x27BF => true,

                // Watch, hourglass, and the media-control and clock pictographs that are emoji by
                // default while their block neighbours are text.
                0x231A or 0x231B => true,
                >= 0x23E9 and <= 0x23EC => true,
                0x23F0 or 0x23F3 => true,

                // Small squares that are emoji-default (their larger and outlined siblings are not).
                0x25FD or 0x25FE => true,

                // Black/white large squares, star, hollow circle — 2B50 is the singleton the old
                // two-range test fell straight through.
                0x2B1B or 0x2B1C or 0x2B50 or 0x2B55 => true,

                // Wavy dash, part alternation mark, circled/squared ideographs.
                0x3030 or 0x303D or 0x3297 or 0x3299 => true,

                _ => false,
            };
        }

        /// <summary>
        /// Measures, packs and rasterizes a glyph into the atlas. Returns null without touching
        /// <c>_entries</c> when it did not fit, so the caller can decide how to evict. Must be called
        /// under <c>_lock</c>.
        /// </summary>
        /// <param name="tooLargeForAtlas">
        /// True when the glyph is larger than an entire atlas surface and so can never fit, however
        /// much is evicted. Distinguished from ordinary overflow because the caller's response has to
        /// differ: evicting is pointless and resetting every frame is worse than not caching it.
        /// </param>
        private GlyphSprite? RasterizeAndPack(GlyphKey key, out bool tooLargeForAtlas)
        {
            tooLargeForAtlas = false;
            string text = key.Text;

            var type = WantsColorGlyph(text) ? AtlasType.Color : AtlasType.Alpha8;

            // Use physically scaled font for the atlas to ensure bit-perfect sharpness
            float physicalSize = key.Size * key.Scale;
            using var physFont = new SKFont(key.Typeface, physicalSize);
            physFont.Embolden = key.Embolden;
            physFont.Edging = SKFontEdging.Antialias;
            physFont.Hinting = SKFontHinting.Full;
            physFont.Subpixel = true;

            // #172 item 2: pack the *ink* bounds, not the advance box. The old box was
            // ceil(MeasureText) wide by ceil(descent - ascent) tall with the glyph drawn at
            // y = round(-ascent), which silently cropped anything reaching outside it — measured in
            // Cascadia Code at 14px, that is Ã Å Ñ Õ Ĩ Ũ losing the top row of their diacritic, ď its
            // rightmost column and ĥ its leftmost; at 1.5x scaling, 62 glyphs in Latin-1 + Latin
            // Extended-A. Ink bounds are exact by construction, and usually *smaller* than the advance
            // box vertically, so the atlas also packs denser.
            physFont.MeasureText(text, out SKRect bounds);

            int left;
            int top;
            int w;
            int h;
            if (bounds.IsEmpty)
            {
                // No ink at all (a space, or a glyph the typeface draws as nothing). A 1x1
                // transparent sprite blits to nothing, which is the correct result and far smaller
                // than the blank advance-width box this used to reserve.
                left = 0;
                top = 0;
                w = 1;
                h = 1;
            }
            else
            {
                left = (int)Math.Floor(bounds.Left);
                top = (int)Math.Floor(bounds.Top);
                w = Math.Max(1, (int)Math.Ceiling(bounds.Right) - left);
                h = Math.Max(1, (int)Math.Ceiling(bounds.Bottom) - top);
            }

            // The old single surface's limit, kept: such a glyph is drawn without the atlas.
            if (w >= GlyphAtlas.AtlasSize || h >= GlyphAtlas.AtlasSize)
            {
                tooLargeForAtlas = true;
                return null;
            }

            var slot = _atlas.Pack(w, h, type);
            if (slot == null) return null;

            // Draw in a colour from the glyph's luminance class, not always white: Skia shapes the
            // antialiased edge for the colour it draws in (see LuminanceClassOf). Colour glyphs stay
            // white as before.
            SKColor rasterColor = key.LuminanceClass == ColorGlyphClass
                ? SKColors.White
                : _luminanceClasses[key.LuminanceClass].Representative;

            _atlas.DrawGlyph(slot.Value, (canvas) =>
            {
                using var paint = new SKPaint
                {
                    IsAntialias = true,
                    Color = rasterColor,
                };
                // Shift the pen so the ink's top-left lands on the sprite's top-left.
                canvas.DrawText(text, -left, -top, physFont, paint);

                if (type == AtlasType.Alpha8 && rasterColor != SKColors.White)
                {
                    // DrawAtlas tints with Modulate, which multiplies the sprite's RGB too, so the
                    // mask has to be white coverage. SrcIn keeps the shaped alpha and whitens the rest.
                    using var whiten = new SKPaint { Color = SKColors.White, BlendMode = SKBlendMode.SrcIn };
                    canvas.DrawRect(0, 0, w, h, whiten);
                }
            }, type);

            // The page's published image predates this glyph: until the next one, it is drawn from a delta.
            long version = NotePageDraw(type, slot.Value.Page, slot.Value.Rect);
            NoteAtlasBytes();
            return new GlyphSprite(slot.Value.Rect, type, left, top, slot.Value.Page, version);
        }

        /// <summary>
        /// Which edge shaping Skia gives a glyph drawn in <paramref name="foreground"/>, as an index
        /// into <c>_luminanceClasses</c>. Must be called under <c>_lock</c>.
        /// </summary>
        /// <remarks>
        /// Skia adjusts antialiased coverage by the luminance of the text colour, so that light text
        /// on dark and dark text on light both look crisp: light text gets heavier edge pixels, dark
        /// text lighter ones. The atlas used to rasterize every glyph in white, so in a light theme
        /// dark text was tinted from a mask shaped for white text and came out soft, with edge pixels
        /// up to ~1.8x the coverage Skia itself would draw.
        ///
        /// There are only a few distinct shapings (four on macOS, from a luminance quantized to a few
        /// bits), but the colour-to-shaping mapping is Skia- and platform-internal: no standard luma
        /// formula reproduces it on CoreText. So rather than re-derive it, ask Skia: draw a probe glyph
        /// in the colour, and classes are the distinct probe masks seen so far. The first colour seen
        /// for a class becomes its representative and the colour that class's glyphs are rasterized
        /// in, which by construction yields the same mask as drawing in the real colour. One probe per
        /// distinct opaque colour, memoized.
        /// </remarks>
        private byte LuminanceClassOf(SKColor foreground)
        {
            // Alpha does not select the shaping, and the representative must be opaque or the mask
            // would carry the alpha and be dimmed twice once DrawAtlas tints it.
            SKColor opaque = foreground.WithAlpha(255);
            uint rgb = (uint)opaque;
            if (_luminanceClassByColor.TryGetValue(rgb, out byte known)) return known;

            byte cls = ClassifyByProbe(opaque);
            if (_luminanceClassByColor.Count >= MaxMemoizedColors) _luminanceClassByColor.Clear();
            _luminanceClassByColor[rgb] = cls;
            return cls;
        }

        private byte ClassifyByProbe(SKColor color)
        {
            if (_probeUnusable) return 0;

            byte[]? probe = RasterizeProbe(color);
            if (probe == null)
            {
                // No partially covered pixels to tell shapings apart (no usable default typeface).
                // Fall back to a single white class, which is the old behaviour. Classes already in
                // use stay, since atlas entries refer to them by index.
                if (_luminanceClasses.Count == 0)
                {
                    _probeUnusable = true;
                    _luminanceClasses.Add(new LuminanceClass(SKColors.White, Array.Empty<byte>()));
                }
                return 0;
            }

            for (int i = 0; i < _luminanceClasses.Count; i++)
            {
                if (_luminanceClasses[i].Probe.AsSpan().SequenceEqual(probe)) return (byte)i;
            }

            // Bounded well below ColorGlyphClass by Skia's handful of shapings; if that ever stops
            // holding, sharing the last class only costs slightly off edge shaping, not wrong output.
            if (_luminanceClasses.Count >= ColorGlyphClass) return (byte)(_luminanceClasses.Count - 1);

            _luminanceClasses.Add(new LuminanceClass(color, probe));
            return (byte)(_luminanceClasses.Count - 1);
        }

        /// <summary>The probe glyph's coverage in <paramref name="color"/>, or null if it has no edge.</summary>
        private byte[]? RasterizeProbe(SKColor color)
        {
            // Same surface type as the atlas, so Skia picks its shaping the same way.
            _probeSurface ??= SKSurface.Create(new SKImageInfo(ProbeExtent, ProbeExtent, SKColorType.Rgba8888));
            _probeFont ??= new SKFont(SKTypeface.Default, ProbeSize) { Edging = SKFontEdging.Antialias };
            if (_probeSurface == null) return null;

            SKCanvas canvas = _probeSurface.Canvas;
            canvas.Clear(SKColors.Transparent);
            using (var paint = new SKPaint { IsAntialias = true, Color = color })
            {
                canvas.DrawText(ProbeText, 4, ProbeExtent - 12, _probeFont, paint);
            }

            using SKPixmap pixels = _probeSurface.PeekPixels();
            ReadOnlySpan<byte> rgba = pixels.GetPixelSpan();
            var coverage = new byte[ProbeExtent * ProbeExtent];
            bool anyPartial = false;
            for (int i = 0; i < coverage.Length; i++)
            {
                byte a = rgba[i * 4 + 3];
                coverage[i] = a;
                if (a is > 0 and < 255) anyPartial = true;
            }

            return anyPartial ? coverage : null;
        }

        // Reset the atlas and re-pack only the most-recently-used half of the cached glyphs,
        // dropping the cold remainder. Bounds the overflow cost to ~half the working set instead
        // of re-rasterizing everything, while keeping hot glyphs resident. Must be called under _lock.
        private void RebuildRetainingHotEntries()
        {
            List<KeyValuePair<GlyphKey, CacheEntry>> kept = _entries
                .OrderByDescending(kv => kv.Value.LastUsed)
                .Take(Math.Max(1, _entries.Count / 2))
                .ToList();

            RetireAllPageImages();
            _atlas.Reset();
            NoteAtlasBytes();
            _entries.Clear();

            foreach (var kv in kept)
            {
                var packed = RasterizeAndPack(kv.Key, out bool tooLarge);
                if (packed == null)
                {
                    // An oversized glyph can never be re-packed, but the rest of the working set
                    // still can, so skip it rather than abandoning the rebuild.
                    if (tooLarge) continue;
                    break; // ran out of room again — drop the rest (coldest first)
                }

                _entries[kv.Key] = new CacheEntry
                {
                    Rect = packed.Value.Rect,
                    Type = packed.Value.Type,
                    Page = packed.Value.Page,
                    Version = packed.Value.Version,
                    OffsetX = packed.Value.OffsetX,
                    OffsetY = packed.Value.OffsetY,
                    LastUsed = kv.Value.LastUsed
                };
            }

            RendererStatistics.RecordGlyphAtlasReset();
        }

        private bool _disposed;

        /// <summary>
        /// Per page: the image published at the last frame start, and what was drawn into the page since.
        /// </summary>
        /// <remarks>
        /// Sprites rasterized before the page was published are drawn from <see cref="Published"/>. Those
        /// added since are drawn from small <see cref="Deltas"/>: copies of just the region drawn into since
        /// the last image. So a frame that rasterizes many glyphs copies, uploads and lets pictures keep at
        /// most one image of each page plus a few small regions, instead of one page image per flush.
        /// </remarks>
        private sealed class PageState
        {
            public SKImage? Published;
            public long PublishedVersion;
            public long Version;
            public readonly List<(long Version, SKRectI Rect)> Pending = new();

            /// <summary>How many of <see cref="Pending"/> a delta already covers (they are in version order).</summary>
            public int CoveredPending;

            /// <summary>Contiguous, ascending version ranges, so a lookup is a binary search.</summary>
            public readonly List<Delta> Deltas = new();
        }

        private readonly record struct Delta(long FromExclusive, long ToInclusive, SKImage Image, SKRectI Bounds);

        /// <summary>
        /// Deltas a page may collect before it is published mid-frame. A live view publishes at every frame start
        /// (<see cref="BeginFrame"/>) and makes at most one delta per batch flush, far fewer than this; the bound
        /// only keeps a cache that never sees a frame from growing without limit.
        /// </summary>
        private const int MaxDeltasWithoutAFrame = 4096;

        private readonly List<PageState> _alphaPages = new();
        private readonly List<PageState> _colorPages = new();

        // Page images of layouts dropped since the last DrainDisposals, by the epoch they belonged to.
        private readonly Dictionary<long, (List<SKImage> Alpha, List<SKImage> Color)> _retiredLayouts = new();
        private long _epoch;

        /// <summary>
        /// Changes whenever the atlas layout is dropped (overflow rebuild, <see cref="Clear"/>), after which
        /// earlier sprites' pages and rects no longer describe the current pages. A caller batching sprites
        /// draws them with <see cref="ResolveSpriteImage"/> and the epoch it got them in.
        /// </summary>
        public long Epoch => Interlocked.Read(ref _epoch);

        /// <summary>
        /// Frame start, after <see cref="DrainDisposals"/>: publishes one image of each page drawn into since
        /// its last image. Optional: without it, sprites are served from delta images alone.
        /// </summary>
        public void BeginFrame()
        {
            lock (_lock)
            {
                if (_disposed) return;
                PublishChangedPages(AtlasType.Alpha8);
                PublishChangedPages(AtlasType.Color);
            }
        }

        private void PublishChangedPages(AtlasType type)
        {
            var pages = PageStates(type);
            int existing = Math.Min(pages.Count, _atlas.PageCount(type));
            for (int page = 0; page < existing; page++)
            {
                if (pages[page].Version != pages[page].PublishedVersion || pages[page].Published == null)
                {
                    Publish(type, page);
                }
            }
        }

        /// <summary>
        /// A complete, current image of one page, for reading its pixels. The cache owns it: do not
        /// dispose it. To draw sprites, use <see cref="ResolveSpriteImage"/>.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">The page does not exist (now): a page number from before a <see cref="Clear"/>.</exception>
        public SKImage GetAtlasImage(AtlasType type, int page)
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ArgumentOutOfRangeException.ThrowIfNegative(page);
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(page, _atlas.PageCount(type));
                return CurrentPageImage(type, page);
            }
        }

        /// <summary>
        /// The image to draw <paramref name="sprite"/> from, obtained in <paramref name="epoch"/>, and the
        /// offset to subtract from its rect. Null when that layout is gone. An earlier epoch's images stay
        /// available until the next <see cref="DrainDisposals"/>, so a batch that straddles an overflow
        /// rebuild still draws what it packed. The cache owns the image: do not dispose it.
        /// </summary>
        public SKImage? ResolveSpriteImage(GlyphSprite sprite, long epoch, out SKPointI origin)
        {
            origin = default;
            lock (_lock)
            {
                if (epoch != _epoch)
                {
                    if (!_retiredLayouts.TryGetValue(epoch, out var layout)) return null;
                    var retired = sprite.Type == AtlasType.Alpha8 ? layout.Alpha : layout.Color;
                    return sprite.Page < retired.Count ? retired[sprite.Page] : null;
                }

                var pages = PageStates(sprite.Type);
                if (sprite.Page >= pages.Count) return null;
                var state = pages[sprite.Page];
                if (state.Published != null && sprite.Version <= state.PublishedVersion) return state.Published;

                if (FindDelta(state.Deltas, sprite.Version) is { } found)
                {
                    origin = new SKPointI(found.Bounds.Left, found.Bounds.Top);
                    return found.Image;
                }

                if (state.Deltas.Count >= MaxDeltasWithoutAFrame)
                {
                    return Publish(sprite.Type, sprite.Page);
                }

                var added = AddDelta(sprite.Type, sprite.Page, state);
                if (added is not { } d) return CurrentPageImage(sprite.Type, sprite.Page);
                origin = new SKPointI(d.Bounds.Left, d.Bounds.Top);
                return d.Image;
            }
        }

        private static Delta? FindDelta(List<Delta> deltas, long version)
        {
            int lo = 0, hi = deltas.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >>> 1;
                var delta = deltas[mid];
                if (version <= delta.FromExclusive) hi = mid - 1;
                else if (version > delta.ToInclusive) lo = mid + 1;
                else return delta;
            }

            return null;
        }

        /// <summary>
        /// The image a page was published with at frame start and the newest version it holds, for drawing every
        /// sprite at or below that version with one lookup. Sprites newer than that need
        /// <see cref="ResolveSpriteImage"/>. An earlier epoch's layout is complete, so its version is unbounded.
        /// False when there is no such image.
        /// </summary>
        public bool TryGetPublishedPage(AtlasType type, int page, long epoch, out SKImage image, out long version)
        {
            lock (_lock)
            {
                if (epoch != _epoch)
                {
                    version = long.MaxValue;
                    var retired = _retiredLayouts.TryGetValue(epoch, out var layout) ? (type == AtlasType.Alpha8 ? layout.Alpha : layout.Color) : null;
                    image = retired != null && page < retired.Count ? retired[page] : null!;
                    return image != null;
                }

                var pages = PageStates(type);
                if (page < pages.Count && pages[page].Published is { } published)
                {
                    image = published;
                    version = pages[page].PublishedVersion;
                    return true;
                }

                image = null!;
                version = 0;
                return false;
            }
        }

        /// <summary>
        /// Copies the region drawn into since the last image or delta: only glyphs no delta covers yet, so a frame
        /// that rasterizes many glyphs copies each region once. Must be called under <c>_lock</c>.
        /// </summary>
        private Delta? AddDelta(AtlasType type, int page, PageState state)
        {
            long from = state.Deltas.Count > 0 ? state.Deltas[^1].ToInclusive : (state.Published != null ? state.PublishedVersion : 0);
            SKRectI bounds = SKRectI.Empty;
            for (int i = state.CoveredPending; i < state.Pending.Count; i++)
            {
                var (version, rect) = state.Pending[i];
                if (version <= from) continue;
                bounds = bounds.IsEmpty ? rect : SKRectI.Union(bounds, rect);
            }

            if (bounds.IsEmpty) return null;
            state.CoveredPending = state.Pending.Count;
            SKImage image = _atlas.GenerateRegionImage(type, page, ref bounds);
            var delta = new Delta(from, state.Version, image, bounds);
            state.Deltas.Add(delta);
            return delta;
        }

        /// <summary>Must be called under <c>_lock</c>, for a page that exists.</summary>
        private SKImage CurrentPageImage(AtlasType type, int page)
        {
            var state = StateOf(type, page);
            return state.Published != null && state.PublishedVersion == state.Version ? state.Published : Publish(type, page);
        }

        /// <summary>Replaces the page's image with a current one and drops its deltas. Must be called under <c>_lock</c>.</summary>
        private SKImage Publish(AtlasType type, int page)
        {
            var state = StateOf(type, page);

            // The replacement first: with no draw since, the surface hands back the image it already gave out, and a
            // delta that covered the whole page is that same image. It must not be queued for disposal with the
            // images it replaces.
            SKImage published = _atlas.GeneratePageImage(type, page);
            _pagePublications++;
            if (state.Published != null && !ReferenceEquals(state.Published, published)) _disposalQueue.Add(state.Published);
            foreach (var delta in state.Deltas)
            {
                if (!ReferenceEquals(delta.Image, published)) _disposalQueue.Add(delta.Image);
            }

            state.Deltas.Clear();
            state.Pending.Clear();
            state.CoveredPending = 0;
            state.Published = published;
            state.PublishedVersion = state.Version;
            return published;
        }

        private List<PageState> PageStates(AtlasType type) => type == AtlasType.Alpha8 ? _alphaPages : _colorPages;

        private PageState StateOf(AtlasType type, int page)
        {
            var pages = PageStates(type);
            while (pages.Count <= page) pages.Add(new PageState());
            return pages[page];
        }

        /// <summary>Records a glyph drawn into a page and returns its version. Must be called under <c>_lock</c>.</summary>
        private long NotePageDraw(AtlasType type, int page, SKRect rect)
        {
            var state = StateOf(type, page);
            state.Version++;
            state.Pending.Add((state.Version, SKRectI.Ceiling(rect)));
            return state.Version;
        }

        /// <summary>
        /// Must be called under <c>_lock</c>, before the atlas pages are dropped. Keeps a complete image of
        /// every page for sprites still waiting in a caller's batch, queues every image for disposal, and
        /// starts a new epoch.
        /// </summary>
        private void RetireAllPageImages()
        {
            var alpha = RetirePageImages(AtlasType.Alpha8);
            var color = RetirePageImages(AtlasType.Color);
            // Only a layout with pages can have sprites waiting to be drawn from it. Repeated font changes on a hidden
            // pane, which never drains, must not pile up empty entries.
            if (alpha.Count > 0 || color.Count > 0) _retiredLayouts[_epoch] = (alpha, color);
            Interlocked.Increment(ref _epoch);
        }

        private List<SKImage> RetirePageImages(AtlasType type)
        {
            var retired = new List<SKImage>();
            int pages = _atlas.PageCount(type);
            for (int page = 0; page < pages; page++)
            {
                retired.Add(CurrentPageImage(type, page));
            }

            foreach (var state in PageStates(type))
            {
                if (state.Published != null) _disposalQueue.Add(state.Published);
                foreach (var delta in state.Deltas) _disposalQueue.Add(delta.Image);
            }

            PageStates(type).Clear();
            return retired;
        }

        /// <summary>True once <see cref="Dispose"/> has run.</summary>
        public bool IsDisposed
        {
            get
            {
                lock (_lock)
                {
                    return _disposed;
                }
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                // A font change can still reach a view whose caches its last draw operation disposed (#644).
                if (_disposed) return;
                ClearInternal();
            }
        }

        private void ClearInternal()
        {
            _entries.Clear();
            RetireAllPageImages();
            _atlas.Reset();
            NoteAtlasBytes();
        }

        public void DrainDisposals()
        {
            SKImage[] toDispose;
            lock (_lock)
            {
                _retiredLayouts.Clear();
                if (_disposalQueue.Count == 0) return;
                toDispose = _disposalQueue.ToArray();
                _disposalQueue.Clear();
            }

            foreach (var img in toDispose)
            {
                img.Dispose();
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                _entries.Clear();

                // Unlike a clear, nothing can draw from this layout afterwards, so its images go now rather than
                // being retired: snapshotting a page drawn into since its last publication would only be thrown away.
                foreach (var state in _alphaPages.Concat(_colorPages))
                {
                    state.Published?.Dispose();
                    foreach (var delta in state.Deltas) delta.Image.Dispose();
                }

                _alphaPages.Clear();
                _colorPages.Clear();
                foreach (var img in _disposalQueue) img.Dispose();
                _retiredLayouts.Clear();
                _disposalQueue.Clear();

                _atlas.Dispose();
                NoteAtlasBytes();
                _probeSurface?.Dispose();
                _probeFont?.Dispose();
                _probeSurface = null;
                _probeFont = null;
            }

            GC.SuppressFinalize(this);
        }
    }
}
