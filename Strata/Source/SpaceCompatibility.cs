using HarmonyLib;
using Strata;
using Verse;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Linq;
using RimWorld;
using AOMap = AtmosphereOverhaul.RimWorld.AtmosphereMapComponent;

namespace StrataAOPrototype;

internal static class SpaceCompatibility
{
    [ThreadStatic] static int bulkDepth;
    static readonly HashSet<Map> dirtySplashMaps = new();
    static MethodInfo rebuildSplashes;
    internal static void Patch(Harmony h)
    {
        h.Patch(AccessTools.Method(typeof(GenStep_GravshipUnderdeck), "Generate"),
            prefix: new HarmonyMethod(typeof(SpaceCompatibility), nameof(InitializeDeckTerrain)));
        h.Patch(AccessTools.Method(typeof(AOMap).Assembly.GetType("AtmosphereOverhaul.RimWorld.VacuumEnvironment"), "IsVacuumMap"),
            postfix: new HarmonyMethod(typeof(SpaceCompatibility), nameof(LinkedVacuum)));
        h.Patch(AccessTools.Method(typeof(StrataGravshipLifeSupport), "ExchangeAtmosphereAcrossShaft"),
            prefix: new HarmonyMethod(typeof(SpaceCompatibility), nameof(AllowLegacyExchange)));
        ShipAtmosphereTransport.Patch(h);
        h.Patch(AccessTools.Method(typeof(WorldComponent_StrataGravshipStacks), "ExposeData"),
            transpiler: new HarmonyMethod(typeof(ShipSaveCompatibility), nameof(ShipSaveCompatibility.PreserveLocals)));
        h.Patch(AccessTools.Method(typeof(StrataSessionReset), "Run"),
            postfix: new HarmonyMethod(typeof(ShipSaveCompatibility), nameof(ShipSaveCompatibility.RestoreAfterReset)));
        h.Patch(AccessTools.Method(typeof(StrataGravshipPocketAlign), "ForceSpawnAt"),
            prefix: new HarmonyMethod(typeof(SpaceCompatibility), nameof(MovingExit)),
            finalizer: new HarmonyMethod(typeof(SpaceCompatibility), nameof(MovedExit)));
        h.Patch(AccessTools.Method(typeof(AOMap).Assembly.GetType("AtmosphereOverhaul.RimWorld.WindRoofLoad"), "Rebuild"),
            transpiler: new HarmonyMethod(typeof(SpaceCompatibility), nameof(RoofFoundation)));
        var splashes = GenTypes.GetTypeInAnyAssembly("SimpleFxSplashes.SplashesUtility");
        if (splashes != null)
        {
            rebuildSplashes = AccessTools.Method(splashes, "RebuildCache");
            h.Patch(AccessTools.Method(splashes, "UpdateCache"), prefix: new HarmonyMethod(typeof(SpaceCompatibility), nameof(SplashUpdate)));
            foreach (var name in new[] { "CompleteLanding", "FinishDeferredLanding" })
                h.Patch(AccessTools.Method(typeof(WorldComponent_StrataGravshipStacks), name),
                    prefix: new HarmonyMethod(typeof(SpaceCompatibility), nameof(BeginBulk)),
                    finalizer: new HarmonyMethod(typeof(SpaceCompatibility), nameof(EndBulk)));
        }
    }
    static void InitializeDeckTerrain(Map map)
    {
        if (PrototypeMod.Settings?.enabled != true) return;
        // The silhouette painter only replaces existing deck/void terrain.
        foreach (var cell in map.AllCells)
            if (map.terrainGrid.topGrid[map.cellIndices.CellToIndex(cell)] == null)
                map.terrainGrid.SetTerrain(cell, GravshipDeckUtility.VoidTerrain);
    }
    static void LinkedVacuum(Map map, ref bool __result)
    {
        if (!__result && PrototypeMod.Settings?.enabled == true && map != null && StrataGravshipUtility.IsGravshipLinkedLevel(map))
            __result = StrataGravshipUtility.FindGravshipStackRoot(map)?.Biome?.inVacuum == true;
    }
    static bool AllowLegacyExchange(Map hostMap, Map otherMap) => !(Coordinator.Owns(hostMap) && Coordinator.Owns(otherMap));
    static void MovingExit(Thing thing, out MapPortal __state)
    {
        __state = PocketMapUtility.currentlyGeneratingPortal;
        if (PrototypeMod.Settings?.enabled == true && thing is PocketMapExit exit && exit.entrance != null)
            PocketMapUtility.currentlyGeneratingPortal = exit.entrance;
    }
    static Exception MovedExit(Exception __exception, MapPortal __state)
    { PocketMapUtility.currentlyGeneratingPortal = __state; return __exception; }
    static TerrainDef RoofSupportTerrain(TerrainGrid grid, IntVec3 cell)
    {
        var terrain = grid.TerrainAt(cell);
        if (PrototypeMod.Settings?.enabled != true) return terrain;
        var foundation = grid.FoundationAt(cell);
        if (foundation?.affordances?.Any(a => a.defName == "Substructure") == true) return foundation;
        return terrain?.defName == "Strata_GravshipDeck" ? DefDatabase<TerrainDef>.GetNamed("Substructure") : terrain;
    }
    static IEnumerable<CodeInstruction> RoofFoundation(IEnumerable<CodeInstruction> codes)
    {
        var getter = AccessTools.Method(typeof(TerrainGrid), "TerrainAt", new[] { typeof(IntVec3) });
        foreach (var code in codes)
        {
            if (code.Calls(getter)) { code.opcode = OpCodes.Call; code.operand = AccessTools.Method(typeof(SpaceCompatibility), nameof(RoofSupportTerrain)); }
            yield return code;
        }
    }
    static void BeginBulk(out bool __state) { __state = PrototypeMod.Settings?.enabled == true; if (__state) bulkDepth++; }
    static bool SplashUpdate(Map map)
    { if (bulkDepth == 0) return true; if (map != null) dirtySplashMaps.Add(map); return false; }
    static Exception EndBulk(Exception __exception, bool __state)
    {
        if (__state && --bulkDepth == 0)
        {
            var maps = new List<Map>(dirtySplashMaps); dirtySplashMaps.Clear();
            foreach (var map in maps) rebuildSplashes.Invoke(null, new object[] { map });
        }
        return __exception;
    }
}
