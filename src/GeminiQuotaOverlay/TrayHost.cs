using Drawing = System.Drawing;
using Drawing2D = System.Drawing.Drawing2D;
using Forms = System.Windows.Forms;

namespace GeminiQuotaOverlay;

internal sealed class TrayHost : IDisposable
{
    private const int MaxNotifyIconTextLength = 63;

    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ContextMenuStrip _menu;
    private readonly Forms.ToolStripMenuItem _statusItem;
    private readonly Forms.ToolStripMenuItem _toggleVisibleItem;
    private readonly Forms.ToolStripMenuItem _themeSystemItem;
    private readonly Forms.ToolStripMenuItem _themeLightItem;
    private readonly Forms.ToolStripMenuItem _themeDarkItem;
    private readonly Forms.ToolStripMenuItem _accentBlueItem;
    private readonly Forms.ToolStripMenuItem _accentSlateItem;
    private readonly Forms.ToolStripMenuItem _accentMintItem;
    private readonly Forms.ToolStripMenuItem _accentClassicItem;
    private readonly Forms.ToolStripMenuItem _anchorBottomLeftItem;
    private readonly Forms.ToolStripMenuItem _anchorTopLeftItem;
    private readonly Forms.ToolStripMenuItem _anchorTopRightItem;
    private readonly Forms.ToolStripMenuItem _notifyResetItem;
    private readonly Forms.ToolStripMenuItem _startupItem;
    private readonly Forms.ToolStripSeparator _updateSeparator;
    private readonly Forms.ToolStripMenuItem _updateItem;
    private readonly Drawing.Icon _trayIcon;
    private readonly IntPtr _iconHandle;
    private bool _disposed;

