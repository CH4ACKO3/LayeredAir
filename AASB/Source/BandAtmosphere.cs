using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using AsAboveSoBelow;
using AtmosphereOverhaul.Gases;
using AtmosphereOverhaul.RimWorld;
using AtmosphereOverhaul.Simulation;
using HarmonyLib;
using Verse;
using AOMap = AtmosphereOverhaul.RimWorld.AtmosphereMapComponent;

namespace AasbAO;

public sealed class PrototypeMod : Mod
{
    internal static readonly Tuning Settings = new();
    internal sealed class Tuning
    {
        internal readonly float layerHeight = 3, verticalDiffusivity = .4f, settlingSpeed = 0;
        internal readonly bool transportMomentum = true;
    }
    public PrototypeMod(ModContentPack pack) : base(pack)
    {
        var h = new Harmony("ch4acko3.aasbao");
        void Patch(Type t, string name, string handler, bool before = false)
        {
            var hm = new HarmonyMethod(typeof(BandAtmosphere), handler);
            h.Patch(AccessTools.Method(t, name), before ? hm : null, before ? null : hm);
        }
        Patch(typeof(MapObstacleMaskBuilder), "Rebuild", nameof(BandAtmosphere.MaskReady));
        Patch(typeof(AOMap), "StartSimulationTask", nameof(BandAtmosphere.PrepareStep), true);
        Patch(typeof(AOMap), "ApplyTargetWindSourcesAfterSolverUnsafe", nameof(BandAtmosphere.Solve));
        Patch(typeof(AOMap), "CompleteFinishedSimulation", nameof(BandAtmosphere.CommitIfReady), true);
        h.Patch(AccessTools.PropertyGetter(typeof(AOMap), "SimulationRunning"), postfix:
            new HarmonyMethod(typeof(BandAtmosphere), nameof(BandAtmosphere.AwaitingCommit)));
        Patch(typeof(AOMap), "TickTemporalPatch", nameof(BandAtmosphere.AllowFineStep), true);
        Patch(typeof(AOMap), "RefreshRuntimeSettings", nameof(BandAtmosphere.SettingsReady));
        Patch(typeof(AOMap), "ExposeData", nameof(BandAtmosphere.BeforeScribe), true);
        Patch(typeof(ABBandMap), "DirtySeeBelowCache", nameof(BandAtmosphere.Dirty));
        Patch(typeof(AtmosphereGasManager), "CaptureSingleGasBatch", nameof(BandAtmosphere.GasCaptured));
        Patch(typeof(AtmosphereGasManager), "TickGasScheduler", nameof(BandAtmosphere.CanDispatchGas), true);
        Patch(typeof(LocalAtmosphereEngine), "AdvectVelocity", nameof(BandAtmosphere.WindAdvected));
        Patch(typeof(LocalAtmosphereEngine), "LimitScalarTraceToWalls", nameof(BandAtmosphere.LimitScalarTraces));
        Patch(typeof(AOMap), "PreparePendingFieldDeltasUnsafe", nameof(BandAtmosphere.OutdoorSources));
        Patch(typeof(LocalAtmosphereEngine), "AdvectPassiveScalar", nameof(BandAtmosphere.PassiveAdvected));
        h.Patch(AccessTools.Method(typeof(GenTemperature), "TryGetTemperatureForCell"), postfix:
            new HarmonyMethod(typeof(BandAtmosphere), nameof(BandAtmosphere.TemperatureRead)) { priority = Priority.Last });
    }
}

