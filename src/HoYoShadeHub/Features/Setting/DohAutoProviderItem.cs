using HoYoShadeHub.Core.Networking;
using HoYoShadeHub.Language;
using HoYoShadeHub.Models;
using Microsoft.UI.Xaml.Media;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace HoYoShadeHub.Features.Setting;

/// <summary>
/// The "Auto (current: xxx)" entry of the DoH provider lists (settings page and network dialog).
/// </summary>
internal static class DohAutoProviderItem
{
    /// <summary><see cref="DownloadServerItem.ServerIndex"/> of the Auto entry; the others hold a <see cref="DohProvider"/>.</summary>
    public const int AutoIndex = -1;


    public static bool IsAuto(DownloadServerItem? item) => item?.ServerIndex == AutoIndex;


    public static DownloadServerItem Create()
    {
        var item = new DownloadServerItem { ServerIndex = AutoIndex };
        Update(item, []);
        return item;
    }


    /// <summary>
    /// Shows the provider Auto uses now and its latency: from <paramref name="providerItems"/> (the measured entries of
    /// the same list) when it has one, "checking" while DohAutoSelector measures.
    /// </summary>
    public static void Update(DownloadServerItem autoItem, IEnumerable<DownloadServerItem> providerItems)
    {
        DohProvider current = DohAutoSelector.CurrentProvider;
        autoItem.Name = string.Format(CultureInfo.CurrentCulture, Lang.SettingPage_DohProviderAutoFormat, GetProviderName(current));

        var measured = providerItems.FirstOrDefault(x => x.ServerIndex == (int)current);
        if (DohAutoSelector.IsMeasuring || measured is null || string.IsNullOrWhiteSpace(measured.LatencyText))
        {
            autoItem.LatencyText = Lang.FileSettingPage_ServerLatencyChecking;
            autoItem.LatencyColor = new SolidColorBrush(Microsoft.UI.Colors.Gray);
        }
        else
        {
            autoItem.LatencyText = measured.LatencyText;
            autoItem.LatencyColor = measured.LatencyColor;
        }
    }


    public static string GetProviderName(DohProvider provider)
    {
        return provider switch
        {
            DohProvider.Aliyun => Lang.HoYoShadeDownloadView_Server_AlibabaCloud,
            DohProvider.Tencent => Lang.HoYoShadeDownloadView_Server_TencentCloud,
            DohProvider.OpenDns => "OpenDNS",
            _ => provider.ToString(),
        };
    }
}
