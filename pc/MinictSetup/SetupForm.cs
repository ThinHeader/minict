using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MinictSetup
{
    internal sealed class SetupForm : Form
    {
        private TextBox _path;
        private CheckBox _autoStart;
        private CheckBox _desktop;
        private CheckBox _launch;
        private ProgressBar _bar;
        private Label _status;
        private Label _sizeHint;
        private Button _install;
        private Button _cancel;

        private bool _busy;
        private long _neededBytes;

        public SetupForm()
        {
            BuildUi();
        }

        private void BuildUi()
        {
            Text = "Minict 被控端 安装";
            ClientSize = new Size(480, 384);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.White;
            Font = new Font("Microsoft YaHei UI", 9f);
            Icon = SystemIcons.Application;

            var title = new Label
            {
                Text = "Minict 被控端",
                Font = new Font("Microsoft YaHei UI", 17f, FontStyle.Bold),
                ForeColor = Color.FromArgb(24, 24, 27),
                Location = new Point(22, 18),
                AutoSize = true
            };

            var version = new Label
            {
                Text = "v1.0.0",
                Font = new Font("Microsoft YaHei UI", 9f),
                ForeColor = Color.FromArgb(140, 140, 148),
                Location = new Point(408, 30),
                AutoSize = true
            };

            var subtitle = new Label
            {
                Text = "手机远程控制这台电脑 · 自带离线中文语音识别",
                Font = new Font("Microsoft YaHei UI", 9f),
                ForeColor = Color.FromArgb(110, 110, 120),
                Location = new Point(24, 56),
                AutoSize = true
            };

            var line = new Label
            {
                BorderStyle = BorderStyle.Fixed3D,
                Location = new Point(24, 84),
                Size = new Size(432, 2)
            };

            var pathLabel = new Label
            {
                Text = "安装位置",
                ForeColor = Color.FromArgb(60, 60, 66),
                Location = new Point(24, 100),
                AutoSize = true
            };

            _path = new TextBox
            {
                Location = new Point(24, 122),
                Size = new Size(352, 26),
                Text = Installer.DefaultDir
            };

            var browse = new Button
            {
                Text = "浏览…",
                Location = new Point(382, 121),
                Size = new Size(74, 27),
                FlatStyle = FlatStyle.System
            };
            browse.Click += OnBrowse;

            _autoStart = NewCheck("开机自动启动（推荐）", 158, true);
            _desktop = NewCheck("创建桌面快捷方式", 184, true);
            _launch = NewCheck("安装完成后立即运行", 210, true);

            _sizeHint = new Label
            {
                Text = "正在计算安装大小…",
                Font = new Font("Microsoft YaHei UI", 8.5f),
                ForeColor = Color.FromArgb(140, 140, 148),
                Location = new Point(24, 244),
                AutoSize = true
            };

            _bar = new ProgressBar
            {
                Location = new Point(24, 270),
                Size = new Size(432, 10),
                Style = ProgressBarStyle.Continuous
            };

            _status = new Label
            {
                Text = "准备就绪",
                Font = new Font("Microsoft YaHei UI", 8.5f),
                ForeColor = Color.FromArgb(110, 110, 120),
                Location = new Point(24, 286),
                Size = new Size(432, 20),
                AutoEllipsis = true
            };

            _install = new Button
            {
                Text = "安装",
                Location = new Point(272, 326),
                Size = new Size(96, 34),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(37, 99, 235),
                ForeColor = Color.White,
                Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold)
            };
            _install.FlatAppearance.BorderSize = 0;
            _install.Click += OnInstallClick;

            _cancel = new Button
            {
                Text = "取消",
                Location = new Point(376, 326),
                Size = new Size(80, 34),
                FlatStyle = FlatStyle.System
            };
            _cancel.Click += (s, e) => Close();

            Controls.AddRange(new Control[]
            {
                title, version, subtitle, line, pathLabel, _path, browse,
                _autoStart, _desktop, _launch, _sizeHint, _bar, _status, _install, _cancel
            });

            Load += OnFormLoad;
        }

        private CheckBox NewCheck(string text, int y, bool isChecked)
        {
            return new CheckBox
            {
                Text = text,
                Location = new Point(24, y),
                AutoSize = true,
                Checked = isChecked,
                ForeColor = Color.FromArgb(40, 40, 46)
            };
        }

        private void OnFormLoad(object sender, EventArgs e)
        {
            // 解压大小要读 zip 中央目录，很快，但别放在构造函数里阻塞窗口显示
            try
            {
                _neededBytes = Payload.TotalUncompressedSize();
                _sizeHint.Text = string.Format(
                    "含 SenseVoice 离线语音模型，需要约 {0} MB 磁盘空间",
                    (long)Math.Ceiling(_neededBytes / 1024.0 / 1024.0));
            }
            catch
            {
                _sizeHint.Text = "含 SenseVoice 离线语音模型（约 400 MB）";
            }
        }

        private void OnBrowse(object sender, EventArgs e)
        {
            using (var dlg = new FolderBrowserDialog())
            {
                dlg.Description = "选择安装位置";
                dlg.SelectedPath = Directory.Exists(_path.Text)
                    ? _path.Text
                    : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    // 选到父目录时补一层，免得装进 LocalAppData 根把别人东西盖了
                    _path.Text = Path.Combine(dlg.SelectedPath, "Minict");
                }
            }
        }

        private async void OnInstallClick(object sender, EventArgs e)
        {
            if (_busy) return;

            string dir = _path.Text.Trim();
            if (dir.Length == 0)
            {
                MessageBox.Show(this, "请指定安装位置。", "Minict",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            try
            {
                dir = Path.GetFullPath(dir);
            }
            catch
            {
                MessageBox.Show(this, "这个路径不合法。", "Minict",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (_neededBytes > 0 && !CheckSpace(dir, _neededBytes))
                return;

            var opt = new InstallOptions
            {
                TargetDir = dir,
                AutoStart = _autoStart.Checked,
                DesktopShortcut = _desktop.Checked,
                LaunchAfter = _launch.Checked
            };

            SetBusy(true);

            string err = await Task.Run(() => Installer.Install(opt, OnProgress));

            if (IsDisposed) return;
            SetBusy(false);

            if (err != null)
            {
                _bar.Value = 0;
                _status.Text = "安装失败";
                MessageBox.Show(this, "安装没有完成：\n\n" + err, "Minict",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            if (opt.LaunchAfter)
            {
                try { Installer.Launch(opt.TargetDir); } catch { }
            }

            MessageBox.Show(this,
                "安装完成。\n\n" +
                "程序在托盘里，手机连上同一个 Wi-Fi 就能发现这台电脑。\n\n" +
                "第一次运行如果弹出 Windows 防火墙提示，请点「允许访问」，\n" +
                "否则手机搜不到这台机器。",
                "Minict 安装", MessageBoxButtons.OK, MessageBoxIcon.Information);

            Close();
        }

        private bool CheckSpace(string dir, long needed)
        {
            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(dir));
                if (string.IsNullOrEmpty(root)) return true;

                var drive = new DriveInfo(root);
                long free = drive.AvailableFreeSpace;
                long required = needed + 150L * 1024 * 1024;   // 留点余量给日志和系统

                if (free < required)
                {
                    MessageBox.Show(this,
                        string.Format("磁盘空间不够。\n\n需要约 {0} MB，{1} 只剩 {2} MB。",
                            required / 1024 / 1024, drive.Name, free / 1024 / 1024),
                        "Minict", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return false;
                }
            }
            catch
            {
            }
            return true;
        }

        private void OnProgress(int percent, string text)
        {
            if (IsDisposed) return;

            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<int, string>(OnProgress), percent, text); }
                catch (InvalidOperationException) { }
                return;
            }

            if (percent < 0) percent = 0;
            if (percent > 100) percent = 100;
            _bar.Value = percent;
            _status.Text = text;
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            _path.Enabled = !busy;
            _autoStart.Enabled = !busy;
            _desktop.Enabled = !busy;
            _launch.Enabled = !busy;
            _install.Enabled = !busy;
            _cancel.Enabled = !busy;
            _install.Text = busy ? "安装中…" : "安装";

            Cursor = busy ? Cursors.WaitCursor : Cursors.Default;
        }
    }
}
