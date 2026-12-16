// KKS RT Bridge, 2026-11-13: rule 2 of managed/Geometry/LargeMeshes.cs - is a large mesh round the camera, over it, or under
// it - on the mesh's own triangles (world space). No Unity types here, so the same file is built into a test off the game
// (test/LargeShapeProbeTest.cs: a dome, a dome with a floor, a backdrop ring, a cloud deck, a sky sphere, terrain round a
// valley, a valley cut open, a roof, a cliff on one side).

using System;

namespace KKSRTBridge
{
    internal static class LargeShapeProbe
    {
        internal enum Kind { Roof, Shell, StoodOn, Ring, Open }

        // something of it straight over the camera or the characters within this: a roof (a hall's, a canopy, a tree's crown)
        internal const float RoofReach = 30f;
        // in this many of 16 directions round the camera some of it rises above the eye: round the camera
        internal const int RoundDirections = 14;

        // w: vertices (x, y, z), idx: triangles. The camera's eye (ex, ey, ez), the characters' feet (fx, fy, fz)
        internal static Kind Probe(float[] w, int[] idx, float ex, float ey, float ez, float fx, float fy, float fz, out string why)
        {
            bool stood = false;
            float over = float.PositiveInfinity; // its nearest part straight over the camera or the feet, metres above them
            int directions = 0; // bit i: in direction i of 16 some triangle rises above the eye
            float eyeTop = ey + 0.5f;
            for (int t = 0; t + 2 < idx.Length; t += 3)
            {
                int i0 = idx[t] * 3, i1 = idx[t + 1] * 3, i2 = idx[t + 2] * 3;
                if (i0 < 0 || i1 < 0 || i2 < 0 || i0 + 2 >= w.Length || i1 + 2 >= w.Length || i2 + 2 >= w.Length)
                    continue;
                float ax = w[i0], ay = w[i0 + 1], az = w[i0 + 2], bx = w[i1], by = w[i1 + 1], bz = w[i1 + 2], cx = w[i2], cy = w[i2 + 1], cz = w[i2 + 2];
                // straight down from the camera (25 m) and up
                if (HeightAt(ax, ay, az, bx, by, bz, cx, cy, cz, ex, ez, out float h))
                {
                    if (h <= ey + 0.25f)
                        stood |= h >= ey - 25f;
                    else
                    {
                        over = Math.Min(over, h - ey);
                        directions = 0xFFFF; // over the camera: every way round
                    }
                }
                // straight down from the characters' feet (3 m) and up
                if (HeightAt(ax, ay, az, bx, by, bz, cx, cy, cz, fx, fz, out h))
                {
                    if (h <= fy + 0.5f)
                        stood |= h >= fy - 3f;
                    else
                        over = Math.Min(over, h - fy);
                }
                if (directions != 0xFFFF && Math.Max(ay, Math.Max(by, cy)) > eyeTop)
                    directions |= Directions(ax - ex, az - ez, bx - ex, bz - ez, cx - ex, cz - ez);
            }
            int round = 0;
            for (int i = 0; i < 16; i++)
                round += (directions >> i) & 1;
            string seen = round + " of 16 directions above the eye";
            if (over <= RoofReach)
            {
                why = "a roof over the camera or the characters (" + over.ToString("0.0") + " m up)";
                return Kind.Roof;
            }
            if (!float.IsInfinity(over) && round >= RoundDirections)
            {
                why = "a shell over and round the camera (" + over.ToString("0") + " m up, " + seen + (stood ? ", stood on" : "") + ")";
                return Kind.Shell;
            }
            if (stood)
            {
                why = "ground the camera or the characters stand on (" + seen + ")";
                return Kind.StoodOn;
            }
            if (round >= RoundDirections)
            {
                why = "round the camera, nothing of it under the camera or the characters (" + seen + ")";
                return Kind.Ring;
            }
            why = "beside the camera (" + seen + ")";
            return Kind.Open;
        }

        // the triangle's height over the point (px, pz) when the point lies inside its outline seen from above
        internal static bool HeightAt(float ax, float ay, float az, float bx, float by, float bz, float cx, float cy, float cz, float px, float pz, out float h)
        {
            h = 0f;
            const float margin = 1e-3f; // (a millimetre: the outline's own edges, below)
            if (px < Math.Min(ax, Math.Min(bx, cx)) - margin || px > Math.Max(ax, Math.Max(bx, cx)) + margin ||
                pz < Math.Min(az, Math.Min(bz, cz)) - margin || pz > Math.Max(az, Math.Max(bz, cz)) + margin)
                return false;
            float d = (bz - cz) * (ax - cx) + (cx - bx) * (az - cz);
            if (Math.Abs(d) < 1e-9f)
                return false; // upright, seen edge-on from above (a wall): no height of its own over a point
            float u = ((bz - cz) * (px - cx) + (cx - bx) * (pz - cz)) / d;
            float v = ((cz - az) * (px - cx) + (ax - cx) * (pz - cz)) / d;
            // a point on a shared edge or corner counts for both triangles: a vertical line through a dome's pole (its fan's
            // corners a hair apart) slipped through the cracks between them, and the dome with its floor read as ground
            // (test/LargeShapeProbeTest.cs). 1e-4 of a triangle: a centimetre on a 100 m one
            const float edge = 1e-4f;
            if (u < -edge || v < -edge || u + v > 1f + edge)
                return false;
            h = u * ay + v * by + (1f - u - v) * cy;
            return true;
        }

        // the directions (16 round the camera, bit i) a triangle not over the camera spans, seen from above: the arc its corners
        // span the short way round (a triangle beside the point spans less than half a turn)
        internal static int Directions(float ax, float az, float bx, float bz, float cx, float cz)
        {
            float p0 = Turn(ax, az), p1 = Turn(bx, bz), p2 = Turn(cx, cz);
            if (p0 < 0f || p1 < 0f || p2 < 0f)
                return 0; // a corner straight over or under the camera: the heights above tell
            if (p0 > p1) { float x = p0; p0 = p1; p1 = x; }
            if (p1 > p2) { float x = p1; p1 = p2; p2 = x; }
            if (p0 > p1) { float x = p0; p0 = p1; p1 = x; }
            float g01 = p1 - p0, g12 = p2 - p1, g20 = 4f - p2 + p0;
            float from, to;
            if (g20 >= g01 && g20 >= g12) { from = p0; to = p2; }
            else if (g01 >= g12) { from = p1; to = p0 + 4f; }
            else { from = p2; to = p1 + 4f; }
            int first = (int)(from * 4f), last = (int)(to * 4f);
            if (last - first >= 15)
                return 0xFFFF;
            int bits = 0;
            for (int i = first; i <= last; i++)
                bits |= 1 << (i & 15);
            return bits;
        }

        // the direction (x, z) as a quarter-turn count in [0, 4) ("diamond angle": monotonic in the angle, no trigonometry); -1 at 0
        internal static float Turn(float x, float z)
        {
            if (x == 0f && z == 0f)
                return -1f;
            if (z >= 0f)
                return x >= 0f ? z / (x + z) : 1f - x / (z - x);
            return x < 0f ? 2f - z / (-x - z) : 3f + x / (x - z);
        }
    }
}
