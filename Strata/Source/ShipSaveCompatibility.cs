using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Strata;
using Verse;

namespace StrataAOPrototype;

internal static class ShipSaveCompatibility
{
    static readonly ConditionalWeakTable<WorldComponent_StrataGravshipStacks, Dictionary<string, object>> loading = new();
    static WorldComponent_StrataGravshipStacks restoreOwner;
    internal static IEnumerable<CodeInstruction> PreserveLocals(IEnumerable<CodeInstruction> codes)
    {
        foreach (var code in codes)
        {
            if (code.operand is MethodInfo method && method.IsGenericMethod)
            {
                var type = method.GetGenericArguments()[0];
                string wrapper = method.DeclaringType == typeof(Scribe_Collections) && method.Name == "Look" &&
                    (type == typeof(StrataGravshipDeckCargo.DeckCargo) || type == typeof(StrataGravshipPortalTravel.PortalSnapshot) || type == typeof(IntVec3)) ? nameof(List) :
                    method.DeclaringType == typeof(Scribe_Values) && method.Name == "Look" && type == typeof(Rot4) ? nameof(Value) : null;
                if (wrapper != null)
                {
                    yield return new CodeInstruction(OpCodes.Ldarg_0).WithLabels(code.labels).WithBlocks(code.blocks);
                    yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(ShipSaveCompatibility), wrapper).MakeGenericMethod(type));
                    continue;
                }
            }
            yield return code;
        }
    }
    static void List<T>(ref List<T> value, string label, LookMode mode, object[] args, WorldComponent_StrataGravshipStacks owner)
    {
        var state = loading.GetOrCreateValue(owner);
        if ((Scribe.mode == LoadSaveMode.ResolvingCrossRefs || Scribe.mode == LoadSaveMode.PostLoadInit) && state.TryGetValue(label, out var saved)) value = (List<T>)saved;
        Scribe_Collections.Look(ref value, label, mode, args);
        if (Scribe.mode == LoadSaveMode.LoadingVars) state[label] = value;
        if (Scribe.mode == LoadSaveMode.PostLoadInit) restoreOwner = owner;
    }
    static void Value<T>(ref T value, string label, T defaultValue, bool forceSave, WorldComponent_StrataGravshipStacks owner)
    {
        var state = loading.GetOrCreateValue(owner);
        if (Scribe.mode == LoadSaveMode.PostLoadInit && state.TryGetValue(label, out var saved)) value = (T)saved;
        Scribe_Values.Look(ref value, label, defaultValue, forceSave);
        if (Scribe.mode == LoadSaveMode.LoadingVars) state[label] = value;
    }
    internal static void RestoreAfterReset()
    {
        var owner = restoreOwner; restoreOwner = null;
        if (owner == null || owner != WorldComponent_StrataGravshipStacks.Get() || !loading.TryGetValue(owner, out var state)) return;
        if (state.TryGetValue("strataGravshipPortalSnaps", out var portals))
            StrataGravshipPortalTravel.RestoreSnapshotsFromSave((List<StrataGravshipPortalTravel.PortalSnapshot>)portals);
        if (state.TryGetValue("strataGravshipFootprintOffsets", out var footprint))
            StrataGravshipFootprintSnapshot.RestoreFromSave((List<IntVec3>)footprint);
        if (state.TryGetValue("strataGravshipDeckCargo", out var cargo))
            StrataGravshipDeckCargo.RestoreFromSave((List<StrataGravshipDeckCargo.DeckCargo>)cargo,
                state.TryGetValue("strataGravshipDeckCargoTakeoffRot", out var rotation) ? (Rot4)rotation : Rot4.Invalid);
        loading.Remove(owner);
    }
}
