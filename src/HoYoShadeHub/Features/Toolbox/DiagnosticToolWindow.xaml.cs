using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using HoYoShadeHub.Core;
using HoYoShadeHub.Core.Networking;
using HoYoShadeHub.Features.NetworkCheck;
using HoYoShadeHub.Features.Setting;
using HoYoShadeHub.Frameworks;
using HoYoShadeHub.Helpers;
using HoYoShadeHub.Language;
using HoYoShadeHub.Models;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vanara.PInvoke;
using Windows.System;

namespace HoYoShadeHub.Features.Toolbox;

[INotifyPropertyChanged]
public sealed partial class DiagnosticToolWindow : WindowEx
{
    private readonly ILogger<DiagnosticToolWindow> _logger = AppConfig.GetLogger<DiagnosticToolWindow>();

    private bool _isLoading;
    public bool IsLoading
    {
        get => _isLoading;
        set
        {
            if (SetProperty(ref _isLoading, value))
            {
                OnPropertyChanged(nameof(IsNotLoading));
                OnPropertyChanged(nameof(LoadingVisibility));
            }
        }
    }

    public bool IsNotLoading => !IsLoading;
    public Visibility LoadingVisibility => IsLoading ? Visibility.Visible : Visibility.Collapsed;

    private string _cpuText = "-";
    public string CpuText
    {
        get => _cpuText;
        set => SetProperty(ref _cpuText, value);
    }

    private string _memoryText = "-";
    public string MemoryText
    {
        get => _memoryText;
        set => SetProperty(ref _memoryText, value);
    }

    private string _gpuText = "-";
    public string GpuText
    {
        get => _gpuText;
        set => SetProperty(ref _gpuText, value);
    }

    private string _motherboardText = "-";
    public string MotherboardText
    {
        get => _motherboardText;
        set => SetProperty(ref _motherboardText, value);
    }

    private string _monitorsText = "-";
    public string MonitorsText
    {
        get => _monitorsText;
        set => SetProperty(ref _monitorsText, value);
    }

    private string _disksText = "-";
    public string DisksText
    {
        get => _disksText;
        set => SetProperty(ref _disksText, value);
    }

    private string _audioText = "-";
    public string AudioText
    {
        get => _audioText;
        set => SetProperty(ref _audioText, value);
    }

    private string _networkText = "-";
    public string NetworkText
    {
        get => _networkText;
        set => SetProperty(ref _networkText, value);
    }

    private string _displayText = "-";
    public string DisplayText
    {
        get => _displayText;
        set => SetProperty(ref _displayText, value);
    }

    private string _osText = "-";
    public string OsText
    {
        get => _osText;
        set => SetProperty(ref _osText, value);
    }

    private string _runtimeText = "-";
    public string RuntimeText
    {
        get => _runtimeText;
        set => SetProperty(ref _runtimeText, value);
    }

    private string _uptimeText = "-";
    public string UptimeText
    {
        get => _uptimeText;
        set => SetProperty(ref _uptimeText, value);
    }

    private string _launcherVerText = "-";
    public string LauncherVerText
    {
        get => _launcherVerText;
        set => SetProperty(ref _launcherVerText, value);
    }

    private string _frameworkVerText = "-";
    public string FrameworkVerText
    {
        get => _frameworkVerText;
        set => SetProperty(ref _frameworkVerText, value);
    }

    private string _frameworkDownloadServerText = "-";
    public string FrameworkDownloadServerText
    {
        get => _frameworkDownloadServerText;
        set => SetProperty(ref _frameworkDownloadServerText, value);
    }

    private string _frameworkPreviewChannelText = "-";
    public string FrameworkPreviewChannelText
    {
        get => _frameworkPreviewChannelText;
        set => SetProperty(ref _frameworkPreviewChannelText, value);
    }

    // HoYoShade flavor properties
    private bool _hoYoShadeInstalled;
    public bool HoYoShadeInstalled
    {
        get => _hoYoShadeInstalled;
        set
        {
            if (SetProperty(ref _hoYoShadeInstalled, value))
            {
                OnPropertyChanged(nameof(HoYoShadeInstalledVisibility));
                OnPropertyChanged(nameof(HoYoShadeStatusGlyph));
                OnPropertyChanged(nameof(HoYoShadeStatusText));
                OnPropertyChanged(nameof(HoYoShadeStatusBrush));
            }
        }
    }

