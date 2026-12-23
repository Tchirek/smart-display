using System.Collections.Concurrent;
using static SmartDisplay.NativeMethods;

namespace SmartDisplay;

internal sealed class EngineStatus
{
    public long Version { get; set; }
    public bool AutoSwitch { get; set; }
    public string Override { get; set; } = "None";
    public string Topology { get; set; } = "Unknown";
    public bool ExternalPresent { get; set; }
    public bool ExternalAttached { get; set; }
    public bool DdcHandle { get; set; }
    public string DdcReason { get; set; } = "";
    public string LastAction { get; set; } = "";
    public string LastError { get; set; } = "";
    public int PendingWindowSnapshot { get; set; }

    public EngineStatus Clone() => (EngineStatus)MemberwiseClone();
}

internal sealed class DisplayController
{
    private enum ManualOverride { None, Internal, Extended }

    private sealed class EngineMessage
    {
        public int Cmd;
        public AppConfig Config;
    }

    private const int CmdResumeFromSleep = 10;
    private const int CmdQuit = 98;

    private AppConfig _cfg;
    private readonly ConcurrentQueue<EngineMessage> _queue = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _statusLock = new();
    private readonly DdcMonitor _ddc = new();
    private Thread _thread;
    private volatile bool _stop;
    private bool _started;

    // ---- 以下字段只由引擎线程访问 ----
    private bool _auto;
    private ManualOverride _override = ManualOverride.None;
    private bool _initDone;
    private bool _debounceInit;
    private bool _rawValue;
    private int _rawCount;
    private bool _debouncedPresent;
    private string _lastDdcReason = "";
    private TopologyKind _currentTopology = TopologyKind.None;
    private ConfigSnapshot _savedExtended;   // 正常扩展（外接主屏 + 内置副屏）的基线配置
    private WindowSnapshot _windowSnapshot;  // 等外接屏回来后要放回原位的窗口
    private DateTime _pollPausedUntil = DateTime.MinValue;
    private DateTime _nextActionAllowed = DateTime.MinValue;
    private DateTime _lastProbeAt = DateTime.MinValue;
    private DateTime _ownChangeGuardUntil = DateTime.MinValue;
    private DateTime _lastHandleRepair = DateTime.MinValue;
    private bool _busy;
    private bool _cursorClipped;
    private string _lastAction = "";
    private string _lastError = "";
    private bool _attached;

    private EngineStatus _status = new();

    public DisplayController(AppConfig cfg)
    {
        _cfg = cfg;
        _auto = cfg.AutoSwitch;
    }

    public void Start()
    {
        if (_started) return;
        _started = true;
        _stop = false;
        _thread = new Thread(ThreadMain)
        {
            Name = "SmartDisplay.Engine",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
        };
        _thread.Start();
    }

    public void Stop()
    {
        _stop = true;
        Post(CmdQuit);
        try { _thread?.Join(5000); } catch { }
    }

    public void Post(int cmd)
    {
        _queue.Enqueue(new EngineMessage { Cmd = cmd });
        _wake.Set();
    }

    public void NotifyResume() => Post(CmdResumeFromSleep);

    public void PostReloadConfig(AppConfig newCfg)
    {
        _queue.Enqueue(new EngineMessage { Cmd = SystemMessageWindow.CmdReloadConfig, Config = newCfg });
        _wake.Set();
    }

    public EngineStatus GetStatus()
    {
        lock (_statusLock) return _status.Clone();
    }

    // =====================================================================
    // 线程主循环
    // =====================================================================
    private void ThreadMain()
    {
        Logger.Info("引擎线程启动");
        try
        {
            Initialize();
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            Logger.Error("引擎初始化异常", ex);
        }

        while (!_stop)
        {
            try
            {
                DrainCommands();
                if (_stop) break;

                if (_initDone && !_busy)
                {
                    if (DateTime.UtcNow >= _pollPausedUntil)
                    {
                        PollTick();
                    }
                    TryEnforceDesired();
                }

                PublishStatus();
                int wait = ComputeWaitMs();
                _wake.WaitOne(wait);
            }
            catch (Exception ex)
            {
                Logger.Error("引擎循环异常", ex);
                _lastError = ex.Message;
                _nextActionAllowed = DateTime.UtcNow.AddSeconds(3);
                PublishStatus();
                try { _wake.WaitOne(1000); } catch { }
            }
        }

        try
        {
            ReleaseCursorClip(force: true);
            _ddc.Close();
            Logger.Info("引擎线程结束");
        }
        catch { }
    }

