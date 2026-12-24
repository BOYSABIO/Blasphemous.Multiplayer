using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Common.Networking;
using Framework.FrameworkCore;
using Framework.Managers;
using Gameplay.GameControllers.Combat;
using Gameplay.GameControllers.Enemies.Framework.Attack;
using Gameplay.GameControllers.Enemies.Framework.Damage;
using Gameplay.GameControllers.Entities;
using Gameplay.GameControllers.Penitent;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Tools.Level.Layout;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Enemies
{
    /// <summary>
    /// Protocol-16 host-authoritative room-enemy sync (enemy sync 2.8.0).
    /// Server elects scene host; host alone runs AI/damage/death; replicas are visual puppets.
    /// </summary>
    public class EnemyManager
    {
        private static readonly FieldInfo EnemyDamagedEventField =
            AccessTools.Field(typeof(EnemyDamageArea), "OnDamaged");
        private static readonly FieldInfo EnemyDamagedGlobalEventField =
            AccessTools.Field(typeof(EnemyDamageArea), "OnDamagedGlobal");

        private readonly Dictionary<int, SyncedEnemy> _enemies = new();
        private readonly Dictionary<int, Tombstone> _tombstones = new();
        private readonly Dictionary<int, PendingDeath> _pendingDeaths = new();
        /// <summary>(sender|senderNetId) → canonical netId</summary>
        private readonly Dictionary<string, int> _aliases = new();
        /// <summary>Dedup recent damage/player-hit keys → expiry time</summary>
        private readonly Dictionary<string, float> _attackDedup = new();
        /// <summary>
        /// Non-host: local living enemies the host never bound (orphans). Keyed by Enemy instance id;
        /// held soft-hidden via a throwaway SyncedEnemy until a host packet binds them.
        /// </summary>
        private readonly Dictionary<int, SyncedEnemy> _orphans = new();

        private readonly float _positionCutoff = 0.04f;
        private readonly float _lifeCutoff = 0.25f;
        private readonly float _scanInterval = 0.25f;
        private readonly float _snapshotInterval = 0.35f;
        private readonly float _retargetInterval = 0.1f;
        private readonly float _aggroStickyBonus = 2.5f;
        private readonly float _dedupSeconds = 0.35f;
        private readonly float[] _deferredScanAt = { 0.25f, 0.75f, 1.5f, 3.0f };

        private float _retargetTimer;
        private float _scanTimer;
        private float _snapshotTimer;
        private float _requestCooldown;
        private float _levelAge;
        private int _deferredScanIndex;
        private bool _isSceneHost;
        private string _currentScene = string.Empty;
        private string _sceneHostName = string.Empty;
        private uint _hostTerm;
        private uint _sequence;
        private uint _localAttackCounter;
        private bool _applyingRemoteDamage;
        private int _nextOrdinal;
        private bool _allowLocalExecution;
        private float _damageMissResyncCooldown;

        private const float DamageMissResyncSeconds = 2f;

        private struct PendingDeath
        {
            public int SpawnKey;
            public string TypeId;
            public Vector2 Position;
            public ushort Generation;
            public uint Sequence;
        }

        private struct Tombstone
        {
            public int SpawnKey;
            public string TypeId;
            public Vector2 Position;
            public ushort Generation;
            public uint Sequence;
        }

        public bool IsSceneHost => _isSceneHost;
        public uint HostTerm => _hostTerm;
        public bool AllowLocalExecution => _allowLocalExecution;
        public bool ApplyingRemoteDamage
        {
            get => _applyingRemoteDamage;
            set => _applyingRemoteDamage = value;
        }

        public const float ContactRange = 1.75f;
        public const float ContactRangeAttacking = 2.4f;

        public void LevelLoaded(string scene)
        {
            Clear();
            _currentScene = scene ?? string.Empty;
            _levelAge = 0f;
            _deferredScanIndex = 0;

            if (!Main.Multiplayer.CurrentlyInLevel || !Main.Multiplayer.NetworkManager.IsConnected)
                return;

            // Host comes from server SceneEnemyHost; until then treat as non-host
            _isSceneHost = false;
            ScanAndRegisterEnemies(forceSnapshot: false);
            RequestSyncFromHost();
            ModLog.Info($"[EnemySync] Level {scene} — awaiting server host (tracked={_enemies.Count})");
            LogEnemyIdTable("level-load");
        }

        public void LevelUnloaded()
        {
            Clear();
            _currentScene = string.Empty;
            _sceneHostName = string.Empty;
            _isSceneHost = false;
            _hostTerm = 0;
        }

        public void OnDisconnect()
        {
            ReleaseAllOrphans();
            foreach (var synced in UniqueEnemies())
            {
                if (synced.IsValid && synced.IsPuppet)
                    synced.SetPuppet(false);
            }
            Clear();
            _isSceneHost = false;
            _sceneHostName = string.Empty;
            _hostTerm = 0;
        }

        public void OnPlayersInSceneChanged()
        {
            if (!Main.Multiplayer.CurrentlyInLevel || !Main.Multiplayer.NetworkManager.IsConnected)
                return;
            // Authority is server-owned; just refresh puppets / request sync
            ApplyAuthorityToAll();
            if (_isSceneHost)
                ScanAndRegisterEnemies(forceSnapshot: true);
            else
            {
                SuppressUntrackedEnemyAi();
                RequestSyncFromHost();
            }
        }

        public void ReceiveSceneHost(string scene, string hostName, uint hostTerm)
        {
            if (!string.IsNullOrEmpty(scene) && !string.IsNullOrEmpty(_currentScene) && scene != _currentScene)
                return;

            bool wasHost = _isSceneHost;
            string previous = _sceneHostName;
            _sceneHostName = hostName ?? string.Empty;
            _hostTerm = hostTerm;
            string local = Main.Multiplayer.PlayerName ?? string.Empty;
            _isSceneHost = !string.IsNullOrEmpty(_sceneHostName) && _sceneHostName == local;

            if (_isSceneHost && !wasHost)
            {
                // Keep already-known deaths dead before unhiding anything
                ApplyTombstonesToLocal();
                ReleaseOrphansExceptTombstones();
                RestorePristineExceptTombstones();
            }

            if (wasHost != _isSceneHost || previous != _sceneHostName)
            {
                ModLog.Info($"[EnemySync] Server scene host → '{_sceneHostName}' term={_hostTerm} localHost={_isSceneHost}");
                ApplyAuthorityToAll();
            }

            if (_isSceneHost)
            {
                ScanAndRegisterEnemies(forceSnapshot: true);
            }
            else
            {
                SuppressUntrackedEnemyAi();
                RequestSyncFromHost();
            }
        }

        public void Update()
        {
            if (!Main.Multiplayer.CurrentlyInLevel || !Main.Multiplayer.NetworkManager.IsConnected)
                return;

            _levelAge += Time.deltaTime;
            if (_requestCooldown > 0f)
                _requestCooldown -= Time.deltaTime;
            if (_damageMissResyncCooldown > 0f)
                _damageMissResyncCooldown -= Time.deltaTime;

            TickDedup();

            while (_deferredScanIndex < _deferredScanAt.Length && _levelAge >= _deferredScanAt[_deferredScanIndex])
            {
                _deferredScanIndex++;
                ScanAndRegisterEnemies(forceSnapshot: _isSceneHost);
                if (!_isSceneHost)
                    RequestSyncFromHost();
            }

            _scanTimer -= Time.deltaTime;
            if (_scanTimer <= 0f)
            {
                _scanTimer = _scanInterval;
                ScanAndRegisterEnemies(forceSnapshot: false);
                if (!_isSceneHost)
                {
                    ApplyAuthorityToAll();
                    SuppressUntrackedEnemyAi();
                }
            }

            TickDeferredDeathHides();
            foreach (var synced in UniqueEnemies())
                synced.TickInterpolation(Time.deltaTime);

            if (!_isSceneHost)
                return;

            _retargetTimer -= Time.deltaTime;
            if (_retargetTimer <= 0f)
            {
                _retargetTimer = _retargetInterval;
                RetargetEnemiesToNearestPlayer();
            }

            _snapshotTimer -= Time.deltaTime;
            if (_snapshotTimer <= 0f)
            {
                _snapshotTimer = _snapshotInterval;
                SendAllSnapshots();
            }

            foreach (var synced in UniqueEnemies())
            {
                if (!synced.IsValid)
                    continue;

                if (synced.Enemy.Dead)
                {
                    if (synced.LastSentAlive)
                        AnnounceDeath(synced);
                    StreamHostDeathPresentation(synced);
                    continue;
                }

                Vector2 pos = synced.Enemy.transform.position;
                float life = synced.Enemy.CurrentLife;
                bool facingRight = IsFacingRight(synced.Enemy);
                int animHash = synced.ReadAnimHash();
                float animTime = synced.ReadAnimTime();
                bool attacking = synced.Enemy.IsAttacking;
                bool parryable = synced.Enemy.IsParryable;

                bool moved = Mathf.Abs(pos.x - synced.LastSentPosition.x) > _positionCutoff
                    || Mathf.Abs(pos.y - synced.LastSentPosition.y) > _positionCutoff;
                bool lifeChanged = Mathf.Abs(life - synced.LastSentLife) > _lifeCutoff;
                bool facingChanged = facingRight != synced.LastSentFacingRight;
                bool animChanged = animHash != 0 && animHash != synced.LastSentAnimHash;
                bool animTimeChanged = attacking
                    && Mathf.Abs((animTime % 1f) - (synced.LastSentAnimTime % 1f)) > 0.08f;
                bool attackChanged = attacking != synced.LastSentAttacking;
                bool parryChanged = parryable != synced.LastSentParryable;

                if (!moved && !lifeChanged && !facingChanged && !animChanged && !animTimeChanged && !attackChanged && !parryChanged)
                    continue;

                synced.LastSentPosition = pos;
                synced.LastSentLife = life;
                synced.LastSentAlive = true;
                synced.LastSentFacingRight = facingRight;
                synced.LastSentAnimHash = animHash;
                synced.LastSentAnimTime = animTime;
                synced.LastSentAttacking = attacking;
                synced.LastSentParryable = parryable;
                uint seq = NextSequence();
                synced.LastSequence = seq;
                Main.Multiplayer.NetworkManager.SendEnemyState(
                    synced.NetId, pos, life, true, facingRight, attacking, parryable, false,
                    synced.Executable || synced.LastSentExecutable,
                    animHash, animTime, Time.time, synced.SpawnKey,
                    _hostTerm, synced.Generation, seq, CurrentSceneHash());
            }
        }

        private void StreamHostDeathPresentation(SyncedEnemy synced)
        {
            if (synced.DeathDespawnSent)
                return;

            bool bodyGone = synced.IsHostBodyGone();
            bool stillStreaming = synced.IsDeathStreaming;
            if (!stillStreaming && !bodyGone)
                return;

            Vector2 pos = synced.LastSentPosition.sqrMagnitude > 0.0001f
                ? synced.LastSentPosition
                : (Vector2)synced.Enemy.transform.position;
            int animHash = bodyGone ? synced.LastSentAnimHash : synced.ReadAnimHash();
            float animTime = bodyGone ? synced.LastSentAnimTime : synced.ReadAnimTime();
            bool despawned = bodyGone || !stillStreaming;

            if (despawned)
                synced.DeathDespawnSent = true;

            bool animChanged = animHash != 0 && animHash != synced.LastSentAnimHash;
            bool timeChanged = Mathf.Abs((animTime % 1f) - (synced.LastSentAnimTime % 1f)) > 0.05f;
            if (!despawned && !animChanged && !timeChanged && synced.LastSentDespawned == despawned)
                return;

            synced.LastSentAnimHash = animHash;
            synced.LastSentAnimTime = animTime;
            synced.LastSentDespawned = despawned;
            synced.LastSentAlive = false;
            synced.LastSentLife = 0f;
            uint seq = NextSequence();
            synced.LastSequence = seq;
            Main.Multiplayer.NetworkManager.SendEnemyState(
                synced.NetId, pos, 0f, false, synced.LastSentFacingRight, false, false, despawned,
                synced.Executable || synced.LastSentExecutable,
                animHash, animTime, Time.time, synced.SpawnKey,
                _hostTerm, synced.Generation, seq, CurrentSceneHash());
        }

        // --- Enemy hits player ---

        public void NotifyRemotePlayerHitByEnemy(string playerName, float damageAmount, Enemy enemy, Hit hit)
        {
            if (!_isSceneHost || string.IsNullOrEmpty(playerName) || damageAmount <= 0f)
                return;
            if (playerName == Main.Multiplayer.PlayerName)
                return;

            int enemyNetId = GetTrackedNetId(enemy) ?? ComputeStableNetId(enemy);
            uint attackId = NextLocalAttackId();
            string dedupKey = $"eh|{enemyNetId}|{attackId}|{playerName}";
            if (!TryClaimDedup(dedupKey))
                return;

            Vector2 dir = Vector2.zero;
            if (enemy != null && Core.Logic.Penitent == null)
            {
                // direction toward remote is approximated later on victim
            }
            if (enemy != null)
            {
                OtherPlayerScript other = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(playerName);
                if (other != null)
                    dir = ((Vector2)other.transform.position - (Vector2)enemy.transform.position).normalized;
            }

            byte dType = hit.DamageType != 0 ? (byte)hit.DamageType : (byte)0;
            byte dElem = (byte)hit.DamageElement;
            float force = hit.Force > 0f ? hit.Force : 1f;
            EnemyHitFlags flags = HitFlagsFromHit(hit);

            ModLog.Info($"[EnemySync] Enemy {enemyNetId} hit remote {playerName} for {damageAmount:0.#} attack={attackId} flags={flags}");
            Main.Multiplayer.NetworkManager.SendEnemyPlayerHit(
                playerName, damageAmount, enemyNetId, dType, dElem, force, attackId, dir, flags, _hostTerm, CurrentSceneHash());
        }

        /// <summary>Backward-compatible overload used by older call sites.</summary>
        public void NotifyRemotePlayerHitByEnemy(string playerName, float damageAmount)
        {
            NotifyRemotePlayerHitByEnemy(playerName, damageAmount, null, default);
        }

        public void ReceiveEnemyPlayerHit(string senderName, string receiverName, float damageAmount, int enemyNetId, byte damageType, byte damageElement, float force, uint attackInstanceId, Vector2 direction, EnemyHitFlags hitFlags, int sceneHash, uint hostTerm)
        {
            if (receiverName != Main.Multiplayer.PlayerName)
                return;
            if (!AcceptAuthority(senderName, sceneHash, hostTerm, 0))
                return;
            if (Core.Logic.Penitent == null || Core.Logic.Penitent.Dead)
                return;
            if (damageAmount <= 0f)
                return;

            string dedupKey = $"eh|{enemyNetId}|{attackInstanceId}|{receiverName}";
            if (!TryClaimDedup(dedupKey))
                return;

            GameObject attacker = FindEnemyGameObjectByNetId(enemyNetId)
                ?? FindNearestSyncedEnemyGameObject();
            if (attacker == null)
            {
                ModLog.Warn($"[EnemySync] Drop enemy→player hit — no puppet for enemy={enemyNetId}");
                return;
            }

            var hit = BuildHit(attacker, damageAmount,
                (DamageArea.DamageType)damageType,
                (DamageArea.DamageElement)damageElement,
                force > 0f ? force : 1f,
                hitFlags);

            Penitent penitent = Core.Logic.Penitent;
            bool onParryChance = penitent.Parry != null && penitent.Parry.IsOnParryChance;
            ModLog.Info($"[EnemySync] Applying enemy hit ({damageAmount:0.#}) enemy={enemyNetId} flags={hitFlags} " +
                        $"from host {senderName} onParryChance={onParryChance} life={penitent.CurrentLife:0.#}");
            penitent.Damage(hit);
        }

        // --- Player hits enemy ---

        public bool TryInterceptDamage(Enemy enemy, Hit hit)
        {
            if (_applyingRemoteDamage || enemy == null)
                return false;
            if (!IsSyncableEnemy(enemy))
                return false;
            if (!Main.Multiplayer.NetworkManager.IsConnected)
                return false;
            if (_isSceneHost)
                return false;
            if (hit.DamageAmount <= 0f)
                return false;
            if (!IsLocalPlayerAttack(hit))
            {
                ModLog.Info($"[EnemySync] Skip intercept — not local player attack on {enemy.Id} " +
                            $"attacker={(hit.AttackingEntity != null ? hit.AttackingEntity.name : "null")}");
                return false;
            }

            int netId = GetTrackedNetId(enemy) ?? ComputeStableNetId(enemy);
            ushort gen = 1;
            if (_enemies.TryGetValue(netId, out SyncedEnemy synced) && synced.IsValid)
                gen = synced.Generation;

            uint attackId = NextLocalAttackId();
            EnemyHitFlags flags = HitFlagsFromHit(hit);

            ModLog.Info($"[EnemySync] Intercept local hit → host id={netId} dmg={hit.DamageAmount:0.#} attack={attackId}");
            Main.Multiplayer.NetworkManager.SendEnemyDamage(
                netId, hit.DamageAmount, enemy.transform.position, enemy.Id ?? string.Empty,
                (byte)hit.DamageType, (byte)hit.DamageElement, hit.Force > 0f ? hit.Force : 1f,
                attackId, flags, _hostTerm, gen, CurrentSceneHash());
            return true;
        }

        /// <summary>
        /// Non-host local FX: fire EnemyDamageArea.OnDamaged and OnDamagedGlobal so
        /// PenitentSword spawns sparks/blood/shake/fervour. Damage itself is blocked.
        /// </summary>
        public void PlayLocalHitPresentation(Enemy enemy, Hit hit)
        {
            if (enemy == null)
                return;

            try
            {
                EnemyDamageArea area = enemy.GetComponentInChildren<EnemyDamageArea>()
                    ?? enemy.EntityDamageArea as EnemyDamageArea;
                if (area != null)
                {
                    InvokeDamageEvent(EnemyDamagedEventField, area, enemy.gameObject, hit);
                    // PenitentSword subscribes to OnDamagedGlobal — required for blood/sparks
                    InvokeDamageEvent(EnemyDamagedGlobalEventField, area, enemy.gameObject, hit);
                }
            }
            catch (Exception ex)
            {
                ModLog.Warn($"[EnemySync] Local hit FX invoke failed: {ex.Message}");
            }

            if (!string.IsNullOrEmpty(hit.HitSoundId) && Core.Audio != null && enemy.transform != null)
            {
                try { Core.Audio.EventOneShotPanned(hit.HitSoundId, enemy.transform.position); }
                catch { /* audio optional */ }
            }
        }

        private static void InvokeDamageEvent(FieldInfo field, EnemyDamageArea area, GameObject go, Hit hit)
        {
            if (field == null || area == null)
                return;
            object evt = field.GetValue(area);
            if (evt is MulticastDelegate del && del != null)
                del.DynamicInvoke(go, hit);
        }

        public void ReceiveDamage(int netId, float amount, string attackerName, Vector2 hitPos, string enemyTypeId, byte damageType, byte damageElement, float force, uint attackInstanceId, EnemyHitFlags hitFlags, int sceneHash, uint hostTerm, ushort generation)
        {
            if (!_isSceneHost)
                return;
            if (!AcceptScene(sceneHash))
                return;

            string dedupKey = $"pd|{attackerName}|{attackInstanceId}|{netId}|{generation}";
            if (!TryClaimDedup(dedupKey))
                return;

            SyncedEnemy synced = ResolveDamageTarget(netId, hitPos, enemyTypeId, attackerName);
            if (synced == null || !synced.IsValid)
            {
                ModLog.Warn($"[EnemySync] Damage miss id={netId} type={enemyTypeId} pos={hitPos} from {attackerName}");
                if (_damageMissResyncCooldown <= 0f)
                    ResyncToRequester(attackerName);
                return;
            }
            if (synced.Enemy.Dead || synced.VisuallyDead)
                return;

            GameObject attackerGo = ResolveAttackerGameObject(attackerName) ?? synced.Enemy.gameObject;
            Hit hit = BuildHit(attackerGo, amount,
                (DamageArea.DamageType)damageType,
                (DamageArea.DamageElement)damageElement,
                force > 0f ? force : 1f,
                hitFlags);

            _applyingRemoteDamage = true;
            try
            {
                ApplyHitToEnemy(synced.Enemy, hit);
            }
            finally
            {
                _applyingRemoteDamage = false;
            }

            BroadcastEnemyAfterHit(synced);
        }

        public static bool IsLocalPlayerAttack(Hit hit)
        {
            if (hit.AttackingEntity == null)
                return false;
            if (hit.AttackingEntity.GetComponentInParent<Penitent>() != null)
                return true;
            // Local player projectiles / sword children typically parent under Penitent
            if (Core.Logic.Penitent != null
                && hit.AttackingEntity.transform.root == Core.Logic.Penitent.transform.root)
                return true;
            // Exclude remote avatars
            if (hit.AttackingEntity.GetComponentInParent<OtherPlayerScript>() != null)
                return false;
            return false;
        }

        public static EnemyHitFlags HitFlagsFromHit(Hit hit)
        {
            EnemyHitFlags flags = EnemyHitFlags.None;
            if (hit.Unparriable) flags |= EnemyHitFlags.Unparriable;
            if (hit.Unblockable) flags |= EnemyHitFlags.Unblockable;
            if (hit.Unnavoidable) flags |= EnemyHitFlags.Unnavoidable;
            if (hit.ThrowbackDirByOwnerPosition) flags |= EnemyHitFlags.ThrowbackByOwner;
            if (hit.forceGuardslide) flags |= EnemyHitFlags.ForceGuardslide;
            if (hit.CheckOrientationsForGuardslide) flags |= EnemyHitFlags.CheckOrientationsForGuardslide;
            return flags;
        }

        public static Hit BuildHit(GameObject attacker, float amount, DamageArea.DamageType damageType, DamageArea.DamageElement damageElement, float force, EnemyHitFlags flags)
        {
            return new Hit
            {
                AttackingEntity = attacker,
                DamageAmount = amount,
                DamageType = damageType,
                DamageElement = damageElement,
                Force = force > 0f ? force : 1f,
                ThrowbackDirByOwnerPosition = (flags & EnemyHitFlags.ThrowbackByOwner) != 0,
                Unparriable = (flags & EnemyHitFlags.Unparriable) != 0,
                Unblockable = (flags & EnemyHitFlags.Unblockable) != 0,
                Unnavoidable = (flags & EnemyHitFlags.Unnavoidable) != 0,
                forceGuardslide = (flags & EnemyHitFlags.ForceGuardslide) != 0,
                CheckOrientationsForGuardslide = (flags & EnemyHitFlags.CheckOrientationsForGuardslide) != 0,
            };
        }

        /// <summary>
        /// Prefer the per-class Damage(Hit) so death/impact presentation runs
        /// (Flagellant.Damage → AnimatorInyector.Death, blood, etc.).
        /// </summary>
        public static void ApplyHitToEnemy(Enemy enemy, Hit hit)
        {
            if (enemy == null)
                return;
            if (enemy is IDamageable damageable)
            {
                damageable.Damage(hit);
                return;
            }
            DamageArea area = enemy.EntityDamageArea;
            if (area != null)
            {
                area.TakeDamage(hit, force: false);
                return;
            }
            enemy.Damage(hit.DamageAmount, string.Empty);
        }

        public void NotifyLocalParry(Hit hit)
        {
            if (_isSceneHost || hit.AttackingEntity == null)
                return;
            Enemy enemy = hit.AttackingEntity.GetComponentInParent<Enemy>()
                ?? hit.AttackingEntity.GetComponent<Enemy>();
            if (enemy == null || !IsSyncableEnemy(enemy))
                return;
            int? netId = GetTrackedNetId(enemy);
            if (!netId.HasValue)
                return;

            ModLog.Info($"[EnemySync] Local parry on puppet {netId.Value} → host");
            Main.Multiplayer.NetworkManager.SendEnemyParried(netId.Value, _hostTerm, CurrentSceneHash());
        }

        public void ReceiveEnemyParried(string senderName, int netId, int sceneHash, uint hostTerm)
        {
            if (!_isSceneHost)
                return;
            if (!AcceptScene(sceneHash))
                return;
            if (hostTerm != 0 && _hostTerm != 0 && hostTerm < _hostTerm)
                return;

            if (!_enemies.TryGetValue(netId, out SyncedEnemy synced) || !synced.IsValid)
            {
                ModLog.Warn($"[EnemySync] Parry miss id={netId} from {senderName}");
                return;
            }
            if (synced.Enemy.Dead || synced.VisuallyDead)
                return;

            ModLog.Info($"[EnemySync] Apply remote parry from {senderName} on {netId}");
            try { synced.Enemy.Parry(); }
            catch (Exception ex) { ModLog.Warn($"[EnemySync] Parry() failed: {ex.Message}"); }

            BroadcastEnemyAfterHit(synced);
        }

        // --- Snapshots / state / death ---

        public void ReceiveSnapshot(string senderName, int netId, string enemyTypeId, Vector2 position, float life, bool alive, bool facingRight, bool attacking, bool parryable, bool despawned, bool executable, int animHash, float animTime, float hostTime, int spawnKey, int sceneHash, uint hostTerm, ushort generation, uint sequence)
        {
            if (_isSceneHost)
                return;
            if (!AcceptAuthority(senderName, sceneHash, hostTerm, sequence))
                return;

            if (!alive || life <= 0.01f)
            {
                ApplyDeathToLocal(netId, position, enemyTypeId, generation, sequence, animHash, animTime, despawned, spawnKey);
                return;
            }

            SyncedEnemy synced = BindRemoteEnemy(netId, enemyTypeId, position, generation, spawnKey);
            if (synced == null)
            {
                ModLog.Warn($"[EnemySync] Snapshot miss {netId}/{enemyTypeId} @ {position}");
                RequestSyncFromHost();
                return;
            }

            ApplyRemoteState(synced, position, life, true, facingRight, attacking, parryable, despawned, executable, animHash, animTime, hostTime, spawnKey, generation, sequence, isInitial: synced.LastSequence == 0);
            _pendingDeaths.Remove(netId);
        }

        public void ReceiveState(string senderName, int netId, Vector2 position, float life, bool alive, bool facingRight, bool attacking, bool parryable, bool despawned, bool executable, int animHash, float animTime, float hostTime, int spawnKey, int sceneHash, uint hostTerm, ushort generation, uint sequence)
        {
            if (_isSceneHost)
                return;
            if (!AcceptAuthority(senderName, sceneHash, hostTerm, sequence))
                return;

            SyncedEnemy synced = BindRemoteEnemy(netId, null, position, generation, spawnKey);
            if (synced == null)
                return;
            ApplyRemoteState(synced, position, life, alive, facingRight, attacking, parryable, despawned, executable, animHash, animTime, hostTime, spawnKey, generation, sequence, isInitial: false);
        }

        public void ReceiveDeath(string senderName, int netId, Vector2 deathPos, string enemyTypeId, int spawnKey, int sceneHash, uint hostTerm, ushort generation, uint sequence)
        {
            if (!AcceptScene(sceneHash))
                return;

            // Newly elected host may receive replayed deaths from the server — apply Kill if still alive
            if (_isSceneHost)
            {
                ApplyHostDeathFromRelay(netId, deathPos, enemyTypeId, spawnKey, generation, sequence);
                return;
            }

            if (!AcceptAuthority(senderName, sceneHash, hostTerm, sequence))
                return;

            if (ApplyDeathToLocal(netId, deathPos, enemyTypeId, generation, sequence, animHash: 0, animTime: 0f, despawned: false, spawnKey: spawnKey))
                return;

            _pendingDeaths[netId] = new PendingDeath
            {
                SpawnKey = spawnKey,
                TypeId = enemyTypeId ?? string.Empty,
                Position = deathPos,
                Generation = generation,
                Sequence = sequence
            };
            RequestSyncFromHost();
        }

        /// <summary>
        /// Host-side application of a death packet (server replay after host migration).
        /// </summary>
        private void ApplyHostDeathFromRelay(int netId, Vector2 deathPos, string enemyTypeId, int spawnKey, ushort generation, uint sequence)
        {
            SyncedEnemy synced = null;
            if (netId != 0 && _enemies.TryGetValue(netId, out synced) && synced.IsValid)
            {
                // ok
            }
            else if (spawnKey != 0)
            {
                Enemy byKey = FindUntrackedBySpawnKey(spawnKey) ?? FindEnemyBySpawnKeyAny(spawnKey);
                if (byKey != null)
                    synced = RegisterEnemy(byKey, netId != 0 ? netId : AssignHostNetId(byKey));
            }
            if (synced == null || !synced.IsValid)
            {
                Enemy near = FindNearestLivingEnemy(deathPos, 24f, enemyTypeId);
                if (near != null)
                    synced = RegisterEnemy(near, netId != 0 ? netId : AssignHostNetId(near));
            }

            _tombstones[netId != 0 ? netId : (synced?.NetId ?? 0)] = new Tombstone
            {
                SpawnKey = spawnKey != 0 ? spawnKey : (synced?.SpawnKey ?? 0),
                TypeId = enemyTypeId ?? synced?.EnemyTypeId ?? string.Empty,
                Position = deathPos,
                Generation = generation == 0 ? (ushort)1 : generation,
                Sequence = sequence
            };

            if (synced == null || !synced.IsValid)
                return;
            if (synced.Enemy.Dead || synced.VisuallyDead)
            {
                ForceVisualKill(synced);
                synced.HardHideBody();
                return;
            }

            ModLog.Info($"[EnemySync] Host applying replayed death {synced.NetId} spawnKey={synced.SpawnKey}");
            _applyingRemoteDamage = true;
            try
            {
                synced.Enemy.Kill();
            }
            catch (Exception ex)
            {
                ModLog.Warn($"[EnemySync] Host Kill() failed: {ex.Message}");
                ForceVisualKill(synced);
            }
            finally
            {
                _applyingRemoteDamage = false;
            }
            ForceVisualKill(synced);
            synced.HardHideBody();
        }

        private bool ApplyDeathToLocal(int netId, Vector2 deathPos, string enemyTypeId, ushort generation, uint sequence, int animHash, float animTime, bool despawned, int spawnKey = 0)
        {
            SyncedEnemy synced = null;
            if (_enemies.TryGetValue(netId, out synced) && synced.IsValid)
            {
                // ok
            }
            else
            {
                synced = BindRemoteEnemy(netId, enemyTypeId, deathPos, generation, spawnKey);
            }

            if (synced == null || !synced.IsValid)
            {
                _tombstones[netId] = new Tombstone
                {
                    SpawnKey = spawnKey,
                    TypeId = enemyTypeId ?? string.Empty,
                    Position = deathPos,
                    Generation = generation,
                    Sequence = sequence
                };
                return false;
            }

            if (synced.LastSequence > sequence && synced.VisuallyDead && synced.BodyHidden)
                return true;

            ForceVisualKill(synced);
            if (animHash != 0)
            {
                synced.ApplyAnim(animHash, animTime, allowWhileDead: true);
                ModLog.Info($"[EnemySync] Death anim hash={animHash} on replica {synced.NetId}");
            }
            if (despawned)
                synced.HardHideBody();

            synced.LastSequence = sequence;
            synced.Generation = generation;
            if (spawnKey != 0)
                synced.SpawnKey = spawnKey;
            _tombstones[netId] = new Tombstone
            {
                SpawnKey = synced.SpawnKey,
                TypeId = synced.EnemyTypeId,
                Position = deathPos,
                Generation = generation,
                Sequence = sequence
            };
            _pendingDeaths.Remove(netId);
            return true;
        }

        private void ForceVisualKill(SyncedEnemy synced)
        {
            if (synced == null || !synced.IsValid)
                return;
            try
            {
                synced.DestroyLocalExecutionPrompt();
                if (synced.ForceVisualDeath())
                    ModLog.Info($"[EnemySync] Applied visual death {synced.NetId} ({synced.EnemyTypeId}) gen={synced.Generation}");
            }
            catch (Exception ex)
            {
                // Must never abort Update/Scan — a thrown death apply left replicas as ghost attackers
                ModLog.Warn($"[EnemySync] ForceVisualKill failed {synced.NetId}: {ex.Message}");
                try { synced.HardHideBody(); } catch { /* last resort */ }
            }
        }

        private void AnnounceDeath(SyncedEnemy synced)
        {
            synced.LastSentAlive = false;
            synced.BeginDeathStream();
            Vector2 deathPos = synced.LastSentPosition.sqrMagnitude > 0.0001f
                ? synced.LastSentPosition
                : (Vector2)synced.Enemy.transform.position;
            uint seq = NextSequence();
            synced.LastSequence = seq;
            int animHash = synced.ReadAnimHash();
            float animTime = synced.ReadAnimTime();
            synced.LastSentAnimHash = animHash;
            synced.LastSentAnimTime = animTime;
            ModLog.Info($"[EnemySync] Death {synced.NetId} ({synced.EnemyTypeId}) @ {deathPos} anim={animHash}");
            Main.Multiplayer.NetworkManager.SendEnemyDeath(
                synced.NetId, deathPos, synced.EnemyTypeId, synced.SpawnKey, _hostTerm, synced.Generation, seq, CurrentSceneHash());
            // Also push an immediate dead state with the real death clip hash
            uint stateSeq = NextSequence();
            synced.LastSequence = stateSeq;
            Main.Multiplayer.NetworkManager.SendEnemyState(
                synced.NetId, deathPos, 0f, false, synced.LastSentFacingRight, false, false, false,
                synced.Executable || synced.LastSentExecutable,
                animHash, animTime, Time.time, synced.SpawnKey,
                _hostTerm, synced.Generation, stateSeq, CurrentSceneHash());
            synced.Executable = false;
            synced.LastSentExecutable = false;
            _tombstones[synced.NetId] = new Tombstone
            {
                SpawnKey = synced.SpawnKey,
                TypeId = synced.EnemyTypeId,
                Position = deathPos,
                Generation = synced.Generation,
                Sequence = seq
            };
        }

        private void ApplyRemoteState(SyncedEnemy synced, Vector2 position, float life, bool alive, bool facingRight, bool attacking, bool parryable, bool despawned, bool executable, int animHash, float animTime, float hostTime, int spawnKey, ushort generation, uint sequence, bool isInitial)
        {
            if (!synced.IsValid)
                return;

            if (spawnKey != 0)
                synced.SpawnKey = spawnKey;

            if (synced.VisuallyDead)
            {
                // Newer living generation replaces corpse
                if (alive && life > 0.01f && generation > synced.Generation)
                {
                    synced.Generation = generation;
                    synced.Bind(synced.Enemy);
                }
                else
                {
                    // Keep applying death anim / despawn while corpse is visible
                    if (despawned)
                    {
                        synced.HardHideBody();
                        synced.LastSequence = sequence;
                        return;
                    }
                    if (animHash != 0)
                        synced.ApplyAnim(animHash, animTime, allowWhileDead: true);
                    synced.LastSequence = sequence;
                    return;
                }
            }

            if (sequence != 0 && synced.LastSequence != 0 && sequence < synced.LastSequence)
                return;

            bool shouldBeDead = !alive || life <= 0.01f;
            if (shouldBeDead)
            {
                ForceVisualKill(synced);
                if (animHash != 0)
                {
                    synced.ApplyAnim(animHash, animTime, allowWhileDead: true);
                    ModLog.Info($"[EnemySync] Death anim hash={animHash} on replica {synced.NetId}");
                }
                if (despawned)
                    synced.HardHideBody();
                synced.LastSequence = sequence;
                synced.Generation = generation;
                return;
            }

            float previousLife = synced.LastSentLife;
            bool lifeDropped = !isInitial && previousLife > 0.01f && life < previousLife - 0.1f;

            synced.SetPuppet(true);
            synced.PushRemotePose(hostTime, position, facingRight);
            synced.SetParryable(parryable);

            if (Mathf.Abs(synced.Enemy.CurrentLife - life) > 0.1f)
                synced.Enemy.CurrentLife = life;

            if (lifeDropped)
                synced.ApplyVisualHitFlash();

            synced.ApplyAnim(animHash, animTime, attacking: attacking);

            // Executable rising edge → spawn the local execution prompt on the puppet
            bool wasExecutable = synced.Executable;
            synced.Executable = executable;
            synced.LastSentExecutable = executable;
            if (executable && !wasExecutable)
                SpawnLocalExecutionPrompt(synced);
            else if (!executable && (wasExecutable || synced.LocalPromptSpawned))
                synced.DestroyLocalExecutionPrompt();
            synced.LastSentPosition = position;
            synced.LastSentLife = life;
            synced.LastSentAlive = true;
            synced.LastSentFacingRight = facingRight;
            synced.LastSentAnimHash = animHash;
            synced.LastSentAnimTime = animTime;
            synced.LastSentAttacking = attacking;
            synced.LastSentParryable = parryable;
            synced.LastSentDespawned = false;
            synced.LastSequence = sequence;
            synced.Generation = generation;
        }

        public void ReceiveSyncRequest(string requesterName)
        {
            if (!_isSceneHost)
                return;
            ModLog.Info($"[EnemySync] Sync request from {requesterName}");
            ScanAndRegisterEnemies(forceSnapshot: false);
            SendAllSnapshots();
            // Also send tombstones
            foreach (var kv in _tombstones)
            {
                Main.Multiplayer.NetworkManager.SendEnemyDeath(
                    kv.Key, kv.Value.Position, kv.Value.TypeId, kv.Value.SpawnKey, _hostTerm, kv.Value.Generation, kv.Value.Sequence, CurrentSceneHash());
            }
            SendSyncDone();
        }

        /// <summary>Tells replicas the host's snapshot burst is complete so they can sweep unbound orphans.</summary>
        private void SendSyncDone()
        {
            int live = 0;
            foreach (var synced in UniqueEnemies())
            {
                if (synced.IsValid && !synced.Enemy.Dead && !synced.VisuallyDead)
                    live++;
            }
            Main.Multiplayer.NetworkManager.SendEnemySyncDone(live, _hostTerm, CurrentSceneHash());
        }

        /// <summary>Rate-limited full resync (snapshots + sync-done) after a host-side damage miss.</summary>
        private void ResyncToRequester(string requesterName)
        {
            if (!_isSceneHost || _damageMissResyncCooldown > 0f)
                return;
            _damageMissResyncCooldown = DamageMissResyncSeconds;
            ModLog.Info($"[EnemySync] Damage-miss resync for {requesterName}");
            SendAllSnapshots();
            SendSyncDone();
        }

        public void ReceiveEnemySyncDone(string senderName, int liveCount, int sceneHash, uint hostTerm)
        {
            if (_isSceneHost)
                return;
            if (!AcceptAuthority(senderName, sceneHash, hostTerm, 0))
                return;
            ModLog.Info($"[EnemySync] SyncDone from {senderName}: hostLive={liveCount} localTracked={_enemies.Count}");
            SweepOrphans();
        }

        // --- Orphans (local living enemies the host never reported) ---

        private void SweepOrphans()
        {
            if (_isSceneHost)
                return;

            Enemy[] found = UnityEngine.Object.FindObjectsOfType<Enemy>();
            int swept = 0;
            foreach (Enemy enemy in found)
            {
                if (!IsSyncableEnemy(enemy) || enemy.Dead)
                    continue;
                if (GetTrackedNetId(enemy).HasValue)
                    continue;
                int instanceId = enemy.GetInstanceID();
                if (_orphans.ContainsKey(instanceId))
                    continue;

                EnemyPristineRegistry.CaptureIfNeeded(enemy);
                var temp = new SyncedEnemy(0, enemy.Id ?? string.Empty, enemy);
                temp.SoftHide();
                _orphans[instanceId] = temp;
                swept++;
                ModLog.Info($"[EnemySync] Orphan soft-hidden {enemy.Id} @ {enemy.transform.position}");
            }
            if (swept > 0)
                ModLog.Info($"[EnemySync] SweepOrphans hid {swept} (total orphans={_orphans.Count})");
        }

        private void ReleaseOrphan(Enemy enemy)
        {
            if (enemy == null)
                return;
            int instanceId = enemy.GetInstanceID();
            if (_orphans.TryGetValue(instanceId, out SyncedEnemy orphan))
            {
                _orphans.Remove(instanceId);
                if (orphan != null && orphan.SoftHidden)
                    orphan.SoftUnhide();
                ModLog.Info($"[EnemySync] Orphan released {enemy.Id}");
            }
        }

        private void ReleaseAllOrphans()
        {
            foreach (var orphan in _orphans.Values)
            {
                if (orphan != null && orphan.SoftHidden)
                    orphan.SoftUnhide();
            }
            _orphans.Clear();
        }

        /// <summary>
        /// On host promotion: re-apply every known death to local enemies so corpses stay gone.
        /// </summary>
        private void ApplyTombstonesToLocal()
        {
            if (_tombstones.Count == 0)
                return;

            int applied = 0;
            foreach (var kv in _tombstones)
            {
                Tombstone tomb = kv.Value;
                SyncedEnemy synced = null;
                if (kv.Key != 0 && _enemies.TryGetValue(kv.Key, out synced) && synced.IsValid)
                {
                    // matched by netId
                }
                else
                {
                    Enemy byKey = tomb.SpawnKey != 0
                        ? (FindUntrackedBySpawnKey(tomb.SpawnKey) ?? FindEnemyBySpawnKeyAny(tomb.SpawnKey))
                        : null;
                    if (byKey == null)
                        byKey = FindNearestLivingEnemy(tomb.Position, 24f, tomb.TypeId);
                    if (byKey == null)
                        continue;
                    int netId = kv.Key != 0 ? kv.Key : (GetTrackedNetId(byKey) ?? AssignHostNetId(byKey));
                    synced = RegisterEnemy(byKey, netId);
                }

                if (synced == null || !synced.IsValid)
                    continue;

                ForceVisualKill(synced);
                synced.HardHideBody();
                applied++;
            }
            ModLog.Info($"[EnemySync] ApplyTombstonesToLocal applied={applied}/{_tombstones.Count}");
        }

        /// <summary>Unhide orphans that are not covered by a tombstone; keep tombstoned ones hidden.</summary>
        private void ReleaseOrphansExceptTombstones()
        {
            if (_orphans.Count == 0)
                return;

            var keepHidden = new List<int>();
            var release = new List<int>();
            foreach (var kv in _orphans)
            {
                SyncedEnemy orphan = kv.Value;
                if (orphan == null || !orphan.IsValid)
                {
                    release.Add(kv.Key);
                    continue;
                }
                int spawnKey = orphan.SpawnKey != 0 ? orphan.SpawnKey : ComputeStableNetId(orphan.Enemy);
                if (IsTombstonedSpawnKey(spawnKey) || IsTombstonedEnemy(orphan.Enemy))
                {
                    ForceVisualKill(orphan);
                    orphan.HardHideBody();
                    keepHidden.Add(kv.Key);
                }
                else
                {
                    release.Add(kv.Key);
                }
            }

            foreach (int id in release)
            {
                if (_orphans.TryGetValue(id, out SyncedEnemy orphan) && orphan != null && orphan.SoftHidden)
                    orphan.SoftUnhide();
                _orphans.Remove(id);
            }
            foreach (int id in keepHidden)
                _orphans.Remove(id);

            ModLog.Info($"[EnemySync] ReleaseOrphansExceptTombstones released={release.Count} keptDead={keepHidden.Count}");
        }

        /// <summary>Restore AI/colliders only for living, non-tombstoned enemies.</summary>
        private void RestorePristineExceptTombstones()
        {
            Enemy[] found = UnityEngine.Object.FindObjectsOfType<Enemy>();
            for (int i = 0; i < found.Length; i++)
            {
                Enemy enemy = found[i];
                if (enemy == null || !IsSyncableEnemy(enemy))
                    continue;
                if (enemy.Dead)
                    continue;
                int spawnKey = ComputeStableNetId(enemy);
                if (IsTombstonedSpawnKey(spawnKey) || IsTombstonedEnemy(enemy))
                    continue;
                if (GetTrackedNetId(enemy) is int netId
                    && _enemies.TryGetValue(netId, out SyncedEnemy synced)
                    && (synced.VisuallyDead || synced.BodyHidden))
                    continue;
                EnemyPristineRegistry.Restore(enemy);
            }
        }

        private bool IsTombstonedSpawnKey(int spawnKey)
        {
            if (spawnKey == 0)
                return false;
            foreach (var kv in _tombstones)
            {
                if (kv.Value.SpawnKey == spawnKey || kv.Key == spawnKey)
                    return true;
            }
            return false;
        }

        private bool IsTombstonedEnemy(Enemy enemy)
        {
            if (enemy == null)
                return false;
            int spawnKey = ComputeStableNetId(enemy);
            if (IsTombstonedSpawnKey(spawnKey))
                return true;
            int? tracked = GetTrackedNetId(enemy);
            return tracked.HasValue && _tombstones.ContainsKey(tracked.Value);
        }

        private int? FindTombstoneNetId(int spawnKey)
        {
            if (spawnKey == 0)
                return null;
            if (_tombstones.ContainsKey(spawnKey))
                return spawnKey;
            foreach (var kv in _tombstones)
            {
                if (kv.Value.SpawnKey == spawnKey)
                    return kv.Key;
            }
            return null;
        }

        // --- Execution ---

        /// <summary>Spawns the local execution prompt on a puppet (host marked it executable).</summary>
        private void SpawnLocalExecutionPrompt(SyncedEnemy synced)
        {
            if (synced == null || synced.LocalPromptSpawned || !synced.IsValid || synced.Enemy == null)
                return;

            _allowLocalExecution = true;
            try
            {
                synced.Enemy.EnemyBehaviour?.Execution();
                synced.LocalPromptSpawned = true;
            }
            catch (Exception ex)
            {
                ModLog.Warn($"[EnemySync] Local Execution() failed on {synced.NetId}: {ex.Message}");
            }
            finally
            {
                _allowLocalExecution = false;
            }
        }

        /// <summary>Host hook: enemy entered an executable (stunned) state.</summary>
        public void MarkExecutable(Enemy enemy)
        {
            if (enemy == null || !IsSyncableEnemy(enemy))
                return;

            int? tracked = GetTrackedNetId(enemy);
            SyncedEnemy synced = null;
            if (tracked.HasValue)
                _enemies.TryGetValue(tracked.Value, out synced);
            if ((synced == null || !synced.IsValid) && _isSceneHost)
                synced = RegisterEnemy(enemy, tracked ?? AssignHostNetId(enemy));
            if (synced == null || !synced.IsValid)
                return;

            synced.Executable = true;
            synced.LastSentExecutable = true;
            if (_isSceneHost && Main.Multiplayer.NetworkManager.IsConnected)
                BroadcastEnemyAfterHit(synced);
        }

        /// <summary>Harmony hook: true = suppress the enemy's own Execution() on a replica.</summary>
        public bool ShouldBlockEnemyExecution(Enemy enemy)
        {
            return IsSyncableEnemy(enemy)
                && Main.Multiplayer.NetworkManager.IsConnected
                && !_isSceneHost
                && !_allowLocalExecution;
        }

        /// <summary>Non-host: local player used the execution prompt → ask host to execute.</summary>
        public void NotifyLocalExecution(Enemy enemy)
        {
            if (_isSceneHost || enemy == null || !IsSyncableEnemy(enemy))
                return;
            if (!Main.Multiplayer.NetworkManager.IsConnected)
                return;

            int netId = GetTrackedNetId(enemy) ?? ComputeStableNetId(enemy);
            ModLog.Info($"[EnemySync] Local execution on puppet {netId} → host");
            Main.Multiplayer.NetworkManager.SendEnemyExecuted(netId, _hostTerm, CurrentSceneHash());
        }

        /// <summary>
        /// Host pressed E on an execution prompt. Clear executable for replicas and ensure
        /// the next Dead tick announces death (Kill usually happens mid-coroutine).
        /// </summary>
        public void NotifyHostLocalExecution(Enemy enemy)
        {
            if (!_isSceneHost || enemy == null || !IsSyncableEnemy(enemy))
                return;

            int? tracked = GetTrackedNetId(enemy);
            SyncedEnemy synced = null;
            if (tracked.HasValue)
                _enemies.TryGetValue(tracked.Value, out synced);
            if (synced == null || !synced.IsValid)
                synced = RegisterEnemy(enemy, tracked ?? AssignHostNetId(enemy));
            if (synced == null || !synced.IsValid)
                return;

            synced.Executable = false;
            synced.LastSentExecutable = false;
            ModLog.Info($"[EnemySync] Host local execution on {synced.NetId}");

            // If Kill already applied, push death now; otherwise Update will AnnounceDeath
            if (enemy.Dead && synced.LastSentAlive)
                AnnounceDeath(synced);
            else if (Main.Multiplayer.NetworkManager.IsConnected)
                BroadcastEnemyAfterHit(synced);
        }

        public void ReceiveEnemyExecuted(string senderName, int netId, int sceneHash, uint hostTerm)
        {
            if (!_isSceneHost)
                return;
            if (!AcceptScene(sceneHash))
                return;
            if (hostTerm != 0 && _hostTerm != 0 && hostTerm < _hostTerm)
                return;

            if (!_enemies.TryGetValue(netId, out SyncedEnemy synced) || !synced.IsValid)
            {
                ModLog.Warn($"[EnemySync] Execution miss id={netId} from {senderName}");
                return;
            }
            if (synced.Enemy.Dead || synced.VisuallyDead)
                return;

            ModLog.Info($"[EnemySync] Remote execution from {senderName} on {netId}");
            synced.Executable = false;
            synced.LastSentExecutable = false;
            try
            {
                var exec = synced.Enemy.GetComponentInChildren<EntityExecution>(true);
                if (exec != null)
                    exec.DestroyExecution();
            }
            catch (Exception ex) { ModLog.Warn($"[EnemySync] DestroyExecution failed: {ex.Message}"); }

            _applyingRemoteDamage = true;
            try { synced.Enemy.Kill(); }
            catch (Exception ex) { ModLog.Warn($"[EnemySync] Kill() after execution failed: {ex.Message}"); }
            finally { _applyingRemoteDamage = false; }

            BroadcastEnemyAfterHit(synced);
        }

        /// <summary>Local player is playing an execution animation on an enemy → tell other players.</summary>
        public void NotifyLocalExecutionAnim(Enemy enemy, int stateHash, float normalizedTime)
        {
            if (enemy == null || !Main.Multiplayer.NetworkManager.IsConnected)
                return;
            int netId = GetTrackedNetId(enemy) ?? ComputeStableNetId(enemy);
            Main.Multiplayer.NetworkManager.SendPlayerExecutionAnim(netId, stateHash, normalizedTime, _hostTerm, CurrentSceneHash());
        }

        public void ReceivePlayerExecutionAnim(string senderName, int netId, int stateHash, float normalizedTime, int sceneHash, uint hostTerm)
        {
            if (!AcceptScene(sceneHash))
                return;
            if (senderName == Main.Multiplayer.PlayerName)
                return;

            OtherPlayerScript other = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(senderName);
            if (other == null)
                return;
            other.PlayExecutionAnimation(netId, stateHash, normalizedTime);
        }

        public void ForceRescan()
        {
            if (!Main.Multiplayer.CurrentlyInLevel || !Main.Multiplayer.NetworkManager.IsConnected)
                return;
            ScanAndRegisterEnemies(forceSnapshot: _isSceneHost);
            if (!_isSceneHost)
                SuppressUntrackedEnemyAi();
        }

        public void SendAllSnapshots()
        {
            if (!_isSceneHost)
                return;

            int sent = 0;
            int deadSent = 0;
            foreach (var synced in UniqueEnemies())
            {
                if (!synced.IsValid)
                    continue;

                bool alive = !synced.Enemy.Dead && !synced.VisuallyDead;
                Vector2 pos = alive
                    ? (Vector2)synced.Enemy.transform.position
                    : (synced.LastSentPosition.sqrMagnitude > 0.0001f
                        ? synced.LastSentPosition
                        : (Vector2)synced.Enemy.transform.position);
                float life = alive ? synced.Enemy.CurrentLife : 0f;
                bool facingRight = IsFacingRight(synced.Enemy);
                // Dead enemies still stream their death clip hash for replicas
                int animHash = synced.ReadAnimHash();
                float animTime = synced.ReadAnimTime();
                bool attacking = alive && synced.Enemy.IsAttacking;
                bool parryable = alive && synced.Enemy.IsParryable;
                bool despawned = !alive && (synced.DeathDespawnSent || synced.IsHostBodyGone());
                bool executable = alive && (synced.Executable || synced.LastSentExecutable);
                synced.LastSentPosition = pos;
                synced.LastSentLife = life;
                synced.LastSentAlive = alive;
                synced.LastSentFacingRight = facingRight;
                synced.LastSentAnimHash = animHash;
                synced.LastSentAnimTime = animTime;
                synced.LastSentAttacking = attacking;
                synced.LastSentParryable = parryable;
                synced.LastSentDespawned = despawned;
                uint seq = NextSequence();
                synced.LastSequence = seq;
                Main.Multiplayer.NetworkManager.SendEnemySnapshot(
                    synced.NetId, synced.EnemyTypeId, pos, life, alive, facingRight, attacking, parryable, despawned,
                    executable, animHash, animTime, Time.time, synced.SpawnKey,
                    _hostTerm, synced.Generation, seq, CurrentSceneHash());
                sent++;
                if (!alive) deadSent++;
            }

            foreach (var kv in _tombstones)
            {
                Main.Multiplayer.NetworkManager.SendEnemyDeath(
                    kv.Key, kv.Value.Position, kv.Value.TypeId, kv.Value.SpawnKey, _hostTerm, kv.Value.Generation, kv.Value.Sequence, CurrentSceneHash());
                deadSent++;
            }

            if (sent > 0)
                ModLog.Info($"[EnemySync] Snapshots x{sent} (dead={deadSent}, host={Main.Multiplayer.PlayerName})");
        }

        private void BroadcastEnemyAfterHit(SyncedEnemy synced)
        {
            Vector2 pos = synced.Enemy.transform.position;
            float life = synced.Enemy.CurrentLife;
            bool facingRight = IsFacingRight(synced.Enemy);
            bool alive = !synced.Enemy.Dead;
            synced.LastSentPosition = pos;
            synced.LastSentLife = life;
            synced.LastSentAlive = alive;
            synced.LastSentFacingRight = facingRight;
            synced.LastSentParryable = synced.Enemy.IsParryable;

            if (!alive)
                AnnounceDeath(synced);
            else
            {
                uint seq = NextSequence();
                synced.LastSequence = seq;
                Main.Multiplayer.NetworkManager.SendEnemyState(
                    synced.NetId, pos, life, true, facingRight, synced.Enemy.IsAttacking,
                    synced.Enemy.IsParryable, false,
                    synced.Executable || synced.LastSentExecutable,
                    synced.ReadAnimHash(), synced.ReadAnimTime(), Time.time, synced.SpawnKey,
                    _hostTerm, synced.Generation, seq, CurrentSceneHash());
            }
        }

        // --- Targeting ---

        private void RetargetEnemiesToNearestPlayer()
        {
            var candidates = CollectPlayerTargets();
            if (candidates.Count == 0)
                return;

            foreach (var synced in UniqueEnemies())
            {
                if (!synced.IsValid || synced.Enemy.Dead || synced.IsPuppet || synced.VisuallyDead)
                    continue;

                // Only retarget if already targeting a player (or null)
                if (synced.Enemy.Target != null && !IsPlayerTarget(synced.Enemy.Target))
                    continue;

                GameObject best = PickNearestTarget(synced.Enemy.transform.position, candidates, synced.Enemy.Target);
                if (best != null && synced.Enemy.Target != best)
                {
                    synced.Enemy.Target = best;
                    ModLog.Info($"[EnemySync] Retarget {synced.NetId} → {best.name}");
                }
            }
        }

        private static bool IsPlayerTarget(GameObject go)
        {
            if (go == null)
                return false;
            if (go.GetComponentInParent<Penitent>() != null)
                return true;
            if (go.GetComponentInParent<OtherPlayerScript>() != null)
                return true;
            return false;
        }

        private List<GameObject> CollectPlayerTargets()
        {
            var list = new List<GameObject>(4);
            if (Core.Logic.Penitent != null && !Core.Logic.Penitent.Dead)
                list.Add(Core.Logic.Penitent.gameObject);

            foreach (OtherPlayerScript other in Main.Multiplayer.OtherPlayerManager.AllActivePlayers)
            {
                if (other == null || !other.gameObject.activeInHierarchy || other.IsDead)
                    continue;
                list.Add(other.gameObject);
            }
            return list;
        }

        private GameObject PickNearestTarget(Vector2 from, List<GameObject> candidates, GameObject current)
        {
            GameObject best = null;
            float bestDist = float.MaxValue;
            foreach (GameObject go in candidates)
            {
                if (go == null)
                    continue;
                float d = Vector2.Distance(from, go.transform.position);
                if (current != null && go == current)
                    d -= _aggroStickyBonus;
                if (d < bestDist)
                {
                    bestDist = d;
                    best = go;
                }
            }
            return best;
        }

        private GameObject FindNearestSyncedEnemyGameObject()
        {
            if (Core.Logic.Penitent == null)
                return null;
            Vector2 from = Core.Logic.Penitent.transform.position;
            GameObject best = null;
            float bestDist = float.MaxValue;
            foreach (var synced in UniqueEnemies())
            {
                if (!synced.IsValid || synced.Enemy.Dead || synced.VisuallyDead)
                    continue;
                float d = Vector2.Distance(from, synced.Enemy.transform.position);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = synced.Enemy.gameObject;
                }
            }
            return best;
        }

        private GameObject FindEnemyGameObjectByNetId(int netId)
        {
            if (netId != 0 && _enemies.TryGetValue(netId, out SyncedEnemy synced) && synced.IsValid)
                return synced.Enemy.gameObject;
            return null;
        }

        // --- Registration / identity ---

        private void ScanAndRegisterEnemies(bool forceSnapshot)
        {
            Enemy[] found = UnityEngine.Object.FindObjectsOfType<Enemy>();
            foreach (Enemy enemy in found)
            {
                if (!IsSyncableEnemy(enemy))
                    continue;

                EnemyPristineRegistry.CaptureIfNeeded(enemy);

                // Tombstoned enemies stay dead — register as already dead, never restore AI
                if (IsTombstonedEnemy(enemy))
                {
                    int spawnKey = ComputeStableNetId(enemy);
                    int tombNetId = GetTrackedNetId(enemy) ?? FindTombstoneNetId(spawnKey) ?? spawnKey;
                    SyncedEnemy tombSynced = RegisterEnemy(enemy, tombNetId);
                    if (tombSynced != null && tombSynced.IsValid && !tombSynced.BodyHidden)
                    {
                        ForceVisualKill(tombSynced);
                        tombSynced.HardHideBody();
                        tombSynced.SetPuppet(!_isSceneHost);
                    }
                    continue;
                }

                if (!_isSceneHost)
                {
                    int? tracked = GetTrackedNetId(enemy);
                    if (tracked.HasValue && _enemies.TryGetValue(tracked.Value, out SyncedEnemy existing))
                    {
                        if (existing.Enemy != enemy)
                            existing.Bind(enemy);
                        existing.SetPuppet(true);
                    }
                    continue;
                }

                int netId = GetTrackedNetId(enemy) ?? AssignHostNetId(enemy);
                if (_enemies.TryGetValue(netId, out SyncedEnemy hostExisting))
                {
                    if (hostExisting.Enemy != enemy)
                        hostExisting.Bind(enemy);
                    hostExisting.SetPuppet(false);
                    continue;
                }

                RegisterEnemy(enemy, netId);
            }

            var stale = new List<int>();
            foreach (var kv in _enemies)
            {
                if (!kv.Value.IsValid)
                    stale.Add(kv.Key);
            }
            foreach (int id in stale)
                _enemies.Remove(id);

            if (_orphans.Count > 0)
            {
                var deadOrphans = new List<int>();
                foreach (var kv in _orphans)
                {
                    if (kv.Value == null || !kv.Value.IsValid)
                        deadOrphans.Add(kv.Key);
                }
                foreach (int id in deadOrphans)
                    _orphans.Remove(id);
            }

            if (!_isSceneHost)
            {
                SuppressUntrackedEnemyAi();
                ApplyPendingDeaths();
            }

            if (forceSnapshot && _isSceneHost)
                SendAllSnapshots();
        }

        private int AssignHostNetId(Enemy enemy)
        {
            // Deterministic ordinal within scene: type + spawn rounded + discovery ordinal
            int baseId = ComputeStableNetId(enemy);
            // Disambiguate collisions by bumping ordinal into high bits of hash mix
            int ordinal = _nextOrdinal++;
            unchecked
            {
                return StableHash($"{baseId}|ord|{ordinal}|{_currentScene}");
            }
        }

        private SyncedEnemy RegisterEnemy(Enemy enemy, int netId)
        {
            var orphanKeys = new List<int>();
            foreach (var kv in _enemies)
            {
                if (kv.Key != netId && kv.Value.IsValid && kv.Value.Enemy == enemy)
                    orphanKeys.Add(kv.Key);
            }
            foreach (int key in orphanKeys)
                _enemies.Remove(key);

            if (_enemies.TryGetValue(netId, out SyncedEnemy existing))
            {
                existing.Bind(enemy);
                existing.SpawnKey = ComputeStableNetId(enemy);
                existing.SetPuppet(!_isSceneHost);
                return existing;
            }

            var synced = new SyncedEnemy(netId, enemy.Id ?? string.Empty, enemy, generation: 1);
            synced.SpawnKey = ComputeStableNetId(enemy);
            synced.SetPuppet(!_isSceneHost);
            _enemies[netId] = synced;
            ModLog.Info($"[EnemySync] Register {netId} {synced.EnemyTypeId} puppet={synced.IsPuppet}");
            return synced;
        }

        private SyncedEnemy BindRemoteEnemy(int netId, string enemyTypeId, Vector2 position, ushort generation, int spawnKey = 0)
        {
            if (_enemies.TryGetValue(netId, out SyncedEnemy synced) && synced.IsValid)
            {
                if (spawnKey != 0)
                    synced.SpawnKey = spawnKey;

                if (synced.VisuallyDead || synced.Enemy.Dead)
                {
                    if (generation > synced.Generation)
                    {
                        // Try rematch living enemy for new generation (spawn key first)
                        Enemy rematch = spawnKey != 0 ? FindUntrackedBySpawnKey(spawnKey) : null;
                        if (rematch != null && rematch.Dead)
                            rematch = null;
                        if (rematch == null)
                            rematch = FindNearestUntrackedEnemy(position, 24f, enemyTypeId, allowDead: false);
                        if (rematch != null)
                        {
                            ReleaseOrphan(rematch);
                            synced.Generation = generation;
                            synced.Bind(rematch);
                            synced.SetPuppet(true);
                            return synced;
                        }
                    }
                    synced.SetPuppet(true);
                    return synced;
                }

                synced.SetPuppet(true);
                return synced;
            }

            if (_tombstones.TryGetValue(netId, out Tombstone tomb) && generation <= tomb.Generation)
            {
                // Keep dead — don't bind a living local to an older tombstone id
                return null;
            }

            // Prefer the stable spawn key before any position heuristic
            Enemy found = spawnKey != 0 ? FindUntrackedBySpawnKey(spawnKey) : null;
            if (found == null)
                found = FindEnemyByStableId(netId);
            if (found == null)
                found = FindNearestUntrackedEnemy(position, 24f, enemyTypeId, allowDead: true);
            if (found == null && !string.IsNullOrEmpty(enemyTypeId))
                found = FindNearestUntrackedEnemy(position, 40f, enemyTypeId, allowDead: true);
            if (found == null && !string.IsNullOrEmpty(enemyTypeId))
                found = FindSoleUntrackedOfType(enemyTypeId);
            if (found == null)
                return null;

            ModLog.Info($"[EnemySync] Bind {netId}/{enemyTypeId} → local {found.Id} @{found.transform.position} spawnKey={spawnKey}");
            // If this was a soft-hidden orphan, bring it back before binding
            ReleaseOrphan(found);
            SyncedEnemy created = RegisterEnemy(found, netId);
            if (spawnKey != 0)
                created.SpawnKey = spawnKey;
            created.Generation = generation == 0 ? (ushort)1 : generation;
            return created;
        }

        private SyncedEnemy ResolveDamageTarget(int netId, Vector2 hitPos, string enemyTypeId, string attackerName)
        {
            string aliasKey = AliasKey(attackerName, netId);
            if (_aliases.TryGetValue(aliasKey, out int canonical)
                && _enemies.TryGetValue(canonical, out SyncedEnemy aliased)
                && aliased.IsValid
                && !aliased.Enemy.Dead
                && !aliased.VisuallyDead)
            {
                return aliased;
            }

            if (netId != 0 && _enemies.TryGetValue(netId, out SyncedEnemy byId) && byId.IsValid)
            {
                bool living = !byId.Enemy.Dead && !byId.VisuallyDead;
                bool nearHit = hitPos.sqrMagnitude < 0.0001f
                    || Vector2.Distance(byId.Enemy.transform.position, hitPos) <= 8f;
                if (living && nearHit)
                {
                    if (!string.IsNullOrEmpty(attackerName))
                        _aliases[aliasKey] = byId.NetId;
                    return byId;
                }
            }

            Enemy found = null;
            if (!string.IsNullOrEmpty(enemyTypeId))
                found = FindNearestLivingEnemy(hitPos, 20f, enemyTypeId);
            if (found == null)
                return null;

            int? tracked = GetTrackedNetId(found);
            int canon = tracked ?? AssignHostNetId(found);
            SyncedEnemy synced = RegisterEnemy(found, canon);
            if (!string.IsNullOrEmpty(attackerName) && netId != 0)
                _aliases[aliasKey] = synced.NetId;
            return synced;
        }

        private static string AliasKey(string sender, int senderNetId)
            => (sender ?? "?") + "|" + senderNetId;

        private void ApplyAuthorityToAll()
        {
            foreach (var synced in UniqueEnemies())
            {
                if (!synced.IsValid)
                    continue;
                if (synced.VisuallyDead || synced.LastSentAlive == false || synced.Enemy.Dead)
                {
                    if (!_isSceneHost || synced.VisuallyDead)
                        ForceVisualKill(synced);
                    else
                        synced.SetPuppet(true);
                    continue;
                }
                synced.SetPuppet(!_isSceneHost);
            }
        }

        private void SuppressUntrackedEnemyAi()
        {
            if (_isSceneHost)
                return;
            Enemy[] found = UnityEngine.Object.FindObjectsOfType<Enemy>();
            foreach (Enemy enemy in found)
            {
                if (!IsSyncableEnemy(enemy) || enemy.Dead)
                    continue;
                if (GetTrackedNetId(enemy).HasValue)
                    continue;

                // Capture pristine state BEFORE any suppression so host promotion can restore it
                EnemyPristineRegistry.CaptureIfNeeded(enemy);

                var behaviour = enemy.EnemyBehaviour;
                if (behaviour != null)
                {
                    behaviour.StopBehaviour();
                    behaviour.StopMovement();
                    behaviour.enabled = false;
                }

                // Suppress outbound attack colliders on unbound enemies too
                var colliders = enemy.GetComponentsInChildren<Collider2D>(true);
                for (int i = 0; i < colliders.Length; i++)
                {
                    Collider2D col = colliders[i];
                    if (col == null)
                        continue;
                    if (col.GetComponentInParent<ContactDamage>() != null
                        || col.GetComponentInParent<AttackArea>() != null)
                        col.enabled = false;
                }

                if (enemy.Animator != null)
                    enemy.Animator.fireEvents = false;
            }
        }

        private void ApplyPendingDeaths()
        {
            if (_isSceneHost || _pendingDeaths.Count == 0)
                return;
            var ids = _pendingDeaths.Keys.ToList();
            foreach (int netId in ids)
            {
                PendingDeath pending = _pendingDeaths[netId];
                ApplyDeathToLocal(netId, pending.Position, pending.TypeId, pending.Generation, pending.Sequence, 0, 0f, false, pending.SpawnKey);
            }
        }

        private void TickDeferredDeathHides()
        {
            foreach (var synced in UniqueEnemies())
                synced?.TickDeferredHide();
        }

        private void RequestSyncFromHost()
        {
            if (_isSceneHost || _requestCooldown > 0f)
                return;
            _requestCooldown = 0.4f;
            Main.Multiplayer.NetworkManager.SendEnemySyncRequest();
        }

        // --- Lookups ---

        private Enemy FindSoleUntrackedOfType(string enemyTypeId)
        {
            Enemy sole = null;
            Enemy[] found = UnityEngine.Object.FindObjectsOfType<Enemy>();
            foreach (Enemy enemy in found)
            {
                if (!IsSyncableEnemy(enemy) || enemy.Dead)
                    continue;
                if (enemy.Id != enemyTypeId)
                    continue;
                if (GetTrackedNetId(enemy).HasValue)
                    continue;
                if (sole != null)
                    return null;
                sole = enemy;
            }
            return sole;
        }

        /// <summary>Untracked syncable enemy whose stable spawn hash equals <paramref name="spawnKey"/>.</summary>
        private Enemy FindUntrackedBySpawnKey(int spawnKey)
        {
            if (spawnKey == 0)
                return null;
            Enemy[] found = UnityEngine.Object.FindObjectsOfType<Enemy>();
            foreach (Enemy enemy in found)
            {
                if (!IsSyncableEnemy(enemy))
                    continue;
                if (GetTrackedNetId(enemy).HasValue)
                    continue;
                if (ComputeStableNetId(enemy) == spawnKey)
                    return enemy;
            }
            return null;
        }

        /// <summary>Any syncable enemy (tracked or not) matching spawnKey.</summary>
        private Enemy FindEnemyBySpawnKeyAny(int spawnKey)
        {
            if (spawnKey == 0)
                return null;
            foreach (var synced in UniqueEnemies())
            {
                if (synced.IsValid && (synced.SpawnKey == spawnKey || ComputeStableNetId(synced.Enemy) == spawnKey))
                    return synced.Enemy;
            }
            Enemy[] found = UnityEngine.Object.FindObjectsOfType<Enemy>();
            foreach (Enemy enemy in found)
            {
                if (!IsSyncableEnemy(enemy))
                    continue;
                if (ComputeStableNetId(enemy) == spawnKey)
                    return enemy;
            }
            return null;
        }

        private Enemy FindEnemyByStableId(int netId)
        {
            if (netId == 0)
                return null;
            Enemy[] found = UnityEngine.Object.FindObjectsOfType<Enemy>();
            foreach (Enemy enemy in found)
            {
                if (!IsSyncableEnemy(enemy))
                    continue;
                if (ComputeStableNetId(enemy) == netId)
                    return enemy;
            }
            return null;
        }

        private Enemy FindNearestUntrackedEnemy(Vector2 hintPos, float maxDist, string enemyTypeId, bool allowDead)
        {
            Enemy[] found = UnityEngine.Object.FindObjectsOfType<Enemy>();
            Enemy best = null;
            float bestDist = maxDist;
            foreach (Enemy enemy in found)
            {
                if (!IsSyncableEnemy(enemy))
                    continue;
                if (!allowDead && enemy.Dead)
                    continue;
                if (!string.IsNullOrEmpty(enemyTypeId) && enemy.Id != enemyTypeId)
                    continue;
                if (GetTrackedNetId(enemy).HasValue)
                    continue;

                float d = Vector2.Distance(enemy.transform.position, hintPos);
                var spawn = enemy.GetComponentInParent<EnemySpawnPoint>();
                if (spawn != null)
                {
                    float spawnDist = Vector2.Distance(spawn.Position, hintPos);
                    if (spawnDist < d)
                        d = spawnDist;
                }
                if (d <= bestDist)
                {
                    bestDist = d;
                    best = enemy;
                }
            }
            return best;
        }

        private Enemy FindNearestLivingEnemy(Vector2 hintPos, float maxDist, string enemyTypeId)
        {
            Enemy[] found = UnityEngine.Object.FindObjectsOfType<Enemy>();
            Enemy best = null;
            float bestDist = maxDist;
            bool hasHint = hintPos.sqrMagnitude > 0.0001f;
            foreach (Enemy enemy in found)
            {
                if (!IsSyncableEnemy(enemy) || enemy.Dead)
                    continue;
                if (!string.IsNullOrEmpty(enemyTypeId) && enemy.Id != enemyTypeId)
                    continue;
                int? tracked = GetTrackedNetId(enemy);
                if (tracked.HasValue
                    && _enemies.TryGetValue(tracked.Value, out SyncedEnemy synced)
                    && synced.VisuallyDead)
                    continue;

                float d = hasHint ? Vector2.Distance(enemy.transform.position, hintPos) : 0f;
                if (d <= bestDist)
                {
                    bestDist = d;
                    best = enemy;
                }
            }
            return best;
        }

        private GameObject ResolveAttackerGameObject(string attackerName)
        {
            if (!string.IsNullOrEmpty(attackerName))
            {
                OtherPlayerScript other = Main.Multiplayer.OtherPlayerManager.FindActivePlayer(attackerName);
                if (other != null)
                    return other.gameObject;
            }
            return null; // never substitute local Penitent for remote attacker
        }

        private int? GetTrackedNetId(Enemy enemy)
        {
            foreach (var kv in _enemies)
            {
                if (kv.Value.IsValid && kv.Value.Enemy == enemy)
                    return kv.Value.NetId;
            }
            return null;
        }

        private IEnumerable<SyncedEnemy> UniqueEnemies()
            => _enemies.Values.Distinct();

        // --- Authority helpers ---

        private bool AcceptScene(int sceneHash)
        {
            if (sceneHash == 0)
                return true;
            return sceneHash == CurrentSceneHash();
        }

        private bool AcceptAuthority(string senderName, int sceneHash, uint hostTerm, uint sequence)
        {
            if (!AcceptScene(sceneHash))
                return false;
            if (!string.IsNullOrEmpty(_sceneHostName) && senderName != _sceneHostName)
            {
                ModLog.Warn($"[EnemySync] Reject packet from '{senderName}' (host={_sceneHostName})");
                return false;
            }
            if (_hostTerm != 0 && hostTerm != 0 && hostTerm < _hostTerm)
                return false;
            if (hostTerm > _hostTerm)
                _hostTerm = hostTerm;
            return true;
        }

        private int CurrentSceneHash() => EnemySyncCodec.SceneHash(_currentScene);

        private uint NextSequence() => ++_sequence;

        private uint NextLocalAttackId() => ++_localAttackCounter;

        private bool TryClaimDedup(string key)
        {
            TickDedup();
            if (_attackDedup.ContainsKey(key))
                return false;
            _attackDedup[key] = Time.time + _dedupSeconds;
            return true;
        }

        private void TickDedup()
        {
            if (_attackDedup.Count == 0)
                return;
            float now = Time.time;
            var expired = _attackDedup.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList();
            foreach (string k in expired)
                _attackDedup.Remove(k);
        }

        // --- Debug harness ---

        public void LogEnemyIdTable(string reason)
        {
            ModLog.Info($"[EnemySync] IdTable ({reason}) host={_isSceneHost} sceneHost={_sceneHostName} term={_hostTerm} scene={_currentScene}");
            foreach (var synced in UniqueEnemies())
            {
                if (!synced.IsValid)
                    continue;
                Vector2 pos = synced.Enemy.transform.position;
                ModLog.Info(
                    $"[EnemySync]   id={synced.NetId} gen={synced.Generation} type={synced.EnemyTypeId} life={synced.Enemy.CurrentLife:0.#} " +
                    $"dead={synced.Enemy.Dead} visualDead={synced.VisuallyDead} puppet={synced.IsPuppet} pos=({pos.x:0.0},{pos.y:0.0})");
            }
            foreach (var kv in _tombstones)
                ModLog.Info($"[EnemySync]   TOMB id={kv.Key} gen={kv.Value.Generation} type={kv.Value.TypeId}");
        }

        public string DebugFakeHit(float amount)
        {
            if (amount <= 0f)
                amount = 25f;
            Enemy target = FindNearestLivingEnemy(
                Core.Logic.Penitent != null ? (Vector2)Core.Logic.Penitent.transform.position : Vector2.zero,
                40f, null);
            if (target == null)
                return "No living enemy nearby";

            int netId = GetTrackedNetId(target) ?? AssignHostNetId(target);
            SyncedEnemy synced = RegisterEnemy(target, netId);
            Hit hit = BuildHit(
                Core.Logic.Penitent != null ? Core.Logic.Penitent.gameObject : target.gameObject,
                amount, DamageArea.DamageType.Normal, DamageArea.DamageElement.Normal, 1f,
                EnemyHitFlags.Unparriable | EnemyHitFlags.Unblockable | EnemyHitFlags.Unnavoidable | EnemyHitFlags.ThrowbackByOwner);

            _applyingRemoteDamage = true;
            try { ApplyHitToEnemy(synced.Enemy, hit); }
            finally { _applyingRemoteDamage = false; }

            if (_isSceneHost && Main.Multiplayer.NetworkManager.IsConnected)
                BroadcastEnemyAfterHit(synced);

            string msg = $"Fake hit {amount:0.#} → id={synced.NetId} life={synced.Enemy.CurrentLife:0.#} dead={synced.Enemy.Dead}";
            ModLog.Info($"[EnemySync] {msg}");
            return msg;
        }

        public string DebugFakeDeath()
        {
            Enemy target = FindNearestLivingEnemy(
                Core.Logic.Penitent != null ? (Vector2)Core.Logic.Penitent.transform.position : Vector2.zero,
                40f, null);
            if (target == null)
                return "No living enemy nearby";
            int netId = GetTrackedNetId(target) ?? AssignHostNetId(target);
            SyncedEnemy synced = RegisterEnemy(target, netId);
            ForceVisualKill(synced);
            string msg = $"Fake visual death → id={synced.NetId} visualDead={synced.VisuallyDead}";
            ModLog.Info($"[EnemySync] {msg}");
            return msg;
        }

        // --- Static helpers ---

        public static int ComputeStableNetId(Enemy enemy)
        {
            if (enemy == null)
                return 0;
            var spawn = enemy.GetComponentInParent<EnemySpawnPoint>();
            if (spawn != null)
            {
                Vector3 p = spawn.Position;
                return StableHash($"{enemy.Id}|sp|{Round(p.x)}|{Round(p.y)}");
            }
            if (enemy.SpawningId != 0)
                return enemy.SpawningId;
            string goName = enemy.gameObject != null ? enemy.gameObject.name : "unk";
            int cloneIdx = goName.IndexOf("(Clone)", StringComparison.Ordinal);
            if (cloneIdx >= 0)
                goName = goName.Substring(0, cloneIdx).Trim();
            return StableHash($"{enemy.Id}|go|{goName}");
        }

        public static int ResolveNetId(Enemy enemy) => ComputeStableNetId(enemy);

        private static float Round(float v) => Mathf.Round(v * 2f) / 2f;

        private void Clear()
        {
            _enemies.Clear();
            _tombstones.Clear();
            _pendingDeaths.Clear();
            _orphans.Clear();
            _allowLocalExecution = false;
            _damageMissResyncCooldown = 0f;
            _aliases.Clear();
            _attackDedup.Clear();
            EnemyPristineRegistry.Clear();
            _scanTimer = 0f;
            _snapshotTimer = 0f;
            _retargetTimer = 0f;
            _requestCooldown = 0f;
            _levelAge = 0f;
            _deferredScanIndex = 0;
            _sequence = 0;
            _nextOrdinal = 0;
        }

        private static bool IsFacingRight(Enemy enemy)
            => enemy.Status == null || enemy.Status.Orientation == EntityOrientation.Right;

        public static bool IsSyncableEnemy(Enemy enemy)
        {
            if (enemy == null || enemy.gameObject == null)
                return false;
            if (string.IsNullOrEmpty(enemy.Id))
                return false;
            if (enemy.Id == "EV09")
                return false;
            Type t = enemy.GetType();
            string ns = t.Namespace ?? string.Empty;
            if (ns.StartsWith("Gameplay.GameControllers.Bosses", StringComparison.Ordinal))
                return false;
            if (t.Name.IndexOf("Boss", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            return true;
        }

        private static int StableHash(string value)
        {
            unchecked
            {
                int hash = 23;
                byte[] bytes = Encoding.UTF8.GetBytes(value);
                for (int i = 0; i < bytes.Length; i++)
                    hash = hash * 31 + bytes[i];
                return hash == 0 ? 1 : hash;
            }
        }
    }
}
