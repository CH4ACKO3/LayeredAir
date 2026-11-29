using System;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using RimWorld.Planet;
using Strata;
using Verse;
using AOMap = AtmosphereOverhaul.RimWorld.AtmosphereMapComponent;

namespace StrataAOPrototype;

public static class Coordinator
{
    internal static Layer[] Layers;
    internal static LayerLink[] Links;
    internal static Topology Topology;
    internal static PressureCoupler Solver;
    internal static TraceGasTransport Trace;
    static volatile Task CouplingTask;
    static int knownMapCount, discoveryTick;
    static int phase, nextTick, lastTick = -1;
    static readonly Action<AOMap, int> RaiseStepApplied = HarmonyLib.AccessTools.MethodDelegate<Action<AOMap, int>>(
        HarmonyLib.AccessTools.Method(typeof(AOMap), "RaiseStepApplied"));
    static bool failed, awaitingIdle;
    static List<VerticalFaceState> savedFaces = new();
    static List<GasRemainderState> savedGas = new();
    public static bool Dirty = true;
    static double lastSolveMilliseconds;
    static long Steps;
    public static string Status => failed ? "原型已停止：请检查日志" : Layers == null ? "未接管楼层" :
        $"{Layers.Length} 层，地图 {string.Join(",", Layers.Select(l => l.Map.uniqueID))}，{Topology?.VerticalFaces ?? 0} 个竖直面，{Steps} 步，气体周期 {GasClock.Epoch}，校正 {lastSolveMilliseconds:F2} ms";
    internal static bool Active => Layers != null && !failed && (PrototypeMod.Settings?.enabled == true || phase != 0);
    public static bool Owns(Map map) => Active && Layers.Any(l => l.Map == map);
    internal static bool Owns(AOMap comp) => Active && Layers.Any(l => l.Atmosphere == comp);
    internal static bool CouplingRunning(AOMap comp) => Owns(comp) && CouplingTask?.IsCompleted == false;
    internal static bool OwnsGas(object gas) => Active && Layers.Any(l => ReferenceEquals(AoAccess.Gases(l.Atmosphere), gas));
    internal static void StepApplied(AOMap map, int previousTick)
    {
        if (phase == 1 && Owns(map))
            Layers.First(l => l.Atmosphere == map).PendingStepApplied = previousTick;
        else RaiseStepApplied(map, previousTick);
    }
    static void PublishCompletedSteps()
    {
        if (Scribe.mode != LoadSaveMode.Inactive || Layers == null) return;
        foreach (var layer in Layers)
        {
            if (layer.PendingStepApplied is not int previous) continue;
            layer.PendingStepApplied = null;
            RaiseStepApplied(layer.Atmosphere, previous);
        }
    }
    public static void Reset(bool newGame = false)
    {
        if (newGame)
        {
            AwaitDiscardedWork(CouplingTask);
            if (Layers != null) foreach (var layer in Layers) AwaitDiscardedWork(AoAccess.SimulationTask(layer.Atmosphere));
        }
        else if (CouplingTask != null) FinishCoupling();
        GasClock.Reset(newGame);
        StrataFeatures.Reset(newGame);
        ShipAtmosphereTransport.Reset(newGame);
        if (Layers != null) foreach (var l in Layers) AoAccess.MasksDirty(l.Atmosphere) = true;
        Layers = null; Links = null; Topology = null; Solver = null; Trace = null; CouplingTask = null;
        phase = 0; nextTick = 0; lastTick = -1; failed = false; Steps = 0; lastSolveMilliseconds = 0; Dirty = true; awaitingIdle = false;
        if (newGame) { savedFaces = new(); savedGas = new(); }
    }
    internal static void AwaitDiscardedWork(Task task)
    {
        // Old maps have already been cleared when a new Game is constructed.
        // Wait for workers without publishing their results to those maps.
        try { task?.GetAwaiter().GetResult(); }
        catch (Exception error) { Log.Warning("[StrataAO] Discarded old-session task: " + error.GetBaseException().Message); }
    }
    public static bool SelectStack()
    {
        var edges = new List<(Map lower, Map upper)>();
        foreach (var child in Find.Maps.OrderBy(m => m.uniqueID))
        {
            if (ShipAtmosphereTransport.IsPacked(child)) continue;
            if (child.Parent is not PocketMapParent parent || parent.sourceMap == null || !Find.Maps.Contains(parent.sourceMap)) continue;
            if (ShipAtmosphereTransport.IsPacked(parent.sourceMap)) continue;
            if (StrataMapUtility.IsUpperLevel(child)) edges.Add((parent.sourceMap, child));
            else if (StrataMapUtility.IsUnderground(child)) edges.Add((child, parent.sourceMap));
        }
        if (Layers != null && Links.Length == edges.Count && Links.Select((l, i) =>
            l.Lower.Map == edges[i].lower && l.Upper.Map == edges[i].upper).All(same => same)) return Layers.All(l => l.Idle);
        if (Layers != null && Layers.Any(l => !l.Idle)) return false;
        if (edges.Count == 0) { if (Layers != null) Detach(); return false; }
        var selected = edges.SelectMany(e => new[] { e.lower, e.upper }).Distinct().OrderBy(m => m.uniqueID)
            .Select(m => Layers?.FirstOrDefault(l => l.Map == m) ?? new Layer(m)).ToArray();
        if (selected.Any(l => l.Engine == null)) return false;
        CaptureState();
        if (Layers != null) foreach (var l in Layers) AoAccess.MasksDirty(l.Atmosphere) = true;
        Layers = selected; awaitingIdle = true;
        Links = edges.Select(e => new LayerLink(Layers.First(l => l.Map == e.lower), Layers.First(l => l.Map == e.upper))).ToArray();
        Dirty = true;
        foreach (var l in Layers) AoAccess.MasksDirty(l.Atmosphere) = true;
        Log.Message("[StrataAO] Unified stack: maps " + string.Join(",", Layers.Select(l => l.Map.uniqueID)) +
            "; " + Links.Length + " floor links; AO temporal refinement disabled for these maps.");
        return Layers.All(l => l.Idle);
    }
    public static void Tick()
    {
        if (failed || PrototypeMod.Settings == null || Current.ProgramState != ProgramState.Playing) return;
        int tick = Find.TickManager.TicksGame;
        if (lastTick == tick) return; lastTick = tick;
        try
        {
            if (phase == 0) PublishCompletedSteps();
            if (!PrototypeMod.Settings.enabled && phase == 0) { if (Layers != null) Detach(); return; }
            if (phase == 0 && (Dirty || Find.Maps.Count != knownMapCount || tick >= discoveryTick))
            {
                if (!SelectStack())
                {
                    if (Layers == null) { Dirty = false; knownMapCount = Find.Maps.Count; discoveryTick = tick + 120; }
                    return;
                }
                knownMapCount = Find.Maps.Count;
                discoveryTick = tick + 120;
            }
            if (Layers == null) return;
            if (awaitingIdle)
            {
                if (Layers.Any(l => !l.Idle)) return;
                awaitingIdle = false;
            }
            GasClock.TickWorkers(tick);
            if (phase == 3)
            {
                if (!GasClock.Ready) return;
                CompleteEpoch(); return;
            }
            if (phase == 2)
            {
                if (!CouplingTask.IsCompleted) return;
                FinishCoupling(); GasClock.Start(Layers); phase = 3; return;
            }
            if (Layers.Any(l => !l.Idle)) return;
            foreach (var l in Layers) { AoAccess.Complete(l.Atmosphere); AoAccess.Gases(l.Atmosphere).CompleteScheduledBatchIfReady(); }
            if (phase == 1)
            {
                phase = 2;
                CouplingTask = Task.Run(() => WithEngineLocks(() =>
                {
                    SolveStack();
                    foreach (var l in Layers) l.Engine.PublishSnapshot();
                }));
                return;
            }
            if (tick < nextTick) return;
            PrepareStack(tick);
            WithEngineLocks(() => StrataFeatures.Prepare(tick));
            phase = 1;
            foreach (var l in Layers) AoAccess.Start(l.Atmosphere);
        }
        catch (Exception error) { Stop(error); }
    }
    static void Stop(Exception error)
    {
        failed = true;
        if (Layers != null) foreach (var l in Layers) AoAccess.MasksDirty(l.Atmosphere) = true;
        Log.Error("[StrataAO] Prototype stopped: " + error);
    }
    internal static void MaskRebuilt(AOMap comp)
    {
        if (!Owns(comp)) return;
        var layer = Layers.First(l => l.Atmosphere == comp);
        layer.NativeRoofMask ??= new float[layer.Engine.Size];
        Array.Copy(layer.Engine.RoofMask, layer.NativeRoofMask, layer.Engine.Size);
        DeviceTopology.ApplyMasks(layer);
        Dirty = true;
    }
    static void ApplyStackBoundaries()
    {
        foreach (var layer in Layers)
            Array.Copy(layer.NativeRoofMask, layer.Engine.RoofMask, layer.Engine.Size);
        var applied = new HashSet<Layer>();
        void Apply(Layer lower)
        {
            if (!applied.Add(lower)) return;
            foreach (var link in Links.Where(l => l.Lower == lower))
            {
                Apply(link.Upper);
                Topology.ApplyLowerBoundary(lower, link.Upper);
            }
        }
        foreach (var layer in Layers) Apply(layer);
        foreach (var layer in Layers)
        {
            layer.GasRoofFactors ??= new float[layer.Engine.Size];
            for (int c = 0; c < layer.GasRoofFactors.Length; c++)
                layer.GasRoofFactors[c] = layer.Engine.RoofMask[c] > .5f ? .5f : 1f;
        }
    }
    static void PrepareStack(int tick)
    {
        foreach (var l in Layers) l.Prepare(tick);
        if (Dirty || Topology == null || Topology.PortalsChanged || Topology.DevicesChanged) RebuildTopology();
    }
    public static void RebuildTopology()
    {
        if (Layers == null || Layers.Any(l => !l.Idle)) throw new InvalidOperationException("All stack AO engines must be idle before rebuilding.");
        CaptureState();
        foreach (var l in Layers)
        {
            AoAccess.Refresh(l.Atmosphere);
            AoAccess.Rebuild(l.Atmosphere);
            AoAccess.Gases(l.Atmosphere).CompleteScheduledBatchIfReady();
        }
        ApplyStackBoundaries();
        Topology = new Topology(Layers, Links); Solver = new PressureCoupler(Topology); Trace = new TraceGasTransport(Topology, def =>
        {
            var gas = Strata.AtmosphereMapComponent.Gases.FirstOrDefault(g => g != StrataGasDefOf.Strata_Oxygen &&
                g != StrataGasDefOf.Strata_Nitrogen && g != StrataGasDefOf.Strata_Argon && StrataFeatures.Binding(g) == def);
            return gas == null ? 0 : gas.buoyant ? 1 : -1;
        });
        var speeds = savedFaces.ToDictionary(s => s.key, s => s.speed);
        foreach (var f in Topology.Faces) if (f.Vertical && speeds.TryGetValue(f.Key, out double speed)) f.Speed = speed;
        Trace.Restore(savedGas);
        Dirty = false;
    }
    static void FinishCoupling()
    {
        var task = CouplingTask; CouplingTask = null;
        task.GetAwaiter().GetResult();
        Trace.Apply(Solver.Parcels, TimeStep);
        foreach (var l in Layers) AoAccess.DirtyOverlays(l.Atmosphere);
        phase = 0; Steps++;
    }
    static double TimeStep => Layers.Min(l => l.Settings.TimeStep);
    // Layer order is stable by map ID, including after discovery of new floors.
    static void WithEngineLocks(Action action)
    {
        int held = 0;
        try
        {
            foreach (var l in Layers) { Monitor.Enter(AoAccess.EngineLock(l.Atmosphere)); held++; }
            action();
        }
        finally { while (held > 0) Monitor.Exit(AoAccess.EngineLock(Layers[--held].Atmosphere)); }
    }
    static void SolveStack()
    {
        long started = Stopwatch.GetTimestamp();
        Solver.Step(TimeStep);
        lastSolveMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }
    public static void FlushForSave()
    {
        if (Layers == null) return;
        if (CouplingTask != null) { FinishCoupling(); GasClock.Start(Layers); phase = 3; }
        if (phase == 3) CompleteEpoch();
        if (phase != 1)
        {
            foreach (var l in Layers) { AoAccess.SimulationTask(l.Atmosphere)?.GetAwaiter().GetResult(); AoAccess.Gases(l.Atmosphere).WaitForRunningTask(-1); }
            WithEngineLocks(StrataFeatures.ApplyQueued);
            return;
        }
        foreach (var l in Layers) AoAccess.SimulationTask(l.Atmosphere)?.GetAwaiter().GetResult();
        foreach (var l in Layers) { AoAccess.Complete(l.Atmosphere); AoAccess.Gases(l.Atmosphere).CompleteScheduledBatchIfReady(); }
        WithEngineLocks(() =>
        {
            SolveStack();
            Trace.Apply(Solver.Parcels, TimeStep); foreach (var l in Layers) l.Publish();
            StrataFeatures.ApplyQueued();
        });
        phase = 0; Steps++;
        GasClock.Start(Layers); CompleteEpoch();
    }
    static void CompleteEpoch()
    {
        GasClock.Complete();
        phase = 0;
        nextTick = Find.TickManager.TicksGame + Math.Max(1, AtmosphereOverhaul.AtmosphereOverhaulSettings.SimulationIntervalTicks);
        PublishCompletedSteps();
    }
    public static void Detach()
    {
        FlushForSave(); CaptureState(); Reset();
    }
    static void CaptureState()
    {
        if (Topology == null) return;
        savedFaces = Topology.Faces.Where(f => f.Vertical).Select(f => new VerticalFaceState { key = f.Key, speed = f.Speed }).ToList();
        savedGas = Trace.Capture();
    }
    public static void ExposeData()
    {
        if (Scribe.mode == LoadSaveMode.Saving) { FlushForSave(); CaptureState(); }
        Scribe_Collections.Look(ref savedFaces, "verticalFaces", LookMode.Deep);
        Scribe_Collections.Look(ref savedGas, "gasRemainders", LookMode.Deep);
        StrataFeatures.ExposeData();
        GasClock.ExposeData();
        ShipAtmosphereTransport.ExposeData();
        savedFaces ??= new(); savedGas ??= new();
    }
}
