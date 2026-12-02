using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Xml;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimExodus.Maps
{
    /// <summary>
    /// 原版 Map.ExposeData 的离线承载。Game.DeinitAndRemoveMap 会转移船员、清空图内容，
    /// 因而归档仅移出 Game.maps 并释放运行时图资源；恢复交给原版 Map.FinalizeLoading。
    /// 整段只能在帧边界、Scribe 空闲时执行。
    /// </summary>
    public static class MapArchive
    {
        private static readonly FieldInfo LoadedDirectory = AccessTools.Field(typeof(CrossRefHandler),
            "loadedObjectDirectory");

        // FinalizeLoading runs native callbacks synchronously; do not overlap another
        // Scribe lease or a suspended map generation/long-event initialization.
        // Public so a consumer can tell "busy now" from a restore that actually failed.
        public static bool CanStartOperation => UnityData.IsInMainThread && ScribeOperation.IsAvailable
            && MapGenerator.mapBeingGenerated == null && MapRuntime.Current?.Generation.IsBusy != true
            && !LongEventHandler.AnyEventNowOrWaiting;

        private static Stream OpenPayload(string data) =>
            new GZipStream(new MemoryStream(Convert.FromBase64String(data)), CompressionMode.Decompress);

        private static string EncodePayload(Action<Stream> write)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, true)) write(gzip);
            return Convert.ToBase64String(output.ToArray());
        }

        public static XmlDocument ReadPayload(string data)
        {
            using var input = OpenPayload(data);
            var document = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
            document.Load(input);
            if (document.DocumentElement?["map"]?["things"] == null)
                throw new InvalidDataException("Missing archived map things.");
            return document;
        }

        public static string UpdatePayload(string data, Action<XmlDocument> update)
        {
            var document = ReadPayload(data);
            update(document);
            return EncodePayload(document.Save);
        }

        public static bool TryCapture(Map map, out string data)
        {
            data = null;
            if (map == null || map.Disposed || !CanStartOperation || !Find.Maps.Contains(map)) return false;
            using var operation = new ScribeOperation();
            string path = Path.GetTempFileName();
            MapFileCompressor previousCompressor = map.compressor;
            try
            {
                var things = new List<Thing>();
                ThingOwnerUtility.GetAllThingsRecursively(map, things);
                ValidateCaptureIds(things);
                Scribe.saver.InitSaving(path, "archivedMap");
                ScribeMetaHeaderUtility.WriteMetaHeader();
                HashSet<string> requiredIds = RequiredSavedThingIds(map);
                Map current = map;
                Scribe_Deep.Look(ref current, "map");
                if (map.compressor != null)
                    throw new InvalidDataException("Map serialization did not finish its compression context.");
                RegisterSavingExternalReferences(ExternalReferences(map), things.Cast<ILoadReferenceable>().Append(map));
                Scribe.saver.FinalizeSaving();
                byte[] xml = File.ReadAllBytes(path);
                var document = new XmlDocument();
                document.Load(path);
                XmlNode mapNode = document.DocumentElement?["map"];
                if (mapNode?["mapInfo"] == null || mapNode["things"] == null)
                    throw new InvalidDataException("Serialized map core nodes are missing.");
                ValidateSavedThingIds(document, requiredIds);
                data = EncodePayload(output => output.Write(xml, 0, xml.Length));
                return true;
            }
            catch (Exception ex)
            {
                Log.Error($"[RimExodus.Maps] Full map archive capture failed ({map?.uniqueID.ToString()}): {ex}");
                Scribe.ForceStop();
                return false;
            }
            finally { map.compressor = previousCompressor; File.Delete(path); }
        }

        public static bool CanUnloadLosslessly(Map map)
        {
            if (map == null || map.Disposed) return false;
            if (MapRuntime.Current?.Combat.IsInUse(map) == true) return false;
            foreach (PocketMapParent parent in Find.World.pocketMaps)
                if (parent.sourceMap == map && parent.HasMap) return false;
            if (Find.Anomaly?.monolith?.Map == map) return false;
            foreach (QueuedIncident queued in Find.Storyteller.incidentQueue)
                if (queued.FiringIncident?.parms?.target == map) return false;
            foreach (Quest quest in Find.QuestManager.QuestsListForReading)
                if (!quest.Historical && (quest.QuestLookTargets.Any(target => target.Map == map)
                    || quest.QuestSelectTargets.Any(target => target.Map == map))) return false;
            return true;
        }

        public static bool TryUnload(Map map, bool preserveExternalEvents = true)
        {
            if (map == null || map.Disposed || (preserveExternalEvents && !CanStartOperation)
                || Current.Game?.Maps is not List<Map> maps)
                return false;
            int index = maps.IndexOf(map);
            if (index < 0 || map == Find.CurrentMap) return false;
            // 这些全局事件不在 Map.ExposeData 内；先留图等待事件结束，避免归档时丢失。
            if (preserveExternalEvents && !CanUnloadLosslessly(map)) return false;
            Map focused = Current.Game.CurrentMap;
            var indexed = new List<(Map map, List<Thing> things, List<District> districts, List<Region> regions)>();
            try
            {
                // 所有可失败的枚举先完成；预检失败时不碰原图、tick 注册或地图索引。
                for (int i = index; i < maps.Count; i++)
                {
                    Map current = maps[i];
                    indexed.Add((current, current.spawnedThings.ToList(),
                        current.regionGrid.AllRooms.SelectMany(r => r.Districts).Distinct().ToList(),
                        current.regionGrid.AllRegions_NoRebuild_InvalidAllowed.ToList()));
                }
            }
            catch (Exception ex)
            {
                Log.Error($"[RimExodus.Maps] Full map archive unload preflight failed ({map?.uniqueID.ToString()}): {ex}");
                return false;
            }
            void Cleanup(Action action)
            {
                try { action(); }
                catch (Exception ex) { Log.Error($"[RimExodus.Maps] Archived map resource cleanup failed ({map?.uniqueID.ToString()}): {ex}"); }
            }
            // 从这里开始完成卸载；资源通知异常只报错，不返回一张已被部分拆掉的“原图”。
            // 不调用 MapDeiniter 或 Thing.Notify_MyMapRemoved，不交接或销毁船员。
            Cleanup(() => Find.Archive.Notify_MapRemoved(map));
            Cleanup(() => Find.TickManager.RemoveAllFromMap(map));
            Cleanup(() => Find.SoundRoot.sustainerManager.EndAllInMap(map));
            Cleanup(() => map.weatherManager.EndAllSustainers());
            foreach (Thing thing in indexed[0].things)
            {
                if (thing.def.receivesSignals) Cleanup(() => Find.SignalManager.DeregisterReceiver(thing));
                thing.ForceSetStateToUnspawned();
            }
            foreach (District district in indexed[0].districts) district.Notify_MyMapRemoved();
            foreach (Region region in indexed[0].regions) region.Notify_MyMapRemoved();
            for (int i = 1; i < indexed.Count; i++)
            {
                foreach (Thing thing in indexed[i].things) thing.DecrementMapIndex();
                foreach (District district in indexed[i].districts) district.DecrementMapIndex();
                foreach (Region region in indexed[i].regions) region.DecrementMapIndex();
            }
            maps.RemoveAt(index);
            Current.Game.currentMapIndex = focused == null ? (sbyte)-1 : (sbyte)maps.IndexOf(focused);
            Cleanup(() => MapComponentUtility.MapRemoved(map));
            Cleanup(() => Find.Storyteller.incidentQueue.Notify_MapRemoved(map));
            Cleanup(() => Find.Scenario.MapRemoved(map));
            Cleanup(() => ArchiveMapCleanup.Dispose(map));
            SmashToolsArchiveCompat.ClearMap(map);
            Cleanup(() => Find.ColonistBar.MarkColonistsDirty());
            Cleanup(() => MapRuntime.Current?.Forget(map));
            return true;
        }

        /// <summary>
        /// <paramref name="tolerateUnspawned"/> lets the consumer accept specific saved Things that
        /// vanilla's own load did not spawn; it receives the Thing as loaded. Without it every
        /// absent saved Thing rejects the restore. Accepted Things are destroyed before returning.
        /// </summary>
        public static bool TryRestore(string data, int expectedMapId,
            MapParent expectedParent, out Map map, Func<Thing, bool> tolerateUnspawned = null)
        {
            map = null;
            if (data.NullOrEmpty() || !CanStartOperation) return false;
            if (expectedParent == null || Find.Maps.Count > sbyte.MaxValue
                || Find.Maps.Any(m => m.uniqueID == expectedMapId || m.Parent == expectedParent)) return false;
            string path = Path.GetTempFileName();
            Map loaded = null;
            using var loading = new ScribeOperation(loading: true);
            using var metadata = new ArchiveMetadataScope();
            try
            {
                using (var input = OpenPayload(data))
                using (var output = File.Create(path)) input.CopyTo(output);
                var document = new XmlDocument();
                document.Load(path);
                Scribe.loader.InitLoading(path);
                metadata.Load();
                Scribe_Deep.Look(ref loaded, "map");
                if (loaded == null) throw new InvalidDataException("Archive contains no map.");
                if (loaded.uniqueID != expectedMapId)
                    throw new InvalidDataException("Restored map ID differs from archive identity.");
                // Scribe catches nested constructor errors and can return a partial Pawn.
                // Verify saved needs before publishing the map or discarding its archive.
                ValidateRestoredPawnNeeds(document, Scribe.loader.crossRefs.crossReferencingExposables.OfType<Pawn>());
                var loadedIds = new HashSet<string>(Scribe.loader.crossRefs.crossReferencingExposables
                    .OfType<ILoadReferenceable>().Where(CanRegisterExternalReference).Select(t => t.GetUniqueLoadID()));
                // FinalizeLoading clears the Scribe registry. Keep the saved Things so an absent
                // ID can be classified against its own object after spawning.
                var loadedThings = new Dictionary<string, Thing>();
                foreach (Thing thing in Scribe.loader.crossRefs.crossReferencingExposables.OfType<Thing>())
                    if (thing.def != null) loadedThings[thing.ThingID] = thing;
                RegisterExternalReferences(loaded, loadedIds);
                // Game.LoadGame publishes loaded maps before resolving references, without
                // AddMap (the new-map hook). Calling both AddMap and FinalizeLoading runs
                // SmashTools' detached-component initialization twice for the same ID.
                Current.Game.Maps.Add(loaded);
                Scribe.loader.FinalizeLoading();
                if (loaded.uniqueID != expectedMapId || loaded.Parent != expectedParent)
                    throw new InvalidDataException("Restored map identity or pocket parent differs from archive.");
                loaded.FinalizeLoading();
                loaded.Parent.FinalizeLoading();
                var tolerated = new List<Thing>();
                var toleratedByDef = new Dictionary<string, int>();
                List<string> unspawned = UnspawnedThings(SavedIds(document), loaded.listerThings.AllThings,
                    loadedThings, tolerateUnspawned, tolerated, toleratedByDef);
                if (unspawned.Count > 0)
                    throw new InvalidDataException("Map loading failed to spawn one or more persistent Things: "
                        + string.Join(", ", unspawned.Take(10))
                        + (unspawned.Count > 10 ? $" (+{unspawned.Count - 10} more)" : ""));
                foreach (Thing thing in tolerated)
                    if (!thing.Destroyed) thing.Destroy();
                if (tolerated.Count > 0)
                    Log.Warning($"[RimExodus.Maps] Dropped {tolerated.Count} saved Thing(s) during map restore "
                        + "that the consumer accepts as missing: "
                        + string.Join(", ", toleratedByDef.Select(pair => pair.Key + " x" + pair.Value)));
                Find.ColonistBar.MarkColonistsDirty();
                map = loaded;
                return true;
            }
            catch (Exception ex)
            {
                Log.Error($"[RimExodus.Maps] Full map archive restore failed: {ex}");
                // SaveableFromNode registers the new Map before ExposeData, but returns
                // null if that call throws. Recover it before ForceStop clears the list.
                loaded ??= Scribe.loader.crossRefs.crossReferencingExposables.OfType<Map>().FirstOrDefault();
                Scribe.ForceStop();
                // Actual registration decides whether rollback must also repair map indices.
                if (loaded != null && Find.Maps.Contains(loaded))
                {
                    // FinalizeLoading 可能已生成部分 Thing/Region；复用唯一卸图入口清理索引。
                    if (TryUnload(loaded, preserveExternalEvents: false))
                        loaded.spawnedThings.Clear();
                    else
                        Log.Error($"[RimExodus.Maps] Failed to remove partially restored map {loaded?.uniqueID.ToString()}");
                }
                else if (loaded != null)
                {
                    try { ArchiveMapCleanup.Dispose(loaded); }
                    catch (Exception cleanupError)
                    { Log.Error($"[RimExodus.Maps] Partial map construction cleanup failed: {cleanupError}"); }
                }
                return false;
            }
            finally { File.Delete(path); }
        }

        internal static void ValidateCaptureIds(IEnumerable<Thing> things)
        {
            var seen = new Dictionary<int, Thing>();
            foreach (Thing thing in things)
            {
                if (thing == null) continue;
                if (thing.def == null) throw new InvalidDataException("Archive Thing has no def.");
                if (!thing.def.isSaveable) continue;
                if (!thing.def.HasThingIDNumber || thing.thingIDNumber < 0)
                    throw new InvalidDataException($"Cannot archive persistent {thing.def.defName} with Thing ID {thing.thingIDNumber}.");
                if (seen.TryGetValue(thing.thingIDNumber, out Thing previous) && !ReferenceEquals(previous, thing))
                    throw new InvalidDataException($"Cannot archive duplicate Thing ID {thing.thingIDNumber}: {previous.def.defName}, {thing.def.defName}.");
                seen[thing.thingIDNumber] = thing;
            }
        }

        internal static HashSet<string> RequiredSavedThingIds(Map map)
        {
            // Map.ExposeData clears its compressor before returning. Snapshot the full-save
            // requirements while vanilla's reference-aware compression context is available.
            MapFileCompressor previous = map.compressor;
            try
            {
                map.compressor = new MapFileCompressor(map)
                { compressibilityDecider = new CompressibilityDecider(map) };
                map.compressor.compressibilityDecider.DetermineReferences();
                return new HashSet<string>(map.listerThings.AllThings
                    .Where(t => t.def.isSaveable && !t.IsSaveCompressible()).Select(t => t.ThingID));
            }
            finally { map.compressor = previous; }
        }

        internal static void ValidateSavedThingIds(XmlDocument document, IEnumerable<string> requiredIds)
        {
            HashSet<string> serializedIds = SavedIds(document);
            foreach (string id in requiredIds)
                if (!serializedIds.Contains(id))
                    throw new InvalidDataException($"Map serialization lost {id}.");
        }

        internal static void ValidateRestoredPawnNeeds(XmlDocument document, IEnumerable<Pawn> loadedPawns)
        {
            var pawns = new Dictionary<string, Pawn>();
            foreach (Pawn pawn in loadedPawns) pawns[pawn.ThingID] = pawn;
            // Pawn.ExposeData writes id + needs/needs; use the existing XML, no extra saved state.
            foreach (XmlNode node in document.SelectNodes("//*[id and needs/needs]"))
            {
                string id = node["id"].InnerText;
                if (!pawns.TryGetValue(id, out Pawn pawn) || pawn.needs == null)
                    throw new InvalidDataException($"Archived Pawn {id} or its needs tracker did not load.");
                foreach (XmlNode need in node.SelectNodes("needs/needs/li[def]"))
                {
                    string defName = need["def"].InnerText;
                    if (!pawn.needs.AllNeeds.Any(n => n?.def?.defName == defName))
                        throw new InvalidDataException($"Archived Pawn {id} lost saved need {defName} during loading.");
                }
            }
        }

        // Vanilla's own load silently discards some saved Things (a non-standable building wipes
        // the filth under it), and a partial save may name an object the game no longer holds.
        // Only the consumer knows which absences it accepts; every other absent ID stays fatal.
        internal static List<string> UnspawnedThings(IEnumerable<string> savedIds, IEnumerable<Thing> restored,
            IReadOnlyDictionary<string, Thing> loadedThings, Func<Thing, bool> tolerateUnspawned,
            List<Thing> tolerated, Dictionary<string, int> toleratedByDef)
        {
            var restoredIds = new HashSet<string>(restored.Select(t => t.ThingID));
            var fatal = new List<string>();
            foreach (string id in savedIds)
            {
                if (restoredIds.Contains(id)) continue;
                if (tolerateUnspawned == null || !loadedThings.TryGetValue(id, out Thing thing)
                    || !tolerateUnspawned(thing))
                {
                    fatal.Add(id);
                    continue;
                }
                tolerated.Add(thing);
                toleratedByDef[thing.def.defName] = toleratedByDef.TryGetValue(thing.def.defName, out int count)
                    ? count + 1 : 1;
            }
            return fatal;
        }

        internal static void RegisterExternalReferences(Map restoringMap, ISet<string> reservedIds = null)
        {
            if (LoadedDirectory?.GetValue(Scribe.loader.crossRefs) is not LoadedObjectDirectory directory)
                throw new MissingFieldException("CrossRefHandler.loadedObjectDirectory");
            // Deduplicate the same instance reached through multiple holders. Distinct
            // persistent objects with colliding IDs must still reach vanilla's diagnostics.
            var seen = new HashSet<ILoadReferenceable>(ReferenceComparer.Instance);
            void Register(ILoadReferenceable value)
            {
                if (!CanRegisterExternalReference(value)) return;
                if (reservedIds?.Contains(value.GetUniqueLoadID()) == true)
                    throw new InvalidDataException($"Cannot restore an identity still present in the game: {value.GetUniqueLoadID()}.");
                if (seen.Add(value)) directory.RegisterLoaded(value);
            }
            foreach (ILoadReferenceable value in ExternalReferences(restoringMap)) Register(value);
        }

        // A map archive is only one part of the game save. Acknowledge the exact
        // external objects that the restore path can resolve; unknown IDs still warn.
        internal static void RegisterSavingExternalReferences(IEnumerable<ILoadReferenceable> external,
            IEnumerable<ILoadReferenceable> saved)
        {
            if (!Prefs.DevMode) return;
            var seen = new HashSet<ILoadReferenceable>(saved, ReferenceComparer.Instance);
            foreach (ILoadReferenceable value in external)
                if (CanRegisterExternalReference(value) && seen.Add(value))
                    Scribe.saver.loadIDsErrorsChecker.RegisterDeepSaved(value, "archiveExternal");
        }

        internal static IEnumerable<ILoadReferenceable> ExternalReferences(Map restoringMap)
        {
            var things = new List<Thing>();
            foreach (Faction faction in Find.FactionManager.AllFactionsListForReading) yield return faction;
            if (ModsConfig.IdeologyActive && Find.IdeoManager != null)
                foreach (Ideo ideo in Find.IdeoManager.IdeosListForReading)
                {
                    yield return ideo;
                    foreach (Precept precept in ideo.PreceptsListForReading) yield return precept;
                }
            foreach (DrugPolicy policy in Current.Game.drugPolicyDatabase.AllPolicies) yield return policy;
            foreach (FoodPolicy policy in Current.Game.foodRestrictionDatabase.AllFoodRestrictions) yield return policy;
            foreach (ApparelPolicy policy in Current.Game.outfitDatabase.AllOutfits) yield return policy;
            foreach (ReadingPolicy policy in Current.Game.readingPolicyDatabase.AllReadingPolicies) yield return policy;
            foreach (Tale tale in Find.TaleManager.AllTalesListForReading) yield return tale;
            foreach (Quest quest in Find.QuestManager.QuestsListForReading) yield return quest;
            foreach (WorldObject obj in Find.WorldObjects.AllWorldObjects)
            {
                yield return obj;
                // MapParent contents are handled by the map loop, excluding the source.
                if (obj is IThingHolder holder && !(obj is MapParent))
                {
                    ThingOwnerUtility.GetAllThingsRecursively(holder, things);
                    foreach (Thing thing in things) yield return thing;
                }
            }
            foreach (PocketMapParent parent in Find.World.pocketMaps) yield return parent;
            foreach (Pawn pawn in Find.WorldPawns.AllPawnsAliveOrDead)
            {
                yield return pawn;
                ThingOwnerUtility.GetAllThingsRecursively(pawn, things);
                foreach (Thing thing in things) yield return thing;
            }
            foreach (Battle battle in Find.BattleLog.Battles)
            {
                yield return battle;
                foreach (LogEntry entry in battle.Entries) yield return entry;
            }
            foreach (LogEntry entry in Find.PlayLog.AllEntries) yield return entry;
            foreach (Map other in Find.Maps)
            {
                if (other == restoringMap) continue;
                yield return other;
                things.Clear();
                ThingOwnerUtility.GetAllThingsRecursively(other, things);
                foreach (Thing thing in things) yield return thing;
            }
        }

        internal static bool CanRegisterExternalReference(ILoadReferenceable value)
            => value != null && (!(value is Thing thing)
                || !(thing is Mote) && thing.def != null && thing.def.HasThingIDNumber && thing.thingIDNumber >= 0);

        private static HashSet<string> SavedIds(XmlDocument document)
        {
            var result = new HashSet<string>();
            foreach (XmlNode node in document.SelectNodes("/archivedMap/map/things/*/id"))
                if (!result.Add(node.InnerText)) throw new InvalidDataException($"Duplicate saved Thing ID {node.InnerText}.");
            return result;
        }

        private sealed class ReferenceComparer : IEqualityComparer<ILoadReferenceable>
        {
            internal static readonly ReferenceComparer Instance = new ReferenceComparer();
            public bool Equals(ILoadReferenceable x, ILoadReferenceable y) => ReferenceEquals(x, y);
            public int GetHashCode(ILoadReferenceable value) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
        }
    }
}
