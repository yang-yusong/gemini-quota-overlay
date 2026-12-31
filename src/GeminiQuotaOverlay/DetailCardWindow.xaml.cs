using System.Globalization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace GeminiQuotaOverlay;

public partial class DetailCardWindow : Window
{
    public const double ShadowMarginDip = 10.0;
    public const double GapAbovePillDip = 8.0;
    private const double EnvelopeWidthDip = 252.0;
    private const double EnvelopeHeightDip = 310.0;
    private const double MaxVisualCardHeightDip = 265.0;

    private static readonly Duration FadeDuration = new(TimeSpan.FromMilliseconds(100));
    private static readonly Duration BannerExpandDuration = new(TimeSpan.FromMilliseconds(180));
    private static readonly Duration BannerCollapseDuration = new(TimeSpan.FromMilliseconds(150));
    private static readonly Duration RefreshSpinDuration = new(TimeSpan.FromMilliseconds(900));

    private readonly Func<(bool Started, string? Feedback)> _onManualRefresh;
    private readonly DispatcherTimer _countdownTimer;
    private readonly DispatcherTimer _transientMessageTimer;

    private IntPtr _hwnd;
    private bool _isCardVisible;
    private bool _isFadingOut;
    private int _animGeneration;
    private int _bannerAnimGeneration;
    private bool _isBannerTargetExpanded;
    private double _lastMeasuredBannerHeight;
    private int _spinGeneration;
    private bool _isRefreshSpinning;
    private bool _isRefreshButtonHovered;
    private bool _lastReportedRefreshing;
    private int _lastWinX = int.MinValue;
    private int _lastWinY = int.MinValue;
    private NativeMethods.RECT _lastPillRectPx;
    private double _lastTargetScale = 1.0;
    private bool _hasLastAnchor;
    private bool _isPositioning;
    private bool _dpiChangedDuringPosition;
    private ThemePalette _palette = ThemePalette.Light;
    private QuotaSnapshot _snapshot = QuotaSnapshot.Initial;
    private bool _isCurrentBannerRefreshStyle;
    private string? _transientMessage;
    private DateTimeOffset? _transientMessageUntilUtc;

    public event Action? CardFullyHidden;

    public event Action<bool>? RefreshingStateChanged;

    public bool IsCardVisible => _isCardVisible;

    public bool IsFadingOut => _isFadingOut;

    public bool IsRefreshing => _snapshot.Status is QuotaStateStatus.Loading or QuotaStateStatus.Refreshing;

    public DetailCardWindow(Func<(bool Started, string? Feedback)> onManualRefresh)
    {
        _onManualRefresh = onManualRefresh;
        InitializeComponent();

        _countdownTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(30)
        };
        _countdownTimer.Tick += (_, _) => RefreshDynamicTexts();

