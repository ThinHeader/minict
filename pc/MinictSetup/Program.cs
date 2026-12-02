using System;
using System.Windows.Forms;

namespace MinictSetup
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // 卸载模式：由「程序和功能」或开始菜单里的「卸载 Minict」拉起
            if (Has(args, "--uninstall"))
            {
                RunUninstall(Has(args, "/S") || Has(args, "--silent"));
                return;
            }

            // 从安装目录里运行 = 这不是安装包，是被截掉 payload 的程序本体
            if (!Payload.TryLocate())
            {
                MessageBox.Show(
                    "这个文件不是完整的安装包（找不到内嵌的语音模型）。\n\n" +
                    "安装包应该是从别处拷来的那个约 233MB 的 exe，而不是安装目录里的程序。",
                    "Minict 安装", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            if (Has(args, "/S") || Has(args, "--silent"))
            {
                var opt = new InstallOptions();
                string err = Installer.Install(opt, null);
                if (err != null)
                {
                    Console.Error.WriteLine(err);
                    Environment.Exit(1);
                }
                Environment.Exit(0);
                return;
            }

            Application.Run(new SetupForm());
        }

        private static bool Has(string[] args, string flag)
        {
            foreach (var a in args)
                if (string.Equals(a, flag, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static void RunUninstall(bool silent)
        {
            string dir = Installer.DefaultDir;

            if (!silent)
            {
                var answer = MessageBox.Show(
                    "确定要卸载 Minict 被控端吗？\n\n" + dir,
                    "卸载 Minict", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (answer != DialogResult.Yes) return;
            }

            Installer.Uninstall(dir);

            if (!silent)
            {
                MessageBox.Show("已卸载。\n\n安装目录会在几秒后自动清理干净。",
                    "Minict 卸载", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
    }
}
