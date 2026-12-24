using Blasphemous.ModdingAPI;
using Gameplay.GameControllers.Entities;
using Tools.Level.Interactables;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Enemies
{
    /// <summary>
    /// Attached to an Execution prompt's interactor. While the local Penitent is using
    /// the prompt, relays animator state hashes so remote avatars can play the same clip.
    /// </summary>
    public class ExecutionAnimationRelay : MonoBehaviour
    {
        private Animator _animator;
        private Execution _execution;
        private Enemy _enemy;
        private int _lastHash;
        private bool _wasUsing;

        public void Setup(Execution execution, Enemy enemy)
        {
            _execution = execution;
            _enemy = enemy;
            _animator = GetComponent<Animator>();
            if (_animator == null)
                _animator = GetComponentInChildren<Animator>();
        }

        private void Update()
        {
            if (_animator == null || _enemy == null)
                return;

            bool usingNow = CoreLogicIsOnExecution();
            if (!usingNow)
            {
                _wasUsing = false;
                return;
            }

            _wasUsing = true;
            AnimatorStateInfo state = _animator.GetCurrentAnimatorStateInfo(0);
            int hash = state.shortNameHash;
            if (hash == 0 || hash == _lastHash)
                return;

            _lastHash = hash;
            Main.Multiplayer.EnemyManager?.NotifyLocalExecutionAnim(_enemy, hash, state.normalizedTime);
        }

        private static bool CoreLogicIsOnExecution()
        {
            try
            {
                var penitent = Framework.Managers.Core.Logic?.Penitent;
                return penitent != null && penitent.IsOnExecution;
            }
            catch
            {
                return false;
            }
        }
    }
}
