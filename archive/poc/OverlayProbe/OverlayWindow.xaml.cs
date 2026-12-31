using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace OverlayProbe;

public partial class OverlayWindow : Window
{
    private readonly OverlayConfig _config;
    private readonly Action<bool> _onAttachmentChanged;
    private readonly Action _onExitRequested;

    private readonly NativeMethods.WinEventDelegate _winEventProc;
    private readonly List<IntPtr> _winEventHooks = new();
    private readonly DispatcherTimer _rebindTimer;

    private IntPtr _overlayHwnd;
    private IntPtr _targetHwnd;
    private bool _isAttachedReported;
    private bool _isOverlayVisible;
    private bool _isContextMenuOpen;

    private bool _isDragging;
    private NativeMethods.POINT _dragStartCursorPx;
    private double _dragStartOffsetXDip;
    private double _dragStartOffsetYDip;
    private double _dragScale = 1.0;

    public OverlayWindow(
        OverlayConfig config,
        Action<bool> onAttachmentChanged,
        Action onExitRequested)
    {
        _config = config;
        _onAttachmentChanged = onAttachmentChanged;
        _onExitRequested = onExitRequested;

        InitializeComponent();

        _winEventProc = OnWinEvent;
        _rebindTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(600)
        };
        _rebindTimer.Tick += (_, _) => RebindAndSync();

