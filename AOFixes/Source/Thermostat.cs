using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace AtmosphereFixes;

internal static class ThermostatSafety
{
    static Func<int> simulationInterval;
    internal static void Install(Harmony harmony)
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.GetName().Name is not ("AtmosphereOverhaul.DCH" or "AtmosphereOverhaul.DBH")) continue;
            var control = AccessTools.Method(assembly.GetType("AtmosphereOverhaul.DBH.DbhHeat"), "Control");
            if (control == null) continue;
            simulationInterval ??= AccessTools.MethodDelegate<Func<int>>(AccessTools.PropertyGetter(
                AccessTools.TypeByName("AtmosphereOverhaul.AtmosphereOverhaulSettings"), "SimulationIntervalTicks"));
            harmony.Patch(control, transpiler: new HarmonyMethod(typeof(ThermostatSafety), nameof(LimitHeat)));
            Log.Message("[AO Fixes] Thermostat heat-rate limit installed for " + assembly.GetName().Name + ".");
        }
    }
    static IEnumerable<CodeInstruction> LimitHeat(IEnumerable<CodeInstruction> instructions, MethodBase original)
    {
        var local = original.GetMethodBody().LocalVariables.Single(v => v.LocalType.Name == "Controller");
        int replaced = 0;
        foreach (var code in instructions)
        {
            if (code.opcode == OpCodes.Stfld && code.operand is FieldInfo field &&
                field.Name == "rate" && field.DeclaringType == local.LocalType)
            {
                var first = CodeInstruction.LoadLocal(local.LocalIndex).WithLabels(code.labels).WithBlocks(code.blocks);
                code.labels.Clear(); code.blocks.Clear();
                yield return first;
                yield return new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(local.LocalType, "outlet"));
                yield return CodeInstruction.LoadLocal(local.LocalIndex);
                yield return new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(local.LocalType, "aim"));
                yield return CodeInstruction.LoadLocal(local.LocalIndex);
                yield return new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(local.LocalType, "interval"));
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ThermostatSafety), nameof(CapHeatRate)));
                replaced++;
            }
            yield return code;
        }
        if (replaced != 1) throw new InvalidOperationException("Unexpected AO thermostat heat-rate assignment: " + original + ": " + replaced);
    }
    static float CapHeatRate(float rate, float outlet, float aim, int interval) => rate > 0
        ? Math.Min(rate, Math.Max(0, aim - outlet) / (Math.Max(1, interval) + 2f * Math.Max(1, simulationInterval())))
        : rate;
}
