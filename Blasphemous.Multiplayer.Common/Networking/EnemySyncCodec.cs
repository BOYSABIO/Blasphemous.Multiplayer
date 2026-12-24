using System;
using System.Collections.Generic;
using System.Text;

namespace Blasphemous.Multiplayer.Common.Networking;

[Flags]
public enum EnemySyncFlags : byte
{
    None = 0,
    Alive = 1 << 0,
    FacingRight = 1 << 1,
    Attacking = 1 << 2,
    Parryable = 1 << 3,
    Despawned = 1 << 4,
    Executable = 1 << 5,
}

[Flags]
public enum EnemyHitFlags : byte
{
    None = 0,
    Unparriable = 1 << 0,
    Unblockable = 1 << 1,
    Unnavoidable = 1 << 2,
    ThrowbackByOwner = 1 << 3,
    ForceGuardslide = 1 << 4,
    CheckOrientationsForGuardslide = 1 << 5,
}

/// <summary>Protocol-16 enemy sync packet builders/parsers shared by client, server tests.</summary>
public static class EnemySyncCodec
{
    public static int SceneHash(string scene)
    {
        if (string.IsNullOrEmpty(scene))
            return 0;
        unchecked
        {
            int hash = 17;
            for (int i = 0; i < scene.Length; i++)
                hash = hash * 31 + scene[i];
            return hash;
        }
    }

    public static byte[] BuildAuthorityHeader(int sceneHash, uint hostTerm, ushort generation, uint sequence)
    {
        var bytes = new List<byte>(14);
        bytes.AddRange(BitConverter.GetBytes(sceneHash));
        bytes.AddRange(BitConverter.GetBytes(hostTerm));
        bytes.AddRange(BitConverter.GetBytes(generation));
        bytes.AddRange(BitConverter.GetBytes(sequence));
        return bytes.ToArray();
    }

    public static bool TryReadAuthorityHeader(byte[] data, ref int idx, out int sceneHash, out uint hostTerm, out ushort generation, out uint sequence)
    {
        sceneHash = 0;
        hostTerm = 0;
        generation = 0;
        sequence = 0;
        if (data == null || idx + 14 > data.Length)
            return false;
        sceneHash = BitConverter.ToInt32(data, idx);
        hostTerm = BitConverter.ToUInt32(data, idx + 4);
        generation = BitConverter.ToUInt16(data, idx + 8);
        sequence = BitConverter.ToUInt32(data, idx + 10);
        idx += 14;
        return true;
    }

    public static byte[] BuildEnemyBody(
        int netId,
        string enemyTypeId,
        float x,
        float y,
        float life,
        bool alive,
        bool facingRight,
        bool attacking,
        bool parryable,
        bool despawned,
        bool executable,
        int animHash,
        float animTime,
        float hostTime,
        int spawnKey,
        bool includeTypeId,
        int sceneHash,
        uint hostTerm,
        ushort generation,
        uint sequence)
    {
        EnemySyncFlags flags = EnemySyncFlags.None;
        if (alive) flags |= EnemySyncFlags.Alive;
        if (facingRight) flags |= EnemySyncFlags.FacingRight;
        if (attacking) flags |= EnemySyncFlags.Attacking;
        if (parryable) flags |= EnemySyncFlags.Parryable;
        if (despawned) flags |= EnemySyncFlags.Despawned;
        if (executable) flags |= EnemySyncFlags.Executable;

        var bytes = new List<byte>();
        bytes.AddRange(BuildAuthorityHeader(sceneHash, hostTerm, generation, sequence));
        bytes.AddRange(BitConverter.GetBytes(netId));
        bytes.Add((byte)flags);
        bytes.AddRange(BitConverter.GetBytes(x));
        bytes.AddRange(BitConverter.GetBytes(y));
        bytes.AddRange(BitConverter.GetBytes(life));
        bytes.AddRange(BitConverter.GetBytes(animHash));
        bytes.AddRange(BitConverter.GetBytes(animTime));
        bytes.AddRange(BitConverter.GetBytes(hostTime));
        bytes.AddRange(BitConverter.GetBytes(spawnKey));

        if (includeTypeId)
        {
            byte[] idBytes = Encoding.UTF8.GetBytes(enemyTypeId == null ? string.Empty : enemyTypeId);
            if (idBytes.Length > 255) Array.Resize(ref idBytes, 255);
            bytes.Add((byte)idBytes.Length);
            bytes.AddRange(idBytes);
        }

        return bytes.ToArray();
    }

