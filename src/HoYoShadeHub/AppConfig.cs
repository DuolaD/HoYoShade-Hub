using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using HoYoShadeHub.Core;
using HoYoShadeHub.Core.HoYoPlay;
using HoYoShadeHub.Core.Networking;
using HoYoShadeHub.Core.SelfQuery;
using HoYoShadeHub.Features.Background;
using HoYoShadeHub.Features.Database;
using HoYoShadeHub.Features.GameLauncher;
using HoYoShadeHub.Features.HoYoPlay;
using HoYoShadeHub.Features.PlayTime;
using HoYoShadeHub.Features.RPC;
using HoYoShadeHub.Features.Screenshot;
using HoYoShadeHub.Features.Update;
using HoYoShadeHub.Features.ViewHost;
using HoYoShadeHub.Helpers;
using HoYoShadeHub.RPC.HoYoShadeInstall;
using HoYoShadeHub.RPC.Update;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Principal;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HoYoShadeHub;

public static class AppConfig
{



    public static readonly JsonSerializerOptions JsonSerializerOptions = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };


    public static string HoYoShadeHubExecutePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "HoYoShadeHub.exe");





    static AppConfig()
    {
        try
        {
            SystemCulture = CultureInfo.CurrentUICulture;
            AppVersion = typeof(AppConfig).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";

            IsAppInRemovableStorage = DriveHelper.IsDeviceRemovableOrOnUSB(AppContext.BaseDirectory);
            string? parentFolder = new DirectoryInfo(AppContext.BaseDirectory).Parent?.FullName;
            string launcherExe = Path.Join(parentFolder, "HoYoShadeHub.exe");
            if (Directory.Exists(parentFolder) && File.Exists(launcherExe))
            {
                IsPortable = true;
                InstallType = HoYoShadeHub.RPC.Update.Metadata.InstallType.Portable;
                HoYoShadeHubLauncherExecutePath = launcherExe;
            }
            else
            {
                IsPortable = false;
                InstallType = HoYoShadeHub.RPC.Update.Metadata.InstallType.Setup;
            }

            if (IsAppInRemovableStorage && IsPortable)
            {
                CacheFolder = Path.Combine(parentFolder!, ".cache");
                ConfigPath = Path.Combine(parentFolder!, "config.ini");
            }
            else if (IsAppInRemovableStorage)
            {
                CacheFolder = Path.Combine(Path.GetPathRoot(AppContext.BaseDirectory)!, ".HoYoShadeHubCache");
                ConfigPath = Path.Combine(CacheFolder, "config.ini");
            }
            else if (IsPortable)
            {
                CacheFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HoYoShadeHub");
                ConfigPath = Path.Combine(parentFolder!, "config.ini");
            }
            else
            {
                CacheFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HoYoShadeHub");
#if DEBUG || DEV
                ConfigPath = Path.Combine(CacheFolder, "config.ini");
#else
                string roamingFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "HoYoShadeHub");
                ConfigPath = Path.Combine(roamingFolder, "config.ini");
#endif
            }
            Directory.CreateDirectory(CacheFolder);
            var webviewFolder = Path.Combine(CacheFolder, "webview");
            Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER", webviewFolder, EnvironmentVariableTarget.Process);

            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            WindowsPrincipal principal = new WindowsPrincipal(identity);
            IsAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);

            if (File.Exists(ConfigPath))
            {
                string text = File.ReadAllText(ConfigPath);
                string lang = Regex.Match(text, @"Language=(.+)").Groups[1].Value.Trim();
                string folder = Regex.Match(text, @"UserDataFolder=(.+)").Groups[1].Value.Trim();
                bool.TryParse(Regex.Match(text, @"EnableLoginAuthTicket=(.+)").Groups[1].Value.Trim(), out bool enabled);
                EnableLoginAuthTicket = enabled;
                stoken = Regex.Match(text, @"stoken=(.+)").Groups[1].Value.Trim();
                mid = Regex.Match(text, @"mid=(.+)").Groups[1].Value.Trim();
                if (!string.IsNullOrWhiteSpace(lang))
                {
                    try
                    {
                        CultureInfo.CurrentUICulture = new CultureInfo(lang);
                        Language = lang;
                    }
                    catch { }
                }
                if (!string.IsNullOrWhiteSpace(folder))
                {
                    string userDataFolder;
                    if (Path.IsPathFullyQualified(folder))
                    {
                        userDataFolder = folder;
                    }
                    else
                    {
                        userDataFolder = Path.GetFullPath(folder, Path.GetDirectoryName(ConfigPath)!);
                    }
                    if (Directory.Exists(userDataFolder))
                    {
                        UserDataFolder = Path.GetFullPath(userDataFolder);
                        DatabaseService.SetDatabase(userDataFolder);
                        MigrateLegacyGameBiz();
                    }
                }
            }
        }
        catch { }
    }




    #region Configuration



    public static string? HoYoShadeHubLauncherExecutePath { get; private set; }


    public static string AppVersion { get; private set; }


    public static bool IsPortable { get; private set; }

    public static HoYoShadeHub.RPC.Update.Metadata.InstallType InstallType { get; set; } = HoYoShadeHub.RPC.Update.Metadata.InstallType.Setup;


    public static bool IsAppInRemovableStorage { get; private set; }


    public static CultureInfo SystemCulture { get; private set; }


    public static string CacheFolder { get; private set; }


    public static string ConfigPath { get; private set; }


    public static string? Language { get; set; }


    public static string? UserDataFolder { get; set; }


    public static bool IsAdmin { get; private set; }


    public static string LogFile { get; private set; }


    public static bool? EnableLoginAuthTicket { get; set; }

    public static string? stoken { get; set; }

    public static string? mid { get; set; }



    public static void SaveConfiguration()
    {
        try
        {
            StringBuilder sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(UserDataFolder))
            {
                string dataFolder = UserDataFolder;
                string? parentFolder = Path.GetDirectoryName(ConfigPath);
                if (!string.IsNullOrWhiteSpace(parentFolder) && UserDataFolder.StartsWith(parentFolder))
                {
                    dataFolder = Path.GetRelativePath(parentFolder, UserDataFolder);
                }
                sb.AppendLine($"Language={Language}");
                sb.AppendLine($"UserDataFolder={dataFolder}");
            }
            else
            {
                sb.AppendLine($"Language={Language}");
                sb.AppendLine($"UserDataFolder=");
            }
            if (EnableLoginAuthTicket.HasValue)
            {
                sb.AppendLine($"{nameof(EnableLoginAuthTicket)}={EnableLoginAuthTicket}");
            }
            if (!string.IsNullOrWhiteSpace(stoken))
            {
                sb.AppendLine($"{nameof(stoken)}={stoken}");
            }
            if (!string.IsNullOrWhiteSpace(mid))
            {
                sb.AppendLine($"{nameof(mid)}={mid}");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
            File.WriteAllText(ConfigPath, sb.ToString());
        }
        catch { }
    }



    #endregion



    #region Service Provider



    private static IServiceProvider _serviceProvider;



    private static void BuildServiceProvider()
    {
        if (_serviceProvider == null)
        {
            var logFolder = Path.Combine(CacheFolder, "log");
            Directory.CreateDirectory(logFolder);
            LogFile = Path.Combine(logFolder, $"HoYoShadeHub_{DateTime.Now:yyMMdd}.log");
            Log.Logger = new LoggerConfiguration().WriteTo.File(path: LogFile, shared: true, outputTemplate: $$"""[{Timestamp:HH:mm:ss.fff}] [{Level:u4}] [{{Path.GetFileName(Environment.ProcessPath)}} ({{Environment.ProcessId}})] {SourceContext}{NewLine}{Message}{NewLine}{Exception}{NewLine}""")
                                                  .Enrich.FromLogContext()
                                                  .CreateLogger();
            Log.Information($"Welcome to HoYoShadeHub v{AppVersion}\r\nSystem: {Environment.OSVersion}\r\nCommand Line: {Environment.CommandLine}");

            var sc = new ServiceCollection();
            sc.AddMemoryCache();
            sc.AddLogging(c => c.AddSerilog(Log.Logger));
            InitializeDohAutoSelector();
            ApplyNetworkSettings();
            sc.AddHttpClient().ConfigureHttpClientDefaults(config =>
            {
                config.RemoveAllLoggers();
                config.ConfigureHttpClient(client =>
                {
                    client.DefaultRequestHeaders.Add("User-Agent", $"HoYoShadeHub/{AppVersion}");
                    client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher;
                });
                config.ConfigurePrimaryHttpMessageHandler(() => DohService.CreateSocketsHttpHandler());
            });

            sc.AddSingleton<HoYoPlayClient>();

            sc.AddSingleton<HoYoPlayService>();
            sc.AddSingleton<BackgroundService>();
            sc.AddSingleton<GameLauncherService>();
            sc.AddSingleton<PlayTimeService>();


            sc.AddTransient<MetadataClient>();
            sc.AddTransient<UpdateService>();
            sc.AddTransient<SetupService>();

            sc.AddSingleton<RpcService>();

            sc.AddSingleton<ScreenCaptureService>();
            sc.AddSingleton<ReShadePackageService>();

            _serviceProvider = sc.BuildServiceProvider();
        }
    }


    public static T GetService<T>()
    {
        BuildServiceProvider();
        return _serviceProvider.GetService<T>()!;
    }


    public static ILogger<T> GetLogger<T>()
    {
        BuildServiceProvider();
        return _serviceProvider.GetService<ILogger<T>>()!;
    }


    public static SqliteConnection CreateDatabaseConnection()
    {
        return DatabaseService.CreateConnection();
    }


    #endregion





    #region Static Setting



    public static bool EnablePreviewRelease
    {
        get => GetValue<bool>();
        set => SetValue(value);
    }


    /// <summary>
    /// 是否已完成首次启动欢迎/OOBE动画
    /// </summary>
    public static bool WelcomeOOBECompleted
    {
        get => GetValue<bool>();
        set => SetValue(value);
    }


    /// <summary>
    /// 启动时自动检测启动器更新
    /// </summary>
    public static bool AutoCheckLauncherUpdateOnStartup
    {
        get => GetValue(true);
        set => SetValue(value);
    }


    public static string? IgnoreVersion
    {
        get => GetValue<string>();
        set => SetValue(value);
    }





    public static bool IgnoreRunningGame
    {
        get => GetValue<bool>();
        set => SetValue(value);
    }


    public static bool ShowNoviceGacha
    {
        get => GetValue<bool>();
        set => SetValue(value);
    }

    public static bool ShowChronicledWish
    {
        get => GetValue(true);
        set => SetValue(value);
    }


    public static string? AccentColor
    {
        get => GetValue<string>();
        set => SetValue(value);
    }


    public static int VideoBgVolume
    {
        get => Math.Clamp(GetValue(0), 0, 100);
        set => SetValue(value);
    }


    [Obsolete("已不用", true)]
    public static bool UseOneBg
    {
        get => GetValue<bool>();
        set => SetValue(value);
    }


    public static bool AcceptHoyolabToolboxAgreement
    {
        get => GetValue<bool>();
        set => SetValue(value);
    }


    public static bool HoyolabToolboxPaneOpen
    {
        get => GetValue(true);
        set => SetValue(value);
    }


    public static bool EnableSystemTrayIcon
    {
        get => GetValue(true);
        set => SetValue(value);
    }

    public static bool EnableDiagnosticNetworkInfo
    {
        get => GetValue(false);
        set => SetValue(value);
    }

    public static bool DiagnosticIpMasking
    {
        get => GetValue(true);
        set => SetValue(value);
    }


    public static bool ExitWhenClosing
    {
        get => GetValue<bool>();
        set => SetValue(value);
    }


    /// <summary>
    /// 主窗口关闭选项，隐藏/退出
    /// </summary>
    public static MainWindowCloseOption CloseWindowOption
    {
        get => GetValue<MainWindowCloseOption>();
        set => SetValue(value);
    }


    public static bool UseSystemThemeColor
    {
        get => GetValue<bool>();
        set => SetValue(value);
    }


    public static bool EnableNavigationViewLeftCompact
    {
        get => GetValue<bool>();
        set => SetValue(value);
    }


    public static bool DisableGameNoticeRedHot
    {
        get => GetValue<bool>();
        set => SetValue(value);
    }


    public static bool DefaultDisableVideoBackgroundPlayback
    {
        get => GetValue(true);
        set => SetValue(value);
    }


    // Settings key from before there was a choice of providers.
    private const string EnableDohKey = "EnableCloudflareDohViaCloudflare";


    public static bool EnableDoh
    {
        get => GetValue(false, EnableDohKey);
        set
        {
            if (EnableDoh == value)
            {
                return;
            }

            SetValue(value, EnableDohKey);
            DohService.Enabled = value;

            if (!value)
            {
                EnableEch = false;
                // Turned off on purpose: the network check must not turn it on again at the next start.
                PauseNetworkCheck();
            }
        }
    }


    public static bool EnableEch
    {
        get => GetValue(false);
        set
        {
            if (EnableEch == value)
            {
                return;
            }

            SetValue(value);
            DohService.EnableEch = value;
        }
    }


    /// <summary>Turns DoH + ECH on and saves it, starting with <paramref name="provider"/> (confirmed to work by the network check).</summary>
    public static void KeepDohEch(DohProvider provider)
    {
        // ECH first: with Auto on, it decides which providers qualify. DoH last, so it starts with the right provider.
        DohService.EnableEch = true;
        if (!DohAutoSelect && DohProvider != provider)
        {
            // The provider the user had chosen does not work here.
            DohAutoSelect = true;
        }
        DohService.Provider = provider;
        EnableDoh = true;
        EnableEch = true;
        SaveConfiguration();
    }


    /// <summary>The network check at startup (see NetworkCheckService). Off: it never runs and contacts nothing.</summary>
    public static bool NetworkCheckEnabled
    {
        get => GetValue(true);
        set
        {
            if (NetworkCheckEnabled == value)
            {
                return;
            }

            SetValue(value);
            if (value)
            {
                // Turned on again on purpose: earlier refusals must not make it look as if the switch did nothing.
                NetworkCheckPausedUntil = 0;
                NetworkCheckSuggested = false;
                NetworkCheckWarningPausedUntil = 0;
            }
        }
    }


    /// <summary>Unix seconds until which the network check stays off, because the user turned its offer down.</summary>
    public static long NetworkCheckPausedUntil
    {
        get => GetValue<long>();
        set => SetValue(value);
    }


    /// <summary>Keeps the network check off for 30 days.</summary>
    public static void PauseNetworkCheck()
    {
        NetworkCheckPausedUntil = DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeSeconds();
    }


    /// <summary>The network check suggests DoH + ECH only once (it can still turn it on by itself, see NetworkCheckService).</summary>
    public static bool NetworkCheckSuggested
    {
        get => GetValue(false);
        set => SetValue(value);
    }


    /// <summary>
    /// Unix seconds until which the message "censored, but no working alternative" stays away, because the user closed
    /// it. The check itself goes on.
    /// </summary>
    public static long NetworkCheckWarningPausedUntil
    {
        get => GetValue<long>();
        set => SetValue(value);
    }



    /// <summary>
    /// The provider chosen by the user. While <see cref="DohAutoSelect"/> is on it is kept (for when Auto is turned
    /// off again) but not used: <see cref="DohService.Provider"/> then holds the provider DohAutoSelector chose.
    /// </summary>
    public static DohProvider DohProvider
    {
        get => GetValue(HoYoShadeHub.Core.Networking.DohProvider.Cloudflare);
        set
        {
            if (DohProvider == value)
            {
                return;
            }

            SetValue(value);
            if (!DohAutoSelect)
            {
                DohService.Provider = value;
            }
        }
    }


    /// <summary>
    /// "Auto" DoH provider. A separate setting rather than a <see cref="Core.Networking.DohProvider"/> value, so
    /// <see cref="DohProvider"/> (and every saved configuration) keeps holding a real provider.
    /// On by default; <see cref="MigrateDohAutoSelect"/> keeps it off for users who had chosen a provider before
    /// this setting existed.
    /// </summary>
    public static bool DohAutoSelect
    {
        get => GetValue(true);
        set
        {
            if (DohAutoSelect == value)
            {
                return;
            }

            SetValue(value);
            ApplyDohAutoSelect(value);
        }
    }


    private static void ApplyDohAutoSelect(bool value)
    {
        DohAutoSelector.Enabled = value;
        if (!value)
        {
            DohService.Provider = DohProvider;
        }
    }


    // Saved result of the automatic choice, used until the next measurement ends.
    private static string? DohAutoSelectedProvider
    {
        get => GetValue<string>();
        set => SetValue(value);
    }


    // Unix seconds: independent of the culture the value is formatted with.
    private static long DohAutoSelectedAt
    {
        get => GetValue<long>();
        set => SetValue(value);
    }


    private static string? DohAutoRanking
    {
        get => GetValue<string>();
        set => SetValue(value);
    }


    private static readonly object _dohAutoSaveLock = new();


    private static void InitializeDohAutoSelector()
    {
        DohAutoSelector.Log += (isWarning, message) =>
        {
            if (isWarning)
            {
                Log.Warning(message);
            }
            else
            {
                Log.Information(message);
            }
        };

        DohAutoSelector.StateChanged += (_, _) =>
        {
            if (!_isUiProcess)
            {
                return;
            }

            // Saves the measured choice (not a failover switch), so the next start uses it right away.
            var current = DohAutoSelector.Selected;
            if (current is null)
            {
                return;
            }

            lock (_dohAutoSaveLock)
            {
                DohAutoSelectedProvider = current.Value.ToString();
                DohAutoSelectedAt = DohAutoSelector.SelectedAt.ToUnixTimeSeconds();
                DohAutoRanking = string.Join(",", DohAutoSelector.Ranking);
            }
        };

    }


    // Only the process showing the UI measures DoH providers. The helper processes that also load these settings
    // (play time logging, starting a game from a shortcut) use the choice it saved.
    private static bool _isUiProcess;


    /// <summary>Called once by the process that shows the UI, before the UI starts.</summary>
    public static void SetUiProcess()
    {
        _isUiProcess = true;
        if (_serviceProvider is not null)
        {
            ApplyNetworkSettings();
        }
    }


    /// <summary>
    /// Applies the saved DoH and ECH settings to the running app: at startup, and when the welcome page has opened the
    /// data folder. Never blocks: Auto starts with its saved choice and measures in the background.
    /// </summary>
    public static void ApplyNetworkSettings()
    {
        MigrateDohAutoSelect();

        if (DohAutoSelector.Selected is null)
        {
            DohProvider? selected = Enum.TryParse<DohProvider>(DohAutoSelectedProvider, out var p) && Enum.IsDefined(p) ? p : null;
            var ranking = (DohAutoRanking ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(x => Enum.TryParse<DohProvider>(x, out var r) && Enum.IsDefined(r) ? r : (DohProvider?)null)
                .OfType<DohProvider>()
                .ToArray();
            DohAutoSelector.Initialize(selected, DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(DohAutoSelectedAt, 0, 253402300799)), ranking);
        }

        // ECH before Auto: it decides which providers qualify. DoH last, so it starts with the right provider.
        DohService.EnableEch = EnableEch;
        if (DohAutoSelect && !_isUiProcess)
        {
            DohService.Provider = DohAutoSelector.Selected ?? DohAutoSelector.FallbackProvider;
        }
        else
        {
            ApplyDohAutoSelect(DohAutoSelect);
        }
        DohService.Enabled = EnableDoh;
    }


    /// <summary>
    /// Decides <see cref="DohAutoSelect"/> once for settings saved by a version without it, and saves the decision.
    /// Those versions (from 0.0.0-Beta.8) saved <see cref="DohProvider"/> only when the user changed it, so a saved
    /// provider, Cloudflare included, is a deliberate choice: it stays in use. Everyone else was on the default and
    /// gets the new one, Auto. Must run before anything writes <see cref="DohProvider"/>.
    /// </summary>
    public static void MigrateDohAutoSelect()
    {
        if (string.IsNullOrWhiteSpace(UserDataFolder) || GetValue<string>(null, nameof(DohAutoSelect)) is not null)
        {
            return;
        }

        string? savedProvider = GetValue<string>(null, nameof(DohProvider));
        bool hasChosenProvider = Enum.TryParse<DohProvider>(savedProvider, out var provider) && Enum.IsDefined(provider);
        SetValue(!hasChosenProvider, nameof(DohAutoSelect));
        Log.Information($"DoH auto select: no saved setting, set to {!hasChosenProvider} (saved provider: {savedProvider ?? "none"})");
    }


    [Obsolete("Use EnableDoh", false)]
    public static bool EnableCloudflareDohViaCloudflare
    {
        get => EnableDoh;
        set => EnableDoh = value;
    }


    public static StartGameAction StartGameAction
    {
        get => GetValue<StartGameAction>();
        set => SetValue(value);
    }



    public static string? HyperionDeviceId
    {
        get => GetValue<string>();
        set => SetValue(value);
    }



    public static string? HyperionDeviceFp
    {
        get => GetValue<string>();
        set => SetValue(value);
    }



    public static DateTimeOffset HyperionDeviceFpLastUpdateTime
    {
        get => GetValue<DateTimeOffset>();
        set => SetValue(value);
    }



    public static string? LastAppVersion
    {
        get => GetValue<string>();
        set => SetValue(value);
    }


    /// <summary>
    /// 当前选择的游戏区服
    /// </summary>
    public static GameBiz CurrentGameBiz
    {
        get => GetValue<string>();
        set => SetValue(value);
    }


    public static string? SelectedGameBizs
    {
        get => GetValue<string>();
        set => SetValue(value);
    }


    /// <summary>
    /// 固定待选择的游戏区服图标
    /// </summary>
    public static bool IsGameBizSelectorPinned
    {
        get => GetValue<bool>();
        set => SetValue(value);
    }


    public static string? DefaultGameInstallationPath
    {
        get => GetValue<string>();
        set => SetValue(value);
    }


    public static int SpeedLimitKBPerSecond
    {
        get => GetValue(0);
        set => SetValue(value);
    }



    /// <summary>
    /// 缓存的游戏信息 <see cref="HoYoShadeHub.Core.HoYoPlay.GameInfo"/>
    /// </summary>
    public static string? CachedGameInfo
    {
        get => DatabaseService.GetValue<string>(nameof(CachedGameInfo), out _, default);
        set => DatabaseService.SetValue(nameof(CachedGameInfo), value);
    }


    /// <summary>
    /// 更新完成后自动重启
    /// </summary>
    public static bool AutoRestartWhenUpdateFinished
    {
        get => GetValue(true);
        set => SetValue(value);
    }


    /// <summary>
    /// 更新完成后显示更新内容
    /// </summary>
    public static bool ShowUpdateContentAfterUpdateRestart
    {
        get => GetValue(true);
        set => SetValue(value);
    }


    /// <summary>
    /// 保持 RPC 服务在后台运行
    /// </summary>
    public static bool KeepRpcServerRunningInBackground
    {
        get => GetValue(true);
        set => SetValue(value);
    }


    /// <summary>
    /// 安装游戏时自动创建子文件夹
    /// </summary>
    public static bool AutomaticallyCreateSubfolderForInstall
    {
        get => GetValue(true);
        set => SetValue(value);
    }


    /// <summary>
    /// 崩坏3国际服多区服选项
    /// </summary>
    public static string? LastGameIdOfBH3Global
    {
        get => GetValue<string>();
        set => SetValue(value);
    }


    /// <summary>
    /// 启用硬链接
    /// </summary>
    public static bool EnableHardLink
    {
        get => GetValue(true);
        set => SetValue(value);
    }


    /// <summary>
    /// 原神HDR
    /// </summary>
    public static bool EnableGenshinHDR
    {
        get => GetValue(false);
        set => SetValue(value);
    }


    /// <summary>
    /// 截图文件夹
    /// </summary>
    public static string? ScreenshotFolder
    {
        get => GetValue<string>();
        set => SetValue(value);
    }


    /// <summary>
    /// 显示主窗口快捷键
    /// </summary>
    public static string? ShowMainWindowHotkey
    {
        // Alt + H
        get => GetValue("1+72");
        set => SetValue(value);
    }


    /// <summary>
    /// 手柄控制
    /// </summary>
    public static bool EnableGamepadSimulateInput
    {
        get => GetValue<bool>();
        set => SetValue(value);
    }


    public static int GamepadGuideButtonMode
    {
        get => GetValue<int>();
        set => SetValue(value);
    }


    public static string? GamepadShareButtonMapKeys
    {
        get => GetValue<string>();
        set => SetValue(value);
    }


    public static string? GamepadGuideButtonMapKeys
    {
        get => GetValue<string>();
        set => SetValue(value);
    }


    public static int GamepadShareButtonMode
    {
        get => GetValue<int>();
        set => SetValue(value);
    }


    public static bool AutoConvertScreenshotToSDR
    {
        get => GetValue(true);
        set => SetValue(value);
    }


    public static bool AutoCopyScreenshotToClipboard
    {
        get => GetValue(true);
        set => SetValue(value);
    }


    /// <summary>
    /// 0: PNG, 1: AVIF, 2: JPEG XL
    /// </summary>
    public static int ScreenCaptureSavedFormat
    {
        get => GetValue(0);
        set => SetValue(value);
    }


    /// <summary>
    /// 0: Middle, 1: High, 2: Lossless
    /// </summary>
    public static int ScreenCaptureEncodeQuality
    {
        get => GetValue(1);
        set => SetValue(value);
    }


    /// <summary>
    /// 使用 CMD 启动游戏 <see href="https://github.com/Scighost/HoYoShadeHub/issues/1634"/>
    /// </summary>
    public static bool StartGameWithCMD
    {
        get => GetValue(true);
        set => SetValue(value);
    }


    /// <summary>
    /// 原神Blender/留影机插件路径
    /// </summary>
    public static string? GenshinBlenderPluginPath
    {
        get => GetValue<string>();
        set => SetValue(value);
    }


    /// <summary>
    /// 绝区零Blender/留影机插件路径
    /// </summary>
    public static string? ZZZBlenderPluginPath
    {
        get => GetValue<string>();
        set => SetValue(value);
    }


    /// <summary>
    /// 使用Starward启动器启动公开客户端游戏
    /// </summary>
    public static bool UseStarwardLauncher
    {
        get => GetValue<bool>();
        set => SetValue(value);
    }

    /// <summary>
    /// HoYoShade框架 - 加入预览版更新渠道
    /// </summary>
    public static bool EnableHoYoShadePreviewChannel
    {
        get => GetValue<bool>();
        set => SetValue(value);
    }

    /// <summary>
    /// 启动时自动检测框架更新（兼容旧设置）
    /// </summary>
    public static bool AutoCheckFrameworkUpdateOnStartup
    {
        get => GetValue(true);
        set => SetValue(value);
    }

    /// <summary>
    /// 启动时自动检测 HoYoShade 框架更新
    /// </summary>
    public static bool AutoCheckHoYoShadeUpdateOnStartup
    {
        get => GetValue(AutoCheckFrameworkUpdateOnStartup);
        set => SetValue(value);
    }

    /// <summary>
    /// 启动时自动检测 OpenHoYoShade 框架更新
    /// </summary>
    public static bool AutoCheckOpenHoYoShadeUpdateOnStartup
    {
        get => GetValue(AutoCheckFrameworkUpdateOnStartup);
        set => SetValue(value);
    }

    /// <summary>
    /// 启动器更新下载服务器选择 (-1=Auto Select, 1=Cloudflare, 2=Tencent, 3=Alibaba)
    /// </summary>
    public static int LauncherUpdateDownloadServer
    {
        get => GetValue(-1, "LauncherUpdateDownloadServer_V2");
        set => SetValue(value, "LauncherUpdateDownloadServer_V2");
    }

    /// <summary>
    /// HoYoShade框架下载服务器选择 (-1=Auto Select, 0=GitHub Direct, 1=Cloudflare, 2=Tencent, 3=Alibaba)
    /// </summary>
    public static int HoYoShadeFrameworkDownloadServer
    {
        get => GetValue(-1, "HoYoShadeFrameworkDownloadServer_V2");
        set => SetValue(value, "HoYoShadeFrameworkDownloadServer_V2");
    }

    /// <summary>
    /// 最近检测到的 HoYoShade 框架最新版本
    /// </summary>
    public static string? LatestHoYoShadeVersion
    {
        get => GetValue<string>();
        set => SetValue(value);
    }

    /// <summary>
    /// 最近检测到的 OpenHoYoShade 框架最新版本
    /// </summary>
    public static string? LatestOpenHoYoShadeVersion
    {
        get => GetValue<string>();
        set => SetValue(value);
    }

    /// <summary>
    /// 最近检测到的 HoYoShade Hub 启动器最新版本
    /// </summary>
    public static string? LatestLauncherVersion
    {
        get => GetValue<string>();
        set => SetValue(value);
    }


    #endregion





    #region Dynamic Setting


    public static string? GetBg(GameBiz biz)
    {
        return GetValue<string>(default, $"bg_{biz}");
    }

    public static void SetBg(GameBiz biz, string? value)
    {
        SetValue(value, $"bg_{biz}");
    }



    public static bool GetUseVersionPoster(GameBiz biz)
    {
        return GetValue<bool>(default, $"use_version_poster_{biz}");
    }

    public static void SetUseVersionPoster(GameBiz biz, bool value)
    {
        SetValue(value, $"use_version_poster_{biz}");
    }



    public static string? GetVersionPoster(GameBiz biz)
    {
        return GetValue<string>(default, $"version_poster_{biz}");
    }

    public static void SetVersionPoster(GameBiz biz, string? value)
    {
        SetValue(value, $"version_poster_{biz}");
    }



    public static string? GetCustomBg(GameBiz biz)
    {
        return GetValue<string>(default, $"custom_bg_{biz}");
    }

    public static void SetCustomBg(GameBiz biz, string? value)
    {
        SetValue(value, $"custom_bg_{biz}");
    }



    public static bool GetEnableCustomBg(GameBiz biz)
    {
        return GetValue<bool>(default, $"enable_custom_bg_{biz}");
    }

    public static void SetEnableCustomBg(GameBiz biz, bool value)
    {
        SetValue(value, $"enable_custom_bg_{biz}");
    }



    public static string? GetGameInstallPath(GameBiz biz)
    {
        var path = GetValue<string>(default, $"install_path_{biz}");
        if (string.IsNullOrWhiteSpace(path))
        {
            if (biz == GameBiz.hyg_cbt1) path = GetValue<string>(default, $"install_path_{GameBiz.pp_cbt1}");
            else if (biz == GameBiz.abc_cbt1) path = GetValue<string>(default, $"install_path_{GameBiz.hna_cbt1}");
            else if (biz == GameBiz.pp_cbt1) path = GetValue<string>(default, $"install_path_{GameBiz.hyg_cbt1}");
            else if (biz == GameBiz.hna_cbt1) path = GetValue<string>(default, $"install_path_{GameBiz.abc_cbt1}");
        }
        return path;
    }

    public static void SetGameInstallPath(GameBiz biz, string? value)
    {
        SetValue(value, $"install_path_{biz}");
    }


    public static bool GetGameInstallPathRemovable(GameBiz biz)
    {
        return GetValue<bool>(default, $"install_path_removable_{biz}");
    }

    public static void SetGameInstallPathRemovable(GameBiz biz, bool value)
    {
        SetValue(value, $"install_path_removable_{biz}");
    }


    public static bool GetEnableThirdPartyTool(GameBiz biz)
    {
        return GetValue<bool>(default, $"enable_third_party_tool_{biz}");
    }

    public static void SetEnableThirdPartyTool(GameBiz biz, bool value)
    {
        SetValue(value, $"enable_third_party_tool_{biz}");
    }



    public static string? GetThirdPartyToolPath(GameBiz biz)
    {
        return GetValue<string>(default, $"third_party_tool_path_{biz}");
    }

    public static void SetThirdPartyToolPath(GameBiz biz, string? value)
    {
        SetValue(value, $"third_party_tool_path_{biz}");
    }



    public static string? GetStartArgument(GameBiz biz)
    {
        return GetValue<string>(default, $"start_argument_{biz}");
    }

    public static void SetStartArgument(GameBiz biz, string? value)
    {
        SetValue(value, $"start_argument_{biz}");
    }


    /// <summary>
    /// 无边框窗口
    /// </summary>
    /// <param name="biz"></param>
    /// <returns></returns>
    private static string BuildLaunchOptionKey(GameId gameId, string optionName)
    {
        return $"launch_option_{optionName}_{gameId.GameBiz}_{gameId.Id}";
    }

    public static bool GetEnableGameLaunchOption(GameId gameId)
    {
        return GetValue(true, BuildLaunchOptionKey(gameId, "enable_game_launch"));
    }

    public static void SetEnableGameLaunchOption(GameId gameId, bool value)
    {
        SetValue(value, BuildLaunchOptionKey(gameId, "enable_game_launch"));
    }

    public static bool GetUseStarwardLaunchOption(GameId gameId)
    {
        return GetValue(false, BuildLaunchOptionKey(gameId, "use_starward"));
    }

    public static void SetUseStarwardLaunchOption(GameId gameId, bool value)
    {
        SetValue(value, BuildLaunchOptionKey(gameId, "use_starward"));
    }

    public static bool GetUseHoYoShadeLaunchOption(GameId gameId)
    {
        return GetValue(false, BuildLaunchOptionKey(gameId, "use_hoyoshade"));
    }

    public static void SetUseHoYoShadeLaunchOption(GameId gameId, bool value)
    {
        SetValue(value, BuildLaunchOptionKey(gameId, "use_hoyoshade"));
    }

    public static bool GetUseOpenHoYoShadeLaunchOption(GameId gameId)
    {
        return GetValue(false, BuildLaunchOptionKey(gameId, "use_open_hoyoshade"));
    }

    public static void SetUseOpenHoYoShadeLaunchOption(GameId gameId, bool value)
    {
        SetValue(value, BuildLaunchOptionKey(gameId, "use_open_hoyoshade"));
    }

    public static bool GetLaunchGenshinBlenderPluginOption(GameId gameId)
    {
        return GetValue(false, BuildLaunchOptionKey(gameId, "genshin_blender_plugin"));
    }

    public static void SetLaunchGenshinBlenderPluginOption(GameId gameId, bool value)
    {
        SetValue(value, BuildLaunchOptionKey(gameId, "genshin_blender_plugin"));
    }

    public static bool GetLaunchZZZBlenderPluginOption(GameId gameId)
    {
        return GetValue(false, BuildLaunchOptionKey(gameId, "zzz_blender_plugin"));
    }

    public static void SetLaunchZZZBlenderPluginOption(GameId gameId, bool value)
    {
        SetValue(value, BuildLaunchOptionKey(gameId, "zzz_blender_plugin"));
    }

    public static bool GetUsePopupWindow(GameBiz biz)
    {
        return GetValue<bool>(false, $"use_popup_window_{biz}");
    }

    /// <summary>
    /// 无边框窗口
    /// </summary>
    /// <param name="biz"></param>
    /// <param name="value"></param>
    public static void SetUsePopupWindow(GameBiz biz, bool value)
    {
        SetValue(value, $"use_popup_window_{biz}");
    }



    [Obsolete("已不用")]
    public static GameBiz GetLastRegionOfGame(GameBiz game)
    {
        return GetValue<GameBiz>(default, $"last_region_of_{game}");
    }


    [Obsolete("已不用")]
    public static void SetLastRegionOfGame(GameBiz game, GameBiz value)
    {
        SetValue(value, $"last_region_of_{game}");
    }


    /// <summary>
    /// 外部截图文件夹
    /// </summary>
    /// <param name="biz"></param>
    /// <returns></returns>
    public static string? GetExternalScreenshotFolder(GameBiz biz)
    {
        return GetValue<string>(default, $"external_screenshot_folder_{biz}");
    }

    /// <summary>
    /// 外部截图文件夹
    /// </summary>
    /// <param name="biz"></param>
    /// <param name="value"></param>
    public static void SetExternalScreenshotFolder(GameBiz biz, string? value)
    {
        SetValue(value, $"external_screenshot_folder_{biz}");
    }


    public static string? GetGameBackgroundIds(GameBiz biz)
    {
        return GetValue<string>(default, $"game_background_ids_{biz}");
    }


    public static void SetGameBackgroundIds(GameBiz biz, string? value)
    {
        SetValue(value, $"game_background_ids_{biz}");
    }

    /// <summary>
    /// 获取游戏的多个安装路径列表（用|分隔）
    /// </summary>
    public static string? GetGameInstallPaths(GameBiz biz)
    {
        var paths = GetValue<string>(default, $"install_paths_{biz}");
        if (string.IsNullOrWhiteSpace(paths))
        {
            if (biz == GameBiz.hyg_cbt1) paths = GetValue<string>(default, $"install_paths_{GameBiz.pp_cbt1}");
            else if (biz == GameBiz.abc_cbt1) paths = GetValue<string>(default, $"install_paths_{GameBiz.hna_cbt1}");
            else if (biz == GameBiz.pp_cbt1) paths = GetValue<string>(default, $"install_paths_{GameBiz.hyg_cbt1}");
            else if (biz == GameBiz.hna_cbt1) paths = GetValue<string>(default, $"install_paths_{GameBiz.abc_cbt1}");
        }
        return paths;
    }

    /// <summary>
    /// 设置游戏的多个安装路径列表（用|分隔）
    /// </summary>
    public static void SetGameInstallPaths(GameBiz biz, string? value)
    {
        SetValue(value, $"install_paths_{biz}");
    }

    /// <summary>
    /// 获取当前选中的游戏安装路径索引
    /// </summary>
    public static int GetSelectedGameInstallPathIndex(GameBiz biz)
    {
        return GetValue(0, $"selected_install_path_index_{biz}");
    }

    /// <summary>
    /// 设置当前选中的游戏安装路径索引
    /// </summary>
    public static void SetSelectedGameInstallPathIndex(GameBiz biz, int value)
    {
        SetValue(value, $"selected_install_path_index_{biz}");
    }


    /// <summary>
    /// 获取是否启用 DX12 开关
    /// </summary>
    public static bool GetEnableDX12(GameBiz biz)
    {
        return GetValue<bool>(default, $"enable_dx12_{biz}");
    }

    /// <summary>
    /// 设置是否启用 DX12 开关
    /// </summary>
    public static void SetEnableDX12(GameBiz biz, bool value)
    {
        SetValue(value, $"enable_dx12_{biz}");
    }


    /// <summary>
    /// 获取是否忽略 DX12 兼容性检测
    /// </summary>
    public static bool GetIgnoreDX12Check(GameBiz biz)
    {
        return GetValue<bool>(default, $"ignore_dx12_check_{biz}");
    }

    /// <summary>
    /// 设置是否忽略 DX12 兼容性检测
    /// </summary>
    public static void SetIgnoreDX12Check(GameBiz biz, bool value)
    {
        SetValue(value, $"ignore_dx12_check_{biz}");
    }


    #endregion





    #region Setting Method



    private static Dictionary<string, string?> _settingCache;


    private static void InitializeSettingProvider()
    {
        try
        {
            if (_settingCache is null)
            {
                using var dapper = DatabaseService.CreateConnection();
                _settingCache = dapper.Query<(string Key, string? Value)>("SELECT Key, Value FROM Setting;").ToDictionary(x => x.Key, x => x.Value);
            }
        }
        catch { }
    }



    public static T? GetValue<T>(T? defaultValue = default, [CallerMemberName] string? key = null)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return defaultValue;
        }
        if (string.IsNullOrWhiteSpace(UserDataFolder))
        {
            return defaultValue;
        }
        InitializeSettingProvider();
        if (_settingCache is null)
        {
            return defaultValue;
        }
        try
        {
            if (_settingCache.TryGetValue(key, out string? value))
            {
                return ConvertFromString(value, defaultValue);
            }
            using var dapper = DatabaseService.CreateConnection();
            value = dapper.QueryFirstOrDefault<string>("SELECT Value FROM Setting WHERE Key=@key LIMIT 1;", new { key });
            _settingCache[key] = value;
            return ConvertFromString(value, defaultValue);
        }
        catch
        {
            return defaultValue;
        }
    }


    private static T? ConvertFromString<T>(string? value, T? defaultValue = default)
    {
        if (value is null)
        {
            return defaultValue;
        }
        var converter = TypeDescriptor.GetConverter(typeof(T));
        if (converter == null)
        {
            return defaultValue;
        }
        return (T?)converter.ConvertFromString(value);
    }


    public static void SetValue<T>(T? value, [CallerMemberName] string? key = null)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(UserDataFolder))
        {
            return;
        }
        InitializeSettingProvider();
        if (_settingCache is null)
        {
            return;
        }
        try
        {
            string? val = value?.ToString();
            if (_settingCache.TryGetValue(key, out string? cacheValue) && cacheValue == val)
            {
                return;
            }
            _settingCache[key] = val;
            using var dapper = DatabaseService.CreateConnection();
            dapper.Execute("INSERT OR REPLACE INTO Setting (Key, Value) VALUES (@key, @val);", new { key, val });
        }
        catch { }
    }



    public static void DeleteAllSettings()
    {
        try
        {
            using var dapper = DatabaseService.CreateConnection();
            dapper.Execute("DELETE FROM Setting WHERE TRUE;");
        }
        catch { }
    }



    public static void ClearCache()
    {
        _settingCache.Clear();
    }



    #endregion





    #region Legacy Migration

    /// <summary>
    /// 兼容迁移早期 Release 发行中的纯本地化实现（pp_cbt1 -> hyg_cbt1, hna_cbt1 -> abc_cbt1）
    /// </summary>
    public static void MigrateLegacyGameBiz()
    {
        try
        {
            // 1. CurrentGameBiz 迁移
            if (CurrentGameBiz == GameBiz.pp_cbt1)
            {
                CurrentGameBiz = GameBiz.hyg_cbt1;
            }
            else if (CurrentGameBiz == GameBiz.hna_cbt1)
            {
                CurrentGameBiz = GameBiz.abc_cbt1;
            }

            // 2. SelectedGameBizs 迁移
            string? selected = SelectedGameBizs;
            if (!string.IsNullOrWhiteSpace(selected))
            {
                bool changed = false;
                var list = selected.Split(',', StringSplitOptions.RemoveEmptyEntries).ToList();
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] == GameBiz.pp_cbt1)
                    {
                        list[i] = GameBiz.hyg_cbt1;
                        changed = true;
                    }
                    else if (list[i] == GameBiz.hna_cbt1)
                    {
                        list[i] = GameBiz.abc_cbt1;
                        changed = true;
                    }
                }
                if (changed)
                {
                    SelectedGameBizs = string.Join(',', list.Distinct());
                }
            }

            // 3. 配置项迁移
            MigrateBizSettings(GameBiz.pp_cbt1, GameBiz.hyg_cbt1);
            MigrateBizSettings(GameBiz.hna_cbt1, GameBiz.abc_cbt1);
        }
        catch { }
    }

    private static void MigrateBizSettings(GameBiz oldBiz, GameBiz newBiz)
    {
        try
        {
            string? path = GetValue<string>(default, $"install_path_{oldBiz}");
            if (!string.IsNullOrWhiteSpace(path) && string.IsNullOrWhiteSpace(GetValue<string>(default, $"install_path_{newBiz}")))
            {
                SetValue(path, $"install_path_{newBiz}");
            }

            string? paths = GetValue<string>(default, $"install_paths_{oldBiz}");
            if (!string.IsNullOrWhiteSpace(paths) && string.IsNullOrWhiteSpace(GetValue<string>(default, $"install_paths_{newBiz}")))
            {
                SetValue(paths, $"install_paths_{newBiz}");
            }

            bool removable = GetValue<bool>(default, $"install_path_removable_{oldBiz}");
            if (removable && !GetValue<bool>(default, $"install_path_removable_{newBiz}"))
            {
                SetValue(true, $"install_path_removable_{newBiz}");
            }

            int pathIndex = GetValue(0, $"selected_install_path_index_{oldBiz}");
            if (pathIndex != 0 && GetValue(0, $"selected_install_path_index_{newBiz}") == 0)
            {
                SetValue(pathIndex, $"selected_install_path_index_{newBiz}");
            }

            string? bg = GetValue<string>(default, $"bg_{oldBiz}");
            if (!string.IsNullOrWhiteSpace(bg) && string.IsNullOrWhiteSpace(GetValue<string>(default, $"bg_{newBiz}")))
            {
                SetValue(bg, $"bg_{newBiz}");
            }

            string? customBg = GetValue<string>(default, $"custom_bg_{oldBiz}");
            if (!string.IsNullOrWhiteSpace(customBg) && string.IsNullOrWhiteSpace(GetValue<string>(default, $"custom_bg_{newBiz}")))
            {
                SetValue(customBg, $"custom_bg_{newBiz}");
            }

            bool enableCustomBg = GetValue<bool>(default, $"enable_custom_bg_{oldBiz}");
            if (enableCustomBg && !GetValue<bool>(default, $"enable_custom_bg_{newBiz}"))
            {
                SetValue(true, $"enable_custom_bg_{newBiz}");
            }

            string? startArg = GetValue<string>(default, $"start_argument_{oldBiz}");
            if (!string.IsNullOrWhiteSpace(startArg) && string.IsNullOrWhiteSpace(GetValue<string>(default, $"start_argument_{newBiz}")))
            {
                SetValue(startArg, $"start_argument_{newBiz}");
            }

            bool popup = GetValue<bool>(default, $"use_popup_window_{oldBiz}");
            if (popup && !GetValue<bool>(default, $"use_popup_window_{newBiz}"))
            {
                SetValue(true, $"use_popup_window_{newBiz}");
            }

            bool dx12 = GetValue<bool>(default, $"enable_dx12_{oldBiz}");
            if (dx12 && !GetValue<bool>(default, $"enable_dx12_{newBiz}"))
            {
                SetValue(true, $"enable_dx12_{newBiz}");
            }

            bool thirdParty = GetValue<bool>(default, $"enable_third_party_tool_{oldBiz}");
            if (thirdParty && !GetValue<bool>(default, $"enable_third_party_tool_{newBiz}"))
            {
                SetValue(true, $"enable_third_party_tool_{newBiz}");
            }

            string? tool = GetValue<string>(default, $"third_party_tool_path_{oldBiz}");
            if (!string.IsNullOrWhiteSpace(tool) && string.IsNullOrWhiteSpace(GetValue<string>(default, $"third_party_tool_path_{newBiz}")))
            {
                SetValue(tool, $"third_party_tool_path_{newBiz}");
            }
        }
        catch { }
    }

    #endregion



    #region Emoji


    public static Uri EmojiPaimon = new Uri("ms-appx:///Assets/Image/UI_EmotionIcon5.png");

    public static Uri EmojiPom = new Uri("ms-appx:///Assets/Image/20008.png");

    public static Uri EmojiAI = new Uri("ms-appx:///Assets/Image/bdfd19c3bdad27a395890755bb60b162.png");

    public static Uri EmojiBangboo = new Uri("ms-appx:///Assets/Image/pamu.db6c2c7b.png");


    #endregion




}
