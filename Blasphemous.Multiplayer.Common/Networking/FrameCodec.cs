using System;
using System.Collections.Generic;

namespace Blasphemous.Multiplayer.Common.Networking;

/// <summary>
/// Length-prefixed TCP frames: [ushort length][byte type][payload...]
/// Retains incomplete bytes across socket reads.
/// </summary>
public static class FrameCodec
{
    public const int HeaderSize = 3;

    public static byte[] Wrap(byte type, byte[] payload)
    {
        if (payload == null)
            payload = new byte[0];
        if (payload.Length > Protocol.MAX_FRAME_PAYLOAD)
            throw new ArgumentOutOfRangeException(nameof(payload), "Payload exceeds MAX_FRAME_PAYLOAD");

        var bytes = new List<byte>(HeaderSize + payload.Length);
        bytes.AddRange(BitConverter.GetBytes((ushort)payload.Length));
        bytes.Add(type);
        bytes.AddRange(payload);
        return bytes.ToArray();
    }

    public struct Frame
    {
        public byte Type;
        public byte[] Payload;
        public Frame(byte type, byte[] payload)
        {
            Type = type;
            Payload = payload;
        }
    }

    /// <summary>
    /// Consume complete frames from <paramref name="buffer"/>, removing them in-place.
    /// Incomplete trailing bytes are left for the next read.
    /// </summary>
    public static List<Frame> Drain(List<byte> buffer, Action<string> onError = null)
    {
        var frames = new List<Frame>();
        if (buffer == null || buffer.Count == 0)
            return frames;

        int startIdx = 0;
        while (buffer.Count - startIdx >= HeaderSize)
        {
            ushort length = BitConverter.ToUInt16(buffer.GetRange(startIdx, 2).ToArray(), 0);
            if (length > Protocol.MAX_FRAME_PAYLOAD)
            {
                if (onError != null)
                    onError($"Frame length {length} exceeds max; dropping buffer");
                buffer.Clear();
                return frames;
            }

            int total = HeaderSize + length;
            if (buffer.Count - startIdx < total)
                break; // wait for more bytes

            byte type = buffer[startIdx + 2];
            var payload = new byte[length];
            for (int i = 0; i < length; i++)
                payload[i] = buffer[startIdx + HeaderSize + i];

            frames.Add(new Frame(type, payload));
            startIdx += total;
        }

        if (startIdx > 0)
            buffer.RemoveRange(0, startIdx);

        return frames;
    }

    /// <summary>One-shot drain from a raw byte array (server callback convenience).</summary>
    public static List<Frame> Drain(byte[] data, List<byte> carry, Action<string> onError = null)
    {
        if (data != null && data.Length > 0)
            carry.AddRange(data);
        return Drain(carry, onError);
    }
}
