using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace RimExodus.Maps
{
    /// <summary>Convex region helpers for caller-supplied display-space sites.</summary>
    public static class MapSurfaceLayout
    {
#if RIMWORLD_1_7
        public static bool SamePhase(Matrix4x4 a, Matrix4x4 b) => MapGroundClipper.SamePhase(a, b);
#endif
        public static List<Vector2> ClipToMap(List<Vector2> polygon, IntVec3 size)
        {
            var area = Clip(Clip(polygon, Vector2.left, 0), Vector2.right, size.x);
            return Clip(Clip(area, Vector2.down, 0), Vector2.up, size.z);
        }

        /// <summary>Intersect a convex polygon with the Voronoi cell for one of the supplied sites.</summary>
        public static List<Vector2> Region(List<Vector2> polygon, IReadOnlyList<Vector2> centers, int index)
        {
            for (int j = 0; j < centers.Count && polygon.Count >= 3; j++)
            {
                if (j == index) continue;
                var normal = centers[j] - centers[index];
                if (normal.sqrMagnitude < .001f) continue;
                polygon = Clip(polygon, normal, (centers[j].sqrMagnitude - centers[index].sqrMagnitude) * .5f);
            }
            return polygon;
        }

        private static List<Vector2> Clip(List<Vector2> polygon, Vector2 normal, float limit)
        {
            var clipped = new List<Vector2>();
            if (polygon.Count == 0) return clipped;
            var previous = polygon[polygon.Count - 1];
            float pd = limit - Vector2.Dot(normal, previous);
            foreach (var point in polygon)
            {
                float d = limit - Vector2.Dot(normal, point);
                if ((d > 0 && pd < 0) || (d < 0 && pd > 0))
                    clipped.Add(Vector2.LerpUnclamped(previous, point, pd / (pd - d)));
                if (d >= 0) clipped.Add(point);
                previous = point;
                pd = d;
            }
            return clipped;
        }
    }
}
