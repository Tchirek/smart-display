using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmartDisplay;

internal static class AppPaths
{
    public static readonly string BaseDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SmartDisplay");
    public static readonly string ConfigPath = Path.Combine(BaseDir, "config.json");
    public static readonly string LogDir = Path.Combine(BaseDir, "logs");
    public static readonly string StatusPath = Path.Combine(BaseDir, "status.json");
    public static readonly string SnapshotPath = Path.Combine(BaseDir, "last-window-snapshot.json");
    public static readonly string BaselinePath = Path.Combine(BaseDir, "baseline.json");
    public static readonly string MutexName = @"Local\SmartDisplay.SingleInstance.7f3c0d2e";
    public static readonly string BroadcastMessageName = "SmartDisplay.Command.v1";

    public const string DefaultConfigJson = """
{
  // ===== 自动切换 =====
  // 总开关。运行时也可以在托盘菜单里临时开关；重启后以这里为准。
  "AutoSwitch": true,

  // 外接显示器的 EDID / PnP 型号 ID。本机 G52 Max 是 "SAC2463"。
  // 可在日志或 `SmartDisplay.exe --diag` 输出里看到（DISPLAY#SAC2463#...）。
  "ExternalMonitorId": "SAC2463",
  "ExternalMonitorName": "G52 Max",

  // 显示器切到别的输入后，DDC 读到的输入源会失败，或不再等于下面的值。
  // 0x05 = HDMI-1（MCCS VCP 0x60 的值）。把它设成 0 表示不检查输入源，只看 DDC 是否还能读通。
  "ExpectedInputSource": 5,
  // 顺便检查 VCP 0xD6（电源模式）。1 = 开机。显示器休眠/关机时也会判为“不在线”。
  "CheckPowerMode": true,
  "PowerOnValue": 1,

  // 轮询间隔与防抖：连续 N 次结果一致才切换，避免 DDC 偶发超时导致来回闪。
  "PollIntervalMs": 700,
  "ConfirmAwayCount": 3,
  "ConfirmBackCount": 2,
  // 切换显示拓扑后等待画面稳定的时间。
  "SwitchSettleMs": 900,

  // 显示器切走时采用哪种“仅本机”方式：
  //   "Parked"       = 推荐。内置屏设为唯一主屏（任务栏、窗口都在内置屏，鼠标限制在内置屏），
  //                    外接输出保持激活但停靠到右侧（显示器正显示别的 PC，看不到它）。
  //                    好处：显示器切回本机时 HDMI 链路已经是热的，DDC 立刻能响应，离开多久都能自动切回。
  //   "InternalOnly" = 传统 Win+P“仅电脑屏幕”，完全关闭外接输出。
  //                    注意：内置屏无信号约 15 秒后显示器会休眠 DDC，自动切回只能依赖重启探测或手动热键。
  "AwayMode": "Parked",

  // 程序启动 / 系统休眠恢复时，如果当前是“仅内置屏”，是否短暂探测一次外接屏。
  "ProbeOnStartup": true,
  "ProbeOnResume": true,

  // ===== 快捷键 =====
  // 隐私黑屏：再按一次恢复。留空字符串表示禁用。
  "HotkeyBlackout": "Ctrl+Alt+B",
  // 手动切换“仅内置屏 / 外接扩展”。留空字符串表示禁用。
  "HotkeyManualSwitch": "Ctrl+Alt+D",

  // ===== 窗口布局 =====
  // 切到仅内置屏前记住外接屏上的窗口位置，外接屏回来后原样放回去。
  "RestoreWindows": true,
  // 外接屏恢复后延迟多久开始放回窗口，以及做几遍校正（1-3）。
  "RestoreWindowsDelayMs": 700,
  "RestoreWindowsPasses": 3,

  // 启动时是否直接黑屏。
  "BlankOnStart": false,

  // 日志保留天数。
  "LogRetentionDays": 14
}
""";
}

internal sealed class AppConfig
{
    public bool AutoSwitch { get; set; } = true;
    public string ExternalMonitorId { get; set; } = "SAC2463";
    public string ExternalMonitorName { get; set; } = "G52 Max";
    public int ExpectedInputSource { get; set; } = 5;
    public bool CheckPowerMode { get; set; } = true;
    public int PowerOnValue { get; set; } = 1;
    public int PollIntervalMs { get; set; } = 700;
    public int ConfirmAwayCount { get; set; } = 3;
    public int ConfirmBackCount { get; set; } = 2;
    public int SwitchSettleMs { get; set; } = 900;
    public string AwayMode { get; set; } = "Parked";
    public bool ProbeOnStartup { get; set; } = true;
    public bool ProbeOnResume { get; set; } = true;
    public string HotkeyBlackout { get; set; } = "Ctrl+Alt+B";
    public string HotkeyManualSwitch { get; set; } = "Ctrl+Alt+D";
    public bool RestoreWindows { get; set; } = true;
    public int RestoreWindowsDelayMs { get; set; } = 700;
    public int RestoreWindowsPasses { get; set; } = 3;
    public bool BlankOnStart { get; set; } = false;
    public int LogRetentionDays { get; set; } = 14;

    public static AppConfig Load(out string error)
    {
        error = null;
        Directory.CreateDirectory(AppPaths.BaseDir);
        if (!File.Exists(AppPaths.ConfigPath))
        {
            File.WriteAllText(AppPaths.ConfigPath, AppPaths.DefaultConfigJson, new UTF8Encoding(false));
        }

        try
        {
            string json = File.ReadAllText(AppPaths.ConfigPath);
            var options = new JsonSerializerOptions
            {
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                PropertyNameCaseInsensitive = true,
            };
            var cfg = JsonSerializer.Deserialize<AppConfig>(json, options) ?? new AppConfig();
            cfg.Normalize();
            return cfg;
        }
        catch (Exception ex)
        {
            error = $"读取配置失败，已使用默认配置: {ex.Message}";
            var fallback = new AppConfig();
            fallback.Normalize();
            return fallback;
        }
    }

    public void Normalize()
    {
        ExternalMonitorId = (ExternalMonitorId ?? "").Trim();
        ExternalMonitorName = (ExternalMonitorName ?? "").Trim();
        HotkeyBlackout = (HotkeyBlackout ?? "").Trim();
        HotkeyManualSwitch = (HotkeyManualSwitch ?? "").Trim();
        if (string.IsNullOrEmpty(ExternalMonitorId)) ExternalMonitorId = "SAC2463";
        AwayMode = string.Equals((AwayMode ?? "").Trim(), "InternalOnly", StringComparison.OrdinalIgnoreCase)
            ? "InternalOnly" : "Parked";

        PollIntervalMs = Math.Clamp(PollIntervalMs, 250, 5000);
        ConfirmAwayCount = Math.Clamp(ConfirmAwayCount, 1, 20);
        ConfirmBackCount = Math.Clamp(ConfirmBackCount, 1, 20);
        SwitchSettleMs = Math.Clamp(SwitchSettleMs, 200, 5000);
        RestoreWindowsDelayMs = Math.Clamp(RestoreWindowsDelayMs, 100, 5000);
        RestoreWindowsPasses = Math.Clamp(RestoreWindowsPasses, 1, 4);
        LogRetentionDays = Math.Clamp(LogRetentionDays, 1, 365);
        if (ExpectedInputSource < 0 || ExpectedInputSource > 255) ExpectedInputSource = 5;
        if (PowerOnValue < 0 || PowerOnValue > 255) PowerOnValue = 1;
    }
}
