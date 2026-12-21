using System;
using System.Collections.Generic;
using HarmonyLib;
using Verse;
#if RIMWORLD_1_7
using System.Runtime.InteropServices;
using Time = UnityEngine.Time;
using Matrix = UnityEngine.Matrix4x4;
using NativeMatrix = System.Numerics.Matrix4x4;
using Position = System.Numerics.Vector3;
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
            internal Func<Map, IntVec3, bool> Mask;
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
            internal SnowGeometry Geometry;
            internal MeshBounds Bounds, SubBounds;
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
#if RIMWORLD_1_7
                Geometry = null;
#endif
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
        // 1.7 SetColors replaces the source CPU storage. Compare in source space: the
        // cached copy can already have different XZ coordinates and fewer triangles.
        [StructLayout(LayoutKind.Sequential)]
        private struct SnowVertex
        {
            public Position Point;
            public uint Color;
        }

        // One reference shape per section size and index format, shared across maps.
        // A nonstandard mesh still goes through the normal validated copy path.
        private sealed class SnowGeometry
        {
            private readonly Position[] points;
            private readonly byte[] indices;
            private readonly MeshIndexFormat format;

            internal SnowGeometry(CpuMeshData source, CellRect rect)
            {
                var input = Vertices(source);
                var origin = new Position(rect.minX, 0, rect.minZ);
                points = new Position[input.Length];
                for (int i = 0; i < input.Length; i++) points[i] = input[i].Point - origin;
                indices = source.GetIndexBuffer().AsSpan().ToArray();
                format = source.IndexFormat;
            }

            internal bool Matches(CpuMeshData source, CellRect rect)
            {
                if (source.VertexCount != points.Length || source.IndexFormat != format
                    || !source.GetIndexBuffer().AsSpan().SequenceEqual(indices)) return false;
                var input = Vertices(source);
                var origin = new Position(rect.minX, 0, rect.minZ);
                for (int i = 0; i < points.Length; i++)
                    if (input[i].Point != points[i] + origin) return false;
                return true;
            }
        }

        private readonly Dictionary<(int, int, MeshIndexFormat), SnowGeometry> snowShapes = new();

        private static Span<SnowVertex> Vertices(CpuMeshData data)
            => MemoryMarshal.Cast<byte, SnowVertex>(data.GetVertexStream(0).AsSpan());

        private SnowGeometry SnowShape(CpuMeshData source, CellRect rect)
        {
            var layout = source.Layout;
            if (layout.StreamCount != 1 || layout.Attributes.Length != 2 || layout.GetStreamStride(0) != 16
                || !layout.TryGetAttribute(VertexAttributeSemantic.Position, out var pos)
                || pos.Format != VertexAttributeFormat.Float32 || pos.Dimension != 3 || pos.OffsetBytes != 0
                || !layout.TryGetAttribute(VertexAttributeSemantic.Color, out var color)
                || color.Format != VertexAttributeFormat.UNorm8 || color.Dimension != 4 || color.OffsetBytes != 12
                || source.GetVertexStream(0).LengthBytes != source.VertexCount * 16) return null;
            var key = (rect.Width, rect.Height, source.IndexFormat);
            if (!snowShapes.TryGetValue(key, out var shape))
                snowShapes.Add(key, shape = new SnowGeometry(source, rect));
            return shape.Matches(source, rect) ? shape : null;
        }

        private static bool RefreshColors(Copy copy, CellRect rect, SnowMeshProbe probe)
        {
            var source = copy.Source.CpuStorage;
            var target = copy.Output.CpuStorage;
            var sample = new SnowMeshProbe.Sample(probe?.ColorUpdate);
            if (source.Layout.Id != target.Layout.Id || source.SubMeshes.Length != 1
                || source.GetVertexStream(0).LengthBytes != target.GetVertexStream(0).LengthBytes
                || source.Bounds.Min != copy.Bounds.Min || source.Bounds.Max != copy.Bounds.Max) return false;
            var sub = source.SubMeshes[0];
            if (sub.Topology != MeshTopology.Triangles || sub.BaseVertex != 0 || sub.IndexStart != 0
                || sub.IndexCount != rect.Area * 24 || sub.Bounds.Min != copy.SubBounds.Min
                || sub.Bounds.Max != copy.SubBounds.Max || !copy.Geometry.Matches(source, rect)) return false;

            // Validate the entire input before writing. Only the REF-owned mesh is mutable.
            var input = Vertices(source);
            var output = Vertices(target);
            bool changed = false;
            for (int i = 0; i < input.Length; i++)
            {
                if (output[i].Color == input[i].Color) continue;
                output[i].Color = input[i].Color;
                changed = true;
            }
            if (changed) copy.Output.MarkCpuStorageChanged();
            copy.Version = copy.Source.Version;
            sample.Dispose();
            return true;
        }

        internal static bool SamePhase(Matrix a, Matrix b)
            => Math.Abs(a.m03 - b.m03) < .0001f && Math.Abs(a.m23 - b.m23) < .0001f
            && Math.Abs(a.m00 - b.m00) < .000001f && Math.Abs(a.m02 - b.m02) < .000001f
            && Math.Abs(a.m20 - b.m20) < .000001f && Math.Abs(a.m22 - b.m22) < .000001f;

        internal static Matrix Phase(MapLayerRenderOptions layer)
        {
            var m = layer.TextureTransform;
            if (m.m01 != 0 || m.m21 != 0 || m.m10 != 0 || m.m12 != 0 || m.m11 != 1
                || Math.Abs(m.m00 - m.m22) > .00001f || Math.Abs(m.m02 + m.m20) > .00001f
                || Math.Abs(m.m00 * m.m00 + m.m02 * m.m02 - 1f) > .00001f) return Matrix.identity;
            m.m13 = 0;
            if (layer.TexturePeriod > 0 && !float.IsInfinity(layer.TexturePeriod))
            {
                m.m03 = (float)Math.IEEERemainder(m.m03, layer.TexturePeriod);
                m.m23 = (float)Math.IEEERemainder(m.m23, layer.TexturePeriod);
            }
            return m;
        }

        // Only modify REF-owned data. The shader reads object XZ before the draw matrix.
        internal static NativeMatrix BakePhase(CpuMeshData data, Matrix transform)
        {
            if (!data.Layout.TryGetAttribute(VertexAttributeSemantic.Position, out var pos)
                || pos.Format != VertexAttributeFormat.Float32 || pos.Dimension != 3) return NativeMatrix.Identity;
            int step = data.Layout.GetStreamStride(pos.Stream);
            var stream = data.GetVertexStream(pos.Stream).AsSpan();
            for (int i = 0; i < data.VertexCount; i++)
            {
                var vertex = MemoryMarshal.Cast<byte, float>(stream.Slice(i * step + pos.OffsetBytes, 12));
                float x = vertex[0], z = vertex[2];
                vertex[0] = transform.m00 * x + transform.m02 * z + transform.m03;
                vertex[2] = transform.m20 * x + transform.m22 * z + transform.m23;
            }
            MeshArrays.RecalculateBounds(data);
            return Matrix.ToNumerics(transform.inverse);
        }

        internal Mesh Clip(MapRenderPlan plan, SectionLayer layer, Mesh mesh, ref NativeMatrix matrix, MapLayerRenderOptions options)
