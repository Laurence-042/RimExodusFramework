#if RIMWORLD_1_7
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Verse;
using Waylith.Graphics.Meshes;
using Waylith.Rendering;
using Matrix = System.Numerics.Matrix4x4;
using Point = System.Numerics.Vector3;
using MaskMaterial = Waylith.Rendering.Material;
using NativeMesh = Waylith.Graphics.Meshes.Mesh;

namespace RimExodus.Maps
{
    public sealed class ShadowMeshProbe
    {
        internal readonly SnowMeshProbe.Counter Build = new(), Submit = new();
        internal long Hits, Shadows, TerrainMasks, IndoorMasks, Resets, Exterior;
        public void AppendAndReset(StringBuilder log)
        {
            Build.Report(log, "REFShadowMaskBuild");
            log.AppendLine();
            Submit.Report(log, "REFShadowMaskSubmit");
            log.AppendLine();
            log.Append("  REFShadows: hits=").Append(Hits).Append(" shadows=").Append(Shadows)
                .Append(" terrainMasks=").Append(TerrainMasks).Append(" indoorCopies=").Append(IndoorMasks)
                .Append(" resets=").Append(Resets).Append(" exterior=").Append(Exterior).AppendLine();
            Hits = Shadows = TerrainMasks = IndoorMasks = Resets = Exterior = 0;
        }
    }

    internal enum ShadowRoute : byte { Native, Early, Drop }

    // A stencil guard may only mask pixels where no visible plan has real terrain. Other maps'
    // cells keep whatever their own reset/shadows wrote, so their phase-2 shadow materials
    // still read an unclaimed stencil. Cell samples are exact for cell-aligned transforms
    // (the seamless layout) and conservative for rotated or scaled ones.
    internal sealed class ShadowGuard
    {
        internal struct Other
        {
            internal MapRenderPlan Plan;
            internal UnityEngine.Matrix4x4 ToOther;
            internal float MinX, MaxX, MinZ, MaxZ;
        }
        private static readonly float[] SampleX = { .5f, .25f, .75f, .75f, .25f };
        private static readonly float[] SampleZ = { .5f, .25f, .25f, .75f, .75f };
        internal readonly Other[] Others;
        internal readonly ulong Key;

        internal ShadowGuard(MapRenderPlan plan, MapRenderPlan[] visible, long terrainVersion)
        {
            var list = new List<Other>(visible.Length);
            ulong key = Mix(14695981039346656037UL, terrainVersion);
            key = MixMatrix(key, plan.Transform.Matrix);
            key = Mix(key, RuntimeHelpers.GetHashCode(plan.Source));
            for (int i = 0; i < visible.Length; i++)
            {
                MapRenderPlan other = visible[i];
                if (other == null || ReferenceEquals(other, plan) || other.Source == null || other.HasTerrain == null)
                    continue;
                UnityEngine.Matrix4x4 toPlan = plan.Transform.Inverse * other.Transform.Matrix;
                IntVec3 size = other.Source.Size;
                float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
                for (int corner = 0; corner < 4; corner++)
                {
                    float x = corner == 0 || corner == 3 ? 0f : size.x;
                    float z = corner < 2 ? 0f : size.z;
                    var point = toPlan.MultiplyPoint3x4(new UnityEngine.Vector3(x, 0f, z));
                    minX = Math.Min(minX, point.x); maxX = Math.Max(maxX, point.x);
                    minZ = Math.Min(minZ, point.z); maxZ = Math.Max(maxZ, point.z);
                }
                // Bounds are in this plan's local space and only reject samples outside the
                // other map's rectangle; terrain ownership is still decided by HasTerrain.
                list.Add(new Other { Plan = other, ToOther = other.Transform.Inverse * plan.Transform.Matrix,
                    MinX = minX - .001f, MaxX = maxX + .001f, MinZ = minZ - .001f, MaxZ = maxZ + .001f });
                key = Mix(key, RuntimeHelpers.GetHashCode(other.Source));
                key = Mix(key, ((long)size.x << 32) | (uint)size.z);
                key = MixMatrix(key, other.Transform.Matrix);
            }
            Others = list.ToArray();
            Key = key;
        }