    private int ComputeWaitMs()
    {
        int wait = _cfg.PollIntervalMs;
        var now = DateTime.UtcNow;
        if (_initDone && !_busy)
        {
            if (now < _pollPausedUntil)
            {
                int ms = (int)Math.Ceiling((_pollPausedUntil - now).TotalMilliseconds);
                wait = Math.Min(wait, Math.Max(50, ms));
            }
            if (now < _nextActionAllowed)
            {
                int ms = (int)Math.Ceiling((_nextActionAllowed - now).TotalMilliseconds);
                wait = Math.Min(wait, Math.Max(100, ms));
            }
        }
        return Math.Clamp(wait, 50, _cfg.PollIntervalMs);
    }

    // =====================================================================
    // 基础辅助
    // =====================================================================
    private TopologyState ScanRaw() => DisplaySystem.ScanTopology(_cfg);

    private TopologyKind RefreshCurrent(TopologyState topo)
    {
        _currentTopology = DisplaySystem.ClassifyTopology(topo, _savedExtended);
        return _currentTopology;
    }

    private bool AwayModeParked => string.Equals(_cfg.AwayMode, "Parked", StringComparison.OrdinalIgnoreCase);
    private TopologyKind AwayTargetKind => AwayModeParked ? TopologyKind.ParkedAway : TopologyKind.InternalOnly;

    private void SaveBaseline(ConfigSnapshot snap, string why)
    {
        if (snap == null) return;
        _savedExtended = snap;
        ConfigSnapshotStore.Save(snap);
        Logger.Info($"扩展基线已保存（{why}）: {snap.Signature}");
    }

    private bool IsUsableExtendedConfig(ConfigSnapshot snap)
    {
        if (snap == null || snap.Paths == null || snap.Paths.Length < 2 || snap.Modes == null) return false;
        bool hasExt = false, hasInt = false;
        foreach (var p in snap.Paths)
        {
            if (p.sourceInfo.modeInfoIdx == 0xFFFFFFFF || p.sourceInfo.modeInfoIdx >= snap.Modes.Length) return false;
            if (p.targetInfo.outputTechnology == OUTPUT_TECH_INTERNAL) hasInt = true;
            else if (DisplaySystem.IsExternalPath(p, _cfg)) hasExt = true;
        }
        return hasExt && hasInt;
    }

    private bool SimForcedAway()
    {
        string sim = Environment.GetEnvironmentVariable("SMARTDISPLAY_SIM_FILE");
        return !string.IsNullOrEmpty(sim) && File.Exists(sim);
    }

    private bool ReadPresenceRaw(out string reason)
    {
        if (SimForcedAway())
        {
            reason = "sim-file";
            return false;
        }
        if (!_ddc.HasHandle)
        {
            var topo = ScanRaw();
            RefreshCurrent(topo);
            var ext = DisplaySystem.GetExternalMonitor(topo);
            if (ext != null) _ddc.TryOpen(ext.GdiDevice);
        }
        if (!_ddc.HasHandle)
        {
            reason = "无 DDC 句柄";
            return false;
        }
        return _ddc.PollPresence(_cfg, out reason);
    }

    private void ApplyCursorClipIfNeeded(TopologyState topo)
    {
        if (_currentTopology == TopologyKind.ParkedAway)
        {
            var internalMon = topo.Monitors.FirstOrDefault(m => !m.IsExternal && m.IsPrimary);
            if (internalMon != null)
            {
                RECT r = internalMon.Bounds;
                ClipCursor(ref r);
                _cursorClipped = true;
            }
        }
        else
        {
            ReleaseCursorClip();
        }
    }

    private void ReleaseCursorClip(bool force = false)
    {
        if (!_cursorClipped && !force) return;
        try { ClipCursorNull(IntPtr.Zero); } catch { }
        _cursorClipped = false;
    }

