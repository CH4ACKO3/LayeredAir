using System;
using System.Collections.Generic;
using System.Linq;
using Strata;
using Verse;

namespace StrataAOPrototype;

// Devices contribute faces to the same conservative solve as stairs and floors.
internal static class DeviceTopology
{
    internal static int Stamp(Layer[] layers)
    {
        var hash = new HashCode();
        foreach (var layer in layers)
        {
            var a = layer.Map.GetComponent<Strata.AtmosphereMapComponent>();
            foreach (var c in a.Vents) { hash.Add(c.parent.thingIDNumber); hash.Add(c.Active); }
            foreach (var c in a.Updrafts) { hash.Add(c.parent.thingIDNumber); hash.Add(c.Active); }
            foreach (var c in a.GasExchangers) { hash.Add(c.parent.thingIDNumber); hash.Add(c.Active); }
            foreach (var c in a.GasSeals) { hash.Add(c.parent.thingIDNumber); hash.Add(c.IsSealed); }
        }
        return hash.ToHashCode();
    }
    internal static void ApplyMasks(Layer layer)
    {
        foreach (var seal in layer.Map.GetComponent<Strata.AtmosphereMapComponent>().GasSeals)
        {
            if (!seal.parent.Spawned || !seal.IsSealed) continue;
            var e = layer.Engine; int c = layer.Map.cellIndices.CellToIndex(seal.parent.Position);
            e.ObstacleMask[c] = 0; e.FaceOpenX[c] = e.FaceOpenZ[c] = 0;
            if (c % e.Width > 0) e.FaceOpenX[c - 1] = 0;
            if (c >= e.Width) e.FaceOpenZ[c - e.Width] = 0;
        }
    }
    internal static void AddConnections(Topology topology)
    {
        foreach (var face in topology.Faces.Where(f => f.Vertical))
        {
            var lower = topology.Nodes[face.A]; var upper = topology.Nodes[face.B];
            var lr = lower.Layer.Map.cellIndices.IndexToCell(lower.Cell).GetRoom(lower.Layer.Map);
            var ur = upper.Layer.Map.cellIndices.IndexToCell(upper.Cell).GetRoom(upper.Layer.Map);
            foreach (var node in new[] { lower, upper })
            {
                var atmosphere = node.Layer.Map.GetComponent<Strata.AtmosphereMapComponent>();
                Room room = node == lower ? lr : ur;
                foreach (var exchanger in atmosphere.GasExchangers)
                    if (exchanger.parent.Spawned && exchanger.Active && exchanger.parent.GetRoom() == room)
                        face.MixingScale += 4 * Math.Max(0, exchanger.Props.transferPower);
            }
            foreach (var updraft in lower.Layer.Map.GetComponent<Strata.AtmosphereMapComponent>().Updrafts)
                if (updraft.parent.Spawned && updraft.Active && updraft.parent.GetRoom() == lr)
                    face.PressureHead += 50 * Math.Max(0, updraft.Props.risePower);
        }
        foreach (var layer in topology.Layers)
        {
            var atmosphere = layer.Map.GetComponent<Strata.AtmosphereMapComponent>();
            foreach (var vent in atmosphere.Vents)
            {
                if (!vent.parent.Spawned || !vent.Active || vent.Props.ventPower <= 0) continue;
                IntVec3 inlet = vent.parent.Position - vent.parent.Rotation.FacingCell;
                double head = vent.Props.requiresPower ? 100 * vent.Props.ventPower : 0;
                if (SmokeVentUtility.ExhaustOpensIntoDuct(vent.parent, out var network))
                {
                    var ports = NetworkPorts(layer, network).Where(p => p.GetRoom(layer.Map) != inlet.GetRoom(layer.Map)).ToArray();
                    foreach (var port in ports) Add(topology, layer, inlet, port, .35 * vent.Props.ventPower / Math.Max(1, ports.Length), Math.Max(1, network.Count), head, true);
                }
                else Add(topology, layer, inlet, SmokeVentUtility.ExhaustCell(vent.parent), .35 * vent.Props.ventPower, 2, head, true);
            }
            GasPipeUtility.ForEachNetwork(layer.Map, network =>
            {
                var ports = NetworkPorts(layer, network).ToArray();
                for (int i = 1; i < ports.Length; i++) Add(topology, layer, ports[0], ports[i], .25, Math.Max(1, network.Count), 0);
            });
        }
    }
    static IEnumerable<IntVec3> NetworkPorts(Layer layer, HashSet<IntVec3> network)
    {
        var seen = new HashSet<Room>(); bool exterior = false;
        foreach (var cell in network)
        foreach (var direction in GenAdj.CardinalDirections)
        {
            var port = cell + direction;
            if (!port.InBounds(layer.Map) || network.Contains(port) || !Topology.Air(layer, layer.Map.cellIndices.CellToIndex(port))) continue;
            var room = port.GetRoom(layer.Map); if (room == null || room.IsDoorway) continue;
            bool outdoors = layer.Engine.RoofMask[layer.Map.cellIndices.CellToIndex(port)] <= .5f;
            if (outdoors) { if (exterior) continue; exterior = true; }
            else if (!seen.Add(room)) continue;
            yield return port;
        }
    }
    static void Add(Topology topology, Layer layer, IntVec3 inlet, IntVec3 outlet, double area, double distance, double head, bool oneWay = false)
    {
        if (!inlet.InBounds(layer.Map) || !outlet.InBounds(layer.Map)) return;
        int a = layer.Map.cellIndices.CellToIndex(inlet), b = layer.Map.cellIndices.CellToIndex(outlet);
        if (a == b || !Topology.Air(layer, a) || !Topology.Air(layer, b)) return;
        topology.Faces.Add(new AirFace { A = topology.AddNode(layer, a), B = topology.AddNode(layer, b), Axis = 3,
            Device = true, OneWay = oneWay, Area = area, Distance = distance, PressureHead = head });
    }
}
