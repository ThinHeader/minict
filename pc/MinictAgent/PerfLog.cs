using System.Diagnostics;
using System.Text;

namespace MinictAgent;

/// <summary>临时性能采样，定位采集/缩放/编码各阶段耗时。</summary>
internal static class PerfLog
{
    private static readonly object Gate = new();
    private static readonly long[] Capture = new long[30];
    private static readonly long[] Scale = new long[30];
    private static readonly long[] Encode = new long[30];
    private static int _idx;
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
