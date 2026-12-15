using Grpc.Core;
using Microsoft.Extensions.Logging;
using HoYoShadeHub.Core.Networking;
using HoYoShadeHub.RPC;
using HoYoShadeHub.RPC.Env;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading.Tasks;

namespace HoYoShadeHub.Features.RPC;

internal class RpcService
{


    private ILogger<RpcService> _logger;


    private bool _noLongerChange;


    public RpcService(ILogger<RpcService> logger)
    {
        _logger = logger;
        // The RPC process does not choose a DoH provider itself (no Auto): it gets the one in use here, again
        // whenever that changes (Auto choosing another one, failover, the user's choice).
        DohService.ProviderChanged += (_, _) => PushNetworkSettings();
    }


    /// <summary>Sends the current network settings to the RPC process if it is running.</summary>
    public async void PushNetworkSettings()
    {
        try
        {
            if (CheckRpcServerRunning())
            {
                var client = CreateRpcClient<Env.EnvClient>();
                await client.SetEnviromentAsync(CreateEnviromentMessage(), deadline: DateTime.UtcNow.AddSeconds(3));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Push network settings to rpc server");
        }
    }





    public static bool CheckRpcServerRunning()
    {
        return RpcClientFactory.CheckRpcServerRunning();
    }



    public async Task<RpcServerInfo> GetRpcServerInfoAsync(DateTime deadline)
    {
        var client = CreateRpcClient<Env.EnvClient>();
        return await client.GetRpcServerInfoAsync(new EmptyMessage(), deadline: deadline);
    }




    /// <summary>
    /// 仅在操作取消时返回 false
    /// </summary>
    /// <returns></returns>
    public async Task<bool> EnsureRpcServerRunningAsync()
    {
        const int ERROR_CANCELLED = 0x000004C7;
        try
        {
            if (!CheckRpcServerRunning())
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = AppConfig.HoYoShadeHubExecutePath,
                    Verb = "runas",
                    UseShellExecute = true,
                    CreateNoWindow = true,
                    Arguments = $"rpc {RpcClientFactory.StartupMagic} {Environment.ProcessId}",
                });
            }
            try
            {
                var client = RpcClientFactory.CreateRpcClient<Env.EnvClient>();
                await client.GetRpcServerInfoAsync(new EmptyMessage(), deadline: DateTime.UtcNow.AddSeconds(5));
            }
            catch (RpcException ex) when (ex.Status is { StatusCode: StatusCode.DeadlineExceeded })
            {
                var logPath = System.IO.Path.Combine(AppConfig.CacheFolder, "log");
                string errorMsg = $"Checking RPC server timed out.\n" +
                                  $"The RPC process might have failed to start or crashed.\n" +
                                  $"You can check the logs in: {logPath}\n" +
                                  $"Also, ensure that your antivirus software is not blocking 'HoYoShadeHub.RPC.exe' or 'HoYoShadeHub.exe'.";
                throw new TimeoutException(errorMsg);
            }
            await SetEnviromentAsync();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ERROR_CANCELLED)
        {
            return false;
        }
        return true;
    }



    private async Task SetEnviromentAsync()
    {
        var client = CreateRpcClient<Env.EnvClient>();
        await client.SetEnviromentAsync(CreateEnviromentMessage(), deadline: DateTime.UtcNow.AddSeconds(3));
    }



    private static EnviromentMessage CreateEnviromentMessage()
    {
        return new EnviromentMessage
        {
            ParentProcessId = Environment.ProcessId,
            KeepRunningOnExited = AppConfig.KeepRpcServerRunningInBackground,
            DownloadRateLimit = Math.Clamp(AppConfig.SpeedLimitKBPerSecond * 1024, 0, int.MaxValue),
            // The RPC process has no settings of its own: it uses these for DohService (DoH / ECH / provider).
            EnableDoh = AppConfig.EnableDoh,
            EnableEch = AppConfig.EnableEch,
            // The provider in use, never "Auto" (that is a separate setting of this process).
            DohProvider = (int)DohService.Provider,
        };
    }



    public async void TrySetEnviromentAsync()
    {
        try
        {
            if (AppConfig.KeepRpcServerRunningInBackground)
            {
                await EnsureRpcServerRunningAsync();
            }
            else if (CheckRpcServerRunning())
            {
                var client = CreateRpcClient<Env.EnvClient>();
                await client.SetEnviromentAsync(CreateEnviromentMessage(), deadline: DateTime.UtcNow.AddSeconds(3));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Set enviroment when startup");
        }
    }



    public async void KeepRunningOnExited(bool value, bool noLongerChange = false)
    {
        try
        {
            if (CheckRpcServerRunning() && !_noLongerChange)
            {
                var client = CreateRpcClient<Env.EnvClient>();
                await client.SetParentProcessAsync(new ParentProcessMessage
                {
                    ProcessId = Environment.ProcessId,
                    KeepRunningOnExited = value,
                    NoLongerChange = noLongerChange,
                });
            }
            _noLongerChange = _noLongerChange || noLongerChange;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Keep rpc server running on exited");
        }
    }




    public async Task StopRpcServerAsync(DateTime deadline)
    {
        if (CheckRpcServerRunning())
        {
            var client = CreateRpcClient<Env.EnvClient>();
            await client.StopRpcServerAsync(new EmptyMessage(), deadline: deadline);
        }
    }





    public static T CreateRpcClient<T>() where T : Grpc.Core.ClientBase<T>
    {
        return RpcClientFactory.CreateRpcClient<T>();
    }



}
