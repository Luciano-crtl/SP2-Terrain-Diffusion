using System;
using System.Collections.Concurrent;
using System.IO;

namespace SP2TerrainDiffusion.Ground
{
    // Large arrays used again instead of left for the garbage collector. The game's collector stops everything while it looks through the whole
    // heap (100 ms and more), and it runs after every 100 MB or so of new arrays: while flying, the tiles alone made that much in a few seconds.
    // Any thread. A rented array keeps what it had before: write all of it, or ask for it cleared. Give it back once, when nobody reads it any
    // more; one that is never given back is simply collected.
    internal static class Buffers
    {
        private const int Keep = 8;                    // spare arrays of one size
        private const int SmallestFile = 65536;        // bytes: smaller ones have all sorts of lengths and are not kept

        private static class Pool<TKey, TArray> where TArray : class
        {
            private static readonly ConcurrentDictionary<TKey, ConcurrentBag<TArray>> Spare = new ConcurrentDictionary<TKey, ConcurrentBag<TArray>>();

            public static TArray Take(TKey key)
            {
                ConcurrentBag<TArray> bag;
                TArray a;
                return Spare.TryGetValue(key, out bag) && bag.TryTake(out a) ? a : null;
            }

            public static void Give(TKey key, TArray a)
            {
                ConcurrentBag<TArray> bag = Spare.GetOrAdd(key, k => new ConcurrentBag<TArray>());
                if (bag.Count < Keep) bag.Add(a);
            }
        }

        public static T[] Rent<T>(int length, bool cleared = false)
        {
            T[] a = Pool<int, T[]>.Take(length);
            if (a == null) return new T[length];
            if (cleared) Array.Clear(a, 0, length);
            return a;
        }

        public static void Return<T>(T[] a)
        {
            if (a != null) Pool<int, T[]>.Give(a.Length, a);
        }

        // res x res heights.
        public static float[,] RentGrid(int res) => Pool<int, float[,]>.Take(res) ?? new float[res, res];

        public static void Return(float[,] a)
        {
            if (a != null) Pool<int, float[,]>.Give(a.GetLength(0), a);
        }

        // res x res texels of some layers.
        public static float[,,] RentLayers(int res, int layers) => Pool<long, float[,,]>.Take(((long)res << 32) | (uint)layers) ?? new float[res, res, layers];

        public static void Return(float[,,] a)
        {
            if (a != null) Pool<long, float[,,]>.Give(((long)a.GetLength(0) << 32) | (uint)a.GetLength(2), a);
        }

        public static byte[] RentBytes(int length) => length >= SmallestFile ? Rent<byte>(length) : new byte[length];

        public static void ReturnBytes(byte[] a)
        {
            if (a != null && a.Length >= SmallestFile) Return(a);
        }

        // A whole file, as File.ReadAllBytes, into a rented array (ReturnBytes).
        public static byte[] ReadFile(string path)
        {
            using (FileStream f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1))
            {
                byte[] data = RentBytes((int)f.Length);
                int at = 0;
                while (at < data.Length)
                {
                    int n = f.Read(data, at, data.Length - at);
                    if (n <= 0) throw new EndOfStreamException(path + " became shorter while being read");
                    at += n;
                }
                return data;
            }
        }
    }
}
