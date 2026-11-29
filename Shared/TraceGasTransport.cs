using System;
using System.Collections.Generic;
using System.Linq;
using AtmosphereOverhaul.Gases;
using HarmonyLib;
using RimWorld;
using Verse;

#if AASB
namespace AasbAO;
#else
namespace StrataAOPrototype;
#endif

// Gas-grid writes remain on the main thread. Both AO gas schedulers are parked
// while the stack corrector runs; native emissions are retained in live values.
internal sealed class TraceGasTransport
{
    const string OxygenRemainder = "$oxygenPercentResidual";
    readonly Topology topology;
    readonly AtmosphereGasDef[] defs;
    readonly double[] values, changes;
    readonly double[][] remainder;
    readonly bool[] touched;
    readonly List<int> cells = new();
    readonly float[][] managed;
    readonly List<GasRemainderState> inactiveRemainders = new();
    readonly AirFace[] verticalFaces;
    readonly int[] drift;
    static readonly Action<AtmosphereGasManager, int> Revision = AccessTools.MethodDelegate<Action<AtmosphereGasManager, int>>(
        AccessTools.PropertySetter(typeof(AtmosphereGasManager), "ManagedRevision"));
    static double ReadPacked(Layer layer, int cell, AtmosphereGasDef def, ref double residual)
    {
        byte packed = layer.Map.gasGrid.DensityAt(layer.Map.cellIndices.IndexToCell(cell), def.backingVanillaGasType);
        double density = Math.Clamp(packed + residual, 0, Math.Min(255, def.maxDensity));
        residual = density - packed;
        return density;
    }
    internal double ReadCell(Layer layer, int cell, AtmosphereGasDef def)
    {
        if (def.storageMode != AtmosphereGasStorageMode.VanillaGasGridBridge) return AoAccess.Gases(layer.Atmosphere).ManagedDensity(def)?[cell] ?? 0;
        int g = Array.IndexOf(defs, def), n = layer.NodeAt[cell];
        if (g >= 0 && n >= 0) return ReadPacked(layer, cell, def, ref remainder[g][n]);
        var saved = inactiveRemainders.Find(s => s.mapId == layer.Map.uniqueID && s.cell == cell && s.gas == def.defName);
        double residual = (saved?.quantity ?? 0) / PrototypeMod.Settings.layerHeight;
        double value = ReadPacked(layer, cell, def, ref residual);
        if (saved != null) saved.quantity = residual * PrototypeMod.Settings.layerHeight;
        return value;
    }
    internal void WriteCell(Layer layer, int cell, AtmosphereGasDef def, double value)
    {
        value = Math.Clamp(value, 0, def.maxDensity);
        if (def.storageMode != AtmosphereGasStorageMode.VanillaGasGridBridge)
        {
            AoAccess.Gases(layer.Atmosphere).ManagedDensity(def)[cell] = (float)value; return;
        }
        byte packed = (byte)Math.Clamp(Math.Round(value), 0, 255);
        int g = Array.IndexOf(defs, def), n = layer.NodeAt[cell];
        if (g >= 0 && n >= 0) remainder[g][n] = value - packed;
        else
        {
            var saved = inactiveRemainders.Find(s => s.mapId == layer.Map.uniqueID && s.cell == cell && s.gas == def.defName);
            if (saved == null) { saved = new GasRemainderState { mapId = layer.Map.uniqueID, cell = cell, gas = def.defName }; inactiveRemainders.Add(saved); }
            saved.quantity = (value - packed) * PrototypeMod.Settings.layerHeight;
        }
        var grid = layer.Map.gasGrid; var c = layer.Map.cellIndices.IndexToCell(cell);
        byte a = grid.DensityAt(c, GasType.BlindSmoke), b = grid.DensityAt(c, GasType.ToxGas), r = grid.DensityAt(c, GasType.RotStink), d = grid.DensityAt(c, GasType.DeadlifeDust);
        switch (def.backingVanillaGasType) { case GasType.BlindSmoke: a = packed; break; case GasType.ToxGas: b = packed; break; case GasType.RotStink: r = packed; break; case GasType.DeadlifeDust: d = packed; break; }
        grid.SetDirect(cell, a, b, r, d); layer.Map.mapDrawer.MapMeshDirty(c, MapMeshFlagDefOf.Gas);
    }
    internal TraceGasTransport(Topology topology, Func<AtmosphereGasDef, int> gasDrift = null)
    {
        this.topology = topology;
        defs = AoAccess.GasStates(AoAccess.Gases(topology.Layers[0].Atmosphere)).Select(g => g.Def).ToArray();
        verticalFaces = topology.Faces.Where(f => f.Vertical).ToArray(); drift = new int[defs.Length];
        if (gasDrift != null)
            for (int g = 0; g < defs.Length; g++) drift[g] = gasDrift(defs[g]);
        int count = topology.Nodes.Count;
        managed = new float[topology.Layers.Length][];
        values = new double[count]; changes = new double[count]; touched = new bool[count];
        remainder = new double[defs.Length][];
        for (int g = 0; g < defs.Length; g++)
        {
            if (defs[g].storageMode == AtmosphereGasStorageMode.VanillaGasGridBridge) remainder[g] = new double[count];
        }
    }
    internal void Apply(List<Parcel> parcels, double dt)
    {
        foreach (int i in cells) touched[i] = false;
        cells.Clear();
        void Include(int i) { if (!touched[i]) { touched[i] = true; cells.Add(i); } }
        foreach (var parcel in parcels) { Include(parcel.From); Include(parcel.To); }
        if (PrototypeMod.Settings.settlingSpeed > 0)
            foreach (var face in verticalFaces) if (face.Open) { Include(face.A); Include(face.B); }
        if (cells.Count == 0) return;
        for (int g = 0; g < defs.Length; g++)
        {
            var def = defs[g];
            bool vanilla = def.storageMode == AtmosphereGasStorageMode.VanillaGasGridBridge;
            if (!vanilla) foreach (var l in topology.Layers) managed[l.Ordinal] = AoAccess.Gases(l.Atmosphere).ManagedDensity(def);
            bool any = false;
            foreach (int i in cells)
            {
                var node = topology.Nodes[i];
                changes[i] = 0;
                values[i] = vanilla ? ReadPacked(node.Layer, node.Cell, def, ref remainder[g][i])
                    : managed[node.Layer.Ordinal]?[node.Cell] ?? 0;
                any |= values[i] > 0;
            }
            if (!any) continue;
            foreach (var parcel in parcels)
            {
                var from = topology.Nodes[parcel.From]; var to = topology.Nodes[parcel.To];
                double requested = parcel.Fraction * values[parcel.From] * from.Volume;
                if (requested <= 0) continue;
                double available = Math.Max(0, (values[parcel.From] + changes[parcel.From]) * from.Volume);
                double capacity = Math.Max(0, (def.maxDensity - values[parcel.To] - changes[parcel.To]) * to.Volume);
                double amount = Math.Min(requested, Math.Min(available, capacity));
                changes[parcel.From] -= amount / from.Volume; changes[parcel.To] += amount / to.Volume;
            }
            if (drift[g] != 0 && PrototypeMod.Settings.settlingSpeed > 0)
            foreach (var face in verticalFaces)
            {
                if (!face.Open) continue;
                int from = drift[g] > 0 ? face.A : face.B, to = drift[g] > 0 ? face.B : face.A;
                var a = topology.Nodes[from]; var b = topology.Nodes[to];
                if (AoAccess.AbsolutePressure(a.Layer.Engine, a.Cell) <= 0) continue;
                double available = Math.Max(0, values[from] + changes[from]);
                double capacity = Math.Max(0, (def.maxDensity - values[to] - changes[to]) * b.Volume);
                double amount = Math.Min(capacity, available * Math.Min(a.Volume,
                    PrototypeMod.Settings.settlingSpeed * face.Area * dt));
                changes[from] -= amount / a.Volume; changes[to] += amount / b.Volume;
            }
            foreach (int i in cells)
            {
                if (changes[i] == 0) continue;
                var node = topology.Nodes[i]; double value = Math.Clamp(values[i] + changes[i], 0, def.maxDensity);
                if (vanilla)
                {
                    byte packed = (byte)Math.Clamp(Math.Round(value), 0, 255);
                    remainder[g][i] = value - packed;
                    var grid = node.Layer.Map.gasGrid;
                    var cell = node.Layer.Map.cellIndices.IndexToCell(node.Cell);
                    byte a = grid.DensityAt(cell, GasType.BlindSmoke), b = grid.DensityAt(cell, GasType.ToxGas);
                    byte c = grid.DensityAt(cell, GasType.RotStink), d = grid.DensityAt(cell, GasType.DeadlifeDust);
                    switch (def.backingVanillaGasType) { case GasType.BlindSmoke: a = packed; break; case GasType.ToxGas: b = packed; break; case GasType.RotStink: c = packed; break; case GasType.DeadlifeDust: d = packed; break; }
                    grid.SetDirect(node.Cell, a, b, c, d);
                    node.Layer.Map.mapDrawer.MapMeshDirty(node.Layer.Map.cellIndices.IndexToCell(node.Cell), MapMeshFlagDefOf.Gas);
                }
                else
                {
                    var array = managed[node.Layer.Ordinal]; if (array != null) array[node.Cell] = (float)value;
                }
            }
        }
        foreach (var layer in topology.Layers)
        {
            var gas = AoAccess.Gases(layer.Atmosphere); Revision(gas, gas.ManagedRevision + 1);
            gas.NotifySnapshotPublished();
        }
    }
    internal List<GasRemainderState> Capture()
    {
        var result = new List<GasRemainderState>();
        foreach (var saved in inactiveRemainders)
        {
            var def = DefDatabase<AtmosphereGasDef>.GetNamedSilentFail(saved.gas);
            var layer = topology.Layers.FirstOrDefault(l => l.Map.uniqueID == saved.mapId);
            if (def == null || layer == null) continue;
            double residual = saved.quantity / PrototypeMod.Settings.layerHeight;
            ReadPacked(layer, saved.cell, def, ref residual);
            saved.quantity = residual * PrototypeMod.Settings.layerHeight;
            if (saved.quantity != 0) result.Add(saved);
        }
        foreach (var layer in topology.Layers)
        {
            var residual = AoAccess.OxygenResidual(layer.Engine); if (residual == null) continue;
            for (int cell = 0; cell < residual.Length; cell++)
                if (Math.Abs(residual[cell]) > 1e-12)
                    result.Add(new GasRemainderState { mapId = layer.Map.uniqueID, cell = cell, gas = OxygenRemainder, quantity = residual[cell] });
        }
        for (int g = 0; g < defs.Length; g++)
        for (int i = 0; i < topology.Nodes.Count; i++)
        {
            if (remainder[g] == null || Math.Abs(remainder[g][i]) < 1e-12) continue;
            var n = topology.Nodes[i];
            ReadPacked(n.Layer, n.Cell, defs[g], ref remainder[g][i]);
            if (remainder[g][i] == 0) continue;
            result.Add(new GasRemainderState { mapId = n.Layer.Map.uniqueID, cell = n.Cell,
                gas = defs[g].defName, quantity = remainder[g][i] * n.Volume });
        }
        return result;
    }
    internal void Restore(List<GasRemainderState> saved)
    {
        if (saved == null) return;
        foreach (var r in saved)
        {
            var layer = topology.Layers.FirstOrDefault(l => l.Map.uniqueID == r.mapId);
            if (layer == null || (uint)r.cell >= (uint)layer.NodeAt.Length) continue;
            if (r.gas == OxygenRemainder)
            {
                if (AoAccess.OxygenResidual(layer.Engine) == null) layer.Engine.AddOxygenPercent(r.cell, 0);
                AoAccess.OxygenResidual(layer.Engine)[r.cell] = (float)r.quantity;
                continue;
            }
            int i = layer.NodeAt[r.cell], g = Array.FindIndex(defs, d => d.defName == r.gas);
            if (g < 0 || remainder[g] == null) continue;
            double volume = i >= 0 ? topology.Nodes[i].Volume : PrototypeMod.Settings.layerHeight;
            double residual = r.quantity / volume;
            ReadPacked(layer, r.cell, defs[g], ref residual);
            if (i >= 0) remainder[g][i] = residual;
            else if (residual != 0)
            {
                r.quantity = residual * volume;
                inactiveRemainders.Add(r);
            }
        }
    }
}
