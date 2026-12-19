using UnityEngine;
using Verse;

namespace RimExodus.Maps
{
    /// <summary>Physical camera state for a consumer-directed focus change.</summary>
    public readonly struct MapCameraSnapshot(Vector3 position, float rootSize)
    {
        public readonly Vector3 Position = position;
        public readonly float RootSize = rootSize;
        public readonly bool IsValid = true;

        public static MapCameraSnapshot Capture() => Find.CameraDriver is { } driver
            ? new MapCameraSnapshot(MapRenderFrameCoordinator.GetRootPosition(driver), driver.RootSize)
            : default;

        public MapCameraSnapshot At(Vector3 position) =>
            IsValid ? new MapCameraSnapshot(position, RootSize) : default;

        /// <summary>Apply after the map switch. The caller supplies destination-local coordinates.</summary>
        public void Restore(bool limitToZoomMax = false)
        {
            if (!IsValid || Find.CameraDriver is not { } driver) return;
            float size = limitToZoomMax && driver.config != null
                ? Mathf.Min(RootSize, driver.config.sizeRange.max) : RootSize;
            driver.SetRootPosAndSize(Position, size);
        }
    }
}