    public static bool TryReadEnemyBody(
        byte[] data,
        int idx,
        bool includeTypeId,
        out int sceneHash,
        out uint hostTerm,
        out ushort generation,
        out uint sequence,
        out int netId,
        out string enemyTypeId,
        out float x,
        out float y,
        out float life,
        out bool alive,
        out bool facingRight,
        out bool attacking,
        out bool parryable,
        out bool despawned,
        out bool executable,
        out int animHash,
        out float animTime,
        out float hostTime,
        out int spawnKey)
    {
        enemyTypeId = string.Empty;
        netId = 0;
        x = y = life = animTime = hostTime = 0f;
        alive = facingRight = attacking = parryable = despawned = executable = false;
        animHash = 0;
        spawnKey = 0;
        sceneHash = 0;
        hostTerm = 0;
        generation = 0;
        sequence = 0;

        if (!TryReadAuthorityHeader(data, ref idx, out sceneHash, out hostTerm, out generation, out sequence))
            return false;
        // netId(4)+flags(1)+xy(8)+life(4)+animHash(4)+animTime(4)+hostTime(4)+spawnKey(4) = 33
        if (idx + 33 > data.Length)
            return false;

        netId = BitConverter.ToInt32(data, idx);
        var flags = (EnemySyncFlags)data[idx + 4];
        alive = (flags & EnemySyncFlags.Alive) != 0;
        facingRight = (flags & EnemySyncFlags.FacingRight) != 0;
        attacking = (flags & EnemySyncFlags.Attacking) != 0;
        parryable = (flags & EnemySyncFlags.Parryable) != 0;
        despawned = (flags & EnemySyncFlags.Despawned) != 0;
        executable = (flags & EnemySyncFlags.Executable) != 0;
        x = BitConverter.ToSingle(data, idx + 5);
        y = BitConverter.ToSingle(data, idx + 9);
        life = BitConverter.ToSingle(data, idx + 13);
        animHash = BitConverter.ToInt32(data, idx + 17);
        animTime = BitConverter.ToSingle(data, idx + 21);
        hostTime = BitConverter.ToSingle(data, idx + 25);
        spawnKey = BitConverter.ToInt32(data, idx + 29);
        idx += 33;

        if (includeTypeId)
        {
            if (idx >= data.Length)
                return true;
            byte typeLen = data[idx];
            if (typeLen > 0 && idx + 1 + typeLen <= data.Length)
                enemyTypeId = Encoding.UTF8.GetString(data, idx + 1, typeLen);
        }

        return true;
    }

    public static byte[] BuildDamage(
        int netId,
        float amount,
        float hitX,
        float hitY,
        byte damageType,
        byte damageElement,
        float force,
        uint attackInstanceId,
        EnemyHitFlags hitFlags,
        string enemyTypeId,
        int sceneHash,
        uint hostTerm,
        ushort generation)
    {
        var bytes = new List<byte>();
        bytes.AddRange(BuildAuthorityHeader(sceneHash, hostTerm, generation, sequence: 0));
        bytes.AddRange(BitConverter.GetBytes(netId));
        bytes.AddRange(BitConverter.GetBytes(amount));
        bytes.AddRange(BitConverter.GetBytes(hitX));
        bytes.AddRange(BitConverter.GetBytes(hitY));
        bytes.Add(damageType);
        bytes.Add(damageElement);
        bytes.AddRange(BitConverter.GetBytes(force));
        bytes.AddRange(BitConverter.GetBytes(attackInstanceId));
        bytes.Add((byte)hitFlags);
        byte[] typeBytes = Encoding.UTF8.GetBytes(enemyTypeId ?? string.Empty);
        if (typeBytes.Length > 255) Array.Resize(ref typeBytes, 255);
        bytes.Add((byte)typeBytes.Length);
        bytes.AddRange(typeBytes);
        return bytes.ToArray();
    }

