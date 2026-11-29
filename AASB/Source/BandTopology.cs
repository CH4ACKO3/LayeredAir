using System;
using System.Collections.Generic;
using System.Linq;
using AsAboveSoBelow;
using AtmosphereOverhaul.Simulation;
using Verse;

namespace AasbAO;

internal sealed partial class Topology
{
    internal Topology(Layer layer, ABBandMap bands)
    {
        Layers = new[] { layer };
        var map = layer.Map;
        var e = layer.Engine;
        layer.NodeAt = new int[e.Size];
        Array.Fill(layer.NodeAt, -1);
        for (int i = 0; i < e.Size; i++)
            if (Air(layer, i) && e.RoofMask[i] > .5f) AddNode(layer, i);
        for (int band = 1; band < bands.bandCount; band++)
        foreach (var above in bands.RectOfBand(band))
        {
            if (map.terrainGrid.TerrainAt(above) != ABDefOf.AB_OpenAir) continue;
            var below = bands.Translate(above, band - 1);
            if (map.roofGrid.Roofed(below)) continue;
            int a = map.cellIndices.CellToIndex(below), b = map.cellIndices.CellToIndex(above);
            if (e.RoofMask[a] <= .5f && e.RoofMask[b] <= .5f) continue;
            AddVertical(layer, below, layer, above, 1, null, null);
        }
        foreach (var stair in map.listerThings.AllThings.OfType<Building_ABStairs2>())
        {
            if (stair.LinksAllLevels)
            {
                // Elevator travel links can form a star; air passes each intermediate landing.
                var shaft = stair.Counterparts.Where(s => s?.Spawned == true && s.Map == map)
                    .Append(stair).OrderBy(s => bands.BandOf(s.Position)).ToArray();
                for (int i = 1; i < shaft.Length; i++) Join(shaft[i - 1], shaft[i]);
            }
            else foreach (var end in stair.Counterparts)
                if (end?.Spawned == true && end.Map == map) Join(stair, end);
        }
        FinishGraph();
        var boundary = map.GetComponent<BandAtmosphere>().Boundary;
        foreach (var node in Nodes)
            node.OutdoorTemperatureOffset = boundary.TemperatureOffset[node.Cell / boundary.Width / boundary.Slot];
        void Join(Building_ABStairs2 first, Building_ABStairs2 second)
        {
            int low = bands.BandOf(first.Position), high = bands.BandOf(second.Position);
            if (Math.Abs(high - low) != 1) return;
            if (high < low) (first, second) = (second, first);
            var a = PortCell(layer, first.Position);
            var b = PortCell(layer, second.Position);
            if (a.IsValid && b.IsValid) AddVertical(layer, a, layer, b, .35, first, second);
        }
    }
}

internal sealed class BandBoundary
{
    internal readonly int Slot, Height, Count, Width;
    internal readonly float[] RoofFactors, TemperatureOffset, WindFactor;
    internal readonly int[][] Outdoor;
    internal BandBoundary(ABBandMap b, LocalAtmosphereEngine e)
    {
        Slot = b.Slot; Height = b.bandHeight; Count = b.bandCount; Width = e.Width;
        RoofFactors = new float[e.Size];
        Outdoor = new int[Count][];
        WindFactor = new float[Count]; TemperatureOffset = new float[Count];
        var terrain = b.map.terrainGrid;
        for (int band = Count - 1; band >= 0; band--)
        {
            WindFactor[band] = ABBandEnv.WindFactorForLevel(b, band - b.surfaceBand);
            TemperatureOffset[band] = ABBandEnv.TempOffsetForLevel(b, band - b.surfaceBand);
            var outdoor = new List<int>();
            foreach (var c in b.RectOfBand(band))
            {
                int i = c.z * Width + c.x;
                if (terrain.TerrainAt(c) == ABDefOf.AB_OpenAir)
                    e.GroundThermalRate[i] = e.TranspirationRate[i] = 0;
                if (band + 1 < Count)
                {
                    var above = b.Translate(c, band + 1);
                    if (terrain.TerrainAt(above) != ABDefOf.AB_OpenAir || e.RoofMask[i + Slot * Width] > .5f)
                        e.RoofMask[i] = 1;
                }
                RoofFactors[i] = e.RoofMask[i] > .5f ? .5f : 1f;
                if (e.RoofMask[i] <= .5f && e.ObstacleMask[i] > 0 && TemperatureOffset[band] != 0) outdoor.Add(i);
            }
            Outdoor[band] = outdoor.ToArray();
        }
        for (int z = 0; z < e.Height; z++)
        {
            if (z % Slot < Height && z / Slot < Count) continue;
            int start = z * Width;
            Array.Clear(e.FaceOpenX, start, Width);
            Array.Clear(e.FaceOpenZ, start, Width);
            if (z > 0) Array.Clear(e.FaceOpenZ, start - Width, Width);
            Array.Clear(e.ObstacleMask, start, Width);
            Array.Clear(e.GroundThermalRate, start, Width);
            Array.Fill(e.RoofMask, 1f, start, Width);
        }
    }
}
