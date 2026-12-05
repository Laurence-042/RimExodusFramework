using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using RimWorld;
using Verse;

namespace RimExodus.Maps
{
    public sealed class PrefabStockpile
    {
        public string name;
        public List<IntVec3> cells = new List<IntVec3>();
        public XmlElement settings;
    }

    public sealed class PrefabAreaData
    {
        public List<IntVec3> home = new List<IntVec3>();
        public List<IntVec3> buildRoof = new List<IntVec3>();
        public List<IntVec3> pollutionClear = new List<IntVec3>();
        public List<PrefabStockpile> stockpiles = new List<PrefabStockpile>();

        internal static PrefabAreaData Capture(MapPrefabDocument doc, Map map)
        {
            var result = new PrefabAreaData();
            var groups = new Dictionary<Zone_Stockpile, PrefabStockpile>();
            foreach (IntVec3 local in doc.mask)
            {
                IntVec3 cell = local + doc.sourceOrigin;
                if (map.areaManager.Home[cell]) result.home.Add(local);
                if (map.areaManager.BuildRoof[cell]) result.buildRoof.Add(local);
                if (map.areaManager.PollutionClear?[cell] == true) result.pollutionClear.Add(local);
                if (map.zoneManager.ZoneAt(cell) is not Zone_Stockpile zone) continue;
                if (!groups.TryGetValue(zone, out var stockpile))
                {
                    var xml = new XmlDocument();
                    xml.LoadXml(MapPrefabThingState.CaptureSettings(zone.GetStoreSettings()));
                    stockpile = new PrefabStockpile { name = zone.label, settings = xml.DocumentElement };
                    groups.Add(zone, stockpile);
                    result.stockpiles.Add(stockpile);
                }
                stockpile.cells.Add(local);
            }
            return result;
        }

        private static List<IntVec3> ReadCells(XmlElement root, string name) =>
            root[name]?.ChildNodes.OfType<XmlElement>().Select(node =>
                ParseHelper.FromString<IntVec3>(node.InnerText)).ToList() ?? new List<IntVec3>();

        internal static PrefabAreaData Read(XmlElement root)
        {
            if (root == null) return null;
            var areas = new PrefabAreaData { home = ReadCells(root, "home"), buildRoof = ReadCells(root, "buildRoof"),
                pollutionClear = ReadCells(root, "pollutionClear") };
            foreach (XmlElement zone in root.SelectNodes("stockpiles/li"))
                areas.stockpiles.Add(new PrefabStockpile { name = zone["name"]?.InnerText,
                    cells = ReadCells(zone, "cells"), settings = zone["settings"] });
            return areas;
        }

        private static void WriteCells(XmlWriter writer, string name, List<IntVec3> cells)
        {
            writer.WriteStartElement(name);
            foreach (var cell in cells) writer.WriteElementString("li", cell.ToString());
            writer.WriteEndElement();
        }

        internal void Write(XmlWriter writer)
        {
            writer.WriteStartElement("areas");
            WriteCells(writer, "home", home);
            WriteCells(writer, "buildRoof", buildRoof);
            WriteCells(writer, "pollutionClear", pollutionClear);
            writer.WriteStartElement("stockpiles");
            foreach (var zone in stockpiles)
            {
                writer.WriteStartElement("li");
                writer.WriteElementString("name", zone.name);
                WriteCells(writer, "cells", zone.cells);
                writer.WriteStartElement("settings");
                zone.settings.WriteContentTo(writer);
                writer.WriteEndElement();
                writer.WriteEndElement();
            }
            writer.WriteEndElement();
            writer.WriteEndElement();
        }

        internal void Validate(MapPrefabDocument doc)
        {
            var mask = new HashSet<IntVec3>(doc.mask);
            if (home == null || buildRoof == null || pollutionClear == null || stockpiles == null || doc.noRoof == null)
                throw new InvalidDataException("Incomplete prefab area lists.");
            if (mask.Count == 0 || mask.Count != doc.mask.Count || mask.Any(c => c.y != 0
                || c.x < 0 || c.z < 0 || c.x >= doc.size.x || c.z >= doc.size.z))
                throw new InvalidDataException("Invalid selection mask for complete prefab areas.");
            void Check(IEnumerable<IntVec3> cells, string layer)
            {
                var seen = new HashSet<IntVec3>();
                foreach (var cell in cells)
                    if (!mask.Contains(cell) || !seen.Add(cell))
                        throw new InvalidDataException($"Invalid or duplicate {layer} cell: {cell}");
            }
            Check(home, "home");
            Check(buildRoof.Concat(doc.noRoof), "roof order");
            Check(pollutionClear, "pollution clearing");
            foreach (var zone in stockpiles)
                if (zone?.cells == null || zone.cells.Count == 0 || zone.name == null || zone.settings?["filter"] == null)
                    throw new InvalidDataException("Incomplete prefab stockpile.");
            Check(stockpiles.SelectMany(zone => zone.cells), "stockpile");
        }
    }

