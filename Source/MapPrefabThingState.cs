using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Xml;
using RimWorld;
using Verse;

namespace RimExodus.Maps
{
    public sealed class MapPrefabThingEntry
    {
        public IntVec3 pos;
        public ThingDef def;
        public ThingDef stuff;
        public Rot4 rotation;
        public int hitPoints;
        public int stackCount = 1;
        public string stateXml;
        internal bool replacedStuff;
    }

    /// <summary>原版 Scribe 逐实例保存，整批读取以解析 prefab 内部引用。</summary>
    public static class MapPrefabThingState
    {
        private sealed class Bundle : IExposable
        {
            public List<Thing> things;

            public void ExposeData()
            {
                Scribe_Collections.Look(ref things, "things", LookMode.Deep);
            }
        }

        public static string Capture(Thing thing)
        {
            using var operation = new ScribeOperation();
            string xml = Scribe.saver.DebugOutputFor(thing);
            if (string.IsNullOrWhiteSpace(xml))
                throw new InvalidDataException($"Scribe failed to export {thing}.");
            var document = new XmlDocument();
            document.LoadXml(xml);
            if (document.DocumentElement == null)
                throw new InvalidDataException($"Scribe exported no XML for {thing}.");
            if (thing is Building_Storage storage && storage.GetStoreSettings() != null)
            {
                // 共享储存组属于旧地图；保留建筑当时实际生效的筛选和优先级。
                string settingsXml = SettingsXml(storage.GetStoreSettings());
                var settingsDocument = new XmlDocument();
                settingsDocument.LoadXml(settingsXml);
                XmlElement settings = document.DocumentElement["settings"];
                if (settings == null)
                {
                    settings = document.CreateElement("settings");
                    document.DocumentElement.AppendChild(settings);
                }
                settings.InnerXml = settingsDocument.DocumentElement.InnerXml;
                XmlElement group = document.DocumentElement["storageGroup"];
                if (group != null) group.InnerText = "null";
            }
            return document.DocumentElement.OuterXml;
        }

        public static List<Thing> Instantiate(IReadOnlyList<MapPrefabThingEntry> entries, string label, Faction faction,
            bool clone = true)
            => Instantiate(entries, label, faction, clone, false);

        public static List<Thing> Instantiate(IReadOnlyList<MapPrefabThingEntry> entries, string label, Faction faction,
            bool clone, bool preserveFactions)
            => Instantiate(entries, label, faction, clone, preserveFactions, false, null);

        internal static List<Thing> Instantiate(IReadOnlyList<MapPrefabThingEntry> entries, string label, Faction faction,
            bool clone, bool preserveFactions, bool skipMissingFilters, List<PrefabImportChange> changes,
            Action<int, Thing> thingReidentified = null)
        {
            using var operation = new ScribeOperation(loading: true);
            var result = new List<Thing>();
            if (entries.Count == 0) return result;
            string path = Path.Combine(Path.GetTempPath(), "RimExodus.Maps-Prefab-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                var document = new XmlDocument();
                XmlElement root = document.CreateElement("MapPrefabState");
                document.AppendChild(root);
                XmlElement list = document.CreateElement("things");
                root.AppendChild(list);
                foreach (MapPrefabThingEntry entry in entries)
                {
                    if (string.IsNullOrWhiteSpace(entry.stateXml))
                    {
                        throw new InvalidDataException($"Missing state for {entry.def?.defName} at {entry.pos}.");
                    }
                    var source = new XmlDocument();
                    source.LoadXml(entry.stateXml);
                    XmlElement node = (XmlElement)document.ImportNode(source.DocumentElement, true);
                    if (skipMissingFilters) RemoveMissingFilters(node, entry.pos, changes);
                    node = Rename(document, node, "li");
                    list.AppendChild(node);
                }
                document.Save(path);
                if (Scribe.mode != LoadSaveMode.Inactive)
                    throw new InvalidOperationException("Cannot instantiate a prefab while RimWorld Scribe is active.");
                try
                {
                    Scribe.loader.InitLoading(path);
                    var bundle = new Bundle();
                    bundle.ExposeData();
                    // Scribe knows every deep-loaded object, including turret guns outside IThingHolder.
                    // FinalizeLoading clears this registry; keep it until old-ID references are resolved.
                    IExposable[] loaded = Scribe.loader.crossRefs.crossReferencingExposables.ToArray();
                    if (!clone || preserveFactions)
                    {
                        var ids = new HashSet<string>(loaded.OfType<ILoadReferenceable>()
                            .Where(MapArchive.CanRegisterExternalReference).Select(t => t.GetUniqueLoadID()));
                        MapArchive.RegisterExternalReferences(null, ids);
                    }
                    Scribe.loader.FinalizeLoading();
                    if (clone) Reidentify(loaded, faction, preserveFactions, thingReidentified);
                    result = bundle.things ?? new List<Thing>();
                    if (result.Count != entries.Count || result.Any(t => t == null))
                        throw new InvalidDataException("Scribe returned an incomplete prefab.");
                    for (int i = 0; i < entries.Count; i++)
                    {
                        Thing thing = result[i];
                        MapPrefabThingEntry entry = entries[i];
                        if (thing.def != entry.def)
                            throw new InvalidDataException("Scribe returned a different ThingDef.");
                        if (!entry.replacedStuff) continue;
                        if (thing.Stuff != entry.stuff)
                            throw new InvalidDataException("Scribe did not restore the replacement stuff.");
                        if (thing.def.useHitPoints)
                            thing.HitPoints = Math.Min(thing.HitPoints, thing.MaxHitPoints);
                    }
                }
                finally
                {
                    if (Scribe.mode != LoadSaveMode.Inactive) Scribe.ForceStop();
                }
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"MapPrefab '{label}' Scribe load failed.", ex);
            }
            finally
            {
                try { File.Delete(path); } catch (IOException) { }
            }
            while (result.Count < entries.Count) result.Add(null);
            return result;
        }

