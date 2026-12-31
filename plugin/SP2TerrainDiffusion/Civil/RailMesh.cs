using System;
using System.Collections.Generic;

namespace SP2TerrainDiffusion.Civil
{
    // A railway: RoadMesh makes its bed of stones, its bridges and its tunnels like a road's, with the track painted on it; here are the shape of that bed
    // and, for those who come near, the sleepers and rails themselves, which stand where the painted ones are. The height of the line is that of the
    // rails, so that a road crosses them at its own.
    internal sealed partial class RoadMesh
    {
        public const float Sleepers = 0.75f;       // m from one to the next: 640 of them in a stretch
        private const float BallastTop = 1.7f;     // m to each side that the stones are level
        private const float RailsOver = 0.55f, RailsClimb = 0.012f;    // m of the rails over the ground at least; how steeply they come up to it
        private const float Stones = 0.17f, Shoulder = 0.3f;            // m of the stones' top under the rails; how much lower their edge lies
        private const float Gauge = 0.7175f, Head = 0.036f, Foot = 0.07f, Proud = 0.02f;     // half the gauge, a rail's half width at its top and at its foot; its top over the plan
        private const float Long = 1.3f, Thin = 0.13f;                  // half a sleeper's length and width

        // Seen from nearby only: places, uv in the game's picture of planks and steel (Rails_Base_Color).
        public readonly List<float> RailVertices = new List<float>(), RailUvs = new List<float>();
        public readonly List<int> RailTriangles = new List<int>();

        // The stones lie under the rails, and slope down at their edges, except on bridges and in tunnels.
        private void Bed(Row[] rows, bool[] open, bool[] bored)
        {
            int n = rows.Length;
            for (int r = 0; r < n; r++)
            {
                Row q = rows[r];
                bool level = r > 0 ? open[r - 1] || bored[r - 1] : Even(q.S - 2.5f, true);
                level |= r + 1 < n ? open[r] || bored[r] : Even(q.S + 2.5f, false);
                int last = q.P.Length - 4;
                for (int c = 0; c <= last; c += 4) q.P[c + 1] -= Stones + (level || c > 0 && c < last ? 0f : Shoulder);
            }
        }

        private bool Even(float s, bool before)
        {
            if (before ? s < 0f : s > way.Length) return NextOpen(before);
            return line.OpenAt(s) || line.BoredAt(s);
        }

        private void Rails(Row[] rows)
        {
            Meeting[] turnouts = Array.FindAll(meets, m => m.Joint.Merge && m.On != null);
            for (int r = 0; r + 1 < rows.Length; r++)
            {
                Row a = rows[r], b = rows[r + 1];
                float up = Stones + Proud;
                foreach (int side in new[] { -1, 1 })
                {
                    float x = side * Gauge;
                    Strip(a, b, x - Head, up, x + Head, up, 0.612f, 0.668f);
                    Strip(a, b, x - Foot, 0f, x - Head, up, 0.7f, 0.745f);
                    Strip(a, b, x + Head, up, x + Foot, 0f, 0.7f, 0.745f);
                }
            }
            int at = 0;
            for (int k = (int)Math.Ceiling((chunk.From - 0.001f) / Sleepers); (k + 0.5f) * Sleepers < chunk.To; k++)
            {
                float s = (k + 0.5f) * Sleepers, from = -Long, to = Long;
                while (at + 2 < rows.Length && rows[at + 1].S < s) at++;
                Row a = rows[at], b = rows[at + 1];
                float t = (s - a.S) / Math.Max(b.S - a.S, 1e-3f);
                foreach (Meeting m in turnouts)
                {
                    // Where it leaves another line its sleepers begin where that one's end.
                    double x = a.X + (b.X - a.X) * t, z = a.Z + (b.Z - a.Z) * t;
                    m.Joint.Through.Project(x, z, m.Joint.At, Joining, out float along, out float right, out float past);
                    if (past > 0.6f || Math.Abs(right) > 2f * Long + 0.1f) continue;
                    m.Joint.Through.At(along, out x, out z, out float y, out float dx, out float dz);
                    float same = a.Dx * dx + a.Dz * dz < 0f ? -1f : 1f, other = -right * same;       // the other line, m to the right of this one
                    if (Math.Abs(y - chunk.Y - a.P[5] - Stones) > 1f) continue;
                    if (other <= 0f) from = Math.Max(from, other + Long + 0.02f);
                    else to = Math.Min(to, other - Long - 0.02f);
                }
                if (to - from > 0.15f) Sleeper(a, b, t, from, to, k);
            }
        }

