using System.Text;

namespace Blasphemous.Multiplayer.Server.Models;

public class PlayerInfo
{
    public string name;
    public byte team;
    public string room;

    public float xPos;
    public float yPos;
    public bool facingDirection;
    public byte animation;
    public byte[] skin;
    public ushort ping;

    public string sceneName;

    public PlayerInfo(string name, byte team, string room = "")
    {
        this.name = name;
        this.team = team;
        this.room = room ?? string.Empty;
        sceneName = string.Empty;
        skin = Encoding.UTF8.GetBytes("PENITENT_DEFAULT");
        ping = 0;
    }

    public bool isInSameScene(PlayerInfo player)
    {
        if (string.IsNullOrEmpty(sceneName) || sceneName != player.sceneName)
            return false;
        // Protocol 14+: also isolate by configured room when both have one
        if (!string.IsNullOrEmpty(room) || !string.IsNullOrEmpty(player.room))
            return room == player.room;
        return true;
    }

    public override string ToString()
    {
        return $"{name} is at position ({xPos},{yPos}) facing {(facingDirection ? "right" : "left")} in the animation {animation} in room {room}/{sceneName}";
    }
}
