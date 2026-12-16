// KKS RT Bridge, 2026-11-13: rule 2 of managed/Geometry/LargeMeshes.cs (managed/Geometry/LargeShapeProbe.cs, the same file the
// plugin builds) on made shapes, the ones no map of the game has lit as the room: none of the game's sky domes, cloud meshes
// or backdrops is lit (they keep their own shaders and never reach the probe), so the probe's "out" answers are checked here.
// Build and run (no Unity, no game):
//   csc /nologo /out:obj\LargeShapeProbeTest.exe managed\Geometry\LargeShapeProbe.cs test\LargeShapeProbeTest.cs
//   obj\LargeShapeProbeTest.exe        (exit code 0: every shape answered as expected)

using System;
using System.Collections.Generic;

namespace KKSRTBridge
{
    internal static class LargeShapeProbeTest
    {
        private sealed class Shape
        {
            internal readonly List<float> V = new List<float>();
            internal readonly List<int> I = new List<int>();

            internal int Vertex(double x, double y, double z)
            {
                V.Add((float)x);
                V.Add((float)y);
                V.Add((float)z);
                return V.Count / 3 - 1;
            }

            internal void Quad(int a, int b, int c, int d)
            {
                I.AddRange(new[] { a, b, c, a, c, d });
            }

            // a grid over [x0, x1] x [z0, z1] with its height from f (NaN: a hole, no triangle there)
            internal Shape Field(double x0, double x1, double z0, double z1, int n, Func<double, double, double> f)
            {
                var at = new int[n + 1, n + 1];
                for (int i = 0; i <= n; i++)
                    for (int j = 0; j <= n; j++)
                    {
                        double x = x0 + (x1 - x0) * i / n, z = z0 + (z1 - z0) * j / n, y = f(x, z);
                        at[i, j] = double.IsNaN(y) ? -1 : Vertex(x, y, z);
                    }
                for (int i = 0; i < n; i++)
                    for (int j = 0; j < n; j++)
                        if (at[i, j] >= 0 && at[i + 1, j] >= 0 && at[i + 1, j + 1] >= 0 && at[i, j + 1] >= 0)
                            Quad(at[i, j], at[i + 1, j], at[i + 1, j + 1], at[i, j + 1]);
                return this;
            }

            // a sphere's band between the elevations lo and hi (degrees) about (cx, cy, cz)
            internal Shape Sphere(double cx, double cy, double cz, double r, double lo, double hi, int seg = 32, int rings = 12)
            {
                var at = new int[rings + 1, seg];
                for (int k = 0; k <= rings; k++)
                {
                    double e = (lo + (hi - lo) * k / rings) * Math.PI / 180;
                    for (int s = 0; s < seg; s++)
                    {
                        double a = 2 * Math.PI * s / seg;
                        at[k, s] = Vertex(cx + r * Math.Cos(e) * Math.Cos(a), cy + r * Math.Sin(e), cz + r * Math.Cos(e) * Math.Sin(a));
                    }
                }
                for (int k = 0; k < rings; k++)
                    for (int s = 0; s < seg; s++)
                        Quad(at[k, s], at[k, (s + 1) % seg], at[k + 1, (s + 1) % seg], at[k + 1, s]);
                return this;
            }

            // an upright ring (a cylinder's side, no top or floor) of radius r from y0 to y1
            internal Shape Ring(double r, double y0, double y1, int seg = 48)
            {
                var low = new int[seg];
                var high = new int[seg];
                for (int s = 0; s < seg; s++)
                {
                    double a = 2 * Math.PI * s / seg;
                    low[s] = Vertex(r * Math.Cos(a), y0, r * Math.Sin(a));
                    high[s] = Vertex(r * Math.Cos(a), y1, r * Math.Sin(a));
                }
                for (int s = 0; s < seg; s++)
                    Quad(low[s], low[(s + 1) % seg], high[(s + 1) % seg], high[s]);
                return this;
            }

            // an upright wall from (x0, z0) to (x1, z1), y0 to y1
            internal Shape Wall(double x0, double z0, double x1, double z1, double y0, double y1)
            {
                Quad(Vertex(x0, y0, z0), Vertex(x1, y0, z1), Vertex(x1, y1, z1), Vertex(x0, y1, z0));
                return this;
            }
        }

