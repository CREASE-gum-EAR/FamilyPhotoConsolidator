using NodaTime;
using NodaTime.TimeZones;

namespace PhotoConsolidator.Core;

/// <summary>
/// Time zones with their full history. Windows only knows a few past daylight saving rules, so an old date could be an hour off.
/// The bundled database knows when each region changed its clocks, back to the start of standard time.
/// The user still picks a zone from the Windows list; it is translated here.
/// </summary>
public static class Zones
{
    static readonly IDateTimeZoneProvider Tzdb = DateTimeZoneProviders.Tzdb;

    /// <summary>The full-history zone for a Windows zone, or null where the database has no match.</summary>
    static DateTimeZone? Of(TimeZoneInfo zone)
    {
        if (zone.Id == TimeZoneInfo.Utc.Id) return DateTimeZone.Utc;
        if (Tzdb.GetZoneOrNull(zone.Id) is { } named) return named;
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana) && Tzdb.GetZoneOrNull(iana) is { } z) return z;
        var map = TzdbDateTimeZoneSource.Default.WindowsMapping.PrimaryMapping;
        return map.TryGetValue(zone.Id, out var id) ? Tzdb.GetZoneOrNull(id) : null;
    }

    static LocalDateTime Local(DateTime t) => LocalDateTime.FromDateTime(DateTime.SpecifyKind(t, DateTimeKind.Unspecified));

    /// <summary>The UTC offset of a clock time in this zone, as it was on that day.
    /// An hour that happens twice counts as standard time, and one that is skipped uses the offset before the change, as Windows does.</summary>
    public static TimeSpan Offset(TimeZoneInfo zone, DateTime local)
    {
        if (Of(zone) is not { } z) return zone.GetUtcOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified));
        var m = z.MapLocal(Local(local));
        return (m.Count switch { 1 => m.Single().Offset, 2 => m.Last().Offset, _ => m.EarlyInterval.WallOffset }).ToTimeSpan();
    }

    /// <summary>The clock time in this zone at a moment in UTC.</summary>
    public static DateTime FromUtc(DateTime utc, TimeZoneInfo zone) =>
        Of(zone) is { } z ? Instant.FromDateTimeUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).InZone(z).LocalDateTime.ToDateTimeUnspecified() : TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);

    /// <summary>The clock time on this PC at a moment in UTC.</summary>
    public static DateTime ToLocal(DateTime utc) => DateTime.SpecifyKind(FromUtc(utc, TimeZoneInfo.Local), DateTimeKind.Local);

    /// <summary>The moment in UTC at which a clock in this zone showed this time.</summary>
    public static DateTime ToUtc(DateTime local, TimeZoneInfo zone) => DateTime.SpecifyKind(DateTime.SpecifyKind(local, DateTimeKind.Unspecified) - Offset(zone, local), DateTimeKind.Utc);

    /// <summary>A clock time that never happened, because the clocks were put forward over it.</summary>
    public static bool IsSkipped(TimeZoneInfo zone, DateTime local) => Of(zone) is { } z ? z.MapLocal(Local(local)).Count == 0 : zone.IsInvalidTime(DateTime.SpecifyKind(local, DateTimeKind.Unspecified));

    /// <summary>The same moment on the clock of another zone.</summary>
    public static DateTime Convert(DateTime local, TimeZoneInfo from, TimeZoneInfo to) => FromUtc(ToUtc(local, from), to);
}