        internal bool Covered(int cellX, int cellZ)
        {
            for (int i = 0; i < Others.Length; i++)
            {
                Other other = Others[i];
                if (cellX + 1f <= other.MinX || cellX >= other.MaxX
                    || cellZ + 1f <= other.MinZ || cellZ >= other.MaxZ) continue;
                for (int s = 0; s < 5; s++)
                {
                    float x = cellX + SampleX[s], z = cellZ + SampleZ[s];
                    if (x < other.MinX || x > other.MaxX || z < other.MinZ || z > other.MaxZ) continue;
                    var q = other.ToOther.MultiplyPoint3x4(new UnityEngine.Vector3(x, 0f, z));
                    int qx = (int)Math.Floor(q.x), qz = (int)Math.Floor(q.z);
                    IntVec3 size = other.Plan.Source.Size;
                    if ((uint)qx < (uint)size.x && (uint)qz < (uint)size.z
                        && other.Plan.HasTerrain(other.Plan.Source, new IntVec3(qx, 0, qz))) return true;
                }
            }
            return false;
        }

        private static ulong Mix(ulong hash, long value) => (hash ^ (ulong)value) * 1099511628211UL;
        private static ulong MixFloat(ulong hash, float value) => Mix(hash, BitConverter.SingleToInt32Bits(value));
        private static ulong MixMatrix(ulong hash, UnityEngine.Matrix4x4 m)
        {
            hash = MixFloat(hash, m.m00); hash = MixFloat(hash, m.m01);
            hash = MixFloat(hash, m.m02); hash = MixFloat(hash, m.m03);
            hash = MixFloat(hash, m.m10); hash = MixFloat(hash, m.m11);
            hash = MixFloat(hash, m.m12); hash = MixFloat(hash, m.m13);
            hash = MixFloat(hash, m.m20); hash = MixFloat(hash, m.m21);
            hash = MixFloat(hash, m.m22); hash = MixFloat(hash, m.m23);
            hash = MixFloat(hash, m.m30); hash = MixFloat(hash, m.m31);
            hash = MixFloat(hash, m.m32); hash = MixFloat(hash, m.m33);
            return hash;
        }
    }

    // Local coordinates stay valid across focus changes. Only the submitted matrix is frame-specific.
    internal sealed class ShadowFootprint : IDisposable
    {
        private readonly bool[] cells;
        private readonly int width, height;
        private readonly HashSet<Section> changed = new();
        private NativeMesh ground, exterior;
        private bool built, exteriorBuilt, exteriorFiltered;
        private ulong exteriorKey;

        internal ShadowFootprint(int width, int height)
        {
            this.width = width;
            this.height = height;
            cells = new bool[width * height];
        }

        internal void Invalidate(Section section) => changed.Add(section);

        private bool Refresh(MapRenderPlan plan, CellRect rect)
        {
            bool dirty = false;
            for (int z = rect.minZ; z <= rect.maxZ; z++)
                for (int x = rect.minX; x <= rect.maxX; x++)
                {
                    int index = z * width + x;
                    bool solid = plan.HasTerrain(plan.Source, new IntVec3(x, 0, z));
                    dirty |= cells[index] != solid;
                    cells[index] = solid;
                }
            return dirty;
        }

        internal NativeMesh Ground(MapRenderPlan plan)
        {
            var probe = plan.ShadowProbe;
            bool dirty = !built;
            foreach (var section in changed) dirty |= Refresh(plan, section.CellRect);
            changed.Clear();
            if (!dirty)
            {
                if (probe != null) probe.Hits++;
                return ground;
            }
            using var sample = new SnowMeshProbe.Sample(probe?.Build);
            if (!built) Refresh(plan, new CellRect(0, 0, width, height));
            var runs = new List<CellRect>(height);
            for (int z = 0; z < height; z++)
            {
                int start = -1;
                for (int x = 0; x <= width; x++)
                {
                    if (x < width && cells[z * width + x])
                    {
                        if (start < 0) start = x;
                    }
                    else if (start >= 0)
                    {
                        runs.Add(new CellRect(start, z, x - start, 1));
                        start = -1;
                    }
                }
            }
            var replacement = runs.Count == 0 ? null : MeshFor(runs);
            ground?.Dispose();
            built = true;
            return ground = replacement;
        }

