using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using HoYoShadeHub.Core.Networking;
using HoYoShadeHub.Features.NetworkCheck;
using HoYoShadeHub.Features.ViewHost;
using HoYoShadeHub.Language;
using HoYoShadeHub.Models;
using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace HoYoShadeHub.Features.Setting;

[INotifyPropertyChanged]
public sealed partial class NetworkSettingDialog : ContentDialog
{
    private readonly ILogger<NetworkSettingDialog> _logger = AppConfig.GetLogger<NetworkSettingDialog>();

    public bool IsWelcomeMode { get; set; }
    public DohProvider InitialDohProvider { get; set; } = DohProvider.Cloudflare;
    public bool InitialDohAutoSelect { get; set; }
    public bool InitialEnableDoh { get; set; }
    public bool InitialEnableEch { get; set; }
    public bool InitialNetworkCheckEnabled { get; set; } = true;

    public bool ConfirmedEnableDoh { get; private set; }
    public bool ConfirmedEnableEch { get; private set; }
    public bool ConfirmedNetworkCheckEnabled { get; private set; }
    /// <summary>The provider picked in the list; when <see cref="ConfirmedDohAutoSelect"/>, the one picked before (kept for when Auto is turned off).</summary>
    public DohProvider ConfirmedDohProvider { get; private set; }
    public bool ConfirmedDohAutoSelect { get; private set; }

    private string _regionCode = string.Empty;
    private enum RegionFetchStatus { Fetching, Success, Failed, Unknown }
    private RegionFetchStatus _fetchStatus = RegionFetchStatus.Fetching;

    /// <summary>
    /// 地区显示文本
    /// </summary>
    public string LocationText
    {
        get
        {
            return _fetchStatus switch
            {
                RegionFetchStatus.Fetching => string.Format(Lang.SettingPage_CurrentRegion, Lang.SettingPage_RegionFetching),
                RegionFetchStatus.Failed => string.Format(Lang.SettingPage_CurrentRegion, Lang.SettingPage_RegionFetchFailed),
                RegionFetchStatus.Unknown => string.Format(Lang.SettingPage_CurrentRegion, Lang.SettingPage_RegionUnknown),
                _ => string.Format(Lang.SettingPage_CurrentRegion, _regionCode)
            };
        }
    }

    private bool _originalDohEnabled;
    private DohProvider _originalDohProvider;
    private bool _originalDohAutoSelect;
    private bool _originalEchEnabled;

    public NetworkSettingDialog()
    {
        this.InitializeComponent();
        DohProviders = new ObservableCollection<DownloadServerItem>();

        this.Loaded += NetworkSettingDialog_Loaded;
        this.Unloaded += NetworkSettingDialog_Unloaded;
    }

    private void NetworkSettingDialog_Loaded(object sender, RoutedEventArgs e)
    {
        WeakReferenceMessenger.Default.UnregisterAll(this);
        WeakReferenceMessenger.Default.Register<LanguageChangedMessage>(this, (_, _) =>
        {
            OnPropertyChanged(nameof(LocationText));
        });
        WeakReferenceMessenger.Default.Register<MainWindowClosedMessage>(this, (_, _) =>
        {
            StopNetworkTests();
            Bindings.StopTracking();
        });

        _originalDohEnabled = IsWelcomeMode ? InitialEnableDoh : AppConfig.EnableDoh;
        _originalDohProvider = IsWelcomeMode ? InitialDohProvider : AppConfig.DohProvider;
        _originalDohAutoSelect = IsWelcomeMode ? InitialDohAutoSelect : AppConfig.DohAutoSelect;
        _originalEchEnabled = IsWelcomeMode ? InitialEnableEch : AppConfig.EnableEch;

        _enableDoh = _originalDohEnabled;
        _enableEch = _originalEchEnabled;
        OnPropertyChanged(nameof(EnableDoh));
        OnPropertyChanged(nameof(EnableEch));
        NetworkCheckEnabled = IsWelcomeMode ? InitialNetworkCheckEnabled : AppConfig.NetworkCheckEnabled;

        // The global DohService is not touched while the dialog is open: the dialog's own checks use
        // CreatePreviewHttpHandler() (handler overrides), so requests elsewhere in the app keep the saved settings.
        // The chosen values are applied only when the user confirms (ContentDialog_PrimaryButtonClick).

        InitializeDohProviders();
        DohAutoSelector.StateChanged -= DohAutoSelector_StateChanged;
        DohAutoSelector.StateChanged += DohAutoSelector_StateChanged;
        RefreshSystemProxyStatus();
        _ = RefreshNetworkStatusAsync();
        _ = FetchLocationAsync();
    }

