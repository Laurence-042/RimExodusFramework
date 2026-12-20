using System;
using System.Collections.Generic;
using HarmonyLib;
using Verse;
#if RIMWORLD_1_7
using System.Runtime.InteropServices;
using Time = UnityEngine.Time;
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

        internal Mesh Clip(MapRenderPlan plan, SectionLayer layer, Mesh mesh)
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
            if (block.Cells == null) return mesh;
            var copy = layer is SectionLayer_Snow ? block.Snow : block.Sand;
#if RIMWORLD_1_7
            if (copy.Source == mesh && copy.Version == mesh.Version) return copy.Output;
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
            if (block.Cells.Length == 0) return null;
            var data = source.Clone();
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
