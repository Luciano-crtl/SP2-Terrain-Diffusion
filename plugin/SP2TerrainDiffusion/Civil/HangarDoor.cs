using System.Collections.Generic;
using Assets.Scripts.Flight.WorldObjects.Structures;
using UnityEngine;

namespace SP2TerrainDiffusion.Civil
{
    // Opens a building's doors while something is in their trigger. The game's own script does it through its network (NetworkTriggerStateScript),
    // which needs the island around it.
    internal sealed class HangarDoor : MonoBehaviour
    {
        public MonoBehaviour[] Doors;
        public Transform Building;     // its own moving parts don't open it
        public float CloseDelay = 5f;

        private readonly HashSet<Collider> inside = new HashSet<Collider>();
        private bool open;
        private float emptySince;

        private void OnTriggerEnter(Collider other)
        {
            if (Building != null && other.transform.IsChildOf(Building)) return;
            inside.Add(other);
            if (!open) Set(true);
        }

        private void OnTriggerExit(Collider other)
        {
            inside.Remove(other);
        }

        private void Update()
        {
            if (!open) return;
            // What is destroyed or switched off inside never leaves.
            inside.RemoveWhere(c => c == null || !c.enabled || !c.gameObject.activeInHierarchy);
            if (inside.Count > 0) emptySince = Time.time;
            else if (Time.time - emptySince > CloseDelay) Set(false);
        }

        private void Set(bool to)
        {
            open = to;
            emptySince = Time.time;
            foreach (MonoBehaviour door in Doors)
                if (door != null) ((INetworkTriggerStateTarget)door).SetState(to ? 1 : 0, false);
        }
    }
}
