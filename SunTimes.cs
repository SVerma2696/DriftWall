namespace DriftWall;

/// <summary>
/// Works out sunrise and sunset from where you are on Earth (latitude and longitude).
/// No internet needed: it is just math about how the Earth goes around the Sun.
/// </summary>
public static class SunTimes
{
    /// <returns>Sunrise and sunset in your local time. Null means the sun stays up (or down) all day.</returns>
    public static (DateTime? Sunrise, DateTime? Sunset) For(DateTime day, double latitude, double longitude)
    {
        double Rad(double d) => d * Math.PI / 180;
        double Deg(double r) => r * 180 / Math.PI;

        // Days since 1 January 2000, at noon.
        double n = Math.Round((day.Date - new DateTime(2000, 1, 1)).TotalDays) + 0.0008;
        double meanNoon = n - longitude / 360;
        double anomaly = (357.5291 + 0.98560028 * meanNoon) % 360;
        double center = 1.9148 * Math.Sin(Rad(anomaly)) + 0.02 * Math.Sin(Rad(2 * anomaly)) + 0.0003 * Math.Sin(Rad(3 * anomaly));
        double sunLongitude = (anomaly + center + 180 + 102.9372) % 360;
        double noon = 2451545.0 + meanNoon + 0.0053 * Math.Sin(Rad(anomaly)) - 0.0069 * Math.Sin(Rad(2 * sunLongitude));
        double tilt = Math.Asin(Math.Sin(Rad(sunLongitude)) * Math.Sin(Rad(23.4397)));
        double cosHour = (Math.Sin(Rad(-0.833)) - Math.Sin(Rad(latitude)) * Math.Sin(tilt)) / (Math.Cos(Rad(latitude)) * Math.Cos(tilt));
        if (cosHour < -1 || cosHour > 1) return (null, null);

        double hour = Deg(Math.Acos(cosHour));
        DateTime FromJulian(double j) => new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc).AddDays(j - 2451545.0).ToLocalTime();
        return (FromJulian(noon - hour / 360), FromJulian(noon + hour / 360));
    }

    /// <summary>True if it is daytime right now.</summary>
    public static bool IsDay(AppSettings s, DateTime now)
    {
        if (s.Latitude is double lat && s.Longitude is double lon)
        {
            var (rise, set) = For(now, lat, lon);
            if (rise is null || set is null)
            {
                // The sun stays up all day in summer near the poles, and stays down in winter.
                bool summer = (lat >= 0) == (now.Month is >= 4 and <= 9);
                return summer;
            }
            return now >= rise && now < set;
        }
        var dayStarts = TimeSpan.TryParse(s.DayStarts, out var d) ? d : new TimeSpan(7, 0, 0);
        var nightStarts = TimeSpan.TryParse(s.NightStarts, out var nt) ? nt : new TimeSpan(19, 0, 0);
        var time = now.TimeOfDay;
        return dayStarts <= nightStarts ? time >= dayStarts && time < nightStarts : time >= dayStarts || time < nightStarts;
    }
}
