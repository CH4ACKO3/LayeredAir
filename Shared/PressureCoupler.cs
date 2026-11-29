using System;
using System.Collections.Generic;

#if AASB
namespace AasbAO;
#else
namespace StrataAOPrototype;
#endif

internal readonly struct Parcel
{
    internal readonly int From, To;
    internal readonly double Fraction;
    internal Parcel(int from, int to, double fraction) { From = from; To = to; Fraction = fraction; }
}

// Operator-split, low-Mach pressure correction across the complete indoor stack.
// Each floor's existing AO step is the predictor; this graph also has vertical faces.
internal sealed class PressureCoupler
{
    const double RAir = 287.05;
    readonly double[] ambientKelvin;
    readonly Topology topology;
    readonly double[] pressure, mass, temp, oxygen, vapor, mist, cap, diag, rhs, correction, residual, direction, product, z;
    readonly double[] outgoing, remaining, incomingMass, incomingOxygen, incomingHeat, incomingVapor, incomingMist;
    readonly double[] incomingMomentumX, incomingMomentumZ;
    bool transportMomentum;
    readonly VerticalMomentum verticalMomentum;
    readonly (int a, int b, AirFace face)[] interior;
    readonly double[] conductance;
    internal readonly List<Parcel> Parcels = new();
    internal PressureCoupler(Topology topology)
    {
        this.topology = topology; int n = topology.Nodes.Count;
        ambientKelvin = new double[topology.Layers.Length];
        verticalMomentum = new VerticalMomentum(topology);
        var links = new List<(int, int, AirFace)>();
        foreach (var f in topology.Faces)
            if (!topology.Nodes[f.A].Exterior && !topology.Nodes[f.B].Exterior) links.Add((f.A, f.B, f));
        interior = links.ToArray();
        conductance = new double[interior.Length];
        pressure = new double[n]; mass = new double[n]; temp = new double[n]; oxygen = new double[n];
        vapor = new double[n]; mist = new double[n]; cap = new double[n]; diag = new double[n]; rhs = new double[n];
        correction = new double[n]; residual = new double[n]; direction = new double[n]; product = new double[n]; z = new double[n];
        outgoing = new double[n]; remaining = new double[n]; incomingMass = new double[n]; incomingOxygen = new double[n];
        incomingHeat = new double[n]; incomingVapor = new double[n]; incomingMist = new double[n];
        incomingMomentumX = new double[n]; incomingMomentumZ = new double[n];
    }
    internal void Step(double dt)
    {
        int n = mass.Length;
        Parcels.Clear();
        if (dt == 0) return;
        transportMomentum = PrototypeMod.Settings.transportMomentum;
        if (transportMomentum) verticalMomentum.Prepare(dt);
        if (transportMomentum) { Array.Clear(incomingMomentumX); Array.Clear(incomingMomentumZ); }
        foreach (double[] array in new[] { rhs, outgoing, incomingMass, incomingOxygen, incomingHeat, incomingVapor, incomingMist }) Array.Clear(array);
        foreach (var layer in topology.Layers)
            ambientKelvin[layer.Ordinal] = Math.Max(1e-9, layer.Settings.AmbientTemperatureCelsius + 273.15);
        for (int i = 0; i < n; i++)
        {
            var node = topology.Nodes[i]; var e = node.Layer.Engine; int c = node.Cell;
            pressure[i] = AoAccess.AbsolutePressure(e, c);
            temp[i] = Math.Max(1e-9, e.Temperature.Read[c] + 273.15);
            // p * V = R * (m * T). Project transported thermal inventory so
            // warm air entering a colder cell cannot create an unmodelled rise.
            cap[i] = node.Volume; mass[i] = pressure[i] * node.Volume / (RAir * temp[i]);
            remaining[i] = mass[i];
            var remainder = AoAccess.OxygenResidual(e);
            oxygen[i] = Math.Clamp((e.Oxygen.Read[c] + (remainder == null ? 0 : remainder[c])) / 100.0, 0, 1);
            vapor[i] = Math.Max(0, e.Moisture.Read[c]) * node.Volume;
            mist[i] = Math.Max(0, e.Mist.Read[c]) * node.Volume;
            diag[i] = node.Exterior ? 1 : cap[i];
        }
        foreach (var f in topology.Faces)
        {
            bool planar = !f.Vertical && !f.Device;
            // In vacuum, sharing a shaft impulse across planar faces can empty a donor cell.
            // AO advances those faces on the next step using the updated shaft pressures.
            var engine = topology.Nodes[f.A].Layer.Engine;
            bool solvedByAO = planar && engine.CompressibleActive && engine.AmbientSurfacePressurePa == 0;
            f.Beta = f.Open && !solvedByAO ? dt * dt * f.Area / f.Distance * RAir * .5 * (temp[f.A] + temp[f.B]) : 0;
            if (f.OneWay && pressure[f.A] - pressure[f.B] + f.PressureHead <= 0 && f.Speed <= 0) f.Beta = 0;
            f.Predicted = 0; f.MixingMass = 0;
            if (f.Beta == 0) { f.Speed = f.Mass = 0; continue; }
            if (!topology.Nodes[f.A].Exterior) diag[f.A] += f.Beta;
            if (!topology.Nodes[f.B].Exterior) diag[f.B] += f.Beta;
            if (planar) continue;
            double rho = .5 * (mass[f.A] / topology.Nodes[f.A].Volume + mass[f.B] / topology.Nodes[f.B].Volume);
            // AO's pressure datum is per map. Reduced-pressure buoyancy avoids a
            // false chimney in an isothermal column whose maps share that datum.
            double drive = pressure[f.A] - pressure[f.B] + f.PressureHead;
            if (f.Vertical)
            {
                double rhoReference = .5 / RAir * (pressure[f.A] / OutdoorKelvin(topology.Nodes[f.A]) + pressure[f.B] / OutdoorKelvin(topology.Nodes[f.B]));
                drive -= (rho - rhoReference) * 9.81 * f.Distance;
            }
            double predictedSpeed = rho > 0 ? (transportMomentum ? verticalMomentum.Speed(f) : f.Speed) * Math.Exp(-dt * 2) + dt * drive / (rho * f.Distance) : 0;
            if (f.OneWay) predictedSpeed = Math.Max(0, predictedSpeed);
            double donorTemperature = predictedSpeed >= 0 ? temp[f.A] : temp[f.B];
            f.Predicted = predictedSpeed * rho * f.Area * dt * RAir * donorTemperature;
            if (!f.OneWay)
                f.MixingMass = MixedMass(mass[f.A], mass[f.B], PrototypeMod.Settings.verticalDiffusivity * f.MixingScale * rho * f.Area * dt / f.Distance);
            double thermalMixing = RAir * f.MixingMass * (temp[f.A] - temp[f.B]);
            if (!topology.Nodes[f.A].Exterior) rhs[f.A] -= f.Predicted + thermalMixing;
            if (!topology.Nodes[f.B].Exterior) rhs[f.B] += f.Predicted + thermalMixing;
        }
        for (int k = 0; k < interior.Length; k++) conductance[k] = interior[k].face.Beta;
        Solve();
        foreach (var f in topology.Faces)
        {
            f.Mass = f.Predicted + f.Beta * (correction[f.A] - correction[f.B]);
            f.Mass /= RAir * (f.Mass >= 0 ? temp[f.A] : temp[f.B]);
            if (f.OneWay) f.Mass = Math.Max(0, f.Mass);
            int donor = f.Mass >= 0 ? f.A : f.B;
            outgoing[donor] += Math.Abs(f.Mass);
            outgoing[f.A] += f.MixingMass; outgoing[f.B] += f.MixingMass;
        }
        foreach (var f in topology.Faces)
        {
            int from = f.Mass >= 0 ? f.A : f.B, to = f.Mass >= 0 ? f.B : f.A;
            double moved = Math.Min(remaining[from], Math.Abs(f.Mass) * AvailableShare(from));
            f.Mass = Math.CopySign(moved, f.Mass);
            Transfer(from, to, moved);
            double rho = .5 * (mass[f.A] / topology.Nodes[f.A].Volume + mass[f.B] / topology.Nodes[f.B].Volume);
            double speed = f.Mass / Math.Max(1e-20, rho * f.Area * dt);
            if (f.Vertical || f.Device)
            {
                f.Speed = speed;
                double mix = Math.Min(remaining[f.A], remaining[f.B]);
                mix = Math.Min(mix, f.MixingMass * Math.Min(AvailableShare(f.A), AvailableShare(f.B)));
                Transfer(f.A, f.B, mix); Transfer(f.B, f.A, mix);
            }
        }
        // Validate the whole batch before mutating either AO engine.
        for (int i = 0; i < n; i++)
        {
            double heat = remaining[i] * temp[i] + incomingHeat[i];
            double p = RAir * heat / topology.Nodes[i].Volume;
            if (!double.IsFinite(p) || p < 0 || !double.IsFinite(remaining[i] + incomingMass[i]))
                throw new InvalidOperationException("Invalid coupled air transaction at node " + i);
        }
        for (int i = 0; i < n; i++)
        {
            var node = topology.Nodes[i]; var e = node.Layer.Engine; int c = node.Cell;
            double m = remaining[i] + incomingMass[i];
            double heat = remaining[i] * temp[i] + incomingHeat[i];
            double oxygenMass = remaining[i] * oxygen[i] + incomingOxygen[i];
            double t = m > 0 ? heat / m : temp[i];
            double o = m > 0 ? Math.Clamp(oxygenMass / m, 0, 1) : oxygen[i];
            double kept = mass[i] > 0 ? remaining[i] / mass[i] : 1;
            double water = kept * vapor[i] + incomingVapor[i];
            if (!node.Exterior)
            {
                double p = m * RAir * t / node.Volume;
                float delta = (float)(p - pressure[i]);
                float baselineChange = 0;
                float nextTemperature = (float)(t - 273.15);
                if (!e.CompressibleActive && incomingMass[i] > 0 && nextTemperature != e.Temperature.Read[c])
                {
                    var settings = node.Layer.Settings;
                    baselineChange = AoAccess.PressureBaseline(e, c, settings, nextTemperature)
                        - AoAccess.PressureBaseline(e, c, settings, e.Temperature.Read[c]);
                }
                AoAccess.AddPublishedPressure(e, c, delta, baselineChange);
            }
            if (incomingMass[i] > 0)
                e.Temperature.Read[c] = (float)(t - 273.15);
            if (transportMomentum && m > 0)
            {
                e.VelocityX.Read[c] = (float)((remaining[i] * e.VelocityX.Read[c] + incomingMomentumX[i]) / m);
                e.VelocityZ.Read[c] = (float)((remaining[i] * e.VelocityZ.Read[c] + incomingMomentumZ[i]) / m);
            }
            e.AddOxygenPercent(c, (float)((o - oxygen[i]) * 100));
            e.Moisture.Read[c] = (float)(water / node.Volume);
            e.Mist.Read[c] = (float)((kept * mist[i] + incomingMist[i]) / node.Volume);
            e.RelativeHumidity.Read[c] = Math.Clamp(e.Moisture.Read[c] / Math.Max(.000001f, e.CalculateVaporCapacity(e.Temperature.Read[c], node.Layer.Settings)), 0, 1);
        }
        foreach (var f in topology.Faces)
        {
            if (f.Vertical || f.Device || f.Mass == 0) continue;
            var a = topology.Nodes[f.A]; var b = topology.Nodes[f.B];
            double rho = .5 * (mass[f.A] / a.Volume + mass[f.B] / b.Volume);
            float dv = (float)(f.Mass / (rho * f.Area * dt));
            var va = f.Axis == 0 ? a.Layer.Engine.VelocityX.Read : a.Layer.Engine.VelocityZ.Read;
            var vb = f.Axis == 0 ? b.Layer.Engine.VelocityX.Read : b.Layer.Engine.VelocityZ.Read;
            va[a.Cell] += .5f * dv; vb[b.Cell] += .5f * dv;
        }
        foreach (var layer in topology.Layers)
            if (!layer.Engine.CompressibleActive && Parcels.Count > 0) AoAccess.RebuildOddities(layer.Engine);
    }
    double OutdoorKelvin(AirNode node)
    {
        double ambient = ambientKelvin[node.Layer.Ordinal];
#if AASB
        return Math.Max(1e-9, ambient + node.OutdoorTemperatureOffset);
#else
        return ambient;
#endif
    }
    double AvailableShare(int cell) => outgoing[cell] > mass[cell] ? mass[cell] / outgoing[cell] : 1;

