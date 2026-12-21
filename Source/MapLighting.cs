using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodus.Maps
{
    // Classification is local to each submission. A material alone cannot identify the
    // lighting section: exterior masks and third-party passes can share LightOverlay.
    internal static class MapLighting
    {
        [System.ThreadStatic] internal static MapDrawLayer Layer;
        internal static SectionLayer Solid => Layer != null &&
            (Layer.GetType() == typeof(SectionLayer_Snow) || Layer.GetType() == typeof(SectionLayer_Sand))
                ? (SectionLayer)Layer : null;
        internal static bool DrawingSection => Layer is SectionLayer_LightingOverlay;
        internal static readonly Color Neutral = new Color(1f, 1f, 1f, 0f);

        // Commands tied with the light queue retain their native order within the band.
        internal static int Phase(int queue, int lightQueue, bool light)
            => light || queue == lightQueue ? 1 : queue < lightQueue ? 0 : 2;

        [HarmonyPatch(typeof(SkyManager), nameof(SkyManager.SkyManagerUpdate))]
        private static class SkyPatch
        {
            [HarmonyPriority(Priority.Last)]
            private static void Postfix(SkyManager __instance)
            {
                var plan = MapRenderScope.Current;
                if (plan == null || plan.Source.skyManager != __instance) return;
                bool neighbor = MapRenderScope.NeighborActive;
                if (plan.Lighting == MapLightingMode.Continuous)
                {
                    var rendering = MapRuntime.Current.Rendering;
                    if (!neighbor) rendering.HostSky = MatBases.LightOverlay.color;
                    plan.PrepareSky();
                    if (plan.SkyTint != null) MatBases.LightOverlay.color = Neutral;
                    else if (neighbor) MatBases.LightOverlay.color = rendering.HostSky;
                }
                else if (neighbor && plan.Lighting == MapLightingMode.Independent)
                    MatBases.LightOverlay.color = Neutral;
            }
        }

        [HarmonyPatch(typeof(MapDrawLayer), nameof(MapDrawLayer.DrawLayer))]
        private static class LayerPatch
        {
            [HarmonyPriority(Priority.First)]
            private static bool Prefix(MapDrawLayer __instance, out MapDrawLayer __state)
            {
                __state = Layer;
                Layer = __instance;
                if (!(__instance is MapDrawLayer_ExteriorLightingOverlay overlay)) return true;
                var plan = MapRenderScope.Current;
                if (plan?.SuppressExteriorLighting == true) return false;
                if (plan?.Lighting != MapLightingMode.Independent
                    || plan.Source.mapDrawer.GetGlobalLayer<MapDrawLayer_ExteriorLightingOverlay>() != overlay) return true;
                if (MapRenderScope.NeighborActive) return false;
                if (overlay.Visible && Find.Camera != null) Extend(overlay, plan.Source, Find.Camera);
                return true;
            }

            private static void Finalizer(MapDrawLayer __state) => Layer = __state;
        }

        private static readonly MeshParts GeometryParts = MeshParts.Verts | MeshParts.Tris | MeshParts.Colors;

        private static void Extend(MapDrawLayer_ExteriorLightingOverlay overlay, Map map, Camera camera)
        {
            float halfHeight = camera.orthographicSize + 2f;
            float halfWidth = halfHeight * camera.aspect + 2f;
            Vector3 center = camera.transform.position;
            float left = Mathf.Min(-200f, center.x - halfWidth);
            float right = Mathf.Max(map.Size.x + 200f, center.x + halfWidth);
            float bottom = Mathf.Min(-200f, center.z - halfHeight);
            float top = Mathf.Max(map.Size.z + 200f, center.z + halfHeight);
            float y = AltitudeLayer.LightingOverlay.AltitudeFor();

            foreach (LayerSubMesh mesh in overlay.subMeshes)
            {
                if (mesh.material != MatBases.LightOverlay && mesh.material != MatBases.ShadowMask) continue;
                mesh.Clear(GeometryParts);
                AddRect(mesh, left, 0f, 0f, map.Size.z, y);
                AddRect(mesh, map.Size.x, right, 0f, map.Size.z, y);
                AddRect(mesh, left, right, map.Size.z, top, y);
                AddRect(mesh, left, right, bottom, 0f, y);
                mesh.FinalizeMesh(GeometryParts);
                mesh.mesh.RecalculateBounds();
            }
        }

        private static void AddRect(LayerSubMesh mesh, float left, float right,
            float bottom, float top, float y)
        {
            int start = mesh.verts.Count;
            mesh.verts.Add(new Vector3(left, y, bottom));
            mesh.verts.Add(new Vector3(left, y, top));
            mesh.verts.Add(new Vector3(right, y, top));
            mesh.verts.Add(new Vector3(right, y, bottom));
            for (int i = 0; i < 4; i++) mesh.colors.Add(default);
            mesh.tris.Add(start);
            mesh.tris.Add(start + 1);
            mesh.tris.Add(start + 2);
            mesh.tris.Add(start);
            mesh.tris.Add(start + 2);
            mesh.tris.Add(start + 3);
        }
    }
}
