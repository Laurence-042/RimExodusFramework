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

        private Game frameGame;
        private Map frameHost;
        private int frame = -1;
        private Vector3 frameCameraPosition;
        private float frameCameraSize;
        private int alignedFrame = -1;
        private bool active;

        private bool restorePending;
        private Game restoreGame;
        private Map restoreMap;
        private Vector3 restorePosition;
        private float restoreSize;

        internal Vector3 CurrentCameraPosition => GetRootPosition(Find.CameraDriver);

        internal void BeginFrame(Map host)
        {
            active = false;
            if (Current.Game == null || host == null || host.Disposed || Find.CameraDriver == null
                || !EnsureResolved())
            {
                frameGame = null;
                frameHost = null;
                frame = -1;
                alignedFrame = -1;
                return;
            }
            frameGame = Current.Game;
            frameHost = host;
            frame = Time.frameCount;
            frameCameraPosition = GetRootPosition(Find.CameraDriver);
            frameCameraSize = Find.CameraDriver.RootSize;
            alignedFrame = -1;
        }

        internal void SetPlanAvailability(bool available) => active = available;

        internal void AlignForMapUpdate()
        {
            if (!active || frame != Time.frameCount || alignedFrame == frame || frameGame == null
                || frameGame != Current.Game || frameHost == null || frameHost.Disposed
                || Find.CurrentMap == null || Find.CurrentMap == frameHost || Find.CameraDriver == null
                || !EnsureResolved()) return;

            CameraDriver driver = Find.CameraDriver;
            restoreGame = Current.Game;
            restoreMap = Find.CurrentMap;
            restorePosition = GetRootPosition(driver);
            restoreSize = driver.RootSize;
            if (!Apply(driver, frameCameraPosition, frameCameraSize)) return;
            restorePending = true;
            alignedFrame = frame;
        }

        internal void RestoreBeforeCameraUpdate(CameraDriver driver)
        {
            if (!restorePending) return;
            restorePending = false;
            if (driver == null || restoreGame == null || restoreGame != Current.Game
                || restoreMap == null || restoreMap.Disposed || Find.CurrentMap != restoreMap) return;
            Apply(driver, restorePosition, restoreSize);
        }

        internal void Clear()
        {
            frameGame = null;
            frameHost = null;
            frame = -1;
            alignedFrame = -1;
            active = false;
            restorePending = false;
            restoreGame = null;
            restoreMap = null;
        }

        private static Vector3 GetRootPosition(CameraDriver driver)
        {
            if (driver == null) return Vector3.zero;
            if (EnsureResolved())
            {
                try { return rootPos(driver); }
                catch { }
            }
            return driver.MapPosition.ToVector3();
        }

        private static bool Apply(CameraDriver driver, Vector3 position, float size)
        {
            if (driver == null || !EnsureResolved()) return false;
            try
            {
                // SetRootPosAndSize also resets input state. This is a physical display correction only.
                rootPos(driver) = position;
                rootSize(driver) = size;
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
