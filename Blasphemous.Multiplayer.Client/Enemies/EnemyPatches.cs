using Blasphemous.Multiplayer.Client.Players;
using Framework.Managers;
using Gameplay.GameControllers.Combat;
using Gameplay.GameControllers.Enemies.Framework.Attack;
using Gameplay.GameControllers.Enemies.Framework.IA;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Penitent;
using Gameplay.GameControllers.Penitent.Attack;
using HarmonyLib;
using Tools.Level.Interactables;
using Tools.Level.Layout;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Enemies
{
    /// <summary>
    /// Non-hosts forward local-player enemy hits to the scene host.
    /// Only intercepts attacks owned by the local Penitent (not environment / remote).
    /// </summary>
    [HarmonyPatch(typeof(DamageArea), nameof(DamageArea.TakeDamage))]
    class Enemy_TakeDamage_Patch
    {
        public static bool Prefix(DamageArea __instance, Hit hit)
        {
            Enemy enemy = __instance != null ? __instance.GetComponentInParent<Enemy>() : null;
            return !EnemyDamageHooks.ShouldBlockLocalDamage(enemy, hit);
        }
    }

    [HarmonyPatch(typeof(Entity), nameof(Entity.Damage))]
    class Enemy_EntityDamage_Patch
    {
        public static bool Prefix(Entity __instance, float amount)
        {
            return true;
        }
    }

    [HarmonyPatch(typeof(PenitentSword), "OnEnemyDamaged")]
    class PenitentSword_OnEnemyDamaged_Patch
    {
        public static bool Prefix()
        {
            EnemyManager manager = Main.Multiplayer?.EnemyManager;
            return manager == null || !manager.ApplyingRemoteDamage;
        }
    }

    [HarmonyPatch(typeof(PenitentSword), nameof(PenitentSword.SuccessParryChance))]
    class PenitentSword_SuccessParry_Patch
    {
        public static void Postfix(Hit hit, bool __result)
        {
            if (!__result)
                return;
            Main.Multiplayer?.EnemyManager?.NotifyLocalParry(hit);
        }
    }

    /// <summary>Non-host must not spawn execution prompts from local Damage(Hit).</summary>
    [HarmonyPatch(typeof(Enemy), nameof(Enemy.Execution))]
    class Enemy_Execution_Patch
    {
        public static bool Prefix(Enemy __instance)
        {
            EnemyManager manager = Main.Multiplayer?.EnemyManager;
            if (manager == null)
                return true;
            return !manager.ShouldBlockEnemyExecution(__instance);
        }
    }

    /// <summary>Host marks the enemy executable so replicas can spawn the kneeling prompt.</summary>
    [HarmonyPatch(typeof(EnemyBehaviour), nameof(EnemyBehaviour.Execution))]
    class EnemyBehaviour_Execution_Patch
    {
        public static void Postfix(EnemyBehaviour __instance)
        {
            EnemyManager manager = Main.Multiplayer?.EnemyManager;
            if (manager == null || !manager.IsSceneHost)
                return;
            Enemy enemy = __instance != null ? __instance.GetComponentInParent<Enemy>() : null;
            if (enemy == null)
                return;
            manager.MarkExecutable(enemy);
        }
    }

    /// <summary>
    /// Non-host using an execution prompt notifies the host. Host still plays locally;
    /// we mark the kill so death streams immediately when Kill() lands.
    /// OnUse is an IEnumerator coroutine — Prefix still runs before the body starts.
    /// </summary>
    [HarmonyPatch(typeof(Execution), "OnUse")]
    class Execution_OnUse_Patch
    {
        public static void Prefix(Execution __instance)
        {
            EnemyManager manager = Main.Multiplayer?.EnemyManager;
            if (manager == null || !Main.Multiplayer.NetworkManager.IsConnected)
                return;

            Enemy enemy = null;
            try { enemy = __instance.ExecutedEntity; }
            catch { /* property may be unset */ }
            if (enemy == null)
                enemy = __instance.GetComponentInParent<Enemy>();
            if (enemy == null)
                return;

            if (manager.IsSceneHost)
                manager.NotifyHostLocalExecution(enemy);
            else
                manager.NotifyLocalExecution(enemy);
        }
    }

    /// <summary>Attach an animation relay to newly spawned execution interactors.</summary>
    [HarmonyPatch(typeof(EntityExecution), nameof(EntityExecution.InstantiateExecution))]
    class EntityExecution_Instantiate_Patch
    {
        public static void Postfix(EntityExecution __instance)
        {
            if (__instance == null)
                return;
            Enemy enemy = __instance.GetComponentInParent<Enemy>();
            if (enemy == null || !EnemyManager.IsSyncableEnemy(enemy))
                return;

            // Find the spawned Execution interactable near the enemy
            Execution[] executions = Object.FindObjectsOfType<Execution>();
            Execution best = null;
            float bestDist = 6f;
            Vector3 from = enemy.transform.position;
            for (int i = 0; i < executions.Length; i++)
            {
                Execution ex = executions[i];
                if (ex == null)
                    continue;
                float d = Vector3.Distance(ex.transform.position, from);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = ex;
                }
            }
            if (best == null)
                return;

            foreach (Transform child in best.transform)
            {
                if (child == null || !child.name.ToLower().Contains("interactor"))
                    continue;
                var relay = child.gameObject.GetComponent<ExecutionAnimationRelay>()
                    ?? child.gameObject.AddComponent<ExecutionAnimationRelay>();
                relay.Setup(best, enemy);
                break;
            }
        }
    }

    [HarmonyPatch(typeof(EnemyAttack), nameof(EnemyAttack.ContactAttack))]
    class Enemy_ContactAttack_Redirect_Patch
    {
        public static void Prefix(EnemyAttack __instance, ref IDamageable damageable)
        {
            if (!Main.Multiplayer.NetworkManager.IsConnected)
                return;
            if (Main.Multiplayer.EnemyManager == null || !Main.Multiplayer.EnemyManager.IsSceneHost)
                return;

            Enemy enemy = __instance != null
                ? __instance.GetComponentInParent<Enemy>()
                : null;
            if (enemy == null || !EnemyManager.IsSyncableEnemy(enemy) || enemy.Dead)
                return;

            OtherPlayerScript remote = ResolveRemoteTarget(enemy);
            if (remote == null || remote.IsDead)
                return;

            if (damageable != null && !IsLocalPenitent(damageable))
                return;

            if (IsPenitentInContactRange(enemy))
                return;

            damageable = remote;
        }

        private static OtherPlayerScript ResolveRemoteTarget(Enemy enemy)
        {
            if (enemy.Target == null)
                return null;
            return enemy.Target.GetComponent<OtherPlayerScript>()
                ?? enemy.Target.GetComponentInParent<OtherPlayerScript>();
        }

        private static bool IsLocalPenitent(IDamageable damageable)
        {
            if (damageable is Penitent)
                return true;
            if (damageable is Component c)
                return c.GetComponentInParent<Penitent>() != null;
            return false;
        }

        private static bool IsPenitentInContactRange(Enemy enemy)
        {
            if (Core.Logic.Penitent == null || Core.Logic.Penitent.Dead)
                return false;
            float dist = Vector2.Distance(enemy.transform.position, Core.Logic.Penitent.transform.position);
            float range = enemy.IsAttacking
                ? EnemyManager.ContactRangeAttacking
                : EnemyManager.ContactRange;
            return dist <= range;
        }
    }

    [HarmonyPatch(typeof(EnemySpawnPoint), nameof(EnemySpawnPoint.CreateEnemy))]
    class Enemy_SpawnPoint_Create_Patch
    {
        public static void Postfix()
        {
            Main.Multiplayer?.EnemyManager?.ForceRescan();
        }
    }

    static class EnemyDamageHooks
    {
        public static bool ShouldBlockLocalDamage(Enemy enemy, Hit hit)
        {
            EnemyManager manager = Main.Multiplayer?.EnemyManager;
            if (manager == null || manager.ApplyingRemoteDamage)
                return false;
            if (enemy == null || !EnemyManager.IsSyncableEnemy(enemy))
                return false;
            if (!Main.Multiplayer.NetworkManager.IsConnected)
                return false;
            if (hit.DamageAmount <= 0f)
                return false;
            if (!EnemyManager.IsLocalPlayerAttack(hit))
                return false;

            if (!manager.TryInterceptDamage(enemy, hit))
                return false;

            manager.PlayLocalHitPresentation(enemy, hit);
            return true;
        }
    }
}
