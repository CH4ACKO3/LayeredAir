using System;
using System.Collections.Generic;
using System.Linq;
using AtmosphereOverhaul.Gases;
using AtmosphereOverhaul.Simulation;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Strata;
using Verse;
using AOMap = AtmosphereOverhaul.RimWorld.AtmosphereMapComponent;

namespace StrataAOPrototype;

internal static class ShipAtmosphereTransport
{
    static List<ShipGasPayload> flights = new();
    static readonly HashSet<Map> packedMaps = new();
    static readonly HashSet<object> packedGases = new();
    internal static bool IsPacked(Map map) => PrototypeMod.Settings?.enabled == true && packedMaps.Contains(map);
    internal static bool IsPackedGas(object gas) => PrototypeMod.Settings?.enabled == true && packedGases.Contains(gas);
    static void RefreshPackedMaps()
    {
        packedMaps.Clear(); packedGases.Clear();
        foreach (var flight in flights)
        foreach (var deck in flight.decks)
            if (deck.map != null) { packedMaps.Add(deck.map); packedGases.Add(AoAccess.Gases(deck.map.GetComponent<AOMap>())); }
    }
    static readonly Action<LocalAtmosphereEngine, int, float, float, float, int> SeedNative = AccessTools.MethodDelegate<Action<LocalAtmosphereEngine, int, float, float, float, int>>(
        AccessTools.Method(typeof(LocalAtmosphereEngine), "SeedCellAir"));
    static readonly Func<AOMap, float> Ambient = AccessTools.MethodDelegate<Func<AOMap, float>>(AccessTools.Method(typeof(AOMap), "ComputeAmbientSurfacePressure"));
    static readonly Action<LocalAtmosphereEngine, LocalAtmosphereSettings> PressureMode = AccessTools.MethodDelegate<Action<LocalAtmosphereEngine, LocalAtmosphereSettings>>(
        AccessTools.Method(typeof(LocalAtmosphereEngine), "UpdatePressureMode"));
    static readonly Action<AtmosphereGasManager, int> Revision = AccessTools.MethodDelegate<Action<AtmosphereGasManager, int>>(AccessTools.PropertySetter(typeof(AtmosphereGasManager), "ManagedRevision"));
    internal static void Patch(Harmony h)
    {
        h.Patch(AccessTools.Method(typeof(GravshipUtility), "GenerateGravship"),
            prefix: new HarmonyMethod(typeof(ShipAtmosphereTransport), nameof(Capture)),
            postfix: new HarmonyMethod(typeof(ShipAtmosphereTransport), nameof(Packed)));
        var landed = new HarmonyMethod(typeof(ShipAtmosphereTransport), nameof(Landed)) { after = new[] { "azraelgodking.strata", "h7lu.AtmosphereOverhaul" } };
        h.Patch(AccessTools.Method(typeof(GravshipPlacementUtility), "PlaceGravshipInMap"),
            prefix: new HarmonyMethod(typeof(ShipAtmosphereTransport), nameof(BeforeLanding)), postfix: landed);
        h.Patch(AccessTools.Method(typeof(Gravship), "TickInterval"), prefix: new HarmonyMethod(typeof(ShipAtmosphereTransport), nameof(TravelTick)));
    }
    static void TravelTick(Gravship __instance, int delta)
    {
        var payload = flights.Find(p => p.ship == __instance);
        if (payload == null || !PrototypeMod.Settings.enabled) return;
        // Odyssey has no atmospheric ascent phase. An orbital transfer is exposed to vacuum until placement.
        if (payload.outsidePressure != 0 && __instance.destinationTile.Valid && __instance.destinationTile.LayerDef.isSpace)
            payload.outsidePressure = 0;
        FlightSimulation.Advance(payload, delta);
    }
    static void Capture(Building_GravEngine engine, out ShipGasPayload __state)
    {
        __state = null;
        if (engine?.Map == null || !Coordinator.Owns(engine.Map)) return;
        Coordinator.FlushForSave();
        var source = engine.Map; var origin = engine.Position; var footprint = engine.ValidSubstructure.ToArray();
        var gases = AoAccess.GasStates(AoAccess.Gases(source.GetComponent<AOMap>())).Select(g => g.Def).ToArray();
        var payload = new ShipGasPayload { gasNames = gases.Select(g => g.defName).ToList() };
        foreach (var map in new[] { source }.Concat(StrataGravshipStackUtility.CollectTravellingLevels(engine)).Distinct())
        {
            var a = map.GetComponent<AOMap>(); var e = AoAccess.Engine(a); if (e == null) continue;
            var deck = new ShipGasDeck { map = map == source ? null : map, Source = map };
            foreach (var c in footprint)
            {
                var cell = StrataLevelCoords.Translate(c, source, map); if (!cell.InBounds(map)) continue;
                int i = map.cellIndices.CellToIndex(cell); if (e.ObstacleMask[i] <= .001f) continue;
                deck.cells.Add(new ShipGasCell { offset = c - origin, SourceCell = i,
                    pressure = AoAccess.AbsolutePressure(e, i), temperature = e.Temperature.Read[i],
                    oxygen = (e.Oxygen.Read[i] + (AoAccess.OxygenResidual(e)?[i] ?? 0)), vapor = e.Moisture.Read[i], mist = e.Mist.Read[i],
                    gases = gases.Select(g => Coordinator.Trace != null && StrataFeatures.LayerFor(map) is { } layer ? (float)Coordinator.Trace.ReadCell(layer, i, g) :
                        g.storageMode == AtmosphereGasStorageMode.ManagedScalar ? AoAccess.Gases(a).ManagedDensity(g)?[i] ?? 0 : map.gasGrid.DensityAt(cell, g.backingVanillaGasType)).ToList() });
            }
            payload.decks.Add(deck);
        }
        FlightSimulation.Capture(payload, engine); __state = payload;
    }
    static void Packed(Gravship __result, ShipGasPayload __state)
    {
        if (__result == null || __state == null) return;
        __state.ship = __result; flights.Add(__state);
        RefreshPackedMaps();
        FlightSimulation.Packed(__state);
        foreach (var deck in __state.decks)
        {
            var a = deck.Source.GetComponent<AOMap>(); var e = AoAccess.Engine(a);
            foreach (var cell in deck.cells)
            {
                foreach (var name in __state.gasNames)
                {
                    var def = DefDatabase<AtmosphereGasDef>.GetNamed(name);
                    if (Coordinator.Trace != null && StrataFeatures.LayerFor(deck.Source) is { } layer) Coordinator.Trace.WriteCell(layer, cell.SourceCell, def, 0);
                    else if (def.storageMode == AtmosphereGasStorageMode.ManagedScalar && AoAccess.Gases(a).ManagedDensity(def) is { } density) density[cell.SourceCell] = 0;
                    else if (def.storageMode == AtmosphereGasStorageMode.VanillaGasGridBridge) WriteVanilla(deck.Source, cell.SourceCell, def.backingVanillaGasType, 0);
                }
                if (deck.map != null) Seed(a, cell.SourceCell, e.AmbientSurfacePressurePa, cell.temperature, 0, 21);
            }
            Publish(a);
        }
    }
    static void BeforeLanding(Gravship gravship, Map map)
    {
        var payload = flights.Find(p => p.ship == gravship); if (payload == null) return;
        FlightSimulation.WriteCells(payload);
        Coordinator.FlushForSave();
        foreach (var target in payload.decks.Select(d => d.map ?? map).Distinct())
        {
            var a = target.GetComponent<AOMap>();
            AoAccess.SimulationTask(a)?.GetAwaiter().GetResult(); AoAccess.Gases(a).WaitForRunningTask(-1);
            AoAccess.CompleteFine(a); AoAccess.Complete(a);
        }
    }
    static void Landed(Gravship gravship, IntVec3 root, Map map)
    {
        var payload = flights.Find(p => p.ship == gravship); if (payload == null) return;
        foreach (var deck in payload.decks)
        {
            var target = deck.map ?? map; var a = target.GetComponent<AOMap>(); var e = AoAccess.Engine(a);
            AoAccess.Rebuild(a);
            PressureMode(e, AoAccess.Settings(a));
            e.AmbientSurfacePressurePa = Ambient(a);
            foreach (var cell in deck.cells)
            {
                var onHost = root + PrefabUtility.GetAdjustedLocalPosition(cell.offset, gravship.Rotation);
                var destination = StrataLevelCoords.Translate(onHost, map, target); if (!destination.InBounds(target)) continue;
                int i = target.cellIndices.CellToIndex(destination);
                Seed(a, i, cell.pressure, cell.temperature, cell.vapor, (int)Math.Round(cell.oxygen));
                e.AddOxygenPercent(i, cell.oxygen - (int)Math.Round(cell.oxygen)); e.Mist.Read[i] = cell.mist;
                for (int g = 0; g < payload.gasNames.Count; g++)
                    if (DefDatabase<AtmosphereGasDef>.GetNamedSilentFail(payload.gasNames[g]) is { } def)
                    {
                        if (def.storageMode == AtmosphereGasStorageMode.ManagedScalar && AoAccess.Gases(a).ManagedDensity(def) is { } density) density[i] = cell.gases[g];
                        else if (def.storageMode == AtmosphereGasStorageMode.VanillaGasGridBridge) WriteVanilla(target, i, def.backingVanillaGasType, cell.gases[g]);
                    }
            }
            Publish(a);
        }
        flights.Remove(payload); RefreshPackedMaps(); Coordinator.Dirty = true;
    }
    static void WriteVanilla(Map map, int i, GasType type, float value)
    {
        var grid = map.gasGrid; var cell = map.cellIndices.IndexToCell(i);
        byte a = grid.DensityAt(cell, GasType.BlindSmoke), b = grid.DensityAt(cell, GasType.ToxGas), c = grid.DensityAt(cell, GasType.RotStink), d = grid.DensityAt(cell, GasType.DeadlifeDust);
        byte packed = (byte)Math.Clamp(Math.Round(value), 0, 255);
        switch (type) { case GasType.BlindSmoke: a = packed; break; case GasType.ToxGas: b = packed; break; case GasType.RotStink: c = packed; break; case GasType.DeadlifeDust: d = packed; break; }
        grid.SetDirect(i, a, b, c, d);
    }
    static void Seed(AOMap a, int cell, float pressure, float temperature, float vapor, int oxygen)
    {
        var e = AoAccess.Engine(a);
        if (e.ObstacleMask[cell] <= 0) return;
        SeedNative(e, cell, pressure, temperature, vapor, oxygen);
        if (e.CompressibleActive) pressure = AoAccess.AbsolutePressure(e, cell);
        else
        {
            e.StoredPressurePa[cell] = 0;
            e.PressureOddityPa[cell] = pressure - AoAccess.PressureBaseline(e, cell, AoAccess.Settings(a), e.Temperature.Read[cell]) - e.SealedPressurePa[cell];
        }
        e.Pressure.Read[cell] = (pressure - 100000f) / AtmosphereOverhaul.RimWorld.AtmosphereColorUtility.CurrentSolverPressureToPascals();
    }
    static void Publish(AOMap a)
    {
        var e = AoAccess.Engine(a);
        if (!e.CompressibleActive) AoAccess.RebuildOddities(e);
        e.PublishSnapshot(); var gases = AoAccess.Gases(a); Revision(gases, gases.ManagedRevision + 1); gases.NotifySnapshotPublished(); AoAccess.DirtyOverlays(a);
    }
    internal static void Reset(bool newGame) { if (newGame) { flights = new(); RefreshPackedMaps(); } }
    internal static void ExposeData() { Scribe_Collections.Look(ref flights, "strataAoShipAtmospheres", LookMode.Deep); flights ??= new(); if (Scribe.mode == LoadSaveMode.PostLoadInit) RefreshPackedMaps(); }
}