        private static int Main()
        {
            int failed = 0, run = 0;
            // the camera 1.6 m over the characters' feet, ground level 0: exactly at the shapes' centre (a dome's pole straight
            // over it, on its fan's corners) and off it, the camera 2.5 m behind and above the characters as the game's is
            foreach (float[] at in new[] { new[] { 0f, 1.6f, 0f, 0f, 0f, 0f }, new[] { 3.7f, 2.4f, -2.2f, 4.9f, 0f, -0.6f } })
            {
                Console.WriteLine("camera at (" + at[0] + ", " + at[1] + ", " + at[2] + "), feet at (" + at[3] + ", " + at[4] + ", " + at[5] + "):");
                failed += Run(at[0], at[1], at[2], at[3], at[4], at[5], ref run);
            }
            // the directions on their own: a triangle beside the camera spans less than half a turn
            int bits = LargeShapeProbe.Directions(10, -1, 10, 1, 12, 0);
            bool narrow = bits != 0 && bits != 0xFFFF && CountBits(bits) <= 2;
            Console.WriteLine((narrow ? "ok   " : "FAIL ") + "a small triangle 10 m to the east spans " + CountBits(bits) + " of 16 directions");
            failed += narrow ? 0 : 1;
            run++;
            Console.WriteLine(failed == 0 ? "all " + run + " as expected" : failed + " of " + run + " FAILED");
            return failed == 0 ? 0 : 1;
        }

        private static int Run(float ex, float ey, float ez, float fx, float fy, float fz, ref int run)
        {
            var cases = new List<Tuple<string, Shape, LargeShapeProbe.Kind>>
            {
                Tuple.Create("ground plane 200 m", new Shape().Field(-100, 100, -100, 100, 4, (x, z) => 0.0), LargeShapeProbe.Kind.StoodOn),
                Tuple.Create("sky dome 300 m, no floor", new Shape().Sphere(0, 0, 0, 150, 0, 90), LargeShapeProbe.Kind.Shell),
                Tuple.Create("sky dome 300 m with its floor", new Shape().Sphere(0, 0, 0, 150, 0, 90).Field(-100, 100, -100, 100, 4, (x, z) => 0.0),
                             LargeShapeProbe.Kind.Shell),
                Tuple.Create("sky sphere 800 m about the camera", new Shape().Sphere(0, 0, 0, 400, -90, 90), LargeShapeProbe.Kind.Shell),
                Tuple.Create("cloud deck 800 m, 200 m up", new Shape().Field(-400, 400, -400, 400, 8, (x, z) => 200.0), LargeShapeProbe.Kind.Shell),
                Tuple.Create("backdrop ring 300 m, 30 m tall", new Shape().Ring(150, -2, 30), LargeShapeProbe.Kind.Ring),
                Tuple.Create("backdrop ring 300 m, 12 m tall", new Shape().Ring(150, -2, 12), LargeShapeProbe.Kind.Ring),
                Tuple.Create("terrain: a valley the camera stands in", new Shape().Field(-100, 100, -100, 100, 40, (x, z) => 0.003 * (x * x + z * z)),
                             LargeShapeProbe.Kind.StoodOn),
                Tuple.Create("terrain: a hillside the camera stands on", new Shape().Field(-80, 80, -80, 80, 40, (x, z) => 0.25 * (x - fx)),
                             LargeShapeProbe.Kind.StoodOn),
                Tuple.Create("hall roof 120 m, 8 m up (its own mesh)", new Shape().Field(-60, 60, -60, 60, 4, (x, z) => 8.0), LargeShapeProbe.Kind.Roof),
                Tuple.Create("hall 120 m, floor, walls and roof in one", new Shape().Field(-60, 60, -60, 60, 4, (x, z) => 0.0)
                             .Field(-60, 60, -60, 60, 4, (x, z) => 12.0).Wall(-60, -60, 60, -60, 0, 12).Wall(60, -60, 60, 60, 0, 12)
                             .Wall(60, 60, -60, 60, 0, 12).Wall(-60, 60, -60, -60, 0, 12), LargeShapeProbe.Kind.Roof),
                Tuple.Create("cliff on one side", new Shape().Wall(20, -100, 20, 100, -5, 30), LargeShapeProbe.Kind.Open),
                Tuple.Create("hills on two sides", new Shape().Wall(40, -60, 40, 60, 0, 25).Wall(40, 60, -40, 60, 0, 25), LargeShapeProbe.Kind.Open),
                // the weak point the rule's comment names: hills round a valley town, cut open where the town's own ground lies
                Tuple.Create("valley cut open round the camera (the weak point)", new Shape().Field(-100, 100, -100, 100, 40,
                             (x, z) => x * x + z * z < 40 * 40 ? double.NaN : 0.003 * (x * x + z * z)), LargeShapeProbe.Kind.Ring),
            };
            int failed = 0;
            foreach (var c in cases)
            {
                LargeShapeProbe.Kind got = LargeShapeProbe.Probe(c.Item2.V.ToArray(), c.Item2.I.ToArray(), ex, ey, ez, fx, fy, fz, out string why);
                bool ok = got == c.Item3;
                failed += ok ? 0 : 1;
                run++;
                Console.WriteLine((ok ? "  ok   " : "  FAIL ") + c.Item1 + ": " + got + " (" + why + ")" + (ok ? "" : ", wanted " + c.Item3));
            }
            return failed;
        }

        private static int CountBits(int b)
        {
            int n = 0;
            for (int i = 0; i < 16; i++)
                n += (b >> i) & 1;
            return n;
        }
    }
}
