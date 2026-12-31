using System;
using System.Collections.Generic;

namespace SP2TerrainDiffusion.Civil
{
    // What stands on wide roads and where they meet: the barrier along the middle of a motorway, the island of a roundabout with its kerb, the small
    // islands and broken lines of the roads that run into it, and the wall where a bridge parts into two lanes.
    internal sealed partial class RoadMesh
    {
        private const float Slope = 4f;            // m over which the barrier comes down to the road at its ends
        private const float BarrierHigh = 0.85f, IslandFrom = 1.6f;
        private const float Kerb = 0.15f, KerbWide = 0.3f;

        private void Highway(Row[] rows, bool[] open)
        {
            if (way.Kind == RoadNet.Motorway) Barrier(rows);
            if (way.Closed) Island(rows);
            foreach (Meeting m in meets)
            {
                if (m.On != null && m.On.Way.Closed && (m.Start ? chunk.From <= 0f : chunk.To >= way.Length))
                {
                    Splitter(m);
                    GiveWay(m);
                }
                if (m.Joint.Lanes == null) continue;
                if (m.Start && chunk.From <= 0f) Parting(m.Joint, rows[0], open[0], false);
                if (!m.Start && chunk.To >= way.Length) Parting(m.Joint, rows[rows.Length - 1], open[rows.Length - 2], true);
            }
        }

        // ---- the barrier -----------------------------------------------------------------------------------------------------------------------------

        // Parts of the motorway without it: where a road runs in at its level, and where it goes over into a narrower one.
        private List<KeyValuePair<float, float>> Gaps()
        {
            List<KeyValuePair<float, float>> all = new List<KeyValuePair<float, float>>();
            void Add(float from, float to) => all.Add(new KeyValuePair<float, float>(from, to));
            if (way.AtStart.Length > 0f) Add(-100f, 0.79f * way.AtStart.Length);      // the lines are an eighth of the way there
            if (way.AtEnd.Length > 0f) Add(way.Length - 0.79f * way.AtEnd.Length, way.Length + 100f);
            foreach (bool start in new[] { true, false })
            {
                RoadNet.Joint j = start ? way.Start : way.End;
                if (j == null || j.Straight || j.Lanes != null) continue;
                float reach = (j.Through != null ? j.Corner : j.Radius) + 2f;
                if (start) Add(-100f, reach);
                else Add(way.Length - reach, way.Length + 100f);
            }
            // A dirt road from one side only is no reason to open it.
            foreach (RoadNet.Mouth m in way.Mouths)
            {
                bool across = m.Joint.Asphalt;
                foreach (RoadNet.Mouth o in way.Mouths) across |= !o.Merge && o.Side * m.Side < 0f && Math.Abs(o.Joint.At - m.Joint.At) < 15f;
                if (!m.Merge && across) Add(m.From - 2f, m.To + 2f);
            }
            return all;
        }

        private void Barrier(Row[] rows)
        {
            List<KeyValuePair<float, float>> gaps = Gaps();
            float High(float s)
            {
                float free = 100f;
                foreach (KeyValuePair<float, float> g in gaps) free = Math.Min(free, Math.Max(g.Key - s, s - g.Value));
                return Math.Max(0f, Math.Min(1f, free / Slope));
            }
            for (int r = 0; r + 1 < rows.Length; r++)
            {
                Row a = rows[r], b = rows[r + 1];
                float ha = High(a.S), hb = High(b.S);
                if (ha <= 0f && hb <= 0f) continue;
                int middle = a.P.Length / 8;
                float[] pa = Section(a, ha), pb = Section(b, hb);
                for (int k = 0; k < 5; k++)
                    Four(Concrete, new[] { pa[3 * k], pa[3 * k + 1], pa[3 * k + 2], pa[3 * k + 3], pa[3 * k + 4], pa[3 * k + 5], pb[3 * k], pb[3 * k + 1], pb[3 * k + 2], pb[3 * k + 3], pb[3 * k + 4], pb[3 * k + 5] }, a.S, b.S, 0.4f * k, true);
                foreach (int k in new[] { 0, 2, 3 })         // for the wheels a wedge
                {
                    int to = k == 0 ? 2 : k == 2 ? 3 : 5;
                    Four(-1, new[] { pa[3 * k], pa[3 * k + 1], pa[3 * k + 2], pa[3 * to], pa[3 * to + 1], pa[3 * to + 2], pb[3 * k], pb[3 * k + 1], pb[3 * k + 2], pb[3 * to], pb[3 * to + 1], pb[3 * to + 2] }, 0f, 0f, 0f, true);
                }

                // From its left foot over the top to the right one.
                float[] Section(Row q, float high)
                {
                    float[] off = { -0.3f, -0.16f, -0.09f, 0.09f, 0.16f, 0.3f }, up = { -0.03f, 0.32f * high, BarrierHigh * high, BarrierHigh * high, 0.32f * high, -0.03f }, v = new float[18];
                    for (int k = 0; k < 6; k++)
                    {
                        v[3 * k] = q.P[4 * middle] + off[k] * q.Dz;
                        v[3 * k + 1] = q.P[4 * middle + 1] + up[k];
                        v[3 * k + 2] = q.P[4 * middle + 2] - off[k] * q.Dx;
                    }
                    return v;
                }
            }
        }