        SourceInitialized += OverlayWindow_SourceInitialized;
        Loaded += OverlayWindow_Loaded;
        Closed += OverlayWindow_Closed;
    }

    private void OverlayWindow_SourceInitialized(object? sender, EventArgs e)
    {
        var helper = new WindowInteropHelper(this);
        _overlayHwnd = helper.Handle;

        // 设置工具窗与永不激活扩展样式（不加 WS_EX_TRANSPARENT 以保留 Alt 拖动与右键菜单）
        var exStyle = NativeMethods.GetWindowLongPtr(_overlayHwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
        NativeMethods.SetWindowLongPtr(_overlayHwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));

        if (HwndSource.FromHwnd(_overlayHwnd) is HwndSource source)
        {
            source.AddHook(WndProc);
        }
    }

    private void OverlayWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // 首次布局完成后立即强制隐藏，避免出现在屏幕外初始坐标
        HideOverlayNative(force: true);
        InstallWinEventHooks();
        _rebindTimer.Start();
        RebindAndSync();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        SyncOverlayVisibilityAndPosition();
    }

    private void OverlayWindow_Closed(object? sender, EventArgs e)
    {
        _rebindTimer.Stop();
        UninstallWinEventHooks();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_MOUSEACTIVATE)
        {
            // 阻止鼠标点击或 Alt 拖动抢占官方 Gemini 窗口输入焦点
            handled = true;
            return new IntPtr(NativeMethods.MA_NOACTIVATE);
        }

        return IntPtr.Zero;
    }

    private void InstallWinEventHooks()
    {
        const uint flags = NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS;

        AddHook(NativeMethods.EVENT_SYSTEM_FOREGROUND, NativeMethods.EVENT_SYSTEM_FOREGROUND, flags);
        AddHook(NativeMethods.EVENT_SYSTEM_MOVESIZESTART, NativeMethods.EVENT_SYSTEM_MOVESIZEEND, flags);
        AddHook(NativeMethods.EVENT_SYSTEM_MINIMIZESTART, NativeMethods.EVENT_SYSTEM_MINIMIZEEND, flags);
        AddHook(NativeMethods.EVENT_OBJECT_DESTROY, NativeMethods.EVENT_OBJECT_HIDE, flags);
        AddHook(NativeMethods.EVENT_OBJECT_LOCATIONCHANGE, NativeMethods.EVENT_OBJECT_LOCATIONCHANGE, flags);
    }

    private void AddHook(uint eventMin, uint eventMax, uint flags)
    {
        var hook = NativeMethods.SetWinEventHook(
            eventMin,
            eventMax,
            IntPtr.Zero,
            _winEventProc,
            0,
            0,
            flags);

        if (hook != IntPtr.Zero)
        {
            _winEventHooks.Add(hook);
        }
    }

    private void UninstallWinEventHooks()
    {
        foreach (var hook in _winEventHooks)
        {
            NativeMethods.UnhookWinEvent(hook);
        }

        _winEventHooks.Clear();
    }

    private void OnWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (_overlayHwnd == IntPtr.Zero)
        {
            return;
        }

        if (eventType == NativeMethods.EVENT_SYSTEM_FOREGROUND)
        {
            // 若切换到了新的 Gemini 主窗口，及时重绑定；切到其他应用则立即隐藏
            if (hwnd != _targetHwnd && GeminiWindowLocator.IsValidTargetWindow(hwnd) &&
                GeminiWindowLocator.IsTargetDisplayable(hwnd, out _))
            {
                SetTargetWindow(hwnd);
            }

            SyncOverlayVisibilityAndPosition();
            return;
        }

        // 其余对象/移动/最小化事件仅关注窗口本体
        if (idObject != NativeMethods.OBJID_WINDOW || idChild != NativeMethods.CHILDID_SELF)
        {
            return;
        }

        if (eventType == NativeMethods.EVENT_OBJECT_DESTROY)
        {
            if (hwnd == _targetHwnd)
            {
                SetTargetWindow(IntPtr.Zero);
                HideOverlayNative();
            }
            return;
        }

        if (eventType == NativeMethods.EVENT_OBJECT_SHOW && _targetHwnd == IntPtr.Zero)
        {
            if (GeminiWindowLocator.IsValidTargetWindow(hwnd) &&
                GeminiWindowLocator.IsTargetDisplayable(hwnd, out _))
            {
                SetTargetWindow(hwnd);
                SyncOverlayVisibilityAndPosition();
            }
            return;
        }

        if (hwnd != _targetHwnd)
        {
            return;
        }

        if (eventType is NativeMethods.EVENT_SYSTEM_MINIMIZESTART or NativeMethods.EVENT_OBJECT_HIDE)
        {
            HideOverlayNative();
            return;
        }

        SyncOverlayVisibilityAndPosition();
    }

    private void RebindAndSync()
    {
        if (_targetHwnd == IntPtr.Zero || !GeminiWindowLocator.IsValidTargetWindow(_targetHwnd))
        {
            var found = GeminiWindowLocator.FindMainWindow();
            SetTargetWindow(found);
        }
        else if (!GeminiWindowLocator.IsTargetDisplayable(_targetHwnd, out _))
        {
            // 原窗口被最小化/隐藏时，检测是否有新的可见 Gemini 主窗口重建
            var candidate = GeminiWindowLocator.FindMainWindow();
            if (candidate != IntPtr.Zero && candidate != _targetHwnd)
            {
                SetTargetWindow(candidate);
            }
        }

        SyncOverlayVisibilityAndPosition();
    }

    private void SetTargetWindow(IntPtr hwnd)
    {
        _targetHwnd = hwnd;
        var attached = _targetHwnd != IntPtr.Zero;
        if (attached != _isAttachedReported)
        {
            _isAttachedReported = attached;
            _onAttachmentChanged(attached);
        }
    }

    public void ResetToDefaultPosition()
    {
        _config.ResetToDefault();
        _config.Save();
        SyncOverlayVisibilityAndPosition();
    }

    private void SyncOverlayVisibilityAndPosition()
    {
        if (_overlayHwnd == IntPtr.Zero)
        {
            return;
        }

        if (!GeminiWindowLocator.IsTargetDisplayable(_targetHwnd, out var targetBounds))
        {
            HideOverlayNative();
            return;
        }

        var foreground = NativeMethods.GetForegroundWindow();
        var allowInteractiveException = _isDragging || _isContextMenuOpen;
        var shouldShow = foreground == _targetHwnd || allowInteractiveException;

        if (!shouldShow)
        {
            HideOverlayNative();
            return;
        }

        ApplyOverlayPosition(targetBounds);
        ShowOverlayNative();
    }

    private void ApplyOverlayPosition(NativeMethods.RECT targetBounds)
    {
        var scale = GetTargetScale(_targetHwnd);
        var (overlayWidthPx, overlayHeightPx) = GetOverlayPhysicalSize(scale);

        var maxOffsetXDip = Math.Max(0.0, (targetBounds.Width - overlayWidthPx) / scale);
        var maxOffsetYDip = Math.Max(0.0, (targetBounds.Height - overlayHeightPx) / scale);

        var clampedX = Math.Clamp(_config.OffsetXFromLeftDip, 0.0, maxOffsetXDip);
        var clampedY = Math.Clamp(_config.OffsetYFromBottomDip, 0.0, maxOffsetYDip);

        var x = targetBounds.Left + (int)Math.Round(clampedX * scale);
        var y = targetBounds.Bottom - (int)Math.Round(clampedY * scale) - overlayHeightPx;

        x = Math.Clamp(x, targetBounds.Left, Math.Max(targetBounds.Left, targetBounds.Right - overlayWidthPx));
        y = Math.Clamp(y, targetBounds.Top, Math.Max(targetBounds.Top, targetBounds.Bottom - overlayHeightPx));

        NativeMethods.SetWindowPos(
            _overlayHwnd,
            NativeMethods.HWND_TOPMOST,
            x,
            y,
            0,
            0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    private (int WidthPx, int HeightPx) GetOverlayPhysicalSize(double fallbackScale)
    {
        if (_overlayHwnd != IntPtr.Zero &&
            NativeMethods.GetWindowRect(_overlayHwnd, out var rect) &&
            rect.Width > 0 &&
            rect.Height > 0)
        {
            return (rect.Width, rect.Height);
        }

        var dipW = ActualWidth > 0 ? ActualWidth : PillRoot.Width;
        var dipH = ActualHeight > 0 ? ActualHeight : PillRoot.Height;
        return (
            Math.Max(1, (int)Math.Round(dipW * fallbackScale)),
            Math.Max(1, (int)Math.Round(dipH * fallbackScale)));
    }

    private static double GetTargetScale(IntPtr targetHwnd)
    {
        var dpi = targetHwnd != IntPtr.Zero ? NativeMethods.GetDpiForWindow(targetHwnd) : 96u;
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    private void ShowOverlayNative()
    {
        if (_overlayHwnd == IntPtr.Zero || _isOverlayVisible)
        {
            return;
        }

        NativeMethods.ShowWindow(_overlayHwnd, NativeMethods.SW_SHOWNOACTIVATE);
        _isOverlayVisible = true;
    }

    private void HideOverlayNative(bool force = false)
    {
        if (_overlayHwnd == IntPtr.Zero || (!force && !_isOverlayVisible))
        {
            return;
        }

        NativeMethods.ShowWindow(_overlayHwnd, NativeMethods.SW_HIDE);
        _isOverlayVisible = false;
    }

    private void PillRoot_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Alt) != ModifierKeys.Alt)
        {
            return;
        }

        if (!GeminiWindowLocator.IsTargetDisplayable(_targetHwnd, out _))
        {
            return;
        }

        if (!NativeMethods.GetCursorPos(out var cursorPx))
        {
            return;
        }

        _isDragging = true;
        _dragStartCursorPx = cursorPx;
        _dragStartOffsetXDip = _config.OffsetXFromLeftDip;
        _dragStartOffsetYDip = _config.OffsetYFromBottomDip;
        _dragScale = GetTargetScale(_targetHwnd);

        PillRoot.CaptureMouse();
        e.Handled = true;
    }

    private void PillRoot_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDragging)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            FinishDragAndSave();
            return;
        }

        if (!GeminiWindowLocator.IsTargetDisplayable(_targetHwnd, out var targetBounds))
        {
            FinishDragAndSave();
            return;
        }

        if (!NativeMethods.GetCursorPos(out var currentCursorPx))
        {
            return;
        }

        var dxPx = currentCursorPx.X - _dragStartCursorPx.X;
        var dyPx = currentCursorPx.Y - _dragStartCursorPx.Y;

        var rawX = _dragStartOffsetXDip + (dxPx / _dragScale);
        // 锚点在可见左下角：鼠标向下移动 (dyPx > 0) 表示距底边缘更近
        var rawY = _dragStartOffsetYDip - (dyPx / _dragScale);

        var (overlayWidthPx, overlayHeightPx) = GetOverlayPhysicalSize(_dragScale);
        var maxOffsetXDip = Math.Max(0.0, (targetBounds.Width - overlayWidthPx) / _dragScale);
        var maxOffsetYDip = Math.Max(0.0, (targetBounds.Height - overlayHeightPx) / _dragScale);

        _config.OffsetXFromLeftDip = Math.Clamp(rawX, 0.0, maxOffsetXDip);
        _config.OffsetYFromBottomDip = Math.Clamp(rawY, 0.0, maxOffsetYDip);

        ApplyOverlayPosition(targetBounds);
        e.Handled = true;
    }

    private void PillRoot_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging)
        {
            return;
        }

        FinishDragAndSave();
        e.Handled = true;
    }

    private void PillRoot_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_isDragging)
        {
            FinishDragAndSave();
        }
    }

    private void FinishDragAndSave()
    {
        if (!_isDragging)
        {
            return;
        }

        _isDragging = false;
        if (PillRoot.IsMouseCaptured)
        {
            PillRoot.ReleaseMouseCapture();
        }

        _config.Save();
        SyncOverlayVisibilityAndPosition();
    }

    private void PillContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        _isContextMenuOpen = true;
    }

    private void PillContextMenu_Closed(object sender, RoutedEventArgs e)
    {
        _isContextMenuOpen = false;
        SyncOverlayVisibilityAndPosition();
    }

    private void MenuResetPosition_Click(object sender, RoutedEventArgs e)
    {
        ResetToDefaultPosition();
    }

    private void MenuExit_Click(object sender, RoutedEventArgs e)
    {
        _onExitRequested();
    }
}
