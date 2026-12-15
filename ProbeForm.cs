using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using ArkPad.Core;
using ArkPad.Interop;

namespace M0Probe
{
    /// <summary>
    /// M0 可行性验证工具：环境体检 + 实时手柄监视 + 四个诊断按钮 + 11 项人工验证清单。
    ///
    /// 它不判断"游戏有没有收到输入"（工具没法知道），所以设计成"你来判断 + 打勾 + 导出报告"。
    /// 复用 arkpad 的输入层与映射引擎，所以这里能拖动就代表正式程序能拖动。
    /// </summary>
    internal sealed class ProbeForm : Form
    {
        private const uint SPI_GETMOUSE = 0x0003;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, int[] pvParam, uint fWinIni);

        private static readonly string[] ChecklistItems =
        {
            "1. 手柄 A 键能在游戏界面点动按钮（SendInput 生效）",
            "2. 已确认哪种运行身份可用（默认 / 管理员）",
            "3. 手柄 X 键送的暂停键在游戏内有反应",
            "4. 摇杆控指针跟手，无抖动、无漂移",
            "5. RT 按住能把干员拖到格子并成功部署",
            "6. 落位前的最后一段拖拽方向 = 干员朝向",
            "7. 已记录游戏内「设置→按键」可绑定的动作",
            "8. 已确认相机平移 / 缩放的有效输入方式",
            "9. 全屏独占与窗口化都验证过",
            "10. 触摸注入探针（可选，跳过不算失败）",
            "11. 目标进程名已确认（前台显示能对上）"
        };

        private readonly Config _cfg;
        private readonly MappingEngine _engine;
        private readonly RichTextBox _envBox;
        private readonly TextBox _padBox;
        private readonly TextBox _notesBox;
        private readonly CheckedListBox _list;
        private readonly Label _statusLabel;
        private readonly CheckBox _enableCheck;
        private readonly CheckBox _looseCheck;
        private readonly Label _padCaption;
        private readonly TabControl _tabs;
        private readonly Panel _bindingPanel;
        private readonly Dictionary<string, ComboBox> _bindingBoxes = new Dictionary<string, ComboBox>();
        private readonly Dictionary<string, KeyCaptureBox> _keyBoxes = new Dictionary<string, KeyCaptureBox>();
        private bool _bindingUpdating;
        private readonly System.Windows.Forms.Timer _tick;
        private int _ticks;
        private int _lastEventSeen;

        internal ProbeForm()
        {
            _cfg = Config.LoadOrCreate();
            _cfg.Enabled = false;                       // 探针默认不接管，勾选后才开始映射
            _engine = new MappingEngine(_cfg);

            Text = "ArkPad v0.4 — 明日方舟 PC 端手柄映射（非官方）";
            ClientSize = new Size(1000, 700);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9f);

            // ---------- 左列 ----------
            Controls.Add(Caption("环境体检", 12, 8));
            _envBox = new RichTextBox
            {
                Left = 12,
                Top = 30,
                Width = 452,
                Height = 220,
                ReadOnly = true,
                ScrollBars = RichTextBoxScrollBars.Both,
                WordWrap = false,
                DetectUrls = false,
                Font = new Font("Consolas", 8.5f),
                BackColor = Color.White
            };
            Controls.Add(_envBox);

            _padCaption = Caption("手柄实时状态（XInput）", 12, 258);
            Controls.Add(_padCaption);
            _padBox = new TextBox
            {
                Left = 12,
                Top = 280,
                Width = 452,
                Height = 164,
                Multiline = true,
                ReadOnly = true,
                WordWrap = false,
                Font = new Font("Consolas", 9f),
                BackColor = Color.White
            };
            Controls.Add(_padBox);

            Button clickButton = new Button { Left = 12, Top = 452, Width = 220, Height = 30, Text = "点击测试（3 次左键）" };
            clickButton.Click += OnClickTest;
            Controls.Add(clickButton);

            Button keyButton = new Button { Left = 244, Top = 452, Width = 220, Height = 30, Text = "按键测试（暂停键）" };
            keyButton.Click += OnKeyTest;
            Controls.Add(keyButton);