        // Between two rows, from (off0, up0) to (off1, up1) over the stones; seen from above, or from the side it is turned to. u0, u1: where in the picture's steel.
        private void Strip(Row a, Row b, float off0, float up0, float off1, float up1, float u0, float u1)
        {
            int n = RailVertices.Count / 3;
            foreach (Row r in new[] { a, b })
                for (int e = 0; e < 2; e++)
                {
                    float off = e == 0 ? off0 : off1;
                    Corner(r.X, r.Z, r.Dx, r.Dz, off, 0f, On(r) + (e == 0 ? up0 : up1), e == 0 ? u0 : u1, r == a ? 0.02f : 0.39f);
                }
            Quad(RailTriangles, n, n + 2, n + 3, n + 1);
        }

        // Height of the stones in the middle.
        private static float On(Row r) => 0.5f * (r.P[5] + r.P[9]);

        private void Corner(double x, double z, float dx, float dz, float off, float along, float y, float u, float v)
        {
            RailVertices.Add((float)(x - chunk.X) + off * dz + along * dx);
            RailVertices.Add(y);
            RailVertices.Add((float)(z - chunk.Z) - off * dx + along * dz);
            RailUvs.Add(u);
            RailUvs.Add(v);
        }

        private void Sleeper(Row a, Row b, float t, float from, float to, int k)
        {
            double x = a.X + (b.X - a.X) * t, z = a.Z + (b.Z - a.Z) * t;
            float dx = a.Dx + (b.Dx - a.Dx) * t, dz = a.Dz + (b.Dz - a.Dz) * t, l = (float)Math.Sqrt(dx * dx + dz * dz), base_ = On(a) + (On(b) - On(a)) * t, rise = (On(b) - On(a)) / Math.Max(b.S - a.S, 1e-3f);
            dx /= l;
            dz /= l;
            const float top = 0.06f, low = -0.05f;
            float dice = Water.RiverCurrent.Hash(k, chunk.Way * 131 + chunk.Index, 977);
            float u0 = dice < 0.5f ? 0.012f : 0.2f, u1 = u0 + 0.165f, v0 = (from + Long) / (2f * Long), v1 = (to + Long) / (2f * Long);
            if ((int)(dice * 16f) % 2 == 0)
            {
                v0 = 1f - v0;
                v1 = 1f - v1;
            }
            v0 = 0.01f + 0.98f * v0;
            v1 = 0.01f + 0.98f * v1;
            Face(from, -Thin, top, from, Thin, top, to, -Thin, top, to, Thin, top, u0, u1);
            Face(from, -Thin, low, from, -Thin, top, to, -Thin, low, to, -Thin, top, 0.39f, 0.47f);
            Face(from, Thin, top, from, Thin, low, to, Thin, top, to, Thin, low, 0.5f, 0.58f);
            // Its ends: the small pieces of the picture.
            int n = RailVertices.Count / 3;
            foreach (float off in new[] { from, to })
            {
                Put(off, -Thin, top, 0.8f, 0.7f);
                Put(off, Thin, top, 0.88f, 0.7f);
                Put(off, -Thin, low, 0.8f, 0.58f);
                Put(off, Thin, low, 0.88f, 0.58f);
            }
            Quad(RailTriangles, n, n + 2, n + 3, n + 1);
            Quad(RailTriangles, n + 4, n + 5, n + 7, n + 6);

            // Corners: at `from` two, at `to` two; the first of each before the second along the line.
            void Face(float o0, float s0, float y0, float o1, float s1, float y1, float o2, float s2, float y2, float o3, float s3, float y3, float ua, float ub)
            {
                int c = RailVertices.Count / 3;
                Put(o0, s0, y0, ua, v0);
                Put(o1, s1, y1, ub, v0);
                Put(o2, s2, y2, ua, v1);
                Put(o3, s3, y3, ub, v1);
                Quad(RailTriangles, c, c + 1, c + 3, c + 2);
            }

            void Put(float off, float along, float y, float u, float v) => Corner(x, z, dx, dz, off, along, base_ + y + along * rise, u, v);
        }
    }
}
