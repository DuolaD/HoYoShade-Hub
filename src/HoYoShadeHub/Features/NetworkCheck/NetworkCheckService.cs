using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using HoYoShadeHub.Core.Networking;
using HoYoShadeHub.Features.RPC;
using HoYoShadeHub.Features.Setting;
using HoYoShadeHub.Features.ViewHost;
using HoYoShadeHub.Helpers;
using Serilog;
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace HoYoShadeHub.Features.NetworkCheck;

/// <summary>
/// Runs <see cref="NetworkInterferenceDetector"/> once per app start and acts on its result. Made for users who ignore
/// messages: doing nothing must leave them with a working connection.
/// <list type="bullet">
/// <item>First setup: runs once the user leaves the welcome page, not before. <see cref="NetworkSetupView"/> is then one
/// of the steps, with DoH + ECH selected.</item>
/// <item>Later, confirmed problem: DoH + ECH is turned on and saved; the message only offers to undo it.</item>
/// <item>Later, possible problem: suggested in a dialog, once.</item>
/// <item>Censored, but DoH + ECH does not help: the user is only told, on the setup page or in a message.</item>
/// </list>
/// </summary>
internal static class NetworkCheckService
{

    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(2);

    /// <summary>How long the welcome page waits for the check before it shows the next page.</summary>
    private static readonly TimeSpan WelcomePageWait = TimeSpan.FromSeconds(1.5);


    private static Task<NetworkInterferenceResult>? _checkTask;

    private static CancellationTokenSource _cancellation = new();


    /// <summary>How the last check of this run came to its result; null if none ran to its end.</summary>
    public static NetworkInterferenceReport? LastReport { get; private set; }

    /// <summary>The last check ran because the user asked for it, not by itself.</summary>
    public static bool IsLastReportManual { get; private set; }

    public static bool IsRunning
    {
        get
        {
#if DEBUG
            if (NetworkCheckPreview.IsActive)
            {
                return false;
            }
#endif
            return _checkTask is { IsCompleted: false };
        }
    }

    private static DohProvider? PreferredProvider => AppConfig.DohAutoSelect ? null : AppConfig.DohProvider;