    // Integrate diffusive exchange between two well-mixed air volumes over the full step.
    internal static double MixedMass(double a, double b, double exchange)
    {
        if (a <= 0 || b <= 0 || exchange <= 0) return 0;
        double reducedMass = a * b / (a + b);
        return -reducedMass * double.ExpM1(-exchange / reducedMass);
    }

    void Transfer(int from, int to, double amount)
    {
        if (amount <= 0) return;
        double fraction = amount / mass[from];
        remaining[from] -= amount;
        incomingMass[to] += amount; incomingOxygen[to] += amount * oxygen[from]; incomingHeat[to] += amount * temp[from];
        incomingVapor[to] += fraction * vapor[from]; incomingMist[to] += fraction * mist[from];
        if (transportMomentum)
        {
            var donor = topology.Nodes[from];
            double x = amount * donor.Layer.Engine.VelocityX.Read[donor.Cell], z = amount * donor.Layer.Engine.VelocityZ.Read[donor.Cell];
            incomingMomentumX[to] += x; incomingMomentumZ[to] += z;
        }
        Parcels.Add(new Parcel(from, to, fraction));
    }
    void Multiply(double[] x, double[] y)
    {
        // Exterior corrections are fixed at zero. The diagonal already includes those edges.
        for (int i = 0; i < x.Length; i++) y[i] = diag[i] * x[i];
        for (int k = 0; k < interior.Length; k++)
        {
            int a = interior[k].a, b = interior[k].b;
            double beta = conductance[k];
            y[a] -= beta * x[b];
            y[b] -= beta * x[a];
        }
    }
    void Solve()
    {
        double rz = 0, initial = 0, warmResidual = 0;
        Multiply(correction, product);
        for (int i = 0; i < rhs.Length; i++)
        {
            initial += rhs[i] * rhs[i];
            residual[i] = rhs[i] - product[i]; warmResidual += residual[i] * residual[i];
        }
        if (initial < 1e-30) { Array.Clear(correction); return; }
        // Reuse the last pressure correction only if it beats a zero initial guess.
        if (!double.IsFinite(warmResidual) || warmResidual >= initial) { Array.Clear(correction); Array.Copy(rhs, residual, rhs.Length); }
        for (int i = 0; i < rhs.Length; i++)
        {
            z[i] = residual[i] / diag[i]; direction[i] = z[i]; rz += residual[i] * z[i];
        }
        if (warmResidual < initial * 1e-10) return;
        for (int iteration = 0; iteration < 100; iteration++)
        {
            Multiply(direction, product); double denominator = 0;
            for (int i = 0; i < rhs.Length; i++) denominator += direction[i] * product[i];
            if (denominator <= 0 || !double.IsFinite(denominator)) throw new InvalidOperationException("Coupled pressure matrix lost positive definiteness.");
            double alpha = rz / denominator, norm = 0, next = 0;
            for (int i = 0; i < rhs.Length; i++)
            {
                correction[i] += alpha * direction[i]; residual[i] -= alpha * product[i];
                norm += residual[i] * residual[i]; z[i] = residual[i] / diag[i]; next += residual[i] * z[i];
            }
            if (norm < initial * 1e-10) break;
            double beta = next / rz; rz = next;
            for (int i = 0; i < rhs.Length; i++) direction[i] = z[i] + beta * direction[i];
        }
    }
}
