#if RIMWORLD_1_7
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using UnityEngine;
using Waylith.Graphics.Meshes;
using Waylith.Rendering;
using NativeMesh = Waylith.Graphics.Meshes.Mesh;

namespace RimExodus.Maps
{
    /// <summary>
    /// Optional consumer hook for a host-independent snow texture phase. When <see cref="OffsetProvider"/>
    /// is set, the snow phase bake uses per-map world-anchor offsets instead of the plan's host-relative
    /// display offset, and the focused map's snow is baked too (not only neighboring maps). The provider
    /// returns the XZ translation to bake into that map's snow vertices so the Snow shader's object-space
    /// UV becomes a fixed world coordinate; the returned command matrix cancels it so world display
    /// positions are unchanged. Returning Vector3.zero leaves that map unbaked (its local XZ already is
    /// the world coordinate, e.g. the world-origin map). Null provider preserves the legacy host-relative
    /// phase bake. The provider is cached per map by each clipper and must be stable for a session.
    /// </summary>
    public static class SnowPhaseAnchor
    {
        public static Func<Verse.Map, Vector3> OffsetProvider;
    }

    internal sealed class MapOverlayClipper : IDisposable
    {
        private sealed class Entry
        {
            internal long Version;
            internal NativeMesh Mesh;
            internal int Used;
            internal bool Changed;
            internal System.Numerics.Matrix4x4 RenderMatrix;
            internal bool Baked;
            internal Vector3 BakeOffset;
        }
        private readonly Dictionary<(NativeMesh, int, System.Numerics.Matrix4x4, bool, bool, Vector3), Entry> entries = new();
        private readonly List<(NativeMesh, int, System.Numerics.Matrix4x4, bool, bool, Vector3)> stale = new();
        private readonly Dictionary<(NativeMesh, int, System.Numerics.Matrix4x4, int), Entry> maskedEntries = new();
        private readonly List<(NativeMesh, int, System.Numerics.Matrix4x4, int)> maskedStale = new();
        private readonly List<(int used, (NativeMesh, int, System.Numerics.Matrix4x4, bool, bool, Vector3) key)> eviction = new();
        private readonly List<(int used, (NativeMesh, int, System.Numerics.Matrix4x4, int) key)> maskedEviction = new();
        private readonly Dictionary<Verse.Map, Vector3> snowPhaseOffsets = new Dictionary<Verse.Map, Vector3>();
        private Func<Verse.Map, Vector3> snowPhaseProvider;
        private IReadOnlyList<Vector2> footprint;
        // Focus switches alternate a map between focused (identity plan, no bake) and neighbor
        // (display-translated plan, snow phase baked) roles. The same role/offset variant is reused
        // only after a full round trip (two host changes, ~220-246 frames in a focus-switch repro), so
        // the old 120-frame idle limit discarded every alternate-role cache entry just before reuse.
        // Keep idle entries for 10 s at 60 FPS. A busy map can legitimately hold hundreds of active
        // entries (every visible 17x17 section of every clipped layer, typically ~360 per role),
        // so the size cap is only a high-water mark for idle entries: it never evicts entries used
        // in the last 3 s (protects the active frame + the alternating role), and eviction only
        // drops caches (a later miss rebuilds the identical mesh, visual equivalence).
        // Memory口径: a full baked snow section mesh is 2601 vertices / 6936 indices (~70 KB
        // buffer data, plus the GPU copy); typical focused-role entries hold no mesh at all.
        private const int EntryRetentionFrames = 600;
        private const int IdleEvictFrames = 180;
        private const int MaxEntriesPerClipper = 2048;

        // Gate 2 production defaults (1.7 only; 1.6 does not compile this file):
        //   phase bake is ON by default. A dev opt-out file %TEMP%\\rex-no-snow-phase-bake disables
        //   it (file present = off, file removed = on). The old opt-in file rex-snow-phase-bake is
        //   obsolete and ignored.
        //   Diagnostics are strictly opt-in via %TEMP%\\rex-snow-phase-log; by default no phase log
        //   is written to %TEMP% (and no log file is created).
        // Both files are re-read at most once per 120 frames (about 2 s at 60 FPS), never per frame
        // or per command; the last state is cached.
        // The footprint clip path uses this gate; the pre-existing cell-mask dev path already bakes
        // in baseline when rex-snow-cell-mask is on and is unaffected by this gate.
        private const string SnowBakeOptOut = "rex-no-snow-phase-bake";
        private const string SnowDiagGate = "rex-snow-phase-log";
        private const string SnowDiagFile = "rex-snow-phase.log";
        private const int GateRefreshFrames = 120;
        private static bool snowPhaseBake = true;
        private static bool snowPhaseDiag;
        private static bool snowPhaseGateInitialized;
        private static int snowPhaseGateFrame = -1000;
        private static readonly HashSet<string> snowPhaseSeen = new HashSet<string>();

        private static void RefreshDevGates()
        {
            var frame = Time.frameCount;
            if (frame - snowPhaseGateFrame < GateRefreshFrames) return;
            snowPhaseGateFrame = frame;
            bool on = true, diag = false;
            try
            {
                var temp = Path.GetTempPath();
                on = !File.Exists(Path.Combine(temp, SnowBakeOptOut));
                diag = File.Exists(Path.Combine(temp, SnowDiagGate));
            }
            catch
            {
                on = true;
                diag = false;
            }
            if (!snowPhaseGateInitialized || on != snowPhaseBake || diag != snowPhaseDiag)
            {
                snowPhaseGateInitialized = true;
                snowPhaseBake = on;
                snowPhaseDiag = diag;
                snowPhaseSeen.Clear();
                if (diag)
                    LogRaw("[gate] frame=" + frame + " tick=" + Tick + " focus=" + UserFocus + " scope=" + Scope
                        + " bake=" + (on ? 1 : 0) + " diag=1");
            }
        }

