using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using static SmartDisplay.NativeMethods;

namespace SmartDisplay;

internal sealed class WindowEntry
{
    public long Hwnd { get; set; }
    public int Pid { get; set; }
    public long ProcessStartTicks { get; set; }
    public string ProcessName { get; set; } = "";
    public string ClassName { get; set; } = "";
    public string Title { get; set; } = "";
    public RECT Rect { get; set; }
    public RECT NormalRect { get; set; }
    public RECT WorkArea { get; set; }
    public uint Dpi { get; set; }
    public uint WpFlags { get; set; }
    public int ShowCmd { get; set; }
    public bool Iconic { get; set; }
    public bool Zoomed { get; set; }
}

internal sealed class WindowSnapshot
{
    public DateTime TakenAt { get; set; }
    public string ExternalGdiDevice { get; set; } = "";
    public string ExternalMonitorId { get; set; } = "";
    public RECT ExternalBounds { get; set; }
    public RECT ExternalWorkArea { get; set; }
    public long ForegroundHwnd { get; set; }
    public List<WindowEntry> Windows { get; set; } = new();
}

internal sealed class RestoreStats
{
    public int Restored;
    public int AlreadyOk;
    public int Skipped;
    public int Failed;
    public override string ToString() => $"restored={Restored} ok={AlreadyOk} skipped={Skipped} failed={Failed}";
}

