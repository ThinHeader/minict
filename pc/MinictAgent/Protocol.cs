using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace MinictAgent;

/// <summary>协议常量，与 docs/PROTOCOL.md 保持一致。</summary>
internal static class MsgType
{
    public const byte Hello = 0x01;
    public const byte HelloAck = 0x02;
    public const byte Video = 0x10;
    public const byte Mouse = 0x20;
    public const byte Wheel = 0x21;
    public const byte Key = 0x22;
    public const byte Text = 0x23;

    // 窗口直选：手机不看切换器盲按 Alt+Tab，而是把窗口列表拉过去点选
    public const byte ListWindows = 0x24;      // 主控端 → 被控端，空 payload
    public const byte WindowList = 0x25;       // 被控端 → 主控端，见 WindowListCodec.Encode
    public const byte ActivateWindow = 0x26;   // 主控端 → 被控端，payload = uint32 hwnd

    // 语音：识别全部在被控端完成，主控端负责按麦上传音频并显示结果
    public const byte VoiceStart = 0x30;   // 主控端 → 被控端，payload = "phone" / "pc"
    public const byte VoiceStop = 0x31;
    public const byte VoicePartial = 0x32;
    public const byte VoiceFinal = 0x33;
    public const byte VoiceError = 0x34;

    /// <summary>
    /// 主控端 → 被控端：PCM 裸流，16kHz 单声道 16bit 小端，每包 100ms（3200 字节）。
    /// 手机麦克风就在嘴边，比电脑桌上的阵列麦可靠得多，32KB/s 在局域网可以忽略。
    /// </summary>
    public const byte VoiceAudio = 0x35;

    public const byte Stats = 0x40;
    public const byte Ping = 0x41;
    public const byte Pong = 0x42;
}

internal static class FrameCodec
{
    public const int HeaderSize = 7;
    public const int MaxPayload = 8 * 1024 * 1024;

    public static void Write(Stream stream, byte type, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayload)
            throw new InvalidOperationException("payload too large: " + payload.Length);

        Span<byte> header = stackalloc byte[HeaderSize];
        header[0] = (byte)'M';
        header[1] = (byte)'C';
        header[2] = type;
        BinaryPrimitives.WriteInt32BigEndian(header[3..], payload.Length);

        stream.Write(header);
        if (payload.Length > 0)
            stream.Write(payload);
    }

    public static void WriteJson(Stream stream, byte type, string json)
        => Write(stream, type, Encoding.UTF8.GetBytes(json));

    /// <summary>读取一帧。连接正常关闭返回 false。</summary>
    public static bool TryRead(Stream stream, out byte type, out byte[] payload)
    {
        type = 0;
        payload = Array.Empty<byte>();

        Span<byte> header = stackalloc byte[HeaderSize];
        if (!ReadExactly(stream, header))
            return false;

        if (header[0] != (byte)'M' || header[1] != (byte)'C')
            throw new InvalidDataException("bad magic");

        type = header[2];
        int len = BinaryPrimitives.ReadInt32BigEndian(header[3..]);
        if (len < 0 || len > MaxPayload)
            throw new InvalidDataException("bad frame length: " + len);

        if (len == 0)
            return true;

        var buf = new byte[len];
        if (!ReadExactly(stream, buf))
            return false;

        payload = buf;
        return true;
    }

    private static bool ReadExactly(Stream stream, Span<byte> buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = stream.Read(buffer[offset..]);
            if (read <= 0)
                return false;
            offset += read;
        }
        return true;
    }

    public static void ConfigureLowLatency(Socket socket)
    {
        try
        {
            socket.NoDelay = true;
            socket.ReceiveBufferSize = 1 << 20;
            socket.SendBufferSize = 1 << 20;
        }
        catch
        {
            // 尽力而为，失败不影响功能
        }
    }
}
