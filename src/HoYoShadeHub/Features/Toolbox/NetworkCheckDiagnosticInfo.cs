using HoYoShadeHub.Core.Networking;
using HoYoShadeHub.Features.NetworkCheck;
using HoYoShadeHub.Language;
using System;
using System.Collections.Generic;
using System.Linq;

namespace HoYoShadeHub.Features.Toolbox;

/// <param name="points">What this line adds to the score; empty if it is not part of it.</param>
public sealed class NetworkCheckRow(string label, string value, string points = "")
{
    // A class: the code generated for XAML types cannot set the init properties of a record.
    public string Label { get; } = label;

    public string Value { get; } = value;

    public string Points { get; } = points;
}


/// <summary>The network censorship check: its settings, and how the last check of this run came to its result.</summary>
public class NetworkCheckDiagnosticInfo
{
    public bool IsEnabled { get; set; }

    public bool IsDohEnabled { get; set; }

    /// <summary>The check does not run before this time, because the user turned its offer down.</summary>
    public DateTimeOffset? PausedUntil { get; set; }

    /// <summary>The dialog that suggests DoH + ECH was shown: it is not shown again.</summary>
    public bool WasSuggested { get; set; }

    /// <summary>The message "censored, but no working alternative" is not shown before this time.</summary>
    public DateTimeOffset? WarningPausedUntil { get; set; }

    /// <summary>The last check was started by the user.</summary>
    public bool IsManual { get; set; }

    /// <summary>Null if no check ran to its end since the app started.</summary>
    public NetworkInterferenceReport? Report { get; set; }


    public static NetworkCheckDiagnosticInfo Create()
    {
        return new()
        {
            IsEnabled = AppConfig.NetworkCheckEnabled,
            IsDohEnabled = AppConfig.EnableDoh,
            PausedUntil = GetFutureTime(AppConfig.NetworkCheckPausedUntil),
            WasSuggested = AppConfig.NetworkCheckSuggested,
            WarningPausedUntil = GetFutureTime(AppConfig.NetworkCheckWarningPausedUntil),
            IsManual = NetworkCheckService.IsLastReportManual,
            Report = NetworkCheckService.LastReport,
        };
    }


    private static DateTimeOffset? GetFutureTime(long unixSeconds)
    {
        return unixSeconds > DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime() : null;
    }


