using System.Text;
using Blasphemous.Multiplayer.Common;
using Blasphemous.Multiplayer.Common.Enums;
using Blasphemous.Multiplayer.Common.Networking;

/// <summary>Offline smoke test for protocol-16 enemy packets + TCP framing.</summary>
static class Program
{
    static int Main()
    {
        int failures = 0;
        failures += Check(Protocol.VERSION == 16, "Protocol.VERSION=16");
        failures += Check((byte)NetworkType.EnemySnapshot == 13, "EnemySnapshot=13");
        failures += Check((byte)NetworkType.EnemyState == 14, "EnemyState=14");
        failures += Check((byte)NetworkType.EnemyDamage == 15, "EnemyDamage=15");
        failures += Check((byte)NetworkType.EnemyDeath == 16, "EnemyDeath=16");
        failures += Check((byte)NetworkType.EnemyPlayerHit == 18, "EnemyPlayerHit=18");
        failures += Check((byte)NetworkType.SceneEnemyHost == 20, "SceneEnemyHost=20");
        failures += Check((byte)NetworkType.EnemyParried == 21, "EnemyParried=21");
        failures += Check((byte)NetworkType.EnemySyncDone == 22, "EnemySyncDone=22");
        failures += Check((byte)NetworkType.EnemyExecuted == 23, "EnemyExecuted=23");
        failures += Check((byte)NetworkType.PlayerExecutionAnim == 24, "PlayerExecutionAnim=24");

        // Snapshot round-trip (Executable + spawnKey + hostTime)
        byte[] body = EnemySyncCodec.BuildEnemyBody(
            42, "EN01", 10.5f, -3.25f, 80f, alive: true, facingRight: false, attacking: true,
            parryable: true, despawned: false, executable: true,
            animHash: 12345, animTime: 0.4f, hostTime: 12.5f, spawnKey: 777,
            includeTypeId: true, sceneHash: 99, hostTerm: 3, generation: 2, sequence: 7);
        byte[] wrapped = EnemySyncCodec.PrefixName("HostPlayer", body);
        failures += Check(EnemySyncCodec.TryExtractName(wrapped, out string name, out int idx), "extract name");
        failures += Check(name == "HostPlayer", "name prefix");
        failures += Check(EnemySyncCodec.TryReadEnemyBody(wrapped, idx, includeTypeId: true,
            out int sceneHash, out uint hostTerm, out ushort generation, out uint sequence,
            out int netId, out string typeId, out float x, out float y, out float life,
            out bool alive, out bool facingRight, out bool attacking, out bool parryable, out bool despawned,
            out bool executable, out int animHash, out float animTime, out float hostTime, out int spawnKey), "read body");
        failures += Check(sceneHash == 99 && hostTerm == 3 && generation == 2 && sequence == 7, "authority header");
        failures += Check(netId == 42 && typeId == "EN01" && spawnKey == 777, "netId/type/spawnKey");
        failures += Check(Near(x, 10.5f) && Near(y, -3.25f) && Near(life, 80f) && Near(hostTime, 12.5f), "pose/life/time");
        failures += Check(alive && !facingRight && attacking && parryable && !despawned && executable && animHash == 12345, "flags/anim");

        // Death with spawnKey
        byte[] death = EnemySyncCodec.BuildDeath(99, 4f, 5f, "EV11", spawnKey: 888, 8, 2, 3, 11);
        byte[] deathWrapped = EnemySyncCodec.PrefixName("Host", death);
        failures += Check(EnemySyncCodec.TryExtractName(deathWrapped, out _, out int deathIdx), "death name");
        failures += Check(EnemySyncCodec.TryReadDeath(deathWrapped, deathIdx,
            out _, out _, out ushort dGen, out uint dSeq, out int deathNet, out float dx, out float dy, out int dSpawn, out string deathType), "death read");
        failures += Check(deathNet == 99 && dGen == 3 && dSeq == 11 && deathType == "EV11" && dSpawn == 888, "death fields");

        // SyncDone
        byte[] done = EnemySyncCodec.BuildEnemySyncDone(5, sceneHash: 1, hostTerm: 2);
        byte[] doneWrapped = EnemySyncCodec.PrefixName("Host", done);
        failures += Check(EnemySyncCodec.TryExtractName(doneWrapped, out _, out int doneIdx), "syncdone name");
        failures += Check(EnemySyncCodec.TryReadEnemySyncDone(doneWrapped, doneIdx, out _, out uint doneTerm, out int live), "syncdone read");
        failures += Check(doneTerm == 2 && live == 5, "syncdone fields");

        // Executed
        byte[] executed = EnemySyncCodec.BuildEnemyExecuted(55, sceneHash: 3, hostTerm: 1);
        byte[] executedWrapped = EnemySyncCodec.PrefixName("Mooker", executed);
        failures += Check(EnemySyncCodec.TryExtractName(executedWrapped, out string eSender, out int eIdx), "executed name");
        failures += Check(EnemySyncCodec.TryReadEnemyExecuted(executedWrapped, eIdx, out int eScene, out uint eTerm, out int eNet), "executed read");
        failures += Check(eSender == "Mooker" && eScene == 3 && eTerm == 1 && eNet == 55, "executed fields");

        // PlayerExecutionAnim
        byte[] pea = EnemySyncCodec.BuildPlayerExecutionAnim(55, stateHash: 999, normalizedTime: 0.25f, sceneHash: 4, hostTerm: 1);
        byte[] peaWrapped = EnemySyncCodec.PrefixName("Spencer", pea);
        failures += Check(EnemySyncCodec.TryExtractName(peaWrapped, out _, out int peaIdx), "pea name");
        failures += Check(EnemySyncCodec.TryReadPlayerExecutionAnim(peaWrapped, peaIdx, out _, out _, out int peaNet, out int peaHash, out float peaTime), "pea read");
        failures += Check(peaNet == 55 && peaHash == 999 && Near(peaTime, 0.25f), "pea fields");

        // PlayerHit with original flags
        byte[] ph = EnemySyncCodec.BuildPlayerHit(
            "Mooker", 15f, 42, damageType: 0, damageElement: 0, force: 1f,
            attackInstanceId: 7, dirX: 1f, dirY: 0f,
            EnemyHitFlags.ThrowbackByOwner, sceneHash: 9, hostTerm: 2);
        byte[] phWrapped = EnemySyncCodec.PrefixName("Spencer", ph);
        failures += Check(EnemySyncCodec.TryExtractName(phWrapped, out string phSender, out int phIdx), "playerhit name");
        failures += Check(EnemySyncCodec.TryReadPlayerHit(phWrapped, phIdx,
            out _, out _, out string recv, out float phAmt, out int phNet, out _, out _,
            out float phForce, out uint phAtk, out float pdx, out float pdy, out EnemyHitFlags phFlags), "playerhit read");
        failures += Check(phSender == "Spencer" && recv == "Mooker" && Near(phAmt, 15f) && phNet == 42, "playerhit fields");
        failures += Check(phAtk == 7 && Near(phForce, 1f) && Near(pdx, 1f) && (phFlags & EnemyHitFlags.ThrowbackByOwner) != 0, "playerhit flags");

        // Frame codec
        byte[] frameA = FrameCodec.Wrap(1, new byte[] { 10, 20 });
        byte[] frameB = FrameCodec.Wrap(2, new byte[] { 30 });
        var coalesced = new List<byte>();
        coalesced.AddRange(frameA);
        coalesced.AddRange(frameB);
        var drained = FrameCodec.Drain(coalesced);
        failures += Check(drained.Count == 2 && drained[0].Type == 1 && drained[1].Type == 2, "coalesced frames");
        failures += Check(coalesced.Count == 0, "buffer emptied");

        var carry = new List<byte>();
        carry.AddRange(frameA.Take(2));
        failures += Check(FrameCodec.Drain(carry).Count == 0, "incomplete retained");
        carry.AddRange(frameA.Skip(2));
        var complete = FrameCodec.Drain(carry);
        failures += Check(complete.Count == 1 && complete[0].Type == 1 && complete[0].Payload.Length == 2, "fragment completed");

        var bad = new List<byte> { 0xFF, 0xFF, 0x01, 0x00 };
        FrameCodec.Drain(bad, msg => { });
        failures += Check(bad.Count == 0, "oversized cleared");

        if (failures == 0)
        {
            Console.WriteLine("EnemyProtocolSmoke: PASS (protocol 16)");
            return 0;
        }

        Console.WriteLine($"EnemyProtocolSmoke: FAIL ({failures})");
        return 1;
    }

    static int Check(bool ok, string label)
    {
        Console.WriteLine(ok ? $"  OK  {label}" : $"  FAIL {label}");
        return ok ? 0 : 1;
    }

    static bool Near(float a, float b) => Math.Abs(a - b) < 0.0001f;
}