        // Same extent as MapDrawLayer_ExteriorLightingOverlay (its light plane remains suppressed),
        // minus the cells of every other visible plan whose HasTerrain is true. Rebuilt only when
        // the owning plan's transform, the visible plan set or the terrain revision changes.
        internal NativeMesh ExteriorFor(MapRenderPlan plan, ShadowGuard guard)
        {
            bool filtered = guard != null;
            ulong key = filtered ? guard.Key : 0UL;
            if (exteriorBuilt && exteriorFiltered == filtered && exteriorKey == key) return exterior;
            const int pad = 200;
            var runs = new List<CellRect>();
            for (int z = -pad; z < height + pad; z++)
            {
                int start = int.MinValue;
                for (int x = -pad; x <= width + pad; x++)
                {
                    bool guardCell = x < width + pad && z < height + pad
                        && (x < 0 || x >= width || z < 0 || z >= height)
                        && (guard == null || !guard.Covered(x, z));
                    if (guardCell)
                    {
                        if (start == int.MinValue) start = x;
                    }
                    else if (start != int.MinValue)
                    {
                        runs.Add(new CellRect(start, z, x - start, 1));
                        start = int.MinValue;
                    }
                }
            }
            var replacement = runs.Count == 0 ? null : MeshFor(runs);
            exterior?.Dispose();
            exterior = replacement;
            exteriorKey = key;
            exteriorFiltered = filtered;
            exteriorBuilt = true;
            return replacement;
        }

        private static readonly VertexLayout Positions = new(new[] {
            new VertexAttribute(VertexAttributeSemantic.Position, VertexAttributeFormat.Float32, 3, 0, 0) });

        private static NativeMesh MeshFor(List<CellRect> rectangles)
        {
            var cpu = new CpuMeshData();
            cpu.SetVertexLayout(Positions, rectangles.Count * 4);
            cpu.SetIndexBufferParams(rectangles.Count * 6, MeshIndexFormat.UInt32);
            var vertices = MemoryMarshal.Cast<byte, Point>(cpu.GetVertexStream(0).AsSpan());
            var indices = MemoryMarshal.Cast<byte, uint>(cpu.GetIndexBuffer().AsSpan());
            int v = 0, i = 0;
            foreach (var r in rectangles)
            {
                uint first = (uint)v;
                vertices[v++] = new Point(r.minX, 0, r.minZ);
                vertices[v++] = new Point(r.minX, 0, r.maxZ + 1);
                vertices[v++] = new Point(r.maxX + 1, 0, r.maxZ + 1);
                vertices[v++] = new Point(r.maxX + 1, 0, r.minZ);
                indices[i++] = first; indices[i++] = first + 1; indices[i++] = first + 2;
                indices[i++] = first; indices[i++] = first + 2; indices[i++] = first + 3;
            }
            cpu.SetSubMeshCount(1);
            cpu.SetSubMesh(0, new SubMesh(0, i));
            MeshArrays.RecalculateBounds(cpu);
            return new NativeMesh(cpu) { DebugName = "REF surface stencil" };
        }

        public void Dispose()
        {
            ground?.Dispose();
            exterior?.Dispose();
        }
    }

    internal sealed class MapShadowPass
    {
        private readonly struct TerrainMaskKey : IEquatable<TerrainMaskKey>
        {
            internal readonly NativeMesh Mesh;
            internal readonly int Submesh;
            internal readonly Matrix Frozen;
            internal readonly Map Map;
            internal TerrainMaskKey(NativeMesh mesh, int submesh, Matrix frozen, Map map)
            { Mesh = mesh; Submesh = submesh; Frozen = frozen; Map = map; }
            public bool Equals(TerrainMaskKey other) => ReferenceEquals(Mesh, other.Mesh) && Submesh == other.Submesh
                && Frozen == other.Frozen && ReferenceEquals(Map, other.Map);
            public override bool Equals(object obj) => obj is TerrainMaskKey other && Equals(other);
            public override int GetHashCode() => unchecked(((RuntimeHelpers.GetHashCode(Mesh) * 397) ^ Submesh) * 397
                ^ RuntimeHelpers.GetHashCode(Map) ^ Frozen.GetHashCode());
        }
        private sealed class TerrainMaskEntry
        {
            internal NativeMesh Mesh;
            internal bool Unchanged;
            internal long Version;
            internal ulong Signature;
            internal int Used;
            internal void Release() { Mesh?.Dispose(); Mesh = null; Unchanged = false; }
        }
        private readonly Dictionary<Map, ShadowFootprint> masks = new();
        private MapRenderPlan[] visible = Array.Empty<MapRenderPlan>();
        private readonly Dictionary<MapRenderPlan, ShadowGuard> guards = new();
        private readonly Dictionary<TerrainMaskKey, TerrainMaskEntry> terrainMasks = new();
        private readonly List<TerrainMaskKey> staleTerrain = new();
        private int generation;
        private long terrainVersion;
        private MaskMaterial reset, mask, wall, fade, indoor, roof;
        private bool failed, filterWarned;

