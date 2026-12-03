using System;
using System.Collections.Generic;
using SkiaSharp;

namespace Ntilde.Rendering
{
    /// <summary>
    /// Splits a batch of atlas sprites into as few <c>DrawAtlas</c> calls as paint order allows.
    /// </summary>
    /// <remarks>
    /// The sprites of one batch can come from different atlas images: different pages, or a page's published image
    /// and a delta for glyphs rasterized this frame. One call per image would draw a later sprite before an earlier
    /// one from another image, and sprites are placed by their ink bearings with no per-cell clip, so where
    /// neighbours' ink overlaps that changes which colour is visible. So a sprite joins the latest group of its
    /// image only when it overlaps nothing in the groups drawn after that one, which is exactly what it would be
    /// moved ahead of; otherwise it starts a new group at the end. Overlapping sprites therefore paint in batch
    /// order, and a batch from one image is a single group whatever its layout.
    /// </remarks>
    public static class AtlasDrawGrouping
    {
        /// <summary>
        /// How many of the latest groups a sprite looks back through for one of its image. Beyond that a heavily
        /// fragmented batch (many deltas in one row) just appends groups in paint order: never reordering is always
        /// safe, and it keeps the work linear.
        /// </summary>
        public const int MergeWindow = 32;

        /// <summary>
        /// How many earlier sprites a merge may walk back over. Past that the sprite is treated as overlapping
        /// and starts a new group, which is always safe, so a pathological row costs at most this much per sprite.
        /// </summary>
        public const int MaxOverlapChecks = 64;

        /// <summary>One draw call: the image, the bounds of its sprites' destinations so far, and its first sprite.</summary>
        public readonly record struct Group(SKImage Image, SKRect Bounds, int First);

        /// <summary>
        /// Fills <paramref name="groupOf"/> with each sprite's group index into <paramref name="groups"/> (in paint
        /// order), or -1 for a sprite without an image. <paramref name="dest"/> is where each sprite lands.
        /// </summary>
        public static void Assign(ReadOnlySpan<SKImage?> images, ReadOnlySpan<SKRect> dest, Span<int> groupOf, List<Group> groups)
        {
            groups.Clear();
            for (int i = 0; i < images.Length; i++)
            {
                if (images[i] is not { } image)
                {
                    groupOf[i] = -1;
                    continue;
                }

                int candidate = -1;
                for (int g = groups.Count - 1; g >= 0 && g >= groups.Count - MergeWindow; g--)
                {
                    if (ReferenceEquals(groups[g].Image, image))
                    {
                        candidate = g;
                        break;
                    }
                }

                if (candidate >= 0 && !OverlapsLaterGroups(candidate, dest, groupOf, groups, i))
                {
                    var joined = groups[candidate];
                    groups[candidate] = joined with { Bounds = SKRect.Union(joined.Bounds, dest[i]) };
                    groupOf[i] = candidate;
                    continue;
                }

                groups.Add(new Group(image, dest[i], i));
                groupOf[i] = groups.Count - 1;
            }
        }

        /// <summary>
        /// True when sprite <paramref name="i"/> overlaps a sprite already in a group drawn after <paramref name="group"/>.
        /// One pass over the earlier sprites, and none when no later group's bounds reach it (the usual case).
        /// </summary>
        private static bool OverlapsLaterGroups(int group, ReadOnlySpan<SKRect> dest, Span<int> groupOf, List<Group> groups, int i)
        {
            bool reachable = false;
            for (int g = group + 1; g < groups.Count && !reachable; g++)
            {
                reachable = groups[g].Bounds.IntersectsWith(dest[i]);
            }

            if (!reachable) return false;
            // Only sprites in groups created after the candidate matter, and none precedes the candidate's first.
            int checks = 0;
            // Every sprite visited counts, whatever its group, so a long run of sprites the merge may skip over is
            // bounded too.
            for (int j = i - 1; j > groups[group].First; j--)
            {
                if (++checks > MaxOverlapChecks) return true; // too far to prove it safe: keep paint order
                if (groupOf[j] > group && dest[j].IntersectsWith(dest[i])) return true;
            }

            return false;
        }

        /// <summary>Where a sprite of <paramref name="rect"/> lands under <paramref name="xform"/>: the bounds of the transformed rect.</summary>
        public static SKRect DestinationBounds(SKRect rect, SKRotationScaleMatrix xform)
        {
            float w = rect.Width, h = rect.Height;
            float ax = xform.SCos * w, ay = xform.SSin * w; // the transformed width vector
            float bx = -xform.SSin * h, by = xform.SCos * h; // the transformed height vector
            return new SKRect(
                xform.TX + Math.Min(0, ax) + Math.Min(0, bx),
                xform.TY + Math.Min(0, ay) + Math.Min(0, by),
                xform.TX + Math.Max(0, ax) + Math.Max(0, bx),
                xform.TY + Math.Max(0, ay) + Math.Max(0, by));
        }
    }
}
