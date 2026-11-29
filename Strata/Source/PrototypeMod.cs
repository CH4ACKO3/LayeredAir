using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using AtmosphereOverhaul.RimWorld;
using AtmosphereOverhaul.Simulation;
using HarmonyLib;
using UnityEngine;
using Verse;
using AOMap = AtmosphereOverhaul.RimWorld.AtmosphereMapComponent;

namespace StrataAOPrototype;

public sealed class PrototypeSettings : ModSettings
{
    public bool enabled = true;
    public float layerHeight = 3f;
    public float verticalDiffusivity = .4f;
    public bool transportMomentum = true;
    public float settlingSpeed = .02f;
    public override void ExposeData()
    {
        Scribe_Values.Look(ref enabled, "enabled", false, forceSave: true);
        Scribe_Values.Look(ref layerHeight, "layerHeight", 3f);
        Scribe_Values.Look(ref verticalDiffusivity, "verticalDiffusivity", .4f);
        Scribe_Values.Look(ref transportMomentum, "transportMomentum", true);
        Scribe_Values.Look(ref settlingSpeed, "settlingSpeed", .02f);
    }
}

public sealed class PrototypeMod : Mod
{
    public static PrototypeSettings Settings;
    public PrototypeMod(ModContentPack content) : base(content)
    {
        Settings = GetSettings<PrototypeSettings>();
        var h = new Harmony("ch4acko3.strataao.prototype");
        StrataFeatures.Patch(h);
        SpaceCompatibility.Patch(h);
        h.Patch(AccessTools.Method(typeof(AOMap), "MapComponentTick"),
            transpiler: new HarmonyMethod(typeof(Hooks), nameof(Hooks.OwnCoarseSchedule)));
        h.Patch(AccessTools.Method(typeof(AOMap), "CompleteFinishedSimulation"),
            transpiler: new HarmonyMethod(typeof(Hooks), nameof(Hooks.DeferStepApplied)));
        h.Patch(AccessTools.PropertyGetter(typeof(AOMap), "SimulationRunning"),
            postfix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.CouplingRunning)));
        h.Patch(AccessTools.Method(typeof(AOMap), "TickTemporalPatch"),
            prefix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.AllowFineStep)));
        h.Patch(AccessTools.Method(typeof(AOMap), "RefreshRuntimeSettings"),
            postfix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.SettingsRefreshed)));
        h.Patch(AccessTools.Method(typeof(MapObstacleMaskBuilder), "Rebuild"),
            postfix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.MaskRebuilt)));
        h.Patch(AccessTools.Method(typeof(AtmosphereOverhaul.Gases.AtmosphereGasManager), "TickGasScheduler"),
            prefix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.AllowGasSchedule)));
        h.Patch(AccessTools.Method(typeof(AtmosphereOverhaul.Gases.AtmosphereGasManager), "TickWorkers"),
            prefix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.AllowGasWorkers)));
        h.Patch(AccessTools.PropertyGetter(typeof(AtmosphereOverhaul.Gases.AtmosphereGasManager), "HasRunningTask"),
            postfix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.GasBatchRunning)));
        h.Patch(AccessTools.Method(typeof(AOMap), "ExposeData"),
            prefix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.BeforeSave)));
        h.Patch(AccessTools.Method(typeof(AOMap), "MapRemoved"),
            prefix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.MapRemoving)));
        h.Patch(AccessTools.Method(typeof(Strata.Building_StairsDown), "ExchangeTemperature"),
            prefix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.AllowStrataHeat)));
        foreach (var method in new[] {
            AccessTools.Method(typeof(RoofGrid), "SetRoof"),
            AccessTools.Method(typeof(TerrainGrid), "SetTerrain"),
            AccessTools.Method(typeof(EdificeGrid), "Register"),
            AccessTools.Method(typeof(EdificeGrid), "Deregister") })
            if (method != null) h.Patch(method, postfix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.TopologyChanged)));
        Log.Message("[StrataAO] Layered atmosphere integration loaded.");
    }
    public override string SettingsCategory() => "CH4_LayeredAir_Settings".Translate();
    public override void DoSettingsWindowContents(Rect rect)
    {
        var list = new Listing_Standard(); list.Begin(rect);
        list.CheckboxLabeled("CH4_LayeredAir_Enable".Translate(), ref Settings.enabled);
        list.Label("CH4_LayeredAir_StrataDescription".Translate(Settings.layerHeight));
        list.Label(Coordinator.Status);
        list.CheckboxLabeled("CH4_LayeredAir_Momentum".Translate(), ref Settings.transportMomentum);
        bool stratification = Settings.settlingSpeed > 0;
        list.CheckboxLabeled("CH4_LayeredAir_Settling".Translate(), ref stratification);
        if (stratification != (Settings.settlingSpeed > 0)) Settings.settlingSpeed = stratification ? .02f : 0;
        list.End();
    }
}

