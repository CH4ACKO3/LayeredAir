using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using AtmosphereOverhaul.Gases;
using HarmonyLib;
using Verse;

namespace StrataAOPrototype;

// One gas batch per coupled atmosphere step. Each map computes its gases in
// order on a worker; no floor publishes until every map has completed the epoch.
internal static class GasClock
{
    sealed class Result
    {
        internal AtmosphereGasManager Manager;
        internal object[] Batches;
    }
    static readonly MethodInfo Capture = AccessTools.Method(typeof(AtmosphereGasManager), "CaptureSingleGasBatch");
    static readonly MethodInfo Compute = AccessTools.Method(typeof(AtmosphereGasManager), "ComputeGasBatch");
    static readonly MethodInfo Apply = AccessTools.Method(typeof(AtmosphereGasManager), "ApplyGasBatchResult");
    static readonly FieldInfo ContextTimeStep = AccessTools.Field(Capture.ReturnType, "TimeStep");
    static readonly FieldInfo ContextRoofFactors = AccessTools.Field(Capture.ReturnType, "RoofDissipationFactors");
    static Task<Result[]> task;
    static Layer[] layers;
    static long epoch;
    static int lastWorkerTick = -1;
    [ThreadStatic] internal static bool CallingWorkers;
    internal static long Epoch => epoch;
    internal static bool Pending => task != null;
    internal static bool Ready => task?.IsCompleted == true;
    internal static void Start(Layer[] selected)
    {
        if (Pending) throw new InvalidOperationException("A gas epoch is still pending.");
        layers = selected;
        int interval = Math.Max(1, AtmosphereOverhaul.AtmosphereOverhaulSettings.SimulationIntervalTicks);
        float dt = selected.Min(l => l.Settings.TimeStep);
        var work = new List<(AtmosphereGasManager manager, object[] contexts)>();
        foreach (var layer in selected)
        {
            var manager = AoAccess.Gases(layer.Atmosphere); var contexts = new List<object>();
            // A lower ceiling opening leads into the upper map, not directly outside.
            foreach (var gas in AoAccess.GasStates(manager))
            {
                if (gas.Def.AO_transferSetting?.scheduled != true) continue;
                object context = Capture.Invoke(manager, new object[] { gas, layer.Engine, layer.Settings, interval });
                if (context == null) continue;
                ContextTimeStep.SetValue(context, dt);
                ContextRoofFactors.SetValue(context, layer.GasRoofFactors); contexts.Add(context);
            }
            work.Add((manager, contexts.ToArray()));
        }
        task = Task.WhenAll(work.Select(w => w.contexts.Length == 0
            ? Task.FromResult(new Result { Manager = w.manager, Batches = Array.Empty<object>() })
            : Task.Run(() => new Result { Manager = w.manager,
                Batches = w.contexts.Select(c => Compute.Invoke(null, new[] { c })).ToArray() })));
    }
    internal static void Complete()
    {
        if (task == null) return;
        var pending = task; task = null;
        var results = pending.GetAwaiter().GetResult();
        foreach (var result in results)
        foreach (var batch in result.Batches) Apply.Invoke(result.Manager, new[] { batch });
        epoch++;
        foreach (var layer in layers)
        {
            AoAccess.Gases(layer.Atmosphere).NotifySnapshotPublished();
            AoAccess.DirtyOverlays(layer.Atmosphere);
        }
        layers = null;
    }
    internal static void TickWorkers(int tick)
    {
        if (lastWorkerTick == tick) return;
        lastWorkerTick = tick; CallingWorkers = true;
        try { foreach (var l in Coordinator.Layers) AoAccess.Gases(l.Atmosphere).TickWorkers(l.Engine); }
        finally { CallingWorkers = false; }
    }
    internal static void Reset(bool newGame)
    {
        if (newGame) { Coordinator.AwaitDiscardedWork(task); task = null; }
        else Complete();
        lastWorkerTick = -1; CallingWorkers = false; layers = null;
        if (newGame) epoch = 0;
    }
    internal static void ExposeData() => Scribe_Values.Look(ref epoch, "strataAoGasEpoch", 0L);
}