        internal static void ReplaceStuff(XmlElement state, ThingDef stuff)
        {
            XmlElement material = state["stuff"];
            if (material == null)
            {
                material = state.OwnerDocument.CreateElement("stuff");
                state.AppendChild(material);
            }
            material.RemoveAll();
            material.InnerText = stuff.defName;
        }

        internal static string CaptureSettings(StorageSettings settings)
        {
            using var operation = new ScribeOperation();
            return SettingsXml(settings);
        }

        private static string SettingsXml(StorageSettings settings)
        {
            // FloatRange writes in the current culture; its native reader expects invariant numbers.
            var previous = CultureInfo.CurrentCulture;
            try { CultureInfo.CurrentCulture = CultureInfo.InvariantCulture; return Scribe.saver.DebugOutputFor(settings); }
            finally { CultureInfo.CurrentCulture = previous; }
        }

        internal static StorageSettings LoadSettings(XmlElement state, bool skip, IntVec3 pos, List<PrefabImportChange> changes)
        {
            using var operation = new ScribeOperation(loading: true);
            var document = new XmlDocument();
            var root = document.CreateElement("root");
            document.AppendChild(root);
            var settings = document.CreateElement("settings");
            root.AppendChild(settings);
            settings.InnerXml = state.InnerXml;
            if (settings["filter"] == null) throw new InvalidDataException("Stockpile has no filter at " + pos);
            var missing = new List<PrefabImportChange>();
            RemoveMissingFilters(root, pos, missing);
            if (!skip && missing.Count > 0) throw new InvalidDataException("Missing stockpile filter Def at " + pos + ": " + missing[0].original);
            changes.AddRange(missing);
            string path = Path.GetTempFileName();
            try
            {
                document.Save(path);
                Scribe.loader.InitLoading(path);
                StorageSettings value = null;
                Scribe_Deep.Look(ref value, "settings");
                Scribe.loader.FinalizeLoading();
                if (value?.filter == null) throw new InvalidDataException("Invalid stockpile settings at " + pos);
                return value;
            }
            finally { File.Delete(path); }
        }

        private static void RemoveMissingFilters(XmlElement state, IntVec3 pos, List<PrefabImportChange> changes)
        {
            foreach (XmlElement filter in state.SelectNodes(".//*[allowedDefs or disallowedSpecialFilters]"))
            {
                RemoveMissingFilterDefs<ThingDef>(filter["allowedDefs"], pos, changes);
                RemoveMissingFilterDefs<SpecialThingFilterDef>(filter["disallowedSpecialFilters"], pos, changes);
            }
        }

        private static void RemoveMissingFilterDefs<T>(XmlElement list, IntVec3 pos, List<PrefabImportChange> changes) where T : Def, new()
        {
            if (list == null) return;
            foreach (XmlElement item in list.ChildNodes.OfType<XmlElement>().ToList())
            {
                if (item.Name != "li") continue;
                string name = item.InnerText;
                string compatibleName = BackCompatibility.BackCompatibleDefName(typeof(T), name, forDefInjections: false, item);
                if (!string.IsNullOrEmpty(compatibleName) && DefDatabase<T>.GetNamedSilentFail(compatibleName) != null)
                    continue;
                changes.Add(new PrefabImportChange("filter " + list.Name, name, null, pos.ToString()));
                list.RemoveChild(item);
            }
        }

        private static XmlElement Rename(XmlDocument document, XmlElement source, string name)
        {
            XmlElement target = document.CreateElement(name);
            foreach (XmlAttribute attribute in source.Attributes)
                target.SetAttribute(attribute.Name, attribute.Value);
            while (source.HasChildNodes)
                target.AppendChild(source.FirstChild);
            return target;
        }

        private static void Reidentify(IReadOnlyList<IExposable> loaded, Faction faction, bool preserveFactions,
            Action<int, Thing> thingReidentified)
        {
            foreach (Thing item in loaded.OfType<Thing>())
            {
                item.questTags = null;
                if (!preserveFactions && item.def.CanHaveFaction) item.SetFactionDirect(faction);
                if (!item.def.HasThingIDNumber) continue;
                int sourceId = item.thingIDNumber;
                item.thingIDNumber = -1;
                ThingIDMaker.GiveIDTo(item);
                thingReidentified?.Invoke(sourceId, item);
            }
            // Verb load IDs contain their owner's Thing ID. Keep the resolved Verb instances/state,
            // but derive their identities again using the same API as vanilla VerbTracker.InitVerbs.
            foreach (VerbTracker tracker in loaded.OfType<VerbTracker>())
            {
                IVerbOwner owner = tracker.directOwner;
                foreach (Verb verb in tracker.AllVerbs)
                {
                    verb.loadID = verb.tool != null
                        ? Verb.CalculateUniqueLoadID(owner, verb.tool, verb.maneuver)
                        : Verb.CalculateUniqueLoadID(owner, owner.VerbProperties.IndexOf(verb.verbProps));
                }
            }
        }
    }
}