    /// <summary>
    /// Starts the check in the background, the first time the main window opens. During first setup it waits for
    /// <see cref="StartForSetup"/> instead. Never throws.
    /// </summary>
    public static async void Start(MainWindow window)
    {
        if (_checkTask is not null)
        {
            return;
        }

#if DEBUG
        if (NetworkCheckPreview.IsActive)
        {
            StartPreview(window);
            return;
        }
#endif

        if (string.IsNullOrWhiteSpace(AppConfig.UserDataFolder))
        {
            // No data folder yet: this is the welcome page.
            return;
        }

        // Let the window show up first.
        _checkTask = CheckAsync(StartDelay, isManual: false, _cancellation.Token);
        try
        {
            var result = await GetResultAsync();
            if (result.Action is NetworkInterferenceAction.Unresolved)
            {
                ShowWarningUnlessPaused(window);
            }
            else if (result.Action is NetworkInterferenceAction.Switch || !AppConfig.NetworkCheckSuggested)
            {
                await OfferAsync(window, result);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Network check: showing the result failed");
        }
    }


    /// <summary>Turns DoH + ECH on or suggests it, whichever <paramref name="result"/> says.</summary>
    private static async Task OfferAsync(MainWindow window, NetworkInterferenceResult result)
    {
        if (result.Provider is not { } provider)
        {
            return;
        }
        if (result.Action is NetworkInterferenceAction.Switch)
        {
            EnableWithUndo(provider);
        }
        else
        {
            await ShowSuggestionAsync(window, provider);
        }
    }


#if DEBUG
    /// <summary>Shows the message chosen with <see cref="NetworkCheckPreview"/>, without a real check.</summary>
    private static async void StartPreview(MainWindow window)
    {
        _checkTask = NetworkCheckPreview.GetResultAsync();
        try
        {
            await Task.Delay(StartDelay);
            if (App.IsExiting)
            {
                return;
            }
            if (NetworkCheckPreview.Mode is NetworkCheckPreviewMode.Enabled)
            {
                EnableWithUndo(NetworkCheckPreview.Provider);
            }
            else if (NetworkCheckPreview.Mode is NetworkCheckPreviewMode.Suggest)
            {
                await ShowSuggestionAsync(window, NetworkCheckPreview.Provider);
            }
            else if (NetworkCheckPreview.Mode is NetworkCheckPreviewMode.Warning)
            {
                ShowWarning(window);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Network check: showing the preview failed");
        }
    }
#endif


    /// <summary>Stops a running check, when the user turns it off. Requests already sent cannot be taken back.</summary>
    public static void Cancel()
    {
        _cancellation.Cancel();
    }


    /// <summary>
    /// Starts a new check now, unless one is running. First setup: called when the user leaves the welcome page, once the settings are saved. The next pages ask for
    /// the result.
    /// </summary>
    public static void StartForSetup() => StartNow(isManual: false);


    private static void StartNow(bool isManual)
    {
        if (_checkTask is { IsCompleted: false })
        {
            return;
        }
#if DEBUG
        if (NetworkCheckPreview.IsActive)
        {
            return;
        }
#endif
        // The switch may have been turned off and on again on the welcome page.
        _cancellation = new();
        _checkTask = CheckAsync(TimeSpan.Zero, isManual, _cancellation.Token);
    }


    /// <summary>Checks again because the user asked for it, for example after turning a VPN on.</summary>
    public static Task<NetworkInterferenceResult> RecheckAsync()
    {
#if DEBUG
        if (NetworkCheckPreview.IsActive)
        {
            _checkTask = NetworkCheckPreview.RecheckAsync();
            return GetResultAsync();
        }
#endif
        StartNow(isManual: true);
        return GetResultAsync();
    }


    /// <summary>
    /// For the diagnostic tool: updates <see cref="LastReport"/>, whether or not the check may run by itself now.
    /// Changes no setting and shows no message. Waits for a check that is already running instead of starting another.
    /// </summary>
    public static async Task DiagnoseAsync(CancellationToken cancellationToken)
    {
        if (IsRunning && _checkTask is { } running)
        {
            var before = LastReport;
            await running.WaitAsync(cancellationToken);
            if (!ReferenceEquals(LastReport, before))
            {
                return;
            }
        }

        var preferred = PreferredProvider;
        NetworkInterferenceDetector.Log += WriteLog;
        try
        {
            var result = await Task.Run(() => NetworkInterferenceDetector.DetectAsync(preferred, cancellationToken), cancellationToken);
            LastReport = result.Report;
            IsLastReportManual = true;
        }
        finally
        {
            NetworkInterferenceDetector.Log -= WriteLog;
        }
    }


    private static async Task<NetworkInterferenceResult> CheckAsync(TimeSpan delay, bool isManual, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, cancellationToken);
            if (!ShouldRun())
            {
                return NetworkInterferenceResult.None;
            }

            // The first service requested also sets up the log file: during first setup nothing may have done that yet.
            _ = AppConfig.GetService<RpcService>();
            NetworkInterferenceDetector.Log += WriteLog;
            var preferred = PreferredProvider;
            var result = await Task.Run(() => NetworkInterferenceDetector.DetectAsync(preferred, cancellationToken), cancellationToken);
            LastReport = result.Report;
            IsLastReportManual = isManual;
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Log.Information("Network check: turned off by the user, stopped.");
            return NetworkInterferenceResult.None;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Network check failed");
            return NetworkInterferenceResult.None;
        }
        finally
        {
            NetworkInterferenceDetector.Log -= WriteLog;
        }
    }


    private static bool ShouldRun()
    {
#if DEBUG
        if (NetworkCheckPreview.IsActive)
        {
            return !App.IsExiting;
        }
#endif
        return !App.IsExiting
            && AppConfig.NetworkCheckEnabled
            && !AppConfig.EnableDoh
            && DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= AppConfig.NetworkCheckPausedUntil;
    }


