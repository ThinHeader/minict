namespace MinictAgent;

/// <summary>
/// 极简配置：一行一个 key=value，放在程序目录。
/// 只存用户手动选过的录音设备名——设备索引会随插拔变化，名字不会。
/// </summary>
internal static class AgentConfig
{
    private static readonly string FilePath =
        Path.Combine(AppContext.BaseDirectory, "minict.cfg");

    public static string? Get(string key)
    {
        try
        {
            if (!File.Exists(FilePath)) return null;

            foreach (var line in File.ReadAllLines(FilePath))
            {
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                if (line[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                    return line[(eq + 1)..].Trim();
            }
        }
        catch { }

        return null;
    }

    public static void Set(string key, string value)
    {
        try
        {
            var lines = File.Exists(FilePath)
                ? File.ReadAllLines(FilePath).Where(l =>
                {
                    int eq = l.IndexOf('=');
                    return eq <= 0 || !l[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase);
                }).ToList()
                : new List<string>();

            lines.Add($"{key}={value}");
            File.WriteAllLines(FilePath, lines);
        }
        catch { }
    }
}
