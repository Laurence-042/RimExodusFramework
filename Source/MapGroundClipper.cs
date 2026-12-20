using System;
using System.Collections.Generic;
using HarmonyLib;
using Verse;
#if RIMWORLD_1_7
using System.Runtime.InteropServices;
using Time = UnityEngine.Time;
using Matrix = UnityEngine.Matrix4x4;
using NativeMatrix = System.Numerics.Matrix4x4;
using Waylith.Graphics.Meshes;
#else
using UnityEngine;
#endif

namespace RimExodus.Maps
{
    // Snow and sand share Solid's topology, but their colors and mesh lifetimes are independent.
    internal sealed class MapGroundClipper
    {
        private sealed class Block
        {
            internal int Used;
            internal int[] Cells;
            internal readonly Copy Snow = new(), Sand = new();
        }

        private sealed class Copy
        {
            internal Mesh Source, Output;
#if RIMWORLD_1_7
            internal long Version;
            internal Matrix Transform;
            internal NativeMatrix Compensation;
#endif
            internal void Release()
            {
                if (Output != null && Output != Source)
#if RIMWORLD_1_7
                    Output.Dispose();
#else
                    UnityEngine.Object.Destroy(Output);
#endif
                Source = Output = null;
            }
        }

        private readonly Dictionary<(Map, int, int), Block> blocks = new();
        private readonly List<(Map, int, int)> expired = new();

        // Solid emits X first, then Z within each column, including ragged edge sections.
        // Null means the original submission is already correct.
        internal static int[] SelectCells(CellRect rect, Map map, Func<Map, IntVec3, bool> valid)
        {
            var cells = new List<int>(rect.Area);
            for (int x = rect.minX; x <= rect.maxX; x++)
                for (int z = rect.minZ; z <= rect.maxZ; z++)
                    if (valid(map, new IntVec3(x, 0, z)))
                        cells.Add((x - rect.minX) * rect.Height + z - rect.minZ);
            return cells.Count == rect.Area ? null : cells.ToArray();
        }

        internal static bool Matches(LayerSubMesh sm, CellRect rect)
        {
            if (sm.verts.Count != rect.Area * 9 || sm.tris.Count != rect.Area * 24) return false;
            for (int i = 0; i < rect.Area; i++)
            {
                var center = sm.verts[i * 9 + 8];
                if (center.x != rect.minX + i / rect.Height + .5f || center.z != rect.minZ + i % rect.Height + .5f)
                    return false;
                for (int j = 0; j < 24; j++)
                    if ((uint)(sm.tris[i * 24 + j] - i * 9) >= 9) return false;
            }
            return true;
        }

#if RIMWORLD_1_7
        // Snow samples object XZ directly. All four repeat samplers share a 64-cell period.
        internal static bool SamePhase(Matrix a, Matrix b)
            => Math.Abs(a.m03 - b.m03) < .0001f && Math.Abs(a.m23 - b.m23) < .0001f
            && Math.Abs(a.m00 - b.m00) < .000001f && Math.Abs(a.m02 - b.m02) < .000001f
            && Math.Abs(a.m20 - b.m20) < .000001f && Math.Abs(a.m22 - b.m22) < .000001f;

        private static Matrix Phase(Matrix m, bool repeat)
        {
            if (m.m01 != 0 || m.m21 != 0 || m.m10 != 0 || m.m12 != 0 || m.m11 != 1
                || Math.Abs(m.m00 - m.m22) > .00001f || Math.Abs(m.m02 + m.m20) > .00001f
                || Math.Abs(m.m00 * m.m00 + m.m02 * m.m02 - 1f) > .00001f) return Matrix.identity;
            m.m13 = 0;
            if (repeat)
            {
                m.m03 = (float)Math.IEEERemainder(m.m03, 64);
                m.m23 = (float)Math.IEEERemainder(m.m23, 64);
            }
            return m;
        }

