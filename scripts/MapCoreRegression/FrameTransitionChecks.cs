using System.Runtime.CompilerServices;
using HarmonyLib;
using RimExodus.Maps;
using UnityEngine;
using Verse;

internal static class FrameTransitionChecks
{
    private static (float x, float z, float size)? restored;

    private static bool RecordCamera(Vector3 __0, float __1)
    {
        restored = (__0.x, __0.z, __1);
        return false;
    }

    public static void Run()
    {
        int checks = 0;
        void Check(bool value, string label)
        {
            checks++;
            if (!value) throw new Exception(label);
        }

        var transitions = new MapFrameTransitions();
        var calls = new List<int>();
        transitions.Queue(() =>
        {
            calls.Add(1);
            transitions.Queue(() => calls.Add(3));
        });
        transitions.Queue(() => calls.Add(2));
        transitions.Run();
        Check(calls.SequenceEqual(new[] { 1, 2 }),
            "frame transitions preserve FIFO order and defer reentrant work");
        transitions.Run();
        Check(calls.SequenceEqual(new[] { 1, 2, 3 }),
            "reentrant frame transition runs in the following batch");

        transitions.Queue(() => throw new InvalidOperationException("expected regression failure"));
        transitions.Queue(() => calls.Add(4));
        try { transitions.Run(); }
        catch (InvalidOperationException) { }
        transitions.Run();
        Check(calls.SequenceEqual(new[] { 1, 2, 3, 4 }),
            "a failed transition preserves its unexecuted tail");

        transitions.Queue(() => calls.Add(5));
        transitions.Clear();
        transitions.Run();
        Check(calls.SequenceEqual(new[] { 1, 2, 3, 4 }),
            "game-change cleanup drops pending map transitions");

        bool rejectedNull = false;
        try { transitions.Queue(null!); }
        catch (ArgumentNullException) { rejectedNull = true; }
        Check(rejectedNull, "frame transition queue rejects null actions");

        var driver = (CameraDriver)RuntimeHelpers.GetUninitializedObject(typeof(CameraDriver));
        var expected = new Vector3(18.375f, 0f, -9.625f);
        AccessTools.Field(typeof(CameraDriver), "rootPos").SetValue(driver, expected);
        AccessTools.Field(typeof(CameraDriver), "rootSize").SetValue(driver, 35.5f);
        var field = AccessTools.Field(typeof(Current), "cameraDriverInt");
        var previous = field.GetValue(null);
        var harmony = new Harmony("REF.Regression.CameraSnapshot");
        var setter = AccessTools.Method(typeof(CameraDriver), nameof(CameraDriver.SetRootPosAndSize));
        try
        {
            harmony.Patch(setter, prefix: new HarmonyMethod(typeof(FrameTransitionChecks), nameof(RecordCamera)));
            field.SetValue(null, driver);
            var snapshot = MapCameraSnapshot.Capture();
            Check(snapshot.IsValid && snapshot.Position == expected && snapshot.RootSize == 35.5f,
                "shared physical-camera access preserves sub-cell precision and zoom");
            var target = new Vector3(-3.125f, 0f, 7.75f);
            default(MapCameraSnapshot).At(target).Restore();
            Check(restored == null, "invalid snapshots cannot move the camera");
            driver.config = (CameraMapConfig_Normal)RuntimeHelpers.GetUninitializedObject(typeof(CameraMapConfig_Normal));
            driver.config.sizeRange = new FloatRange(5f, 27.25f);
            snapshot.At(target).Restore();
            Check(restored == (target.x, target.z, 35.5f),
                "projection preserves the original zoom by default");
            snapshot.Restore(limitToZoomMax: true);
            Check(restored == (expected.x, expected.z, 27.25f),
                "optional zoom cap uses the destination configuration");
        }
        finally
        {
            field.SetValue(null, previous);
            harmony.Unpatch(setter, HarmonyPatchType.Prefix, harmony.Id);
            restored = null;
        }

        Console.WriteLine($"{checks} map frame-transition checks passed; no game or GPU started.");
    }
}
