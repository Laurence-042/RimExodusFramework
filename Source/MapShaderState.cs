using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
#if RIMWORLD_1_7
using System.Buffers;
using System.Runtime.InteropServices;
using System.Threading;
using Waylith.Rendering;
#endif

namespace RimExodus.Maps
{
    // This isolates engine shader state, not arbitrary static fields owned by other mods.
    internal sealed class MapShaderState : IDisposable
    {
#if RIMWORLD_1_7
        private static readonly Type Globals = typeof(GlobalShaderState);
        private static readonly ReaderWriterLockSlim Sync = (ReaderWriterLockSlim)AccessTools.Field(Globals, "Sync").GetValue(null);
        private static readonly FieldInfo Version = AccessTools.Field(Globals, "version");
        private static readonly FieldInfo Registration = AccessTools.Field(Globals, "registrationVersion");
        private static readonly int InstanceTransforms = ShaderPropertyId.GetOrCreate("_InstanceTransforms");
        private readonly Dictionary<int, float> floats;
        private readonly Dictionary<int, System.Numerics.Vector4> vectors;
        private readonly Dictionary<int, System.Numerics.Matrix4x4> matrices;
        private readonly Dictionary<int, Waylith.Rendering.Texture> textures;
        private static class Table<T>
        {
            internal static readonly Dictionary<string, Dictionary<int, T>> Cached = new Dictionary<string, Dictionary<int, T>>();
        }
        private static Dictionary<int, T> Values<T>(string name) =>
            Table<T>.Cached.TryGetValue(name, out var table) ? table :
                Table<T>.Cached[name] = (Dictionary<int, T>)AccessTools.Field(Globals, name).GetValue(null);
        internal MapShaderState()
        {
            Sync.EnterReadLock();
            try
            {
                floats = new Dictionary<int, float>(Values<float>("Floats"));
                vectors = new Dictionary<int, System.Numerics.Vector4>(Values<System.Numerics.Vector4>("Vectors"));
                matrices = new Dictionary<int, System.Numerics.Matrix4x4>(Values<System.Numerics.Matrix4x4>("Matrices"));
                textures = new Dictionary<int, Waylith.Rendering.Texture>(Values<Waylith.Rendering.Texture>("Textures"));
            }
            finally { Sync.ExitReadLock(); }
        }
        private static void Restore<T>(string name, Dictionary<int, T> saved)
        {
            var target = Values<T>(name);
            target.Clear();
            foreach (var item in saved) target.Add(item.Key, item.Value);
        }
        public void Dispose()
        {
            Sync.EnterWriteLock();
            try
            {
                Restore("Floats", floats); Restore("Vectors", vectors);
                Restore("Matrices", matrices); Restore("Textures", textures);
                Version.SetValue(null, (long)Version.GetValue(null) + 1);
                Registration.SetValue(null, (long)Registration.GetValue(null) + 1);
            }
            finally { Sync.ExitWriteLock(); }
        }

        // Copy material values and only the globals actually consumed by this shader. Original MPB values win.
        // Capturing all global names as overrides would wrongly replace authored shader defaults and materials.
        private static InstancedDrawInfo TransformInstances(InstancedDrawInfo source, Matrix4x4 transform)
        {
            if (source == null) return null;
            InstanceStorageBinding[] bindings = source.StorageBindings;
            InstanceStorageBinding[] transformed = null;
            var display = Matrix4x4.ToNumerics(transform);
            for (int i = 0; i < bindings.Length; i++)
            {
                InstanceStorageBinding binding = bindings[i];
                InstanceDataBuffer buffer = binding.Dynamic;
                if (binding.PropertyId != InstanceTransforms || buffer == null || buffer.Stride != 64) continue;
                ReadOnlySpan<byte> bytes = buffer.GetBytes(binding.Generation);
                if (bytes.Length == 0 || bytes.Length % 64 != 0) continue;
                ReadOnlySpan<System.Numerics.Matrix4x4> matrices =
                    MemoryMarshal.Cast<byte, System.Numerics.Matrix4x4>(bytes);
                var scratch = ArrayPool<System.Numerics.Matrix4x4>.Shared.Rent(matrices.Length);
                try
                {
                    for (int j = 0; j < matrices.Length; j++) scratch[j] = display * matrices[j];
                    int generation = buffer.Write(MemoryMarshal.AsBytes(
                        scratch.AsSpan(0, matrices.Length)), 64, matrices.Length);
                    transformed = (InstanceStorageBinding[])bindings.Clone();
                    transformed[i] = new InstanceStorageBinding(binding.PropertyId, buffer, generation);
                }
                finally { ArrayPool<System.Numerics.Matrix4x4>.Shared.Return(scratch); }
                break;
            }
            if (transformed == null) return source;

            System.Numerics.Vector3? centre = null;
            if (source.SortCentre.HasValue)
            {
                var local = source.SortCentre.Value;
                Vector3 point = transform.MultiplyPoint3x4(new Vector3(local.X, local.Y, local.Z));
                centre = new System.Numerics.Vector3(point.x, point.y, point.z);
            }
            if (source.Mode == InstanceDrawMode.Direct)
                return source.Ranges != null
                    ? InstancedDrawInfo.DirectRanges(source.Ranges, transformed)
                    : InstancedDrawInfo.Direct(source.InstanceCount, transformed, centre);
            if (source.IndirectArgsDynamic != null)
                return InstancedDrawInfo.Indirect(source.IndirectArgsDynamic, source.IndirectArgsGeneration,
                    source.IndirectArgsOffset, transformed, centre);
            if (source.IndirectArgsPersistent != null)
                return InstancedDrawInfo.Indirect(source.IndirectArgsPersistent,
                    source.IndirectArgsOffset, transformed);
            return source;
        }