    // =====================================================================
    // 初始化 / 探测
    // =====================================================================
    private void Initialize()
    {
        _attached = DisplaySystem.IsExternalAttached(_cfg);
        var topo = ScanRaw();
        Logger.Info("启动扫描: " + topo.Describe() + $" attached={_attached} auto={_auto} awayMode={_cfg.AwayMode}");

        // 如果上次进程在停靠模式下被强制结束，Windows 仍保留着光标裁剪矩形；
        // 启动时先无条件释放一次（如果当前确实还在停靠布局，稍后 TryEnforceDesired 会重新夹紧）。
        ReleaseCursorClip(force: true);

        var persistedBaseline = ConfigSnapshotStore.Load();
        if (persistedBaseline != null) Logger.Info("读取到持久化扩展基线: " + persistedBaseline.Signature);
        var pendingSnap = WindowStateStore.Load();
        if (pendingSnap != null) Logger.Info($"发现未完成的窗口快照: {pendingSnap.Windows.Count} 个窗口（{pendingSnap.TakenAt:yyyy-MM-dd HH:mm:ss}）");

        var ext = DisplaySystem.GetExternalMonitor(topo);
        if (ext != null) _ddc.TryOpen(ext.GdiDevice);

        if (topo.Kind == TopologyKind.Extended || topo.Kind == TopologyKind.ExternalOnly)
        {
            _windowSnapshot = pendingSnap;
            if (topo.Kind == TopologyKind.Extended)
            {
                bool matchPersisted = persistedBaseline != null && DisplaySystem.MatchesExtendedLayout(persistedBaseline, topo);
                if (matchPersisted)
                {
                    _savedExtended = persistedBaseline;
                    Logger.Info("当前布局与持久化扩展基线一致");
                }
                else
                {
                    var db = DisplaySystem.CaptureDatabaseConfig();
                    bool usable = IsUsableExtendedConfig(db);
                    bool dbMatches = usable && DisplaySystem.MatchesExtendedLayout(db, topo);
                    if (dbMatches)
                    {
                        SaveBaseline(db, "启动捕获");
                    }
                    else if (DisplaySystem.IsInternalPrimaryTopology(topo))
                    {
                        _savedExtended = persistedBaseline;
                        if (_savedExtended == null && usable)
                        {
                            SaveBaseline(db, "启动时从数据库恢复");
                        }
                        else
                        {
                            Logger.Info("启动时处于停靠布局，沿用持久化扩展基线");
                        }
                    }
                    else
                    {
                        _savedExtended = usable ? db : persistedBaseline;
                        Logger.Info("数据库布局与当前实际不一致，采用可用基线=" + (_savedExtended != null));
                        if (_savedExtended != null) ConfigSnapshotStore.Save(_savedExtended);
                    }
                }
            }
            else
            {
                _savedExtended = persistedBaseline;
            }

            RefreshCurrent(topo);
            bool raw = ReadPresenceRaw(out string reason);
            _debounceInit = true;
            _rawValue = raw;
            _rawCount = raw ? _cfg.ConfirmBackCount : _cfg.ConfirmAwayCount;
            _debouncedPresent = raw;
            _lastDdcReason = reason;
            _initDone = true;
            Logger.Info($"初始 DDC 读取: present={raw} ({reason}); 有效拓扑={_currentTopology}");

            if (_currentTopology == TopologyKind.Extended && _windowSnapshot != null && _cfg.RestoreWindows && raw)
            {
                // 上次退出时没来得及放回的窗口：现在扩展布局已恢复且外接屏在线，补做恢复。
                Thread.Sleep(_cfg.RestoreWindowsDelayMs);
                RestorePendingWindows(_windowSnapshot, "启动时补做恢复");
            }
            PublishStatus();
            return;
        }

        if (topo.Kind == TopologyKind.InternalOnly)
        {
            _savedExtended = persistedBaseline;
            _windowSnapshot = pendingSnap;
            _debouncedPresent = false;
            _debounceInit = false;
            _rawValue = false;
            _rawCount = 0;
            _currentTopology = TopologyKind.InternalOnly;
            _initDone = true;
            if (_auto && _cfg.ProbeOnStartup)
            {
                BootstrapProbe("启动时仅内置屏");
            }
            else if (!_auto)
            {
                Logger.Info("自动切换关闭：启动时不探测外接屏");
            }
            else if (!_attached)
            {
                Logger.Info("外接显示器未连接/未在设备中：保持仅内置屏");
            }
            PublishStatus();
            return;
        }

        _initDone = true;
        _currentTopology = TopologyKind.None;
        Logger.Warn("当前没有活动显示器");
        PublishStatus();
    }

