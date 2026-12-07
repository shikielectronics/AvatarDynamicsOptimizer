using System;
using System.Collections.Generic;
using UnityEngine;

namespace SHIKI.AvatarOptimization.Algorithms
{
    /// <summary>One packed rectangle. PixelRect is bottom-left based, matching Unity UV space.</summary>
    public readonly struct AtlasPlacement
    {
        public readonly int SourceIndex;
        public readonly RectInt PixelRect;
        public readonly Rect UvRect;

        public AtlasPlacement(int sourceIndex, RectInt pixelRect, Rect uvRect)
        {
            SourceIndex = sourceIndex;
            PixelRect = pixelRect;
            UvRect = uvRect;
        }
    }

    public sealed class AtlasPackResult
    {
        public bool Success { get; internal set; }
        public string FailureReason { get; internal set; } = "";
        public int Width { get; internal set; }
        public int Height { get; internal set; }
        public AtlasPlacement[] Placements { get; internal set; } = Array.Empty<AtlasPlacement>();

        public static AtlasPackResult Fail(string reason) =>
            new AtlasPackResult { Success = false, FailureReason = reason ?? "" };
    }

    /// <summary>
    /// Clean-room MaxRects/Shelf hybrid rectangle packer used by the safe material atlas
    /// builder. Items are padded on every side so bilinear sampling can never bleed between
    /// neighbours. Placements are returned both as pixel rects and normalised UV rects.
    /// </summary>
    public static class AtlasRectPacker
    {
        private struct FreeRect
        {
            public int X;
            public int Y;
            public int Width;
            public int Height;

            public FreeRect(int x, int y, int width, int height)
            {
                X = x;
                Y = y;
                Width = width;
                Height = height;
            }
        }

