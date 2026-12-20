using System;
using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace RimExodus.Maps
{
    /// <summary>One display-space partition for a continuous surface, before camera culling.</summary>
    public sealed class MapSurfaceLayout
    {
        private readonly List<(Map map, Matrix4x4 transform, List<Vector2> horizon, List<Vector2> area)> regions = new();

#if RIMWORLD_1_7
        private Matrix4x4 textureFrame = Matrix4x4.identity;

        // Carry the new host's old texture coordinates across focus changes, before culling.
        private void ChangeHost(IReadOnlyList<MapRenderPlan> plans)
        {
            if (plans.Count != 0 && regions.Count != 0)
            {
                var host = plans[0];
                if (regions[0].map == host.Source) return;
                foreach (var old in regions)
                    if (old.map == host.Source)
                    {
                        textureFrame = textureFrame * old.transform * host.Transform.Inverse;
                        // A round trip through a rotated host can leave a small inverse residual.
                        if (MapGroundClipper.SamePhase(textureFrame, Matrix4x4.identity))
                            textureFrame = Matrix4x4.identity;
                        return;
                    }
            }
            textureFrame = Matrix4x4.identity;
        }
#endif

        public void Clear()
        {
            regions.Clear();
#if RIMWORLD_1_7
            textureFrame = Matrix4x4.identity;
#endif
        }

        public void Prepare(IReadOnlyList<MapRenderPlan> plans, Func<Map, IntVec3, bool> hasTerrain)
        {
            if (hasTerrain == null) throw new ArgumentNullException(nameof(hasTerrain));
            bool rebuild = regions.Count != plans.Count;
            for (int i = 0; !rebuild && i < plans.Count; i++)
                rebuild = plans[i].Source != regions[i].map || !plans[i].Transform.Matrix.Equals(regions[i].transform);
            if (rebuild)
            {
#if RIMWORLD_1_7
                ChangeHost(plans);
#endif
                regions.Clear();
                var centers = new Vector2[plans.Count];
                for (int i = 0; i < plans.Count; i++)
                {
                    var size = plans[i].Source.Size;
                    var p = plans[i].Transform.ToDisplay(new Vector3(size.x * .5f, 0f, size.z * .5f));
                    centers[i] = new Vector2(p.x, p.z);
                }
                for (int i = 0; i < plans.Count; i++)
                {
                    var plan = plans[i];
                    var size = plan.Source.Size;
                    var horizon = Region(plans[0].Source.Size, centers, i);
                    for (int j = 0; j < horizon.Count; j++)
                    {
                        var p = plan.Transform.ToLocal(new Vector3(horizon[j].x, 0f, horizon[j].y));
                        horizon[j] = new Vector2(p.x, p.z);
                    }
                    // A distant horizon can extend beyond the map. Ordinary world-wide effects cannot.
                    var area = Clip(Clip(horizon, Vector2.left, 0), Vector2.right, size.x);
                    area = Clip(Clip(area, Vector2.down, 0), Vector2.up, size.z);
                    regions.Add((plan.Source, plan.Transform.Matrix, horizon, area));
                }
            }
            for (int i = 0; i < plans.Count; i++)
            {
                plans[i].SetSurface(hasTerrain, regions[i].horizon, regions[i].area);
#if RIMWORLD_1_7
                plans[i].GroundTransform = textureFrame * plans[i].Transform.Matrix;
#endif
            }
        }

        public static List<Vector2> Region(IntVec3 size, IReadOnlyList<Vector2> centers, int index)
        {
            const float far = 2000f;
            var polygon = new List<Vector2> { new(-far, -far), new(size.x + far, -far),
                new(size.x + far, size.z + far), new(-far, size.z + far) };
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
