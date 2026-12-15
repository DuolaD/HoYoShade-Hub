using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using HoYoShadeHub.Core.Networking;
using HoYoShadeHub.Features.NetworkCheck;
using HoYoShadeHub.Features.ViewHost;
using HoYoShadeHub.Frameworks;
using HoYoShadeHub.Language;
using HoYoShadeHub.Models;
using System.Diagnostics;
using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Windows.System;


namespace HoYoShadeHub.Features.Setting;

public sealed partial class GeneralSetting : PageBase
{

    private readonly ILogger<GeneralSetting> _logger = AppConfig.GetLogger<GeneralSetting>();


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


    public GeneralSetting()
    {
        this.InitializeComponent();
        DohProviders = new ObservableCollection<DownloadServerItem>();
    }



    protected override void OnLoaded()
    {
        WeakReferenceMessenger.Default.UnregisterAll(this);
        WeakReferenceMessenger.Default.Register<LanguageChangedMessage>(this, (_, _) =>
        {
            OnPropertyChanged(nameof(LocationText));
        });
        // The network check can change these while this page is open.
        WeakReferenceMessenger.Default.Register<EchSettingChangedMessage>(this, (_, _) =>
        {
            OnPropertyChanged(nameof(EnableDoh));
            OnPropertyChanged(nameof(EnableEch));
        });
        WeakReferenceMessenger.Default.Register<MainWindowClosedMessage>(this, (_, _) =>
        {
            StopNetworkTests();
            Bindings.StopTracking();
        });
        InitializeLanguageSelector();
        InitializeCloseWindowOption();
        InitializeDohProviders();
        DohAutoSelector.StateChanged -= DohAutoSelector_StateChanged;
        DohAutoSelector.StateChanged += DohAutoSelector_StateChanged;
        RefreshSystemProxyStatus();
        _ = FetchLocationAsync();
    }


    protected override void OnUnloaded()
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



    public bool DefaultDisableVideoBackgroundPlayback
    {
        get => AppConfig.DefaultDisableVideoBackgroundPlayback;
        set
        {
            AppConfig.DefaultDisableVideoBackgroundPlayback = value;
            OnPropertyChanged();
        }
    }