    public TrayHost(
        Action onMenuOpening,
        Action onDoubleClick,
        Action onManualRefresh,
        Action onTogglePillVisibility,
        Action<ThemePreference> onSelectTheme,
        Action<string> onSelectAccentPreset,
        Action<string> onSelectAnchorPreset,
        Action<bool> onToggleNotifyReset,
        Action onOpenLogin,
        Action onResetPosition,
        Action<bool> onToggleStartup,
        Action onOpenUpdateRelease,
        Action onExit)
    {
        (_trayIcon, _iconHandle) = CreateMinimalIcon();

        _menu = new Forms.ContextMenuStrip();
        _menu.Opening += (_, _) => onMenuOpening();

        _statusItem = new Forms.ToolStripMenuItem("哨兵待机中（等待 Gemini 启动）")
        {
            Enabled = false
        };

        var refreshItem = new Forms.ToolStripMenuItem("立即刷新额度");
        refreshItem.Click += (_, _) => onManualRefresh();

        _toggleVisibleItem = new Forms.ToolStripMenuItem("隐藏微胶囊 (Alt+Shift+Q)");
        _toggleVisibleItem.Click += (_, _) => onTogglePillVisibility();

        var themeRoot = new Forms.ToolStripMenuItem("外观主题");
        _themeSystemItem = new Forms.ToolStripMenuItem("跟随系统");
        _themeLightItem = new Forms.ToolStripMenuItem("浅色");
        _themeDarkItem = new Forms.ToolStripMenuItem("深色");
        _themeSystemItem.Click += (_, _) => onSelectTheme(ThemePreference.System);
        _themeLightItem.Click += (_, _) => onSelectTheme(ThemePreference.Light);
        _themeDarkItem.Click += (_, _) => onSelectTheme(ThemePreference.Dark);
        themeRoot.DropDownItems.Add(_themeSystemItem);
        themeRoot.DropDownItems.Add(_themeLightItem);
        themeRoot.DropDownItems.Add(_themeDarkItem);

        var accentRoot = new Forms.ToolStripMenuItem("胶囊配色");
        _accentBlueItem = new Forms.ToolStripMenuItem("Gemini 原生蓝");
        _accentSlateItem = new Forms.ToolStripMenuItem("柔雾石板灰");
        _accentMintItem = new Forms.ToolStripMenuItem("薄荷玉石绿");
        _accentClassicItem = new Forms.ToolStripMenuItem("经典高对比");
        _accentBlueItem.Click += (_, _) => onSelectAccentPreset(OverlayConfig.AccentBlue);
        _accentSlateItem.Click += (_, _) => onSelectAccentPreset(OverlayConfig.AccentSlate);
        _accentMintItem.Click += (_, _) => onSelectAccentPreset(OverlayConfig.AccentMint);
        _accentClassicItem.Click += (_, _) => onSelectAccentPreset(OverlayConfig.AccentClassic);
        accentRoot.DropDownItems.Add(_accentBlueItem);
        accentRoot.DropDownItems.Add(_accentSlateItem);
        accentRoot.DropDownItems.Add(_accentMintItem);
        accentRoot.DropDownItems.Add(_accentClassicItem);

        var anchorRoot = new Forms.ToolStripMenuItem("停靠位置");
        _anchorBottomLeftItem = new Forms.ToolStripMenuItem("左下（默认）");
        _anchorTopLeftItem = new Forms.ToolStripMenuItem("左上");
        _anchorTopRightItem = new Forms.ToolStripMenuItem("右上");
        _anchorBottomLeftItem.Click += (_, _) => onSelectAnchorPreset(OverlayConfig.AnchorBottomLeft);
        _anchorTopLeftItem.Click += (_, _) => onSelectAnchorPreset(OverlayConfig.AnchorTopLeft);
        _anchorTopRightItem.Click += (_, _) => onSelectAnchorPreset(OverlayConfig.AnchorTopRight);
        anchorRoot.DropDownItems.Add(_anchorBottomLeftItem);
        anchorRoot.DropDownItems.Add(_anchorTopLeftItem);
        anchorRoot.DropDownItems.Add(_anchorTopRightItem);

        _notifyResetItem = new Forms.ToolStripMenuItem("额度重置时通知")
        {
            CheckOnClick = false
        };
        _notifyResetItem.Click += (_, _) => onToggleNotifyReset(!_notifyResetItem.Checked);

        var loginItem = new Forms.ToolStripMenuItem("登录 / 重新登录 Google");
        loginItem.Click += (_, _) => onOpenLogin();

        var resetPosItem = new Forms.ToolStripMenuItem("重置默认位置");
        resetPosItem.Click += (_, _) => onResetPosition();

        _startupItem = new Forms.ToolStripMenuItem("开机静默守候（随 Gemini 启停）")
        {
            CheckOnClick = false
        };
        _startupItem.Click += (_, _) =>
        {
            var desired = !_startupItem.Checked;
            onToggleStartup(desired);
        };

        var exitItem = new Forms.ToolStripMenuItem("退出");
        exitItem.Click += (_, _) => onExit();

        _updateSeparator = new Forms.ToolStripSeparator
        {
            Visible = false
        };
        _updateItem = new Forms.ToolStripMenuItem("发现新版本")
        {
            Visible = false
        };
        _updateItem.Click += (_, _) => onOpenUpdateRelease();

        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add(refreshItem);
        _menu.Items.Add(_toggleVisibleItem);
        _menu.Items.Add(themeRoot);
        _menu.Items.Add(accentRoot);
        _menu.Items.Add(anchorRoot);
        _menu.Items.Add(_notifyResetItem);
        _menu.Items.Add(loginItem);
        _menu.Items.Add(resetPosItem);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add(_startupItem);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add(exitItem);
        _menu.Items.Add(_updateSeparator);
        _menu.Items.Add(_updateItem);

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _trayIcon,
            Text = TruncateTooltip("Gemini 额度 | 等待 Gemini 启动"),
            ContextMenuStrip = _menu,
            Visible = true
        };
        _notifyIcon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                onDoubleClick();
            }
        };
    }

    public void UpdateMenuState(
        string statusSummary,
        bool isHiddenByUser,
        ThemePreference themePreference,
        string accentPreset,
        string anchorPreset,
        bool notifyOnQuotaReset,
        bool isStartupEnabled,
        AvailableUpdateInfo? availableUpdate)
    {
        if (_disposed)
        {
            return;
        }

        var normalizedAccent = OverlayConfig.NormalizeAccentPreset(accentPreset);
        var normalizedAnchor = OverlayConfig.NormalizeAnchorPreset(anchorPreset);

        _statusItem.Text = statusSummary;
        _toggleVisibleItem.Text = isHiddenByUser ? "显示微胶囊 (Alt+Shift+Q)" : "隐藏微胶囊 (Alt+Shift+Q)";
        _themeSystemItem.Checked = themePreference == ThemePreference.System;
        _themeLightItem.Checked = themePreference == ThemePreference.Light;
        _themeDarkItem.Checked = themePreference == ThemePreference.Dark;
        _accentBlueItem.Checked = normalizedAccent == OverlayConfig.AccentBlue;
        _accentSlateItem.Checked = normalizedAccent == OverlayConfig.AccentSlate;
        _accentMintItem.Checked = normalizedAccent == OverlayConfig.AccentMint;
        _accentClassicItem.Checked = normalizedAccent == OverlayConfig.AccentClassic;
        _anchorBottomLeftItem.Checked = normalizedAnchor == OverlayConfig.AnchorBottomLeft;
        _anchorTopLeftItem.Checked = normalizedAnchor == OverlayConfig.AnchorTopLeft;
        _anchorTopRightItem.Checked = normalizedAnchor == OverlayConfig.AnchorTopRight;
        _notifyResetItem.Checked = notifyOnQuotaReset;
        _startupItem.Checked = isStartupEnabled;

        if (availableUpdate is not null)
        {
            _updateItem.Text = $"发现新版本 {availableUpdate.DisplayVersionTag}";
            _updateSeparator.Visible = true;
            _updateItem.Visible = true;
        }
        else
        {
            _updateSeparator.Visible = false;
            _updateItem.Visible = false;
        }
    }

    public void UpdateTooltip(string tooltipText)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            var safe = TruncateTooltip(tooltipText);
            if (!string.Equals(_notifyIcon.Text, safe, StringComparison.Ordinal))
            {
                _notifyIcon.Text = safe;
            }
        }
        catch
        {
            // 忽略托盘 Tooltip 更新异常，避免影响主流程
        }
    }

    public void ShowBalloonTip(
        string title,
        string text,
        int timeoutMs = 4000,
        Forms.ToolTipIcon icon = Forms.ToolTipIcon.Info)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _notifyIcon.ShowBalloonTip(timeoutMs, title, text, icon);
        }
        catch
        {
            // 忽略通知气泡异常
        }
    }

    internal static string TruncateTooltip(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "Gemini 额度";
        }

        var trimmed = text.Trim();
        if (trimmed.Length <= MaxNotifyIconTextLength)
        {
            return trimmed;
        }

        return trimmed[..(MaxNotifyIconTextLength - 1)] + "…";
    }

    private static (Drawing.Icon Icon, IntPtr Handle) CreateMinimalIcon()
    {
        // 按系统托盘小图标尺寸绘制且不低于 32×32，开启抗锯齿避免高分屏任务栏发虚
        var smallSize = Forms.SystemInformation.SmallIconSize;
        var iconSize = Math.Max(32, Math.Max(smallSize.Width, smallSize.Height));
        var s = iconSize / 16f;

        using var bmp = new Drawing.Bitmap(iconSize, iconSize);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.Clear(Drawing.Color.Transparent);
            g.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
            g.PixelOffsetMode = Drawing2D.PixelOffsetMode.HighQuality;

            using var bgBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(248, 244, 246, 249));
            using var borderPen = new Drawing.Pen(Drawing.Color.FromArgb(255, 168, 178, 192), Math.Max(1f, 0.85f * s));
            using var trackBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 226, 232, 240));
            using var barBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 43, 47, 54));

            var outerRect = new Drawing.RectangleF(1f * s, 2f * s, 14f * s, 12f * s);
            using var outerPath = CreateRoundedRectPath(outerRect, 2.5f * s);
            g.FillPath(bgBrush, outerPath);
            g.DrawPath(borderPen, outerPath);

            FillRoundedBar(g, trackBrush, 3f * s, 5f * s, 10f * s, 2f * s, 1f * s);
            FillRoundedBar(g, barBrush, 3f * s, 5f * s, 7f * s, 2f * s, 1f * s);

            FillRoundedBar(g, trackBrush, 3f * s, 9f * s, 10f * s, 2f * s, 1f * s);
            FillRoundedBar(g, barBrush, 3f * s, 9f * s, 10f * s, 2f * s, 1f * s);
        }

        var hIcon = bmp.GetHicon();
        var icon = Drawing.Icon.FromHandle(hIcon);
        return (icon, hIcon);
    }

    private static void FillRoundedBar(
        Drawing.Graphics g,
        Drawing.Brush brush,
        float x,
        float y,
        float width,
        float height,
        float radius)
    {
        using var path = CreateRoundedRectPath(new Drawing.RectangleF(x, y, width, height), radius);
        g.FillPath(brush, path);
    }

    private static Drawing2D.GraphicsPath CreateRoundedRectPath(Drawing.RectangleF rect, float radius)
    {
        var path = new Drawing2D.GraphicsPath();
        var diameter = Math.Min(radius * 2f, Math.Min(rect.Width, rect.Height));
        if (diameter <= 0.1f)
        {
            path.AddRectangle(rect);
            return path;
        }

        var arc = new Drawing.RectangleF(rect.Location, new Drawing.SizeF(diameter, diameter));
        path.AddArc(arc, 180, 90);
        arc.X = rect.Right - diameter;
        path.AddArc(arc, 270, 90);
        arc.Y = rect.Bottom - diameter;
        path.AddArc(arc, 0, 90);
        arc.X = rect.Left;
        path.AddArc(arc, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _trayIcon.Dispose();

        if (_iconHandle != IntPtr.Zero)
        {
            NativeMethods.DestroyIcon(_iconHandle);
        }
    }
}
