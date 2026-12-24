using Framework.FrameworkCore;
using Gameplay.GameControllers.Combat;
using Gameplay.GameControllers.Effects.Entity.BlobShadow;
using Gameplay.GameControllers.Entities;
using System.Collections.Generic;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Enemies
{
    /// <summary>
    /// One room enemy under host authority (or as a remote-driven puppet).
    /// Host runs gameplay; replicas interpolate visuals and never execute Damage(Hit)/Kill.
    /// </summary>
    public class SyncedEnemy
    {
        public const float DeathHideDelaySeconds = 3.0f;
        public const float DeathStreamSeconds = 2.5f;
        public const float RenderDelaySeconds = 0.1f;
        public const float MaxExtrapolateSeconds = 0.15f;
        public const float SnapDistance = 4f;
        public const int MaxPoseSamples = 16;

        public int NetId { get; }
        public string EnemyTypeId { get; }
        public int SpawnKey { get; set; }
        public ushort Generation { get; set; }
        public uint LastSequence { get; set; }
        public Enemy Enemy { get; private set; }

        public Vector2 LastSentPosition { get; set; }
        public float LastSentLife { get; set; }
        public bool LastSentAlive { get; set; }
        public bool LastSentFacingRight { get; set; }
        public int LastSentAnimHash { get; set; }
        public float LastSentAnimTime { get; set; }
        public bool LastSentAttacking { get; set; }
        public bool LastSentParryable { get; set; }
        public bool LastSentDespawned { get; set; }
        public bool LastSentExecutable { get; set; }

        public bool IsPuppet { get; private set; }
        public bool VisuallyDead { get; private set; }
        public bool BodyHidden { get; private set; }
        public bool SoftHidden { get; private set; }
        public bool Executable { get; set; }
        public bool LocalPromptSpawned { get; set; }
        public float HideBodyAt { get; private set; }
        public float DeathStreamUntil { get; private set; }
        public bool DeathDespawnSent { get; set; }

        private struct PoseSample
        {
            public float HostTime;
            public Vector2 Position;
            public bool FacingRight;
        }

        private readonly List<PoseSample> _poseBuffer = new();
        private float _latestHostTime;
        private float _hostTimeOffset; // localTime - hostTime at last sample
        private bool _hasHostClock;

        private readonly List<ColliderSnapshot> _colliderSnapshots = new();
        private bool _recordedColliders;
        private bool _recordedFireEvents;
        private bool _originalFireEvents = true;
        private readonly List<RendererSnap> _rendererSnaps = new();
        private bool _recordedRenderers;

        private struct ColliderSnapshot
        {
            public Collider2D Collider;
            public bool Enabled;
        }

        private struct RendererSnap
        {
            public Renderer Renderer;
            public bool Enabled;
        }

        public SyncedEnemy(int netId, string enemyTypeId, Enemy enemy, ushort generation = 1, int spawnKey = 0)
        {
            NetId = netId;
            EnemyTypeId = enemyTypeId ?? string.Empty;
            SpawnKey = spawnKey;
            Generation = generation;
            Bind(enemy);
        }

        public void Bind(Enemy enemy)
        {
            Enemy = enemy;
            VisuallyDead = false;
            BodyHidden = false;
            SoftHidden = false;
            Executable = false;
            LocalPromptSpawned = false;
            HideBodyAt = 0f;
            DeathStreamUntil = 0f;
            DeathDespawnSent = false;
            _poseBuffer.Clear();
            _hasHostClock = false;
            _recordedColliders = false;
            _recordedFireEvents = false;
            _recordedRenderers = false;
            _colliderSnapshots.Clear();
            _rendererSnaps.Clear();
            if (enemy == null)
                return;

            EnemyPristineRegistry.CaptureIfNeeded(enemy);
            if (SpawnKey == 0)
                SpawnKey = EnemyManager.ComputeStableNetId(enemy);

            LastSentPosition = enemy.transform.position;
            LastSentLife = enemy.CurrentLife;
            LastSentAlive = !enemy.Dead;
            LastSentFacingRight = enemy.Status == null || enemy.Status.Orientation == EntityOrientation.Right;
            LastSentAnimHash = ReadAnimHash();
            LastSentAnimTime = ReadAnimTime();
            LastSentAttacking = enemy.IsAttacking;
            LastSentParryable = enemy.IsParryable;
            LastSentDespawned = false;
            LastSentExecutable = false;
            RecordColliderState();
            RecordAnimatorFireEvents();
            RecordRendererState();
        }

        public void BeginDeathStream()
        {
            DeathStreamUntil = Time.time + DeathStreamSeconds;
            DeathDespawnSent = false;
            Executable = false;
            LastSentExecutable = false;
        }

        public bool IsDeathStreaming => DeathStreamUntil > 0f && Time.time < DeathStreamUntil && !DeathDespawnSent;

        public bool IsHostBodyGone()
        {
            if (Enemy == null || Enemy.gameObject == null)
                return true;
            if (!Enemy.gameObject.activeInHierarchy)
                return true;
            if (Enemy.SpriteRenderer != null && !Enemy.SpriteRenderer.enabled)
                return true;
            return false;
        }

        public int ReadAnimHash()
        {
            if (Enemy == null || Enemy.Animator == null)
                return 0;
            return Enemy.Animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
        }

        public float ReadAnimTime()
        {
            if (Enemy == null || Enemy.Animator == null)
                return 0f;
            return Enemy.Animator.GetCurrentAnimatorStateInfo(0).normalizedTime;
        }

        public void ApplyAnim(int animHash, float normalizedTime, bool allowWhileDead = false, bool attacking = false)
        {
            if (BodyHidden || SoftHidden)
                return;
            if (VisuallyDead && !allowWhileDead)
                return;
            if (LastSentAlive == false && !allowWhileDead && !VisuallyDead)
                return;
            if (animHash == 0 || Enemy == null || Enemy.Animator == null)
                return;

            Animator animator = Enemy.Animator;
            if (!animator.enabled)
                animator.enabled = true;

            AnimatorStateInfo current = animator.GetCurrentAnimatorStateInfo(0);
            if (current.shortNameHash != animHash)
            {
                animator.Play(animHash, 0, Mathf.Clamp01(normalizedTime % 1f));
                animator.Update(0f);
            }
            else
            {
                float local = current.normalizedTime % 1f;
                float remote = normalizedTime % 1f;
                float drift = Mathf.Abs(local - remote);
                float threshold = attacking ? 0.12f : 0.3f;
                if (drift > threshold)
                {
                    animator.Play(animHash, 0, remote);
                    animator.Update(0f);
                }
            }

            LastSentAnimHash = animHash;
            LastSentAnimTime = normalizedTime;
        }

        public void PushRemotePose(float hostTime, Vector2 position, bool facingRight)
        {
            if (Enemy == null)
                return;

            _latestHostTime = hostTime;
            _hostTimeOffset = Time.time - hostTime;
            _hasHostClock = true;

            // Drop outdated samples
            while (_poseBuffer.Count > 0 && _poseBuffer[_poseBuffer.Count - 1].HostTime > hostTime + 0.0001f)
                _poseBuffer.RemoveAt(_poseBuffer.Count - 1);

            _poseBuffer.Add(new PoseSample { HostTime = hostTime, Position = position, FacingRight = facingRight });
            while (_poseBuffer.Count > MaxPoseSamples)
                _poseBuffer.RemoveAt(0);

            if (Enemy.Status != null)
                Enemy.Status.Orientation = facingRight ? EntityOrientation.Right : EntityOrientation.Left;
            if (Enemy.SpriteRenderer != null)
                Enemy.SpriteRenderer.flipX = !facingRight;
        }

        public void TickInterpolation(float dt)
        {
            if (Enemy == null || VisuallyDead || BodyHidden || SoftHidden)
                return;
            if (!_hasHostClock || _poseBuffer.Count == 0)
                return;

            float renderHostTime = (Time.time - _hostTimeOffset) - RenderDelaySeconds;
            PoseSample a = _poseBuffer[0];
            PoseSample b = _poseBuffer[_poseBuffer.Count - 1];

            if (renderHostTime <= a.HostTime)
            {
                SetWorldPos(a.Position);
                return;
            }

            if (renderHostTime >= b.HostTime)
            {
                float ahead = renderHostTime - b.HostTime;
                if (ahead > MaxExtrapolateSeconds || _poseBuffer.Count < 2)
                {
                    SetWorldPos(b.Position);
                    return;
                }
                PoseSample prev = _poseBuffer[_poseBuffer.Count - 2];
                float span = Mathf.Max(0.001f, b.HostTime - prev.HostTime);
                Vector2 vel = (b.Position - prev.Position) / span;
                SetWorldPos(b.Position + vel * Mathf.Min(ahead, MaxExtrapolateSeconds));
                return;
            }

            for (int i = 0; i < _poseBuffer.Count - 1; i++)
            {
                PoseSample s0 = _poseBuffer[i];
                PoseSample s1 = _poseBuffer[i + 1];
                if (renderHostTime < s0.HostTime || renderHostTime > s1.HostTime)
                    continue;
                float t = (renderHostTime - s0.HostTime) / Mathf.Max(0.001f, s1.HostTime - s0.HostTime);
                SetWorldPos(Vector2.Lerp(s0.Position, s1.Position, t));
                return;
            }
        }

        private void SetWorldPos(Vector2 pos)
        {
            Vector3 cur = Enemy.transform.position;
            if (Vector2.Distance(cur, pos) > SnapDistance)
            {
                Enemy.transform.position = new Vector3(pos.x, pos.y, cur.z);
                return;
            }
            Enemy.transform.position = new Vector3(pos.x, pos.y, cur.z);
        }

        /// <summary>Visual-only hit feedback — rely on host-streamed hurt anim; no tint.</summary>
        public void ApplyVisualHitFlash()
        {
            if (Enemy == null || VisuallyDead || BodyHidden || SoftHidden)
                return;
            if (Enemy.Animator != null && Enemy.Animator.enabled)
                Enemy.Animator.Update(0f);
        }

        public void SetParryable(bool parryable)
        {
            if (Enemy == null)
                return;
            Enemy.IsParryable = parryable;
            LastSentParryable = parryable;
        }

        public void SoftHide()
        {
            if (Enemy == null || SoftHidden)
                return;
            SoftHidden = true;
            RecordColliderState();
            RecordRendererState();
            DisableAllColliders();
            var renderers = Enemy.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i] != null)
                    renderers[i].enabled = false;
            }
            var behaviour = Enemy.EnemyBehaviour;
            if (behaviour != null)
            {
                behaviour.StopBehaviour();
                behaviour.StopMovement();
                behaviour.enabled = false;
            }
            if (Enemy.Animator != null)
                Enemy.Animator.fireEvents = false;
            try { HideBlobShadow(); } catch { /* never block hide */ }
        }

        public void SoftUnhide()
        {
            if (Enemy == null || !SoftHidden)
                return;
            // Never restore a corpse that should stay dead
            if (VisuallyDead || Enemy.Dead || LastSentAlive == false)
                return;
            SoftHidden = false;
            RestoreColliderState();
            for (int i = 0; i < _rendererSnaps.Count; i++)
            {
                if (_rendererSnaps[i].Renderer != null)
                    _rendererSnaps[i].Renderer.enabled = _rendererSnaps[i].Enabled;
            }
            ShowBlobShadow();
        }

        public void SetPuppet(bool puppet)
        {
            if (VisuallyDead || (Enemy != null && Enemy.Dead) || LastSentAlive == false)
            {
                IsPuppet = true;
                ApplyPuppetState(true);
                if (BodyHidden)
                    HardHideBody();
                else
                    SuppressOutboundGameplay();
                return;
            }

            if (IsPuppet == puppet && Enemy != null)
            {
                ApplyPuppetState(puppet);
                return;
            }

            IsPuppet = puppet;
            ApplyPuppetState(puppet);
        }

        /// <summary>
        /// Presentation-only death. Does NOT call Damage(Hit)/Kill — host owns gameplay death.
        /// </summary>
        public bool ForceVisualDeath()
        {
            if (Enemy == null)
                return false;

            if (VisuallyDead)
            {
                // Finish a previous half-applied death (e.g. HideBlobShadow used to throw)
                if (!BodyHidden)
                {
                    try { HideBlobShadow(); } catch { /* never block death */ }
                    if (HideBodyAt > 0f && Time.time >= HideBodyAt)
                        HardHideBody();
                }
                return false;
            }

            VisuallyDead = true;
            LastSentAlive = false;
            LastSentLife = 0f;
            Executable = false;
            LastSentExecutable = false;
            IsPuppet = true;
            BodyHidden = false;
            SoftHidden = false;
            HideBodyAt = Time.time + DeathHideDelaySeconds;
            _poseBuffer.Clear();

            DestroyLocalExecutionPrompt();
            ApplyPuppetState(true);
            SuppressOutboundGameplay();
            DisableReceiveHurtboxes();
            try { HideBlobShadow(); } catch { /* never block death */ }

            TryPlayDeathClipVisual();

            if (Enemy.Animator != null)
            {
                Enemy.Animator.enabled = true;
                Enemy.Animator.fireEvents = false;
            }

            return true;
        }

        public void DestroyLocalExecutionPrompt()
        {
            LocalPromptSpawned = false;
            if (Enemy == null)
                return;
            try
            {
                var exec = Enemy.GetComponentInChildren<EntityExecution>(true);
                if (exec != null)
                    exec.DestroyExecution();
            }
            catch { /* optional */ }
        }

        public void TickDeferredHide()
        {
            if (!VisuallyDead || BodyHidden)
                return;
            if (HideBodyAt <= 0f || Time.time < HideBodyAt)
                return;

            if (Enemy == null || !Enemy.gameObject.activeInHierarchy
                || (Enemy.SpriteRenderer != null && !Enemy.SpriteRenderer.enabled))
            {
                BodyHidden = true;
                HideBodyAt = 0f;
                return;
            }

            HardHideBody();
        }

        public void HardHideBody()
        {
            if (Enemy == null)
                return;

            BodyHidden = true;
            HideBodyAt = 0f;
            DeathDespawnSent = true;
            LastSentDespawned = true;
            DestroyLocalExecutionPrompt();
            DisableAllColliders();
            try { HideBlobShadow(); } catch { /* never block hide */ }

            if (Enemy.Animator != null)
                Enemy.Animator.enabled = false;

            if (Enemy.SpriteRenderer != null)
                Enemy.SpriteRenderer.enabled = false;

            var renderers = Enemy.GetComponentsInChildren<SpriteRenderer>(true);
            for (int i = 0; i < renderers.Length; i++)
                renderers[i].enabled = false;

            if (Enemy.gameObject != null && Enemy.gameObject.activeSelf)
                Enemy.gameObject.SetActive(false);
        }

        /// <summary>
        /// Blob shadows are pooled outside the enemy hierarchy — must hide explicitly.
        /// Do NOT call BlobShadow.SetHidden — it is private and throws MethodAccessException under Mono.
        /// </summary>
        private void HideBlobShadow()
        {
            if (Enemy == null)
                return;
            if (Enemy.Status != null)
                Enemy.Status.CastShadow = false;

            var trait = Enemy.GetComponentInChildren<EntityShadow>(true);
            if (trait != null)
                trait.enabled = false;

            BlobShadow blob = Enemy.Shadow;
            if (blob == null && trait != null)
                blob = trait.BlobShadow;
            if (blob == null)
                return;

            // Public API only — SetHidden is private and crashes death sync
            blob.SetShadowAlpha(0f);
            blob.enabled = false;
            if (blob.blobSpriteRenderer != null)
                blob.blobSpriteRenderer.enabled = false;
            if (blob.gameObject != null)
                blob.gameObject.SetActive(false);
        }

        private void ShowBlobShadow()
        {
            if (Enemy == null || VisuallyDead || Enemy.Dead)
                return;
            if (Enemy.Status != null)
                Enemy.Status.CastShadow = true;

            var trait = Enemy.GetComponentInChildren<EntityShadow>(true);
            if (trait != null)
                trait.enabled = true;

            BlobShadow blob = Enemy.Shadow;
            if (blob == null && trait != null)
                blob = trait.BlobShadow;
            if (blob == null)
                return;

            if (blob.gameObject != null)
                blob.gameObject.SetActive(true);
            blob.enabled = true;
            blob.SetShadowAlpha(1f);
            if (blob.blobSpriteRenderer != null)
                blob.blobSpriteRenderer.enabled = true;
        }

        private void TryPlayDeathClipVisual()
        {
            if (Enemy == null || Enemy.Animator == null)
                return;
            Animator animator = Enemy.Animator;
            string[] candidates = { "Death", "death", "Dead", "Die", "die", "DeathAnimation", "EnemyDeath" };
            for (int i = 0; i < candidates.Length; i++)
            {
                int hash = Animator.StringToHash(candidates[i]);
                if (!animator.HasState(0, hash))
                    continue;
                animator.Play(hash, 0, 0f);
                animator.Update(0f);
                LastSentAnimHash = hash;
                return;
            }
        }

        private void ApplyPuppetState(bool puppet)
        {
            if (Enemy == null)
                return;

            RecordColliderState();
            RecordAnimatorFireEvents();

            var behaviour = Enemy.EnemyBehaviour;
            if (behaviour != null)
            {
                if (puppet)
                {
                    behaviour.StopBehaviour();
                    behaviour.StopMovement();
                    behaviour.enabled = false;
                }
                else if (!VisuallyDead && !Enemy.Dead)
                {
                    behaviour.enabled = true;
                    behaviour.StartBehaviour();
                }
            }

            if (Enemy.Animator != null && !BodyHidden)
            {
                Enemy.Animator.enabled = true;
                Enemy.Animator.fireEvents = puppet ? false : _originalFireEvents;
            }

            if (puppet && !VisuallyDead)
                SuppressOutboundGameplay();
            else if (!puppet)
                RestoreColliderState();
        }

        private void RecordColliderState()
        {
            if (Enemy == null || _recordedColliders)
                return;

            if (EnemyPristineRegistry.TryGetColliders(Enemy, out List<EnemyPristineRegistry.ColliderSnap> pristine))
            {
                _colliderSnapshots.Clear();
                for (int i = 0; i < pristine.Count; i++)
                {
                    _colliderSnapshots.Add(new ColliderSnapshot
                    {
                        Collider = pristine[i].Collider,
                        Enabled = pristine[i].Enabled
                    });
                }
                _recordedColliders = true;
                return;
            }

            _colliderSnapshots.Clear();
            var colliders = Enemy.GetComponentsInChildren<Collider2D>(true);
            for (int i = 0; i < colliders.Length; i++)
            {
                if (colliders[i] == null)
                    continue;
                _colliderSnapshots.Add(new ColliderSnapshot { Collider = colliders[i], Enabled = colliders[i].enabled });
            }
            _recordedColliders = true;
        }

        private void RecordAnimatorFireEvents()
        {
            if (Enemy == null || Enemy.Animator == null || _recordedFireEvents)
                return;

            if (EnemyPristineRegistry.TryGetFireEvents(Enemy, out bool fireEvents))
                _originalFireEvents = fireEvents;
            else
                _originalFireEvents = true;

            _recordedFireEvents = true;
        }

        private void RecordRendererState()
        {
            if (Enemy == null || _recordedRenderers)
                return;
            _rendererSnaps.Clear();
            var renderers = Enemy.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i] == null)
                    continue;
                _rendererSnaps.Add(new RendererSnap { Renderer = renderers[i], Enabled = renderers[i].enabled });
            }
            _recordedRenderers = true;
        }

        private void RestoreColliderState()
        {
            for (int i = 0; i < _colliderSnapshots.Count; i++)
            {
                ColliderSnapshot snap = _colliderSnapshots[i];
                if (snap.Collider != null)
                    snap.Collider.enabled = snap.Enabled;
            }
            if (Enemy != null && Enemy.Animator != null && _recordedFireEvents)
                Enemy.Animator.fireEvents = _originalFireEvents;
        }

        private void SuppressOutboundGameplay()
        {
            if (Enemy == null)
                return;

            var colliders = Enemy.GetComponentsInChildren<Collider2D>(true);
            for (int i = 0; i < colliders.Length; i++)
            {
                Collider2D col = colliders[i];
                if (col == null)
                    continue;

                if (col.GetComponentInParent<ContactDamage>() != null
                    || col.GetComponentInParent<AttackArea>() != null)
                {
                    col.enabled = false;
                    continue;
                }

                if (col.GetComponentInParent<DamageArea>() != null)
                    continue;
            }
        }

        private void DisableReceiveHurtboxes()
        {
            if (Enemy == null)
                return;
            var colliders = Enemy.GetComponentsInChildren<Collider2D>(true);
            for (int i = 0; i < colliders.Length; i++)
            {
                Collider2D col = colliders[i];
                if (col != null && col.GetComponentInParent<DamageArea>() != null)
                    col.enabled = false;
            }
        }

        private void DisableAllColliders()
        {
            if (Enemy == null)
                return;
            var colliders = Enemy.GetComponentsInChildren<Collider2D>(true);
            for (int i = 0; i < colliders.Length; i++)
            {
                if (colliders[i] != null)
                    colliders[i].enabled = false;
            }
        }

        public bool IsValid => Enemy != null && Enemy.gameObject != null;
    }
}