    /// <summary>Everything but the conclusion, in the display language.</summary>
    public List<NetworkCheckRow> GetRows()
    {
        var rows = new List<NetworkCheckRow> { new(Lang.DiagnosticTool_NetCheck_Status, GetStatus()) };
        if (Report is not { } report)
        {
            return rows;
        }

        var signals = report.Signals;
        string checkedAt = $"{report.CheckedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
        rows.Add(new(Lang.DiagnosticTool_NetCheck_Time, string.Format(IsManual ? Lang.DiagnosticTool_NetCheck_TimeManualFormat : Lang.DiagnosticTool_NetCheck_TimeAutoFormat, checkedAt)));

        rows.Add(new(Lang.DiagnosticTool_NetCheck_TimeZone, $"{OrUnknown(signals.TimeZoneId)} / {OrUnknown(signals.SystemRegion)}",
            GetPoints(NetworkInterferenceReasonKind.TimeZone, NetworkInterferenceReasonKind.SharedTimeZone)));

        string exitRegion = OrUnknown(signals.ExitRegion);
        if (report.Reasons.Any(x => x.Kind is NetworkInterferenceReasonKind.ExitRegionDiffers))
        {
            exitRegion = string.Format(Lang.DiagnosticTool_NetCheck_ExitDiffersFormat, exitRegion);
        }
        rows.Add(new(Lang.DiagnosticTool_NetCheck_ExitRegion, exitRegion,
            GetPoints(NetworkInterferenceReasonKind.ExitRegion, NetworkInterferenceReasonKind.ExitRegionUnknown, NetworkInterferenceReasonKind.ExitRegionDiffers)));

        rows.Add(new(Lang.DiagnosticTool_NetCheck_Proxy, string.Format(Lang.DiagnosticTool_NetCheck_ProxyFormat, YesNo(signals.HasSystemProxy), YesNo(signals.HasLocalRedirect)),
            GetPoints(NetworkInterferenceReasonKind.SystemProxy, NetworkInterferenceReasonKind.GitHubThroughProxy)));

        rows.Add(new(Lang.DiagnosticTool_NetCheck_GitHub, string.Join("\n", report.GitHubHosts.Select(x => $"{(x.Value ? "✓" : "✗")} {x.Key}")),
            GetPoints(NetworkInterferenceReasonKind.GitHubUnreachable)));

        string dns = signals.GitHubDns switch
        {
            DnsCheckResult.Genuine => Lang.DiagnosticTool_NetCheck_DnsGenuine,
            DnsCheckResult.Tampered => Lang.DiagnosticTool_NetCheck_DnsTampered,
            _ => Lang.DiagnosticTool_NetCheck_DnsUnknown,
        };
        rows.Add(new(Lang.DiagnosticTool_NetCheck_Dns, dns, GetPoints(NetworkInterferenceReasonKind.GitHubDnsTampered)));

        rows.Add(new(Lang.DiagnosticTool_NetCheck_Score,
            string.Format(Lang.DiagnosticTool_NetCheck_ScoreFormat, NetworkInterferenceDetector.SuggestScore, NetworkInterferenceDetector.SwitchScore),
            $"= {report.Score}"));

        string tests = report.Outcome is NetworkInterferenceOutcome.ScoreTooLow ? Lang.DiagnosticTool_NetCheck_NotTested
            : report.ProviderTests.Count == 0 ? Lang.DiagnosticTool_NetCheck_NoProvider
            : string.Join("\n", report.ProviderTests.Select(x => $"{(x.Works ? "✓" : "✗")} {DiagnosticService.GetDohProviderDisplayName(x.Provider)}"));
        rows.Add(new(Lang.DiagnosticTool_NetCheck_DohTest, tests));
        return rows;


        string GetPoints(params NetworkInterferenceReasonKind[] kinds)
        {
            return report.Reasons.Where(x => kinds.Contains(x.Kind)).Sum(x => x.Points).ToString("+0;-0;0");
        }
    }


    /// <summary>What the result calls for. Whether the user sees it also depends on <see cref="GetStatus"/>.</summary>
    public string GetConclusion()
    {
        return Report?.Outcome switch
        {
            null => Lang.DiagnosticTool_NetCheck_NotRun,
            NetworkInterferenceOutcome.ScoreTooLow => string.Format(Lang.DiagnosticTool_NetCheck_LowFormat, NetworkInterferenceDetector.SuggestScore),
            NetworkInterferenceOutcome.DohNotUsable => Lang.DiagnosticTool_NetCheck_DohNotUsable,
            NetworkInterferenceOutcome.Offline => Lang.DiagnosticTool_NetCheck_Offline,
            NetworkInterferenceOutcome.Suggest => Lang.DiagnosticTool_NetCheck_Suggest,
            NetworkInterferenceOutcome.Switch => Lang.DiagnosticTool_NetCheck_Switch,
            _ => Lang.DiagnosticTool_NetCheck_Unresolved,
        };
    }


    /// <summary>Whether the check runs by itself, and which messages stay away.</summary>
    private string GetStatus()
    {
        string status = !IsEnabled ? Lang.DiagnosticTool_NetCheck_StatusOff
            : IsDohEnabled ? Lang.DiagnosticTool_NetCheck_StatusDoh
            : PausedUntil is { } paused ? string.Format(Lang.DiagnosticTool_NetCheck_StatusPausedFormat, $"{paused:yyyy-MM-dd HH:mm}")
            : Lang.DiagnosticTool_NetCheck_StatusOn;
        if (WasSuggested)
        {
            status += "\n" + Lang.DiagnosticTool_NetCheck_StatusSuggested;
        }
        if (WarningPausedUntil is { } warningPaused)
        {
            status += "\n" + string.Format(Lang.DiagnosticTool_NetCheck_StatusWarningPausedFormat, $"{warningPaused:yyyy-MM-dd HH:mm}");
        }
        return status;
    }


    private static string OrUnknown(string? value) => string.IsNullOrWhiteSpace(value) ? Lang.DiagnosticTool_NetCheck_Unknown : value;

    private static string YesNo(bool value) => value ? Lang.DiagnosticTool_NetCheck_Yes : Lang.DiagnosticTool_NetCheck_No;
}
