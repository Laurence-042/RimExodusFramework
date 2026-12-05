using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace RimExodus.Maps
{
    public readonly struct MapDrawCommand
    {
        public readonly Mesh Mesh;
        public readonly Matrix4x4 Matrix;
        public readonly Material Material;
        public readonly int Submesh;
        public readonly MaterialPropertyBlock Properties;
        public readonly int Layer;
#if RIMWORLD_1_7
        internal readonly Waylith.Rendering.MeshDrawCommand Native;
        internal readonly bool IsNative;
        internal MapDrawCommand(Waylith.Rendering.MeshDrawCommand command)
        {
            Native = command; IsNative = true;
            Mesh = null; Material = null; Submesh = command.SubmeshIndex; Properties = null; Layer = command.Layer;
            var m = command.Matrix;
            // UnityStubs.ToNumerics preserves the column-vector layout; it does not transpose.
            Matrix = new Matrix4x4 { m00 = m.M11, m01 = m.M12, m02 = m.M13, m03 = m.M14,
                m10 = m.M21, m11 = m.M22, m12 = m.M23, m13 = m.M24,
                m20 = m.M31, m21 = m.M32, m22 = m.M33, m23 = m.M34,
                m30 = m.M41, m31 = m.M42, m32 = m.M43, m33 = m.M44 };
        }
#endif
        public MapDrawCommand(Mesh mesh, Matrix4x4 matrix, Material material, int submesh = 0,
            MaterialPropertyBlock properties = null, int layer = 0)
        {
            Mesh = mesh; Matrix = matrix; Material = material; Submesh = submesh; Properties = properties; Layer = layer;
#if RIMWORLD_1_7
            Native = default; IsNative = false;
#endif
        }
        public int RenderQueue
        {
            get
            {
#if RIMWORLD_1_7
                if (IsNative) return Native.RenderQueueOverride > 0 ? Native.RenderQueueOverride : Native.Material.RenderQueue;
#endif
                return Material.renderQueue;
            }
        }
        public bool UsesMaterial(Material material)
        {
#if RIMWORLD_1_7
            if (IsNative) return material != null && ReferenceEquals(Native.Material, material.engineMaterial);
#endif
            return Material == material;
        }
        public MapDrawCommand Transformed(Matrix4x4 transform)
        {
#if RIMWORLD_1_7
            if (IsNative)
            {
                var c = Native;
                return new MapDrawCommand(new Waylith.Rendering.MeshDrawCommand(c.Mesh, c.Material, c.PropertyRange,
                    Matrix4x4.ToNumerics(transform) * c.Matrix, c.SubmeshIndex, c.PassId, c.Instancing,
                    c.RenderQueueOverride, c.Layer, c.Storage));
            }
#endif
            return new MapDrawCommand(Mesh, transform * Matrix, Material, Submesh, Properties, Layer);
        }
    }

    public static class MapDrawCapture
    {
        [ThreadStatic] private static Action<MapDrawCommand> collector;
        [ThreadStatic] private static Matrix4x4 transform;
        public static bool Active => collector != null;
        public static void Collect(Action draw, Matrix4x4 matrix, Action<MapDrawCommand> collect)
        {
            if (collector != null) throw new InvalidOperationException("Nested map draw capture.");
            collector = collect; transform = matrix;
            try
            {
#if RIMWORLD_1_7
                var commands = new List<Waylith.Rendering.MeshDrawCommand>();
                using (Waylith.Rendering.MeshDrawSubmission.BeginCapture(commands)) draw();
                foreach (var c in commands)
                {
                    var mapped = new Waylith.Rendering.MeshDrawCommand(c.Mesh, c.Material, c.PropertyRange,
                        Matrix4x4.ToNumerics(matrix) * c.Matrix, c.SubmeshIndex, c.PassId, c.Instancing,
                        c.RenderQueueOverride, c.Layer, c.Storage);
                    collect(new MapDrawCommand(mapped));
                }
#else
                draw();
#endif
            }
            finally { collector = null; transform = default; }
        }
#if !RIMWORLD_1_7
        [HarmonyPatch]
        private static class CapturePatch
        {
            private static MethodBase TargetMethod() => AccessTools.Method(typeof(Graphics), nameof(Graphics.DrawMesh),
                new[] { typeof(Mesh), typeof(Matrix4x4), typeof(Material), typeof(int), typeof(Camera), typeof(int),
                    typeof(MaterialPropertyBlock), typeof(ShadowCastingMode), typeof(bool), typeof(Transform),
                    typeof(LightProbeUsage), typeof(LightProbeProxyVolume) });
            private static bool Prefix(Mesh __0, Matrix4x4 __1, Material __2, int __3, int __5, MaterialPropertyBlock __6)
            {
                if (collector == null) return true;
                collector(new MapDrawCommand(__0, transform * __1, __2, __5, __6, __3));
                return false;
            }
        }
#endif
    }

#if !RIMWORLD_1_7
    // Record immediately: Unity copies the caller's property block into the command buffer.
    // Attach in depth-group/material order after all original MapUpdate callbacks have run.
    internal sealed class OrderedMapBuffers : IDisposable
    {
        private readonly SortedDictionary<(int group, int queue, float distance), CommandBuffer> commands = new();
        private readonly Stack<CommandBuffer> pool = new();
        private readonly List<CommandBuffer> attached = new();
        private Camera camera;
        private bool bound;

        internal void BeginFrame(Camera target)
        {
            DetachBuffers();
            foreach (var buffer in commands.Values) { buffer.Clear(); pool.Push(buffer); }
            commands.Clear();
            if (camera != target)
            {
                Camera.onPreCull -= AttachBuffers;
                camera = target;
                if (camera != null) Camera.onPreCull += AttachBuffers;
            }
        }

        internal bool DrawsOnMapCamera(Camera destination, int layer, ShadowCastingMode shadows) =>
            camera != null && (destination == null || destination == camera)
            && (camera.cullingMask & (1 << layer)) != 0 && shadows != ShadowCastingMode.ShadowsOnly;

        internal CommandBuffer Get(int group, int queue, Vector3 centre = default)
        {
            float distance = 0f;
            if (queue > 2500 && camera != null)
            {
                Vector3 offset = centre - camera.transform.position;
                var mode = camera.transparencySortMode;
                if (mode == TransparencySortMode.CustomAxis) distance = -Vector3.Dot(offset, camera.transparencySortAxis);
                else if (mode == TransparencySortMode.Orthographic || (mode == TransparencySortMode.Default && camera.orthographic))
                    distance = -Vector3.Dot(offset, camera.transform.forward);
                else distance = -offset.sqrMagnitude;
            }
            var key = (group, queue, distance);
            if (!commands.TryGetValue(key, out var buffer))
            {
                buffer = pool.Count == 0 ? new CommandBuffer { name = "REF ordered map" } : pool.Pop();
                commands.Add(key, buffer);
            }
            return buffer;
        }

        private CommandBuffer boundary;
        private void AttachBuffers(Camera target)
        {
            if (bound || target != camera || commands.Count == 0) return;
            if (boundary == null)
            {
                boundary = new CommandBuffer { name = "REF map depth boundary" };
                boundary.ClearRenderTarget(true, false, Color.clear, 1f);
            }
            Attach(boundary);
            CommandBuffer last = null;
            int previous = -1;
            foreach (var pair in commands)
            {
                if (previous != pair.Key.group)
                    last?.ClearRenderTarget(true, false, Color.clear, 1f);
                Attach(pair.Value);
                previous = pair.Key.group;
                last = pair.Value;
            }
            last.ClearRenderTarget(true, false, Color.clear, 1f);
            bound = true;
        }

        private void Attach(CommandBuffer buffer)
        {
            camera.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, buffer);
            attached.Add(buffer);
        }

        private void DetachBuffers()
        {
            if (camera != null)
                foreach (var buffer in attached)
                    camera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, buffer);
            attached.Clear();
            bound = false;
        }

        public void Dispose()
        {
            BeginFrame(null);
            Camera.onPreCull -= AttachBuffers;
            while (pool.Count > 0) pool.Pop().Release();
            boundary?.Release();
            boundary = null;
        }
    }
