using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;
using static SmartDisplay.NativeMethods;

namespace SmartDisplay;

internal sealed class BlackoutForm : Form
{
    public string GdiDevice;
    public bool AllowClose;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public RECT LastBounds { get; private set; }

    public BlackoutForm(string gdiDevice)
    {
        GdiDevice = gdiDevice;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(0, 0);
        Size = new Size(1, 1);
        MinimumSize = Size.Empty;
        MaximumSize = Size.Empty;
        BackColor = Color.Black;
        ForeColor = Color.Black;
        Text = "SmartDisplay Blank";
        TopMost = true;
        ControlBox = false;
        MinimizeBox = false;
        MaximizeBox = false;
        Cursor = Cursors.Default;
        DoubleBuffered = true;
        SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= (int)(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST);
            // 完全无边框的弹出式窗口
            cp.Style = unchecked((int)0x80000000) | 0x10000000 | 0x04000000; // WS_POPUP | WS_VISIBLE | WS_CLIPSIBLINGS
            return cp;
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.Clear(Color.Black);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Color.Black);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_SETCURSOR)
        {
            SetCursor(IntPtr.Zero);
            m.Result = (IntPtr)1;
            return;
        }
        if (m.Msg == WM_MOUSEACTIVATE)
        {
            m.Result = (IntPtr)MA_NOACTIVATE;
            return;
        }
        if (m.Msg == WM_NCHITTEST)
        {
            m.Result = (IntPtr)HTCLIENT;
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            return;
        }
        base.OnFormClosing(e);
    }

    public void ShowOn(RECT bounds)
    {
        if (!Visible)
        {
            try { Show(); } catch { }
        }
        if (IsHandleCreated)
        {
            SetWindowPos(Handle, HWND_TOPMOST, bounds.Left, bounds.Top, bounds.Width, bounds.Height,
                SWP_NOACTIVATE | SWP_SHOWWINDOW);
            LastBounds = bounds;
        }
    }

    public void HideOverlay()
    {
        if (IsHandleCreated)
        {
            ShowWindow(Handle, SW_HIDE);
        }
    }

    public void BringToFrontTopmost()
    {
        if (IsHandleCreated)
        {
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }
    }

    public void DisposeSafely()
    {
        AllowClose = true;
        try { HideOverlay(); } catch { }
        try { Close(); Dispose(); } catch { }
    }
}

internal sealed class OverlayManager : IDisposable
{
    private List<BlackoutForm> _forms = new();
    private readonly System.Windows.Forms.Timer _timer;
    private bool _active;
    private bool _disposed;
    private bool _refreshing;
    private bool _refreshPending;

    public bool IsActive => _active;

    public OverlayManager()
    {
        _timer = new System.Windows.Forms.Timer { Interval = 400 };
        _timer.Tick += (s, e) =>
        {
            try { Enforce(); }
            catch (Exception ex) { Logger.Warn("黑屏遮罩定时检查异常: " + ex.Message); }
        };
    }

    public void Toggle() => SetActive(!_active);

    public void SetActive(bool active)
    {
        if (_disposed) return;
        if (_active == active)
        {
            if (active) RefreshLayout();
            return;
        }
        _active = active;
        if (active)
        {
            Logger.Info("隐私黑屏：开启");
            RefreshLayout();
            _timer.Start();
            Enforce();
        }
        else
        {
            Logger.Info("隐私黑屏：关闭");
            _timer.Stop();
            foreach (var f in _forms.ToList()) f.HideOverlay();
        }
    }

    /// <summary>
    /// 显示器拓扑变化时调用；黑屏状态下重新铺满所有活动屏幕。
    /// 重排期间 WinForms 可能处理窗口消息并重入，这里用 _refreshing/_refreshPending 防止集合被重入修改。
    /// </summary>
    public void RefreshLayout()
    {
        if (_disposed) return;
        if (!_active) return;
        if (_refreshing) { _refreshPending = true; return; }

        _refreshing = true;
        try
        {
            do
            {
                _refreshPending = false;
                if (_disposed || !_active) return;

                var monitors = DisplaySystem.GetActiveMonitorRects();
                Logger.Info("黑屏遮罩重排: " + string.Join("; ", monitors.Select(m => $"{m.GdiDevice}@{m.Bounds}")));

                var oldForms = new List<BlackoutForm>(_forms);
                var newForms = new List<BlackoutForm>();
                _forms = newForms;

                foreach (var f in oldForms) f.DisposeSafely();

                foreach (var (gdi, bounds) in monitors)
                {
                    var form = new BlackoutForm(gdi);
                    _forms.Add(form);
                    form.ShowOn(bounds);
                }
            } while (_refreshPending && !_disposed);
        }
        finally
        {
            _refreshing = false;
        }
        SetCursor(IntPtr.Zero);
    }

    private void Enforce()
    {
        if (!_active || _refreshing) return;
        // 如果活动屏幕数量与遮罩数量不一致（例如显示变化事件漏掉），重建
        var monitors = DisplaySystem.GetActiveMonitorRects();
        if (monitors.Count != _forms.Count || !monitors.Select(m => m.GdiDevice).OrderBy(x => x).SequenceEqual(_forms.Select(f => f.GdiDevice).OrderBy(x => x)))
        {
            RefreshLayout();
            return;
        }
        // 位置变化也同步
        for (int i = 0; i < _forms.Count; i++)
        {
            var bounds = monitors[i].Bounds;
            if (_forms[i].LastBounds.Left != bounds.Left || _forms[i].LastBounds.Top != bounds.Top ||
                _forms[i].LastBounds.Right != bounds.Right || _forms[i].LastBounds.Bottom != bounds.Bottom)
            {
                _forms[i].ShowOn(bounds);
            }
            else
            {
                _forms[i].BringToFrontTopmost();
            }
        }
        SetCursor(IntPtr.Zero);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _timer.Dispose();
        foreach (var f in _forms) f.DisposeSafely();
        _forms.Clear();
        _active = false;
    }
}
