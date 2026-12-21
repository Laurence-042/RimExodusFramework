using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodus.Maps
{
    public enum MapLightingMode { Native, Continuous, Independent }

    /// <summary>Explicit processing for one native layer. Keep options and footprints immutable during drawing.</summary>
    public sealed class MapLayerRenderOptions
    {
        /// <summary>Convex polygon in source-local XZ, including small sections.</summary>
        public IReadOnlyList<Vector2> Footprint;
        /// <summary>For snow/sand, keep complete cells accepted by the surface predicate instead of polygon clipping.</summary>
        public bool ClipToTerrain;
#if RIMWORLD_1_7
        /// <summary>Object XZ to texture space. Identity preserves the original sampling coordinates.</summary>
        public Matrix4x4 TextureTransform = Matrix4x4.identity;
        /// <summary>Optional common repeat distance for both axes. Zero keeps the full translation.</summary>
        public float TexturePeriod;
#endif
    }

    public sealed class MapRenderOptions
    {
        /// <summary>Positive back-to-front object rank for a native background view. Zero uses engine ordering.</summary>
        public int BackgroundOrder;
        public MapLightingMode Lighting;
#if RIMWORLD_1_7
        /// <summary>Keep shadows inside this continuous surface's map draw group.</summary>
        public bool IsolateSurfaceShadows;
#endif
        /// <summary>After sky update, return the dedicated tint material to keep only local light on sections.</summary>
        public Func<Map, Material> SeparateSky;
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
        public readonly MapLightingMode Lighting;
        /// <summary>Set only while submitting overlays already clipped to their own domain.</summary>
        public bool OverlaysPreclipped;
        public IReadOnlyList<Vector2> HorizonArea { get; private set; }
        internal Func<Map, IntVec3, bool> HasTerrain { get; private set; }
#if RIMWORLD_1_7
        /// <summary>Optional snow diagnostics, shared by the consumer's plans for a measurement window.</summary>
        public SnowMeshProbe SnowProbe;
        public ShadowMeshProbe ShadowProbe;
        private readonly bool isolateSurfaceShadows;
        internal bool IsolateShadows => isolateSurfaceShadows && Lighting == MapLightingMode.Continuous && HasTerrain != null;
        internal MapShadowPass Shadows;
#endif
        private IReadOnlyList<Vector2> environmentArea;
        /// <summary>Only while submitting a map-local environment overlay. Restore in a finally block.</summary>
        public (bool enabled, Material only) ClipEnvironment;
        /// <summary>Return null for unselected layers. Called only for a known native draw layer.</summary>
        public Func<MapDrawLayer, MapLayerRenderOptions> LayerOptions;
        public bool SuppressExteriorLighting;
        internal MapLayerRenderOptions CurrentLayer => !OverlaysPreclipped && MapLighting.Layer != null
            ? LayerOptions?.Invoke(MapLighting.Layer) : null;

        /// <summary>Optional cell mask, extended region and explicit ClipEnvironment region. No layer is selected here.</summary>
        public void SetSurface(Func<Map, IntVec3, bool> hasTerrain, IReadOnlyList<Vector2> horizon, IReadOnlyList<Vector2> area)
        {
            HasTerrain = hasTerrain;
            HorizonArea = horizon;
            environmentArea = area;
        }
        internal IReadOnlyList<Vector2> FootprintFor(MapLayerRenderOptions layer) => OverlaysPreclipped ? null
            : ClipEnvironment.enabled ? environmentArea
            : layer != null ? layer.Footprint : options.OverlayFootprint;
        public Material SkyTint { get; private set; }
        internal void PrepareSky() => SkyTint = options.SeparateSky?.Invoke(Source);
        internal bool? SelectClip(MapDrawCommand command) => ClipEnvironment.enabled
            ? ClipEnvironment.only == null || command.UsesMaterial(ClipEnvironment.only)
            : options.OverlayClipSelector?.Invoke(command);
        [ThreadStatic] private static MapRenderPlan drawing;

        public MapRenderPlan(Map source, Matrix4x4 transform, CellRect displayView, MapRenderOptions options = null)
        {
            Source = source ?? throw new ArgumentNullException(nameof(source));
            Transform = new MapTransform(transform);
            LocalView = Transform.LocalView(displayView).ClipInsideMap(source);
            this.options = options ?? new MapRenderOptions();
            BackgroundOrder = this.options.BackgroundOrder;
            Lighting = this.options.Lighting;
#if RIMWORLD_1_7
            isolateSurfaceShadows = this.options.IsolateSurfaceShadows;
#endif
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