    private void NetworkSettingDialog_Unloaded(object sender, RoutedEventArgs e)
    {
        StopNetworkTests();
        WeakReferenceMessenger.Default.UnregisterAll(this);
    }

    private void StopNetworkTests()
    {
        DohAutoSelector.StateChanged -= DohAutoSelector_StateChanged;
        _networkStatusCancellationTokenSource?.Cancel();
        _networkStatusCancellationTokenSource?.Dispose();
        _networkStatusCancellationTokenSource = null;
        _dohLatencyCancellationTokenSource?.Cancel();
    }

    private bool _enableDoh;
    public bool EnableDoh
    {
        get => _enableDoh;
        set
        {
            if (_enableDoh == value)
            {
                return;
            }

            _enableDoh = value;
            OnPropertyChanged();
            if (!_enableDoh)
            {
                EnableEch = false;
            }
            else
            {
                OnPropertyChanged(nameof(EnableEch));
                EnsureDohAutoMeasured();
            }
            _ = RefreshNetworkStatusAsync();
        }
    }

    private bool _enableEch;
    public bool EnableEch
    {
        get => _enableEch;
        set
        {
            if (_enableEch == value)
            {
                return;
            }

            _enableEch = value;
            OnPropertyChanged();
        }
    }

    public bool NetworkCheckEnabled { get; set => SetProperty(ref field, value); } = true;

    public ObservableCollection<DownloadServerItem> DohProviders { get; }

    private DownloadServerItem? _selectedDohProvider;

    public DownloadServerItem? SelectedDohProvider
    {
        get => _selectedDohProvider;
        set
        {
            if (ReferenceEquals(_selectedDohProvider, value))
            {
                return;
            }

            _selectedDohProvider = value;
            EnsureDohAutoMeasured();
            OnPropertyChanged();
            OnPropertyChanged(nameof(DohDescriptionText));
            _ = RefreshNetworkStatusAsync();
        }
    }

    /// <summary>
    /// The DoH provider currently selected in the dialog (not yet applied); for Auto, the provider Auto uses.
    /// </summary>
    private DohProvider PreviewDohProvider => SelectedDohProvider is null
        ? _originalDohProvider
        : DohAutoProviderItem.IsAuto(SelectedDohProvider)
            ? DohAutoSelector.CurrentProvider
            : (DohProvider)SelectedDohProvider.ServerIndex;

    /// <summary>
    /// Handler for the dialog's own checks (speed, region) with the values shown in the dialog, passed as overrides,
    /// so previewing never changes the global DohService used by the rest of the app.
    /// </summary>
    private HttpMessageHandler CreatePreviewHttpHandler()
    {
        return DohService.CreateSocketsHttpHandler(provider: PreviewDohProvider, enabled: EnableDoh, enableEch: EnableDoh && EnableEch);
    }

    private void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        ConfirmedEnableDoh = EnableDoh;
        ConfirmedEnableEch = EnableEch;
        ConfirmedNetworkCheckEnabled = NetworkCheckEnabled;
        ConfirmedDohAutoSelect = DohAutoProviderItem.IsAuto(SelectedDohProvider);
        ConfirmedDohProvider = SelectedDohProvider is null
            ? DohProvider.Cloudflare
            : ConfirmedDohAutoSelect
                ? _originalDohProvider
                : (DohProvider)SelectedDohProvider.ServerIndex;

