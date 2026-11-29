using System;
using HarmonyLib;
using Verse;

namespace AtmosphereFixes;

public sealed class FixesMod : Mod
{
    public FixesMod(ModContentPack content) : base(content)
    {
        CH4AcKO3.AtmospherePersistence.AoSnapshotRestore.Install();
        // Earlier installations already carry the ocean and Dubs patches in this pack.
        if (ModsConfig.IsActive("ch4acko3.compatibility20261106")) return;
        var h = new Harmony("ch4acko3.atmospherefixes");
        var core = AccessTools.TypeByName("AtmosphereOverhaul.Simulation.Global.V2.GlobalAtmosphereV2DryCore");
        h.Patch(AccessTools.Method(core, "SolveBiCgStab"),
            postfix: new HarmonyMethod(typeof(FixesMod), nameof(RecoverOcean)));
        ThermostatSafety.Install(h);
    }

    static void RecoverOcean(double[] __0, double[] __1, int[] __2, double[] __3, double[] __4, double __5, ref double __7)
    {
        if (double.IsFinite(__7) && __7 <= __5) return;
        try { __7 = OceanSolver.Solve(__0, __1, __2, __3, __4, __5); }
        catch (Exception error) { Discard(__4, error); }
    }

    static void Discard(double[] solution, Exception error)
    {
        Array.Clear(solution);
        Log.WarningOnce("[AO Fixes] Ocean-current recovery failed. Skipping circulation for this solve. " + error.Message, 187330247);
    }
}