        internal Mesh Clip(MapRenderPlan plan, SectionLayer layer, Mesh mesh, ref NativeMatrix matrix, bool repeat)
#else
        internal Mesh Clip(MapRenderPlan plan, SectionLayer layer, Mesh mesh)
#endif
        {
            if (layer.subMeshes.Count != 1 || mesh == null) return mesh;
            var sm = layer.subMeshes[0];
#if RIMWORLD_1_7
            if (sm.mesh.EngineMesh != mesh || !mesh.IsReadable) return mesh;
#else
            if (sm.mesh != mesh || !mesh.isReadable) return mesh;
#endif
            var rect = layer.GetBoundaryRect();
            var key = (plan.Source, rect.minX, rect.minZ);
            if (!blocks.TryGetValue(key, out var block))
                blocks.Add(key, block = new Block { Cells = SelectCells(rect, plan.Source, plan.HasTerrain) });
            block.Used = Time.frameCount;
#if RIMWORLD_1_7
            var transform = matrix.IsIdentity ? Phase(plan.GroundTransform, repeat) : Matrix.identity;
            bool bake = !SamePhase(transform, Matrix.identity);
            if (block.Cells == null && !bake) return mesh;
#else
            if (block.Cells == null) return mesh;
#endif
            var copy = layer is SectionLayer_Snow ? block.Snow : block.Sand;
#if RIMWORLD_1_7
            if (copy.Source == mesh && copy.Version == mesh.Version && SamePhase(copy.Transform, transform))
            {
                if (bake && copy.Output != mesh) matrix = copy.Compensation;
                return copy.Output;
            }
            copy.Transform = transform;
            copy.Compensation = matrix;
            copy.Version = mesh.Version;
#else
            if (copy.Source == mesh) return copy.Output;
#endif
            copy.Release();
            copy.Source = mesh;
            if (!Matches(sm, rect)) return copy.Output = mesh;
#if RIMWORLD_1_7
            var source = mesh.CpuStorage;
            if (source.VertexCount != sm.verts.Count || source.SubMeshes.Length != 1
                || source.SubMeshes[0].Topology != MeshTopology.Triangles || source.SubMeshes[0].BaseVertex != 0
                || source.SubMeshes[0].IndexCount != sm.tris.Count || source.SubMeshes[0].IndexStart != 0)
                return copy.Output = mesh;
            var input = source.GetIndexBuffer().AsSpan();
            var small = MemoryMarshal.Cast<byte, ushort>(input);
            var large = MemoryMarshal.Cast<byte, int>(input);
            bool narrow = source.IndexFormat == MeshIndexFormat.UInt16;
            for (int i = 0; i < sm.tris.Count; i++)
                if ((narrow ? small[i] : large[i]) != sm.tris[i]) return copy.Output = mesh;
            if (block.Cells?.Length == 0) return null;
            var data = source.Clone();
            if (bake && source.Layout.TryGetAttribute(VertexAttributeSemantic.Position, out var pos)
                && pos.Format == VertexAttributeFormat.Float32 && pos.Dimension == 3)
            {
                int step = source.Layout.GetStreamStride(pos.Stream);
                var stream = data.GetVertexStream(pos.Stream).AsSpan();
                for (int i = 0; i < data.VertexCount; i++)
                {
                    var vertex = MemoryMarshal.Cast<byte, float>(stream.Slice(i * step + pos.OffsetBytes, 12));
                    float x = vertex[0], z = vertex[2];
                    vertex[0] = transform.m00 * x + transform.m02 * z + transform.m03;
                    vertex[2] = transform.m20 * x + transform.m22 * z + transform.m23;
                }
                MeshArrays.RecalculateBounds(data);
                matrix = copy.Compensation = Matrix.ToNumerics(transform.inverse);
            }
            if (block.Cells == null) return copy.Output = new Mesh(data) { DebugName = "REF ground" };
            int stride = narrow ? 2 : 4;
            data.SetIndexBufferParams(block.Cells.Length * 24, data.IndexFormat);
            var bytes = data.GetIndexBuffer().AsSpan();
            int count = 0;
            foreach (int cell in block.Cells)
            {
                input.Slice(cell * 24 * stride, 24 * stride).CopyTo(bytes.Slice(count * stride));
                count += 24;
            }
            data.SetSubMesh(0, new SubMesh(0, count));
            return copy.Output = new Mesh(data) { DebugName = "REF ground" };
#else
            if (mesh.vertexCount != sm.verts.Count || mesh.subMeshCount != 1 || mesh.GetTopology(0) != MeshTopology.Triangles)
                return copy.Output = mesh;
            int[] indices = mesh.GetIndices(0);
            if (indices.Length != sm.tris.Count) return copy.Output = mesh;
            for (int i = 0; i < indices.Length; i++)
                if (indices[i] != sm.tris[i]) return copy.Output = mesh;
            if (block.Cells.Length == 0) return null;
            int count = 0;
            foreach (int cell in block.Cells)
            {
                Array.Copy(indices, cell * 24, indices, count, 24);
                count += 24;
            }
            copy.Output = UnityEngine.Object.Instantiate(mesh);
            copy.Output.SetTriangles(indices, 0, count, 0, false);
            return copy.Output;
#endif
        }

        internal void Trim(Map removed = null, bool clear = false)
        {
            expired.Clear();
            foreach (var pair in blocks)
                if (clear || pair.Key.Item1 == removed || Time.frameCount - pair.Value.Used > 120)
                    expired.Add(pair.Key);
            foreach (var key in expired) Release(key);
            expired.Clear();
        }

        private void Release((Map, int, int) key)
        {
            if (!blocks.TryGetValue(key, out var block)) return;
            block.Snow.Release();
            block.Sand.Release();
            blocks.Remove(key);
        }

        [HarmonyPatch(typeof(SectionLayer_Terrain), nameof(SectionLayer_Terrain.Regenerate))]
        private static class TerrainPatch
        {
            private static void Postfix(SectionLayer_Terrain __instance, Section ___section)
            {
                if (__instance.GetType() == typeof(SectionLayer_Terrain))
                    MapRuntime.Current?.Rendering.Ground.Release((___section.map, ___section.botLeft.x, ___section.botLeft.z));
            }
        }
#if !RIMWORLD_1_7
        // Unity has no mesh version. Only the affected layer's copy expires on color regeneration.
        [HarmonyPatch]
        private static class ColorPatch
        {
            private static IEnumerable<System.Reflection.MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(SectionLayer_Snow), nameof(SectionLayer_Snow.Regenerate));
                yield return AccessTools.Method(typeof(SectionLayer_Sand), nameof(SectionLayer_Sand.Regenerate));
            }
            private static void Postfix(SectionLayer __instance, Section ___section)
            {
                var cache = MapRuntime.Current?.Rendering.Ground;
                if (cache != null && cache.blocks.TryGetValue((___section.map, ___section.botLeft.x, ___section.botLeft.z), out var block))
                    (__instance is SectionLayer_Snow ? block.Snow : block.Sand).Release();
            }
        }
#endif
    }
}