public sealed class ShipGasPayload : IExposable
{
    public Gravship ship;
    public List<string> gasNames = new();
    public List<ShipGasDeck> decks = new();
    public List<ShipAirRoom> rooms = new();
    public List<ShipAirFixture> fixtures = new();
    public List<ShipAirLink> links = new();
    public int pendingTicks;
    public bool advanced;
    public float outsidePressure, outsideTemperature;
    internal float[] leakage;
    internal StrataGasDef[] flightGases;
    public void ExposeData()
    {
        Scribe_References.Look(ref ship, "ship"); Scribe_Collections.Look(ref gasNames, "gases", LookMode.Value); Scribe_Collections.Look(ref decks, "decks", LookMode.Deep);
        Scribe_Collections.Look(ref rooms, "rooms", LookMode.Deep); Scribe_Collections.Look(ref fixtures, "fixtures", LookMode.Deep); Scribe_Collections.Look(ref links, "links", LookMode.Deep);
        Scribe_Values.Look(ref pendingTicks, "pendingTicks"); Scribe_Values.Look(ref advanced, "advanced");
        Scribe_Values.Look(ref outsidePressure, "outsidePressure"); Scribe_Values.Look(ref outsideTemperature, "outsideTemperature");
        rooms ??= new(); fixtures ??= new(); links ??= new();
    }
}
public sealed class ShipGasDeck : IExposable
{
    public Map map;
    public List<ShipGasCell> cells = new();
    internal Map Source;
    public void ExposeData() { Scribe_References.Look(ref map, "map"); Scribe_Collections.Look(ref cells, "cells", LookMode.Deep); }
}
public sealed class ShipGasCell : IExposable
{
    public IntVec3 offset;
    public float pressure, temperature, oxygen, vapor, mist;
    public List<float> gases = new();
    public int room = -1;
    public float volume;
    internal int SourceCell;
    public void ExposeData()
    {
        Scribe_Values.Look(ref offset, "offset"); Scribe_Values.Look(ref pressure, "pressure"); Scribe_Values.Look(ref temperature, "temperature");
        Scribe_Values.Look(ref oxygen, "oxygen"); Scribe_Values.Look(ref vapor, "vapor"); Scribe_Values.Look(ref mist, "mist");
        Scribe_Collections.Look(ref gases, "gases", LookMode.Value);
        Scribe_Values.Look(ref room, "room", -1); Scribe_Values.Look(ref volume, "volume");
    }
}
