using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace NomadCoopUI
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        private static void Main()
        {
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }

    internal sealed class SimpleConfig
    {
        public string mode = "manual";
        public string transport = "KCP";
        public int hostBindPort = 7777;
        public string joinAddress = "";
        public int joinPort = 7777;
        public int maxPlayers = 2;
        public int tickRate = 30;
        public int kcpIntervalMs = 10;
        public int kcpTimeoutMs = 15000;
        public string worldName = "Nomad Coop V1";
        public int worldSeed = 0;
        public string continueSlotId = "";
        public string roomPassword = "";
        public bool enablePreflightProbe = true;
        public bool autoReconnect = true;
        public int reconnectMaxAttempts = 5;
        public float reconnectBaseDelaySec = 3.0f;
        public bool useSaveSandbox = true;
        public string sandboxSaveDir = @"D:\NomadDrive_CoopBackups\sandbox_saves\EvilSave";
        public string overlayToggleKey = "F8";
        public bool showOverlayOnStart = false;
    }

    internal sealed class SlotOption
    {
        public string SlotId;
        public string Label;
        public override string ToString() { return Label; }
    }

    internal sealed class MainForm : Form
    {
        // Palette
        private static readonly Color BgDark      = Color.FromArgb(20, 23, 31);
        private static readonly Color CardBg      = Color.FromArgb(30, 35, 48);
        private static readonly Color InputBg     = Color.FromArgb(22, 26, 36);
        private static readonly Color BorderCol   = Color.FromArgb(52, 60, 80);
        private static readonly Color TextPrimary = Color.FromArgb(241, 245, 249);
        private static readonly Color TextMuted   = Color.FromArgb(148, 163, 184);
        private static readonly Color AccentGreen = Color.FromArgb(16, 185, 129);
        private static readonly Color AccentBlue  = Color.FromArgb(59, 130, 246);
        private static readonly Color AccentAmber = Color.FromArgb(245, 158, 11);
        private static readonly Color AccentRed   = Color.FromArgb(239, 68, 68);

        private string _toolDir;
        private string _gameDir;
        private string _cfgPath;
        private string _logPath;
        private SimpleConfig _cfg;

        // UI Controls
        private Label _lblGuardBadge;
        private Button _btnTabHost;
        private Button _btnTabJoin;
        private Panel _panelHost;
        private Panel _panelJoin;

        // Host controls
        private ComboBox _cbHostIp;
        private ComboBox _cbHostSlot;
        private TextBox _txtWorldName;
        private Button _btnCopyAddr;
        private Button _btnStartHost;

        // Join controls
        private TextBox _txtJoinAddr;
        private Label _lblProbeResult;
        private Button _btnProbe;
        private Button _btnStartJoin;

        // Status & Timer
        private Label _lblStatus;
        private System.Windows.Forms.Timer _pollTimer;
        private string _lastLogLine = "";

        public MainForm()
        {
            ResolvePaths();
            _cfg = LoadConfig();
            BuildUi();
            EnsureBridgeInstalledSilently();
            RefreshHostIps();
            RefreshSandboxSlots();
            UpdateGuardBadge();

            _pollTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            _pollTimer.Tick += (s, e) => PollGameLog();
            _pollTimer.Start();
        }

        private void ResolvePaths()
        {
            _toolDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            string parent = Directory.GetParent(_toolDir) != null ? Directory.GetParent(_toolDir).FullName : _toolDir;
            if (File.Exists(Path.Combine(parent, "Nomad Drive.exe")))
                _gameDir = parent;
            else if (File.Exists(Path.Combine(_toolDir, "Nomad Drive.exe")))
                _gameDir = _toolDir;
            else if (File.Exists(@"D:\steam\steamapps\common\Nomad Drive\Nomad Drive.exe"))
                _gameDir = @"D:\steam\steamapps\common\Nomad Drive";
            else
                _gameDir = parent;

            _cfgPath = Path.Combine(_toolDir, "config.json");
            _logPath = Path.Combine(_toolDir, "logs", "coop.log");
        }

        private void BuildUi()
        {
            Text = "Nomad Drive 双人直连联机工具";
            ClientSize = new Size(540, 495);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = BgDark;
            ForeColor = TextPrimary;
            Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular);

            // Header
            var lblTitle = new Label
            {
                Text = "Nomad Drive 极速双人联机",
                Font = new Font("Microsoft YaHei UI", 15f, FontStyle.Bold),
                ForeColor = TextPrimary,
                Location = new Point(22, 16),
                AutoSize = true
            };
            Controls.Add(lblTitle);

            var lblSub = new Label
            {
                Text = "复用原生 KCP 低延迟直连 · 无需游戏内繁琐操作",
                Font = new Font("Microsoft YaHei UI", 8.8f),
                ForeColor = TextMuted,
                Location = new Point(24, 48),
                AutoSize = true
            };
            Controls.Add(lblSub);

            _lblGuardBadge = new Label
            {
                Text = "🛡 存档保护：沙盒副本隔离中（原始存档零改动）",
                Font = new Font("Microsoft YaHei UI", 8.8f, FontStyle.Bold),
                ForeColor = AccentGreen,
                BackColor = Color.FromArgb(20, 45, 42),
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(10, 0, 10, 0),
                Location = new Point(22, 74),
                Size = new Size(496, 30)
            };
            Controls.Add(_lblGuardBadge);

            // Tab Switcher
            _btnTabHost = MakeTabButton("我是主机 · 创建房间", new Point(22, 116), new Size(244, 40), true);
            _btnTabJoin = MakeTabButton("我是好友 · 加入房间", new Point(274, 116), new Size(244, 40), false);
            _btnTabHost.Click += (s, e) => SwitchTab(true);
            _btnTabJoin.Click += (s, e) => SwitchTab(false);
            Controls.Add(_btnTabHost);
            Controls.Add(_btnTabJoin);

            // Host Card
            _panelHost = new Panel
            {
                Location = new Point(22, 166),
                Size = new Size(496, 224),
                BackColor = CardBg
            };
            BuildHostCard(_panelHost);
            Controls.Add(_panelHost);

            // Join Card
            _panelJoin = new Panel
            {
                Location = new Point(22, 166),
                Size = new Size(496, 224),
                BackColor = CardBg,
                Visible = false
            };
            BuildJoinCard(_panelJoin);
            Controls.Add(_panelJoin);

            // Bottom Action Bar
            var btnSettings = MakeMiniButton("⚙ 端口/协议", new Point(22, 402), new Size(116, 32));
            btnSettings.Click += (s, e) => OpenSettingsDialog();
            Controls.Add(btnSettings);

            var btnFirewall = MakeMiniButton("🛡 放行防火墙", new Point(146, 402), new Size(118, 32));
            btnFirewall.Click += (s, e) => AddFirewallRules();
            Controls.Add(btnFirewall);

            var btnBackup = MakeMiniButton("💾 备份/恢复", new Point(272, 402), new Size(118, 32));
            btnBackup.Click += (s, e) => ShowSaveMenu();
            Controls.Add(btnBackup);

            var btnUninstall = MakeMiniButton("🗑 卸载还原", new Point(398, 402), new Size(120, 32));
            btnUninstall.Click += (s, e) => RunUninstall();
            Controls.Add(btnUninstall);

            // Status Footer
            _lblStatus = new Label
            {
                Text = "就绪：选择「创建房间」或「加入房间」，一键即可开玩。",
                Font = new Font("Microsoft YaHei UI", 8.5f),
                ForeColor = TextMuted,
                BackColor = Color.FromArgb(15, 18, 25),
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(12, 0, 12, 0),
                Location = new Point(0, 448),
                Size = new Size(540, 47)
            };
            _lblStatus.Cursor = Cursors.Hand;
            _lblStatus.Click += (s, e) => OpenLogFile();
            Controls.Add(_lblStatus);
        }

        private void BuildHostCard(Panel p)
        {
            var l1 = new Label { Text = "1. 发给好友的连接地址（优先选虚拟局域网 IP，如 26.x / 100.x）：", ForeColor = TextMuted, Location = new Point(16, 14), AutoSize = true };
            p.Controls.Add(l1);

            _cbHostIp = new ComboBox
            {
                Location = new Point(16, 38),
                Size = new Size(346, 30),
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = InputBg,
                ForeColor = TextPrimary,
                FlatStyle = FlatStyle.Flat
            };
            p.Controls.Add(_cbHostIp);

            _btnCopyAddr = new Button
            {
                Text = "📋 复制地址",
                Location = new Point(370, 36),
                Size = new Size(110, 30),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(45, 55, 72),
                ForeColor = TextPrimary,
                Cursor = Cursors.Hand
            };
            _btnCopyAddr.FlatAppearance.BorderColor = BorderCol;
            _btnCopyAddr.Click += (s, e) => CopySelectedHostAddr();
            p.Controls.Add(_btnCopyAddr);

            var l2 = new Label { Text = "2. 选择存档（在沙盒副本中运行，原存档绝对安全）：", ForeColor = TextMuted, Location = new Point(16, 78), AutoSize = true };
            p.Controls.Add(l2);

            _cbHostSlot = new ComboBox
            {
                Location = new Point(16, 102),
                Size = new Size(270, 30),
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = InputBg,
                ForeColor = TextPrimary,
                FlatStyle = FlatStyle.Flat
            };
            _cbHostSlot.SelectedIndexChanged += (s, e) =>
            {
                var opt = _cbHostSlot.SelectedItem as SlotOption;
                _txtWorldName.Enabled = (opt == null || string.IsNullOrEmpty(opt.SlotId));
            };
            p.Controls.Add(_cbHostSlot);

            _txtWorldName = new TextBox
            {
                Text = _cfg.worldName,
                Location = new Point(296, 102),
                Size = new Size(184, 28),
                BackColor = InputBg,
                ForeColor = TextPrimary,
                BorderStyle = BorderStyle.FixedSingle
            };
            p.Controls.Add(_txtWorldName);

            _btnStartHost = new Button
            {
                Text = "🚀 一键创建房间并启动游戏",
                Font = new Font("Microsoft YaHei UI", 11.5f, FontStyle.Bold),
                Location = new Point(16, 150),
                Size = new Size(464, 52),
                FlatStyle = FlatStyle.Flat,
                BackColor = AccentGreen,
                ForeColor = Color.White,
                Cursor = Cursors.Hand
            };
            _btnStartHost.FlatAppearance.BorderSize = 0;
            _btnStartHost.Click += (s, e) => LaunchHost();
            p.Controls.Add(_btnStartHost);
        }

        private void BuildJoinCard(Panel p)
        {
            var l1 = new Label { Text = "1. 粘贴主机发来的地址（如 26.x.x.x:7777 或 192.168.1.10:7777）：", ForeColor = TextMuted, Location = new Point(16, 16), AutoSize = true };
            p.Controls.Add(l1);

            string initAddr = string.IsNullOrWhiteSpace(_cfg.joinAddress) || _cfg.joinAddress == "127.0.0.1"
                ? ""
                : $"{_cfg.joinAddress}:{_cfg.joinPort}";

            _txtJoinAddr = new TextBox
            {
                Text = initAddr,
                Font = new Font("Consolas", 12f),
                Location = new Point(16, 44),
                Size = new Size(340, 32),
                BackColor = InputBg,
                ForeColor = TextPrimary,
                BorderStyle = BorderStyle.FixedSingle
            };
            p.Controls.Add(_txtJoinAddr);

            _btnProbe = new Button
            {
                Text = "🔍 测速连通",
                Location = new Point(366, 43),
                Size = new Size(114, 33),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(45, 55, 72),
                ForeColor = TextPrimary,
                Cursor = Cursors.Hand
            };
            _btnProbe.FlatAppearance.BorderColor = BorderCol;
            _btnProbe.Click += (s, e) => RunProbeAsync(false);
            p.Controls.Add(_btnProbe);

            _lblProbeResult = new Label
            {
                Text = "提示：输入地址后点「测速连通」可 2 秒确认延迟、防火墙和版本是否一致。",
                Font = new Font("Microsoft YaHei UI", 8.8f),
                ForeColor = TextMuted,
                Location = new Point(16, 88),
                Size = new Size(464, 48)
            };
            p.Controls.Add(_lblProbeResult);

            _btnStartJoin = new Button
            {
                Text = "🎮 一键加入房间并启动游戏",
                Font = new Font("Microsoft YaHei UI", 11.5f, FontStyle.Bold),
                Location = new Point(16, 150),
                Size = new Size(464, 52),
                FlatStyle = FlatStyle.Flat,
                BackColor = AccentBlue,
                ForeColor = Color.White,
                Cursor = Cursors.Hand
            };
            _btnStartJoin.FlatAppearance.BorderSize = 0;
            _btnStartJoin.Click += (s, e) => RunProbeAsync(true);
            p.Controls.Add(_btnStartJoin);
        }

        private Button MakeTabButton(string text, Point loc, Size size, bool active)
        {
            var b = new Button
            {
                Text = text,
                Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold),
                Location = loc,
                Size = size,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand
            };
            b.FlatAppearance.BorderSize = 1;
            StyleTab(b, active);
            return b;
        }

        private void StyleTab(Button b, bool active)
        {
            b.BackColor = active ? CardBg : Color.FromArgb(24, 28, 38);
            b.ForeColor = active ? TextPrimary : TextMuted;
            b.FlatAppearance.BorderColor = active ? AccentBlue : BorderCol;
        }

        private Button MakeMiniButton(string text, Point loc, Size size)
        {
            var b = new Button
            {
                Text = text,
                Font = new Font("Microsoft YaHei UI", 8.5f),
                Location = loc,
                Size = size,
                FlatStyle = FlatStyle.Flat,
                BackColor = CardBg,
                ForeColor = TextPrimary,
                Cursor = Cursors.Hand
            };
            b.FlatAppearance.BorderColor = BorderCol;
            return b;
        }

        private void SwitchTab(bool host)
        {
            _panelHost.Visible = host;
            _panelJoin.Visible = !host;
            StyleTab(_btnTabHost, host);
            StyleTab(_btnTabJoin, !host);
        }

        // ------------------------------------------------------------------ Actions

        private void EnsureBridgeInstalledSilently()
        {
            try
            {
                string winhttpDst = Path.Combine(_gameDir, "winhttp.dll");
                string iniDst = Path.Combine(_gameDir, "doorstop_config.ini");
                string winhttpSrc = Path.Combine(_toolDir, "deps", "doorstop", "winhttp.dll");

                if (!File.Exists(winhttpDst) && File.Exists(winhttpSrc))
                    File.Copy(winhttpSrc, winhttpDst, true);

                if (!File.Exists(iniDst) && Directory.Exists(_gameDir))
                {
                    string ini =
                        "[General]\r\nenabled = true\r\ntarget_assembly=NomadCoopTool\\dist\\NomadCoopTool.dll\r\n" +
                        "redirect_output_log = false\r\nboot_config_override =\r\nignore_disable_switch = false\r\n\r\n" +
                        "[UnityMono]\r\ndll_search_path_override =\r\ndebug_enabled = false\r\ndebug_address = 127.0.0.1:10000\r\ndebug_suspend = false\r\n\r\n" +
                        "[Extra]\r\nbypass_vulkan = false\r\n";
                    File.WriteAllText(iniDst, ini, Encoding.ASCII);
                }
            }
            catch (Exception ex)
            {
                SetStatus("自动部署加载器提示: " + ex.Message, AccentAmber);
            }
        }

        private void UpdateGuardBadge()
        {
            if (_cfg.useSaveSandbox)
            {
                _lblGuardBadge.Text = $"🛡 存档保护已开启：仅读写沙盒副本 · 协议 {_cfg.transport} · 端口 {_cfg.hostBindPort} · {_cfg.tickRate}Hz";
                _lblGuardBadge.ForeColor = AccentGreen;
            }
            else
            {
                _lblGuardBadge.Text = $"⚠ 存档沙盒已关闭（直接读写原存档） · 协议 {_cfg.transport} · 端口 {_cfg.hostBindPort}";
                _lblGuardBadge.ForeColor = AccentAmber;
            }
        }

        private void RefreshHostIps()
        {
            _cbHostIp.Items.Clear();
            var list = new List<string>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    string desc = (ni.Name + " " + ni.Description).ToLowerInvariant();
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string ip = ua.Address.ToString();
                        if (ip.StartsWith("169.254.")) continue;

                        bool isVlan = ip.StartsWith("26.") || ip.StartsWith("100.") ||
                                      desc.Contains("radmin") || desc.Contains("tailscale") ||
                                      desc.Contains("zerotier") || desc.Contains("wireguard") || desc.Contains("oray");
                        string label = isVlan
                            ? $"[推荐·远程虚拟局域网] {ip}:{_cfg.hostBindPort}"
                            : $"[局域网] {ip}:{_cfg.hostBindPort}";
                        if (isVlan) list.Insert(0, label);
                        else list.Add(label);
                    }
                }
            }
            catch { }

            if (list.Count == 0) list.Add($"[本机] 127.0.0.1:{_cfg.hostBindPort}");
            foreach (var item in list) _cbHostIp.Items.Add(item);
            _cbHostIp.SelectedIndex = 0;
        }

        private void RefreshSandboxSlots()
        {
            _cbHostSlot.Items.Clear();
            _cbHostSlot.Items.Add(new SlotOption { SlotId = "", Label = "✨ 新建联机世界" });

            string root = _cfg.useSaveSandbox
                ? _cfg.sandboxSaveDir
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @"AppData\LocalLow\Indie Devil\Nomad Drive\EvilSave");

            try
            {
                if (Directory.Exists(root))
                {
                    var slots = new List<SlotOption>();
                    foreach (string dir in Directory.GetDirectories(root, "slot_*"))
                    {
                        string id = Path.GetFileName(dir);
                        string name = id;
                        string saved = "";
                        string meta = Path.Combine(dir, "meta.json");
                        if (File.Exists(meta))
                        {
                            string txt = File.ReadAllText(meta, Encoding.UTF8);
                            var mn = Regex.Match(txt, "\"displayName\"\\s*:\\s*\"([^\"]+)\"");
                            if (mn.Success) name = mn.Groups[1].Value;
                            var md = Regex.Match(txt, "\"lastSavedAt\"\\s*:\\s*\"([^\"]+)\"");
                            if (md.Success && md.Groups[1].Value.Length >= 16)
                                saved = md.Groups[1].Value.Substring(5, 11).Replace('T', ' ');
                        }
                        slots.Add(new SlotOption { SlotId = id, Label = $"📂 {name} ({saved})" });
                    }
                    slots.Sort((a, b) => string.Compare(b.Label, a.Label, StringComparison.Ordinal));
                    foreach (var s in slots) _cbHostSlot.Items.Add(s);
                }
            }
            catch { }

            _cbHostSlot.SelectedIndex = 0;
        }

        private void CopySelectedHostAddr()
        {
            string raw = _cbHostIp.SelectedItem != null ? _cbHostIp.SelectedItem.ToString() : "";
            var m = Regex.Match(raw, @"(\d+\.\d+\.\d+\.\d+:\d+)");
            string addr = m.Success ? m.Groups[1].Value : $"127.0.0.1:{_cfg.hostBindPort}";
            Clipboard.SetText(addr);
            SetStatus($"已复制 {addr} 到剪贴板，直接发给好友粘贴即可！", AccentGreen);
        }

        private void LaunchHost()
        {
            string exe = Path.Combine(_gameDir, "Nomad Drive.exe");
            if (!File.Exists(exe))
            {
                MessageBox.Show("未找到游戏主程序:\n" + exe, "路径错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            EnsureBridgeInstalledSilently();
            var slot = _cbHostSlot.SelectedItem as SlotOption;
            _cfg.mode = "host";
            _cfg.continueSlotId = slot != null ? slot.SlotId : "";
            _cfg.worldName = string.IsNullOrWhiteSpace(_txtWorldName.Text) ? "Nomad Coop V1" : _txtWorldName.Text.Trim();
            _cfg.showOverlayOnStart = false;
            SaveConfig(_cfg);

            string args = $"--coop-mode=host --coop-port={_cfg.hostBindPort} --coop-transport={_cfg.transport} --coop-tickrate={_cfg.tickRate} --coop-max={_cfg.maxPlayers} --coop-sandbox={_cfg.useSaveSandbox}";
            if (!string.IsNullOrEmpty(_cfg.continueSlotId))
                args += $" --coop-slot={_cfg.continueSlotId}";

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = args,
                    WorkingDirectory = _gameDir
                });
                SetStatus($"已启动游戏并自动建房（{_cfg.transport} :{_cfg.hostBindPort}）！请把上方地址发给好友。", AccentGreen);
            }
            catch (Exception ex)
            {
                SetStatus("启动失败: " + ex.Message, AccentRed);
            }
        }

        private void RunProbeAsync(bool launchIfOk)
        {
            string raw = (_txtJoinAddr.Text ?? "").Trim();
            if (string.IsNullOrEmpty(raw))
            {
                _lblProbeResult.ForeColor = AccentRed;
                _lblProbeResult.Text = "请先粘贴主机发来的地址，例如 26.x.x.x:7777";
                return;
            }

            string host = raw;
            int port = _cfg.joinPort;
            int colon = raw.LastIndexOf(':');
            if (colon > 0 && raw.IndexOf(':') == colon)
            {
                if (int.TryParse(raw.Substring(colon + 1), out int p) && p >= 1 && p <= 65534)
                {
                    host = raw.Substring(0, colon).Trim();
                    port = p;
                }
            }

            _cfg.joinAddress = host;
            _cfg.joinPort = port;
            SaveConfig(_cfg);

            _btnProbe.Enabled = false;
            _btnStartJoin.Enabled = false;
            _lblProbeResult.ForeColor = AccentAmber;
            _lblProbeResult.Text = $"正在探测主机 {host}:{port}（UDP 握手端口 {port + 1}）...";

            ThreadPool.QueueUserWorkItem(_ =>
            {
                bool ok = false;
                string msg = "";
                try
                {
                    IPAddress ip;
                    if (!IPAddress.TryParse(host, out ip))
                    {
                        var addrs = Dns.GetHostAddresses(host);
                        ip = null;
                        foreach (var a in addrs) if (a.AddressFamily == AddressFamily.InterNetwork) { ip = a; break; }
                        if (ip == null) throw new Exception("无法解析主机域名: " + host);
                    }

                    string pwdHash = HashPwd(_cfg.roomPassword);
                    string req = $"{{\"magic\":\"NOMAD_COOP_V1\",\"modVersion\":\"1.0.0\",\"protocolVersion\":1,\"gameVersion\":\"\",\"passwordHash\":\"{pwdHash}\"}}";
                    byte[] payload = Encoding.UTF8.GetBytes(req);

                    using (var udp = new UdpClient())
                    {
                        udp.Client.ReceiveTimeout = 2500;
                        var sw = Stopwatch.StartNew();
                        udp.Send(payload, payload.Length, ip.ToString(), port + 1);
                        var ep = new IPEndPoint(IPAddress.Any, 0);
                        byte[] respBytes = udp.Receive(ref ep);
                        sw.Stop();
                        string json = Encoding.UTF8.GetString(respBytes);
                        bool respOk = Regex.IsMatch(json, "\"ok\"\\s*:\\s*true");
                        var mm = Regex.Match(json, "\"message\"\\s*:\\s*\"([^\"]+)\"");
                        string serverMsg = mm.Success ? Regex.Unescape(mm.Groups[1].Value) : json;
                        ok = respOk;
                        msg = respOk
                            ? $"✓ 连通正常 ({sw.ElapsedMilliseconds}ms) · {serverMsg}"
                            : $"✗ 主机拒绝：{serverMsg}";
                    }
                }
                catch (SocketException se)
                {
                    if (se.SocketErrorCode == SocketError.TimedOut)
                        msg = $"✗ 连接超时：无法收到 {host}:{port + 1} 回应。请确认主机已建房、双方在同一虚拟局域网、且主机已点「放行防火墙」。";
                    else if (se.SocketErrorCode == SocketError.ConnectionReset)
                        msg = $"✗ 端口未开：主机 {host} 可达，但尚未开启联机房间（端口 {port + 1} 未监听）。";
                    else
                        msg = $"✗ 网络错误 ({se.SocketErrorCode})：{se.Message}";
                }
                catch (Exception ex)
                {
                    msg = "✗ 探测失败：" + ex.Message;
                }

                BeginInvoke((Action)(() =>
                {
                    _btnProbe.Enabled = true;
                    _btnStartJoin.Enabled = true;
                    _lblProbeResult.ForeColor = ok ? AccentGreen : AccentRed;
                    _lblProbeResult.Text = msg;

                    if (launchIfOk)
                    {
                        if (ok)
                        {
                            LaunchJoinGame(host, port);
                        }
                        else
                        {
                            var dr = MessageBox.Show(
                                msg + "\n\n是否忽略预检直接启动游戏尝试直连？",
                                "连接预检未通过",
                                MessageBoxButtons.YesNo,
                                MessageBoxIcon.Warning);
                            if (dr == DialogResult.Yes) LaunchJoinGame(host, port);
                        }
                    }
                }));
            });
        }

        private void LaunchJoinGame(string host, int port)
        {
            string exe = Path.Combine(_gameDir, "Nomad Drive.exe");
            if (!File.Exists(exe))
            {
                MessageBox.Show("未找到游戏主程序:\n" + exe, "路径错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            EnsureBridgeInstalledSilently();
            _cfg.mode = "join";
            _cfg.joinAddress = host;
            _cfg.joinPort = port;
            _cfg.showOverlayOnStart = false;
            SaveConfig(_cfg);

            string args = $"--coop-mode=join --coop-ip={host}:{port} --coop-transport={_cfg.transport} --coop-sandbox={_cfg.useSaveSandbox}";
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = args,
                    WorkingDirectory = _gameDir
                });
                SetStatus($"已启动游戏并自动连入 {host}:{port}（掉线自动重连已开启）。", AccentBlue);
            }
            catch (Exception ex)
            {
                SetStatus("启动失败: " + ex.Message, AccentRed);
            }
        }

        private void OpenSettingsDialog()
        {
            var dlg = new Form
            {
                Text = "网络与安全设置",
                ClientSize = new Size(340, 260),
                FormBorderStyle = FormBorderStyle.FixedDialog,
                StartPosition = FormStartPosition.CenterParent,
                MaximizeBox = false,
                MinimizeBox = false,
                BackColor = BgDark,
                ForeColor = TextPrimary,
                Font = Font
            };

            dlg.Controls.Add(new Label { Text = "传输协议:", Location = new Point(20, 22), AutoSize = true });
            var cbProto = new ComboBox { Location = new Point(120, 18), Size = new Size(195, 28), DropDownStyle = ComboBoxStyle.DropDownList };
            cbProto.Items.AddRange(new object[] { "KCP (UDP 低延迟推荐)", "Telepathy (TCP 稳定回退)" });
            cbProto.SelectedIndex = _cfg.transport.Equals("Telepathy", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            dlg.Controls.Add(cbProto);

            dlg.Controls.Add(new Label { Text = "默认端口:", Location = new Point(20, 62), AutoSize = true });
            var txtPort = new TextBox { Text = _cfg.hostBindPort.ToString(), Location = new Point(120, 58), Size = new Size(80, 26) };
            dlg.Controls.Add(txtPort);

            dlg.Controls.Add(new Label { Text = "Tick(Hz):", Location = new Point(210, 62), AutoSize = true });
            var txtTick = new TextBox { Text = _cfg.tickRate.ToString(), Location = new Point(275, 58), Size = new Size(40, 26) };
            dlg.Controls.Add(txtTick);

            dlg.Controls.Add(new Label { Text = "房间密码:", Location = new Point(20, 102), AutoSize = true });
            var txtPwd = new TextBox { Text = _cfg.roomPassword ?? "", Location = new Point(120, 98), Size = new Size(195, 26) };
            dlg.Controls.Add(txtPwd);

            var chkSandbox = new CheckBox
            {
                Text = "启用存档沙盒隔离（强烈推荐，保护原存档）",
                Checked = _cfg.useSaveSandbox,
                Location = new Point(20, 142),
                AutoSize = true
            };
            dlg.Controls.Add(chkSandbox);

            var btnSave = new Button
            {
                Text = "保存设置",
                Location = new Point(110, 198),
                Size = new Size(120, 36),
                FlatStyle = FlatStyle.Flat,
                BackColor = AccentBlue,
                ForeColor = Color.White
            };
            btnSave.FlatAppearance.BorderSize = 0;
            btnSave.Click += (s, e) =>
            {
                _cfg.transport = cbProto.SelectedIndex == 1 ? "Telepathy" : "KCP";
                if (int.TryParse(txtPort.Text, out int p) && p >= 1024 && p <= 65534) { _cfg.hostBindPort = p; _cfg.joinPort = p; }
                if (int.TryParse(txtTick.Text, out int t) && t >= 15 && t <= 60) _cfg.tickRate = t;
                _cfg.roomPassword = txtPwd.Text ?? "";
                _cfg.useSaveSandbox = chkSandbox.Checked;
                SaveConfig(_cfg);
                RefreshHostIps();
                RefreshSandboxSlots();
                UpdateGuardBadge();
                SetStatus("设置已保存。", AccentGreen);
                dlg.Close();
            };
            dlg.Controls.Add(btnSave);
            dlg.ShowDialog(this);
        }

        private void AddFirewallRules()
        {
            int p1 = _cfg.hostBindPort, p2 = _cfg.hostBindPort + 1;
            string cmd = $"/c netsh advfirewall firewall add rule name=\"NomadCoop Game UDP {p1}\" dir=in action=allow protocol=UDP localport={p1} & " +
                         $"netsh advfirewall firewall add rule name=\"NomadCoop Probe UDP {p2}\" dir=in action=allow protocol=UDP localport={p2} & " +
                         $"netsh advfirewall firewall add rule name=\"NomadCoop Game TCP {p1}\" dir=in action=allow protocol=TCP localport={p1}";
            try
            {
                var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = cmd,
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                if (proc != null) proc.WaitForExit();
                SetStatus($"已放行本机防火墙端口 UDP/TCP {p1} 与 UDP {p2}。", AccentGreen);
            }
            catch (Exception ex)
            {
                SetStatus("防火墙放行已取消或失败: " + ex.Message, AccentAmber);
            }
        }

        private void ShowSaveMenu()
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("立即备份全部原始存档并校验 SHA-256", null, (s, e) => RunPsScript("backup_saves.ps1", ""));
            menu.Items.Add("用原始存档刷新沙盒副本", null, (s, e) => RunPsScript("backup_saves.ps1", "-RefreshSandbox"));
            menu.Items.Add("校验最近一次备份完整性", null, (s, e) => RunPsScript("backup_saves.ps1", "-VerifyOnly"));
            menu.Items.Add("从已校验备份恢复存档", null, (s, e) => RunPsScript("restore_saves.ps1", ""));
            menu.Show(Cursor.Position);
        }

        private void RunUninstall()
        {
            if (MessageBox.Show("确认卸载联机加载器并还原为 100% 纯净游戏？\n（原始存档与全部备份均完整保留）",
                "确认卸载", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            RunPsScript("uninstall.ps1", $"-GameDir \"{_gameDir}\"");
        }

        private void RunPsScript(string scriptName, string extraArgs)
        {
            string scriptPath = Path.Combine(_toolDir, "scripts", scriptName);
            if (!File.Exists(scriptPath))
            {
                SetStatus("未找到脚本: " + scriptPath, AccentRed);
                return;
            }
            Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoExit -ExecutionPolicy Bypass -File \"{scriptPath}\" {extraArgs}",
                WorkingDirectory = _toolDir
            });
        }

        private void OpenLogFile()
        {
            if (File.Exists(_logPath))
                Process.Start(new ProcessStartInfo { FileName = _logPath, UseShellExecute = true });
        }

        private void PollGameLog()
        {
            try
            {
                if (!File.Exists(_logPath)) return;
                string[] lines = File.ReadAllLines(_logPath, Encoding.UTF8);
                if (lines.Length == 0) return;
                string last = lines[lines.Length - 1].Trim();
                if (string.IsNullOrEmpty(last) || last == _lastLogLine) return;
                _lastLogLine = last;

                if (last.Contains("StartHost() invoked successfully"))
                    SetStatus("🟢 主机已就绪运行中！好友现在可以加入你的房间。（点击查看日志）", AccentGreen);
                else if (last.Contains("StartClient() invoked"))
                    SetStatus("🔵 正在连入主机房间...（点击查看日志）", AccentBlue);
                else if (last.Contains("[ERROR]") || last.Contains("Status Error:"))
                    SetStatus("🔴 " + last, AccentRed);
            }
            catch { }
        }

        private void SetStatus(string text, Color color)
        {
            _lblStatus.Text = text;
            _lblStatus.ForeColor = color;
        }

        private static string HashPwd(string password)
        {
            if (string.IsNullOrEmpty(password)) return "";
            using (var sha = SHA256.Create())
            {
                byte[] b = sha.ComputeHash(Encoding.UTF8.GetBytes("nomad_coop:" + password));
                var sb = new StringBuilder(b.Length * 2);
                for (int i = 0; i < b.Length; i++) sb.Append(b[i].ToString("x2"));
                return sb.ToString();
            }
        }

        // ------------------------------------------------------------------ Lightweight JSON Load/Save

        private SimpleConfig LoadConfig()
        {
            var c = new SimpleConfig();
            try
            {
                if (!File.Exists(_cfgPath)) { SaveConfig(c); return c; }
                string j = File.ReadAllText(_cfgPath, Encoding.UTF8);
                c.mode = ReadStr(j, "mode", c.mode);
                c.transport = ReadStr(j, "transport", c.transport);
                c.hostBindPort = ReadInt(j, "hostBindPort", c.hostBindPort);
                c.joinAddress = ReadStr(j, "joinAddress", c.joinAddress);
                c.joinPort = ReadInt(j, "joinPort", c.joinPort);
                c.maxPlayers = ReadInt(j, "maxPlayers", c.maxPlayers);
                c.tickRate = ReadInt(j, "tickRate", c.tickRate);
                c.worldName = ReadStr(j, "worldName", c.worldName);
                c.continueSlotId = ReadStr(j, "continueSlotId", c.continueSlotId);
                c.roomPassword = ReadStr(j, "roomPassword", c.roomPassword);
                c.useSaveSandbox = ReadBool(j, "useSaveSandbox", c.useSaveSandbox);
                c.sandboxSaveDir = ReadStr(j, "sandboxSaveDir", c.sandboxSaveDir);
            }
            catch { }
            return c;
        }

        private void SaveConfig(SimpleConfig c)
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("{");
                sb.AppendLine($"  \"mode\": \"{Esc(c.mode)}\",");
                sb.AppendLine($"  \"transport\": \"{Esc(c.transport)}\",");
                sb.AppendLine($"  \"hostBindPort\": {c.hostBindPort},");
                sb.AppendLine($"  \"joinAddress\": \"{Esc(c.joinAddress)}\",");
                sb.AppendLine($"  \"joinPort\": {c.joinPort},");
                sb.AppendLine($"  \"maxPlayers\": {c.maxPlayers},");
                sb.AppendLine($"  \"tickRate\": {c.tickRate},");
                sb.AppendLine($"  \"kcpIntervalMs\": {c.kcpIntervalMs},");
                sb.AppendLine($"  \"kcpTimeoutMs\": {c.kcpTimeoutMs},");
                sb.AppendLine($"  \"worldName\": \"{Esc(c.worldName)}\",");
                sb.AppendLine($"  \"worldSeed\": {c.worldSeed},");
                sb.AppendLine($"  \"continueSlotId\": \"{Esc(c.continueSlotId)}\",");
                sb.AppendLine($"  \"roomPassword\": \"{Esc(c.roomPassword)}\",");
                sb.AppendLine($"  \"enablePreflightProbe\": {(c.enablePreflightProbe ? "true" : "false")},");
                sb.AppendLine($"  \"autoReconnect\": {(c.autoReconnect ? "true" : "false")},");
                sb.AppendLine($"  \"reconnectMaxAttempts\": {c.reconnectMaxAttempts},");
                sb.AppendLine($"  \"reconnectBaseDelaySec\": {c.reconnectBaseDelaySec},");
                sb.AppendLine($"  \"useSaveSandbox\": {(c.useSaveSandbox ? "true" : "false")},");
                sb.AppendLine($"  \"sandboxSaveDir\": \"{Esc(c.sandboxSaveDir)}\",");
                sb.AppendLine($"  \"overlayToggleKey\": \"{Esc(c.overlayToggleKey)}\",");
                sb.AppendLine($"  \"showOverlayOnStart\": {(c.showOverlayOnStart ? "true" : "false")}");
                sb.AppendLine("}");
                File.WriteAllText(_cfgPath, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        private static string Esc(string s) { return (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\""); }
        private static string ReadStr(string j, string k, string def)
        {
            var m = Regex.Match(j, $"\"{k}\"\\s*:\\s*\"((?:\\\\.|[^\"])*)\"");
            return m.Success ? m.Groups[1].Value.Replace("\\\\", "\\").Replace("\\\"", "\"") : def;
        }
        private static int ReadInt(string j, string k, int def)
        {
            var m = Regex.Match(j, $"\"{k}\"\\s*:\\s*(-?\\d+)");
            return m.Success && int.TryParse(m.Groups[1].Value, out int v) ? v : def;
        }
        private static bool ReadBool(string j, string k, bool def)
        {
            var m = Regex.Match(j, $"\"{k}\"\\s*:\\s*(true|false)");
            return m.Success ? m.Groups[1].Value == "true" : def;
        }
    }
}
