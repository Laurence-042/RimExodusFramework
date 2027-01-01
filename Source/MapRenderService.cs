using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld.Planet;
using UnityEngine;
using UnityEngine.Rendering;
using Verse;

namespace RimExodus.Maps
{
    /// <summary>A consumer supplies visible source maps, never simulation or camera-update callbacks.</summary>
    public sealed class MapRenderService
    {
        private readonly Dictionary<string, Action<Map, List<MapRenderPlan>>> providers =
            new Dictionary<string, Action<Map, List<MapRenderPlan>>>();
        private readonly Dictionary<Map, MapRenderPlan> views = new Dictionary<Map, MapRenderPlan>();
        private readonly List<MapRenderPlan> scratch = new List<MapRenderPlan>();
        private readonly MapRenderFrameCoordinator frameCoordinator = new MapRenderFrameCoordinator();
        internal readonly MapGroundClipper Ground = new MapGroundClipper();
        private Map host;
        private int frame = -1;
        private Color hostSky;
        private int skyFrame = -1;
        internal Color HostSky
        {
            get => skyFrame >= 0 && skyFrame >= frame - 1 ? hostSky : MapLighting.Neutral;
            set { hostSky = value; skyFrame = frame; }
        }
        internal bool MultipleViews => views.Count > 1;
        /// <summary>The focus map captured when this frame's plans were collected. It remains stable
        /// even when simulation changes the live CurrentMap before the map update loop finishes.</summary>
        public Map FrameHost => frame == Time.frameCount ? host : null;
        /// <summary>The physical camera root with sub-cell precision.</summary>
        public Vector3 CameraPosition => frameCoordinator.CurrentCameraPosition;
#if RIMWORLD_1_7
        private readonly Dictionary<Map, MapOverlayClipper> clippers = new Dictionary<Map, MapOverlayClipper>();
        internal readonly MapShadowPass Shadows = new();
        internal Waylith.Rendering.MeshDrawCommand Clip(in Waylith.Rendering.MeshDrawCommand command, MapRenderPlan plan)
        {
            var layer = plan.CurrentLayer;
            if (layer?.ClipToTerrain == true && plan.HasTerrain != null && command.Instancing == null
                && command.SubmeshIndex == 0 && MapLighting.Solid is SectionLayer solid)
            {
                var matrix = command.Matrix;
                var mesh = Ground.Clip(plan, solid, command.Mesh, ref matrix, layer);
                if (mesh == command.Mesh) return command;
                if (mesh == null) return default;
                return new Waylith.Rendering.MeshDrawCommand(mesh, command.Material, command.PropertyRange,
                    matrix, command.SubmeshIndex, command.PassId, command.Instancing,
                    command.RenderQueueOverride, command.Layer, command.Storage);
            }
            if (layer == null && plan.FootprintFor(null) == null) return command;
            if (!clippers.TryGetValue(plan.Source, out var clipper))
                clippers.Add(plan.Source, clipper = new MapOverlayClipper());
            return clipper.Clip(command, plan, layer);
        }
#endif
#if !RIMWORLD_1_7
        internal readonly OrderedMapBuffers OrderedBuffers = new OrderedMapBuffers();
        private Camera clearCamera;
        internal readonly MapOverlayClipper UnityClipper = new MapOverlayClipper();
        private CommandBuffer clearBuffer;
        private readonly List<Material> materials = new List<Material>();
        private int materialCursor;
        internal Material MaterialCopy(Material source)
        {
            if (materialCursor == materials.Count) materials.Add(new Material(source));
            var copy = materials[materialCursor++];
            copy.shader = source.shader;
            copy.CopyPropertiesFromMaterial(source);
            copy.enableInstancing = source.enableInstancing;
            return copy;
        }
#endif
        /// <summary>Called before map updates each frame. Supply source-local to display plans;
        /// include the focused map with identity to clip its overlays too. Null unregisters the provider.
        /// Set overlay clipping with OverlayFootprint and OverlayClipSelector.</summary>
        public void SetProvider(string owner, Action<Map, List<MapRenderPlan>> provider)
        {
            if (provider == null) providers.Remove(owner);
            else providers[owner] = provider;
        }
        internal void BeginFrame()
        {
            views.Clear();
#if !RIMWORLD_1_7
            materialCursor = 0;
            UnityClipper.BeginFrame();
#endif
            // MapUpdate follows map-list order. Neighbors before the new host still need
            // the previous frame's sky until that host publishes its own.
            host = Find.CurrentMap;
            frame = Time.frameCount;
            frameCoordinator.BeginFrame(host);
            if (frame % 60 == 0) Ground.Trim();
            if (host == null || !WorldRendererUtility.DrawingMap || LongEventHandler.ShouldWaitForEvent)
            { Clear(); return; }
#if RIMWORLD_1_7
            foreach (var clipper in clippers.Values) clipper.Prune();
#endif
            foreach (var provider in providers)
            {
                scratch.Clear();
                try
                {
                    provider.Value(host, scratch);
                    foreach (var plan in scratch)
                        // Admission samples stop policy with the plan set. GetView deliberately
                        // does not re-read that mutable policy; normal MapUpdate gates remain
                        // authoritative if a map is actually stopped later in this frame.
                        if (plan != null && !plan.Source.Disposed
                            && MapRuntime.Current?.StoppedByPolicy(plan.Source) != true)
                            views[plan.Source] = plan;
                }
                catch (Exception error)
                {
                    Log.ErrorOnce("[RimExodus.Maps] Render provider " + provider.Key + " failed: " + error,
                        provider.Key.GetHashCode() ^ 0x524546);
                }
            }
            scratch.Clear();
            frameCoordinator.SetPlanAvailability(views.Count != 0);
#if RIMWORLD_1_7
            foreach (var plan in views.Values)
                plan.Shadows = MultipleViews && plan.IsolateShadows && Shadows.Ready() ? Shadows : null;
#endif
#if !RIMWORLD_1_7
            OrderedBuffers.BeginFrame(views.Count == 0 ? null : Find.Camera);
            if (views.Count == 0) { ReleaseClear(); return; }
            if (clearCamera != Find.Camera)
            {
                ReleaseClear();
                clearCamera = Find.Camera;
                if (clearCamera != null)
                {
                    clearBuffer = new CommandBuffer { name = "REF native neighbor frame clear" };
                    clearBuffer.ClearRenderTarget(true, true, Color.clear);
                    clearCamera.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, clearBuffer);
                }
            }
#endif
        }
        internal MapRenderPlan GetView(Map map)
        {
            // A render plan is a frame contract. CurrentMap may change in the tick between
            // BeginFrame and MapUpdate; invalidating the already collected set there leaves
            // an otherwise loaded map with no draw submission for this frame. Disposal is different:
            // its drawing resources may already be gone, so it must still invalidate immediately.
            if (frame != Time.frameCount || host == null || host.Disposed || map == null || map.Disposed)
                return null;
            return views.TryGetValue(map, out var view) ? view : null;
        }
        internal void Forget(Map map)
        {
            views.Remove(map);
            Ground.Trim(map);
#if RIMWORLD_1_7
            Shadows.Forget(map);
            if (clippers.TryGetValue(map, out var clipper)) { clipper.Dispose(); clippers.Remove(map); }
#endif
        }
        public void Clear()
        {
            views.Clear(); scratch.Clear(); host = null; frame = skyFrame = -1;
            frameCoordinator.Clear();
            Ground.Trim(clear: true);
#if RIMWORLD_1_7
            Shadows.Clear();
            foreach (var clipper in clippers.Values) clipper.Dispose();
            clippers.Clear();
#endif
#if !RIMWORLD_1_7
            ReleaseClear();
            OrderedBuffers.Dispose();
            UnityClipper.Dispose();
            foreach (var material in materials) UnityEngine.Object.Destroy(material);
            materials.Clear(); materialCursor = 0;
#endif
        }
#if !RIMWORLD_1_7
        private void ReleaseClear()
        {
            if (clearCamera != null && clearBuffer != null)
                clearCamera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, clearBuffer);
            clearBuffer?.Release(); clearBuffer = null; clearCamera = null;
        }