        // ---- roundabouts -----------------------------------------------------------------------------------------------------------------------------

        // The side of a roundabout's road where its middle is.
        private int Inside
        {
            get
            {
                double x = 0.0, z = 0.0;
                int n = way.X.Length - 1;
                for (int k = 0; k < n; k++)
                {
                    x += way.X[k] / n;
                    z += way.Z[k] / n;
                }
                way.At(0f, out double ax, out double az, out float y, out float dx, out float dz);
                return (x - ax) * dz - (z - az) * dx > 0.0 ? 1 : -1;
            }
        }

        // A kerb in white and grey, and grass that rises to the middle.
        private void Island(Row[] rows)
        {
            int side = Inside, n = rows.Length;
            float cx = 0f, cy = 0f, cz = 0f;
            for (int r = 0; r + 1 < n; r++)
            {
                cx += (float)(rows[r].X - chunk.X) / (n - 1);
                cy += rows[r].P[1] / (n - 1);
                cz += (float)(rows[r].Z - chunk.Z) / (n - 1);
            }
            float radius = way.Length / 6.2832f - way.Half - KerbWide, rise = 0.045f * radius;
            float[] rings = { 0f, 0.12f, 0.35f, 0.65f, 1f };
            float[][] grass = new float[n][];
            for (int r = 0; r < n; r++)
            {
                Beyond(rows[r], side, KerbWide, out float x, out float y, out float z);
                grass[r] = new float[3 * rings.Length];
                for (int k = 0; k < rings.Length; k++)
                {
                    float t = rings[k], px = x + (cx - x) * t, pz = z + (cz - z) * t, py = y + (cy - y) * t + Kerb - 0.01f + rise * Smooth(0f, 1f, t);
                    if (k > 0) py = Math.Max(py, ground.Highest(chunk.X + px, chunk.Z + pz) - chunk.Y + 0.06f);
                    grass[r][3 * k] = px;
                    grass[r][3 * k + 1] = float.IsNaN(py) ? y + Kerb : py;
                    grass[r][3 * k + 2] = pz;
                }
                if (r == n - 1) grass[r] = grass[0];
                for (int i = 0; i < 3 && r > 0; i++) grass[r][3 * rings.Length - 3 + i] = grass[0][3 * rings.Length - 3 + i];
            }
            for (int r = 0; r + 1 < n; r++)
            {
                Row a = rows[r], b = rows[r + 1];
                for (int half = 0; half < 2; half++)
                {
                    float[] v = new float[12], w = new float[12], slope = new float[12];
                    for (int e = 0; e < 2; e++)
                    {
                        float t = 0.5f * (half + e);
                        for (int f = 0; f < 2; f++)
                        {
                            Beyond(a, side, f * KerbWide, out float x0, out float y0, out float z0);
                            Beyond(b, side, f * KerbWide, out float x1, out float y1, out float z1);
                            float x = x0 + (x1 - x0) * t, y = y0 + (y1 - y0) * t, z = z0 + (z1 - z0) * t;
                            if (f == 0) Set(v, 2 * e, x, y - 0.05f, z);
                            if (f == 0) Set(v, 2 * e + 1, x, y + Kerb, z);
                            Set(w, 2 * e + f, x, y + Kerb, z);
                            Set(slope, 2 * e + f, x, y + f * Kerb, z);
                        }
                    }
                    int part = (r + half) % 2 == 0 ? White : Concrete;
                    Four(part, v, a.S, b.S, 0f, side > 0);
                    Four(part, w, a.S, b.S, 0.2f, side > 0);
                    Four(-1, slope, 0f, 0f, 0f, side > 0);
                }
                for (int k = 0; k + 1 < rings.Length; k++)
                {
                    float[] v = new float[12];
                    for (int i = 0; i < 6; i++)
                    {
                        v[i] = grass[r][3 * k + i];
                        v[6 + i] = grass[r + 1][3 * k + i];
                    }
                    int at = Vertices.Count / 3;
                    Four(Grass, v, 0f, 0f, 0f, side > 0);
                    for (int c = 0; c < 4; c++)              // the picture lies flat over all of it
                    {
                        Uvs[2 * (at + c)] = v[3 * c] / 9f;
                        Uvs[2 * (at + c) + 1] = v[3 * c + 2] / 9f;
                    }
                    Four(-1, v, 0f, 0f, 0f, side > 0);
                }
            }
        }

