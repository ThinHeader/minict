using System.Buffers;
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

    /// <summary>
    /// 被控端 → 主控端：电脑正在播放的声音，s16le，采样率/声道数以握手
    /// "audio" 字段为准（一般是 48000/2）。每包 40ms；电脑安静时不发包。
    /// </summary>
    public const byte Audio = 0x11;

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

    // H.264 专用：手机端丢了参考帧（切后台、丢包、刚连上）就要一个 IDR，
    // 否则只能等下一个 GOP 边界，最多黑屏 2 秒。
    public const byte RequestIdr = 0x43;
}

internal static class FrameCodec
{
    public const int HeaderSize = 7;
    public const int MaxPayload = 8 * 1024 * 1024;

    public static void Write(Stream stream, byte type, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayload)
            throw new InvalidOperationException("payload too large: " + payload.Length);

        int total = HeaderSize + payload.Length;

        // 帧头和数据必须一次写出去。
        // NoDelay 打开以后，两次 Write 就是两个独立的 TCP 段：对端先收到 7 字节帧头，
        // 再等下一段数据，中间多一次唤醒和调度；Wi-Fi 上还可能被合并/延迟，
        // 表现出来就是「每帧莫名其妙多几毫秒」。
        var buffer = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            buffer[0] = (byte)'M';
            buffer[1] = (byte)'C';
            buffer[2] = type;
            BinaryPrimitives.WriteInt32BigEndian(buffer.AsSpan(3), payload.Length);
            payload.CopyTo(buffer.AsSpan(HeaderSize));

            stream.Write(buffer, 0, total);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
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

            // 发送缓冲**不能**开大。
            //
            // 原来是 1MB，看着很「高性能」，实际是延迟的头号来源：一帧 224KB，
            // 1MB 意味着系统会先把四帧塞进内核缓冲就告诉应用「写完了」，
            // 手机那头即使已经跟不上，发送方也会继续囤——画面永远落后四帧（200ms），
            // 而且用户看到的是「点了要等一下才动」，却完全查不出原因。
            //
            // 128KB 大约半帧多一点：写会真正阻塞到对端消费，拥塞能立刻反馈回来，
            // 由降档逻辑去降质量。上限被压住，延迟就不会越用越大。
            socket.SendBufferSize = 128 * 1024;

            // 接收方向相反，开大一点有益：手机端发上来的都是小包，不会造成延迟
            socket.ReceiveBufferSize = 256 * 1024;

            // TCP keepalive 兜底：手机端突然从网络消失（没发 FIN）时，
            // 内核每 10 秒发一次探测，连续 5 秒无回应就把连接标死，
            // 阻塞中的 Read/Write 立刻抛异常，而不是等到天荒地老。
            // 应用层还有 15 秒静默回收做双保险，这里是更底层的第二道网。
            try
            {
                // KeepAliveValues 结构：onoff(4) + keepalivetime(ms)(4) + keepaliveinterval(ms)(4)
                var keepAlive = new byte[12];
                BitConverter.GetBytes(1).CopyTo(keepAlive, 0);
                BitConverter.GetBytes(10_000u).CopyTo(keepAlive, 4);
                BitConverter.GetBytes(5_000u).CopyTo(keepAlive, 8);
                socket.IOControl(IOControlCode.KeepAliveValues, keepAlive, null);
            }
            catch { /* 平台不支持就算了 */ }
        }
        catch
        {
            // 尽力而为，失败不影响功能
        }
    }
}