// This map component owns the state even when the camera is on a different band.
public sealed class BandAtmosphere : MapComponent
{
    internal static readonly ConditionalWeakTable<LocalAtmosphereEngine, BandAtmosphere> Engines = new();
    static readonly ConditionalWeakTable<AOMap, BandAtmosphere> Active = new();
    Layer layer;
    internal BandBoundary Boundary;
    Topology topology;
    PressureCoupler solver;
    TraceGasTransport trace;
    bool rebuild, hasTransfer;
    double elapsed;
    List<VerticalFaceState> speeds;
    List<GasRemainderState> remainders;
    public BandAtmosphere(Map map) : base(map) { }
    public static void MaskReady(Map __0, LocalAtmosphereEngine __1)
    {
        var bands = __0.GetComponent<ABBandMap>();
        if (bands?.Banded != true) return;
        var state = __0.GetComponent<BandAtmosphere>();
        if (state == null) return;
        state.layer ??= new Layer(__0);
        Active.GetValue(state.layer.Atmosphere, _ => state);
        Engines.GetValue(__1, _ => state);
        state.Boundary = new BandBoundary(bands, __1);
        state.rebuild = true;
    }
    public static void PrepareStep(AOMap __instance)
    {
        if (!Active.TryGetValue(__instance, out var s))
        {
            var bands = __instance.map.GetComponent<ABBandMap>();
            if (bands?.Banded != true) return;
            AoAccess.Rebuild(__instance);
            if (!Active.TryGetValue(__instance, out s)) return;
        }
        if (!s.rebuild) return;
        s.Capture();
        s.topology = new Topology(s.layer, s.map.GetComponent<ABBandMap>());
        s.solver = new PressureCoupler(s.topology);
        s.trace = new TraceGasTransport(s.topology);
        if (s.speeds != null)
        {
            var saved = s.speeds.ToDictionary(f => f.key, f => f.speed);
            foreach (var f in s.topology.Faces)
                if (f.Vertical && saved.TryGetValue(f.Key, out double speed)) f.Speed = speed;
        }
        s.trace.Restore(s.remainders);
        s.speeds = null; s.remainders = null; s.rebuild = false;
    }
    public static void Solve(AOMap __instance)
    {
        if (!Active.TryGetValue(__instance, out var s) || s.solver == null) return;
        var e = s.layer.Engine;
        s.ApplyClimate(e, s.layer.Settings);
        if (s.topology.VerticalFaces == 0) return;
        s.elapsed = s.layer.Settings.TimeStep;
        s.solver.Step(s.elapsed);
        s.hasTransfer = true;
    }
    public static void AwaitingCommit(AOMap __instance, ref bool __result)
    {
        if (!__result && Active.TryGetValue(__instance, out _)) __result = AoAccess.SimulationTask(__instance) != null;
    }
    public static bool CommitIfReady(AOMap __instance)
    {
        if (!Active.TryGetValue(__instance, out var s) || AoAccess.SimulationTask(__instance)?.IsCompletedSuccessfully != true || !s.hasTransfer) return true;
        var gas = AoAccess.Gases(__instance);
        if (gas.HasRunningTask) return false;
        gas.CompleteScheduledBatchIfReady();
        s.trace.Apply(s.solver.Parcels, s.elapsed);
        s.hasTransfer = false;
        return true;
    }
    static void Flush(AOMap ao)
    {
        AoAccess.SimulationTask(ao)?.GetAwaiter().GetResult();
        AoAccess.Gases(ao).WaitForRunningTask(-1);
        AoAccess.Complete(ao);
    }
    public static bool CanDispatchGas(LocalAtmosphereEngine engine) =>
        engine == null || !Engines.TryGetValue(engine, out var s) ||
        AoAccess.SimulationTask(s.layer.Atmosphere)?.IsCompletedSuccessfully != true || !s.hasTransfer;
    public static void BeforeScribe(AOMap __instance)
    {
        if (Scribe.mode == LoadSaveMode.Saving && Active.TryGetValue(__instance, out _)) Flush(__instance);
    }
    void Capture()
    {
        if (trace == null) return;
        speeds = topology.Faces.Where(f => f.Vertical && f.Speed != 0)
            .Select(f => new VerticalFaceState { key = f.Key, speed = f.Speed }).ToList();
        remainders = trace.Capture();
    }
    public override void ExposeData()
    {
        if (Scribe.mode == LoadSaveMode.Saving && layer != null) { Flush(layer.Atmosphere); Capture(); }
        Scribe_Collections.Look(ref speeds, "aasbAoFaces", LookMode.Deep);
        Scribe_Collections.Look(ref remainders, "aasbAoRemainders", LookMode.Deep);
    }
    public static bool AllowFineStep(AOMap __instance) => __instance.map.GetComponent<ABBandMap>()?.Banded != true;
    public static void SettingsReady(AOMap __instance)
    {
        if (!AllowFineStep(__instance)) AoAccess.Settings(__instance).EnableTemporalPatches = 0;
    }
    public static void Dirty(ABBandMap __instance)
    {
        if (__instance.Banded && __instance.map.GetComponent<AOMap>() is AOMap ao)
            AoAccess.MasksDirty(ao) = true;
    }
    public static void TemperatureRead(IntVec3 c, Map map, bool __result, ref float tempResult)
    {
        if (__result && map?.GetComponent<BandAtmosphere>() is { Boundary: not null } s && !s.map.GetComponent<ABBandMap>().InGutter(c))
        {
            var e = s.layer.Engine;
            if (c.InBounds(map) && e.TryGetTemperatureSnapshot(map.cellIndices.CellToIndex(c), out var t)) tempResult = t;
        }
    }

