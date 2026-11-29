using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AtmosphereOverhaul.Gases;
using AtmosphereOverhaul.RimWorld;
using AtmosphereOverhaul.Simulation;
using HarmonyLib;
using Verse;
using AOMap = AtmosphereOverhaul.RimWorld.AtmosphereMapComponent;

#if AASB
namespace AasbAO;
#else
namespace StrataAOPrototype;
#endif

internal static class AoAccess
{
    internal static readonly AccessTools.FieldRef<AOMap, LocalAtmosphereEngine> Engine = AccessTools.FieldRefAccess<AOMap, LocalAtmosphereEngine>("engine");
    internal static readonly AccessTools.FieldRef<AOMap, LocalAtmosphereSettings> Settings = AccessTools.FieldRefAccess<AOMap, LocalAtmosphereSettings>("settings");
    internal static readonly AccessTools.FieldRef<AOMap, AtmosphereGasManager> Gases = AccessTools.FieldRefAccess<AOMap, AtmosphereGasManager>("gasManager");
    internal static readonly AccessTools.FieldRef<AOMap, object> EngineLock = AccessTools.FieldRefAccess<AOMap, object>("engineLock");
    internal static readonly AccessTools.FieldRef<AOMap, bool> MasksDirty = AccessTools.FieldRefAccess<AOMap, bool>("masksDirty");
    internal static readonly AccessTools.FieldRef<AOMap, int> LaunchTick = AccessTools.FieldRefAccess<AOMap, int>("lastSimulationLaunchTick");
    internal static readonly AccessTools.FieldRef<AOMap, bool> Pending = AccessTools.FieldRefAccess<AOMap, bool>("coarseSimulationPending");
    internal static readonly AccessTools.FieldRef<AOMap, bool> Explosion = AccessTools.FieldRefAccess<AOMap, bool>("explosionSimulationRequested");
    internal static readonly AccessTools.FieldRef<AOMap, Task> SimulationTask = AccessTools.FieldRefAccess<AOMap, Task>("simulationTask");
    internal static readonly AccessTools.FieldRef<LocalAtmosphereEngine, float[]> OxygenResidual = AccessTools.FieldRefAccess<LocalAtmosphereEngine, float[]>("oxygenResidual");
    internal static readonly AccessTools.FieldRef<AtmosphereGasManager, List<AtmosphereGasState>> GasStates = AccessTools.FieldRefAccess<AtmosphereGasManager, List<AtmosphereGasState>>("gases");
    internal static readonly Action<AOMap> Refresh = Method("RefreshRuntimeSettings");
    internal static readonly Action<AOMap> Rebuild = Method("RebuildObstacleMask");
    internal static readonly Action<AOMap> Prepare = Method("PrepareTemperatureSources");
    internal static readonly Action<AOMap> Start = Method("StartSimulationTask");
    internal static readonly Action<AOMap> Complete = Method("CompleteFinishedSimulation");
    internal static readonly Action<AOMap> CompleteFine = Method("CompleteFinishedPatchSimulation");
    internal static readonly Action<AOMap> DirtyOverlays = Method("SetOverlayDrawersDirty");
    internal static readonly Action<LocalAtmosphereEngine> RebuildOddities = AccessTools.MethodDelegate<Action<LocalAtmosphereEngine>>(
        AccessTools.Method(typeof(LocalAtmosphereEngine), "RebuildOddityCells"));
    internal static readonly Action<LocalAtmosphereEngine, int, float> AddPressure = AccessTools.MethodDelegate<Action<LocalAtmosphereEngine, int, float>>(AccessTools.Method(typeof(LocalAtmosphereEngine), "AddStoredPressurePa"));
    internal static float AbsolutePressure(LocalAtmosphereEngine engine, int cell) => engine.CompressibleActive
        ? Math.Max(0, engine.AmbientSurfacePressurePa + engine.StoredPressureAt(cell))
        : AtmosphereColorUtility.PressurePascalsFromSolver(engine.Pressure.Read[cell]);

    // Match AO's roofed thermal baseline in ApplyThermodynamicPressureBaseline.
    internal static float PressureBaseline(LocalAtmosphereEngine engine, int cell, LocalAtmosphereSettings settings, float temperature)
    {
        if (engine.RoofMask[cell] <= .5f) return engine.AmbientSurfacePressurePa;
        float ambient = settings.AmbientTemperatureCelsius + 273.15f;
        float kelvin = Math.Max(1f, Math.Max(settings.MinimumTemperatureCelsius, temperature) + 273.15f);
        return engine.AmbientSurfacePressurePa * (kelvin / (ambient <= .01f ? 273.15f : ambient));
    }

    internal static void AddPublishedPressure(LocalAtmosphereEngine engine, int cell, float pascals, float baselineChange = 0)
    {
        if (pascals == 0 && baselineChange == 0) return;
        if (engine.CompressibleActive)
        {
            float before = engine.StoredPressurePa[cell];
            AddPressure(engine, cell, pascals);
            pascals = engine.StoredPressurePa[cell] - before;
        }
        else engine.PressureOddityPa[cell] += pascals - baselineChange;
        engine.Pressure.Read[cell] += pascals / AtmosphereColorUtility.CurrentSolverPressureToPascals();
    }
    static Action<AOMap> Method(string name) => AccessTools.MethodDelegate<Action<AOMap>>(AccessTools.Method(typeof(AOMap), name));
}

internal sealed class Layer
{
    internal readonly Map Map;
    internal readonly AOMap Atmosphere;
    internal LocalAtmosphereEngine Engine => AoAccess.Engine(Atmosphere);
    internal LocalAtmosphereSettings Settings => AoAccess.Settings(Atmosphere);
    internal int[] NodeAt;
    internal int Ordinal;
#if !AASB
    internal float[] NativeRoofMask, GasRoofFactors;
    internal int? PendingStepApplied;
#endif
    internal Layer(Map map) { Map = map; Atmosphere = map.GetComponent<AOMap>() ?? throw new InvalidOperationException("Map has no AO component"); }
    internal void Prepare(int tick)
    {
        AoAccess.CompleteFine(Atmosphere);
        AoAccess.Complete(Atmosphere);
        AoAccess.Gases(Atmosphere).CompleteScheduledBatchIfReady();
        AoAccess.Refresh(Atmosphere);
        if (AoAccess.MasksDirty(Atmosphere)) AoAccess.Rebuild(Atmosphere);
        AoAccess.Prepare(Atmosphere);
        AoAccess.Pending(Atmosphere) = false;
        AoAccess.Explosion(Atmosphere) = false;
        AoAccess.LaunchTick(Atmosphere) = tick;
    }
    internal bool Idle => !Atmosphere.SimulationRunning && !AoAccess.Gases(Atmosphere).HasRunningTask;
    internal void Publish() { Engine.PublishSnapshot(); AoAccess.Gases(Atmosphere).NotifySnapshotPublished(); }
}
