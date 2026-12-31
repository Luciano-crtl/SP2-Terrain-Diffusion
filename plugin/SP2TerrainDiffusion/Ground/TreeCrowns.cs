using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace SP2TerrainDiffusion.Ground
{
    // The crowns of the game's Tree1 to Tree6 are loose plates of half a metre that their own shader ("Foliage") grows and turns towards the
    // camera. The instancer can't use that shader, so the crown is made once here for a plain one: every plate becomes two larger ones, one lying
    // on the crown and one standing out of it, lit as a rounded crown.
    internal static class TreeCrowns
    {
        private const float Larger = 2f;
        private static readonly Dictionary<Mesh, Mesh> made = new Dictionary<Mesh, Mesh>();

        // Gives the renderer its new crown; nothing happens when it has none. Before its materials are changed.
        public static void Rebuild(Renderer r)
        {
            MeshFilter f = r.GetComponent<MeshFilter>();
            if (f == null || f.sharedMesh == null) return;
            Material[] m = r.sharedMaterials;
            int leaves = Array.FindIndex(m, x => x != null && x.shader != null && x.shader.name == "Foliage");
            if (leaves < 0 || leaves >= f.sharedMesh.subMeshCount) return;
            Mesh mesh;
            if (!made.TryGetValue(f.sharedMesh, out mesh) || mesh == null)
            {
                try
                {
                    mesh = Make(f.sharedMesh, leaves);
                }
                catch (Exception e)
                {
                    Log.Warn("[TREES] the crown of " + f.sharedMesh.name + " can't be rebuilt: " + e.Message);
                    return;
                }
                made[f.sharedMesh] = mesh;
            }
            f.sharedMesh = mesh;
        }

        private static Mesh Make(Mesh from, int leaves)
        {
            // The game's meshes can't be read from C#: their data comes back from the graphics card.
            int n = from.vertexCount, stride = from.GetVertexBufferStride(0);
            byte[] data = new byte[n * stride];
            using (GraphicsBuffer b = from.GetVertexBuffer(0)) b.GetData(data);
            Vector4[] position = Read(from, data, n, stride, VertexAttribute.Position), normal = Read(from, data, n, stride, VertexAttribute.Normal),
                      tangent = Read(from, data, n, stride, VertexAttribute.Tangent), uv = Read(from, data, n, stride, VertexAttribute.TexCoord0);
            if (position == null || normal == null || uv == null) throw new InvalidOperationException("its data has another layout");
            int[] indices = Indices(from);

            List<Vector3> p = new List<Vector3>(), q = new List<Vector3>();
            List<Vector4> t = new List<Vector4>();
            List<Vector2> w = new List<Vector2>();
            int[][] parts = new int[from.subMeshCount][];
            for (int s = 0; s < parts.Length; s++)
            {
                SubMeshDescriptor sub = from.GetSubMesh(s);
                int start = p.Count;
                if (s != leaves)
                {
                    for (int k = 0; k < sub.vertexCount; k++)
                    {
                        int v = sub.firstVertex + k;
                        p.Add(position[v]);
                        q.Add(((Vector3)normal[v]).normalized);
                        t.Add(tangent != null ? tangent[v] : new Vector4(1f, 0f, 0f, 1f));
                        w.Add(uv[v]);
                    }
                    parts[s] = new int[sub.indexCount];
                    for (int k = 0; k < sub.indexCount; k++) parts[s][k] = indices[sub.indexStart + k] + sub.baseVertex - sub.firstVertex + start;
                    continue;
                }
                List<int> tri = new List<int>();
                int plates = sub.vertexCount / 4;
                Vector3 middle = Vector3.zero;
                for (int k = 0; k < plates * 4; k++) middle += (Vector3)position[sub.firstVertex + k] / (plates * 4);
                for (int k = 0; k < plates; k++)
                {
                    int v = sub.firstVertex + 4 * k;
                    Vector3 a = position[v], b = position[v + 1], c = position[v + 2], d = position[v + 3], at = (a + b + c + d) / 4f, up = ((Vector3)normal[v]).normalized;
                    float size = Mathf.Clamp(((a - b).magnitude + (b - c).magnitude) / 2f, 0.35f, 1.1f);
                    Vector3 side = Vector3.Cross(up, Mathf.Abs(up.y) > 0.9f ? Vector3.right : Vector3.up).normalized, other = Vector3.Cross(up, side);
                    Vector3 round = (up + (at - middle).normalized).normalized;
                    for (int j = 0; j < 2; j++)
                    {
                        float turn = Chance(k, 3 * j) * 6.2831853f, lean = j == 0 ? 0.15f + 0.35f * Chance(k, 1) : 0.8f + 0.45f * Chance(k, 4);
                        Vector3 x = side * Mathf.Cos(turn) + other * Mathf.Sin(turn), y = Vector3.Cross(up, x) * Mathf.Cos(lean) + up * Mathf.Sin(lean);
                        float half = size * Larger * (0.85f + 0.3f * Chance(k, 3 * j + 2)) / 2f;
                        Vector3 centre = at + up * (size * (j == 0 ? 0.05f : 0.2f));
                        int first = p.Count;
                        for (int e = 0; e < 4; e++)
                        {
                            float h = e == 0 || e == 1 ? -1f : 1f, g = e == 0 || e == 3 ? -1f : 1f;
                            p.Add(centre + x * (h * half) + y * (g * half));
                            q.Add(round);
                            t.Add(new Vector4(x.x, x.y, x.z, 1f));
                            w.Add(new Vector2((h + 1f) / 2f, (g + 1f) / 2f));
                        }
                        tri.AddRange(new[] { first, first + 1, first + 2, first, first + 2, first + 3 });
                    }
                }
                parts[s] = tri.ToArray();
            }
            Mesh to = new Mesh { name = from.name + " (crown)" };
            if (p.Count > 65000) to.indexFormat = IndexFormat.UInt32;
            to.SetVertices(p);
            to.SetNormals(q);
            to.SetTangents(t);
            to.SetUVs(0, w);
            to.subMeshCount = parts.Length;
            for (int s = 0; s < parts.Length; s++) to.SetTriangles(parts[s], s);
            to.RecalculateBounds();
            Log.Info("[TREES] crown of " + from.name + " rebuilt: " + (parts[leaves].Length / 3) + " triangles, " + to.bounds.size.y.ToString("0.0") + " m high");
            return to;
        }

        // The places and triangles of a mesh that can't be read from C#: enough for a collider.
        public static Mesh Bare(Mesh from)
        {
            int n = from.vertexCount, stride = from.GetVertexBufferStride(0);
            byte[] data = new byte[n * stride];
            using (GraphicsBuffer b = from.GetVertexBuffer(0)) b.GetData(data);
            Vector4[] position = Read(from, data, n, stride, VertexAttribute.Position) ?? throw new InvalidOperationException("its data has another layout");
            int[] indices = Indices(from);
            List<Vector3> p = new List<Vector3>(n);
            foreach (Vector4 v in position) p.Add(v);
            List<int> all = new List<int>();
            for (int s = 0; s < from.subMeshCount; s++)
            {
                SubMeshDescriptor sub = from.GetSubMesh(s);
                if (sub.topology != MeshTopology.Triangles) continue;
                for (int k = 0; k < sub.indexCount; k++) all.Add(indices[sub.indexStart + k] + sub.baseVertex);
            }
            Mesh to = new Mesh { name = from.name + " (shape)" };
            if (n > 65000) to.indexFormat = IndexFormat.UInt32;
            to.SetVertices(p);
            to.SetTriangles(all, 0);
            return to;
        }

        private static float Chance(int i, int k)
        {
            return Water.RiverCurrent.Hash(i, k, 91);
        }

        private static Vector4[] Read(Mesh m, byte[] data, int n, int stride, VertexAttribute what)
        {
            if (!m.HasVertexAttribute(what) || m.GetVertexAttributeStream(what) != 0) return null;
            VertexAttributeFormat format = m.GetVertexAttributeFormat(what);
            int offset = m.GetVertexAttributeOffset(what), dim = m.GetVertexAttributeDimension(what);
            if (format != VertexAttributeFormat.Float32 && format != VertexAttributeFormat.Float16) return null;
            Vector4[] v = new Vector4[n];
            for (int i = 0; i < n; i++)
                for (int k = 0; k < dim; k++)
                    v[i][k] = format == VertexAttributeFormat.Float32 ? BitConverter.ToSingle(data, i * stride + offset + 4 * k)
                        : Mathf.HalfToFloat(BitConverter.ToUInt16(data, i * stride + offset + 2 * k));
            return v;
        }

        private static int[] Indices(Mesh m)
        {
            using (GraphicsBuffer b = m.GetIndexBuffer())
            {
                int size = m.indexFormat == IndexFormat.UInt32 ? 4 : 2;
                byte[] data = new byte[b.count * b.stride];
                b.GetData(data);
                int[] all = new int[data.Length / size];
                for (int k = 0; k < all.Length; k++) all[k] = size == 4 ? BitConverter.ToInt32(data, 4 * k) : BitConverter.ToUInt16(data, 2 * k);
                return all;
            }
        }
    }
}