            Button dragButton = new Button { Left = 12, Top = 488, Width = 220, Height = 30, Text = "拖拽测试（按住画方框）" };
            dragButton.Click += OnDragTest;
            Controls.Add(dragButton);

            Button linearButton = new Button { Left = 244, Top = 488, Width = 220, Height = 30, Text = "指针线性度（测鼠标加速）" };
            linearButton.Click += OnLinearityTest;
            Controls.Add(linearButton);

            _enableCheck = new CheckBox
            {
                Left = 12,
                Top = 528,
                Width = 236,
                Height = 24,
                Text = "启用映射（手柄接管键鼠）"
            };
            _enableCheck.CheckedChanged += OnEnableChanged;
            Controls.Add(_enableCheck);

            _looseCheck = new CheckBox
            {
                Left = 256,
                Top = 528,
                Width = 208,
                Height = 24,
                Text = "宽松模式（不查前台）"
            };
            _looseCheck.CheckedChanged += OnLooseChanged;
            Controls.Add(_looseCheck);

            Label hint = new Label
            {
                Left = 12,
                Top = 556,
                Width = 452,
                Height = 58,
                Text = "摇杆→指针 · 右摇杆推=加速 · A 短按单击/长按拖拽 · B 取消\r\n" +
                       "X 暂停 · Y 变速 · RB 技能 · LB 撤退 · 长按 BACK 开关 · START 紧急松开\r\n" +
                       "每个键绑什么动作：右侧「键位绑定」页自由改",
                Font = new Font("Microsoft YaHei UI", 8.5f)
            };
            Controls.Add(hint);

            // ---------- 右列：键位绑定 / 验证清单 ----------
            _tabs = new TabControl { Left = 480, Top = 26, Width = 512, Height = 424 };

            TabPage bindTab = new TabPage("键位绑定");
            _bindingPanel = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
            BuildBindingRows();
            bindTab.Controls.Add(_bindingPanel);
            _tabs.TabPages.Add(bindTab);

            TabPage listTab = new TabPage("验证清单");
            _list = new CheckedListBox
            {
                Dock = DockStyle.Fill,
                CheckOnClick = true,
                IntegralHeight = false,
                Font = new Font("Microsoft YaHei UI", 9f)
            };
            foreach (string item in ChecklistItems) _list.Items.Add(item);
            listTab.Controls.Add(_list);
            _tabs.TabPages.Add(listTab);

            Controls.Add(_tabs);

            Controls.Add(Caption("备注（实测结论、异常现象）", 480, 456));
            _notesBox = new TextBox
            {
                Left = 480,
                Top = 478,
                Width = 512,
                Height = 76,
                Multiline = true,
                ScrollBars = ScrollBars.Vertical,
                Font = new Font("Microsoft YaHei UI", 9f)
            };
            Controls.Add(_notesBox);

            Button exportButton = new Button { Left = 480, Top = 562, Width = 140, Height = 28, Text = "导出报告" };
            exportButton.Click += OnExport;
            Controls.Add(exportButton);

            Button resetTargetButton = new Button { Left = 628, Top = 562, Width = 160, Height = 28, Text = "恢复默认识别" };
            resetTargetButton.Click += OnResetTarget;
            Controls.Add(resetTargetButton);

            Button adminButton = new Button { Left = 796, Top = 562, Width = 132, Height = 28, Text = "管理员重启" };
            adminButton.Click += OnRestartAsAdmin;
            Controls.Add(adminButton);

            Button identifyButton = new Button { Left = 480, Top = 598, Width = 300, Height = 28, Text = "识别游戏窗口（3 秒后取前台）" };
            identifyButton.Click += OnIdentifyWindow;
            Controls.Add(identifyButton);

            Button resetBindButton = new Button { Left = 788, Top = 598, Width = 140, Height = 28, Text = "恢复默认键位" };
            resetBindButton.Click += OnResetBindings;
            Controls.Add(resetBindButton);