        internal bool Ready()
        {
            if (failed) return false;
            if (reset != null) return true;
            try
            {
                if (!ShaderRegistry.TryResolve("REF_ShadowReset", out var shader)
                    || !ValidReset(shader.Program))
                    throw new InvalidOperationException("REF_ShadowReset is missing or incompatible.");
                mask = MatBases.ShadowMask.engineMaterial;
                if (!ValidGuard(mask.Shader.Program) || mask.Shader.SceneGrab != null)
                    throw new InvalidOperationException("ShadowMask cannot be used as a stencil-only guard.");
                wall = MatBases.SunShadow.engineMaterial;
                fade = MatBases.SunShadowFade.engineMaterial;
                indoor = MatBases.IndoorMask.engineMaterial;
                roof = MatBases.RoofedOutdoorMask.engineMaterial;
                reset = new MaskMaterial(shader, "REF surface stencil reset");
                return true;
            }
            catch (Exception error)
            {
                failed = true;
                Log.Warning("[RimExodus.Maps] Surface shadow isolation disabled: " + error);
                return false;
            }
        }

        private static bool StencilOnly(ShaderProgramDefinition program) =>
            program != null && !program.depthTest && !program.depthWrite && !program.colorWrite
            && program.stencilEnabled
            && program.stencilCompare == StencilCompare.Always && program.stencilPassOp == StencilOp.Replace;

        internal static bool ValidReset(ShaderProgramDefinition program) =>
            StencilOnly(program) && program.stencilRef == 0 && program.stencilWriteMask == 0x0D;

        internal static bool ValidGuard(ShaderProgramDefinition program) =>
            StencilOnly(program) && (program.stencilRef & 4) != 0 && program.stencilWriteMask == 4;

        // One immutable snapshot of the frame's admitted views; never re-read during Route.
        internal void SetPlans(ICollection<MapRenderPlan> plans)
        {
            if (plans == null || plans.Count <= 1) visible = Array.Empty<MapRenderPlan>();
            else
            {
                var next = new MapRenderPlan[plans.Count];
                plans.CopyTo(next, 0);
                visible = next;
            }
            guards.Clear();
            generation++;
            if ((generation & 63) == 0) Prune();
        }

        private ShadowGuard GuardFor(MapRenderPlan plan)
        {
            if (!guards.TryGetValue(plan, out var guard))
                guards.Add(plan, guard = new ShadowGuard(plan, visible, terrainVersion));
            return guard;
        }

        internal void Invalidate(Section section)
        {
            terrainVersion++;
            if (masks.TryGetValue(section.map, out var entry)) entry.Invalidate(section);
        }

        internal void Forget(Map map)
        {
            if (masks.Remove(map, out var entry)) entry.Dispose();
            staleTerrain.Clear();
            foreach (var pair in terrainMasks) if (ReferenceEquals(pair.Key.Map, map)) staleTerrain.Add(pair.Key);
            for (int i = 0; i < staleTerrain.Count; i++)
            {
                terrainMasks[staleTerrain[i]].Release();
                terrainMasks.Remove(staleTerrain[i]);
            }
            staleTerrain.Clear();
            guards.Clear();
        }

        internal void Prune()
        {
            staleTerrain.Clear();
            foreach (var pair in terrainMasks) if (pair.Value.Used < generation - 2) staleTerrain.Add(pair.Key);
            for (int i = 0; i < staleTerrain.Count; i++)
            {
                terrainMasks[staleTerrain[i]].Release();
                terrainMasks.Remove(staleTerrain[i]);
            }
            staleTerrain.Clear();
        }

