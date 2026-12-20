using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using HarmonyLib;
using RimExodus.Maps;
using UnityEngine;
using Verse;
using Waylith.UnityCompat;

internal static class RenderViewCompatChecks
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static CellRect ViewQuery() => CellRect.Empty;
    public static void CameraPostfix(ref CellRect __result) => __result = CellRect.FromLimits(38, 57, 249, 249);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] SnowRebuildFixture() => new byte[4096];

    // Simulate the two independent IsoRim query entrances. Do not call BoxVisible from MeshVisible:
    // the reference implementation evaluates the planes itself in each entrance.
    private static class CullFixture
    {
        internal static Matrix4x4 LastMatrix;
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool BoxVisible(Vector3 min, Vector3 max) => min.x <= 5 && max.x >= -5 && min.z <= 5 && max.z >= -5;
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool MeshVisible(Mesh mesh, Matrix4x4 m)
        { LastMatrix = m; var p = m.MultiplyPoint3x4(Vector3.zero); return Math.Abs(p.x) <= 5 && Math.Abs(p.z) <= 5; }
    }
    private static class DriftFixture
    {
        public static bool BoxVisible(Vector3 min, Vector3 max) => true;
        public static bool MeshVisible(Mesh mesh) => true;
    }

    private static void CheckSkyAcrossFocusChanges(Action<bool, string> check)
    {
        // Drive the real BeginFrame with a clock and a map list, without starting the engine.
        var previousGame = Current.Game;
        var previousRuntime = UnityRuntime.Current;
        var runtime = (UnityRuntime)RuntimeHelpers.GetUninitializedObject(typeof(UnityRuntime));
        var clock = new UnityTimeState();
        AccessTools.Field(typeof(UnityRuntime), "<Time>k__BackingField").SetValue(runtime, clock);
        var currentRuntime = AccessTools.Property(typeof(UnityRuntime), nameof(UnityRuntime.Current));
        var frameNumber = AccessTools.Property(typeof(UnityTimeState), nameof(UnityTimeState.FrameCount));
        var game = (Game)RuntimeHelpers.GetUninitializedObject(typeof(Game));
        var map0 = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        var map2 = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        var maps = new List<Map> { map0, map2 };
        AccessTools.Field(typeof(Game), "maps").SetValue(game, maps);
        var mapRuntime = new MapRuntime(game);
        game.components = new List<GameComponent> { mapRuntime };
        var rendering = mapRuntime.Rendering;
        // Keep both continuous views live across the real BeginFrame calls. An initialized
        // reset material bypasses GPU shader discovery in this CPU-only fixture.
        var shader = (Waylith.Rendering.Shader)RuntimeHelpers.GetUninitializedObject(typeof(Waylith.Rendering.Shader));
        using var resetMaterial = new Waylith.Rendering.Material(shader);
        AccessTools.Field(typeof(MapShadowPass), "reset").SetValue(rendering.Shadows, resetMaterial);
        foreach (var map in maps) map.info = new MapInfo { Size = new IntVec3(20, 1, 20) };
        bool multiple = true;
        rendering.SetProvider("sky-test", (host, plans) =>
        {
            foreach (var map in maps)
            {
                if (!multiple && map != host) continue;
                var plan = new MapRenderPlan(map, Matrix4x4.identity, CellRect.WholeMap(map),
                    new MapRenderOptions { Lighting = MapLightingMode.Continuous, IsolateSurfaceShadows = true,
                        BackgroundOrder = map == host ? 0 : 1 });
                plan.SetSurface((_, _) => true, null, null);
                plans.Add(plan);
            }
        });
        void Begin(int frame, Map focus)
        {
            frameNumber.SetValue(clock, frame);
            game.currentMapIndex = (sbyte)maps.IndexOf(focus);
            rendering.BeginFrame();
            check(rendering.FrameHost == focus, "Sky fixture captures the new frame host");
            check(rendering.GetView(focus) != null && (rendering.GetView(focus).Shadows != null) == multiple,
                $"Only multi-map frames enable shadow isolation (frame {frame}, views={rendering.MultipleViews}, focus={rendering.GetView(focus) != null})");
            if (multiple) check(maps.All(m => rendering.GetView(m).Shadows == rendering.Shadows),
                "Both sides of each focus switch use the same shadow service");
        }
        try
        {
            currentRuntime.SetValue(null, runtime);
            Current.Game = game;
            var dusk = new Color(.7f, .4f, .3f, 1f);
            var night = new Color(.1f, .2f, .3f, 1f);
            Begin(1, map0);
            check(rendering.HostSky == MapLighting.Neutral, "Cold start has no previous sky");
            rendering.HostSky = dusk;

            // MapUpdate visits map0 before map2 in both directions, regardless of draw order.
            Begin(2, map2);
            check(rendering.HostSky == dusk, "0 -> 2: map0 sees the last valid sky before map2 updates");
            rendering.HostSky = night;
            check(rendering.HostSky == night, "0 -> 2: map2 immediately replaces the previous sky");

            Begin(3, map0);
            check(rendering.HostSky == night, "2 -> 0: switching back also retains the previous sky");
            rendering.HostSky = dusk;
            check(rendering.HostSky == dusk, "2 -> 0: map2 sees map0's current sky");

            Begin(4, map2);
            check(rendering.HostSky == dusk, "Repeated switch retains the latest published sky");
            multiple = false;
            Begin(5, map0);
            check(rendering.HostSky == MapLighting.Neutral, "Reading the previous sky never extends its lifetime");
            rendering.HostSky = night;
            rendering.Clear();
            Begin(6, map2);
            check(rendering.HostSky == MapLighting.Neutral, "Clearing the renderer drops the previous sky");
        }
        finally
        {
            Current.Game = previousGame;
            currentRuntime.SetValue(null, previousRuntime);
        }
    }

    internal static void Run()
    {
        int checks = 0;
        void Check(bool ok, string message) { checks++; if (!ok) throw new Exception(message); }
        CheckSkyAcrossFocusChanges(Check);
        var scopeField = AccessTools.Field(typeof(MapRenderScope), "current");
        object oldScope = scopeField.GetValue(null);
        var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
        map.info = new MapInfo { Size = new IntVec3(250, 1, 250) };
        var transform = Matrix4x4.Translate(new Vector3(138, 0, 161));
        var view = new MapRenderPlan(map, transform, CellRect.FromLimits(138, 161, 348, 367));
        void Scope(MapRenderPlan plan)
        {
            if (plan == null) { scopeField.SetValue(null, null); return; }
            var scope = RuntimeHelpers.GetUninitializedObject(typeof(MapRenderScope));
            AccessTools.Field(typeof(MapRenderScope), "Plan").SetValue(scope, plan);
            scopeField.SetValue(null, scope);
        }
        try
        {
            // A plan set belongs to the host captured for that Unity frame. The real focus can
            // change later in Game.UpdatePlay; GetView must not consult the live CurrentMap again.
            var frameService = new MapRenderService();
            var frameHost = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
            AccessTools.Field(typeof(MapRenderService), "host").SetValue(frameService, frameHost);
            AccessTools.Field(typeof(MapRenderService), "frame").SetValue(frameService, Time.frameCount);
            var frameViews = (Dictionary<Map, MapRenderPlan>)AccessTools.Field(typeof(MapRenderService), "views").GetValue(frameService)!;
            frameViews[map] = view;
            Check(frameService.FrameHost == frameHost, "Render frame retains the host captured with its plans");
            Check(frameService.GetView(map) == view, "Collected plan survives a later live-focus mismatch in the same frame");

            // Exercise the actual timing hooks without initializing the game's snow materials.
            var hSnow = new Harmony("REF.Regression.SnowProbe");
            try
            {
                var hooks = typeof(SnowMeshProbe).GetNestedType("RegeneratePatch", BindingFlags.NonPublic);
                hSnow.Patch(AccessTools.Method(typeof(RenderViewCompatChecks), nameof(SnowRebuildFixture)),
                    prefix: new HarmonyMethod(AccessTools.Method(hooks, "Prefix")),
                    postfix: new HarmonyMethod(AccessTools.Method(hooks, "Postfix")));
                var probe = view.SnowProbe = new SnowMeshProbe();
                Scope(view);
                GC.KeepAlive(SnowRebuildFixture());
                Scope(null);
                GC.KeepAlive(SnowRebuildFixture());
                Scope(new MapRenderPlan(map, Matrix4x4.identity, view.LocalView));
                GC.KeepAlive(SnowRebuildFixture());
                var report = new System.Text.StringBuilder();
                probe.AppendAndReset(report);
                var sample = System.Text.RegularExpressions.Regex.Match(report.ToString(),
                    @"SnowRegenerate: calls=1 [^\r\n]*managedBytes=(\d+)");
                Check(sample.Success && long.Parse(sample.Groups[1].Value) >= 4096,
                    "Only the opted-in plan records snow regeneration and its managed allocation");
            }
            finally { hSnow.UnpatchAll(hSnow.Id); view.SnowProbe = null; Scope(null); }

            var target = AccessTools.Method(typeof(RenderViewCompatChecks), nameof(ViewQuery));
            var viewHook = AccessTools.Method(typeof(MapRenderScope).GetNestedType("ViewPatch", BindingFlags.NonPublic), "Postfix");
            foreach (bool refFirst in new[] { true, false })
            {
                var hRef = new Harmony("REF.Regression.ViewScope");
                var hCamera = new Harmony("REF.Regression.Camera");
                try
                {
                    void Ref() => hRef.Patch(target, postfix: new HarmonyMethod(viewHook));
                    void Camera() => hCamera.Patch(target, postfix: new HarmonyMethod(AccessTools.Method(typeof(RenderViewCompatChecks), nameof(CameraPostfix))));
                    if (refFirst) { Ref(); Camera(); } else { Camera(); Ref(); }
                    Scope(view);
                    Check(ViewQuery() == view.LocalView, "Source-local view survives camera postfix in either registration order");
                    Scope(null);
                    Check(ViewQuery() == CellRect.FromLimits(38, 57, 249, 249), "Camera mod owns the view outside the map scope");
                }
                finally { hRef.UnpatchAll(hRef.Id); hCamera.UnpatchAll(hCamera.Id); }
            }

            var hCull = new Harmony("REF.Regression.IsoRimCulling");
            try
            {
                foreach (Type missing in new Type[] { null, typeof(DriftFixture) })
                {
                    bool rejected = false;
                    try { IsoRimCullingCompat.Bind(hCull, missing!); } catch (MissingMethodException) { rejected = true; }
                    Check(rejected && !hCull.GetPatchedMethods().Any(), "Missing or drifted API installs no partial hooks");
                }
                IsoRimCullingCompat.Bind(hCull, typeof(CullFixture));
                Check(hCull.GetPatchedMethods().Count() == 2, "Both known culling entrances bind");
                var min = new Vector3(-140, 0, -163); var max = new Vector3(-136, 1, -159);
                var model = Matrix4x4.Translate(new Vector3(-138, 0, -161));
                for (int i = 0; i < 3; i++)
                {
                    Scope(null);
                    Check(!CullFixture.BoxVisible(min, max) && !CullFixture.MeshVisible(null!, model), "No scope leaves source coordinates alone");
                    Scope(view);
                    Check(CullFixture.BoxVisible(min, max) && CullFixture.MeshVisible(null!, model), "A translated source is tested in display space");
                    Check(min.x == -140 && max.x == -136 && model.m03 == -138 && CullFixture.LastMatrix == transform * model,
                        "No mutation of caller values or repeated/double projection");
                    Scope(new MapRenderPlan(map, Matrix4x4.identity, CellRect.WholeMap(map)));
                    Check(!CullFixture.BoxVisible(min, max) && !CullFixture.MeshVisible(null!, model), "Focused identity scope leaves original culling unchanged");
                }
                foreach (float angle in new[] { 0f, 35f, 90f, 180f, 270f })
                {
                    var rotation = Matrix4x4.TRS(new Vector3(12, 3, -8), Quaternion.Euler(0, angle, 0), new Vector3(2, 0.5f, 3));
                    var mapping = new MapTransform(rotation);
                    var lo = new Vector3(-2, -1, -4); var hi = new Vector3(3, 5, 2);
                    mapping.BoundsToDisplay(lo, hi, out var actualLo, out var actualHi);
                    Vector3 expectedLo = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
                    Vector3 expectedHi = -expectedLo;
                    foreach (float x in new[] { lo.x, hi.x })
                    foreach (float y in new[] { lo.y, hi.y })
                    foreach (float z in new[] { lo.z, hi.z })
                    { var p = mapping.ToDisplay(new Vector3(x, y, z)); expectedLo = Vector3.Min(expectedLo, p); expectedHi = Vector3.Max(expectedHi, p); }
                    Check((actualLo - expectedLo).sqrMagnitude < 1e-7f && (actualHi - expectedHi).sqrMagnitude < 1e-7f,
                        "Projected AABB matches eight-corner oracle for rotation and nonuniform scale");
                    Scope(new MapRenderPlan(map, rotation, CellRect.WholeMap(map)));
                    CullFixture.MeshVisible(null!, model);
                    Check(CullFixture.LastMatrix == rotation * model, "Culling model uses left multiplication for rotated views");
                }
            }
            finally { hCull.UnpatchAll(hCull.Id); Scope(null); }

            // Optional repository reference. Bind the real methods and exercise its real BoxVisible
            // with recorded camera planes, without starting View3D, any GPU resources or the game.
            string isoPath = Path.GetFullPath("../_references/IsoRim-1.7.installed/1.7/Assemblies/IsoRim.dll");
            if (File.Exists(isoPath))
            {
                var iso = AssemblyLoadContext.Default.LoadFromAssemblyPath(isoPath);
                var cull = iso.GetType("IsoRim.Cull", true)!;
                var hReal = new Harmony("REF.Regression.IsoRimReference");
                var planes = (Vector4[])AccessTools.Field(cull, "planes").GetValue(null)!;
                var saved = (Vector4[])planes.Clone();
                try
                {
                    var x = new Vector4(0.7071067f, 4.470348E-11f, -0.7071068f, 13.43507f) * 0.009375f;
                    var y = new Vector4(0.4086071f, 0.002448413f, 0.408607f, -167.9375f) * -0.01666667f;
                    var w = new Vector4(0, 0, 0, 1);
                    planes[0] = w - x; planes[1] = w + x; planes[2] = w - y; planes[3] = w + y; planes[4] = w;
                    var query = (Func<Vector3, Vector3, bool>)AccessTools.Method(cull, "BoxVisible", new[] { typeof(Vector3), typeof(Vector3) })
                        .CreateDelegate(typeof(Func<Vector3, Vector3, bool>));
                    var lo = new Vector3(0, 0, 68); var hi = new Vector3(17, 1, 85);
                    Scope(null);
                    Check(!query(lo, hi), "Actual IsoRim rejects the reported local block in the wrong coordinate frame");
                    IsoRimCullingCompat.Bind(hReal, cull);
                    Check(hReal.GetPatchedMethods().Count() == 2, "Production hooks bind both actual reference methods");
                    Scope(view);
                    Check(query(lo, hi), "Actual IsoRim accepts that same block after REF display projection");
                    Scope(null);
                    Check(!query(lo, hi), "Leaving scope restores the actual reference's original behavior");
                }
                finally { Array.Copy(saved, planes, saved.Length); hReal.UnpatchAll(hReal.Id); }
            }
            else Console.WriteLine("IsoRim reference DLL unavailable; real-mod checks skipped (synthetic checks ran).");
        }
        finally { scopeField.SetValue(null, oldScope); }
        Console.WriteLine($"{checks} view-order/culling compatibility checks passed; no GPU or game started.");
    }
}