    public bool EnableDoh
    {
        get => AppConfig.EnableDoh;
        set
        {
            if (AppConfig.EnableDoh == value)
            {
                return;
            }

            AppConfig.EnableDoh = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(EnableEch));
            WeakReferenceMessenger.Default.Send(new EchSettingChangedMessage());
            _ = RefreshNetworkStatusAsync();
        }
    }


    public bool EnableEch
    {
        get => AppConfig.EnableEch;
        set
        {
            if (AppConfig.EnableEch == value)
            {
                return;
            }

            AppConfig.EnableEch = value;
            OnPropertyChanged();
            WeakReferenceMessenger.Default.Send(new EchSettingChangedMessage());
        }
    }




    public bool NetworkCheckEnabled
    {
        get => AppConfig.NetworkCheckEnabled;
        set
        {
            if (AppConfig.NetworkCheckEnabled == value)
            {
                return;
            }

            AppConfig.NetworkCheckEnabled = value;
            if (!value)
            {
                NetworkCheckService.Cancel();
            }
            OnPropertyChanged();
        }
    }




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
            if (DohAutoProviderItem.IsAuto(value))
            {
                AppConfig.DohAutoSelect = true;
                UpdateDohAutoItem();
            }
            else if (value != null)
            {
                var provider = (DohProvider)value.ServerIndex;
                // Provider first, so turning Auto off switches straight to it.
                AppConfig.DohProvider = provider;
                AppConfig.DohAutoSelect = false;
            }
            OnPropertyChanged();
            OnPropertyChanged(nameof(DohDescriptionText));
            _ = RefreshNetworkStatusAsync();
        }
    }


    public string DohSwitchText => GetLangString("SettingPage_DohDnsOverHttps");


    public string EchSwitchText => "ECH (Encrypted Client Hello)";


    public string DohProviderText => GetLangString("SettingPage_DohProvider");


    public string DohDescriptionText => string.Format(CultureInfo.CurrentCulture, GetLangString("SettingPage_DohDescriptionMostDnsRequestsFormat"),
        DohAutoProviderItem.IsAuto(SelectedDohProvider) ? GetDohProviderName(DohService.Provider) : SelectedDohProvider?.Name ?? "Cloudflare");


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
        int savedProvider = AppConfig.DohAutoSelect ? DohAutoProviderItem.AutoIndex : (int)AppConfig.DohProvider;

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


    private void RefreshDohProviderNames()
    {
        foreach (var provider in DohProviders.Where(x => !DohAutoProviderItem.IsAuto(x)))
        {
            provider.Name = GetDohProviderName((DohProvider)provider.ServerIndex);
        }
        UpdateDohAutoItem();

        OnPropertyChanged(nameof(DohDescriptionText));
        OnPropertyChanged(nameof(NetworkDescriptionText));
        OnPropertyChanged(nameof(DohDisabledDescriptionText));
        OnPropertyChanged(nameof(EchDescriptionText));
        OnPropertyChanged(nameof(EchRequirementNoticeText));
        RefreshSystemProxyStatus();
    }


    private CancellationTokenSource? _dohLatencyCancellationTokenSource;


    private async Task UpdateDohLatenciesAsync()
    {
        _dohLatencyCancellationTokenSource?.Cancel();
        _dohLatencyCancellationTokenSource = new CancellationTokenSource();
        var cancellationToken = _dohLatencyCancellationTokenSource.Token;
        var providers = DohProviders.Where(x => !DohAutoProviderItem.IsAuto(x)).ToList();
        foreach (var provider in providers)
        {
            provider.LatencyText = Lang.FileSettingPage_ServerLatencyChecking;
            provider.LatencyColor = new SolidColorBrush(Microsoft.UI.Colors.Gray);
        }

        var tasks = providers.Select(async provider =>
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
            if (DohService.Provider == (DohProvider)provider.ServerIndex)
            {
                UpdateDohAutoItem();
            }
        });
        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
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
            RefreshSystemProxyStatus();
            const string url = "https://speed.cloudflare.com/__down?bytes=102400";
            NetworkDelay = null;
            NetworkSpeed = null;
            IsRefreshingNetworkStatus = true;
            using HttpClient httpClient = new HttpClient(DohService.CreateSocketsHttpHandler())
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
        catch (OperationCanceledException)
        {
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




    #region 语言



    private bool _languageInitialized;


    /// <summary>
    /// 语言
    /// </summary>
    private void InitializeLanguageSelector()
    {
        try
        {
            var lang = AppConfig.Language;
            ComboBox_Language.Items.Clear();
            ComboBox_Language.Items.Add(new ComboBoxItem
            {
                Content = Lang.ResourceManager.GetString(nameof(Lang.SettingPage_FollowSystem), AppConfig.SystemCulture),
                Tag = "",
            });
            ComboBox_Language.SelectedIndex = 0;
            foreach (var (Title, LangCode) in Localization.LanguageList)
            {
                var box = new ComboBoxItem
                {
                    Content = Title,
                    Tag = LangCode,
                };
                ComboBox_Language.Items.Add(box);
                if (LangCode == lang)
                {
                    ComboBox_Language.SelectedItem = box;
                }
            }
        }
        finally
        {
            _languageInitialized = true;
        }
    }



    /// <summary>
    /// 语言切换
    /// </summary>
    /// <param name="sender"></param>
    /// <param name="e"></param>
    private void ComboBox_Language_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            if (ComboBox_Language.SelectedItem is ComboBoxItem item)
            {
                if (_languageInitialized)
                {
                    var lang = item.Tag as string;
                    _logger.LogInformation("Language change to {lang}", lang);
                    AppConfig.Language = lang;
                    if (string.IsNullOrWhiteSpace(lang))
                    {
                        CultureInfo.CurrentUICulture = AppConfig.SystemCulture;
                    }
                    else
                    {
                        CultureInfo.CurrentUICulture = new CultureInfo(lang);
                    }
                    // Ensure Lang uses the current culture
                    Lang.Culture = CultureInfo.CurrentUICulture;
                    RefreshDohProviderNames();
                    this.Bindings.Update();
                    WeakReferenceMessenger.Default.Send(new LanguageChangedMessage());
                    AppConfig.SaveConfiguration();
                }
            }
        }
        catch (CultureNotFoundException)
        {
            CultureInfo.CurrentUICulture = AppConfig.SystemCulture;
            Lang.Culture = CultureInfo.CurrentUICulture;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Change Language");
        }
    }



    #endregion



    #region 关闭窗口选项



    private bool _closeWindowOptionInitialized;



    /// <summary>
    /// 初始化关闭窗口选项
    /// </summary>
    private void InitializeCloseWindowOption()
    {
        try
        {
            var option = AppConfig.CloseWindowOption;
            if (option is MainWindowCloseOption.Hide)
            {
                RadioButton_CloseWindowOption_Hide.IsChecked = true;
            }
            else if (option is MainWindowCloseOption.Exit)
            {
                RadioButton_CloseWindowOption_Exit.IsChecked = true;
            }
            _closeWindowOptionInitialized = true;
        }
        catch { }
    }



    /// <summary>
    /// 关闭窗口选项切换
    /// </summary>
    /// <param name="sender"></param>
    /// <param name="e"></param>
    private void RadioButton_CloseWindowOption_Checked(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_closeWindowOptionInitialized)
            {
                if (sender is FrameworkElement fe)
                {
                    AppConfig.CloseWindowOption = fe.Tag switch
                    {
                        MainWindowCloseOption option => option,
                        _ => 0,
                    };
                }
            }
        }
        catch { }
    }



    #endregion



    #region 游戏账号切换



    #endregion



    #region 系统视觉效果



    /// <summary>
    /// 透明/动画效果
    /// </summary>
    /// <param name="sender"></param>
    /// <param name="args"></param>
    private async void Hyperlink_VisualEffects_Click(Microsoft.UI.Xaml.Documents.Hyperlink sender, Microsoft.UI.Xaml.Documents.HyperlinkClickEventArgs args)
    {
        try
        {
            await Launcher.LaunchUriAsync(new Uri("ms-settings:easeofaccess-visualeffects"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to launch easeofaccess-visualeffects settings");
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



    #endregion


    /// <summary>
    /// 获取当前的国家/地区信息
    /// </summary>
    private async Task FetchLocationAsync()
    {
        try
        {
            using var httpClient = new HttpClient(DohService.CreateSocketsHttpHandler());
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