    /// <summary>
    /// 当前只有内置屏、手里又没有 DDC 句柄时（启动/休眠恢复/热插拔），
    /// 短暂恢复扩展拓扑来拿句柄并判断外接屏是否真的回来了。
    /// </summary>
    private void BootstrapProbe(string why)
    {
        if (_busy) return;
        var now = DateTime.UtcNow;
        if (now - _lastProbeAt < TimeSpan.FromSeconds(8))
        {
            Logger.Info($"跳过探测（{why}）：距上次探测不足 8 秒");
            return;
        }
        _lastProbeAt = now;

        var topo = ScanRaw();
        _currentTopology = RefreshCurrent(topo);
        _attached = DisplaySystem.IsExternalAttached(_cfg);
        if (topo.ExternalActive) return;
        if (!_attached)
        {
            Logger.Info("探测跳过：外接显示器未连接");
            return;
        }
        if (!_auto && _override == ManualOverride.None)
        {
            Logger.Info("探测跳过：自动切换已关闭");
            return;
        }

        _busy = true;
        try
        {
            Logger.Info($"开始探测外接屏（{why}）：临时恢复扩展拓扑");
            bool ok = DisplaySystem.ApplyExtended(_cfg, _savedExtended, out string detail);
            if (ok)
            {
                // 拓扑刚恢复时 DDC 通道需要时间稳定；太早打开句柄会拿到永久失效的句柄。
                Thread.Sleep(_cfg.SwitchSettleMs);
            }
            var topo2 = ScanRaw();
            var kind2 = RefreshCurrent(topo2);
            if (!ok)
            {
                _lastError = "探测时无法恢复扩展拓扑: " + detail;
                _nextActionAllowed = DateTime.UtcNow.AddSeconds(5);
                Logger.Warn(_lastError);
                return;
            }

            var db = DisplaySystem.CaptureDatabaseConfig();
            if (IsUsableExtendedConfig(db) && DisplaySystem.MatchesExtendedLayout(db, topo2))
            {
                SaveBaseline(db, "探测恢复");
            }

            var ext = DisplaySystem.GetExternalMonitor(topo2);
            _ddc.Close();
            if (ext != null) _ddc.TryOpen(ext.GdiDevice);

            bool present = false;
            string reason = "";
            for (int attempt = 1; attempt <= 8; attempt++)
            {
                if (SimForcedAway())
                {
                    reason = "sim-file";
                    present = false;
                }
                else
                {
                    present = _ddc.HasHandle && _ddc.PollPresence(_cfg, out reason);
                }
                if (present) break;
                Thread.Sleep(450);
            }

            if (present)
            {
                _debouncedPresent = true;
                _rawValue = true;
                _rawCount = _cfg.ConfirmBackCount;
                _debounceInit = true;
                _lastDdcReason = reason;
                _lastAction = "启动/恢复探测：外接屏在线，保持扩展";
                Logger.Info($"探测结果：外接屏在线（{reason}），保持扩展拓扑");
                if (_windowSnapshot != null && _cfg.RestoreWindows)
                {
                    RestorePendingWindows(_windowSnapshot, "探测恢复扩展后");
                }
                _pollPausedUntil = DateTime.UtcNow.AddMilliseconds(_cfg.SwitchSettleMs);
                return;
            }

            Logger.Info($"探测结果：外接屏不在线（{reason}），切回仅内置屏并保留 DDC 句柄");
            bool back = DisplaySystem.ApplyInternalOnly(_cfg, _savedExtended, out string detail2);
            var topo3 = ScanRaw();
            _currentTopology = RefreshCurrent(topo3);
            _lastAction = "探测：外接屏不在线，切回仅内置屏";
            _debouncedPresent = false;
            _rawValue = false;
            _rawCount = _cfg.ConfirmAwayCount;
            _debounceInit = true;
            _lastDdcReason = reason;
            _pollPausedUntil = DateTime.UtcNow.AddMilliseconds(_cfg.SwitchSettleMs);
            if (!back) Logger.Warn("探测后切回仅内置屏失败: " + detail2);
        }
        finally
        {
            _busy = false;
            _ownChangeGuardUntil = DateTime.UtcNow.AddSeconds(4);
            PublishStatus();
        }
    }

    // =====================================================================
    // 轮询与防抖
    // =====================================================================
    private void PollTick()
    {
        bool raw = ReadPresenceRaw(out string reason);
        _lastDdcReason = reason;
        _attached = DisplaySystem.IsExternalAttached(_cfg);

        // 刚恢复拓扑时偶尔会拿到一个“瞬时报错(0ms)”的失效句柄；重新打开一次即可恢复。
        if (!raw && _ddc.HasHandle && _currentTopology != TopologyKind.InternalOnly &&
            reason != null && reason.Contains(", 0ms)", StringComparison.Ordinal))
        {
            if ((DateTime.UtcNow - _lastHandleRepair) > TimeSpan.FromSeconds(1.5))
            {
                _lastHandleRepair = DateTime.UtcNow;
                var topo = ScanRaw();
                var ext = DisplaySystem.GetExternalMonitor(topo);
                if (ext != null)
                {
                    Logger.Info("DDC 句柄疑似失效（0ms 报错），重新打开句柄");
                    _ddc.Close();
                    _ddc.TryOpen(ext.GdiDevice);
                    raw = ReadPresenceRaw(out reason);
                    _lastDdcReason = reason;
                }
            }
        }

        UpdateDebounce(raw, reason);
    }

    private void UpdateDebounce(bool raw, string reason)
    {
        if (!_debounceInit)
        {
            _debounceInit = true;
            _rawValue = raw;
            _rawCount = 1;
            _debouncedPresent = raw;
            return;
        }

        if (raw == _rawValue)
        {
            if (_rawCount < 10000) _rawCount++;
        }
        else
        {
            _rawValue = raw;
            _rawCount = 1;
        }

        int need = raw ? _cfg.ConfirmBackCount : _cfg.ConfirmAwayCount;
        if (_rawCount >= need && _debouncedPresent != raw)
        {
            _debouncedPresent = raw;
            Logger.Info(raw
                ? $"外接屏状态变化: 在线（{reason}），连续 {_rawCount} 次"
                : $"外接屏状态变化: 离开/不可用（{reason}），连续 {_rawCount} 次");
            if (_override != ManualOverride.None)
            {
                Logger.Info($"显示器状态发生变化，清除手动覆盖 {_override}");
                _override = ManualOverride.None;
            }
            _nextActionAllowed = DateTime.MinValue;
        }
    }

