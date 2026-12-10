using Grpc.Core;
using Grpc.Net.Client;
using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace HoYoShadeHub.RPC;

public static class RpcClientFactory
{

    public static string StartupMagic => AppConfig.StartupMagic;


    public static bool CheckRpcServerRunning()
    {
        using Mutex mutex = new(true, AppConfig.MutexAndPipeName, out bool createdNew);
        return !createdNew;
    }



    [Obsolete("Not used", true)]
    public static async Task<Process> EnsureRpcServerRunningAsync()
    {
        Process? process = null;
        if (!CheckRpcServerRunning())
        {
            string name = Path.Combine(AppContext.BaseDirectory, "HoYoShadeHub.RPC.exe");
            process = Process.Start(new ProcessStartInfo
            {
                FileName = name,
                Verb = "runas",
                UseShellExecute = true,
                CreateNoWindow = true,
                Arguments = $"{AppConfig.StartupMagic} {Environment.ProcessId}",
            });
        }
        try
        {
            var client = new Env.Env.EnvClient(CreateChannel());
            var info = await client.GetRpcServerInfoAsync(new EmptyMessage(), deadline: DateTime.UtcNow.AddSeconds(5));
            return process ?? Process.GetProcessById(info.ProcessId);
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
    }




    /// <summary>
    /// One channel for the whole process. A GrpcChannel is meant to be reused: calls are multiplexed over one
    /// HTTP/2 pipe connection, and if the RPC process restarts, the handler opens a new pipe connection on the next call.
    /// (Creating a channel per call opened a new pipe connection every time, and those stayed open until the
    /// handler's idle timeout, about a minute.)
    /// </summary>
    private static readonly Lazy<GrpcChannel> _channel = new(CreateChannel, LazyThreadSafetyMode.ExecutionAndPublication);


    private static GrpcChannel CreateChannel()
    {
        var connectionFactory = new NamedPipesConnectionFactory(AppConfig.MutexAndPipeName);
        var socketsHttpHandler = new SocketsHttpHandler
        {
            ConnectCallback = connectionFactory.ConnectAsync,
            // 防止因为系统代理无法建立连接
            UseProxy = false,
            // Long-running streaming calls (install progress) share the connection with short calls; open another
            // pipe connection instead of queueing when the server's stream limit is reached.
            EnableMultipleHttp2Connections = true,
        };
        return GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = socketsHttpHandler
        });
    }




    public static T CreateRpcClient<T>() where T : ClientBase<T>
    {
        return (T)Activator.CreateInstance(typeof(T), _channel.Value)!;
    }



}
