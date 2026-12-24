using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.Data;
using Blasphemous.Multiplayer.Client.Enemies;
using Blasphemous.Multiplayer.Client.PvP.Models;
using Framework.Managers;
using Gameplay.GameControllers.Entities;
using System.Linq;
using Tools.Level.Interactables;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Players
{
    public class OtherPlayerScript : MonoBehaviour, IDamageable
    {
        private PlayerStatus playerStatus;
        private bool playerDead = false;

        private SpriteRenderer CharacterRenderer { get; set; }
        private Animator CharacterAnim { get; set; }

        public OtherPlayerAttackScript OtherPlayerAttack { get; private set; }

        public string PlayerName => playerStatus?.Name ?? string.Empty;

        public bool IsFacingRight => CharacterRenderer != null && !CharacterRenderer.flipX;

        /// <summary>Latched until an explicit alive/respawn animation arrives.</summary>
        public bool IsDead => playerDead;

        private Vector2 _positionTarget;
        private bool _hasPositionTarget;
        private bool _snapNextPosition;
        private const float PositionSmooth = 20f;
        private const float PositionSnapDistance = 3f;
        private int _executionNetId;
        private bool _playingExecution;

        // Adds necessary components & initializes them
        public void SetupPlayer(PlayerStatus status)
        {
            playerStatus = status;
            playerStatus.SkinUpdateStatus = PlayerStatus.SkinStatus.NoUpdate;

            // Rendering
            CharacterRenderer = gameObject.AddComponent<SpriteRenderer>();
            CharacterRenderer.material = UnityReferences.PlayerMaterial;
            CharacterRenderer.sortingLayerName = "Player";
            CharacterRenderer.enabled = false;

            // Animation
            CharacterAnim = gameObject.AddComponent<Animator>();
            CharacterAnim.runtimeAnimatorController = UnityReferences.PlayerAnimator;

            // Host enemy AI / vision / contact treat this avatar like a Penitent body
            EnsureEnemyInteractHurtbox();

            // Sword handler
            GameObject sword = new GameObject("Sword");
            sword.transform.SetParent(transform);
            OtherPlayerAttack = sword.AddComponent<OtherPlayerAttackScript>();
            OtherPlayerAttack.SetupAttack();
        }

        /// <summary>
        /// Lets host-side enemies see and contact the remote player as one shared fight.
        /// </summary>
        private void EnsureEnemyInteractHurtbox()
        {
            int penitentLayer = LayerMask.NameToLayer("Penitent");
            if (penitentLayer >= 0)
                gameObject.layer = penitentLayer;

            if (GetComponent<Rigidbody2D>() == null)
            {
                var rb = gameObject.AddComponent<Rigidbody2D>();
                rb.isKinematic = true;
                rb.simulated = true;
                rb.gravityScale = 0f;
            }

            BoxCollider2D hurt = GetComponent<BoxCollider2D>();
            if (hurt == null)
                hurt = gameObject.AddComponent<BoxCollider2D>();
            hurt.isTrigger = true;
            // Slightly larger than Penitent sword hitbox so contact/vision overlap reliably
            hurt.offset = new Vector2(0f, 0.95f);
            hurt.size = new Vector2(0.85f, 2.0f);
        }

        public Vector2 CurrentPosition
        {
            set
            {
                _positionTarget = value;
                if (!_hasPositionTarget || _snapNextPosition
                    || Vector2.Distance(transform.position, value) > PositionSnapDistance)
                {
                    transform.position = value;
                    _snapNextPosition = false;
                }
                _hasPositionTarget = true;
            }
        }

        /// <summary>Force next position update to teleport (scene entry / teleport).</summary>
        public void SnapPosition(Vector2 position)
        {
            _snapNextPosition = true;
            CurrentPosition = position;
        }

        /// <summary>
        /// Observer playback of a remote player's execution using the local prompt's
        /// interactor controller (same pattern as PrieDieu / Door specials).
        /// </summary>
        public void PlayExecutionAnimation(int netId, int stateHash, float normalizedTime)
        {
            if (CharacterAnim == null || stateHash == 0)
                return;

            Execution prompt = FindNearbyExecutionPrompt(netId);
            if (prompt != null)
            {
                Animator interactor = null;
                foreach (Transform child in prompt.transform)
                {
                    if (child != null && child.name.ToLower().Contains("interactor"))
                    {
                        interactor = child.GetComponent<Animator>();
                        break;
                    }
                }
                if (interactor != null && interactor.runtimeAnimatorController != null)
                {
                    CharacterAnim.runtimeAnimatorController = interactor.runtimeAnimatorController;
                    // Hide the local prompt sprite so we don't see a double execution body
                    var srs = prompt.GetComponentsInChildren<SpriteRenderer>(true);
                    for (int i = 0; i < srs.Length; i++)
                    {
                        if (srs[i] != null)
                            srs[i].enabled = false;
                    }
                }
            }

            CharacterAnim.Play(stateHash, 0, Mathf.Clamp01(normalizedTime % 1f));
            CharacterAnim.Update(0f);
            _playingExecution = true;
            _executionNetId = netId;
            if (playerStatus != null)
                playerStatus.SpecialAnimation = 252; // reserved execution special
        }

        private Execution FindNearbyExecutionPrompt(int netId)
        {
            Execution[] all = FindObjectsOfType<Execution>();
            if (all == null || all.Length == 0)
                return null;
            Vector3 from = transform.position;
            Execution best = null;
            float bestDist = 8f;
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] == null)
                    continue;
                float d = Vector3.Distance(all[i].transform.position, from);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = all[i];
                }
            }
            return best;
        }

        public byte CurrentAnimation
        {
            set
            {
                // If this player was previously assumed dead but now they are receiving another anim, turn them alive again
                if (playerDead)
                {
                    SetDeathStatus(false);
                }

                if (value < 240)
                {
                    // Regular animation
                    if (playerStatus.SpecialAnimation > 0 || _playingExecution)
                    {
                        // Change back to regular animations
                        CharacterAnim.runtimeAnimatorController = UnityReferences.PlayerAnimator;
                        playerStatus.SpecialAnimation = 0;
                        _playingExecution = false;
                        _executionNetId = 0;
                    }
                    CharacterAnim.SetBool("IS_CROUCH", false);

                    // Logic for ladder climbing

                    // Set required parameters to keep player object in this animation
                    PlayerAnimState animState = AnimationStates.animations[value];
                    for (int i = 0; i < animState.parameterNames.Length; i++)
                    {
                        CharacterAnim.SetBool(animState.parameterNames[i], animState.parameterValues[i]);
                    }
                    CharacterAnim.Play(animState.name);
                }
                else
                {
                    // Special animation
                    if (PlaySpecialAnimation(value))
                    {
                        playerStatus.SpecialAnimation = value;
                        ModLog.Info("Playing special animation for " + name);
                    }
                    else
                        ModLog.Warn("Failed to play special animation for " + name);
                }
            }
        }

        public bool CurrentDirection
        {
            set
            {
                CharacterRenderer.flipX = value;
            }
        }

        public void ApplySkinTexture()
        {
            CharacterRenderer.enabled = true;
            CharacterRenderer.material.SetTexture("_PaletteTex", playerStatus.SkinTexture);
        }

        // Gets the animator controller of an interactable object in the scene & plays special animation
        private bool PlaySpecialAnimation(byte type)
        {
            if (type == 240 || type == 241 || type == 242)
            {
                // Prie Dieu
                PrieDieu priedieu = FindObjectOfType<PrieDieu>();
                if (priedieu == null)
                    return false;

                CharacterAnim.runtimeAnimatorController = priedieu.transform.GetChild(4).GetComponent<Animator>().runtimeAnimatorController;
                if (type == 240)
                {
                    CharacterAnim.SetTrigger("ACTIVATION");
                }
                else if (type == 241)
                {
                    CharacterAnim.SetTrigger("KNEE_START");
                }
                else
                {
                    CharacterAnim.Play("Stand Up");
                }
            }
            else if (type == 243 || type == 244)
            {
                // Collectible item
                CollectibleItem item = FindObjectOfType<CollectibleItem>();
                if (item == null)
                    return false;

                CharacterAnim.runtimeAnimatorController = item.transform.GetChild(1).GetComponent<Animator>().runtimeAnimatorController;
                CharacterAnim.Play(type == 244 ? "Floor Collection" : "Halfheight Collection");
            }
            else if (type == 245)
            {
                // Chest
                Chest chest = FindObjectOfType<Chest>();
                if (chest == null)
                    return false;

                CharacterAnim.runtimeAnimatorController = chest.transform.GetChild(2).GetComponent<Animator>().runtimeAnimatorController;
                CharacterAnim.SetTrigger("USED");
            }
            else if (type == 246)
            {
                // Lever
                Lever lever = FindObjectOfType<Lever>();
                if (lever == null)
                    return false;

                CharacterAnim.runtimeAnimatorController = lever.transform.GetChild(2).GetComponent<Animator>().runtimeAnimatorController;
                CharacterAnim.SetTrigger("DOWN");
            }
            else if (type == 247 || type == 248 || type == 249)
            {
                // Door
                Door door = FindObjectOfType<Door>();
                if (door == null)
                    return false;

                CharacterAnim.runtimeAnimatorController = door.transform.GetChild(3).GetComponent<Animator>().runtimeAnimatorController;
                if (type == 247)
                {
                    CharacterAnim.SetTrigger("OPEN_ENTER");
                }
                else if (type == 248)
                {
                    CharacterAnim.SetTrigger("CLOSED_ENTER");
                }
                else
                {
                    CharacterAnim.SetTrigger("KEY_ENTER");
                }
            }
            else if (type == 250 || type == 251)
            {
                // Fake penitent
                GameObject logic = GameObject.Find("LOGIC");
                if (logic == null)
                    return false;

                CharacterAnim.runtimeAnimatorController = logic.transform.GetChild(3).GetComponent<Animator>().runtimeAnimatorController;
                CharacterAnim.Play(type == 250 ? "FakePenitent laydown" : "FakePenitent gettingUp");
            }
            else
            {
                return false;
            }

            return true;
        }

        // Finishes playing a special animation and returns to idle
        public void FinishSpecialAnimation()
        {
            if (playerStatus.SpecialAnimation >= 247 && playerStatus.SpecialAnimation <= 249)
            {
                // If finished entering door, disable renderer
                CharacterRenderer.enabled = false;
            }

            CurrentAnimation = 0;
        }

        // Latch death until an explicit non-death animation arrives (respawn/alive).
        private void Update()
        {
            if (_hasPositionTarget && !playerDead)
            {
                Vector2 cur = transform.position;
                float dist = Vector2.Distance(cur, _positionTarget);
                if (dist > PositionSnapDistance)
                {
                    transform.position = _positionTarget;
                }
                else if (dist > 0.001f)
                {
                    float t = 1f - Mathf.Exp(-PositionSmooth * Time.deltaTime);
                    Vector2 next = Vector2.Lerp(cur, _positionTarget, t);
                    transform.position = new Vector3(next.x, next.y, transform.position.z);
                }
            }

            if (CharacterAnim == null)
                return;

            AnimatorStateInfo state = CharacterAnim.GetCurrentAnimatorStateInfo(0);
            bool deathClip = state.IsName("Death") || state.IsName("Death Spike")
                || state.IsName("Death Fall") || state.IsName("Grounding Over");

            if (!playerDead && deathClip && state.normalizedTime >= 0.95f)
            {
                SetDeathStatus(true);
                playerDead = true;
                return;
            }

            // Explicitly clear death only when a living locomotion/action clip plays
            if (playerDead && !deathClip && state.normalizedTime > 0f
                && (state.IsName("Idle") || state.IsName("Run") || state.IsName("Jump")
                    || state.IsName("Fall") || state.IsName("Landing")))
            {
                playerDead = false;
                SetDeathStatus(false);
            }
        }

        private void SetDeathStatus(bool dead)
        {
            if (CharacterAnim != null)
                CharacterAnim.enabled = !dead;
            OtherPlayerAttack?.SetHitboxStatus(!dead);

            // Disable enemy-interaction hurtbox while dead so AI stops contacting the corpse
            BoxCollider2D hurt = GetComponent<BoxCollider2D>();
            if (hurt != null)
                hurt.enabled = !dead;
        }

        // Finish a special animation when the event is received
        public void LaunchEvent(string eventName)
        {
            if (eventName == "INTERACTION_END")
                FinishSpecialAnimation();
        }

        public bool BleedOnImpact() => false;
        public bool SparkOnImpact() => false;
        public Vector3 GetPosition() => transform.position;

        public void Damage(Hit hit)
        {
            // Shared room enemy (host AI) hit this remote avatar → damage that player's real Penitent
            Enemy enemyAttacker = hit.AttackingEntity != null
                ? hit.AttackingEntity.GetComponentInParent<Enemy>()
                : null;
            if (enemyAttacker != null && EnemyManager.IsSyncableEnemy(enemyAttacker))
            {
                if (playerDead)
                    return;
                Main.Multiplayer.EnemyManager?.NotifyRemotePlayerHitByEnemy(
                    playerStatus.Name, hit.DamageAmount, enemyAttacker, hit);
                return;
            }

            Config config = Main.Multiplayer.config;
            if (!config.enablePvP || (!config.enableFriendlyFire && Main.Multiplayer.PlayerTeam == playerStatus.Team))
                return;

            AttackType attack = CalculateAttack(hit);
            if (attack == AttackType.NoDamage || _blockedAttacks.Contains(attack))
                return;

            // Calculate damage amount based on attack type, sword level, and equipment
            float damageAmount = Main.Multiplayer.DamageCalculator.CalculateOffense(attack);

            ModLog.Warn($"Sending hit {attack} to {playerStatus.Name} ({damageAmount} damage)");
            Core.Logic.Penitent.Audio.PlaySimpleHitToEnemy();
            Main.Multiplayer.AttackManager.ShowDamageEffects(playerStatus.Name);
            Main.Multiplayer.NetworkManager.SendAttack(playerStatus.Name, attack, (byte)damageAmount);
        }

        private AttackType CalculateAttack(Hit hit)
        {
            string attacker = hit.AttackingEntity.name;
            string animation = AnimationStates.animations
                .Select(x => x.name)
                .FirstOrDefault(x => Core.Logic.Penitent.Animator.GetCurrentAnimatorStateInfo(0).IsName(x)) ?? "Unknown";
            DamageArea.DamageType type = hit.DamageType;
            DamageArea.DamageElement element = hit.DamageElement;
            float force = hit.Force;

            ModLog.Info($"{playerStatus.Name} received damage [{attacker},{animation},{type},{element},{force}]");
            //Main.Multiplayer.LogError("Hit sound id: " + hit.HitSoundId);

            if (attacker == "Penitent(Clone)")
            {
                if (animation == "Combo_4")
                {
                    return AttackType.ComboNormal;
                }
                if (animation == "ComboFinisherUp")
                {
                    return AttackType.ComboUp;
                }
                if (animation == "ComboFinisherDown")
                {
                    return AttackType.ComboDown;
                }
                if (animation == "Charged Attack")
                {
                    return hit.Force == 0 ? AttackType.ChargedProjectile : AttackType.Charged;
                }
                if (animation == "AuraTransform")
                {
                    return force == 0 ? AttackType.PrayerHit : AttackType.Lorquiana;
                }
                if (Core.Logic.Penitent.LungeAttack.IsUsingAbility)
                {
                    return AttackType.Lunge;
                }
                if (Core.Logic.Penitent.VerticalAttack.IsUsingAbility)
                {
                    return AttackType.Vertical;
                }

                return force == 0 ? AttackType.RangedExplosion : AttackType.Slash;
            }
            
            if (attacker == "RangeAttackProjectile(Clone)")
            {
                return AttackType.Ranged;
            }
            if (attacker == "PenitentCloisteredGemBullet(Clone)")
            {
                return AttackType.Gem;
            }
            if (attacker == "PR203ElmFireTrapLightning(Clone)" || attacker.StartsWith("ElmFireTrap")) // This might be triggered by real traps in MaH
            {
                return AttackType.Tirana;
            }
            if (attacker == "PenitentVerticalBeam(Clone)")
            {
                return AttackType.Debla;
            }
            if (attacker == "PenitentTarantoDivineLight(Clone)")
            {
                return AttackType.Taranto;
            }
            if (attacker == "CrawlerBullet_Base(Clone)")
            {
                return AttackType.Verdiales;
            }
            if (attacker == "PrayerPoisonAreaEffect(Clone)")
            {
                return AttackType.PoisonMist;
            }
            if (attacker.StartsWith("PenitentShield"))
            {
                return AttackType.Shield;
            }
            if (attacker == "MiriamPortalPrayer(Clone)")
            {
                return AttackType.Miriam;
            }
            if (attacker.StartsWith("MiriamSpike"))
            {
                return AttackType.MiriamSpike;
            }
            if (attacker == "GuardianPrayer(Clone)")
            {
                return AttackType.Aubade;
            }

            // Cherubs
            // Cante Jondo

            return AttackType.NoDamage;
        }

        private readonly AttackType[] _blockedAttacks =
        {
            AttackType.Ranged,
            AttackType.ChargedProjectile,
            AttackType.RangedExplosion,
            AttackType.Gem,
            AttackType.PrayerHit,
            AttackType.Taranto,
            AttackType.Verdiales,
            AttackType.Lorquiana,
            AttackType.Tirana,
            AttackType.PoisonMist,
            AttackType.Shield,
            AttackType.Miriam,
            AttackType.Aubade,
            AttackType.Cherubs,
            AttackType.CanteJondo,
        };
    }
}