            _statusLabel = new Label
            {
                Left = 12,
                Top = 640,
                Width = 976,
                Height = 32,
                BorderStyle = BorderStyle.FixedSingle,
                TextAlign = ContentAlignment.MiddleLeft,
                Text = "就绪。先启动游戏，再勾选「启用映射」。"
            };
            Controls.Add(_statusLabel);

            _envBox.Text = BuildEnvText();
            _padBox.Text = BuildPadText();

            _tick = new System.Windows.Forms.Timer { Interval = 60 };
            _tick.Tick += OnTick;
            _tick.Start();

            _engine.Start();
        }

        private static Label Caption(string text, int x, int y)
        {
            return new Label
            {
                Left = x,
                Top = y,
                Width = 452,
                Height = 18,
                Text = text,
                Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold)
            };
        }

        // ---------------- 环境信息 ----------------

        private string BuildEnvText()
        {
            StringBuilder sb = new StringBuilder();

            // ── 游戏识别（最重要，放最前面）──
            NativeInput.WindowInfo fg = NativeInput.GetForegroundWindowInfo();
            sb.AppendLine("前台：[" + ShortTitle(fg.Title) + "] 类名:" + Clip(fg.ClassName, 22) + " PID:" + fg.Pid);

            Process[] targets = SafeFindTarget();
            sb.AppendLine("① 进程枚举「" + _cfg.TargetProcessName + "」：" +
                          (targets.Length == 0 ? "未找到" : targets.Length + " 个"));

            List<NativeInput.WindowInfo> gameWindows = NativeInput.GetVisibleWindows().FindAll(MatchesTargetWindow);
            sb.AppendLine("② 窗口枚举（标题含「" + _cfg.TargetWindowTitle + "」+ 类名 " + _cfg.TargetWindowClass + "）：" +
                          (gameWindows.Count == 0 ? "未找到" : gameWindows.Count + " 个"));
            foreach (NativeInput.WindowInfo w in gameWindows)
            {
                sb.AppendLine("   → [" + ShortTitle(w.Title) + "] " + Clip(w.ClassName, 16) + " PID:" + w.Pid +
                              " 进程:" + ShowProcessName(w.Pid));
            }

            if (targets.Length == 0 && gameWindows.Count > 0)
            {
                sb.AppendLine("   ★ 进程不可见但窗口在 = ACE 保护，已自动改用窗口识别（正常）");
            }
            else if (gameWindows.Count == 0)
            {
                sb.AppendLine("   ★ 两条路都没找到：先启动游戏，再点右下角「识别游戏窗口」");
            }

            // SendInput 健康度放上面：它是"到底进没进游戏"的关键指标
            if (NativeInput.RejectedCount == 0)
            {
                sb.AppendLine("SendInput：正常（0 次被拒）");
            }
            else
            {
                sb.AppendLine("SendInput：被拒 " + NativeInput.RejectedCount + " 次，错误码 " +
                              NativeInput.LastErrorCode + " → 需要管理员权限");
            }

            sb.AppendLine("─".PadRight(54, '─'));
            sb.AppendLine("时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("系统：" + Environment.OSVersion.VersionString.Replace("Microsoft Windows NT ", "Windows ") + (Environment.Is64BitProcess ? " /64位" : " /32位"));
            sb.AppendLine("运行时：.NET " + Environment.Version);
            sb.AppendLine("权限：" + (IsElevated() ? "管理员" : "普通用户（收不到输入就点「管理员重启」）"));
            sb.AppendLine("INPUT 自检：" + (NativeInput.VerifyInputLayout() ? "通过" : "失败（结构体尺寸不对）"));

            Screen screen = Screen.PrimaryScreen;
            sb.AppendLine("主屏：" + screen.Bounds.Width + "x" + screen.Bounds.Height + "  DPI:" + (DeviceDpi * 100 / 96) + "%");

            int[] accel = new int[3];
            bool accelOk = SystemParametersInfo(SPI_GETMOUSE, 0, accel, 0);
            if (!accelOk) sb.AppendLine("鼠标加速：读取失败");
            else if (accel[2] != 0) sb.AppendLine("鼠标加速：已开启（建议关闭） 阈值 " + accel[0] + "/" + accel[1]);
            else sb.AppendLine("鼠标加速：已关闭（好）");

            sb.AppendLine("手柄 slot 0：" + (XInput.Read(0).Connected ? "已连接" : "未连接"));
            return sb.ToString();
        }

        private static string Clip(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return "?";
            return text.Length > max ? text.Substring(0, max) + "…" : text;
        }

        /// <summary>与 MappingEngine.MatchesTarget 同规则：标题含关键字 + 类名一致。</summary>
        private bool MatchesTargetWindow(NativeInput.WindowInfo window)
        {
            bool classOk = string.IsNullOrWhiteSpace(_cfg.TargetWindowClass) ||
                           string.Equals(window.ClassName, _cfg.TargetWindowClass, StringComparison.OrdinalIgnoreCase);
            bool titleOk = !string.IsNullOrWhiteSpace(_cfg.TargetWindowTitle) &&
                           !string.IsNullOrEmpty(window.Title) &&
                           window.Title.IndexOf(_cfg.TargetWindowTitle, StringComparison.OrdinalIgnoreCase) >= 0;
            return titleOk && classOk;
        }

        private static string ShortTitle(string title)
        {
            if (string.IsNullOrEmpty(title)) return "（无标题）";
            return title.Length > 20 ? title.Substring(0, 20) + "…" : title;
        }

        private static string ShowProcessName(uint pid)
        {
            string name = NativeInput.TryGetProcessName(pid);
            return string.IsNullOrEmpty(name) ? "读取不到（受保护）" : name;
        }

        private static bool IsElevated()
        {
            try
            {
                using (System.Security.Principal.WindowsIdentity identity = System.Security.Principal.WindowsIdentity.GetCurrent())
                {
                    return new System.Security.Principal.WindowsPrincipal(identity)
                        .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        private Process[] SafeFindTarget()
        {
            try { return Process.GetProcessesByName(_cfg.TargetProcessName); }
            catch { return new Process[0]; }
        }

        // ---------------- 手柄显示 ----------------

        private static string BuildPadText()
        {
            PadSnapshot pad = XInput.Read(0);
            if (!pad.Connected)
            {
                return "未连接\r\n\r\n" +
                       "排查顺序：\r\n" +
                       "1) 手柄是否切到 XInput / PC 模式（飞智一般是长按组合键切换）\r\n" +
                       "2) 换 USB 线直连，或用 2.4G 接收器\r\n" +
                       "3) 关掉可能抢占手柄的软件（Steam / DS4Windows / 飞智空间站的宏）";
            }

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("A " + Mark(pad, XInput.A) + "   B " + Mark(pad, XInput.B) + "   X " + Mark(pad, XInput.X) + "   Y " + Mark(pad, XInput.Y) +
                          "        LB " + Mark(pad, XInput.LB) + "   RB " + Mark(pad, XInput.RB));
            sb.AppendLine("Back " + Mark(pad, XInput.Back) + "   Start " + Mark(pad, XInput.Start) +
                          "   L3 " + Mark(pad, XInput.LThumb) + "   R3 " + Mark(pad, XInput.RThumb));
            sb.AppendLine("十字 上" + Mark(pad, XInput.DPadUp) + " 下" + Mark(pad, XInput.DPadDown) +
                          " 左" + Mark(pad, XInput.DPadLeft) + " 右" + Mark(pad, XInput.DPadRight));
            sb.AppendLine("LT " + Bar(pad.LT) + " " + pad.LT.ToString().PadLeft(3));
            sb.AppendLine("RT " + Bar(pad.RT) + " " + pad.RT.ToString().PadLeft(3));
            sb.AppendLine("LS x" + Axis(pad.LX) + "  y" + Axis(pad.LY));
            sb.AppendLine("RS x" + Axis(pad.RX) + "  y" + Axis(pad.RY));
            sb.AppendLine("（背键若在这里没反应 = 它走键盘映射，去飞智空间站设成游戏热键）");
            return sb.ToString();
        }

        private static string Mark(PadSnapshot pad, ushort mask)
        {
            return (pad.Buttons & mask) != 0 ? "●" : "○";
        }

        private static string Bar(byte value)
        {
            int filled = value / 26;
            if (filled > 10) filled = 10;
            return "[" + new string('#', filled) + new string('.', 10 - filled) + "]";
        }

        private static string Axis(short value)
        {
            return (value / 32767.0).ToString("+0.00;-0.00;0.00");
        }

        // ---------------- 键位绑定 ----------------

        private void BuildBindingRows()
        {
            int y = 4;
            foreach (string id in PadButtons.All)
            {
                Label label = new Label
                {
                    Left = 6,
                    Top = y + 3,
                    Width = 110,
                    Height = 18,
                    Text = PadButtons.DisplayName(id),
                    Font = new Font("Microsoft YaHei UI", 8.5f)
                };
                _bindingPanel.Controls.Add(label);

                ComboBox box = new ComboBox
                {
                    Left = 116,
                    Top = y,
                    Width = 190,
                    DropDownStyle = ComboBoxStyle.DropDownList,
                    Font = new Font("Microsoft YaHei UI", 8.5f)
                };
                box.Tag = id;
                foreach (PadAction action in PadActions.All) box.Items.Add(PadActions.DisplayName(action));
                box.SelectedIndex = PadActions.IndexOf(_cfg.ActionOf(id));
                box.SelectedIndexChanged += OnBindingChanged;
                _bindingPanel.Controls.Add(box);
                _bindingBoxes[id] = box;

                KeyCaptureBox keyBox = new KeyCaptureBox
                {
                    Left = 310,
                    Top = y,
                    Width = 172,
                    Font = new Font("Consolas", 8.5f),
                    Tag = id,
                    Text = _cfg.CustomKeyOf(id)
                };
                keyBox.KeyDown += OnCustomKeyDown;
                keyBox.TextChanged += OnCustomKeyTextChanged;
                _bindingPanel.Controls.Add(keyBox);
                _keyBoxes[id] = keyBox;

                y += 22;
            }

            Label note = new Label
            {
                Left = 6,
                Top = y + 6,
                Width = 470,
                Height = 72,
                Text = "右侧框 = 「自定义按键 / 组合键」的内容：点进框里直接按键盘即可录制（支持 Ctrl+Alt+Shift）。\r\n" +
                       "例如 F9、Ctrl+Shift+F9、Alt+1；Backspace/Delete 清空。改了即时生效并写盘。\r\n" +
                       "A 默认「短按单击 / 长按拖拽」，长按阈值 DragHoldMs（默认 220ms）；开关映射需长按 0.8 秒。",
                Font = new Font("Microsoft YaHei UI", 8f)
            };
            _bindingPanel.Controls.Add(note);
        }

        /// <summary>能接收 Tab / 方向键的 TextBox，否则这些键会被当成焦点切换。</summary>
        private sealed class KeyCaptureBox : TextBox
        {
            protected override bool IsInputKey(Keys keyData)
            {
                Keys key = keyData & Keys.KeyCode;
                if (key == Keys.Tab || key == Keys.Left || key == Keys.Right ||
                    key == Keys.Up || key == Keys.Down)
                {
                    return true;
                }
                return base.IsInputKey(keyData);
            }
        }

        private void OnCustomKeyDown(object sender, KeyEventArgs e)
        {
            TextBox box = sender as TextBox;
            if (box == null) return;

            e.SuppressKeyPress = true;
            e.Handled = true;

            Keys keyCode = e.KeyCode;

            // 只按修饰键时先不动，等真正的键
            if (keyCode == Keys.ControlKey || keyCode == Keys.ShiftKey || keyCode == Keys.Menu ||
                keyCode == Keys.LWin || keyCode == Keys.RWin)
            {
                return;
            }

            if (keyCode == Keys.Back || keyCode == Keys.Delete)
            {
                box.Text = string.Empty;
                return;
            }

            StringBuilder sb = new StringBuilder();
            if (e.Control) sb.Append("Ctrl+");
            if (e.Alt) sb.Append("Alt+");
            if (e.Shift) sb.Append("Shift+");
            sb.Append(keyCode.ToString());
            box.Text = sb.ToString();
        }

        private void OnCustomKeyTextChanged(object sender, EventArgs e)
        {
            if (_bindingUpdating) return;

            TextBox box = sender as TextBox;
            if (box == null) return;
            string id = box.Tag as string;
            if (string.IsNullOrEmpty(id)) return;

            if (_cfg.CustomKeys == null) _cfg.CustomKeys = Config.CreateDefaultCustomKeys();
            _cfg.CustomKeys[id] = box.Text ?? string.Empty;
            try { _cfg.Save(); } catch { }
            _statusLabel.Text = "自定义键已更新：" + PadButtons.DisplayName(id) + " → " + _cfg.CustomKeyOf(id);
        }

        private void OnBindingChanged(object sender, EventArgs e)
        {
            if (_bindingUpdating) return;

            ComboBox box = sender as ComboBox;
            if (box == null) return;
            string id = box.Tag as string;
            if (string.IsNullOrEmpty(id)) return;

            int index = box.SelectedIndex;
            if (index < 0 || index >= PadActions.All.Length) return;

            PadAction action = PadActions.All[index];
            if (_cfg.Bindings == null) _cfg.Bindings = Config.CreateDefaultBindings();
            _cfg.Bindings[id] = action.ToString();
            _engine.ReloadBindings();

            KeyCaptureBox keyBox;
            if (_keyBoxes.TryGetValue(id, out keyBox)) keyBox.Enabled = true;

            try { _cfg.Save(); } catch { }
            _statusLabel.Text = "键位已改：" + PadButtons.DisplayName(id) + " → " + PadActions.DisplayName(action);
        }

        private void OnResetBindings(object sender, EventArgs e)
        {
            _cfg.Bindings = Config.CreateDefaultBindings();
            _engine.ReloadBindings();

            string saved;
            try { _cfg.Save(); saved = "已保存"; }
            catch (Exception ex) { saved = "保存失败：" + ex.Message; }

            _bindingUpdating = true;
            foreach (KeyValuePair<string, ComboBox> pair in _bindingBoxes)
            {
                pair.Value.SelectedIndex = PadActions.IndexOf(_cfg.ActionOf(pair.Key));
                KeyCaptureBox keyBox;
                if (_keyBoxes.TryGetValue(pair.Key, out keyBox)) keyBox.Enabled = true;
            }
            _bindingUpdating = false;

            _statusLabel.Text = "键位已恢复默认（A 短按单击/长按拖拽，B 取消，X 暂停，Y 变速，RB 技能，LB 撤退）。" + saved;
        }

        // ---------------- 诊断动作 ----------------

        private void OnClickTest(object sender, EventArgs e)
        {
            for (int i = 3; i >= 1; i--)
            {
                _statusLabel.Text = i + " 秒后发送 3 次左键单击 —— 请立刻把鼠标移到游戏里的按钮上…";
                Application.DoEvents();
                Thread.Sleep(1000);
            }

            for (int i = 0; i < 3; i++)
            {
                NativeInput.Mouse(NativeInput.MOUSEEVENTF_LEFTDOWN);
                Thread.Sleep(40);
                NativeInput.Mouse(NativeInput.MOUSEEVENTF_LEFTUP);
                Application.DoEvents();
                Thread.Sleep(260);
            }

            _statusLabel.Text = "已发送 3 次单击 —— 游戏里有反应吗？有就勾第 1 项，没有就先改配置或用管理员运行重试。";
        }

        private void OnKeyTest(object sender, EventArgs e)
        {
            ushort vk = KeyMap.Vk(_cfg.Keys.Pause);
            if (vk == 0)
            {
                _statusLabel.Text = "配置里的暂停键名无效：" + _cfg.Keys.Pause + "（改成 Space 之类）";
                return;
            }

            NativeInput.TapKey(vk, 40);
            _statusLabel.Text = "已发送按键「" + _cfg.Keys.Pause + "」—— 游戏有反应吗？有就勾第 3 项。";
        }

        private void OnDragTest(object sender, EventArgs e)
        {
            _statusLabel.Text = "2 秒后在光标处按住并画一个方框 —— 请把光标放到画图里，或直接在游戏战场上空拖…";
            Application.DoEvents();
            Thread.Sleep(2000);

            NativeInput.Mouse(NativeInput.MOUSEEVENTF_LEFTDOWN);
            for (int i = 0; i < 40; i++) { NativeInput.MoveRelative(6, 0); Thread.Sleep(8); }
            for (int i = 0; i < 40; i++) { NativeInput.MoveRelative(0, 6); Thread.Sleep(8); }
            for (int i = 0; i < 40; i++) { NativeInput.MoveRelative(-6, 0); Thread.Sleep(8); }
            for (int i = 0; i < 40; i++) { NativeInput.MoveRelative(0, -6); Thread.Sleep(8); }
            NativeInput.Mouse(NativeInput.MOUSEEVENTF_LEFTUP);

            _statusLabel.Text = "拖拽完成 —— 画图里应出现方框；游戏里应能拖动镜头。对得上就说明「按住拖拽」这条路通。";
        }

        private void OnLinearityTest(object sender, EventArgs e)
        {
            int centerX = Screen.PrimaryScreen.Bounds.Width / 2;
            int centerY = Screen.PrimaryScreen.Bounds.Height / 2;

            StringBuilder sb = new StringBuilder("指针线性度（请求 → 实际）：");
            int[] steps = { 10, 20, 40, 80 };
            foreach (int step in steps)
            {
                int x0, y0, x1, y1;
                NativeInput.MoveAbsolute(centerX, centerY);
                Thread.Sleep(40);
                NativeInput.GetCursor(out x0, out y0);
                NativeInput.MoveRelative(step, 0);
                Thread.Sleep(40);
                NativeInput.GetCursor(out x1, out y1);
                sb.Append(" " + step + "→" + Math.Abs(x1 - x0));
            }
            sb.Append("（比值明显 >1 就是鼠标加速在放大位移，去鼠标设置里关掉「提高指针精确度」）");

            _statusLabel.Text = sb.ToString();
        }

        private void OnEnableChanged(object sender, EventArgs e)
        {
            _engine.Enabled = _enableCheck.Checked;
            _statusLabel.Text = _enableCheck.Checked
                ? "映射已启用 —— 摇杆控指针，A 单击，RT 按住拖拽，X 暂停，Y 倍速，RB 技能，LB 撤退"
                : "映射已停止";
        }

        /// <summary>点一下 → 3 秒内切到游戏窗口 → 自动把标题/类名/进程名写进配置。</summary>
        private void OnIdentifyWindow(object sender, EventArgs e)
        {
            _statusLabel.Text = "3 秒内请切到游戏窗口（Alt+Tab 或点任务栏），不要停在探针上…";
            Application.DoEvents();
            Thread.Sleep(3000);

            NativeInput.WindowInfo fg = NativeInput.GetForegroundWindowInfo();
            if (fg.Handle == IntPtr.Zero || string.IsNullOrEmpty(fg.Title))
            {
                _statusLabel.Text = "没读到前台窗口，请再点一次";
                return;
            }

            // 防呆：别把探针自己认成游戏（探针标题里也带"明日方舟"，这是之前踩过的坑）
            int selfPid = Process.GetCurrentProcess().Id;
            if (fg.Pid == selfPid || fg.ClassName.StartsWith("WindowsForms10", StringComparison.OrdinalIgnoreCase))
            {
                _statusLabel.Text = "识别到的是探针自己（PID " + fg.Pid + "）—— 请先切到游戏窗口再点这个按钮。配置未改动。";
                return;
            }

            string processName = NativeInput.TryGetProcessName(fg.Pid);
            _cfg.TargetWindowTitle = fg.Title;
            _cfg.TargetWindowClass = fg.ClassName;
            if (!string.IsNullOrEmpty(processName)) _cfg.TargetProcessName = processName;

            string saved;
            try { _cfg.Save(); saved = "已保存到配置"; }
            catch (Exception ex) { saved = "保存失败：" + ex.Message; }

            _envBox.Text = BuildEnvText();
            _statusLabel.Text = "已识别：标题「" + fg.Title + "」 类名「" + fg.ClassName + "」 PID " + fg.Pid +
                                "  进程名：" + ShowProcessName(fg.Pid) + "　—　" + saved;
        }

        /// <summary>把目标恢复成官服 PC 端的默认识别值。</summary>
        private void OnResetTarget(object sender, EventArgs e)
        {
            _cfg.TargetWindowTitle = "明日方舟";
            _cfg.TargetWindowClass = "UnityWndClass";
            _cfg.TargetProcessName = "Arknights";

            string saved;
            try { _cfg.Save(); saved = "已保存"; }
            catch (Exception ex) { saved = "保存失败：" + ex.Message; }

            _envBox.Text = BuildEnvText();
            _statusLabel.Text = "已恢复默认：窗口标题含「明日方舟」+ 类名 UnityWndClass（进程名 Arknights 仅作补充）。" + saved;
        }

        private void OnLooseChanged(object sender, EventArgs e)
        {
            _cfg.OnlyWhenFocused = !_looseCheck.Checked;
            _statusLabel.Text = _looseCheck.Checked
                ? "宽松模式：不再检查「是不是游戏在前台」，手柄在任何窗口下都会输出（诊断用，平时关掉）"
                : "严格模式：只有游戏窗口在前台时才输出";
        }

        private void OnRestartAsAdmin(object sender, EventArgs e)
        {
            string exe = Application.ExecutablePath;
            if (string.Equals(Path.GetFileNameWithoutExtension(exe), "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                _statusLabel.Text = "当前是 dotnet 启动的，请关掉窗口，改用「管理员身份的终端」重新 dotnet run";
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo { FileName = exe, UseShellExecute = true, Verb = "runas" });
                Close();
            }
            catch (Exception ex)
            {
                _statusLabel.Text = "提权重启失败（可能点了「否」）：" + ex.Message;
            }
        }

        private void OnTick(object sender, EventArgs e)
        {
            _padBox.Text = BuildPadText();

            string focus = !_cfg.OnlyWhenFocused ? "不检查" : (_engine.Focused ? "是" : "否");
            _padCaption.Text = "手柄实时状态　映射：" + (_engine.Enabled ? "开" : "关") + "　游戏在前台：" + focus;

            if (_engine.LastEventId != _lastEventSeen)
            {
                _lastEventSeen = _engine.LastEventId;
                _statusLabel.Text = "【手柄】" + _engine.LastEvent;
            }

            _ticks++;
            if (_ticks % 8 == 0) _envBox.Text = BuildEnvText();
        }

        // ---------------- 报告 ----------------

        private void OnExport(object sender, EventArgs e)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("# M0 验证报告 — 明日方舟 PC 端 / 手柄");
            sb.AppendLine();
            sb.AppendLine("生成时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine();
            sb.AppendLine("## 环境");
            sb.AppendLine();
            sb.AppendLine("```");
            sb.AppendLine(_envBox.Text.TrimEnd());
            sb.AppendLine("```");
            sb.AppendLine();
            sb.AppendLine("## 验证清单");
            sb.AppendLine();
            for (int i = 0; i < _list.Items.Count; i++)
            {
                sb.AppendLine((_list.GetItemChecked(i) ? "- [x] " : "- [ ] ") + _list.Items[i]);
            }
            sb.AppendLine();
            sb.AppendLine("## 备注");
            sb.AppendLine();
            sb.AppendLine(string.IsNullOrWhiteSpace(_notesBox.Text) ? "(无)" : _notesBox.Text);

            string path = Path.Combine(AppContext.BaseDirectory, "m0-report.md");
            try
            {
                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                _statusLabel.Text = "报告已导出：" + path;
            }
            catch (Exception ex)
            {
                _statusLabel.Text = "导出失败：" + ex.Message;
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _tick.Stop();
            _engine.Dispose();
            base.OnFormClosed(e);
        }
    }
}
