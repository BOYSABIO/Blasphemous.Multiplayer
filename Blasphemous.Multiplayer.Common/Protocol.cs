namespace Blasphemous.Multiplayer.Common;

public static class Protocol
{
    /// <summary>Shared client/server protocol version (enemy sync authority + framing).</summary>
    public const byte VERSION = 16;

    /// <summary>The default ip used by client and server</summary>
    public const string DEFAULT_IP = "localhost";

    /// <summary>The default port used by client and server</summary>
    public const int DEFAULT_PORT = 27051;

    /// <summary>Reject frames claiming a larger payload than this (bytes).</summary>
    public const int MAX_FRAME_PAYLOAD = 32 * 1024;
}
