using HarmonyLib;
using RimExodus.Maps;
using RimWorld;
using Verse;

internal static class PrefabAreaChecks
{
    private static bool Skip() => false;
    private static bool TestPresetName(ref string __result) { __result = "Stockpile"; return false; }

    internal static void Initialize(Map map)
    {
        map.zoneManager = new ZoneManager(map);
        map.areaManager = new AreaManager(map);
        map.thingGrid = new ThingGrid(map);
        map.listerFilthInHomeArea = new ListerFilthInHomeArea(map);
        foreach (Area area in new Area[] {new Area_Home(), new Area_BuildRoof(), new Area_NoRoof(), new Area_PollutionClear()})
        {
            area.areaManager = map.areaManager;
            AccessTools.Field(typeof(Area), "innerGrid").SetValue(area, new BoolGrid(map));
            map.areaManager.AllAreas.Add(area);
        }
    }

    internal static void Run() => PrefabEnvironmentChecks.Run(CheckPlacement);

    private static void CheckPlacement(Map map, Harmony harmony)
    {
        void Check(bool ok, string label) { if (!ok) throw new Exception("Prefab areas: " + label); }
        IntVec3 C(int x, int z) => new(x, 0, z);
        var source = new[] { C(4,4), C(6,4), C(5,5), C(6,5) };
        var manager = map.areaManager;
        manager.Home[source[0]] = true;
        manager.BuildRoof[source[1]] = true;
        manager.NoRoof[source[2]] = true;
        manager.PollutionClear[source[2]] = true;
        var doc = MapPrefabDocument.FromXml(MapPrefabs.Capture(map, new CellSelection(source), "area roundtrip").ToXml());
        for (int turn = 0; turn < 4; turn++)
        {
            var rotation = new Rot4(turn);
            var position = C(23,23);
            var root = PrefabUtility.GetRoot(doc.BuildPrefabDef(), position, rotation);
            IntVec3 At(IntVec3 c) => root + PrefabUtility.GetAdjustedLocalPosition(c - doc.sourceOrigin, rotation);
            var hole = At(C(5,4));
            manager.Home[hole] = true;
            foreach (var c in source)
            {
                manager.Home[At(c)] = true;
                manager.NoRoof[At(c)] = true;
                manager.PollutionClear[At(c)] = true;
            }
            var result = MapPrefabs.Rebuild(doc, map, position, rotation, new PrefabPlacement());
            Check(result.Success, string.Join(", ", result.Errors));
            foreach (var c in source)
                Check(manager.Home[At(c)] == manager.Home[c] && manager.NoRoof[At(c)] == manager.NoRoof[c]
                    && manager.BuildRoof[At(c)] == manager.BuildRoof[c]
                    && manager.PollutionClear[At(c)] == manager.PollutionClear[c], "rotated cell " + c);
            Check(manager.Home[hole], "hole preserved");
        }
        var single = new MapPrefabDocument { size = new IntVec2(1,1), mask = new(){IntVec3.Zero}, areas = new PrefabAreaData() };
        var blank = C(29,26);
        manager.Home[blank] = true;
        manager.PollutionClear[blank] = true;
        manager.BuildRoof[blank] = true;
        var protectedResult = MapPrefabs.Rebuild(single,map,blank,Rot4.North,new PrefabPlacement { ProtectCell = (_,cell) => cell == blank });
        Check(protectedResult.Success && manager.Home[blank] && manager.PollutionClear[blank] && manager.BuildRoof[blank], "protected prior settings");
        var emptyResult = MapPrefabs.Rebuild(MapPrefabDocument.FromXml(single.ToXml()), map, blank, Rot4.North,new PrefabPlacement());
        Check(emptyResult.Success && !manager.Home[blank] && !manager.PollutionClear[blank] && !manager.BuildRoof[blank], "authoritative empty layer");
        var pollution = manager.PollutionClear;
        manager.AllAreas.Remove(pollution);
        single.areas.pollutionClear.Add(IntVec3.Zero);
        manager.Home[blank] = true;
        Check(!MapPrefabs.Rebuild(single,map,blank,Rot4.North,new PrefabPlacement()).Success && manager.Home[blank], "missing pollution area preflight");
        manager.AllAreas.Add(pollution);
        CheckStockpiles(map, harmony, Check);
        CheckAutoAreas(map, harmony, Check);
        var duplicate = doc.areas.home[0];
        doc.areas.home.Add(duplicate);
        try { doc.ToXml(); throw new Exception("duplicate area cell accepted"); } catch (InvalidDataException) { }
        doc.areas.home.RemoveAt(doc.areas.home.Count - 1);
        doc.areas.home.Add(new IntVec3(20,0,20));
        try { doc.ToXml(); throw new Exception("outside area cell accepted"); } catch (InvalidDataException) { }
        doc.areas.home.RemoveAt(doc.areas.home.Count - 1);
        doc.areas.buildRoof.Add(doc.noRoof[0]);
        try { doc.ToXml(); throw new Exception("conflicting roof order accepted"); } catch (InvalidDataException) { }
        Console.WriteLine("Complete prefab areas passed: XML, rotations, stockpiles, filters and automatic area jobs.");
    }

