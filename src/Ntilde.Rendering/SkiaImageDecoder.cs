using System;
using System.IO;
using Ntilde.VT;
using SkiaSharp;

namespace Ntilde.Rendering
{
    /// <summary>
    /// Decodes inline image payloads (DCS sixel bodies, Kitty/iTerm2 image bytes) into the
    /// bitmap handles the terminal draws. Handles are <see cref="SKBitmap"/> or, when explicitly
    /// requested for SIXEL, <see cref="DeferredSixelImage"/> materialized by the renderer.
    /// </summary>
    public sealed class SkiaImageDecoder : IImageDecoder, INativeSixelDecoder
    {
        /// <summary>
        /// Largest declared width/height (in pixels) this decoder will materialize, applied
        /// from the container header BEFORE any pixels are decoded. Mirrors AnsiParser's
        /// post-decode guard: without a pre-decode bound, a small compressed payload can
        /// declare enormous dimensions and force the full allocation during decode, before
        /// the parser ever gets the chance to reject it. Sixel carries no size it is bound to
        /// honour, so its data is clipped to this bound while it decodes instead
        /// (<see cref="SixelDecoder.MaxPixelDimension"/>).
        /// </summary>
        public int MaxPixelDimension { get; set; } = SixelDecoder.DefaultMaxPixelDimension;

        /// <summary>Retain SIXEL source and allocate its bitmap only when a renderer first needs it.</summary>
        public bool DeferSixelDecoding { get; init; }
        public SixelSourceBudget SixelSources { get; init; } = new();

        public object? DecodeImageBytes(byte[] imageData, out int pixelWidth, out int pixelHeight)
        {
            pixelWidth = 0;
            pixelHeight = 0;

            if (imageData == null || imageData.Length == 0)
            {
                return null;
            }

            // Sniffs the container (PNG/JPEG/WebP/...). Undecodable data must surface as a
            // decode failure (null), never an exception — the payload is remote-controlled
            // input handed over mid-parse.
            SKBitmap? bitmap;
            try
            {
                using var stream = new MemoryStream(imageData);
                using SKCodec? codec = SKCodec.Create(stream);
                if (codec == null)
                {
                    return null;
                }

                // Header check before materialization: rejecting here costs bytes, not the
                // width x height x 4 allocation the full decode would make.
                if (codec.Info.Width > MaxPixelDimension || codec.Info.Height > MaxPixelDimension)
                {
                    return null;
                }

                bitmap = SKBitmap.Decode(codec);
            }
            catch (Exception)
            {
                return null;
            }

            if (bitmap == null)
            {
                return null;
            }

            pixelWidth = bitmap.Width;
            pixelHeight = bitmap.Height;
            return bitmap;
        }

        public object? DecodeSixel(string sixelData, out int pixelWidth, out int pixelHeight)
        {
            pixelWidth = 0;
            pixelHeight = 0;

            if (string.IsNullOrEmpty(sixelData))
            {
                return null;
            }

            if (DeferSixelDecoding)
            {
                (pixelWidth, pixelHeight) = SixelGeometry.Measure(sixelData, MaxPixelDimension);
                if (pixelWidth <= 0 || pixelHeight <= 0) return null;
                var source = SixelSources.Retain(sixelData);
                return source.Data is null ? null : new DeferredSixelImage(source, MaxPixelDimension);
            }

            SKBitmap? bitmap = new SixelDecoder { MaxPixelDimension = MaxPixelDimension }.Decode(sixelData);
            if (bitmap == null)
            {
                return null;
            }

            pixelWidth = bitmap.Width;
            pixelHeight = bitmap.Height;
            return bitmap;
        }

        public object? DecodeSixel(SixelSource source, out int pixelWidth, out int pixelHeight)
        {
            pixelWidth = pixelHeight = 0;
            if (source.DecodeData is not { } data) return null;
            if (!DeferSixelDecoding) return DecodeSixel(data, out pixelWidth, out pixelHeight);
            (pixelWidth, pixelHeight) = SixelGeometry.Measure(data, MaxPixelDimension);
            return pixelWidth > 0 && pixelHeight > 0 ? new DeferredSixelImage(source, MaxPixelDimension) : null;
        }

