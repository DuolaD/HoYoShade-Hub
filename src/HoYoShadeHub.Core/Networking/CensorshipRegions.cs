namespace HoYoShadeHub.Core.Networking;

/// <summary>How widely a region blocks foreign sites. Decides how much the location signals weigh.</summary>
public enum CensorshipLevel
{
    None = 0,

    /// <summary>Blocks some sites, or only at times.</summary>
    Moderate,

    /// <summary>Blocks broadly and all the time.</summary>
    Severe,
}


/// <summary>
/// Regions with heavy network censorship, and the Windows time zones used there.
/// Only used inside <see cref="NetworkInterferenceDetector"/>: never shown to the user.
/// Built in for now; meant to be replaced by a list from the metadata server later, so keep it plain data.
/// </summary>
public static class CensorshipRegions
{
    /// <param name="Code">ISO 3166-1 alpha-2 code.</param>
    /// <param name="OwnTimeZones">Windows time zones (practically) only used in this region.</param>
    /// <param name="SharedTimeZones">Windows time zones also used in other regions: they need the region setting to tell.</param>
    public sealed record Region(string Code, CensorshipLevel Level, string[] OwnTimeZones, string[] SharedTimeZones);


    public static IReadOnlyList<Region> All { get; } =
    [
        new("BY", CensorshipLevel.Severe, ["Belarus Standard Time"], []),
        // Also Hong Kong and Macao.
        new("CN", CensorshipLevel.Severe, [], ["China Standard Time"]),
        new("IR", CensorshipLevel.Severe, ["Iran Standard Time"], []),
        new("KP", CensorshipLevel.Severe, ["North Korea Standard Time"], []),
        new("MM", CensorshipLevel.Severe, ["Myanmar Standard Time"], []),
        new("RU", CensorshipLevel.Severe,
            [
                "Russian Standard Time", "Kaliningrad Standard Time", "Russia Time Zone 3", "Russia Time Zone 10", "Russia Time Zone 11",
                "Astrakhan Standard Time", "Saratov Standard Time", "Volgograd Standard Time", "Ekaterinburg Standard Time",
                "Omsk Standard Time", "Altai Standard Time", "N. Central Asia Standard Time", "Tomsk Standard Time",
                "North Asia Standard Time", "North Asia East Standard Time", "Transbaikal Standard Time", "Yakutsk Standard Time",
                "Vladivostok Standard Time", "Magadan Standard Time", "Sakhalin Standard Time", "Kamchatka Standard Time",
            ], []),
        new("TM", CensorshipLevel.Severe, [], ["West Asia Standard Time"]),

        new("AE", CensorshipLevel.Moderate, [], ["Arabian Standard Time"]),
        new("AZ", CensorshipLevel.Moderate, ["Azerbaijan Standard Time"], []),
        new("BH", CensorshipLevel.Moderate, [], ["Arab Standard Time"]),
        new("CU", CensorshipLevel.Moderate, ["Cuba Standard Time"], []),
        new("EG", CensorshipLevel.Moderate, ["Egypt Standard Time"], []),
        new("ER", CensorshipLevel.Moderate, [], ["E. Africa Standard Time"]),
        new("ET", CensorshipLevel.Moderate, [], ["E. Africa Standard Time"]),
        new("IQ", CensorshipLevel.Moderate, ["Arabic Standard Time"], []),
        new("KZ", CensorshipLevel.Moderate, ["Qyzylorda Standard Time"], ["Central Asia Standard Time", "West Asia Standard Time"]),
        new("OM", CensorshipLevel.Moderate, [], ["Arabian Standard Time"]),
        new("PK", CensorshipLevel.Moderate, ["Pakistan Standard Time"], []),
        new("SA", CensorshipLevel.Moderate, [], ["Arab Standard Time"]),
        new("SY", CensorshipLevel.Moderate, ["Syria Standard Time"], []),
        new("TJ", CensorshipLevel.Moderate, [], ["West Asia Standard Time"]),
        new("TR", CensorshipLevel.Moderate, ["Turkey Standard Time"], []),
        new("UZ", CensorshipLevel.Moderate, [], ["West Asia Standard Time"]),
        new("VE", CensorshipLevel.Moderate, ["Venezuela Standard Time"], []),
        new("VN", CensorshipLevel.Moderate, [], ["SE Asia Standard Time"]),
        new("YE", CensorshipLevel.Moderate, [], ["Arab Standard Time"]),
    ];


    public static CensorshipLevel GetLevel(string? code)
    {
        return Find(code)?.Level ?? CensorshipLevel.None;
    }


    /// <summary>
    /// The listed region the system settings point to.
    /// </summary>
    /// <param name="windowsTimeZoneId"><see cref="TimeZoneInfo.Id"/> of the local time zone.</param>
    /// <param name="regionCode">The "country or region" of the Windows settings (ISO 3166-1 alpha-2).</param>
    /// <param name="isSharedOnly">
    /// True if the time zone is used in listed regions, but also elsewhere, and the region setting names none of them.
    /// </param>
    /// <returns>The region, or null if there is none or it is ambiguous.</returns>
    public static Region? Locate(string? windowsTimeZoneId, string? regionCode, out bool isSharedOnly)
    {
        isSharedOnly = false;
        if (string.IsNullOrWhiteSpace(windowsTimeZoneId))
        {
            return null;
        }

        if (All.FirstOrDefault(x => Contains(x.OwnTimeZones, windowsTimeZoneId)) is { } own)
        {
            return own;
        }

        var shared = All.Where(x => Contains(x.SharedTimeZones, windowsTimeZoneId)).ToList();
        var match = shared.FirstOrDefault(x => string.Equals(x.Code, regionCode, StringComparison.OrdinalIgnoreCase));
        isSharedOnly = match is null && shared.Count > 0;
        return match;
    }


    private static Region? Find(string? code)
    {
        return All.FirstOrDefault(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase));
    }


    private static bool Contains(string[] timeZones, string id)
    {
        return timeZones.Contains(id, StringComparer.OrdinalIgnoreCase);
    }
}