#else
        internal Mesh Clip(MapRenderPlan plan, SectionLayer layer, Mesh mesh)
#endif
        {
#if RIMWORLD_1_7
            var probe = layer is SectionLayer_Snow ? plan.SnowProbe : null;
            using var clipSample = new SnowMeshProbe.Sample(probe?.Clip);
#endif
            if (layer.subMeshes.Count != 1 || mesh == null) return mesh;
            var sm = layer.subMeshes[0];
#if RIMWORLD_1_7
            if (sm.mesh.EngineMesh != mesh || !mesh.IsReadable) return mesh;
#else
            if (sm.mesh != mesh || !mesh.isReadable) return mesh;
#endif
            var rect = layer.GetBoundaryRect();
            var key = (plan.Source, rect.minX, rect.minZ);
            if (!blocks.TryGetValue(key, out var block) || block.Mask != plan.HasTerrain)
            {
                if (block != null) Release(key);
                blocks.Add(key, block = new Block { Mask = plan.HasTerrain, Cells = SelectCells(rect, plan.Source, plan.HasTerrain) });
            }
            block.Used = Time.frameCount;
#if RIMWORLD_1_7
            var transform = matrix.IsIdentity ? Phase(options) : Matrix.identity;
            bool bake = !SamePhase(transform, Matrix.identity);
            if (block.Cells == null && !bake) return mesh;
#else
            if (block.Cells == null) return mesh;
#endif
            var copy = layer is SectionLayer_Snow ? block.Snow : block.Sand;
#if RIMWORLD_1_7
            if (copy.Source == mesh && copy.Version == mesh.Version && SamePhase(copy.Transform, transform))
            {
                if (probe != null) probe.Hits++;
                if (bake && copy.Output != mesh) matrix = copy.Compensation;
                return copy.Output;
            }
            if (probe != null)
            {
                // Attribute a miss to the first failed key in lookup order.
                if (copy.Source == null) probe.Cold++;
                else if (copy.Source != mesh) probe.SourceChanged++;
                else if (copy.Version != mesh.Version) probe.VersionChanged++;
                else probe.PhaseChanged++;
            }
            if (copy.Geometry != null && copy.Source == mesh && copy.Output != null && copy.Output != mesh
                && copy.Version != mesh.Version && SamePhase(copy.Transform, transform)
                && RefreshColors(copy, rect, probe))
            {
                if (bake) matrix = copy.Compensation;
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
            if (layer is SectionLayer_Snow)
            {
                copy.Geometry = SnowShape(source, rect);
                copy.Bounds = source.Bounds;
                copy.SubBounds = source.SubMeshes[0].Bounds;
            }
            var data = probe == null ? source.Clone() : probe.Clone(source);
            if (bake) matrix = copy.Compensation = BakePhase(data, transform);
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
#if RIMWORLD_1_7
            if (blocks.Count == 0) snowShapes.Clear();
#endif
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
                {
                    MapRuntime.Current?.Rendering.Ground.Release((___section.map, ___section.botLeft.x, ___section.botLeft.z));
#if RIMWORLD_1_7
                    MapRuntime.Current?.Rendering.Shadows.Invalidate(___section);
#endif
                }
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
