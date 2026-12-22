using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using System.Windows.Input;
using System.Windows.Interop;
using System.Linq;
using System.Diagnostics;
using System.Threading.Tasks;
using Playnite.SDK.Events;

namespace PlayniteGameOverlay
{
    /// <summary>
    /// Attached selection state used to highlight the active overlay button even when the overlay
    /// window is non-activating (WS_EX_NOACTIVATE) and therefore has no WPF keyboard focus.
    /// </summary>
    public static class OverlayFocus
    {
        public static readonly DependencyProperty IsSelectedProperty =
            DependencyProperty.RegisterAttached(
                "IsSelected",
                typeof(bool),
                typeof(OverlayFocus),
                new PropertyMetadata(false));

        public static bool GetIsSelected(DependencyObject obj) => (bool)obj.GetValue(IsSelectedProperty);
        public static void SetIsSelected(DependencyObject obj, bool value) => obj.SetValue(IsSelectedProperty, value);
    }

    public partial class OverlayWindow : Window
    {
        private readonly Logger _logger;
        private readonly GameStateManager _gameStateManager;
        private readonly BatteryManager _batteryManager;

        private readonly DispatcherTimer clockTimer;
        private DispatcherTimer batteryUpdateTimer;
        private DispatcherTimer controllerTimer;

        private DateTime lastUpTime = DateTime.MinValue;
        private DateTime lastDownTime = DateTime.MinValue;
        private DateTime lastLeftTime = DateTime.MinValue;
        private DateTime lastRightTime = DateTime.MinValue;

        OverlaySettings Settings;

        public bool Active = false;
        public bool IsOverlayOpen => Active && IsVisible;

        private Button _selectedButton;
        private int _lastShortcutIndex = 0;
        private HwndSource _hwndSource;
        private IntPtr _targetGameHwnd = IntPtr.Zero;

        private bool KeepGameFocused => Settings?.KeepGameFocused ?? true;

        public OverlayWindowViewModel ViewModel { get; private set; }

        public OverlayWindow(OverlaySettings settings)
        {
            InitializeComponent();

            Settings = settings;

            // DWM composition (AllowsTransparency=False + full glass frame) so the overlay
            // composites over fullscreen games via DWM instead of a heavy layered window.
            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 0,
                ResizeBorderThickness = new Thickness(0),
                GlassFrameThickness = WindowChrome.GlassFrameCompleteThickness,
                UseAeroCaptionButtons = false
            });
            this.SourceInitialized += OverlayWindow_SourceInitialized;

            _logger = new Logger(settings?.DebugMode ?? false);
            _gameStateManager = new GameStateManager(_logger);
            _batteryManager = new BatteryManager();

            // Initialize ViewModel
            ViewModel = new OverlayWindowViewModel();
            this.DataContext = ViewModel;

            // Connect ViewModel events to handlers
            ViewModel.HideOverlayRequested += () => {
                this.Hide();
                FocusGameWindow();
            };
            ViewModel.ShowPlayniteRequested += (fullscreen) => {
                this.Hide();
                OnShowPlayniteRequested?.Invoke(); 
            };
            ViewModel.CloseGameRequested += () => {
                this.Hide();
                CloseGame(); 
            };
            ViewModel.ExecuteShortcutRequested += ExecuteShortcut;
            ViewModel.OpenAchievementListRequested += () => AchievementListRequested?.Invoke();
            ViewModel.CloseAchievementListRequested += CloseAchievementList;
            ViewModel.InstallUpdateRequested += () => UpdateInstallRequested?.Invoke();
            ViewModel.AchievementList.ItemsReplaced += OnAchievementItemsReplaced;

            // Hold-to-repeat for D-pad / stick scrolling in the achievement list
            listRepeatTimer = new DispatcherTimer(DispatcherPriority.Input);
            listRepeatTimer.Tick += ListRepeatTimer_Tick;

            // Initialize and start the clock timer
            clockTimer = new DispatcherTimer();
            clockTimer.Interval = TimeSpan.FromSeconds(1);
            clockTimer.Tick += UpdateClock;
            clockTimer.Start();

            InitializeBatteryDisplay();

            // Disable keyboard navigation
            this.PreviewKeyDown += OverlayWindow_PreviewKeyDown;