    // =====================================================================
    // 命令处理
    // =====================================================================
    private void DrainCommands()
    {
        while (_queue.TryDequeue(out var msg))
        {
            try
            {
                HandleCommand(msg);
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                Logger.Error($"处理命令 {msg.Cmd} 异常", ex);
            }
        }
    }

    private void HandleCommand(EngineMessage msg)
    {
        switch (msg.Cmd)
        {
            case CmdQuit:
                return;

            case SystemMessageWindow.CmdReloadConfig:
                if (msg.Config != null)
                {
                    _cfg = msg.Config;
                    _auto = _cfg.AutoSwitch;
                    _override = ManualOverride.None;
                    _nextActionAllowed = DateTime.MinValue;
                    _pollPausedUntil = DateTime.MinValue;
                    Logger.Info($"配置已重新载入: Auto={_auto} AwayMode={_cfg.AwayMode} Poll={_cfg.PollIntervalMs}ms away={_cfg.ConfirmAwayCount} back={_cfg.ConfirmBackCount}");
                    HandleRescan(false, "重载配置");
                    EnforceOrProbe("重载配置");
                }
                return;

            case SystemMessageWindow.CmdAutoOn:
                _auto = true;
                _override = ManualOverride.None;
                _nextActionAllowed = DateTime.MinValue;
                Logger.Info("自动切换：开启");
                EnforceOrProbe("开启自动切换");
                return;

            case SystemMessageWindow.CmdAutoOff:
                _auto = false;
                _override = ManualOverride.None;
                Logger.Info("自动切换：关闭（手动模式）");
                PublishStatus();
                return;

            case SystemMessageWindow.CmdResumeAuto:
                _auto = true;
                _override = ManualOverride.None;
                _nextActionAllowed = DateTime.MinValue;
                Logger.Info("恢复自动切换");
                EnforceOrProbe("恢复自动切换");
                return;

            case SystemMessageWindow.CmdForceInternal:
                if (_auto) _override = ManualOverride.Internal;
                Logger.Info("手动：仅本机屏幕");
                SwitchToAway("manual");
                return;

            case SystemMessageWindow.CmdForceExtended:
                if (_auto) _override = ManualOverride.Extended;
                Logger.Info("手动：扩展到外接屏");
                SwitchToExtended("manual");
                return;

            case SystemMessageWindow.CmdManualToggle:
                HandleManualToggle();
                return;

            case SystemMessageWindow.CmdRescan:
                HandleRescan(false, "显示变化");
                return;
        }

        if (msg.Cmd == CmdResumeFromSleep)
        {
            HandleRescan(true, "休眠恢复");
        }
    }

    private void HandleManualToggle()
    {
        var topo = ScanRaw();
        var kind = RefreshCurrent(topo);
        bool isNormalExtended = kind == TopologyKind.Extended &&
                                !(DisplaySystem.IsInternalPrimaryTopology(topo) && _debouncedPresent == false);
        if (isNormalExtended || kind == TopologyKind.ExternalOnly)
        {
            if (_auto) _override = ManualOverride.Internal;
            Logger.Info("手动切换热键：切到仅本机屏幕");
            SwitchToAway("manual-toggle");
        }
        else
        {
            if (_auto) _override = ManualOverride.Extended;
            Logger.Info("手动切换热键：切到扩展");
            SwitchToExtended("manual-toggle");
        }
    }

    private void EnforceOrProbe(string why)
    {
        var topo = ScanRaw();
        _currentTopology = RefreshCurrent(topo);
        _attached = DisplaySystem.IsExternalAttached(_cfg);
        if (!_ddc.HasHandle && _auto && _override == ManualOverride.None && _attached &&
            topo.Kind == TopologyKind.InternalOnly)
        {
            BootstrapProbe(why);
            return;
        }
        TryEnforceDesired();
    }

