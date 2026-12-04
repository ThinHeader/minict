using System.Runtime.InteropServices;

namespace MinictAgent;

/// <summary>
/// InputInjector 依赖这个打日志。自检里直接打到控制台，
/// 这样"剪贴板写不进""SendInput 被拒绝"这些分层信息能一眼看到。
/// </summary>
internal static class VoiceRecognizer
{
    internal static void Log(string message) => Console.WriteLine("  · " + message);
}

internal static class Program
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    private static Form _target = null!;
    private static TextBox _box = null!;

    // STAThread 不能少：Clipboard / OLE 只能在单线程单元里调用，
    // 少了它 Clipboard.SetText 会抛"必须将当前线程设置为单线程单元(STA)模式"，
    // 两个场景就都退化成兜底路径，看起来"全通过"其实一条都没测到。
    [STAThread]
    private static int Main()
    {
        // 两个窗口是有意的：
        // marshal 只做剪贴板操作的 STA 中转（UiMarshalTarget），放在屏幕外，
        //   但必须真的 Show 出来——不显示就没有消息泵，BeginInvoke 进来的委托永远不会执行。
        // _target 才是"用户正在打字的那个程序"，必须有前台焦点。
        // 如果只用一个窗口，PasteText 检测到"前台是自己"就会 Hide 掉它，
        // 文本就没地方落，测不出任何东西。
        var marshal = new Form
        {
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-32000, -32000),
            Size = new Size(240, 120),
            Text = "marshal"
        };

        _target = new Form
        {
            Text = "PasteProbe 目标窗口",
            Width = 720,
            Height = 260,
            StartPosition = FormStartPosition.CenterScreen,
            TopMost = true
        };

        _box = new TextBox
        {
            Multiline = true,
            Dock = DockStyle.Fill,
            Font = new Font("Microsoft YaHei UI", 14f),
            ScrollBars = ScrollBars.Vertical
        };

        _target.Controls.Add(_box);

        InputInjector.UiMarshalTarget = marshal;

        marshal.Shown += (_, _) =>
        {
            _target.Show();
            _target.Activate();
            _box.Focus();

            var worker = new Thread(() => RunScenarios(marshal)) { IsBackground = true };
            worker.Start();
        };

        Application.Run(marshal);
        return 0;
    }

    private static void RunScenarios(Control marshal)
    {
        Thread.Sleep(1200);

        // 场景一：剪贴板被别人长占。这正是实测里 WorkBuddy 造成的失败，
        // 也是"有时候粘不上"最常见的原因。
        var holder = new Thread(HoldClipboard) { IsBackground = true };
        holder.Start();
        Thread.Sleep(200);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        Invoke(marshal, () => InputInjector.PasteText("剪贴板被占用时的兜底：中文、English、123、标点，。！"));
        Thread.Sleep(4000);
        sw.Stop();
        holder.Join(1000);

        string viaFallback = Invoke(marshal, () => _box.Text);
        Report("剪贴板被占用 → Unicode 直送", viaFallback, "剪贴板被占用时的兜底：中文、English、123、标点，。！");

        Thread.Sleep(300);

        // 场景二：正常粘贴。这台机器上剪贴板大约三分之二的时间被某个常驻程序占着，
        // 一次很可能撞上兜底路径，所以连着试几次，直到至少有一次真正走了 Ctrl+V。
        // 从日志里 "[粘贴] 粘到 ..."（而不是"剪贴板写不进"）就能看出走的是哪条路。
        const string expected = "剪贴板空闲时的正常粘贴：中文、English、123。";
        int pasteHits = 0;

        for (int i = 1; i <= 6; i++)
        {
            Invoke(marshal, () => _box.Clear());
            Invoke(marshal, () => InputInjector.PasteText(expected));
            Thread.Sleep(2600);

            string got = Invoke(marshal, () => _box.Text).Trim();
            if (got == expected) pasteHits++;
            Console.WriteLine($"  第 {i} 次：{(got == expected ? "上屏正确" : "「" + got + "」")}");
        }

        Console.WriteLine($"[{(pasteHits > 0 ? "通过" : "失败")}] 正常粘贴 {pasteHits}/6 次上屏正确 " +
                          "（日志里出现「[粘贴] 粘到」即表示走的是剪贴板 + Ctrl+V）");

        // 场景三：不占位，纯测剪贴板在这台机器上到底有多"忙"。
        // 这一项不是通过/失败，是诊断——如果空闲状态下也经常写不进，
        // 说明有常驻程序在长期持有剪贴板，那就该让兜底路径承担主力。
        Console.WriteLine("[诊断] 无外部占用时连续写剪贴板 6 次，每次间隔 800ms：");
        for (int i = 1; i <= 6; i++)
        {
            var sw2 = System.Diagnostics.Stopwatch.StartNew();
            string result;
            try
            {
                Invoke(marshal, () => Clipboard.SetText("probe-" + i));
                result = "成功";
            }
            catch (Exception ex)
            {
                result = "失败：" + ex.Message;
            }
            Console.WriteLine($"  {i}. {result}  ({sw2.ElapsedMilliseconds}ms)");
            Thread.Sleep(800);
        }

        Invoke(marshal, () => Application.Exit());
    }

    /// <summary>占住剪贴板 3 秒。OpenClipboard 是独占锁，期间谁都写不进去。</summary>
    private static void HoldClipboard()
    {
        if (!OpenClipboard(IntPtr.Zero))
        {
            Console.WriteLine("  ! 占位失败，场景一无效");
            return;
        }

        Thread.Sleep(3000);
        CloseClipboard();
    }

    private static void Report(string name, string actual, string expected)
    {
        bool ok = actual.Trim() == expected;
        Console.WriteLine($"[{(ok ? "通过" : "失败")}] {name}");
        Console.WriteLine($"        期望「{expected}」");
        Console.WriteLine($"        实际「{actual.Trim()}」");
    }

    private static void Invoke(Control c, Action action)
    {
        if (c.IsHandleCreated) c.Invoke(action);
    }

    private static T Invoke<T>(Control c, Func<T> func)
    {
        return c.IsHandleCreated ? c.Invoke(func) : func();
    }
}
