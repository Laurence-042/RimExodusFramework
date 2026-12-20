#if RIMWORLD_1_7
using System;
using System.Collections.Generic;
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

    // Local coordinates stay valid across focus changes. Only the submitted matrix is frame-specific.
    internal sealed class ShadowFootprint : IDisposable
    {
        private readonly bool[] cells;
        private readonly int width, height;
        private readonly HashSet<Section> changed = new();
        private NativeMesh ground;
        private bool built;
        internal readonly NativeMesh Exterior;

        internal ShadowFootprint(int width, int height)
        {
            this.width = width;
            this.height = height;
            cells = new bool[width * height];
            // Same extent as MapDrawLayer_ExteriorLightingOverlay. Its light plane remains suppressed.
            const int pad = 200;
            Exterior = MeshFor(new List<CellRect> {
                new(-pad, 0, pad, height), new(width, 0, pad, height),
                new(-pad, -pad, width + pad * 2, pad), new(-pad, height, width + pad * 2, pad)
            });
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
            Exterior.Dispose();
        }
    }

    internal sealed class MapShadowPass
    {
        private readonly Dictionary<Map, ShadowFootprint> masks = new();
        private MaskMaterial reset, mask, wall, fade, indoor, roof;
        private bool failed;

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

        internal void Invalidate(Section section)
        {
            if (masks.TryGetValue(section.map, out var entry)) entry.Invalidate(section);
        }

        internal void Forget(Map map)
        {
            if (masks.Remove(map, out var entry)) entry.Dispose();
        }

        internal void Clear()
        {
            foreach (var entry in masks.Values) entry.Dispose();
            masks.Clear();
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
            Enqueue(plan, entry.Exterior, mask, matrix, 3165);
            if (probe != null) probe.Exterior++;
        }

        // Called after Freeze. The original shadow commands retain the actual material,
        // uniforms and geometry, including changes made by other mods.
        internal bool Route(in MeshDrawCommand draw, MapRenderPlan plan)
        {
            var material = draw.Material;
            var probe = plan.ShadowProbe;
            if (material == wall || material == fade)
            {
                if (probe != null) probe.Shadows++;
                return true;
            }
            if (material == mask && MapLighting.Layer is SectionLayer_Terrain)
            {
                if (probe != null) probe.TerrainMasks++;
                return true;
            }
            if ((material == indoor || material == roof) && MapLighting.Layer is SectionLayer_IndoorMask
                && draw.Instancing == null)
            {
                // Only write bit 4 here. Weather and glow need the full masks at their native time.
                using var sample = new SnowMeshProbe.Sample(probe?.Submit);
                Enqueue(plan, draw.Mesh, mask, draw.Matrix, 3165, draw.SubmeshIndex);
                if (probe != null) probe.IndoorMasks++;
            }
            return false;
        }
    }
}
#endif