internal static class WindowStateStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        IncludeFields = true,
    };

    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "ApplicationManager_DesktopShellWindow",
        "MultitaskingViewFrame", "ForegroundStaging", "XamlExplorerHostIslandWindow",
        "IME", "MSCTFIME UI",
    };

    public static WindowSnapshot Capture(AppConfig cfg, ActiveMonitor external, int currentPid)
    {
        var snap = new WindowSnapshot
        {
            TakenAt = DateTime.Now,
            ExternalGdiDevice = external.GdiDevice,
            ExternalMonitorId = external.MonitorId,
            ExternalBounds = external.Bounds,
            ExternalWorkArea = external.WorkArea,
        };

        var startTicksCache = new Dictionary<int, long>();
        long GetStartTicks(int pid)
        {
            if (startTicksCache.TryGetValue(pid, out long t)) return t;
            try { t = Process.GetProcessById(pid).StartTime.ToUniversalTime().Ticks; }
            catch { t = 0; }
            startTicksCache[pid] = t;
            return t;
        }

        EnumWindowsProc cb = (IntPtr hWnd, IntPtr lParam) =>
        {
            try
            {
                if (!IsWindowVisible(hWnd)) return true;
                IntPtr exStyle = GetWindowLongPtr(hWnd, GWL_EXSTYLE);
                long ex = exStyle.ToInt64();
                if ((ex & WS_EX_TOOLWINDOW) != 0) return true;
                if ((ex & WS_EX_NOACTIVATE) != 0) return true;
                if (GetWindow(hWnd, GW_OWNER) != IntPtr.Zero) return true;

                GetWindowThreadProcessId(hWnd, out uint pid);
                if ((int)pid == currentPid) return true;

                int cloaked = 0;
                try { if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out cloaked, sizeof(int)) == 0 && cloaked != 0) return true; }
                catch { }

                var wp = new WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>() };
                if (!GetWindowPlacement(hWnd, ref wp)) return true;
                GetWindowRect(hWnd, out RECT rect);

                bool iconic = IsIconic(hWnd);
                bool zoomed = IsZoomed(hWnd);

                var clsSb = new StringBuilder(128);
                GetClassName(hWnd, clsSb, clsSb.Capacity);
                string cls = clsSb.ToString();
                if (IgnoredClasses.Contains(cls)) return true;

                int titleLen = GetWindowTextLength(hWnd);
                if (titleLen == 0 && !string.Equals(cls, "ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase))
                    return true;

                var titleSb = new StringBuilder(Math.Min(titleLen + 2, 300));
                GetWindowText(hWnd, titleSb, titleSb.Capacity);
                string title = titleSb.ToString();
                if (string.IsNullOrWhiteSpace(title) && !string.Equals(cls, "ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase))
                    return true;

                // 判断窗口属于哪块显示器：最小化窗口用它的“还原位置”判断
                RECT probe = iconic ? wp.rcNormalPosition : rect;
                IntPtr hMon = iconic ? MonitorFromRect(ref probe, MONITOR_DEFAULTTONEAREST) : MonitorFromWindow(hWnd, MONITOR_DEFAULTTONEAREST);
                var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (!GetMonitorInfo(hMon, ref mi)) return true;
                if (!string.Equals(mi.szDevice, external.GdiDevice, StringComparison.OrdinalIgnoreCase)) return true;
                if (mi.rcMonitor.Width <= 0 || mi.rcMonitor.Height <= 0) return true;

                string pname = "";
                try { pname = Process.GetProcessById((int)pid).ProcessName; } catch { }

                snap.Windows.Add(new WindowEntry
                {
                    Hwnd = hWnd.ToInt64(),
                    Pid = (int)pid,
                    ProcessStartTicks = GetStartTicks((int)pid),
                    ProcessName = pname,
                    ClassName = cls,
                    Title = title.Length > 140 ? title[..140] : title,
                    Rect = rect,
                    NormalRect = wp.rcNormalPosition,
                    WorkArea = mi.rcWork,
                    Dpi = GetDpiForWindow(hWnd),
                    WpFlags = wp.flags,
                    ShowCmd = (int)wp.showCmd,
                    Iconic = iconic,
                    Zoomed = zoomed,
                });
            }
            catch
            {
                // 单个窗口读取失败不影响其它窗口
            }
            return true;
        };

        EnumWindows(cb, IntPtr.Zero);
        GC.KeepAlive(cb);

        long fg = GetForegroundWindow().ToInt64();
        if (snap.Windows.Any(w => w.Hwnd == fg)) snap.ForegroundHwnd = fg;

        return snap;
    }

    public static void Save(WindowSnapshot snapshot)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.BaseDir);
            File.WriteAllText(AppPaths.SnapshotPath, JsonSerializer.Serialize(snapshot, JsonOpts), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Logger.Warn("保存窗口快照失败: " + ex.Message);
        }
    }

    public static WindowSnapshot Load()
    {
        try
        {
            if (!File.Exists(AppPaths.SnapshotPath)) return null;
            var snap = JsonSerializer.Deserialize<WindowSnapshot>(File.ReadAllText(AppPaths.SnapshotPath), JsonOpts);
            if (snap == null || snap.Windows == null || snap.Windows.Count == 0) return null;
            // 超过 7 天的快照不再使用
            if ((DateTime.Now - snap.TakenAt).TotalDays > 7) return null;
            return snap;
        }
        catch (Exception ex)
        {
            Logger.Warn("读取窗口快照失败: " + ex.Message);
            return null;
        }
    }

    public static void DeleteSavedSnapshot()
    {
        try { if (File.Exists(AppPaths.SnapshotPath)) File.Delete(AppPaths.SnapshotPath); } catch { }
    }

    /// <summary>
    /// 按快照把窗口放回原位置。必须在扩展拓扑恢复并且画面稳定后调用。
    /// </summary>
    public static RestoreStats Restore(AppConfig cfg, WindowSnapshot snapshot, int pass, bool finalPass)
    {
        var stats = new RestoreStats();
        if (snapshot == null || snapshot.Windows.Count == 0) return stats;

        var topo = DisplaySystem.ScanTopology(cfg);
        var ext = DisplaySystem.GetExternalMonitor(topo);
        string extGdi = ext?.GdiDevice ?? snapshot.ExternalGdiDevice ?? "";
        if (ext == null)
        {
            stats.Skipped = snapshot.Windows.Count;
            return stats;
        }

        var procCache = new Dictionary<int, (bool ok, long ticks)>();
        bool ValidProcess(int pid, long ticks)
        {
            if (procCache.TryGetValue(pid, out var v)) return v.ok && (ticks == 0 || v.ticks == ticks);
            bool ok = false; long t = 0;
            try
            {
                using var p = Process.GetProcessById(pid);
                if (!p.HasExited) { t = p.StartTime.ToUniversalTime().Ticks; ok = true; }
            }
            catch { ok = false; }
            procCache[pid] = (ok, t);
            return ok && (ticks == 0 || t == ticks);
        }

        bool IsOnExternal(IntPtr hwnd)
        {
            IntPtr hm = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (!GetMonitorInfo(hm, ref mi)) return false;
            return string.Equals(mi.szDevice, extGdi, StringComparison.OrdinalIgnoreCase);
        }

        IntPtr savedFg = IntPtr.Zero;
        int index = 0;
        foreach (var e in snapshot.Windows)
        {
            index++;
            IntPtr hWnd = new(e.Hwnd);
            if (e.Hwnd == 0 || !IsWindow(hWnd)) { stats.Skipped++; continue; }
            GetWindowThreadProcessId(hWnd, out uint pid);
            if ((int)pid != e.Pid || !ValidProcess(e.Pid, e.ProcessStartTicks)) { stats.Skipped++; continue; }
            if (!IsWindowVisible(hWnd)) { stats.Skipped++; continue; }
            int cloaked = 0;
            try { if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out cloaked, sizeof(int)) == 0 && cloaked != 0) { stats.Skipped++; continue; } }
            catch { }

            var clsSb = new StringBuilder(128);
            GetClassName(hWnd, clsSb, clsSb.Capacity);
            if (!string.IsNullOrEmpty(e.ClassName) && !string.Equals(clsSb.ToString(), e.ClassName, StringComparison.OrdinalIgnoreCase))
            {
                stats.Skipped++;
                continue;
            }
            if (e.Hwnd == snapshot.ForegroundHwnd) savedFg = hWnd;

            try
            {
                bool changed = false;

                if (e.Iconic)
                {
                    // 最小化窗口：如果仍最小化，只修正它的“还原位置”
                    if (IsIconic(hWnd))
                    {
                        var cur = new WINDOWPLACEMENT { length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>() };
                        GetWindowPlacement(hWnd, ref cur);
                        if (!RectNear(cur.rcNormalPosition, e.NormalRect, 2))
                        {
                            var wp = new WINDOWPLACEMENT
                            {
                                length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>(),
                                flags = e.WpFlags & 0x0001u, // 保留 WPF_RESTORETOMAXIMIZED，避免异步恢复标志干扰
                                showCmd = SW_SHOWMINNOACTIVE,
                                rcNormalPosition = e.NormalRect,
                            };
                            SetWindowPlacement(hWnd, ref wp);
                            changed = true;
                        }
                    }
                    if (changed) stats.Restored++; else stats.AlreadyOk++;
                    continue;
                }

                if (e.Zoomed)
                {
                    if (IsZoomed(hWnd) && IsOnExternal(hWnd)) { stats.AlreadyOk++; continue; }

                    // 先尝试用保存的还原矩形 + 最大化放置
                    var wp = new WINDOWPLACEMENT
                    {
                        length = (uint)Marshal.SizeOf<WINDOWPLACEMENT>(),
                        flags = e.WpFlags & 0x0001u,
                        showCmd = SW_SHOWMAXIMIZED,
                        rcNormalPosition = e.NormalRect,
                    };
                    bool placed = SetWindowPlacement(hWnd, ref wp);
                    Thread.Sleep(40);
                    if (IsZoomed(hWnd) && IsOnExternal(hWnd)) { stats.Restored++; continue; }

                    // 兜底：还原 -> 挪到外接屏工作区 -> 最大化
                    Logger.Warn($"最大化窗口恢复走兜底流程 [{index}/{snapshot.Windows.Count}] {e.ProcessName} \"{e.Title}\" placed={placed}");
                    ShowWindow(hWnd, SW_RESTORE);
                    Thread.Sleep(30);
                    RECT target = e.NormalRect.Width > 100 && e.NormalRect.Height > 80 ? e.NormalRect : e.WorkArea;
                    SetWindowPos(hWnd, IntPtr.Zero, target.Left, target.Top, target.Width, target.Height,
                        SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
                    Thread.Sleep(50);
                    ShowWindow(hWnd, SW_SHOWMAXIMIZED);
                    Thread.Sleep(60);
                    if (IsZoomed(hWnd) && IsOnExternal(hWnd)) stats.Restored++;
                    else
                    {
                        stats.Failed++;
                        Logger.Warn($"最大化窗口未能恢复到外接屏: {e.ProcessName} \"{e.Title}\" zoomed={IsZoomed(hWnd)} onExt={IsOnExternal(hWnd)}");
                    }
                    continue;
                }

                // 普通窗口
                if (IsIconic(hWnd)) { ShowWindow(hWnd, SW_RESTORE); Thread.Sleep(30); }
                if (IsZoomed(hWnd)) { ShowWindow(hWnd, SW_RESTORE); Thread.Sleep(30); }

                GetWindowRect(hWnd, out RECT curRect);
                if (RectNear(curRect, e.Rect, 2) && IsOnExternal(hWnd)) { stats.AlreadyOk++; continue; }

                bool ok = SetWindowPos(hWnd, IntPtr.Zero, e.Rect.Left, e.Rect.Top, Math.Max(1, e.Rect.Width), Math.Max(1, e.Rect.Height),
                    SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
                Thread.Sleep(20);
                GetWindowRect(hWnd, out RECT nowRect);
                if (ok && RectNear(nowRect, e.Rect, 3)) stats.Restored++;
                else
                {
                    stats.Failed++;
                    if (pass == 1)
                        Logger.Warn($"窗口位置未完全恢复: {e.ProcessName} \"{e.Title}\" want={e.Rect} got={nowRect} ok={ok}");
                }
            }
            catch (Exception ex)
            {
                stats.Failed++;
                Logger.Warn($"恢复窗口异常 {e.ProcessName}: {ex.Message}");
            }
        }

        if (pass == 1 && savedFg != IntPtr.Zero && IsWindow(savedFg) && IsWindowVisible(savedFg))
        {
            try { SetForegroundWindow(savedFg); } catch { }
        }

        if (finalPass)
        {
            // 删掉已处理的快照，避免下次错误复用
            DeleteSavedSnapshot();
        }
        return stats;
    }

    /// <summary>
    /// 切到“仅内置屏”后，Windows 默认会把外接屏上的窗口最小化（或让它们留在已消失的屏幕上）。
    /// 这里把这些窗口按逻辑尺寸等比搬到内置屏，保证人在笔记本前能立刻继续用；
    /// 外接屏回来后再由 Restore 放回原来的物理坐标和大小。
    /// </summary>
    public static int BringToInternal(AppConfig cfg, WindowSnapshot snapshot)
    {
        if (snapshot == null || snapshot.Windows.Count == 0) return 0;

        var topo = DisplaySystem.ScanTopology(cfg);
        var internalMon = topo.Monitors.FirstOrDefault(m => !m.IsExternal);
        if (internalMon == null || !internalMon.IsPrimary) return 0; // 只有内置屏成为主屏（停靠或仅内置屏）时才整理

        RECT intWork = internalMon.WorkArea.Width > 0 ? internalMon.WorkArea : internalMon.Bounds;
        RECT extWork = snapshot.ExternalWorkArea.Width > 0 ? snapshot.ExternalWorkArea : snapshot.ExternalBounds;
        uint intDpi = DisplaySystem.GetMonitorDpi(internalMon.GdiDevice);
        int workW = intWork.Width, workH = intWork.Height;
        if (workW <= 0 || workH <= 0) return 0;

        // 给 Windows/Explorer 足够时间完成它自己的最小化或移动，再收拾残局；
        // 实测 100-200ms 时窗口还没被最小化，检查会误判为“已经在内置屏上”。
        Thread.Sleep(450);

        var procCache = new Dictionary<int, (bool ok, long ticks)>();
        bool ValidProcess(int pid, long ticks)
        {
            if (procCache.TryGetValue(pid, out var v)) return v.ok && (ticks == 0 || v.ticks == ticks);
            bool ok = false; long t = 0;
            try
            {
                using var p = Process.GetProcessById(pid);
                if (!p.HasExited) { t = p.StartTime.ToUniversalTime().Ticks; ok = true; }
            }
            catch { ok = false; }
            procCache[pid] = (ok, t);
            return ok && (ticks == 0 || t == ticks);
        }

        bool IsOnInternal(IntPtr hwnd)
        {
            IntPtr hm = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (!GetMonitorInfo(hm, ref mi)) return false;
            return string.Equals(mi.szDevice, internalMon.GdiDevice, StringComparison.OrdinalIgnoreCase);
        }

        int moved = 0, checkedCount = 0, skippedOriginalMin = 0, skippedAlreadyInternal = 0;
        foreach (var e in snapshot.Windows)
        {
            if (e.Iconic) { skippedOriginalMin++; continue; } // 离开前本来就是最小化的，保持最小化
            IntPtr hWnd = new(e.Hwnd);
            if (e.Hwnd == 0 || !IsWindow(hWnd)) continue;
            GetWindowThreadProcessId(hWnd, out uint pid);
            if ((int)pid != e.Pid || !ValidProcess(e.Pid, e.ProcessStartTicks)) continue;
            if (!IsWindowVisible(hWnd)) continue;
            int cloaked = 0;
            try { if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out cloaked, sizeof(int)) == 0 && cloaked != 0) continue; }
            catch { }
            var clsSb = new StringBuilder(128);
            GetClassName(hWnd, clsSb, clsSb.Capacity);
            if (!string.IsNullOrEmpty(e.ClassName) && !string.Equals(clsSb.ToString(), e.ClassName, StringComparison.OrdinalIgnoreCase)) continue;

            checkedCount++;
            bool iconic = IsIconic(hWnd);
            bool zoomed = IsZoomed(hWnd);
            if (!iconic && IsOnInternal(hWnd))
            {
                // Windows 已经把它挪到内置屏且可见，不动它
                skippedAlreadyInternal++;
                continue;
            }

            uint savedDpi = e.Dpi >= 48 ? e.Dpi : 96;
            RECT src = e.Zoomed
                ? (e.NormalRect.Width > 100 && e.NormalRect.Height > 80 ? e.NormalRect : e.Rect)
                : e.Rect;
            RECT target = MapToInternal(src, extWork, intWork, savedDpi, intDpi);
            bool wantMax = e.Zoomed || zoomed;

            try
            {
                if (wantMax)
                {
                    if (IsIconic(hWnd) || IsZoomed(hWnd)) { ShowWindow(hWnd, SW_RESTORE); Thread.Sleep(30); }
                    SetWindowPos(hWnd, IntPtr.Zero, target.Left, target.Top, target.Width, target.Height,
                        SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
                    Thread.Sleep(40);
                    ShowWindow(hWnd, SW_SHOWMAXIMIZED);
                    Thread.Sleep(50);
                }
                else
                {
                    if (IsIconic(hWnd)) { ShowWindow(hWnd, SW_RESTORE); Thread.Sleep(30); }
                    if (IsZoomed(hWnd)) { ShowWindow(hWnd, SW_RESTORE); Thread.Sleep(30); }
                    SetWindowPos(hWnd, IntPtr.Zero, target.Left, target.Top, target.Width, target.Height,
                        SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
                    // 跨 DPI 移动时，Per-Monitor V2 程序会在 DPI 变化后自己把窗口放大/缩小一次，
                    // 导致我们设的尺寸被再乘一遍缩放比；等它处理完再校正一次即可。
                    Thread.Sleep(60);
                    GetWindowRect(hWnd, out RECT got);
                    if (!RectNear(got, target, 4))
                    {
                        SetWindowPos(hWnd, IntPtr.Zero, target.Left, target.Top, target.Width, target.Height,
                            SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
                        Thread.Sleep(40);
                        GetWindowRect(hWnd, out RECT got2);
                        if (!RectNear(got2, target, 4))
                            Logger.Info($"内置屏整理: 二次校正后仍有偏差 {e.ProcessName} \"{e.Title}\" want={target} got={got2}");
                        target = got2; // 日志里显示最终位置
                    }
                    else
                    {
                        target = got;
                    }
                }
                moved++;
                Logger.Info($"内置屏整理: {e.ProcessName} \"{e.Title}\" -> {target}{(wantMax ? " (最大化)" : "")}");
            }
            catch (Exception ex)
            {
                Logger.Warn($"内置屏整理异常 {e.ProcessName}: {ex.Message}");
            }
        }
        Logger.Info($"内置屏整理明细: 检查 {checkedCount} 个, 移动 {moved} 个, 已在内置屏 {skippedAlreadyInternal} 个, 原本最小化 {skippedOriginalMin} 个");
        return moved;
    }

    private static RECT MapToInternal(RECT src, RECT extWork, RECT intWork, uint savedDpi, uint intDpi)
    {
        double scale = (double)intDpi / Math.Max(48u, savedDpi);
        int workW = intWork.Width, workH = intWork.Height;
        int w = (int)Math.Round(src.Width * scale);
        int h = (int)Math.Round(src.Height * scale);
        w = Math.Clamp(w, Math.Min(240, workW), workW);
        h = Math.Clamp(h, Math.Min(160, workH), workH);
        int relX = (int)Math.Round((src.Left - extWork.Left) * scale);
        int relY = (int)Math.Round((src.Top - extWork.Top) * scale);
        relX = Math.Clamp(relX, 0, Math.Max(0, workW - w));
        relY = Math.Clamp(relY, 0, Math.Max(0, workH - h));
        return new RECT
        {
            Left = intWork.Left + relX,
            Top = intWork.Top + relY,
            Right = intWork.Left + relX + w,
            Bottom = intWork.Top + relY + h,
        };
    }

    private static bool RectNear(RECT a, RECT b, int tolerance)
    {
        return Math.Abs(a.Left - b.Left) <= tolerance && Math.Abs(a.Top - b.Top) <= tolerance &&
               Math.Abs(a.Right - b.Right) <= tolerance && Math.Abs(a.Bottom - b.Bottom) <= tolerance;
    }
}