    public Visibility HoYoShadeInstalledVisibility => HoYoShadeInstalled ? Visibility.Visible : Visibility.Collapsed;
    public string HoYoShadeStatusGlyph => HoYoShadeInstalled ? "\uE73E" : "\uE711";
    public string HoYoShadeStatusText => HoYoShadeInstalled ? Lang.WelcomeView_Installed : Lang.WelcomeView_NotInstalled;
    public SolidColorBrush HoYoShadeStatusBrush => HoYoShadeInstalled 
        ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 16, 185, 129)) 
        : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 239, 68, 68));

    private string _hoYoShadeVersion = "-";
    public string HoYoShadeVersion
    {
        get => _hoYoShadeVersion;
        set => SetProperty(ref _hoYoShadeVersion, value);
    }

    private string _hoYoShadeReShadeVersion = "-";
    public string HoYoShadeReShadeVersion
    {
        get => _hoYoShadeReShadeVersion;
        set => SetProperty(ref _hoYoShadeReShadeVersion, value);
    }

    private string _hoYoShadePath = "-";
    public string HoYoShadePath
    {
        get => _hoYoShadePath;
        set => SetProperty(ref _hoYoShadePath, value);
    }

    private string _hoYoShadeTotalSize = "0.00 B";
    public string HoYoShadeTotalSize
    {
        get => _hoYoShadeTotalSize;
        set => SetProperty(ref _hoYoShadeTotalSize, value);
    }

    private string _hoYoShadeShaderSize = "0.00 B";
    public string HoYoShadeShaderSize
    {
        get => _hoYoShadeShaderSize;
        set => SetProperty(ref _hoYoShadeShaderSize, value);
    }

    private string _hoYoShadePresetSize = "0.00 B";
    public string HoYoShadePresetSize
    {
        get => _hoYoShadePresetSize;
        set => SetProperty(ref _hoYoShadePresetSize, value);
    }

    private string _hoYoShadeScreenshotSize = "0.00 B";
    public string HoYoShadeScreenshotSize
    {
        get => _hoYoShadeScreenshotSize;
        set => SetProperty(ref _hoYoShadeScreenshotSize, value);
    }

    private string _hoYoShadeOtherSize = "0.00 B";
    public string HoYoShadeOtherSize
    {
        get => _hoYoShadeOtherSize;
        set => SetProperty(ref _hoYoShadeOtherSize, value);
    }

    // OpenHoYoShade flavor properties
    private bool _openHoYoShadeInstalled;
    public bool OpenHoYoShadeInstalled
    {
        get => _openHoYoShadeInstalled;
        set
        {
            if (SetProperty(ref _openHoYoShadeInstalled, value))
            {
                OnPropertyChanged(nameof(OpenHoYoShadeInstalledVisibility));
                OnPropertyChanged(nameof(OpenHoYoShadeStatusGlyph));
                OnPropertyChanged(nameof(OpenHoYoShadeStatusText));
                OnPropertyChanged(nameof(OpenHoYoShadeStatusBrush));
            }
        }
    }

    public Visibility OpenHoYoShadeInstalledVisibility => OpenHoYoShadeInstalled ? Visibility.Visible : Visibility.Collapsed;
    public string OpenHoYoShadeStatusGlyph => OpenHoYoShadeInstalled ? "\uE73E" : "\uE711";
    public string OpenHoYoShadeStatusText => OpenHoYoShadeInstalled ? Lang.WelcomeView_Installed : Lang.WelcomeView_NotInstalled;
    public SolidColorBrush OpenHoYoShadeStatusBrush => OpenHoYoShadeInstalled 
        ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 16, 185, 129)) 
        : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 239, 68, 68));

    private string _openHoYoShadeVersion = "-";
    public string OpenHoYoShadeVersion
    {
        get => _openHoYoShadeVersion;
        set => SetProperty(ref _openHoYoShadeVersion, value);
    }

    private string _openHoYoShadeReShadeVersion = "-";
    public string OpenHoYoShadeReShadeVersion
    {
        get => _openHoYoShadeReShadeVersion;
        set => SetProperty(ref _openHoYoShadeReShadeVersion, value);
    }

    private string _openHoYoShadePath = "-";
    public string OpenHoYoShadePath
    {
        get => _openHoYoShadePath;
        set => SetProperty(ref _openHoYoShadePath, value);
    }

    private string _openHoYoShadeTotalSize = "0.00 B";
    public string OpenHoYoShadeTotalSize
    {
        get => _openHoYoShadeTotalSize;
        set => SetProperty(ref _openHoYoShadeTotalSize, value);
    }

    private string _openHoYoShadeShaderSize = "0.00 B";
    public string OpenHoYoShadeShaderSize
    {
        get => _openHoYoShadeShaderSize;
        set => SetProperty(ref _openHoYoShadeShaderSize, value);
    }

    private string _openHoYoShadePresetSize = "0.00 B";
    public string OpenHoYoShadePresetSize
    {
        get => _openHoYoShadePresetSize;
        set => SetProperty(ref _openHoYoShadePresetSize, value);
    }

    private string _openHoYoShadeScreenshotSize = "0.00 B";
    public string OpenHoYoShadeScreenshotSize
    {
        get => _openHoYoShadeScreenshotSize;
        set => SetProperty(ref _openHoYoShadeScreenshotSize, value);
    }

    private string _openHoYoShadeOtherSize = "0.00 B";
    public string OpenHoYoShadeOtherSize
    {
        get => _openHoYoShadeOtherSize;
        set => SetProperty(ref _openHoYoShadeOtherSize, value);
    }

    private string _rpcStateText = "-";
    public string RpcStateText
    {
        get => _rpcStateText;
        set => SetProperty(ref _rpcStateText, value);
    }

    private string _permissionsText = "-";
    public string PermissionsText
    {
        get => _permissionsText;
        set => SetProperty(ref _permissionsText, value);
    }

    private string _gamesSummaryText = "-";
    public string GamesSummaryText
    {
        get => _gamesSummaryText;
        set => SetProperty(ref _gamesSummaryText, value);
    }

    // Network diagnostic properties & switches
    private bool _enableNetworkInfo = AppConfig.EnableDiagnosticNetworkInfo;
    public bool EnableNetworkInfo
    {
        get => _enableNetworkInfo;
        set
        {
            if (SetProperty(ref _enableNetworkInfo, value))
            {
                OnPropertyChanged(nameof(NetworkCardVisibility));
            }
        }
    }
    public Visibility NetworkCardVisibility => EnableNetworkInfo ? Visibility.Visible : Visibility.Collapsed;

    private bool _isNetworkProbing;
    public bool IsNetworkProbing
    {
        get => _isNetworkProbing;
        set
        {
            if (SetProperty(ref _isNetworkProbing, value))
            {
                OnPropertyChanged(nameof(NetworkProbingVisibility));
                OnPropertyChanged(nameof(IsNotNetworkProbing));
            }
        }
    }
    public Visibility NetworkProbingVisibility => (IsNetworkProbing || IsRetestingDoh) ? Visibility.Visible : Visibility.Collapsed;

    private bool _maskIpAddress = AppConfig.DiagnosticIpMasking;
    public bool MaskIpAddress
    {
        get => _maskIpAddress;
        set
        {
            if (SetProperty(ref _maskIpAddress, value))
            {
                OnPropertyChanged(nameof(IpVisibilityGlyph));
                UpdateNetworkIpDisplays();
            }
        }
    }

    public string IpVisibilityGlyph => MaskIpAddress ? "\uE890" : "\uED1A";

    private string _networkIpv4Text = "-";
    public string NetworkIpv4Text
    {
        get => _networkIpv4Text;
        set => SetProperty(ref _networkIpv4Text, value);
    }

    private string _networkLocationText = "-";
    public string NetworkLocationText
    {
        get => _networkLocationText;
        set => SetProperty(ref _networkLocationText, value);
    }

    private string _networkAsnText = "-";
    public string NetworkAsnText
    {
        get => _networkAsnText;
        set => SetProperty(ref _networkAsnText, value);
    }

    private string _networkIpv6Text = "-";
    public string NetworkIpv6Text
    {
        get => _networkIpv6Text;
        set => SetProperty(ref _networkIpv6Text, value);
    }

    private string _networkIpv6LocationText = "-";
    public string NetworkIpv6LocationText
    {
        get => _networkIpv6LocationText;
        set => SetProperty(ref _networkIpv6LocationText, value);
    }

    private string _networkIpv6AsnText = "-";
    public string NetworkIpv6AsnText
    {
        get => _networkIpv6AsnText;
        set => SetProperty(ref _networkIpv6AsnText, value);
    }

    private Visibility _networkIpv6DetailsVisibility = Visibility.Collapsed;
    public Visibility NetworkIpv6DetailsVisibility
    {
        get => _networkIpv6DetailsVisibility;
        set => SetProperty(ref _networkIpv6DetailsVisibility, value);
    }

    private string _networkColoText = "-";
    public string NetworkColoText
    {
        get => _networkColoText;
        set => SetProperty(ref _networkColoText, value);
    }

    private string _networkProxyText = "-";
    public string NetworkProxyText
    {
        get => _networkProxyText;
        set => SetProperty(ref _networkProxyText, value);
    }

    private string _networkEncryptionText = "-";
    public string NetworkEncryptionText
    {
        get => _networkEncryptionText;
        set => SetProperty(ref _networkEncryptionText, value);
    }

    private string _networkConclusionText = "-";
    public string NetworkConclusionText
    {
        get => _networkConclusionText;
        set => SetProperty(ref _networkConclusionText, value);
    }

    private SolidColorBrush _networkConclusionBrush = new(Windows.UI.Color.FromArgb(255, 16, 185, 129));
    public SolidColorBrush NetworkConclusionBrush
    {
        get => _networkConclusionBrush;
        set => SetProperty(ref _networkConclusionBrush, value);
    }

    private List<NetworkCheckRow> _networkCheckRows = [];
    public List<NetworkCheckRow> NetworkCheckRows
    {
        get => _networkCheckRows;
        set => SetProperty(ref _networkCheckRows, value);
    }

    private string _networkCheckConclusionText = "-";
    public string NetworkCheckConclusionText
    {
        get => _networkCheckConclusionText;
        set => SetProperty(ref _networkCheckConclusionText, value);
    }

    private SolidColorBrush _networkCheckConclusionBrush = new(Microsoft.UI.Colors.Gray);
    public SolidColorBrush NetworkCheckConclusionBrush
    {
        get => _networkCheckConclusionBrush;
        set => SetProperty(ref _networkCheckConclusionBrush, value);
    }

    private bool _isCheckingCensorship;
    public bool IsCheckingCensorship
    {
        get => _isCheckingCensorship;
        set
        {
            if (SetProperty(ref _isCheckingCensorship, value))
            {
                OnPropertyChanged(nameof(IsNotCheckingCensorship));
                OnPropertyChanged(nameof(CheckingCensorshipVisibility));
            }
        }
    }
    public bool IsNotCheckingCensorship => !IsCheckingCensorship;
    public Visibility CheckingCensorshipVisibility => IsCheckingCensorship ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Stops a check started here when the window is closed.</summary>
    private readonly CancellationTokenSource _closed = new();

    private bool _isRetestingDoh;
    public bool IsRetestingDoh
    {
        get => _isRetestingDoh;
        set
        {
            if (SetProperty(ref _isRetestingDoh, value))
            {
                OnPropertyChanged(nameof(IsNotRetestingDoh));
                OnPropertyChanged(nameof(IsNotNetworkProbing));
                OnPropertyChanged(nameof(NetworkProbingVisibility));
            }
        }
    }
    public bool IsNotRetestingDoh => !_isRetestingDoh;
    public bool IsNotNetworkProbing => !_isNetworkProbing && !_isRetestingDoh;
    public bool IsAnyNetworkProbing => _isNetworkProbing || _isRetestingDoh;

    public ObservableCollection<DownloadServerItem> DohProviders { get; } = new();

    private DownloadServerItem? _selectedDohItem;
    public DownloadServerItem? SelectedDohItem
    {
        get => _selectedDohItem;
        set
        {
            if (SetProperty(ref _selectedDohItem, value))
            {
                if (value != null && (DohProvider)value.ServerIndex != _selectedDohProvider)
                {
                    SelectedDohProvider = (DohProvider)value.ServerIndex;
                }
            }
        }
    }

    private DohProvider _selectedDohProvider = DohService.Provider;
    public DohProvider SelectedDohProvider
    {
        get => _selectedDohProvider;
        set
        {
            if (SetProperty(ref _selectedDohProvider, value))
            {
                OnPropertyChanged(nameof(DohButtonLabel));
                var match = DohProviders.FirstOrDefault(x => x.ServerIndex == (int)value);
                if (match != null && _selectedDohItem != match)
                {
                    _selectedDohItem = match;
                    OnPropertyChanged(nameof(SelectedDohItem));
                }
            }
        }
    }

    public string DohButtonLabel => $"{Lang.DiagnosticTool_TestWithDoh} ({DiagnosticService.GetDohProviderDisplayName(_selectedDohProvider)})";

    private void InitializeDohProviders()
    {
        DohProviders.Clear();
        DohProviders.Add(new DownloadServerItem { Name = DiagnosticService.GetDohProviderDisplayName(DohProvider.Cloudflare), ServerIndex = (int)DohProvider.Cloudflare });
        DohProviders.Add(new DownloadServerItem { Name = DiagnosticService.GetDohProviderDisplayName(DohProvider.Google), ServerIndex = (int)DohProvider.Google });
        DohProviders.Add(new DownloadServerItem { Name = DiagnosticService.GetDohProviderDisplayName(DohProvider.CleanBrowsing), ServerIndex = (int)DohProvider.CleanBrowsing });
        DohProviders.Add(new DownloadServerItem { Name = DiagnosticService.GetDohProviderDisplayName(DohProvider.OpenDns), ServerIndex = (int)DohProvider.OpenDns });
        DohProviders.Add(new DownloadServerItem { Name = DiagnosticService.GetDohProviderDisplayName(DohProvider.Quad9), ServerIndex = (int)DohProvider.Quad9 });
        DohProviders.Add(new DownloadServerItem { Name = DiagnosticService.GetDohProviderDisplayName(DohProvider.AdGuard), ServerIndex = (int)DohProvider.AdGuard });
        DohProviders.Add(new DownloadServerItem { Name = DiagnosticService.GetDohProviderDisplayName(DohProvider.Aliyun), ServerIndex = (int)DohProvider.Aliyun });
        DohProviders.Add(new DownloadServerItem { Name = DiagnosticService.GetDohProviderDisplayName(DohProvider.Tencent), ServerIndex = (int)DohProvider.Tencent });

        _selectedDohItem = DohProviders.FirstOrDefault(x => x.ServerIndex == (int)_selectedDohProvider) ?? DohProviders.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedDohItem));
    }

    private string _reportText = string.Empty;
    public string ReportText
    {
        get => _reportText;
        set => SetProperty(ref _reportText, value);
    }

    private DiagnosticReport? _currentReport;

    public DiagnosticToolWindow()
    {
        InitializeComponent();
        InitializeDohProviders();
        InitializeWindow();
        WeakReferenceMessenger.Default.Register<LanguageChangedMessage>(this, (_, _) => OnLanguageChanged());
        Closed += (_, _) =>
        {
            WeakReferenceMessenger.Default.Unregister<LanguageChangedMessage>(this);
            _closed.Cancel();
        };
        _ = UpdateDohLatenciesAsync();
    }

    private void OnLanguageChanged()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            Title = Lang.DiagnosticTool_Title;
            OnPropertyChanged(nameof(DohButtonLabel));
            foreach (var item in DohProviders)
            {
                item.Name = DiagnosticService.GetDohProviderDisplayName((DohProvider)item.ServerIndex);
            }
            this.Bindings.Update();
            if (_currentReport != null)
            {
                UpdateCardDisplaysAfterReportLoaded(_currentReport);
                ReportText = DiagnosticService.ToFormattedText(_currentReport, MaskIpAddress);
            }
        });
    }

    private void InitializeWindow()
    {
        Title = Lang.DiagnosticTool_Title;
        AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.IconShowOptions = IconShowOptions.ShowIconAndSystemMenu;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AdaptTitleBarButtonColorToActuallTheme();
        SetIcon();

        AppWindow.Resize(new Windows.Graphics.SizeInt32(920, 720));
    }

    public void ShowWindow(Microsoft.UI.WindowId windowId)
    {
        try
        {
            CenterInScreen(920, 720);
            Show();
            _ = LoadReportAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to show diagnostic tool window");
        }
    }

    private void RootGrid_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateDragRectangles();
    }

    private void CustomTitleBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateDragRectangles();
    }

    private void UpdateDragRectangles()
    {
        try
        {
            double uiScale = Content.XamlRoot?.RasterizationScale ?? (User32.GetDpiForWindow(WindowHandle) / 96.0);
            int width = (int)(CustomTitleBar.ActualWidth * uiScale);
            int height = (int)(CustomTitleBar.ActualHeight * uiScale);
            SetDragRectangles(new Windows.Graphics.RectInt32(0, 0, width, height));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to set drag rectangles");
        }
    }

    private async Task LoadReportAsync()
    {
        if (IsLoading) return;

        try
        {
            IsLoading = true;
            InfoBar_Status.IsOpen = false;

            var report = await DiagnosticService.CollectReportAsync(WindowHandle, EnableNetworkInfo);
            _currentReport = report;

            UpdateCardDisplaysAfterReportLoaded(report);

            ReportText = DiagnosticService.ToFormattedText(report, MaskIpAddress);

            ShowRunningCensorshipCheck();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load diagnostic report");
            ShowStatus(InfoBarSeverity.Error, $"{Lang.DiagnosticTool_ExportFailed} {ex.Message}");
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void UpdateCardDisplaysAfterReportLoaded(DiagnosticReport report)
    {
        // 1. Hardware card summaries
        string coreInfo = report.Hardware.PhysicalCores > 0
            ? string.Format(Lang.DiagnosticTool_Report_CoresThreads, report.Hardware.PhysicalCores, report.Hardware.LogicalCores)
            : string.Format(Lang.DiagnosticTool_Report_Cores, report.Hardware.LogicalCores);
        CpuText = $"{report.Hardware.CpuName} ({coreInfo})";
        MotherboardText = string.IsNullOrWhiteSpace(report.Hardware.Motherboard) ? "-" : report.Hardware.Motherboard;
        MemoryText = $"{report.Hardware.MemorySummary} [Total: {report.Hardware.TotalPhysicalMemory} / Avail: {report.Hardware.AvailablePhysicalMemory}]";

        if (report.Hardware.Gpus.Count > 0)
        {
            GpuText = string.Join("\n", report.Hardware.Gpus.Select(g =>
            {
                var extra = new[] { g.VramSize, string.IsNullOrWhiteSpace(g.DriverVersion) ? "" : string.Format(Lang.DiagnosticTool_Report_Driver, g.DriverVersion), g.Provider }
                    .Where(s => !string.IsNullOrWhiteSpace(s));
                string extraStr = extra.Any() ? $" ({string.Join(" / ", extra)})" : "";
                return $"• {g.Name}{extraStr}";
            }));
        }
        else
        {
            GpuText = "-";
        }

        if (report.Hardware.Monitors.Count > 0)
        {
            var monLines = report.Hardware.Monitors.Select(m =>
            {
                var parts = new System.Collections.Generic.List<string>();
                if (!string.IsNullOrWhiteSpace(m.Manufacturer) || !string.IsNullOrWhiteSpace(m.ModelCode))
                {
                    parts.Add($"{m.Manufacturer} {m.ModelCode}".Trim());
                }
                string extraBracket = parts.Count > 0 ? $" [{string.Join(" ", parts)}]" : "";
                string sizeStr = string.IsNullOrWhiteSpace(m.DiagonalSize) ? "" : $" ({m.DiagonalSize})";
                return $"• {m.Name}{extraBracket}{sizeStr}";
            }).ToList();
            monLines.Add($"• {string.Format(Lang.DiagnosticTool_Report_PrimaryDisplay, report.Hardware.PrimaryResolution, report.Hardware.DisplayDpiScale)}");
            MonitorsText = string.Join("\n", monLines);
        }
        else
        {
            MonitorsText = $"{report.Hardware.PrimaryResolution} ({report.Hardware.DisplayDpiScale})";
        }

        if (report.Hardware.Disks.Count > 0)
        {
            DisksText = string.Join("\n", report.Hardware.Disks.Select(d =>
            {
                string drives = d.DriveLetters.Count > 0 ? string.Join(", ", d.DriveLetters) : "-";
                return $"• {d.Model} ( {d.SizeString} ) -> [ {drives} ]";
            }));
        }
        else
        {
            DisksText = "-";
        }

        AudioText = report.Hardware.AudioDevices.Count > 0
            ? string.Join("\n", report.Hardware.AudioDevices.Select(a => $"• {a}"))
            : "-";

        NetworkText = report.Hardware.NetworkAdapters.Count > 0
            ? string.Join("\n", report.Hardware.NetworkAdapters.Select(n => $"• {n}"))
            : "-";

        // 2. System info
        DisplayText = $"{report.Hardware.PrimaryResolution} ({report.Hardware.DisplayDpiScale})";
        OsText = $"{report.System.OsName} {report.System.OsVersion} (Build {report.System.OsBuild}) [{report.System.OsArchitecture}]";
        RuntimeText = $"{report.System.DotNetRuntime} | WebView2: {report.System.WebView2Version}";
        UptimeText = report.System.SystemUptime;

        // 3. Launcher & Framework info
        LauncherVerText = $"{report.Launcher.Version} (PID: {report.Launcher.ProcessId})";
        FrameworkVerText = $"HoYoShade: {report.Launcher.HoYoShadeFrameworkVersion} | OpenHoYoShade: {report.Launcher.OpenHoYoShadeVersion}";
        RpcStateText = report.Launcher.RpcRunning ? Lang.DiagnosticTool_Running : Lang.DiagnosticTool_NotRunning;
        PermissionsText = report.Launcher.IsAdmin ? Lang.DiagnosticTool_Admin : Lang.DiagnosticTool_StandardUser;
        FrameworkDownloadServerText = report.Launcher.FrameworkDownloadServer;
        FrameworkPreviewChannelText = report.Launcher.FrameworkPreviewChannel ? $"✓ {Lang.DiagnosticTool_Enabled}" : $"✗ {Lang.DiagnosticTool_Disabled}";

        HoYoShadeInstalled = report.Launcher.HoYoShade.IsInstalled;
        HoYoShadeVersion = report.Launcher.HoYoShade.Version;
        HoYoShadeReShadeVersion = report.Launcher.HoYoShade.ReShadeVersion;
        HoYoShadePath = report.Launcher.HoYoShade.InstallPath;
        HoYoShadeTotalSize = report.Launcher.HoYoShade.TotalSize;
        HoYoShadeShaderSize = report.Launcher.HoYoShade.ShaderSize;
        HoYoShadePresetSize = report.Launcher.HoYoShade.PresetSize;
        HoYoShadeScreenshotSize = report.Launcher.HoYoShade.ScreenshotSize;
        HoYoShadeOtherSize = report.Launcher.HoYoShade.OtherSize;

        OpenHoYoShadeInstalled = report.Launcher.OpenHoYoShade.IsInstalled;
        OpenHoYoShadeVersion = report.Launcher.OpenHoYoShade.Version;
        OpenHoYoShadeReShadeVersion = report.Launcher.OpenHoYoShade.ReShadeVersion;
        OpenHoYoShadePath = report.Launcher.OpenHoYoShade.InstallPath;
        OpenHoYoShadeTotalSize = report.Launcher.OpenHoYoShade.TotalSize;
        OpenHoYoShadeShaderSize = report.Launcher.OpenHoYoShade.ShaderSize;
        OpenHoYoShadePresetSize = report.Launcher.OpenHoYoShade.PresetSize;
        OpenHoYoShadeScreenshotSize = report.Launcher.OpenHoYoShade.ScreenshotSize;
        OpenHoYoShadeOtherSize = report.Launcher.OpenHoYoShade.OtherSize;

        // 4. Games info
        if (report.Games.Count > 0)
        {
            GamesSummaryText = string.Join("\n\n", report.Games.Select(g =>
            {
                var badges = new System.Collections.Generic.List<string>();
                if (g.EnableDX12) badges.Add("DX12");
                if (g.HasDxgiDll) badges.Add("dxgi.dll");
                if (g.HasD3d11Dll) badges.Add("d3d11.dll");
                if (g.HasReShadeIni) badges.Add("ReShade.ini");
                if (g.HasReShadeLog) badges.Add("ReShade.log");
                string badgeStr = badges.Count > 0 ? $" ({string.Join(", ", badges)})" : "";

                var launchList = new System.Collections.Generic.List<string>();
                launchList.Add($"{Lang.GameLauncherPage_LaunchGame}: {(g.EnableGameLaunch ? "✓" : "✗")}");
                if (g.UseStarwardLauncher)
                {
                    launchList.Add($"{Lang.GameLauncherPage_LaunchWithStarward}: ✓");
                }
                launchList.Add($"HoYoShade: {(g.UseHoYoShade ? "✓" : "✗")}");
                launchList.Add($"OpenHoYoShade: {(g.UseOpenHoYoShade ? "✓" : "✗")}");
                if (g.Biz.StartsWith(GameBiz.hk4e, StringComparison.OrdinalIgnoreCase))
                {
                    launchList.Add($"{Lang.GameLauncherPage_LaunchExMGenshinBlenderPlugin}: {(g.LaunchGenshinBlenderPlugin ? "✓" : "✗")}");
                }
                else if (g.Biz.StartsWith(GameBiz.nap, StringComparison.OrdinalIgnoreCase))
                {
                    launchList.Add($"{Lang.GameLauncherPage_LaunchExMZZZBlenderPlugin}: {(g.LaunchZZZBlenderPlugin ? "✓" : "✗")}");
                }
                if (g.UsePopupWindow)
                {
                    launchList.Add($"{Lang.GameSettingPage_UsePopupWindow}: ✓");
                }
                if (!string.IsNullOrWhiteSpace(g.StartArgument))
                {
                    launchList.Add($"{Lang.GameLauncherSettingDialog_CommandLineArgument}: {g.StartArgument}");
                }

                string launchStr = $"\n  └ {Lang.GameLauncherPage_LaunchOptions}: {string.Join(" | ", launchList)}";
                return $"• {g.GameName} [{g.ServerName}]: {g.InstallPath}{badgeStr}{launchStr}";
            }));
        }
        else
        {
            GamesSummaryText = Lang.DiagnosticTool_NoGamesFound;
        }

        // Network card summaries
        UpdateNetworkCardDisplays(report.Network);
        UpdateNetworkCheckDisplays(report.NetworkCheck);
    }

    private void Button_CopyReport_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(ReportText)) return;
            ClipboardHelper.SetText(ReportText);
            ShowStatus(InfoBarSeverity.Success, Lang.DiagnosticTool_ReportCopied);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to copy report text to clipboard");
            ShowStatus(InfoBarSeverity.Error, ex.Message);
        }
    }

    private async void Button_ExportZip_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_currentReport == null)
            {
                await LoadReportAsync();
            }

            if (_currentReport == null) return;

            string suggestedFileName = $"HoYoShadeHub_Diagnostic_{DateTime.Now:yyyyMMdd_HHmmss}.zip";
            string? savePath = await FileDialogHelper.OpenSaveFileDialogAsync(WindowHandle, suggestedFileName, ("Zip Archive (*.zip)", ".zip"));

            if (string.IsNullOrWhiteSpace(savePath)) return;

            IsLoading = true;
            await DiagnosticService.ExportZipAsync(_currentReport, savePath);

            var actionButton = new Button
            {
                Content = Lang.DiagnosticTool_OpenLogFolder,
                Margin = new Thickness(8, 0, 0, 0)
            };
            actionButton.Click += (s, ev) =>
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"/select,\"{savePath}\"",
                        UseShellExecute = true
                    });
                }
                catch { }
            };

            ShowStatus(InfoBarSeverity.Success, string.Format(Lang.DiagnosticTool_ExportSuccess, savePath), actionButton);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to export diagnostic zip package");
            ShowStatus(InfoBarSeverity.Error, $"{Lang.DiagnosticTool_ExportFailed} {ex.Message}");
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async void Button_OpenLogFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var logFolder = Path.Combine(AppConfig.CacheFolder, "log");
            if (!Directory.Exists(logFolder))
            {
                Directory.CreateDirectory(logFolder);
            }
            await Launcher.LaunchUriAsync(new Uri(logFolder));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to open log folder");
        }
    }

    private async void Button_Refresh_Click(object sender, RoutedEventArgs e)
    {
        await LoadReportAsync();
    }

    private void ShowStatus(InfoBarSeverity severity, string message, Button? actionButton = null)
    {
        InfoBar_Status.Severity = severity;
        InfoBar_Status.Message = message;
        InfoBar_Status.ActionButton = actionButton;
        InfoBar_Status.IsOpen = true;
    }

    #region Network Diagnostic Handlers

    private void UpdateNetworkIpDisplays()
    {
        if (_currentReport?.Network == null) return;
        var net = _currentReport.Network;

        string displayV4 = MaskIpAddress
            ? (string.IsNullOrWhiteSpace(net.MaskedIpv4) ? "-" : net.MaskedIpv4)
            : (string.IsNullOrWhiteSpace(net.Ipv4) ? "-" : net.Ipv4);
        NetworkIpv4Text = displayV4;

        if (net.HasIpv6)
        {
            string displayV6 = MaskIpAddress
                ? (string.IsNullOrWhiteSpace(net.MaskedIpv6) ? "-" : net.MaskedIpv6)
                : (string.IsNullOrWhiteSpace(net.Ipv6) ? "-" : net.Ipv6);
            NetworkIpv6Text = displayV6;
        }
        else
        {
            NetworkIpv6Text = Lang.DiagnosticTool_Ipv6NotDetected;
        }
    }

    private void UpdateNetworkCardDisplays(NetworkDiagnosticInfo net)
    {
        UpdateNetworkIpDisplays();

        string countryDisplay = !string.IsNullOrWhiteSpace(net.CountryCode)
            ? DiagnosticService.FormatCountry(net.CountryCode)
            : (!string.IsNullOrWhiteSpace(net.Country) ? DiagnosticService.FormatCountry(net.Country) : string.Empty);
        string locParts = string.Join(" ", new[] { countryDisplay, net.Region, net.City }.Where(s => !string.IsNullOrWhiteSpace(s)));
        NetworkLocationText = string.IsNullOrWhiteSpace(locParts) ? "-" : locParts;

        string asnText = DiagnosticService.FormatAsn(net.Asn, net.AsOrganization);
        NetworkAsnText = asnText;

        if (net.HasIpv6)
        {
            NetworkIpv6DetailsVisibility = Visibility.Visible;
            string v6CountryDisplay = !string.IsNullOrWhiteSpace(net.Ipv6CountryCode)
                ? DiagnosticService.FormatCountry(net.Ipv6CountryCode)
                : (!string.IsNullOrWhiteSpace(net.Ipv6Country) ? DiagnosticService.FormatCountry(net.Ipv6Country) : string.Empty);
            string v6LocParts = string.Join(" ", new[] { v6CountryDisplay, net.Ipv6Region, net.Ipv6City }.Where(s => !string.IsNullOrWhiteSpace(s)));
            NetworkIpv6LocationText = string.IsNullOrWhiteSpace(v6LocParts) ? "-" : v6LocParts;
            NetworkIpv6AsnText = DiagnosticService.FormatAsn(net.Ipv6Asn, net.Ipv6AsOrganization);
        }
        else
        {
            NetworkIpv6DetailsVisibility = Visibility.Collapsed;
            NetworkIpv6LocationText = "-";
            NetworkIpv6AsnText = "-";
        }

        NetworkColoText = string.IsNullOrWhiteSpace(net.CloudflareColo) ? "-" : net.CloudflareColo;

        NetworkProxyText = net.HasSystemProxy
            ? string.Format(Lang.DiagnosticTool_ProxyEnabled, net.SystemProxyServer)
            : Lang.DiagnosticTool_ProxyDisabled;

        string dohStatus = net.LauncherDohEnabled ? Lang.DiagnosticTool_On : Lang.DiagnosticTool_Off;
        string echStatus = net.LauncherEchEnabled ? Lang.DiagnosticTool_On : Lang.DiagnosticTool_Off;
        NetworkEncryptionText = $"DoH: {dohStatus} [{net.LauncherDohProvider}] | ECH: {echStatus}";

        NetworkConclusionText = DiagnosticService.GetDiagnosisConclusion(net);

        if (net.DohEchRescueAttempted && net.DohEchRescueSuccess)
        {
            NetworkConclusionBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 158, 11));
        }
        else if (!net.DirectConnectionSuccess && (!net.DohEchRescueAttempted || !net.DohEchRescueSuccess))
        {
            NetworkConclusionBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 239, 68, 68));
        }
        else
        {
            NetworkConclusionBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 16, 185, 129));
        }
    }

    private void UpdateNetworkCheckDisplays(NetworkCheckDiagnosticInfo? check)
    {
        if (check is null)
        {
            return;
        }
        NetworkCheckRows = check.GetRows();
        NetworkCheckConclusionText = check.GetConclusion();
        NetworkCheckConclusionBrush = new SolidColorBrush(check.Report?.Outcome switch
        {
            null => Microsoft.UI.Colors.Gray,
            NetworkInterferenceOutcome.ScoreTooLow or NetworkInterferenceOutcome.DohNotUsable => Windows.UI.Color.FromArgb(255, 16, 185, 129),
            NetworkInterferenceOutcome.Suggest or NetworkInterferenceOutcome.Switch => Windows.UI.Color.FromArgb(255, 245, 158, 11),
            _ => Windows.UI.Color.FromArgb(255, 239, 68, 68),
        });
    }

    private async void Button_CheckCensorship_Click(object sender, RoutedEventArgs e)
    {
        await CheckCensorshipAsync();
    }

    /// <summary>If the check that started with the app is still running, shows its result once it ends.</summary>
    private void ShowRunningCensorshipCheck()
    {
        if (EnableNetworkInfo && NetworkCheckService.IsRunning)
        {
            _ = CheckCensorshipAsync();
        }
    }

    /// <summary>Runs the network censorship check, or waits for the one that is running. Never throws.</summary>
    private async Task CheckCensorshipAsync()
    {
        if (IsCheckingCensorship || _currentReport == null) return;
        try
        {
            IsCheckingCensorship = true;
            await NetworkCheckService.DiagnoseAsync(_closed.Token);
            _currentReport.NetworkCheck = NetworkCheckDiagnosticInfo.Create();
            UpdateNetworkCheckDisplays(_currentReport.NetworkCheck);
            ReportText = DiagnosticService.ToFormattedText(_currentReport, MaskIpAddress);
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to run the network censorship check");
            ShowStatus(InfoBarSeverity.Error, string.Format(Lang.DiagnosticTool_NetworkProbeFailed, ex.Message));
        }
        finally
        {
            IsCheckingCensorship = false;
        }
    }

    private bool _suppressMaskToggledEvent;
    private bool _isShowingUnmaskDialog;

    private async void Toggle_EnableNetwork_Toggled(object sender, RoutedEventArgs e)
    {
        try
        {
            bool isEnabled = Toggle_EnableNetwork.IsOn;
            AppConfig.EnableDiagnosticNetworkInfo = isEnabled;
            EnableNetworkInfo = isEnabled;

            if (isEnabled)
            {
                // If network info is not yet fetched or was empty, probe it now
                if (_currentReport != null && (_currentReport.Network == null || !_currentReport.Network.IsEnabled || (string.IsNullOrWhiteSpace(_currentReport.Network.Ipv4) && string.IsNullOrWhiteSpace(_currentReport.Network.SuccessfulTier))))
                {
                    await FetchNetworkInfoAsync();
                }
                else if (_currentReport?.Network != null)
                {
                    UpdateNetworkCardDisplays(_currentReport.Network);
                    ReportText = DiagnosticService.ToFormattedText(_currentReport, MaskIpAddress);
                }
            }
            else
            {
                if (_currentReport != null)
                {
                    ReportText = DiagnosticService.ToFormattedText(_currentReport, MaskIpAddress);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to toggle enable network");
        }
    }

    private async Task RequestSetMaskIpAddressAsync(bool targetMasked)
    {
        // If already in target state, ensure UI switch is synchronized without re-triggering
        if (targetMasked == MaskIpAddress)
        {
            if (Toggle_MaskIp.IsOn != targetMasked)
            {
                _suppressMaskToggledEvent = true;
                try
                {
                    Toggle_MaskIp.IsOn = targetMasked;
                }
                finally
                {
                    _suppressMaskToggledEvent = false;
                }
            }
            return;
        }

        if (!targetMasked)
        {
            // User requested to unmask IP -> display security warning dialog
            var confirmed = await ShowUnmaskWarningDialogAsync();
            if (!confirmed)
            {
                // User cancelled or closed dialog -> keep masked, revert toggle switch to On
                _suppressMaskToggledEvent = true;
                try
                {
                    Toggle_MaskIp.IsOn = true;
                }
                finally
                {
                    _suppressMaskToggledEvent = false;
                }
                return;
            }

            AppConfig.DiagnosticIpMasking = false;
            _suppressMaskToggledEvent = true;
            try
            {
                MaskIpAddress = false;
                Toggle_MaskIp.IsOn = false;
            }
            finally
            {
                _suppressMaskToggledEvent = false;
            }
        }
        else
        {
            // User requested to enable IP masking protection
            AppConfig.DiagnosticIpMasking = true;
            _suppressMaskToggledEvent = true;
            try
            {
                MaskIpAddress = true;
                Toggle_MaskIp.IsOn = true;
            }
            finally
            {
                _suppressMaskToggledEvent = false;
            }
        }

        if (_currentReport != null)
        {
            ReportText = DiagnosticService.ToFormattedText(_currentReport, MaskIpAddress);
        }
    }

    private async void Toggle_MaskIp_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressMaskToggledEvent) return;
        try
        {
            await RequestSetMaskIpAddressAsync(Toggle_MaskIp.IsOn);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed in Toggle_MaskIp_Toggled");
        }
    }

    private async Task<bool> ShowUnmaskWarningDialogAsync()
    {
        if (_isShowingUnmaskDialog) return false;
        try
        {
            _isShowingUnmaskDialog = true;
            var dialog = new ContentDialog
            {
                XamlRoot = Content.XamlRoot,
                Title = Lang.DiagnosticTool_UnmaskWarning_Title,
                Content = new TextBlock
                {
                    Text = Lang.DiagnosticTool_UnmaskWarning_Content,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 22
                },
                PrimaryButtonText = Lang.DiagnosticTool_ConfirmUnmask,
                CloseButtonText = Lang.DiagnosticTool_KeepMasked,
                DefaultButton = ContentDialogButton.Close
            };

            var result = await dialog.ShowAsync();
            return result == ContentDialogResult.Primary;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to show unmask warning dialog");
            return false;
        }
        finally
        {
            _isShowingUnmaskDialog = false;
        }
    }

    private async Task FetchNetworkInfoAsync()
    {
        if (IsNetworkProbing || _currentReport == null) return;
        try
        {
            IsNetworkProbing = true;
            NetworkConclusionText = Lang.DiagnosticTool_ProbingNetwork;
            var netInfo = await DiagnosticService.CollectNetworkDiagnosticInfoAsync();
            netInfo.IsEnabled = true;
            _currentReport.Network = netInfo;
            _currentReport.NetworkCheck = NetworkCheckDiagnosticInfo.Create();
            UpdateNetworkCardDisplays(netInfo);
            UpdateNetworkCheckDisplays(_currentReport.NetworkCheck);
            ReportText = DiagnosticService.ToFormattedText(_currentReport, MaskIpAddress);
            ShowRunningCensorshipCheck();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to probe network diagnostic info");
            ShowStatus(InfoBarSeverity.Warning, string.Format(Lang.DiagnosticTool_NetworkProbeFailed, ex.Message));
        }
        finally
        {
            IsNetworkProbing = false;
        }
    }

    private async void Button_ToggleIpMask_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await RequestSetMaskIpAddressAsync(!MaskIpAddress);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed in Button_ToggleIpMask_Click");
        }
    }

    private async void Button_RetestNetwork_Click(object sender, RoutedEventArgs e)
    {
        if (IsAnyNetworkProbing || _currentReport == null) return;
        try
        {
            IsNetworkProbing = true;
            NetworkConclusionText = Lang.DiagnosticTool_RetestingNetwork;
            var netInfo = await DiagnosticService.CollectNetworkDiagnosticInfoAsync(forceDohEch: false);
            netInfo.IsEnabled = true;
            _currentReport.Network = netInfo;
            UpdateNetworkCardDisplays(netInfo);
            ReportText = DiagnosticService.ToFormattedText(_currentReport, MaskIpAddress);
            ShowStatus(InfoBarSeverity.Success, Lang.DiagnosticTool_RetestComplete);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retest network");
            ShowStatus(InfoBarSeverity.Error, string.Format(Lang.DiagnosticTool_NetworkProbeFailed, ex.Message));
        }
        finally
        {
            IsNetworkProbing = false;
        }
    }

    private async void Button_RetestWithDoh_Click(SplitButton sender, SplitButtonClickEventArgs args)
    {
        await RetestWithDohInternalAsync(_selectedDohProvider);
    }

    private void Flyout_DohProviders_Opening(object? sender, object? e)
    {
        _ = UpdateDohLatenciesAsync();
    }

    private async void ListView_DohProvider_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is DownloadServerItem item)
        {
            Flyout_DohProviders.Hide();
            var provider = (DohProvider)item.ServerIndex;
            SelectedDohProvider = provider;
            await RetestWithDohInternalAsync(provider);
        }
    }

    private async Task RetestWithDohInternalAsync(DohProvider provider)
    {
        if (IsAnyNetworkProbing || _currentReport == null) return;
        try
        {
            IsRetestingDoh = true;
            string providerName = DiagnosticService.GetDohProviderDisplayName(provider);
            NetworkConclusionText = string.Format(Lang.DiagnosticTool_TestingWithDohProvider, providerName);
            var netInfo = await DiagnosticService.CollectNetworkDiagnosticInfoAsync(forceDohEch: true, specificProvider: provider);
            netInfo.IsEnabled = true;
            if (_currentReport.Network != null)
            {
                netInfo.HasIpv6 = _currentReport.Network.HasIpv6;
                netInfo.Ipv6 = _currentReport.Network.Ipv6;
                netInfo.MaskedIpv6 = _currentReport.Network.MaskedIpv6;
                netInfo.Ipv6Country = _currentReport.Network.Ipv6Country;
                netInfo.Ipv6CountryCode = _currentReport.Network.Ipv6CountryCode;
                netInfo.Ipv6Region = _currentReport.Network.Ipv6Region;
                netInfo.Ipv6City = _currentReport.Network.Ipv6City;
                netInfo.Ipv6Asn = _currentReport.Network.Ipv6Asn;
                netInfo.Ipv6AsOrganization = _currentReport.Network.Ipv6AsOrganization;
            }
            _currentReport.Network = netInfo;
            UpdateNetworkCardDisplays(netInfo);
            ReportText = DiagnosticService.ToFormattedText(_currentReport, MaskIpAddress);
            ShowStatus(InfoBarSeverity.Success, string.Format(Lang.DiagnosticTool_DohTestCompleteWithProvider, providerName));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to retest network with DoH+ECH ({Provider})", provider);
            ShowStatus(InfoBarSeverity.Error, string.Format(Lang.DiagnosticTool_DohTestFailed, ex.Message));
        }
        finally
        {
            IsRetestingDoh = false;
        }
    }

    private DateTimeOffset _lastLatencyCheckTime = DateTimeOffset.MinValue;
    private bool _isUpdatingLatencies;

    private async Task UpdateDohLatenciesAsync(bool force = false)
    {
        if (_isUpdatingLatencies) return;
        if (!force && DateTimeOffset.UtcNow - _lastLatencyCheckTime < TimeSpan.FromSeconds(30))
        {
            return;
        }

        try
        {
            _isUpdatingLatencies = true;
            foreach (var provider in DohProviders)
            {
                if (string.IsNullOrEmpty(provider.LatencyText))
                {
                    provider.LatencyText = "...";
                    provider.LatencyColor = new SolidColorBrush(Microsoft.UI.Colors.Gray);
                }
            }

            var tasks = DohProviders.Select(async provider =>
            {
                try
                {
                    var result = await DohService.MeasureDohLatencyAsync((DohProvider)provider.ServerIndex);
                    long latency = result.Milliseconds;
                    DispatcherQueue.TryEnqueue(() =>
                    {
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
                    });
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to test DoH provider {Index}", provider.ServerIndex);
                }
            });

            await Task.WhenAll(tasks);
            _lastLatencyCheckTime = DateTimeOffset.UtcNow;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "UpdateDohLatenciesAsync failed");
        }
        finally
        {
            _isUpdatingLatencies = false;
        }
    }

    #endregion
}
