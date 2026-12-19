using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimExodus.Maps
{
    /// <summary>Keeps one physical render frame in the host coordinate system that produced it.</summary>
    internal sealed class MapRenderFrameCoordinator
    {
        private static AccessTools.FieldRef<CameraDriver, Vector3> rootPos;
        private static AccessTools.FieldRef<CameraDriver, float> rootSize;
        private static MethodInfo applyPosition;
        private static FieldInfo viewRectFrame;
        private static bool resolved;
        private static bool ready;

        private (Game game, Map map, MapCameraSnapshot camera) hostView, pending;
        private int frame = -1;
        private int alignedFrame = -1;
        private bool active;

        internal Vector3 CurrentCameraPosition => GetRootPosition(Find.CameraDriver);

        internal void BeginFrame(Map host)
        {
            active = false;
            if (Current.Game == null || host == null || host.Disposed || Find.CameraDriver == null
                || !EnsureResolved())
            {
                hostView = default;
                return;
            }
            hostView = (Current.Game, host, MapCameraSnapshot.Capture());
            frame = Time.frameCount;
            alignedFrame = -1;
        }

        internal void SetPlanAvailability(bool available) => active = available;

        internal void AlignForMapUpdate()
        {
            if (!active || frame != Time.frameCount || alignedFrame == frame || hostView.game == null
                || hostView.game != Current.Game || hostView.map == null || hostView.map.Disposed
                || Find.CurrentMap == null || Find.CurrentMap == hostView.map || Find.CameraDriver == null
                || !EnsureResolved()) return;

            var camera = MapCameraSnapshot.Capture();
            if (!Apply(Find.CameraDriver, hostView.camera)) return;
            pending = (Current.Game, Find.CurrentMap, camera);
            alignedFrame = frame;
        }

        internal void RestoreBeforeCameraUpdate(CameraDriver driver)
        {
            var view = pending;
            pending = default;
            if (view.game == null || view.game != Current.Game || view.map == null
                || view.map.Disposed || Find.CurrentMap != view.map) return;
            Apply(driver, view.camera);
        }

        internal void Clear()
        {
            hostView = pending = default;
            active = false;
        }

        internal static Vector3 GetRootPosition(CameraDriver driver)
        {
            if (driver == null) return Vector3.zero;
            if (EnsureResolved())
            {
                try { return rootPos(driver); }
                catch { }
            }
            return driver.MapPosition.ToVector3();
        }

        private static bool Apply(CameraDriver driver, MapCameraSnapshot camera)
        {
            if (driver == null || !EnsureResolved()) return false;
            try
            {
                // SetRootPosAndSize also resets input state. This is a physical display correction only.
                rootPos(driver) = camera.Position;
                rootSize(driver) = camera.RootSize;
                applyPosition.Invoke(driver, null);
                viewRectFrame.SetValue(null, -1);
                return true;
            }
            catch (Exception ex)
            {
                ready = false;
                Log.WarningOnce("[RimExodus.Maps] Render-frame camera coordination failed; "
                    + "mid-frame focus changes may expose an incomplete frame. " + ex, 0x52454643);
                return false;
            }
        }

        private static bool EnsureResolved()
        {
            if (resolved) return ready;
            resolved = true;
            try
            {
                rootPos = AccessTools.FieldRefAccess<CameraDriver, Vector3>("rootPos");
                rootSize = AccessTools.FieldRefAccess<CameraDriver, float>("rootSize");
                applyPosition = AccessTools.Method(typeof(CameraDriver), "ApplyPositionToGameObject");
                viewRectFrame = AccessTools.Field(typeof(CameraDriver), "lastViewRectGetFrame");
                ready = rootPos != null && rootSize != null && applyPosition != null && viewRectFrame != null;
            }
            catch (Exception ex)
            {
                Log.WarningOnce("[RimExodus.Maps] Render-frame camera fields were not resolved: " + ex,
                    0x52454644);
                ready = false;
            }
            if (!ready)
                Log.WarningOnce("[RimExodus.Maps] Render-frame camera coordination is unavailable; "
                    + "the game version may have changed.", 0x52454645);
            return ready;
        }
    }
}
