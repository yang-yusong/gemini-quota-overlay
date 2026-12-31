using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace OverlayProbe;

internal sealed class TrayHost : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ContextMenuStrip _menu;
    private readonly Forms.ToolStripMenuItem _statusItem;
    private readonly Drawing.Icon _trayIcon;
    private readonly IntPtr _iconHandle;
    private bool _disposed;

    public TrayHost(Action onResetPosition, Action onExit)
    {
        (_trayIcon, _iconHandle) = CreateMinimalIcon();

        _menu = new Forms.ContextMenuStrip();

        _statusItem = new Forms.ToolStripMenuItem("等待 Gemini 客户端启动...")
        {
            Enabled = false
        };

        var resetItem = new Forms.ToolStripMenuItem("重置默认位置");
        resetItem.Click += (_, _) => onResetPosition();

        var exitItem = new Forms.ToolStripMenuItem("退出 OverlayProbe");
        exitItem.Click += (_, _) => onExit();

        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add(resetItem);
        _menu.Items.Add(exitItem);

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _trayIcon,
            Text = "OverlayProbe - Gemini 额度悬浮验证",
            ContextMenuStrip = _menu,
            Visible = true
        };
    }

    public void UpdateAttachmentStatus(bool attached)
    {
        if (_disposed)
        {
            return;
        }

        _statusItem.Text = attached ? "已附着 Gemini 主窗口" : "等待 Gemini 客户端启动...";
    }

    private static (Drawing.Icon Icon, IntPtr Handle) CreateMinimalIcon()
    {
        using var bmp = new Drawing.Bitmap(16, 16);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.Clear(Drawing.Color.Transparent);

            using var bgBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(245, 247, 248, 250));
            using var borderPen = new Drawing.Pen(Drawing.Color.FromArgb(255, 190, 196, 204), 1f);
            using var trackBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 227, 230, 235));
            using var barBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 31, 31, 31));

            g.FillRectangle(bgBrush, 1, 2, 14, 12);
            g.DrawRectangle(borderPen, 1, 2, 13, 11);

            // 两行极简进度条示意
            g.FillRectangle(trackBrush, 3, 5, 10, 2);
            g.FillRectangle(barBrush, 3, 5, 7, 2);

            g.FillRectangle(trackBrush, 3, 9, 10, 2);
            g.FillRectangle(barBrush, 3, 9, 10, 2);
        }

        var hIcon = bmp.GetHicon();
        var icon = Drawing.Icon.FromHandle(hIcon);
        return (icon, hIcon);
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
