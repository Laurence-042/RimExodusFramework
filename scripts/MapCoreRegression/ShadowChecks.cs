using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using HarmonyLib;
using RimExodus.Maps;
using Verse;
using Waylith.Rendering;
using Matrix = UnityEngine.Matrix4x4;
using Point = System.Numerics.Vector3;
using NativeMesh = Waylith.Graphics.Meshes.Mesh;

internal static class ShadowChecks
{
    internal static void Run(Action<bool, string> check, Map map, Shader shader, Func<int, int, int, FinalDrawItem> item)
    {
        var def = XDocument.Load("1.7/Defs/ShaderDefs/REF_ShadowReset.xml").Root.Element("ShaderDef");
        var xml = def.Element("shaderProgram");
        var program = new ShaderProgramDefinition {
            depthTest = (bool)xml.Element("depthTest"), depthWrite = (bool)xml.Element("depthWrite"),
            colorWrite = (bool)xml.Element("colorWrite"), stencilEnabled = (bool)xml.Element("stencilEnabled"),
            stencilRef = (int)xml.Element("stencilRef"), stencilWriteMask = (int)xml.Element("stencilWriteMask"),
            stencilCompare = Enum.Parse<StencilCompare>((string)xml.Element("stencilCompare")),
            stencilPassOp = Enum.Parse<StencilOp>((string)xml.Element("stencilPassOp"))
        };
        check((string)def.Element("defName") == "REF_ShadowReset" && MapShadowPass.ValidReset(program)
            && (string)xml.Element("fragmentShaderFileName") == "StencilMask.frag.glsl",
            "Packaged reset mask preserves unrelated bits, depth and color");
        program.stencilWriteMask = 255;
        check(!MapShadowPass.ValidReset(program), "Reject blanket stencil reset");
        program.stencilWriteMask = program.stencilRef = 4;
        check(MapShadowPass.ValidGuard(program), "Allow the native void stencil");
        program.colorWrite = true;
        check(!MapShadowPass.ValidGuard(program), "Never project a color-writing guard over neighboring maps");

        var service = new MapRenderService();
        var pass = service.Shadows;
        Material Bind(string field)
        {
            var m = new Material(shader);
            AccessTools.Field(typeof(MapShadowPass), field).SetValue(pass, m);
            return m;
        }
        var reset = Bind("reset");
        using var wall = Bind("wall");
        using var fade = Bind("fade");
        using var mask = Bind("mask");
        using var indoor = Bind("indoor");
        using var roof = Bind("roof");
        using var ordinary = new Material(shader);
        var opts = new MapRenderOptions { Lighting = MapLightingMode.Continuous, BackgroundOrder = 1,
            IsolateSurfaceShadows = true };
        var transform = Matrix.Translate(new UnityEngine.Vector3(7.25f, 0, -1.5f));
        var plan = new MapRenderPlan(map, transform, CellRect.WholeMap(map), opts);
        check(!plan.IsolateShadows, "No isolation without an actual terrain predicate");
        int samples = 0;
        bool filled = false;
        bool Solid(Map _, IntVec3 p)
        {
            samples++;
            return p.z == 18 && (p.x == 14 || p.x >= 17 && (p.x != 18 || filled));
        }
        plan.SetSurface(Solid, null, null);
        opts.IsolateSurfaceShadows = false;
        var optOut = new MapRenderPlan(map, transform, CellRect.WholeMap(map), opts);
        optOut.SetSurface(Solid, null, null);
        check(plan.IsolateShadows && !optOut.IsolateShadows, "Opt-in is frozen per continuous plan");
        var probe = plan.ShadowProbe = new ShadowMeshProbe();
        var captured = new List<MeshDrawCommand>();
        MeshDrawCommand[] Submit()
        {
            captured.Clear();
            using (MeshDrawSubmission.BeginCapture(captured)) pass.SubmitMasks(plan);
            return captured.ToArray();
        }
        int Coverage(NativeMesh mesh, float x, float z)
        {
            var verts = MemoryMarshal.Cast<byte, Point>(mesh.CpuStorage.GetVertexStream(0).AsSpan());
            int hits = 0;
            for (int i = 0; i < verts.Length; i += 4)
                if (x >= verts[i].X && x < verts[i+2].X && z >= verts[i].Z && z < verts[i+2].Z) hits++;
            return hits;
        }
        var first = Submit();
        var ground = first[0].Mesh;
        var outside = first[1].Mesh;
        int early = WaylithMapLayers.PhaseLayer(1, 0);
        int late = WaylithMapLayers.PhaseLayer(1, 2);
        check(first.Length == 2 && first[0].Material == reset && first[1].Material == mask
            && first.All(c => c.Layer == early && c.Matrix == Matrix.ToNumerics(transform)
                && c.PassId == LayerPassRouter.Resolve(0)), "Two map-color masks projected once");
        check(samples == 400 && ground.IndexCount == 18 && Coverage(ground, 18.5f, 18.5f) == 0
            && Coverage(ground, 19.5f, 18.5f) == 1, "Interior hole preserves rear shadow and far edge is included");
        check(Coverage(outside, 18, 18) == 0 && Coverage(outside, -1, 6) == 1 && Coverage(outside, 6, -1) == 1
            && Coverage(outside, 20, 5) == 1 && Coverage(outside, 20, 20) == 1, "Exterior excludes map, guards edges and corners");
        check(Submit()[0].Mesh == ground && samples == 400, "Warm shadow mask does not rescan the map");
        var section = (Section)RuntimeHelpers.GetUninitializedObject(typeof(Section));
        AccessTools.Field(typeof(Section), "map").SetValue(section, map);
        section.botLeft = new IntVec3(17, 0, 17);
        pass.Invalidate(section);
        pass.Invalidate(section);
        check(Submit()[0].Mesh == ground && samples == 409, "Repeated terrain notices recheck one 3x3 block once");
        filled = true;
        pass.Invalidate(section);
        var changed = Submit()[0].Mesh;
        check(changed != ground && samples == 418 && changed.IndexCount == 12 && Coverage(changed, 18.5f, 18.5f) == 1,
            "Changed terrain closes hole and merges adjacent runs");

        MeshDrawCommand Route(Material mat, int queue, MapRenderPlan target, SceneGrabPoint grab = null)
        {
            var cmd = new MeshDrawCommand(changed, mat, default, Matrix.ToNumerics(transform), 0, 0, null, queue);
            return WaylithMapLayers.OrderPhased(cmd, target, 3100, grab);
        }
        check(Route(fade, 3175, plan).Layer == late, "Single-view fallback leaves shadows in their native phase");
        plan.Shadows = pass;
        var tree = Route(fade, 3175, plan);
        check(tree.Layer == early && tree.Material == fade && tree.Mesh == changed && Route(wall, 3170, plan).Layer == early
            && Route(ordinary, 3175, plan).Layer == late, "Only original shadow submissions move, without replacing shaders");
        var grab = (SceneGrabPoint)RuntimeHelpers.GetUninitializedObject(typeof(SceneGrabPoint));
        check(Route(fade, 3175, plan, grab).Layer == late, "Preserve scene-grab scheduling");
        captured.Clear();
        try
        {
            MapLighting.Layer = (SectionLayer_Terrain)RuntimeHelpers.GetUninitializedObject(typeof(SectionLayer_Terrain));
            check(Route(mask, 3165, plan).Layer == early, "Terrain void mask follows its shadow group");
            MapLighting.Layer = (SectionLayer_IndoorMask)RuntimeHelpers.GetUninitializedObject(typeof(SectionLayer_IndoorMask));
            using (MeshDrawSubmission.BeginCapture(captured))
                check(Route(indoor, 3160, plan).Layer == late && Route(roof, 3165, plan).Layer == late,
                    "Weather masks retain their native phase");
            check(captured.Count == 2 && captured.All(c => c.Material == mask && c.Layer == early && c.Mesh == changed
                && c.Matrix == tree.Matrix), "Indoor and roof copies reuse geometry and write only the shadow bit");
        }
        finally { MapLighting.Layer = null; }

        int front = WaylithMapLayers.PhaseLayer(0, 0);
        var order = new[] { item(early, first[0].RenderQueueOverride, 9), item(early, 2000, 8),
            item(early, 3165, 7), item(early, 3170, 6), item(tree.Layer, tree.RenderQueueOverride, 5),
            item(front, 1, 4), item(front, 2000, 3), item(front, 3175, 2),
            item(WaylithMapLayers.PhaseLayer(1, 1), 3100, 1), item(late, 3160, 0) };
        check(order.Reverse().OrderBy(i => i.SortKey).SequenceEqual(order)
            && order.Reverse().OrderBy(i => i.RenderQueue).SequenceEqual(order), "Shadow before next reset, then sky and weather");
        var report = new System.Text.StringBuilder();
        probe.AppendAndReset(report);
        check(report.ToString().Contains("REFShadowMaskBuild: calls=2 ")
            && report.ToString().Contains("hits=2 shadows=2 terrainMasks=1 indoorCopies=2 resets=4 exterior=4"),
            "Shadow counters separate cached geometry from submissions");
        service.Forget(map);
        check(Submit()[0].Mesh != changed && samples == 818, "Map removal drops shadow geometry");
        service.Clear();
    }
}
