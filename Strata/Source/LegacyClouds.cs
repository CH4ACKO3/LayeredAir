using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Strata;
using Verse;
using SA = Strata.AtmosphereMapComponent;

namespace StrataAOPrototype;

internal static class LegacyClouds
{
    static readonly FieldInfo Clouds = AccessTools.Field(typeof(SA), "clouds"), Loaded = AccessTools.Field(typeof(SA), "loadedClouds");
    static readonly ConditionalWeakTable<SA, object[]> loading = new();
    internal static void Patch(Harmony h) => h.Patch(AccessTools.Method(typeof(SA), "ExposeData"),
        transpiler: new HarmonyMethod(typeof(LegacyClouds), nameof(PreserveList)));
    static IEnumerable<CodeInstruction> PreserveList(IEnumerable<CodeInstruction> codes)
    {
        foreach (var code in codes)
        {
            if (code.operand is MethodInfo m && m.DeclaringType == typeof(Scribe_Collections) && m.Name == "Look" &&
                m.IsGenericMethod && m.GetGenericArguments()[0].DeclaringType == typeof(SA))
            {
                yield return new CodeInstruction(OpCodes.Ldarg_0).WithLabels(code.labels).WithBlocks(code.blocks);
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(LegacyClouds), nameof(ReadList)).MakeGenericMethod(m.GetGenericArguments()));
            }
            else yield return code;
        }
    }
    static void ReadList<T>(ref List<T> list, string label, LookMode mode, object[] args, SA owner)
    {
        var state = loading.GetValue(owner, _ => new object[1]);
        if (Scribe.mode == LoadSaveMode.ResolvingCrossRefs || Scribe.mode == LoadSaveMode.PostLoadInit) list = (List<T>)state[0];
        Scribe_Collections.Look(ref list, label, mode, args);
        if (Scribe.mode == LoadSaveMode.LoadingVars) state[0] = list;
        if (Scribe.mode == LoadSaveMode.PostLoadInit) loading.Remove(owner);
    }
    internal static (Action queue, Action commit) Import(Layer layer, Action<int[], StrataGasDef, float> write)
    {
        var a = layer.Map.GetComponent<SA>();
        var rows = new List<(IntVec3 sample, float[] mix, int cells, bool saved)>();
        foreach (DictionaryEntry entry in (IDictionary)Clouds.GetValue(a))
        {
            var c = entry.Value; var type = c.GetType();
            rows.Add(((IntVec3)AccessTools.Field(type, "sample").GetValue(c),
                (float[])AccessTools.Field(type, "density").GetValue(c), (int)AccessTools.Field(type, "cells").GetValue(c), false));
        }
        if (Loaded.GetValue(a) is IEnumerable saved)
        foreach (var c in saved)
        {
            var type = c.GetType(); var names = (List<string>)AccessTools.Field(type, "gasDefs").GetValue(c);
            var amounts = (List<float>)AccessTools.Field(type, "amounts").GetValue(c);
            var mix = new float[DefDatabase<StrataGasDef>.DefCount];
            if (names != null && amounts != null)
            for (int i = 0; i < Math.Min(names.Count, amounts.Count); i++)
            {
                var gas = DefDatabase<StrataGasDef>.GetNamedSilentFail(names[i]);
                if (gas == null && amounts[i] > 0) throw new InvalidOperationException("Cannot migrate missing Strata gas: " + names[i]);
                if (gas != null) mix[gas.index] = amounts[i];
            }
            rows.Add(((IntVec3)AccessTools.Field(type, "sample").GetValue(c), mix, 0, true));
        }
        bool Background(float[] mix) => SA.Gases.All(g => g.index >= mix.Length ||
            (g == StrataGasDefOf.Strata_Oxygen || g == StrataGasDefOf.Strata_Nitrogen || g == StrataGasDefOf.Strata_Argon) ||
            mix[g.index] <= (g == StrataGasDefOf.Strata_CarbonDioxide ? .0004f : 0) + 1e-6f);
        var savedRooms = rows.Where(r => r.saved && r.sample.InBounds(layer.Map)).Select(r => r.sample.GetRoom(layer.Map)).ToHashSet();
        var groups = new Dictionary<Room, List<(float[] mix, int cells)>>();
        foreach (var row in rows)
        {
            if (row.mix.Any(v => !float.IsFinite(v) || v < 0)) throw new InvalidOperationException("Invalid legacy Strata gas density.");
            var room = row.sample.InBounds(layer.Map) ? row.sample.GetRoom(layer.Map) : null;
            if (room == null) throw new InvalidOperationException("Cannot locate legacy Strata cloud at " + row.sample);
            if (!row.saved && savedRooms.Contains(room) && Background(row.mix)) continue;
            if (!groups.TryGetValue(room, out var group)) groups[room] = group = new();
            group.Add((row.mix, row.cells > 0 ? row.cells : room.CellCount));
        }
        var writes = new List<(int[] cells, StrataGasDef gas, float value)>();
        foreach (var pair in groups)
        {
            var cells = pair.Key.Cells.Select(layer.Map.cellIndices.CellToIndex).Where(c => Topology.Air(layer, c)).ToArray();
            if (cells.Length == 0)
            {
                if (pair.Value.All(r => Background(r.mix))) continue;
                throw new InvalidOperationException("Legacy Strata room has no AO air cells: map " + layer.Map.uniqueID + ", room " + pair.Key.ID);
            }
            double weight = pair.Value.Sum(r => (double)r.cells);
            bool atmosphere = (bool)AccessTools.Field(typeof(SA), "breathableAirSeeded").GetValue(a) ||
                pair.Value.Any(r => new[] { StrataGasDefOf.Strata_Oxygen, StrataGasDefOf.Strata_Nitrogen, StrataGasDefOf.Strata_Argon }.Any(g => g.index < r.mix.Length && r.mix[g.index] > 0));
            foreach (var gas in SA.Gases)
            {
                if (AtmosphericMix.IsAtmosphericComponent(gas) && !atmosphere) continue;
                StrataFeatures.Binding(gas);
                double value = pair.Value.Sum(r => (gas.index < r.mix.Length ? r.mix[gas.index] : 0) * (double)r.cells) / Math.Max(weight, cells.Length);
                float limit = gas == StrataGasDefOf.Strata_DeepGas ? 3 : 1;
                if (value > limit + 1e-6) throw new InvalidOperationException("Legacy Strata gas exceeds AO capacity: " + gas.defName);
                writes.Add((cells, gas, (float)value));
            }
        }
        return (() => { foreach (var item in writes) write(item.cells, item.gas, item.value); }, () =>
        {
            ((IDictionary)Clouds.GetValue(a)).Clear(); Loaded.SetValue(a, null);
            if (rows.Count > 0) Log.Message("[StrataAO] Migrated " + rows.Count + " legacy gas cloud(s) on map " + layer.Map.uniqueID + ".");
        });
    }
}