        private static int Tick
        {
            get
            {
                try { return Verse.GenTicks.TicksGame; }
                catch { return -1; }
            }
        }

        /// <summary>Real user focus (Current.Game.CurrentMap), not the per-plan render scope.</summary>
        private static int UserFocus
        {
            get
            {
                try
                {
                    var game = Verse.Current.Game;
                    return game != null && game.CurrentMap != null ? game.CurrentMap.uniqueID : -1;
                }
                catch { return -1; }
            }
        }

        /// <summary>Current render-scope map (Find.CurrentMap is redirected per plan in native rendering).</summary>
        private static int Scope
        {
            get
            {
                try { return Verse.Find.CurrentMap != null ? Verse.Find.CurrentMap.uniqueID : -1; }
                catch { return -1; }
            }
        }

        private static void LogRaw(string text)
        {
            if (!snowPhaseDiag) return;
            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), SnowDiagFile),
                    DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + text + Environment.NewLine);
            }
            catch
            {
                // dev diagnostic only
            }
        }

        /// <summary>State-change diagnostics: each distinct state line is emitted once per gate state.</summary>
        private static void Diag(string key, string text)
        {
            if (!snowPhaseDiag) return;
            if (!snowPhaseSeen.Add(key)) return;
            LogRaw(text);
        }

        private static void DiagEvent(string text)
        {
            if (!snowPhaseDiag) return;
            LogRaw(text);
        }

        private static bool IsSnow(in MeshDrawCommand command)
            => new MapDrawCommand(command).UsesMaterial(Verse.MatBases.Snow);

        private static bool IsPureXZTranslation(Matrix4x4 m)
        {
            const float eps = 1e-4f;
            return Mathf.Abs(m.m00 - 1f) < eps && Mathf.Abs(m.m11 - 1f) < eps && Mathf.Abs(m.m22 - 1f) < eps
                && Mathf.Abs(m.m33 - 1f) < eps
                && Mathf.Abs(m.m01) < eps && Mathf.Abs(m.m02) < eps && Mathf.Abs(m.m10) < eps
                && Mathf.Abs(m.m12) < eps && Mathf.Abs(m.m13) < eps && Mathf.Abs(m.m20) < eps
                && Mathf.Abs(m.m21) < eps && Mathf.Abs(m.m30) < eps && Mathf.Abs(m.m31) < eps
                && Mathf.Abs(m.m32) < eps;
        }

        /// <summary>
        /// Content equality for an immutable footprint polygon. Consumers may hand back a fresh list
        /// object whose vertices are geometrically identical after the host/focus changes (RE
        /// ViewInfo slots are re-based per host, so the reference changes even when the polygon is
        /// host-independent). Use the consumer's own SamePoints tolerance (squared distance 1e-6 =
        /// at most 1e-3 cell), which absorbs float rounding from host-frame translations and is far
        /// below one screen pixel; any real geometry change still disposes the cache.
        /// </summary>
        private static bool SameFootprint(IReadOnlyList<Vector2> a, IReadOnlyList<Vector2> b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Count != b.Count) return false;
            for (var i = 0; i < a.Count; i++)
            {
                if ((a[i] - b[i]).sqrMagnitude > 1e-6f) return false;
            }
            return true;
        }

        /// <summary>Same winding sign as MapOverlayGeometry.Clip, hoisted out of the per-triangle clip loop.</summary>
        private static float FootprintWindingSign(IReadOnlyList<Vector2> polygon)
        {
            float area = 0f;
            for (var i = 0; i < polygon.Count; i++)
            {
                var p = polygon[i];
                var q = polygon[(i + 1) % polygon.Count];
                area += p.x * q.y - q.x * p.y;
            }
            return area >= 0f ? 1f : -1f;
        }

        private static int IndexAt(ReadOnlySpan<byte> data, bool index16, int at, int baseVertex)
            => index16
                ? MemoryMarshal.Read<ushort>(data.Slice(at * 2)) + baseVertex
                : (int)MemoryMarshal.Read<uint>(data.Slice(at * 4)) + baseVertex;

        private static Vector3 ReadPoint(ReadOnlySpan<byte> positionData, int at, int stride, int offset,
            bool identity, Matrix4x4 matrix)
        {
            var pos = positionData.Slice(at * stride + offset);
            var point = new Vector3(
                MemoryMarshal.Read<float>(pos),
                MemoryMarshal.Read<float>(pos.Slice(4)),
                MemoryMarshal.Read<float>(pos.Slice(8)));
            return identity ? point : matrix.MultiplyPoint3x4(point);
        }

        private static bool IsIdentityMatrix(Matrix4x4 m)
        {
            const float eps = 1e-4f;
            return Mathf.Abs(m.m00 - 1f) < eps && Mathf.Abs(m.m11 - 1f) < eps
                && Mathf.Abs(m.m22 - 1f) < eps && Mathf.Abs(m.m33 - 1f) < eps
                && Mathf.Abs(m.m01) < eps && Mathf.Abs(m.m02) < eps && Mathf.Abs(m.m03) < eps
                && Mathf.Abs(m.m10) < eps && Mathf.Abs(m.m12) < eps && Mathf.Abs(m.m13) < eps
                && Mathf.Abs(m.m20) < eps && Mathf.Abs(m.m21) < eps && Mathf.Abs(m.m23) < eps
                && Mathf.Abs(m.m30) < eps && Mathf.Abs(m.m31) < eps && Mathf.Abs(m.m32) < eps;
        }

        private bool ShouldBakeSnow(in MeshDrawCommand command, MapRenderPlan plan, bool isSnow, out Vector3 offset)
        {
            offset = Vector3.zero;
            if (!snowPhaseBake || !isSnow) return false;
            var planM = plan.Transform.Matrix;
            if (!IsPureXZTranslation(planM)) return false;
            var commandM = new MapDrawCommand(command).Matrix;
            if (!IsIdentityMatrix(commandM)) return false;
            var provider = SnowPhaseAnchor.OffsetProvider;
            if (provider != null)
            {
                offset = GetSnowPhaseOffset(provider, plan.Source);
                return offset.sqrMagnitude > 1e-8f;
            }
            offset = new Vector3(planM.m03, 0f, planM.m23);
            return offset.sqrMagnitude > 1e-8f;
        }

        private Vector3 GetSnowPhaseOffset(Func<Verse.Map, Vector3> provider, Verse.Map map)
        {
            if (!ReferenceEquals(provider, snowPhaseProvider))
            {
                snowPhaseProvider = provider;
                snowPhaseOffsets.Clear();
            }
            if (map == null) return Vector3.zero;
            if (snowPhaseOffsets.TryGetValue(map, out var offset)) return offset;
            try
            {
                offset = provider(map);
                if (float.IsNaN(offset.x) || float.IsNaN(offset.z)
                    || float.IsInfinity(offset.x) || float.IsInfinity(offset.z))
                    offset = Vector3.zero;
            }
            catch
            {
                offset = Vector3.zero;
            }
            snowPhaseOffsets[map] = offset;
            return offset;
        }

        private static string Fmt(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        private static void LogMatrixState(string kind, in MeshDrawCommand command, MapRenderPlan plan, bool afterFreeze)
        {
            RefreshDevGates();
            if (!snowPhaseDiag || !IsSnow(command)) return;
            try
            {
                var planM = plan.Transform.Matrix;
                var m = command.Matrix;
                var mesh = command.Mesh;
                var v = mesh != null ? mesh.VertexCount : -1;
                var meshId = mesh != null ? RuntimeHelpers.GetHashCode(mesh) : 0;
                var focus = UserFocus;
                var scope = Scope;
                var src = plan.Source.uniqueID;
                var planX = Fmt(planM.m03);
                var planZ = Fmt(planM.m23);
                var m14 = Fmt(m.M14);
                var m34 = Fmt(m.M34);
                var key = kind + "|" + focus + "|" + scope + "|" + src + "|" + meshId + "|" + v
                    + "|" + planX + "|" + planZ + "|" + m14 + "|" + m34;
                var text = kind + " frame=" + Time.frameCount + " tick=" + Tick + " focus=" + focus
                    + " scope=" + scope + " src=" + src + " mesh=" + meshId + " v=" + v
                    + " plan=(" + planX + "," + planZ + ")"
                    + (afterFreeze ? " final=(" : " cmd=(") + m14 + "," + m34 + ")";
                Diag(key, text);
            }
            catch
            {
                // dev diagnostic only
            }
        }

        /// <summary>Dev-only log before Freeze: the replacement command matrix as returned by Clip.</summary>
        internal static void LogBeforeFreezeIfSnow(in MeshDrawCommand command, MapRenderPlan plan)
        {
            LogMatrixState("[clip]", command, plan, false);
        }

        /// <summary>Dev-only log after Freeze: command.Matrix is already plan * clipMatrix.</summary>
        internal static void LogFreezeIfSnow(in MeshDrawCommand command, MapRenderPlan plan)
        {
            LogMatrixState("[freeze]", command, plan, true);
        }

        internal MeshDrawCommand Clip(in MeshDrawCommand command, MapRenderPlan plan)
        {
            RefreshDevGates();
            // Per-cell ownership mask for snow: the draw-order top map keeps its snow where it has
            // snow-holding real terrain; lower maps drop theirs there. This replaces the geometric
            // footprint clip for snow, which cannot follow the discrete seam band / void boundary.
            var cellFilter = plan.OverlayCellFilter;
            if (cellFilter != null && command.Mesh != null && command.Instancing == null && IsSnow(command))
            {
                if (snowPhaseDiag)
                {
                    var focus = UserFocus;
                    var scope = Scope;
                    var src = plan.Source.uniqueID;
                    Diag("cellmask|" + focus + "|" + scope + "|" + src,
                        "[cellmask] frame=" + Time.frameCount + " tick=" + Tick + " focus=" + focus
                        + " scope=" + scope + " src=" + src
                        + " (baseline cell-mask path bakes independently of rex-no-snow-phase-bake)");
                }
                if (plan.OverlayClipSelector?.Invoke(new MapDrawCommand(command)) == false) return command;
                var maskKey = (command.Mesh, command.SubmeshIndex, command.Matrix, plan.OverlayCellFilterVersion);
                if (!maskedEntries.TryGetValue(maskKey, out var masked) || masked.Version != command.Mesh.Version)
                {
                    masked?.Mesh?.Dispose();
                    masked = new Entry { Version = command.Mesh.Version };
                    masked.Mesh = BuildCellMasked(command, plan, cellFilter, out masked.Changed, out masked.RenderMatrix);
                    maskedEntries[maskKey] = masked;
                }
                masked.Used = Time.frameCount;
                if (!masked.Changed) return command;
                return new MeshDrawCommand(masked.Mesh, command.Material, command.PropertyRange,
                    masked.RenderMatrix, 0, command.PassId, command.Instancing, command.RenderQueueOverride, command.Layer, command.Storage);
            }
            if (plan.OverlayFootprint == null || plan.OverlayFootprint.Count < 3 || command.Mesh == null || command.Instancing != null)
                return command;
            var isSnow = IsSnow(command);
            var selection = plan.OverlayClipSelector?.Invoke(new MapDrawCommand(command));
            if (selection == false) return command;
            // Snow is a semi-transparent planar overlay. Its section mesh spans 21 cells (17 + 2 margin)
            // and used to be rejected by the automatic "small section" rule, so both maps painted the
            // seam band. Force the shared footprint clip; the clip cache keeps it cheap.
            bool explicitClip = selection == true || isSnow;
            var bake = ShouldBakeSnow(command, plan, isSnow, out var bakeOffset);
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
            if (!ReferenceEquals(footprint, plan.OverlayFootprint))
            {
                if (!SameFootprint(footprint, plan.OverlayFootprint))
                {
                    if (snowPhaseDiag)
                    {
                        var oldN = footprint != null ? footprint.Count : -1;
                        var newN = plan.OverlayFootprint != null ? plan.OverlayFootprint.Count : -1;
                        var maxDelta = -1f;
                        if (footprint != null && plan.OverlayFootprint != null && oldN == newN)
                        {
                            for (var d = 0; d < oldN; d++)
                            {
                                var delta = (footprint[d] - plan.OverlayFootprint[d]).magnitude;
                                if (delta > maxDelta) maxDelta = delta;
                            }
                        }
                        DiagEvent("[footchange] frame=" + Time.frameCount + " focus=" + UserFocus
                            + " src=" + plan.Source.uniqueID + " oldN=" + oldN + " newN=" + newN
                            + " maxDelta=" + maxDelta.ToString("0.######", CultureInfo.InvariantCulture));
                    }
                    Dispose();
                }
                // Update the reference even when the content matched so the next frame takes the
                // ReferenceEquals fast path; the identical polygon keeps all cached meshes valid.
                footprint = plan.OverlayFootprint;
            }
            var key = (command.Mesh, command.SubmeshIndex, command.Matrix, explicitClip, bake, bakeOffset);
            if (!entries.TryGetValue(key, out var entry) || entry.Version != command.Mesh.Version)
            {
                entry?.Mesh?.Dispose();
                entry = new Entry { Version = command.Mesh.Version, Baked = bake, BakeOffset = bakeOffset };
                entry.Mesh = Build(command, plan, explicitClip, bake, bakeOffset, out entry.Changed,
                    out entry.RenderMatrix, out var mode);
                entries[key] = entry;
                if (bake)
                {
                    // Every cache rebuild gets a complete record (no global cap).
                    var modeText = mode == 1 ? "inside" : mode == 2 ? "partial" : mode == 3 ? "outside" : "rejected";
                    DiagEvent("[bake] frame=" + Time.frameCount + " tick=" + Tick + " focus=" + UserFocus
                        + " scope=" + Scope + " src=" + plan.Source.uniqueID
                        + " off=(" + Fmt(bakeOffset.x) + "," + Fmt(bakeOffset.z) + ")"
                        + " renderMatrix=(" + Fmt(entry.RenderMatrix.M14) + "," + Fmt(entry.RenderMatrix.M34) + ")"
                        + " meshVerts=" + (entry.Mesh != null ? entry.Mesh.VertexCount : -1)
                        + " changed=" + (entry.Changed ? 1 : 0)
                        + " mode=" + modeText);
                }
            }
            entry.Used = Time.frameCount;
            if (!entry.Changed) return command;
            return new MeshDrawCommand(entry.Mesh, command.Material, command.PropertyRange,
                entry.Baked ? entry.RenderMatrix : command.Matrix, 0, command.PassId, command.Instancing,
                command.RenderQueueOverride, command.Layer, command.Storage);
        }
        /// <summary>
        /// Build a copy of the source mesh with triangles dropped by the per-cell keep test.
        /// The mask is evaluated in display space at each triangle centroid, so a quad whose cell is
        /// owned by a higher map is removed exactly along cell edges (the snow mesh is cell-aligned).
        /// The snow shader derives its texture UV from the object-space XZ, so for a neighbor the plan
        /// translation is baked into the vertex positions and cancelled by the returned matrix: the
        /// shader then samples the same display-space texture phase as the host (seamless snow pattern).
        /// </summary>
        private NativeMesh BuildCellMasked(in MeshDrawCommand command, MapRenderPlan plan,
            Func<Vector3, bool> filter, out bool changed, out System.Numerics.Matrix4x4 renderMatrix)
        {
            changed = false;
            renderMatrix = command.Matrix;
            var source = command.Mesh.CpuStorage;
            if (!command.Mesh.IsReadable || command.SubmeshIndex < 0 || command.SubmeshIndex >= source.SubMeshes.Length
                || !source.Layout.TryGetAttribute(VertexAttributeSemantic.Position, out var position)
                || position.Format != VertexAttributeFormat.Float32 || position.Dimension != 3) return null;
            var sub = source.SubMeshes[command.SubmeshIndex];
            if (sub.Topology != Waylith.Graphics.Meshes.MeshTopology.Triangles || sub.IndexCount == 0) return null;
            foreach (var attr in source.Layout.Attributes)
                if (attr.Format != VertexAttributeFormat.Float32 && attr.Format != VertexAttributeFormat.UNorm8) return null;
            var positions = MeshArrays.GetPositions(source);
            // Only bake the plan translation when the plan matrix is a pure translation and the
            // command matrix is identity (the section-mesh case). Otherwise keep the original matrix.
            var planMatrix = plan.Transform.Matrix;
            var commandMatrix = new MapDrawCommand(command).Matrix;
            var bake = Mathf.Abs(planMatrix.m00 - 1f) < 1e-4f && Mathf.Abs(planMatrix.m11 - 1f) < 1e-4f
                && Mathf.Abs(planMatrix.m22 - 1f) < 1e-4f && Mathf.Abs(planMatrix.m33 - 1f) < 1e-4f
                && Mathf.Abs(planMatrix.m01) < 1e-4f && Mathf.Abs(planMatrix.m02) < 1e-4f
                && Mathf.Abs(planMatrix.m10) < 1e-4f && Mathf.Abs(planMatrix.m12) < 1e-4f
                && Mathf.Abs(planMatrix.m20) < 1e-4f && Mathf.Abs(planMatrix.m21) < 1e-4f
                && Mathf.Abs(commandMatrix.m00 - 1f) < 1e-4f && Mathf.Abs(commandMatrix.m11 - 1f) < 1e-4f
                && Mathf.Abs(commandMatrix.m22 - 1f) < 1e-4f && Mathf.Abs(commandMatrix.m33 - 1f) < 1e-4f
                && Mathf.Abs(commandMatrix.m03) < 1e-4f && Mathf.Abs(commandMatrix.m13) < 1e-4f
                && Mathf.Abs(commandMatrix.m23) < 1e-4f;
            var offset = bake ? new Vector3(planMatrix.m03, 0f, planMatrix.m23) : Vector3.zero;
            int Index(int at) => source.IndexFormat == MeshIndexFormat.UInt16
                ? MemoryMarshal.Read<ushort>(source.GetIndexBuffer().AsSpan().Slice(at * 2)) + sub.BaseVertex
                : (int)MemoryMarshal.Read<uint>(source.GetIndexBuffer().AsSpan().Slice(at * 4)) + sub.BaseVertex;
            Vector3 Display(int at)
            {
                var p = positions[at];
                return new Vector3(p.X + offset.x, p.Y, p.Z + offset.z);
            }
            var kept = new List<int>(sub.IndexCount);
            for (int i = sub.IndexStart; i + 2 < sub.IndexStart + sub.IndexCount; i += 3)
            {
                int a = Index(i), b = Index(i + 1), c = Index(i + 2);
                var center = (Display(a) + Display(b) + Display(c)) / 3f;
                if (!filter(center)) continue;
                kept.Add(a); kept.Add(b); kept.Add(c);
            }
            // A neighbor with nothing dropped still needs the display-space bake so the snow
            // shader (object-space XZ UV) samples the same texture phase as the host.
            if (kept.Count == sub.IndexCount && !bake) return null;
            changed = true;
            if (kept.Count == 0) return null;
            if (bake) renderMatrix = Matrix4x4.ToNumerics(Matrix4x4.Translate(-offset));
            var output = new CpuMeshData();
            output.SetVertexLayout(source.Layout, source.VertexCount);
            foreach (var attr in source.Layout.Attributes)
            {
                var src = source.GetVertexStream(attr.Stream).AsSpan();
                var dst = output.GetVertexStream(attr.Stream).AsSpan();
                if (src.Length <= dst.Length) src.CopyTo(dst);
            }
            if (bake && offset != Vector3.zero)
            {
                var stride = source.Layout.GetStreamStride(position.Stream);
                var dst = output.GetVertexStream(position.Stream).AsSpan();
                for (int v = 0; v < source.VertexCount; v++)
                {
                    var p = positions[v];
                    int at = v * stride + position.OffsetBytes;
                    float x = p.X + offset.x, y = p.Y, z = p.Z + offset.z;
                    MemoryMarshal.Write(dst.Slice(at), in x);
                    MemoryMarshal.Write(dst.Slice(at + 4), in y);
                    MemoryMarshal.Write(dst.Slice(at + 8), in z);
                }
            }
            output.SetIndexBufferParams(kept.Count, MeshIndexFormat.UInt32);
            var outputIndices = MemoryMarshal.Cast<byte, uint>(output.GetIndexBuffer().AsSpan());
            for (int i = 0; i < kept.Count; i++) outputIndices[i] = (uint)kept[i];
            output.SetSubMeshCount(1);
            output.SetSubMesh(0, new SubMesh(0, kept.Count));
            MeshArrays.RecalculateBounds(output);
            return new NativeMesh(output) { DebugName = "REF cell-masked overlay" };
        }

        internal void Prune()
        {
            var frame = Time.frameCount;
            stale.Clear();
            foreach (var item in entries) if (frame - item.Value.Used > EntryRetentionFrames) stale.Add(item.Key);
            foreach (var key in stale) { entries[key].Mesh?.Dispose(); entries.Remove(key); }
            stale.Clear();
            if (entries.Count > MaxEntriesPerClipper)
            {
                eviction.Clear();
                foreach (var item in entries)
                    if (frame - item.Value.Used > IdleEvictFrames) eviction.Add((item.Value.Used, item.Key));
                if (eviction.Count > 0)
                {
                    eviction.Sort((x, y) => x.used.CompareTo(y.used));
                    var remove = Math.Min(entries.Count - MaxEntriesPerClipper, eviction.Count);
                    for (var i = 0; i < remove; i++)
                    {
                        var key = eviction[i].key;
                        entries[key].Mesh?.Dispose();
                        entries.Remove(key);
                    }
                }
                eviction.Clear();
            }
            maskedStale.Clear();
            foreach (var item in maskedEntries) if (frame - item.Value.Used > EntryRetentionFrames) maskedStale.Add(item.Key);
            foreach (var key in maskedStale) { maskedEntries[key].Mesh?.Dispose(); maskedEntries.Remove(key); }
            maskedStale.Clear();
            if (maskedEntries.Count > MaxEntriesPerClipper)
            {
                maskedEviction.Clear();
                foreach (var item in maskedEntries)
                    if (frame - item.Value.Used > IdleEvictFrames) maskedEviction.Add((item.Value.Used, item.Key));
                if (maskedEviction.Count > 0)
                {
                    maskedEviction.Sort((x, y) => x.used.CompareTo(y.used));
                    var remove = Math.Min(maskedEntries.Count - MaxEntriesPerClipper, maskedEviction.Count);
                    for (var i = 0; i < remove; i++)
                    {
                        var key = maskedEviction[i].key;
                        maskedEntries[key].Mesh?.Dispose();
                        maskedEntries.Remove(key);
                    }
                }
                maskedEviction.Clear();
            }
        }
        public void Dispose()
        {
            foreach (var entry in entries.Values) entry.Mesh?.Dispose();
            entries.Clear();
            foreach (var entry in maskedEntries.Values) entry.Mesh?.Dispose();
            maskedEntries.Clear();
            snowPhaseOffsets.Clear();
            snowPhaseProvider = null;
            footprint = null;
        }
        private NativeMesh Build(in MeshDrawCommand command, MapRenderPlan plan, bool explicitClip, bool bake,
            Vector3 bakeOffset, out bool changed, out System.Numerics.Matrix4x4 renderMatrix, out byte mode)
        {
            changed = false;
            renderMatrix = command.Matrix;
            mode = 0;
            var source = command.Mesh.CpuStorage;
            if (!command.Mesh.IsReadable || command.SubmeshIndex < 0 || command.SubmeshIndex >= source.SubMeshes.Length
                || !source.Layout.TryGetAttribute(VertexAttributeSemantic.Position, out var position)
                || position.Format != VertexAttributeFormat.Float32 || position.Dimension != 3) return null;
            var sub = source.SubMeshes[command.SubmeshIndex];
            if (sub.Topology != Waylith.Graphics.Meshes.MeshTopology.Triangles || sub.IndexCount == 0) return null;
            // Keep unknown packed/integer channels intact by declining to alter such meshes.
            foreach (var attr in source.Layout.Attributes)
                if (attr.Format != VertexAttributeFormat.Float32 && attr.Format != VertexAttributeFormat.UNorm8) return null;
            var matrix = new MapDrawCommand(command).Matrix;
            var pointIsIdentity = matrix.m00 == 1f && matrix.m11 == 1f && matrix.m22 == 1f && matrix.m33 == 1f
                && matrix.m01 == 0f && matrix.m02 == 0f && matrix.m03 == 0f
                && matrix.m10 == 0f && matrix.m12 == 0f && matrix.m13 == 0f
                && matrix.m20 == 0f && matrix.m21 == 0f && matrix.m23 == 0f
                && matrix.m30 == 0f && matrix.m31 == 0f && matrix.m32 == 0f;
            var footprint_ = footprint;
            var bounds = command.Mesh.Bounds;
            var decidedInsideBake = false;
            // Conservative bounds pre-pass (identical result, avoids scanning every vertex in the common
            // fully-inside/fully-outside case). A convex footprint containing the transformed mesh bounds
            // contains all submesh vertices; fully inside + !bake is the same "keep original" result as the
            // exact pass. Outside drop is only taken when the explicit candidate test is already guaranteed
            // (snow: explicitClip + planar bounds); all other cases still fall through to the exact scan.
            if (!bounds.IsEmpty && footprint_ != null && footprint_.Count >= 3)
            {
                Vector3 bmin, bmax;
                if (pointIsIdentity)
                {
                    bmin = new Vector3(bounds.MinX, bounds.MinY, bounds.MinZ);
                    bmax = new Vector3(bounds.MaxX, bounds.MaxY, bounds.MaxZ);
                }
                else
                {
                    var x0 = float.MaxValue; var y0 = float.MaxValue; var z0 = float.MaxValue;
                    var x1 = float.MinValue; var y1 = float.MinValue; var z1 = float.MinValue;
                    for (var cx = 0; cx < 2; cx++)
                        for (var cy = 0; cy < 2; cy++)
                            for (var cz = 0; cz < 2; cz++)
                            {
                                var corner = new Vector3(cx == 0 ? bounds.MinX : bounds.MaxX,
                                    cy == 0 ? bounds.MinY : bounds.MaxY, cz == 0 ? bounds.MinZ : bounds.MaxZ);
                                var q = matrix.MultiplyPoint3x4(corner);
                                x0 = Mathf.Min(x0, q.x); x1 = Mathf.Max(x1, q.x);
                                y0 = Mathf.Min(y0, q.y); y1 = Mathf.Max(y1, q.y);
                                z0 = Mathf.Min(z0, q.z); z1 = Mathf.Max(z1, q.z);
                            }
                    bmin = new Vector3(x0, y0, z0);
                    bmax = new Vector3(x1, y1, z1);
                }
                if (MapOverlayGeometry.TryClassifyBounds(bmin, bmax, footprint_, out var boundsInside))
                {
                    if (boundsInside)
                    {
                        if (!bake) return null;
                        if (explicitClip && bmax.y - bmin.y < 0.01f) decidedInsideBake = true;
                    }
                    else if (explicitClip && bmax.y - bmin.y < 0.01f)
                    {
                        mode = 3;
                        changed = true;
                        if (bake) renderMatrix = Matrix4x4.ToNumerics(Matrix4x4.Translate(-bakeOffset));
                        return null;
                    }
                }
            }
            var positionStride = source.Layout.GetStreamStride(position.Stream);
            var positionOffset = position.OffsetBytes;
            var positionData = source.GetVertexStream(position.Stream).AsSpan();
            var indexData = source.GetIndexBuffer().AsSpan();
            var index16 = source.IndexFormat == MeshIndexFormat.UInt16;
            var baseVertex = sub.BaseVertex;
            if (!decidedInsideBake)
            {
                Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue), max = -min;
                var indexEnd = sub.IndexStart + sub.IndexCount;
                for (int i = sub.IndexStart; i < indexEnd; i++)
                {
                    var point = ReadPoint(positionData, IndexAt(indexData, index16, i, baseVertex),
                        positionStride, positionOffset, pointIsIdentity, matrix);
                    min = Vector3.Min(min, point); max = Vector3.Max(max, point);
                }
                if (!MapOverlayGeometry.IsClipCandidate(min, max, plan.Source.Size.x, plan.Source.Size.z, explicitClip)) return null;
                if (MapOverlayGeometry.TryClassifyBounds(min, max, footprint_, out bool inside))
                {
                    if (!inside)
                    {
                        // Fully outside the footprint: drop the section (changed=true, null mesh).
                        mode = 3;
                        changed = true;
                        if (bake) renderMatrix = Matrix4x4.ToNumerics(Matrix4x4.Translate(-bakeOffset));
                        return null;
                    }
                    if (!bake)
                    {
                        // Fully inside: the baseline keeps the original command/mesh.
                        return null;
                    }
                    // Fully inside + phase bake: every vertex needs the display translation even though the
                    // polygon is not clipped, so copy the source mesh once and bake its positions.
                }
                else
                {
                    // Partial footprint overlap: clip triangles below.
                    return BuildPartial(command, source, sub, position, footprint_, bake, bakeOffset,
                        positionStride, positionOffset, positionData, indexData, index16, baseVertex,
                        matrix, pointIsIdentity, out changed, out renderMatrix, out mode);
                }
            }
            // Fully inside + phase bake: every vertex needs the display translation even though the
            // polygon is not clipped, so copy the source mesh once and bake its positions.
            mode = 1;
            changed = true;
            renderMatrix = Matrix4x4.ToNumerics(Matrix4x4.Translate(-bakeOffset));
            var full = new CpuMeshData();
            full.SetVertexLayout(source.Layout, source.VertexCount);
            foreach (var attr in source.Layout.Attributes)
            {
                var src = source.GetVertexStream(attr.Stream).AsSpan();
                var dst = full.GetVertexStream(attr.Stream).AsSpan();
                if (src.Length <= dst.Length) src.CopyTo(dst);
            }
            var fullPositions = full.GetVertexStream(position.Stream).AsSpan();
            for (int v = 0; v < source.VertexCount; v++)
            {
                var srcPos = positionData.Slice(v * positionStride + positionOffset);
                float x = MemoryMarshal.Read<float>(srcPos) + bakeOffset.x;
                float y = MemoryMarshal.Read<float>(srcPos.Slice(4));
                float z = MemoryMarshal.Read<float>(srcPos.Slice(8)) + bakeOffset.z;
                int at = v * positionStride + positionOffset;
                MemoryMarshal.Write(fullPositions.Slice(at), in x);
                MemoryMarshal.Write(fullPositions.Slice(at + 4), in y);
                MemoryMarshal.Write(fullPositions.Slice(at + 8), in z);
            }
            full.SetIndexBufferParams(sub.IndexCount, MeshIndexFormat.UInt32);
            var fullIndices = MemoryMarshal.Cast<byte, uint>(full.GetIndexBuffer().AsSpan());
            for (int i = 0; i < sub.IndexCount; i++) fullIndices[i] = (uint)IndexAt(indexData, index16, sub.IndexStart + i, baseVertex);
            full.SetSubMeshCount(1);
            full.SetSubMesh(0, new SubMesh(0, sub.IndexCount));
            // The constructor requests upload immediately; bounds must already be complete.
            MeshArrays.RecalculateBounds(full);
            return new NativeMesh(full) { DebugName = "REF snow-phase clipped overlay" };
        }

        private NativeMesh BuildPartial(in MeshDrawCommand command, CpuMeshData source, SubMesh sub,
            VertexAttribute position, IReadOnlyList<Vector2> footprint_, bool bake, Vector3 bakeOffset,
            int positionStride, int positionOffset, ReadOnlySpan<byte> positionData,
            ReadOnlySpan<byte> indexData, bool index16, int baseVertex,
            Matrix4x4 matrix, bool pointIsIdentity,
            out bool changed, out System.Numerics.Matrix4x4 renderMatrix, out byte mode)
        {
            renderMatrix = command.Matrix;
            mode = 0;
            var vertices = new List<(int a, int b, int c, Vector3 weights)>();
            var sign = FootprintWindingSign(footprint_);
            var footprintCount = footprint_.Count;
            for (int i = sub.IndexStart; i + 2 < sub.IndexStart + sub.IndexCount; i += 3)
            {
                int a = IndexAt(indexData, index16, i, baseVertex);
                int b = IndexAt(indexData, index16, i + 1, baseVertex);
                int c = IndexAt(indexData, index16, i + 2, baseVertex);
                var pa = ReadPoint(positionData, a, positionStride, positionOffset, pointIsIdentity, matrix);
                var pb = ReadPoint(positionData, b, positionStride, positionOffset, pointIsIdentity, matrix);
                var pc = ReadPoint(positionData, c, positionStride, positionOffset, pointIsIdentity, matrix);
                // Exact same half-plane test as MapOverlayGeometry.Clip. Triangles wholly inside/outside the
                // convex footprint (the common case for a boundary section) skip its per-triangle List
                // allocations; straddling triangles still go through the shared clipping routine.
                var allInside = true;
                var allOutside = false;
                for (int e = 0; e < footprintCount; e++)
                {
                    var p = footprint_[e];
                    var q = footprint_[(e + 1) % footprintCount];
                    float ex = q.x - p.x, ez = q.y - p.y;
                    float da = sign * (ex * (pa.z - p.y) - ez * (pa.x - p.x));
                    float db = sign * (ex * (pb.z - p.y) - ez * (pb.x - p.x));
                    float dc = sign * (ex * (pc.z - p.y) - ez * (pc.x - p.x));
                    if (da < 0f || db < 0f || dc < 0f) allInside = false;
                    if (da < 0f && db < 0f && dc < 0f) { allOutside = true; break; }
                }
                if (allOutside) continue;
                if (allInside)
                {
                    vertices.Add((a, b, c, Vector3.right));
                    vertices.Add((a, b, c, Vector3.up));
                    vertices.Add((a, b, c, Vector3.forward));
                    continue;
                }
                var polygon = MapOverlayGeometry.Clip(pa, pb, pc, footprint_);
                for (int k = 1; k + 1 < polygon.Count; k++)
                {
                    vertices.Add((a, b, c, polygon[0].Weights));
                    vertices.Add((a, b, c, polygon[k].Weights));
                    vertices.Add((a, b, c, polygon[k + 1].Weights));
                }
            }
            mode = 2;
            changed = true;
            if (bake) renderMatrix = Matrix4x4.ToNumerics(Matrix4x4.Translate(-bakeOffset));
            if (vertices.Count == 0) return null;
            var output = new CpuMeshData();
            output.SetVertexLayout(source.Layout, vertices.Count);
            foreach (var attr in source.Layout.Attributes)
            {
                int stride = source.Layout.GetStreamStride(attr.Stream);
                var src = source.GetVertexStream(attr.Stream).AsSpan();
                var destination = output.GetVertexStream(attr.Stream).AsSpan();
                bool isFloat = attr.Format == VertexAttributeFormat.Float32;
                int size = isFloat ? 4 : 1;
                for (int i = 0; i < vertices.Count; i++)
                {
                    var v = vertices[i];
                    int srcBaseA = v.a * stride + attr.OffsetBytes;
                    int srcBaseB = v.b * stride + attr.OffsetBytes;
                    int srcBaseC = v.c * stride + attr.OffsetBytes;
                    int dstBase = i * stride + attr.OffsetBytes;
                    for (int component = 0; component < attr.Dimension; component++)
                    {
                        int offset = component * size;
                        float value;
                        if (isFloat)
                        {
                            float va = MemoryMarshal.Read<float>(src.Slice(srcBaseA + offset));
                            float vb = MemoryMarshal.Read<float>(src.Slice(srcBaseB + offset));
                            float vc = MemoryMarshal.Read<float>(src.Slice(srcBaseC + offset));
                            value = va * v.weights.x + vb * v.weights.y + vc * v.weights.z;
                            MemoryMarshal.Write(destination.Slice(dstBase + offset), in value);
                        }
                        else
                        {
                            float va = src[srcBaseA + offset];
                            float vb = src[srcBaseB + offset];
                            float vc = src[srcBaseC + offset];
                            value = va * v.weights.x + vb * v.weights.y + vc * v.weights.z;
                            destination[dstBase + offset] = (byte)Mathf.Clamp(Mathf.RoundToInt(value), 0, 255);
                        }
                    }
                }
            }
            if (bake && bakeOffset != Vector3.zero)
            {
                // Bake the display translation into the clipped vertices so the snow shader's
                // object-space XZ UV matches the host, and cancel it with the returned render matrix.
                int stride = source.Layout.GetStreamStride(position.Stream);
                var dst = output.GetVertexStream(position.Stream).AsSpan();
                for (int i = 0; i < vertices.Count; i++)
                {
                    int at = i * stride + position.OffsetBytes;
                    float x = MemoryMarshal.Read<float>(dst.Slice(at)) + bakeOffset.x;
                    float y = MemoryMarshal.Read<float>(dst.Slice(at + 4));
                    float z = MemoryMarshal.Read<float>(dst.Slice(at + 8)) + bakeOffset.z;
                    MemoryMarshal.Write(dst.Slice(at), in x);
                    MemoryMarshal.Write(dst.Slice(at + 4), in y);
                    MemoryMarshal.Write(dst.Slice(at + 8), in z);
                }
            }
            output.SetIndexBufferParams(vertices.Count, MeshIndexFormat.UInt32);
            var outputIndices = MemoryMarshal.Cast<byte, uint>(output.GetIndexBuffer().AsSpan());
            for (int i = 0; i < vertices.Count; i++) outputIndices[i] = (uint)i;
            output.SetSubMeshCount(1);
            output.SetSubMesh(0, new SubMesh(0, vertices.Count));
            // The constructor requests upload immediately; bounds must already be complete (after bake).
            MeshArrays.RecalculateBounds(output);
            return new NativeMesh(output) { DebugName = bake ? "REF snow-phase clipped overlay" : "REF clipped planar overlay" };
        }
    }
}
#endif