        private static void Set(float[] v, int corner, float x, float y, float z)
        {
            v[3 * corner] = x;
            v[3 * corner + 1] = y;
            v[3 * corner + 2] = z;
        }

        private float IslandLength => Math.Min(way.Kind == RoadNet.Motorway ? 22f : 13f, 0.3f * way.Length);
        private float IslandEnd => way.Main && IslandLength > 5f ? IslandFrom + IslandLength + 1f : 0f;

        // A corner of what lies on the road: s m along, off m to the right, up m over the surface.
        private void On(float[] v, int corner, float s, float off, float up)
        {
            way.At(s, out double x, out double z, out float y, out float dx, out float dz);
            x += off * dz;
            z -= off * dx;
            Set(v, corner, (float)(x - chunk.X), Height(line, meets, x, z, s) - chunk.Y + up, (float)(z - chunk.Z));
        }

        // The island between those who come and those who go, pointed away from the roundabout.
        private void Splitter(Meeting m)
        {
            if (IslandEnd <= 0f) return;
            float edge = m.Joint.Edge + IslandFrom, length = IslandLength, wide = way.Kind == RoadNet.Motorway ? 1.35f : 0.25f * way.Half;
            float[] t = { 0f, 0.04f, 0.2f, 0.4f, 0.6f, 0.8f, 0.97f, 1f };
            for (int k = 0; k + 1 < t.Length; k++)
            {
                float[] top = new float[12];
                for (int e = 0; e < 2; e++)
                    for (int side = 0; side < 2; side++) On(top, 2 * e + side, At(k + e), (side == 0 ? -1f : 1f) * Half(k + e), Kerb);
                Turned(way.Kind == RoadNet.Motorway && k > 0 && k + 2 < t.Length ? Grass : Concrete, top, 0f, 1f, 0f);
                Turned(-1, top, 0f, 0f, 0f);
                foreach (int side in new[] { -1, 1 })
                {
                    float[] v = new float[12], slope = new float[12];
                    for (int e = 0; e < 2; e++)
                    {
                        On(v, 2 * e, At(k + e), side * Half(k + e), -0.05f);
                        On(v, 2 * e + 1, At(k + e), side * Half(k + e), Kerb);
                        On(slope, 2 * e, At(k + e), side * (Half(k + e) + 0.2f), 0f);
                        On(slope, 2 * e + 1, At(k + e), side * Half(k + e), Kerb);
                    }
                    float s = 0.5f * (At(k) + At(k + 1));
                    way.At(s, out double x, out double z, out float y, out float dx, out float dz);
                    Faced(k % 2 == 0 ? White : Concrete, v, At(k), At(k + 1), 0f, (float)(x - chunk.X) + side * 9f * dz, y - chunk.Y, (float)(z - chunk.Z) - side * 9f * dx);
                    Turned(-1, slope, 0f, 0f, 0f);
                }
            }

            float At(int k) => m.Start ? edge + t[k] * length : way.Length - edge - t[k] * length;
            float Half(int k) => (wide + (0.25f - wide) * t[k]) * (k == 0 || k == t.Length - 1 ? 0.4f : 1f);
        }

