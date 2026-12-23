using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using static SmartDisplay.NativeMethods;

namespace SmartDisplay;

internal sealed class ActiveMonitor
{
    public string GdiDevice { get; set; } = "";
    public string MonitorId { get; set; } = "";
    public string FriendlyName { get; set; } = "";
    public string AdapterName { get; set; } = "";
    public RECT Bounds { get; set; }
    public RECT WorkArea { get; set; }
    public bool IsPrimary { get; set; }
    public bool IsExternal { get; set; }
    public override string ToString() => $"{GdiDevice} [{MonitorId}] {FriendlyName} bounds={Bounds} primary={IsPrimary} external={IsExternal}";
}

internal enum TopologyKind
{
    None,
    InternalOnly,
    Extended,
    ParkedAway,
    ExternalOnly,
}

internal sealed class TopologyState
{
    public List<ActiveMonitor> Monitors { get; } = new();
    public bool ExternalActive { get; set; }
    public bool InternalActive { get; set; }
    public TopologyKind Kind { get; set; }
    public string Describe() =>
        $"kind={Kind} external={ExternalActive} internal={InternalActive} monitors=[" +
        string.Join("; ", Monitors.Select(m => $"{m.GdiDevice}:{m.MonitorId}@{m.Bounds}")) + "]";
}

internal sealed class ConfigSnapshot
{
    public PathInfo[] Paths { get; set; } = Array.Empty<PathInfo>();
    public ModeInfo[] Modes { get; set; } = Array.Empty<ModeInfo>();
    public uint TopologyId { get; set; }
    public string Signature { get; set; } = "";
    public DateTime CapturedAt { get; set; }
}

internal static class DisplaySystem
{
    private static readonly object ApplyGate = new();

    public static string ExtractMonitorId(string devicePath)
    {
        if (string.IsNullOrEmpty(devicePath)) return "";
        // 形如 \\?\DISPLAY#SAC2463#4&180da5d2&0&UID4145#{...} 或 MONITOR\SAC2463\{...}\0004
        string s = devicePath;
        int idx = s.IndexOf("DISPLAY#", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            int start = idx + "DISPLAY#".Length;
            int end = s.IndexOf('#', start);
            if (end > start) return s.Substring(start, end - start).ToUpperInvariant();
        }
        idx = s.IndexOf("MONITOR\\", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            int start = idx + "MONITOR\\".Length;
            int end = s.IndexOf('\\', start);
            if (end > start) return s.Substring(start, end - start).ToUpperInvariant();
        }
        return "";
    }

    public static TargetDeviceName GetTargetName(PathInfo path)
    {
        var t = new TargetDeviceName
        {
            type = 2,
            size = (uint)Marshal.SizeOf<TargetDeviceName>(),
            adapterId = path.targetInfo.adapterId,
            id = path.targetInfo.id,
        };
        int err = DisplayConfigGetTargetName(ref t);
        if (err != 0)
        {
            t.monitorDevicePath = "";
            t.monitorFriendlyDeviceName = "";
        }
        return t;
    }

    public static string GetTargetMonitorId(PathInfo path)
    {
        var t = GetTargetName(path);
        string id = ExtractMonitorId(t.monitorDevicePath);
        if (string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(t.monitorFriendlyDeviceName))
        {
            id = t.monitorFriendlyDeviceName.Replace(" ", "").ToUpperInvariant();
        }
        return id;
    }

