using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using EyeRest.Models;
using EyeRest.UI.Views;
using Microsoft.Extensions.Logging;

namespace EyeRest.Services
{
    public class AvaloniaNotificationService : INotificationService
    {
        private readonly ILogger<AvaloniaNotificationService> _logger;
        private readonly IScreenOverlayService _screenOverlayService;
        private readonly IConfigurationService _configurationService;
        private readonly IAudioService _audioService;
        private readonly IPopupWindowFactory _popupWindowFactory;
        private ITimerService? _timerService;
        private PopupWindow? _currentPopup;
        private readonly List<Window> _overlayWindows = new();
        private readonly object _lockObject = new();
        private bool _isTestMode;

        public bool IsTestMode => _isTestMode;
        public bool IsBreakWarningActive { get; private set; }
        public bool IsEyeRestWarningActive { get; private set; }
        public bool IsAnyPopupActive => _currentPopup != null;
        public bool IsBreakActive { get; private set; }

        public AvaloniaNotificationService(
            IScreenOverlayService screenOverlayService,
            IConfigurationService configurationService,
            IAudioService audioService,
            IPopupWindowFactory popupWindowFactory,
            ILogger<AvaloniaNotificationService> logger)
        {
            _screenOverlayService = screenOverlayService;
            _configurationService = configurationService;
            _audioService = audioService;
            _popupWindowFactory = popupWindowFactory;
            _logger = logger;
        }

        public void SetTimerService(ITimerService timerService) => _timerService = timerService;

