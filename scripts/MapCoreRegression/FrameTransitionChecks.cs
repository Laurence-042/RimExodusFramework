using System.Runtime.CompilerServices;
using HarmonyLib;
using RimExodus.Maps;
using UnityEngine;
using Verse;

internal static class FrameTransitionChecks
{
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
        Vector3 actual = (Vector3)AccessTools.Method(typeof(MapRenderFrameCoordinator),
            "GetRootPosition").Invoke(null, new object[] { driver })!;
        Check(actual == expected, "shared physical-camera access preserves sub-cell precision");

        Console.WriteLine($"{checks} map frame-transition checks passed; no game or GPU started.");
    }
}
