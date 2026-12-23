using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using static SmartDisplay.NativeMethods;

namespace SmartDisplay;

internal static class CliConsole
{
    public static void Attach()
    {
        try
        {
            AttachConsole(-1);
            // Git Bash / 管道重定向时强制 UTF-8；直接附着 cmd 控制台则保留系统控制台编码
            if (Console.IsOutputRedirected)
            {
                Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
            }
            if (Console.IsErrorRedirected)
            {
                Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });
            }
        }
        catch
        {
            // 没有控制台时忽略
        }
    }
}

internal static class Program
{
    private const int BroadcastCmdQuit = 98;

    [STAThread]
    private static int Main(string[] args)
    {
        // 必须在创建任何窗口/读取显示器坐标之前设置，保证进程内所有线程都是 Per-Monitor V2，
        // GetWindowRect / GetMonitorInfo 返回真实物理像素坐标（窗口快照与黑屏遮罩依赖这一点）。
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        string first = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "";

        if (first is "--help" or "-h" or "/?" or "/h" or "help")
        {
            CliConsole.Attach();
            PrintHelp();
            return 0;
        }
        if (first == "--diag")
        {
            CliConsole.Attach();
            RunDiag();
            return 0;
        }
        if (first == "--status")
        {
            CliConsole.Attach();
            bool raw = args.Any(a => string.Equals(a, "--raw", StringComparison.OrdinalIgnoreCase));
            return RunStatus(raw);
        }

        var commands = new Dictionary<string, (int cmd, string label)>(StringComparer.OrdinalIgnoreCase)
        {
            ["--blackout"] = (SystemMessageWindow.CmdToggleBlackout, "切换隐私黑屏"),
            ["--manual-toggle"] = (SystemMessageWindow.CmdManualToggle, "手动切换显示（仅本机 / 扩展）"),
            ["--internal"] = (SystemMessageWindow.CmdForceInternal, "仅本机屏幕"),
            ["--extend"] = (SystemMessageWindow.CmdForceExtended, "扩展到外接屏"),
            ["--resume"] = (SystemMessageWindow.CmdResumeAuto, "恢复自动切换（清除手动覆盖）"),
            ["--auto-on"] = (SystemMessageWindow.CmdAutoOn, "开启自动切换"),
            ["--auto-off"] = (SystemMessageWindow.CmdAutoOff, "关闭自动切换"),
            ["--rescan"] = (SystemMessageWindow.CmdRescan, "重新检测显示器"),
            ["--reload"] = (SystemMessageWindow.CmdReloadConfig, "重新载入配置"),
            ["--quit"] = (BroadcastCmdQuit, "退出 SmartDisplay"),
        };

        if (first.Length > 0 && commands.TryGetValue(first, out var c))
        {
            CliConsole.Attach();
            return SendBroadcast(c.cmd, c.label);
        }

        if (first.Length > 0 && first != "--tray")
        {
            CliConsole.Attach();
            Console.WriteLine($"未知参数: {args[0]}");
            Console.WriteLine("运行 `SmartDisplay.exe --help` 查看用法。");
            return 2;
        }

        // ---------- 常驻托盘模式 ----------
        bool createdNew;
        using var mutex = new Mutex(true, AppPaths.MutexName, out createdNew);
        if (!createdNew)
        {
            // 已有实例在运行；双击第二个实例时静默退出
            return 0;
        }

        var cfg = AppConfig.Load(out string cfgErr);
        Logger.Init(cfg.LogRetentionDays);
        Logger.Info("===== SmartDisplay 启动 =====");
        Logger.Info($"版本: {typeof(Program).Assembly.GetName().Version}; 配置: {AppPaths.ConfigPath}; 日志: {AppPaths.LogDir}");
        if (cfgErr != null)
        {
            Logger.Warn(cfgErr);
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (s, e) => Logger.Error("UI 未处理异常", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (s, e) => Logger.Error("未处理异常: " + e.ExceptionObject);

        using (var ctx = new TrayAppContext(cfg))
        {
            Application.Run(ctx);
        }
        Logger.Info("===== SmartDisplay 已退出 =====");
        return 0;
    }

    private static bool IsInstanceRunning()
    {
        try
        {
            using var m = Mutex.OpenExisting(AppPaths.MutexName);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int SendBroadcast(int cmd, string label)
    {
        if (!IsInstanceRunning())
        {
            Console.WriteLine("SmartDisplay 未在运行。先启动 SmartDisplay.exe（或重新登录/开机自启），再执行该命令。");
            return 1;
        }
        uint msg = RegisterWindowMessage(AppPaths.BroadcastMessageName);
        if (msg == 0)
        {
            Console.WriteLine("无法注册广播消息。");
            return 1;
        }
        bool ok = PostMessage(HWND_BROADCAST, msg, new IntPtr(cmd), IntPtr.Zero);
        if (!ok)
        {
            Console.WriteLine("发送命令失败。");
            return 1;
        }
        Console.WriteLine($"已发送命令：{label} ({cmd})");
        if (cmd == BroadcastCmdQuit)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 4000 && IsInstanceRunning()) Thread.Sleep(100);
            if (!IsInstanceRunning()) Console.WriteLine("SmartDisplay 已退出。");
        }
        else
        {
            Thread.Sleep(150);
        }
        return 0;
    }

    private static int RunStatus(bool raw)
    {
        bool running = IsInstanceRunning();
        if (!File.Exists(AppPaths.StatusPath))
        {
            Console.WriteLine(running ? "SmartDisplay 正在运行，但尚未写出状态文件。" : "SmartDisplay 未在运行。");
            return running ? 0 : 1;
        }
        string json;
        try { json = File.ReadAllText(AppPaths.StatusPath); }
        catch (Exception ex)
        {
            Console.WriteLine("读取状态文件失败: " + ex.Message);
            return 1;
        }
        if (raw)
        {
            Console.WriteLine(json);
            return 0;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string S(string name) => root.TryGetProperty(name, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString()) : "";
            bool B(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

            string topo = S("Topology") switch
            {
                "Extended" => "扩展显示（内置屏 + 外接屏）",
                "InternalOnly" => "仅内置屏（外接输出已关闭）",
                "ParkedAway" => "仅本机屏幕（外接屏待机停靠，热链路保持）",
                "ExternalOnly" => "仅外接屏",
                "None" => "无活动显示器",
                var other => other,
            };
            string ov = S("Override") switch
            {
                "Internal" => "手动：仅本机屏幕",
                "Extended" => "手动：扩展到外接屏",
                _ => "无",
            };
            bool stateRunning = B("Running") && running;

            Console.WriteLine("SmartDisplay 状态");
            Console.WriteLine($"  运行中:        {(stateRunning ? "是" : "否（以下为上次状态）")}  (PID {S("Pid")})");
            Console.WriteLine($"  更新时间:      {S("UpdatedAt")}");
            Console.WriteLine($"  自动切换:      {(B("AutoSwitch") ? "开启" : "关闭")}");
            Console.WriteLine($"  手动覆盖:      {ov}");
            Console.WriteLine($"  当前拓扑:      {topo}");
            Console.WriteLine($"  外接屏信号:    {(B("ExternalPresent") ? "在线（在本机输入源）" : "不在线/已切走")}  (DDC 原因: {S("DdcReason")})");
            Console.WriteLine($"  DDC 句柄:      {(B("DdcHandle") ? "有" : "无")}; 外接屏已连接: {(B("ExternalAttached") ? "是" : "否")}");
            Console.WriteLine($"  隐私黑屏:      {(B("BlankActive") ? "开启" : "关闭")}");
            Console.WriteLine($"  热键:          黑屏 [{S("HotkeyBlackout")}] {(B("HotkeyBlackoutOk") ? "已注册" : "未注册/未设置")}; 手动切换 [{S("HotkeyManualSwitch")}] {(B("HotkeyManualOk") ? "已注册" : "未注册/未设置")}");
            if (!string.IsNullOrEmpty(S("HotkeyErrors"))) Console.WriteLine($"  热键问题:      {S("HotkeyErrors")}");
            if (root.TryGetProperty("PendingWindowSnapshot", out var pws) && pws.GetInt32() > 0)
                Console.WriteLine($"  待恢复窗口:    {pws.GetInt32()} 个（外接屏回来后放回）");
            if (!string.IsNullOrEmpty(S("LastAction"))) Console.WriteLine($"  上次动作:      {S("LastAction")}");
            if (!string.IsNullOrEmpty(S("LastError"))) Console.WriteLine($"  最近错误:      {S("LastError")}");
            Console.WriteLine($"  配置文件:      {S("ConfigPath")}");
            Console.WriteLine($"  日志目录:      {S("LogDir")}");
        }
        catch (Exception ex)
        {
            Console.WriteLine("解析状态文件失败: " + ex.Message);
            return 1;
        }
        return 0;
    }

    private static void RunDiag()
    {
        var cfg = AppConfig.Load(out string cfgErr);
        Console.WriteLine("===== SmartDisplay 诊断 =====");
        Console.WriteLine($"OS: {Environment.OSVersion}; .NET: {Environment.Version}; 配置: {AppPaths.ConfigPath}");
        if (cfgErr != null) Console.WriteLine("配置读取警告: " + cfgErr);
        Console.WriteLine($"配置: ExternalMonitorId={cfg.ExternalMonitorId}, ExpectedInputSource={cfg.ExpectedInputSource}, CheckPowerMode={cfg.CheckPowerMode}, Poll={cfg.PollIntervalMs}ms, Away={cfg.ConfirmAwayCount}, Back={cfg.ConfirmBackCount}, AwayMode={cfg.AwayMode}");

        var hk1 = HotkeyUtil.TryParse(cfg.HotkeyBlackout, out var s1) ? $"{s1.Normalized} (mods=0x{s1.Modifiers:X}, vk=0x{s1.VirtualKey:X})" : "无效或禁用";
        var hk2 = HotkeyUtil.TryParse(cfg.HotkeyManualSwitch, out var s2) ? $"{s2.Normalized} (mods=0x{s2.Modifiers:X}, vk=0x{s2.VirtualKey:X})" : "无效或禁用";
        Console.WriteLine($"快捷键解析: 黑屏=[{hk1}]; 手动切换=[{hk2}]");

        var topo = DisplaySystem.ScanTopology(cfg);
        var baseline = ConfigSnapshotStore.Load();
        var effective = DisplaySystem.ClassifyTopology(topo, baseline);
        Console.WriteLine("当前活动拓扑: " + topo.Describe() + $"; 有效模式={effective}; 持久化基线={(baseline != null ? baseline.Signature : "<无>")}");
        foreach (var m in topo.Monitors)
        {
            Console.WriteLine($"  屏幕 {m.GdiDevice}: id={m.MonitorId}, friendly={m.FriendlyName}, bounds={m.Bounds}, work={m.WorkArea}, primary={m.IsPrimary}, external={m.IsExternal}, adapter={m.AdapterName}");
        }
        var attached = DisplaySystem.GetAttachedMonitorIds();
        Console.WriteLine("设备中可见的显示器 ID: " + string.Join(", ", attached.OrderBy(x => x)));
        Console.WriteLine("外接屏是否已连接(设备层): " + DisplaySystem.IsExternalAttached(cfg));

        Console.WriteLine("--- QueryDisplayConfig(QDC_DATABASE_CURRENT) ---");
        var snap = DisplaySystem.CaptureDatabaseConfig();
        if (snap == null)
        {
            Console.WriteLine("  无法读取显示配置");
        }
        else
        {
            Console.WriteLine($"  topologyId=0x{snap.TopologyId:X}; paths={snap.Paths.Length}; modes={snap.Modes.Length}; signature={snap.Signature}");
            for (int i = 0; i < snap.Paths.Length; i++)
            {
                var p = snap.Paths[i];
                var tn = DisplaySystem.GetTargetName(p);
                var sn = new SourceDeviceName { type = 1, size = (uint)Marshal.SizeOf<SourceDeviceName>(), adapterId = p.sourceInfo.adapterId, id = p.sourceInfo.id };
                DisplayConfigGetSourceName(ref sn);
                string sm = "", tm = "";
                if (p.sourceInfo.modeInfoIdx != 0xFFFFFFFF && p.sourceInfo.modeInfoIdx < snap.Modes.Length)
                {
                    var mi = snap.Modes[p.sourceInfo.modeInfoIdx];
                    sm = $"{mi.sourceMode.width}x{mi.sourceMode.height}@{mi.sourceMode.positionX},{mi.sourceMode.positionY}";
                }
                if (p.targetInfo.modeInfoIdx != 0xFFFFFFFF && p.targetInfo.modeInfoIdx < snap.Modes.Length)
                {
                    var mi = snap.Modes[p.targetInfo.modeInfoIdx];
                    var v = mi.targetMode.targetVideoSignalInfo;
                    double hz = v.vSyncFreq.Denominator == 0 ? 0 : v.vSyncFreq.Numerator / (double)v.vSyncFreq.Denominator;
                    tm = $"{v.activeSize.cx}x{v.activeSize.cy}@{hz:0.###}Hz";
                }
                Console.WriteLine($"  path[{i}] {sn.viewGdiDeviceName} -> \"{tn.monitorFriendlyDeviceName}\" monitorId={DisplaySystem.ExtractMonitorId(tn.monitorDevicePath)} tech={p.targetInfo.outputTechnology} flags=0x{p.flags:X} src={sm} tgt={tm}");
                Console.WriteLine($"           devicePath={tn.monitorDevicePath}");
                Console.WriteLine($"           externalPath={DisplaySystem.IsExternalPath(p, cfg)} internalPath={DisplaySystem.IsInternalPath(p)}");
            }
        }

        Console.WriteLine("--- DDC/CI 读取（当前活动外接屏） ---");
        var ext = DisplaySystem.GetExternalMonitor(topo);
        if (ext == null)
        {
            Console.WriteLine("  当前拓扑中没有活动的外接屏，跳过 DDC 读取");
        }
        else
        {
            using var ddc = new DdcMonitor();
            if (!ddc.TryOpen(ext.GdiDevice))
            {
                Console.WriteLine("  无法打开物理显示器句柄");
            }
            else
            {
                foreach (var (code, name) in new (byte, string)[]
                         {
                             (0x10, "亮度"), (0x12, "对比度"), (0x60, "输入源"), (0xD6, "电源模式"),
                         })
                {
                    var r = ddc.GetVcp(code);
                    Console.WriteLine($"  VCP 0x{code:X2} ({name}): ok={r.Ok} cur={r.Current} max={r.Max} err={r.Error} {r.ElapsedMs}ms");
                }
                bool present = ddc.PollPresence(cfg, out string reason);
                Console.WriteLine($"  PollPresence => {present} ({reason})");
                try { ddc.Close(); } catch { }
            }
        }

        Console.WriteLine("--- 路径 ---");
        Console.WriteLine("  配置: " + AppPaths.ConfigPath);
        Console.WriteLine("  日志: " + AppPaths.LogDir);
        Console.WriteLine("  状态: " + AppPaths.StatusPath);
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
SmartDisplay —— 外接显示器自动切换 + 隐私黑屏

常驻托盘（无参数启动，或 --tray）：
  自动检测 HDMI 显示器是否切到其它电脑/输入源；切走时本机切为“仅本机屏幕”（默认停靠模式：
  内置屏主屏 + 任务栏，窗口搬回内置屏，鼠标限制在内置屏；外接输出保持热待机以便随时切回），
  切回时恢复原扩展布局，并把原先在外接屏上的窗口放回原位。
  如希望彻底关闭外接输出，可把 config.json 的 AwayMode 改为 "InternalOnly"（见 README 的取舍说明）。
  托盘图标：绿色=外接屏在线并扩展；橙色=仅本机屏幕/显示器已切走；蓝色=手动覆盖；灰色=自动关闭。

快捷键（可在 config.json 中修改，留空字符串可禁用）：
  Ctrl+Alt+B    隐私黑屏开关（所有屏幕全黑，鼠标隐藏并拦截点击；再按恢复；键盘输入仍给当前程序）
  Ctrl+Alt+D    手动切换“仅本机屏幕 / 外接扩展”（自动模式下会进入手动覆盖，显示器状态变化或“恢复自动切换”后解除）

命令（发送给正在运行的托盘实例）：
  SmartDisplay.exe --status [--raw]   查看当前状态（--raw 输出原始 JSON）
  SmartDisplay.exe --blackout         切换隐私黑屏
  SmartDisplay.exe --internal         仅本机屏幕（自动模式下=手动覆盖）
  SmartDisplay.exe --extend           扩展到外接屏（自动模式下=手动覆盖）
  SmartDisplay.exe --manual-toggle    手动切换（同 Ctrl+Alt+D）
  SmartDisplay.exe --auto-on          开启自动切换
  SmartDisplay.exe --auto-off         关闭自动切换（保持当前画面，不变拓扑）
  SmartDisplay.exe --resume           恢复自动切换 / 清除手动覆盖
  SmartDisplay.exe --rescan           重新检测显示器
  SmartDisplay.exe --reload           重新读取 config.json 并重注册快捷键
  SmartDisplay.exe --quit             退出程序
  SmartDisplay.exe --diag             输出诊断信息（显示器、CCD 配置、DDC 读取）
  SmartDisplay.exe --help             显示本帮助

配置文件： %LOCALAPPDATA%\SmartDisplay\config.json
日志目录： %LOCALAPPDATA%\SmartDisplay\logs
""");
    }
}
