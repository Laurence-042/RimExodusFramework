#if RIMWORLD_1_7
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Brutal.VulkanApi;
using HarmonyLib;
using Waylith.Rendering;
using UnityStubs.Rendering;

namespace RimExodus.Maps
{
    internal static class WaylithMapLayers
    {
        private const int Marker = unchecked((int)0xD7000000);
        internal static int Encode(int group, bool foreground)
        {
            if (group < 1 || group >= 0x100000) throw new InvalidOperationException("Too many map draw groups.");
            return Marker | (foreground ? 0x100000 : 0) | group;
        }
        private const int NativeOrder = 0x200000;
        // One contiguous range after independent objects, before unscoped engine draws.
        // Each stage has 32767 back-to-front ranks and the identity host at the end.
        private const int Phased = 0x800000;
        private const int HostRank = 0x7FFF;
        private const int PhaseBase = 0x20000000;
        internal static int PhaseLayer(int order, int phase)
        {
            if ((uint)order > HostRank) throw new ArgumentOutOfRangeException(nameof(order));
            return Marker | Phased | NativeOrder | (phase << 15) | (order == 0 ? HostRank : order - 1);
        }

        internal static int DepthGroup(int layer)
        {
            if (!Tagged(layer)) return 0;
            // Stage one isolates whole maps. Lighting and post-light draws share the
            // last (focused) depth buffer, including across scene-grab slices.
            if ((layer & Phased) != 0 && (layer & 0xFFFFF) >= HostRank) return 0;
            return layer;
        }
        internal const int OrderedSurface = 0x400000;
        // Reserve the native queue range and a trailing surface range for each background object.
        internal static int BackgroundQueue(int layer, int nativeQueue)
        {
            int group = layer & 0xFFFFF;
            if ((layer & Phased) != 0)
                return int.MinValue + PhaseBase + group * 8192 + Math.Max(0, Math.Min(8191, nativeQueue));
            if (group < 0x80000) return int.MinValue + 1;
            int order = (group - 0x80000) >> 4;
            int local = (layer & NativeOrder) != 0 ? Math.Max(0, Math.Min(8191, nativeQueue)) : 8192 + (group & 15);
            return int.MinValue + 16384 + order * 16384 + local;
        }
        internal static bool IsMapColorPass(byte pass) => pass == 0 || pass == LayerPassRouter.Resolve(0);

        internal static MeshDrawCommand OrderNative(in MeshDrawCommand command, int order)
        {
            if (order <= 0 || !IsMapColorPass(command.PassId)) return command;
            return WithLayer(command, Encode(MapDrawBackend.ObjectGroup(order, 0), false) | NativeOrder);
        }

        internal static MeshDrawCommand OrderPhased(in MeshDrawCommand command, MapRenderPlan plan, int lightQueue, SceneGrabPoint grab)
        {
            if (command.Material == null || !IsMapColorPass(command.PassId)) return command;
            var draw = command;
            // Match FinalDrawItem.Reset, which promotes a draw to its shader's grab queue.
            if (plan.Shadows != null && grab == null)
            {
                ShadowRoute route = plan.Shadows.Route(ref draw, plan);
                if (route == ShadowRoute.Drop) return default;
                if (route == ShadowRoute.Early)
                    return WithLayer(draw, PhaseLayer(plan.BackgroundOrder, 0));
            }
            int queue = draw.RenderQueueOverride > 0 ? draw.RenderQueueOverride : draw.Material.RenderQueue;
            bool light = MapLighting.DrawingSection || (plan.SkyTint != null
                && ReferenceEquals(draw.Material, plan.SkyTint.engineMaterial));
            int phase = MapLighting.Phase(Math.Max(queue, grab?.Queue ?? 0), lightQueue, light);
            return WithLayer(draw, PhaseLayer(plan.BackgroundOrder, phase));
        }

        private static MeshDrawCommand WithLayer(in MeshDrawCommand command, int layer)
        {
            return new MeshDrawCommand(command.Mesh, command.Material, command.PropertyRange, command.Matrix,
                command.SubmeshIndex, command.PassId, command.Instancing, command.RenderQueueOverride,
                layer, command.Storage);
        }

        internal static bool Tagged(int layer) => (layer & unchecked((int)0xFF000000)) == Marker;
        [ThreadStatic] private static bool recording;
        [ThreadStatic] private static int previous;

