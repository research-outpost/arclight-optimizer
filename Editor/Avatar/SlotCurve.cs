using System;
using UnityEditor;

namespace ResearchOutpost.AvatarTextureOptimizer.Editor
{
    // "m_Materials.Array.data[3]": swaps the material of slot 3.
    internal static class SlotCurve
    {
        private const string Prefix = "m_Materials.Array.data[";

        internal static bool Is(string property) => property != null && property.StartsWith(Prefix, StringComparison.Ordinal);

        // Null when it is not one slot's.
        internal static int? Slot(string property) => Is(property) && property.EndsWith("]", StringComparison.Ordinal) &&
            int.TryParse(property.Substring(Prefix.Length, property.Length - Prefix.Length - 1), out int slot) && slot >= 0 ? slot : (int?)null;

        internal static EditorCurveBinding At(EditorCurveBinding curve, int slot) { curve.propertyName = Prefix + slot + "]"; return curve; }
    }
}
