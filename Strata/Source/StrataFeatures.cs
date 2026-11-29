using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using AtmosphereOverhaul.Gases;
using HarmonyLib;
using Strata;
using Verse;
using SA = Strata.AtmosphereMapComponent;

namespace StrataAOPrototype;

internal static class StrataFeatures
{
    internal const float Scale = 255;
    static readonly Queue<Action> edits = new();
    static List<int> initialized = new();
    static int nextCycle, nextLifeSupport;
    static IntVec3[] ignitionCells;
    static Map firestormMap;
    static Room firestormRoom;
    static int[] firestormCells;
    static bool metabolism, drainingSeeds;
    [ThreadStatic] static bool fullGasPass;
    static readonly Dictionary<StrataGasDef, AtmosphereGasDef> bindings = new();
    static readonly Action<SA> Register = Native("EnsureBuildingCompsRegistered"),
        Methane = Native("ProcessAnimalMethane"), Steam = Native("ProcessGeyserSteam"),
        Seeds = Native("DrainPendingSeeds"), Metabolize = Native("ProcessRoomBreathingAndPlants");
    static readonly MethodInfo Ignite = AccessTools.Method(typeof(SA), "Ignite");
    static readonly Type CloudType = AccessTools.Inner(typeof(SA), "Cloud");
    static readonly FieldInfo CloudDensity = AccessTools.Field(CloudType, "density"), CloudSample = AccessTools.Field(CloudType, "sample"), CloudCells = AccessTools.Field(CloudType, "cells");
    static readonly Action<AtmosphereGasManager, int> Revision = AccessTools.MethodDelegate<Action<AtmosphereGasManager, int>>(AccessTools.PropertySetter(typeof(AtmosphereGasManager), "ManagedRevision"));
    static Action<SA> Native(string name) => AccessTools.MethodDelegate<Action<SA>>(AccessTools.Method(typeof(SA), name));
    static HarmonyMethod Hook(string name) => new(typeof(StrataFeatures), name);
    internal static void Patch(Harmony h)
    {
        LegacyClouds.Patch(h);
        foreach (string name in new[] { "MapComponentTick", "MapComponentUpdate", "MapComponentOnGUI" })
            h.Patch(AccessTools.Method(typeof(SA), name), prefix: Hook(nameof(AllowLegacy)));
        h.Patch(AccessTools.Method(typeof(SA), "DensityInRoom", new[] { typeof(Room), typeof(StrataGasDef) }), prefix: Hook(nameof(ReadRoom)));
        h.Patch(AccessTools.Method(typeof(SA), "EffectiveBreathDensity"), prefix: Hook(nameof(ReadRoom)));
        h.Patch(AccessTools.Method(typeof(SA), "DensityAtCell"), prefix: Hook(nameof(ReadCell)));
        h.Patch(AccessTools.Method(typeof(SA), "TryGetRoomDensity"), prefix: Hook(nameof(ReadMix)));
        h.Patch(AccessTools.Method(typeof(SA), "EnsureRoomDensity"), prefix: Hook(nameof(ReadMix)));
        h.Patch(AccessTools.Method(typeof(SA), "WriteRoomDensity"), prefix: Hook(nameof(WriteMix)));
        h.Patch(AccessTools.Method(typeof(SA), "AddGasToRoom"), prefix: Hook(nameof(AddRoom)));
        h.Patch(AccessTools.Method(typeof(SA), "ConsumeGasFromRoom"), prefix: Hook(nameof(ConsumeRoom)));
        h.Patch(AccessTools.Method(typeof(SA), "AddGasBurst"), prefix: Hook(nameof(Burst)));
        h.Patch(AccessTools.Method(typeof(SA), "DebugSetGas"), prefix: Hook(nameof(SetGas)));
        h.Patch(AccessTools.Method(typeof(SA), "ClearAll"), prefix: Hook(nameof(Clear)));
        h.Patch(AccessTools.Method(typeof(SA), "TryGetWorstCloud"), prefix: Hook(nameof(Worst)));
        h.Patch(AccessTools.Method(typeof(IncidentWorker_GasFirestorm), "TryFindGasRoom"), postfix: Hook(nameof(FirestormTarget)));
        h.Patch(AccessTools.Method(typeof(IncidentWorker_GasFirestorm), "ClearDeepGas"), prefix: Hook(nameof(ClearFirestorm)));
        h.Patch(AccessTools.Method(typeof(SA), "FindOpenFlame"), prefix: Hook(nameof(FirestormFlame)));
        h.Patch(Ignite, transpiler: Hook(nameof(IgnitionFootprint)));
        h.Patch(AccessTools.Method(typeof(IncidentWorker_GasFirestorm), "TryExecuteWorker"), transpiler: Hook(nameof(IgnitionFootprint)));
        h.Patch(AccessTools.Method(typeof(Building_StairsDown), "ExchangeGravshipAtmosphere"), prefix: new HarmonyMethod(typeof(Hooks), nameof(Hooks.AllowStrataHeat)));
        foreach (var type in new[] { typeof(CompGravshipOxygenTank), typeof(CompGravshipOxygenReclaimer) })
            h.Patch(AccessTools.Method(type, "CompTickRare"), transpiler: Hook(nameof(OxygenDeviceEnabled)));
        foreach (string name in new[] { "IsHibernating", "ShouldThrottleAmbient", "ShouldReduceAtmosphere", "LiteAtmosphereOnMap" })
            h.Patch(AccessTools.Method(typeof(StrataLevelPerfUtility), name), prefix: Hook(nameof(FullGasActivity)));
        h.Patch(AccessTools.Method(typeof(StrataLevelPerfUtility), "ShouldAffectAnimalGasHarm"), prefix: Hook(nameof(FullGasAnimals)));
        h.Patch(AccessTools.Method(typeof(StrataLevelPerfUtility), "BreathPlantsPerBatch"), prefix: Hook(nameof(FullGasPlants)));
    }
    static bool FullGasActivity(Map map, ref bool __result)
    { if (!fullGasPass || !Coordinator.Owns(map)) return true; __result = false; return false; }
    static bool FullGasAnimals(Map map, ref bool __result)
    { if (!fullGasPass || !Coordinator.Owns(map)) return true; __result = true; return false; }
    static bool FullGasPlants(Map map, ref int __result)
    { if (!fullGasPass || !Coordinator.Owns(map)) return true; __result = int.MaxValue; return false; }
    static bool Handle(SA a) => Coordinator.Owns(a.map);
    static bool AllowLegacy(SA __instance) => !Coordinator.Owns(__instance.map) && !ShipAtmosphereTransport.IsPacked(__instance.map);
    internal static AtmosphereGasDef Binding(StrataGasDef gas)
    {
        if (gas == null || gas == StrataGasDefOf.Strata_Oxygen) return null;
        if (!bindings.TryGetValue(gas, out var def))
            bindings[gas] = def = DefDatabase<AtmosphereGasDef>.GetNamed(gas == StrataGasDefOf.Strata_Smoke ? "AO_BlindSmoke" : "CH4_AO_" + gas.defName);
        return def;
    }
    internal static Layer LayerFor(Map map) => Coordinator.Layers?.FirstOrDefault(l => l.Map == map);
    static int[] Cells(Room room, IntVec3? origin = null)
    {
        if (room == null) return Array.Empty<int>();
        var all = new HashSet<int>(room.Cells.Where(c => c.InBounds(room.Map)).Select(c => room.Map.cellIndices.CellToIndex(c)));
        var layer = LayerFor(room.Map);
        if (!origin.HasValue || layer == null) return all.ToArray();
        var start = GenRadial.RadialCellsAround(origin.Value, 1.5f, true).FirstOrDefault(c => c.InBounds(room.Map) && all.Contains(room.Map.cellIndices.CellToIndex(c)) && Topology.Air(layer, room.Map.cellIndices.CellToIndex(c)), IntVec3.Invalid);
        if (!start.IsValid) return Array.Empty<int>();
        var reached = new HashSet<int>(); var queue = new Queue<int>(); int width = layer.Engine.Width;
        void Add(int cell) { if (all.Contains(cell) && Topology.Air(layer, cell) && reached.Add(cell)) queue.Enqueue(cell); }
        Add(room.Map.cellIndices.CellToIndex(start));
        while (queue.Count > 0)
        {
            int c = queue.Dequeue();
            if (c % width > 0 && layer.Engine.FaceOpenX[c - 1] > .001f) Add(c - 1);
            if (c % width + 1 < width && layer.Engine.FaceOpenX[c] > .001f) Add(c + 1);
            if (c >= width && layer.Engine.FaceOpenZ[c - width] > .001f) Add(c - width);
            if (c + width < layer.Engine.Size && layer.Engine.FaceOpenZ[c] > .001f) Add(c + width);
        }
        return reached.ToArray();
    }
    internal static float Cell(Layer layer, int c, StrataGasDef gas)
    {
        if (gas == null || layer == null || (uint)c >= (uint)layer.Engine.Size) return 0;
        if (gas == StrataGasDefOf.Strata_Oxygen)
        {
            bool held = Monitor.TryEnter(AoAccess.EngineLock(layer.Atmosphere));
            try { return held ? (layer.Engine.Oxygen.Read[c] + (AoAccess.OxygenResidual(layer.Engine)?[c] ?? 0)) / 100f : layer.Engine.OxygenSnapshot[c] / 100f; }
            finally { if (held) Monitor.Exit(AoAccess.EngineLock(layer.Atmosphere)); }
        }
        var def = Binding(gas);
        return (float)(Coordinator.Trace?.ReadCell(layer, c, def) ?? (def.storageMode == AtmosphereGasStorageMode.ManagedScalar
            ? AoAccess.Gases(layer.Atmosphere).ManagedDensity(def)?[c] ?? 0 : layer.Map.gasGrid.DensityAt(layer.Map.cellIndices.IndexToCell(c), def.backingVanillaGasType))) / Scale;
    }
    internal static float Mean(Room room, StrataGasDef gas)
    {
        var l = room == null ? null : LayerFor(room.Map); if (l == null) return 0;
        double sum = 0; int count = 0;
        foreach (var cell in room.Cells)
        { int c = l.Map.cellIndices.CellToIndex(cell); if (Topology.Air(l, c)) { sum += Cell(l, c, gas); count++; } }
        return count == 0 ? 0 : (float)(sum / count);
    }
    static bool ReadRoom(SA __instance, Room room, StrataGasDef gas, ref float __result)
    { if (!Handle(__instance)) return true; __result = Mean(room, gas); return false; }
    static bool ReadCell(SA __instance, IntVec3 cell, StrataGasDef gas, ref float __result)
    { if (!Handle(__instance)) return true; __result = cell.InBounds(__instance.map) ? Cell(LayerFor(__instance.map), __instance.map.cellIndices.CellToIndex(cell), gas) : 0; return false; }
    static bool ReadMix(SA __instance, Room room, ref float[] density, ref bool __result)
    {
        if (!Handle(__instance)) return true;
        density = new float[DefDatabase<StrataGasDef>.DefCount]; __result = room != null;
        if (room != null) foreach (var gas in SA.Gases) density[gas.index] = Mean(room, gas);
        return false;
    }
    static void Enqueue(Map map, int[] cells, StrataGasDef gas, float amount, bool set, bool supply = false)
    {
        edits.Enqueue(() =>
        {
            var layer = LayerFor(map); if (layer == null || gas == null) return;
            foreach (int c in cells)
            {
                if (!Topology.Air(layer, c)) continue;
                float old = Cell(layer, c, gas), value = Math.Clamp(set ? amount : old + amount, 0, gas == StrataGasDefOf.Strata_DeepGas ? 3 : 1);
                if (gas == StrataGasDefOf.Strata_Oxygen)
                {
                    var e = layer.Engine;
                    if (supply && amount > 0 && e.AmbientSurfacePressurePa < 1000)
                    {
                        // Strata's fraction dose is measured against one bar of air.
                        float p = AoAccess.AbsolutePressure(e, c);
                        float added = Math.Clamp(amount * 100000, 0, Math.Max(0, 100000 - p));
                        if (added > 0)
                        {
                            value = (old * p + added) / (p + added);
                            AoAccess.AddPublishedPressure(e, c, added);
                        }
                    }
                    e.AddOxygenPercent(c, (value - old) * 100);
                }
                else Coordinator.Trace.WriteCell(layer, c, Binding(gas), value * Scale);
            }
            if (supply && amount > 0 && !layer.Engine.CompressibleActive && layer.Engine.AmbientSurfacePressurePa < 1000)
                AoAccess.RebuildOddities(layer.Engine);
        });
    }
    static bool AddRoom(SA __instance, Room room, StrataGasDef gas, float amount, IntVec3 sample)
    { if (!Handle(__instance)) return true; if (amount > 0 && room != null && (!metabolism || gas != StrataGasDefOf.Strata_Oxygen) && (!drainingSeeds || !AtmosphericMix.IsAtmosphericComponent(gas))) Enqueue(__instance.map, Cells(room, sample), gas, amount, false, gas == StrataGasDefOf.Strata_Oxygen); return false; }
    static bool ConsumeRoom(SA __instance, Room room, StrataGasDef gas, float amount)
    { if (!Handle(__instance)) return true; if (amount > 0 && room != null && (!metabolism || gas != StrataGasDefOf.Strata_Oxygen)) Enqueue(__instance.map, Cells(room), gas, -amount, false); return false; }
    static bool Burst(SA __instance, Room room, StrataGasDef gas, float density, IntVec3 sample)
    { return AddRoom(__instance, room, gas, density, sample); }
    static bool SetGas(SA __instance, IntVec3 cell, StrataGasDef gas, float density)
    { if (!Handle(__instance)) return true; if (cell.InBounds(__instance.map)) Enqueue(__instance.map, Cells(cell.GetRoom(__instance.map), cell), gas, density, true); return false; }
    static bool WriteMix(SA __instance, Room room, float[] density)
    {
        if (!Handle(__instance)) return true;
        if (room != null && density != null) foreach (var gas in SA.Gases) if (gas.index < density.Length) Enqueue(__instance.map, Cells(room), gas, density[gas.index], true);
        return false;
    }
    static bool Clear(SA __instance)
    {
        if (!Handle(__instance)) return true;
        int[] cells = Enumerable.Range(0, __instance.map.cellIndices.NumGridCells).ToArray();
        foreach (var gas in SA.Gases) Enqueue(__instance.map, cells, gas, Ambient(gas), true);
        return false;
    }
    static void FirestormTarget(Map map, ref IntVec3 cell, Room room, bool __result)
    {
        if (!__result || !Coordinator.Owns(map)) return;
        var layer = LayerFor(map);
        cell = room.Cells.FirstOrDefault(c => Cell(layer, map.cellIndices.CellToIndex(c), StrataGasDefOf.Strata_DeepGas) >= .35f, cell);
        firestormMap = map; firestormRoom = room; firestormCells = Cells(room, cell);
    }
    static bool ClearFirestorm(SA atmosphere, Room room)
    {
        if (!Handle(atmosphere)) return true;
        // The explosion may have invalidated the native Room before fuel clearing.
        var cells = firestormMap == atmosphere.map && firestormRoom == room ? firestormCells : Cells(room);
        Enqueue(atmosphere.map, cells, StrataGasDefOf.Strata_DeepGas, 0, true);
        firestormMap = null; firestormRoom = null; firestormCells = null;
        return false;
    }
    static bool FirestormFlame(Room room, ref Thing __result)
    {
        if (room != firestormRoom || firestormMap == null || firestormCells == null || !Coordinator.Owns(firestormMap)) return true;
        var cells = new HashSet<int>(firestormCells); var layer = LayerFor(firestormMap);
        __result = firestormMap.listerThings.AllThings.FirstOrDefault(t =>
        {
            if (!t.Spawned || !SA.IsIgnitionSource(t)) return false;
            var port = Topology.PortCell(layer, t.Position);
            return port.IsValid && cells.Contains(firestormMap.cellIndices.CellToIndex(port));
        });
        return false;
    }
    static bool Worst(SA __instance, StrataGasDef gas, ref IntVec3 cell, ref float density, ref bool __result)
    {
        if (!Handle(__instance)) return true;
        cell = IntVec3.Invalid; density = 0; __result = false;
        foreach (var room in __instance.map.regionGrid.AllRooms)
        {
            float d = Mean(room, gas); if (d <= density) continue;
            density = d; cell = room.Cells.First(); __result = true;
        }
        return false;
    }
    static float Ambient(StrataGasDef gas) => gas == StrataGasDefOf.Strata_Oxygen ? .2095f : gas == StrataGasDefOf.Strata_Nitrogen ? .7808f :
        gas == StrataGasDefOf.Strata_Argon ? .0093f : gas == StrataGasDefOf.Strata_CarbonDioxide ? .0004f : 0;
    internal static void Prepare(int tick)
    {
        var migrations = Coordinator.Layers.Where(l => !initialized.Contains(l.Map.uniqueID)).ToDictionary(l => l,
            l => LegacyClouds.Import(l, (cells, gas, value) => Enqueue(l.Map, cells, gas, value, true)));
        foreach (var layer in Coordinator.Layers)
        {
            var a = layer.Map.GetComponent<SA>(); Register(a);
            if (migrations.TryGetValue(layer, out var migration))
            {
                migration.queue();
                foreach (var gas in new[] { StrataGasDefOf.Strata_Nitrogen, StrataGasDefOf.Strata_Argon, StrataGasDefOf.Strata_CarbonDioxide })
                {
                    var values = AoAccess.Gases(layer.Atmosphere).ManagedDensity(Binding(gas));
                    for (int c = 0; c < values.Length; c++) if (Topology.Air(layer, c)) values[c] = Ambient(gas) * Scale;
                }
                edits.Enqueue(() => { migration.commit(); initialized.Add(layer.Map.uniqueID); });
            }
            drainingSeeds = true;
            try { Seeds(a); } finally { drainingSeeds = false; }
        }
        ApplyQueued();
        if (tick >= nextLifeSupport)
        {
            nextLifeSupport = tick + 250;
            foreach (var layer in Coordinator.Layers)
            foreach (var thing in layer.Map.listerThings.AllThings.OfType<ThingWithComps>())
            {
                // These Strata defs use Normal ticking, but only implement Rare.
                if (thing.def.tickerType != TickerType.Normal) continue;
                thing.TryGetComp<CompGravshipOxygenTank>()?.CompTickRare();
                thing.TryGetComp<CompGravshipOxygenReclaimer>()?.CompTickRare();
            }
            ApplyQueued();
        }
        if (tick < nextCycle) return;
        nextCycle = tick + 60;
        foreach (var layer in Coordinator.Layers)
        {
            fullGasPass = true;
            try
            {
                var a = layer.Map.GetComponent<SA>(); Emit(layer); Scrub(layer); Methane(a); Steam(a);
                metabolism = true; Metabolize(a);
            }
            finally { metabolism = fullGasPass = false; }
        }
        ApplyQueued();
        foreach (var layer in Coordinator.Layers) RunIgnition(layer);
        ApplyQueued();
    }
    static void Emit(Layer layer)
    {
        foreach (var emitter in layer.Map.GetComponent<SA>().Emitters)
        {
            if (!emitter.parent.Spawned || !emitter.Active || (AtmosphericMix.IsPollutantGas(emitter.GasDef) && StrataMod.Settings?.PollutantGasesActive != true)) continue;
            var room = emitter.parent.GetRoom(); if (room == null || room.UsesOutdoorTemperature) continue;
            var cells = Cells(room, emitter.parent.Position);
            float amount = emitter.Props.emissionPerCycle / (emitter.Props.emitWhenPowered ? 1 : Math.Max(1, cells.Length));
            Enqueue(layer.Map, cells, emitter.GasDef, amount, false, emitter.GasDef == StrataGasDefOf.Strata_Oxygen);
        }
    }
    static void Scrub(Layer layer)
    {
        foreach (var scrubber in layer.Map.GetComponent<SA>().Scrubbers)
        {
            if (!scrubber.parent.Spawned || !scrubber.Active) continue;
            var room = scrubber.parent.GetRoom(); if (room == null || room.UsesOutdoorTemperature) continue;
            var cells = Cells(room, scrubber.parent.Position);
            Enqueue(layer.Map, cells, scrubber.GasDef, -scrubber.Props.scrubPerCycle, false);
            if (scrubber.Props.restoreOxygenPerCycle > 0) Enqueue(layer.Map, cells, StrataGasDefOf.Strata_Oxygen, scrubber.Props.restoreOxygenPerCycle, false);
        }
    }
    internal static void ApplyQueued()
    {
        if (edits.Count == 0) return;
        while (edits.Count > 0) edits.Dequeue()();
        foreach (var layer in Coordinator.Layers)
        {
            layer.Engine.PublishSnapshot(); var gas = AoAccess.Gases(layer.Atmosphere);
            Revision(gas, gas.ManagedRevision + 1); gas.NotifySnapshotPublished();
        }
    }
    static void RunIgnition(Layer layer)
    {
        if (StrataMod.Settings?.PollutantGasesActive != true) return;
        var a = layer.Map.GetComponent<SA>(); a.FlammableRiskCells.Clear(); var burned = new HashSet<int>();
        try
        {
            foreach (var flame in layer.Map.listerThings.AllThings.ToArray())
            {
                if (!flame.Spawned || !SA.IsIgnitionSource(flame)) continue;
                var room = flame.GetRoom(); if (room == null || room.IsDoorway) continue;
                var port = Topology.PortCell(layer, flame.Position); if (!port.IsValid) continue;
                int p = layer.Map.cellIndices.CellToIndex(port); if (burned.Contains(p)) continue;
                if (Cell(layer, p, StrataGasDefOf.Strata_Oxygen) < .12f) continue;
                float fuel = 0, threshold = float.MaxValue;
                foreach (var gas in SA.Gases.Where(g => g.flammable))
                { float d = Cell(layer, p, gas); if (d > .01f) { fuel += d; threshold = Math.Min(threshold, gas.ignitionDensity); } }
                if (fuel < threshold * .5f) continue;
                a.FlammableRiskCells.Add(port); if (fuel < threshold) continue;
                var cells = Cells(room, port); if (cells.Length == 0) continue;
                var mix = new float[DefDatabase<StrataGasDef>.DefCount];
                foreach (var gas in SA.Gases) mix[gas.index] = cells.Average(c => Cell(layer, c, gas));
                object cloud = Activator.CreateInstance(CloudType, true); CloudDensity.SetValue(cloud, mix);
                CloudSample.SetValue(cloud, port); CloudCells.SetValue(cloud, cells.Length);
                var before = (float[])mix.Clone(); ignitionCells = cells.Select(layer.Map.cellIndices.IndexToCell).ToArray();
                Ignite.Invoke(a, new object[] { room, cloud, flame, fuel }); ignitionCells = null; burned.UnionWith(cells);
                foreach (var gas in SA.Gases)
                {
                    if (gas.flammable) Enqueue(layer.Map, cells, gas, 0, true);
                    else if (gas != StrataGasDefOf.Strata_Oxygen && mix[gas.index] != before[gas.index]) Enqueue(layer.Map, cells, gas, mix[gas.index] - before[gas.index], false);
                }
                edits.Enqueue(() => { foreach (int c in cells) layer.Engine.AddOxygenPercent(c, -65 * Cell(layer, c, StrataGasDefOf.Strata_Oxygen)); });
            }
        }
        finally { ignitionCells = null; }
        if (StrataMod.Settings?.NaturalGasesActive == true)
        foreach (var gas in SA.Gases.Where(g => g.displacesOxygen > 0))
        {
            var values = AoAccess.Gases(layer.Atmosphere).ManagedDensity(Binding(gas));
            for (int c = 0; c < values.Length; c++)
                if (values[c] / Scale >= gas.harmThreshold * .5f && layer.Engine.RoofMask[c] > .5f)
                    layer.Engine.AddOxygenPercent(c, -100 * gas.displacesOxygen * values[c] / Scale);
        }
    }
    static IEnumerable<IntVec3> IgnitionRoomCells(Room room) => ignitionCells ??
        (room == firestormRoom && firestormCells != null ? firestormCells.Select(firestormMap.cellIndices.IndexToCell) : room.Cells);
    static int IgnitionRoomCount(Room room) => ignitionCells?.Length ?? (room == firestormRoom && firestormCells != null ? firestormCells.Length : room.CellCount);
    static IEnumerable<CodeInstruction> IgnitionFootprint(IEnumerable<CodeInstruction> codes)
    {
        var cells = AccessTools.PropertyGetter(typeof(Room), "Cells"); var count = AccessTools.PropertyGetter(typeof(Room), "CellCount");
        foreach (var code in codes)
        {
            if (code.Calls(cells) || code.Calls(count))
            { code.operand = AccessTools.Method(typeof(StrataFeatures), code.Calls(cells) ? nameof(IgnitionRoomCells) : nameof(IgnitionRoomCount)); code.opcode = OpCodes.Call; }
            yield return code;
        }
    }
    static bool NaturalForDevice(StrataSettings settings, ThingComp comp) => Coordinator.Owns(comp.parent.Map) || settings.NaturalGasesActive;
    static IEnumerable<CodeInstruction> OxygenDeviceEnabled(IEnumerable<CodeInstruction> codes)
    {
        var getter = AccessTools.PropertyGetter(typeof(StrataSettings), "NaturalGasesActive");
        foreach (var code in codes)
        {
            if (!code.Calls(getter)) { yield return code; continue; }
            var load = new CodeInstruction(OpCodes.Ldarg_0); load.labels.AddRange(code.labels); load.blocks.AddRange(code.blocks); yield return load;
            yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(StrataFeatures), nameof(NaturalForDevice)));
        }
    }
    internal static void Reset(bool newGame) { edits.Clear(); nextCycle = nextLifeSupport = 0; ignitionCells = null; firestormMap = null; firestormRoom = null; firestormCells = null; metabolism = drainingSeeds = fullGasPass = false; if (newGame) initialized = new(); }
    internal static void ExposeData()
    { Scribe_Collections.Look(ref initialized, "strataAoInitializedGasMaps", LookMode.Value); initialized ??= new(); }
}