        // Short broken line along the roundabout's edge, on the side of those who come.
        private void GiveWay(Meeting m)
        {
            RoadNet.Way ring = m.On.Way;
            float side = m.Start ? -1f : 1f, from = IslandEnd > 0f ? 0.25f * way.Half + 0.3f : 0.2f, to = m.Joint.Radius + 0.5f * m.Joint.Flare, beyond = m.Joint.Side * (ring.Half + 0.35f);
            for (int turn = -1; turn <= 1; turn += 2)
                for (float d = 0.3f; d < to + 2f; d += 1f)
                {
                    float[] v = new float[12];
                    bool good = true;
                    for (int c = 0; c < 4; c++)
                    {
                        float at = m.Joint.At + turn * (d + (c < 2 ? 0f : 0.6f)), off = beyond + m.Joint.Side * (c % 2 == 0 ? 0f : 0.35f);
                        ring.At(at, out double x, out double z, out float y, out float dx, out float dz);
                        x += off * dz;
                        z -= off * dx;
                        way.Project(x, z, m.Start ? 0f : way.Length, 30f, out float s, out float right);
                        good &= right * side > from && right * side < to;
                        Set(v, c, (float)(x - chunk.X), Height(line, meets, x, z, s) - chunk.Y + 0.03f, (float)(z - chunk.Z));
                    }
                    if (good) Turned(White, v, 0f, 0.6f, 0f);
                }
        }

        // ---- a bridge that parts ---------------------------------------------------------------------------------------------------------------------

        // The end of the road between the lanes that go on from it: a wall on a bridge, else a slope.
        private void Parting(RoadNet.Joint j, Row r, bool open, bool far)
        {
            List<float> at = new List<float>();
            foreach (KeyValuePair<RoadNet.Way, bool> lane in j.Lanes)
            {
                int e = lane.Value ? 0 : lane.Key.X.Length - 1;
                at.Add((float)((lane.Key.X[e] - r.X) * r.Dz - (lane.Key.Z[e] - r.Z) * r.Dx));
            }
            at.Sort();
            for (int k = 0; k + 1 < at.Count; k++)
            {
                float a = at[k] + 3f, b = at[k + 1] - 3f, deep = far ? Edge : -Edge, low = open ? -Thick : Math.Min(r.Low - chunk.Y - r.P[1] - 0.6f, -Drop);
                if (b - a < 0.4f) continue;
                float up = open ? Parapet : 0f;
                foreach (int part in new[] { Concrete, -1 })
                {
                    Faced(part, Wall(0f, 0f, up), a, b, 0f, (float)(r.X - chunk.X) - deep * 90f * r.Dx, r.P[1], (float)(r.Z - chunk.Z) - deep * 90f * r.Dz);
                    Turned(part, new[] { Corner(a, 0f, up), Corner(b, 0f, up), Corner(a, deep, up), Corner(b, deep, up) }.Flat(), a, b, 0f);
                    Faced(part, Wall(deep, low, up), a, b, 0f, (float)(r.X - chunk.X) + deep * 90f * r.Dx, r.P[1], (float)(r.Z - chunk.Z) + deep * 90f * r.Dz);
                }

                float[] Wall(float along, float y0, float y1) => new[] { Corner(a, along, y0), Corner(a, along, y1), Corner(b, along, y0), Corner(b, along, y1) }.Flat();
            }

            float[] Corner(float off, float along, float up) => new[] { (float)(r.X - chunk.X) + off * r.Dz + along * r.Dx, r.P[1] + up, (float)(r.Z - chunk.Z) - off * r.Dx + along * r.Dz };
        }

        // ---- quads whose winding follows from where they are seen --------------------------------------------------------------------------------------

        private void Turned(int part, float[] v, float s0, float s1, float u) => Faced(part, v, s0, s1, u, v[0], v[1] + 1e4f, v[2]);

        // Corners as Four's; seen from (x, y, z).
        private void Faced(int part, float[] v, float s0, float s1, float u, float x, float y, float z)
        {
            float ax = v[9] - v[0], ay = v[10] - v[1], az = v[11] - v[2], bx = v[3] - v[6], by = v[4] - v[7], bz = v[5] - v[8];
            float nx = ay * bz - az * by, ny = az * bx - ax * bz, nz = ax * by - ay * bx;
            Four(part, v, s0, s1, u, nx * (x - v[0]) + ny * (y - v[1]) + nz * (z - v[2]) > 0f);
        }
    }

    internal static class Corners
    {
        public static float[] Flat(this float[][] corners)
        {
            float[] v = new float[3 * corners.Length];
            for (int k = 0; k < v.Length; k++) v[k] = corners[k / 3][k % 3];
            return v;
        }
    }
}
