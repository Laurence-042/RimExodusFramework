using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodus.Maps
{
    public sealed class MapRenderOptions
    {
        /// <summary>Positive back-to-front object rank for a native background view. Zero uses engine ordering.</summary>
        public int BackgroundOrder;
        public bool DynamicThings = true;
        public bool Effects = true;
        public bool Overlays;
        public bool EdgeClippers;
        public Func<MapDrawLayer, bool> LayerFilter;
        public Func<MapDrawCommand, bool> CommandFilter;
        public Action<Map, Action<MapDrawCommand>> CustomDraw;
        /// <summary>Optional convex source-local footprint for large planar overlays. Keep this list immutable.</summary>
        public IReadOnlyList<Vector2> OverlayFootprint;
        /// <summary>For native submissions with an overlay footprint: true also clips small planar meshes,
        /// false skips clipping, and null keeps the automatic large-overlay rule.</summary>
        public Func<MapDrawCommand, bool?> OverlayClipSelector;
        /// <summary>Optional per-cell keep test for native planar overlays (display-space position).
        /// When set, planar overlay triangles are kept/dropped per cell instead of clipped by the footprint.
        /// The caller must keep the delegate stable and bump <see cref="OverlayCellFilterVersion"/> when its
        /// answer changes, so cached masked meshes can be reused.</summary>
        public Func<Vector3, bool> OverlayCellFilter;
        /// <summary>Monotonic version for <see cref="OverlayCellFilter"/>; changing it invalidates cached masked meshes.</summary>
        public int OverlayCellFilterVersion;
    }

    /// <summary>Freezes the map, display transform and view used for both drawing and picking.</summary>
    public sealed class MapRenderPlan
    {
        /// <summary>True only inside the original frame update of a registered neighboring view.</summary>
        public static bool IsNativeView => MapRenderScope.NeighborActive;
        /// <summary>The current thread's original map callback scope, or null outside it.
        /// Source identifies the local coordinate system; Transform maps it to display space.
        /// Read synchronously only: do not retain this context or use it as simulation ownership.</summary>
        public static MapRenderPlan CurrentNativeView => MapRenderScope.Current;
        public readonly Map Source;
        public readonly MapTransform Transform;
        public readonly CellRect LocalView;
        private readonly MapRenderOptions options;
        public readonly int BackgroundOrder;
        internal IReadOnlyList<Vector2> OverlayFootprint => options.OverlayFootprint;
        internal Func<MapDrawCommand, bool?> OverlayClipSelector => options.OverlayClipSelector;
        internal Func<Vector3, bool> OverlayCellFilter => options.OverlayCellFilter;
        internal int OverlayCellFilterVersion => options.OverlayCellFilterVersion;
        [ThreadStatic] private static MapRenderPlan drawing;

        public MapRenderPlan(Map source, Matrix4x4 transform, CellRect displayView, MapRenderOptions options = null)
        {
            Source = source ?? throw new ArgumentNullException(nameof(source));
            Transform = new MapTransform(transform);
            LocalView = Transform.LocalView(displayView).ClipInsideMap(source);
            this.options = options ?? new MapRenderOptions();
            BackgroundOrder = this.options.BackgroundOrder;
        }
        public bool TryPick(Vector3 point, out IntVec3 cell)
        {
            cell = Transform.CellAt(point);
            return !Source.Disposed && cell.InBounds(Source);
        }
        /// <summary>Selective capture path. Rendering.SetProvider uses original frame callbacks instead;
        /// OverlayFootprint and OverlayClipSelector apply there, not the selective filters or CustomDraw.</summary>
        public void Collect(Action<MapDrawCommand> output)
        {
            if (Source.Disposed) return;
            if (drawing != null) throw new InvalidOperationException("Nested map rendering.");
            drawing = this;
            try
            {
                if (options.CustomDraw != null)
                {
                    options.CustomDraw(Source, command =>
                    {
                        command = command.Transformed(Transform.Matrix);
                        if (options.CommandFilter?.Invoke(command) != false) output(command);
                    });
                    return;
                }
                MapDrawCapture.Collect(() =>
                {
                    // Display maintenance only. Never invoke MapUpdate or change CurrentMap here.
                    Source.mapDrawer.MapMeshDrawerUpdate_First();
                    Source.mapDrawer.DrawMapMesh();
                    if (options.DynamicThings) Source.dynamicDrawManager.DrawDynamicThings();
                    if (options.EdgeClippers) MapEdgeClipDrawer.DrawClippers(Source);
                    if (options.Effects)
                    {
                        Source.gameConditionManager.GameConditionManagerDraw(Source);
                        Source.temporaryThingDrawer.Draw();
                        Source.flecks.FleckManagerDraw();
                    }
                    if (options.Overlays)
                    {
                        Source.designationManager.DrawDesignations();
                        Source.overlayDrawer.DrawAllOverlays();
                    }
                }, Transform.Matrix, command =>
                {
                    if (options.CommandFilter?.Invoke(command) != false) output(command);
                });
            }
            finally { drawing = null; }
        }

        [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.CurrentViewRect), MethodType.Getter)]
        private static class ViewPatch
        {
            private static bool Prefix(ref CellRect __result)
            {
                if (drawing == null) return true;
                __result = drawing.LocalView;
                return false;
            }
        }
        [HarmonyPatch]
        private static class LayerPatch
        {
            private static IEnumerable<MethodBase> TargetMethods() => typeof(MapDrawLayer).Assembly.GetTypes()
                .Where(t => typeof(MapDrawLayer).IsAssignableFrom(t))
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                .Where(m => m.Name == nameof(MapDrawLayer.DrawLayer) && !m.IsAbstract && m.GetMethodBody() != null);
            private static bool Prefix(MapDrawLayer __instance) => drawing?.options.LayerFilter?.Invoke(__instance) != false;
        }
    }
}