    private void HandleRescan(bool fromResume, string why)
    {
        var topo = ScanRaw();
        var kind = RefreshCurrent(topo);
        _attached = DisplaySystem.IsExternalAttached(_cfg);
        Logger.Info($"重新扫描（{why}）: {topo.Describe()} effective={kind} attached={_attached}");

        if (topo.ExternalActive)
        {
            var ext = DisplaySystem.GetExternalMonitor(topo);
            bool needOpen = !_ddc.HasHandle || fromResume ||
                            (ext != null && !string.Equals(_ddc.GdiDevice, ext.GdiDevice, StringComparison.OrdinalIgnoreCase));
            if (_ddc.HasHandle && !needOpen && topo.Kind == TopologyKind.ExternalOnly)
            {
                var probe = _ddc.GetVcp(0x10);
                if (!probe.Ok) needOpen = true;
            }
            if (needOpen && ext != null)
            {
                _ddc.Close();
                _ddc.TryOpen(ext.GdiDevice);
            }

            if (kind == TopologyKind.Extended)
            {
                var db = DisplaySystem.CaptureDatabaseConfig();
                if (IsUsableExtendedConfig(db) && DisplaySystem.MatchesExtendedLayout(db, topo))
                {
                    SaveBaseline(db, "重新扫描");
                }
            }

            if (fromResume)
            {
                _pollPausedUntil = DateTime.UtcNow.AddMilliseconds(Math.Min(500, _cfg.SwitchSettleMs));
                bool raw = ReadPresenceRaw(out string reason);
                _lastDdcReason = reason;
                _debounceInit = true;
                _rawValue = raw;
                _rawCount = 1;
                Logger.Info($"休眠恢复后 DDC 读取: present={raw} ({reason}), effective={kind}");
            }
            TryEnforceDesired();
            return;
        }

        // 当前没有活动外接屏（仅内置屏或全无）
        if (fromResume && _cfg.ProbeOnResume)
        {
            BootstrapProbe("休眠恢复");
            return;
        }

        bool handleOk = false;
        if (_ddc.HasHandle)
        {
            if (SimForcedAway()) handleOk = false;
            else handleOk = _ddc.GetVcp(0x10).Ok;
        }
        if (!handleOk && _auto && _override == ManualOverride.None && _attached)
        {
            if (!_ddc.HasHandle || DateTime.UtcNow >= _ownChangeGuardUntil)
            {
                BootstrapProbe(why);
                return;
            }
            Logger.Info($"显示变化发生在本程序切换后的保护期内（{why}），跳过重复探测");
        }
        TryEnforceDesired();
    }

    // =====================================================================
    // 目标状态与切换
    // =====================================================================
    private void TryEnforceDesired()
    {
        if (_busy || !_initDone) return;
        var topo = ScanRaw();
        var kind = RefreshCurrent(topo);
        if (topo.Kind == TopologyKind.None) return;
        _attached = DisplaySystem.IsExternalAttached(_cfg);
        ApplyCursorClipIfNeeded(topo);

        TopologyKind desired;
        string why;
        if (_override == ManualOverride.Internal)
        {
            desired = AwayTargetKind;
            why = "override-internal";
        }
        else if (_override == ManualOverride.Extended)
        {
            desired = TopologyKind.Extended;
            why = "override-extended";
        }
        else if (_auto)
        {
            desired = _debouncedPresent ? TopologyKind.Extended : AwayTargetKind;
            why = _debouncedPresent ? "auto-present" : "auto-away";
        }
        else
        {
            return;
        }

        if (desired == TopologyKind.Extended)
        {
            if (kind == TopologyKind.Extended) return;
            if (DateTime.UtcNow < _nextActionAllowed) return;
            SwitchToExtended(why);
            return;
        }

        // 目标为“仅本机”形态
        if (desired == TopologyKind.ParkedAway)
        {
            if (kind == TopologyKind.ParkedAway) return;
            // 停靠布局等同于基线布局时（用户本来就以内置屏为主屏）也可视为已满足
            if (kind == TopologyKind.Extended && DisplaySystem.IsInternalPrimaryTopology(topo)) return;
            // 外接屏已经不在桌面里（例如被拔掉/关闭），保持仅内置屏即可
            if (kind == TopologyKind.InternalOnly && !topo.ExternalActive) return;
        }
        else
        {
            if (kind == TopologyKind.InternalOnly) return;
        }
        if (DateTime.UtcNow < _nextActionAllowed) return;
        SwitchToAway(why);
    }