        /// <summary>
        /// Creates a deferred native owner only when retained source geometry matches its predecode reservation.
        /// </summary>
        INativeSixelImage? INativeSixelDecoder.DecodeNativeSixel(SixelSource source, NativeSixelAllocation allocation)
        {
            if (source.DecodeData is not { } data || data.Length != allocation.SourceChars ||
                allocation.Width > MaxPixelDimension || allocation.Height > MaxPixelDimension ||
                SixelGeometry.Measure(data) != (allocation.Width, allocation.Height)) return null;
            return new NativeSixelImage(source, allocation);
        }

        /// <summary>The owner <see cref="INativeSixelDecoder.DecodeNativeSixel"/> would make now: this decoder's own kind, within its present pixel limit, for a source of that geometry.</summary>
        bool INativeSixelDecoder.AcceptsExistingNativeSixel(INativeSixelImage existing) =>
            existing is NativeSixelImage { Source.DecodeData: { } data, Allocation: var allocation } &&
            data.Length == allocation.SourceChars &&
            allocation.Width <= MaxPixelDimension && allocation.Height <= MaxPixelDimension &&
            SixelGeometry.Measure(data) == (allocation.Width, allocation.Height);

        public bool TryReadPixels(object handle, out byte[] rgba, out int pixelWidth, out int pixelHeight)
        {
            rgba = [];
            pixelWidth = pixelHeight = 0;
            // A disposed bitmap reports a zero native handle without throwing, and reading through it would fault the process.
            if (handle is not SKBitmap { Handle: not 0 } bitmap) return false;
            try
            {
                if (bitmap.IsNull || bitmap.Width <= 0 || bitmap.Height <= 0 || bitmap.Width > MaxPixelDimension || bitmap.Height > MaxPixelDimension) return false;
                var info = new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
                byte[] pixels = new byte[checked(info.Width * info.Height * 4)];
                var pin = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
                try
                {
                    // Skia converts from whatever the bitmap holds (premultiplied BGRA from a container decode, unpremultiplied from a raw frame).
                    using SKPixmap? pixmap = bitmap.PeekPixels();
                    if (pixmap is null || !pixmap.ReadPixels(info, pin.AddrOfPinnedObject(), info.RowBytes, 0, 0)) return false;
                }
                finally { pin.Free(); }
                rgba = pixels;
                (pixelWidth, pixelHeight) = (info.Width, info.Height);
                return true;
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or OverflowException)
            {
                // A handle the buffer retired between lookup and read: not readable, not an error.
                return false;
            }
        }

        public object? DecodeRawImage(byte[] data, int bytesPerPixel, int width, int height, out int pixelWidth, out int pixelHeight)
        {
            pixelWidth = 0;
            pixelHeight = 0;

            if (data == null || data.Length == 0)
            {
                return null;
            }

            if (bytesPerPixel != 3 && bytesPerPixel != 4)
            {
                return null;
            }

            if (width <= 0 || height <= 0 || width > MaxPixelDimension || height > MaxPixelDimension)
            {
                return null;
            }

            long expected = (long)width * height * bytesPerPixel;
            if (data.LongLength != expected)
            {
                return null;
            }

            // Raw kitty payloads are top-down RGB/RGBA; the surface we hand the renderer is
            // BGRA8888. Build the swizzled buffer separately so a malformed length can never
            // leave a partially-written bitmap behind.
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            var bitmap = new SKBitmap(info);
            byte[] bgra = new byte[checked(width * height * 4)];
            try
            {
                int src = 0;
                for (int dst = 0; dst < bgra.Length; dst += 4)
                {
                    bgra[dst] = data[src + 2];     // B
                    bgra[dst + 1] = data[src + 1]; // G
                    bgra[dst + 2] = data[src];     // R
                    bgra[dst + 3] = bytesPerPixel == 4 ? data[src + 3] : (byte)0xFF;
                    src += bytesPerPixel;
                }

                System.Runtime.InteropServices.Marshal.Copy(
                    bgra, 0, bitmap.GetPixels(), bgra.Length);
            }
            catch (Exception)
            {
                bitmap.Dispose();
                return null;
            }

            pixelWidth = width;
            pixelHeight = height;
            return bitmap;
        }
    }
}
