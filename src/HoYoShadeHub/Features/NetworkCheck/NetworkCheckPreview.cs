#if DEBUG
using HoYoShadeHub.Core.Networking;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace HoYoShadeHub.Features.NetworkCheck;

internal enum NetworkCheckPreviewMode
{
    None,

    /// <summary>The first setup page, with the choice.</summary>
    Setup,

    /// <summary>The first setup page, waiting for a check that never ends.</summary>
    Checking,

    /// <summary>The message shown after DoH + ECH was turned on, with the undo button.</summary>
    Enabled,

    /// <summary>The dialog that suggests DoH + ECH.</summary>
    Suggest,
}


/// <summary>
/// Debug builds only: shows the screens of <see cref="NetworkCheckService"/> on any network, to work on their text and
/// layout. Started with <c>--network-check-preview=setup|checking|enabled|suggest</c>, see launchSettings.json.
/// Nothing is checked and the buttons change no settings.
/// </summary>
internal static class NetworkCheckPreview
{

    private const string Argument = "--network-check-preview=";


    public static NetworkCheckPreviewMode Mode { get; } = GetMode();


    public static bool IsActive => Mode is not NetworkCheckPreviewMode.None;


    /// <summary>The provider named in the messages.</summary>
    public static DohProvider Provider => DohProvider.Cloudflare;


    public static Task<NetworkInterferenceResult> GetResultAsync()
    {
        if (Mode is NetworkCheckPreviewMode.Checking)
        {
            return new TaskCompletionSource<NetworkInterferenceResult>().Task;
        }
        var action = Mode is NetworkCheckPreviewMode.Suggest ? NetworkInterferenceAction.Suggest : NetworkInterferenceAction.Switch;
        return Task.FromResult(new NetworkInterferenceResult(action, Provider));
    }


    private static NetworkCheckPreviewMode GetMode()
    {
        string? value = Environment.GetCommandLineArgs().FirstOrDefault(x => x.StartsWith(Argument, StringComparison.OrdinalIgnoreCase))?[Argument.Length..];
        return Enum.TryParse(value, ignoreCase: true, out NetworkCheckPreviewMode mode) ? mode : NetworkCheckPreviewMode.None;
    }
}
#endif
