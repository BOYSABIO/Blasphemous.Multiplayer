using Blasphemous.Multiplayer.Common;
using Blasphemous.Multiplayer.Common.Enums;
using Blasphemous.Multiplayer.Common.Networking;
using Blasphemous.Multiplayer.Server.Models;
using SimpleTCP;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Blasphemous.Multiplayer.Server;

public class Server
{
    private readonly int _maxPlayers;
    private readonly string _password;

    private SimpleTcpServer server;
    private Dictionary<string, PlayerInfo> connectedPlayers;
    /// <summary>Preferred enemy-AI host — first accepted connection (server operator if they join first).</summary>
    private string _sessionEnemyHostName = string.Empty;
    /// <summary>Per-connection TCP frame carry buffer (TCP does not preserve message boundaries).</summary>
    private readonly Dictionary<string, List<byte>> _receiveBuffers = new();
    /// <summary>Elected scene host per "room|scene" key.</summary>
    private readonly Dictionary<string, SceneHostState> _sceneHosts = new();
    /// <summary>Persisted enemy deaths per "room|scene" — replayed on host migration.</summary>
    private readonly Dictionary<string, List<SceneDeathRecord>> _sceneDeaths = new();

    private struct SceneHostState
    {
        public string HostName;
        public uint Term;
    }

    private struct SceneDeathRecord
    {
        public int NetId;
        public byte[] Body;
    }

    public Server(int maxPlayers, string password)
    {
        // Change how this works later
        _maxPlayers = maxPlayers;
        _password = password;
    }

    public Dictionary<string, PlayerInfo> getPlayers()
    {
        return connectedPlayers;
    }

    public bool DelayDisabled
    {
        get => server != null && server.DelayDisabled;
        set
        {
            if (server != null)
                server.DelayDisabled = value;
        }
    }

    public bool Start(int port)
    {
        try
        {
            server = new SimpleTcpServer();
            server.ClientConnected += clientConnected;
            server.ClientDisconnected += clientDisconnected;
            server.DataReceived += Receive;
            server.Start(port);
            server.DelayDisabled = true;
        }
        catch (System.Net.Sockets.SocketException)
        {
            return false;
        }

        connectedPlayers = new Dictionary<string, PlayerInfo>();
        _sessionEnemyHostName = string.Empty;
        _receiveBuffers.Clear();
        _sceneHosts.Clear();
        _sceneDeaths.Clear();
        return true;
    }

    private void Send(string ip, byte[] data, NetworkType dataType)
    {
        if (data != null && data.Length > 0)
        {
            try
            {
                server.Send(ip, FrameCodec.Wrap((byte)dataType, data));
            }
            catch (Exception)
            {
                Logger.Error("Couldn't send data to " + ip + "!");
            }
        }
    }

    // Data should be formatted as length length type data
    private void Receive(object sender, DataReceivedEventArgs e)
    {
        if (!_receiveBuffers.TryGetValue(e.ip, out List<byte> carry))
        {
            carry = new List<byte>();
            _receiveBuffers[e.ip] = carry;
        }

        var frames = FrameCodec.Drain(e.data, carry, msg => Logger.Error(msg));
        foreach (var frame in frames)
            processDataReceived((NetworkType)frame.Type, frame.Payload);

        void processDataReceived(NetworkType type, byte[] data)
        {
            switch (type)
            {
                case NetworkType.Position:      ReceivePosition(e.ip, data); break;
                case NetworkType.Animation:     ReceiveAnimation(e.ip, data); break;
                case NetworkType.Direction:     ReceiveDirection(e.ip, data); break;
                case NetworkType.EnterScene:    receivePlayerEnterScene(e.ip, data); break;
                case NetworkType.LeaveScene:    receivePlayerLeaveScene(e.ip, data); break;
                case NetworkType.Skin:          receivePlayerSkin(e.ip, data); break;
                case NetworkType.Team:          receivePlayerTeam(e.ip, data); break;
                case NetworkType.Intro:         receivePlayerIntro(e.ip, data); break;
                case NetworkType.Progress:      receivePlayerProgress(e.ip, data); break;
                case NetworkType.Attack:        receivePlayerAttack(e.ip, data); break;
                case NetworkType.Effect:        receivePlayerEffect(e.ip, data); break;
                case NetworkType.Ping:          ReceivePing(e.ip, data); break;
                case NetworkType.EnemySnapshot: ReceiveEnemyAuthorityRelay(e.ip, data, NetworkType.EnemySnapshot); break;
                case NetworkType.EnemyState:    ReceiveEnemyAuthorityRelay(e.ip, data, NetworkType.EnemyState); break;
                case NetworkType.EnemyDamage:   ReceiveEnemyDamageRelay(e.ip, data); break;
                case NetworkType.EnemyDeath:    ReceiveEnemyDeathRelay(e.ip, data); break;
                case NetworkType.EnemySyncRequest: ReceiveEnemySyncRequestRelay(e.ip, data); break;
                case NetworkType.EnemyPlayerHit: ReceiveEnemyAuthorityRelay(e.ip, data, NetworkType.EnemyPlayerHit); break;
                case NetworkType.SessionEnemyHost: break; // server → clients only
                case NetworkType.SceneEnemyHost: break; // server → clients only
                case NetworkType.EnemyParried: ReceiveEnemyParriedRelay(e.ip, data); break;
                case NetworkType.EnemySyncDone: ReceiveEnemyAuthorityRelay(e.ip, data, NetworkType.EnemySyncDone); break;
                case NetworkType.EnemyExecuted: ReceiveEnemyExecutedRelay(e.ip, data); break;
                case NetworkType.PlayerExecutionAnim: ReceivePlayerExecutionAnimRelay(e.ip, data); break;
                default:
                    Logger.Error($"Data type '{type}' is not valid"); break;
            }
        }
    }