        /// <summary>
        /// BL-002 M5: fire-and-forget play of a per-channel audio config. Runs on the
        /// thread-pool so the popup show/close path doesn't block on audio I/O. The
        /// inner exception is swallowed and logged — audio is non-critical for the
        /// popup pipeline; a missing custom file or unreachable URL must NOT prevent
        /// the timer from working.
        /// </summary>
        private void FireChannelAudio(AudioChannel channel, Func<AppConfiguration, AudioChannelConfig> selector)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var config = await _configurationService.LoadConfigurationAsync().ConfigureAwait(false);
                    var channelConfig = selector(config);
                    await _audioService.PlayChannelAsync(channel, channelConfig).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Channel audio fire-and-forget failed for {Channel}", channel);
                }
            });
        }

        public async Task ShowEyeRestWarningAsync(TimeSpan timeUntilBreak)
        {
            _isTestMode = false;
            await ShowEyeRestWarningInternalAsync(timeUntilBreak);
        }

        public async Task ShowEyeRestWarningTestAsync(TimeSpan timeUntilBreak)
        {
            _isTestMode = true;
            await ShowEyeRestWarningInternalAsync(timeUntilBreak);
        }

        private async Task ShowEyeRestWarningInternalAsync(TimeSpan timeUntilBreak)
        {
            // Load config OFF the UI thread first (mirrors the reminder popups).
            var warningConfig = await _configurationService.LoadConfigurationAsync();

            var tcs = new TaskCompletionSource<bool>();
            PopupWindow? myPopup = null;
            long myLease = 0;

            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    _logger.LogInformation("Showing eye rest warning popup");
                    IsEyeRestWarningActive = true;
                    CloseCurrentPopup(); // Close any existing popup first
                    myPopup = (PopupWindow)_popupWindowFactory.CreateEyeRestWarningPopup();
                    if (myPopup.PopupContent is EyeRestWarningPopup displayEyeRestWarning)
                        displayEyeRestWarning.ApplyDisplayMode(warningConfig.EyeRest.DisplayMode);
                    myLease = myPopup.Lease;
                    _currentPopup = myPopup;
                    myPopup.PositionOnScreen(MapPlacement(warningConfig.EyeRest.PopupPosition));

                    // Deferred via Dispatcher.Post — see ShowBreakReminderInternalAsync
                    // for the full race-condition explanation.
                    myPopup.Closed += (_, _) =>
                        Dispatcher.UIThread.Post(
                            () => tcs.TrySetResult(false),
                            DispatcherPriority.Background);

                    myPopup.Show();

                    if (myPopup.PopupContent is EyeRestWarningPopup warningPopup)
                    {
                        var totalSeconds = (int)timeUntilBreak.TotalSeconds;
                        warningPopup.StartCountdown(totalSeconds);
                        warningPopup.WarningCompleted += (s, e) => tcs.TrySetResult(true);
                        // Countdown updates are driven by TimerService via
                        // UpdateEyeRestWarningCountdown() — no local timer needed.
                    }
                    else
                    {
                        tcs.TrySetResult(true);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error showing eye rest warning");
                    tcs.TrySetResult(false);
                }
            });

            // Wait off the UI thread — no deadlock
            await Task.WhenAny(tcs.Task, Task.Delay(timeUntilBreak));

            // Close only OUR popup (not a newer one that replaced it)
            Dispatcher.UIThread.Post(() =>
            {
                CloseSpecificPopup(myPopup, myLease);
                IsEyeRestWarningActive = false;
            });
        }

        public async Task<bool> ShowEyeRestReminderAsync(TimeSpan duration)
        {
            _isTestMode = false;
            return await ShowEyeRestReminderInternalAsync(duration);
        }

        public async Task ShowEyeRestReminderTestAsync(TimeSpan duration)
        {
            _isTestMode = true;
            await ShowEyeRestReminderInternalAsync(duration);
        }

        private async Task<bool> ShowEyeRestReminderInternalAsync(TimeSpan duration)
        {
            // Load config OFF the UI thread first (mirrors BreakInternal).
            var config = await _configurationService.LoadConfigurationAsync();

            var tcs = new TaskCompletionSource<bool>();
            PopupWindow? myPopup = null;
            long myLease = 0;

            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    _logger.LogInformation("Showing eye rest reminder popup for {Duration}", duration);
                    CloseCurrentPopup(); // Close any existing popup (e.g., warning) first
                    // Defensive: a prior popup's overlays could outlive its popup
                    // if cleanup raced with this show path. Tear them down before we
                    // potentially show our own — HideDimOverlays is idempotent (no-op on empty).
                    HideDimOverlays();

                    if (config.EyeRest.OverlayEnabled)
                        ShowDimOverlays(config.EyeRest.OverlayOpacityPercent);

                    myPopup = (PopupWindow)_popupWindowFactory.CreateEyeRestPopup();
                    if (myPopup.PopupContent is EyeRestPopup displayEyeRest)
                        displayEyeRest.ApplyDisplayMode(config.EyeRest.DisplayMode);
                    myLease = myPopup.Lease;
                    _currentPopup = myPopup;
                    myPopup.PositionOnScreen(MapPlacement(config.EyeRest.PopupPosition));

                    // Deferred via Dispatcher.Post — see ShowBreakReminderInternalAsync
                    // for the full race-condition explanation.
                    // BL-002 M5: also fire the EyeRest END channel audio on any close path.
                    myPopup.Closed += (_, _) =>
                    {
                        FireChannelAudio(AudioChannel.EyeRestEnd, c => c.EyeRest.EndAudio);
                        Dispatcher.UIThread.Post(
                            () => tcs.TrySetResult(false),
                            DispatcherPriority.Background);
                    };

                    myPopup.Show();

                    // Keep the popup above any dim overlays (Windows z-order; no-op
                    // elsewhere). Overlays are only shown when EyeRest.OverlayEnabled,
                    // but re-asserting topmost is harmless when there are none.
                    RaisePopupAboveOverlays(myPopup);
                    var eyeRestPopupRef = myPopup;
                    Dispatcher.UIThread.Post(() => RaisePopupAboveOverlays(eyeRestPopupRef),
                        DispatcherPriority.Background);

                    // BL-002 M5: fire the EyeRest START channel audio after the popup is shown.
                    FireChannelAudio(AudioChannel.EyeRestStart, c => c.EyeRest.StartAudio);

                    if (myPopup.PopupContent is EyeRestPopup eyeRestPopup)
                    {
                        eyeRestPopup.Completed += (s, e) => tcs.TrySetResult(true);
                        eyeRestPopup.StartCountdown(duration);
                    }
                    else
                    {
                        tcs.TrySetResult(true);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error showing eye rest reminder");
                    tcs.TrySetResult(false);
                }
            });

            // Wait off the UI thread — no deadlock
            await Task.WhenAny(tcs.Task, Task.Delay(duration + TimeSpan.FromSeconds(2)));

            Dispatcher.UIThread.Post(() =>
            {
                // Unconditional cleanup: HideDimOverlays is idempotent, and gating
                // on the captured config value would leak overlay windows if the user
                // toggled OverlayEnabled off during the popup's lifetime.
                HideDimOverlays();
                CloseSpecificPopup(myPopup, myLease);
            });

            // Genuine completion (EyeRestPopup.Completed → tcs(true)) vs. system force-close
            // (Closed → tcs(false)) vs. abnormal timeout (tcs not completed → treat as not-completed).
            // Callers gate "Eye rest completed" analytics on this so a force-closed/abandoned popup
            // never fabricates a completion (2026-06-03; replaces the presence-gate defeated by the
            // presence-flip ordering race in MacOSUserPresenceService).
            return tcs.Task.IsCompletedSuccessfully && tcs.Task.Result;
        }

        private PopupPlacement MapPlacement(PopupPosition position) => position switch
        {
            PopupPosition.Center        => PopupPlacement.Center,
            PopupPosition.TopLeft       => PopupPlacement.TopLeft,
            PopupPosition.TopCenter     => PopupPlacement.TopCenter,
            PopupPosition.TopRight      => PopupPlacement.TopRight,
            PopupPosition.LeftCenter    => PopupPlacement.LeftCenter,
            PopupPosition.RightCenter   => PopupPlacement.RightCenter,
            PopupPosition.BottomLeft    => PopupPlacement.BottomLeft,
            PopupPosition.BottomCenter  => PopupPlacement.BottomCenter,
            PopupPosition.BottomRight   => PopupPlacement.BottomRight,
            _ => LogUnknownPositionAndFallback(position),
        };

        private PopupPlacement LogUnknownPositionAndFallback(PopupPosition position)
        {
            _logger.LogWarning("Unknown PopupPosition value {Value} — defaulting to TopRight. Possible config corruption or forward-compat from newer build.", position);
            return PopupPlacement.TopRight;
        }

        public async Task ShowBreakWarningAsync(TimeSpan timeUntilBreak)
        {
            _isTestMode = false;
            await ShowBreakWarningInternalAsync(timeUntilBreak);
        }

        public async Task ShowBreakWarningTestAsync(TimeSpan timeUntilBreak)
        {
            _isTestMode = true;
            await ShowBreakWarningInternalAsync(timeUntilBreak);
        }

        private async Task ShowBreakWarningInternalAsync(TimeSpan timeUntilBreak)
        {
            // Load config OFF the UI thread first (mirrors the reminder popups).
            var warningConfig = await _configurationService.LoadConfigurationAsync();

            var tcs = new TaskCompletionSource<bool>();
            PopupWindow? myPopup = null;
            long myLease = 0;

            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    _logger.LogInformation("Showing break warning popup");
                    IsBreakWarningActive = true;
                    CloseCurrentPopup();
                    myPopup = (PopupWindow)_popupWindowFactory.CreateBreakWarningPopup();
                    if (myPopup.PopupContent is BreakWarningPopup displayBreakWarning)
                        displayBreakWarning.ApplyDisplayMode(warningConfig.Break.DisplayMode);
                    myLease = myPopup.Lease;
                    _currentPopup = myPopup;
                    myPopup.PositionOnScreen(MapPlacement(warningConfig.Break.PopupPosition));

                    // Symmetric defence; deferred via Dispatcher.Post for the same reason
                    // documented in ShowBreakReminderInternalAsync — the factory's
                    // Completed → popup.ReleaseToPool(lease) handler fires myPopup.Closed synchronously
                    // before the inner Completed handler can resolve with `true`.
                    myPopup.Closed += (_, _) =>
                        Dispatcher.UIThread.Post(
                            () => tcs.TrySetResult(false),
                            DispatcherPriority.Background);

                    myPopup.Show();

                    // Fire the BreakWarning audio after the popup is shown.
                    // Shares Break.StartAudio config (same sound registered in BundledSoundCache).
                    FireChannelAudio(AudioChannel.BreakWarning, c => c.Break.StartAudio);

                    if (myPopup.PopupContent is BreakWarningPopup breakWarningPopup)
                    {
                        breakWarningPopup.StartCountdown(timeUntilBreak);
                        breakWarningPopup.Completed += (s, e) => tcs.TrySetResult(true);
                        // Countdown updates are driven by TimerService via
                        // UpdateBreakWarningCountdown() — no local timer needed.
                    }
                    else
                    {
                        tcs.TrySetResult(true);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error showing break warning");
                    tcs.TrySetResult(false);
                }
            });

            // Wait off the UI thread — no deadlock
            await Task.WhenAny(tcs.Task, Task.Delay(timeUntilBreak));

            Dispatcher.UIThread.Post(() =>
            {
                CloseSpecificPopup(myPopup, myLease);
                IsBreakWarningActive = false;
            });
        }

        public async Task<BreakAction> ShowBreakReminderAsync(TimeSpan duration, IProgress<double> progress, int consecutiveDelayCount = 0, int maxDelays = 0)
        {
            _isTestMode = false;
            return await ShowBreakReminderInternalAsync(duration, progress, consecutiveDelayCount, maxDelays);
        }

        public async Task<BreakAction> ShowBreakReminderTestAsync(TimeSpan duration, IProgress<double> progress)
        {
            _isTestMode = true;
            try
            {
                // Isolated test popup — does NOT modify _currentPopup or IsBreakActive.
                // Does show dim overlays to match real break behavior.
                var config = await _configurationService.LoadConfigurationAsync();
                var tcs = new TaskCompletionSource<BreakAction>();
                PopupWindow? testPopup = null;
                long testLease = 0;

                Dispatcher.UIThread.Post(() =>
                {
                    try
                    {
                        _logger.LogInformation("TEST MODE: Showing isolated break reminder popup for {Duration}", duration);

                        if (config.Break.OverlayEnabled)
                            ShowDimOverlays(config.Break.OverlayOpacityPercent);

                        testPopup = (PopupWindow)_popupWindowFactory.CreateBreakPopup();
                        if (testPopup.PopupContent is BreakPopup displayTestBreak)
                            displayTestBreak.ApplyDisplayMode(config.Break.DisplayMode);
                        testLease = testPopup.Lease;
                        testPopup.PositionOnScreen(MapPlacement(config.Break.PopupPosition));
                        testPopup.Show();

                        // Keep the test popup above the dim overlays (Windows z-order).
                        RaisePopupAboveOverlays(testPopup);
                        var testPopupRef = testPopup;
                        Dispatcher.UIThread.Post(() => RaisePopupAboveOverlays(testPopupRef),
                            DispatcherPriority.Background);

                        if (testPopup.PopupContent is BreakPopup breakPopup)
                        {
                            breakPopup.SetConfiguration(
                                config.Break.RequireConfirmationAfterBreak,
                                config.Break.ResetTimersOnBreakConfirmation);

                            breakPopup.ActionSelected += (s, action) => tcs.TrySetResult(action);
                            breakPopup.StartCountdown(duration, progress);
                        }
                        else
                        {
                            tcs.TrySetResult(BreakAction.Completed);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error showing test break reminder");
                        tcs.TrySetResult(BreakAction.Completed);
                    }
                });

                var result = await tcs.Task;

                Dispatcher.UIThread.Post(() =>
                {
                    HideDimOverlays();
                    try { testPopup?.ReleaseToPool(testLease); } catch { }
                });

                return result;
            }
            finally
            {
                _isTestMode = false;
            }
        }

        private async Task<BreakAction> ShowBreakReminderInternalAsync(TimeSpan duration, IProgress<double> progress, int consecutiveDelayCount = 0, int maxDelays = 0)
        {
            // Load config off the UI thread first
            var config = await _configurationService.LoadConfigurationAsync();

            var tcs = new TaskCompletionSource<BreakAction>();
            PopupWindow? myPopup = null;
            long myLease = 0;

            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    _logger.LogInformation("Showing break reminder popup for {Duration}", duration);
                    IsBreakActive = true;

                    CloseCurrentPopup();
                    if (config.Break.OverlayEnabled)
                        ShowDimOverlays(config.Break.OverlayOpacityPercent);

                    myPopup = (PopupWindow)_popupWindowFactory.CreateBreakPopup();
                    if (myPopup.PopupContent is BreakPopup displayBreak)
                        displayBreak.ApplyDisplayMode(config.Break.DisplayMode);
                    myLease = myPopup.Lease;
                    _currentPopup = myPopup;
                    myPopup.PositionOnScreen(MapPlacement(config.Break.PopupPosition));

                    // Safety net: any close path that does NOT go through ActionSelected
                    // (system force-close on session reset / away, app shutdown, etc.) must still
                    // resolve the awaiting task so the orchestrator can clean up. It resolves to
                    // AutoDismissed — NOT Skipped — because a system/programmatic close is not a
                    // user action and must never be recorded as "Break skipped by user".
                    // (2026-06-03 fix: force-closing an abandoned overnight popup was fabricating
                    // BreakSkipped analytics rows. A real Skip click goes through ActionSelected
                    // → BreakAction.Skipped below and still records correctly.)
                    //
                    // CRITICAL (2026-04-28 regression): the resolution must be DEFERRED via
                    // Dispatcher.Post. The factory's ActionSelected handler (registered first)
                    // calls popup.ReleaseToPool(lease) synchronously, which fires myPopup.Closed inside the
                    // multicast-delegate chain BEFORE the inner ActionSelected handler that
                    // resolves with the user's actual action runs. Direct resolution here
                    // races and wins, converting "Delay 5 Minutes" into AutoDismissed.
                    // Background priority defers until the synchronous ActionSelected chain
                    // completes — by then tcs is already resolved with the user's action and
                    // this AutoDismissed TrySetResult is a no-op. For pure force-close paths (no
                    // ActionSelected fires), the deferred AutoDismissed wins as intended.
                    myPopup.Closed += (_, _) =>
                    {
                        Dispatcher.UIThread.Post(
                            () => tcs.TrySetResult(BreakAction.AutoDismissed),
                            DispatcherPriority.Background);
                    };

                    myPopup.Show();

                    // Keep the popup above the just-shown dim overlays (Windows z-order;
                    // no-op elsewhere). Raise again at Background priority so it wins after
                    // the deferred size-driven reposition settles.
                    RaisePopupAboveOverlays(myPopup);
                    var breakPopupRef = myPopup;
                    Dispatcher.UIThread.Post(() => RaisePopupAboveOverlays(breakPopupRef),
                        DispatcherPriority.Background);

                    // BL-002 M5: fire the Break START channel audio after the popup is shown.
                    FireChannelAudio(AudioChannel.BreakStart, c => c.Break.StartAudio);

                    if (myPopup.PopupContent is BreakPopup breakPopup)
                    {
                        breakPopup.SetConfiguration(
                            config.Break.RequireConfirmationAfterBreak,
                            config.Break.ResetTimersOnBreakConfirmation);

                        breakPopup.SetDelayChipState(consecutiveDelayCount, maxDelays);

                        breakPopup.ActionSelected += (s, action) => tcs.TrySetResult(action);

                        // Fire BreakEnd the moment the countdown elapses, NOT when
                        // the user dismisses the Complete dialog — the audio should
                        // accompany the natural end of the rest period.
                        breakPopup.CountdownCompleted += (_, _) =>
                            FireChannelAudio(AudioChannel.BreakEnd, c => c.Break.EndAudio);

                        breakPopup.StartCountdown(duration, progress);
                    }
                    else
                    {
                        tcs.TrySetResult(BreakAction.Completed);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error showing break reminder");
                    tcs.TrySetResult(BreakAction.Completed);
                }
            });

            // Wait off the UI thread — no deadlock
            var result = await tcs.Task;

            Dispatcher.UIThread.Post(() =>
            {
                HideDimOverlays();
                CloseSpecificPopup(myPopup, myLease);
                IsBreakActive = false;
            });

            return result;
        }

        public async Task HideAllNotifications()
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                HideDimOverlays();
                CloseCurrentPopup();
                IsEyeRestWarningActive = false;
                IsBreakWarningActive = false;
                IsBreakActive = false;
            });
        }

        public void UpdateEyeRestWarningCountdown(TimeSpan remaining)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_currentPopup?.PopupContent is EyeRestWarningPopup warningPopup)
                {
                    warningPopup.UpdateCountdown(remaining);
                }
            });
        }

        public void UpdateBreakWarningCountdown(TimeSpan remaining)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_currentPopup?.PopupContent is BreakWarningPopup warningPopup)
                {
                    warningPopup.UpdateCountdown(remaining);
                }
            });
        }

        public void StartEyeRestWarningCountdown(TimeSpan duration)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_currentPopup?.PopupContent is EyeRestWarningPopup warningPopup)
                {
                    warningPopup.StartCountdown((int)duration.TotalSeconds);
                }
            });
        }

        public void StartBreakWarningCountdown(TimeSpan duration)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_currentPopup?.PopupContent is BreakWarningPopup warningPopup)
                {
                    warningPopup.StartCountdown(duration);
                }
            });
        }

        #region Screen Dimming Overlays

        // Pool of reusable dim-overlay windows (one per screen). Windows are created once and
        // reused across cycles — Show()/Hide() rather than new/Close() — to avoid leaking
        // Avalonia.Controls.Window + their visual trees (and the backing NSWindow Mach ports)
        // on every break/eye-rest cycle. Confirmed leak: see docs/plan/008. The pool size
        // tracks the current screen count and is therefore bounded.

        /// <summary>
        /// Shows semi-transparent dark overlay windows on all screens for break dimming,
        /// reusing pooled windows to avoid per-cycle allocation.
        /// </summary>
        private void ShowDimOverlays(int opacityPercent = 50)
        {
            try
            {
                var app = Application.Current;
                if (app?.ApplicationLifetime is not Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
                    return;

                var screens = desktop.MainWindow?.Screens.All;
                if (screens == null || screens.Count == 0)
                {
                    HideDimOverlays();
                    return;
                }

                var opacity = opacityPercent / 100.0;
                var brush = new SolidColorBrush(Color.FromArgb((byte)(opacity * 255), 0, 0, 0));
                int screenCount = screens.Count; // stable snapshot for trim + show

                // Trim the pool if the screen count decreased since last time.
                while (_overlayWindows.Count > screenCount)
                {
                    var extra = _overlayWindows[_overlayWindows.Count - 1];
                    _overlayWindows.RemoveAt(_overlayWindows.Count - 1);
                    try { extra.Close(); } catch { /* best effort */ }
                }

                for (int i = 0; i < screenCount; i++)
                {
                    var screen = screens[i];
                    Window overlay;
                    if (i < _overlayWindows.Count)
                    {
                        overlay = _overlayWindows[i]; // reuse pooled window
                    }
                    else
                    {
                        overlay = CreateOverlayWindow();
                        _overlayWindows.Add(overlay);
                    }

                    overlay.Background = brush;
                    overlay.Width = screen.Bounds.Width / screen.Scaling;
                    overlay.Height = screen.Bounds.Height / screen.Scaling;
                    overlay.Position = new PixelPoint(screen.Bounds.X, screen.Bounds.Y);
                    overlay.Show();
                }

                _logger.LogInformation("Showed {Count} dim overlay(s) at {Opacity}% opacity",
                    screenCount, opacityPercent);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error showing dim overlays");
            }
        }

        /// <summary>
        /// Creates a single reusable overlay window. Called once per pool slot; the window is
        /// then reused (Show/Hide) for the lifetime of the service.
        /// </summary>
        private Window CreateOverlayWindow()
        {
            var overlay = new Window
            {
                SystemDecorations = SystemDecorations.None,
                Topmost = true,
                ShowInTaskbar = false,
                CanResize = false,
                ShowActivated = false,
                TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent },
            };

            // Click on overlay hides the dim on that screen (don't block the user). The window
            // stays in the pool (Hide, not Close) so it can be reused on the next cycle.
            overlay.PointerPressed += (s, e) =>
            {
                if (s is Window overlayWin)
                {
                    try { overlayWin.Hide(); } catch { /* best effort */ }
                    _logger.LogInformation("User clicked dim overlay - hidden for this screen");
                }
            };

            return overlay;
        }

        // Win32 z-order control: raise a popup above the dim overlays on Windows.
        private static readonly IntPtr HWND_TOPMOST = new(-1);
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int X, int Y, int cx, int cy, uint uFlags);

        // X11 z-order control: raise a popup above the dim overlays on Linux. Both the
        // popup and the overlays carry _NET_WM_STATE_ABOVE (Topmost), so raising within
        // that layer puts the popup on top. Plain XRaiseWindow is unreliable: Mutter-family
        // WMs (GNOME, Cinnamon's Muffin) apply focus-stealing prevention to client raise
        // requests and may ignore them. The EWMH _NET_RESTACK_WINDOW client message with
        // source indication 2 ("pager/direct user action") is honored unconditionally.
        // Bound to the runtime soname so no -dev package is needed.
        [DllImport("libX11.so.6")]
        private static extern IntPtr XOpenDisplay(string? display);

        [DllImport("libX11.so.6")]
        private static extern int XRaiseWindow(IntPtr display, IntPtr window);

        [DllImport("libX11.so.6")]
        private static extern int XCloseDisplay(IntPtr display);

        [DllImport("libX11.so.6")]
        private static extern IntPtr XDefaultRootWindow(IntPtr display);

        [DllImport("libX11.so.6", CharSet = CharSet.Ansi)]
        private static extern IntPtr XInternAtom(IntPtr display, string atomName, bool onlyIfExists);

        [DllImport("libX11.so.6")]
        private static extern int XSendEvent(IntPtr display, IntPtr window, bool propagate,
            IntPtr eventMask, ref XClientMessageEvent evt);

        private const int ClientMessage = 33;
        private const long SubstructureNotifyMask = 1L << 19;
        private const long SubstructureRedirectMask = 1L << 20;

        // Matches the C XClientMessageEvent layout on LP64; Size pads it to the full
        // 192-byte XEvent union that XSendEvent copies from.
        [StructLayout(LayoutKind.Sequential, Size = 192)]
        private struct XClientMessageEvent
        {
            public int type;
            public IntPtr serial;
            public int send_event;
            public IntPtr display;
            public IntPtr window;
            public IntPtr message_type;
            public int format;
            public IntPtr l0;
            public IntPtr l1;
            public IntPtr l2;
            public IntPtr l3;
            public IntPtr l4;
        }

        /// <summary>
        /// Re-asserts the popup to the top of the topmost z-order band so the full-screen
        /// dim overlays (also topmost, shown just before the popup) never sit above it.
        /// Windows: SetWindowPos(HWND_TOPMOST, SWP_NOACTIVATE). Linux/X11: EWMH
        /// _NET_RESTACK_WINDOW (pager source). This is the analogue of the macOS
        /// NSFloatingWindowLevel lift in <c>PopupWindow.ApplyShowState</c>; without it the
        /// popup itself appears dimmed. Neither path steals focus. No-op on macOS.
        /// On Linux the raise is re-asserted after a short delay as well — the WM decides
        /// stacking when the window is actually mapped, which can happen after the
        /// immediate raise (pooled popup shells remap asynchronously).
        /// </summary>
        private void RaisePopupAboveOverlays(PopupWindow? popup)
        {
            if (popup == null || !(OperatingSystem.IsWindows() || OperatingSystem.IsLinux()))
                return;

            RaisePopupAboveOverlaysCore(popup);

            if (OperatingSystem.IsLinux())
            {
                DispatcherTimer.RunOnce(() => RaisePopupAboveOverlaysCore(popup),
                    TimeSpan.FromMilliseconds(300));
            }
        }

        private void RaisePopupAboveOverlaysCore(PopupWindow popup)
        {
            try
            {
                var handle = popup.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
                if (handle == IntPtr.Zero)
                    return;

                if (OperatingSystem.IsWindows())
                {
                    SetWindowPos(handle, HWND_TOPMOST, 0, 0, 0, 0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                }
                else
                {
                    // The Avalonia X11 platform handle is the X window id.
                    var display = XOpenDisplay(null);
                    if (display == IntPtr.Zero)
                        return;

                    try
                    {
                        XRaiseWindow(display, handle);

                        // EWMH restack: window to top of its layer, as a user/pager action
                        // so Mutter/Muffin's focus-stealing prevention doesn't discard it.
                        var evt = new XClientMessageEvent
                        {
                            type = ClientMessage,
                            window = handle,
                            message_type = XInternAtom(display, "_NET_RESTACK_WINDOW", false),
                            format = 32,
                            l0 = new IntPtr(2), // source indication: pager / direct user action
                            l1 = IntPtr.Zero,   // sibling: none
                            l2 = IntPtr.Zero,   // detail: Above
                        };
                        XSendEvent(display, XDefaultRootWindow(display), false,
                            new IntPtr(SubstructureRedirectMask | SubstructureNotifyMask), ref evt);
                    }
                    finally
                    {
                        XCloseDisplay(display); // XCloseDisplay flushes the requests
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to raise popup above dim overlays");
            }
        }

        /// <summary>
        /// Hides all dim overlay windows, keeping them pooled for reuse.
        /// </summary>
        private void HideDimOverlays()
        {
            foreach (var overlay in _overlayWindows)
            {
                try
                {
                    overlay.Hide();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error hiding dim overlay");
                }
            }
        }

        #endregion

        /// <summary>
        /// Closes the current popup (whatever _currentPopup points to).
        /// </summary>
        private void CloseCurrentPopup()
        {
            lock (_lockObject)
            {
                if (_currentPopup != null)
                {
                    try
                    {
                        _currentPopup.ReleaseToPool(_currentPopup.Lease);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Error releasing popup");
                    }
                    _currentPopup = null;
                }
            }
        }

        /// <summary>
        /// Closes a specific popup only if it's still the current one.
        /// Prevents the race where a warning cleanup closes a newer reminder popup.
        /// </summary>
        private void CloseSpecificPopup(PopupWindow? popup, long lease)
        {
            if (popup == null) return;
            lock (_lockObject)
            {
                try
                {
                    popup.ReleaseToPool(lease);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error releasing specific popup");
                }

                // Only clear _currentPopup if this is still the SAME rental (object AND lease).
                // Shells are pooled, so a stale deferred close from a prior cycle can reference a
                // shell that has since been re-rented as the current popup — releasing it no-ops
                // on the lease, but the untrack below must NOT fire for that re-rented popup or it
                // orphans a visible popup (docs/plan/009 review finding B1).
                if (_currentPopup == popup && popup.Lease == lease)
                    _currentPopup = null;
            }
        }
    }
}
