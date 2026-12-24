using Blasphemous.CheatConsole;
using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.PvP.Models;
using System;
using System.Collections.Generic;
using System.Globalization;

namespace Blasphemous.Multiplayer.Client
{
    public class MultiplayerCommand : ModCommand
    {
        protected override string CommandName => "multiplayer";

        protected override bool AllowUppercase => true;

        protected override Dictionary<string, Action<string[]>> AddSubCommands()
        {
            return new Dictionary<string, Action<string[]>>()
            {
                { "help", Obsolete },
                { "status", Obsolete },
                { "connect", Obsolete },
                { "disconnect", Obsolete },
                { "players", Obsolete },
                { "enemy", Enemy },
#if DEBUG
                { "damage", Damage },
#endif
            };
        }

        private void Obsolete(string[] parameters)
        {
            Write("The multiplayer command has been removed.  Open the connection menu on the bottom of the screen.");
            Write("Enemy sync test: multiplayer enemy hit [dmg] | enemy die | enemy ids");
        }

        /// <summary>
        /// Solo / co-op enemy sync harness:
        ///   multiplayer enemy hit [amount]  — replay Damage(Hit) on nearest enemy (host path)
        ///   multiplayer enemy die           — lethal Hit / soft death (non-host path)
        ///   multiplayer enemy ids           — dump id table to console + BepInEx log
        /// </summary>
        private void Enemy(string[] parameters)
        {
            if (parameters == null || parameters.Length == 0)
            {
                Write("Usage: multiplayer enemy hit [dmg] | enemy die | enemy ids");
                return;
            }

            var manager = Main.Multiplayer?.EnemyManager;
            if (manager == null)
            {
                Write("EnemyManager not ready");
                return;
            }

            string sub = parameters[0].ToLowerInvariant();
            switch (sub)
            {
                case "hit":
                {
                    float amount = 25f;
                    if (parameters.Length >= 2
                        && float.TryParse(parameters[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
                        amount = parsed;
                    Write(manager.DebugFakeHit(amount));
                    break;
                }
                case "die":
                case "death":
                    Write(manager.DebugFakeDeath());
                    break;
                case "ids":
                case "id":
                    manager.LogEnemyIdTable("console");
                    Write("Enemy id table written to BepInEx log ([EnemySync] IdTable).");
                    break;
                default:
                    Write($"Unknown enemy subcommand '{parameters[0]}'. Use hit | die | ids");
                    break;
            }
        }

        private void Damage(string[] parameters)
        {
            if (!ValidateParameterList(parameters, 2))
                return;

            AttackType type = (AttackType)Enum.Parse(typeof(AttackType), parameters[0]);
            ValidateIntParameter(parameters[1], 0, 255, out int amount);

            ModLog.Warn($"Testing attack {type} with damage {amount}");
            Main.Multiplayer.AttackManager.DamagePlayer_Internal(type, (byte)amount);
        }
    }
}
