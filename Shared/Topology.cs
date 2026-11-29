using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Verse;

#if AASB
namespace AasbAO;
#else
namespace StrataAOPrototype;
#endif

internal sealed class AirNode
{
    internal Layer Layer;
    internal int Cell;
    internal double Volume;
#if AASB
    internal float OutdoorTemperatureOffset;
#endif
    internal bool Exterior;
}

internal sealed class AirFace
{
    internal int A, B, Axis;
    internal double Area, Distance, Speed, Beta, Predicted, Mass, MixingMass;
    internal double PressureHead = 0, MixingScale = 1;
    internal bool Device = false, OneWay = false;
    internal Thing PortalA, PortalB;
    internal string Key;
    internal bool Vertical => Axis == 2;
    internal bool Open = true;
}

internal sealed partial class Topology
{
    internal readonly Layer[] Layers;
    internal readonly List<AirNode> Nodes = new();
    internal readonly List<AirFace> Faces = new();
    internal int VerticalFaces;
    readonly Dictionary<(int, int), AirFace> vertical = new();
    void FinishGraph()
    {
        for (int i = 0; i < Layers.Length; i++) Layers[i].Ordinal = i;
        // Include one fixed-pressure exterior ring, rather than solving every outdoor cell.
        int interiorCount = Nodes.Count;
        for (int n = 0; n < interiorCount; n++)
        {
            var node = Nodes[n]; int width = node.Layer.Engine.Width;
            foreach (int c in Neighbours(node.Cell, width, node.Layer.Engine.Height))
                if (Air(node.Layer, c)) AddNode(node.Layer, c);
        }
        for (int n = 0; n < Nodes.Count; n++)
        {
            var node = Nodes[n]; var engine = node.Layer.Engine;
            int x = node.Cell % engine.Width, z = node.Cell / engine.Width;
            if (x + 1 < engine.Width) Horizontal(n, node.Cell + 1, engine.FaceOpenX[node.Cell], 0);
            if (z + 1 < engine.Height) Horizontal(n, node.Cell + engine.Width, engine.FaceOpenZ[node.Cell], 1);
        }
        PruneUncoupledRegions();
        VerticalFaces = Faces.Count(f => f.Vertical);
    }
    // Components without any vertical face have zero correction RHS; AO already
    // handles their horizontal simulation. Keep every connected floor in one solve.
    void PruneUncoupledRegions()
    {
        int[] parent = Enumerable.Range(0, Nodes.Count).ToArray();
        int Root(int n)
        {
            while (parent[n] != n) { parent[n] = parent[parent[n]]; n = parent[n]; }
            return n;
        }
        foreach (var face in Faces)
        {
            if (!face.Open) continue;
            int a = Root(face.A), b = Root(face.B);
            if (a != b) parent[a] = b;
        }
        var coupled = new HashSet<int>(Faces.Where(f => (f.Vertical || f.Device) && f.Open).Select(f => Root(f.A)));
        var kept = new List<AirNode>(); var remap = new int[Nodes.Count];
        for (int i = 0; i < Nodes.Count; i++)
        {
            var node = Nodes[i];
            remap[i] = coupled.Contains(Root(i)) ? kept.Count : -1;
            node.Layer.NodeAt[node.Cell] = remap[i];
            if (remap[i] >= 0) kept.Add(node);
        }
        Faces.RemoveAll(f => remap[f.A] < 0 || remap[f.B] < 0);
        foreach (var face in Faces) { face.A = remap[face.A]; face.B = remap[face.B]; }
        Nodes.Clear(); Nodes.AddRange(kept);
    }
    internal static bool Air(Layer l, int cell) => (uint)cell < (uint)l.Engine.Size && l.Engine.ObstacleMask[cell] > .001f;
    internal int AddNode(Layer layer, int cell)
    {
        int existing = layer.NodeAt[cell]; if (existing >= 0) return existing;
        int id = Nodes.Count; layer.NodeAt[cell] = id;
        Nodes.Add(new AirNode { Layer = layer, Cell = cell,
            Volume = PrototypeMod.Settings.layerHeight * layer.Engine.ObstacleMask[cell],
            Exterior = layer.Engine.RoofMask[cell] <= .5f });
        return id;
    }
    void AddVertical(Layer lower, IntVec3 a, Layer upper, IntVec3 b, double area, Thing pa, Thing pb)
    {
        int ia = lower.Map.cellIndices.CellToIndex(a), ib = upper.Map.cellIndices.CellToIndex(b);
        if (!Air(lower, ia) || !Air(upper, ib)) return;
        int na = AddNode(lower, ia), nb = AddNode(upper, ib);
        if (vertical.TryGetValue((na, nb), out var old))
        {
            if (pa == null) { old.Area = area; old.PortalA = old.PortalB = null; }
            return;
        }
        var face = new AirFace { A = na, B = nb, Axis = 2, Area = area,
            Distance = PrototypeMod.Settings.layerHeight, PortalA = pa, PortalB = pb,
            Key = lower.Map.uniqueID + ":" + ia + ":" + upper.Map.uniqueID + ":" + ib };
        vertical.Add((na, nb), face); Faces.Add(face);
    }
    void Horizontal(int a, int otherCell, float openness, int axis)
    {
        var node = Nodes[a]; int b = node.Layer.NodeAt[otherCell];
        if (b < 0 || openness <= .001f || (node.Exterior && Nodes[b].Exterior)) return;
        Faces.Add(new AirFace { A = a, B = b, Axis = axis,
            Area = PrototypeMod.Settings.layerHeight * openness, Distance = 1 });
    }
    static IEnumerable<int> Neighbours(int cell, int width, int height)
    {
        int x = cell % width, z = cell / width;
        if (x > 0) yield return cell - 1;
        if (x + 1 < width) yield return cell + 1;
        if (z > 0) yield return cell - width;
        if (z + 1 < height) yield return cell + width;
    }
    internal static IntVec3 PortCell(Layer l, IntVec3 center)
    {
        foreach (IntVec3 cell in GenRadial.RadialCellsAround(center, 1.5f, true))
            if (cell.InBounds(l.Map) && Air(l, l.Map.cellIndices.CellToIndex(cell))) return cell;
        return IntVec3.Invalid;
    }
}
