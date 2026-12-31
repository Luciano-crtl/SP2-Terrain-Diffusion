using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SP2TerrainDiffusion.Vegetation;
using UnityEngine;

namespace SP2TerrainDiffusion.Civil
{
    // What railways are drawn with: stones and a track painted on them, drawn by code, and the game's planks and steel for the sleepers and rails close by.
    internal static class RailArt
    {
        private const string Path = "Flight/Locations/SPN/SPN_TrainTracks", Name = "Rails_Basic";

        public static Material Ballast { get; private set; }
        public static Material Track { get; private set; }
        public static Material Planks { get; private set; }

        private static Task<TreeTextures.Picture[]> painting;
        private static ResourceRequest request;
        private static readonly List<UnityEngine.Object> made = new List<UnityEngine.Object>();

        // Asked every frame until true: loads the game's part in the background, draws ours on a worker, gives one picture a frame to the card.
        public static bool Ready()
        {
            if (Planks != null) return true;
            if (painting == null)
            {
                painting = Task.Run(() => new[] { CropArt.Railway(false, 512), CropArt.Railway(true, 1024) });
                request = Resources.LoadAsync<GameObject>(Path);
                return false;
            }
            if (!painting.IsCompleted || !request.isDone) return false;
            if (painting.IsFaulted) throw painting.Exception.GetBaseException();
            if (Ballast == null) Ballast = Paint("SP2TD railway stones", painting.Result[0]);
            else if (Track == null) Track = Paint("SP2TD railway track", painting.Result[1]);
            else
            {
                Material from = GamePieces.MaterialOf(request.asset as GameObject, Name);
                bool good = GamePieces.Draws(from);
                Material m = good ? new Material(from) { name = "SP2TD rails" } : Lit("SP2TD rails");
                if (!good) m.SetColor("_BaseColor", new Color(0.36f, 0.31f, 0.26f));
                made.Add(m);
                Planks = m;
                request = null;
                painting = null;
                Log.Info("[ROADS] railways: stones and track drawn, " + (good ? "the game's sleepers and rails (" + from.shader.name + ")" : "PROBLEM: no " + Name + " at " + Path + ", sleepers and rails painted plain"));
            }
            return Planks != null;
        }

        private static Material Lit(string name)
        {
            Material m = new Material(Shader.Find("Universal Render Pipeline/Lit")) { name = name };
            m.SetFloat("_Smoothness", 0f);
            return m;
        }

        private static Material Paint(string name, TreeTextures.Picture p)
        {
            Texture2D t = new Texture2D(p.Width, p.Height, TextureFormat.RGBA32, p.Mips.Length, false) { name = name, wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear, anisoLevel = 8 };
            for (int k = 0; k < p.Mips.Length && k < t.mipmapCount; k++) t.SetPixelData(p.Mips[k], k);
            t.Compress(false);
            t.Apply(false, true);
            Material m = Lit(name);
            m.SetTexture("_BaseMap", t);
            made.Add(t);
            made.Add(m);
            return m;
        }

        public static void Clear()
        {
            foreach (UnityEngine.Object o in made)
                if (o != null) UnityEngine.Object.Destroy(o);
            made.Clear();
            Ballast = Track = Planks = null;
            painting = null;
            request = null;
        }
    }
}
