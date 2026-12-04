using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace MinictSetup
{
    internal sealed class InstallOptions
    {
        public string TargetDir = Installer.DefaultDir;
        public bool AutoStart = true;
        public bool DesktopShortcut = true;
        public bool LaunchAfter = true;
    }

    internal static class Installer
    {
        public const string AppExeName = "MinictAgent.exe";
        public const string UninstallExeName = "uninstall.exe";
        private const string AppTitle = "Minict 被控端";
        private const string Version = "1.0.10";

        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Minict";
        private const string RunValueName = "Minict";

        public static string DefaultDir
        {
            get
            {
                // 装到 LocalAppData 而不是 Program Files：不需要 UAC。
                // 多台电脑测试时，每台都弹一次管理员确认非常烦，而且被控端本身不需要提权。
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Minict");
            }
        }

        public static string AppExePath(string dir)
        {
            return Path.Combine(dir, AppExeName);
        }

        public static bool IsInstalledAt(string dir)
        {
            return File.Exists(AppExePath(dir));
        }

        /// <summary>
        /// 执行安装。成功返回 null，失败返回给人看的原因。
        /// [progress] 参数是 (百分比 0-100, 说明文字)。
        /// </summary>
        public static string Install(InstallOptions opt, Action<int, string> progress)
        {
            if (string.IsNullOrWhiteSpace(opt.TargetDir))
                return "没有指定安装位置。";

            try
            {
                // 升级场景：旧版本还在跑的话文件会被锁住，必须先结束
                KillAgent();

                // 老目录整个删掉再解压，避免旧版本残留的 dll 和新版本混在一起。
                // 这里没有用户数据，只有程序文件，删了不会丢东西。
                if (Directory.Exists(opt.TargetDir))
                {
                    try { Directory.Delete(opt.TargetDir, true); }
                    catch (Exception ex) { return "旧版本目录删不掉：" + ex.Message; }
                }

                progress?.Invoke(0, "正在准备…");
                Directory.CreateDirectory(opt.TargetDir);

                string err = ExtractAll(opt.TargetDir, progress);
                if (err != null) return err;

                progress?.Invoke(94, "正在创建快捷方式…");
                CreateShortcuts(opt);

                progress?.Invoke(97, "正在登记卸载信息…");
                CopyUninstaller(opt.TargetDir);
                WriteRegistry(opt);

                progress?.Invoke(100, "安装完成");
                return null;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        private static string ExtractAll(string targetDir, Action<int, string> progress)
        {
            string root = Path.GetFullPath(targetDir).TrimEnd('\\') + "\\";

            using (var zip = Payload.OpenZip())
            {
                long total = 0;
                foreach (var e in zip.Entries)
                    if (!string.IsNullOrEmpty(e.Name)) total += e.Length;

                long done = 0;
                int lastPercent = -1;
                var buf = new byte[128 * 1024];

                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;   // 目录条目，靠 CreateDirectory 隐式建

                    string dest = Path.GetFullPath(Path.Combine(targetDir, entry.FullName.Replace('/', '\\')));

                    // zip slip 防护：条目名里带 ..\ 的话会解到安装目录外面去
                    if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;

                    string dir = Path.GetDirectoryName(dest);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                    using (var src = entry.Open())
                    using (var dst = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        int n;
                        while ((n = src.Read(buf, 0, buf.Length)) > 0)
                        {
                            dst.Write(buf, 0, n);
                            done += n;

                            if (total > 0)
                            {
                                // 每 415MB 里有 5000 多个块，不节流的话 UI 消息队列会被刷爆
                                int pct = (int)(done * 92 / total);
                                if (pct != lastPercent)
                                {
                                    lastPercent = pct;
                                    progress?.Invoke(pct, "正在解压 " + entry.Name);
                                }
                            }
                        }
                    }
                }
            }
            return null;
        }

        private static void CreateShortcuts(InstallOptions opt)
        {
            string exe = AppExePath(opt.TargetDir);

            if (opt.DesktopShortcut)
            {
                try
                {
                    string lnk = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                        "Minict 被控端.lnk");
                    ShellLink.Create(lnk, exe, opt.TargetDir, null, "局域网手机远控");
                }
                catch
                {
                    // 桌面快捷方式失败不该让安装失败（有些机器桌面被重定向到不可写的地方）
                }
            }

            try
            {
                string programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
                string menuDir = Path.Combine(programs, "Minict");
                Directory.CreateDirectory(menuDir);

                ShellLink.Create(Path.Combine(menuDir, "Minict 被控端.lnk"),
                    exe, opt.TargetDir, null, "局域网手机远控");

                ShellLink.Create(Path.Combine(menuDir, "卸载 Minict.lnk"),
                    Path.Combine(opt.TargetDir, UninstallExeName), opt.TargetDir, "--uninstall", "卸载");
            }
            catch
            {
            }
        }

        /// <summary>
        /// 把安装器自己复制一份当卸载器。安装器只有几百 KB，复制一份完全不心疼，
        /// 而且这样卸载逻辑只有一份代码，不会出现"安装器和卸载器行为不一致"。
        /// </summary>
        private static void CopyUninstaller(string targetDir)
        {
            string dest = Path.Combine(targetDir, UninstallExeName);

            // 装完后的程序自己不带 payload，所以复制出来的卸载器必须**截掉尾部**，
            // 否则等于白白多占 233MB。
            using (var src = new FileStream(Payload.ExePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var dst = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                long keep = Payload.Start;   // payload 之前的全部内容
                var buf = new byte[128 * 1024];
                long left = keep;
                while (left > 0)
                {
                    int want = (int)Math.Min(buf.Length, left);
                    int n = src.Read(buf, 0, want);
                    if (n <= 0) break;
                    dst.Write(buf, 0, n);
                    left -= n;
                }
            }
        }

        private static void WriteRegistry(InstallOptions opt)
        {
            string exe = AppExePath(opt.TargetDir);

            using (var run = Registry.CurrentUser.OpenSubKey(RunKey, true) ?? Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (run != null)
                {
                    if (opt.AutoStart) run.SetValue(RunValueName, "\"" + exe + "\"");
                    else if (run.GetValue(RunValueName) != null) run.DeleteValue(RunValueName, false);
                }
            }

            using (var key = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                if (key == null) return;

                key.SetValue("DisplayName", AppTitle);
                key.SetValue("DisplayVersion", Version);
                key.SetValue("Publisher", "Minict");
                key.SetValue("InstallLocation", opt.TargetDir);
                key.SetValue("DisplayIcon", exe);
                key.SetValue("UninstallString",
                    "\"" + Path.Combine(opt.TargetDir, UninstallExeName) + "\" --uninstall");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);

                try
                {
                    long bytes = DirSize(opt.TargetDir);
                    key.SetValue("EstimatedSize", (int)(bytes / 1024), RegistryValueKind.DWord);
                }
                catch
                {
                }
            }
        }

        private static long DirSize(string dir)
        {
            long total = 0;
            foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(f).Length; } catch { }
            }
            return total;
        }

        public static void KillAgent()
        {
            foreach (var p in Process.GetProcessesByName("MinictAgent"))
            {
                try
                {
                    p.Kill();
                    p.WaitForExit(3000);
                }
                catch
                {
                }
                finally
                {
                    p.Dispose();
                }
            }
            // 进程退出到文件句柄真正释放之间有个空隙，立刻删文件会失败
            Thread.Sleep(300);
        }

        public static void Launch(string dir)
        {
            string exe = AppExePath(dir);
            if (!File.Exists(exe)) return;

            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = dir,
                UseShellExecute = true
            });
        }

        /// <summary>卸载：断自启、删快捷方式、删注册表，然后交给一个批处理删目录（自己删不掉自己）。</summary>
        public static void Uninstall(string dir)
        {
            KillAgent();

            try
            {
                using (var run = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (run != null) run.DeleteValue(RunValueName, false);
                }
            }
            catch { }

            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }

            try
            {
                string desktop = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    "Minict 被控端.lnk");
                if (File.Exists(desktop)) File.Delete(desktop);
            }
            catch { }

            try
            {
                string menuDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Minict");
                if (Directory.Exists(menuDir)) Directory.Delete(menuDir, true);
            }
            catch { }

            // 删目录不能在当前进程里做：uninstall.exe 就住在里面
            var bat = Path.Combine(Path.GetTempPath(), "minict_uninstall_" + Guid.NewGuid().ToString("N") + ".cmd");
            File.WriteAllText(bat,
                "@echo off\r\n" +
                "timeout /t 2 /nobreak >nul\r\n" +
                "rmdir /s /q \"" + dir + "\"\r\n" +
                "del \"%~f0\"\r\n",
                Encoding.Default);

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c \"" + bat + "\"",
                    WindowStyle = ProcessWindowStyle.Hidden,
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
            }
            catch { }
        }
    }

    /// <summary>
    /// 创建 .lnk。走 WScript.Shell 的 COM 接口——用反射调而不是 dynamic，
    /// 免得 SDK 风格项目里 Microsoft.CSharp 没被引到时整个文件编译不过。
    /// </summary>
    internal static class ShellLink
    {
        public static void Create(string lnkPath, string target, string workDir, string args, string description)
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return;

            object shell = Activator.CreateInstance(shellType);
            object link = shellType.InvokeMember(
                "CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });

            var linkType = link.GetType();
            linkType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, link, new object[] { target });
            if (!string.IsNullOrEmpty(workDir))
                linkType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, link, new object[] { workDir });
            if (!string.IsNullOrEmpty(args))
                linkType.InvokeMember("Arguments", BindingFlags.SetProperty, null, link, new object[] { args });
            if (!string.IsNullOrEmpty(description))
                linkType.InvokeMember("Description", BindingFlags.SetProperty, null, link, new object[] { description });
            linkType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, link, new object[] { target + ",0" });
            linkType.InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
        }
    }
}
