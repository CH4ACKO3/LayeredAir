using System;
using CSparse;
using CSparse.Double;
using CSparse.Double.Factorization;

namespace AtmosphereFixes
{
    public static class OceanSolver
    {
        // Preserve the original equations; use sparse LU only when BiCGStab fails.
        public static double Solve(double[] diag, double[] off, int[] col, double[] b, double[] x, double tolerance)
        {
            int n = diag.Length;
            if (n == 0) return 0;
            var pointers = new int[n + 1];
            for (int i = 0; i < n; i++)
            {
                pointers[i + 1]++;
                for (int k = 3 * i; k < 3 * i + 3; k++)
                    if (col[k] >= 0) pointers[col[k] + 1]++;
            }
            for (int i = 0; i < n; i++) pointers[i + 1] += pointers[i];
            var indices = new int[pointers[n]];
            var values = new double[pointers[n]];
            var next = (int[])pointers.Clone();
            var rhs = new double[n];
            for (int i = 0; i < n; i++)
            {
                if (diag[i] == 0 || double.IsNaN(diag[i]) || double.IsInfinity(diag[i]))
                    throw new ArithmeticException("Invalid ocean matrix diagonal");
                int position = next[i]++;
                indices[position] = i;
                values[position] = 1;
                rhs[i] = b[i] / diag[i];
                for (int k = 3 * i; k < 3 * i + 3; k++)
                {
                    if (col[k] < 0) continue;
                    position = next[col[k]]++;
                    indices[position] = i;
                    values[position] = off[k] / diag[i];
                }
            }
            var matrix = new SparseMatrix(n, n, values, indices, pointers);
            var factor = SparseLU.Create(matrix, ColumnOrdering.MinimumDegreeAtPlusA, 1.0);
            factor.Solve(rhs, x);
            var error = new double[n];
            var correction = new double[n];
            double normb = 0;
            foreach (double value in b) normb += value * value;
            normb = Math.Sqrt(normb);
            if (normb == 0) normb = 1;
            for (int refinement = 0; ; refinement++)
            {
                double sum = 0;
                for (int i = 0; i < n; i++)
                {
                    double ax = diag[i] * x[i];
                    for (int k = 3 * i; k < 3 * i + 3; k++)
                        if (col[k] >= 0) ax += off[k] * x[col[k]];
                    double r = b[i] - ax;
                    sum += r * r;
                    error[i] = r / diag[i];
                }
                double residual = Math.Sqrt(sum) / normb;
                if (residual <= tolerance) return residual;
                if (refinement == 3 || double.IsNaN(residual) || double.IsInfinity(residual))
                    throw new ArithmeticException("Sparse LU ocean residual: " + residual.ToString("E2"));
                factor.Solve(error, correction);
                for (int i = 0; i < n; i++) x[i] += correction[i];
            }
        }
    }
}