public sealed class StrataGasEffects : AtmosphereGasWorker
{
    public override int TickInterval => 60;
    public override void TickRareEffects(AtmosphereGasWorkerContext context, AtmosphereGasState state)
    {
        if (!Coordinator.Owns(context.Map)) return;
        var gas = DefDatabase<StrataGasDef>.GetNamedSilentFail(Def.defName.Substring("CH4_AO_".Length));
        if (gas == null) return;
        if (gas.passiveLeak > 0)
            for (int c = 0; c < state.Density.Length; c++) state.Density[c] *= 1 - gas.passiveLeak;
        if (gas.harmHediff == null || (AtmosphericMix.IsAtmosphericComponent(gas) ? StrataMod.Settings?.NaturalGasesActive != true : StrataMod.Settings?.PollutantGasesActive != true)) return;
        foreach (var pawn in context.Map.mapPawns.AllPawnsSpawned)
        {
            if (pawn.Dead || pawn.RaceProps?.IsFlesh != true || StrataCagedBirdRegistry.IsContained(pawn)) continue;
            float density = state.Density[context.Map.cellIndices.CellToIndex(pawn.Position)] / StrataFeatures.Scale;
            var hediff = pawn.health.hediffSet.GetFirstHediffOfDef(gas.harmHediff);
            if (density > gas.harmThreshold)
            {
                hediff ??= pawn.health.GetOrAddHediff(gas.harmHediff);
                hediff.Severity += (density - gas.harmThreshold) * gas.severityGain;
            }
            else if (hediff != null)
            {
                hediff.Severity -= gas.severityDecay;
                if (hediff.Severity <= 0) pawn.health.RemoveHediff(hediff);
            }
        }
    }
}