    static readonly Type Context = AccessTools.Method(typeof(AtmosphereGasManager), "CaptureSingleGasBatch").ReturnType;
    static readonly FieldInfo GasRoof = AccessTools.Field(Context, "RoofDissipationFactors");
    static readonly FieldInfo GasZ = AccessTools.Field(Context, "VelocityZ");
    static readonly FieldInfo Gas = AccessTools.Field(Context, "Gas");
    static readonly FieldInfo Rate = AccessTools.Field(Gas.FieldType, "AdvectionRate");
    public static void OutdoorSources(AOMap __instance, float[] ___pendingTemperatureDeltas, float[] ___pendingMoistureDeltas)
    {
        if (!Active.TryGetValue(__instance, out var s)) return;
        var e = s.layer.Engine; var settings = s.layer.Settings; var b = s.Boundary;
        if (e.AmbientSurfacePressurePa <= 0) return;
        float rate = settings.OutdoorTemperatureRelaxation * (settings.EnableGroundHeating > 0 ? .5f : 1);
        float ambient = settings.AmbientTemperatureCelsius;
        float Vapor(float temp) => e.RelativeHumidityToAbsoluteVapor(temp, settings.AmbientRelativeHumidity, settings);
        float baseVapor = Vapor(ambient);
        for (int band = 0; band < b.Count; band++)
        {
            float offset = b.TemperatureOffset[band];
            if (offset == 0) continue;
            float heat = offset * rate;
            float humidity = (Vapor(ambient + offset) - baseVapor) * settings.OutdoorHumidityRelaxation;
            foreach (int i in b.Outdoor[band])
            {
                ___pendingTemperatureDeltas[i] += heat;
                ___pendingMoistureDeltas[i] += humidity;
            }
        }
    }
    public static void GasCaptured(LocalAtmosphereEngine engine, LocalAtmosphereSettings settings, object __result)
    {
        if (__result == null || !Engines.TryGetValue(engine, out var s)) return;
        var b = s.Boundary;
        GasRoof.SetValue(__result, b.RoofFactors);
        float dt = settings.TimeStep * (float)Rate.GetValue(Gas.GetValue(__result));
        if (dt <= 0) return;
        float[] wind = (float[])GasZ.GetValue(__result);
        var clipped = ClipTraces(b, wind, dt, copy: true);
        if (!ReferenceEquals(clipped, wind)) GasZ.SetValue(__result, clipped);
    }
    public static void LimitScalarTraces(LocalAtmosphereEngine __instance, float dt)
    {
        if (dt > 0 && Engines.TryGetValue(__instance, out var s))
            ClipTraces(s.Boundary, __instance.VelocityZ.Read, dt, copy: false);
    }
    static float[] ClipTraces(BandBoundary b, float[] wind, float dt, bool copy)
    {
        float[] clipped = copy ? null : wind;
        for (int band = 0; band < b.Count; band++)
        for (int row = 0; row < b.Height; row++)
        {
            float min = (row + 1 - b.Height) / dt, max = row / dt;
            int start = (band * b.Slot + row) * b.Width;
            for (int i = start; i < start + b.Width; i++)
            {
                if (wind[i] >= min && wind[i] <= max) continue;
                clipped ??= (float[])wind.Clone();
                clipped[i] = Math.Clamp(wind[i], min, max);
            }
        }
        return clipped ?? wind;
    }
    public static void WindAdvected(LocalAtmosphereEngine __instance, float dt, float ambientWindEast, float ambientWindNorth, float ambientNudgeFraction)
    {
        if (!Engines.TryGetValue(__instance, out var s)) return;
        var e = __instance; var b = s.Boundary;
        var x = e.VelocityX.Read; var z = e.VelocityZ.Read;
        // The native field swapped buffers. Write still contains the old velocity.
        var prevX = e.VelocityX.Write; var prevZ = e.VelocityZ.Write;
        float nudge = Math.Clamp(ambientNudgeFraction, 0, 1);
        for (int band = 0; band < b.Count; band++)
        for (int row = 0; row < b.Height; row++)
        {
            int start = (band * b.Slot + row) * b.Width;
            for (int i = start; i < start + b.Width; i++)
            {
                if (e.ObstacleMask[i] <= 0) continue;
                float past = row - dt * prevZ[i];
                bool exterior = e.RoofMask[i] <= .5f;
                if (past < 0 || past > b.Height - 1)
                {
                    x[i] = exterior ? ambientWindEast * b.WindFactor[band] : prevX[i];
                    z[i] = exterior ? ambientWindNorth * b.WindFactor[band] : prevZ[i];
                }
                else if (exterior)
                {
                    x[i] += ambientWindEast * (b.WindFactor[band] - 1) * nudge;
                    z[i] += ambientWindNorth * (b.WindFactor[band] - 1) * nudge;
                }
            }
        }
    }
    public static void PassiveAdvected(LocalAtmosphereEngine __instance, float[] source, float[] target, float dt)
    {
        if (!Engines.TryGetValue(__instance, out var s)) return;
        var b = s.Boundary;
        for (int band = 0; band < b.Count; band++)
        for (int row = 0; row < b.Height; row++)
        {
            int start = (band * b.Slot + row) * b.Width;
            for (int i = start + 1; i < start + b.Width - 1; i++)
            {
                float past = row - dt * __instance.VelocityZSnapshot[i];
                if ((past < 0 || past > b.Height - 1) && __instance.ObstacleMask[i] > 0) target[i] = source[i];
            }
        }
    }
    void ApplyClimate(LocalAtmosphereEngine e, LocalAtmosphereSettings settings)
    {
        var b = Boundary;
        if (e.AmbientSurfacePressurePa <= 0) return;
        for (int band = 0; band < b.Count; band++)
        {
            float outside = settings.AmbientTemperatureCelsius + b.TemperatureOffset[band];
            for (int row = 0; row < b.Height; row++)
            {
                int start = (band * b.Slot + row) * b.Width;
                for (int x = 0; x < b.Width; x += (row == 0 || row == b.Height - 1) ? 1 : b.Width - 1)
                {
                    int i = start + x;
                    if (e.RoofMask[i] > .5f || e.ObstacleMask[i] <= 0) continue;
                    e.Temperature.Read[i] = outside;
                    if (x == 0 || x == b.Width - 1) e.VelocityX.Read[i] = settings.AmbientWindSpeed * b.WindFactor[band];
                    if (row == 0 || row == b.Height - 1) e.VelocityZ.Read[i] = settings.AmbientWindNorthSpeed * b.WindFactor[band];
                }
            }
        }
    }
}
