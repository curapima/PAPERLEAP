using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using PAPERLEAP.Input;
using PAPERLEAP.Online;

namespace PAPERLEAP;

public partial class MainWindow
{
    private readonly GamepadInputMapper _gamepadMapper = new();
    private readonly CancellationTokenSource _gamepadCancellation = new();
    private int? _gamepadController;
    private Task? _gamepadPollingTask;
    private object? _gamepadSurface;

    private void StartGamepadPolling()
    {
        if (_gamepadPollingTask is not null) return;
        var token = _gamepadCancellation.Token;
        _gamepadPollingTask = Task.Run(async () =>
        {
            var source = new WindowsGamepadSource();
            int? lastController = null;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var sample = source.Read(Environment.TickCount64);
                    // Avoid waking the WPF UI Dispatcher 30 times/sec when no controller is connected.
                    if (sample.Controller is not null || lastController is not null)
                    {
                        lastController = sample.Controller;
                        await Dispatcher.InvokeAsync(() => ProcessGamepadSample(sample.Controller, sample.State),
                            DispatcherPriority.Background, token);
                    }

                    // Adaptive rate: 60Hz when connected for crisp input, 4Hz idle probe when disconnected.
                    await Task.Delay(sample.Controller is not null ? 16 : 250, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }, token);
    }

    private void ProcessGamepadSample(int? controller, GamepadState state)
    {
        if (_gamepadCancellation.IsCancellationRequested) return;
        if (_gamepadController != controller)
        {
            var wasConnected = _gamepadController is not null;
            _gamepadController = controller;
            _gamepadMapper.Reset();
            GamepadStatus.Text = controller is null ? "Xbox 未连接" : "Xbox 已连接";
            GamepadStatusBadge.Visibility = controller is null ? Visibility.Collapsed : Visibility.Visible;
            if (IsLoaded && (controller is not null || wasConnected))
            {
                ShowToast(controller is not null ? "Xbox 手柄已连接" : "Xbox 手柄已断开", 1600);
            }
        }
        var surface = OnlineSurface.Visibility == Visibility.Visible ? OnlineSurface.Content :
            LibrarySurface.Visibility == Visibility.Visible ? (object)LibrarySurface : ReaderSurface;
        if (_gamepadSurface != surface)
        {
            _gamepadSurface = surface;
            _gamepadMapper.Reset();
        }
        if (controller is null || !IsActive || !IsEnabled ||
            GetForegroundWindow() != new WindowInteropHelper(this).Handle)
        {
            _gamepadMapper.Reset();
            return;
        }

        var input = _gamepadMapper.Update(state, Environment.TickCount64);
        foreach (var command in input.Commands)
        {
            HandleGamepadCommand(command);
            // A return/confirm/menu transition must not apply other buttons to the new surface.
            if (command is GamepadCommand.Back or GamepadCommand.Confirm or GamepadCommand.FullScreen)
            {
                _gamepadMapper.Reset();
                return;
            }
        }
        if (ReaderSettingsOverlay.Visibility != Visibility.Visible) ScrollWithGamepad(input.ScrollX, input.ScrollY);
    }

    private void HandleGamepadCommand(GamepadCommand command)
    {
        var reading = ReaderSurface.Visibility == Visibility.Visible && _viewModel.HasDocument;
        if (ReaderSettingsOverlay.Visibility == Visibility.Visible)
        {
            if (command == GamepadCommand.Back) CloseReaderSettings();
            else if (FullScreenMarginSlider.IsKeyboardFocusWithin && command is GamepadCommand.Left or GamepadCommand.Right)
            {
                FullScreenMarginSlider.Value += (command == GamepadCommand.Left ? -1 : 1) * FullScreenMarginSlider.SmallChange;
            }
            else if (command == GamepadCommand.Confirm) ConfirmGamepadFocus();
            else if (command is GamepadCommand.Left or GamepadCommand.Right or GamepadCommand.Up or GamepadCommand.Down)
                MoveGamepadFocus(command);
            return;
        }
        if (command == GamepadCommand.Back)
        {
            if (FocusedGamepadComboBox() is { IsDropDownOpen: true } combo) combo.IsDropDownOpen = false;
            else if (_isFullScreen) ToggleFullScreen();
            else if (OnlineSurface.Visibility == Visibility.Visible && OnlineSurface.Content is OnlineLibraryView browser) browser.GoBack();
            else if (reading) LibraryButton_Click(this, new RoutedEventArgs());
            else if (LibrarySurface.Visibility == Visibility.Visible) _ = NavigateLibraryBackAsync();
            return;
        }

        if (!reading)
        {
            if (command == GamepadCommand.Confirm) ConfirmGamepadFocus();
            else if (command is GamepadCommand.Left or GamepadCommand.Right or GamepadCommand.Up or GamepadCommand.Down)
                MoveGamepadFocus(command);
            else if (command is GamepadCommand.Previous or GamepadCommand.Next)
                MoveGamepadFocus(command == GamepadCommand.Previous ? GamepadCommand.Left : GamepadCommand.Right);
            return;
        }

        switch (command)
        {
            case GamepadCommand.Left: NavigateSide(left: true); break;
            case GamepadCommand.Right: NavigateSide(left: false); break;
            case GamepadCommand.Previous: Navigate(next: false); break;
            case GamepadCommand.Next:
            case GamepadCommand.Confirm: Navigate(next: true); break;
            case GamepadCommand.Up: ScrollWithGamepad(0, -100); break;
            case GamepadCommand.Down: ScrollWithGamepad(0, 100); break;
            case GamepadCommand.ZoomIn: ChangeZoom(1.08); break;
            case GamepadCommand.ZoomOut: ChangeZoom(1 / 1.08); break;
            case GamepadCommand.FullScreen: ToggleFullScreen(); break;
            case GamepadCommand.Toolbar:
                if (_isFullScreen) SetReaderChromeVisible(!_isReaderChromeVisible);
                break;
            case GamepadCommand.Retry:
                ScheduleLayout();
                if (IsLoaded) ShowToast("正在重试当前页…", 1100);
                break;
            case GamepadCommand.ReaderMode:
                ToggleReaderModeWithFeedback();
                break;
        }
    }

    private void MoveGamepadFocus(GamepadCommand command)
    {
        if (FocusedGamepadComboBox() is { IsDropDownOpen: true } combo &&
            command is GamepadCommand.Up or GamepadCommand.Down)
        {
            if (combo.Items.Count > 0)
                combo.SelectedIndex = Math.Clamp(combo.SelectedIndex + (command == GamepadCommand.Up ? -1 : 1), 0, combo.Items.Count - 1);
            return;
        }
        var direction = command switch
        {
            GamepadCommand.Left => FocusNavigationDirection.Left,
            GamepadCommand.Right => FocusNavigationDirection.Right,
            GamepadCommand.Up => FocusNavigationDirection.Up,
            _ => FocusNavigationDirection.Down
        };
        if (Keyboard.FocusedElement is UIElement { IsVisible: true, IsEnabled: true } focused &&
            IsAncestorOf(focused))
            focused.MoveFocus(new TraversalRequest(direction));
        else
        {
            var surface = OnlineSurface.Visibility == Visibility.Visible ? (UIElement)OnlineSurface : LibrarySurface;
            surface.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }
        if (Keyboard.FocusedElement is FrameworkElement element) element.BringIntoView();
    }

    private void ConfirmGamepadFocus()
    {
        if (FocusedGamepadComboBox() is { } combo)
        {
            combo.IsDropDownOpen = !combo.IsDropDownOpen;
            if (!combo.IsDropDownOpen) combo.Focus();
            return;
        }
        if (Keyboard.FocusedElement is not UIElement { IsVisible: true, IsEnabled: true } focused || !IsAncestorOf(focused))
        {
            MoveGamepadFocus(GamepadCommand.Down);
            return;
        }
        if (OnlineSurface.Visibility == Visibility.Visible && OnlineSurface.Content is OnlineLibraryView browser &&
            browser.ConfirmGamepadSelection(focused)) return;
        if (focused is not FrameworkElement element) return;
        var peer = UIElementAutomationPeer.CreatePeerForElement(element);
        if (peer?.GetPattern(PatternInterface.Toggle) is IToggleProvider toggle) toggle.Toggle();
        else if (peer?.GetPattern(PatternInterface.Invoke) is IInvokeProvider invoke) invoke.Invoke();
        else if (focused is Expander expander) expander.IsExpanded = !expander.IsExpanded;
        else if (focused is ListBoxItem item)
        {
            item.IsSelected = true;
            if (item.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)) && Keyboard.FocusedElement != item)
                ConfirmGamepadFocus();
        }
    }

    private void ScrollWithGamepad(double x, double y)
    {
        if (x == 0 && y == 0) return;
        ScrollViewer? scroll;
        if (ReaderSurface.Visibility == Visibility.Visible) scroll = ReaderScrollViewer;
        else if (LibrarySurface.Visibility == Visibility.Visible)
        {
            StopLibraryScrollAnimation();
            scroll = GetActiveLibraryScrollViewer();
        }
        else
        {
            scroll = FindGamepadScrollViewer(Keyboard.FocusedElement as DependencyObject);
            if (scroll is null && OnlineSurface.Content is OnlineLibraryView browser)
                scroll = browser.GamepadScrollViewer;
        }
        scroll?.ScrollToHorizontalOffset(scroll.HorizontalOffset + x);
        scroll?.ScrollToVerticalOffset(scroll.VerticalOffset + y);
    }

    private static ScrollViewer? FindGamepadScrollViewer(DependencyObject? element)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is ScrollViewer scroll) return scroll;
        return null;
    }

    private static ComboBox? FocusedGamepadComboBox()
    {
        if (Keyboard.FocusedElement is ComboBox combo) return combo;
        if (Keyboard.FocusedElement is ComboBoxItem item)
            return ItemsControl.ItemsControlFromItemContainer(item) as ComboBox;
        return null;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
}