        // One reusable merge map per thread. The values are copied into the engine's
        // frame arena before returning; no reference to this scratch escapes the call.
        [ThreadStatic] private static Dictionary<int, DrawProperty> scratchValues;

        // A MapRenderScope owns one cache. The key includes material identity/version and
        // both engine global versions, so any material or shader-global mutation is a
        // conservative miss. Only the immutable template array is cached: every command
        // still allocates a fresh range in the current arena, because arena storage can be
        // cleared, reused and overwritten within its lifetime without changing its reference.
        internal sealed class FreezeCache
        {
            internal sealed class Entry
            {
                internal Waylith.Rendering.Material material;
                internal MaterialLayout layout;
                internal int materialVersion;
                internal long globalVersion;
                internal long registrationVersion;
                internal DrawProperty[] template = Array.Empty<DrawProperty>();
                internal int count;
            }

            private readonly Dictionary<int, Entry> entries = new Dictionary<int, Entry>();
            internal int Calls, TemplateBuilds, TemplateHits, EmptyHits, MergeHits;

            internal void Reset()
            {
                entries.Clear();
                Calls = TemplateBuilds = TemplateHits = EmptyHits = MergeHits = 0;
            }

            internal Entry GetOrAdd(int materialId)
            {
                if (!entries.TryGetValue(materialId, out var entry))
                {
                    entry = new Entry();
                    entries.Add(materialId, entry);
                }
                return entry;
            }

            internal static bool IsHit(
                Entry entry, Waylith.Rendering.Material material, MaterialLayout layout, int materialVersion,
                long globalVersion, long registrationVersion)
            {
                return entry.material == material && entry.layout == layout
                    && entry.materialVersion == materialVersion
                    && entry.globalVersion == globalVersion
                    && entry.registrationVersion == registrationVersion;
            }

            internal static void Store(
                Entry entry, Waylith.Rendering.Material material, MaterialLayout layout, int materialVersion,
                long globalVersion, long registrationVersion, Dictionary<int, DrawProperty> values)
            {
                if (entry.template.Length < values.Count)
                    entry.template = new DrawProperty[Math.Max(values.Count, Math.Max(8, entry.template.Length * 2))];
                entry.material = material;
                entry.layout = layout;
                entry.materialVersion = materialVersion;
                entry.globalVersion = globalVersion;
                entry.registrationVersion = registrationVersion;
                entry.count = values.Count;
                int index = 0;
                foreach (var value in values.Values) entry.template[index++] = value;
            }
        }

        private static Dictionary<int, DrawProperty> ScratchValues =>
            scratchValues ?? (scratchValues = new Dictionary<int, DrawProperty>());

        private static DrawPropertyRange WriteValues(Dictionary<int, DrawProperty> values)
        {
            var rangeValues = MeshDrawSubmission.ActiveArena.Allocate(values.Count, out var range);
            int index = 0;
            foreach (var property in values.Values) rangeValues[index++] = property;
            return range;
        }