        public static AtlasPackResult Pack(IReadOnlyList<Vector2Int> sizes, int maxSize, int padding)
        {
            if (sizes == null) return AtlasPackResult.Fail("No rectangle sizes were supplied.");
            if (maxSize <= 0) return AtlasPackResult.Fail("Atlas max size must be positive.");
            if (padding < 0) padding = 0;

            int count = sizes.Count;
            if (count == 0)
                return new AtlasPackResult { Success = true, Width = 0, Height = 0 };

            var order = new int[count];
            for (int i = 0; i < count; i++) order[i] = i;
            Array.Sort(order, (a, b) =>
            {
                int maxA = Math.Max(sizes[a].x, sizes[a].y);
                int maxB = Math.Max(sizes[b].x, sizes[b].y);
                if (maxA != maxB) return maxB.CompareTo(maxA);
                long areaA = (long)sizes[a].x * sizes[a].y;
                long areaB = (long)sizes[b].x * sizes[b].y;
                if (areaA != areaB) return areaB.CompareTo(areaA);
                return a.CompareTo(b);
            });

            var free = new List<FreeRect> { new FreeRect(0, 0, maxSize, maxSize) };
            var placements = new AtlasPlacement[count];
            int usedWidth = 0;
            int usedHeight = 0;

            foreach (int sourceIndex in order)
            {
                Vector2Int size = sizes[sourceIndex];
                if (size.x <= 0 || size.y <= 0)
                    return AtlasPackResult.Fail($"Rectangle {sourceIndex} has a non-positive size.");
                int cellWidth = size.x + padding * 2;
                int cellHeight = size.y + padding * 2;
                if (cellWidth > maxSize || cellHeight > maxSize)
                    return AtlasPackResult.Fail(
                        $"Rectangle {sourceIndex} ({cellWidth}x{cellHeight} with padding) exceeds atlas max size {maxSize}.");

                int bestIndex = -1;
                long bestShortSide = long.MaxValue;
                long bestLongSide = long.MaxValue;
                for (int i = 0; i < free.Count; i++)
                {
                    FreeRect candidate = free[i];
                    if (cellWidth > candidate.Width || cellHeight > candidate.Height) continue;
                    int leftoverX = candidate.Width - cellWidth;
                    int leftoverY = candidate.Height - cellHeight;
                    long shortSide = Math.Min(leftoverX, leftoverY);
                    long longSide = Math.Max(leftoverX, leftoverY);
                    if (shortSide < bestShortSide ||
                        (shortSide == bestShortSide && longSide < bestLongSide))
                    {
                        bestShortSide = shortSide;
                        bestLongSide = longSide;
                        bestIndex = i;
                    }
                }
                if (bestIndex < 0)
                    return AtlasPackResult.Fail(
                        $"Rectangle {sourceIndex} ({cellWidth}x{cellHeight}) does not fit in the remaining atlas space.");

                FreeRect chosen = free[bestIndex];
                int contentX = chosen.X + padding;
                int contentY = chosen.Y + padding;
                var pixelRect = new RectInt(contentX, contentY, size.x, size.y);
                placements[sourceIndex] = new AtlasPlacement(sourceIndex, pixelRect, new Rect());
                int right = contentX + size.x;
                int top = contentY + size.y;
                if (right > usedWidth) usedWidth = right;
                if (top > usedHeight) usedHeight = top;

                int placedX = chosen.X;
                int placedY = chosen.Y;
                int placedWidth = cellWidth;
                int placedHeight = cellHeight;
                var split = new List<FreeRect>(free.Count + 4);
                for (int i = 0; i < free.Count; i++)
                {
                    FreeRect current = free[i];
                    if (placedX >= current.X + current.Width || placedX + placedWidth <= current.X ||
                        placedY >= current.Y + current.Height || placedY + placedHeight <= current.Y)
                    {
                        split.Add(current);
                        continue;
                    }

                    if (placedX > current.X)
                        split.Add(new FreeRect(current.X, current.Y, placedX - current.X, current.Height));
                    int currentRight = current.X + current.Width;
                    if (placedX + placedWidth < currentRight)
                        split.Add(new FreeRect(placedX + placedWidth, current.Y,
                            currentRight - (placedX + placedWidth), current.Height));
                    if (placedY > current.Y)
                        split.Add(new FreeRect(current.X, current.Y, current.Width, placedY - current.Y));
                    int currentTop = current.Y + current.Height;
                    if (placedY + placedHeight < currentTop)
                        split.Add(new FreeRect(current.X, placedY + placedHeight, current.Width,
                            currentTop - (placedY + placedHeight)));
                }
                free = PruneContained(split);
            }

            if (usedWidth <= 0 || usedHeight <= 0)
                return new AtlasPackResult { Success = true, Width = 0, Height = 0 };

            for (int i = 0; i < count; i++)
            {
                AtlasPlacement placement = placements[i];
                RectInt pixelRect = placement.PixelRect;
                var uvRect = new Rect(
                    pixelRect.x / (float)usedWidth,
                    pixelRect.y / (float)usedHeight,
                    pixelRect.width / (float)usedWidth,
                    pixelRect.height / (float)usedHeight);
                placements[i] = new AtlasPlacement(i, pixelRect, uvRect);
            }

            return new AtlasPackResult
            {
                Success = true,
                Width = usedWidth,
                Height = usedHeight,
                Placements = placements
            };
        }

        public static bool TryPack(int count, int cellWidth, int cellHeight, int maxSize, int padding,
            out AtlasPackResult result, out string reason)
        {
            var sizes = new List<Vector2Int>(Math.Max(0, count));
            for (int i = 0; i < count; i++) sizes.Add(new Vector2Int(cellWidth, cellHeight));
            result = Pack(sizes, maxSize, padding);
            reason = result.FailureReason;
            return result.Success;
        }

        private static List<FreeRect> PruneContained(List<FreeRect> rects)
        {
            var result = new List<FreeRect>(rects.Count);
            for (int i = 0; i < rects.Count; i++)
            {
                bool contained = false;
                for (int j = 0; j < rects.Count; j++)
                {
                    if (i == j) continue;
                    FreeRect a = rects[i];
                    FreeRect b = rects[j];
                    if (a.X >= b.X && a.Y >= b.Y &&
                        a.X + a.Width <= b.X + b.Width &&
                        a.Y + a.Height <= b.Y + b.Height)
                    {
                        if (a.X == b.X && a.Y == b.Y && a.Width == b.Width && a.Height == b.Height)
                        {
                            if (j < i) { contained = true; break; }
                            continue;
                        }
                        contained = true;
                        break;
                    }
                }
                if (!contained) result.Add(rects[i]);
            }
            return result;
        }
    }
}
