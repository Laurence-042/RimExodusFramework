using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;

namespace RimExodus.Maps
{
    internal sealed class PrefabAreaPlacementScope
    {
        // Older requests for rooms touched by a successful replacement can otherwise repaint its blank cells next tick.
        private static readonly AccessTools.FieldRef<AutoBuildRoofAreaSetter, List<Room>> QueuedRooms =
            AccessTools.FieldRefAccess<AutoBuildRoofAreaSetter, List<Room>>("queuedGenerateRooms");

        internal void Complete(Map map)
        {
            var setter = map.autoBuildRoofAreaSetter;
            if (setter == null) return;
            var scopes = active[map];
            var selected = scopes[scopes.Count - 1];
            QueuedRooms(setter).RemoveAll(room => !room.Dereferenced && Touches(map, room, selected.Contains));
        }

        private readonly Dictionary<Map, List<HashSet<IntVec3>>> active = new Dictionary<Map, List<HashSet<IntVec3>>>();
        private readonly Dictionary<Map, HashSet<IntVec3>> generating = new Dictionary<Map, HashSet<IntVec3>>();

        private sealed class Lease : IDisposable
        {
            private Action release;
            internal Lease(Action release) { this.release = release; }
            public void Dispose() { release?.Invoke(); release = null; }
        }

        internal IDisposable Enter(Map map, IEnumerable<IntVec3> cells)
        {
            if (!active.TryGetValue(map, out var scopes))
                active.Add(map, scopes = new List<HashSet<IntVec3>>());
            var affected = new HashSet<IntVec3>(cells);
            scopes.Add(affected);
            return new Lease(() => { scopes.Remove(affected); if (scopes.Count == 0) active.Remove(map); });
        }

        internal bool IsPlacing(Map map) => map != null && active.ContainsKey(map);
        internal void TrackGeneration(Map map, IEnumerable<IntVec3> cells)
        {
            if (!generating.TryGetValue(map, out var selected))
                generating.Add(map, selected = new HashSet<IntVec3>());
            selected.UnionWith(cells);
        }

        internal bool SuppressRoof(Map map, Room room)
        {
            active.TryGetValue(map, out var scopes);
            generating.TryGetValue(map, out var generated);
            if (scopes == null && generated == null) return false;
            bool Affected(IntVec3 c) => generated?.Contains(c) == true || scopes?.Any(s => s.Contains(c)) == true;
            return Touches(map, room, Affected);
        }

        private static bool Touches(Map map, Room room, Func<IntVec3, bool> selected)
        {
            return room.Cells.Any(selected) || room.BorderCells.Any(c => selected(c) && c.InBounds(map)
                && c.GetRoofHolderOrImpassable(map) != null);
        }

        internal void FinishGeneration(Map map) => generating.Remove(map);
        internal void Forget(Map map) { active.Remove(map); generating.Remove(map); }
    }

    [HarmonyPatch(typeof(AutoHomeAreaMaker), nameof(AutoHomeAreaMaker.MarkHomeAroundThing))]
    internal static class PrefabBuildingHomePatch
    {
        private static bool Prefix(Thing __0) => MapRuntime.Current?.Areas.IsPlacing(__0.Map) != true;
    }

    [HarmonyPatch(typeof(AutoHomeAreaMaker), nameof(AutoHomeAreaMaker.Notify_ZoneCellAdded))]
    internal static class PrefabZoneHomePatch
    {
        private static bool Prefix(Zone __1) => MapRuntime.Current?.Areas.IsPlacing(__1.Map) != true;
    }

    [HarmonyPatch(typeof(AutoBuildRoofAreaSetter), nameof(AutoBuildRoofAreaSetter.TryGenerateAreaFor))]
    internal static class PrefabAutoRoofPatch
    {
        private static bool Prefix(Map ___map, Room __0) => MapRuntime.Current?.Areas.SuppressRoof(___map, __0) != true;
    }

    [HarmonyPatch(typeof(Map), nameof(Map.FinalizeInit))]
    internal static class PrefabAreaGenerationEndPatch
    {
        private static void Finalizer(Map __instance) => MapRuntime.Current?.Areas.FinishGeneration(__instance);
    }
}
