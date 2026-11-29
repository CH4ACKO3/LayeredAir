using System.Reflection;
using HarmonyLib;
using Verse;

namespace CH4AcKO3.AtmospherePersistence;

public static class AoSnapshotRestore
{
    const string Id = "ch4acko3.ao-snapshot-persistence";
    static FieldInfo oxygen, pressure, temperature, staleAir, vacuumAir, legacyTemperature;
    public static void Install()
    {
        var type = AccessTools.TypeByName("AtmosphereOverhaul.RimWorld.AtmosphereMapComponent");
        if (type == null) return;
        var method = AccessTools.Method(type, "RestoreEngineSnapshot");
        if (Harmony.GetPatchInfo(method)?.Owners.Contains(Id) == true) return;
        oxygen = AccessTools.Field(type, "savedOxygenBytes"); pressure = AccessTools.Field(type, "savedCompressibleBytes");
        temperature = AccessTools.Field(type, "savedTemperatureBytes"); staleAir = AccessTools.Field(type, "staleAirSeedPending");
        vacuumAir = AccessTools.Field(type, "vacuumSeedPending"); legacyTemperature = AccessTools.Field(type, "legacyLoadSeedPending");
        new Harmony(Id).Patch(method, prefix: new HarmonyMethod(typeof(AoSnapshotRestore), nameof(Before)),
            postfix: new HarmonyMethod(typeof(AoSnapshotRestore), nameof(Restored)));
    }
    static void Before(object __instance, out int __state)
    {
        var map = ((MapComponent)__instance).map; int count = map.Size.x * map.Size.z;
        __state = (oxygen.GetValue(__instance) is byte[] o && o.Length >= count ? 1 : 0) |
            (pressure.GetValue(__instance) is byte[] p && p.Length >= count * 2 ? 2 : 0) |
            (temperature.GetValue(__instance) is byte[] t && t.Length >= count * 2 ? 4 : 0);
    }
    static void Restored(object __instance, int __state)
    {
        if ((__state & 1) != 0) staleAir.SetValue(__instance, false);
        if ((__state & 2) != 0) vacuumAir.SetValue(__instance, false);
        if ((__state & 4) != 0) legacyTemperature.SetValue(__instance, false);
    }
}