#endif

    /// <summary>One ordered depth group per map/surface, retaining native blending inside that group.</summary>
    public sealed class MapDrawBackend : IDisposable
    {
        private readonly bool foreground;
        private readonly string name;
        private readonly bool preserveRenderLayer;
        private int group;
        private int objectOrder = -1;
        private int surface;
        // Reserve the lower half for grid and movement effects; 16 surface groups per map.
        internal static int ObjectGroup(int order, int surface)
        {
            if (order < 1 || order >= 32768 || surface < 0 || surface >= 16)
                throw new ArgumentOutOfRangeException(nameof(order));
            return 0x80000 + ((order - 1) << 4) + surface;
        }

        public void BeginObject(int order)
        {
            objectOrder = order;
            surface = 0;
        }
#if !RIMWORLD_1_7
        private CommandBuffer buffer;
        private Camera camera;
#endif
        public MapDrawBackend(bool foreground, string name) : this(foreground, name, false) { }
        public MapDrawBackend(bool foreground, string name, bool preserveRenderLayer)
        { this.foreground = foreground; this.name = name; this.preserveRenderLayer = preserveRenderLayer; }
        public void Attach(Camera target)
        {
#if !RIMWORLD_1_7
            if (camera == target && buffer != null) return;
            Dispose(); camera = target; buffer = new CommandBuffer { name = name };
            camera.AddCommandBuffer(foreground ? CameraEvent.AfterForwardAlpha : CameraEvent.BeforeForwardOpaque, buffer);
#endif
        }
        public void BeginFrame()
            => BeginFrame(false, Color.clear);

        /// <summary>Optional 1.6 color reset; Waylith owns its frame targets and clears.</summary>
        public void BeginFrame(bool clearColor, Color color)
        {
            group = 0;
            objectOrder = -1;
#if !RIMWORLD_1_7
            buffer?.Clear();
            if (clearColor) buffer?.ClearRenderTarget(true, true, color, 1f);
#endif
        }
        public void BeginGroup()
        {
            group = objectOrder > 0 ? ObjectGroup(objectOrder, ++surface) : group + 1;
#if !RIMWORLD_1_7
            if (objectOrder >= 0) return;
            buffer?.ClearRenderTarget(true, false, Color.clear, 1f);
#endif
        }
        public void Draw(MapDrawCommand command)
        {
#if RIMWORLD_1_7
            // WaterDepth and other auxiliary passes must retain the engine's layer routing.
            if (preserveRenderLayer)
            {
                if (command.IsNative) { var native = command.Native; Waylith.Rendering.MeshDrawSubmission.Enqueue(in native); }
                else Graphics.DrawMesh(command.Mesh, command.Matrix, command.Material, command.Layer, null, command.Submesh, command.Properties);
                return;
            }
            if (!command.IsNative)
            {
                MapDrawCapture.Collect(() => Graphics.DrawMesh(command.Mesh, command.Matrix, command.Material,
                    command.Layer, null, command.Submesh, command.Properties), Matrix4x4.identity, SubmitNative);
            }
            else SubmitNative(command);
#else
            var destination = objectOrder < 0 ? buffer : MapRuntime.Current.Rendering.OrderedBuffers.Get(group, 0);
            destination.DrawMesh(command.Mesh, command.Matrix, command.Material, command.Submesh, -1, command.Properties);
#endif
        }
#if RIMWORLD_1_7
        private void SubmitNative(MapDrawCommand command)
        {
            var c = command.Native;
            if (objectOrder >= 0 && !WaylithMapLayers.IsMapColorPass(c.PassId))
            {
                Waylith.Rendering.MeshDrawSubmission.Enqueue(in c);
                return;
            }
            int layer = WaylithMapLayers.Encode(group, foreground);
            if (objectOrder >= 0 && !foreground) layer |= WaylithMapLayers.OrderedSurface;
            var tagged = new Waylith.Rendering.MeshDrawCommand(c.Mesh, c.Material, c.PropertyRange, c.Matrix,
                c.SubmeshIndex, c.PassId, c.Instancing, foreground ? 8190 : 1, layer, c.Storage);
            Waylith.Rendering.MeshDrawSubmission.Enqueue(in tagged);
        }
#endif
        public void Finish()
        {
#if !RIMWORLD_1_7
            buffer?.ClearRenderTarget(true, false, Color.clear, 1f);
#endif
        }
        public void Dispose()
        {
#if !RIMWORLD_1_7
            if (camera != null && buffer != null)
                camera.RemoveCommandBuffer(foreground ? CameraEvent.AfterForwardAlpha : CameraEvent.BeforeForwardOpaque, buffer);
            buffer?.Release(); buffer = null; camera = null;
#endif
            group = 0;
        }
    }
}