    internal sealed class MapPrefabAreas
    {
        private readonly Map map;
        private readonly Dictionary<IntVec3, IntVec3> targets = new Dictionary<IntVec3, IntVec3>();
        private readonly List<(PrefabStockpile source, StorageSettings settings)> zones = new List<(PrefabStockpile, StorageSettings)>();
        private readonly MapPrefabDocument doc;
        private MapPrefabAreas(Map map, MapPrefabDocument doc) { this.map = map; this.doc = doc; }

        internal static MapPrefabAreas Prepare(MapPrefabDocument doc, Map map, IntVec3 root, Rot4 rotation,
            PrefabPlacement options, List<PrefabImportChange> changes)
        {
            if (doc.areas == null) return null;
            var plan = new MapPrefabAreas(map, doc);
            foreach (var local in doc.mask)
            {
                var cell = root + PrefabUtility.GetAdjustedLocalPosition(local, rotation);
                if (options.ProtectCell?.Invoke(map, cell) != true) plan.targets.Add(local, cell);
            }
            if (map.areaManager.PollutionClear == null && doc.areas.pollutionClear.Any(plan.targets.ContainsKey))
                throw new InvalidDataException("The destination has no pollution clearing area.");
            foreach (var zone in doc.areas.stockpiles)
            {
                foreach (var local in zone.cells)
                    if (plan.targets.TryGetValue(local, out var cell) && map.zoneManager.ZoneAt(cell) is Zone existing
                        && existing is not Zone_Stockpile)
                        throw new InvalidDataException($"Stockpile overlaps {existing.label} at {cell}.");
                var settings = MapPrefabThingState.LoadSettings(zone.settings, doc.SkipMissingFilterDefs, zone.cells[0], changes);
                if (zone.cells.Any(plan.targets.ContainsKey)) plan.zones.Add((zone, settings));
            }
            return plan;
        }

        internal IDisposable Begin() => MapRuntime.Current.Areas.Enter(map, targets.Values);
        internal void Finish()
        {
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            var scope = MapRuntime.Current.Areas;
            scope.Complete(map);
            if (MapGenerator.mapBeingGenerated == map) scope.TrackGeneration(map, targets.Values);
        }

        internal void Apply()
        {
            // SpawnSetup may have changed occupancy since preflight. Native Zone.AddCell only
            // logs a rejection; check the final footprint before removing any existing zone.
            foreach (var (source, _) in zones)
                foreach (var local in source.cells)
                    if (targets.TryGetValue(local, out var cell) &&
                        (cell.GetThingList(map).Any(t => !t.def.CanOverlapZones) ||
                         map.zoneManager.ZoneAt(cell) is Zone existing && existing is not Zone_Stockpile))
                        throw new InvalidDataException($"Cannot place stockpile {source.name} at {cell}.");

            var home = new HashSet<IntVec3>(doc.areas.home);
            var build = new HashSet<IntVec3>(doc.areas.buildRoof);
            var remove = new HashSet<IntVec3>(doc.noRoof);
            var clear = new HashSet<IntVec3>(doc.areas.pollutionClear);
            var manager = map.areaManager;
            foreach (var pair in targets)
            {
                var cell = pair.Value;
                manager.Home[cell] = home.Contains(pair.Key);
                manager.BuildRoof[cell] = build.Contains(pair.Key);
                manager.NoRoof[cell] = remove.Contains(pair.Key);
                if (manager.PollutionClear != null) manager.PollutionClear[cell] = clear.Contains(pair.Key);
                if (map.zoneManager.ZoneAt(cell) is Zone_Stockpile old) old.RemoveCell(cell);
            }
            foreach (var (source, settings) in zones)
            {
                var zone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
                zone.label = source.name;
                zone.settings = settings;
                settings.owner = zone;
                map.zoneManager.RegisterZone(zone);
                foreach (var local in source.cells)
                    if (targets.TryGetValue(local, out var cell))
                    {
                        zone.AddCell(cell);
                        if (map.zoneManager.ZoneAt(cell) != zone)
                            throw new InvalidDataException($"Stockpile {zone.label} rejected cell {cell}.");
                    }
            }
        }
    }
}