    /// <summary>切到“仅本机可用”形态：默认停靠模式（外接屏保持热链路），失败时退回真·仅内置屏。</summary>
    private bool SwitchToAway(string why)
    {
        if (_busy) return false;
        var topo = ScanRaw();
        var kindBefore = RefreshCurrent(topo);
        var awayTarget = AwayTargetKind;

        if (awayTarget == TopologyKind.ParkedAway)
        {
            if (kindBefore == TopologyKind.ParkedAway) { PublishStatus(); return true; }
            if (kindBefore == TopologyKind.Extended && DisplaySystem.IsInternalPrimaryTopology(topo)) { PublishStatus(); return true; }
            if (kindBefore == TopologyKind.InternalOnly && !topo.ExternalActive) { PublishStatus(); return true; }
        }
        else
        {
            if (kindBefore == TopologyKind.InternalOnly) { PublishStatus(); return true; }
        }

        bool isNormalExtended = kindBefore == TopologyKind.Extended;
        WindowSnapshot newSnapshot = null;

        if (isNormalExtended)
        {
            // 只有当前确实处于正常扩展布局时，才刷新基线（以实际布局与数据库是否一致为准）
            var db = DisplaySystem.CaptureDatabaseConfig();
            if (IsUsableExtendedConfig(db) && DisplaySystem.MatchesExtendedLayout(db, topo))
            {
                SaveBaseline(db, "切走前");
            }

            if (_cfg.RestoreWindows && _windowSnapshot == null)
            {
                var ext = DisplaySystem.GetExternalMonitor(topo);
                if (ext != null)
                {
                    newSnapshot = WindowStateStore.Capture(_cfg, ext, Environment.ProcessId);
                    Logger.Info($"窗口快照: 外接屏上 {newSnapshot.Windows.Count} 个窗口（{ext.GdiDevice}）");
                }
            }
            else if (_windowSnapshot != null)
            {
                Logger.Info("已有未完成的窗口快照，继续沿用");
            }
        }

        _busy = true;
        try
        {
            bool ok = false;
            string detail = "";
            TopologyKind resultKind = TopologyKind.InternalOnly;

            if (awayTarget == TopologyKind.ParkedAway && topo.ExternalActive && _savedExtended != null)
            {
                Logger.Info($"尝试切到停靠布局 ({why})...");
                ok = DisplaySystem.ApplyParkedAway(_cfg, _savedExtended, out detail);
                if (ok) resultKind = TopologyKind.ParkedAway;
                else Logger.Warn("停靠布局失败，回退到仅内置屏: " + detail);
            }

            if (!ok)
            {
                ok = DisplaySystem.ApplyInternalOnly(_cfg, _savedExtended, out detail);
                resultKind = TopologyKind.InternalOnly;
            }

            var after = ScanRaw();
            var kindAfter = RefreshCurrent(after);
            Logger.Info($"切换到{(resultKind == TopologyKind.ParkedAway ? "停靠布局" : "仅内置屏")} ({why}): ok={ok} {detail}; effective={kindAfter}");

            if (ok)
            {
                if (newSnapshot != null)
                {
                    _windowSnapshot = newSnapshot;
                    WindowStateStore.Save(newSnapshot);
                }
                if (_cfg.RestoreWindows && _windowSnapshot != null)
                {
                    // Windows 可能已把消失/次要屏幕上的窗口最小化或留在不可见区域，统一搬回内置屏可用区域。
                    int moved = WindowStateStore.BringToInternal(_cfg, _windowSnapshot);
                    Logger.Info($"内置屏窗口整理: {moved} 个窗口被放回内置屏可见区域");
                }

                if (resultKind == TopologyKind.ParkedAway)
                {
                    _ownChangeGuardUntil = DateTime.UtcNow.AddSeconds(4);
                    ApplyCursorClipIfNeeded(after);
                    Thread.Sleep(Math.Min(_cfg.SwitchSettleMs, 700));
                    // 源位置变了但外接路径一直激活，重新打开一次句柄确保拿到的是有效句柄。
                    var topoNow = ScanRaw();
                    var ext2 = DisplaySystem.GetExternalMonitor(topoNow);
                    _ddc.Close();
                    bool opened = ext2 != null && _ddc.TryOpen(ext2.GdiDevice);
                    RefreshCurrent(topoNow);
                    ApplyCursorClipIfNeeded(topoNow);
                    Logger.Info($"停靠后重开 DDC 句柄 opened={opened} dev={ext2?.GdiDevice}");
                }
                else
                {
                    ReleaseCursorClip(force: true);
                }

                _lastAction = resultKind == TopologyKind.ParkedAway
                    ? "切到停靠布局（本机主屏，外接热待机） (" + why + "): " + detail
                    : "切到仅内置屏 (" + why + "): " + detail;
                _lastError = "";
                _pollPausedUntil = DateTime.UtcNow.AddMilliseconds(_cfg.SwitchSettleMs);
                _nextActionAllowed = DateTime.MinValue;
                return true;
            }

            _lastError = "切换到仅本机屏幕失败: " + detail;
            _nextActionAllowed = DateTime.UtcNow.AddSeconds(4);
            return false;
        }
        finally
        {
            _busy = false;
            PublishStatus();
        }
    }

