using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using PAPERLEAP.Domain;
using PAPERLEAP.ViewModels;
using PAPERLEAP.Rendering.Images;

namespace PAPERLEAP;

public partial class MainWindow
{
    private readonly UserPreferencesStore _preferencesStore = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PAPERLEAP", "preferences.json"));
    private readonly DispatcherTimer _preferencesSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromMilliseconds(1700) };
    private readonly DispatcherTimer _cursorHideTimer = new() { Interval = TimeSpan.FromMilliseconds(2200) };
    private bool _preferencesLoaded;
    private bool _applyingPreferences;
    private int _toastVersion;

    // Reader pointer drag-to-pan, inertia & swipe state
    private bool _panPressed;
    private bool _panDragging;
    private Point _panStartPoint;
    private Point _panLastPoint;
    private double _panStartHorizontalOffset;
    private double _panStartVerticalOffset;
    private Vector _panVelocity;
    private long _panLastMoveTick;
    private bool _panInertiaRunning;
    private Vector _panInertiaVelocity;
    private long _panInertiaLastTick;
    private long _wheelEdgeHitAt;
    private int _wheelEdgeDirection;
    private int _visibleEdgeCue; // -1 = left, 0 = none, 1 = right
    private bool _updatingDrawerSelection;
    private int _drawerAnimationVersion;

    private sealed record ReaderDrawerEntry(int Index, string Title, string Badge);

    private void InitializeInteractionHelpers()
    {
        _preferencesSaveTimer.Tick += async (_, _) => await SavePreferencesAsync();
        _toastTimer.Tick += (_, _) => HideToast();
        _cursorHideTimer.Tick += (_, _) =>
        {
            _cursorHideTimer.Stop();
            if (_isFullScreen && !_isReaderChromeVisible && !IsAnyReaderOverlayOpen() &&
                ReaderSurface.Visibility == Visibility.Visible)
            {
                ReaderSurface.Cursor = Cursors.None;
            }
        };
    }

    internal void ApplyPreferences(UserPreferences preferences)
    {
        var sanitized = preferences.Sanitize();
        _applyingPreferences = true;
        try
        {
            NoMarginOption.IsChecked = sanitized.FullScreenMargin == FullScreenMargin.None;
            SmallMarginOption.IsChecked = sanitized.FullScreenMargin == FullScreenMargin.Small;
            StandardMarginOption.IsChecked = sanitized.FullScreenMargin == FullScreenMargin.Standard;
            _viewModel.RightToLeft = sanitized.RightToLeft;
            _viewModel.KeepCoverSingle = sanitized.KeepCoverSingle;
            _viewModel.Enhancement = sanitized.AiDenoise ? ImageEnhancement.AiDenoise
                : sanitized.EnhanceMonochrome ? ImageEnhancement.Monochrome : ImageEnhancement.Original;
            _viewModel.ReaderMode = sanitized.ReaderMode;
            _viewModel.FitMode = sanitized.FitMode;
            SinglePageOption.IsChecked = sanitized.ReaderMode == ReaderMode.SinglePage;
            DoublePageOption.IsChecked = sanitized.ReaderMode == ReaderMode.DoublePage;
            FitModeCombo.SelectedIndex = sanitized.FitMode switch
            {
                FitMode.FitWidth => 1,
                FitMode.ActualSize => 2,
                _ => 0
            };
            ApplyReaderTheme(sanitized.ReaderTheme, notify: false);
            RestoreWindowBounds(sanitized);
        }
        finally
        {
            _applyingPreferences = false;
        }
    }

    private void LoadSavedPreferencesOnStartup()
    {
        if (_preferencesLoaded) return;
        _preferencesLoaded = true;
        ApplyPreferences(_preferencesStore.Current);
    }

    private void RestoreWindowBounds(UserPreferences preferences)
    {
        if (!IsLoaded) return;
        if (preferences.WindowWidth is { } width && preferences.WindowHeight is { } height)
        {
            Width = Math.Clamp(width, MinWidth, Math.Max(MinWidth, SystemParameters.VirtualScreenWidth));
            Height = Math.Clamp(height, MinHeight, Math.Max(MinHeight, SystemParameters.VirtualScreenHeight));
        }

        if (preferences.WindowLeft is { } left && preferences.WindowTop is { } top)
        {
            var minLeft = SystemParameters.VirtualScreenLeft;
            var minTop = SystemParameters.VirtualScreenTop;
            var maxLeft = minLeft + SystemParameters.VirtualScreenWidth - Math.Min(Width, 240);
            var maxTop = minTop + SystemParameters.VirtualScreenHeight - Math.Min(Height, 160);
            if (left >= minLeft - 40 && left <= maxLeft && top >= minTop - 20 && top <= maxTop)
            {
                Left = left;
                Top = top;
            }
        }

        if (preferences.IsMaximized && !_isFullScreen)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void CaptureAndSchedulePreferencesSave()
    {
        if (!_preferencesLoaded || _applyingPreferences) return;

        var isMaximized = (_isFullScreen ? _windowStateBeforeFullScreen : WindowState) == WindowState.Maximized;
        var bounds = !_isFullScreen && WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height)
            : RestoreBounds;

        _preferencesStore.Update(current => current with
        {
            ReaderMode = _viewModel.ReaderMode,
            FitMode = _viewModel.FitMode,
            RightToLeft = _viewModel.RightToLeft,
            KeepCoverSingle = _viewModel.KeepCoverSingle,
            EnhanceMonochrome = _viewModel.EnhanceMonochrome,
            AiDenoise = _viewModel.Enhancement == ImageEnhancement.AiDenoise,
            ReaderTheme = _viewModel.Theme,
            FullScreenMargin = SelectedFullScreenMargin,
            WindowWidth = bounds.Width >= MinWidth ? bounds.Width : current.WindowWidth,
            WindowHeight = bounds.Height >= MinHeight ? bounds.Height : current.WindowHeight,
            WindowLeft = double.IsFinite(bounds.Left) ? bounds.Left : current.WindowLeft,
            WindowTop = double.IsFinite(bounds.Top) ? bounds.Top : current.WindowTop,
            IsMaximized = isMaximized
        });

        _preferencesSaveTimer.Stop();
        _preferencesSaveTimer.Start();
    }

    private void SavePreferencesSync()
    {
        if (!_preferencesLoaded) return;
        _preferencesSaveTimer.Stop();
        try { _preferencesStore.Save(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private async Task SavePreferencesAsync()
    {
        _preferencesSaveTimer.Stop();
        if (!_preferencesLoaded) return;
        try { await _preferencesStore.SaveAsync(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void Window_BoundsChanged(object? sender, EventArgs e)
    {
        if (_preferencesLoaded && !_applyingPreferences && !_isFullScreen)
        {
            CaptureAndSchedulePreferencesSave();
        }
    }

    // ================= 阅读背景主题（纸白 / 暖纸 / 暗夜） =================

    internal void ApplyReaderTheme(ReaderTheme theme, bool notify = true)
    {
        _viewModel.Theme = theme;
        var (canvas, cardBg, cardBorder, cardText, toastBg, toastFg) = theme switch
        {
            ReaderTheme.Sepia => ("#F4EFE6", "#FBF8F2", "#264A3E2A", "#857662", "#E62D261E", "#FFFBF5"),
            ReaderTheme.Dark => ("#18181A", "#232326", "#2AFFFFFF", "#A8A8B2", "#EBF4F4F6", "#161616"),
            _ => ("#FFFFFF", "#FFFFFF", "#1F000000", "#9A9A9A", "#E6161616", "#FFFFFF")
        };

        Resources["ReaderCanvasBrush"] = CreateFrozenBrush(canvas);
        Resources["ReaderCardBackground"] = CreateFrozenBrush(cardBg);
        Resources["ReaderCardBorder"] = CreateFrozenBrush(cardBorder);
        Resources["ReaderCardText"] = CreateFrozenBrush(cardText);
        ToastBorder.Background = CreateFrozenBrush(toastBg);
        ToastText.Foreground = CreateFrozenBrush(toastFg);

        LightOption.IsChecked = theme == ReaderTheme.Light;
        SepiaOption.IsChecked = theme == ReaderTheme.Sepia;
        DarkOption.IsChecked = theme == ReaderTheme.Dark;

        if (notify)
        {
            ShowToast($"阅读背景：{_viewModel.ThemeLabel}");
        }

        CaptureAndSchedulePreferencesSave();
    }

    private void CycleReaderTheme()
    {
        var next = _viewModel.Theme switch
        {
            ReaderTheme.Light => ReaderTheme.Sepia,
            ReaderTheme.Sepia => ReaderTheme.Dark,
            _ => ReaderTheme.Light
        };
        ApplyReaderTheme(next, notify: true);
    }

    private static SolidColorBrush CreateFrozenBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private void ReaderTheme_Click(object sender, RoutedEventArgs e)
    {
        ApplyReaderTheme(DarkOption.IsChecked == true ? ReaderTheme.Dark :
            SepiaOption.IsChecked == true ? ReaderTheme.Sepia : ReaderTheme.Light, notify: false);
    }

    private FullScreenMargin SelectedFullScreenMargin =>
        StandardMarginOption.IsChecked == true ? FullScreenMargin.Standard :
        SmallMarginOption.IsChecked == true ? FullScreenMargin.Small : FullScreenMargin.None;

    private double FullScreenInset => SelectedFullScreenMargin switch
    {
        FullScreenMargin.Standard => 28,
        FullScreenMargin.Small => 12,
        _ => 0
    };

    private void FullScreenMargin_Click(object sender, RoutedEventArgs e)
    {
        if (_isFullScreen)
        {
            FinishSlideAnimation();
            ReaderHost.Margin = new Thickness(FullScreenInset);
            ScheduleLayout();
        }
        CaptureAndSchedulePreferencesSave();
    }

    private void ReaderSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        CloseReaderDrawer();
        CloseJumpPageOverlay();
        ReaderSettingsOverlay.Visibility = Visibility.Visible;
        var selected = StandardMarginOption.IsChecked == true ? StandardMarginOption :
            SmallMarginOption.IsChecked == true ? SmallMarginOption : NoMarginOption;
        selected.Focus();
    }

    private void ReaderSettingsBackdrop_Click(object sender, MouseButtonEventArgs e)
    {
        CloseReaderSettings();
        e.Handled = true;
    }

    private void CloseReaderSettings()
    {
        ReaderSettingsOverlay.Visibility = Visibility.Collapsed;
        RestoreReaderFocus();
    }

    // ================= 非阻塞 Toast HUD =================

    internal void ShowToast(string message, int durationMs = 1700)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        var version = ++_toastVersion;
        _toastTimer.Stop();
        ToastBorder.BeginAnimation(OpacityProperty, null);
        ToastTransform.BeginAnimation(TranslateTransform.YProperty, null);

        ToastText.Text = message;
        ToastBorder.Visibility = Visibility.Visible;
        ToastBorder.Opacity = 1;
        ToastTransform.Y = 0;

        if (IsLoaded)
        {
            var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
            var slideIn = new DoubleAnimation(-10, 0, TimeSpan.FromMilliseconds(170))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
            ToastBorder.BeginAnimation(OpacityProperty, fadeIn);
            ToastTransform.BeginAnimation(TranslateTransform.YProperty, slideIn);
        }

        _toastTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(durationMs, 800, 5000));
        _toastTimer.Start();
        _ = version;
    }

    private void HideToast()
    {
        _toastTimer.Stop();
        var version = ++_toastVersion;
        if (!IsLoaded)
        {
            ToastBorder.Opacity = 0;
            ToastBorder.Visibility = Visibility.Collapsed;
            return;
        }

        ToastBorder.Opacity = 0;
        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
            FillBehavior = FillBehavior.Stop
        };
        fadeOut.Completed += (_, _) =>
        {
            if (version == _toastVersion)
            {
                ToastBorder.Visibility = Visibility.Collapsed;
            }
        };
        ToastBorder.BeginAnimation(OpacityProperty, fadeOut);
    }

    // ================= 阅读画布：拖拽平移 + 惯性 + 轻扫翻页 + 边缘指示 =================

    private void ReaderSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_viewModel.HasDocument || FullscreenProgressPanel.IsMouseOver ||
            IsAnyReaderOverlayOpen() || IsReaderControl(e.OriginalSource as DependencyObject))
        {
            return;
        }

        var position = e.GetPosition(ReaderScrollViewer);
        if (position.X < 0 || position.Y < 0 ||
            position.X >= ReaderScrollViewer.ViewportWidth ||
            position.Y >= ReaderScrollViewer.ViewportHeight)
        {
            return;
        }

        StopPanInertia();
        _panPressed = true;
        _panDragging = false;
        _panStartPoint = position;
        _panLastPoint = position;
        _panStartHorizontalOffset = ReaderScrollViewer.HorizontalOffset;
        _panStartVerticalOffset = ReaderScrollViewer.VerticalOffset;
        _panVelocity = default;
        _panLastMoveTick = Environment.TickCount64;

        ReaderSurface.CaptureMouse();
        RestoreReaderFocus();
        e.Handled = true;
    }

    private void ReaderSurface_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        var position = e.GetPosition(ReaderScrollViewer);
        NotifyReaderPointerActivity(position);

        if (_panPressed && e.LeftButton == MouseButtonState.Pressed)
        {
            var totalDelta = position - _panStartPoint;
            var canScroll = CanScrollReader();
            if (!_panDragging && totalDelta.Length >= 6)
            {
                _panDragging = true;
                HideEdgeHoverCues();
                if (canScroll)
                {
                    ReaderSurface.Cursor = Cursors.Hand;
                }
            }

            if (_panDragging && canScroll)
            {
                var targetH = Math.Clamp(_panStartHorizontalOffset - totalDelta.X, 0, ReaderScrollViewer.ScrollableWidth);
                var targetV = Math.Clamp(_panStartVerticalOffset - totalDelta.Y, 0, ReaderScrollViewer.ScrollableHeight);
                ReaderScrollViewer.ScrollToHorizontalOffset(targetH);
                ReaderScrollViewer.ScrollToVerticalOffset(targetV);

                var now = Environment.TickCount64;
                var dt = Math.Max(1, now - _panLastMoveTick);
                var step = position - _panLastPoint;
                var instantVelocity = new Vector(-step.X / dt * 16.0, -step.Y / dt * 16.0);
                _panVelocity = _panVelocity * 0.45 + instantVelocity * 0.55;
                _panLastPoint = position;
                _panLastMoveTick = now;
            }

            return;
        }

        UpdateEdgeHoverCues(position);
    }

    private void ReaderSurface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_panPressed) return;
        _panPressed = false;
        var wasDragging = _panDragging;
        _panDragging = false;

        if (ReaderSurface.IsMouseCaptured)
        {
            ReaderSurface.ReleaseMouseCapture();
        }

        ReaderSurface.Cursor = null;

        var position = e.GetPosition(ReaderScrollViewer);
        var delta = position - _panStartPoint;

        if (wasDragging)
        {
            if (CanScrollReader())
            {
                if (Environment.TickCount64 - _panLastMoveTick < 80 && _panVelocity.Length > 2.2)
                {
                    StartPanInertia(_panVelocity);
                }
            }
            else if (Math.Abs(delta.X) >= 56 && Math.Abs(delta.X) > Math.Abs(delta.Y) * 1.35)
            {
                // Swipe gesture mirrors the page slide physics: swipe right pulls the left-side page in.
                NavigateSide(left: delta.X > 0);
            }

            e.Handled = true;
            return;
        }

        if (ReaderScrollViewer.ViewportWidth > 0)
        {
            HandleReaderClick(position.X / ReaderScrollViewer.ViewportWidth);
        }

        RestoreReaderFocus();
        e.Handled = true;
    }

    private void ReaderSurface_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_panPressed)
        {
            _panPressed = false;
            _panDragging = false;
            ReaderSurface.Cursor = null;
        }
    }

    private void ReaderSurface_MouseLeave(object sender, MouseEventArgs e)
    {
        HideEdgeHoverCues();
    }

    private bool CanScrollReader() =>
        ReaderScrollViewer.ScrollableWidth > 1 || ReaderScrollViewer.ScrollableHeight > 1;

    private void StartPanInertia(Vector initialVelocity)
    {
        StopPanInertia();
        _panInertiaVelocity = new Vector(
            Math.Clamp(initialVelocity.X, -48, 48),
            Math.Clamp(initialVelocity.Y, -48, 48));
        _panInertiaLastTick = Environment.TickCount64;
        _panInertiaRunning = true;
        CompositionTarget.Rendering += AnimatePanInertia;
    }

    private void AnimatePanInertia(object? sender, EventArgs e)
    {
        var now = Environment.TickCount64;
        var dt = Math.Clamp((now - _panInertiaLastTick) / 16.0, 0.25, 2.5);
        _panInertiaLastTick = now;

        var nextH = Math.Clamp(ReaderScrollViewer.HorizontalOffset + _panInertiaVelocity.X * dt,
            0, ReaderScrollViewer.ScrollableWidth);
        var nextV = Math.Clamp(ReaderScrollViewer.VerticalOffset + _panInertiaVelocity.Y * dt,
            0, ReaderScrollViewer.ScrollableHeight);
        ReaderScrollViewer.ScrollToHorizontalOffset(nextH);
        ReaderScrollViewer.ScrollToVerticalOffset(nextV);

        var decay = Math.Pow(0.86, dt);
        _panInertiaVelocity *= decay;

        if (_panInertiaVelocity.Length < 0.35 || !CanScrollReader())
        {
            StopPanInertia();
        }
    }

    private void StopPanInertia()
    {
        if (!_panInertiaRunning) return;
        CompositionTarget.Rendering -= AnimatePanInertia;
        _panInertiaRunning = false;
        _panInertiaVelocity = default;
    }

    private void NotifyReaderPointerActivity(Point viewportPosition)
    {
        if (!_isFullScreen || ReaderSurface.Visibility != Visibility.Visible) return;

        if (ReaderSurface.Cursor == Cursors.None)
        {
            ReaderSurface.Cursor = null;
        }

        if (!_isReaderChromeVisible && !IsAnyReaderOverlayOpen() && !_panPressed &&
            ReaderSurface.ActualHeight > 120)
        {
            if (viewportPosition.Y <= 6 || viewportPosition.Y >= ReaderSurface.ActualHeight - 6)
            {
                SetReaderChromeVisible(true);
                return;
            }

            _cursorHideTimer.Stop();
            _cursorHideTimer.Start();
        }
        else
        {
            _cursorHideTimer.Stop();
        }
    }

    private void UpdateEdgeHoverCues(Point position)
    {
        if (!_viewModel.HasDocument || ReaderSurface.Visibility != Visibility.Visible ||
            _panDragging || IsAnyReaderOverlayOpen() || _isReaderChromeVisible ||
            ReaderScrollViewer.ViewportWidth < 360 ||
            position.X < 0 || position.Y < 0 ||
            position.X > ReaderScrollViewer.ViewportWidth || position.Y > ReaderScrollViewer.ViewportHeight)
        {
            HideEdgeHoverCues();
            return;
        }

        var ratio = position.X / ReaderScrollViewer.ViewportWidth;
        var nextCue = ratio <= 0.11 ? -1 : ratio >= 0.89 ? 1 : 0;
        if (nextCue == _visibleEdgeCue) return;

        _visibleEdgeCue = nextCue;
        if (nextCue == -1)
        {
            LeftEdgeCueText.Text = DescribeSideAction(left: true);
            AnimateEdgeCue(LeftEdgeCue, 0.88);
            AnimateEdgeCue(RightEdgeCue, 0);
        }
        else if (nextCue == 1)
        {
            RightEdgeCueText.Text = DescribeSideAction(left: false);
            AnimateEdgeCue(RightEdgeCue, 0.88);
            AnimateEdgeCue(LeftEdgeCue, 0);
        }
        else
        {
            HideEdgeHoverCues();
        }
    }

    private string DescribeSideAction(bool left)
    {
        var forward = left == _viewModel.RightToLeft;
        var targetPage = forward
            ? SpreadPlanner.NextAnchor(_viewModel.CurrentPage, _viewModel.PageCount, _viewModel.ReaderMode, _viewModel.KeepCoverSingle)
            : SpreadPlanner.PreviousAnchor(_viewModel.CurrentPage, _viewModel.ReaderMode, _viewModel.KeepCoverSingle);
        if (targetPage != _viewModel.CurrentPage)
        {
            return forward ? "下一页" : "上一页";
        }

        if (CanSwitchQueue(forward ? 1 : -1))
        {
            return _onlineSelection is not null
                ? (forward ? "下一章" : "上一章")
                : (forward ? "下一卷" : "上一卷");
        }

        return forward ? "已到末页" : "已是首页";
    }

    private void HideEdgeHoverCues()
    {
        if (_visibleEdgeCue == 0 && LeftEdgeCue.Opacity == 0 && RightEdgeCue.Opacity == 0) return;
        _visibleEdgeCue = 0;
        AnimateEdgeCue(LeftEdgeCue, 0);
        AnimateEdgeCue(RightEdgeCue, 0);
    }

    private void AnimateEdgeCue(Border cue, double targetOpacity)
    {
        if (!IsLoaded)
        {
            cue.Opacity = targetOpacity;
            return;
        }

        cue.BeginAnimation(OpacityProperty, new DoubleAnimation(targetOpacity, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        });
    }

    // ================= 指针锚定缩放 + 智能滚动重置 =================

    private void ChangeZoom(double multiplier, Point? viewportAnchor = null, bool showFeedback = true)
    {
        var previousZoom = _viewModel.Zoom;
        var nextZoom = Math.Clamp(previousZoom * multiplier, 0.25, 4);
        if (Math.Abs(nextZoom - previousZoom) < 0.0001)
        {
            if (showFeedback && IsLoaded)
            {
                ShowToast(multiplier > 1 ? "已达最大缩放 400%" : "已达最小缩放 25%", 1100);
            }
            return;
        }

        StopPanInertia();

        var anchor = viewportAnchor ?? new Point(
            ReaderScrollViewer.ViewportWidth / 2,
            ReaderScrollViewer.ViewportHeight / 2);
        var oldExtentWidth = ReaderScrollViewer.ExtentWidth;
        var oldExtentHeight = ReaderScrollViewer.ExtentHeight;
        var ratioX = oldExtentWidth > 0 ? (ReaderScrollViewer.HorizontalOffset + anchor.X) / oldExtentWidth : 0.5;
        var ratioY = oldExtentHeight > 0 ? (ReaderScrollViewer.VerticalOffset + anchor.Y) / oldExtentHeight : 0.5;

        _viewModel.Zoom = nextZoom;
        if (_viewModel.HasDocument && _viewModel.VisiblePages.Count > 0)
        {
            // Scale the already-loaded GPU texture immediately at display refresh rate;
            // only the high-DPI re-render waits for the debounce timer.
            ApplyPageGeometry(GetLayoutSettings());

            if (IsLoaded && oldExtentWidth > 0 && oldExtentHeight > 0)
            {
                ReaderScrollViewer.UpdateLayout();
                if (ReaderScrollViewer.ScrollableWidth > 0)
                {
                    var targetX = Math.Clamp(ratioX * ReaderScrollViewer.ExtentWidth - anchor.X,
                        0, ReaderScrollViewer.ScrollableWidth);
                    ReaderScrollViewer.ScrollToHorizontalOffset(targetX);
                }
                if (ReaderScrollViewer.ScrollableHeight > 0)
                {
                    var targetY = Math.Clamp(ratioY * ReaderScrollViewer.ExtentHeight - anchor.Y,
                        0, ReaderScrollViewer.ScrollableHeight);
                    ReaderScrollViewer.ScrollToVerticalOffset(targetY);
                }
            }
        }

        if (showFeedback && IsLoaded)
        {
            ShowToast($"缩放 {_viewModel.ZoomLabel}", 1050);
        }

        ScheduleLayout();
    }

    private void ResetZoom()
    {
        StopPanInertia();
        _viewModel.Zoom = 1;
        if (_viewModel.HasDocument && _viewModel.VisiblePages.Count > 0)
        {
            ApplyPageGeometry(GetLayoutSettings());
            ResetReaderScrollForTurn();
        }
        if (IsLoaded)
        {
            ShowToast("缩放已重置为 100%", 1100);
        }
        ScheduleLayout();
    }

    private void ZoomResetButton_Click(object sender, RoutedEventArgs e)
    {
        ResetZoom();
        RestoreReaderFocus();
    }

    private void ResetReaderScrollForTurn()
    {
        StopPanInertia();
        ReaderScrollViewer.ScrollToVerticalOffset(0);
        if (!IsLoaded) return;
        ReaderScrollViewer.UpdateLayout();
        if (ReaderScrollViewer.ScrollableWidth > 0)
        {
            ReaderScrollViewer.ScrollToHorizontalOffset(_viewModel.RightToLeft ? ReaderScrollViewer.ScrollableWidth : 0);
        }
        else
        {
            ReaderScrollViewer.ScrollToHorizontalOffset(0);
        }
    }

    private void CycleFitMode()
    {
        var nextIndex = (FitModeCombo.SelectedIndex + 1) % 3;
        FitModeCombo.SelectedIndex = nextIndex;
        var label = nextIndex switch
        {
            1 => "适合宽度",
            2 => "实际大小",
            _ => "适合页面"
        };
        ShowToast($"适配方式：{label}");
    }

    private void ToggleReaderModeWithFeedback()
    {
        _viewModel.ReaderMode = _viewModel.ReaderMode == ReaderMode.SinglePage
            ? ReaderMode.DoublePage
            : ReaderMode.SinglePage;
        SinglePageOption.IsChecked = _viewModel.ReaderMode == ReaderMode.SinglePage;
        DoublePageOption.IsChecked = _viewModel.ReaderMode == ReaderMode.DoublePage;
        FinishSlideAnimation();
        ScheduleLayout();
        CaptureAndSchedulePreferencesSave();
        ShowToast(_viewModel.ReaderMode == ReaderMode.DoublePage ? "双页阅读" : "单页阅读");
    }

    private void ToggleRightToLeftWithFeedback()
    {
        _viewModel.RightToLeft = !_viewModel.RightToLeft;
        FinishSlideAnimation();
        ScheduleLayout();
        CaptureAndSchedulePreferencesSave();
        ShowToast(_viewModel.RightToLeft ? "日漫模式（从右到左）" : "普通模式（从左到右）");
    }

    private void ToggleKeepCoverWithFeedback()
    {
        _viewModel.KeepCoverSingle = !_viewModel.KeepCoverSingle;
        FinishSlideAnimation();
        ScheduleLayout();
        CaptureAndSchedulePreferencesSave();
        ShowToast(_viewModel.KeepCoverSingle ? "封面单独显示：开启" : "封面单独显示：关闭");
    }

    private void RestoreReaderFocus()
    {
        if (ReaderSurface.Visibility == Visibility.Visible && !IsAnyReaderOverlayOpen())
        {
            Keyboard.Focus(ReaderSurface);
        }
    }

    // ================= 进度条悬停页码预览 =================

    private void PageSlider_MouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not Slider slider || !_viewModel.HasDocument || _viewModel.PageCount <= 1 ||
            slider.ActualWidth <= 4)
        {
            SliderHoverPreview.Visibility = Visibility.Collapsed;
            return;
        }

        var localPos = e.GetPosition(slider);
        var ratio = Math.Clamp(localPos.X / slider.ActualWidth, 0, 1);
        if (slider.IsDirectionReversed)
        {
            ratio = 1 - ratio;
        }

        var previewPage = Math.Clamp((int)Math.Round(1 + ratio * (_viewModel.PageCount - 1)), 1, _viewModel.PageCount);
        var percent = (int)Math.Round(100.0 * previewPage / _viewModel.PageCount);
        SliderHoverPreviewText.Text = $"第 {previewPage} 页 · {percent}%";

        var surfacePos = e.GetPosition(ReaderSurface);
        SliderHoverPreview.Visibility = Visibility.Visible;
        SliderHoverPreview.Measure(new Size(200, 40));
        var bubbleWidth = Math.Max(80, SliderHoverPreview.DesiredSize.Width);
        var clampedX = Math.Clamp(surfacePos.X - bubbleWidth / 2, 12,
            Math.Max(12, ReaderSurface.ActualWidth - bubbleWidth - 12));
        var bottomMargin = _isFullScreen ? 90 : 12;
        SliderHoverPreview.Margin = new Thickness(clampedX, 0, 0, bottomMargin);
    }

    private void PageSlider_MouseLeave(object sender, MouseEventArgs e)
    {
        SliderHoverPreview.Visibility = Visibility.Collapsed;
    }

    // ================= 快速跳页弹窗（G / Ctrl+G） =================

    private void PageLabelButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.HasDocument || _viewModel.PageCount <= 0) return;
        OpenJumpPageOverlay();
    }

    internal void OpenJumpPageOverlay()
    {
        if (!_viewModel.HasDocument || _viewModel.PageCount <= 0) return;
        CloseReaderDrawer();
        CloseShortcutsOverlay();
        JumpPageHint.Text = $"当前第 {_viewModel.CurrentPage + 1} 页，请输入 1 – {_viewModel.PageCount} 之间的页码";
        JumpPageBox.Text = (_viewModel.CurrentPage + 1).ToString();
        JumpPageOverlay.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(() =>
        {
            JumpPageBox.Focus();
            JumpPageBox.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void CloseJumpPageOverlay()
    {
        if (JumpPageOverlay.Visibility != Visibility.Visible) return;
        JumpPageOverlay.Visibility = Visibility.Collapsed;
        RestoreReaderFocus();
    }

    private void JumpPageBackdrop_Click(object sender, MouseButtonEventArgs e) => CloseJumpPageOverlay();
    private void CloseJumpPage_Click(object sender, RoutedEventArgs e) => CloseJumpPageOverlay();

    private void JumpPageConfirm_Click(object sender, RoutedEventArgs e) => CommitJumpPage();

    private void JumpPageBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            CommitJumpPage();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseJumpPageOverlay();
        }
    }

    private void JumpPreset_Click(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.HasDocument || _viewModel.PageCount <= 0 ||
            sender is not Button { Tag: string raw } || !int.TryParse(raw, out var percent))
        {
            return;
        }

        var targetIndex = percent switch
        {
            <= 0 => 0,
            >= 100 => _viewModel.PageCount - 1,
            _ => Math.Clamp((int)Math.Round((_viewModel.PageCount - 1) * (percent / 100.0)), 0, _viewModel.PageCount - 1)
        };
        JumpToZeroBasedPage(targetIndex);
        CloseJumpPageOverlay();
    }

    private void CommitJumpPage()
    {
        if (!_viewModel.HasDocument || _viewModel.PageCount <= 0) return;
        if (!int.TryParse(JumpPageBox.Text.Trim(), out var oneBasedPage))
        {
            ShowToast("请输入有效数字页码", 1200);
            JumpPageBox.SelectAll();
            return;
        }

        var target = Math.Clamp(oneBasedPage - 1, 0, _viewModel.PageCount - 1);
        JumpToZeroBasedPage(target);
        CloseJumpPageOverlay();
    }

    private void JumpToZeroBasedPage(int zeroBasedPage)
    {
        FinishSlideAnimation();
        _viewModel.GoToPage(zeroBasedPage);
        SyncSlider();
        ResetReaderScrollForTurn();
        ScheduleLayout();
        ShowToast($"已跳转至第 {_viewModel.CurrentPage + 1} 页", 1100);
    }

    // ================= 阅读内快捷目录 / 书卷队列抽屉（B） =================

    private bool CanSwitchQueue(int offset)
    {
        if (_onlineSelection is { } online)
        {
            var index = online.ChapterIndex + offset;
            return (uint)index < (uint)online.Chapters.Count;
        }

        var localIndex = _playbackIndex + offset;
        return (uint)localIndex < (uint)_playbackQueue.Length;
    }

    private void UpdateQueueNavigationButtons()
    {
        var hasMultiple = (_onlineSelection is { Chapters.Count: > 1 }) || _playbackQueue.Length > 1;
        var canPrev = CanSwitchQueue(-1);
        var canNext = CanSwitchQueue(1);

        StatusPrevBookButton.Visibility = hasMultiple ? Visibility.Visible : Visibility.Collapsed;
        StatusNextBookButton.Visibility = hasMultiple ? Visibility.Visible : Visibility.Collapsed;
        StatusPrevBookButton.IsEnabled = canPrev;
        StatusNextBookButton.IsEnabled = canNext;

        FullscreenPrevBookButton.Visibility = hasMultiple ? Visibility.Visible : Visibility.Collapsed;
        FullscreenNextBookButton.Visibility = hasMultiple ? Visibility.Visible : Visibility.Collapsed;
        FullscreenPrevBookButton.IsEnabled = canPrev;
        FullscreenNextBookButton.IsEnabled = canNext;

        DrawerPrevButton.IsEnabled = canPrev;
        DrawerNextButton.IsEnabled = canNext;
    }

    private void ReaderDrawerButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleReaderDrawer();
    }

    private void ToggleReaderDrawer()
    {
        if (ReaderDrawerOverlay.Visibility == Visibility.Visible)
        {
            CloseReaderDrawer();
        }
        else
        {
            OpenReaderDrawer();
        }
    }

    private void OpenReaderDrawer()
    {
        if (!_viewModel.HasDocument) return;
        CloseJumpPageOverlay();
        CloseShortcutsOverlay();
        HideEdgeHoverCues();
        PopulateReaderDrawer();
        UpdateQueueNavigationButtons();

        var version = ++_drawerAnimationVersion;
        ReaderDrawerOverlay.Visibility = Visibility.Visible;
        ReaderDrawerTransform.BeginAnimation(TranslateTransform.XProperty, null);
        ReaderDrawerTransform.X = 0;
        if (IsLoaded)
        {
            ReaderDrawerTransform.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(340, 0, TimeSpan.FromMilliseconds(200))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.Stop
                });
        }
        _ = version;
    }

    private void CloseReaderDrawer()
    {
        if (ReaderDrawerOverlay.Visibility != Visibility.Visible) return;
        var version = ++_drawerAnimationVersion;
        if (!IsLoaded)
        {
            ReaderDrawerOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        ReaderDrawerTransform.X = 340;
        var slideOut = new DoubleAnimation(0, 340, TimeSpan.FromMilliseconds(160))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            FillBehavior = FillBehavior.Stop
        };
        slideOut.Completed += (_, _) =>
        {
            if (version == _drawerAnimationVersion)
            {
                ReaderDrawerOverlay.Visibility = Visibility.Collapsed;
                RestoreReaderFocus();
            }
        };
        ReaderDrawerTransform.BeginAnimation(TranslateTransform.XProperty, slideOut);
    }

    private void PopulateReaderDrawer()
    {
        _updatingDrawerSelection = true;
        try
        {
            if (_onlineSelection is { } online)
            {
                ReaderDrawerTitle.Text = online.Comic.Title;
                ReaderDrawerSubtitle.Text = $"共 {online.Chapters.Count} 话 · 当前第 {online.ChapterIndex + 1} 话";
                var entries = online.Chapters.Select((ch, idx) => new ReaderDrawerEntry(
                    idx, ch.Title, idx == online.ChapterIndex ? "当前" : $"#{idx + 1}")).ToArray();
                ReaderDrawerList.ItemsSource = entries;
                ReaderDrawerEmpty.Visibility = entries.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                if (online.ChapterIndex >= 0 && online.ChapterIndex < entries.Length)
                {
                    ReaderDrawerList.SelectedIndex = online.ChapterIndex;
                    ReaderDrawerList.ScrollIntoView(entries[online.ChapterIndex]);
                }
                return;
            }

            if (_playbackQueue.Length > 0)
            {
                var folderName = _localBookPath is not null
                    ? new DirectoryInfo(Path.GetDirectoryName(_localBookPath) ?? _localBookPath).Name
                    : "本地阅读队列";
                ReaderDrawerTitle.Text = folderName;
                ReaderDrawerSubtitle.Text = $"共 {_playbackQueue.Length} 卷 · 当前第 {_playbackIndex + 1} 卷";
                var entries = _playbackQueue.Select((path, idx) =>
                {
                    var name = Directory.Exists(path)
                        ? new DirectoryInfo(path).Name
                        : Path.GetFileNameWithoutExtension(path);
                    var badge = idx == _playbackIndex
                        ? "当前"
                        : _readingHistory.Find(path) is { } progress
                            ? $"{Math.Round(progress.Percent):F0}%"
                            : "未读";
                    return new ReaderDrawerEntry(idx, name, badge);
                }).ToArray();
                ReaderDrawerList.ItemsSource = entries;
                ReaderDrawerEmpty.Visibility = entries.Length <= 1 ? Visibility.Collapsed : Visibility.Collapsed;
                if (_playbackIndex >= 0 && _playbackIndex < entries.Length)
                {
                    ReaderDrawerList.SelectedIndex = _playbackIndex;
                    ReaderDrawerList.ScrollIntoView(entries[_playbackIndex]);
                }
                return;
            }

            ReaderDrawerTitle.Text = "阅读目录";
            ReaderDrawerSubtitle.Text = "";
            ReaderDrawerList.ItemsSource = null;
            ReaderDrawerEmpty.Visibility = Visibility.Visible;
        }
        finally
        {
            _updatingDrawerSelection = false;
        }
    }

    private async void ReaderDrawerList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingDrawerSelection || ReaderDrawerList.SelectedItem is not ReaderDrawerEntry entry) return;
        CloseReaderDrawer();

        if (_onlineSelection is { } online)
        {
            if (entry.Index == online.ChapterIndex) return;
            await SwitchOnlineChapterAsync(entry.Index - online.ChapterIndex);
            return;
        }

        if ((uint)entry.Index < (uint)_playbackQueue.Length && entry.Index != _playbackIndex)
        {
            await SwitchBookAsync(entry.Index - _playbackIndex);
        }
    }

    private void ReaderDrawerBackdrop_Click(object sender, MouseButtonEventArgs e) => CloseReaderDrawer();
    private void CloseReaderDrawer_Click(object sender, RoutedEventArgs e) => CloseReaderDrawer();

    private async void PrevQueueButton_Click(object sender, RoutedEventArgs e)
    {
        CloseReaderDrawer();
        if (!CanSwitchQueue(-1))
        {
            ShowToast(_onlineSelection is not null ? "已经是第一章" : "已经是第一卷", 1300);
            return;
        }
        await SwitchBookAsync(-1);
        RestoreReaderFocus();
    }

    private async void NextQueueButton_Click(object sender, RoutedEventArgs e)
    {
        CloseReaderDrawer();
        if (!CanSwitchQueue(1))
        {
            ShowToast(_onlineSelection is not null ? "已经是最后一章" : "已经是最后一卷", 1300);
            return;
        }
        await SwitchBookAsync(1);
        RestoreReaderFocus();
    }

    // ================= 快捷键指南弹窗（? / F1） =================

    private void ShortcutsButton_Click(object sender, RoutedEventArgs e)
    {
        CloseReaderSettings();
        ToggleShortcutsOverlay();
    }

    private void ToggleShortcutsOverlay()
    {
        if (ShortcutsOverlay.Visibility == Visibility.Visible)
        {
            CloseShortcutsOverlay();
        }
        else
        {
            CloseJumpPageOverlay();
            CloseReaderDrawer();
            ShortcutsOverlay.Visibility = Visibility.Visible;
        }
    }

    private void CloseShortcutsOverlay()
    {
        if (ShortcutsOverlay.Visibility != Visibility.Visible) return;
        ShortcutsOverlay.Visibility = Visibility.Collapsed;
        RestoreReaderFocus();
    }

    private void ShortcutsBackdrop_Click(object sender, MouseButtonEventArgs e) => CloseShortcutsOverlay();
    private void CloseShortcuts_Click(object sender, RoutedEventArgs e) => CloseShortcutsOverlay();

    private bool IsAnyReaderOverlayOpen() =>
        ReaderSettingsOverlay.Visibility == Visibility.Visible ||
        JumpPageOverlay.Visibility == Visibility.Visible ||
        ReaderDrawerOverlay.Visibility == Visibility.Visible ||
        ShortcutsOverlay.Visibility == Visibility.Visible;

    // ================= 失败页内联重试 & 全屏返回 & 鼠标侧键 =================

    private void RetryPageButton_Click(object sender, RoutedEventArgs e)
    {
        ScheduleLayout();
        ShowToast("正在重新加载当前页…", 1200);
        RestoreReaderFocus();
    }

    private void FullscreenBackToLibrary_Click(object sender, RoutedEventArgs e)
    {
        if (_isFullScreen) ToggleFullScreen();
        LibraryButton_Click(sender, e);
    }

    private void ResumeReadingButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.HasDocument) return;
        ShowReader();
        if (_onlineSelection is not null) ScheduleLayout();
        RestoreReaderFocus();
    }

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.XButton1)
        {
            e.Handled = true;
            NavigateBackGlobal();
        }
        else if (e.ChangedButton == MouseButton.XButton2 && ReaderSurface.Visibility == Visibility.Visible && _viewModel.HasDocument)
        {
            e.Handled = true;
            Navigate(next: true);
        }
    }

    private void NavigateBackGlobal()
    {
        if (ReaderSettingsOverlay.Visibility == Visibility.Visible)
        {
            CloseReaderSettings();
            return;
        }
        if (ShortcutsOverlay.Visibility == Visibility.Visible)
        {
            CloseShortcutsOverlay();
            return;
        }
        if (JumpPageOverlay.Visibility == Visibility.Visible)
        {
            CloseJumpPageOverlay();
            return;
        }
        if (ReaderDrawerOverlay.Visibility == Visibility.Visible)
        {
            CloseReaderDrawer();
            return;
        }
        if (_isFullScreen)
        {
            ToggleFullScreen();
            return;
        }
        if (OnlineSurface.Visibility == Visibility.Visible && OnlineSurface.Content is Online.OnlineLibraryView browser)
        {
            browser.GoBack();
            return;
        }
        if (ReaderSurface.Visibility == Visibility.Visible && _viewModel.HasDocument)
        {
            LibraryButton_Click(this, new RoutedEventArgs());
            return;
        }
        if (LibrarySurface.Visibility == Visibility.Visible && _currentLibraryPath is not null)
        {
            _ = NavigateLibraryBackAsync();
        }
    }

    // ================= 拖放视觉遮罩 =================

    private void Window_DragEnter(object sender, DragEventArgs e) => UpdateDropOverlay(e);
    private void Window_DragOver(object sender, DragEventArgs e) => UpdateDropOverlay(e);

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
    }

    private void UpdateDropOverlay(DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop) &&
            e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } files)
        {
            e.Effects = DragDropEffects.Copy;
            var target = files[0];
            if (Directory.Exists(target) && !ImageComicDocument.DirectoryContainsImages(target))
            {
                DropOverlayTitle.Text = "松开即可添加为本地书库";
                DropOverlaySubtitle.Text = new DirectoryInfo(target).Name;
            }
            else
            {
                DropOverlayTitle.Text = "松开即可打开漫画";
                DropOverlaySubtitle.Text = Path.GetFileName(target);
            }
            DropOverlay.Visibility = Visibility.Visible;
            e.Handled = true;
            return;
        }

        e.Effects = DragDropEffects.None;
        DropOverlay.Visibility = Visibility.Collapsed;
    }
}
