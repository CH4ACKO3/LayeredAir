using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Strata;
using Verse;

namespace StrataAOPrototype;

internal sealed partial class Topology
{
    readonly (AirFace face, bool open)[] portalStates;
    internal bool PortalsChanged => portalStates.Any(p => PortalOpen(p.face) != p.open);
    readonly int deviceStamp;
    internal bool DevicesChanged => deviceStamp != DeviceTopology.Stamp(Layers);
    static bool PortalOpen(AirFace f) => f.PortalA.Spawned && f.PortalB?.Spawned == true &&
        !StrataPortalUtility.IsSealedPortal(f.PortalA) && !StrataPortalUtility.IsSealedPortal(f.PortalB);
    internal Topology(Layer[] layers, LayerLink[] links)
    {
        Layers = layers;
        foreach (var layer in Layers)
        {
            layer.NodeAt = Enumerable.Repeat(-1, layer.Engine.Size).ToArray();
            for (int cell = 0; cell < layer.Engine.Size; cell++)
                if (Air(layer, cell) && layer.Engine.RoofMask[cell] > .5f) AddNode(layer, cell);
        }
        // A floor opening is a real aperture only when the lower ceiling is also open.
        foreach (var link in links)
        foreach (IntVec3 cell in link.Upper.Map.AllCells)
        {
            if (!OpenFloor(link.Upper.Map, cell)) continue;
            IntVec3 below = StrataLevelCoords.Translate(cell, link.Upper.Map, link.Lower.Map);
            if (!below.InBounds(link.Lower.Map) || link.Lower.Map.roofGrid.Roofed(below)) continue;
            // Open sky above open outdoors is an ambient boundary, not a
            // separate enclosed column to add to the stack pressure solve.
            if (link.Lower.Engine.RoofMask[link.Lower.Map.cellIndices.CellToIndex(below)] <= .5f &&
                link.Upper.Engine.RoofMask[link.Upper.Map.cellIndices.CellToIndex(cell)] <= .5f) continue;
            AddVertical(link.Lower, below, link.Upper, cell, 1, null, null);
        }
        foreach (var layer in Layers)
        foreach (Thing thing in layer.Map.listerThings.AllThings)
        {
            if (!StrataPortalUtility.IsProtectedPortal(thing)) continue;
            Thing exit = AccessTools.Field(thing.GetType(), "exit")?.GetValue(thing) as Thing;
            if (exit?.Spawned != true || !Layers.Any(l => l.Map == exit.Map)) continue;
            var other = Layers.First(l => l.Map == exit.Map);
            var link = links.FirstOrDefault(l => l.Lower == layer && l.Upper == other || l.Upper == layer && l.Lower == other);
            if (link == null) continue;
            IntVec3 a = PortCell(layer, thing.Position), b = PortCell(other, exit.Position);
            if (!a.IsValid || !b.IsValid) continue;
            if (layer == link.Lower) AddVertical(layer, a, other, b, .35, thing, exit);
            else AddVertical(other, b, layer, a, .35, exit, thing);
        }
        portalStates = Faces.Where(f => f.PortalA != null).Select(f => (f, f.Open = PortalOpen(f))).ToArray();
        DeviceTopology.AddConnections(this);
        deviceStamp = DeviceTopology.Stamp(Layers);
        FinishGraph();
    }
    static bool OpenFloor(Map map, IntVec3 cell)
    {
        var terrain = map.terrainGrid.TerrainAt(cell);
        return UpperDeckUtility.IsSeeThroughGap(terrain) ||
            (terrain.exposesToVacuum && map.terrainGrid.FoundationAt(cell) == null);
    }
    internal static void ApplyLowerBoundary(Layer lower, Layer upper)
    {
        if (lower.Engine == null || upper.Engine == null) return;
        foreach (IntVec3 cell in lower.Map.AllCells)
        {
            IntVec3 above = StrataLevelCoords.Translate(cell, lower.Map, upper.Map);
            if (!above.InBounds(upper.Map)) continue;
            int index = lower.Map.cellIndices.CellToIndex(cell);
            // A floor or a sheltered upper air volume covers the lower cell.
            // Empty open-sky terrain leaves the original outdoor boundary open.
            if (!OpenFloor(upper.Map, above) ||
                upper.Engine.RoofMask[upper.Map.cellIndices.CellToIndex(above)] > .5f)
                lower.Engine.RoofMask[index] = 1f;
        }
    }
}

internal sealed class LayerLink
{
    internal readonly Layer Lower, Upper;
    internal LayerLink(Layer lower, Layer upper) { Lower = lower; Upper = upper; }
}
