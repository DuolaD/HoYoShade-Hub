using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using HoYoShadeHub.Features.UrlProtocol;
using HoYoShadeHub.Features.ViewHost;
using System;
using System.Collections;
using System.IO;
using System.Text;
using System.Timers;


namespace HoYoShadeHub;

public partial class App : Application
{

    private readonly DispatcherQueue _uiDispatcherQueue;

    public static new App Current => (App)Application.Current;


    public App()
    {
        this.InitializeComponent();
        RequestedTheme = ApplicationTheme.Dark;
        _uiDispatcherQueue = DispatcherQueue.GetForCurrentThread();
        UnhandledException += App_UnhandledException;
        _ = AppConfig.Language;
    }


    private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        WriteException(e.Exception);
    }

    private void WriteException(Exception ex)
    {
        try
        {
            string logFile = AppConfig.LogFile;
            if (string.IsNullOrWhiteSpace(logFile))
            {
                var logFolder = Path.Combine(AppConfig.CacheFolder, "log");
                Directory.CreateDirectory(logFolder);
                logFile = Path.Combine(logFolder, $"HoYoShadeHub_{DateTime.Now:yyMMdd}.log");
            }
            var sb = new StringBuilder();
            sb.AppendLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] App Crash:");
            sb.AppendLine(ex.ToString());
            if (ex.Data.Count > 0)
            {
                foreach (DictionaryEntry item in ex.Data)
                {
                    sb.AppendLine($"{item.Key}: {item.Value}");
                }
            }
            using var fs = File.Open(logFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            using var sw = new StreamWriter(fs);
            sw.Write(sb);
        }
        catch { }
    }


    protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs _)
    {
        try
        {
            instance = AppInstance.GetCurrent();
            instance.Activated += AppInstance_Activated;
            var args = Environment.GetCommandLineArgs();
            if (args.Length > 1)
            {
                if (Uri.TryCreate(args[1], UriKind.Absolute, out Uri? uri))
                {
                    if (uri.Host is "test")
                    {
                        new TestUrlProtocolWindow().Activate();
                        return;
                    }
                }
            }
            var main = AppInstance.FindOrRegisterForKey("main");
            if (!main.IsCurrent)
            {
                await main.RedirectActivationToAsync(instance.GetActivatedEventArgs());
                this.Exit();
                return;
            }
            if (Environment.GetCommandLineArgs().Contains("--hide"))
            {
                m_SystemTrayWindow = new SystemTrayWindow();
            }
            else
            {
                m_MainWindow = new MainWindow();
                m_MainWindow.Activate();
            }
        }
        catch (Exception ex)
        {
            WriteException(ex);
            throw;
        }
    }



    /// <summary>True once the main window is closed: the UI is gone and must not be updated any more.</summary>
    public static bool IsExiting { get; set; }


    private AppInstance instance;

    private MainWindow m_MainWindow;

    private SystemTrayWindow m_SystemTrayWindow;



    public void EnsureMainWindow()
    {
        m_MainWindow ??= new MainWindow();
        m_MainWindow.Activate();
        m_MainWindow.Show();
    }


    public void EnsureSystemTray()
    {
        m_SystemTrayWindow ??= new SystemTrayWindow();
    }



    private void AppInstance_Activated(object? sender, AppActivationArguments e)
    {
        _uiDispatcherQueue.TryEnqueue(EnsureMainWindow);
    }



    public static AppInstance? FindInstanceForKey(string key)
    {
        foreach (var item in AppInstance.GetInstances())
        {
            if (item.Key == key)
            {
                return item;
            }
        }
        return null;
    }



    public new void Exit()
    {
        m_MainWindow?.Close();
        m_SystemTrayWindow?.CloseForExit();
        Application.Current.Exit();
    }



}
