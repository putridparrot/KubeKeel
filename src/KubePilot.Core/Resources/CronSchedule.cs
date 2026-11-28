using System.Globalization;

namespace KubePilot.Resources;

/// <summary>
/// A CronJob schedule (standard 5-field cron, as Kubernetes uses): parses it, describes it in words
/// ("Runs every Monday at 8:00 AM") and works out the next run times.
/// </summary>
public sealed class CronSchedule
{
    private static readonly string[] DayNames = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];
    private static readonly string[] MonthNames = ["", "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];

    private static readonly Dictionary<string, string> Macros = new(StringComparer.OrdinalIgnoreCase)
    {
        ["@yearly"] = "0 0 1 1 *", ["@annually"] = "0 0 1 1 *", ["@monthly"] = "0 0 1 * *",
        ["@weekly"] = "0 0 * * 0", ["@daily"] = "0 0 * * *", ["@midnight"] = "0 0 * * *", ["@hourly"] = "0 * * * *"
    };

    private readonly Field _minute, _hour, _dayOfMonth, _month, _dayOfWeek;

    private CronSchedule(string expression, Field minute, Field hour, Field dayOfMonth, Field month, Field dayOfWeek)
    {
        Expression = expression;
        (_minute, _hour, _dayOfMonth, _month, _dayOfWeek) = (minute, hour, dayOfMonth, month, dayOfWeek);
    }

    public string Expression { get; }

    /// <summary>Parses a schedule; null when it isn't one this understands (the UI then shows only the expression).</summary>
    public static CronSchedule? TryParse(string? expression)
    {
        var text = expression?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        // a CRON_TZ= / TZ= prefix (the timeZone field is the supported way, but older specs use this)
        if (text.StartsWith("CRON_TZ=", StringComparison.Ordinal) || text.StartsWith("TZ=", StringComparison.Ordinal))
        {
            var space = text.IndexOf(' ');
            text = space < 0 ? "" : text[(space + 1)..].Trim();
        }

        if (Macros.TryGetValue(text, out var expanded))
        {
            text = expanded;
        }

        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 5)
        {
            return null;
        }

        var minute = Field.Parse(parts[0], 0, 59, null);
        var hour = Field.Parse(parts[1], 0, 23, null);
        var dayOfMonth = Field.Parse(parts[2], 1, 31, null);
        var month = Field.Parse(parts[3], 1, 12, ["JAN", "FEB", "MAR", "APR", "MAY", "JUN", "JUL", "AUG", "SEP", "OCT", "NOV", "DEC"], namesFrom: 1);
        var dayOfWeek = Field.Parse(parts[4], 0, 7, ["SUN", "MON", "TUE", "WED", "THU", "FRI", "SAT"], namesFrom: 0);

        if (minute is null || hour is null || dayOfMonth is null || month is null || dayOfWeek is null)
        {
            return null;
        }

        // 7 is also Sunday
        if (dayOfWeek.Values.Remove(7))
        {
            dayOfWeek.Values.Add(0);
        }

        return new CronSchedule(expression!.Trim(), minute, hour, dayOfMonth, month, dayOfWeek);
    }

    // ---------- in words ----------

    /// <summary>e.g. "Runs every Monday at 8:00 AM", "Runs every 15 minutes", "Runs on day 1 of every month at 12:00 AM".</summary>
    public string Describe()
    {
        var days = DayPhrase();
        var months = _month.IsAll ? "" : $" in {Join(_month.Values.Select(m => MonthNames[m]), RunOf(_month, m => MonthNames[m]))}";

        // specific times of day: "every Monday at 8:00 AM"
        if (_minute.Values.Count == 1 && _hour.Values.Count <= 4 && !_hour.IsAll && _hour.Step is null)
        {
            var times = _hour.Values.Select(h => Time(h, _minute.Values.Min));
            return $"Runs {days ?? "every day"}{months} at {Join(times)}";
        }

        string frequency;
        if (_minute.IsAll && _hour.IsAll)
        {
            frequency = "every minute";
        }
        else if (_minute.Step is { } step && _minute.Values.Min == 0 && _hour.IsAll)
        {
            frequency = $"every {step} minutes";
        }
        else if (_minute.Values.Count == 1 && _hour.IsAll)
        {
            frequency = _minute.Values.Min == 0 ? "every hour, on the hour" : $"every hour at {_minute.Values.Min} minutes past";
        }
        else if (_minute.Values.Count == 1 && _hour.Step is { } hourStep && _hour.Values.Min == 0)
        {
            frequency = $"every {hourStep} hours at {(_minute.Values.Min == 0 ? "the hour" : $"{_minute.Values.Min} minutes past")}";
        }
        else if (_hour.IsRange || _hour.Step is not null)
        {
            var minutes = _minute.IsAll ? "every minute" : _minute.Step is { } s ? $"every {s} minutes" : $"at minute {Join(_minute.Values.Select(m => m.ToString(CultureInfo.InvariantCulture)))}";
            frequency = $"{minutes}, from {Time(_hour.Values.Min, 0)} to {Time(_hour.Values.Max, 59)}";
        }
        else
        {
            frequency = $"at minute {Join(_minute.Values.Select(m => m.ToString(CultureInfo.InvariantCulture)))} of hour {Join(_hour.Values.Select(h => h.ToString(CultureInfo.InvariantCulture)))}";
        }

        return $"Runs {frequency}{(days is null ? "" : $", {days}")}{months}";
    }

    // "every Monday", "every Monday to Friday", "on day 1 of every month", "on day 1 of every month and every Monday"
    private string? DayPhrase()
    {
        string? weekdays = _dayOfWeek.IsAll ? null : $"every {Join(_dayOfWeek.Values.Select(d => DayNames[d]), RunOf(_dayOfWeek, d => DayNames[d]))}";
        string? monthDays = _dayOfMonth.IsAll ? null : $"on day {Join(_dayOfMonth.Values.Select(d => d.ToString(CultureInfo.InvariantCulture)), RunOf(_dayOfMonth, d => d.ToString(CultureInfo.InvariantCulture)))} of every month";
        return (weekdays, monthDays) switch
        {
            (null, null) => null,
            (not null, null) => weekdays,
            (null, not null) => monthDays,
            _ => $"{monthDays} and {weekdays}" // cron: either matches
        };
    }

    private static string? RunOf(Field field, Func<int, string> name) =>
        field.Values.Count > 2 && field.Values.Max - field.Values.Min + 1 == field.Values.Count && field.Step is null
            ? $"{name(field.Values.Min)} to {name(field.Values.Max)}"
            : null;

    private static string Join(IEnumerable<string> items, string? asRange = null)
    {
        if (asRange is not null)
        {
            return asRange;
        }

        var list = items.ToList();
        return list.Count switch
        {
            0 => "",
            1 => list[0],
            _ => $"{string.Join(", ", list.Take(list.Count - 1))} and {list[^1]}"
        };
    }

    private static string Time(int hour, int minute) =>
        new DateTime(2000, 1, 1, hour, minute, 0).ToString("h:mm tt", CultureInfo.InvariantCulture);

    // ---------- when ----------

    /// <summary>The next <paramref name="count"/> run times after <paramref name="after"/>, in <paramref name="zone"/>.</summary>
    public IReadOnlyList<DateTimeOffset> NextRuns(DateTimeOffset after, TimeZoneInfo zone, int count = 3)
    {
        var runs = new List<DateTimeOffset>();
        var local = TimeZoneInfo.ConvertTime(after, zone).DateTime;
        var t = new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0).AddMinutes(1);
        var limit = t.AddYears(5); // a schedule like Feb 30th never runs

        while (runs.Count < count && t < limit)
        {
            if (!_month.Values.Contains(t.Month))
            {
                t = new DateTime(t.Year, t.Month, 1).AddMonths(1);
                continue;
            }

            if (!DayMatches(t))
            {
                t = t.Date.AddDays(1);
                continue;
            }

            if (!_hour.Values.Contains(t.Hour))
            {
                t = t.Date.AddHours(t.Hour + 1);
                continue;
            }

            if (_minute.Values.Contains(t.Minute) && !zone.IsInvalidTime(t))
            {
                runs.Add(new DateTimeOffset(t, zone.GetUtcOffset(t)));
            }

            t = t.AddMinutes(1);
        }

        return runs;
    }

    private bool DayMatches(DateTime t)
    {
        var dom = _dayOfMonth.Values.Contains(t.Day);
        var dow = _dayOfWeek.Values.Contains((int)t.DayOfWeek);
        // cron: when both are restricted either may match; otherwise the restricted one decides
        return _dayOfMonth.IsAll || _dayOfWeek.IsAll ? dom && dow : dom || dow;
    }

    /// <summary>The CronJob's time zone (spec.timeZone), else UTC, which is what the controller uses by default.</summary>
    public static TimeZoneInfo ZoneOf(KubeObject cronJob)
    {
        if (cronJob.GetString("spec", "timeZone") is { Length: > 0 } id)
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                // unknown here: fall back to UTC
            }
        }

        return TimeZoneInfo.Utc;
    }

    private sealed class Field
    {
        public required SortedSet<int> Values { get; init; }
        public bool IsAll { get; init; }

        /// <summary>The step of a "*/n" or "a-b/n" field.</summary>
        public int? Step { get; init; }

        /// <summary>A plain "a-b" range.</summary>
        public bool IsRange { get; init; }

        public static Field? Parse(string text, int min, int max, string[]? names, int namesFrom = 0)
        {
            var values = new SortedSet<int>();
            int? step = null;
            var isRange = false;
            var parts = text.Split(',');

            foreach (var part in parts)
            {
                var rangeAndStep = part.Split('/');
                if (rangeAndStep.Length > 2)
                {
                    return null;
                }

                int from, to;
                if (rangeAndStep[0] is "*" or "?")
                {
                    (from, to) = (min, max);
                }
                else if (rangeAndStep[0].Split('-') is [var a, var b])
                {
                    if (Value(a, names, namesFrom) is not { } x || Value(b, names, namesFrom) is not { } y)
                    {
                        return null;
                    }

                    (from, to) = (x, y);
                    isRange = parts.Length == 1 && rangeAndStep.Length == 1;
                }
                else if (Value(rangeAndStep[0], names, namesFrom) is { } single)
                {
                    // "5/15" means from 5, every 15
                    (from, to) = rangeAndStep.Length == 2 ? (single, max) : (single, single);
                }
                else
                {
                    return null;
                }

                var by = 1;
                if (rangeAndStep.Length == 2)
                {
                    if (!int.TryParse(rangeAndStep[1], out by) || by <= 0)
                    {
                        return null;
                    }

                    if (parts.Length == 1)
                    {
                        step = by;
                    }
                }

                if (from < min || to > max || from > to)
                {
                    return null;
                }

                for (var v = from; v <= to; v += by)
                {
                    values.Add(v);
                }
            }

            return new Field
            {
                Values = values,
                IsAll = text is "*" or "?",
                Step = step,
                IsRange = isRange
            };
        }

        private static int? Value(string text, string[]? names, int namesFrom)
        {
            if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            {
                return number;
            }

            var index = names is null ? -1 : Array.FindIndex(names, n => n.Equals(text, StringComparison.OrdinalIgnoreCase));
            return index < 0 ? null : index + namesFrom;
        }
    }
}
