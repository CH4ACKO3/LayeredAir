using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Strata;
using Verse;

namespace StrataAOPrototype;

// Packed ships need room balances, not another full-map CFD domain.
internal static class FlightSimulation
{
    const double R = 287.05;
    static readonly AccessTools.FieldRef<CompGravshipOxygenTank, float> Stored = AccessTools.FieldRefAccess<CompGravshipOxygenTank, float>("stored");
    internal static void Capture(ShipGasPayload p, Building_GravEngine engine)
    {
        var rooms = new Dictionary<(Map, Room), int>(); var cells = new Dictionary<(Map, int), ShipGasCell>();
        var footprint = engine.ValidSubstructure.ToHashSet();
        var ambient = AoAccess.Engine(engine.Map.GetComponent<AtmosphereOverhaul.RimWorld.AtmosphereMapComponent>());
        p.outsidePressure = ambient.AmbientSurfacePressurePa; p.outsideTemperature = engine.Map.mapTemperature.OutdoorTemp;
        foreach (var deck in p.decks)
        foreach (var cell in deck.cells)
        {
            var map = deck.Source; var source = map.cellIndices.IndexToCell(cell.SourceCell); var room = source.GetRoom(map);
            if (!rooms.TryGetValue((map, room), out int id))
            {
                rooms[(map, room)] = id = p.rooms.Count;
                p.rooms.Add(new ShipAirRoom { gases = Enumerable.Repeat(0f, p.gasNames.Count).ToList() });
            }
            cell.room = id; cells[(map, cell.SourceCell)] = cell;
            var e = AoAccess.Engine(map.GetComponent<AtmosphereOverhaul.RimWorld.AtmosphereMapComponent>());
            cell.volume = PrototypeMod.Settings.layerHeight * e.ObstacleMask[cell.SourceCell];
            var r = p.rooms[id]; double mass = Mass(cell.pressure, cell.volume, cell.temperature), prior = Mass(r.pressure, r.volume, r.temperature);
            r.temperature = prior + mass > 0 ? (float)((prior * r.temperature + mass * cell.temperature) / (prior + mass)) : cell.temperature;
            r.oxygen = prior + mass > 0 ? (float)((prior * r.oxygen + mass * cell.oxygen) / (prior + mass)) : cell.oxygen;
            r.vapor += cell.vapor * cell.volume; r.mist += cell.mist * cell.volume;
            for (int g = 0; g < r.gases.Count; g++) r.gases[g] += cell.gases[g] * cell.volume;
            r.volume += cell.volume; r.pressure = (float)((prior + mass) * R * (r.temperature + 273.15) / r.volume);
        }
        var barriers = new HashSet<(Thing, int)>();
        foreach (var deck in p.decks)
        foreach (var cell in deck.cells)
        {
            var map = deck.Source; var source = map.cellIndices.IndexToCell(cell.SourceCell); var r = p.rooms[cell.room];
            var e = AoAccess.Engine(map.GetComponent<AtmosphereOverhaul.RimWorld.AtmosphereMapComponent>());
            if (e.RoofMask[cell.SourceCell] <= .5f) r.leakArea += 1;
            foreach (var direction in GenAdj.CardinalDirections)
            {
                var neighbour = source + direction;
                if (!neighbour.InBounds(map)) { r.leakArea += PrototypeMod.Settings.layerHeight; continue; }
                int i = map.cellIndices.CellToIndex(neighbour);
                if (cells.ContainsKey((map, i))) continue;
                var wall = neighbour.GetEdifice(map);
                if (e.ObstacleMask[i] <= .001f && wall != null && footprint.Contains(StrataLevelCoords.Translate(wall.Position, map, engine.Map)))
                {
                    if (barriers.Add((wall, cell.room))) p.fixtures.Add(new ShipAirFixture { thing = wall, room = cell.room, barrier = true });
                }
                else r.leakArea += PrototypeMod.Settings.layerHeight;
            }
        }
        foreach (var pair in rooms)
        {
            var r = p.rooms[pair.Value]; r.vapor /= r.volume; r.mist /= r.volume;
            for (int g = 0; g < r.gases.Count; g++) r.gases[g] /= r.volume;
        }
        foreach (var deck in p.decks)
        foreach (var thing in deck.Source.listerThings.AllThings.OfType<ThingWithComps>())
        {
            if (!footprint.Contains(StrataLevelCoords.Translate(thing.Position, deck.Source, engine.Map))) continue;
            if (!cells.TryGetValue((deck.Source, deck.Source.cellIndices.CellToIndex(thing.Position)), out var cell))
            {
                var near = thing.Position.GetRoom(deck.Source);
                if (!rooms.TryGetValue((deck.Source, near), out int id)) continue;
                cell = new ShipGasCell { room = id };
            }
            if (thing is Pawn || thing.TryGetComp<CompGravshipOxygenTank>() != null || thing.TryGetComp<CompGravshipOxygenReclaimer>() != null || thing.TryGetComp<CompExhaust>() != null || thing.TryGetComp<CompGasScrubber>() != null)
                p.fixtures.Add(new ShipAirFixture { thing = thing, room = cell.room, powered = thing.TryGetComp<CompPowerTrader>()?.PowerOn ?? true,
                    emits = thing.TryGetComp<CompExhaust>()?.Active == true, scrubs = thing.TryGetComp<CompGasScrubber>()?.Active == true,
                    deck = p.decks.IndexOf(deck), position = thing.Position });
        }
        foreach (var face in Coordinator.Topology.Faces)
        {
            if ((!face.Vertical && !face.Device) || !face.Open) continue;
            var a = Coordinator.Topology.Nodes[face.A]; var b = Coordinator.Topology.Nodes[face.B];
            if (cells.TryGetValue((a.Layer.Map, a.Cell), out var ca) && cells.TryGetValue((b.Layer.Map, b.Cell), out var cb) && ca.room != cb.room)
                p.links.Add(new ShipAirLink { a = ca.room, b = cb.room, area = (float)face.Area, head = (float)face.PressureHead,
                    oneWay = face.OneWay, distance = (float)face.Distance, mixing = (float)face.MixingScale });
        }
        p.links = p.links.GroupBy(l => (l.a, l.b, l.head, l.oneWay, l.distance, l.mixing)).Select(group =>
        { var link = group.First(); link.area = group.Sum(l => l.area); return link; }).ToList();
    }
    internal static void Packed(ShipGasPayload p)
    {
        foreach (var pawn in p.ship.Pawns)
        {
            p.fixtures.RemoveAll(f => f.thing == pawn);
            var position = p.ship.PawnPlacements[pawn].local;
            var cell = p.decks.First(d => d.map == null).cells.OrderBy(c => (c.offset - position).LengthHorizontalSquared).FirstOrDefault();
            if (cell != null) p.fixtures.Add(new ShipAirFixture { thing = pawn, room = cell.room });
        }
    }
    internal static void Advance(ShipGasPayload p, int ticks)
    {
        if (p.rooms.Count == 0 || ticks <= 0) return;
        p.pendingTicks += ticks;
        while (p.pendingTicks >= 60) { Step(p, 60); p.pendingTicks -= 60; p.advanced = true; }
    }
    static void Step(ShipGasPayload p, int ticks)
    {
        if (p.leakage == null || p.leakage.Length != p.rooms.Count) p.leakage = new float[p.rooms.Count];
        for (int i = 0; i < p.rooms.Count; i++) p.leakage[i] = p.rooms[i].leakArea;
        foreach (var wall in p.fixtures) if (wall.barrier && (wall.thing == null || wall.thing.Destroyed)) p.leakage[wall.room] += PrototypeMod.Settings.layerHeight;
        foreach (var fixture in p.fixtures)
        {
            if (StrataMod.Settings?.NaturalGasesActive != true || fixture.barrier || fixture.thing is not Pawn pawn || pawn.Dead || pawn.Destroyed || pawn.RaceProps?.IsFlesh != true) continue;
            var room = p.rooms[fixture.room]; float scale = Math.Min(1, 64 * PrototypeMod.Settings.layerHeight / room.volume) * pawn.BodySize * ticks / 60f;
            if (StrataPawnUtility.IsPlantBreather(pawn)) { Gas(p, room, StrataGasDefOf.Strata_CarbonDioxide, -.00018f * scale); Supply(room, .00014f * scale, p.outsidePressure); }
            else { room.oxygen = Math.Max(0, room.oxygen - .25f * scale); Gas(p, room, StrataGasDefOf.Strata_CarbonDioxide, .0022f * scale); }
        }
        foreach (var fixture in p.fixtures)
        {
            if (fixture.barrier || fixture.thing is not ThingWithComps thing || thing.Destroyed || thing.TryGetComp<CompFlickable>()?.SwitchIsOn == false) continue;
            var room = p.rooms[fixture.room]; float rare = ticks / 250f, cycle = ticks / 60f;
            var tank = thing.TryGetComp<CompGravshipOxygenTank>();
            if (tank != null && fixture.powered)
            {
                var fuel = thing.TryGetComp<CompRefuelable>();
                if (fuel?.HasFuel == true && tank.Stored < tank.Props.maxStored - .01f)
                {
                    float use = Math.Min(fuel.Fuel, Math.Min((tank.Props.maxStored - tank.Stored) * .15f, .2f) * rare);
                    fuel.ConsumeFuel(use); Stored(tank) = Math.Min(tank.Props.maxStored, tank.Stored + use * 2.5f);
                }
                float used = tank.Props.consumePerRareTick * rare;
                if (tank.Stored >= used) { Supply(room, tank.Props.releasePerRareTick * rare, p.outsidePressure); Stored(tank) -= used; }
            }
            if (fixture.powered && thing.TryGetComp<CompGravshipOxygenReclaimer>() is { } reclaim)
            {
                var target = p.fixtures.FirstOrDefault(f => f.deck == fixture.deck && (f.position - fixture.position).LengthHorizontalSquared <= 144 && f.thing != null && !f.thing.Destroyed && f.thing.TryGetComp<CompGravshipOxygenTank>() != null);
                var receiver = target?.thing.TryGetComp<CompGravshipOxygenTank>();
                if (receiver != null) receiver.AcceptFromReclaimer(reclaim.Props.producePerRareTick * rare);
                else Supply(room, reclaim.Props.producePerRareTick * .08f * rare, p.outsidePressure);
            }
            if (fixture.emits && thing.TryGetComp<CompRefuelable>()?.HasFuel != false && thing.TryGetComp<CompExhaust>() is { } emitter &&
                (!AtmosphericMix.IsPollutantGas(emitter.GasDef) || StrataMod.Settings?.PollutantGasesActive == true) &&
                (emitter.Props.emitWhenPowered || thing.TryGetComp<CompRefuelable>()?.Props.consumeFuelOnlyWhenUsed != true))
            {
                float dose = emitter.Props.emissionPerCycle * cycle / (emitter.Props.emitWhenPowered ? 1 : Math.Max(1, room.volume / PrototypeMod.Settings.layerHeight));
                if (emitter.GasDef == StrataGasDefOf.Strata_Oxygen) Supply(room, dose, p.outsidePressure); else Gas(p, room, emitter.GasDef, dose);
            }
            if (fixture.scrubs && thing.TryGetComp<CompGasScrubber>() is { } scrubber && thing.TryGetComp<CompRefuelable>()?.HasFuel != false)
            { Gas(p, room, scrubber.GasDef, -scrubber.Props.scrubPerCycle * cycle); Supply(room, scrubber.Props.restoreOxygenPerCycle * cycle, p.outsidePressure); }
            if ((fixture.powered || fixture.emits || fixture.scrubs) && thing.TryGetComp<CompRefuelable>() is { } consumer && !consumer.Props.consumeFuelOnlyWhenUsed)
                consumer.ConsumeFuel(Math.Min(consumer.Fuel, consumer.Props.fuelConsumptionRate * ticks / 60000f));
        }
        foreach (var link in p.links)
        {
            var a = p.rooms[link.a]; var b = p.rooms[link.b];
            double drive = a.pressure - b.pressure + link.head;
            if (link.oneWay && drive <= 0) continue;
            var from = drive >= 0 ? a : b; var to = ReferenceEquals(from, a) ? b : a;
            double mass = Mass(from), rho = mass / from.volume;
            double moved = Math.Min(mass, Math.Sqrt(2 * Math.Abs(drive) * rho) * link.area * ticks / 60.0);
            moved = Math.Min(moved, Math.Abs(drive) / (R * Math.Max(1e-9, from.temperature + 273.15) * (1 / from.volume + 1 / to.volume)));
            Transfer(from, to, moved);
            if (!link.oneWay)
            {
                double ma = Mass(a), mb = Mass(b);
                double exchange = PrototypeMod.Settings.verticalDiffusivity * link.area * link.mixing * ticks / 60.0 /
                    link.distance * .5 * (ma / a.volume + mb / b.volume);
                double mixing = PressureCoupler.MixedMass(ma, mb, exchange);
                if (mixing > 0) Mix(a, b, ma, mb, mixing);
            }
        }
        p.flightGases ??= p.gasNames.Select(n => n.StartsWith("CH4_AO_") ? DefDatabase<StrataGasDef>.GetNamedSilentFail(n.Substring(7)) : null).ToArray();
        for (int g = 0; g < p.flightGases.Length; g++)
            if (p.flightGases[g]?.passiveLeak > 0)
            foreach (var room in p.rooms) room.gases[g] *= (float)Math.Pow(1 - p.flightGases[g].passiveLeak, ticks / 60.0);
        for (int i = 0; i < p.rooms.Count; i++)
        {
            var room = p.rooms[i]; float area = p.leakage[i];
            if (area <= 0) continue;
            float fraction = (float)(1 - Math.Exp(-4 * area * ticks / 60.0 / room.volume));
            if (room.pressure > p.outsidePressure)
            {
                float ratio = room.pressure > 0 ? (room.pressure + (p.outsidePressure - room.pressure) * fraction) / room.pressure : 1;
                room.pressure *= ratio; room.vapor *= ratio; room.mist *= ratio;
                for (int g = 0; g < room.gases.Count; g++) room.gases[g] *= ratio;
            }
            else if (room.pressure < p.outsidePressure)
            {
                float added = (p.outsidePressure - room.pressure) * fraction;
                double before = Mass(room), inflow = Mass(added, room.volume, p.outsideTemperature);
                room.oxygen = (float)((room.oxygen * before + 20.95 * inflow) / (before + inflow));
                room.temperature = (float)((room.temperature * before + p.outsideTemperature * inflow) / (before + inflow)); room.pressure += added;
            }
        }
    }
    static void Supply(ShipAirRoom r, float dose, float outside)
    {
        if (dose <= 0) return;
        if (outside < 1000)
        {
            float added = Math.Clamp(dose * 100000, 0, Math.Max(0, 100000 - r.pressure));
            if (added > 0) { r.oxygen = (r.oxygen * r.pressure + 100 * added) / (r.pressure + added); r.pressure += added; }
            else r.oxygen = Math.Min(100, r.oxygen + dose * 100);
        }
        else r.oxygen = Math.Min(100, r.oxygen + dose * 100);
    }
    static void Gas(ShipGasPayload p, ShipAirRoom r, StrataGasDef gas, float dose)
    {
        int g = p.gasNames.IndexOf(StrataFeatures.Binding(gas)?.defName); if (g < 0) return;
        float limit = gas == StrataGasDefOf.Strata_DeepGas ? 765 : 255;
        r.gases[g] = Math.Clamp(r.gases[g] + dose * 255, 0, limit);
    }
    static double Mass(float pressure, float volume, float temperature) => pressure * volume / (R * Math.Max(1e-9, temperature + 273.15));
    static double Mass(ShipAirRoom r) => Mass(r.pressure, r.volume, r.temperature);
    static void Mix(ShipAirRoom a, ShipAirRoom b, double ma, double mb, double exchange)
    {
        double fa = exchange / ma, fb = exchange / mb;
        void MixSpecific(ref float x, ref float y)
        {
            double difference = (double)y - x;
            x = (float)(x + fa * difference); y = (float)(y - fb * difference);
        }
        void MixDensity(ref float x, ref float y)
        {
            double moved = fa * x * a.volume - fb * y * b.volume;
            x = (float)(x - moved / a.volume); y = (float)(y + moved / b.volume);
        }
        MixSpecific(ref a.temperature, ref b.temperature); MixSpecific(ref a.oxygen, ref b.oxygen);
        MixDensity(ref a.vapor, ref b.vapor); MixDensity(ref a.mist, ref b.mist);
        for (int g = 0; g < a.gases.Count; g++)
        {
            float x = a.gases[g], y = b.gases[g];
            MixDensity(ref x, ref y); a.gases[g] = x; b.gases[g] = y;
        }
        a.pressure = (float)(ma * R * (a.temperature + 273.15) / a.volume);
        b.pressure = (float)(mb * R * (b.temperature + 273.15) / b.volume);
    }
    static void Transfer(ShipAirRoom from, ShipAirRoom to, double amount)
    {
        double source = Mass(from), target = Mass(to); if (amount <= 0 || source <= 0) return;
        double fraction = amount / source, mixed = target + amount;
        to.temperature = (float)((target * to.temperature + amount * from.temperature) / mixed);
        to.oxygen = (float)((target * to.oxygen + amount * from.oxygen) / mixed);
        void Move(ref float a, ref float b) { double moved = a * from.volume * fraction; a -= (float)(moved / from.volume); b += (float)(moved / to.volume); }
        Move(ref from.vapor, ref to.vapor); Move(ref from.mist, ref to.mist);
        for (int g = 0; g < from.gases.Count; g++) { float a = from.gases[g], b = to.gases[g]; Move(ref a, ref b); from.gases[g] = a; to.gases[g] = b; }
        from.pressure = (float)((source - amount) * R * (from.temperature + 273.15) / from.volume);
        to.pressure = (float)(mixed * R * (to.temperature + 273.15) / to.volume);
    }
    internal static void WriteCells(ShipGasPayload p)
    {
        if (!p.advanced) return;
        foreach (var deck in p.decks)
        foreach (var cell in deck.cells)
        {
            if ((uint)cell.room >= p.rooms.Count) continue;
            var r = p.rooms[cell.room]; cell.pressure = r.pressure; cell.temperature = r.temperature; cell.oxygen = r.oxygen; cell.vapor = r.vapor; cell.mist = r.mist;
            for (int g = 0; g < cell.gases.Count; g++) cell.gases[g] = r.gases[g];
        }
    }
}

