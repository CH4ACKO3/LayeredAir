using System.Collections.Generic;
using Verse;

#if AASB
namespace AasbAO;
#else
namespace StrataAOPrototype;
#endif

public sealed class VerticalFaceState : IExposable
{
    public string key;
    public double speed;
    public void ExposeData() { Scribe_Values.Look(ref key, "key"); Scribe_Values.Look(ref speed, "speed"); }
}

public sealed class GasRemainderState : IExposable
{
    public int mapId, cell;
    public string gas;
    public double quantity;
    public void ExposeData()
    {
        Scribe_Values.Look(ref mapId, "mapId"); Scribe_Values.Look(ref cell, "cell");
        Scribe_Values.Look(ref gas, "gas"); Scribe_Values.Look(ref quantity, "quantity");
    }
}
