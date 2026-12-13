using UnityEngine;

namespace SP2TerrainDiffusion.Vegetation
{
    // A tree species as numbers: TreeGrower makes its model from them, TreeTextures its bark and leaves. Lengths in metres for a tree of
    // Height; each instance is scaled.
    internal sealed class Species
    {
        public string Name = "oak";
        public int Seed = 1;
        public float Height = 18f;

        // trunk
        public float Bole = 0.32f;          // fraction of the height without branches
        public float TrunkTop = 0.72f;      // where the trunk ends (the leaders go on to the top)
        public float TrunkRadius = 0.42f;   // at breast height
        public float Flare = 1.7f;          // the root flare at the ground, times the radius
        public float Lean = 0.04f;          // random lean of the trunk (radians)
        public float Gnarl = 0.26f;         // random bending along stems (radians a metre, roughly)

        // main branches
        public int Branches = 18;
        public float AngleLow = 82f, AngleHigh = 38f;   // from the vertical, at the crown's base and top
        public float Reach = 8.4f;                      // the longest branch (m)
        public float Rise = 0.22f;                      // how much branches curve upward (negative: droop)
        public float Leaders = 3;                       // branches near the top going on to the top

        // twigs on the branches
        public float TwigsPerMetre = 2.1f;
        public float TwigAngle = 48f;
        public float TwigLength = 0.42f;    // of what is left of the branch beyond it
        public float TwigMax = 3.6f;

        // leaves
        public float Card = 1.6f;          // size of a leaf picture (m)
        public float CardSpacing = 0.32f;   // along the twigs
        public float CardOut = 0.18f;       // off the twig

        // colours (sRGB 0..1)
        public Color Bark = new Color(0.36f, 0.33f, 0.29f);
        public Color BarkDark = new Color(0.13f, 0.11f, 0.09f);
        public Color Lichen = new Color(0.47f, 0.5f, 0.38f);
        public Color LeafA = new Color(0.19f, 0.30f, 0.09f);
        public Color LeafB = new Color(0.28f, 0.36f, 0.12f);
        public Color Translucent = new Color(0.85f, 1f, 0.35f);
        public float LeafLobes = 4.5f;      // lobes a side (oak)
        public float LeafLength = 0.17f;    // m (a little larger than an oak's: the picture is seen from afar)

        public static Species Oak() => new Species();

        public static Species Named(string name)
        {
            switch ((name ?? "").Trim().ToLowerInvariant())
            {
                default:
                    return Oak();
            }
        }
    }
}