    public static bool TryReadDamage(
        byte[] data,
        int idx,
        out int sceneHash,
        out uint hostTerm,
        out ushort generation,
        out int netId,
        out float amount,
        out float hitX,
        out float hitY,
        out byte damageType,
        out byte damageElement,
        out float force,
        out uint attackInstanceId,
        out EnemyHitFlags hitFlags,
        out string enemyTypeId)
    {
        sceneHash = 0;
        hostTerm = 0;
        generation = 0;
        netId = 0;
        amount = hitX = hitY = force = 0f;
        damageType = damageElement = 0;
        attackInstanceId = 0;
        hitFlags = EnemyHitFlags.None;
        enemyTypeId = string.Empty;

        if (!TryReadAuthorityHeader(data, ref idx, out sceneHash, out hostTerm, out generation, out _))
            return false;
        if (idx + 28 > data.Length)
            return false;

        netId = BitConverter.ToInt32(data, idx);
        amount = BitConverter.ToSingle(data, idx + 4);
        hitX = BitConverter.ToSingle(data, idx + 8);
        hitY = BitConverter.ToSingle(data, idx + 12);
        damageType = data[idx + 16];
        damageElement = data[idx + 17];
        force = BitConverter.ToSingle(data, idx + 18);
        attackInstanceId = BitConverter.ToUInt32(data, idx + 22);
        hitFlags = (EnemyHitFlags)data[idx + 26];
        byte typeLen = data[idx + 27];
        if (typeLen > 0 && idx + 28 + typeLen <= data.Length)
            enemyTypeId = Encoding.UTF8.GetString(data, idx + 28, typeLen);
        return true;
    }

    public static byte[] BuildDeath(
        int netId,
        float x,
        float y,
        string enemyTypeId,
        int spawnKey,
        int sceneHash,
        uint hostTerm,
        ushort generation,
        uint sequence)
    {
        var bytes = new List<byte>();
        bytes.AddRange(BuildAuthorityHeader(sceneHash, hostTerm, generation, sequence));
        bytes.AddRange(BitConverter.GetBytes(netId));
        bytes.AddRange(BitConverter.GetBytes(x));
        bytes.AddRange(BitConverter.GetBytes(y));
        bytes.AddRange(BitConverter.GetBytes(spawnKey));
        byte[] typeBytes = Encoding.UTF8.GetBytes(enemyTypeId ?? string.Empty);
        if (typeBytes.Length > 255) Array.Resize(ref typeBytes, 255);
        bytes.Add((byte)typeBytes.Length);
        bytes.AddRange(typeBytes);
        return bytes.ToArray();
    }

    public static bool TryReadDeath(
        byte[] data,
        int idx,
        out int sceneHash,
        out uint hostTerm,
        out ushort generation,
        out uint sequence,
        out int netId,
        out float x,
        out float y,
        out int spawnKey,
        out string enemyTypeId)
    {
        sceneHash = 0;
        hostTerm = 0;
        generation = 0;
        sequence = 0;
        netId = 0;
        x = y = 0f;
        spawnKey = 0;
        enemyTypeId = string.Empty;

        if (!TryReadAuthorityHeader(data, ref idx, out sceneHash, out hostTerm, out generation, out sequence))
            return false;
        // netId(4)+xy(8)+spawnKey(4)+typeLen(1) = 17
        if (idx + 17 > data.Length)
            return false;

        netId = BitConverter.ToInt32(data, idx);
        x = BitConverter.ToSingle(data, idx + 4);
        y = BitConverter.ToSingle(data, idx + 8);
        spawnKey = BitConverter.ToInt32(data, idx + 12);
        byte typeLen = data[idx + 16];
        if (typeLen > 0 && idx + 17 + typeLen <= data.Length)
            enemyTypeId = Encoding.UTF8.GetString(data, idx + 17, typeLen);
        return true;
    }