internal static class Hooks
{
    public static IEnumerable<CodeInstruction> DeferStepApplied(IEnumerable<CodeInstruction> codes)
    {
        var original = AccessTools.Method(typeof(AOMap), "RaiseStepApplied");
        var deferred = AccessTools.Method(typeof(Coordinator), nameof(Coordinator.StepApplied));
        foreach (var code in codes)
        {
            if (code.Calls(original)) { code.opcode = OpCodes.Call; code.operand = deferred; }
            yield return code;
        }
    }
    public static IEnumerable<CodeInstruction> OwnCoarseSchedule(IEnumerable<CodeInstruction> codes)
    {
        var running = AccessTools.PropertyGetter(typeof(AOMap), "SimulationRunning");
        int replaced = 0;
        foreach (var code in codes)
        {
            if (code.Calls(running))
            {
                code.opcode = OpCodes.Call;
                code.operand = AccessTools.Method(typeof(Hooks), nameof(CoarseOwnedOrRunning));
                replaced++;
            }
            yield return code;
        }
        if (replaced != 1) throw new InvalidOperationException("Unexpected AO coarse scheduling layout: " + replaced);
    }
    static bool CoarseOwnedOrRunning(AOMap map) => Coordinator.Owns(map) || ShipAtmosphereTransport.IsPacked(map.map) || map.SimulationRunning;
    public static void CouplingRunning(AOMap __instance, ref bool __result) =>
        __result |= Coordinator.CouplingRunning(__instance);
    public static bool AllowFineStep(AOMap __instance) => !Coordinator.Owns(__instance) && !ShipAtmosphereTransport.IsPacked(__instance.map);
    public static bool AllowGasSchedule(object __instance) => !Coordinator.OwnsGas(__instance) && !ShipAtmosphereTransport.IsPackedGas(__instance);
    public static bool AllowGasWorkers(object __instance) => !ShipAtmosphereTransport.IsPackedGas(__instance) && (!Coordinator.OwnsGas(__instance) || GasClock.CallingWorkers);
    public static void GasBatchRunning(object __instance, ref bool __result) => __result |= Coordinator.OwnsGas(__instance) && GasClock.Pending;
    public static void BeforeSave()
    {
        if (Scribe.mode == LoadSaveMode.Saving) Coordinator.FlushForSave();
    }
    public static void MapRemoving(AOMap __instance)
    {
        if (!Coordinator.Owns(__instance)) return;
        Coordinator.Detach();
    }
    public static void SettingsRefreshed(AOMap __instance)
    {
        if (!Coordinator.Owns(__instance)) return;
        AoAccess.Settings(__instance).EnableTemporalPatches = 0f;
    }
    public static void MaskRebuilt(Map __0) => Coordinator.MaskRebuilt(__0.GetComponent<AOMap>());
    public static bool AllowStrataHeat(Strata.Building_StairsDown __instance) => !Coordinator.Owns(__instance.Map) && !ShipAtmosphereTransport.IsPacked(__instance.Map);
    public static void TopologyChanged() => Coordinator.Dirty = true;
}

public sealed class PrototypeGame : GameComponent
{
    public PrototypeGame(Game game) { Coordinator.Reset(true); }
    public override void GameComponentTick() => Coordinator.Tick();
    public override void FinalizeInit() { Coordinator.Reset(); }
    public override void ExposeData() => Coordinator.ExposeData();
}