            // Initialize buttons and setup from settings
            ViewModel.DebugVisible = settings?.DebugMode ?? false;
            ViewModel.AspectRatio = settings?.AspectRatio ?? AspectRatio.Portrait;
            ViewModel.InitializeShortcutButtons(settings);
        }

        private void OverlayWindow_SourceInitialized(object sender, EventArgs e)
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
                return;

            _hwndSource = HwndSource.FromHwnd(hwnd);
            if (_hwndSource != null)
            {
                if (_hwndSource.CompositionTarget != null)
                    _hwndSource.CompositionTarget.BackgroundColor = Colors.Transparent;
                _hwndSource.AddHook(WndProc);
            }

            WindowHelper.ApplyDwmTransparency(hwnd);
            WindowHelper.ApplyOverlayWindowStyles(hwnd, KeepGameFocused);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WindowHelper.WM_MOUSEACTIVATE && KeepGameFocused)
            {
                // Allow mouse clicks on overlay controls without ever taking foreground focus from the game.
                handled = true;
                return new IntPtr(WindowHelper.MA_NOACTIVATE);
            }

            if (msg == WindowHelper.WM_DWMCOMPOSITIONCHANGED)
            {
                WindowHelper.ApplyDwmTransparency(hwnd);
            }

            return IntPtr.Zero;
        }

        private void InitializeBatteryDisplay()
        {
            if (!_batteryManager.HasBattery)
            {
                ViewModel.HasBattery = false;
            }
            else
            {
                ViewModel.HasBattery = true;
                UpdateBattery(null, EventArgs.Empty);
                batteryUpdateTimer = new DispatcherTimer();
                batteryUpdateTimer.Interval = TimeSpan.FromSeconds(60);
                batteryUpdateTimer.Tick += UpdateBattery;
                batteryUpdateTimer.Start();
            }
        }

        private void UpdateBattery(object sender, EventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                var batteryStatus = _batteryManager.GetStatus();
                ViewModel.BatteryPercentage = ((int)batteryStatus.Percentage*100);
            });
        }

        private void UpdateClock(object sender, EventArgs e)
        {
            Dispatcher.Invoke(() =>
            {
                // Update session time if game is active
                ViewModel.UpdateSessionTime();
                ViewModel.UpdateCurrentTime();
            });
        }

        public void UpdateGameOverlay(GameOverlayData gameData)
        {
            Dispatcher.Invoke(() =>
            {
                ViewModel.UpdateFromGameOverlayData(gameData);

                if (ViewModel.DebugVisible)
                {
                    if (gameData == null)
                    {
                        ViewModel.UpdateDebugInfo("No active game");
                    }
                    else
                    {
                        ViewModel.UpdateDebugInfo($"DEBUG INFO:\n" +
                            $"Game: {gameData.GameName}\n" +
                            $"PID: {gameData.ProcessId}\n" +
                            $"Start Time: {gameData.GameStartTime}");
                    }
                }
            });
        }

        private void CloseGame()
        {
            _gameStateManager.CloseGame(CreateGameOverlayDataFromViewModel());
            this.Hide();
        }

        // Delay between hiding the overlay and sending a keyboard shortcut, so the
        // game window has regained focus (for example an NVIDIA App hotkey).
        private const int KbdShortcutDelayMs = 200;

        public void CloseToGame()
        {
            this.Hide();
            FocusGameWindow();
        }

        private void FocusGameWindow()
        {
            try
            {
                IntPtr gameHwnd = IntPtr.Zero;
                if (ViewModel.IsGameRunning)
                {
                    var proc = FindProcessById(ViewModel.ProcessId);
                    if (proc != null && proc.MainWindowHandle != IntPtr.Zero)
                        gameHwnd = proc.MainWindowHandle;
                }
                if (gameHwnd == IntPtr.Zero)
                    gameHwnd = _targetGameHwnd;

                if (gameHwnd != IntPtr.Zero)
                {
                    // In non-activating mode the game normally kept focus; avoid redundant SetForegroundWindow calls.
                    if (KeepGameFocused && !WindowHelper.IsIconic(gameHwnd) && WindowHelper.GetForegroundWindow() == gameHwnd)
                        return;

                    if (WindowHelper.IsIconic(gameHwnd))
                    {
                        WindowHelper.ShowWindow(gameHwnd, WindowHelper.SW_RESTORE);
                    }
                    WindowHelper.SetForegroundWindow(gameHwnd);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error focusing game window: {ex.Message}");
            }
        }

        private async void ExecuteShortcut(ShortcutButtonViewModel btn)
        {
            try
            {
                switch (btn.Type)
                {
                    case ShortcutType.Gallery:
                        ButtonActions.OpenCapturesFolder(btn.ShortcutCommand);
                        break;
                    case ShortcutType.Browser:
                        ButtonActions.OpenWebBrowser(btn.ShortcutCommand);
                        break;
                    case ShortcutType.KbdShortcut:
                        // hide, give focus back to the game, wait a bit, then execute shortcut
                        this.Hide();
                        FocusGameWindow();
                        await Task.Delay(KbdShortcutDelayMs);
                        ButtonActions.ExecuteKbdShortcut(btn.ShortcutCommand);
                        return;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error executing shortcut '{btn?.Title}': {ex.Message}");
            }

            // Return to game after executing other shortcuts
            this.Hide();
        }

        private GameOverlayData CreateGameOverlayDataFromViewModel()
        {
            // Create a GameOverlayData object from the ViewModel
            return new GameOverlayData
            {
                GameName = ViewModel.GameTitle,
                ProcessId = ViewModel.ProcessId,
                GameStartTime = ViewModel.SessionStartTime,
                Playtime = ViewModel.TotalPlaytime,
                CoverImagePath = ViewModel.CoverImagePath
                // Add other properties as needed
            };
        }

        public void ShowOverlay(IntPtr targetGameHwnd = default(IntPtr))
        {
            _targetGameHwnd = targetGameHwnd;
            Active = true;
            // Resume timers and immediately update
            ResumeTimers();

            // Update immediately
            UpdateClock(null, EventArgs.Empty);
            UpdateBattery(null, EventArgs.Empty);

            // Show the window
            Dispatcher.Invoke(() =>
            {
                bool noActivate = KeepGameFocused;
                this.ShowActivated = !noActivate;

                // Ensure handle exists so WS_EX_NOACTIVATE, DWM glass and monitor bounds are set before first paint.
                IntPtr hwnd = new WindowInteropHelper(this).EnsureHandle();
                WindowHelper.ApplyOverlayWindowStyles(hwnd, noActivate);
                WindowHelper.ApplyDwmTransparency(hwnd);

                ApplyMonitorDipBounds(hwnd, targetGameHwnd);

                this.Show();
                WindowHelper.PositionOverlayOnMonitor(hwnd, targetGameHwnd, noActivate);

                if (!noActivate)
                {
                    this.Activate();
                    ForceFocusOverlay();
                }

                // Select the first button when showing overlay
                SelectButton(ReturnToGameButton);
            });
        }

        private void ApplyMonitorDipBounds(IntPtr overlayHwnd, IntPtr targetGameHwnd)
        {
            if (!WindowHelper.TryGetMonitorRect(targetGameHwnd, out WindowHelper.RECT rc))
                return;

            Matrix fromDevice = Matrix.Identity;
            var source = HwndSource.FromHwnd(overlayHwnd);
            if (source?.CompositionTarget != null)
                fromDevice = source.CompositionTarget.TransformFromDevice;

            Point topLeft = fromDevice.Transform(new Point(rc.Left, rc.Top));
            Point bottomRight = fromDevice.Transform(new Point(rc.Right, rc.Bottom));

            this.Left = topLeft.X;
            this.Top = topLeft.Y;
            this.Width = Math.Max(1, bottomRight.X - topLeft.X);
            this.Height = Math.Max(1, bottomRight.Y - topLeft.Y);
        }

        public void ForceFocusOverlay()
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            WindowHelper.ForceFocusWindow(hwnd);
        }

        private void ResumeTimers()
        {
            Dispatcher.Invoke(() =>
            {
                clockTimer.Start();

                if (batteryUpdateTimer != null)
                {
                    batteryUpdateTimer.Start();
                }

                if (controllerTimer != null)
                {
                    controllerTimer.Start();
                }
            });
        }

        private void PauseTimers()
        {
            Dispatcher.Invoke(() =>
            {
                clockTimer.Stop();

                if (batteryUpdateTimer != null)
                {
                    batteryUpdateTimer.Stop();
                }

                if (controllerTimer != null)
                {
                    controllerTimer.Stop();
                }
            });
        }

        private Process FindProcessById(int processId)
        {
            try
            {
                return Process.GetProcessById(processId);
            }
            catch
            {
                return null;
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            if (_hwndSource != null)
            {
                _hwndSource.RemoveHook(WndProc);
                _hwndSource = null;
            }

            // Close the achievement list first so the plugin resumes a suspended game
            CloseAchievementList();

            // Stop timers
            PauseTimers();

            OverlayHidden?.Invoke();

            base.OnClosed(e);
        }

        public new void Hide()
        {
            // Hiding the overlay always closes the achievement list
            CloseAchievementList();

            Active = false;
            // Pause timers when hiding
            PauseTimers();

            // Call base Hide method
            Dispatcher.Invoke(() =>
            {
                SelectButton(null);
                base.Hide();
            });

            // Notify plugin synchronously after hiding so any suspended game resumes before shortcuts/close run
            OverlayHidden?.Invoke();
        }

        // Navigation methods for the OverlayWindow class
        private void OverlayWindow_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (ViewModel.IsAchievementListOpen)
            {
                HandleAchievementListKey(e);
                return;
            }

            // List of keys to block
            var blockedKeys = new[]
            {
                System.Windows.Input.Key.Tab,
                System.Windows.Input.Key.Left,
                System.Windows.Input.Key.Right,
                System.Windows.Input.Key.Up,
                System.Windows.Input.Key.Down
            };

            if (blockedKeys.Contains(e.Key))
            {
                e.Handled = true; // Prevent navigation
            }
        }

        private void SelectButton(Button button)
        {
            if (_selectedButton != null)
                OverlayFocus.SetIsSelected(_selectedButton, false);

            _selectedButton = button;

            if (_selectedButton != null)
            {
                OverlayFocus.SetIsSelected(_selectedButton, true);
                if (!KeepGameFocused && IsActive)
                    _selectedButton.Focus();
            }
        }

        private List<Button> GetLeftColumnButtons()
        {
            var list = new List<Button> { ReturnToGameButton, ShowPlayniteButton, CloseGameButton };
            if (AchievementPanel != null && AchievementPanel.Visibility == Visibility.Visible)
                list.Add(AchievementPanel);
            return list;
        }

        private List<Button> GetShortcutButtons()
        {
            var result = new List<Button>();
            if (ShortcutButtonsControl == null || !ViewModel.ShowShortcutButtons)
                return result;

            ShortcutButtonsControl.UpdateLayout();
            int count = ShortcutButtonsControl.Items.Count;
            for (int i = 0; i < count; i++)
            {
                var container = ShortcutButtonsControl.ItemContainerGenerator.ContainerFromIndex(i);
                var btn = FindVisualChild<Button>(container);
                if (btn != null && btn.IsVisible)
                    result.Add(btn);
            }
            return result;
        }

        private static T FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            if (parent == null)
                return null;
            if (parent is T direct)
                return direct;

            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                var found = FindVisualChild<T>(child);
                if (found != null)
                    return found;
            }
            return null;
        }

        private Button EnsureSelectedButton(List<Button> leftCol, List<Button> shortcuts)
        {
            if (_selectedButton != null && (leftCol.Contains(_selectedButton) || shortcuts.Contains(_selectedButton)))
                return _selectedButton;

            var first = leftCol.FirstOrDefault() ?? shortcuts.FirstOrDefault();
            SelectButton(first);
            return first;
        }

        // Focus navigation methods for controller & keyboard support (works with or without window activation)
        public void FocusDown()
        {
            Dispatcher.Invoke(() =>
            {
                var leftCol = GetLeftColumnButtons();
                var shortcuts = GetShortcutButtons();
                var current = EnsureSelectedButton(leftCol, shortcuts);
                if (current == null)
                    return;

                int leftIdx = leftCol.IndexOf(current);
                if (leftIdx >= 0)
                {
                    if (leftIdx + 1 < leftCol.Count)
                    {
                        SelectButton(leftCol[leftIdx + 1]);
                    }
                    else if (shortcuts.Count > 0)
                    {
                        int idx = Math.Max(0, Math.Min(_lastShortcutIndex, shortcuts.Count - 1));
                        SelectButton(shortcuts[idx]);
                    }
                    else
                    {
                        SelectButton(leftCol[0]);
                    }
                }
                else
                {
                    // From the shortcut bar, wrap back to the top button
                    SelectButton(leftCol[0]);
                }
            });
        }

        public void FocusUp()
        {
            Dispatcher.Invoke(() =>
            {
                var leftCol = GetLeftColumnButtons();
                var shortcuts = GetShortcutButtons();
                var current = EnsureSelectedButton(leftCol, shortcuts);
                if (current == null)
                    return;

                int leftIdx = leftCol.IndexOf(current);
                if (leftIdx >= 0)
                {
                    if (leftIdx > 0)
                    {
                        SelectButton(leftCol[leftIdx - 1]);
                    }
                    else if (shortcuts.Count > 0)
                    {
                        int idx = Math.Max(0, Math.Min(_lastShortcutIndex, shortcuts.Count - 1));
                        SelectButton(shortcuts[idx]);
                    }
                    else
                    {
                        SelectButton(leftCol[leftCol.Count - 1]);
                    }
                }
                else
                {
                    // From the shortcut bar, move up to the bottom of the left column
                    SelectButton(leftCol[leftCol.Count - 1]);
                }
            });
        }

        public void FocusLeft()
        {
            Dispatcher.Invoke(() =>
            {
                var leftCol = GetLeftColumnButtons();
                var shortcuts = GetShortcutButtons();
                var current = EnsureSelectedButton(leftCol, shortcuts);
                if (current == null)
                    return;

                int scIdx = shortcuts.IndexOf(current);
                if (scIdx >= 0 && shortcuts.Count > 0)
                {
                    int next = scIdx > 0 ? scIdx - 1 : shortcuts.Count - 1;
                    _lastShortcutIndex = next;
                    SelectButton(shortcuts[next]);
                }
            });
        }

        public void FocusRight()
        {
            Dispatcher.Invoke(() =>
            {
                var leftCol = GetLeftColumnButtons();
                var shortcuts = GetShortcutButtons();
                var current = EnsureSelectedButton(leftCol, shortcuts);
                if (current == null)
                    return;

                int scIdx = shortcuts.IndexOf(current);
                if (scIdx >= 0 && shortcuts.Count > 0)
                {
                    int next = (scIdx + 1) % shortcuts.Count;
                    _lastShortcutIndex = next;
                    SelectButton(shortcuts[next]);
                }
            });
        }

        public void ClickFocusedElement()
        {
            Dispatcher.Invoke(() =>
            {
                var button = _selectedButton ?? Keyboard.FocusedElement as Button;
                if (button != null)
                {
                    _logger.Log($"Clicking button: {button.Name}", "SDL_NAV");

                    if (button.Command != null && button.Command.CanExecute(button.CommandParameter))
                    {
                        button.Command.Execute(button.CommandParameter);
                    }
                    else
                    {
                        RoutedEventArgs args = new RoutedEventArgs(Button.ClickEvent);
                        button.RaiseEvent(args);
                    }
                }
                else
                {
                    _logger.Log("No selected button to click", "SDL_NAV");
                }
            });
        }

        /// <summary>
        /// Handles keyboard navigation dispatched from GlobalKeyboardHook while the overlay is open
        /// without foreground focus (so arrow keys / Enter / Esc still work on a keyboard).
        /// </summary>
        public void HandleGlobalKey(System.Windows.Forms.Keys key, bool shiftPressed)
        {
            Dispatcher.Invoke(() =>
            {
                if (!IsOverlayOpen)
                    return;

                if (ViewModel.IsAchievementListOpen)
                {
                    var list = ViewModel.AchievementList;
                    switch (key)
                    {
                        case System.Windows.Forms.Keys.Up: MoveListSelection(-1); break;
                        case System.Windows.Forms.Keys.Down: MoveListSelection(1); break;
                        case System.Windows.Forms.Keys.PageUp: MoveListSelection(-ListPageSize()); break;
                        case System.Windows.Forms.Keys.PageDown: MoveListSelection(ListPageSize()); break;
                        case System.Windows.Forms.Keys.Home: SelectListIndex(0); break;
                        case System.Windows.Forms.Keys.End: SelectListIndex(AchievementListBox.Items.Count - 1); break;
                        case System.Windows.Forms.Keys.Left: list.CycleFilter(-1); break;
                        case System.Windows.Forms.Keys.Right: list.CycleFilter(1); break;
                        case System.Windows.Forms.Keys.Tab: list.CycleFilter(shiftPressed ? -1 : 1); break;
                        case System.Windows.Forms.Keys.H: list.RevealHidden = !list.RevealHidden; break;
                        case System.Windows.Forms.Keys.Back:
                        case System.Windows.Forms.Keys.Escape:
                            CloseAchievementList();
                            break;
                    }
                    return;
                }

                switch (key)
                {
                    case System.Windows.Forms.Keys.Up: FocusUp(); break;
                    case System.Windows.Forms.Keys.Down: FocusDown(); break;
                    case System.Windows.Forms.Keys.Left: FocusLeft(); break;
                    case System.Windows.Forms.Keys.Right: FocusRight(); break;
                    case System.Windows.Forms.Keys.Return:
                    case System.Windows.Forms.Keys.Space:
                        ClickFocusedElement();
                        break;
                    case System.Windows.Forms.Keys.Back:
                    case System.Windows.Forms.Keys.Escape:
                        Hide();
                        FocusGameWindow();
                        break;
                }
            });
        }

        #region Achievement list view

        // Event raised when the user activates the achievement panel (plugin loads data and calls OpenAchievementList)
        public event Action AchievementListRequested;
        // Raised whenever the achievement list closes, whatever the reason (plugin resumes the game)
        public event Action AchievementListClosed;

        private readonly DispatcherTimer listRepeatTimer;
        private ControllerInput? heldListButton;
        private int heldListStep;

        private const int RepeatInitialDelayMs = 350;
        private const int RepeatItemIntervalMs = 70;
        private const int RepeatPageIntervalMs = 220;

        public bool IsAchievementListOpen => ViewModel.IsAchievementListOpen;

        /// <summary>Shows the in-overlay list layer for the given achievements (data is loaded by the caller only now).</summary>
        public void OpenAchievementList(string gameName, System.Collections.Generic.IList<AchievementData> achievements)
        {
            Dispatcher.Invoke(() =>
            {
                StopListRepeat();
                ViewModel.GamePauseStatus = null;
                ViewModel.AchievementList.Load(gameName, achievements);
                ViewModel.IsAchievementListOpen = true;
                SelectListIndex(0);
                if (!KeepGameFocused && IsActive)
                    AchievementListBox.Focus();
                _logger.Log($"Achievement list opened: {ViewModel.AchievementList.TotalCount} items", "ACH_LIST");
            });
        }

        /// <summary>Closes the list layer and returns to the main overlay. Safe to call at any time.</summary>
        public void CloseAchievementList()
        {
            Dispatcher.Invoke(() =>
            {
                StopListRepeat();
                if (!ViewModel.IsAchievementListOpen)
                    return;
                try
                {
                    ViewModel.IsAchievementListOpen = false;
                    ViewModel.GamePauseStatus = null;
                    ViewModel.AchievementList.Clear();
                    if (IsVisible)
                    {
                        SelectButton(AchievementPanel.IsVisible ? AchievementPanel : ReturnToGameButton);
                    }
                    _logger.Log("Achievement list closed", "ACH_LIST");
                }
                finally
                {
                    AchievementListClosed?.Invoke();
                }
            });
        }

        public void SetGamePauseStatus(string status)
        {
            Dispatcher.Invoke(() => ViewModel.GamePauseStatus = ViewModel.IsAchievementListOpen ? status : null);
        }

        /// <summary>
        /// Controller input while the list is open. Called for presses AND releases (releases stop hold-to-repeat).
        /// D-pad/left stick/right stick up-down: previous/next item (repeats while held);
        /// left/right: page up/down; LB/RB: previous/next filter; X: next filter; Y: reveal/hide secret
        /// descriptions; LT/RT: first/last item; B: back to the main overlay.
        /// </summary>
        public void HandleAchievementListInput(ControllerInput button, bool pressed)
        {
            Dispatcher.Invoke(() =>
            {
                if (!ViewModel.IsAchievementListOpen)
                    return;

                int step;
                if (TryGetNavStep(button, out step))
                {
                    if (pressed)
                    {
                        heldListButton = button;
                        heldListStep = step;
                        MoveListSelection(step);
                        listRepeatTimer.Interval = TimeSpan.FromMilliseconds(RepeatInitialDelayMs);
                        listRepeatTimer.Start();
                    }
                    else if (heldListButton == button)
                    {
                        StopListRepeat();
                    }
                    return;
                }

                if (!pressed)
                    return;

                switch (button)
                {
                    case ControllerInput.B:
                        _logger.Log("B pressed - closing achievement list", "ACH_LIST");
                        CloseAchievementList();
                        break;
                    case ControllerInput.X:
                    case ControllerInput.RightShoulder:
                        ViewModel.AchievementList.CycleFilter(+1);
                        break;
                    case ControllerInput.LeftShoulder:
                        ViewModel.AchievementList.CycleFilter(-1);
                        break;
                    case ControllerInput.Y:
                        ViewModel.AchievementList.RevealHidden = !ViewModel.AchievementList.RevealHidden;
                        break;
                    case ControllerInput.TriggerLeft:
                        SelectListIndex(0);
                        break;
                    case ControllerInput.TriggerRight:
                        SelectListIndex(AchievementListBox.Items.Count - 1);
                        break;
                }
            });
        }

        private bool TryGetNavStep(ControllerInput button, out int step)
        {
            switch (button)
            {
                case ControllerInput.DPadUp:
                case ControllerInput.LeftStickUp:
                case ControllerInput.RightStickUp:
                    step = -1; return true;
                case ControllerInput.DPadDown:
                case ControllerInput.LeftStickDown:
                case ControllerInput.RightStickDown:
                    step = 1; return true;
                case ControllerInput.DPadLeft:
                case ControllerInput.LeftStickLeft:
                    step = -ListPageSize(); return true;
                case ControllerInput.DPadRight:
                case ControllerInput.LeftStickRight:
                    step = ListPageSize(); return true;
                default:
                    step = 0; return false;
            }
        }

        private void ListRepeatTimer_Tick(object sender, EventArgs e)
        {
            if (!ViewModel.IsAchievementListOpen || heldListButton == null)
            {
                StopListRepeat();
                return;
            }
            listRepeatTimer.Interval = TimeSpan.FromMilliseconds(Math.Abs(heldListStep) > 1 ? RepeatPageIntervalMs : RepeatItemIntervalMs);
            // Stops by itself at the top/bottom (also guards against a lost "released" event)
            if (!MoveListSelection(heldListStep))
                StopListRepeat();
        }

        private void StopListRepeat()
        {
            heldListButton = null;
            listRepeatTimer?.Stop();
        }

        private int ListPageSize()
        {
            var h = AchievementListBox.ActualHeight;
            return Math.Max(1, (int)(h / 96) - 1);
        }

        private bool MoveListSelection(int step)
        {
            int count = AchievementListBox.Items.Count;
            if (count == 0) return false;
            int current = AchievementListBox.SelectedIndex;
            int next = current < 0 ? 0 : Math.Max(0, Math.Min(count - 1, current + step));
            if (next == current) return false;
            SelectListIndex(next);
            return true;
        }

        private void SelectListIndex(int index)
        {
            int count = AchievementListBox.Items.Count;
            if (count == 0 || index < 0) return;
            if (index >= count) index = count - 1;
            AchievementListBox.SelectedIndex = index;
            AchievementListBox.ScrollIntoView(AchievementListBox.Items[index]);
        }

        private void OnAchievementItemsReplaced()
        {
            // New filter / data: start from the top
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (ViewModel.IsAchievementListOpen)
                    SelectListIndex(0);
            }));
        }

        /// <summary>Keyboard (e.g. the Rii mini keyboard) while the list is open.</summary>
        private void HandleAchievementListKey(System.Windows.Input.KeyEventArgs e)
        {
            var list = ViewModel.AchievementList;
            switch (e.Key)
            {
                case Key.Up: MoveListSelection(-1); break;
                case Key.Down: MoveListSelection(1); break;
                case Key.PageUp: MoveListSelection(-ListPageSize()); break;
                case Key.PageDown: MoveListSelection(ListPageSize()); break;
                case Key.Home: SelectListIndex(0); break;
                case Key.End: SelectListIndex(AchievementListBox.Items.Count - 1); break;
                case Key.Left: list.CycleFilter(-1); break;
                case Key.Right: list.CycleFilter(1); break;
                case Key.Tab: list.CycleFilter((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1); break;
                case Key.H: list.RevealHidden = !list.RevealHidden; break;
                case Key.Back:
                case Key.Escape:   // normally already handled by the global hook in the plugin
                    CloseAchievementList();
                    break;
                default:
                    return;
            }
            e.Handled = true;
        }

        #endregion

        // Event to request showing Playnite (to be handled by the plugin)
        public event Action OnShowPlayniteRequested;
        // Event to request showing the Overlay (to be handled by the plugin)
        public event Action OnShowOverlayRequested;
        // Raised synchronously whenever the overlay hides or closes (plugin resumes a suspended game)
        public event Action OverlayHidden;
        // Raised when the user clicks the update pill in the overlay to download & install the update
        public event Action UpdateInstallRequested;
    }
}