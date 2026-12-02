using System;
using System.Drawing;

namespace HopperGroup
{
    internal static class GroupPlacementGeometry
    {
        internal const float DefaultExitScale = 1f;
        private const float MaximumExitScale = 1000f;
        private const float ExitSizeMultiplier = 1.5f;
        private const float MinimumExitBuffer = 40f;
        private const float MaximumExitBuffer = 120f;
        // Grasshopper layouts can round pivots to whole canvas units independently.
        private const float TranslationTolerance = 1f;

        // Keep exit bounds finite for both component input and direct configuration.
        internal static float NormalizeExitScale(double value)
        {
            if (double.IsNaN(value)) return DefaultExitScale;
            return (float)Math.Min(Math.Max(value, 0.0), MaximumExitScale);
        }

        internal static RectangleF ExitBounds(RectangleF groupBounds, RectangleF draggedBounds, float exitScale)
        {
            // Clamp before scaling so large panels remain easy to remove.
            float Buffer(float size) => Math.Min(Math.Max(size * ExitSizeMultiplier,
                MinimumExitBuffer), MaximumExitBuffer) * exitScale;
            groupBounds.Inflate(Buffer(draggedBounds.Width), Buffer(draggedBounds.Height));
            return groupBounds;
        }

        internal static float Area(RectangleF bounds) => bounds.Width * bounds.Height;

        internal static PointF Center(RectangleF bounds) =>
            new PointF(bounds.Left + bounds.Width * 0.5f, bounds.Top + bounds.Height * 0.5f);

        internal static bool ContainsRectangle(RectangleF outer, RectangleF inner)
        {
            return outer.Left <= inner.Left && outer.Top <= inner.Top
                && outer.Right >= inner.Right && outer.Bottom >= inner.Bottom;
        }

        internal static bool TranslationsMatch(PointF left, PointF right)
        {
            return Math.Abs(left.X - right.X) <= TranslationTolerance
                && Math.Abs(left.Y - right.Y) <= TranslationTolerance;
        }
    }
}
