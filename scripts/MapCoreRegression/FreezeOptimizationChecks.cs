using RimExodus.Maps;
using System.Runtime.InteropServices;
using Waylith.Rendering;
using NMatrix = System.Numerics.Matrix4x4;
using NVector4 = System.Numerics.Vector4;
using UMatrix4x4 = UnityEngine.Matrix4x4;
using UQuaternion = UnityEngine.Quaternion;
using UVector3 = UnityEngine.Vector3;
using WMaterial = Waylith.Rendering.Material;

internal static class FreezeOptimizationChecks
{
    private sealed class TestTexture : Texture
    {
        public override int width { get; set; } = 1;
        public override int height { get; set; } = 1;
    }

    internal static void Run()
    {
        int checks = 0;
        void Check(bool value, string message) { checks++; if (!value) throw new Exception(message); }

        var restore = new MapShaderState();
        try
        {
            var ids = new[] { "FloatGlobal", "FloatAuthored", "VectorGlobal", "MatrixGlobal", "FloatMaterial",
                "FloatOnlyMaterial", "FloatMissing", "TextureGlobal", "TextureMaterial", "TextureMissing",
                "TextureCommand" }.Select(n => ShaderPropertyId.GetOrCreate("_RefFreezeOpt" + n)).ToArray();
            int floatGlobal = ids[0], floatAuthored = ids[1], vectorGlobal = ids[2], matrixGlobal = ids[3],
                floatMaterial = ids[4], floatOnlyMaterial = ids[5], floatMissing = ids[6],
                textureGlobal = ids[7], textureMaterial = ids[8], textureMissing = ids[9], textureCommand = ids[10];
            var uniforms = new[] {
                new MaterialUniformSlot(0, MaterialUniformType.Float, "floatGlobal", floatGlobal, default, -1),
                new MaterialUniformSlot(4, MaterialUniformType.Float, "floatAuthored", floatAuthored, MaterialUniformValue.FromFloat(3), -1,
                    HasAuthoredDefault: true),
                new MaterialUniformSlot(16, MaterialUniformType.Vector4, "vectorGlobal", vectorGlobal, default, -1),
                new MaterialUniformSlot(32, MaterialUniformType.Matrix4x4, "matrixGlobal", matrixGlobal, default, -1),
                new MaterialUniformSlot(96, MaterialUniformType.Float, "floatMaterial", floatMaterial, default, -1),
                new MaterialUniformSlot(100, MaterialUniformType.Float, "floatMissing", floatMissing, MaterialUniformValue.FromFloat(-7.25f), -1)
            };
            var textures = new[] {
                new MaterialTextureSlot(0, 1, "textureGlobal", textureGlobal, Kind: MaterialTextureKind.Combined),
                new MaterialTextureSlot(1, 2, "textureMaterial", textureMaterial, Kind: MaterialTextureKind.Combined),
                new MaterialTextureSlot(2, 3, "textureMissing", textureMissing, Kind: MaterialTextureKind.Combined),
                new MaterialTextureSlot(3, 4, "sampler", ShaderPropertyId.GetOrCreate("_RefFreezeOptSampler"), Kind: MaterialTextureKind.Sampler)
            };
            var material = NewMaterial(uniforms, textures);
            material.RenderQueue = 4300;
            int otherFloat = ShaderPropertyId.GetOrCreate("_RefFreezeOptOtherFloat");
            var otherMaterial = NewMaterial(new[] {
                new MaterialUniformSlot(0, MaterialUniformType.Float, "otherFloat", otherFloat, default, -1)
            }, Array.Empty<MaterialTextureSlot>());
            otherMaterial.SetFloat(otherFloat, 5.75f);
            GlobalShaderState.SetFloat(floatGlobal, 12.5f);
            GlobalShaderState.SetFloat(floatAuthored, 13f);
            GlobalShaderState.SetVector(vectorGlobal, new NVector4(1, 2, 3, 4));
            var globalMatrix = NMatrix.CreateTranslation(5, 6, 7);
            GlobalShaderState.SetMatrix(matrixGlobal, globalMatrix);
            var globalTexture = new TestTexture();
            var materialTexture = new TestTexture();
            var commandTexture = new TestTexture();
            var commandTextureWin = new TestTexture();
            GlobalShaderState.SetTexture(textureGlobal, globalTexture);
            GlobalShaderState.SetTexture(textureMaterial, globalTexture);
            material.SetFloat(floatGlobal, 23f);
            material.SetFloat(floatMaterial, 23f);
            material.SetFloat(floatOnlyMaterial, 33f);
            material.SetTexture(textureMaterial, materialTexture);

            var transform = UMatrix4x4.TRS(new UVector3(20, 0, -15), UQuaternion.Euler(0, 90, 0), UVector3.one);
            MeshDrawCommand Command(NMatrix matrix, int submesh, byte pass, int layer, int queue = 0) =>
                new MeshDrawCommand(null, material, default, matrix, submesh, pass, null, queue, layer);

            // Original command properties, including duplicate ids and overriding material/global values.
            var firstFrame = MeshDrawSubmission.ActiveArena;
            var overrideSpan = firstFrame.Allocate(6, out var overrideRange);
            overrideSpan[0] = DrawProperty.Float(floatGlobal, 35f);
            overrideSpan[1] = DrawProperty.Float(floatOnlyMaterial, 36f);
            overrideSpan[2] = DrawProperty.Vector(vectorGlobal, new NVector4(8, 9, 10, 11));
            overrideSpan[3] = DrawProperty.Vector(vectorGlobal, new NVector4(84, 99, 100, 111));
            overrideSpan[4] = DrawProperty.Texture(textureGlobal, commandTexture);
            overrideSpan[5] = DrawProperty.Texture(textureGlobal, commandTextureWin);
            var withOverrides = new MeshDrawCommand(null, material, overrideRange, NMatrix.Identity, 3, 4, null, 4500, 8);

            var uncached1 = MapShaderState.Freeze(Command(NMatrix.Identity, 2, 3, 7), transform);
            CheckSame(uncached1, LegacyFreeze(Command(NMatrix.Identity, 2, 3, 7), transform), Check, "Scratch freeze matches original scalar/material/global precedence");
            var uncached2 = MapShaderState.Freeze(withOverrides, transform);
            CheckSame(uncached2, LegacyFreeze(withOverrides, transform), Check, "Scratch freeze preserves duplicate command last-wins, texture and matrix/vector overrides");
            var afterScratch = MapShaderState.Freeze(Command(NMatrix.Identity, 2, 3, 7), transform);
            CheckSame(afterScratch, LegacyFreeze(Command(NMatrix.Identity, 2, 3, 7), transform), Check, "Reused scratch does not leak prior command properties");
            var otherCommand = new MeshDrawCommand(null, otherMaterial, default, NMatrix.Identity, 0, 0, null, 0, 0);
            var otherFrozen = MapShaderState.Freeze(otherCommand, transform);
            CheckSame(otherFrozen, LegacyFreeze(otherCommand, transform), Check, "Smaller second material matches original after larger material used scratch");
            Check(Contains(otherFrozen, otherFloat) && GetValue(otherFrozen, otherFloat).FloatValue == 5.75f
                && !Contains(otherFrozen, floatGlobal) && !Contains(otherFrozen, floatMaterial),
                "Scratch carries no keys from the previous material");
            Check(GetValue(uncached1, floatMissing).FloatValue == -7.25f && !Contains(uncached1, floatAuthored), "Missing global freezes shader default and authored default stays untouched");
            Check(GetValue(uncached1, floatGlobal).FloatValue == 23f, "Material property shadows global in scratch result");
            Check(GetValue(uncached2, floatGlobal).FloatValue == 35f && GetValue(uncached2, floatOnlyMaterial).FloatValue == 36f,
                "Command property overrides material in scratch result");
            Check(GetValue(uncached2, vectorGlobal).VectorValue == new NVector4(84, 99, 100, 111), "Duplicate command ids use the last value");
            Check(ReferenceEquals(GetValue(uncached1, textureGlobal).ReferenceValue, globalTexture)
                && ReferenceEquals(GetValue(uncached1, textureMaterial).ReferenceValue, materialTexture)
                && GetValue(uncached1, textureMissing).ReferenceValue == null, "Texture slots retain global/material/null precedence");
            Check(ReferenceEquals(GetValue(uncached2, textureGlobal).ReferenceValue, commandTextureWin), "Command texture override wins");
            Check(uncached1.SubmeshIndex == 2 && uncached1.PassId == 3 && uncached1.Layer == 7 && uncached1.RenderQueueOverride == 4300,
                "Freeze preserves submesh/pass/layer and material queue");
            Check(uncached2.RenderQueueOverride == 4500 && uncached2.Matrix == UMatrix4x4.ToNumerics(transform) * NMatrix.Identity,
                "Freeze preserves queue override and display transform");
            Check(Contains(uncached1, floatOnlyMaterial), "Non-layout material properties remain in frozen payload");

            var cache = new MapShaderState.FreezeCache();
            var plain = Command(NMatrix.Identity, 2, 3, 7);
            var hit1 = MapShaderState.Freeze(plain, transform, cache);
            var range1 = hit1.PropertyRange;
            var range1Payload = Snapshot(hit1);
            CheckSame(hit1, LegacyFreeze(plain, transform), Check, "Cache miss matches original algorithm");
            Check(cache.Calls == 1 && cache.TemplateBuilds == 1 && cache.TemplateHits == 0, "First material use builds template");
            var moved = Command(NMatrix.CreateTranslation(1, 2, 3), 2, 3, 7);
            var hit2 = MapShaderState.Freeze(moved, transform, cache);
            Check(!hit2.PropertyRange.Equals(range1) && hit2.PropertyRange.Start >= range1.Start + range1.Count,
                "Second empty-range command of same material allocates a fresh arena range");
            CheckSame(hit2, LegacyFreeze(moved, transform), Check, "Template-hit frozen range remains equivalent with different local matrix");
            Check(cache.Calls == 2 && cache.TemplateHits == 1 && cache.EmptyHits == 1 && cache.TemplateBuilds == 1,
                "Same material/global version hits template without rebuild");
            Check(SamePayload(range1Payload, Snapshot(hit2)) && SamePayload(range1Payload, Snapshot(hit1)),
                "Second hit writes its own range and leaves the prior range unchanged");

            var merged = MapShaderState.Freeze(withOverrides, transform, cache);
            CheckSame(merged, LegacyFreeze(withOverrides, transform), Check, "Template hit with command overrides merges correctly");
            Check(!merged.PropertyRange.Equals(range1) && !merged.PropertyRange.Equals(hit2.PropertyRange)
                && cache.MergeHits == 1 && cache.TemplateBuilds == 1, "Override command allocates its own fresh range and records merge hit");
            Check(SamePayload(range1Payload, Snapshot(hit1)), "Merging command overrides does not mutate any previous range");
            var cleanAfterMerge = MapShaderState.Freeze(plain, transform, cache);
            CheckSame(cleanAfterMerge, LegacyFreeze(plain, transform), Check, "Clean command after merged hit stays clean");
            Check(!cleanAfterMerge.PropertyRange.Equals(merged.PropertyRange) && !cleanAfterMerge.PropertyRange.Equals(range1)
                && SamePayload(range1Payload, Snapshot(cleanAfterMerge)), "Merged overrides never leak into template or a later range");
            Check(cache.EmptyHits == 2 && cache.MergeHits == 1 && cache.TemplateHits == 3 && cache.Calls == 4,
                "Template hit counters distinguish empty and merged reuse");

            // B1 regression: clear reuses the same backing array; regrow past the old range end and fill it
            // with unrelated properties. A cached template must still materialize a fresh correct range.
            MeshDrawSubmission.ClearFrameSubmissions();
            int oldEnd = range1.Start + range1.Count;
            var garbage = MeshDrawSubmission.ActiveArena.Allocate(oldEnd + 16, out _);
            for (int i = 0; i < garbage.Length; i++) garbage[i] = DrawProperty.Int(0x7F000000 + i, i + 1);
            var afterRegrow = MapShaderState.Freeze(plain, transform, cache);
            Check(!afterRegrow.PropertyRange.Equals(range1) && afterRegrow.PropertyRange.Start >= garbage.Length,
                "Template hit after clear/regrow does not return the overwritten old range");
            CheckSame(afterRegrow, LegacyFreeze(plain, transform), Check, "Template hit after clear/regrow materializes a fresh valid range");
            var resetRangePayload = Snapshot(afterRegrow);
            Check(resetRangePayload.Count == range1Payload.Count && resetRangePayload.Values.All(v => v.Type != DrawPropertyType.Int)
                && cache.TemplateHits == 4 && cache.EmptyHits == 3 && cache.TemplateBuilds == 1,
                "Overwritten garbage is not observed and material template is still reused");
            var afterRegrowAgain = MapShaderState.Freeze(plain, transform, cache);
            Check(!afterRegrowAgain.PropertyRange.Equals(afterRegrow.PropertyRange) && SamePayload(resetRangePayload, Snapshot(afterRegrowAgain)),
                "A second post-regrow hit allocates another fresh range without changing the first");

            // Material version changes must rebuild; old frozen arena slice must be immutable.
            material.SetFloat(floatMaterial, 51.25f);
            var materialChanged = MapShaderState.Freeze(plain, transform, cache);
            CheckSame(materialChanged, LegacyFreeze(plain, transform), Check, "Material version change rebuilds template with new value");
            Check(GetValue(materialChanged, floatMaterial).FloatValue == 51.25f && cache.TemplateBuilds == 2 && cache.TemplateHits == 5,
                "Material Version change is a cache miss");
            Check(SamePayload(resetRangePayload, Snapshot(afterRegrow)), "Old arena range survives later template rebuild unchanged");
            GlobalShaderState.SetFloat(floatGlobal, 77.5f);
            var globalChanged = MapShaderState.Freeze(plain, transform, cache);
            CheckSame(globalChanged, LegacyFreeze(plain, transform), Check, "Global value change rebuilds template");
            Check(GetValue(globalChanged, floatGlobal).FloatValue == 23f && cache.TemplateBuilds == 3,
                "Material shadow still wins after global version change and cache misses");

            // Registration change: a previously absent global texture becomes present.
            GlobalShaderState.SetTexture(textureMissing, commandTexture);
            var registrationChanged = MapShaderState.Freeze(plain, transform, cache);
            CheckSame(registrationChanged, LegacyFreeze(plain, transform), Check, "Newly registered global texture invalidates template");
            Check(ReferenceEquals(GetValue(registrationChanged, textureMissing).ReferenceValue, commandTexture) && cache.TemplateBuilds == 4,
                "Registration change rebuilds and uses newly registered texture");

            // A separate MapRenderScope owns a separate cache; Reset drops entries and counters.
            var otherScope = new MapShaderState.FreezeCache();
            var otherScopeHit = MapShaderState.Freeze(plain, transform, otherScope);
            CheckSame(otherScopeHit, LegacyFreeze(plain, transform), Check, "Separate scope starts without another scope's entries");
            Check(otherScope.Calls == 1 && otherScope.TemplateBuilds == 1 && otherScope.TemplateHits == 0, "Separate scope cache counters are independent");
            var multiCache = new MapShaderState.FreezeCache();
            var multiA = MapShaderState.Freeze(plain, transform, multiCache);
            var multiB = MapShaderState.Freeze(otherCommand, transform, multiCache);
            var multiLocal = Command(NMatrix.CreateTranslation(9, 0, 0), 2, 3, 7);
            var multiA2 = MapShaderState.Freeze(multiLocal, transform, multiCache);
            CheckSame(multiA, LegacyFreeze(plain, transform), Check, "Multi-material cache keeps first material payload");
            CheckSame(multiB, LegacyFreeze(otherCommand, transform), Check, "Second material in same scope cache stays isolated");
            CheckSame(multiA2, LegacyFreeze(multiLocal, transform), Check, "First material still hits after second material inserted");
            Check(multiCache.TemplateBuilds == 2 && multiCache.TemplateHits == 1 && !multiA2.PropertyRange.Equals(multiA.PropertyRange)
                && SamePayload(Snapshot(multiA), Snapshot(multiA2)) && Contains(multiB, otherFloat)
                && !Contains(multiB, floatGlobal) && !Contains(multiB, floatMaterial), "Per-material entries stay isolated and each hit allocates fresh range");
            cache.Reset();
            Check(cache.Calls == 0 && cache.TemplateBuilds == 0 && cache.TemplateHits == 0 && cache.EmptyHits == 0 && cache.MergeHits == 0,
                "Reset clears counters");
            var afterReset = MapShaderState.Freeze(plain, transform, cache);
            CheckSame(afterReset, LegacyFreeze(plain, transform), Check, "Freeze after scope cache disposal rebuilds from scratch");
            Check(cache.Calls == 1 && cache.TemplateBuilds == 1 && cache.TemplateHits == 0,
                "Reset drops cached material template so next call is a miss");

            // Cached property templates must not cache InstancedDrawInfo: each hit still transforms
            // dynamic instances into a fresh buffer generation and leaves the source generation intact.
            int instanceTransforms = ShaderPropertyId.GetOrCreate("_InstanceTransforms");
            var instanceBuffer = new InstanceDataBuffer();
            var localInstances = new[] { NMatrix.Identity, NMatrix.CreateTranslation(2, 3, 4) };
            int sourceGeneration = instanceBuffer.Write(MemoryMarshal.AsBytes(localInstances.AsSpan()), 64, localInstances.Length);
            var sourceBytes = instanceBuffer.GetBytes(sourceGeneration).ToArray();
            var instanceBindings = new[] { new InstanceStorageBinding(instanceTransforms, instanceBuffer, sourceGeneration) };
            var instances = InstancedDrawInfo.Direct(localInstances.Length, instanceBindings, new System.Numerics.Vector3(3, 0, 4));
            var instancedCommand = new MeshDrawCommand(null, material, default, NMatrix.Identity, 4, 5, instances, 0, 9);
            var instancedCache = new MapShaderState.FreezeCache();
            var instancedFirst = MapShaderState.Freeze(instancedCommand, transform, instancedCache);
            var instancedSecond = MapShaderState.Freeze(instancedCommand, transform, instancedCache);
            int firstGeneration = instancedFirst.Instancing!.StorageBindings[0].Generation;
            int secondGeneration = instancedSecond.Instancing!.StorageBindings[0].Generation;
            Check(instancedFirst.Instancing != instances && instancedSecond.Instancing != instances
                && instancedSecond.Instancing != instancedFirst.Instancing && firstGeneration != sourceGeneration && secondGeneration != firstGeneration,
                "Cached empty hits still rebuild dynamic instancing with fresh generations");
            Check(instancedCache.TemplateBuilds == 1 && instancedCache.TemplateHits == 1 && instancedCache.EmptyHits == 1,
                "Instanced commands take the same property template cache path");
            Check(MemoryMarshal.Cast<byte, NMatrix>(instanceBuffer.GetBytes(sourceGeneration)).SequenceEqual(localInstances)
                && instanceBuffer.GetBytes(sourceGeneration).SequenceEqual(sourceBytes), "Dynamic instancing source generation is unchanged");
            var displayedFirst = MemoryMarshal.Cast<byte, NMatrix>(instanceBuffer.GetBytes(firstGeneration));
            var displayedSecond = MemoryMarshal.Cast<byte, NMatrix>(instanceBuffer.GetBytes(secondGeneration));
            Check(displayedFirst[0] == UMatrix4x4.ToNumerics(transform) * localInstances[0]
                && displayedFirst[1] == UMatrix4x4.ToNumerics(transform) * localInstances[1]
                && displayedSecond.SequenceEqual(displayedFirst), "Each cached instanced hit transforms display matrices identically");
            var instancedProps = MapShaderState.Freeze(plain, transform);
            Check(SamePayload(Snapshot(instancedFirst), Snapshot(instancedProps)) && SamePayload(Snapshot(instancedSecond), Snapshot(instancedProps)),
                "Cached instanced hits carry the same frozen property payload");

            // Exception after values were written must clear the thread-local scratch.
            var brokenInstances = InstancedDrawInfo.Direct(1, Array.Empty<InstanceStorageBinding>());
            typeof(InstancedDrawInfo).GetField("<StorageBindings>k__BackingField",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(brokenInstances, null);
            var broken = new MeshDrawCommand(null, material, default, NMatrix.Identity, 2, 3, brokenInstances, 0, 7);
            bool threw = false;
            try { MapShaderState.Freeze(broken, transform); }
            catch (NullReferenceException) { threw = true; }
            Check(threw, "Malformed instancing reaches post-merge failure for exception cleanup check");
            var scratchField = typeof(MapShaderState).GetField("scratchValues",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var scratch = (Dictionary<int, DrawProperty>)scratchField!.GetValue(null)!;
            Check(scratch.Count == 0, "Exception after merge clears scratch instead of leaving prior properties");
            var afterException = MapShaderState.Freeze(withOverrides, transform);
            CheckSame(afterException, LegacyFreeze(withOverrides, transform), Check, "Next freeze after exception is not polluted");

            // Steady-state allocation check: legacy-equivalent baseline vs reusable scratch vs template hit.
            const int N = 256;
            var warm = Command(NMatrix.Identity, 2, 3, 7);
            MeshDrawSubmission.ClearFrameSubmissions();
            for (int i = 0; i < 16; i++) LegacyFreeze(warm, transform);
            long baselineStart = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < N; i++) LegacyFreeze(warm, transform);
            long baselineBytes = GC.GetAllocatedBytesForCurrentThread() - baselineStart;

            MeshDrawSubmission.ClearFrameSubmissions();
            for (int i = 0; i < 16; i++) MapShaderState.Freeze(warm, transform);
            long scratchStart = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < N; i++) MapShaderState.Freeze(warm, transform);
            long scratchBytes = GC.GetAllocatedBytesForCurrentThread() - scratchStart;

            MeshDrawSubmission.ClearFrameSubmissions();
            var measuredCache = new MapShaderState.FreezeCache();
            MapShaderState.Freeze(warm, transform, measuredCache);
            long cachedStart = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < N; i++) MapShaderState.Freeze(warm, transform, measuredCache);
            long cachedBytes = GC.GetAllocatedBytesForCurrentThread() - cachedStart;
            Check(baselineBytes > N * 512, "Legacy-equivalent baseline allocates per call");
            Check(scratchBytes <= 64, "Reused scratch is allocation-free after warmup");
            Console.WriteLine($"Freeze allocation check N={N}, typical payload={range1Payload.Count} properties: legacy={baselineBytes / N} B/call, scratch={scratchBytes / N} B/call, template-hit={cachedBytes / N} B/call");
            Check(cachedBytes <= 64 && measuredCache.TemplateBuilds == 1 && measuredCache.TemplateHits == N,
                $"Template-hit fast path is allocation-free after warmup (bytes={cachedBytes}, builds={measuredCache.TemplateBuilds}, hits={measuredCache.TemplateHits}, calls={measuredCache.Calls})");
        }
        finally { restore.Dispose(); }
        Console.WriteLine($"{checks} Freeze optimization equivalence/cache/scratch/allocation checks passed. No GPU or game launched.");
    }

    private static WMaterial NewMaterial(MaterialUniformSlot[] uniforms, MaterialTextureSlot[] textures)
    {
        var shader = (Shader)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        typeof(Shader).GetProperty("MaterialLayout")!.SetValue(shader, new MaterialLayout(uniforms, textures, 512));
        return new WMaterial(shader);
    }

    // Copy of the pre-optimization algorithm, used only as the observable-equivalence oracle.
    private static MeshDrawCommand LegacyFreeze(in MeshDrawCommand command, UMatrix4x4 transform)
    {
        if (command.Material == null) return command;
        var values = new Dictionary<int, DrawProperty>();
        var layout = command.Material.Shader.MaterialLayout;
        foreach (var slot in layout.UniformSlots)
        {
            if (slot.HasAuthoredDefault) continue;
            int id = slot.PropertyId;
            switch (slot.Type)
            {
                case MaterialUniformType.Float:
                    values[id] = DrawProperty.Float(id, GlobalShaderState.TryGetFloat(id, out var f) ? f : slot.DefaultValue.Float);
                    break;
                case MaterialUniformType.Matrix3x3:
                case MaterialUniformType.Matrix4x4:
                    values[id] = DrawProperty.Matrix(id, GlobalShaderState.TryGetMatrix(id, out var m) ? m : slot.DefaultValue.Matrix4x4);
                    break;
                case MaterialUniformType.Vector2:
                case MaterialUniformType.Vector3:
                case MaterialUniformType.Vector4:
                case MaterialUniformType.TextureST:
                case MaterialUniformType.TexelSize:
                    values[id] = DrawProperty.Vector(id, GlobalShaderState.TryGetVector(id, out var v) ? v : slot.DefaultValue.Vector4);
                    break;
            }
        }
        foreach (var slot in layout.TextureSlots)
            if (slot.Kind != MaterialTextureKind.Sampler)
            {
                GlobalShaderState.TryGetTexture(slot.PropertyId, out var tex);
                values[slot.PropertyId] = DrawProperty.Texture(slot.PropertyId, tex);
            }
        foreach (var property in command.Material.PropertiesForReading) values[property.PropertyId] = property;
        foreach (var property in MeshDrawSubmission.ActiveArena.GetProperties(command.PropertyRange)) values[property.PropertyId] = property;
        var rangeValues = MeshDrawSubmission.ActiveArena.Allocate(values.Count, out var range);
        int index = 0;
        foreach (var property in values.Values) rangeValues[index++] = property;
        return new MeshDrawCommand(command.Mesh, command.Material, range,
            UMatrix4x4.ToNumerics(transform) * command.Matrix, command.SubmeshIndex, command.PassId,
            command.Instancing == null ? null : throw new InvalidOperationException("Oracle covers non-instanced commands only"),
            command.RenderQueueOverride > 0 ? command.RenderQueueOverride : command.Material.RenderQueue,
            command.Layer, command.Storage);
    }

    private static Dictionary<int, DrawProperty> Snapshot(in MeshDrawCommand command)
    {
        var result = new Dictionary<int, DrawProperty>();
        foreach (var value in MeshDrawSubmission.ActiveArena.GetProperties(command.PropertyRange)) result[value.PropertyId] = value;
        return result;
    }

    private static DrawProperty GetValue(in MeshDrawCommand command, int id) => Snapshot(command)[id];
    private static bool Contains(in MeshDrawCommand command, int id) => Snapshot(command).ContainsKey(id);

    private static bool SamePayload(Dictionary<int, DrawProperty> left, Dictionary<int, DrawProperty> right)
    {
        if (left.Count != right.Count) return false;
        foreach (var pair in left)
            if (!right.TryGetValue(pair.Key, out var other) || !Same(pair.Value, other)) return false;
        return true;
    }

    private static void CheckSame(in MeshDrawCommand actual, in MeshDrawCommand expected, Action<bool, string> check, string label)
    {
        var a = Snapshot(actual);
        var e = Snapshot(expected);
        bool equal = a.Count == e.Count;
        if (equal)
            foreach (var pair in e)
                if (!a.TryGetValue(pair.Key, out var got) || !Same(got, pair.Value)) { equal = false; break; }
        check(equal, label + ": frozen properties and last-wins precedence");
        check(actual.Mesh == expected.Mesh && actual.Material == expected.Material
            && actual.Matrix == expected.Matrix && actual.SubmeshIndex == expected.SubmeshIndex
            && actual.PassId == expected.PassId && actual.Layer == expected.Layer
            && actual.RenderQueueOverride == expected.RenderQueueOverride && actual.Storage == expected.Storage
            && ReferenceEquals(actual.Instancing, expected.Instancing), label + ": command metadata preserved");
    }

    private static bool Same(in DrawProperty a, in DrawProperty b) =>
        a.PropertyId == b.PropertyId && a.Type == b.Type && a.FloatValue == b.FloatValue && a.IntValue == b.IntValue
        && a.VectorValue == b.VectorValue && a.MatrixValue == b.MatrixValue && ReferenceEquals(a.ReferenceValue, b.ReferenceValue);
}
