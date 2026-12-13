using System;
using System.Runtime.InteropServices;
using HarfBuzzSharp;
using SkiaSharp;
using SkiaSharp.HarfBuzz;
using Buffer = HarfBuzzSharp.Buffer;

namespace Ntilde.Rendering
{
    /// <summary>
    /// <see cref="SKShaper"/>, except that HarfBuzz reads the typeface's tables one at a time as shaping needs them.
    /// </summary>
    /// <remarks>
    /// <see cref="SKShaper"/> hands HarfBuzz the whole font file: <c>SKTypeface.OpenStream</c>, which on macOS
    /// assembles every table into one block of memory. For a CJK fallback such as PingFang that was a single
    /// 183 MB allocation, and the draw operation built a new shaper every frame it shaped a run. Shaping needs a
    /// handful of tables (cmap, the metrics, GSUB/GPOS/GDEF or morx), not the outlines, so a face built from
    /// <c>hb_face_create_for_tables</c> holds a few MB.
    ///
    /// <see cref="Shape(Buffer, float, float, SKFont)"/> and <see cref="DrawShapedText"/> reproduce SkiaSharp.HarfBuzz
    /// 3.119.1's <c>SKShaper.Shape</c> and <c>CanvasExtensions.DrawShapedText</c> line for line, including the
    /// 512-unit HarfBuzz scale callers rely on, so output is unchanged.
    /// </remarks>
    public sealed class TextShaper : IDisposable
    {
        /// <summary>SkiaSharp.HarfBuzz's <c>SKShaper.FONT_SIZE_SCALE</c>.</summary>
        public const int FontSizeScale = 512;

        private readonly Font _hbFont;

        public TextShaper(SKTypeface typeface)
        {
            Typeface = typeface ?? throw new ArgumentNullException(nameof(typeface));
            using var face = new Face((_, tag) => LoadTable(typeface, tag));
            face.UnitsPerEm = typeface.UnitsPerEm;
            _hbFont = new Font(face);
            _hbFont.SetScale(FontSizeScale, FontSizeScale);
            _hbFont.SetFunctionsOpenType();
        }

        public SKTypeface Typeface { get; }

        /// <summary>
        /// One table, read straight from the typeface into memory the blob owns (no managed copy). HarfBuzz takes
        /// ownership of the returned blob's handle and destroys it, which runs the release callback; the managed
        /// wrapper is deliberately not disposed.
        /// </summary>
        private static Blob? LoadTable(SKTypeface typeface, Tag tag)
        {
            int size = typeface.GetTableSize((uint)tag);
            if (size <= 0) return null;
            IntPtr memory = Marshal.AllocHGlobal(size);
            if (!typeface.TryGetTableData((uint)tag, 0, size, memory))
            {
                Marshal.FreeHGlobal(memory);
                return null;
            }

            var blob = new Blob(memory, size, MemoryMode.ReadOnly, () => Marshal.FreeHGlobal(memory));
            blob.MakeImmutable();
            return blob;
        }

        public SKShaper.Result Shape(Buffer buffer, SKFont font) => Shape(buffer, 0, 0, font);

        public SKShaper.Result Shape(Buffer buffer, float xOffset, float yOffset, SKFont font)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            ArgumentNullException.ThrowIfNull(font);

            _hbFont.Shape(buffer);

            int len = buffer.Length;
            var info = buffer.GlyphInfos;
            var pos = buffer.GlyphPositions;

            float textSizeY = font.Size / FontSizeScale;
            float textSizeX = textSizeY * font.ScaleX;

            var points = new SKPoint[len];
            var clusters = new uint[len];
            var codepoints = new uint[len];
            float xOffsetStart = xOffset;

            for (int i = 0; i < len; i++)
            {
                codepoints[i] = info[i].Codepoint;
                clusters[i] = info[i].Cluster;
                points[i] = new SKPoint(
                    xOffset + pos[i].XOffset * textSizeX,
                    yOffset - pos[i].YOffset * textSizeY);
                xOffset += pos[i].XAdvance * textSizeX;
                yOffset += pos[i].YAdvance * textSizeY;
            }

            return new SKShaper.Result(codepoints, clusters, points, xOffset - xOffsetStart);
        }

        public SKShaper.Result Shape(string text, SKFont font) => Shape(text, 0, 0, font);

        public SKShaper.Result Shape(string text, float xOffset, float yOffset, SKFont font)
        {
            if (string.IsNullOrEmpty(text)) return new SKShaper.Result();

            using var buffer = new Buffer();
            buffer.AddUtf8(text);
            buffer.GuessSegmentProperties();
            return Shape(buffer, xOffset, yOffset, font);
        }

        /// <summary><c>CanvasExtensions.DrawShapedText(canvas, shaper, text, x, y, font, paint)</c> with left alignment.</summary>
        public void DrawShapedText(SKCanvas canvas, string text, float x, float y, SKFont font, SKPaint paint, float? rightToLeftWidth = null)
        {
            if (string.IsNullOrEmpty(text)) return;
            ArgumentNullException.ThrowIfNull(canvas);
            ArgumentNullException.ThrowIfNull(paint);

            font.Typeface = Typeface;
            SKShaper.Result result;
            if (rightToLeftWidth.HasValue)
            {
                using var buffer = new Buffer();
                // Give HarfBuzz the logical run so contextual Arabic forms are retained.
                buffer.AddUtf8(text);
                buffer.GuessSegmentProperties();
                buffer.Direction = Direction.RightToLeft;
                result = Shape(buffer, font);
            }
            else result = Shape(text, x, y, font);

            using var builder = new SKTextBlobBuilder();
            var run = builder.AllocateRawPositionedRun(font, result.Codepoints.Length, null);
            var glyphs = run.Glyphs;
            var positions = run.Positions;
            for (int i = 0; i < result.Codepoints.Length; i++)
            {
                glyphs[i] = (ushort)result.Codepoints[i];
                positions[i] = result.Points[i];
            }

            using var blob = builder.Build();
            if (rightToLeftWidth is float width)
            {
                // Place the shaped ink in the cells reserved for this bidi run.
                canvas.Save();
                canvas.Translate(x, y);
                if (result.Width > 0) canvas.Scale(width / result.Width, 1);
                canvas.DrawText(blob, 0, 0, paint);
                canvas.Restore();
            }
            else canvas.DrawText(blob, 0, 0, paint);
        }

        /// <summary>True once <see cref="Dispose"/> has run.</summary>
        public bool IsDisposed { get; private set; }

        public void Dispose()
        {
            IsDisposed = true;
            _hbFont.Dispose();
        }
    }
}