    public static byte[] BuildPlayerHit(
        string receiverName,
        float amount,
        int enemyNetId,
        byte damageType,
        byte damageElement,
        float force,
        uint attackInstanceId,
        float dirX,
        float dirY,
        EnemyHitFlags hitFlags,
        int sceneHash,
        uint hostTerm)
    {
        var bytes = new List<byte>();
        bytes.AddRange(BuildAuthorityHeader(sceneHash, hostTerm, generation: 0, sequence: 0));
        byte[] nameBytes = Encoding.UTF8.GetBytes(receiverName ?? string.Empty);
        if (nameBytes.Length > 255) Array.Resize(ref nameBytes, 255);
        bytes.Add((byte)nameBytes.Length);
        bytes.AddRange(nameBytes);
        bytes.AddRange(BitConverter.GetBytes(amount));
        bytes.AddRange(BitConverter.GetBytes(enemyNetId));
        bytes.Add(damageType);
        bytes.Add(damageElement);
        bytes.AddRange(BitConverter.GetBytes(force));
        bytes.AddRange(BitConverter.GetBytes(attackInstanceId));
        bytes.AddRange(BitConverter.GetBytes(dirX));
        bytes.AddRange(BitConverter.GetBytes(dirY));
        bytes.Add((byte)hitFlags);
        return bytes.ToArray();
    }

    public static bool TryReadPlayerHit(
        byte[] data,
        int idx,
        out int sceneHash,
        out uint hostTerm,
        out string receiverName,
        out float amount,
        out int enemyNetId,
        out byte damageType,
        out byte damageElement,
        out float force,
        out uint attackInstanceId,
        out float dirX,
        out float dirY,
        out EnemyHitFlags hitFlags)
    {
        sceneHash = 0;
        hostTerm = 0;
        receiverName = string.Empty;
        amount = force = dirX = dirY = 0f;
        enemyNetId = 0;
        damageType = damageElement = 0;
        attackInstanceId = 0;
        hitFlags = EnemyHitFlags.None;

        if (!TryReadAuthorityHeader(data, ref idx, out sceneHash, out hostTerm, out _, out _))
            return false;
        if (idx >= data.Length)
            return false;
        byte nameLen = data[idx];
        if (idx + 1 + nameLen + 27 > data.Length)
            return false;
        receiverName = Encoding.UTF8.GetString(data, idx + 1, nameLen);
        int at = idx + 1 + nameLen;
        amount = BitConverter.ToSingle(data, at);
        enemyNetId = BitConverter.ToInt32(data, at + 4);
        damageType = data[at + 8];
        damageElement = data[at + 9];
        force = BitConverter.ToSingle(data, at + 10);
        attackInstanceId = BitConverter.ToUInt32(data, at + 14);
        dirX = BitConverter.ToSingle(data, at + 18);
        dirY = BitConverter.ToSingle(data, at + 22);
        hitFlags = (EnemyHitFlags)data[at + 26];
        return true;
    }

    public static byte[] BuildEnemyParried(int netId, int sceneHash, uint hostTerm)
    {
        var bytes = new List<byte>();
        bytes.AddRange(BuildAuthorityHeader(sceneHash, hostTerm, generation: 0, sequence: 0));
        bytes.AddRange(BitConverter.GetBytes(netId));
        return bytes.ToArray();
    }

    public static bool TryReadEnemyParried(
        byte[] data,
        int idx,
        out int sceneHash,
        out uint hostTerm,
        out int netId)
    {
        sceneHash = 0;
        hostTerm = 0;
        netId = 0;
        if (!TryReadAuthorityHeader(data, ref idx, out sceneHash, out hostTerm, out _, out _))
            return false;
        if (idx + 4 > data.Length)
            return false;
        netId = BitConverter.ToInt32(data, idx);
        return true;
    }

    public static byte[] BuildEnemySyncDone(int liveCount, int sceneHash, uint hostTerm)
    {
        var bytes = new List<byte>();
        bytes.AddRange(BuildAuthorityHeader(sceneHash, hostTerm, generation: 0, sequence: 0));
        bytes.AddRange(BitConverter.GetBytes(liveCount));
        return bytes.ToArray();
    }

    public static bool TryReadEnemySyncDone(
        byte[] data,
        int idx,
        out int sceneHash,
        out uint hostTerm,
        out int liveCount)
    {
        sceneHash = 0;
        hostTerm = 0;
        liveCount = 0;
        if (!TryReadAuthorityHeader(data, ref idx, out sceneHash, out hostTerm, out _, out _))
            return false;
        if (idx + 4 > data.Length)
            return false;
        liveCount = BitConverter.ToInt32(data, idx);
        return true;
    }

