using System;
using System.Collections.Generic;
using System.Linq;

#if AASB
namespace AasbAO;
#else
namespace StrataAOPrototype;
#endif

// Only floor interfaces own vertical velocity; the AO horizontal grids stay unchanged.
internal sealed class VerticalMomentum
{
    readonly Topology topology;
    readonly AirFace[] faces;
    readonly Dictionary<AirFace, int> index;
    readonly int[] neighbours;
    readonly double[] previous, predicted;
    internal VerticalMomentum(Topology topology)
    {
        this.topology = topology; faces = topology.Faces.Where(f => f.Vertical).ToArray();
        index = faces.Select((face, i) => (face, i)).ToDictionary(p => p.face, p => p.i);
        neighbours = Enumerable.Repeat(-1, faces.Length * 6).ToArray(); previous = new double[faces.Length]; predicted = new double[faces.Length];
        var lower = new Dictionary<(Layer, Layer, int), int>();
        var columns = new Dictionary<(Layer, int), int>();
        var upperColumns = new Dictionary<(Layer, int), int>();
        for (int i = 0; i < faces.Length; i++)
        {
            var a = topology.Nodes[faces[i].A]; var b = topology.Nodes[faces[i].B];
            lower[(a.Layer, b.Layer, a.Cell)] = i; columns[(a.Layer, a.Cell)] = i;
            upperColumns[(b.Layer, b.Cell)] = i;
        }
        for (int i = 0; i < faces.Length; i++)
        {
            var a = topology.Nodes[faces[i].A]; var b = topology.Nodes[faces[i].B]; int width = a.Layer.Engine.Width;
            void Add(int slot, int cell)
            {
                if (!lower.TryGetValue((a.Layer, b.Layer, cell), out int other) || faces[i].PortalA != null || faces[other].PortalA != null) return;
                var upper = topology.Nodes[faces[other].B];
                int offset = slot < 2 ? 1 : b.Layer.Engine.Width;
                if (upper.Cell != b.Cell + ((slot & 1) == 0 ? -offset : offset)) return;
                var lf = slot < 2 ? a.Layer.Engine.FaceOpenX : a.Layer.Engine.FaceOpenZ;
                var uf = slot < 2 ? b.Layer.Engine.FaceOpenX : b.Layer.Engine.FaceOpenZ;
                if (lf[Math.Min(a.Cell, cell)] > .001f && uf[Math.Min(b.Cell, upper.Cell)] > .001f) neighbours[i * 6 + slot] = other;
            }
            if (a.Cell % width > 0) Add(0, a.Cell - 1);
            if (a.Cell % width + 1 < width) Add(1, a.Cell + 1);
            Add(2, a.Cell - width); Add(3, a.Cell + width);
            if (columns.TryGetValue((b.Layer, b.Cell), out int above)) neighbours[i * 6 + 5] = above;
            if (upperColumns.TryGetValue((a.Layer, a.Cell), out int below)) neighbours[i * 6 + 4] = below;
        }
    }
    internal void Prepare(double dt)
    {
        for (int i = 0; i < faces.Length; i++) previous[i] = faces[i].Open ? faces[i].Speed : 0;
        for (int i = 0; i < faces.Length; i++)
        {
            var face = faces[i]; var a = topology.Nodes[face.A]; var b = topology.Nodes[face.B];
            double vx = .5 * (a.Layer.Engine.VelocityX.Read[a.Cell] + b.Layer.Engine.VelocityX.Read[b.Cell]);
            double vz = .5 * (a.Layer.Engine.VelocityZ.Read[a.Cell] + b.Layer.Engine.VelocityZ.Read[b.Cell]);
            double sum = 0, moved = 0;
            void Upwind(double speed, int minus, int plus, double distance)
            {
                int other = neighbours[i * 6 + (speed >= 0 ? minus : plus)];
                if (other < 0 || !faces[other].Open) return;
                double weight = Math.Abs(speed) * dt / distance; sum += weight; moved += weight * previous[other];
            }
            Upwind(vx, 0, 1, 1); Upwind(vz, 2, 3, 1); Upwind(previous[i], 4, 5, face.Distance);
            double scale = 1 / Math.Max(1, sum);
            predicted[i] = previous[i] * (1 - sum * scale) + moved * scale;
        }
    }
    internal double Speed(AirFace face) => face.Vertical ? predicted[index[face]] : face.Speed;
}
