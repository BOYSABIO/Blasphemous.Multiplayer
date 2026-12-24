namespace Blasphemous.Multiplayer.Common.Enums;

public enum NetworkType
{
    Position = 0,
    Animation = 1,
    Direction = 2,
    EnterScene = 3,
    LeaveScene = 4,
    Skin = 5,
    Team = 6,
    Connection = 7,
    Intro = 8,
    Progress = 9,
    Attack = 10,
    Effect = 11,
    Ping = 12,

    /// <summary>Full enemy state (join catch-up / first register).</summary>
    EnemySnapshot = 13,

    /// <summary>Delta enemy position + HP + anim.</summary>
    EnemyState = 14,

    /// <summary>Client reports damage; only scene host applies it.</summary>
    EnemyDamage = 15,

    /// <summary>Host announces an enemy death.</summary>
    EnemyDeath = 16,

    /// <summary>Non-host asks the scene host to resend all snapshots.</summary>
    EnemySyncRequest = 17,

    /// <summary>Host enemy hit a remote player's avatar — apply HP on that client's Penitent.</summary>
    EnemyPlayerHit = 18,

    /// <summary>Server names the preferred enemy-AI host (usually first connected / server operator).</summary>
    SessionEnemyHost = 19,

    /// <summary>Server elects the enemy authority for a specific room+scene (name + host term).</summary>
    SceneEnemyHost = 20,

    /// <summary>Non-host successfully parried a puppet enemy — host applies Enemy.Parry().</summary>
    EnemyParried = 21,

    /// <summary>Host finished sending snapshots/tombstones for a sync request.</summary>
    EnemySyncDone = 22,

    /// <summary>Non-host used an execution prompt — host kills the enemy.</summary>
    EnemyExecuted = 23,

    /// <summary>Local player is mid-execution — observers play the interactor anim.</summary>
    PlayerExecutionAnim = 24,
}