    private bool SwitchToExtended(string why)
    {
        if (_busy) return false;
        var topo = ScanRaw();
        var kindBefore = RefreshCurrent(topo);
        if (kindBefore == TopologyKind.Extended && !(DisplaySystem.IsInternalPrimaryTopology(topo) && _windowSnapshot != null))
        {
            ReleaseCursorClip();
            PublishStatus();
            return true;
        }

        _busy = true;
        try
        {
            Logger.Info($"尝试切到扩展 ({why})... effectiveBefore={kindBefore}");
            bool ok = DisplaySystem.ApplyExtended(_cfg, _savedExtended, out string detail);
            var topoAfter = ScanRaw();
            var kindAfter = RefreshCurrent(topoAfter);
            if (!ok)
            {
                _lastError = "切到扩展失败: " + detail;
                _nextActionAllowed = DateTime.UtcNow.AddSeconds(4);
                Logger.Warn(_lastError + $"; effective={kindAfter}");
                return false;
            }

            Thread.Sleep(_cfg.SwitchSettleMs);
            topoAfter = ScanRaw();
            kindAfter = RefreshCurrent(topoAfter);

            // 重新拿外接屏的物理显示器句柄
            var ext = DisplaySystem.GetExternalMonitor(topoAfter);
            _ddc.Close();
            bool opened = ext != null && _ddc.TryOpen(ext.GdiDevice);
            Logger.Info($"扩展已恢复 ({detail})，重开 DDC 句柄 opened={opened} dev={ext?.GdiDevice} effective={kindAfter}");

            // 只有数据库配置与当前实际硬件布局一致时才刷新基线，避免把停靠布局误存成基线
            var db = DisplaySystem.CaptureDatabaseConfig();
            if (kindAfter == TopologyKind.Extended && IsUsableExtendedConfig(db) && DisplaySystem.MatchesExtendedLayout(db, topoAfter))
            {
                SaveBaseline(db, "扩展恢复后");
            }
            else
            {
                Logger.Info("扩展恢复后保留原基线（数据库布局与实际布局不一致）");
            }

            ReleaseCursorClip(force: true);
            _lastAction = "切到扩展 (" + why + "): " + detail;
            _lastError = "";
            _nextActionAllowed = DateTime.MinValue;
            _ownChangeGuardUntil = DateTime.UtcNow.AddSeconds(4);

            // 用新句柄读取一次，仅把连续计数重置为 1；恢复瞬间偶发 I2C 超时不会立刻误判
            bool raw = ReadPresenceRaw(out string reason);
            _lastDdcReason = reason;
            _debounceInit = true;
            _rawValue = raw;
            _rawCount = 1;
            Logger.Info($"扩展恢复后 DDC 读取: present={raw} ({reason})，当前防抖状态={_debouncedPresent}");

            if (_windowSnapshot != null && _cfg.RestoreWindows)
            {
                RestorePendingWindows(_windowSnapshot, why);
            }
            _pollPausedUntil = DateTime.UtcNow.AddMilliseconds(_cfg.SwitchSettleMs);
            return true;
        }
        finally
        {
            _busy = false;
            PublishStatus();
        }
    }

    private void RestorePendingWindows(WindowSnapshot snapshot, string why)
    {
        if (snapshot == null) return;
        if (snapshot.Windows.Count == 0)
        {
            if (ReferenceEquals(_windowSnapshot, snapshot)) _windowSnapshot = null;
            WindowStateStore.DeleteSavedSnapshot();
            return;
        }
        int delay = _cfg.RestoreWindowsDelayMs;
        Logger.Info($"等待 {delay}ms 后恢复 {snapshot.Windows.Count} 个窗口的位置（{why}）");
        Thread.Sleep(delay);
        int passes = _cfg.RestoreWindowsPasses;
        for (int pass = 1; pass <= passes; pass++)
        {
            var topo = ScanRaw();
            var kind = RefreshCurrent(topo);
            if (kind != TopologyKind.Extended)
            {
                Logger.Warn($"窗口恢复中止：当前有效拓扑 {kind} 不是扩展布局");
                return;
            }
            var stats = WindowStateStore.Restore(_cfg, snapshot, pass, pass == passes);
            Logger.Info($"窗口布局恢复 第 {pass}/{passes} 遍: {stats}");
            if (pass < passes) Thread.Sleep(750);
        }
        if (ReferenceEquals(_windowSnapshot, snapshot))
        {
            _windowSnapshot = null;
        }
    }

    // =====================================================================
    // 状态快照（供 UI 线程轮询）
    // =====================================================================
    private void PublishStatus()
    {
        lock (_statusLock)
        {
            _status.Version++;
            _status.AutoSwitch = _auto;
            _status.Override = _override.ToString();
            _status.Topology = _currentTopology.ToString();
            _status.ExternalPresent = _debouncedPresent;
            _status.ExternalAttached = _attached;
            _status.DdcHandle = _ddc.HasHandle;
            _status.DdcReason = _lastDdcReason ?? "";
            _status.LastAction = _lastAction ?? "";
            _status.LastError = _lastError ?? "";
            _status.PendingWindowSnapshot = _windowSnapshot?.Windows.Count ?? 0;
        }
    }
}
