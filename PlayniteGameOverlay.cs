using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Input;
using Playnite.SDK;
using Playnite.SDK.Events;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using System.ComponentModel;

namespace PlayniteGameOverlay
{
    public class PlayniteGameOverlay : GenericPlugin
    {
        private static readonly ILogger logger = LogManager.GetLogger();

        private OverlaySettings settings;

        private GameOverlayData GameOverlayData;

        private OverlayWindow overlayWindow;
        private IPlayniteAPI playniteAPI;
        private GlobalKeyboardHook keyboardHook;

        private ControllerState controllerState = new ControllerState();

        public override Guid Id { get; } = Guid.Parse("fc70f846-3640-46f0-9f86-5f0b991ca4aa");

        DateTime gameStarted;

        // Overlay views (achievement list) + game pause
        private readonly GameProcessSuspender suspender = new GameProcessSuspender(logger);
        private System.Windows.Threading.DispatcherTimer suspendWatchdog;
        private Game overlayGame;                    // game the overlay was last shown/started for
        private int overlayGameProcessId = -1;       // game process detected by the overlay (FindRunningGameProcess)
        private int lastStartedProcessId = -1;       // OnGameStartedEventArgs.StartedProcessId
        private int foregroundPidBeforeOverlay = -1; // owner of the foreground window right before the overlay opened
        private volatile bool isOverlayOpenForHook = false;
        private volatile bool isAchListOpenForHook = false;

        // Update checker (GitHub Releases, 24h cache)
        private UpdateChecker updateChecker;
        private UpdateCheckResult lastUpdateResult;
        private UpdateCheckResult simulatedUpdateResult;
        private int updateCheckInFlight = 0;
        private int updateInstallInFlight = 0;

        // Achievement integrations
        // Preferred: "Playnite Achievements" (Justin Delano), read-only from its SQLite cache.
        // Fallback: SuccessStory JSON files.
        private bool isPlayniteAchievementsAvailable = false;
        private bool isSuccessStoryAvailable = false;
        private Guid successStoryId = Guid.Parse("cebe6d32-8c46-4459-b993-5a5189d60788"); // SuccessStory plugin ID

        private void CheckAchievementProviders()
        {
            try
            {
                var plugins = playniteAPI.Addons.Plugins;
                isPlayniteAchievementsAvailable = plugins.Any(p => p.Id == PlayniteAchievementsReader.PluginId);
                isSuccessStoryAvailable = plugins.Any(p => p.Id == successStoryId);

                if (isPlayniteAchievementsAvailable)
                {
                    PlayniteAchievementsReader.PreloadNative(playniteAPI.Paths.ApplicationPath, m => logger.Warn(m));
                }

                log($"Achievement providers: PlayniteAchievements={isPlayniteAchievementsAvailable}, SuccessStory={isSuccessStoryAvailable}");
            }
            catch (Exception ex)
            {
                log($"Error checking for achievement plugins: {ex.Message}", "ERROR");
                isPlayniteAchievementsAvailable = false;
                isSuccessStoryAvailable = false;
            }
        }


        // Controller input.
        // Playnite raises OnControllerButtonStateChanged only from its Fullscreen app, so up to 1.0.0 the
        // controller did nothing in Desktop Mode. XInput pads are now read directly by
        // XInputControllerListener (Desktop, Fullscreen and while a game has the focus); the Playnite
        // events are still used for pads XInput cannot see (e.g. a DualSense without Steam Input) in Fullscreen.
        private XInputControllerListener xinputListener;
        private bool shortcutArmed = true;                 // re-armed once a button of the shortcut is released
        private DateTime lastShortcutTime = DateTime.MinValue;
        private const int ShortcutCooldownMs = 600;

        public override void OnControllerButtonStateChanged(OnControllerButtonStateChangedArgs args)
        {
            if (args == null)
                return;

            // The same XInput pad is reported again by Playnite Fullscreen: skip it so nothing fires twice.
            if (xinputListener != null && xinputListener.HasActiveController)
                return;

            QueueControllerInput(args.Button, args.State == ControllerInputState.Pressed, "SDL");
        }

        private void OnXInputButtonChanged(ControllerInput button, bool pressed)
        {
            QueueControllerInput(button, pressed, "XINPUT");
        }

        private void StartControllerListener()
        {
            try
            {
                if (xinputListener == null)
                {
                    xinputListener = new XInputControllerListener(logger);
                    xinputListener.ButtonChanged += OnXInputButtonChanged;
                }
                xinputListener.Start();
            }
            catch (Exception ex)
            {
                logger.Error($"Could not start the XInput controller listener: {ex}");
            }
        }

        private void StopControllerListener()
        {
            try
            {
                if (xinputListener != null)
                {
                    xinputListener.ButtonChanged -= OnXInputButtonChanged;
                    xinputListener.Dispose();
                    xinputListener = null;
                }
            }
            catch (Exception ex)
            {
                logger.Warn($"Error stopping the XInput controller listener: {ex.Message}");
            }
        }