        private static DrawPropertyRange WriteTemplate(FreezeCache.Entry entry, int count)
        {
            var rangeValues = MeshDrawSubmission.ActiveArena.Allocate(count, out var range);
            entry.template.AsSpan(0, count).CopyTo(rangeValues);
            return range;
        }

        private static void SetTemplate(FreezeCache.Entry entry, Dictionary<int, DrawProperty> values)
        {
            values.Clear();
            for (int i = 0; i < entry.count; i++)
            {
                var property = entry.template[i];
                values[property.PropertyId] = property;
            }
        }

        private static void BuildGlobals(Dictionary<int, DrawProperty> values, MaterialLayout layout)
        {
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
        }

        private static MeshDrawCommand Finish(
            in MeshDrawCommand command, Matrix4x4 transform, DrawPropertyRange range)
        {
            return new MeshDrawCommand(command.Mesh, command.Material, range,
                Matrix4x4.ToNumerics(transform) * command.Matrix, command.SubmeshIndex, command.PassId,
                TransformInstances(command.Instancing, transform),
                command.RenderQueueOverride > 0 ? command.RenderQueueOverride : command.Material.RenderQueue,
                command.Layer, command.Storage);
        }

        internal static MeshDrawCommand Freeze(in MeshDrawCommand command, Matrix4x4 transform)
            => Freeze(in command, transform, null);

        internal static MeshDrawCommand Freeze(in MeshDrawCommand command, Matrix4x4 transform, FreezeCache cache)
        {
            if (command.Material == null) return command;
            Waylith.Rendering.Material material = command.Material;
            MaterialLayout layout = material.Shader.MaterialLayout;
            var values = ScratchValues;
            values.Clear();
            try
            {
                if (cache != null)
                {
                    cache.Calls++;
                    int materialVersion = material.Version;
                    long globalVersion = GlobalShaderState.Version;
                    long registrationVersion = GlobalShaderState.RegistrationVersion;
                    var entry = cache.GetOrAdd(material.Id);
                    if (FreezeCache.IsHit(entry, material, layout, materialVersion, globalVersion, registrationVersion))
                    {
                        cache.TemplateHits++;
                        if (command.PropertyRange.IsEmpty)
                        {
                            cache.EmptyHits++;
                            return Finish(in command, transform, WriteTemplate(entry, entry.count));
                        }
                        cache.MergeHits++;
                        SetTemplate(entry, values);
                        foreach (var property in MeshDrawSubmission.ActiveArena.GetProperties(command.PropertyRange))
                            values[property.PropertyId] = property;
                        return Finish(in command, transform, WriteValues(values));
                    }
                    cache.TemplateBuilds++;
                    BuildGlobals(values, layout);
                    foreach (var property in material.PropertiesForReading) values[property.PropertyId] = property;
                    if (material.Version == materialVersion
                        && GlobalShaderState.Version == globalVersion
                        && GlobalShaderState.RegistrationVersion == registrationVersion
                        && material.Shader.MaterialLayout == layout)
                    {
                        FreezeCache.Store(entry, material, layout, materialVersion, globalVersion, registrationVersion, values);
                    }
                }
                else
                {
                    BuildGlobals(values, layout);
                    foreach (var property in material.PropertiesForReading) values[property.PropertyId] = property;
                }
                foreach (var property in MeshDrawSubmission.ActiveArena.GetProperties(command.PropertyRange))
                    values[property.PropertyId] = property;
                return Finish(in command, transform, WriteValues(values));
            }
            finally { values.Clear(); }
        }
        [HarmonyPatch]
        private static class SubmissionPatch
        {
            private static MethodBase TargetMethod() => AccessTools.Method(typeof(MeshDrawSubmission), nameof(MeshDrawSubmission.Enqueue),
                new[] { typeof(MeshDrawCommand).MakeByRefType() });
            private static bool Prefix(ref MeshDrawCommand command)
            {
                var plan = MapRenderScope.Current;
                if (plan == null) return true;
                // Extra stencil commands already carry their display matrix and final layer.
                if (plan.Shadows != null && WaylithMapLayers.Tagged(command.Layer)) return true;
                command = MapRuntime.Current.Rendering.Clip(command, plan);
                if (command.Mesh == null) return false;
                command = Freeze(command, plan.Transform.Matrix, MapRenderScope.CurrentFreezeCache);
                if (plan.Lighting == MapLightingMode.Continuous && MapRuntime.Current.Rendering.MultipleViews)
                    command = WaylithMapLayers.OrderPhased(command, plan,
                        Verse.MatBases.LightOverlay.renderQueue, command.Material?.Shader.SceneGrab);
                else if (plan.BackgroundOrder > 0)
                    command = WaylithMapLayers.OrderNative(command, plan.BackgroundOrder);
                return true;
            }
        }
#else
        [ThreadStatic] private static MapShaderState active;
        private readonly Dictionary<int, Action> restores = new Dictionary<int, Action>();
        private readonly Dictionary<int, Action<Material>> bindings = new Dictionary<int, Action<Material>>();
        // Unity keeps lighting and later effects in its own transparent queue (including
        // instance batches). Only pre-light content needs the per-map depth boundary.
        private static bool UseBackgroundBuffer(MapRenderPlan plan, Material material)
            => plan.BackgroundOrder > 0 && (plan.Lighting != MapLightingMode.Continuous
                || !MapLighting.DrawingSection && material.renderQueue < Verse.MatBases.LightOverlay.renderQueue);