#endif
        [HarmonyPatch(typeof(Game), nameof(Game.UpdatePlay))]
        private static class FramePatch
        {
            [HarmonyPriority(Priority.Last)]
            private static void Prefix()
            {
                MapRuntime.Current?.FrameTransitions.Run();
                MapRuntime.Current?.Rendering.BeginFrame();
            }
        }

        [HarmonyPatch(typeof(Verse.Current), nameof(Verse.Current.Game), MethodType.Setter)]
        private static class GameChangePatch
        {
            private static void Prefix()
            {
                MapRuntime.Current?.FrameTransitions.Clear();
                MapRuntime.Current?.Rendering.Clear();
            }
        }

        [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
        private static class CameraUpdatePatch
        {
            [HarmonyPriority(Priority.First)]
            private static void Prefix(CameraDriver __instance)
                => MapRuntime.Current?.Rendering.frameCoordinator.RestoreBeforeCameraUpdate(__instance);
        }

        [HarmonyPatch(typeof(GenView), nameof(GenView.ShouldSpawnMotesAt),
            new[] { typeof(IntVec3), typeof(Map), typeof(bool) })]
        private static class NeighborEffectVisibilityPatch
        {
            private const int ViewMargin = 5;

            private static void Postfix(IntVec3 loc, Map map, ref bool __result)
            {
                if (__result || map == null || !loc.InBounds(map)) return;
                MapRenderPlan view = MapRuntime.Current?.Rendering.GetView(map);
                if (view == null) return;
                __result = view.LocalView.ExpandedBy(ViewMargin).Contains(loc);
            }
        }

        // The original MapUpdate runs ONCE, including third-party prefixes/postfixes and component updates.
        // No CameraDriver.Update replay, CurrentMap setter, extra tick, or separate component-update loop.
        [HarmonyPatch(typeof(Map), nameof(Map.MapUpdate))]
        private static class UpdatePatch
        {
            [HarmonyPriority(Priority.Last)]
            private static void Prefix(Map __instance, bool __runOriginal, out MapRenderScope __state)
            {
                __state = null;
                if (!__runOriginal || MapRenderScope.Active) return;
                MapRenderService rendering = MapRuntime.Current?.Rendering;
                rendering?.frameCoordinator.AlignForMapUpdate();
                var view = rendering?.GetView(__instance);
                if (view != null) __state = new MapRenderScope(view);
            }
            private static void Postfix(bool __runOriginal, MapRenderScope __state)
            {
                // MapInterface only calls these draw callbacks on the real focus map. Neighbors need one call.
                if (__runOriginal && __state != null && __state.IsNeighbor)
                    MapComponentUtility.MapComponentOnDraw(__state.Plan.Source);
#if RIMWORLD_1_7
                // Terrain regeneration has finished. The queue sorts the reset before all map content.
                if (__runOriginal && __state != null && !__state.Plan.Source.Disposed)
                    __state.Plan.Shadows?.SubmitMasks(__state.Plan);
#endif
            }
            private static Exception Finalizer(Exception __exception, MapRenderScope __state)
            {
                __state?.Dispose();
                return __exception;
            }
        }

        // Focused-map draw callbacks run later in MapInterface, outside MapUpdate. Apply the same footprint there.
        [HarmonyPatch(typeof(MapComponentUtility), nameof(MapComponentUtility.MapComponentOnDraw))]
        private static class ComponentDrawPatch
        {
            private static void Prefix(Map map, out MapRenderScope __state)
            {
                __state = null;
                if (MapRenderScope.Active) return;
                var view = MapRuntime.Current?.Rendering.GetView(map);
                if (view != null) __state = new MapRenderScope(view);
            }
            private static Exception Finalizer(Exception __exception, MapRenderScope __state)
            { __state?.Dispose(); return __exception; }
        }
    }

    /// <summary>Scoped query overrides. Never changes the actual game focus, Thing positions or simulation ownership.</summary>
    internal sealed class MapRenderScope : IDisposable
    {
        [ThreadStatic] private static MapRenderScope current;
        internal static bool Active => current != null;
        internal static MapRenderPlan Current => current?.Plan;
        internal static bool NeighborActive => current?.IsNeighbor == true;
#if RIMWORLD_1_7
        internal static MapShaderState.FreezeCache CurrentFreezeCache =>
            current == null ? null : current.freezeCache ?? (current.freezeCache = new MapShaderState.FreezeCache());
#endif
        internal readonly MapRenderPlan Plan;
        internal readonly bool IsNeighbor;
        private readonly Color lightColor;
        private readonly MapShaderState shaders;
#if RIMWORLD_1_7
        private MapShaderState.FreezeCache freezeCache;
#endif
        private bool disposed;
        internal MapRenderScope(MapRenderPlan plan)
        {
            if (current != null) throw new InvalidOperationException("Nested native map rendering.");
            Plan = plan;
            // The live focus may switch during TickManagerUpdate after BeginFrame. Component draw
            // ownership must stay relative to the host that produced this plan set, not that later
            // simulation state.
            Map frameHost = MapRuntime.Current?.Rendering.FrameHost;
            IsNeighbor = plan.Source != (frameHost ?? Verse.Current.Game.CurrentMap);
            if (IsNeighbor)
            {
                lightColor = MatBases.LightOverlay.color;
                shaders = new MapShaderState();
            }
            current = this;
        }
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { shaders?.Dispose(); }
            finally
            {
                try { if (IsNeighbor) MatBases.LightOverlay.color = lightColor; }
                finally
                {
                    current = null;
#if RIMWORLD_1_7
                    freezeCache?.Reset();
                    freezeCache = null;
#endif
                }
            }
        }
        [HarmonyPatch(typeof(Find), nameof(Find.CurrentMap), MethodType.Getter)]
        private static class CurrentMapPatch
        {
            private static void Postfix(ref Map __result)
            { if (current != null) __result = current.Plan.Source; }
        }
        [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.CurrentViewRect), MethodType.Getter)]
        private static class ViewPatch
        {
            // Camera mods first compute the display-space view. Inside this scope the consumer
            // has already projected that view into Source; a later normal postfix must not undo it.
            [HarmonyPriority(Priority.Last)]
            private static void Postfix(ref CellRect __result)
            { if (current != null) __result = current.Plan.LocalView; }
        }
    }
}