        // Both sources end up here; the actual handling always runs on the UI thread, in arrival order.
        private void QueueControllerInput(ControllerInput button, bool pressed, string source)
        {
            var app = System.Windows.Application.Current;
            if (app == null)
                return;
            app.Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    HandleControllerInput(button, pressed, source);
                }
                catch (Exception ex)
                {
                    logger.Error($"Error handling controller input {button} ({source}): {ex}");
                }
            }));
        }

        // Buttons currently held, across all pads and both input sources (UI thread only).
        private readonly HashSet<ControllerInput> heldButtons = new HashSet<ControllerInput>();

        private void HandleControllerInput(ControllerInput button, bool pressed, string source)
        {
            var mostRecentPress = controllerState.Update(button, pressed);
            if (pressed)
                heldButtons.Add(button);
            else
                heldButtons.Remove(button);

            var combo = Settings.GetShortcutButtons();
            bool isComboButton = Array.IndexOf(combo, button) >= 0;

            // Re-arm the shortcut once one of its buttons is released, so holding it never toggles repeatedly.
            if (!pressed && isComboButton)
                shortcutArmed = true;

            bool comboFired = pressed && isComboButton && combo.Length > 0 &&
                              combo.All(b => heldButtons.Contains(b)) && TryConsumeShortcut();

            if (overlayWindow == null)
                return;

            if (overlayWindow.IsOverlayOpen)
            {
                // Log all controller actions
                log($"Window Recieved {(pressed ? "Pressed" : "Released")}: {button} ({source})", "CTRL_INPUT");

                // The shortcut also closes the overlay (and the achievement list with it)
                if (comboFired)
                {
                    log($"Controller shortcut {Settings.ShortcutDisplayText} - hiding overlay", "CTRL_NAV");
                    overlayWindow.CloseToGame();
                    return;
                }

                // Achievement list view has its own controls (needs releases too, for hold-to-repeat)
                if (overlayWindow.IsAchievementListOpen)
                {
                    overlayWindow.HandleAchievementListInput(button, pressed);
                    return;
                }

                // ignore releases
                if (mostRecentPress == null)
                    return;

                switch (mostRecentPress)
                {
                    case ControllerInput.DPadUp:
                    case ControllerInput.LeftStickUp:
                        log("Navigating UP", "CTRL_NAV");
                        overlayWindow.FocusUp();
                        break;
                    case ControllerInput.DPadDown:
                    case ControllerInput.LeftStickDown:
                        log("Navigating DOWN", "CTRL_NAV");
                        overlayWindow.FocusDown();
                        break;
                    case ControllerInput.DPadLeft:
                    case ControllerInput.LeftStickLeft:
                        log("Navigating LEFT", "CTRL_NAV");
                        overlayWindow.FocusLeft();
                        break;
                    case ControllerInput.DPadRight:
                    case ControllerInput.LeftStickRight:
                        log("Navigating RIGHT", "CTRL_NAV");
                        overlayWindow.FocusRight();
                        break;
                    case ControllerInput.A:
                        log("Button A pressed - clicking focused element", "CTRL_NAV");
                        overlayWindow.ClickFocusedElement();
                        break;
                    case ControllerInput.B:
                        log("Button B pressed - Hiding overlay", "CTRL_NAV");
                        overlayWindow.CloseToGame();
                        break;
                }
                return;
            }

            if (!comboFired)
                return;

            log($"Controller shortcut {Settings.ShortcutDisplayText} pressed ({source})", "CTRL_INPUT");

            var runningGame = playniteAPI.Database.Games.FirstOrDefault(g => g.IsRunning);
            if (runningGame != null)
            {
                if (overlayWindow.IsOverlayOpen)
                    overlayWindow.CloseToGame();
                else
                    ShowGameOverlay(runningGame);
            }
            else
            {
                // No game running: bring Playnite to the front in the mode it is running in
                // (Fullscreen keeps the 1.0.0 behavior; Desktop is no longer switched to Fullscreen).
                ShowPlaynite(playniteAPI.ApplicationInfo.Mode == ApplicationMode.Fullscreen);
            }
        }

        // Debounce: one toggle per press of the combo, and never two within the cooldown.
        private bool TryConsumeShortcut()
        {
            if (!shortcutArmed || (DateTime.UtcNow - lastShortcutTime).TotalMilliseconds < ShortcutCooldownMs)
                return false;
            shortcutArmed = false;
            lastShortcutTime = DateTime.UtcNow;
            return true;
        }

        public PlayniteGameOverlay(IPlayniteAPI api) : base(api)
        {
            playniteAPI = api;
            Properties = new GenericPluginProperties { HasSettings = true };

            // Safety nets: never leave a game suspended if Playnite exits or crashes.
            AppDomain.CurrentDomain.ProcessExit += (s, e) => suspender.ResumeAll("Playnite process exit");
            AppDomain.CurrentDomain.UnhandledException += (s, e) => suspender.ResumeAll("unhandled exception");
        }

        public override void OnApplicationStarted(OnApplicationStartedEventArgs args)
        {
            logger.Info($"Starting Playnite Next Overlay {AppVersion.Display}...");

            // Check which achievement plugins are installed (Playnite Achievements / SuccessStory)
            CheckAchievementProviders();

            // Initialize overlay window
            overlayWindow = new OverlayWindow(Settings);
            overlayWindow.Hide();

            // Set up show Playnite handler + achievement list events
            WireOverlayWindow(overlayWindow);

            try
            {
                System.Windows.Application.Current.DispatcherUnhandledException +=
                    (s, e) => suspender.ResumeAll("dispatcher unhandled exception");
            }
            catch (Exception ex)
            {
                logger.Warn($"Could not hook DispatcherUnhandledException: {ex.Message}");
            }

            // Initialize global keyboard hook
            keyboardHook = new GlobalKeyboardHook();
            keyboardHook.KeyFilter = OnGlobalKeyFilter;

            // Read XInput controllers ourselves (works in Desktop Mode and while a game is focused)
            StartControllerListener();

            // Initialize update checker, clean up old downloaded packages, and run a silent background check if enabled
            updateChecker = new UpdateChecker(GetPluginUserDataPath());
            updateChecker.CleanupOldPackages();
            if (Settings.CheckForUpdates)
            {
                Task.Delay(4000).ContinueWith(_ => CheckForUpdatesAsync(force: false));
            }
        }

        private UpdateCheckResult EffectiveUpdateResult => simulatedUpdateResult ?? lastUpdateResult;

        private void ApplyUpdateResultToUi(UpdateCheckResult result)
        {
            DispatchUi(() =>
            {
                try
                {
                    overlayWindow?.ViewModel?.SetUpdateStatus(result);
                    Settings?.ApplyUpdateStatus(result);
                }
                catch (Exception ex)
                {
                    logger.Warn($"Error applying update status to UI: {ex.Message}");
                }
            });
        }

        public async Task CheckForUpdatesAsync(bool force)
        {
            if (System.Threading.Interlocked.CompareExchange(ref updateCheckInFlight, 1, 0) != 0)
                return;

            if (updateChecker == null)
                updateChecker = new UpdateChecker(GetPluginUserDataPath());

            DispatchUi(() => Settings.SetCheckingUpdates(true, showProgressText: force));
            try
            {
                var result = await updateChecker.CheckAsync(force: force).ConfigureAwait(false);
                if (result.Success)
                {
                    lastUpdateResult = result;
                    if (!result.IsUpdateAvailable)
                        logger.Info($"Update check complete: up to date ({result.CurrentVersion}, latest {result.LatestVersion})");
                    else
                        logger.Info($"Update available: v{result.LatestVersion} (current v{result.CurrentVersion})");

                    // Don't clobber an active simulated banner unless user explicitly forces a manual check
                    if (force)
                        simulatedUpdateResult = null;
                    ApplyUpdateResultToUi(force ? lastUpdateResult : EffectiveUpdateResult);
                }
                else
                {
                    logger.Warn($"Update check failed: {result.Error}");
                    if (force)
                    {
                        simulatedUpdateResult = null;
                        bool keepOverlayBadge = lastUpdateResult != null &&
                                                lastUpdateResult.Success &&
                                                lastUpdateResult.IsUpdateAvailable;
                        DispatchUi(() =>
                        {
                            try
                            {
                                Settings?.ApplyUpdateStatus(result);
                                if (!keepOverlayBadge)
                                    overlayWindow?.ViewModel?.SetUpdateStatus(result);
                            }
                            catch (Exception ex)
                            {
                                logger.Warn($"Error applying update status to UI: {ex.Message}");
                            }
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Warn($"Unexpected error during update check: {ex.Message}");
            }
            finally
            {
                System.Threading.Interlocked.Exchange(ref updateCheckInFlight, 0);
                DispatchUi(() => Settings.SetCheckingUpdates(false, showProgressText: false));
            }
        }

        public async Task TestUpdateBannerAsync()
        {
            if (simulatedUpdateResult != null)
            {
                simulatedUpdateResult = null;
                ApplyUpdateResultToUi(lastUpdateResult);
                return;
            }

            if (updateChecker == null)
                updateChecker = new UpdateChecker(GetPluginUserDataPath());

            DispatchUi(() => Settings.SetCheckingUpdates(true));
            try
            {
                var result = await updateChecker.CheckAsync(force: true, simulateBannerFromLatest: true).ConfigureAwait(false);
                if (result.Success)
                {
                    simulatedUpdateResult = result;
                    ApplyUpdateResultToUi(simulatedUpdateResult);
                }
                else
                {
                    ApplyUpdateResultToUi(result);
                }
            }
            catch (Exception ex)
            {
                logger.Warn($"Unexpected error during test update banner check: {ex.Message}");
            }
            finally
            {
                DispatchUi(() => Settings.SetCheckingUpdates(false));
            }
        }

        public async Task InstallAvailableUpdateAsync(bool fromOverlay)
        {
            if (System.Threading.Interlocked.CompareExchange(ref updateInstallInFlight, 1, 0) != 0)
                return;

            var info = EffectiveUpdateResult;
            if (info == null || !info.Success || !info.IsUpdateAvailable)
            {
                System.Threading.Interlocked.Exchange(ref updateInstallInFlight, 0);
                return;
            }

            if (updateChecker == null)
                updateChecker = new UpdateChecker(GetPluginUserDataPath());

            DispatchUi(() =>
            {
                Settings?.SetDownloadingUpdate(true, info.LatestVersion);
                if (overlayWindow?.ViewModel != null)
                    overlayWindow.ViewModel.IsDownloadingUpdate = true;
            });

            try
            {
                if (!info.HasPackage)
                {
                    var refreshed = await updateChecker.CheckAsync(force: true, simulateBannerFromLatest: info.IsSimulated).ConfigureAwait(false);
                    if (refreshed.Success && refreshed.HasPackage)
                    {
                        if (info.IsSimulated)
                            simulatedUpdateResult = refreshed;
                        else
                            lastUpdateResult = refreshed;
                        info = refreshed;
                    }
                }

                if (!info.HasPackage)
                {
                    logger.Warn($"No .pext package asset found for release v{info.LatestVersion}; opening release page.");
                    if (fromOverlay)
                        DispatchUi(() => overlayWindow?.Hide());
                    OpenReleasePageFallback(info.ReleaseUrl);
                    return;
                }

                string pextPath = await updateChecker.DownloadPackageAsync(info).ConfigureAwait(false);
                logger.Info($"Downloaded validated update package: {pextPath}");

                if (fromOverlay)
                    DispatchUi(() => overlayWindow?.Hide());

                string exeName = playniteAPI.ApplicationInfo.Mode == ApplicationMode.Fullscreen
                    ? "Playnite.FullscreenApp.exe"
                    : "Playnite.DesktopApp.exe";
                string playniteExe = Path.Combine(playniteAPI.Paths.ApplicationPath, exeName);
                if (!File.Exists(playniteExe))
                    playniteExe = Path.Combine(playniteAPI.Paths.ApplicationPath, "Playnite.DesktopApp.exe");

                Process.Start(new ProcessStartInfo
                {
                    FileName = playniteExe,
                    Arguments = $"--installext \"{pextPath}\"",
                    UseShellExecute = false
                });

                DispatchUi(() => Settings?.SetUpdateStatusMessage(
                    Loc.Format("LOCPNO_Set_UpdateInstallerOpened", "Update v{0} downloaded. Confirm the Playnite prompt to install it.", info.LatestVersion)));
            }
            catch (Exception ex)
            {
                logger.Error($"1-click update failed: {ex}");
                DispatchUi(() => Settings?.SetUpdateStatusMessage(
                    Loc.Format("LOCPNO_Set_UpdateDownloadFailed", "Automatic download failed ({0}). Opening the GitHub release page instead.", ex.Message)));
                if (fromOverlay)
                    DispatchUi(() => overlayWindow?.Hide());
                OpenReleasePageFallback(info.ReleaseUrl);
            }
            finally
            {
                System.Threading.Interlocked.Exchange(ref updateInstallInFlight, 0);
                DispatchUi(() =>
                {
                    Settings?.SetDownloadingUpdate(false, info?.LatestVersion);
                    if (overlayWindow?.ViewModel != null)
                        overlayWindow.ViewModel.IsDownloadingUpdate = false;
                });
            }
        }

        private void OpenReleasePageFallback(string url)
        {
            try
            {
                string target = string.IsNullOrWhiteSpace(url) ? AppVersion.ReleasesUrl : url;
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                logger.Warn($"Error opening release page '{url}': {ex.Message}");
            }
        }

        public void ReloadOverlay(OverlaySettings settings)
        {
            suspender.ResumeAll("overlay reloaded (settings saved)");
            overlayWindow.Close(); //close old window
            overlayWindow = new OverlayWindow(settings != null ? settings : Settings); //open new one
            overlayWindow.Hide();
            if (GameOverlayData != null)
            {
                overlayWindow.UpdateGameOverlay(GameOverlayData);
            }
            overlayWindow.ViewModel.SetUpdateStatus(EffectiveUpdateResult);

            // Set up show Playnite handler + achievement list events again
            WireOverlayWindow(overlayWindow);
        }

        private void WireOverlayWindow(OverlayWindow window)
        {
            window.OnShowPlayniteRequested += ShowPlaynite;
            window.AchievementListRequested += OnAchievementListRequested;
            window.AchievementListClosed += OnAchievementListClosed;
            window.OverlayHidden += OnOverlayHidden;
            window.UpdateInstallRequested += () => _ = InstallAvailableUpdateAsync(fromOverlay: true);
        }

        public override void OnApplicationStopped(OnApplicationStoppedEventArgs args)
        {
            logger.Info("Stopping Overlay...");

            // Never leave a game frozen
            suspender.ResumeAll("Playnite stopping");
            suspendWatchdog?.Stop();

            // Cleanup resources
            StopControllerListener();
            overlayWindow?.Close();
            keyboardHook?.Dispose();
        }

        public override void Dispose()
        {
            // Extension unload: last chance to resume a suspended game
            suspender.ResumeAll("extension dispose");
            StopControllerListener();
            base.Dispose();
        }

        #region Achievement list view + game pause

        private void OnAchievementListRequested()
        {
            var game = overlayGame ?? playniteAPI.Database.Games.FirstOrDefault(g => g.IsRunning);
            if (game == null)
            {
                logger.Warn("Achievement list requested but no game is associated with the overlay.");
                return;
            }

            List<AchievementData> achievements;
            var sw = Stopwatch.StartNew();
            try
            {
                achievements = GetGameAchievements(game) ?? new List<AchievementData>();
            }
            catch (Exception ex)
            {
                logger.Error($"Error loading achievement list for {game.Name}: {ex.Message}");
                achievements = new List<AchievementData>();
            }
            sw.Stop();
            logger.Info($"Achievement list opened for {game.Name}: {achievements.Count} achievements ({achievements.Count(a => a.IsUnlocked)} unlocked), loaded in {sw.ElapsedMilliseconds} ms");

            overlayWindow.OpenAchievementList(game.Name, achievements);
            isAchListOpenForHook = true;

            if (suspender.HasSuspendedProcesses)
            {
                overlayWindow.SetGamePauseStatus(Loc.Get("LOCPNO_Pause_Paused", "Game paused"));
            }
            else if (Settings.SuspendGameInOverlayViews)
            {
                overlayWindow.SetGamePauseStatus(Loc.Get("LOCPNO_Pause_Pausing", "Pausing game..."));
                // Let the list render first, then freeze the game.
                System.Windows.Application.Current.Dispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Background,
                    new Action(() => SuspendGameForOverlayView(game)));
            }
            else
            {
                overlayWindow.SetGamePauseStatus(null);
                logger.Info("Game pause for overlay views is disabled in settings; game keeps running.");
            }
        }

        private void OnAchievementListClosed()
        {
            isAchListOpenForHook = false;
            // If the overlay itself stays open and full-overlay pause is enabled, keep the game paused until the overlay hides.
            if (Settings.SuspendGameWhileOverlayOpen && overlayWindow != null && overlayWindow.IsOverlayOpen)
                return;

            suspender.ResumeAll("achievement list closed");
            suspendWatchdog?.Stop();
        }

        private void OnOverlayHidden()
        {
            isOverlayOpenForHook = false;
            isAchListOpenForHook = false;
            suspender.ResumeAll("overlay closed");
            suspendWatchdog?.Stop();
        }

        private void SuspendGameWhileOverlayIsOpen(Game game)
        {
            try
            {
                if (overlayWindow == null || !overlayWindow.IsOverlayOpen)
                    return;

                string source;
                var pids = GetGameProcessesToSuspend(game, out source);
                if (pids.Count == 0)
                {
                    logger.Warn($"[Overlay suspend] No game process found for {game.Name}; the game keeps running.");
                    return;
                }

                logger.Info($"[Overlay suspend] Pausing {game.Name} while overlay is open: candidate PIDs {string.Join(", ", pids)} (source: {source})");
                int n = suspender.Suspend(pids, $"overlay open ({source})", playniteAPI.Paths.ApplicationPath);
                if (n > 0)
                {
                    StartSuspendWatchdog();
                }
            }
            catch (Exception ex)
            {
                logger.Error($"[Overlay suspend] Unexpected error while pausing the game for overlay: {ex}");
                suspender.ResumeAll("error while suspending for overlay");
            }
        }

        private void SuspendGameForOverlayView(Game game)
        {
            try
            {
                // The view may already have been closed again before this deferred call ran.
                if (overlayWindow == null || !overlayWindow.IsVisible || !overlayWindow.IsAchievementListOpen)
                {
                    logger.Info("[Overlay suspend] View closed before the game could be paused; nothing to do.");
                    return;
                }

                string source;
                var pids = GetGameProcessesToSuspend(game, out source);
                if (pids.Count == 0)
                {
                    logger.Warn($"[Overlay suspend] No game process found for {game.Name}; the game keeps running.");
                    overlayWindow.SetGamePauseStatus(Loc.Get("LOCPNO_Pause_NotFound", "Game not paused (process not found)"));
                    return;
                }

                logger.Info($"[Overlay suspend] Pausing {game.Name}: candidate PIDs {string.Join(", ", pids)} (source: {source})");
                int n = suspender.Suspend(pids, $"achievement list open ({source})", playniteAPI.Paths.ApplicationPath);
                if (n > 0)
                {
                    overlayWindow.SetGamePauseStatus(Loc.Get("LOCPNO_Pause_Paused", "Game paused"));
                    StartSuspendWatchdog();
                }
                else
                {
                    overlayWindow.SetGamePauseStatus(Loc.Get("LOCPNO_Pause_SeeLog", "Game not paused (see log)"));
                }
            }
            catch (Exception ex)
            {
                logger.Error($"[Overlay suspend] Unexpected error while pausing the game: {ex}");
                suspender.ResumeAll("error while suspending");
                overlayWindow?.SetGamePauseStatus(Loc.Get("LOCPNO_Pause_Error", "Game not paused (error)"));
            }
        }

        /// <summary>
        /// Picks the root game process and returns it plus its descendants. Order of preference:
        ///  1. the process the overlay itself detected for this game (same detection used by "Exit Game"),
        ///     accepted only if its exe is inside the game's install folder, it is part of the
        ///     Playnite-started process tree, or it owned the foreground window before the overlay opened;
        ///  2. the process tree Playnite started (OnGameStarted StartedProcessId, e.g. emulators);
        ///  3. the process that owned the foreground window right before the overlay opened.
        /// Each PID is then filtered again by GameProcessSuspender's safety rules.
        /// </summary>
        private List<int> GetGameProcessesToSuspend(Game game, out string source)
        {
            source = null;
            int root = -1;

            if (GameProcessSuspender.IsAlive(overlayGameProcessId))
            {
                var path = GameProcessSuspender.TryGetProcessPath(overlayGameProcessId);
                bool inInstallDir = GameProcessSuspender.IsUnderDirectory(path, game?.InstallDirectory);
                bool inStartedTree = lastStartedProcessId > 0 && GameProcessSuspender.IsAlive(lastStartedProcessId) &&
                                     GetProcessTree(lastStartedProcessId).Any(p => p.Id == overlayGameProcessId);
                bool wasForeground = overlayGameProcessId == foregroundPidBeforeOverlay;
                if (inInstallDir || inStartedTree || wasForeground)
                {
                    root = overlayGameProcessId;
                    source = $"overlay-detected game process (installDir={inInstallDir}, startedTree={inStartedTree}, foreground={wasForeground})";
                }
                else
                {
                    logger.Info($"[Overlay suspend] Detected process {overlayGameProcessId} ({path}) is not in the install folder, the started tree or the foreground; ignoring it.");
                }
            }

            if (root <= 0 && GameProcessSuspender.IsAlive(lastStartedProcessId))
            {
                root = lastStartedProcessId;
                source = "process tree started by Playnite";
            }

            if (root <= 0 && GameProcessSuspender.IsAlive(foregroundPidBeforeOverlay))
            {
                root = foregroundPidBeforeOverlay;
                source = "foreground process before the overlay opened";
            }

            if (root <= 0)
                return new List<int>();

            var tree = GetProcessTree(root);
            var pids = new List<int> { root };
            pids.AddRange(tree.Select(p => p.Id).Where(id => id != root));
            return pids.Distinct().ToList();
        }

        private void StartSuspendWatchdog()
        {
            if (suspendWatchdog == null)
            {
                // Safety net: if the view is gone for any reason (missed event, overlay hidden by some other path),
                // resume within ~2 seconds.
                suspendWatchdog = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                suspendWatchdog.Tick += (s, e) =>
                {
                    if (!suspender.HasSuspendedProcesses)
                    {
                        suspendWatchdog.Stop();
                        return;
                    }
                    if (overlayWindow == null || !overlayWindow.IsOverlayOpen ||
                        (!Settings.SuspendGameWhileOverlayOpen && !overlayWindow.IsAchievementListOpen))
                    {
                        suspender.ResumeAll("watchdog: overlay no longer open");
                        suspendWatchdog.Stop();
                    }
                };
            }
            suspendWatchdog.Start();
        }

        private static int GetForegroundProcessId()
        {
            try
            {
                var hwnd = WindowHelper.GetForegroundWindow();
                if (hwnd == IntPtr.Zero) return -1;
                uint pid;
                WindowHelper.GetWindowThreadProcessId(hwnd, out pid);
                return (int)pid;
            }
            catch
            {
                return -1;
            }
        }

        #endregion

        private bool OnGlobalKeyFilter(Keys key, bool altPressed, bool shiftPressed)
        {
            // Alt + ` (backtick) to toggle overlay
            if (altPressed && key == Keys.Oem3)
            {
                DispatchUi(() =>
                {
                    var runningGame = playniteAPI.Database.Games.FirstOrDefault(g => g.IsRunning);
                    if (runningGame != null)
                    {
                        if (overlayWindow.IsOverlayOpen)
                            overlayWindow.CloseToGame();
                        else
                            ShowGameOverlay(runningGame);
                    }
                    else
                    {
                        ShowPlaynite();
                    }
                });
                return true;
            }

            if (!isOverlayOpenForHook)
                return false;

            // Never intercept Alt chords (Alt+Tab, Alt+F4, NVIDIA shortcuts, etc.) or Ctrl chords.
            if (altPressed || (Control.ModifierKeys & Keys.Control) == Keys.Control)
                return false;

            bool shouldHandle = false;
            if (isAchListOpenForHook)
            {
                switch (key)
                {
                    case Keys.Up:
                    case Keys.Down:
                    case Keys.Left:
                    case Keys.Right:
                    case Keys.PageUp:
                    case Keys.PageDown:
                    case Keys.Home:
                    case Keys.End:
                    case Keys.Tab:
                    case Keys.H:
                    case Keys.Back:
                    case Keys.Escape:
                        shouldHandle = true;
                        break;
                }
            }
            else
            {
                switch (key)
                {
                    case Keys.Up:
                    case Keys.Down:
                    case Keys.Left:
                    case Keys.Right:
                    case Keys.Return:
                    case Keys.Space:
                    case Keys.Back:
                    case Keys.Escape:
                        shouldHandle = true;
                        break;
                }
            }

            if (!shouldHandle)
                return false;

            DispatchUi(() => overlayWindow?.HandleGlobalKey(key, shiftPressed));
            return true;
        }

        private static void DispatchUi(Action action)
        {
            var app = System.Windows.Application.Current;
            if (app == null)
                return;
            app.Dispatcher.BeginInvoke(action);
        }

        public override void OnGameStarted(OnGameStartedEventArgs args)
        {
            try
            {
                gameStarted = DateTime.Now;
                overlayGame = args.Game;
                lastStartedProcessId = args.StartedProcessId;
                var gameOverlayData = CreateGameOverlayData(args.Game, args.StartedProcessId, gameStarted);
                GameOverlayData = gameOverlayData;
                overlayWindow.UpdateGameOverlay(gameOverlayData);
                if (Settings.CheckForUpdates)
                {
                    _ = CheckForUpdatesAsync(force: false);
                }
            }
            catch (Exception ex)
            {
                logger.Error($"Error preparing game overlay data: {ex}");
            }
        }

        public override void OnGameStopped(OnGameStoppedEventArgs args)
        {
            suspender.ResumeAll("game stopped");
            overlayWindow.CloseAchievementList();
            overlayWindow.UpdateGameOverlay(null);
            GameOverlayData = null;
            overlayGameProcessId = -1;
            lastStartedProcessId = -1;
        }

        private void ShowGameOverlay(Game game)
        {
            // Capture foreground window before showing (used for monitor placement and pause fallback)
            IntPtr fgHwnd = WindowHelper.GetForegroundWindow();
            int fgPid = -1;
            if (fgHwnd != IntPtr.Zero)
            {
                try
                {
                    uint pid;
                    WindowHelper.GetWindowThreadProcessId(fgHwnd, out pid);
                    fgPid = (int)pid;
                }
                catch { }
            }
            int selfPid = Process.GetCurrentProcess().Id;
            foregroundPidBeforeOverlay = (fgPid > 0 && fgPid != selfPid) ? fgPid : -1;
            IntPtr targetGameHwnd = (fgPid > 0 && fgPid != selfPid) ? fgHwnd : IntPtr.Zero;

            overlayGame = game;
            overlayGameProcessId = FindRunningGameProcess(game, null)?.Id ?? -1;
            var gameOverlayData = CreateGameOverlayData(game, overlayGameProcessId > 0 ? overlayGameProcessId : (int?)null, gameStarted);
            overlayWindow.UpdateGameOverlay(gameOverlayData);
            overlayWindow.ShowOverlay(targetGameHwnd);
            isOverlayOpenForHook = true;
            isAchListOpenForHook = false;

            if (Settings.SuspendGameWhileOverlayOpen)
            {
                SuspendGameWhileOverlayIsOpen(game);
            }
        }

        private GameOverlayData CreateGameOverlayData(Game game, int? processId, DateTime StartTime)
        {
            if (game == null) return null;

            var achievements = GetGameAchievements(game);

            return new GameOverlayData
            {
                GameName = game.Name,
                ProcessId = processId ?? -1,
                GameStartTime = StartTime,
                Playtime = TimeSpan.FromSeconds(game.Playtime),
                CoverImagePath = GetFullCoverImagePath(game),
                Achievements = achievements
            };
        }

        private List<AchievementData> GetGameAchievements(Game game)
        {
            var achievements = new List<AchievementData>();
            if (game == null)
                return achievements;

            log($"Retrieving achievements for game {game.Name} (ID: {game.Id}, PlayniteAchievements: {isPlayniteAchievementsAvailable}, SuccessStory: {isSuccessStoryAvailable})");

            // 1) Playnite Achievements (preferred)
            if (isPlayniteAchievementsAvailable)
            {
                try
                {
                    var pa = PlayniteAchievementsReader.GetAchievements(
                        playniteAPI.Paths.ExtensionsDataPath, game.Id, m => logger.Warn(m));
                    if (pa != null && pa.Count > 0)
                    {
                        logger.Info($"Retrieved {pa.Count} achievements ({pa.Count(a => a.IsUnlocked)} unlocked) for game {game.Name} from Playnite Achievements");
                        return pa;
                    }
                }
                catch (Exception ex)
                {
                    logger.Error($"Error retrieving achievements from Playnite Achievements: {ex.Message}");
                }
            }

            // 2) SuccessStory (fallback)
            if (!isSuccessStoryAvailable)
                return achievements;

            try
            {
                // Find SuccessStory's data directory
                string successStoryDir = Path.Combine(
                    playniteAPI.Paths.ExtensionsDataPath, successStoryId.ToString(), "SuccessStory");

                // Look for a file containing achievements for this game
                string achievementsFile = Path.Combine(successStoryDir, $"{game.Id}.json");
                if (System.IO.File.Exists(achievementsFile))
                {
                    string achievementsJson = System.IO.File.ReadAllText(achievementsFile);
                    achievements = ParseSuccessStoryData(achievementsJson);
                }

                logger.Info($"Retrieved {achievements.Count} achievements for game {game.Name} from SuccessStory");
            }
            catch (Exception ex)
            {
                logger.Error($"Error retrieving achievements from SuccessStory: {ex.Message}");
            }

            return achievements;
        }

        private string GetFullCoverImagePath(Game game)
        {
            if (string.IsNullOrEmpty(game.CoverImage))
                return null;

            try
            {
                return playniteAPI.Database.GetFullFilePath(game.CoverImage);
            }
            catch (Exception ex)
            {
                logger.Error($"Error getting cover image path: {ex}");
                return null;
            }
        }

        private static Process FindRunningGameProcess(Game game, int? pid)
        {
            if (game == null) return null;

            try
            {
                // Get process tree starting from the provided PID
                var processTree = GetProcessTree(pid);

                // Get all executable files in the game installation directory and subdirectories
                var gameExecutables = GetGameExecutables(game);

                // Get the game name words for title comparison
                string gameName = game.Name;
                string[] gameNameWords = gameName.ToLower().Split(new char[] { ' ', '-', '_', ':', '.', '(', ')', '[', ']' },
                    StringSplitOptions.RemoveEmptyEntries);

                Debug.WriteLine($"Game name for matching: {gameName}, split into {gameNameWords.Length} words");
                Debug.WriteLine($"Process tree contains {processTree.Count} processes");

                // Filter process tree to only include processes with main windows and sufficient memory
                var candidateProcesses = processTree.Where(p =>
                {
                    try
                    {
                        return !p.HasExited &&
                               p.MainWindowHandle != IntPtr.Zero &&
                               !string.IsNullOrEmpty(p.MainWindowTitle) &&
                               p.WorkingSet64 > 100 * 1024 * 1024;
                    }
                    catch
                    {
                        return false;
                    }
                }).ToList();

                Debug.WriteLine($"Found {candidateProcesses.Count} candidate processes in tree");

                var candidates = new List<Process>();
                var nameMatchCandidates = new List<Process>();
                var titleMatchCandidates = new List<(Process Process, int MatchCount)>();
                var inaccessibleCandidates = new List<Process>();

                foreach (var p in candidateProcesses)
                {
                    try
                    {
                        // Check if process name matches any executable in the game folder
                        bool nameMatches = gameExecutables.Any(exe =>
                            string.Equals(exe, p.ProcessName, StringComparison.OrdinalIgnoreCase));

                        // Check window title for matches with game name
                        int titleMatchScore = CalculateTitleMatchScore(p, gameNameWords);

                        try
                        {
                            // Try to access the module info
                            var modulePath = p.MainModule.FileName;
                            if (modulePath.IndexOf(game.InstallDirectory, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                candidates.Add(p);
                            }
                            else if (nameMatches)
                            {
                                nameMatchCandidates.Add(p);
                            }
                            else if (titleMatchScore > 0)
                            {
                                titleMatchCandidates.Add((p, titleMatchScore));
                            }
                        }
                        catch
                        {
                            // Can't access module info (likely due to 32/64 bit mismatch)
                            if (nameMatches)
                            {
                                nameMatchCandidates.Add(p);
                            }
                            else if (titleMatchScore > 0)
                            {
                                titleMatchCandidates.Add((p, titleMatchScore));
                            }
                            else
                            {
                                inaccessibleCandidates.Add(p);
                            }
                        }
                    }
                    catch { /* Skip processes we can't access at all */ }
                }

                // Priority order: direct path match, window title match, process name match, then best guess
                var bestMatch = FindBestMatch(candidates, titleMatchCandidates, nameMatchCandidates, inaccessibleCandidates, pid);

                return bestMatch;
            }
            catch (Exception ex)
            {
                logger.Error($"Error finding game process: {ex.Message}");
                return null;
            }
        }

        private static List<Process> GetProcessTree(int? rootPid)
        {
            var processTree = new List<Process>();

            if (rootPid == null || rootPid <= 0)
            {
                Debug.WriteLine("No root PID provided, using all processes with main windows");
                // Fallback to all processes with main windows if no PID provided
                return Process.GetProcesses()
                    .Where(p =>
                    {
                        try
                        {
                            return p.MainWindowHandle != IntPtr.Zero && !string.IsNullOrEmpty(p.MainWindowTitle);
                        }
                        catch
                        {
                            return false;
                        }
                    })
                    .ToList();
            }

            try
            {
                // Start with the root process
                var rootProcess = Process.GetProcessById(rootPid.Value);
                if (rootProcess != null && !rootProcess.HasExited)
                {
                    processTree.Add(rootProcess);
                    Debug.WriteLine($"Added root process: {rootProcess.ProcessName} (ID: {rootProcess.Id})");
                }
            }
            catch (Exception ex)
            {
                logger.Warn($"Could not find root process with ID {rootPid}: {ex.Message}");
            }

            // Get all child processes recursively
            var allProcesses = Process.GetProcesses();
            var processesById = allProcesses.ToDictionary(p => p.Id, p => p);
            var childProcesses = GetChildProcesses(rootPid.Value, processesById);

            processTree.AddRange(childProcesses);

            Debug.WriteLine($"Process tree built with {processTree.Count} total processes");
            return processTree;
        }

        private static List<Process> GetChildProcesses(int parentId, Dictionary<int, Process> processesById)
        {
            var children = new List<Process>();

            try
            {
                // Use P/Invoke to get child processes via Windows API
                foreach (var process in processesById.Values)
                {
                    try
                    {
                        if (!process.HasExited && GetParentProcessId(process.Id) == parentId)
                        {
                            children.Add(process);
                            Debug.WriteLine($"Added child process: {process.ProcessName} (ID: {process.Id})");

                            // Recursively get grandchildren
                            children.AddRange(GetChildProcesses(process.Id, processesById));
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"Error checking process {process.Id}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error getting child processes for PID {parentId}: {ex.Message}");
            }

            return children;
        }

        private static int GetParentProcessId(int processId)
        {
            try
            {
                var handle = OpenProcess(ProcessAccessFlags.QueryInformation, false, processId);
                if (handle == IntPtr.Zero)
                    return -1;

                try
                {
                    var pbi = new PROCESS_BASIC_INFORMATION();
                    int returnLength;
                    int status = NtQueryInformationProcess(handle, 0, ref pbi, Marshal.SizeOf(pbi), out returnLength);

                    if (status == 0)
                        return pbi.InheritedFromUniqueProcessId.ToInt32();
                }
                finally
                {
                    CloseHandle(handle);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error getting parent PID for process {processId}: {ex.Message}");
            }

            return -1;
        }

        private static List<string> GetGameExecutables(Game game)
        {
            var gameExecutables = new List<string>();
            try
            {
                gameExecutables = Directory.GetFiles(game.InstallDirectory, "*.exe", SearchOption.AllDirectories)
                    .Select(path => Path.GetFileNameWithoutExtension(path))
                    .ToList();

                // Add common variations
                var additionalNames = new List<string>();
                foreach (var exe in gameExecutables)
                {
                    additionalNames.Add(exe.Replace("-", ""));
                    additionalNames.Add(exe.Replace("_", ""));
                    additionalNames.Add(exe.Replace(" ", ""));
                    additionalNames.Add(exe.Replace("-", " "));
                    additionalNames.Add(exe.Replace("_", " "));
                }
                gameExecutables.AddRange(additionalNames);

                Debug.WriteLine($"Found {gameExecutables.Count} potential game executables in {game.InstallDirectory}");
            }
            catch (Exception ex)
            {
                logger.Error($"Error scanning game directory: {ex.Message}");
            }

            return gameExecutables;
        }

        private static int CalculateTitleMatchScore(Process process, string[] gameNameWords)
        {
            if (process.MainWindowHandle == IntPtr.Zero || string.IsNullOrEmpty(process.MainWindowTitle))
                return 0;

            string[] windowTitleWords = process.MainWindowTitle.ToLower().Split(
                new char[] { ' ', '-', '_', ':', '.', '(', ')', '[', ']' },
                StringSplitOptions.RemoveEmptyEntries);

            return gameNameWords.Count(gameWord =>
                windowTitleWords.Any(titleWord => titleWord.Contains(gameWord) || gameWord.Contains(titleWord)));
        }

        private static Process FindBestMatch(
            List<Process> candidates,
            List<(Process Process, int MatchCount)> titleMatchCandidates,
            List<Process> nameMatchCandidates,
            List<Process> inaccessibleCandidates,
            int? originalPid)
        {
            if (candidates.Count > 0)
            {
                var bestMatch = candidates.OrderByDescending(p => p.WorkingSet64).First();
                Debug.WriteLine($"Found process with matching path: {bestMatch.ProcessName} (ID: {bestMatch.Id})");
                return bestMatch;
            }


            if (nameMatchCandidates.Count > 0)
            {
                var bestMatch = nameMatchCandidates.OrderByDescending(p => p.WorkingSet64).First();
                Debug.WriteLine($"Found process with matching name: {bestMatch.ProcessName} (ID: {bestMatch.Id})");
                return bestMatch;
            }

            if (titleMatchCandidates.Count > 0)
            {
                var bestMatch = titleMatchCandidates.OrderByDescending(t => t.MatchCount)
                                                    .ThenByDescending(t => t.Process.WorkingSet64)
                                                    .First().Process;
                Debug.WriteLine($"Found process with matching window title: {bestMatch.ProcessName} (ID: {bestMatch.Id}, Title: {bestMatch.MainWindowTitle})");
                return bestMatch;
            }

            if (inaccessibleCandidates.Count > 0)
            {
                var processFromPlaynite = inaccessibleCandidates.FirstOrDefault(p => p.Id == originalPid);
                if (processFromPlaynite != null)
                {
                    Debug.WriteLine($"Found original process in tree: {processFromPlaynite.ProcessName} (ID: {processFromPlaynite.Id})");
                    return processFromPlaynite;
                }
            }

            return null;
        }

        private void log(string msg, string tag = "DEBUG")
        {
            if (true)
            {
                Debug.WriteLine("GameOverlay[" + tag + "]: " + msg);
            }
            logger.Debug(msg);
        }

        private void ShowPlaynite()
        {
            ShowPlaynite(false);
        }
        private void ShowPlaynite(bool forceFullscreen = false)
        {
            try
            {
                // If fullscreen is forced, just launch it. It will either focus the existing app or switch to fullscreen
                if (forceFullscreen)
                {
                    Process.Start(Path.Combine(playniteAPI.Paths.ApplicationPath, "Playnite.FullscreenApp.exe"));
                    return;
                }
                // Try desktop first
                Process[] processes = Process.GetProcessesByName("Playnite.DesktopApp");
                if (processes.Length > 0)
                {
                    Process.Start(Path.Combine(playniteAPI.Paths.ApplicationPath, "Playnite.DesktopApp.exe"));
                    return;
                }
                // Then try fullscreen
                processes = Process.GetProcessesByName("Playnite.FullscreenApp");
                if (processes.Length > 0)
                {
                    Process.Start(Path.Combine(playniteAPI.Paths.ApplicationPath, "Playnite.FullscreenApp.exe"));
                    return;
                }
                else
                {
                    log("Could not find any Playnite process to activate", "WARNING");
                }
            }
            catch (Exception ex)
            {
                logger.Error($"Error showing Playnite: {ex}");
            }
        }

        // Method to parse the JSON file and convert to your AchievementData format
        private List<AchievementData> ParseSuccessStoryData(string jsonData)
        {
            var achievements = new List<AchievementData>();

            try
            {

                var successStoryData = JsonSerializer.Deserialize<SuccessStoryData>(jsonData);

                if (successStoryData?.Items == null)
                {
                    logger.Error("Failed to parse SuccessStory data: Items is null");
                    return achievements;
                }

                foreach (var item in successStoryData.Items)
                {
                    bool isUnlocked = !string.IsNullOrEmpty(item.DateUnlockedStr);
                    DateTime? unlockDate = null;

                    if (isUnlocked)
                    {
                        // Try to parse the date
                        if (DateTime.TryParse(item.DateUnlockedStr, out DateTime parsedDate))
                        {
                            unlockDate = parsedDate;
                        }
                    }

                    achievements.Add(new AchievementData
                    {
                        Name = item.Name,
                        Description = item.Description,
                        IsUnlocked = isUnlocked,
                        UnlockDate = unlockDate,
                        IconUrl = isUnlocked ? item.UrlUnlocked : item.UrlLocked,
                        UnlockedIconUrl = item.UrlUnlocked,
                        LockedIconUrl = item.UrlLocked,
                        HasDistinctLockedIcon = !string.IsNullOrEmpty(item.UrlLocked) &&
                            !string.Equals(item.UrlLocked, item.UrlUnlocked, StringComparison.OrdinalIgnoreCase)
                    });
                }

                log($"Successfully parsed {achievements.Count} achievements from SuccessStory");
            }
            catch (Exception ex)
            {
                log($"Error parsing SuccessStory file: {ex.Message}", "ERROR");
            }

            return achievements;
        }

        #region Settings
        public override ISettings GetSettings(bool firstRunSettings)
        {
            if (settings == null)
            {
                settings = new OverlaySettings(this);
            }

            return settings;
        }

        public override System.Windows.Controls.UserControl GetSettingsView(bool firstRunSettings)
        {
            return new OverlaySettingsView();
        }

        // You might also want to add a public property to easily access settings
        public OverlaySettings Settings
        {
            get
            {
                if (settings == null)
                {
                    settings = (OverlaySettings)GetSettings(false);
                }

                return settings;
            }
        }
        #endregion

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        private const int SW_RESTORE = 9;

        [DllImport("kernel32.dll")]
        private static extern IntPtr OpenProcess(ProcessAccessFlags processAccess, bool bInheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(IntPtr processHandle, int processInformationClass,
            ref PROCESS_BASIC_INFORMATION processInformation, int processInformationLength, out int returnLength);

        [Flags]
        private enum ProcessAccessFlags : uint
        {
            QueryInformation = 0x00000400
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_BASIC_INFORMATION
        {
            public IntPtr Reserved1;
            public IntPtr PebBaseAddress;
            public IntPtr Reserved2_0;
            public IntPtr Reserved2_1;
            public IntPtr UniqueProcessId;
            public IntPtr InheritedFromUniqueProcessId;
        }

    }

    public class AchievementData
    {
        public string Name { get; set; }
        public string Description { get; set; }
        public bool IsUnlocked { get; set; }
        public DateTime? UnlockDate { get; set; }
        public string IconUrl { get; set; }

        // Extra details used by the full achievement list (0.4.5.3). All optional: SuccessStory
        // only fills the icon URLs, Playnite Achievements fills everything it has.
        public string UnlockedIconUrl { get; set; }
        public string LockedIconUrl { get; set; }
        /// <summary>True when the provider has a real "locked" icon different from the unlocked one.</summary>
        public bool HasDistinctLockedIcon { get; set; }
        /// <summary>Hidden/secret achievement (description is concealed in the list until unlocked or revealed).</summary>
        public bool IsHidden { get; set; }
        /// <summary>Global unlock percentage (0-100) if known.</summary>
        public double? GlobalPercentUnlocked { get; set; }
        /// <summary>Provider rarity bucket, e.g. Common / Uncommon / Rare / UltraRare.</summary>
        public string Rarity { get; set; }
        public int? ProgressNum { get; set; }
        public int? ProgressDenom { get; set; }
    }

    // Update your GameOverlayData class to include achievements
    public class GameOverlayData
    {
        public string GameName { get; set; }
        public int ProcessId { get; set; }
        public DateTime GameStartTime { get; set; }
        public TimeSpan Playtime { get; set; }
        public string CoverImagePath { get; set; }
        public List<AchievementData> Achievements { get; set; }
    }

    // Define classes that match the JSON structure
    public class SuccessStoryData
    {
        [JsonPropertyName("Items")]
        public List<SuccessStoryAchievement> Items { get; set; }

        [JsonPropertyName("Name")]
        public string Name { get; set; }
    }

    public class SuccessStoryAchievement
    {
        [JsonPropertyName("Name")]
        public string Name { get; set; }

        [JsonPropertyName("Description")]
        public string Description { get; set; }

        [JsonPropertyName("DateUnlocked")]
        public string DateUnlockedStr { get; set; }

        [JsonPropertyName("UrlUnlocked")]
        public string UrlUnlocked { get; set; }

        [JsonPropertyName("UrlLocked")]
        public string UrlLocked { get; set; }
    }

    public class OverlaySettings : ObservableObject, ISettings
    {
        private readonly PlayniteGameOverlay plugin;

        // Using properties with setters that notify of changes
        private ControllerShortcut _controllerShortcut = ControllerShortcut.StartBack;
        // Custom controller combination (ControllerShortcut.Custom). Configs from 1.0.0 do not have these
        // fields and get Start + Back, the same as the default preset.
        private ControllerComboButton _customComboButton1 = ControllerComboButton.Start;
        private ControllerComboButton _customComboButton2 = ControllerComboButton.Back;
        private ControllerComboButton _customComboButton3 = ControllerComboButton.None;
        private CloseBehavior _closeBehavior = CloseBehavior.CloseAndEnd;
        private bool _debugMode = false;
        private AspectRatio _aspectRatio = AspectRatio.Portrait;

        // Toggle properties for showing/hiding buttons
        private bool _showRecordGameplay = true;
        private bool _showRecordRecent = true;
        private bool _showStreaming = true;
        private bool _showPerformanceOverlay = true;
        private bool _showScreenshotGallery = true;
        private bool _showWebBrowser = true;
        private bool _showBattery = true;
        private bool _showScreenshot = true;
        private bool _showInstantReplay = true;

        // Fullscreen & focus behavior (1.0.5):
        // KeepGameFocused: draw overlay via DWM with WS_EX_NOACTIVATE so fullscreen games (and RTX HDR)
        // stay on screen without minimizing or waking Playnite's background music.
        // SuspendGameWhileOverlayOpen: freeze the game while the overlay is open so gamepad navigation
        // does not also control the game underneath.
        private bool _keepGameFocused = true;
        private bool _suspendGameWhileOverlayOpen = true;

        // Overlay views (achievement list now, screenshot gallery later): pause the game while open
        private bool _suspendGameInOverlayViews = true;

        // Update checker (1.0.7): silent background check against GitHub Releases (24h cache)
        private bool _checkForUpdates = true;
        private bool _isCheckingUpdates;
        private bool _isDownloadingUpdate;
        private string _updateStatusText = string.Empty;
        private bool _hasUpdateAvailable;
        private string _availableUpdateVersion = string.Empty;
        private string _availableUpdateUrl = AppVersion.ReleasesUrl;
        private string _availableUpdateLabel = string.Empty;
        private bool _isUpdateTestActive;

        // Shortcut and path properties.
        // Defaults are the NVIDIA App's standard keys. They are only used by a fresh install:
        // a saved config keeps its own values, including empty ones.
        private string _recordGameplayShortcut = "%{F9}";          // Alt+F9: start/stop recording
        private string _recordRecentShortcut = "%{F10}";           // Alt+F10: save Instant Replay
        private string _streamingShortcut = "";
        private string _performanceOverlayShortcut = "%r";         // Alt+R: performance overlay
        private string _screenshotGalleryPath = "";
        private string _webBrowserPath = "";
        private string _screenshotShortcut = "%{F1}";              // Alt+F1: screenshot
        private string _instantReplayShortcut = "+%{F10}";         // Alt+Shift+F10: Instant Replay on/off

        public ControllerShortcut ControllerShortcut
        {
            get => _controllerShortcut;
            set
            {
                SetValue(ref _controllerShortcut, value);
                OnPropertyChanged(nameof(IsCustomCombo));
                OnPropertyChanged(nameof(ShortcutDisplayText));
            }
        }

        public ControllerComboButton CustomComboButton1
        {
            get => _customComboButton1;
            set { SetValue(ref _customComboButton1, value); OnPropertyChanged(nameof(ShortcutDisplayText)); }
        }

        public ControllerComboButton CustomComboButton2
        {
            get => _customComboButton2;
            set { SetValue(ref _customComboButton2, value); OnPropertyChanged(nameof(ShortcutDisplayText)); }
        }

        public ControllerComboButton CustomComboButton3
        {
            get => _customComboButton3;
            set { SetValue(ref _customComboButton3, value); OnPropertyChanged(nameof(ShortcutDisplayText)); }
        }

        [Playnite.SDK.Data.DontSerialize]
        public bool IsCustomCombo => ControllerShortcut == ControllerShortcut.Custom;

        /// <summary>The custom combination's distinct buttons, in slot order (None slots skipped).</summary>
        private List<ControllerComboButton> CustomComboSelection()
        {
            return new[] { CustomComboButton1, CustomComboButton2, CustomComboButton3 }
                .Where(b => b != ControllerComboButton.None && Enum.IsDefined(typeof(ControllerComboButton), b))
                .Distinct()
                .ToList();
        }

        /// <summary>
        /// Buttons that must all be held to show/hide the overlay. Empty when the shortcut is off.
        /// An invalid custom combination (fewer than 2 buttons) falls back to Start + Back.
        /// </summary>
        public ControllerInput[] GetShortcutButtons()
        {
            switch (ControllerShortcut)
            {
                case ControllerShortcut.None:
                    return new ControllerInput[0];
                case ControllerShortcut.Guide:
                    return new[] { ControllerInput.Guide };
                case ControllerShortcut.Custom:
                    var custom = CustomComboSelection();
                    if (custom.Count >= 2)
                        return custom.Select(ControllerComboButtons.ToInput).ToArray();
                    return new[] { ControllerInput.Start, ControllerInput.Back };
                default:
                    return new[] { ControllerInput.Start, ControllerInput.Back };
            }
        }

        [Playnite.SDK.Data.DontSerialize]
        public string ShortcutDisplayText
        {
            get
            {
                switch (ControllerShortcut)
                {
                    case ControllerShortcut.None: return Loc.Get("LOCPNO_Shortcut_Off", "Off");
                    case ControllerShortcut.Guide: return Loc.Get("LOCPNO_Shortcut_Guide", "Guide");
                    case ControllerShortcut.Custom:
                        var custom = CustomComboSelection();
                        return custom.Count >= 2
                            ? string.Join(" + ", custom.Select(ControllerComboButtons.ShortName))
                            : Loc.Get("LOCPNO_Shortcut_CustomInvalid", "Start + Back (pick at least 2 buttons)");
                    default: return "Start + Back";
                }
            }
        }

        public CloseBehavior CloseBehavior
        {
            get => _closeBehavior;
            set => SetValue(ref _closeBehavior, value);
        }

        public bool DebugMode
        {
            get => _debugMode;
            set => SetValue(ref _debugMode, value);
        }

        public AspectRatio AspectRatio
        {
            get => _aspectRatio;
            set => SetValue(ref _aspectRatio, value);
        }

        // Properties for toggle options
        public bool ShowRecordGameplay
        {
            get => _showRecordGameplay;
            set => SetValue(ref _showRecordGameplay, value);
        }

        public bool ShowRecordRecent
        {
            get => _showRecordRecent;
            set => SetValue(ref _showRecordRecent, value);
        }

        public bool ShowStreaming
        {
            get => _showStreaming;
            set => SetValue(ref _showStreaming, value);
        }

        public bool ShowPerformanceOverlay
        {
            get => _showPerformanceOverlay;
            set => SetValue(ref _showPerformanceOverlay, value);
        }

        public bool ShowScreenshotGallery
        {
            get => _showScreenshotGallery;
            set => SetValue(ref _showScreenshotGallery, value);
        }

        public bool ShowWebBrowser
        {
            get => _showWebBrowser;
            set => SetValue(ref _showWebBrowser, value);
        }

        public bool ShowBattery
        {
            get => _showBattery;
            set => SetValue(ref _showBattery, value);
        }

        public bool ShowScreenshot
        {
            get => _showScreenshot;
            set => SetValue(ref _showScreenshot, value);
        }

        public bool ShowInstantReplay
        {
            get => _showInstantReplay;
            set => SetValue(ref _showInstantReplay, value);
        }

        // Properties for shortcuts and paths
        public string RecordGameplayShortcut
        {
            get => _recordGameplayShortcut;
            set => SetValue(ref _recordGameplayShortcut, value);
        }

        public string RecordRecentShortcut
        {
            get => _recordRecentShortcut;
            set => SetValue(ref _recordRecentShortcut, value);
        }

        public string StreamingShortcut
        {
            get => _streamingShortcut;
            set => SetValue(ref _streamingShortcut, value);
        }

        public string PerformanceOverlayShortcut
        {
            get => _performanceOverlayShortcut;
            set => SetValue(ref _performanceOverlayShortcut, value);
        }

        public string ScreenshotGalleryPath
        {
            get => _screenshotGalleryPath;
            set => SetValue(ref _screenshotGalleryPath, value);
        }

        public string WebBrowserPath
        {
            get => _webBrowserPath;
            set => SetValue(ref _webBrowserPath, value);
        }

        public string ScreenshotShortcut
        {
            get => _screenshotShortcut;
            set => SetValue(ref _screenshotShortcut, value);
        }

        public string InstantReplayShortcut
        {
            get => _instantReplayShortcut;
            set => SetValue(ref _instantReplayShortcut, value);
        }

        /// <summary>
        /// Keep the running game focused using a non-activating DWM overlay (WS_EX_NOACTIVATE),
        /// preventing fullscreen games from minimizing and preventing Playnite from regaining focus.
        /// Default ON.
        /// </summary>
        public bool KeepGameFocused
        {
            get => _keepGameFocused;
            set => SetValue(ref _keepGameFocused, value);
        }

        /// <summary>
        /// Suspend (freeze) the running game's process(es) as soon as the overlay opens and resume
        /// when the overlay closes, so gamepad input does not pass through to the game underneath.
        /// Default ON.
        /// </summary>
        public bool SuspendGameWhileOverlayOpen
        {
            get => _suspendGameWhileOverlayOpen;
            set => SetValue(ref _suspendGameWhileOverlayOpen, value);
        }

        /// <summary>
        /// Suspend (freeze) the running game's process(es) while a full-screen overlay view such as the
        /// achievement list is open; they are resumed when the view closes. Default ON.
        /// </summary>
        public bool SuspendGameInOverlayViews
        {
            get => _suspendGameInOverlayViews;
            set => SetValue(ref _suspendGameInOverlayViews, value);
        }

        public bool CheckForUpdates
        {
            get => _checkForUpdates;
            set => SetValue(ref _checkForUpdates, value);
        }

        [Playnite.SDK.Data.DontSerialize]
        public bool IsCheckingUpdates
        {
            get => _isCheckingUpdates;
            private set
            {
                SetValue(ref _isCheckingUpdates, value);
                OnPropertyChanged(nameof(CanCheckUpdates));
                OnPropertyChanged(nameof(CanInstallUpdate));
            }
        }

        [Playnite.SDK.Data.DontSerialize]
        public bool IsDownloadingUpdate
        {
            get => _isDownloadingUpdate;
            private set
            {
                SetValue(ref _isDownloadingUpdate, value);
                OnPropertyChanged(nameof(CanCheckUpdates));
                OnPropertyChanged(nameof(CanInstallUpdate));
            }
        }

        [Playnite.SDK.Data.DontSerialize]
        public bool CanCheckUpdates => !_isCheckingUpdates && !_isDownloadingUpdate;

        [Playnite.SDK.Data.DontSerialize]
        public bool CanInstallUpdate => _hasUpdateAvailable && !_isCheckingUpdates && !_isDownloadingUpdate;

        [Playnite.SDK.Data.DontSerialize]
        public string UpdateStatusText
        {
            get => _updateStatusText;
            private set => SetValue(ref _updateStatusText, value);
        }

        [Playnite.SDK.Data.DontSerialize]
        public bool HasUpdateAvailable
        {
            get => _hasUpdateAvailable;
            private set
            {
                SetValue(ref _hasUpdateAvailable, value);
                OnPropertyChanged(nameof(CanInstallUpdate));
            }
        }

        [Playnite.SDK.Data.DontSerialize]
        public string AvailableUpdateUrl
        {
            get => _availableUpdateUrl;
            private set => SetValue(ref _availableUpdateUrl, value);
        }

        [Playnite.SDK.Data.DontSerialize]
        public string AvailableUpdateLabel
        {
            get => _availableUpdateLabel;
            private set => SetValue(ref _availableUpdateLabel, value);
        }

        [Playnite.SDK.Data.DontSerialize]
        public string InstallUpdateButtonText => string.IsNullOrWhiteSpace(_availableUpdateVersion)
            ? string.Empty
            : Loc.Format("LOCPNO_Set_InstallUpdate", "Update to v{0}", _availableUpdateVersion);

        [Playnite.SDK.Data.DontSerialize]
        public bool IsUpdateTestActive
        {
            get => _isUpdateTestActive;
            private set
            {
                SetValue(ref _isUpdateTestActive, value);
                OnPropertyChanged(nameof(TestUpdateBannerButtonText));
            }
        }

        [Playnite.SDK.Data.DontSerialize]
        public string TestUpdateBannerButtonText => _isUpdateTestActive
            ? Loc.Get("LOCPNO_Set_ClearTestUpdateBanner", "Clear test banner")
            : Loc.Get("LOCPNO_Set_TestUpdateBanner", "Test update banner");

        private ICommand _checkUpdatesNowCommand;
        [Playnite.SDK.Data.DontSerialize]
        public ICommand CheckUpdatesNowCommand => _checkUpdatesNowCommand ?? (_checkUpdatesNowCommand = new RelayCommand(_ =>
        {
            if (plugin != null && CanCheckUpdates)
                plugin.CheckForUpdatesAsync(force: true);
        }));

        private ICommand _installUpdateCommand;
        [Playnite.SDK.Data.DontSerialize]
        public ICommand InstallUpdateCommand => _installUpdateCommand ?? (_installUpdateCommand = new RelayCommand(_ =>
        {
            if (plugin != null && CanInstallUpdate)
                plugin.InstallAvailableUpdateAsync(fromOverlay: false);
        }));

        private ICommand _testUpdateBannerCommand;
        [Playnite.SDK.Data.DontSerialize]
        public ICommand TestUpdateBannerCommand => _testUpdateBannerCommand ?? (_testUpdateBannerCommand = new RelayCommand(_ =>
        {
            if (plugin != null && CanCheckUpdates)
                plugin.TestUpdateBannerAsync();
        }));

        public void SetCheckingUpdates(bool checking, bool showProgressText = true)
        {
            IsCheckingUpdates = checking;
            if (checking && showProgressText)
                UpdateStatusText = Loc.Get("LOCPNO_Set_CheckingUpdates", "Checking GitHub for updates...");
        }

        public void SetDownloadingUpdate(bool downloading, string version)
        {
            IsDownloadingUpdate = downloading;
            if (downloading && !string.IsNullOrWhiteSpace(version))
                UpdateStatusText = Loc.Format("LOCPNO_Set_DownloadingUpdate", "Downloading v{0}...", version);
        }

        public void SetUpdateStatusMessage(string message)
        {
            UpdateStatusText = message ?? string.Empty;
        }

        public void ApplyUpdateStatus(UpdateCheckResult result)
        {
            if (result == null)
            {
                IsUpdateTestActive = false;
                HasUpdateAvailable = false;
                _availableUpdateVersion = string.Empty;
                OnPropertyChanged(nameof(InstallUpdateButtonText));
                AvailableUpdateUrl = AppVersion.ReleasesUrl;
                AvailableUpdateLabel = string.Empty;
                UpdateStatusText = string.Empty;
                return;
            }

            IsUpdateTestActive = result.IsSimulated && result.Success && result.IsUpdateAvailable;

            if (!result.Success)
            {
                HasUpdateAvailable = false;
                _availableUpdateVersion = string.Empty;
                OnPropertyChanged(nameof(InstallUpdateButtonText));
                AvailableUpdateLabel = string.Empty;
                AvailableUpdateUrl = AppVersion.ReleasesUrl;
                UpdateStatusText = Loc.Format("LOCPNO_Set_UpdateError", "Update check failed: {0}", result.Error ?? "unknown error");
                return;
            }

            if (result.IsUpdateAvailable)
            {
                _availableUpdateVersion = result.LatestVersion ?? string.Empty;
                OnPropertyChanged(nameof(InstallUpdateButtonText));
                HasUpdateAvailable = true;
                AvailableUpdateUrl = string.IsNullOrWhiteSpace(result.ReleaseUrl) ? AppVersion.ReleasesUrl : result.ReleaseUrl;
                AvailableUpdateLabel = Loc.Format("LOCPNO_Set_OpenRelease", "Open v{0} release", result.LatestVersion);
                UpdateStatusText = result.IsSimulated
                    ? Loc.Format("LOCPNO_Set_UpdateTestShown", "Test banner active (GitHub latest: v{0}).", result.LatestVersion)
                    : Loc.Format("LOCPNO_Set_UpdateAvailable", "Update available: v{0}.", result.LatestVersion);
            }
            else
            {
                HasUpdateAvailable = false;
                _availableUpdateVersion = string.Empty;
                OnPropertyChanged(nameof(InstallUpdateButtonText));
                AvailableUpdateLabel = string.Empty;
                AvailableUpdateUrl = AppVersion.ReleasesUrl;
                UpdateStatusText = Loc.Format("LOCPNO_Set_UpToDate", "Up to date (latest on GitHub: v{0}).", result.LatestVersion);
            }
        }

        // Backup values for cancel operation
        private ControllerShortcut _controllerShortcutBackup;
        private ControllerComboButton _customComboButton1Backup;
        private ControllerComboButton _customComboButton2Backup;
        private ControllerComboButton _customComboButton3Backup;
        private CloseBehavior _closeBehaviorBackup;
        private bool _debugModeBackup;
        private bool _showRecordGameplayBackup;
        private bool _showRecordRecentBackup;
        private bool _showStreamingBackup;
        private bool _showPerformanceOverlayBackup;
        private bool _showScreenshotGalleryBackup;
        private bool _showWebBrowserBackup;
        private bool _showBatteryBackup;
        private string _recordGameplayShortcutBackup;
        private string _recordRecentShortcutBackup;
        private string _streamingShortcutBackup;
        private string _performanceOverlayShortcutBackup;
        private string _screenshotGalleryPathBackup;
        private string _webBrowserPathBackup;
        private bool _showScreenshotBackup;
        private bool _showInstantReplayBackup;
        private string _screenshotShortcutBackup;
        private string _instantReplayShortcutBackup;
        private bool _keepGameFocusedBackup;
        private bool _suspendGameWhileOverlayOpenBackup;
        private bool _suspendGameInOverlayViewsBackup;
        private bool _checkForUpdatesBackup;

        // Parameterless constructor needed for serialization
        public OverlaySettings()
        {
        }

        // Main constructor that loads saved settings
        public OverlaySettings(PlayniteGameOverlay plugin)
        {
            this.plugin = plugin;

            // Load saved settings
            var savedSettings = plugin.LoadPluginSettings<OverlaySettings>();
            if (savedSettings != null)
            {
                if (savedSettings.ControllerShortcut != null)
                    ControllerShortcut = savedSettings.ControllerShortcut;
                // Unknown values (e.g. a config from a newer version) fall back to the default preset.
                if (!Enum.IsDefined(typeof(ControllerShortcut), ControllerShortcut))
                    ControllerShortcut = ControllerShortcut.StartBack;
                // Missing in 1.0.0 configs -> Start + Back from the parameterless constructor.
                CustomComboButton1 = savedSettings.CustomComboButton1;
                CustomComboButton2 = savedSettings.CustomComboButton2;
                CustomComboButton3 = savedSettings.CustomComboButton3;
                if (savedSettings.CloseBehavior != null)
                    CloseBehavior = savedSettings.CloseBehavior;
                if (savedSettings.DebugMode != null)
                    DebugMode = savedSettings.DebugMode;
                if (savedSettings.AspectRatio != null)
                    AspectRatio = savedSettings.AspectRatio;

                // Load toggle settings
                if (savedSettings.ShowRecordGameplay != null && savedSettings.RecordGameplayShortcut != null)
                {
                    ShowRecordGameplay = savedSettings.ShowRecordGameplay;
                    RecordGameplayShortcut = savedSettings.RecordGameplayShortcut;
                }
                else
                {
                    ShowRecordGameplay = false;
                }
                if (savedSettings.ShowRecordRecent != null && savedSettings.RecordRecentShortcut != null)
                {
                    ShowRecordRecent = savedSettings.ShowRecordRecent;
                    RecordRecentShortcut = savedSettings.RecordRecentShortcut;
                }
                else
                {
                    ShowRecordRecent = false;
                }
                if (savedSettings.ShowStreaming != null && savedSettings.StreamingShortcut != null)
                {
                    ShowStreaming = savedSettings.ShowStreaming;
                    StreamingShortcut = savedSettings.StreamingShortcut;
                }
                else
                {
                    ShowStreaming = false;
                }
                if (savedSettings.ShowPerformanceOverlay != null && savedSettings.PerformanceOverlayShortcut != null)
                {
                    ShowPerformanceOverlay = savedSettings.ShowPerformanceOverlay;
                    PerformanceOverlayShortcut = savedSettings.PerformanceOverlayShortcut;
                }
                else
                {
                    ShowPerformanceOverlay = false;
                }
                if (savedSettings.ShowScreenshotGallery != null && savedSettings.ScreenshotGalleryPath != null)
                {
                    ShowScreenshotGallery = savedSettings.ShowScreenshotGallery;
                    ScreenshotGalleryPath = savedSettings.ScreenshotGalleryPath;
                }
                else
                {
                    ShowScreenshotGallery = false;
                }
                if (savedSettings.ShowWebBrowser != null && savedSettings.WebBrowserPath != null)
                {
                    ShowWebBrowser = savedSettings.ShowWebBrowser;
                    WebBrowserPath = savedSettings.WebBrowserPath;
                }
                else
                {
                    ShowWebBrowser = false;
                }
                if (savedSettings.ShowScreenshot != null && savedSettings.ScreenshotShortcut != null)
                {
                    ShowScreenshot = savedSettings.ShowScreenshot;
                    ScreenshotShortcut = savedSettings.ScreenshotShortcut;
                }
                else
                {
                    ShowScreenshot = false;
                }
                if (savedSettings.ShowInstantReplay != null && savedSettings.InstantReplayShortcut != null)
                {
                    ShowInstantReplay = savedSettings.ShowInstantReplay;
                    InstantReplayShortcut = savedSettings.InstantReplayShortcut;
                }
                else
                {
                    ShowInstantReplay = false;
                }
                if (savedSettings.ShowBattery != null) ShowBattery = savedSettings.ShowBattery;
                // Missing in configs written by <= 1.0.4 -> stay at their defaults (true) from the
                // parameterless constructor used by the JSON deserializer.
                KeepGameFocused = savedSettings.KeepGameFocused;
                SuspendGameWhileOverlayOpen = savedSettings.SuspendGameWhileOverlayOpen;
                SuspendGameInOverlayViews = savedSettings.SuspendGameInOverlayViews;
                CheckForUpdates = savedSettings.CheckForUpdates;
            }
        }

        public void BeginEdit()
        {
            // Backup current values in case user cancels
            _controllerShortcutBackup = ControllerShortcut;
            _customComboButton1Backup = CustomComboButton1;
            _customComboButton2Backup = CustomComboButton2;
            _customComboButton3Backup = CustomComboButton3;
            _debugModeBackup = DebugMode;
            _closeBehaviorBackup = CloseBehavior;

            // Backup toggle values
            _showRecordGameplayBackup = ShowRecordGameplay;
            _showRecordRecentBackup = ShowRecordRecent;
            _showStreamingBackup = ShowStreaming;
            _showPerformanceOverlayBackup = ShowPerformanceOverlay;
            _showScreenshotGalleryBackup = ShowScreenshotGallery;
            _showWebBrowserBackup = ShowWebBrowser;
            _showBatteryBackup = ShowBattery;

            // Backup shortcut and path values
            _recordGameplayShortcutBackup = RecordGameplayShortcut;
            _recordRecentShortcutBackup = RecordRecentShortcut;
            _streamingShortcutBackup = StreamingShortcut;
            _performanceOverlayShortcutBackup = PerformanceOverlayShortcut;
            _screenshotGalleryPathBackup = ScreenshotGalleryPath;
            _webBrowserPathBackup = WebBrowserPath;
            _showScreenshotBackup = ShowScreenshot;
            _showInstantReplayBackup = ShowInstantReplay;
            _screenshotShortcutBackup = ScreenshotShortcut;
            _instantReplayShortcutBackup = InstantReplayShortcut;
            _keepGameFocusedBackup = KeepGameFocused;
            _suspendGameWhileOverlayOpenBackup = SuspendGameWhileOverlayOpen;
            _suspendGameInOverlayViewsBackup = SuspendGameInOverlayViews;
            _checkForUpdatesBackup = CheckForUpdates;
        }

        public void CancelEdit()
        {
            // Restore from backup
            ControllerShortcut = _controllerShortcutBackup;
            CustomComboButton1 = _customComboButton1Backup;
            CustomComboButton2 = _customComboButton2Backup;
            CustomComboButton3 = _customComboButton3Backup;
            DebugMode = _debugModeBackup;
            CloseBehavior = _closeBehaviorBackup;

            // Restore toggle backups
            ShowRecordGameplay = _showRecordGameplayBackup;
            ShowRecordRecent = _showRecordRecentBackup;
            ShowStreaming = _showStreamingBackup;
            ShowPerformanceOverlay = _showPerformanceOverlayBackup;
            ShowScreenshotGallery = _showScreenshotGalleryBackup;
            ShowWebBrowser = _showWebBrowserBackup;
            ShowBattery = _showBatteryBackup;

            // Restore shortcut and path backups
            RecordGameplayShortcut = _recordGameplayShortcutBackup;
            RecordRecentShortcut = _recordRecentShortcutBackup;
            StreamingShortcut = _streamingShortcutBackup;
            PerformanceOverlayShortcut = _performanceOverlayShortcutBackup;
            ScreenshotGalleryPath = _screenshotGalleryPathBackup;
            WebBrowserPath = _webBrowserPathBackup;
            ShowScreenshot = _showScreenshotBackup;
            ShowInstantReplay = _showInstantReplayBackup;
            ScreenshotShortcut = _screenshotShortcutBackup;
            InstantReplayShortcut = _instantReplayShortcutBackup;
            KeepGameFocused = _keepGameFocusedBackup;
            SuspendGameWhileOverlayOpen = _suspendGameWhileOverlayOpenBackup;
            SuspendGameInOverlayViews = _suspendGameInOverlayViewsBackup;
            CheckForUpdates = _checkForUpdatesBackup;
        }

        public void EndEdit()
        {
            // Save settings to persistent storage
            plugin.SavePluginSettings(this);
            plugin.ReloadOverlay(this);
        }

        public bool VerifySettings(out List<string> errors)
        {
            errors = new List<string>();
            if (ControllerShortcut == ControllerShortcut.Custom && CustomComboSelection().Count < 2)
            {
                errors.Add(Loc.Get("LOCPNO_Err_CustomComboMin", "Playnite Next Overlay: pick at least 2 different buttons for the custom controller combination."));
            }
            return errors.Count == 0;
        }
    }

    public enum ControllerShortcut
    {
        [Description("Start + Back")]
        StartBack,

        [Description("Guide (Xbox) button")]
        Guide,

        [Description("Off")]
        None,

        // Added in 1.0.3. Appended so the numbers saved by 1.0.0 (0..2) keep their meaning.
        [Description("Custom combination")]
        Custom
    }

    /// <summary>Buttons that can be part of a custom controller combination. Values are saved in the config: do not renumber.</summary>
    public enum ControllerComboButton
    {
        [Description("(none)")] None = 0,
        [Description("Start / Menu")] Start = 1,
        [Description("Back / View")] Back = 2,
        [Description("Guide (Xbox)")] Guide = 3,
        [Description("LB (left bumper)")] LeftShoulder = 4,
        [Description("RB (right bumper)")] RightShoulder = 5,
        [Description("LT (left trigger)")] LeftTrigger = 6,
        [Description("RT (right trigger)")] RightTrigger = 7,
        [Description("LS (left stick click)")] LeftStick = 8,
        [Description("RS (right stick click)")] RightStick = 9,
        [Description("A")] A = 10,
        [Description("B")] B = 11,
        [Description("X")] X = 12,
        [Description("Y")] Y = 13,
        [Description("D-pad Up")] DPadUp = 14,
        [Description("D-pad Down")] DPadDown = 15,
        [Description("D-pad Left")] DPadLeft = 16,
        [Description("D-pad Right")] DPadRight = 17
    }

    public static class ControllerComboButtons
    {
        public static ControllerInput ToInput(ControllerComboButton b)
        {
            switch (b)
            {
                case ControllerComboButton.Start: return ControllerInput.Start;
                case ControllerComboButton.Back: return ControllerInput.Back;
                case ControllerComboButton.Guide: return ControllerInput.Guide;
                case ControllerComboButton.LeftShoulder: return ControllerInput.LeftShoulder;
                case ControllerComboButton.RightShoulder: return ControllerInput.RightShoulder;
                case ControllerComboButton.LeftTrigger: return ControllerInput.TriggerLeft;
                case ControllerComboButton.RightTrigger: return ControllerInput.TriggerRight;
                case ControllerComboButton.LeftStick: return ControllerInput.LeftStick;
                case ControllerComboButton.RightStick: return ControllerInput.RightStick;
                case ControllerComboButton.A: return ControllerInput.A;
                case ControllerComboButton.B: return ControllerInput.B;
                case ControllerComboButton.X: return ControllerInput.X;
                case ControllerComboButton.Y: return ControllerInput.Y;
                case ControllerComboButton.DPadUp: return ControllerInput.DPadUp;
                case ControllerComboButton.DPadDown: return ControllerInput.DPadDown;
                case ControllerComboButton.DPadLeft: return ControllerInput.DPadLeft;
                case ControllerComboButton.DPadRight: return ControllerInput.DPadRight;
                default: return ControllerInput.None;
            }
        }

        public static string ShortName(ControllerComboButton b)
        {
            switch (b)
            {
                case ControllerComboButton.LeftShoulder: return "LB";
                case ControllerComboButton.RightShoulder: return "RB";
                case ControllerComboButton.LeftTrigger: return "LT";
                case ControllerComboButton.RightTrigger: return "RT";
                case ControllerComboButton.LeftStick: return "LS";
                case ControllerComboButton.RightStick: return "RS";
                case ControllerComboButton.DPadUp: return "D-pad Up";
                case ControllerComboButton.DPadDown: return "D-pad Down";
                case ControllerComboButton.DPadLeft: return "D-pad Left";
                case ControllerComboButton.DPadRight: return "D-pad Right";
                default: return b.ToString();
            }
        }
    }


    public enum CloseBehavior
    {
        [Description("Ask the game to close")]
        CloseWindow,

        [Description("Force the game to quit")]
        EndTask,

        [Description("Ask, then force quit")]
        CloseAndEnd
    }

    public enum AspectRatio
    {
        Portrait,
        Landscape,
        Square
    }

    public class ControllerState
    {
        public bool ButtonA { get; set; }
        public bool ButtonB { get; set; }
        public bool ButtonX { get; set; }
        public bool ButtonY { get; set; }
        public bool ButtonStart { get; set; }
        public bool ButtonBack { get; set; }
        public bool ButtonLeftBumper { get; set; }
        public bool ButtonRightBumper { get; set; }
        public Direction LeftStick { get; set; }
        public Direction RightStick { get; set; }
        public bool ButtonDPadUp { get; set; }
        public bool ButtonDPadDown { get; set; }
        public bool ButtonDPadLeft { get; set; }
        public bool ButtonDPadRight { get; set; }
        public bool ButtonGuide { get; set; } // Xbox Guide button
        public bool ButtonLeftTrigger { get; set; }
        public bool ButtonRightTrigger { get; set; }

        public ControllerInput? Update(OnControllerButtonStateChangedArgs args)
        {
            if (args == null)
            {
                return null;
            }
            return Update(args.Button, args.State == ControllerInputState.Pressed);
        }

        public ControllerInput? Update(ControllerInput button, bool pressed)
        {
            switch (button)
            {
                case ControllerInput.A:
                    ButtonA = pressed;
                    break;
                case ControllerInput.B:
                    ButtonB = pressed;
                    break;
                case ControllerInput.X:
                    ButtonX = pressed;
                    break;
                case ControllerInput.Y:
                    ButtonY = pressed;
                    break;
                case ControllerInput.Start:
                    ButtonStart = pressed;
                    break;
                case ControllerInput.Back:
                    ButtonBack = pressed;
                    break;
                case ControllerInput.LeftShoulder:
                    ButtonLeftBumper = pressed;
                    break;
                case ControllerInput.RightShoulder:
                    ButtonRightBumper = pressed;
                    break;
                case ControllerInput.TriggerLeft:
                    ButtonLeftTrigger = pressed;
                    break;
                case ControllerInput.TriggerRight:
                    ButtonRightTrigger = pressed;
                    break;
                case ControllerInput.DPadUp:
                    ButtonDPadUp = pressed;
                    break;
                case ControllerInput.DPadDown:
                    ButtonDPadDown = pressed;
                    break;
                case ControllerInput.DPadLeft:
                    ButtonDPadLeft = pressed;
                    break;
                case ControllerInput.DPadRight:
                    ButtonDPadRight = pressed;
                    break;
                case ControllerInput.Guide:
                    ButtonGuide = pressed; // Xbox Guide button
                    break;
                case ControllerInput.LeftStickRight:
                    LeftStick = pressed ? Direction.Right : Direction.None;
                    break;
                case ControllerInput.LeftStickLeft:
                    LeftStick = pressed ? Direction.Left : Direction.None;
                    break;
                case ControllerInput.LeftStickUp:
                    LeftStick = pressed ? Direction.Up : Direction.None;
                    break;
                case ControllerInput.LeftStickDown:
                    LeftStick = pressed ? Direction.Down : Direction.None;
                    break;
                case ControllerInput.RightStickRight:
                    RightStick = pressed ? Direction.Right : Direction.None;
                    break;
                case ControllerInput.RightStickLeft:
                    RightStick = pressed ? Direction.Left : Direction.None;
                    break;
                case ControllerInput.RightStickUp:
                    RightStick = pressed ? Direction.Up : Direction.None;
                    break;
                case ControllerInput.RightStickDown:
                    RightStick = pressed ? Direction.Down : Direction.None;
                    break;
            }

            if (pressed)
            {
                return button;
            }
            else
            {
                // Return null if the button was released
                return null;
            }
        }
    }

    public enum Direction
    {
        Up,
        Down,
        Left,
        Right,
        None
    }
}