        _transientMessageTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(2500)
        };
        _transientMessageTimer.Tick += (_, _) =>
        {
            _transientMessageTimer.Stop();
            _transientMessage = null;
            _transientMessageUntilUtc = null;
            RefreshDynamicTexts();
        };

        SourceInitialized += DetailCardWindow_SourceInitialized;
        Loaded += DetailCardWindow_Loaded;
        Closed += (_, _) =>
        {
            _countdownTimer.Stop();
            _transientMessageTimer.Stop();
        };
    }

    private void DetailCardWindow_SourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;

        var exStyle = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));

        if (HwndSource.FromHwnd(_hwnd) is HwndSource source)
        {
            source.AddHook(WndProc);
        }
    }

    private void DetailCardWindow_Loaded(object sender, RoutedEventArgs e)
    {
        HideCardNative(force: true);
        ApplyTheme(_palette);
        UpdateSnapshot(_snapshot);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);

        if (_isPositioning)
        {
            _dpiChangedDuringPosition = true;
            return;
        }

        if (_isCardVisible && _hasLastAnchor)
        {
            var effectiveScale = newDpi.DpiScaleX > 0 ? newDpi.DpiScaleX : _lastTargetScale;
            _lastWinX = int.MinValue;
            _lastWinY = int.MinValue;
            PositionAndShowAbove(_lastPillRectPx, effectiveScale);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_MOUSEACTIVATE)
        {
            handled = true;
            return new IntPtr(NativeMethods.MA_NOACTIVATE);
        }

        return IntPtr.Zero;
    }

    public void ApplyTheme(ThemePalette palette)
    {
        _palette = palette;

        CardBorder.Background = palette.CardBackground;
        CardBorder.BorderBrush = palette.OuterBorder;
        TopHighlightBar.Background = palette.TopHighlight;
        CardShadow.Color = palette.ShadowColor;

        TxtTitle.Foreground = palette.ValueForeground;

        ApplyBannerPalette();
        UpdateRefreshButtonVisual();

        Txt5hLabel.Foreground = palette.LabelForeground;
        Txt5hValue.Foreground = palette.ValueForeground;
        Badge5hExtraUsage.Background = palette.RefreshBannerBackground;
        Txt5hExtraUsage.Foreground = palette.RefreshBannerForeground;
        Track5h.Background = palette.TrackBackground;
        Txt5hResetAt.Foreground = palette.MutedForeground;
        Txt5hCountdown.Foreground = palette.MutedForeground;

        Txt7dLabel.Foreground = palette.LabelForeground;
        Txt7dValue.Foreground = palette.ValueForeground;
        Badge7dExtraUsage.Background = palette.RefreshBannerBackground;
        Txt7dExtraUsage.Foreground = palette.RefreshBannerForeground;
        Track7d.Background = palette.TrackBackground;
        Txt7dResetAt.Foreground = palette.MutedForeground;
        Txt7dCountdown.Foreground = palette.MutedForeground;

        FooterDivider.Background = palette.DividerBrush;
        TxtUpdatedAt.Foreground = palette.MutedForeground;
        TxtDragHint.Foreground = palette.MutedForeground;

        UpdatePoolVisuals();
    }

    public void UpdateSnapshot(QuotaSnapshot snapshot)
    {
        var wasRefreshing = IsRefreshing;
        _snapshot = snapshot;
        if (snapshot.Status == QuotaStateStatus.Ready &&
            _transientMessage is not null &&
            _transientMessage.Contains("正在刷新", StringComparison.Ordinal))
        {
            _transientMessage = null;
            _transientMessageUntilUtc = null;
        }

        UpdatePoolVisuals();
        RefreshDynamicTexts();
        UpdateRefreshSpinAnimation();

        var isRefreshingNow = IsRefreshing;
        if (wasRefreshing != isRefreshingNow || _lastReportedRefreshing != isRefreshingNow)
        {
            _lastReportedRefreshing = isRefreshingNow;
            RefreshingStateChanged?.Invoke(isRefreshingNow);
        }
    }

    private void UpdatePoolVisuals()
    {
        // 5 小时额度
        if (_snapshot.FiveHourly is QuotaPoolSnapshot p5)
        {
            var pct = Math.Clamp(p5.RemainingRatio * 100.0, 0.0, 100.0);
            Txt5hValue.Text = FormatCardPercent(pct);
            Col5hFill.Width = new GridLength(pct, GridUnitType.Star);
            Col5hEmpty.Width = new GridLength(Math.Max(0.0, 100.0 - pct), GridUnitType.Star);
            Fill5h.Background = _palette.GetFillBrush(p5.RemainingRatio);
            Badge5hExtraUsage.Visibility = _snapshot.HasExtraUsageActive && p5.RemainingRatio <= 0.005
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        else
        {
            Txt5hValue.Text = "--%";
            Col5hFill.Width = new GridLength(0, GridUnitType.Star);
            Col5hEmpty.Width = new GridLength(100, GridUnitType.Star);
            Fill5h.Background = _palette.FillHealthy;
            Badge5hExtraUsage.Visibility = Visibility.Collapsed;
        }

        // 每周限额
        if (_snapshot.Weekly is QuotaPoolSnapshot p7)
        {
            var pct = Math.Clamp(p7.RemainingRatio * 100.0, 0.0, 100.0);
            Txt7dValue.Text = FormatCardPercent(pct);
            Col7dFill.Width = new GridLength(pct, GridUnitType.Star);
            Col7dEmpty.Width = new GridLength(Math.Max(0.0, 100.0 - pct), GridUnitType.Star);
            Fill7d.Background = _palette.GetFillBrush(p7.RemainingRatio);
            Badge7dExtraUsage.Visibility = _snapshot.HasExtraUsageActive && p7.RemainingRatio <= 0.005
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        else
        {
            Txt7dValue.Text = "--%";
            Col7dFill.Width = new GridLength(0, GridUnitType.Star);
            Col7dEmpty.Width = new GridLength(100, GridUnitType.Star);
            Fill7d.Background = _palette.FillHealthy;
            Badge7dExtraUsage.Visibility = Visibility.Collapsed;
        }

        BtnRefresh.IsEnabled = !IsRefreshing;
        UpdateRefreshButtonVisual();
    }

    private void UpdateRefreshButtonVisual()
    {
        var isMintActive = _isRefreshButtonHovered || IsRefreshing;
        BtnRefresh.Background = isMintActive
            ? _palette.RefreshBannerBackground
            : _palette.RefreshButtonIdleBackground;
        RefreshIconPath.Stroke = isMintActive
            ? _palette.RefreshBannerForeground
            : _palette.LabelForeground;
    }

    private void BtnRefresh_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isRefreshButtonHovered = true;
        UpdateRefreshButtonVisual();
    }

    private void BtnRefresh_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isRefreshButtonHovered = false;
        UpdateRefreshButtonVisual();
    }

    private void RefreshDynamicTexts()
    {
        var now = DateTimeOffset.Now;

        if (_snapshot.FiveHourly?.WindowRefreshesAtLocal is DateTimeOffset r5)
        {
            Txt5hResetAt.Text = FormatResetTime(r5, now);
            Txt5hCountdown.Text = FormatCountdown(r5, now);
        }
        else
        {
            Txt5hResetAt.Text = "重置时间 --";
            Txt5hCountdown.Text = string.Empty;
        }

        if (_snapshot.Weekly?.WindowRefreshesAtLocal is DateTimeOffset r7)
        {
            Txt7dResetAt.Text = FormatResetTime(r7, now);
            Txt7dCountdown.Text = FormatCountdown(r7, now);
        }
        else
        {
            Txt7dResetAt.Text = "重置时间 --";
            Txt7dCountdown.Text = string.Empty;
        }

        TxtUpdatedAt.Text = FormatLastUpdated(_snapshot.LastSuccessLocal, now);

        // 顶部状态提示条（区分正常刷新薄荷玉石绿 vs 异常/冷却警告暖橙色）
        string? bannerText = null;
        var isRefreshStyle = false;

        if (_transientMessage is not null && _transientMessageUntilUtc is DateTimeOffset until)
        {
            if (DateTimeOffset.UtcNow <= until)
            {
                bannerText = _transientMessage;
                isRefreshStyle = _transientMessage.Contains("正在刷新", StringComparison.Ordinal);
            }
            else
            {
                _transientMessage = null;
                _transientMessageUntilUtc = null;
            }
        }

        if (bannerText is null)
        {
            switch (_snapshot.Status)
            {
                case QuotaStateStatus.Loading:
                    bannerText = "正在首次获取额度...";
                    isRefreshStyle = true;
                    break;
                case QuotaStateStatus.Refreshing:
                    bannerText = "正在刷新额度...";
                    isRefreshStyle = true;
                    break;
                case QuotaStateStatus.LoginRequired:
                    bannerText = "登录已失效，请右键微胶囊或托盘重新登录";
                    isRefreshStyle = false;
                    break;
                case QuotaStateStatus.CachedWithError:
                    bannerText = _snapshot.StatusNote ?? "更新失败/已缓存";
                    isRefreshStyle = false;
                    break;
            }
        }

        if (!string.IsNullOrWhiteSpace(bannerText))
        {
            _isCurrentBannerRefreshStyle = isRefreshStyle;
            ApplyBannerPalette();
            AnimateBannerOpen(bannerText);
        }
        else
        {
            AnimateBannerClose();
        }
    }

    private void AnimateBannerOpen(string bannerText)
    {
        TxtBanner.Text = bannerText;

        var innerWidth = Math.Max(120.0, (CardBorder.ActualWidth > 0 ? CardBorder.ActualWidth : CardBorder.Width) - 26.0);
        BannerBox.Measure(new System.Windows.Size(innerWidth, double.PositiveInfinity));
        var targetHeight = Math.Ceiling(BannerBox.DesiredSize.Height);
        if (targetHeight <= 0)
        {
            targetHeight = 28.0;
        }

        if (!_isCardVisible)
        {
            _bannerAnimGeneration++;
            _isBannerTargetExpanded = true;
            _lastMeasuredBannerHeight = targetHeight;

            BannerHost.BeginAnimation(HeightProperty, null);
            BannerBox.BeginAnimation(OpacityProperty, null);
            BannerHost.Visibility = Visibility.Visible;
            BannerHost.Height = targetHeight;
            BannerBox.Opacity = 1.0;
            return;
        }

        if (_isBannerTargetExpanded && Math.Abs(_lastMeasuredBannerHeight - targetHeight) < 0.5)
        {
            return;
        }

        _bannerAnimGeneration++;
        _isBannerTargetExpanded = true;
        _lastMeasuredBannerHeight = targetHeight;

        if (BannerHost.Visibility != Visibility.Visible)
        {
            BannerHost.BeginAnimation(HeightProperty, null);
            BannerBox.BeginAnimation(OpacityProperty, null);
            BannerHost.Height = 0.0;
            BannerBox.Opacity = 0.0;
            BannerHost.Visibility = Visibility.Visible;
        }

        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        var heightAnim = new DoubleAnimation
        {
            To = targetHeight,
            Duration = BannerExpandDuration,
            EasingFunction = easeOut
        };
        var opacityAnim = new DoubleAnimation
        {
            To = 1.0,
            Duration = BannerExpandDuration,
            EasingFunction = easeOut
        };

        BannerHost.BeginAnimation(HeightProperty, heightAnim, HandoffBehavior.SnapshotAndReplace);
        BannerBox.BeginAnimation(OpacityProperty, opacityAnim, HandoffBehavior.SnapshotAndReplace);
    }

    private void AnimateBannerClose()
    {
        if (!_isBannerTargetExpanded && BannerHost.Visibility == Visibility.Collapsed)
        {
            _isCurrentBannerRefreshStyle = false;
            return;
        }

        if (!_isCardVisible)
        {
            _bannerAnimGeneration++;
            _isBannerTargetExpanded = false;
            _lastMeasuredBannerHeight = 0;
            _isCurrentBannerRefreshStyle = false;

            BannerHost.BeginAnimation(HeightProperty, null);
            BannerBox.BeginAnimation(OpacityProperty, null);
            BannerHost.Height = 0.0;
            BannerBox.Opacity = 0.0;
            BannerHost.Visibility = Visibility.Collapsed;
            return;
        }

        if (!_isBannerTargetExpanded)
        {
            return;
        }

        var gen = ++_bannerAnimGeneration;
        _isBannerTargetExpanded = false;
        _lastMeasuredBannerHeight = 0;

        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        var heightAnim = new DoubleAnimation
        {
            To = 0.0,
            Duration = BannerCollapseDuration,
            EasingFunction = easeOut
        };
        var opacityAnim = new DoubleAnimation
        {
            To = 0.0,
            Duration = BannerCollapseDuration,
            EasingFunction = easeOut
        };

        heightAnim.Completed += (_, _) =>
        {
            if (gen != _bannerAnimGeneration || _isBannerTargetExpanded)
            {
                return;
            }

            BannerHost.BeginAnimation(HeightProperty, null);
            BannerBox.BeginAnimation(OpacityProperty, null);
            BannerHost.Height = 0.0;
            BannerBox.Opacity = 0.0;
            BannerHost.Visibility = Visibility.Collapsed;
            _isCurrentBannerRefreshStyle = false;
        };

        BannerHost.BeginAnimation(HeightProperty, heightAnim, HandoffBehavior.SnapshotAndReplace);
        BannerBox.BeginAnimation(OpacityProperty, opacityAnim, HandoffBehavior.SnapshotAndReplace);
    }

    private void UpdateRefreshSpinAnimation()
    {
        var shouldSpin = _isCardVisible && IsRefreshing;
        if (shouldSpin)
        {
            if (_isRefreshSpinning)
            {
                return;
            }

            _isRefreshSpinning = true;
            _spinGeneration++;

            var startAngle = ((RefreshIconRotate.Angle % 360.0) + 360.0) % 360.0;
            var spinAnim = new DoubleAnimation
            {
                From = startAngle,
                To = startAngle + 360.0,
                Duration = RefreshSpinDuration,
                RepeatBehavior = RepeatBehavior.Forever
            };
            RefreshIconRotate.BeginAnimation(RotateTransform.AngleProperty, spinAnim, HandoffBehavior.SnapshotAndReplace);
            return;
        }

        if (!_isRefreshSpinning)
        {
            return;
        }

        _isRefreshSpinning = false;
        var gen = ++_spinGeneration;

        if (!_isCardVisible)
        {
            RefreshIconRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            RefreshIconRotate.Angle = 0.0;
            return;
        }

        var currentAngle = ((RefreshIconRotate.Angle % 360.0) + 360.0) % 360.0;
        var remainingDeg = currentAngle < 1.0 ? 0.0 : (360.0 - currentAngle);
        if (remainingDeg <= 1.0)
        {
            RefreshIconRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            RefreshIconRotate.Angle = 0.0;
            return;
        }

        var settleMs = Math.Clamp((remainingDeg / 360.0) * 320.0, 80.0, 320.0);
        var settleAnim = new DoubleAnimation
        {
            From = currentAngle,
            To = 360.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(settleMs)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        settleAnim.Completed += (_, _) =>
        {
            if (gen != _spinGeneration || _isRefreshSpinning)
            {
                return;
            }

            RefreshIconRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            RefreshIconRotate.Angle = 0.0;
        };
        RefreshIconRotate.BeginAnimation(RotateTransform.AngleProperty, settleAnim, HandoffBehavior.SnapshotAndReplace);
    }

    private void ApplyBannerPalette()
    {
        if (_isCurrentBannerRefreshStyle)
        {
            BannerBox.Background = _palette.RefreshBannerBackground;
            TxtBanner.Foreground = _palette.RefreshBannerForeground;
        }
        else
        {
            BannerBox.Background = _palette.BannerBackground;
            TxtBanner.Foreground = _palette.BannerForeground;
        }
    }

    internal void PositionAndShowAbove(NativeMethods.RECT pillRectPx, double targetScale)
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        _lastPillRectPx = pillRectPx;
        _lastTargetScale = targetScale;
        _hasLastAnchor = true;

        RefreshDynamicTexts();
        UpdateLayout();

        var (envWinW, envWinH) = GetWindowPhysicalSize(targetScale);
        var shadowPx = (int)Math.Round(ShadowMarginDip * targetScale);
        var gapPx = (int)Math.Round(GapAbovePillDip * targetScale);
        var maxVisualH = (int)Math.Round(MaxVisualCardHeightDip * targetScale);

        var visualCardW = Math.Max(1, envWinW - shadowPx * 2);

        // 默认水平居中对齐微胶囊，贴底锚定在微胶囊正上方 8 DIP（底边固定、横幅纯向上展开）
        var pillCenterX = pillRectPx.Left + (pillRectPx.Width / 2);
        var visualLeft = pillCenterX - (visualCardW / 2);
        var anchorBelowPill = false;

        if (NativeMethods.TryGetWorkAreaForRect(pillRectPx, out var workArea))
        {
            var edgePadPx = (int)Math.Round(6 * targetScale);
            if (pillRectPx.Top - gapPx - maxVisualH < workArea.Top + edgePadPx)
            {
                if (pillRectPx.Bottom + gapPx + maxVisualH <= workArea.Bottom - edgePadPx)
                {
                    anchorBelowPill = true;
                }
            }

            visualLeft = Math.Clamp(
                visualLeft,
                workArea.Left + edgePadPx,
                Math.Max(workArea.Left + edgePadPx, workArea.Right - visualCardW - edgePadPx));
        }

        var desiredVerticalAlignment = anchorBelowPill ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        if (CardRoot.VerticalAlignment != desiredVerticalAlignment)
        {
            CardRoot.VerticalAlignment = desiredVerticalAlignment;
            UpdateLayout();
        }

        var winX = visualLeft - shadowPx;
        var winY = anchorBelowPill
            ? (pillRectPx.Bottom + gapPx) - shadowPx
            : (pillRectPx.Top - gapPx) - (envWinH - shadowPx);

        if (!_isCardVisible || winX != _lastWinX || winY != _lastWinY)
        {
            _isPositioning = true;
            _dpiChangedDuringPosition = false;
            try
            {
                NativeMethods.SetWindowPos(
                    _hwnd,
                    NativeMethods.HWND_TOPMOST,
                    winX,
                    winY,
                    0,
                    0,
                    NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);

                // 若跨异构 DPI 显示器移动同步触发 WM_DPICHANGED，WPF 会按系统建议矩形调整位置与尺寸；
                // 此时窗口已切换至目标屏幕 DPI，立即按目标坐标二次校准一次，保证首帧零偏移
                if (_dpiChangedDuringPosition)
                {
                    NativeMethods.SetWindowPos(
                        _hwnd,
                        NativeMethods.HWND_TOPMOST,
                        winX,
                        winY,
                        0,
                        0,
                        NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
                }

                _lastWinX = winX;
                _lastWinY = winY;
            }
            finally
            {
                _isPositioning = false;
            }
        }

        if (!_isCardVisible)
        {
            var gen = ++_animGeneration;
            _isFadingOut = false;

            // 显示前先清掉残留动画并置为起始不可见微下沉态，彻底防止首帧闪现
            CardRoot.BeginAnimation(OpacityProperty, null);
            CardTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            CardRoot.Opacity = 0.0;
            CardTranslate.Y = anchorBelowPill ? -4.0 : 4.0;

            NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_SHOWNOACTIVATE);
            _isCardVisible = true;
            _countdownTimer.Start();

            StartFadeInAnimation(fromZero: true, anchorBelowPill, gen);
            UpdateRefreshSpinAnimation();
        }
        else if (_isFadingOut)
        {
            CancelFadeOutAndRestore();
        }
    }

    public void CancelFadeOutAndRestore()
    {
        if (!_isCardVisible || !_isFadingOut)
        {
            return;
        }

        var gen = ++_animGeneration;
        _isFadingOut = false;
        StartFadeInAnimation(fromZero: false, anchorBelowPill: CardRoot.VerticalAlignment == VerticalAlignment.Top, gen);
    }

    public void HideCardWithFadeOut()
    {
        if (_hwnd == IntPtr.Zero || !_isCardVisible || _isFadingOut)
        {
            return;
        }

        var gen = ++_animGeneration;
        _isFadingOut = true;

        var anchorBelowPill = CardRoot.VerticalAlignment == VerticalAlignment.Top;
        var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fadeOutOpacity = new DoubleAnimation
        {
            To = 0.0,
            Duration = FadeDuration,
            EasingFunction = easeIn
        };
        var fadeOutY = new DoubleAnimation
        {
            To = anchorBelowPill ? -3.0 : 3.0,
            Duration = FadeDuration,
            EasingFunction = easeIn
        };

        fadeOutOpacity.Completed += (_, _) =>
        {
            // 若动画中途被打断重新淡入或已立即隐藏，直接丢弃旧回调
            if (gen != _animGeneration || !_isFadingOut)
            {
                return;
            }

            CompleteHideNative();
        };

        CardRoot.BeginAnimation(OpacityProperty, fadeOutOpacity, HandoffBehavior.SnapshotAndReplace);
        CardTranslate.BeginAnimation(TranslateTransform.YProperty, fadeOutY, HandoffBehavior.SnapshotAndReplace);
    }

    public void HideCardNative(bool force = false)
    {
        _animGeneration++;
        _isFadingOut = false;

        CardRoot.BeginAnimation(OpacityProperty, null);
        CardTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        CardRoot.Opacity = 0.0;
        CardTranslate.Y = CardRoot.VerticalAlignment == VerticalAlignment.Top ? -4.0 : 4.0;

        if (_hwnd == IntPtr.Zero || (!force && !_isCardVisible))
        {
            return;
        }

        _countdownTimer.Stop();
        _transientMessageTimer.Stop();
        NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
        _isCardVisible = false;
        _isRefreshButtonHovered = false;
        UpdateRefreshButtonVisual();
        UpdateRefreshSpinAnimation();
        CardFullyHidden?.Invoke();
    }

    private void CompleteHideNative()
    {
        _isFadingOut = false;
        _countdownTimer.Stop();
        _transientMessageTimer.Stop();

        CardRoot.BeginAnimation(OpacityProperty, null);
        CardTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        CardRoot.Opacity = 0.0;
        CardTranslate.Y = CardRoot.VerticalAlignment == VerticalAlignment.Top ? -4.0 : 4.0;

        if (_hwnd != IntPtr.Zero && _isCardVisible)
        {
            NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
            _isCardVisible = false;
            _isRefreshButtonHovered = false;
            UpdateRefreshButtonVisual();
            UpdateRefreshSpinAnimation();
            CardFullyHidden?.Invoke();
        }
    }

    private void StartFadeInAnimation(bool fromZero, bool anchorBelowPill, int generation)
    {
        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fadeInOpacity = new DoubleAnimation
        {
            To = 1.0,
            Duration = FadeDuration,
            EasingFunction = easeOut
        };
        var fadeInY = new DoubleAnimation
        {
            To = 0.0,
            Duration = FadeDuration,
            EasingFunction = easeOut
        };

        if (fromZero)
        {
            fadeInOpacity.From = 0.0;
            fadeInY.From = anchorBelowPill ? -4.0 : 4.0;
        }

        // 防止无关代际误触发，仅做清晰引用保持
        _ = generation;

        CardRoot.BeginAnimation(OpacityProperty, fadeInOpacity, HandoffBehavior.SnapshotAndReplace);
        CardTranslate.BeginAnimation(TranslateTransform.YProperty, fadeInY, HandoffBehavior.SnapshotAndReplace);
    }

    internal bool TryGetVisualBoundsPx(double scale, out NativeMethods.RECT visualRect)
    {
        visualRect = default;
        if (_hwnd == IntPtr.Zero || !_isCardVisible)
        {
            return false;
        }

        // 严格只返回 CardBorder 实际可见区域，绝不将固定透明包络上方的空白透明区纳入悬停命中区
        if (CardBorder.ActualWidth > 0 && CardBorder.ActualHeight > 0)
        {
            try
            {
                var topLeft = CardBorder.PointToScreen(new System.Windows.Point(0, 0));
                var bottomRight = CardBorder.PointToScreen(
                    new System.Windows.Point(CardBorder.ActualWidth, CardBorder.ActualHeight));

                visualRect = new NativeMethods.RECT
                {
                    Left = (int)Math.Round(topLeft.X),
                    Top = (int)Math.Round(topLeft.Y),
                    Right = (int)Math.Round(bottomRight.X),
                    Bottom = (int)Math.Round(bottomRight.Y)
                };

                if (visualRect.Width > 0 && visualRect.Height > 0)
                {
                    return true;
                }
            }
            catch
            {
                // 视觉树未就绪时回退下方几何推算
            }
        }

        if (!NativeMethods.GetWindowRect(_hwnd, out var winRect) || winRect.Width <= 0 || winRect.Height <= 0)
        {
            return false;
        }

        var shadowPx = (int)Math.Round(ShadowMarginDip * scale);
        var cardHeightPx = Math.Max(1, (int)Math.Round((CardBorder.ActualHeight > 0 ? CardBorder.ActualHeight : 176.0) * scale));
        var isTopAnchored = CardRoot.VerticalAlignment == VerticalAlignment.Top;

        visualRect = isTopAnchored
            ? new NativeMethods.RECT
            {
                Left = winRect.Left + shadowPx,
                Top = winRect.Top + shadowPx,
                Right = winRect.Right - shadowPx,
                Bottom = winRect.Top + shadowPx + cardHeightPx
            }
            : new NativeMethods.RECT
            {
                Left = winRect.Left + shadowPx,
                Top = winRect.Bottom - shadowPx - cardHeightPx,
                Right = winRect.Right - shadowPx,
                Bottom = winRect.Bottom - shadowPx
            };

        return visualRect.Width > 0 && visualRect.Height > 0;
    }

    private static (int WidthPx, int HeightPx) GetWindowPhysicalSize(double targetScale)
    {
        // 直接按固定逻辑包络宽高乘以目标屏幕缩放比换算物理尺寸，避免移屏前读取旧显示器 GetWindowRect 导致异构 DPI 混算错位
        var safeScale = targetScale > 0 ? targetScale : 1.0;
        return (
            Math.Max(1, (int)Math.Round(EnvelopeWidthDip * safeScale)),
            Math.Max(1, (int)Math.Round(EnvelopeHeightDip * safeScale)));
    }

    private void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        var (started, feedback) = _onManualRefresh();
        if (!started && !string.IsNullOrWhiteSpace(feedback))
        {
            _transientMessage = feedback;
            _transientMessageUntilUtc = DateTimeOffset.UtcNow.AddSeconds(2.5);
            _transientMessageTimer.Stop();
            _transientMessageTimer.Start();
            RefreshDynamicTexts();
        }
    }

    private static string FormatCardPercent(double pct)
    {
        var rounded = Math.Round(pct, 1, MidpointRounding.AwayFromZero);
        return rounded.ToString("0.#", CultureInfo.InvariantCulture) + "%";
    }

    private static string FormatResetTime(DateTimeOffset resetLocal, DateTimeOffset nowLocal)
    {
        if (resetLocal.Date == nowLocal.Date)
        {
            return $"今日 {resetLocal:HH:mm}";
        }

        if (resetLocal.Date == nowLocal.Date.AddDays(1))
        {
            return $"明日 {resetLocal:HH:mm}";
        }

        return $"{resetLocal.Month}月{resetLocal.Day}日 {resetLocal:HH:mm}";
    }

    private static string FormatCountdown(DateTimeOffset resetLocal, DateTimeOffset nowLocal)
    {
        var diff = resetLocal - nowLocal;
        if (diff <= TimeSpan.Zero)
        {
            return "即将重置";
        }

        if (diff.TotalDays >= 1.0)
        {
            return $"{(int)diff.TotalDays}天 {diff.Hours}小时后重置";
        }

        if (diff.TotalHours >= 1.0)
        {
            return $"{(int)diff.TotalHours}h {diff.Minutes}m 后重置";
        }

        if (diff.TotalMinutes >= 1.0)
        {
            return $"{(int)diff.TotalMinutes}m 后重置";
        }

        return "<1m 后重置";
    }

    private static string FormatLastUpdated(DateTimeOffset? lastSuccessLocal, DateTimeOffset nowLocal)
    {
        if (lastSuccessLocal is null)
        {
            return "尚未更新";
        }

        var diff = nowLocal - lastSuccessLocal.Value;
        if (diff.TotalSeconds < 60)
        {
            return "刚刚更新";
        }

        if (diff.TotalMinutes < 60)
        {
            return $"{(int)diff.TotalMinutes} 分钟前更新";
        }

        if (diff.TotalHours < 24)
        {
            return $"{(int)diff.TotalHours} 小时前更新";
        }

        return $"{lastSuccessLocal.Value:MM-dd HH:mm} 更新";
    }
}