        internal void Clear()
        {
            foreach (var entry in masks.Values) entry.Dispose();
            masks.Clear();
            foreach (var entry in terrainMasks.Values) entry.Release();
            terrainMasks.Clear();
            visible = Array.Empty<MapRenderPlan>();
            guards.Clear();
            reset?.Dispose();
            reset = null;
        }

        private static void Enqueue(MapRenderPlan plan, NativeMesh mesh, MaskMaterial material,
            Matrix matrix, int queue, int submesh = 0)
        {
            var draw = new MeshDrawCommand(mesh, material, default, matrix, submesh, LayerPassRouter.Resolve(0), null, queue,
                WaylithMapLayers.PhaseLayer(plan.BackgroundOrder, 0));
            MeshDrawSubmission.Enqueue(in draw);
        }

        internal void SubmitMasks(MapRenderPlan plan)
        {
            var probe = plan.ShadowProbe;
            using var sample = new SnowMeshProbe.Sample(probe?.Submit);
            var map = plan.Source;
            if (!masks.TryGetValue(map, out var entry))
                masks.Add(map, entry = new ShadowFootprint(map.Size.x, map.Size.z));
            var matrix = UnityEngine.Matrix4x4.ToNumerics(plan.Transform.Matrix);
            var ground = entry.Ground(plan);
            if (ground != null)
            {
                Enqueue(plan, ground, reset, matrix, 1);
                if (probe != null) probe.Resets++;
            }
            NativeMesh exterior;
            try { exterior = entry.ExteriorFor(plan, GuardFor(plan)); }
            catch (Exception error)
            {
                exterior = entry.ExteriorFor(plan, null);
                if (!filterWarned)
                {
                    filterWarned = true;
                    Log.Warning("[RimExodus.Maps] Exterior shadow guard clipping failed; using the full guard: " + error);
                }
            }
            if (exterior != null)
            {
                Enqueue(plan, exterior, mask, matrix, 3165);
                if (probe != null) probe.Exterior++;
            }
        }

        // Called after Freeze. The original shadow commands retain the actual material,
        // uniforms and geometry, including changes made by other mods.
        internal ShadowRoute Route(ref MeshDrawCommand draw, MapRenderPlan plan)
        {
            var material = draw.Material;
            var probe = plan.ShadowProbe;
            if (material == wall || material == fade)
            {
                if (probe != null) probe.Shadows++;
                return ShadowRoute.Early;
            }
            if (material == mask && MapLighting.Layer is SectionLayer_Terrain)
            {
                if (probe != null) probe.TerrainMasks++;
                return TerrainMaskRoute(ref draw, plan);
            }
            if ((material == indoor || material == roof) && MapLighting.Layer is SectionLayer_IndoorMask
                && draw.Instancing == null)
            {
                // Only write bit 4 here. Weather and glow need the full masks at their native time.
                using var sample = new SnowMeshProbe.Sample(probe?.Submit);
                Enqueue(plan, draw.Mesh, mask, draw.Matrix, 3165, draw.SubmeshIndex);
                if (probe != null) probe.IndoorMasks++;
            }
            return ShadowRoute.Native;
        }

        // SectionLayer_Terrain draws one quad per dontRender cell with ShadowMask. Its native
        // role is a stencil guard for this plan's own void, so drop only the triangles that sit
        // over another visible plan's real terrain. Rotated/scaled plans also fall back to this
        // per-triangle test instead of assuming display-aligned cells.
        private ShadowRoute TerrainMaskRoute(ref MeshDrawCommand draw, MapRenderPlan plan)
        {
            if (visible.Length <= 1) return ShadowRoute.Early;
            var guard = GuardFor(plan);
            if (guard.Others.Length == 0) return ShadowRoute.Early;
            var mesh = draw.Mesh;
            if (mesh == null) return ShadowRoute.Early;
            var key = new TerrainMaskKey(mesh, draw.SubmeshIndex, draw.Matrix, plan.Source);
            if (!terrainMasks.TryGetValue(key, out var entry) || entry.Version != mesh.Version || entry.Signature != guard.Key)
            {
                if (entry == null) terrainMasks.Add(key, entry = new TerrainMaskEntry());
                entry.Release();
                entry.Version = mesh.Version;
                entry.Signature = guard.Key;
                try { BuildTerrainMask(draw, plan, guard, entry); }
                catch (Exception error)
                {
                    entry.Release();
                    entry.Unchanged = true;
                    if (!filterWarned)
                    {
                        filterWarned = true;
                        Log.Warning("[RimExodus.Maps] Terrain shadow mask clipping failed; keeping the original masks: " + error);
                    }
                }
            }
            entry.Used = generation;
            if (entry.Unchanged) return ShadowRoute.Early;
            if (entry.Mesh == null) return ShadowRoute.Drop;
            draw = new MeshDrawCommand(entry.Mesh, draw.Material, draw.PropertyRange, draw.Matrix, 0,
                draw.PassId, draw.Instancing, draw.RenderQueueOverride, draw.Layer, draw.Storage);
            return ShadowRoute.Early;
        }

