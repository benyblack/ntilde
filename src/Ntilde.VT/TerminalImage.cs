using System;

namespace Ntilde.VT
{
    public class TerminalImage
    {
        public Guid ImageId { get; }
        public int CellX { get; set; }
        public int CellY { get; set; }
        public int CellWidth { get; }
        public int CellHeight { get; }
        public int ZIndex { get; set; }

        public bool IsSixelImage { get; internal set; }
        /// <summary>Creation-time reservation facts; null for generic/legacy/transferred placements.</summary>
        public SixelPlacementProvenance? SixelPlacement { get; internal init; }
        /// <summary>Persisted production raster intent; absent for every legacy/non-SIXEL placement.</summary>
        public SixelRasterIntent? NativeRaster { get; internal set; }
        /// <summary>Placement-requested aspect fit; false for legacy constructors and restored SIXEL.</summary>
        public bool PreserveAspectRatio { get; internal set; }
        /// <summary>Rows irreversibly clipped from the bitmap at scrolling/page boundaries.</summary>
        public int ClipTopRows { get; internal set; }
        public int ClipBottomRows { get; internal set; }
        public int ClipRightColumns { get; internal set; }

        public SixelSource? SixelSource { get; internal set; }
        public object ImageHandle { get; internal set; }

        /// <summary>
        /// A native SIXEL placement a state import restored without its raster, because owners the import was
        /// replacing still held the admission credit: it keeps its source and layout and draws nothing until
        /// <c>TerminalBuffer.AdmitAwaitingNativeSixels</c> finds the credit returned. Never set by parsing: a
        /// placement the stream itself could not get credit for stays as the stream left it.
        /// </summary>
        internal bool AwaitsNativeAdmission { get; set; }

        public bool IsSticky { get; set; } = true;

        /// <summary>
        /// True when the image was placed while the alternate screen was active.
        /// Alt-screen images use viewport-relative <see cref="CellY"/>; main-screen
        /// images use absolute rows (scrollback + viewport). Set by
        /// <c>TerminalBuffer.AddImage</c>.
        /// </summary>
        public bool IsAltScreenImage { get; set; }

        /// <summary>
        /// The Kitty graphics image id (<c>i=</c>) for this placement. Zero denotes an
        /// anonymous Kitty image; null identifies other image protocols. Retained Kitty
        /// data owns its opaque handle while placements borrow it. Image numbers
        /// (<c>I=</c>) and newest-number lookup belong to the retained asset registry.
        /// </summary>
        public uint? KittyImageId { get; set; }

        /// <summary>Optional Kitty placement identity, distinct from the retained image id.</summary>
        public uint? KittyPlacementId { get; internal set; }

        internal KittyImageAsset? KittyAsset { get; set; }

        /// <summary>An iTerm2 image's bytes as sent, kept for snapshots when the parser retains image sources (#838).</summary>
        internal ImageSource? EncodedSource { get; set; }

        public TerminalImage(object imageHandle, int cellX, int cellY, int cellWidth, int cellHeight)
        {
            ImageId = Guid.NewGuid();
            ImageHandle = imageHandle ?? throw new ArgumentNullException(nameof(imageHandle));
            CellX = cellX;
            CellY = cellY;
            CellWidth = cellWidth;
            CellHeight = cellHeight;
        }
    }
}