    public static byte[] BuildEnemyExecuted(int netId, int sceneHash, uint hostTerm)
    {
        return BuildEnemyParried(netId, sceneHash, hostTerm);
    }

    public static bool TryReadEnemyExecuted(
        byte[] data,
        int idx,
        out int sceneHash,
        out uint hostTerm,
        out int netId)
    {
        return TryReadEnemyParried(data, idx, out sceneHash, out hostTerm, out netId);
    }

    public static byte[] BuildPlayerExecutionAnim(int netId, int stateHash, float normalizedTime, int sceneHash, uint hostTerm)
    {
        var bytes = new List<byte>();
        bytes.AddRange(BuildAuthorityHeader(sceneHash, hostTerm, generation: 0, sequence: 0));
        bytes.AddRange(BitConverter.GetBytes(netId));
        bytes.AddRange(BitConverter.GetBytes(stateHash));
        bytes.AddRange(BitConverter.GetBytes(normalizedTime));
        return bytes.ToArray();
    }

    public static bool TryReadPlayerExecutionAnim(
        byte[] data,
        int idx,
        out int sceneHash,
        out uint hostTerm,
        out int netId,
        out int stateHash,
        out float normalizedTime)
    {
        sceneHash = 0;
        hostTerm = 0;
        netId = 0;
        stateHash = 0;
        normalizedTime = 0f;
        if (!TryReadAuthorityHeader(data, ref idx, out sceneHash, out hostTerm, out _, out _))
            return false;
        if (idx + 12 > data.Length)
            return false;
        netId = BitConverter.ToInt32(data, idx);
        stateHash = BitConverter.ToInt32(data, idx + 4);
        normalizedTime = BitConverter.ToSingle(data, idx + 8);
        return true;
    }

    public static byte[] BuildSceneEnemyHost(string scene, uint hostTerm, string hostName)
    {
        byte[] sceneBytes = Encoding.UTF8.GetBytes(scene ?? string.Empty);
        byte[] nameBytes = Encoding.UTF8.GetBytes(hostName ?? string.Empty);
        if (sceneBytes.Length > 255) Array.Resize(ref sceneBytes, 255);
        if (nameBytes.Length > 255) Array.Resize(ref nameBytes, 255);
        var bytes = new List<byte>();
        bytes.Add((byte)sceneBytes.Length);
        bytes.AddRange(sceneBytes);
        bytes.AddRange(BitConverter.GetBytes(hostTerm));
        bytes.Add((byte)nameBytes.Length);
        bytes.AddRange(nameBytes);
        return bytes.ToArray();
    }

    public static bool TryReadSceneEnemyHost(byte[] data, int idx, out string scene, out uint hostTerm, out string hostName)
    {
        scene = string.Empty;
        hostTerm = 0;
        hostName = string.Empty;
        if (data == null || idx >= data.Length)
            return false;
        byte sceneLen = data[idx];
        if (idx + 1 + sceneLen + 4 + 1 > data.Length)
            return false;
        scene = Encoding.UTF8.GetString(data, idx + 1, sceneLen);
        hostTerm = BitConverter.ToUInt32(data, idx + 1 + sceneLen);
        int nameAt = idx + 1 + sceneLen + 4;
        byte nameLen = data[nameAt];
        if (nameAt + 1 + nameLen > data.Length)
            return false;
        hostName = Encoding.UTF8.GetString(data, nameAt + 1, nameLen);
        return true;
    }

    public static byte[] PrefixName(string name, byte[] body)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name ?? string.Empty);
        if (nameBytes.Length > 255) Array.Resize(ref nameBytes, 255);
        var bytes = new List<byte>(1 + nameBytes.Length + (body?.Length ?? 0));
        bytes.Add((byte)nameBytes.Length);
        bytes.AddRange(nameBytes);
        if (body != null && body.Length > 0)
            bytes.AddRange(body);
        return bytes.ToArray();
    }

    public static bool TryExtractName(byte[] data, out string name, out int bodyIndex)
    {
        name = string.Empty;
        bodyIndex = 0;
        if (data == null || data.Length < 1)
            return false;
        byte len = data[0];
        if (1 + len > data.Length)
            return false;
        name = Encoding.UTF8.GetString(data, 1, len);
        bodyIndex = 1 + len;
        return true;
    }
}
