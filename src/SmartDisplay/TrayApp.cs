using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows.Forms;
using static SmartDisplay.NativeMethods;

namespace SmartDisplay;

internal enum TrayTone
{
    Green,
    Orange,
    Blue,
    Gray,
}

internal static class TrayIconFactory
{
    public static Icon Create(TrayTone tone)
    {
        Color dotColor = tone switch
        {
            TrayTone.Green => Color.FromArgb(46, 204, 113),
            TrayTone.Orange => Color.FromArgb(243, 156, 18),
            TrayTone.Blue => Color.FromArgb(52, 152, 219),
            _ => Color.FromArgb(149, 165, 166),
        };

        using var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var screenFill = new SolidBrush(Color.FromArgb(18, 24, 34));
            using var lightFill = new SolidBrush(Color.FromArgb(228, 234, 243));
            using var border = new Pen(Color.FromArgb(235, 240, 248), 2.4f) { LineJoin = LineJoin.Round };

            // 显示器外框
            var screenRect = new RectangleF(3.5f, 4.5f, 25f, 16.5f);
            using (var path = RoundedRect(screenRect, 2.5f))
            {
                g.FillPath(screenFill, path);
                g.DrawPath(border, path);
            }
            // 支架
            g.FillRectangle(lightFill, 13.5f, 21.5f, 5f, 4f);
            g.FillRectangle(lightFill, 9f, 25.2f, 14f, 2.2f);

            // 右下角状态点
            using var dotBrush = new SolidBrush(dotColor);
            using var dotBorder = new Pen(Color.FromArgb(250, 250, 250), 1.8f);
            var dotRect = new RectangleF(17f, 15f, 13f, 13f);
            g.FillEllipse(dotBrush, dotRect);
            g.DrawEllipse(dotBorder, dotRect);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var tmp = Icon.FromHandle(hIcon);
            return (Icon)tmp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        float d = radius * 2f;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

internal sealed class TrayAppContext : ApplicationContext
{
    private const int HotkeyIdBlackout = 1;
    private const int HotkeyIdManual = 2;
    private const int BroadCmdQuit = 98;

    private AppConfig _cfg;
    private readonly DisplayController _engine;
    private readonly OverlayManager _overlay = new();
    private readonly SystemMessageWindow _msgWin;

    private NotifyIcon _notify;
    private ContextMenuStrip _menu;
    private ToolStripMenuItem _miStatus;
    private ToolStripMenuItem _miDetail;
    private ToolStripMenuItem _miAuto;
    private ToolStripMenuItem _miResume;
    private ToolStripMenuItem _miInternal;
    private ToolStripMenuItem _miExtend;
    private ToolStripMenuItem _miBlackout;
    private ToolStripMenuItem _miRescan;
    private ToolStripMenuItem _miReload;
    private ToolStripMenuItem _miOpenCfg;
    private ToolStripMenuItem _miOpenLogs;
    private ToolStripMenuItem _miQuit;
    private System.Windows.Forms.Timer _uiTimer;

    private Icon _icon;
    private TrayTone? _iconTone;
    private string _lastUiKey = "";
    private string _lastStatusFingerprint = "";
    private bool _cleanedUp;

    private bool _hkBlackoutOk;
    private bool _hkManualOk;
    private string _hkBlackoutText = "";
    private string _hkManualText = "";
    private string _hkError = "";

    private static readonly JsonSerializerOptions StatusJsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public TrayAppContext(AppConfig cfg)
    {
        _cfg = cfg;
        _engine = new DisplayController(cfg);
        _msgWin = new SystemMessageWindow();

        _msgWin.HotkeyPressed += OnHotkey;
        _msgWin.DisplayChanged += OnDisplayChanged;
        _msgWin.Resumed += OnResumed;
        _msgWin.BroadcastCommandReceived += OnBroadcastCommand;

        BuildTray();
        RegisterHotkeys();
        _engine.Start();

        _uiTimer = new System.Windows.Forms.Timer { Interval = 200 };
        _uiTimer.Tick += (s, e) => RefreshUi(_engine.GetStatus());
        _uiTimer.Start();

        if (_cfg.BlankOnStart)
        {
            _overlay.SetActive(true);
        }
        RefreshUi(_engine.GetStatus(), force: true);
    }

    // =====================================================================
    // 托盘与菜单
    // =====================================================================
    private void BuildTray()
    {
        _menu = new ContextMenuStrip();

        _miStatus = new ToolStripMenuItem("状态：启动中…") { Enabled = false };
        try { _miStatus.Font = new Font(_miStatus.Font, FontStyle.Bold); } catch { }
        _miDetail = new ToolStripMenuItem("") { Enabled = false };
        _miAuto = new ToolStripMenuItem("自动切换");
        _miResume = new ToolStripMenuItem("恢复自动切换（清除手动覆盖）");
        _miInternal = new ToolStripMenuItem("仅本机屏幕");
        _miExtend = new ToolStripMenuItem("扩展到外接屏");
        _miBlackout = new ToolStripMenuItem("隐私黑屏");
        _miRescan = new ToolStripMenuItem("重新检测显示器");
        _miReload = new ToolStripMenuItem("重新载入配置");
        _miOpenCfg = new ToolStripMenuItem("打开配置文件");
        _miOpenLogs = new ToolStripMenuItem("打开日志目录");
        _miQuit = new ToolStripMenuItem("退出");

        _miAuto.Click += (s, e) =>
        {
            var st = _engine.GetStatus();
            _engine.Post(st.AutoSwitch ? SystemMessageWindow.CmdAutoOff : SystemMessageWindow.CmdAutoOn);
        };
        _miResume.Click += (s, e) => _engine.Post(SystemMessageWindow.CmdResumeAuto);
        _miInternal.Click += (s, e) => _engine.Post(SystemMessageWindow.CmdForceInternal);
        _miExtend.Click += (s, e) => _engine.Post(SystemMessageWindow.CmdForceExtended);
        _miBlackout.Click += (s, e) => ToggleBlackout();
        _miRescan.Click += (s, e) => _engine.Post(SystemMessageWindow.CmdRescan);
        _miReload.Click += (s, e) => ReloadConfig();
        _miOpenCfg.Click += (s, e) => OpenConfigFile();
        _miOpenLogs.Click += (s, e) => OpenLogsFolder();
        _miQuit.Click += (s, e) => Quit();

        _menu.Items.AddRange(new ToolStripItem[]
        {
            _miStatus, _miDetail,
            new ToolStripSeparator(),
            _miAuto, _miResume, _miInternal, _miExtend,
            new ToolStripSeparator(),
            _miBlackout,
            new ToolStripSeparator(),
            _miRescan, _miReload, _miOpenCfg, _miOpenLogs,
            new ToolStripSeparator(),
            _miQuit,
        });

        _menu.Opening += (s, e) => RefreshUi(_engine.GetStatus(), force: true);

        _notify = new NotifyIcon
        {
            Visible = true,
            ContextMenuStrip = _menu,
            Text = "SmartDisplay",
        };
        _notify.MouseClick += (s, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                _menu.Show(Cursor.Position);
            }
        };
    }

    private void RegisterHotkeys()
    {
        UnregisterHotkeys();
        _hkError = "";
        _hkBlackoutOk = false;
        _hkManualOk = false;
        _hkBlackoutText = "";
        _hkManualText = "";

        RegisterOne(HotkeyIdBlackout, _cfg.HotkeyBlackout, "隐私黑屏", out _hkBlackoutOk, out _hkBlackoutText, ref _hkError);
        RegisterOne(HotkeyIdManual, _cfg.HotkeyManualSwitch, "手动切换显示", out _hkManualOk, out _hkManualText, ref _hkError);

        _miBlackout.Text = string.IsNullOrEmpty(_hkBlackoutText)
            ? "隐私黑屏（未设置快捷键）"
            : $"隐私黑屏 ({_hkBlackoutText})";

        if (!string.IsNullOrEmpty(_hkError))
        {
            Logger.Warn(_hkError.TrimEnd('；', ' '));
        }
        Logger.Info($"热键状态: 黑屏=[{_hkBlackoutText}] ok={_hkBlackoutOk}; 手动切换=[{_hkManualText}] ok={_hkManualOk}");

        if (!string.IsNullOrEmpty(_hkError) && _notify != null && _notify.Visible)
        {
            try
            {
                _notify.ShowBalloonTip(9000, "SmartDisplay 快捷键注册失败",
                    _hkError + " 可在配置文件中改用其它组合键，然后选择“重新载入配置”。", ToolTipIcon.Warning);
            }
            catch { }
        }
    }

    private void RegisterOne(int id, string text, string label, out bool ok, out string normalized, ref string error)
    {
        ok = false;
        normalized = "";
        if (string.IsNullOrWhiteSpace(text)) return;
        if (!HotkeyUtil.TryParse(text, out var spec))
        {
            error += $"{label}快捷键格式无效: {text}；";
            return;
        }
        normalized = spec.Normalized;
        ok = RegisterHotKey(_msgWin.Handle, id, spec.Modifiers, spec.VirtualKey);
        if (!ok)
        {
            int err = Marshal.GetLastWin32Error();
            error += $"{label}快捷键 {spec.Normalized} 注册失败（可能被其它程序占用，err={err}）；";
        }
    }

    private void UnregisterHotkeys()
    {
        try
        {
            if (_msgWin.Handle != IntPtr.Zero)
            {
                UnregisterHotKey(_msgWin.Handle, HotkeyIdBlackout);
                UnregisterHotKey(_msgWin.Handle, HotkeyIdManual);
            }
        }
        catch { }
    }

    // =====================================================================
    // 事件
    // =====================================================================
    private void OnHotkey(int id)
    {
        if (id == HotkeyIdBlackout)
        {
            ToggleBlackout();
        }
        else if (id == HotkeyIdManual)
        {
            _engine.Post(SystemMessageWindow.CmdManualToggle);
        }
    }

    private void OnDisplayChanged()
    {
        // UI 线程：先把黑屏遮罩重排；引擎会做去抖后的显示状态重扫
        try { _overlay.RefreshLayout(); } catch (Exception ex) { Logger.Warn("黑屏重排异常: " + ex.Message); }
        _engine.Post(SystemMessageWindow.CmdRescan);
    }

    private void OnResumed()
    {
        Logger.Info("系统从休眠/睡眠恢复");
        try { _overlay.RefreshLayout(); } catch { }
        _engine.NotifyResume();
    }

    private void OnBroadcastCommand(int cmd)
    {
        switch (cmd)
        {
            case SystemMessageWindow.CmdToggleBlackout:
                ToggleBlackout();
                break;
            case SystemMessageWindow.CmdRescan:
                _engine.Post(SystemMessageWindow.CmdRescan);
                break;
            case SystemMessageWindow.CmdReloadConfig:
                ReloadConfig();
                break;
            case BroadCmdQuit:
                Quit();
                break;
            default:
                _engine.Post(cmd);
                break;
        }
    }

    private void ToggleBlackout()
    {
        _overlay.Toggle();
        RefreshUi(_engine.GetStatus(), force: true);
    }

    private void ReloadConfig()
    {
        var newCfg = AppConfig.Load(out string err);
        if (err != null) Logger.Warn(err);
        _cfg = newCfg;
        _engine.PostReloadConfig(newCfg);
        RegisterHotkeys();
        Logger.Info("已请求重新载入配置");
        RefreshUi(_engine.GetStatus(), force: true);
    }

    private void OpenConfigFile()
    {
        try
        {
            if (!File.Exists(AppPaths.ConfigPath)) AppConfig.Load(out _);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe", $"\"{AppPaths.ConfigPath}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Logger.Warn("打开配置文件失败: " + ex.Message);
        }
    }

    private void OpenLogsFolder()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{AppPaths.LogDir}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Logger.Warn("打开日志目录失败: " + ex.Message);
        }
    }

    // =====================================================================
    // UI 刷新与状态文件
    // =====================================================================
    private void RefreshUi(EngineStatus st, bool force = false)
    {
        if (_cleanedUp || _notify == null) return;
        bool blank = _overlay.IsActive;
        var (tone, statusLine, shortLine) = Describe(st, blank);

        string key = $"{st.AutoSwitch}|{st.Override}|{st.Topology}|{st.ExternalPresent}|{blank}|{_hkError}|{_hkBlackoutText}|{_hkManualText}";
        if (force || key != _lastUiKey)
        {
            _lastUiKey = key;

            // 图标
            if (_iconTone != tone || _icon == null)
            {
                var newIcon = TrayIconFactory.Create(tone);
                var old = _icon;
                _icon = newIcon;
                _iconTone = tone;
                _notify.Icon = newIcon;
                old?.Dispose();
            }

            // 菜单
            _miStatus.Text = "状态：" + statusLine;
            string ddcDetail = st.DdcHandle
                ? (string.IsNullOrEmpty(st.DdcReason) ? "" : "DDC: " + st.DdcReason)
                : "DDC: 未取得外接屏句柄";
            if (!string.IsNullOrEmpty(st.LastError)) ddcDetail += " ｜ 错误: " + st.LastError;
            _miDetail.Text = ddcDetail.Length > 82 ? ddcDetail[..82] + "…" : ddcDetail;
            _miDetail.Visible = !string.IsNullOrEmpty(ddcDetail);

            _miAuto.Checked = st.AutoSwitch;
            _miResume.Enabled = !st.AutoSwitch || !string.Equals(st.Override, "None", StringComparison.Ordinal);
            _miInternal.Checked = st.Topology == nameof(TopologyKind.InternalOnly) || st.Topology == nameof(TopologyKind.ParkedAway);
            _miExtend.Checked = st.Topology == nameof(TopologyKind.Extended);
            _miBlackout.Checked = blank;

            // Tooltip（NotifyIcon 上限 127 字符）
            var tip = new StringBuilder();
            tip.Append("SmartDisplay · ").Append(shortLine);
            if (_hkBlackoutOk) tip.Append(" ｜ 黑屏 ").Append(_hkBlackoutText);
            else if (!string.IsNullOrEmpty(_hkError)) tip.Append(" ｜ 热键异常");
            if (_hkManualOk) tip.Append(" ｜ 切换 ").Append(_hkManualText);
            _notify.Text = tip.Length > 126 ? tip.ToString(0, 126) : tip.ToString();
        }

        WriteStatusFileIfChanged(st, blank, running: true);
    }

    private static (TrayTone tone, string statusLine, string shortLine) Describe(EngineStatus st, bool blank)
    {
        TrayTone tone;
        string line;
        if (!st.AutoSwitch)
        {
            tone = TrayTone.Gray;
            line = (st.Topology == nameof(TopologyKind.InternalOnly) || st.Topology == nameof(TopologyKind.ParkedAway)) ? "手动模式 · 仅本机屏幕" :
                   st.Topology == nameof(TopologyKind.Extended) ? "手动模式 · 扩展显示" :
                   st.Topology == nameof(TopologyKind.ExternalOnly) ? "手动模式 · 仅外接屏" : "手动模式";
        }
        else if (st.Override == "Internal")
        {
            tone = TrayTone.Blue;
            line = "手动覆盖 · 仅本机屏幕";
        }
        else if (st.Override == "Extended")
        {
            tone = TrayTone.Blue;
            line = "手动覆盖 · 扩展到外接屏";
        }
        else
        {
            switch (st.Topology)
            {
                case nameof(TopologyKind.Extended):
                    if (st.ExternalPresent) { tone = TrayTone.Green; line = "外接屏在线 · 扩展显示"; }
                    else { tone = TrayTone.Orange; line = "外接屏已切走 · 正在切到仅本机"; }
                    break;
                case nameof(TopologyKind.InternalOnly):
                case nameof(TopologyKind.ParkedAway):
                    if (st.ExternalPresent) { tone = TrayTone.Orange; line = "外接屏已在线 · 正在恢复扩展"; }
                    else { tone = TrayTone.Orange; line = "外接屏已切走 · 仅本机屏幕"; }
                    break;
                case nameof(TopologyKind.ExternalOnly):
                    tone = TrayTone.Orange; line = "仅外接屏显示"; break;
                default:
                    tone = TrayTone.Gray; line = "未检测到活动显示器"; break;
            }
        }

        string statusLine = blank ? line + " · 黑屏中" : line;
        return (tone, statusLine, statusLine);
    }

    private void WriteStatusFileIfChanged(EngineStatus st, bool blank, bool running)
    {
        try
        {
            // 指纹不含时间戳和版本号，只有真正变化才写盘
            string fingerprint = string.Join("|", new object[]
            {
                running, st.AutoSwitch, st.Override, st.Topology, st.ExternalPresent, st.ExternalAttached,
                st.DdcHandle, st.DdcReason, st.LastAction, st.LastError, st.PendingWindowSnapshot, blank,
                _hkBlackoutText, _hkBlackoutOk, _hkManualText, _hkManualOk, _hkError
            }.Select(x => x?.ToString() ?? ""));
            if (running && fingerprint == _lastStatusFingerprint) return;
            _lastStatusFingerprint = fingerprint;

            var doc = new
            {
                UpdatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                Running = running,
                Pid = Environment.ProcessId,
                AutoSwitch = st.AutoSwitch,
                Override = st.Override,
                Topology = st.Topology,
                ExternalPresent = st.ExternalPresent,
                ExternalAttached = st.ExternalAttached,
                DdcHandle = st.DdcHandle,
                DdcReason = st.DdcReason,
                LastAction = st.LastAction,
                LastError = st.LastError,
                PendingWindowSnapshot = st.PendingWindowSnapshot,
                BlankActive = blank,
                HotkeyBlackout = _hkBlackoutText,
                HotkeyBlackoutOk = _hkBlackoutOk,
                HotkeyManualSwitch = _hkManualText,
                HotkeyManualOk = _hkManualOk,
                HotkeyErrors = _hkError,
                ConfigPath = AppPaths.ConfigPath,
                LogDir = AppPaths.LogDir,
            };
            string json = JsonSerializer.Serialize(doc, StatusJsonOpts);
            string tmp = AppPaths.StatusPath + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, AppPaths.StatusPath, true);
        }
        catch (Exception ex)
        {
            Logger.Warn("写状态文件失败: " + ex.Message);
        }
    }

    // =====================================================================
    // 退出
    // =====================================================================
    private void Quit()
    {
        Cleanup();
        ExitThread();
    }

    private void Cleanup()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        Logger.Info("SmartDisplay 正在退出");
        try { _uiTimer?.Stop(); _uiTimer?.Dispose(); } catch { }
        try
        {
            var st = _engine.GetStatus();
            _lastStatusFingerprint = "";
            WriteStatusFileIfChanged(st, false, running: false);
        }
        catch { }
        try { _engine.Stop(); } catch (Exception ex) { Logger.Warn("停止引擎异常: " + ex.Message); }
        try { UnregisterHotkeys(); } catch { }
        try { _overlay.Dispose(); } catch { }
        try { _msgWin.Destroy(); } catch { }
        try { if (_notify != null) { _notify.Visible = false; _notify.Dispose(); } } catch { }
        try { _menu?.Dispose(); } catch { }
        try { _icon?.Dispose(); } catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Cleanup();
        }
        base.Dispose(disposing);
    }
}