        private static Material FreezeMaterial(Material material)
        {
            var copy = MapRuntime.Current.Rendering.MaterialCopy(material);
            if (active != null)
                foreach (var bind in active.bindings)
                    if (!copy.HasProperty(bind.Key)) bind.Value(copy);
            return copy;
        }
        internal MapShaderState() { active = this; }
        private void Save(int id, Action restore, Action<Material> bind)
        { if (!restores.ContainsKey(id)) restores.Add(id, restore); bindings[id] = bind; }
        public void Dispose()
        {
            active = null;
            foreach (var restore in restores.Values) restore();
        }
        [HarmonyPatch(typeof(Shader), nameof(Shader.SetGlobalFloat), new[] { typeof(int), typeof(float) })]
        private static class FloatPatch
        {
            private static void Prefix(int nameID, float value)
            { if (active == null) return; float old = Shader.GetGlobalFloat(nameID);
                active.Save(nameID, () => Shader.SetGlobalFloat(nameID, old), m => m.SetFloat(nameID, value)); }
        }
        [HarmonyPatch(typeof(Shader), nameof(Shader.SetGlobalVector), new[] { typeof(int), typeof(Vector4) })]
        private static class VectorPatch
        {
            private static void Prefix(int nameID, Vector4 value)
            { if (active == null) return; var old = Shader.GetGlobalVector(nameID);
                active.Save(nameID, () => Shader.SetGlobalVector(nameID, old), m => m.SetVector(nameID, value)); }
        }
        [HarmonyPatch(typeof(Shader), nameof(Shader.SetGlobalColor), new[] { typeof(int), typeof(Color) })]
        private static class ColorPatch
        {
            private static void Prefix(int nameID, Color value)
            { if (active == null) return; var old = Shader.GetGlobalColor(nameID);
                active.Save(nameID, () => Shader.SetGlobalColor(nameID, old), m => m.SetColor(nameID, value)); }
        }
        [HarmonyPatch(typeof(Shader), nameof(Shader.SetGlobalTexture), new[] { typeof(int), typeof(Texture) })]
        private static class TexturePatch
        {
            private static void Prefix(int nameID, Texture value)
            { if (active == null) return; var old = Shader.GetGlobalTexture(nameID);
                active.Save(nameID, () => Shader.SetGlobalTexture(nameID, old), m => m.SetTexture(nameID, value)); }
        }
        [HarmonyPatch(typeof(Shader), nameof(Shader.SetGlobalMatrix), new[] { typeof(int), typeof(Matrix4x4) })]
        private static class MatrixPatch
        {
            private static void Prefix(int nameID, Matrix4x4 value)
            { if (active == null) return; var old = Shader.GetGlobalMatrix(nameID);
                active.Save(nameID, () => Shader.SetGlobalMatrix(nameID, old), m => m.SetMatrix(nameID, value)); }
        }
        [HarmonyPatch]
        private static class SubmissionPatch
        {
            private static MethodBase TargetMethod() => AccessTools.Method(typeof(Graphics), nameof(Graphics.DrawMesh),
                new[] { typeof(Mesh), typeof(Matrix4x4), typeof(Material), typeof(int), typeof(Camera), typeof(int),
                    typeof(MaterialPropertyBlock), typeof(UnityEngine.Rendering.ShadowCastingMode), typeof(bool), typeof(Transform),
                    typeof(UnityEngine.Rendering.LightProbeUsage), typeof(LightProbeProxyVolume) });
            private static bool Prefix(ref Mesh __0, ref Matrix4x4 __1, ref Material __2, int __3, Camera __4,
                ref int __5, MaterialPropertyBlock __6, UnityEngine.Rendering.ShadowCastingMode __7)
            {
                var plan = MapRenderScope.Current;
                if (plan == null || __2 == null) return true;
                var layer = plan.CurrentLayer;
                if (layer?.ClipToTerrain == true && plan.HasTerrain != null && __5 == 0
                    && MapLighting.Solid is Verse.SectionLayer solid)
                {
                    __0 = MapRuntime.Current.Rendering.Ground.Clip(plan, solid, __0);
                    if (__0 == null) return false;
                }
                else if (plan.FootprintFor(layer) is { Count: >= 3 } footprint)
                {
                    bool? selection = layer != null && !plan.ClipEnvironment.enabled ? true
                        : plan.SelectClip(new MapDrawCommand(__0, __1, __2, __5, __6, __3));
                    if (!MapRuntime.Current.Rendering.UnityClipper.Clip(ref __0, __1, ref __5, plan, footprint, selection)) return false;
                }
                bool ordered = UseBackgroundBuffer(plan, __2);
                __1 = plan.Transform.Matrix * __1;
                __2 = FreezeMaterial(__2);
                if (!ordered || MapDrawCapture.Active) return true;
                var buffers = MapRuntime.Current.Rendering.OrderedBuffers;
                if (!buffers.DrawsOnMapCamera(__4, __3, __7)) return true;
                int group = MapDrawBackend.ObjectGroup(plan.BackgroundOrder, 0);
                Vector3 centre = __2.renderQueue > 2500 ? __1.MultiplyPoint3x4(__0.bounds.center) : default;
                buffers.Get(group, __2.renderQueue, centre).DrawMesh(__0, __1, __2, __5, -1, __6);
                return false;
            }
        }
        [HarmonyPatch]
        private static class InstancedSubmissionPatch
        {
            private static MethodBase TargetMethod() => AccessTools.Method(typeof(Graphics), nameof(Graphics.DrawMeshInstanced),
                new[] { typeof(Mesh), typeof(int), typeof(Material), typeof(Matrix4x4[]), typeof(int),
                    typeof(MaterialPropertyBlock), typeof(UnityEngine.Rendering.ShadowCastingMode), typeof(bool), typeof(int),
                    typeof(Camera), typeof(UnityEngine.Rendering.LightProbeUsage), typeof(LightProbeProxyVolume) });
            private static bool Prefix(Mesh __0, int __1, ref Material __2, ref Matrix4x4[] __3, int __4, MaterialPropertyBlock __5,
                UnityEngine.Rendering.ShadowCastingMode __6, int __8, Camera __9)
            {
                var plan = MapRenderScope.Current;
                if (plan == null || __2 == null || __3 == null || __4 < 0 || __4 > __3.Length) return true;
                // Never mutate the caller's persistent instance matrices.
                var transformed = new Matrix4x4[__4];
                for (int i = 0; i < __4; i++) transformed[i] = plan.Transform.Matrix * __3[i];
                bool ordered = UseBackgroundBuffer(plan, __2);
                __3 = transformed;
                __2 = FreezeMaterial(__2);
                if (!ordered) return true;
                var buffers = MapRuntime.Current.Rendering.OrderedBuffers;
                if (!buffers.DrawsOnMapCamera(__9, __8, __6)) return true;
                Vector3 centre = default;
                if (__2.renderQueue > 2500 && __4 > 0)
                {
                    Vector3 localCentre = __0.bounds.center;
                    var bounds = new Bounds(transformed[0].MultiplyPoint3x4(localCentre), Vector3.zero);
                    for (int i = 1; i < __4; i++) bounds.Encapsulate(transformed[i].MultiplyPoint3x4(localCentre));
                    centre = bounds.center;
                }
                int group = MapDrawBackend.ObjectGroup(plan.BackgroundOrder, 0);
                buffers.Get(group, __2.renderQueue, centre).DrawMeshInstanced(__0, __1, __2, -1, transformed, __4, __5);
                return false;
            }
        }
#endif
    }
}
