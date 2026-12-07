using UnityEngine;

namespace SP2TerrainDiffusion.Ground
{
    // P3's stand-in for the generator: a square island of flat ground around the spawn, sloping into the sea at its edges, with one
    // north-south ridge east of the spawn to test slope wind. Pure function of absolute (x, z): safe to call from any thread.
    internal sealed class TestTerrain : IHeightField
    {
        public readonly float Ground;
        public readonly float HalfExtent;      // the island covers [-HalfExtent, HalfExtent] on both axes
        public readonly float RidgeX;
        public readonly float RidgeHeight;
        public readonly float RidgeWidth;
        public readonly float Coast;           // width of the slope down to the sea at the island's edge
        public const float SeaFloor = -15f;

        public TestTerrain()
        {
            Ground = TdConfig.TestGroundHeight.Value;
            HalfExtent = TdConfig.TestTileSize.Value * (TdConfig.TestGridRadius.Value + 0.5f);
            RidgeX = TdConfig.TestRidgeEastKm.Value * 1000f;
            RidgeHeight = TdConfig.TestRidgeHeight.Value;
            RidgeWidth = Mathf.Max(10f, TdConfig.TestRidgeWidth.Value);
            Coast = Mathf.Min(400f, HalfExtent * 0.25f);
        }

        // Highest point, for the terrain's vertical size.
        public float MaxHeight => Ground + Mathf.Max(0f, RidgeHeight);

        public string Describe => "test island (ground " + Ground.ToString("0") + " m, ridge " + RidgeHeight.ToString("0") + " m at " +
                                  (RidgeX / 1000f).ToString("0.#") + " km E)";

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
            return h;
        }

        private static float Smooth(float t)
        {
            return t * t * (3f - 2f * t);
        }
    }
}
