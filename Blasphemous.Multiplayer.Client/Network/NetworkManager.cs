using Blasphemous.ModdingAPI;
using Blasphemous.Multiplayer.Client.Enemies;
using Blasphemous.Multiplayer.Client.Players;
using Blasphemous.Multiplayer.Client.ProgressSync;
using Blasphemous.Multiplayer.Client.PvP.Models;
using Blasphemous.Multiplayer.Common;
using Blasphemous.Multiplayer.Common.Enums;
using Blasphemous.Multiplayer.Common.Networking;
using Framework.Managers;
using SimpleTCP;
using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace Blasphemous.Multiplayer.Client.Network
{
    public class NetworkManager
    {
        private ConnectionStatus _connectionStatus = ConnectionStatus.Disconnected;
        private SimpleTcpClient _client;
        private string _serverIp = string.Empty;
        private string _sessionEnemyHostName = string.Empty;

        public bool IsConnected => _connectionStatus == ConnectionStatus.Connected && _client != null;
        public string ServerIP => _serverIp;
        /// <summary>Server-assigned preferred enemy AI host (first player who connected).</summary>
        public string SessionEnemyHostName => _sessionEnemyHostName;

        private readonly List<byte> sendingQueue = new ();
        private readonly List<byte> receivingQueue = new ();
        private static readonly object datalock = new object();

        // Connection

        public bool Connect(string server, int port, string room, string player, string password, byte team)
        {
            if (_connectionStatus != ConnectionStatus.Disconnected)
                return false;

            try
            {
                _client = new SimpleTcpClient();
                _client.Connect(server, port);
                _client.DataReceived += ReceiveMessage;
                _client.TcpClient.NoDelay = true;
            }
            catch (System.Net.Sockets.SocketException)
            {
                ModLog.Info("Failed to establish connection");
                OnConnect?.Invoke(false, RefusalType.Connection);
                return false;
            }

            OnConnectOld(server, room, player, password, team);
            return true;
        }

        public void Disconnect()
        {
            _client.Disconnect();
            OnDisconnect();
        }

        private void OnConnectOld(string ipAddress, string room, string player, string password, byte team)
        {
            ModLog.Info("Established basic connection");

            _connectionStatus = ConnectionStatus.Attempting;
            _serverIp = ipAddress;
            SendIntro(room, player, password, team);

            Main.Multiplayer.SetPlayerData(player, team);
        }

        private void OnDisconnect()
        {
            _connectionStatus = ConnectionStatus.Disconnected;
            _serverIp = string.Empty;
            _sessionEnemyHostName = string.Empty;
            _client = null;
            sendingQueue.Clear();
            receivingQueue.Clear();

            ModLog.Info("Disconnected from server");
            Main.Multiplayer.OnDisconnect();
        }

        // Server

        private void QueueMesssage(byte[] data, NetworkType type)
        {
            if (data == null || data.Length == 0 || _connectionStatus == ConnectionStatus.Disconnected) return;
            sendingQueue.AddRange(FrameCodec.Wrap((byte)type, data));
        }

        public void SendQueue()
        {
            if (sendingQueue.Count == 0 || _connectionStatus == ConnectionStatus.Disconnected) return;

            try
            {
                _client.Write(sendingQueue.ToArray());
            }
            catch (System.IO.IOException)
            {
                OnDisconnect();
            }
            finally
            {
                sendingQueue.Clear();
            }
        }

        // Data should be formatted as length length type data
        private void ReceiveMessage(object sender, DataReceivedEventArgs message)
        {
            lock (datalock)
            {
                receivingQueue.AddRange(message.data);
            }
        }

        public void ProcessQueue()
        {
            lock (datalock)
            {
                if (receivingQueue.Count == 0) return;

                var frames = FrameCodec.Drain(receivingQueue, msg => ModLog.Error(msg));
                foreach (var frame in frames)
                {
                    switch ((NetworkType)frame.Type)
                    {
                        case NetworkType.Position: ReceivePosition(frame.Payload); break;
                        case NetworkType.Animation: ReceiveAnimation(frame.Payload); break;
                        case NetworkType.Direction: ReceiveDirection(frame.Payload); break;
                        case NetworkType.EnterScene: ReceiveEnterScene(frame.Payload); break;
                        case NetworkType.LeaveScene: ReceiveLeaveScene(frame.Payload); break;
                        case NetworkType.Skin: ReceiveSkin(frame.Payload); break;
                        case NetworkType.Team: ReceiveTeam(frame.Payload); break;
                        case NetworkType.Connection: ReceiveConnection(frame.Payload); break;
                        case NetworkType.Intro: ReceiveIntro(frame.Payload); break;
                        case NetworkType.Progress: ReceiveProgress(frame.Payload); break;
                        case NetworkType.Attack: ReceiveAttack(frame.Payload); break;
                        case NetworkType.Effect: ReceiveEffect(frame.Payload); break;
                        case NetworkType.Ping: ReceivePing(frame.Payload); break;
                        case NetworkType.EnemySnapshot: ReceiveEnemySnapshot(frame.Payload); break;
                        case NetworkType.EnemyState: ReceiveEnemyState(frame.Payload); break;
                        case NetworkType.EnemyDamage: ReceiveEnemyDamage(frame.Payload); break;
                        case NetworkType.EnemyDeath: ReceiveEnemyDeath(frame.Payload); break;
                        case NetworkType.EnemySyncRequest: ReceiveEnemySyncRequest(frame.Payload); break;
                        case NetworkType.EnemyPlayerHit: ReceiveEnemyPlayerHit(frame.Payload); break;
                        case NetworkType.SessionEnemyHost: ReceiveSessionEnemyHost(frame.Payload); break;
                        case NetworkType.SceneEnemyHost: ReceiveSceneEnemyHost(frame.Payload); break;
                        case NetworkType.EnemyParried: ReceiveEnemyParried(frame.Payload); break;
                        case NetworkType.EnemySyncDone: ReceiveEnemySyncDone(frame.Payload); break;
                        case NetworkType.EnemyExecuted: ReceiveEnemyExecuted(frame.Payload); break;
                        case NetworkType.PlayerExecutionAnim: ReceivePlayerExecutionAnim(frame.Payload); break;
                    }
                }
            }
        }

        private int ExtractNameFromData(byte[] data, out string name)
        {
            if (!EnemySyncCodec.TryExtractName(data, out name, out int bodyIndex))
            {
                name = string.Empty;
                return 0;
            }
            return bodyIndex;
        }

        // Position

        public void SendPosition(Vector2 position)
        {
            List<byte> bytes = new();
            bytes.AddRange(BitConverter.GetBytes(position.x));
            bytes.AddRange(BitConverter.GetBytes(position.y));
            QueueMesssage(bytes.ToArray(), NetworkType.Position);
        }

        private void ReceivePosition(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string playerName);
            float xpos = BitConverter.ToSingle(data, startIdx);
            float ypos = BitConverter.ToSingle(data, startIdx + 4);

            Main.Multiplayer.OtherPlayerManager.ReceivePosition(playerName, new Vector2(xpos, ypos));
        }
        
        // Animation

        public void SendAnimation(byte animation)
        {
            QueueMesssage(new byte[] { animation }, NetworkType.Animation);
        }

        private void ReceiveAnimation(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string playerName);
            byte animation = data[startIdx];

            Main.Multiplayer.OtherPlayerManager.ReceiveAnimation(playerName, animation);
        }

        // Direction

        public void SendDirection(bool direction)
        {
            QueueMesssage(BitConverter.GetBytes(direction), NetworkType.Direction);
        }

        private void ReceiveDirection(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string playerName);
            bool directon = BitConverter.ToBoolean(data, startIdx);

            Main.Multiplayer.OtherPlayerManager.ReceiveDirection(playerName, directon);
        }

        // Enter scene

        public void SendEnterScene(string sceneName)
        {
            QueueMesssage(Encoding.UTF8.GetBytes(sceneName), NetworkType.EnterScene);
        }

        private void ReceiveEnterScene(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string playerName);
            string scene = Encoding.UTF8.GetString(data, startIdx, data.Length - startIdx);

            Main.Multiplayer.OtherPlayerManager.ReceiveEnterScene(playerName, scene);
        }

        // Leave scene

        public void SendLeaveScene()
        {
            QueueMesssage(new byte[] { 0 }, NetworkType.LeaveScene);
        }

        private void ReceiveLeaveScene(byte[] data)
        {
            string playerName = Encoding.UTF8.GetString(data);

            Main.Multiplayer.OtherPlayerManager.ReceiveLeaveScene(playerName);
        }

        // Skin

        public void SendSkin(string skinName)
        {
            if (string.IsNullOrEmpty(skinName))
            {
                ModLog.Error("Skin name is invalid");
                skinName = "PENITENT_DEFAULT";
            }

            bool originalSkin = PlayerStatus.IsOriginalSkin(skinName);
            List<byte> bytes = new ();

            if (originalSkin)
            {
                bytes.Add(0);
                bytes.AddRange(Encoding.UTF8.GetBytes(skinName));
            }
            else
            {
                bytes.Add(1);
                bytes.AddRange(Core.ColorPaletteManager.GetColorPaletteById(skinName).texture.EncodeToPNG());
            }

            QueueMesssage(bytes.ToArray(), NetworkType.Skin);
        }

        private void ReceiveSkin(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string playerName);

            PlayerStatus player = Main.Multiplayer.OtherPlayerManager.FindConnectedPlayer(playerName);
            if (player == null) return;

            bool originalSkin = data[startIdx] == 0;
            if (originalSkin)
            {
                string skinName = Encoding.UTF8.GetString(data, startIdx + 1, data.Length - startIdx - 1);
                player.SetSkinTexture(skinName);
            }
            else
            {
                byte[] skinData = new byte[data.Length - startIdx - 1];
                for (int i = 0; i < skinData.Length; i++)
                {
                    skinData[i] = data[startIdx + 1 + i];
                }
                player.SetSkinTexture(skinData);
            }
        }

        // Team

        public void SendTeam(byte team)
        {
            QueueMesssage(new byte[] { team }, NetworkType.Team);
        }

        private void ReceiveTeam(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string playerName);
            byte team = data[startIdx];

            Main.Multiplayer.OtherPlayerManager.ReceiveTeam(playerName, team);
        }

        // Connection

        public void SendConnection()
        {
            // A client will never send a player connection, this is only sent by the server
        }

        private void ReceiveConnection(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string playerName);
            bool connected = BitConverter.ToBoolean(data, startIdx);

            if (connected)
            {
                // Add this player to the list of connected players
                Main.Multiplayer.OtherPlayerManager.AddConnectedPlayer(playerName);
            }
            else
            {
                // Remove this player from the list of connected players
                Main.Multiplayer.OtherPlayerManager.ReceiveLeaveScene(playerName);
                Main.Multiplayer.OtherPlayerManager.RemoveConnectedPlayer(playerName);
            }
            Main.Multiplayer.NotificationManager.DisplayNotification(
                $"{playerName} {Main.Multiplayer.LocalizationHandler.Localize(connected ? "join" : "leave")}");
        }

        // Intro

        public void SendIntro(string room, string player, string password, byte team)
        {
            // Length prefixes are UTF-8 byte counts (protocol 14)
            var bytes = new List<byte>();
            bytes.Add(Protocol.VERSION);
            AppendLengthPrefixedUtf8(bytes, room);
            AppendLengthPrefixedUtf8(bytes, player);
            AppendLengthPrefixedUtf8(bytes, password);
            bytes.Add(team);
            QueueMesssage(bytes.ToArray(), NetworkType.Intro);
        }

        private static void AppendLengthPrefixedUtf8(List<byte> bytes, string value)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(value ?? string.Empty);
            int len = utf8.Length > 255 ? 255 : utf8.Length;
            bytes.Add((byte)len);
            for (int i = 0; i < len; i++)
                bytes.Add(utf8[i]);
        }

        private void ReceiveIntro(byte[] data)
        {
            RefusalType response = (RefusalType)data[0];
            bool success = response == RefusalType.Accepted;

            ModLog.Info($"Established full connection (Success: {success})");

            if (success)
            {
                _connectionStatus = ConnectionStatus.Connected;
                // Protocol 12+: preferred enemy host name after response byte
                if (data.Length > 1)
                {
                    byte len = data[1];
                    if (len > 0 && 2 + len <= data.Length)
                    {
                        _sessionEnemyHostName = Encoding.UTF8.GetString(data, 2, len);
                        ModLog.Info($"[EnemySync] Session preferred host = {_sessionEnemyHostName}");
                    }
                }
            }
            else
            {
                Disconnect();
            }

            OnConnect?.Invoke(success, response);
        }

        private void ReceiveSessionEnemyHost(byte[] data)
        {
            if (data == null || data.Length < 1)
                return;
            byte len = data[0];
            _sessionEnemyHostName = len > 0 && 1 + len <= data.Length
                ? Encoding.UTF8.GetString(data, 1, len)
                : string.Empty;
            ModLog.Info($"[EnemySync] Session preferred host updated = {_sessionEnemyHostName}");
            Main.Multiplayer.EnemyManager?.OnPlayersInSceneChanged();
        }

        // Progress

        public void SendProgress(ProgressUpdate progress)
        {
            if (!progress.ShouldSyncProgress(Main.Multiplayer.config))
                return;

            List<byte> bytes = new ();
            bytes.Add((byte)progress.Type);
            bytes.Add(progress.Value);
            bytes.AddRange(Encoding.UTF8.GetBytes(progress.Id));

            QueueMesssage(bytes.ToArray(), NetworkType.Progress);
        }

        private void ReceiveProgress(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string playerName);
            ProgressType progressType = (ProgressType)data[startIdx];
            byte progressValue = data[startIdx + 1];
            string progressId = Encoding.UTF8.GetString(data, startIdx + 2, data.Length - startIdx - 2);

            ProgressUpdate progress = new ProgressUpdate(progressId, progressType, progressValue);
            Main.Multiplayer.ProgressManager.ReceiveProgress(progress);
            Main.Multiplayer.ProcessRecievedStat(playerName, progress);

            if (playerName != "*")
                Main.Multiplayer.NotificationManager.DisplayProgressNotification(playerName, progress);
        }

        // Attack

        public void SendAttack(string hitPlayerName, AttackType attackType, byte damageAmount)
        {
            List<byte> bytes = new ();
            bytes.Add((byte)attackType);
            bytes.Add(damageAmount);
            bytes.AddRange(Encoding.UTF8.GetBytes(hitPlayerName));

            QueueMesssage(bytes.ToArray(), NetworkType.Attack);
        }

        private void ReceiveAttack(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string attackerName);
            AttackType attackType = (AttackType)data[startIdx];
            byte damageAmount = data[startIdx + 1];
            string receiverName = Encoding.UTF8.GetString(data, startIdx + 2, data.Length - startIdx - 2);

            Main.Multiplayer.AttackManager.ReceiveAttack(attackerName, receiverName, attackType, damageAmount);
        }

        // Effect

        public void SendEffect(EffectType effectType)
        {
            QueueMesssage(new byte[] { (byte)effectType }, NetworkType.Effect);
        }

        private void ReceiveEffect(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string playerName);
            EffectType effectType = (EffectType)data[startIdx];

            Main.Multiplayer.AttackManager.ReceiveEffect(playerName, effectType);
        }

        // Ping

        public void SendPing(float time, ushort ping)
        {
            var bytes = new List<byte>();
            bytes.AddRange(BitConverter.GetBytes(time));
            bytes.AddRange(BitConverter.GetBytes(ping));

            QueueMesssage(bytes.ToArray(), NetworkType.Ping);
        }

        private void ReceivePing(byte[] data)
        {
            float time = BitConverter.ToSingle(data, 0);

            int idx = 4;
            while (idx < data.Length)
            {
                byte length = data[idx];
                string name = Encoding.UTF8.GetString(data, idx + 1, length);
                ushort ping = BitConverter.ToUInt16(data, idx + 1 + length);
                idx += 1 + length + 2;

                Main.Multiplayer.OtherPlayerManager.ReceivePing(name, ping);
            }

            Main.Multiplayer.PingManager.ReceivePing(time);
        }

        // Enemy sync — protocol 16 bodies via EnemySyncCodec; name-prefixed by the server

        public void SendEnemySnapshot(int netId, string enemyTypeId, Vector2 position, float life, bool alive, bool facingRight, bool attacking, bool parryable, bool despawned, bool executable, int animHash, float animTime, float hostTime, int spawnKey, uint hostTerm, ushort generation, uint sequence, int sceneHash)
        {
            QueueMesssage(EnemySyncCodec.BuildEnemyBody(
                netId, enemyTypeId, position.x, position.y, life, alive, facingRight, attacking, parryable, despawned, executable,
                animHash, animTime, hostTime, spawnKey, includeTypeId: true, sceneHash, hostTerm, generation, sequence), NetworkType.EnemySnapshot);
        }

        private void ReceiveEnemySnapshot(byte[] data)
        {
            int idx = ExtractNameFromData(data, out string sender);
            if (!EnemySyncCodec.TryReadEnemyBody(data, idx, includeTypeId: true,
                    out int sceneHash, out uint hostTerm, out ushort generation, out uint sequence,
                    out int netId, out string enemyTypeId, out float x, out float y, out float life,
                    out bool alive, out bool facingRight, out bool attacking, out bool parryable, out bool despawned,
                    out bool executable, out int animHash, out float animTime, out float hostTime, out int spawnKey))
                return;
            Main.Multiplayer.EnemyManager.ReceiveSnapshot(sender, netId, enemyTypeId, new Vector2(x, y), life, alive, facingRight, attacking, parryable, despawned, executable, animHash, animTime, hostTime, spawnKey, sceneHash, hostTerm, generation, sequence);
        }

        public void SendEnemyState(int netId, Vector2 position, float life, bool alive, bool facingRight, bool attacking, bool parryable, bool despawned, bool executable, int animHash, float animTime, float hostTime, int spawnKey, uint hostTerm, ushort generation, uint sequence, int sceneHash)
        {
            QueueMesssage(EnemySyncCodec.BuildEnemyBody(
                netId, null, position.x, position.y, life, alive, facingRight, attacking, parryable, despawned, executable,
                animHash, animTime, hostTime, spawnKey, includeTypeId: false, sceneHash, hostTerm, generation, sequence), NetworkType.EnemyState);
        }

        private void ReceiveEnemyState(byte[] data)
        {
            int idx = ExtractNameFromData(data, out string sender);
            if (!EnemySyncCodec.TryReadEnemyBody(data, idx, includeTypeId: false,
                    out int sceneHash, out uint hostTerm, out ushort generation, out uint sequence,
                    out int netId, out _, out float x, out float y, out float life,
                    out bool alive, out bool facingRight, out bool attacking, out bool parryable, out bool despawned,
                    out bool executable, out int animHash, out float animTime, out float hostTime, out int spawnKey))
                return;
            Main.Multiplayer.EnemyManager.ReceiveState(sender, netId, new Vector2(x, y), life, alive, facingRight, attacking, parryable, despawned, executable, animHash, animTime, hostTime, spawnKey, sceneHash, hostTerm, generation, sequence);
        }

        public void SendEnemyDamage(int netId, float amount, Vector2 hitPos, string enemyTypeId, byte damageType, byte damageElement, float force, uint attackInstanceId, EnemyHitFlags hitFlags, uint hostTerm, ushort generation, int sceneHash)
        {
            QueueMesssage(EnemySyncCodec.BuildDamage(
                netId, amount, hitPos.x, hitPos.y, damageType, damageElement, force,
                attackInstanceId, hitFlags, enemyTypeId, sceneHash, hostTerm, generation), NetworkType.EnemyDamage);
        }

        private void ReceiveEnemyDamage(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string attackerName);
            if (!EnemySyncCodec.TryReadDamage(data, startIdx,
                    out int sceneHash, out uint hostTerm, out ushort generation,
                    out int netId, out float amount, out float hitX, out float hitY,
                    out byte damageType, out byte damageElement, out float force,
                    out uint attackInstanceId, out EnemyHitFlags hitFlags, out string enemyTypeId))
                return;
            Main.Multiplayer.EnemyManager.ReceiveDamage(netId, amount, attackerName, new Vector2(hitX, hitY), enemyTypeId, damageType, damageElement, force, attackInstanceId, hitFlags, sceneHash, hostTerm, generation);
        }

        public void SendEnemyDeath(int netId, Vector2 deathPos, string enemyTypeId, int spawnKey, uint hostTerm, ushort generation, uint sequence, int sceneHash)
        {
            QueueMesssage(EnemySyncCodec.BuildDeath(
                netId, deathPos.x, deathPos.y, enemyTypeId, spawnKey, sceneHash, hostTerm, generation, sequence), NetworkType.EnemyDeath);
        }

        private void ReceiveEnemyDeath(byte[] data)
        {
            int startIdx = ExtractNameFromData(data, out string sender);
            if (!EnemySyncCodec.TryReadDeath(data, startIdx,
                    out int sceneHash, out uint hostTerm, out ushort generation, out uint sequence,
                    out int netId, out float x, out float y, out int spawnKey, out string enemyTypeId))
                return;
            Main.Multiplayer.EnemyManager.ReceiveDeath(sender, netId, new Vector2(x, y), enemyTypeId, spawnKey, sceneHash, hostTerm, generation, sequence);
        }

        public void SendEnemySyncRequest()
        {
            QueueMesssage(new byte[] { 0 }, NetworkType.EnemySyncRequest);
        }

        private void ReceiveEnemySyncRequest(byte[] data)
        {
            ExtractNameFromData(data, out string requester);
            Main.Multiplayer.EnemyManager.ReceiveSyncRequest(requester);
        }

        public void SendEnemyPlayerHit(string receiverName, float damageAmount, int enemyNetId, byte damageType, byte damageElement, float force, uint attackInstanceId, Vector2 direction, EnemyHitFlags hitFlags, uint hostTerm, int sceneHash)
        {
            QueueMesssage(EnemySyncCodec.BuildPlayerHit(
                receiverName, damageAmount, enemyNetId, damageType, damageElement, force,
                attackInstanceId, direction.x, direction.y, hitFlags, sceneHash, hostTerm), NetworkType.EnemyPlayerHit);
        }

        private void ReceiveEnemyPlayerHit(byte[] data)
        {
            int idx = ExtractNameFromData(data, out string sender);
            if (!EnemySyncCodec.TryReadPlayerHit(data, idx,
                    out int sceneHash, out uint hostTerm, out string receiver,
                    out float amount, out int enemyNetId, out byte damageType, out byte damageElement,
                    out float force, out uint attackInstanceId, out float dirX, out float dirY,
                    out EnemyHitFlags hitFlags))
                return;
            Main.Multiplayer.EnemyManager.ReceiveEnemyPlayerHit(sender, receiver, amount, enemyNetId, damageType, damageElement, force, attackInstanceId, new Vector2(dirX, dirY), hitFlags, sceneHash, hostTerm);
        }

        public void SendEnemyParried(int netId, uint hostTerm, int sceneHash)
        {
            QueueMesssage(EnemySyncCodec.BuildEnemyParried(netId, sceneHash, hostTerm), NetworkType.EnemyParried);
        }

        private void ReceiveEnemyParried(byte[] data)
        {
            int idx = ExtractNameFromData(data, out string sender);
            if (!EnemySyncCodec.TryReadEnemyParried(data, idx, out int sceneHash, out uint hostTerm, out int netId))
                return;
            Main.Multiplayer.EnemyManager.ReceiveEnemyParried(sender, netId, sceneHash, hostTerm);
        }

        public void SendEnemySyncDone(int liveCount, uint hostTerm, int sceneHash)
        {
            QueueMesssage(EnemySyncCodec.BuildEnemySyncDone(liveCount, sceneHash, hostTerm), NetworkType.EnemySyncDone);
        }

        private void ReceiveEnemySyncDone(byte[] data)
        {
            int idx = ExtractNameFromData(data, out string sender);
            if (!EnemySyncCodec.TryReadEnemySyncDone(data, idx, out int sceneHash, out uint hostTerm, out int liveCount))
                return;
            Main.Multiplayer.EnemyManager.ReceiveEnemySyncDone(sender, liveCount, sceneHash, hostTerm);
        }

        public void SendEnemyExecuted(int netId, uint hostTerm, int sceneHash)
        {
            QueueMesssage(EnemySyncCodec.BuildEnemyExecuted(netId, sceneHash, hostTerm), NetworkType.EnemyExecuted);
        }

        private void ReceiveEnemyExecuted(byte[] data)
        {
            int idx = ExtractNameFromData(data, out string sender);
            if (!EnemySyncCodec.TryReadEnemyExecuted(data, idx, out int sceneHash, out uint hostTerm, out int netId))
                return;
            Main.Multiplayer.EnemyManager.ReceiveEnemyExecuted(sender, netId, sceneHash, hostTerm);
        }

        public void SendPlayerExecutionAnim(int netId, int stateHash, float normalizedTime, uint hostTerm, int sceneHash)
        {
            QueueMesssage(EnemySyncCodec.BuildPlayerExecutionAnim(netId, stateHash, normalizedTime, sceneHash, hostTerm), NetworkType.PlayerExecutionAnim);
        }

        private void ReceivePlayerExecutionAnim(byte[] data)
        {
            int idx = ExtractNameFromData(data, out string sender);
            if (!EnemySyncCodec.TryReadPlayerExecutionAnim(data, idx, out int sceneHash, out uint hostTerm, out int netId, out int stateHash, out float normalizedTime))
                return;
            Main.Multiplayer.EnemyManager.ReceivePlayerExecutionAnim(sender, netId, stateHash, normalizedTime, sceneHash, hostTerm);
        }

        private void ReceiveSceneEnemyHost(byte[] data)
        {
            if (!EnemySyncCodec.TryReadSceneEnemyHost(data, 0, out string scene, out uint hostTerm, out string hostName))
                return;
            ModLog.Info($"[EnemySync] Scene host for '{scene}' → '{hostName}' term={hostTerm}");
            Main.Multiplayer.EnemyManager?.ReceiveSceneHost(scene, hostName, hostTerm);
        }

        // Maybe replace name with entire ConnectInfo
        public delegate void ConnectDelegate(bool success, RefusalType refusal);
        public event ConnectDelegate OnConnect;
    }
}