    public static bool IsExternalPath(PathInfo path, AppConfig cfg)
    {
        var t = GetTargetName(path);
        if (path.targetInfo.outputTechnology == OUTPUT_TECH_INTERNAL) return false;
        string id = ExtractMonitorId(t.monitorDevicePath);
        if (!string.IsNullOrEmpty(cfg.ExternalMonitorId))
        {
            if (string.Equals(id, cfg.ExternalMonitorId, StringComparison.OrdinalIgnoreCase)) return true;
        }
        if (!string.IsNullOrEmpty(cfg.ExternalMonitorName))
        {
            if (!string.IsNullOrEmpty(t.monitorFriendlyDeviceName) &&
                string.Equals(t.monitorFriendlyDeviceName.Trim(), cfg.ExternalMonitorName.Trim(), StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static bool IsInternalPath(PathInfo path)
    {
        return path.targetInfo.outputTechnology == OUTPUT_TECH_INTERNAL;
    }

    // ---------- 当前激活的显示器（以 GDI 桌面适配器为准，比 QDC_ONLY_ACTIVE_PATHS 在本机更可靠） ----------
    public static TopologyState ScanTopology(AppConfig cfg)
    {
        var state = new TopologyState();
        var adapters = new Dictionary<string, ActiveMonitor>(StringComparer.OrdinalIgnoreCase);

        for (uint i = 0; ; i++)
        {
            var d = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            if (!EnumDisplayDevices(null, i, ref d, 0)) break;
            if ((d.StateFlags & DISPLAY_DEVICE_ACTIVE) == 0) continue;
            if ((d.StateFlags & DISPLAY_DEVICE_MIRRORING_DRIVER) != 0) continue;

            string monitorId = "";
            var m = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            if (EnumDisplayDevices(d.DeviceName, 0, ref m, 0))
            {
                monitorId = ExtractMonitorId(m.DeviceID);
            }

            var am = new ActiveMonitor
            {
                GdiDevice = d.DeviceName,
                MonitorId = monitorId,
                AdapterName = d.DeviceString ?? "",
                IsPrimary = (d.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0,
            };
            adapters[am.GdiDevice] = am;
        }

        MonitorEnumProc cb = (IntPtr hMon, IntPtr hdc, ref RECT r, IntPtr data) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(hMon, ref mi))
            {
                if (!adapters.TryGetValue(mi.szDevice, out var am))
                {
                    am = new ActiveMonitor { GdiDevice = mi.szDevice };
                    adapters[am.GdiDevice] = am;
                }
                am.Bounds = mi.rcMonitor;
                am.WorkArea = mi.rcWork;
                if ((mi.dwFlags & 1) != 0) am.IsPrimary = true;
            }
            return true;
        };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, cb, IntPtr.Zero);
        GC.KeepAlive(cb);

        foreach (var am in adapters.Values.OrderBy(a => a.GdiDevice, StringComparer.OrdinalIgnoreCase))
        {
            am.IsExternal = !string.IsNullOrEmpty(cfg.ExternalMonitorId) &&
                            string.Equals(am.MonitorId, cfg.ExternalMonitorId, StringComparison.OrdinalIgnoreCase);
            state.Monitors.Add(am);
        }

        state.ExternalActive = state.Monitors.Any(m => m.IsExternal);
        state.InternalActive = state.Monitors.Any(m => !m.IsExternal);
        if (state.Monitors.Count == 0) state.Kind = TopologyKind.None;
        else if (state.ExternalActive && state.InternalActive) state.Kind = TopologyKind.Extended;
        else if (state.ExternalActive) state.Kind = TopologyKind.ExternalOnly;
        else state.Kind = TopologyKind.InternalOnly;
        return state;
    }

    public static ActiveMonitor GetExternalMonitor(TopologyState state) => state.Monitors.FirstOrDefault(m => m.IsExternal);

    public static uint GetMonitorDpi(string gdiDevice)
    {
        if (string.IsNullOrEmpty(gdiDevice)) return 96;
        IntPtr found = IntPtr.Zero;
        MonitorEnumProc cb = (IntPtr hMon, IntPtr hdc, ref RECT r, IntPtr data) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(hMon, ref mi) && string.Equals(mi.szDevice, gdiDevice, StringComparison.OrdinalIgnoreCase))
            {
                found = hMon;
                return false;
            }
            return true;
        };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, cb, IntPtr.Zero);
        GC.KeepAlive(cb);
        if (found != IntPtr.Zero)
        {
            try
            {
                if (GetDpiForMonitor(found, 0, out uint dx, out _) == 0 && dx >= 48) return dx;
            }
            catch { }
        }
        return 96;
    }

    public static List<(string GdiDevice, RECT Bounds)> GetActiveMonitorRects()
    {
        var list = new List<(string, RECT)>();
        MonitorEnumProc cb = (IntPtr hMon, IntPtr hdc, ref RECT r, IntPtr data) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(hMon, ref mi) && mi.rcMonitor.Width > 0 && mi.rcMonitor.Height > 0)
            {
                list.Add((mi.szDevice, mi.rcMonitor));
            }
            return true;
        };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, cb, IntPtr.Zero);
        GC.KeepAlive(cb);
        return list;
    }

    public static HashSet<string> GetAttachedMonitorIds()
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (uint i = 0; ; i++)
        {
            var d = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            if (!EnumDisplayDevices(null, i, ref d, 0)) break;
            if ((d.StateFlags & DISPLAY_DEVICE_MIRRORING_DRIVER) != 0) continue;
            for (uint j = 0; ; j++)
            {
                var m = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
                if (!EnumDisplayDevices(d.DeviceName, j, ref m, 0)) break;
                string id = ExtractMonitorId(m.DeviceID);
                if (!string.IsNullOrEmpty(id)) ids.Add(id);
            }
        }
        return ids;
    }

    public static bool IsExternalAttached(AppConfig cfg) =>
        !string.IsNullOrEmpty(cfg.ExternalMonitorId) &&
        GetAttachedMonitorIds().Contains(cfg.ExternalMonitorId);

    // ---------- 配置捕获 ----------
    public static ConfigSnapshot CaptureDatabaseConfig()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            int e0 = GetDisplayConfigBufferSizes(QDC_DATABASE_CURRENT, out uint np, out uint nm);
            if (e0 != 0)
            {
                Logger.Warn($"GetDisplayConfigBufferSizes 失败: {Hr(e0)}");
                return null;
            }
            if (np == 0 || nm == 0) return null;
            var paths = new PathInfo[np];
            var modes = new ModeInfo[nm];
            uint np2 = np, nm2 = nm;
            int e = QueryDisplayConfig(QDC_DATABASE_CURRENT, ref np2, paths, ref nm2, modes, out uint topo);
            if (e == 0)
            {
                Array.Resize(ref paths, (int)np2);
                Array.Resize(ref modes, (int)nm2);
                return new ConfigSnapshot
                {
                    Paths = paths,
                    Modes = modes,
                    TopologyId = topo,
                    Signature = ComputeSignature(paths, modes),
                    CapturedAt = DateTime.Now,
                };
            }
            if (e != 122 && e != 87 && e != 31) // ERROR_INSUFFICIENT_BUFFER / INVALID_PARAMETER / GEN_FAILURE
            {
                Logger.Warn($"QueryDisplayConfig(DB) 失败: {Hr(e)}");
                return null;
            }
            Thread.Sleep(50);
        }
        Logger.Warn("QueryDisplayConfig(DB) 多次重试仍失败");
        return null;
    }

    public static bool IsInternalPrimaryTopology(TopologyState topo)
    {
        if (topo == null || !topo.ExternalActive || !topo.InternalActive) return false;
        var intl = topo.Monitors.FirstOrDefault(m => !m.IsExternal);
        var ext = topo.Monitors.FirstOrDefault(m => m.IsExternal);
        return intl != null && ext != null && intl.IsPrimary && !ext.IsPrimary;
    }

    /// <summary>把硬件扫描结果 + 已保存的扩展基线，归为 Extended 或 ParkedAway。</summary>
    public static TopologyKind ClassifyTopology(TopologyState topo, ConfigSnapshot baseline)
    {
        if (topo == null) return TopologyKind.None;
        if (topo.Kind != TopologyKind.Extended) return topo.Kind;
        if (!IsInternalPrimaryTopology(topo)) return TopologyKind.Extended;
        if (baseline != null && MatchesExtendedLayout(baseline, topo)) return TopologyKind.Extended;
        return TopologyKind.ParkedAway;
    }

    /// <summary>当前活动显示器的物理布局是否与某个 CCD 配置快照完全一致（位置、尺寸、主屏）。</summary>
    public static bool MatchesExtendedLayout(ConfigSnapshot snap, TopologyState topo)
    {
        if (snap == null || topo == null || snap.Paths == null || snap.Modes == null) return false;
        if (snap.Paths.Length == 0 || snap.Paths.Length != topo.Monitors.Count) return false;
        foreach (var p in snap.Paths)
        {
            if (p.sourceInfo.modeInfoIdx == 0xFFFFFFFF || p.sourceInfo.modeInfoIdx >= snap.Modes.Length) return false;
            var sm = snap.Modes[p.sourceInfo.modeInfoIdx];
            if (sm.infoType != 1) return false;
            var smi = sm.sourceMode;
            string mid = GetTargetMonitorId(p);
            if (string.IsNullOrEmpty(mid)) return false;
            var am = topo.Monitors.FirstOrDefault(m => string.Equals(m.MonitorId, mid, StringComparison.OrdinalIgnoreCase));
            if (am == null) return false;
            if (am.Bounds.Left != smi.positionX || am.Bounds.Top != smi.positionY ||
                am.Bounds.Width != (int)smi.width || am.Bounds.Height != (int)smi.height) return false;
            bool expectedPrimary = smi.positionX == 0 && smi.positionY == 0;
            if (am.IsPrimary != expectedPrimary) return false;
        }
        return true;
    }

    internal static string ComputeSignature(PathInfo[] paths, ModeInfo[] modes)
    {
        var parts = new List<string>();
        foreach (var p in paths)
        {
            string mid = GetTargetMonitorId(p);
            string sm = "";
            if (p.sourceInfo.modeInfoIdx != 0xFFFFFFFF && p.sourceInfo.modeInfoIdx < modes.Length)
            {
                var m = modes[p.sourceInfo.modeInfoIdx];
                sm = $"{m.sourceMode.width}x{m.sourceMode.height}@{m.sourceMode.positionX},{m.sourceMode.positionY}";
            }
            string tm = "";
            if (p.targetInfo.modeInfoIdx != 0xFFFFFFFF && p.targetInfo.modeInfoIdx < modes.Length)
            {
                var m = modes[p.targetInfo.modeInfoIdx];
                var v = m.targetMode.targetVideoSignalInfo;
                double hz = v.vSyncFreq.Denominator == 0 ? 0 : v.vSyncFreq.Numerator / (double)v.vSyncFreq.Denominator;
                tm = $"{v.activeSize.cx}x{v.activeSize.cy}@{hz:0.###}Hz";
            }
            parts.Add($"{mid}|src={sm}|tgt={tm}|tech={p.targetInfo.outputTechnology}");
        }
        parts.Sort(StringComparer.Ordinal);
        return string.Join(";", parts);
    }

    public static void CopyFrom(ConfigSnapshot src, out PathInfo[] paths, out ModeInfo[] modes)
    {
        paths = (PathInfo[])src.Paths.Clone();
        modes = (ModeInfo[])src.Modes.Clone();
    }

    private static ConfigSnapshot BuildInternalOnlyConfig(ConfigSnapshot saved)
    {
        if (saved == null || saved.Paths == null || saved.Modes == null) return null;
        int idx = -1;
        for (int i = 0; i < saved.Paths.Length; i++)
        {
            if (IsInternalPath(saved.Paths[i])) { idx = i; break; }
        }
        if (idx < 0) return null;

        var p = saved.Paths[idx];
        uint smi = p.sourceInfo.modeInfoIdx, tmi = p.targetInfo.modeInfoIdx;
        if (smi == 0xFFFFFFFF || tmi == 0xFFFFFFFF || smi >= saved.Modes.Length || tmi >= saved.Modes.Length) return null;

        var sm = saved.Modes[smi];
        var tm = saved.Modes[tmi];
        if (sm.infoType != 1 || tm.infoType != 2) return null;

        sm.sourceMode.positionX = 0;
        sm.sourceMode.positionY = 0;
        var paths = new[] { p };
        var modes = new[] { sm, tm };
        paths[0].sourceInfo.modeInfoIdx = 0;
        paths[0].targetInfo.modeInfoIdx = 1;
        paths[0].flags = 1; // DISPLAYCONFIG_PATH_ACTIVE

        var snap = new ConfigSnapshot
        {
            Paths = paths,
            Modes = modes,
            Signature = "internal-only",
            CapturedAt = DateTime.Now,
        };
        return snap;
    }

    /// <summary>
    /// 构造“停靠”配置：内外屏都保持激活，但内置屏挪到 (0,0) 当主屏，外接屏停靠到内置屏右侧。
    /// 这样外接屏的 HDMI 链路不断，显示器切回本机输入时 DDC 能立即响应，同时用户只看到内置屏。
    /// </summary>
    private static ConfigSnapshot BuildParkedConfig(ConfigSnapshot saved, AppConfig cfg)
    {
        if (saved == null || saved.Paths == null || saved.Modes == null || saved.Paths.Length != 2) return null;
        int intIdx = -1, extIdx = -1;
        for (int i = 0; i < saved.Paths.Length; i++)
        {
            if (IsInternalPath(saved.Paths[i])) intIdx = i;
            else if (IsExternalPath(saved.Paths[i], cfg)) extIdx = i;
        }
        // 若外部路径识别依赖配置且配置未设置，退而求其次：非内部路径即外部路径
        if (extIdx < 0)
        {
            for (int i = 0; i < saved.Paths.Length; i++) if (i != intIdx) { extIdx = i; break; }
        }
        if (intIdx < 0 || extIdx < 0) return null;

        uint intSmi = saved.Paths[intIdx].sourceInfo.modeInfoIdx;
        uint intTmi = saved.Paths[intIdx].targetInfo.modeInfoIdx;
        uint extSmi = saved.Paths[extIdx].sourceInfo.modeInfoIdx;
        uint extTmi = saved.Paths[extIdx].targetInfo.modeInfoIdx;
        if (intSmi == 0xFFFFFFFF || intTmi == 0xFFFFFFFF || extSmi == 0xFFFFFFFF || extTmi == 0xFFFFFFFF) return null;
        if (intSmi >= saved.Modes.Length || intTmi >= saved.Modes.Length || extSmi >= saved.Modes.Length || extTmi >= saved.Modes.Length) return null;

        var modes = (ModeInfo[])saved.Modes.Clone();
        var paths = (PathInfo[])saved.Paths.Clone();
        if (modes[intSmi].infoType != 1 || modes[extSmi].infoType != 1) return null;

        uint intW = modes[intSmi].sourceMode.width;
        modes[intSmi].sourceMode.positionX = 0;
        modes[intSmi].sourceMode.positionY = 0;
        modes[extSmi].sourceMode.positionX = (int)intW;
        modes[extSmi].sourceMode.positionY = 0;

        return new ConfigSnapshot
        {
            Paths = paths,
            Modes = modes,
            Signature = "parked-away",
            CapturedAt = DateTime.Now,
        };
    }

    private static int ApplySupplied(ConfigSnapshot cfg)
    {
        var paths = cfg.Paths;
        var modes = cfg.Modes;
        GCHandle hp = default, hm = default;
        try
        {
            hp = GCHandle.Alloc(paths, GCHandleType.Pinned);
            hm = GCHandle.Alloc(modes, GCHandleType.Pinned);
            return SetDisplayConfig((uint)paths.Length, hp.AddrOfPinnedObject(), (uint)modes.Length, hm.AddrOfPinnedObject(),
                SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_APPLY | SDC_ALLOW_CHANGES);
        }
        finally
        {
            if (hp.IsAllocated) hp.Free();
            if (hm.IsAllocated) hm.Free();
        }
    }

    private static bool WaitFor(Func<bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            Thread.Sleep(60);
        }
        return condition();
    }

    private static bool VerifyInternalOnly(AppConfig cfg, ConfigSnapshot savedExtended = null, int timeoutMs = 2500)
    {
        uint wantW = 0, wantH = 0;
        if (savedExtended != null && savedExtended.Paths != null && savedExtended.Modes != null)
        {
            foreach (var p in savedExtended.Paths)
            {
                if (!IsInternalPath(p)) continue;
                if (p.targetInfo.modeInfoIdx < savedExtended.Modes.Length)
                {
                    var v = savedExtended.Modes[p.targetInfo.modeInfoIdx].targetMode.targetVideoSignalInfo;
                    wantW = v.activeSize.cx; wantH = v.activeSize.cy;
                }
                break;
            }
        }
        return WaitFor(() =>
        {
            var st = ScanTopology(cfg);
            if (st.ExternalActive || st.Monitors.Count < 1) return false;
            if (wantW > 0 && wantH > 0)
            {
                bool modeOk = st.Monitors.Any(m => m.Bounds.Width == (int)wantW && m.Bounds.Height == (int)wantH);
                if (!modeOk) return false;
            }
            return true;
        }, timeoutMs);
    }

    private static bool VerifyExtended(AppConfig cfg, int timeoutMs = 2500)
    {
        return WaitFor(() =>
        {
            var st = ScanTopology(cfg);
            return st.ExternalActive && st.Monitors.Count >= 2;
        }, timeoutMs);
    }

    // ---------- 切换动作 ----------
    /// <summary>
    /// 停靠模式：内置屏主屏 + 外接屏停在右侧。外接输出保持激活，显示器切回本机时 DDC 可立即响应。
    /// </summary>
    public static bool ApplyParkedAway(AppConfig cfg, ConfigSnapshot savedExtended, out string detail)
    {
        lock (ApplyGate)
        {
            if (savedExtended == null)
            {
                detail = "no saved extended config";
                return false;
            }
            var parked = BuildParkedConfig(savedExtended, cfg);
            if (parked == null)
            {
                detail = "cannot build parked config";
                return false;
            }

            // 期望尺寸（用于校验）
            int expIntW = 0, expIntH = 0, expExtW = 0, expExtH = 0;
            foreach (var p in parked.Paths)
            {
                if (p.targetInfo.modeInfoIdx < parked.Modes.Length)
                {
                    var v = parked.Modes[p.targetInfo.modeInfoIdx].targetMode.targetVideoSignalInfo;
                    if (IsInternalPath(p)) { expIntW = (int)v.activeSize.cx; expIntH = (int)v.activeSize.cy; }
                    else { expExtW = (int)v.activeSize.cx; expExtH = (int)v.activeSize.cy; }
                }
            }

            int e = ApplySupplied(parked);
            bool ok = WaitFor(() =>
            {
                var st = ScanTopology(cfg);
                if (!st.ExternalActive || !st.InternalActive) return false;
                var intl = st.Monitors.FirstOrDefault(m => !m.IsExternal);
                var ext = st.Monitors.FirstOrDefault(m => m.IsExternal);
                if (intl == null || ext == null) return false;
                if (!intl.IsPrimary || ext.IsPrimary) return false;
                if (intl.Bounds.Left != 0 || intl.Bounds.Top != 0) return false;
                if (expIntW > 0 && (intl.Bounds.Width != expIntW || intl.Bounds.Height != expIntH)) return false;
                if (expExtW > 0 && (ext.Bounds.Width != expExtW || ext.Bounds.Height != expExtH)) return false;
                if (ext.Bounds.Left != intl.Bounds.Width) return false;
                return true;
            }, 2500);

            if (ok)
            {
                detail = $"parked-supplied (rc={Hr(e)})";
                return true;
            }
            detail = $"parked failed (rc={Hr(e)})";
            return false;
        }
    }

    public static bool ApplyInternalOnly(AppConfig cfg, ConfigSnapshot savedExtended, out string detail)
    {
        lock (ApplyGate)
        {
            // 1) 使用 Windows 记住的“仅内部屏”拓扑
            int e = SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, SDC_APPLY | SDC_TOPOLOGY_INTERNAL);
            if (VerifyInternalOnly(cfg, savedExtended))
            {
                detail = $"topology-internal (rc={Hr(e)})";
                return true;
            }
            Logger.Warn($"SDC_TOPOLOGY_INTERNAL 未生效或内屏模式不符 rc={Hr(e)}，尝试显式配置");

            // 2) 从保存的扩展配置构造仅内部屏配置
            var internalCfg = BuildInternalOnlyConfig(savedExtended);
            if (internalCfg != null)
            {
                int e2 = ApplySupplied(internalCfg);
                if (VerifyInternalOnly(cfg, savedExtended))
                {
                    detail = $"supplied-internal (rc={Hr(e2)})";
                    return true;
                }
                Logger.Warn($"显式内部屏配置未生效 rc={Hr(e2)}");
            }

            // 3) DisplaySwitch 兜底
            RunDisplaySwitch("/internal");
            if (VerifyInternalOnly(cfg, savedExtended))
            {
                detail = "DisplaySwitch /internal";
                return true;
            }
            detail = $"failed (topology rc={Hr(e)})";
            return false;
        }
    }

    public static bool ApplyExtended(AppConfig cfg, ConfigSnapshot saved, out string detail)
    {
        lock (ApplyGate)
        {
            // 1) 先让 Windows 恢复上次扩展配置
            int e = SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, SDC_APPLY | SDC_TOPOLOGY_EXTEND);
            bool ok = VerifyExtended(cfg);
            if (ok)
            {
                var now = CaptureDatabaseConfig();
                bool layoutOk = saved == null || (now != null && string.Equals(now.Signature, saved.Signature, StringComparison.Ordinal));
                if (layoutOk)
                {
                    detail = $"topology-extend (rc={Hr(e)}, layout verified)";
                    return true;
                }
                Logger.Warn("扩展拓扑已生效但布局与记忆不同，尝试显式恢复原布局");

                if (saved != null)
                {
                    int e2 = ApplySupplied(saved);
                    if (VerifyExtended(cfg))
                    {
                        detail = $"topology-extend + supplied layout (rc={Hr(e2)})";
                        return true;
                    }
                    Logger.Warn($"显式扩展布局未生效 rc={Hr(e2)}，保留系统扩展布局");
                }
                detail = $"topology-extend (rc={Hr(e)}, layout differs from saved)";
                return true;
            }
            Logger.Warn($"SDC_TOPOLOGY_EXTEND 未生效 rc={Hr(e)}");

            // 2) 直接应用记忆的扩展配置
            if (saved != null)
            {
                int e2 = ApplySupplied(saved);
                if (VerifyExtended(cfg))
                {
                    detail = $"supplied-extend (rc={Hr(e2)})";
                    return true;
                }
                Logger.Warn($"显式扩展配置未生效 rc={Hr(e2)}");
            }

            // 3) DisplaySwitch 兜底
            RunDisplaySwitch("/extend");
            if (VerifyExtended(cfg))
            {
                detail = "DisplaySwitch /extend";
                return true;
            }
            detail = $"failed (topology rc={Hr(e)})";
            return false;
        }
    }

    private static void RunDisplaySwitch(string arg)
    {
        try
        {
            string exe = Path.Combine(Environment.SystemDirectory, "DisplaySwitch.exe");
            if (!File.Exists(exe)) return;
            var psi = new ProcessStartInfo(exe, arg)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(4000);
        }
        catch (Exception ex)
        {
            Logger.Warn("DisplaySwitch 调用失败: " + ex.Message);
        }
    }
}
