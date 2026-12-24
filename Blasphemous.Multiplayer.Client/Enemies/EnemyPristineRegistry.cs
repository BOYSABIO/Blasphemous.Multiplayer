using Gameplay.GameControllers.Entities;
using System.Collections.Generic;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Enemies
{
    /// <summary>
    /// Captures enemy collider / animator / behaviour state before any multiplayer
    /// suppression runs, so host promotion can restore pristine gameplay.
    /// </summary>
    public static class EnemyPristineRegistry
    {
        private class Entry
        {
            public bool BehaviourEnabled = true;
            public bool FireEvents = true;
            public bool HasFireEvents;
            public readonly List<ColliderSnap> Colliders = new();
        }

        public struct ColliderSnap
        {
            public Collider2D Collider;
            public bool Enabled;
        }

        private static readonly Dictionary<int, Entry> _byId = new();

        public static void Clear() => _byId.Clear();

        public static void CaptureIfNeeded(Enemy enemy)
        {
            if (enemy == null || enemy.gameObject == null)
                return;
            int id = enemy.GetInstanceID();
            if (_byId.ContainsKey(id))
                return;

            var entry = new Entry();
            var behaviour = enemy.EnemyBehaviour;
            if (behaviour != null)
                entry.BehaviourEnabled = behaviour.enabled;

            if (enemy.Animator != null)
            {
                entry.FireEvents = enemy.Animator.fireEvents;
                entry.HasFireEvents = true;
            }

            var colliders = enemy.GetComponentsInChildren<Collider2D>(true);
            for (int i = 0; i < colliders.Length; i++)
            {
                if (colliders[i] == null)
                    continue;
                entry.Colliders.Add(new ColliderSnap { Collider = colliders[i], Enabled = colliders[i].enabled });
            }

            _byId[id] = entry;
        }

        public static bool TryGetFireEvents(Enemy enemy, out bool fireEvents)
        {
            fireEvents = true;
            if (enemy == null)
                return false;
            if (!_byId.TryGetValue(enemy.GetInstanceID(), out Entry entry) || !entry.HasFireEvents)
                return false;
            fireEvents = entry.FireEvents;
            return true;
        }

        public static bool TryGetColliders(Enemy enemy, out List<ColliderSnap> snaps)
        {
            snaps = null;
            if (enemy == null)
                return false;
            if (!_byId.TryGetValue(enemy.GetInstanceID(), out Entry entry))
                return false;
            snaps = entry.Colliders;
            return true;
        }

        public static void Restore(Enemy enemy)
        {
            if (enemy == null || enemy.Dead)
                return;
            CaptureIfNeeded(enemy);
            if (!_byId.TryGetValue(enemy.GetInstanceID(), out Entry entry))
                return;

            var behaviour = enemy.EnemyBehaviour;
            if (behaviour != null)
            {
                behaviour.enabled = entry.BehaviourEnabled;
                if (entry.BehaviourEnabled)
                {
                    try { behaviour.StartBehaviour(); }
                    catch { /* some behaviours throw if already started */ }
                }
            }

            if (enemy.Animator != null && entry.HasFireEvents)
                enemy.Animator.fireEvents = entry.FireEvents;
            else if (enemy.Animator != null)
                enemy.Animator.fireEvents = true;

            for (int i = 0; i < entry.Colliders.Count; i++)
            {
                ColliderSnap snap = entry.Colliders[i];
                if (snap.Collider != null)
                    snap.Collider.enabled = snap.Enabled;
            }
        }

        public static void RestoreAllInScene()
        {
            Enemy[] found = Object.FindObjectsOfType<Enemy>();
            for (int i = 0; i < found.Length; i++)
            {
                if (found[i] == null)
                    continue;
                if (!EnemyManager.IsSyncableEnemy(found[i]))
                    continue;
                Restore(found[i]);
            }
        }
    }
}
