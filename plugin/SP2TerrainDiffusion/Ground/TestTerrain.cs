using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    // P3's stand-in for the generator: a square island of flat ground around the spawn, sloping into the sea at its edges, with one
    // north-south ridge east of the spawn to test slope wind, and (P7) a mesa west of the spawn with a round lake on top whose water
    // is raised by a Crest level input (Water/TestLakeWater). Pure function of absolute (x, z): safe to call from any thread.
    internal sealed class TestTerrain : IHeightField
    {
        public readonly float Ground;
        public readonly float HalfExtent;      // the island covers [-HalfExtent, HalfExtent] on both axes
        public readonly float RidgeX;
        public readonly float RidgeHeight;
        public readonly float RidgeWidth;
        public readonly float Coast;           // width of the slope down to the sea at the island's edge
        public const float SeaFloor = -15f;

        // The test lake: water at LakeLevel out to LakeRadius, a flat rim LakeTopAbove m above the water out to LakeRadius + LakeRim, then
        // the mesa's side down to the island over LakeSlope m.
        public readonly bool Lake;
        public readonly float LakeX, LakeZ, LakeLevel, LakeRadius;
        public const float LakeRim = 200f, LakeSlope = 350f, LakeDepth = 12f, LakeTopAbove = 4f;

        public TestTerrain()
        {
            Ground = TdConfig.TestGroundHeight.Value;
            HalfExtent = TdConfig.TestTileSize.Value * (TdConfig.TestGridRadius.Value + 0.5f);
            RidgeX = TdConfig.TestRidgeEastKm.Value * 1000f;
            RidgeHeight = TdConfig.TestRidgeHeight.Value;
            RidgeWidth = Mathf.Max(10f, TdConfig.TestRidgeWidth.Value);
            Coast = Mathf.Min(400f, HalfExtent * 0.25f);
            Lake = TdConfig.TestLake.Value;
            LakeX = -TdConfig.TestLakeWestKm.Value * 1000f;
            LakeZ = 0f;
            LakeLevel = TdConfig.TestLakeLevel.Value;
            LakeRadius = TdConfig.TestLakeRadius.Value;
        }

        // Highest point, for the terrain's vertical size.
        public float MaxHeight => Mathf.Max(Ground + Mathf.Max(0f, RidgeHeight), Lake ? LakeLevel + LakeTopAbove : 0f);

        public string Describe => "test island (ground " + Ground.ToString("0") + " m, ridge " + RidgeHeight.ToString("0") + " m at " +
                                  (RidgeX / 1000f).ToString("0.#") + " km E" +
                                  (Lake ? ", lake " + (2f * LakeRadius).ToString("0") + " m across at " + LakeLevel.ToString("0") + " m, " +
                                          (-LakeX / 1000f).ToString("0.#") + " km W" : "") + ")";

        public float Height(float x, float z)
        {
            // Ridge: a Gaussian across x, fading out towards the island's north and south ends.
            float dx = (x - RidgeX) / RidgeWidth;
            float along = Mathf.Clamp01((HalfExtent - Coast - Mathf.Abs(z)) / (Coast * 2f));
            float h = Ground + RidgeHeight * Mathf.Exp(-dx * dx) * Smooth(along);

            // Coast: from the island's height down to the sea floor over the last Coast metres.
            float edge = HalfExtent - Mathf.Max(Mathf.Abs(x), Mathf.Abs(z));
            if (edge < Coast)
            {
                float t = Smooth(Mathf.Clamp01(edge / Coast));
                h = Mathf.Lerp(SeaFloor, h, t);
            }
            return Lake ? Mesa(x, z, h) : h;
        }

        private float Mesa(float x, float z, float h)
        {
            float dx = x - LakeX, dz = z - LakeZ;
            float r = Mathf.Sqrt(dx * dx + dz * dz);
            float edge = LakeRadius + LakeRim;
            if (r >= edge + LakeSlope) return h;
            float top = LakeLevel + LakeTopAbove;
            if (r > edge) return Mathf.Max(h, Mathf.Lerp(h, top, Smooth(Mathf.Clamp01((edge + LakeSlope - r) / LakeSlope))));
            // the bowl under the water, then a 60 m shore up to the rim
            float bowl = LakeLevel - 1.5f - LakeDepth * Smooth(Mathf.Clamp01((LakeRadius - r) / (0.35f * LakeRadius)));
            return Mathf.Lerp(bowl, top, Smooth(Mathf.Clamp01((r - LakeRadius + 30f) / 60f)));
        }

        private static float Smooth(float t)
        {
            return t * t * (3f - 2f * t);
        }
    }
}
