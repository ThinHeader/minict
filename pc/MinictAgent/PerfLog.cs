using System.Diagnostics;
using System.Text;

namespace MinictAgent;

/// <summary>
/// 采集/缩放/编码各阶段的耗时采样。
///
/// 默认只在内存里留最后一份给状态栏用，**不落盘**。
/// 之前是每 30 帧同步写一次文件，等于在采集线程上每隔一秒多插一次
/// 打开-写入-关闭，主机上再快也有一两毫秒的抖动；碰上机械盘或者杀软扫描
/// 更糟，表现就是画面每隔一两秒顿一下。
/// 要出诊断日志时设环境变量 MINICT_PERF=1 再启动。
/// </summary>
internal static class PerfLog
{
    private static readonly object Gate = new();
    private static readonly long[] Capture = new long[30];
    private static readonly long[] Scale = new long[30];
    private static readonly long[] Encode = new long[30];
    private static int _idx;

    private static readonly bool Enabled =
        Environment.GetEnvironmentVariable("MINICT_PERF") == "1";

    private static readonly string LogPath =
        System.IO.Path.Combine(AppContext.BaseDirectory, "minict-perf.log");

    public static long LastCaptureMs { get; private set; }
    public static long LastScaleMs { get; private set; }
    public static long LastEncodeMs { get; private set; }

    public static void Record(long capture, long scale, long encode)
    {
        LastCaptureMs = capture;
        LastScaleMs = scale;
        LastEncodeMs = encode;

        if (!Enabled) return;

        lock (Gate)
        {
            Capture[_idx] = capture;
            Scale[_idx] = scale;
            Encode[_idx] = encode;
            _idx++;

            if (_idx < Capture.Length)
                return;

            _idx = 0;
            var sb = new StringBuilder();
            sb.Append(DateTime.Now.ToString("HH:mm:ss"))
              .Append(" capture=").Append(Avg(Capture))
              .Append("ms scale=").Append(Avg(Scale))
              .Append("ms encode=").Append(Avg(Encode))
              .Append("ms total=").Append(Avg(Capture) + Avg(Scale) + Avg(Encode))
              .Append("ms");
            try { File.AppendAllText(LogPath, sb.AppendLine().ToString()); } catch { }
        }
    }

    private static long Avg(long[] values)
    {
        long sum = 0;
        foreach (var v in values) sum += v;
        return sum / values.Length;
    }
}