    private void clientConnected(object sender, ClientConnectionEventArgs e)
    {
        Logger.Info("Client connected at " + e.ip);
    }

    private void clientDisconnected(object sender, ClientConnectionEventArgs e)
    {
        Logger.Info("Client disconnected at " + e.ip);

        // Make sure this client was actually connected, not just rejected from server
        if (!connectedPlayers.ContainsKey(e.ip))
        {
            _receiveBuffers.Remove(e.ip);
            return;
        }

        string leavingName = connectedPlayers[e.ip].name;
        string leavingRoom = connectedPlayers[e.ip].room;
        string leavingScene = connectedPlayers[e.ip].sceneName;

        // Send that this player has disconnected & remove them
        sendPlayerConnection(e.ip, false);
        connectedPlayers.Remove(e.ip);
        _receiveBuffers.Remove(e.ip);
        Core.removeUnusedGameData(connectedPlayers);

        if (leavingName == _sessionEnemyHostName)
        {
            _sessionEnemyHostName = connectedPlayers.Count > 0
                ? connectedPlayers.Values.First().name
                : string.Empty;
            BroadcastSessionEnemyHost();
            Logger.Info($"Session enemy host left → now '{_sessionEnemyHostName}'");
        }

        RecalculateSceneHost(leavingRoom, leavingScene);
    }

    private PlayerInfo getCurrentPlayer(string ip)
    {
        if (connectedPlayers.ContainsKey(ip))
            return connectedPlayers[ip];

        Logger.Warn("Data for " + ip + " has not been created yet!");
        return new PlayerInfo(string.Empty, 1);
    }