        private void BuildTerrainMask(in MeshDrawCommand draw, MapRenderPlan plan, ShadowGuard guard, TerrainMaskEntry entry)
        {
            var mesh = draw.Mesh;
            if (!mesh.IsReadable)
            {
                entry.Unchanged = true;
                if (!filterWarned)
                {
                    filterWarned = true;
                    Log.Warning("[RimExodus.Maps] Terrain shadow masks are not readable; keeping the original masks.");
                }
                return;
            }
            var source = mesh.CpuStorage;
            if (draw.SubmeshIndex < 0 || draw.SubmeshIndex >= source.SubMeshes.Length) { entry.Unchanged = true; return; }
            var sub = source.SubMeshes[draw.SubmeshIndex];
            if (sub.Topology != MeshTopology.Triangles || sub.IndexCount < 3
                || !source.Layout.TryGetAttribute(VertexAttributeSemantic.Position, out var position)
                || position.Format != VertexAttributeFormat.Float32 || position.Dimension != 3)
            { entry.Unchanged = true; return; }
            UnityEngine.Matrix4x4 local = plan.Transform.Inverse * new MapDrawCommand(draw).Matrix;
            var positions = MeshArrays.GetPositions(source);
            int Index(int at) => source.IndexFormat == MeshIndexFormat.UInt16
                ? MemoryMarshal.Read<ushort>(source.GetIndexBuffer().AsSpan().Slice(at * 2)) + sub.BaseVertex
                : (int)MemoryMarshal.Read<uint>(source.GetIndexBuffer().AsSpan().Slice(at * 4)) + sub.BaseVertex;
            int end = sub.IndexStart + sub.IndexCount;
            var kept = new List<uint>(sub.IndexCount);
            for (int i = sub.IndexStart; i + 2 < end; i += 3)
            {
                int a = Index(i), b = Index(i + 1), c = Index(i + 2);
                var pa = positions[a]; var pb = positions[b]; var pc = positions[c];
                var centroid = local.MultiplyPoint3x4(new UnityEngine.Vector3(
                    (pa.X + pb.X + pc.X) / 3f, 0f, (pa.Z + pb.Z + pc.Z) / 3f));
                int cx = (int)Math.Floor(centroid.x), cz = (int)Math.Floor(centroid.z);
                if (!guard.Covered(cx, cz)) { kept.Add((uint)a); kept.Add((uint)b); kept.Add((uint)c); }
            }
            if (kept.Count == sub.IndexCount) { entry.Unchanged = true; return; }
            if (kept.Count == 0) { entry.Mesh = null; return; }
            var output = new CpuMeshData();
            output.SetVertexLayout(source.Layout, source.VertexCount);
            foreach (var attribute in source.Layout.Attributes)
                source.GetVertexStream(attribute.Stream).AsSpan().CopyTo(output.GetVertexStream(attribute.Stream).AsSpan());
            output.SetIndexBufferParams(kept.Count, MeshIndexFormat.UInt32);
            var indices = MemoryMarshal.Cast<byte, uint>(output.GetIndexBuffer().AsSpan());
            for (int i = 0; i < kept.Count; i++) indices[i] = kept[i];
            output.SetSubMeshCount(1);
            output.SetSubMesh(0, new SubMesh(0, kept.Count));
            MeshArrays.RecalculateBounds(output);
            entry.Mesh = new NativeMesh(output) { DebugName = "REF terrain shadow mask" };
        }
    }
}
#endif
