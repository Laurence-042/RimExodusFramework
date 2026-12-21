#if RIMWORLD_1_7
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using Waylith.Graphics.Meshes;
using Waylith.Rendering;
using NativeMesh = Waylith.Graphics.Meshes.Mesh;

namespace RimExodus.Maps
{
    internal sealed class MapOverlayClipper : IDisposable
    {
        private sealed class Entry
        {
            internal long Version;
            internal NativeMesh Mesh;
            internal int Used;
            internal IReadOnlyList<Vector2> Footprint;
            internal Matrix4x4 Phase;
            internal bool Changed;
            internal System.Numerics.Matrix4x4 Matrix;
        }
        private readonly Dictionary<(NativeMesh, int, System.Numerics.Matrix4x4, bool, Verse.MapDrawLayer), Entry> entries = new();
        private readonly List<(NativeMesh, int, System.Numerics.Matrix4x4, bool, Verse.MapDrawLayer)> stale = new();
        internal MeshDrawCommand Clip(in MeshDrawCommand command, MapRenderPlan plan, MapLayerRenderOptions options = null)
        {
            if (plan.OverlaysPreclipped || command.Mesh == null || command.Instancing != null) return command;
            var footprint = plan.FootprintFor(options);
            if (footprint != null && footprint.Count < 3) return command;
            bool? selection = options != null && !plan.ClipEnvironment.enabled ? true : plan.SelectClip(new MapDrawCommand(command));
            if (selection == false) return command;
            bool explicitClip = selection == true;
            // Only bake a section's own mesh. Other submissions inside the callback may share its material.
            var phase = options == null ? Matrix4x4.identity : MapGroundClipper.Phase(options);
            bool bake = !MapGroundClipper.SamePhase(phase, Matrix4x4.identity);
            if (bake && (!command.Matrix.IsIdentity || command.SubmeshIndex != 0
                || MapLighting.Layer is not Verse.SectionLayer layer || layer.subMeshes.Count != 1
                || layer.subMeshes[0].mesh.EngineMesh != command.Mesh || !command.Mesh.IsReadable
                || command.Mesh.CpuStorage.SubMeshes.Length != 1))
            {
                phase = Matrix4x4.identity;
                bake = false;
            }
            if (footprint == null && !bake) return command;
            var bounds = command.Mesh.Bounds;
            if (bounds.IsEmpty) return command;
            // Keep automatic small sections and moving things out of the cache and vertex reads.
            if (!explicitClip)
            {
                var m = new MapDrawCommand(command).Matrix;
                var size = bounds.Size;
                var span = new Vector3(Math.Abs(m.m00) * size.X + Math.Abs(m.m01) * size.Y + Math.Abs(m.m02) * size.Z,
                    Math.Abs(m.m10) * size.X + Math.Abs(m.m11) * size.Y + Math.Abs(m.m12) * size.Z,
                    Math.Abs(m.m20) * size.X + Math.Abs(m.m21) * size.Y + Math.Abs(m.m22) * size.Z);
                if (!MapOverlayGeometry.HasLargeSpan(Vector3.zero, span, plan.Source.Size.x, plan.Source.Size.z))
                    return command;
            }
            // Two layers can submit the same source mesh with different regions in one frame.
            var key = (command.Mesh, command.SubmeshIndex, command.Matrix, explicitClip, options == null ? null : MapLighting.Layer);
            if (!entries.TryGetValue(key, out var entry) || entry.Version != command.Mesh.Version
                || !ReferenceEquals(entry.Footprint, footprint) || !MapGroundClipper.SamePhase(entry.Phase, phase))
            {
                entry?.Mesh?.Dispose();
                entry = new Entry { Version = command.Mesh.Version, Matrix = command.Matrix, Phase = phase, Footprint = footprint };
                var data = Build(command, plan, footprint, explicitClip, bake, out entry.Changed);
                if (data != null)
                {
                    if (bake) entry.Matrix = MapGroundClipper.BakePhase(data, phase);
                    else MeshArrays.RecalculateBounds(data);
                    entry.Mesh = new NativeMesh(data) { DebugName = "REF planar overlay" };
                }
                entries[key] = entry;
            }
            entry.Used = Time.frameCount;
            if (!entry.Changed) return command;
            return new MeshDrawCommand(entry.Mesh, command.Material, command.PropertyRange,
                entry.Matrix, 0, command.PassId, command.Instancing, command.RenderQueueOverride, command.Layer, command.Storage);
        }
        internal void Prune()
        {
            stale.Clear();
            foreach (var item in entries) if (Time.frameCount - item.Value.Used > 120) stale.Add(item.Key);
            foreach (var key in stale) { entries[key].Mesh?.Dispose(); entries.Remove(key); }
            stale.Clear();
        }
        public void Dispose()
        {
            foreach (var entry in entries.Values) entry.Mesh?.Dispose();
            entries.Clear();
        }
        private static CpuMeshData Build(in MeshDrawCommand command, MapRenderPlan plan,
            IReadOnlyList<Vector2> footprint, bool explicitClip, bool bake, out bool changed)
        {
            changed = false;
            var source = command.Mesh.CpuStorage;
            if (!command.Mesh.IsReadable || command.SubmeshIndex < 0 || command.SubmeshIndex >= source.SubMeshes.Length
                || !source.Layout.TryGetAttribute(VertexAttributeSemantic.Position, out var position)
                || position.Format != VertexAttributeFormat.Float32 || position.Dimension != 3) return null;
            var sub = source.SubMeshes[command.SubmeshIndex];
            if (sub.Topology != Waylith.Graphics.Meshes.MeshTopology.Triangles || sub.IndexCount == 0) return null;
            // Keep unknown packed/integer channels intact by declining to alter such meshes.
            foreach (var attr in source.Layout.Attributes)
                if (attr.Format != VertexAttributeFormat.Float32 && attr.Format != VertexAttributeFormat.UNorm8) return null;
            var positions = MeshArrays.GetPositions(source);
            var matrix = new MapDrawCommand(command).Matrix;
            int Index(int at) => source.IndexFormat == MeshIndexFormat.UInt16
                ? MemoryMarshal.Read<ushort>(source.GetIndexBuffer().AsSpan().Slice(at * 2)) + sub.BaseVertex
                : (int)MemoryMarshal.Read<uint>(source.GetIndexBuffer().AsSpan().Slice(at * 4)) + sub.BaseVertex;
            Vector3 Point(int at) { var p = positions[at]; return matrix.MultiplyPoint3x4(new Vector3(p.X, p.Y, p.Z)); }
            Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), max = -min;
            for (int i = sub.IndexStart; i < sub.IndexStart + sub.IndexCount; i++)
            {
                var point = Point(Index(i));
                min = Vector3.Min(min, point); max = Vector3.Max(max, point);
            }
            if (!MapOverlayGeometry.IsClipCandidate(min, max, plan.Source.Size.x, plan.Source.Size.z, explicitClip)) return null;
            if (footprint == null)
            {
                changed = true;
                return source.Clone();
            }
            if (MapOverlayGeometry.TryClassifyBounds(min, max, footprint, out bool inside))
            {
                changed = !inside || bake;
                return inside && bake ? source.Clone() : null;
            }
            var vertices = new List<(int a, int b, int c, Vector3 weights)>();
            for (int i = sub.IndexStart; i + 2 < sub.IndexStart + sub.IndexCount; i += 3)
            {
                int a = Index(i), b = Index(i + 1), c = Index(i + 2);
                var polygon = MapOverlayGeometry.Clip(Point(a), Point(b), Point(c), footprint);
                for (int k = 1; k + 1 < polygon.Count; k++)
                {
                    vertices.Add((a, b, c, polygon[0].Weights));
                    vertices.Add((a, b, c, polygon[k].Weights));
                    vertices.Add((a, b, c, polygon[k + 1].Weights));
                }
            }
            changed = true;
            if (vertices.Count == 0) return null;
            var output = new CpuMeshData();
            output.SetVertexLayout(source.Layout, vertices.Count);
            foreach (var attr in source.Layout.Attributes)
            {
                int stride = source.Layout.GetStreamStride(attr.Stream);
                var destination = output.GetVertexStream(attr.Stream).AsSpan();
                for (int i = 0; i < vertices.Count; i++)
                {
                    var v = vertices[i];
                    for (int component = 0; component < attr.Dimension; component++)
                    {
                        int size = attr.Format == VertexAttributeFormat.Float32 ? 4 : 1;
                        int offset = attr.OffsetBytes + component * size;
                        float Read(int vertex) => size == 4
                            ? MemoryMarshal.Read<float>(source.GetVertexStream(attr.Stream).AsSpan().Slice(vertex * stride + offset))
                            : source.GetVertexStream(attr.Stream).AsSpan()[vertex * stride + offset];
                        float value = Read(v.a) * v.weights.x + Read(v.b) * v.weights.y + Read(v.c) * v.weights.z;
                        if (size == 4) MemoryMarshal.Write(destination.Slice(i * stride + offset), in value);
                        else destination[i * stride + offset] = (byte)Mathf.Clamp(Mathf.RoundToInt(value), 0, 255);
                    }
                }
            }
            output.SetIndexBufferParams(vertices.Count, MeshIndexFormat.UInt32);
            var outputIndices = MemoryMarshal.Cast<byte, uint>(output.GetIndexBuffer().AsSpan());
            for (int i = 0; i < vertices.Count; i++) outputIndices[i] = (uint)i;
            output.SetSubMeshCount(1);
            output.SetSubMesh(0, new SubMesh(0, vertices.Count));
            return output;
        }
    }
}
#endif