    /// <summary>Waits for the check. No action if DoH was turned on, or the offer turned down, since it started.</summary>
    public static async Task<NetworkInterferenceResult> GetResultAsync()
    {
        if (_checkTask is null || !ShouldRun())
        {
            return NetworkInterferenceResult.None;
        }
        var result = await _checkTask;
        return ShouldRun() ? result : NetworkInterferenceResult.None;
    }


    /// <summary>
    /// Called by the welcome page once the settings are saved: whether <see cref="NetworkSetupView"/> comes next.
    /// Also true if the check is still running after a short wait; that page then waits for it.
    /// </summary>
    public static async Task<bool> NeedsSetupPageAsync()
    {
        var result = GetResultAsync();
        await Task.WhenAny(result, Task.Delay(WelcomePageWait));
        return !App.IsExiting && (!result.IsCompleted || (await result).Action is not NetworkInterferenceAction.None);
    }


    /// <summary>
    /// The user did not wait for the check on the setup page: still fix a confirmed problem, or tell about one that
    /// cannot be fixed, when it ends.
    /// </summary>
    public static async void ContinueInBackground()
    {
        try
        {
            var result = await GetResultAsync();
            if (result is { Action: NetworkInterferenceAction.Switch, Provider: { } provider })
            {
                EnableWithUndo(provider);
            }
            else if (result.Action is NetworkInterferenceAction.Unresolved)
            {
                ShowWarningUnlessPaused(MainWindow.Current);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Network check: showing the result failed");
        }
    }


    private static void WriteLog(bool isWarning, string message)
    {
        if (isWarning)
        {
            Log.Warning(message);
        }
        else
        {
            Log.Information(message);
        }
    }


    /// <summary>Turns DoH + ECH on and saves it. The message stays until it is closed, which keeps the change.</summary>
    private static void EnableWithUndo(DohProvider provider)
    {
        bool wasAutoSelect = AppConfig.DohAutoSelect;
        Enable(provider);

        var infoBar = new InfoBar
        {
            Severity = InfoBarSeverity.Success,
            Title = Lang.NetworkCheck_EnabledTitle,
            Message = string.Format(CultureInfo.CurrentCulture, Lang.NetworkCheck_EnabledMessageFormat, DohAutoProviderItem.GetProviderName(provider)),
        };
        var undo = new Button { Content = Lang.NetworkCheck_Undo, Margin = new Thickness(0, 0, 0, 12) };
        undo.Click += (_, _) =>
        {
            infoBar.IsOpen = false;
            Decline();
            if (AppConfig.DohAutoSelect != wasAutoSelect)
            {
                AppConfig.DohAutoSelect = wasAutoSelect;
            }
        };
        infoBar.Content = undo;
        InAppToast.MainWindow?.Show(infoBar);
    }


    private static async Task ShowSuggestionAsync(MainWindow window, DohProvider provider)
    {
        // Own buttons: the large one is the recommended answer, the other one is only a link.
        var enable = new Button
        {
            Content = Lang.NetworkCheck_Enable,
            Style = Application.Current.Resources["AccentButtonStyle"] as Style,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Height = 48,
            FontSize = 18,
        };
        var decline = new HyperlinkButton
        {
            Content = Lang.NetworkCheck_Decline,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        var dialog = new ContentDialog
        {
            Title = Lang.NetworkCheck_SuggestTitle,
            Content = new StackPanel
            {
                Spacing = 16,
                Children =
                {
                    new TextBlock { Text = Lang.NetworkCheck_SuggestMessage, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = Lang.NetworkCheck_Notice, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.8 },
                    enable,
                    decline,
                },
            },
            XamlRoot = window.Content.XamlRoot,
        };
        enable.Click += (_, _) =>
        {
            dialog.Hide();
            Enable(provider);
        };
        decline.Click += (_, _) =>
        {
            dialog.Hide();
            Decline();
        };
        dialog.Opened += (_, _) => enable.Focus(FocusState.Programmatic);

        // Throws if another dialog is open: the suggestion is then made at the next start.
        var answer = dialog.ShowAsync();
#if DEBUG
        if (!NetworkCheckPreview.IsActive)
#endif
        {
            AppConfig.NetworkCheckSuggested = true;
        }
        await answer;
    }


    private static void ShowWarningUnlessPaused(MainWindow window)
    {
        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= AppConfig.NetworkCheckWarningPausedUntil)
        {
            ShowWarning(window);
        }
    }


    /// <summary>
    /// Says that the network is likely censored and that no working alternative was found. Stays until it is closed,
    /// which keeps it away for 30 days.
    /// </summary>
    private static void ShowWarning(MainWindow window)
    {
        var infoBar = new InfoBar
        {
            Severity = InfoBarSeverity.Warning,
            Title = Lang.NetworkCheck_WarningTitle,
            Message = Lang.NetworkCheck_WarningMessage,
        };
        var recheck = new Button { Content = Lang.NetworkCheck_Recheck };
        var settings = new Button { Content = Lang.WelcomeView_NetworkSettingsButton };
        infoBar.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(0, 0, 0, 12),
            Children = { recheck, settings },
        };
        infoBar.CloseButtonClick += (_, _) =>
        {
#if DEBUG
            if (NetworkCheckPreview.IsActive)
            {
                return;
            }
#endif
            AppConfig.NetworkCheckWarningPausedUntil = DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeSeconds();
        };
        recheck.Click += async (_, _) =>
        {
            recheck.IsEnabled = false;
            recheck.Content = Lang.NetworkCheck_Checking;
            try
            {
                var result = await RecheckAsync();
                if (App.IsExiting)
                {
                    return;
                }
                bool wasClosed = !infoBar.IsOpen;
                if (result.Action is NetworkInterferenceAction.Unresolved)
                {
                    // Nothing changed: the same message stays, unless the user closed it meanwhile.
                    return;
                }
                infoBar.IsOpen = false;
                if (result.Action is not NetworkInterferenceAction.None)
                {
                    await OfferAsync(window, result);
                }
                else if (!wasClosed && ShouldRun())
                {
                    if (result.IsGitHubReachable)
                    {
                        InAppToast.MainWindow?.Success(Lang.NetworkCheck_RecheckOk);
                    }
                    else
                    {
                        InAppToast.MainWindow?.Warning(Lang.NetworkCheck_RecheckFailed);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Network check: checking again failed");
            }
            finally
            {
                recheck.Content = Lang.NetworkCheck_Recheck;
                recheck.IsEnabled = true;
            }
        };
        settings.Click += async (_, _) =>
        {
            try
            {
                await new NetworkSettingDialog { XamlRoot = window.Content.XamlRoot }.ShowAsync();
                if (AppConfig.EnableDoh || !AppConfig.NetworkCheckEnabled)
                {
                    // The user took care of it.
                    infoBar.IsOpen = false;
                }
            }
            catch (Exception ex)
            {
                // Another dialog is open.
                Log.Warning(ex, "Network check: opening the network settings failed");
            }
        };
        InAppToast.MainWindow?.Show(infoBar);
    }


    public static void Enable(DohProvider provider)
    {
#if DEBUG
        if (NetworkCheckPreview.IsActive)
        {
            return;
        }
#endif
        AppConfig.KeepDohEch(provider);
        OnSettingsChanged();
    }


    /// <summary>Turns DoH + ECH off if it is on, and keeps the check off for a while.</summary>
    public static void Decline()
    {
#if DEBUG
        if (NetworkCheckPreview.IsActive)
        {
            return;
        }
#endif
        AppConfig.EnableDoh = false;
        AppConfig.PauseNetworkCheck();
        OnSettingsChanged();
    }


    private static void OnSettingsChanged()
    {
        // The RPC process downloads and installs: it must use the same settings.
        AppConfig.GetService<RpcService>().PushNetworkSettings();
        WeakReferenceMessenger.Default.Send(new EchSettingChangedMessage());
    }
}