public sealed class ShipAirRoom : IExposable
{
    public float volume, pressure, temperature, oxygen, vapor, mist, leakArea;
    public List<float> gases = new();
    public void ExposeData()
    {
        Scribe_Values.Look(ref volume, "volume"); Scribe_Values.Look(ref pressure, "pressure"); Scribe_Values.Look(ref temperature, "temperature"); Scribe_Values.Look(ref oxygen, "oxygen");
        Scribe_Values.Look(ref vapor, "vapor"); Scribe_Values.Look(ref mist, "mist"); Scribe_Values.Look(ref leakArea, "leakArea"); Scribe_Collections.Look(ref gases, "gases", LookMode.Value);
    }
}
public sealed class ShipAirFixture : IExposable
{
    public Thing thing;
    public int room;
    public int deck;
    public IntVec3 position;
    public bool powered, barrier, emits, scrubs;
    public void ExposeData() { if (Scribe.mode == LoadSaveMode.Saving && thing?.Destroyed == true) thing = null; Scribe_References.Look(ref thing, "thing"); Scribe_Values.Look(ref room, "room"); Scribe_Values.Look(ref deck, "deck"); Scribe_Values.Look(ref position, "position"); Scribe_Values.Look(ref powered, "powered"); Scribe_Values.Look(ref barrier, "barrier"); Scribe_Values.Look(ref emits, "emits"); Scribe_Values.Look(ref scrubs, "scrubs"); }
}
public sealed class ShipAirLink : IExposable
{
    public int a, b;
    public float area, head, distance = 3, mixing = 1;
    public bool oneWay;
    public void ExposeData() { Scribe_Values.Look(ref a, "a"); Scribe_Values.Look(ref b, "b"); Scribe_Values.Look(ref area, "area"); Scribe_Values.Look(ref head, "head"); Scribe_Values.Look(ref oneWay, "oneWay"); Scribe_Values.Look(ref distance, "distance", 3); Scribe_Values.Look(ref mixing, "mixing", 1); }
}
