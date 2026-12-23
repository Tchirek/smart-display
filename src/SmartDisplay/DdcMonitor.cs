using System.Diagnostics;
using System.Runtime.InteropServices;
using static SmartDisplay.NativeMethods;

namespace SmartDisplay;

internal readonly struct DdcResult
{
    public bool Ok { get; init; }
    public uint Current { get; init; }
    public uint Max { get; init; }
    public int Error { get; init; }
    public long ElapsedMs { get; init; }
}

internal sealed class DdcMonitor : IDisposable
{
    private PHYSICAL_MONITOR[] _physicalMonitors;
    private bool _hasHandle;

    // 物理显示器句柄可能是 0，所以不能用 IntPtr.Zero 判断有效性。
    public bool HasHandle => _hasHandle && _physicalMonitors != null && _physicalMonitors.Length > 0;
    public string GdiDevice { get; private set; } = "";
    public string Description { get; private set; } = "";

    public bool TryOpen(string gdiDevice)
    {
        Close();
        if (string.IsNullOrEmpty(gdiDevice)) return false;

        IntPtr foundHMonitor = IntPtr.Zero;
        MonitorEnumProc cb = (IntPtr hMon, IntPtr hdc, ref RECT r, IntPtr data) =>
        {
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(hMon, ref mi) &&
                string.Equals(mi.szDevice, gdiDevice, StringComparison.OrdinalIgnoreCase))
            {
                foundHMonitor = hMon;
                return false;
            }
            return true;
        };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, cb, IntPtr.Zero);
        GC.KeepAlive(cb);

        if (foundHMonitor == IntPtr.Zero)
        {
            Logger.Warn($"DDC 打开失败：找不到活动显示器 {gdiDevice}");
            return false;
        }

        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(foundHMonitor, out uint count) || count == 0)
        {
            Logger.Warn($"DDC 打开失败：GetNumberOfPhysicalMonitorsFromHMONITOR err={Marshal.GetLastWin32Error()}");
            return false;
        }

        var pms = new PHYSICAL_MONITOR[count];
        if (!GetPhysicalMonitorsFromHMONITOR(foundHMonitor, count, pms))
        {
            Logger.Warn($"DDC 打开失败：GetPhysicalMonitorsFromHMONITOR err={Marshal.GetLastWin32Error()}");
            return false;
        }

        _physicalMonitors = pms;
        _hasHandle = true;
        GdiDevice = gdiDevice;
        Description = pms[0].szPhysicalMonitorDescription ?? "";
        Logger.Info($"DDC 句柄已打开: {gdiDevice} \"{Description}\" (handle={pms[0].hPhysicalMonitor})");
        return true;
    }

    public void Close()
    {
        if (_physicalMonitors != null)
        {
            try
            {
                if (!DestroyPhysicalMonitors((uint)_physicalMonitors.Length, _physicalMonitors))
                {
                    Logger.Warn($"DestroyPhysicalMonitors 失败 err={Marshal.GetLastWin32Error()}");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("DestroyPhysicalMonitors 异常: " + ex.Message);
            }
            _physicalMonitors = null;
        }
        _hasHandle = false;
        GdiDevice = "";
        Description = "";
    }

    public DdcResult GetVcp(byte code)
    {
        if (!HasHandle)
        {
            return new DdcResult { Ok = false, Error = -1, ElapsedMs = 0 };
        }
        var sw = Stopwatch.StartNew();
        bool ok = GetVCPFeatureAndVCPFeatureReply(_physicalMonitors[0].hPhysicalMonitor, code, out _, out uint cur, out uint max);
        int err = ok ? 0 : Marshal.GetLastWin32Error();
        sw.Stop();
        return new DdcResult { Ok = ok, Current = ok ? cur : 0, Max = ok ? max : 0, Error = err, ElapsedMs = sw.ElapsedMilliseconds };
    }

    /// <summary>
    /// 判断显示器当前是否在“本机输入源”且处于开机状态。
    /// 注意：不要求外接屏在 Windows 里处于活动拓扑；只要句柄还活着就可以读。
    /// </summary>
    public bool PollPresence(AppConfig cfg, out string reason)
    {
        if (!HasHandle)
        {
            reason = "无 DDC 句柄";
            return false;
        }

        // 1) 输入源 / DDC 连通性
        if (cfg.ExpectedInputSource > 0)
        {
            var input = GetVcp(0x60);
            if (!input.Ok)
            {
                reason = $"DDC 读取输入源失败 (err={input.Error}, {input.ElapsedMs}ms)";
                return false;
            }
            if (input.Current != (uint)cfg.ExpectedInputSource)
            {
                reason = $"输入源={input.Current}，期望={cfg.ExpectedInputSource}";
                return false;
            }
        }
        else
        {
            // 未配置输入源检查时，用亮度 VCP 0x10 作为 DDC 连通性探针
            var alive = GetVcp(0x10);
            if (!alive.Ok)
            {
                reason = $"DDC 连通性探测失败 (err={alive.Error}, {alive.ElapsedMs}ms)";
                return false;
            }
        }

        // 2) 电源模式
        if (cfg.CheckPowerMode)
        {
            var power = GetVcp(0xD6);
            if (!power.Ok)
            {
                reason = $"DDC 读取电源模式失败 (err={power.Error}, {power.ElapsedMs}ms)";
                return false;
            }
            if (power.Current != (uint)cfg.PowerOnValue)
            {
                reason = $"电源模式={power.Current}，期望={cfg.PowerOnValue}";
                return false;
            }
        }

        reason = "正常";
        return true;
    }

    public void Dispose() => Close();
}