    private static void CheckStockpiles(Map map, Harmony harmony, Action<bool,string> check)
    {
        var skip = new HarmonyMethod(typeof(PrefabAreaChecks), nameof(Skip));
        harmony.Patch(AccessTools.Method(typeof(ZonePresetNames), nameof(ZonePresetNames.PresetName)),
            prefix: new HarmonyMethod(typeof(PrefabAreaChecks), nameof(TestPresetName)));
        // The game loads stockpile presets, translations, lessons and mesh definitions during startup.
        harmony.Patch(AccessTools.Method(typeof(StorageSettings), nameof(StorageSettings.SetFromPreset)), prefix: skip);
        harmony.Patch(AccessTools.Method(typeof(LessonAutoActivator), nameof(LessonAutoActivator.TeachOpportunity),
            new[]{typeof(ConceptDef),typeof(OpportunityType)}), prefix: skip);
        harmony.Patch(AccessTools.Method(typeof(MapDrawer), nameof(MapDrawer.MapMeshDirty),
            new[]{typeof(IntVec3),typeof(ulong)}), prefix: skip);
        var game = Current.Game;
        game.uniqueIDsManager = new UniqueIDsManager();
        game.playSettings = new PlaySettings();
        map.haulDestinationManager = new HaulDestinationManager(map);
        map.listerHaulables = new ListerHaulables(map);
        map.listerMergeables = new ListerMergeables(map);
        map.mapDrawer = (MapDrawer)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MapDrawer));
        MapMeshFlagDefOf.Zone ??= new MapMeshFlagDef();
        var item = new ThingDef { defName = "PrefabAreaStoredItem", category = ThingCategory.Item };
        DefDatabase<ThingDef>.Add(item);
        var special = new SpecialThingFilterDef { defName = "PrefabAreaSpecialFilter" };
        DefDatabase<SpecialThingFilterDef>.Add(special);
        var fixedSettings = new StorageSettings();
        fixedSettings.filter.SetAllow(item, true);
        var cache = AccessTools.Field(typeof(StorageSettings), "cachedEverStorableFixedSettings");
        object old = cache.GetValue(null);
        cache.SetValue(null, fixedSettings);
        try
        {
            Zone_Stockpile Zone(string label, StoragePriority priority, params IntVec3[] cells)
            {
                var zone = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager) { label = label };
                zone.settings.Priority = priority;
                map.zoneManager.RegisterZone(zone);
                foreach (var c in cells) zone.AddCell(c);
                return zone;
            }
            var c = new IntVec3(9,0,10);
            var d = c + IntVec3.East;
            var a = Zone("Medical", StoragePriority.Critical, c, c + IntVec3.North);
            var b = Zone("Bulk", StoragePriority.Low, d);
            a.settings.filter.SetAllow(item, true);
            a.settings.filter.SetAllow(special, false);
            a.settings.filter.AllowedHitPointsPercents = new FloatRange(.45f,.9f);
            a.settings.filter.AllowedQualityLevels = new QualityRange(QualityCategory.Good, QualityCategory.Excellent);
            var source = MapPrefabs.Capture(map, new CellSelection(new[]{c,d}), "stores");
            var doc = MapPrefabDocument.FromXml(source.ToXml());
            check(doc.areas.stockpiles.Count == 2 && doc.areas.stockpiles.All(z => z.cells.Count == 1), "zone intersections");
            Zone_Stockpile Place(int x, Rot4 rotation, int z = 10)
            {
                var position = new IntVec3(x,0,z);
                var root = PrefabUtility.GetRoot(doc.BuildPrefabDef(), position, rotation);
                var adjacent = root + PrefabUtility.GetAdjustedLocalPosition(IntVec3.East, rotation);
                var outside = root + (adjacent.z == root.z ? IntVec3.North : IntVec3.East);
                var previous = Zone("crossing", StoragePriority.Normal, outside, root);
                var result = MapPrefabs.Rebuild(doc,map,position,rotation,new PrefabPlacement());
                check(result.Success,string.Join(", ", result.Errors));
                var left = (Zone_Stockpile)map.zoneManager.ZoneAt(root);
                var right = (Zone_Stockpile)map.zoneManager.ZoneAt(adjacent);
                check(left != right && left.label == a.label && right.label == b.label && previous == map.zoneManager.ZoneAt(outside)
                    && previous.CellCount == 1, "adjacent and cross-boundary stockpiles");
                check(left.settings.Priority == StoragePriority.Critical && right.settings.Priority == StoragePriority.Low
                    && left.settings.AllowedToAccept(item) && !right.settings.AllowedToAccept(item)
                    && !left.settings.filter.Allows(special) && right.settings.filter.Allows(special)
                    && left.settings.owner == left && left.settings.filter.AllowedHitPointsPercents == a.settings.filter.AllowedHitPointsPercents
                    && left.settings.filter.AllowedQualityLevels == a.settings.filter.AllowedQualityLevels,
                    $"effective settings {left.settings.Priority}/{right.settings.Priority}, accept {left.settings.AllowedToAccept(item)}/{right.settings.AllowedToAccept(item)}, " +
                    $"HP {left.settings.filter.AllowedHitPointsPercents} vs {a.settings.filter.AllowedHitPointsPercents}, " +
                    $"quality {left.settings.filter.AllowedQualityLevels} vs {a.settings.filter.AllowedQualityLevels}");
                return left;
            }
            var first = Place(16, Rot4.North);
            var second = Place(24, Rot4.East);
            Place(16, Rot4.South, 16);
            Place(24, Rot4.West, 16);
            second.settings.filter.SetAllow(item,false);
            check(first.settings.filter.Allows(item), "cloned filter independence");
            string badXml = doc.ToXml().Replace(item.defName, "AbsentPrefabAreaItem");
            var bad = MapPrefabDocument.FromXml(badXml);
            check(!MapPrefabs.Rebuild(bad,map,new IntVec3(32,0,10),Rot4.North,new PrefabPlacement()).Success,
                "strict missing item rejected");
            string path = Path.GetTempFileName();
            try
            {
                File.WriteAllText(path,badXml);
                var tolerant = MapPrefabDocument.Load(path,new PrefabImportOptions { SkipMissingFilterDefs = true });
                var result = MapPrefabs.Rebuild(tolerant,map,new IntVec3(32,0,10),Rot4.North,new PrefabPlacement());
                check(result.Success, "tolerant stockpile filter: " + string.Join(", ",result.Errors));
            }
            finally { File.Delete(path); }
            var growing = new Zone_Growing { zoneManager = map.zoneManager, label = "Garden" };
            var conflictPosition = new IntVec3(33,0,15);
            var conflictCell = PrefabUtility.GetRoot(doc.BuildPrefabDef(),conflictPosition,Rot4.North);
            map.zoneManager.RegisterZone(growing);
            growing.AddCell(conflictCell);
            var conflict = MapPrefabs.Rebuild(doc,map,conflictPosition,Rot4.North,new PrefabPlacement());
            check(!conflict.Success && map.zoneManager.ZoneAt(conflictCell) == growing
                && map.zoneManager.ZoneAt(conflictCell + IntVec3.East) == null, "other zone conflict rejected before writes");
            var overlap = doc.areas.stockpiles[0].cells[0];
            doc.areas.stockpiles[1].cells.Add(overlap);
            try { doc.ToXml(); throw new Exception("overlapping stockpiles accepted"); } catch (InvalidDataException) { }
        }
        finally { cache.SetValue(null, old); }
    }

    private static void CheckAutoAreas(Map map, Harmony harmony, Action<bool,string> check)
    {
        foreach (var patch in new[]{typeof(PrefabAutoRoofPatch),typeof(PrefabZoneHomePatch),typeof(PrefabBuildingHomePatch)})
            harmony.CreateClassProcessor(patch).Patch();
        var c = new IntVec3(4,0,4);
        var room = c.GetRoom(map);
        map.autoBuildRoofAreaSetter = new AutoBuildRoofAreaSetter(map);
        var queue = (List<Room>)AccessTools.Field(typeof(AutoBuildRoofAreaSetter),"queuedGenerateRooms").GetValue(map.autoBuildRoofAreaSetter);
        var area = MapRuntime.Current.Areas;
        map.autoBuildRoofAreaSetter.TryGenerateAreaFor(room);
        using (area.Enter(map,new[]{c}))
        {
            map.autoBuildRoofAreaSetter.TryGenerateAreaFor(room);
            check(queue.Count == 1, "import does not add an automatic roof request or remove existing work");
            using (area.Enter(map,new[]{c})) check(area.IsPlacing(map),"nested scope");
            check(area.IsPlacing(map), "outer scope survives nested scope");
        }
        area.TrackGeneration(map,new[]{c});
        map.autoBuildRoofAreaSetter.TryGenerateAreaFor(room);
        check(queue.Count == 1, "generation room rebuild");
        area.FinishGeneration(map);
        map.autoBuildRoofAreaSetter.TryGenerateAreaFor(room);
        check(queue.Count == 2 && !area.IsPlacing(map), "normal roofing after placement");
        var unrelated = new IntVec3(4,0,6).GetRoom(map);
        map.autoBuildRoofAreaSetter.TryGenerateAreaFor(unrelated);
        var single = new MapPrefabDocument { size = new IntVec2(1,1), mask = new(){IntVec3.Zero}, areas = new PrefabAreaData() };
        var replaced = MapPrefabs.Rebuild(single,map,c,Rot4.North,new PrefabPlacement());
        check(replaced.Success && queue.SequenceEqual(new[]{unrelated}), "only superseded roof requests retired");
        map.autoBuildRoofAreaSetter.ResolveQueuedGenerateRoofs();
        check(queue.Count == 0, "native roof queue drains");
        var zone = map.zoneManager.AllZones.OfType<Zone_Stockpile>().First();
        var target = new IntVec3(15,0,33);
        var edge = target + IntVec3.East;
        var blank = new MapPrefabDocument { size = new IntVec2(1,1), mask = new(){IntVec3.Zero}, areas = new PrefabAreaData() };
        var previousState = Current.ProgramState;
        Current.ProgramState = ProgramState.Playing;
        try
        {
            var options = new PrefabPlacement { Completed = (_,_,_,_) =>
            {
                AutoHomeAreaMaker.Notify_ZoneCellAdded(target,zone);
                check(!map.areaManager.Home[target] && !map.areaManager.Home[edge], "no automatic home across selection edge");
            }};
            check(MapPrefabs.Rebuild(blank,map,target,Rot4.North,options).Success, "home scope encloses completion callback");
            options.Completed = (_,_,_,_) => throw new InvalidOperationException("injected callback failure");
            try { MapPrefabs.Rebuild(blank,map,target,Rot4.North,options); throw new Exception("callback did not fail"); }
            catch (InvalidOperationException e) when (e.Message == "injected callback failure") { }
            AutoHomeAreaMaker.Notify_ZoneCellAdded(target,zone);
            check(map.areaManager.Home[edge] && !area.IsPlacing(map), "ordinary home expansion restored after failure");
        }
        finally { Current.ProgramState = previousState; }
    }
}
