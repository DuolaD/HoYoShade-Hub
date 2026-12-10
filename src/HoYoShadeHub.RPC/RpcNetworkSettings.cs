using HoYoShadeHub.Core.Networking;

namespace HoYoShadeHub.RPC;

/// <summary>
/// Applies the main app's network settings to <see cref="DohService"/> in the RPC process.
/// The RPC process has no settings of its own: they arrive with SetEnviroment and with each install request.
/// </summary>
internal static class RpcNetworkSettings
{
    public static void Apply(bool enableDoh, bool enableEch, DohProvider provider)
    {
        // Provider first, so enabling DoH starts its background refresh for the right server.
        DohService.Provider = provider;
        DohService.Enabled = enableDoh;
        // ECH needs DoH (the HTTPS record with the ECH config is looked up through DoH); same rule as the main app.
        DohService.EnableEch = enableDoh && enableEch;
    }

    public static void Apply(bool enableDoh, bool enableEch, string? dohUrl)
    {
        if (enableDoh && !string.IsNullOrWhiteSpace(dohUrl))
        {
            DohService.SetProviderByUrl(dohUrl);
        }
        Apply(enableDoh, enableEch, DohService.Provider);
    }
}