    private List<byte> addPlayerNameToData(string name)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);

        List<byte> data = new List<byte>();
        data.Add((byte)nameBytes.Length);
        data.AddRange(nameBytes);
        return data;
    }

    // Position

    private void SendPosition(string playerIp)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip && current.isInSameScene(connectedPlayers[ip]))
            {
                // Send this player's updated position
                Send(ip, GetPositionPacket(current), NetworkType.Position);
            }
        }
    }

    private void ReceivePosition(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        current.xPos = BitConverter.ToSingle(data, 0);
        current.yPos = BitConverter.ToSingle(data, 4);

        SendPosition(playerIp);
    }

    private byte[] GetPositionPacket(PlayerInfo player)
    {
        List<byte> bytes = addPlayerNameToData(player.name);
        bytes.AddRange(BitConverter.GetBytes(player.xPos));
        bytes.AddRange(BitConverter.GetBytes(player.yPos));
        return bytes.ToArray();
    }

    // Animation

    private void SendAnimation(string playerIp)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip && current.isInSameScene(connectedPlayers[ip]))
            {
                // Send this player's updated animation
                Send(ip, GetAnimationPacket(current), NetworkType.Animation);
            }
        }
    }

    private void ReceiveAnimation(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        current.animation = data[0];

        SendAnimation(playerIp);
    }

    private byte[] GetAnimationPacket(PlayerInfo player)
    {
        List<byte> bytes = addPlayerNameToData(player.name);
        bytes.Add(player.animation);
        return bytes.ToArray();
    }

    // Direction

    private void SendDirection(string playerIp)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip && current.isInSameScene(connectedPlayers[ip]))
            {
                // Send this player's updated direction
                Send(ip, GetDirectionPacket(current), NetworkType.Direction);
            }
        }
    }

    private void ReceiveDirection(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        current.facingDirection = BitConverter.ToBoolean(data);

        SendDirection(playerIp);
    }

    private byte[] GetDirectionPacket(PlayerInfo player)
    {
        List<byte> bytes = addPlayerNameToData(player.name);
        bytes.AddRange(BitConverter.GetBytes(player.facingDirection));
        return bytes.ToArray();
    }

    // Enter scene

    private void sendPlayerEnterScene(string playerIp) // Optimize these send functions to combine them together
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip)
            {
                // Send that this player has entered a new scene
                Send(ip, getScenePacket(current), NetworkType.EnterScene);

                if (current.isInSameScene(connectedPlayers[ip]))
                {
                    // If in same scene, also send position data to each one
                    Send(ip, GetPositionPacket(current), NetworkType.Position);
                    Send(ip, GetAnimationPacket(current), NetworkType.Animation);
                    Send(ip, GetDirectionPacket(current), NetworkType.Direction);

                    Send(playerIp, GetPositionPacket(connectedPlayers[ip]), NetworkType.Position);
                    Send(playerIp, GetAnimationPacket(connectedPlayers[ip]), NetworkType.Animation);
                    Send(playerIp, GetDirectionPacket(connectedPlayers[ip]), NetworkType.Direction);
                }
            }
        }
    }

    private void receivePlayerEnterScene(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        string previousScene = current.sceneName;
        current.sceneName = Encoding.UTF8.GetString(data);

        sendPlayerEnterScene(playerIp);
        if (!string.IsNullOrEmpty(previousScene) && previousScene != current.sceneName)
            RecalculateSceneHost(current.room, previousScene);
        RecalculateSceneHost(current.room, current.sceneName);
    }

    private byte[] getScenePacket(PlayerInfo player)
    {
        List<byte> bytes = addPlayerNameToData(player.name);
        bytes.AddRange(Encoding.UTF8.GetBytes(player.sceneName));
        return bytes.ToArray();
    }

    // Leave scene

    private void sendPlayerLeaveScene(string playerIp)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        current.xPos = 0;
        current.yPos = 0;
        current.animation = 0;
        current.facingDirection = false;

        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip)
            {
                // Send that this player has left their old scene
                Send(ip, Encoding.UTF8.GetBytes(current.name), NetworkType.LeaveScene);
            }
        }
    }

    private void receivePlayerLeaveScene(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        string leftScene = current.sceneName;
        string room = current.room;

        sendPlayerLeaveScene(playerIp);
        current.sceneName = "";
        RecalculateSceneHost(room, leftScene);
    }

    // Skin

    private void sendPlayerSkin(string playerIp)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip)
            {
                // Send this player's updated skin
                Send(ip, getSkinPacket(current), NetworkType.Skin);
            }
        }
    }

    private void receivePlayerSkin(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        current.skin = data;

        sendPlayerSkin(playerIp);
    }

    private byte[] getSkinPacket(PlayerInfo player)
    {
        List<byte> bytes = addPlayerNameToData(player.name);
        bytes.AddRange(player.skin);
        return bytes.ToArray();
    }

    // Team

    private void sendPlayerTeam(string playerIp)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip)
            {
                Send(ip, getTeamPacket(current), NetworkType.Team);
            }
        }

        // Send all of the server data to this player for them to merge
        Logger.Info("Sending all server data to " + playerIp);
        for (byte i = 0; i < TeamInfo.NUMBER_OF_PROGRESS_TYPES; i++)
        {
            Dictionary<string, byte> progressSet = Core.getTeamData(current.team).GetTeamProgressSet(i);
            foreach (string id in progressSet.Keys)
            {
                byte value = progressSet[id];
                if (i == 6 && id == "FLASK")
                {
                    Logger.Info("Send all server flask: " + value);
                    value -= Core.getTeamData(current.team).GetTeamProgressValue(6, "FLASKHEALTH");
                    Logger.Info("Send all send flask: " + value);
                }
                Send(playerIp, getProgressPacket("*", i, value, id), NetworkType.Progress);
            }
        }
    }

    private void receivePlayerTeam(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        current.team = data[0];

        sendPlayerTeam(playerIp);
        Core.removeUnusedGameData(connectedPlayers);
    }

    private byte[] getTeamPacket(PlayerInfo player)
    {
        List<byte> bytes = addPlayerNameToData(player.name);
        bytes.Add(player.team);
        return bytes.ToArray();
    }

    // Connection

    private void sendPlayerConnection(string playerIp, bool connected)
    {
        // Send message to all other connected ips
        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip)
            {
                Send(ip, getConnectionPacket(current, connected), NetworkType.Connection);
            }
        }
    }

    private byte[] getConnectionPacket(PlayerInfo player, bool connected)
    {
        List<byte> bytes = addPlayerNameToData(player.name);
        bytes.AddRange(BitConverter.GetBytes(connected));
        return bytes.ToArray();
    }

    // Intro

    private void sendPlayerIntro(string playerIp, RefusalType response)
    {
        Send(playerIp, getIntroPacket((byte)response), NetworkType.Intro);

        // Only send rest of data if successful connection
        if (response > 0)
            return;

        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip)
            {
                // Send all other connected players and their important data
                Send(playerIp, getConnectionPacket(connectedPlayers[ip], true), NetworkType.Connection);
                Send(playerIp, getSkinPacket(connectedPlayers[ip]), NetworkType.Skin);
                Send(playerIp, getTeamPacket(connectedPlayers[ip]), NetworkType.Team);
                if (connectedPlayers[ip].sceneName != "")
                {
                    Send(playerIp, getScenePacket(connectedPlayers[ip]), NetworkType.EnterScene);
                    if (current.isInSameScene(connectedPlayers[ip]))
                    {
                        Send(playerIp, GetPositionPacket(connectedPlayers[ip]), NetworkType.Position);
                        Send(playerIp, GetAnimationPacket(connectedPlayers[ip]), NetworkType.Animation);
                        Send(playerIp, GetDirectionPacket(connectedPlayers[ip]), NetworkType.Direction);
                    }
                }
            }
        }
    }

    private void receivePlayerIntro(string playerIp, byte[] data)
    {
        int idx = 0;

        // Ensure the server doesn't have max number of players
        if (connectedPlayers.Count >= _maxPlayers)
        {
            Logger.Warn("Player connection rejected: Player limit reached");
            sendPlayerIntro(playerIp, RefusalType.PlayerLimit);
            return;
        }

        // Ensure there are no duplicate ips
        if (connectedPlayers.ContainsKey(playerIp))
        {
            Logger.Warn("Player connection rejected: Duplicate ip address");
            sendPlayerIntro(playerIp, RefusalType.DuplicateIp);
            return;
        }

        byte protocol = data[idx++];

        // Ensure the protocol version matches
        if (protocol != Protocol.VERSION)
        {
            Logger.Warn("Player connection rejected: Protocol version doesn't match");
            sendPlayerIntro(playerIp, RefusalType.Protocol);
            return;
        }

        // Length prefixes are UTF-8 byte counts (protocol 14)
        byte roomLength = data[idx];
        if (idx + 1 + roomLength > data.Length)
        {
            sendPlayerIntro(playerIp, RefusalType.Protocol);
            return;
        }
        string room = Encoding.UTF8.GetString(data, idx + 1, roomLength);
        idx += roomLength + 1;

        byte nameLength = data[idx];
        if (idx + 1 + nameLength > data.Length)
        {
            sendPlayerIntro(playerIp, RefusalType.Protocol);
            return;
        }
        string name = Encoding.UTF8.GetString(data, idx + 1, nameLength);
        idx += nameLength + 1;

        // Ensure there are no duplicate names
        foreach (PlayerInfo player in connectedPlayers.Values)
        {
            if (player.name == name)
            {
                Logger.Warn("Player connection rejected: Duplicate name");
                sendPlayerIntro(playerIp, RefusalType.DuplicateName);
                return;
            }
        }

        byte passwordLength = data[idx];
        if (idx + 1 + passwordLength > data.Length)
        {
            sendPlayerIntro(playerIp, RefusalType.Protocol);
            return;
        }
        string password = passwordLength == 0 ? null : Encoding.UTF8.GetString(data, idx + 1, passwordLength);
        idx += passwordLength + 1;

        // Ensure the password is correct
        if (!string.IsNullOrEmpty(_password) && (password == null || password != _password))
        {
            Logger.Warn("Player connection rejected: Incorrect password");
            sendPlayerIntro(playerIp, RefusalType.Password);
            return;
        }

        if (idx >= data.Length)
        {
            sendPlayerIntro(playerIp, RefusalType.Protocol);
            return;
        }
        byte team = data[idx];

        // Add new connected player
        Logger.Info("Player connection accepted");
        PlayerInfo newPlayer = new PlayerInfo(name, team, room);
        connectedPlayers.Add(playerIp, newPlayer);

        // First accepted connection becomes preferred enemy-AI host (server operator joins first)
        bool newlyPreferred = false;
        if (string.IsNullOrEmpty(_sessionEnemyHostName))
        {
            _sessionEnemyHostName = name;
            newlyPreferred = true;
            Logger.Info($"Session enemy host set to '{_sessionEnemyHostName}'");
        }

        sendPlayerConnection(playerIp, true);
        sendPlayerIntro(playerIp, RefusalType.Accepted);

        if (newlyPreferred)
            BroadcastSessionEnemyHost();
    }

    private byte[] getIntroPacket(byte response)
    {
        // Protocol 12+: Accepted intro includes preferred enemy-host name
        var bytes = new List<byte> { response };
        if (response == (byte)RefusalType.Accepted)
        {
            byte[] nameBytes = Encoding.UTF8.GetBytes(_sessionEnemyHostName ?? string.Empty);
            bytes.Add((byte)nameBytes.Length);
            bytes.AddRange(nameBytes);
        }
        return bytes.ToArray();
    }

    private void BroadcastSessionEnemyHost()
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(_sessionEnemyHostName ?? string.Empty);
        var body = new List<byte> { (byte)nameBytes.Length };
        body.AddRange(nameBytes);
        byte[] packet = body.ToArray();
        foreach (string ip in connectedPlayers.Keys)
            Send(ip, packet, NetworkType.SessionEnemyHost);
    }

    // Progress

    private void sendPlayerProgress(string playerIp, byte type, byte value, string id)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip && current.team == getCurrentPlayer(ip).team)
            {
                Send(ip, getProgressPacket(current.name, type, value, id), NetworkType.Progress);
            }
        }
    }

    private void receivePlayerProgress(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        byte progressType = data[0];
        byte progressValue = data[1];
        string progressId = Encoding.UTF8.GetString(data, 2, data.Length - 2);

        // Add the progress to the server data, and if it's new send it to the rest of the players
        if (!Core.getTeamData(current.team).AddTeamProgress(progressId, progressType, progressValue))
        {
            Logger.ProgressBad($"Received duplicated or inferior progress from {current.name}: {progressId}, Type {progressType}, Value {progressValue}");
            return;
        }

        if (progressType >= 0 && progressType <= 5)
        {
            // Item
            Logger.ProgressGood($"{(progressValue == 0 ? "Received new" : "Lost an")} item from {current.name}: {progressId}");
        }
        else if (progressType == 6)
        {
            // Stat
            Logger.ProgressGood($"Received new stat upgrade from {current.name}: {progressId} level {progressValue + 1}");
        }
        else if (progressType == 7)
        {
            // Skill
            Logger.ProgressGood($"Received new skill from {current.name}: {progressId}");
        }
        else if (progressType == 8)
        {
            // Map cell
            Logger.ProgressGood($"Received new map cell from {current.name}: {progressId}");
        }
        else if (progressType == 9)
        {
            // Flag
            Logger.ProgressGood($"Received new flag from {current.name}: {progressId}");
        }
        else if (progressType == 10)
        {
            // Pers. object
            Logger.ProgressGood($"Received new pers. object from {current.name}: {progressId}");
        }
        else if (progressType == 11)
        {
            // Teleport
            Logger.ProgressGood($"Received new teleport location from {current.name}: {progressId}");
        }
        else if (progressType == 12)
        {
            // Church donation
            Logger.ProgressGood($"Received new tear donation from {current.name}: {progressValue}");
        }
        else if (progressType == 13)
        {
            // Miriam status
            Logger.ProgressGood($"Received new miriam status from {current.name}: {progressId}");
        }

        // If this is a stat upgrade, might have to do something extra with flask/flaskhealth
        if (progressType == 6)
        {
            if (progressId == "FLASK")
            {
                Logger.Info("Received flask level: " + progressValue);
                byte flaskHealthUpgrades = Core.getTeamData(current.team).GetTeamProgressValue(6, "FLASKHEALTH");
                progressValue -= flaskHealthUpgrades;
                Logger.Info("Flask level sent out: " + progressValue);
            }
            else if (progressId == "FLASKHEALTH")
            {
                byte flaskUpgrades = Core.getTeamData(current.team).GetTeamProgressValue(6, "FLASK");
                Logger.Info("Flask level stored: " + flaskUpgrades);
                Logger.Info("Flask level sent: " + (byte)(flaskUpgrades - progressValue));
                sendPlayerProgress(playerIp, 6, (byte)(flaskUpgrades - progressValue), "FLASK");
            }
        }

        sendPlayerProgress(playerIp, progressType, progressValue, progressId);
    }

    private byte[] getProgressPacket(string nameOrStar, byte type, byte value, string id)
    {
        List<byte> bytes = addPlayerNameToData(nameOrStar);
        bytes.Add(type);
        bytes.Add(value);
        bytes.AddRange(Encoding.UTF8.GetBytes(id));
        return bytes.ToArray();
    }

    // Attack

    private void sendPlayerAttack(string playerIp, byte[] attackData)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip && current.isInSameScene(connectedPlayers[ip]))
            {
                // Send this player's attack
                Send(ip, getAttackPacket(current, attackData), NetworkType.Attack);
            }
        }
    }

    private void receivePlayerAttack(string playerIp, byte[] data)
    {
        sendPlayerAttack(playerIp, data);
    }

    private byte[] getAttackPacket(PlayerInfo player, byte[] attackData)
    {
        List<byte> bytes = addPlayerNameToData(player.name);
        bytes.AddRange(attackData);
        return bytes.ToArray();
    }

    // Effect

    private void sendPlayerEffect(string playerIp, byte effect)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip && current.isInSameScene(connectedPlayers[ip]))
            {
                // Send this player's attack
                Send(ip, getEffectPacket(current, effect), NetworkType.Effect);
            }
        }
    }

    private void receivePlayerEffect(string playerIp, byte[] data)
    {
        sendPlayerEffect(playerIp, data[0]);
    }

    private byte[] getEffectPacket(PlayerInfo player, byte effect)
    {
        List<byte> bytes = addPlayerNameToData(player.name);
        bytes.Add(effect);
        return bytes.ToArray();
    }

    // Ping

    private void SendPing(string playerIp, float time)
    {
        var bytes = new List<byte>();
        bytes.AddRange(BitConverter.GetBytes(time));

        foreach (var player in getPlayers())
        {
            if (player.Key == playerIp)
                continue;

            string name = player.Value.name;
            ushort ping = player.Value.ping;

            bytes.Add((byte)name.Length);
            bytes.AddRange(Encoding.UTF8.GetBytes(name));
            bytes.AddRange(BitConverter.GetBytes(ping));
        }

        Send(playerIp, bytes.ToArray(), NetworkType.Ping);
    }

    private void ReceivePing(string playerIp, byte[] data)
    {
        float time = BitConverter.ToSingle(data, 0);
        ushort ping = BitConverter.ToUInt16(data, 4);

        PlayerInfo current = getCurrentPlayer(playerIp);
        current.ping = ping;

        SendPing(playerIp, time);
    }

    // Enemy sync — room+scene scoped, role-gated relay

    private static string SceneKey(string room, string scene)
        => (room ?? string.Empty) + "|" + (scene ?? string.Empty);

    private void RecalculateSceneHost(string room, string scene)
    {
        if (string.IsNullOrEmpty(scene))
            return;

        string key = SceneKey(room, scene);
        var present = connectedPlayers.Values
            .Where(p => p.sceneName == scene && (string.IsNullOrEmpty(room) || p.room == room))
            .Select(p => p.name)
            .ToList();

        if (present.Count == 0)
        {
            _sceneHosts.Remove(key);
            _sceneDeaths.Remove(key);
            return;
        }

        string previousHost = _sceneHosts.TryGetValue(key, out SceneHostState existingHost)
            ? existingHost.HostName
            : string.Empty;

        string resolved;
        if (!string.IsNullOrEmpty(_sessionEnemyHostName) && present.Contains(_sessionEnemyHostName))
            resolved = _sessionEnemyHostName;
        else if (_sceneHosts.TryGetValue(key, out SceneHostState existing) && present.Contains(existing.HostName))
            resolved = existing.HostName;
        else
            resolved = present[0];

        uint term = 1;
        if (_sceneHosts.TryGetValue(key, out SceneHostState prev))
            term = prev.HostName == resolved ? prev.Term : prev.Term + 1;

        bool hostChanged = previousHost != resolved;
        _sceneHosts[key] = new SceneHostState { HostName = resolved, Term = term };
        BroadcastSceneEnemyHost(room, scene, resolved, term);
        Logger.Info($"Scene enemy host {key} → '{resolved}' term={term}");

        // After host migration, replay persisted deaths so the new host Kill()s locals
        if (hostChanged)
            ReplaySceneDeaths(room, scene, resolved);
    }

    private void BroadcastSceneEnemyHost(string room, string scene, string hostName, uint term)
    {
        byte[] packet = EnemySyncCodec.BuildSceneEnemyHost(scene, term, hostName);
        foreach (var kv in connectedPlayers)
        {
            PlayerInfo p = kv.Value;
            if (p.sceneName != scene)
                continue;
            if (!string.IsNullOrEmpty(room) && p.room != room)
                continue;
            Send(kv.Key, packet, NetworkType.SceneEnemyHost);
        }
    }

    private bool TryGetSceneHost(PlayerInfo player, out SceneHostState host)
    {
        host = default;
        if (player == null || string.IsNullOrEmpty(player.sceneName))
            return false;
        return _sceneHosts.TryGetValue(SceneKey(player.room, player.sceneName), out host);
    }

    /// <summary>Authority traffic (snapshot/state/death/player-hit) — only elected scene host may send.</summary>
    private void ReceiveEnemyAuthorityRelay(string playerIp, byte[] data, NetworkType type)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        if (!TryGetSceneHost(current, out SceneHostState host) || current.name != host.HostName)
        {
            Logger.Warn($"Drop {type} from non-host '{current.name}' in {current.room}/{current.sceneName}");
            return;
        }

        byte[] packet = GetNamedPacket(current, data);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip && current.isInSameScene(connectedPlayers[ip]))
                Send(ip, packet, type);
        }
    }

    /// <summary>Death relay + persist for host-migration replay.</summary>
    private void ReceiveEnemyDeathRelay(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        if (!TryGetSceneHost(current, out SceneHostState host) || current.name != host.HostName)
        {
            Logger.Warn($"Drop EnemyDeath from non-host '{current.name}' in {current.room}/{current.sceneName}");
            return;
        }

        StoreSceneDeath(current.room, current.sceneName, data);
        byte[] packet = GetNamedPacket(current, data);
        foreach (string ip in connectedPlayers.Keys)
        {
            if (playerIp != ip && current.isInSameScene(connectedPlayers[ip]))
                Send(ip, packet, NetworkType.EnemyDeath);
        }
    }

    private void StoreSceneDeath(string room, string scene, byte[] body)
    {
        if (body == null || body.Length < 18 || string.IsNullOrEmpty(scene))
            return;

        string key = SceneKey(room, scene);
        // Authority header is 14 bytes; netId follows at offset 14
        int netId = BitConverter.ToInt32(body, 14);

        if (!_sceneDeaths.TryGetValue(key, out List<SceneDeathRecord> list))
        {
            list = new List<SceneDeathRecord>();
            _sceneDeaths[key] = list;
        }

        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].NetId == netId)
            {
                list[i] = new SceneDeathRecord { NetId = netId, Body = (byte[])body.Clone() };
                return;
            }
        }
        list.Add(new SceneDeathRecord { NetId = netId, Body = (byte[])body.Clone() });
    }

    private void ReplaySceneDeaths(string room, string scene, string asHostName)
    {
        string key = SceneKey(room, scene);
        if (!_sceneDeaths.TryGetValue(key, out List<SceneDeathRecord> list) || list.Count == 0)
            return;

        string senderName = string.IsNullOrEmpty(asHostName) ? "*" : asHostName;
        Logger.Info($"Replaying {list.Count} scene death(s) for {key} as '{senderName}'");

        foreach (SceneDeathRecord record in list)
        {
            List<byte> bytes = addPlayerNameToData(senderName);
            bytes.AddRange(record.Body);
            byte[] packet = bytes.ToArray();

            foreach (var kv in connectedPlayers)
            {
                PlayerInfo p = kv.Value;
                if (p.sceneName != scene)
                    continue;
                if (!string.IsNullOrEmpty(room) && p.room != room)
                    continue;
                Send(kv.Key, packet, NetworkType.EnemyDeath);
            }
        }
    }

    /// <summary>Damage commands — non-hosts send to host only; host may also broadcast if needed.</summary>
    private void ReceiveEnemyDamageRelay(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        if (!TryGetSceneHost(current, out SceneHostState host))
            return;

        byte[] packet = GetNamedPacket(current, data);

        // Deliver only to the elected scene host (never to other non-hosts)
        foreach (var kv in connectedPlayers)
        {
            if (kv.Key == playerIp)
                continue;
            if (!current.isInSameScene(kv.Value))
                continue;
            if (kv.Value.name != host.HostName)
                continue;
            Send(kv.Key, packet, NetworkType.EnemyDamage);
            return;
        }
    }

    /// <summary>Sync requests go only to the elected scene host.</summary>
    private void ReceiveEnemySyncRequestRelay(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        if (!TryGetSceneHost(current, out SceneHostState host))
            return;
        if (current.name == host.HostName)
            return; // host doesn't need to sync from itself

        byte[] packet = GetNamedPacket(current, data);
        foreach (var kv in connectedPlayers)
        {
            if (kv.Value.name != host.HostName)
                continue;
            if (!current.isInSameScene(kv.Value))
                continue;
            Send(kv.Key, packet, NetworkType.EnemySyncRequest);
            return;
        }
    }

    /// <summary>Parry notifications — non-host → elected scene host only.</summary>
    private void ReceiveEnemyParriedRelay(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        if (!TryGetSceneHost(current, out SceneHostState host))
            return;
        if (current.name == host.HostName)
            return;

        byte[] packet = GetNamedPacket(current, data);
        foreach (var kv in connectedPlayers)
        {
            if (kv.Key == playerIp)
                continue;
            if (!current.isInSameScene(kv.Value))
                continue;
            if (kv.Value.name != host.HostName)
                continue;
            Send(kv.Key, packet, NetworkType.EnemyParried);
            return;
        }
    }

    /// <summary>Execution used — non-host → elected scene host only.</summary>
    private void ReceiveEnemyExecutedRelay(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        if (!TryGetSceneHost(current, out SceneHostState host))
            return;
        if (current.name == host.HostName)
            return;

        byte[] packet = GetNamedPacket(current, data);
        foreach (var kv in connectedPlayers)
        {
            if (kv.Key == playerIp)
                continue;
            if (!current.isInSameScene(kv.Value))
                continue;
            if (kv.Value.name != host.HostName)
                continue;
            Send(kv.Key, packet, NetworkType.EnemyExecuted);
            return;
        }
    }

    /// <summary>Execution animation — broadcast to same-scene players (not sender).</summary>
    private void ReceivePlayerExecutionAnimRelay(string playerIp, byte[] data)
    {
        PlayerInfo current = getCurrentPlayer(playerIp);
        if (current == null || string.IsNullOrEmpty(current.sceneName))
            return;

        byte[] packet = GetNamedPacket(current, data);
        foreach (var kv in connectedPlayers)
        {
            if (kv.Key == playerIp)
                continue;
            if (!current.isInSameScene(kv.Value))
                continue;
            Send(kv.Key, packet, NetworkType.PlayerExecutionAnim);
        }
    }

    private byte[] GetNamedPacket(PlayerInfo player, byte[] body)
    {
        List<byte> bytes = addPlayerNameToData(player.name);
        bytes.AddRange(body);
        return bytes.ToArray();
    }
}