        // Store ordering on the immutable render-frame items, so main/render threads never share a mutable group table.
        [HarmonyPatch(typeof(DrawItemFactory), "TryMake")]
        private static class OrderingPatch
        {
            private static readonly FieldInfo SortKey = AccessTools.Field(typeof(FinalDrawItem), "<SortKey>k__BackingField");
            private static readonly FieldInfo RenderQueue = AccessTools.Field(typeof(FinalDrawItem), "<RenderQueue>k__BackingField");
            private static void Postfix(FinalDrawItem __result, int queueOrder)
            {
                if (__result == null || !Tagged(__result.Layer)) return;
                ulong group = (uint)(__result.Layer & 0xFFFFF);
                bool foreground = (__result.Layer & 0x100000) != 0;
                ulong within = (uint)queueOrder;
                if ((__result.Layer & (NativeOrder | OrderedSurface)) != 0)
                {
                    RenderQueue.SetValue(__result, BackgroundQueue(__result.Layer, __result.RenderQueue));
                    bool native = (__result.Layer & NativeOrder) != 0;
                    if ((__result.Layer & Phased) != 0) group += 0x100000;
                    group = (group << 30) | (native ? __result.SortKey.High >> 34 : 0UL);
                    if (native) within = __result.SortKey.Low;
                }
                SortKey.SetValue(__result, new DrawSortKey(foreground ? ulong.MaxValue - 0x100000 + group : group, within));
            }
        }
        // A grab needs a queue in this object's interval, but the shader still samples the engine's
        // original target. The scheduling marker shares the original texture and lives with the frame.
        private static readonly ConditionalWeakTable<SceneGrabPoint, SceneGrabPoint> grabSources = new();
        private static readonly MethodInfo clone = AccessTools.Method(typeof(object), "MemberwiseClone");
        private static readonly PropertyInfo grabQueue = AccessTools.Property(typeof(SceneGrabPoint), "Queue");

        internal static void CollectOrderedGrab(int layer, SceneGrabPoint source, ref List<SceneGrabPoint> grabs)
        {
            if (source == null) return;
            int queue = BackgroundQueue(layer, source.Queue);
            grabs ??= new List<SceneGrabPoint>();
            foreach (var existing in grabs)
                if (existing.Queue == queue && GrabSource(existing) == source) return;
            var marker = (SceneGrabPoint)clone.Invoke(source, null);
            grabQueue.SetValue(marker, queue);
            grabSources.Add(marker, source);
            grabs.Add(marker);
        }

        internal static SceneGrabPoint GrabSource(SceneGrabPoint point) =>
            grabSources.TryGetValue(point, out var source) ? source : point;

        [HarmonyPatch("RimWorldWaylith.Rendering.MapRenderFeature", "CollectSceneGrab")]
        private static class CollectGrabPatch
        {
            private static bool Prefix(FinalDrawItem draw, ref List<SceneGrabPoint> sceneGrabs)
            {
                if (!Tagged(draw.Layer) || (draw.Layer & (NativeOrder | OrderedSurface)) == 0) return true;
                CollectOrderedGrab(draw.Layer, draw.Binding.Shader.SceneGrab, ref sceneGrabs);
                return false;
            }
        }

        [HarmonyPatch(typeof(SceneGrabTargets), nameof(SceneGrabTargets.RecordGrab))]
        private static class RecordGrabPatch
        {
            private static void Prefix(ref SceneGrabPoint point) => point = GrabSource(point);
        }

        [HarmonyPatch(typeof(MeshBatchRenderer), nameof(MeshBatchRenderer.RecordPass))]
        private static class PassPatch
        {
            private static void Prefix(byte passId, int queueMin, out bool __state)
            {
                __state = recording;
                recording = passId == LayerPassRouter.Resolve(0);
                if (recording && queueMin == int.MinValue) previous = 0;
            }
            private static void Finalizer(bool __state) { recording = __state; }
        }
        [HarmonyPatch]
        private static class DrawPatch
        {
            private static IEnumerable<MethodBase> TargetMethods() => typeof(MeshBatchRenderer)
                .GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
                .Where(m => (m.Name == "DrawBatch" || m.Name == "DrawBatchInstanced")
                    && m.GetParameters().Any(p => p.ParameterType == typeof(FinalDrawItem)));
            private static unsafe void Prefix(in FrameContext frameContext, FinalDrawItem draw)
            {
                if (!recording) return;
                int group = DepthGroup(draw.Layer);
                if (previous == group) return;
                previous = group;
                ClearDepth(in frameContext);
            }
        }

        private static unsafe void ClearDepth(in FrameContext frameContext)
        {
            var attachment = new VkClearAttachment { AspectMask = VkImageAspectFlags.DepthBit,
                ClearValue = new VkClearDepthStencilValue { Depth = 0f, Stencil = 0 } };
            var rect = new VkClearRect { Rect = new VkRect2D(frameContext.Extent), BaseArrayLayer = 0, LayerCount = 1 };
            var command = frameContext.CommandBuffer;
            command.PInvoke.vkCmdClearAttachments.Invoke(command.Handle, 1, &attachment, 1, &rect);
        }
    }
}
#endif
