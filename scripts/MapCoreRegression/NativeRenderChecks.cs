using RimExodus.Maps;
using UnityEngine;
using Waylith.Rendering;
using Waylith.Graphics.Meshes;
using System.Runtime.InteropServices;

internal static class NativeRenderChecks
{
    internal static void Run()
    {
        int checks = 0;
        void Check(bool value, string message) { checks++; if (!value) throw new Exception(message); }
        var footprint = new[] { new Vector2(0, 0), new Vector2(10, 0), new Vector2(10, 10), new Vector2(0, 10) };
        var a = new Vector3(-10, 3, -10); var b = new Vector3(30, 3, -10); var c = new Vector3(-10, 3, 30);
        foreach (var boundary in new[] { footprint, footprint.Reverse().ToArray() })
        {
            var result = MapOverlayGeometry.Clip(a, b, c, boundary);
            Check(result.Count >= 4, "Clipping retains footprint regardless of winding");
            float area = 0;
            for (int i = 0; i < result.Count; i++)
            {
                var v = result[i]; var next = result[(i + 1) % result.Count];
                Check(v.Position.x >= -0.0001f && v.Position.x <= 10.0001f && v.Position.z >= -0.0001f && v.Position.z <= 10.0001f,
                    "No overlay vertex outside footprint");
                Check((a * v.Weights.x + b * v.Weights.y + c * v.Weights.z - v.Position).sqrMagnitude < 0.0001f,
                    "Barycentric interpolation preserves source UV/position correspondence");
                Check(Math.Abs(v.Weights.x + v.Weights.y + v.Weights.z - 1) < 0.0001f, "Interpolation is affine");
                area += v.Position.x * next.Position.z - next.Position.x * v.Position.z;
            }
            Check(Math.Abs(Math.Abs(area) / 2 - 100) < 0.001f, "Clipped triangles cover footprint area");
        }
        Check(MapOverlayGeometry.Clip(a, a + Vector3.right, a + Vector3.forward, footprint).Count == 0, "Outside overlay omitted");
        Check(!MapOverlayGeometry.IsClipCandidate(Vector3.zero, new Vector3(100, 5, 100), 100, 100, false), "3D geometry untouched");
        Check(!MapOverlayGeometry.IsClipCandidate(Vector3.zero, new Vector3(5, 0, 5), 100, 100, false), "Small geometry untouched");
        Check(!MapOverlayGeometry.HasLargeSpan(Vector3.zero, new Vector3(16.99f, 0, 16.99f), 100, 100),
            "Sections below 17 by 17 remain below the automatic threshold");
        Check(MapOverlayGeometry.HasLargeSpan(Vector3.zero, new Vector3(17, 0, 17), 100, 100),
            "Sections exactly 17 by 17 enter automatic clipping");
        Check(MapOverlayGeometry.HasLargeSpan(Vector3.zero, new Vector3(60, 0, 5), 100, 100),
            "Large thin overlays retain the half-map automatic rule");

        var map = (Verse.Map)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Verse.Map));
        map.info = new Verse.MapInfo { Size = new Verse.IntVec3(20, 1, 20) };
        var options = new MapRenderOptions { OverlayFootprint = footprint };
        var plan = new MapRenderPlan(map, Matrix4x4.identity, new Verse.CellRect(0, 0, 20, 20), options);
        options.BackgroundOrder = 2;
        var secondPlan = new MapRenderPlan(map, Matrix4x4.identity, new Verse.CellRect(0, 0, 20, 20), options);
        options.BackgroundOrder = 1;
        Check(plan.BackgroundOrder == 0 && secondPlan.BackgroundOrder == 2, "Each frame plan freezes its opt-in rank");
        var cpu = new CpuMeshData();
        cpu.SetVertexLayout(new VertexLayout(new[] {
            new VertexAttribute(VertexAttributeSemantic.Position, VertexAttributeFormat.Float32, 3, 0, 0),
            new VertexAttribute(VertexAttributeSemantic.TexCoord0, VertexAttributeFormat.Float32, 2, 0, 12) }), 4);
        // Unreferenced/off-plane vertices must not disqualify the selected planar submesh.
        float[] vertexData = { -10, 3, -10, 0, 0, 30, 3, -10, 1, 0, -10, 3, 30, 0, 1, 0, 80, 0, 0, 0 };
        vertexData.CopyTo(MemoryMarshal.Cast<byte, float>(cpu.GetVertexStream(0).AsSpan()));
        cpu.SetIndexBufferParams(3, MeshIndexFormat.UInt32);
        var indices = MemoryMarshal.Cast<byte, uint>(cpu.GetIndexBuffer().AsSpan());
        indices[0] = 0; indices[1] = 1; indices[2] = 2;
        cpu.SetSubMeshCount(1); cpu.SetSubMesh(0, new SubMesh(0, 3));
        using (var mesh = new Waylith.Graphics.Meshes.Mesh(cpu))
        using (var clipper = new MapOverlayClipper())
        {
            mesh.RecalculateBounds();
            var draw = new MeshDrawCommand(mesh, null, default, System.Numerics.Matrix4x4.Identity, 0, 3, null, 4300, 7);
            var clipped = clipper.Clip(draw, plan);
            Check(clipped.Mesh != null && clipped.Mesh != mesh, "Real native mesh clipped");
            Check(clipped.Layer == 7 && clipped.PassId == 3 && clipped.RenderQueueOverride == 4300, "Clipping preserves draw route");
            var data = clipped.Mesh!.CpuStorage;
            var output = MemoryMarshal.Cast<byte, float>(data.GetVertexStream(0).AsSpan());
            for (int i = 0; i < data.VertexCount; i++)
            {
                Check(Math.Abs(output[i * 5 + 3] - (output[i * 5] + 10) / 40) < 0.0001f, "Clipped U agrees with source position");
                Check(Math.Abs(output[i * 5 + 4] - (output[i * 5 + 2] + 10) / 40) < 0.0001f, "Clipped V agrees with source position");
            }
            plan.OverlaysPreclipped = true;
            Check(ReferenceEquals(clipper.Clip(draw, plan).Mesh, mesh)
                && ReferenceEquals(clipper.Clip(draw, secondPlan).Mesh, clipped.Mesh),
                "Preclipped overlays bypass clipping only on their own plan");
            plan.OverlaysPreclipped = false;
            Check(ReferenceEquals(clipper.Clip(draw, plan).Mesh, clipped.Mesh), "Normal draws resume using the clipped cache");
            mesh.MarkCpuStorageChanged();
            Check(!ReferenceEquals(clipper.Clip(draw, plan).Mesh, clipped.Mesh), "Mesh version change rebuilds clipping");
            foreach (float padding in new[] { 1f, 10f, 200f })
            {
                clipper.Dispose(); // Exercise classification instead of a previous cached result.
                mesh.Bounds = new MeshBounds(-10, 3 - padding / 2, -10, 30, 3 + padding / 2, 30);
                var padded = clipper.Clip(draw, plan);
                Check(padded.Mesh != null && padded.Mesh != mesh, "Padded culling bounds do not hide a planar overlay: " + padding);
                Check(ReferenceEquals(clipper.Clip(draw, plan).Mesh, padded.Mesh), "Padded overlay uses normal geometry cache");
            }
            var sourceData = MemoryMarshal.Cast<byte, float>(cpu.GetVertexStream(0).AsSpan());
            sourceData[1] = 8;
            mesh.MarkCpuStorageChanged();
            Check(ReferenceEquals(clipper.Clip(draw, plan).Mesh, mesh), "Actual non-planar geometry remains untouched with large bounds");
            sourceData[1] = 3;
            sourceData[5] = -9; sourceData[12] = -9;
            mesh.MarkCpuStorageChanged();
            Check(ReferenceEquals(clipper.Clip(draw, plan).Mesh, mesh), "Padded bounds cannot turn a small triangle into a large overlay");
            sourceData[0] = -1; sourceData[2] = 5;
            sourceData[5] = 1; sourceData[7] = 5;
            sourceData[10] = 1; sourceData[12] = 6;
            mesh.MarkCpuStorageChanged();
            bool? selection = null;
            options.OverlayClipSelector = command => command.Layer == 7 ? selection : null;
            Check(ReferenceEquals(clipper.Clip(draw, plan).Mesh, mesh), "Null selection leaves the small section unchanged");
            selection = true;
            var section = clipper.Clip(draw, plan).Mesh;
            Check(section != null && section != mesh, "An explicit small section is clipped after automatic rejection");
            selection = false;
            Check(ReferenceEquals(clipper.Clip(draw, plan).Mesh, mesh), "Explicit skip uses the source mesh even with cached clipping");
            selection = true;
            sourceData[1] = 8;
            mesh.MarkCpuStorageChanged();
            Check(ReferenceEquals(clipper.Clip(draw, plan).Mesh, mesh), "Explicit selection still rejects non-planar meshes");
            sourceData[1] = 3; sourceData[0] = 0.5f;
            mesh.MarkCpuStorageChanged();
            Check(ReferenceEquals(clipper.Clip(draw, plan).Mesh, mesh), "A selected section wholly inside keeps its mesh");
            sourceData[0] = -2; sourceData[5] = -1; sourceData[10] = -1;
            mesh.MarkCpuStorageChanged();
            Check(clipper.Clip(draw, plan).Mesh == null, "A selected section wholly outside is omitted");
        }

        int inherited = ShaderPropertyId.GetOrCreate("_RefTestInherited"), authored = ShaderPropertyId.GetOrCreate("_RefTestAuthored"),
            materialId = ShaderPropertyId.GetOrCreate("_RefTestMaterial"), overrideId = ShaderPropertyId.GetOrCreate("_RefTestOverride"),
            introduced = ShaderPropertyId.GetOrCreate("_RefTestIntroduced"), missing = ShaderPropertyId.GetOrCreate("_RefTestMissing");
        var slots = new[] { inherited, authored, materialId, overrideId, missing }.Select((id, index) =>
            new MaterialUniformSlot(index * 4, MaterialUniformType.Float, "test" + index, id,
                default, -1, HasAuthoredDefault: id == authored)).ToArray();
        // Supply layout metadata only: the real Shader constructor boots the game-wide shader registry/GPU assets.
        var shader = (Waylith.Rendering.Shader)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Waylith.Rendering.Shader));
        typeof(Waylith.Rendering.Shader).GetProperty("MaterialLayout")!.SetValue(shader,
            new MaterialLayout(slots, Array.Empty<MaterialTextureSlot>(), 32));
        var material = new Waylith.Rendering.Material(shader);
        material.RenderQueue = 4300;
        material.SetFloat(materialId, 23); material.SetFloat(overrideId, 24);
        GlobalShaderState.SetFloat(inherited, 1);
        MeshDrawSubmission.ClearFrameSubmissions();
        var sourceValues = MeshDrawSubmission.ActiveArena.Allocate(1, out var sourceRange);
        sourceValues[0] = DrawProperty.Float(overrideId, 35);
        MeshDrawCommand frozen = default;
        var transform = Matrix4x4.TRS(new Vector3(20, 0, -15), Quaternion.Euler(0, 90, 0), Vector3.one);
        var local = Matrix4x4.Translate(new Vector3(4, 2, 7));
        try
        {
            using var scope = new MapShaderState();
            GlobalShaderState.SetFloat(inherited, 12); GlobalShaderState.SetFloat(authored, 13);
            GlobalShaderState.SetFloat(materialId, 14); GlobalShaderState.SetFloat(overrideId, 15);
            GlobalShaderState.SetFloat(introduced, 99);
            var command = new MeshDrawCommand(null, material, sourceRange, Matrix4x4.ToNumerics(local), 2, 3, null, 0, 7);
            frozen = MapShaderState.Freeze(command, transform);
            throw new InvalidOperationException("Simulated mod draw failure");
        }
        catch (InvalidOperationException) { }
        Check(GlobalShaderState.TryGetFloat(inherited, out var restored) && restored == 1, "Original shader global restored after exception");
        Check(!GlobalShaderState.TryGetFloat(introduced, out _), "New global removed after exception");
        var values = MeshDrawSubmission.ActiveArena.GetProperties(frozen.PropertyRange).ToArray().ToDictionary(v => v.PropertyId);
        Check(values[inherited].FloatValue == 12, "Neighbor globals survive deferred submission");
        Check(values[missing].FloatValue == 0, "Absent globals freeze shader fallback instead of inheriting a later map's value");
        Check(!values.ContainsKey(authored), "Shader authored defaults take precedence over globals");
        Check(values[materialId].FloatValue == 23 && values[overrideId].FloatValue == 35, "Material and property block precedence preserved");
        Check(frozen.RenderQueueOverride == 4300 && frozen.PassId == 3 && frozen.Layer == 7 && frozen.SubmeshIndex == 2,
            "Native render queue, pass, layer and submesh preserved");
        Check(frozen.Matrix == Matrix4x4.ToNumerics(transform * local), "Native command rotates and translates in display space");

        int instanceTransforms = ShaderPropertyId.GetOrCreate("_InstanceTransforms");
        var instanceBuffer = new InstanceDataBuffer();
        var localInstances = new[] {
            Matrix4x4.ToNumerics(local),
            Matrix4x4.ToNumerics(Matrix4x4.TRS(new Vector3(-3, 5, 9), Quaternion.Euler(0, 35, 0), Vector3.one))
        };
        int sourceGeneration = instanceBuffer.Write(MemoryMarshal.AsBytes(localInstances.AsSpan()), 64, localInstances.Length);
        var auxiliaryBuffer = new InstanceDataBuffer();
        int auxiliaryGeneration = auxiliaryBuffer.Write(MemoryMarshal.AsBytes(new float[] { 17 }.AsSpan()), 4, 1);
        int auxiliaryId = ShaderPropertyId.GetOrCreate("_RefTestInstanceAuxiliary");
        var bindings = new[] {
            new InstanceStorageBinding(instanceTransforms, instanceBuffer, sourceGeneration),
            new InstanceStorageBinding(auxiliaryId, auxiliaryBuffer, auxiliaryGeneration)
        };
        var sourceCentre = new System.Numerics.Vector3(3, 0, 4);
        var instances = InstancedDrawInfo.Direct(localInstances.Length, bindings, sourceCentre);
        var instancedCommand = new MeshDrawCommand(null, material, sourceRange, System.Numerics.Matrix4x4.Identity,
            4, 5, instances, 0, 9);
        MeshDrawCommand frozenInstances = MapShaderState.Freeze(instancedCommand, transform);
        var frozenBindings = frozenInstances.Instancing!.StorageBindings;
        Check(frozenInstances.Instancing != instances && frozenInstances.Instancing.InstanceCount == localInstances.Length,
            "Dynamic instancing is rebuilt with its original count");
        Check(frozenBindings.Length == 2 && frozenBindings[1].PropertyId == auxiliaryId
            && ReferenceEquals(frozenBindings[1].Dynamic, auxiliaryBuffer)
            && frozenBindings[1].Generation == auxiliaryGeneration,
            "Non-transform instance storage is preserved");
        Check(ReferenceEquals(frozenBindings[0].Dynamic, instanceBuffer)
            && frozenBindings[0].Generation != sourceGeneration,
            "Display matrices use a new buffer generation without replacing the pooled buffer");
        var displayedInstances = MemoryMarshal.Cast<byte, System.Numerics.Matrix4x4>(
            instanceBuffer.GetBytes(frozenBindings[0].Generation));
        Check(displayedInstances.Length == localInstances.Length
            && displayedInstances[0] == Matrix4x4.ToNumerics(transform) * localInstances[0]
            && displayedInstances[1] == Matrix4x4.ToNumerics(transform) * localInstances[1],
            "Every dynamic instance matrix is transformed into display space");
        var originalInstances = MemoryMarshal.Cast<byte, System.Numerics.Matrix4x4>(
            instanceBuffer.GetBytes(sourceGeneration));
        Check(originalInstances[0] == localInstances[0] && originalInstances[1] == localInstances[1],
            "Source instance generation remains unchanged");
        Vector3 displayedCentre = transform.MultiplyPoint3x4(
            new Vector3(sourceCentre.X, sourceCentre.Y, sourceCentre.Z));
        Check(frozenInstances.Instancing.SortCentre == new System.Numerics.Vector3(
            displayedCentre.x, displayedCentre.y, displayedCentre.z),
            "Instance sort centre follows the display transform");
        Check(frozenInstances.PassId == 5 && frozenInstances.Layer == 9 && frozenInstances.SubmeshIndex == 4,
            "Instanced draw route is preserved");

        var ranges = new[] { new InstanceRange(0, 1), new InstanceRange(1, 1) };
        var ranged = InstancedDrawInfo.DirectRanges(ranges, bindings);
        var frozenRanges = MapShaderState.Freeze(new MeshDrawCommand(null, material, sourceRange,
            System.Numerics.Matrix4x4.Identity, 0, 0, ranged), transform).Instancing!;
        Check(ReferenceEquals(frozenRanges.Ranges, ranges) && frozenRanges.StorageBindings.Length == bindings.Length,
            "Direct instance ranges and bindings survive display transformation");
        var main = new MeshDrawCommand(null, material, sourceRange, frozen.Matrix, 2, 0, frozenInstances.Instancing, 4300, 7);
        var second = WaylithMapLayers.OrderNative(main, 2);
        var first = WaylithMapLayers.OrderNative(main, 1);
        Check(WaylithMapLayers.OrderNative(main, 0).Layer == 7
            && WaylithMapLayers.OrderNative(instancedCommand, 2).Layer == 9, "Default plans and auxiliary passes keep their route");
        Check(first.Layer != second.Layer && first.PassId == main.PassId && first.Matrix == main.Matrix
            && first.RenderQueueOverride == 4300 && first.SubmeshIndex == 2
            && first.Instancing == main.Instancing && first.PropertyRange.Equals(main.PropertyRange),
            "Ranking retains native geometry, material queue, instance bindings and frozen properties");
        int extras = WaylithMapLayers.Encode(MapDrawBackend.ObjectGroup(1, 1), false) | WaylithMapLayers.OrderedSurface;
        Check(WaylithMapLayers.BackgroundQueue(first.Layer, 2000) < WaylithMapLayers.BackgroundQueue(first.Layer, 4300)
            && WaylithMapLayers.BackgroundQueue(first.Layer, 4300) < WaylithMapLayers.BackgroundQueue(extras, 1)
            && WaylithMapLayers.BackgroundQueue(extras, 1) < WaylithMapLayers.BackgroundQueue(second.Layer, 0)
            && WaylithMapLayers.BackgroundQueue(second.Layer, 8191) < 0, "Object ranks enclose native queues and extras before the host");
        // Use the actual final-item postfix: queue slice membership and sort-key comparisons are independent in MapMain.
        var orderItem = HarmonyLib.AccessTools.Method(typeof(WaylithMapLayers).GetNestedType("OrderingPatch",
            System.Reflection.BindingFlags.NonPublic), "Postfix");
        FinalDrawItem Item(int layer, int queue, int submission)
        {
            var item = (FinalDrawItem)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(FinalDrawItem));
            HarmonyLib.AccessTools.Field(typeof(FinalDrawItem), "<Layer>k__BackingField").SetValue(item, layer);
            HarmonyLib.AccessTools.Field(typeof(FinalDrawItem), "<RenderQueue>k__BackingField").SetValue(item, queue);
            var key = DrawSortKey.Make(queue, queue > 2500, 0, 1, submission);
            HarmonyLib.AccessTools.Field(typeof(FinalDrawItem), "<SortKey>k__BackingField").SetValue(item, key);
            orderItem.Invoke(null, new object[] { item, submission });
            return item;
        }
        var expected = new[] { Item(first.Layer, 2000, 5), Item(first.Layer, 4300, 4), Item(extras, 1, 3),
            Item(second.Layer, 2000, 2), Item(0, 2000, 1), Item(WaylithMapLayers.Encode(1, true), 8190, 0) };
        Check(expected.Reverse().OrderBy(i => i.SortKey).SequenceEqual(expected)
            && expected[1].RenderQueue < expected[3].RenderQueue && expected[4].RenderQueue == 2000,
            "Final opaque/transparent/extra/host/foreground draws sort as complete objects even in reversed registration order");
        int Surface(int rank, int queue, bool light = false)
            => WaylithMapLayers.PhaseLayer(rank, MapLighting.Phase(queue, 3100, light));
        ShadowChecks.Run(Check, map, shader, Item);
        var surfacePlan = new MapRenderPlan(map, Matrix4x4.identity, plan.LocalView,
            new MapRenderOptions { Lighting = MapLightingMode.Continuous, BackgroundOrder = 1 });
        var edge = new Verse.CellRect(17, 34, 2, 3);
        Check(MapGroundClipper.SelectCells(edge, map, (_, _) => true) == null
            && MapGroundClipper.SelectCells(edge, map, (_, _) => false).Length == 0
            && MapGroundClipper.SelectCells(edge, map, (_, p) => p.x == 17 ? p.z == 36 : p.z == 34)
                .SequenceEqual(new[] { 2, 3 }), "Solid cells use the clipped column height and retain exact cell groups");
        var sites = new[] { new Vector2(10, 10), new Vector2(25.5f, 10) };
        var extent = new List<Vector2> { new(-100, -100), new(100, -100), new(100, 100), new(-100, 100) };
        var horizon = MapSurfaceLayout.Region(extent, sites, 0);
        var localRegion = MapSurfaceLayout.ClipToMap(horizon, map.Size);
        surfacePlan.SetSurface((_, _) => true, horizon, localRegion);
        Check(surfacePlan.FootprintFor(null) == null && plan.FootprintFor(null) == footprint,
            "Supplying a mask and regions does not select a layer or change legacy clipping");
        surfacePlan.ClipEnvironment = (true, null);
        Check(Math.Abs(surfacePlan.FootprintFor(null).Max(p => p.x) - 17.75f) < .001f
            && localRegion.Max(p => p.y) == 20 && horizon.Max(p => p.y) > 20,
            "The caller can reuse a fractional bisector with different bounds");
        surfacePlan.ClipEnvironment = default;
        var snowStyle = new MapLayerRenderOptions { ClipToTerrain = true, TexturePeriod = 64 };
        var sandStyle = new MapLayerRenderOptions { ClipToTerrain = true };
        (Verse.Section, Verse.SectionLayer_Snow, Verse.LayerSubMesh) SnowSectionAt(int x, int z)
        {
            var section = (Verse.Section)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Verse.Section));
            HarmonyLib.AccessTools.Field(typeof(Verse.Section), "map").SetValue(section, map);
            section.botLeft = new Verse.IntVec3(x, 0, z);
            var layer = (Verse.SectionLayer_Snow)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Verse.SectionLayer_Snow));
            HarmonyLib.AccessTools.Field(typeof(Verse.SectionLayer), "section").SetValue(layer, section);
            var subMesh = new Verse.LayerSubMesh(new UnityEngine.Mesh(), null);
            layer.subMeshes = new() { subMesh };
            Verse.SectionLayerGeometryMaker_Solid.MakeBaseGeometry(section, subMesh, Verse.AltitudeLayer.Terrain);
            return (section, layer, subMesh);
        }
        var (snowSection, snow, solid) = SnowSectionAt(17, 17);
        var ground = new MapGroundClipper();
        var snowProbe = surfacePlan.SnowProbe = new SnowMeshProbe();
        string ReadSnowWindow()
        {
            var report = new System.Text.StringBuilder();
            snowProbe.AppendAndReset(report);
            return report.ToString();
        }
        var groundMatrix = System.Numerics.Matrix4x4.Identity;
        int sampled = 0;
        bool MiddleColumn(Verse.Map _, Verse.IntVec3 p) { sampled++; return p.x == 18; }
        surfacePlan.SetSurface(MiddleColumn, null, null);
        var filtered = ground.Clip(surfacePlan, snow, solid.mesh.EngineMesh, ref groundMatrix, snowStyle);
        Check(filtered != solid.mesh.EngineMesh && filtered.CpuStorage.IndexCount == 72
            && solid.mesh.EngineMesh.CpuStorage.IndexCount == 216 && sampled == 9,
            "Original Solid geometry filters a 3x3 edge section without modifying the source");
        int indexWidth = filtered.CpuStorage.IndexFormat == MeshIndexFormat.UInt16 ? 2 : 4;
        Check(filtered.CpuStorage.GetIndexBuffer().AsSpan().SequenceEqual(
            solid.mesh.EngineMesh.CpuStorage.GetIndexBuffer().AsSpan().Slice(72 * indexWidth, 72 * indexWidth)),
            "Only the middle column's triangle groups survive, in original order");
        Check(ground.Clip(surfacePlan, snow, solid.mesh.EngineMesh, ref groundMatrix, snowStyle) == filtered, "Unchanged ground mesh reused");
        solid.Clear(Verse.MeshParts.Colors);
        solid.colors.AddRange(Enumerable.Repeat(new Color32(1, 2, 3, 4), solid.verts.Count));
        solid.FinalizeMesh(Verse.MeshParts.Colors);
        var recolored = ground.Clip(surfacePlan, snow, solid.mesh.EngineMesh, ref groundMatrix, snowStyle);
        Check(recolored != filtered && recolored.CpuStorage.IndexCount == 72 && sampled == 9,
            "Adding a missing color channel changes the layout and rebuilds the copy");
        void SetSnowColors(byte seed)
        {
            solid.Clear(Verse.MeshParts.Colors);
            for (int i = 0; i < solid.verts.Count; i++)
                solid.colors.Add(new Color32((byte)(i + seed), (byte)(seed + 1), 17, (byte)(255 - i)));
            solid.FinalizeMesh(Verse.MeshParts.Colors);
        }
        void CheckColorUpdate(MapRenderPlan owner, Waylith.Graphics.Meshes.Mesh cached,
            System.Numerics.Matrix4x4 expectedMatrix, byte seed)
        {
            var storage = cached.CpuStorage;
            var version = cached.Version;
            var before = storage.GetVertexStream(0).AsSpan().ToArray();
            var indices = storage.GetIndexBuffer().AsSpan().ToArray();
            var bounds = storage.Bounds;
            SetSnowColors(seed);
            var source = solid.mesh.EngineMesh;
            var sourceVersion = source.Version;
            var originalBytes = source.CpuStorage.GetVertexStream(0).AsSpan().ToArray();
            var matrix = System.Numerics.Matrix4x4.Identity;
            var updated = ground.Clip(owner, snow, source, ref matrix, snowStyle);
            Check(updated == cached && updated.CpuStorage == storage && updated.Version == version + 1
                && matrix == expectedMatrix && storage.Bounds.Equals(bounds)
                && storage.GetIndexBuffer().AsSpan().SequenceEqual(indices),
                "Color changes reuse the mesh, CPU storage, clipped indices, bounds and compensation");
            Check(source.Version == sourceVersion && source.CpuStorage.GetVertexStream(0).AsSpan().SequenceEqual(originalBytes),
                "Color refresh never writes the original mesh");
            int stride = storage.Layout.GetStreamStride(0);
            storage.Layout.TryGetAttribute(VertexAttributeSemantic.Color, out var color);
            for (int offset = color.OffsetBytes; offset < before.Length; offset += stride)
                originalBytes.AsSpan(offset, 4).CopyTo(before.AsSpan(offset, 4));
            Check(storage.GetVertexStream(0).AsSpan().SequenceEqual(before),
                "Every color byte comes from the new source and every other byte stays intact");
            matrix = System.Numerics.Matrix4x4.Identity;
            Check(ground.Clip(owner, snow, source, ref matrix, snowStyle) == cached && cached.Version == version + 1
                && matrix == expectedMatrix, "A repeated submission uses the refreshed version without a second upload");
        }
        CheckColorUpdate(surfacePlan, recolored, System.Numerics.Matrix4x4.Identity, 19);
        // Rotate and translate a real Solid mesh. Reuse it when the neighbor becomes host.
        var pose = Matrix4x4.TRS(new Vector3(15.5f, 0, -7.25f), Quaternion.Euler(0, 30, 0), Vector3.one);
        var moved = new MapRenderPlan(map, pose, plan.LocalView) { SnowProbe = snowProbe };
        moved.SetSurface(MiddleColumn, null, null);
        snowStyle.TextureTransform = pose;
        var original = solid.mesh.EngineMesh;
        var baked = ground.Clip(moved, snow, original, ref groundMatrix, snowStyle);
        string firstWindow = ReadSnowWindow();
        Check(firstWindow.Contains("REFSnowClip: calls=6 ") && firstWindow.Contains("REFSnowClone: calls=3 ")
            && firstWindow.Contains("REFSnowColorUpdate: calls=1 ")
            && firstWindow.Contains("hits=2 misses=4 hitRate=33.33% bypass=0 cold=1 sourceChanged=0 versionChanged=2 phaseChanged=1"),
            "Version misses include one layout rebuild and one in-place color update");
        Check(System.Text.RegularExpressions.Regex.IsMatch(firstWindow,
            @"REFSnowClone: [^\r\n]*managedBytes=[1-9]\d* nativeBufferBytes=[1-9]\d*"),
            "Mesh clones report managed allocation and native buffer capacity separately");
        var firstPoint = MeshArrays.GetPositions(baked.CpuStorage)[0];
        var expectedPoint = pose.MultiplyPoint3x4(solid.verts[0]);
        Check(baked != original && baked.CpuStorage.IndexCount == 72
            && Math.Abs(firstPoint.X - expectedPoint.x) < .0001f && Math.Abs(firstPoint.Z - expectedPoint.z) < .0001f
            && firstPoint.Y == expectedPoint.y && MeshArrays.GetPositions(original.CpuStorage)[0].X == 17,
            "Partial ground copies change object XZ only and leave source vertices intact");
        var reverse = groundMatrix;
        Check(reverse == Matrix4x4.ToNumerics(pose.inverse), "Draw cancels the baked transform before display");
        CheckColorUpdate(moved, baked, reverse, 51);
        // Use the same 3x3 Solid mesh as vanilla fog. Its XZ are texture coordinates before the draw matrix.
        var fog = (Verse.SectionLayer_FogOfWar)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Verse.SectionLayer_FogOfWar));
        fog.subMeshes = new() { solid };
        var fogDraw = new MeshDrawCommand(original, null, default, System.Numerics.Matrix4x4.Identity, 0, 3, null, 3175, 7);
        var rendering = new MapRenderService();
        MapLighting.Layer = fog;
        try
        {
            Check(rendering.Clip(fogDraw, surfacePlan).Mesh == original, "No implicit fog clipping or phase");
            var fogStyle = new MapLayerRenderOptions { TextureTransform = pose, TexturePeriod = 64 };
            var otherStyle = new MapLayerRenderOptions { Footprint = localRegion };
            surfacePlan.LayerOptions = layer => layer == fog ? fogStyle : layer == snow ? otherStyle : null;
            var whole = rendering.Clip(fogDraw, surfacePlan);
            Check(whole.Mesh != original && whole.Mesh.CpuStorage.IndexCount == original.CpuStorage.IndexCount
                && whole.Matrix == reverse && MeshArrays.GetPositions(whole.Mesh.CpuStorage)[0] == firstPoint,
                "Phase alone keeps every cell and uses the same compensation as snow");
            MapLighting.Layer = snow;
            var otherDraw = rendering.Clip(fogDraw, surfacePlan);
            MapLighting.Layer = fog;
            Check(otherDraw.Matrix.IsIdentity && otherDraw.Mesh != original && otherDraw.Mesh != whole.Mesh
                && rendering.Clip(fogDraw, surfacePlan).Mesh == whole.Mesh,
                "Layer-specific clipping of a shared mesh leaves the first submission alive");
            fogStyle = new MapLayerRenderOptions { Footprint = localRegion };
            var cropped = rendering.Clip(fogDraw, surfacePlan);
            Check(cropped.Mesh != original && cropped.Matrix.IsIdentity
                && Math.Abs(cropped.Mesh.Bounds.Max.X - 17.75f) < .0001f, "Polygon alone keeps local coordinates");
            var shift = Matrix4x4.Translate(new Vector3(-15.5f, 0, 0));
            fogStyle = new MapLayerRenderOptions { Footprint = localRegion, TextureTransform = shift };
            var result = rendering.Clip(fogDraw, surfacePlan);
            Check(Math.Abs(result.Mesh.Bounds.Min.X - 1.5f) < .0001f && Math.Abs(result.Mesh.Bounds.Max.X - 2.25f) < .0001f
                && result.Matrix == Matrix4x4.ToNumerics(shift.inverse) && result.RenderQueueOverride == 3175 && result.Layer == 7
                && rendering.Clip(fogDraw, surfacePlan).Mesh == result.Mesh && MeshArrays.GetPositions(original.CpuStorage)[0].X == 17,
                "Clip before baking, preserve the source and reuse the compensated mesh");
            fogStyle = new MapLayerRenderOptions { Footprint = localRegion, TextureTransform = pose };
            Check(rendering.Clip(fogDraw, surfacePlan).Matrix == reverse, "Changing only phase invalidates the cached copy");
            surfacePlan.OverlaysPreclipped = true;
            Check(rendering.Clip(fogDraw, surfacePlan).Mesh == original, "Preclipped draws opt out");
        }
        finally
        {
            surfacePlan.OverlaysPreclipped = false;
            surfacePlan.LayerOptions = null;
            MapLighting.Layer = null;
            rendering.Forget(map);
        }
        var refreshWindow = ReadSnowWindow();
        Check(refreshWindow.Contains("REFSnowColorUpdate: calls=1 ") && refreshWindow.Contains("REFSnowClone: calls=0 ")
            && refreshWindow.Contains("nativeBufferBytes=0"), "A baked snow color update needs no clone");
        for (int pass = 0; pass < 8; pass++)
        {
            groundMatrix = System.Numerics.Matrix4x4.Identity;
            Check(ground.Clip(surfacePlan, snow, original, ref groundMatrix, snowStyle) == baked && groundMatrix == reverse,
                $"Explicit texture space remains independent of the view transform on pass {pass}");
        }
        moved.SetSurface((_, _) => true, null, null);
        sandStyle.TextureTransform = pose;
        var sand = (Verse.SectionLayer_Sand)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Verse.SectionLayer_Sand));
        HarmonyLib.AccessTools.Field(typeof(Verse.SectionLayer), "section").SetValue(sand, snowSection);
        sand.subMeshes = new() { solid };
        groundMatrix = System.Numerics.Matrix4x4.Identity;
        var full = ground.Clip(moved, sand, original, ref groundMatrix, sandStyle);
        Check(full != original && full.CpuStorage.IndexCount == 216 && groundMatrix == reverse,
            "Full sand sections bake without changing topology");
        snowStyle.TextureTransform = Matrix4x4.identity;
        surfacePlan.SetSurface((_, _) => true, null, null);
        groundMatrix = System.Numerics.Matrix4x4.Identity;
        Check(ground.Clip(surfacePlan, snow, original, ref groundMatrix, snowStyle) == original && groundMatrix.IsIdentity,
            "Identity phase restores original full-section mesh and matrix");
        string reuseWindow = ReadSnowWindow();
        Check(reuseWindow.Contains("REFSnowClip: calls=9 ") && reuseWindow.Contains("REFSnowClone: calls=0 ")
            && reuseWindow.Contains("nativeBufferBytes=0") && reuseWindow.Contains("hits=8 misses=0 hitRate=100.00% bypass=1"),
            "A new window excludes sand and counts unmodified snow outside the cache hit rate");
        Check(ReadSnowWindow().Contains("hits=0 misses=0 hitRate=n/a bypass=0"),
            "Empty windows do not carry forward cache samples");
        ground.Trim(map);
        var periodic = new MapRenderPlan(map, Matrix4x4.Translate(new Vector3(64, 0, -128)), plan.LocalView);
        periodic.SetSurface((_, _) => true, null, null);
        snowStyle.TextureTransform = periodic.Transform.Matrix;
        Check(ground.Clip(periodic, snow, original, ref groundMatrix, snowStyle) == original && groundMatrix.IsIdentity,
            "Whole Snow texture periods need no copy");
        snowStyle.TextureTransform = Matrix4x4.identity;
        surfacePlan.SetSurface(MiddleColumn, null, null);
        ground.Trim(map);
        solid.tris[0] = 9;
        Check(ground.Clip(surfacePlan, snow, solid.mesh.EngineMesh, ref groundMatrix, snowStyle) == solid.mesh.EngineMesh && sampled == 18,
            "Map removal expires cell selection and unknown topology passes through");
        ground.Trim(clear: true);
        solid.mesh.EngineMesh.Dispose();

        // A full 17x17 section on a translated/rotated neighbor still needs its baked XZ.
        // Keep the same section size and bounds when changing geometry to exercise the guards.
        (_, snow, solid) = SnowSectionAt(0, 0);
        SetSnowColors(3);
        snowStyle.TextureTransform = pose;
        var largeSource = solid.mesh.EngineMesh;
        Waylith.Graphics.Meshes.Mesh SubmitSnow()
        {
            var matrix = System.Numerics.Matrix4x4.Identity;
            return ground.Clip(moved, snow, largeSource, ref matrix, snowStyle);
        }
        var large = SubmitSnow();
        Check(large != largeSource && large.VertexCount == 17 * 17 * 9 && large.IndexCount == 17 * 17 * 24,
            "Full transformed snow retains every triangle");
        ReadSnowWindow();
        CheckColorUpdate(moved, large, reverse, 72);
        long sameColorsVersion = large.Version;
        SetSnowColors(72);
        Check(SubmitSnow() == large && large.Version == sameColorsVersion,
            "An identical color rewrite consumes the source version without requesting another upload");
        Check(SubmitSnow() == large && ReadSnowWindow().Contains("REFSnowColorUpdate: calls=2 "),
            "The next submission hits after a redundant source update");
        solid.verts[1] += new Vector3(.125f, 0, 0);
        solid.mesh.SetVertices(solid.verts);
        var displaced = SubmitSnow();
        Check(displaced != large && displaced != largeSource,
            "A vertex moved inside the same bounds requires fresh geometry");
        solid.verts[1] -= new Vector3(.125f, 0, 0);
        solid.mesh.SetVertices(solid.verts);
        var restoredSnow = SubmitSnow();
        (solid.tris[0], solid.tris[1]) = (solid.tris[1], solid.tris[0]);
        solid.mesh.SetTriangles(solid.tris, 0);
        var rewound = SubmitSnow();
        Check(rewound != restoredSnow && rewound != largeSource && rewound.CpuStorage.GetIndexBuffer().AsSpan()
            .SequenceEqual(largeSource.CpuStorage.GetIndexBuffer().AsSpan()),
            "Equal index counts do not conceal a triangle winding change");
        ground.Trim(clear: true);
        largeSource.Dispose();

        var tint = new MeshDrawCommand(null, material, sourceRange, frozen.Matrix, 2, 0, null, 3099, 7);
        var late = WaylithMapLayers.OrderPhased(main, surfacePlan, 3100, null);
        MapLighting.Layer = (Verse.SectionLayer_LightingOverlay)System.Runtime.CompilerServices.RuntimeHelpers
            .GetUninitializedObject(typeof(Verse.SectionLayer_LightingOverlay));
        var lightSection = WaylithMapLayers.OrderPhased(tint, surfacePlan, 3100, null);
        Check(surfacePlan.CurrentLayer == null && surfacePlan.FootprintFor(null) == null,
            "Lighting order alone does not opt into polygon clipping");
        MapLighting.Layer = null;
        Check(late.Layer == Surface(1, 4300) && late.Instancing == main.Instancing
            && lightSection.Layer == Surface(1, 3100)
            && WaylithMapLayers.OrderPhased(instancedCommand, surfacePlan, 3100, null).Layer == instancedCommand.Layer,
            "Effective queue, explicit section, instancing and auxiliary pass survive phased routing");
        var stages = new[] {
            Item(Surface(1, 3098), 3098, 6), Item(Surface(0, 2000), 2000, 5),
            Item(Surface(1, 3099, true), 3099, 4), Item(Surface(1, 3100), 3100, 3),
            Item(Surface(0, 3100), 3100, 2), Item(Surface(1, 4200), 4200, 1),
            Item(Surface(0, 3200), 3200, 0)
        };
        Check(stages.Reverse().OrderBy(i => i.SortKey).SequenceEqual(stages)
            && stages.Reverse().OrderBy(i => i.RenderQueue).SequenceEqual(stages),
            "All surfaces precede tint and light, then post-light effects, in both sort paths");
        Check(WaylithMapLayers.DepthGroup(stages[0].Layer) != 0
            && stages.Skip(1).All(i => WaylithMapLayers.DepthGroup(i.Layer) == 0),
            "Keep host depth through lighting and late effects");
        var grab = (SceneGrabPoint)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SceneGrabPoint));
        typeof(SceneGrabPoint).GetProperty("Queue")!.SetValue(grab, 3000);
        Check(WaylithMapLayers.OrderPhased(new MeshDrawCommand(null, material, sourceRange,
            frozen.Matrix, 2, 0, null, 2800, 7), plan, 2999, grab).Layer == Surface(plan.BackgroundOrder, 4300),
            "A grab above the light queue promotes a draw into the late stage");
        List<SceneGrabPoint> grabs = new() { grab };
        WaylithMapLayers.CollectOrderedGrab(second.Layer, grab, ref grabs);
        WaylithMapLayers.CollectOrderedGrab(first.Layer, grab, ref grabs);
        WaylithMapLayers.CollectOrderedGrab(second.Layer, grab, ref grabs);
        Check(grabs.Count == 3 && grabs[2].Queue < grabs[1].Queue && grabs[1].Queue < grab.Queue
            && grabs[2].Queue == WaylithMapLayers.BackgroundQueue(first.Layer, 3000)
            && WaylithMapLayers.GrabSource(grabs[1]) == grab && WaylithMapLayers.GrabSource(grab) == grab,
            "Each map schedules its own grab at the material boundary and writes the shader's original target");
        WaylithMapLayers.CollectOrderedGrab(stages[0].Layer, grab, ref grabs);
        WaylithMapLayers.CollectOrderedGrab(stages[5].Layer, grab, ref grabs);
        Check(grabs.Count == 5 && grabs[3].Queue < stages[0].RenderQueue
            && grabs[4].Queue > stages[4].RenderQueue && grabs[4].Queue < stages[5].RenderQueue
            && WaylithMapLayers.GrabSource(grabs[4]) == grab, "Separate scene grabs follow the consuming stage");
        material.SetFloat(materialId, 100);
        Check(values[materialId].FloatValue == 23, "Later shared material writes do not change submitted neighbor values");
        MeshDrawSubmission.ClearFrameSubmissions();
        Console.WriteLine($"{checks} native rendering isolation/ordering/overlay geometry checks passed; no GPU or game started.");
    }
}