        // Apply the confirmed values to the running app now, in both modes. In welcome mode the settings are only
        // saved later (WelcomeView.Start), but WelcomeView tests the network right after this with the global DohService.
        // ECH first: with Auto on, the ECH setting decides which providers qualify.
        DohService.EnableEch = ConfirmedEnableEch;
        DohAutoSelector.Enabled = ConfirmedDohAutoSelect;
        if (!ConfirmedDohAutoSelect)
        {
            DohService.Provider = ConfirmedDohProvider;
        }
        DohService.Enabled = ConfirmedEnableDoh;
        if (!ConfirmedNetworkCheckEnabled)
        {
            NetworkCheckService.Cancel();
        }

        if (!IsWelcomeMode)
        {
            AppConfig.EnableDoh = ConfirmedEnableDoh;
            AppConfig.DohProvider = ConfirmedDohProvider;
            AppConfig.DohAutoSelect = ConfirmedDohAutoSelect;
            AppConfig.EnableEch = ConfirmedEnableEch;
            // After DoH: turning DoH off pauses the check, turning the check on ends the pause.
            AppConfig.NetworkCheckEnabled = ConfirmedNetworkCheckEnabled;
            AppConfig.SaveConfiguration();
        }

        WeakReferenceMessenger.Default.Send(new EchSettingChangedMessage());
    }

    private void ContentDialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        // Nothing to revert: the global DohService only changes on confirm.
    }

    public string DohSwitchText => GetLangString("SettingPage_DohDnsOverHttps");

    public string EchSwitchText => "ECH (Encrypted Client Hello)";

    public string DohProviderText => GetLangString("SettingPage_DohProvider");

    public string DohDescriptionText => string.Format(CultureInfo.CurrentCulture, GetLangString("SettingPage_DohDescriptionMostDnsRequestsFormat"),
        DohAutoProviderItem.IsAuto(SelectedDohProvider) ? GetDohProviderName(DohAutoSelector.CurrentProvider) : SelectedDohProvider?.Name ?? "Cloudflare");

    public string NetworkDescriptionText => GetLangString("SettingPage_NetworkDescription");

    public string DohDisabledDescriptionText => GetLangString("SettingPage_DohDisabledDescription");

    public string EchDescriptionText => GetLangString("SettingPage_EchDescription");

    public string EchRequirementNoticeText => GetLangString("SettingPage_EchRequirementNotice");

    public string? NetworkDelay { get; set => SetProperty(ref field, value); }

    public string? NetworkSpeed { get; set => SetProperty(ref field, value); }

    public bool IsRefreshingNetworkStatus { get; set => SetProperty(ref field, value); }

    public string SystemProxyTitleText => GetLangString("SettingPage_SystemProxyStatus");

    public string? SystemProxyStatusText { get; set => SetProperty(ref field, value); }

    private CancellationTokenSource? _networkStatusCancellationTokenSource;

    private static string GetLangString(string key)
    {
        return Lang.ResourceManager.GetString(key, Lang.Culture)
            ?? Lang.ResourceManager.GetString(key, CultureInfo.InvariantCulture)
            ?? key;
    }

    private void RefreshSystemProxyStatus()
    {
        try
        {
            Uri targetUri = new Uri("https://hoyosha.de/");
            Uri? proxy = HttpClient.DefaultProxy.GetProxy(targetUri);
            if (proxy is not null && proxy != targetUri)
            {
                SystemProxyStatusText = string.Format(CultureInfo.CurrentCulture, GetLangString("SettingPage_SystemProxyEnabled"), proxy.ToString());
            }
            else
            {
                SystemProxyStatusText = GetLangString("SettingPage_SystemProxyDisabled");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to check system proxy.");
            SystemProxyStatusText = GetLangString("SettingPage_SystemProxyDisabled");
        }
        OnPropertyChanged(nameof(SystemProxyTitleText));
    }

    private void InitializeDohProviders()
    {
        int savedProvider = _originalDohAutoSelect ? DohAutoProviderItem.AutoIndex : (int)_originalDohProvider;

        DohProviders.Clear();
        DohProviders.Add(DohAutoProviderItem.Create());
        DohProviders.Add(new DownloadServerItem { Name = GetDohProviderName(DohProvider.Cloudflare), ServerIndex = (int)DohProvider.Cloudflare });
        DohProviders.Add(new DownloadServerItem { Name = GetDohProviderName(DohProvider.Google), ServerIndex = (int)DohProvider.Google });
        DohProviders.Add(new DownloadServerItem { Name = GetDohProviderName(DohProvider.CleanBrowsing), ServerIndex = (int)DohProvider.CleanBrowsing });
        DohProviders.Add(new DownloadServerItem { Name = GetDohProviderName(DohProvider.OpenDns), ServerIndex = (int)DohProvider.OpenDns });
        DohProviders.Add(new DownloadServerItem { Name = GetDohProviderName(DohProvider.Quad9), ServerIndex = (int)DohProvider.Quad9 });
        DohProviders.Add(new DownloadServerItem { Name = GetDohProviderName(DohProvider.AdGuard), ServerIndex = (int)DohProvider.AdGuard });
        DohProviders.Add(new DownloadServerItem { Name = GetDohProviderName(DohProvider.Aliyun), ServerIndex = (int)DohProvider.Aliyun });
        DohProviders.Add(new DownloadServerItem { Name = GetDohProviderName(DohProvider.Tencent), ServerIndex = (int)DohProvider.Tencent });

        SelectedDohProvider = DohProviders.FirstOrDefault(x => x.ServerIndex == savedProvider) ?? DohProviders[0];
        _ = UpdateDohLatenciesAsync();
    }

    private static string GetDohProviderName(DohProvider provider) => DohAutoProviderItem.GetProviderName(provider);

    /// <summary>
    /// With DoH and Auto picked in the dialog and nothing measured yet, measures in the background, so the dialog can
    /// show which provider Auto will use.
    /// </summary>
    private void EnsureDohAutoMeasured()
    {
        if (EnableDoh && DohAutoProviderItem.IsAuto(SelectedDohProvider))
        {
            DohAutoSelector.EnsureMeasured();
        }
    }

    private void UpdateDohAutoItem()
    {
        if (App.IsExiting)
        {
            return;
        }
        if (DohProviders.FirstOrDefault(DohAutoProviderItem.IsAuto) is { } autoItem)
        {
            DohAutoProviderItem.Update(autoItem, DohProviders);
        }
        OnPropertyChanged(nameof(DohDescriptionText));
    }

    private void DohAutoSelector_StateChanged(object? sender, EventArgs e)
    {
        DispatcherQueue?.TryEnqueue(UpdateDohAutoItem);
    }

    private CancellationTokenSource? _dohLatencyCancellationTokenSource;

    private async Task UpdateDohLatenciesAsync()
    {
        _dohLatencyCancellationTokenSource?.Cancel();
        _dohLatencyCancellationTokenSource = new CancellationTokenSource();
        var cancellationToken = _dohLatencyCancellationTokenSource.Token;
        try
        {
            var providers = DohProviders.Where(x => !DohAutoProviderItem.IsAuto(x)).ToList();
            foreach (var provider in providers)
            {
                provider.LatencyText = Lang.FileSettingPage_ServerLatencyChecking;
                provider.LatencyColor = new SolidColorBrush(Microsoft.UI.Colors.Gray);
            }

            var tasks = providers.Select(async provider =>
            {
                try
                {
                    var result = await DohService.MeasureDohLatencyAsync((DohProvider)provider.ServerIndex, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    long latency = result.Milliseconds;
                    if (latency >= 0)
                    {
                        provider.LatencyText = $"{latency}ms";
                        if (latency <= 600)
                        {
                            provider.LatencyColor = new SolidColorBrush(Microsoft.UI.Colors.LimeGreen);
                        }
                        else
                        {
                            provider.LatencyColor = new SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xC5, 0x7F, 0x0A));
                        }
                    }
                    else
                    {
                        provider.LatencyText = result.Status == DohLatencyStatus.Timeout ? Lang.FileSettingPage_ServerLatencyTimeout : Lang.FileSettingPage_ServerUnavailable;
                        provider.LatencyColor = new SolidColorBrush(Microsoft.UI.Colors.Red);
                    }
                    if (DohAutoSelector.CurrentProvider == (DohProvider)provider.ServerIndex)
                    {
                        UpdateDohAutoItem();
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "DoH latency test failed.");
                }
            });
            await Task.WhenAll(tasks);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "UpdateDohLatenciesAsync failed.");
        }
    }

    private async Task RefreshNetworkStatusAsync()
    {
        _networkStatusCancellationTokenSource?.Cancel();
        _networkStatusCancellationTokenSource?.Dispose();
        var cancellationTokenSource = new CancellationTokenSource();
        _networkStatusCancellationTokenSource = cancellationTokenSource;

        try
        {
            const string url = "https://speed.cloudflare.com/__down?bytes=102400";
            NetworkDelay = null;
            NetworkSpeed = null;
            IsRefreshingNetworkStatus = true;
            using var httpClient = new HttpClient(CreatePreviewHttpHandler())
            {
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher,
                Timeout = TimeSpan.FromSeconds(10),
            };
            var sw = Stopwatch.StartNew();
            using var response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationTokenSource.Token);
            sw.Stop();
            response.EnsureSuccessStatusCode();
            NetworkDelay = $"{sw.ElapsedMilliseconds}ms";
            sw.Start();
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationTokenSource.Token);
            sw.Stop();
            double speed = bytes.Length / 1024.0 / sw.Elapsed.TotalSeconds;
            if (speed < 1024)
            {
                NetworkSpeed = $"{speed:0.00}KB/s";
            }
            else
            {
                NetworkSpeed = $"{speed / 1024:0.00}MB/s";
            }
        }
        catch (OperationCanceledException) when (cancellationTokenSource.IsCancellationRequested)
        {
            // Replaced by a newer test, or the dialog closed.
        }
        catch (Exception ex)
        {
            NetworkSpeed = Lang.WelcomeView_NetworkErrorYouCanContinueUsingHoYoShadeHubButYouWonTReceiveFutureUpdates;
            _logger.LogWarning(ex, "Refresh network status failed.");
        }
        finally
        {
            if (ReferenceEquals(_networkStatusCancellationTokenSource, cancellationTokenSource))
            {
                IsRefreshingNetworkStatus = false;
            }
        }
    }

    private async void Button_RefreshNetworkStatus_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await RefreshNetworkStatusAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to refresh network status");
        }
    }

    /// <summary>
    /// 获取当前的国家/地区信息
    /// </summary>
    private async Task FetchLocationAsync()
    {
        try
        {
            using var httpClient = new HttpClient(CreatePreviewHttpHandler());
            httpClient.Timeout = TimeSpan.FromSeconds(5);
            var content = await httpClient.GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace");
            
            var loc = Lang.SettingPage_RegionUnknown;
            var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                if (line.StartsWith("loc=", StringComparison.OrdinalIgnoreCase))
                {
                    loc = line[4..].Trim();
                    break;
                }
            }
            if (loc == Lang.SettingPage_RegionUnknown)
            {
                _fetchStatus = RegionFetchStatus.Unknown;
            }
            else
            {
                _fetchStatus = RegionFetchStatus.Success;
                _regionCode = loc;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch location from cloudflare trace API");
            _fetchStatus = RegionFetchStatus.Failed;
        }
        finally
        {
            OnPropertyChanged(nameof(LocationText));
        }
    }
}
