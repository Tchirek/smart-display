using System.Windows.Forms;
using static SmartDisplay.NativeMethods;

namespace SmartDisplay;

/// <summary>
/// 隐藏的顶层窗口：接收热键、显示变化、休眠恢复和来自 CLI 的广播命令。
/// 必须是顶层窗口（不能是 HWND_MESSAGE），否则收不到 WM_DISPLAYCHANGE 广播。
/// </summary>
internal sealed class SystemMessageWindow : NativeWindow
{
    public const int CmdToggleBlackout = 1;
    public const int CmdManualToggle = 2;
    public const int CmdForceInternal = 3;
    public const int CmdForceExtended = 4;
    public const int CmdResumeAuto = 5;
    public const int CmdAutoOn = 6;
    public const int CmdAutoOff = 7;
    public const int CmdRescan = 8;
    public const int CmdReloadConfig = 9;

    private readonly uint _broadcastMessage;

    public event Action<int> HotkeyPressed;
    public event Action DisplayChanged;
    public event Action Resumed;
    public event Action<int> BroadcastCommandReceived;

    public uint BroadcastMessageId => _broadcastMessage;

    public SystemMessageWindow()
    {
        _broadcastMessage = RegisterWindowMessage(AppPaths.BroadcastMessageName);
        var cp = new CreateParams
        {
            Caption = "SmartDisplay.MessageWindow",
            X = 0, Y = 0, Width = 0, Height = 0,
            Style = 0, // 不可见、无边框的顶层窗口
            ExStyle = (int)WS_EX_TOOLWINDOW,
            Parent = IntPtr.Zero,
        };
        CreateHandle(cp);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY)
        {
            HotkeyPressed?.Invoke((int)m.WParam);
            return;
        }
        if (m.Msg == WM_DISPLAYCHANGE)
        {
            DisplayChanged?.Invoke();
            base.WndProc(ref m);
            return;
        }
        if (m.Msg == WM_POWERBROADCAST)
        {
            int evt = (int)m.WParam;
            if (evt == PBT_APMRESUMEAUTOMATIC || evt == PBT_APMRESUMESUSPEND)
            {
                Resumed?.Invoke();
            }
            base.WndProc(ref m);
            return;
        }
        if (_broadcastMessage != 0 && (uint)m.Msg == _broadcastMessage)
        {
            BroadcastCommandReceived?.Invoke((int)m.WParam);
            return;
        }
        base.WndProc(ref m);
    }

    public void Destroy()
    {
        try { if (Handle != IntPtr.Zero) DestroyHandle(); } catch { }
    }
}
