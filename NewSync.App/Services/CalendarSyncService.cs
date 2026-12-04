using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Net.Http;
using Ical.Net;
using Ical.Net.CalendarComponents;
using NewSync.App.Models;

namespace NewSync.App.Services;

public sealed class CalendarSyncService
{
    private readonly HttpClient _httpClient;
    private readonly LoggingService _logger;

    public CalendarSyncService(LoggingService logger)
    {
        _logger = logger;
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("NewSync/1.0");
    }

    public async Task<IReadOnlyList<TickerEvent>> LoadCachedEventsAsync(CancellationToken ct = default)
    {
        try
        {
            if (!File.Exists(AppPaths.SelectedEventsPath))
            {
                return [];
            }

            var json = await File.ReadAllTextAsync(AppPaths.SelectedEventsPath, ct);
            var events = JsonSerializer.Deserialize<List<TickerEvent>>(json) ?? [];
            return events.OrderBy(e => e.StartLocal).ToList();
        }
        catch (Exception ex)
        {
            _logger.Error("Failed to load cached events.", ex);
            return [];
        }
    }

    public async Task<IReadOnlyList<TickerEvent>> RefreshAsync(CalendarConfig config, string machineName, CancellationToken ct = default)
    {
        AppPaths.EnsureDirectories();
        var selectedCalendars = StationMatcher.GetMatches(config, machineName);
        var allEvents = new List<TickerEvent>();

        for (var i = 0; i < selectedCalendars.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var calendar = selectedCalendars[i];

            if (string.IsNullOrWhiteSpace(calendar.Url))
            {
                continue;
            }

            try
            {
                var ical = await _httpClient.GetStringAsync(calendar.Url, ct);
                var rawPath = Path.Combine(AppPaths.LocalDataDir, $"raw_{i}.ical");
                await File.WriteAllTextAsync(rawPath, ical, ct);

                var parsed = ParseIcal(ical, calendar.Name, calendar.DaysOut);
                allEvents.AddRange(parsed);
            }
            catch (Exception ex)
            {
                _logger.Error($"Failed to sync calendar '{calendar.Name}'.", ex);
            }
        }

        var ordered = allEvents
            .OrderBy(e => e.StartLocal)
            .ThenBy(e => e.CalendarName)
            .ToList();

        await WriteDisplayFilesAsync(ordered, ct);
        _logger.Info($"Calendar refresh complete. Events: {ordered.Count}.");
        return ordered;
    }

    private async Task WriteDisplayFilesAsync(List<TickerEvent> events, CancellationToken ct)
    {
        var text = BuildDisplayText(events);
        await File.WriteAllTextAsync(AppPaths.DisplayTodayPath, text, ct);

        var json = JsonSerializer.Serialize(events, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        });
        await File.WriteAllTextAsync(AppPaths.SelectedEventsPath, json, ct);
    }

    private static string BuildDisplayText(IEnumerable<TickerEvent> events)
    {
        var sb = new StringBuilder();
        foreach (var e in events)
        {
            sb.AppendLine($"[{e.CalendarName}] {e.StartLocal:h:mm tt}-{e.EndLocal:h:mm tt} {e.Summary}");
            if (!string.IsNullOrWhiteSpace(e.Description))
            {
                sb.AppendLine($"  {e.Description}");
            }
        }

        return sb.ToString();
    }

    private static List<TickerEvent> ParseIcal(string content, string calendarName, int daysOut)
    {
        var results = new List<TickerEvent>();
        var today = DateTime.Now.Date;
        var max = today.AddDays(Math.Max(daysOut, 0));

        var calendar = Calendar.Load(content);
        var fromDate = DateTime.SpecifyKind(today, DateTimeKind.Unspecified);
        var from = new Ical.Net.DataTypes.CalDateTime(fromDate);

        foreach (var source in calendar.Events)
        {
            var guard = 0;
            foreach (var occurrence in source.GetOccurrences(from, null))
            {
                guard++;
                if (guard > 10000)
                {
                    break;
                }

                var startLocal = ToLocalDateTime(occurrence.Period.StartTime);
                if (startLocal.Date > max)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(source.Status) &&
                    !source.Status.Equals("CONFIRMED", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (startLocal.Date < today)
                {
                    continue;
                }

                var endLocal = occurrence.Period.EndTime is null
                    ? startLocal
                    : ToLocalDateTime(occurrence.Period.EndTime);

                results.Add(new TickerEvent
                {
                    CalendarName = calendarName,
                    StartLocal = startLocal,
                    EndLocal = endLocal,
                    Summary = string.IsNullOrWhiteSpace(source.Summary) ? "(No Title)" : source.Summary,
                    Description = StripHtml(UnescapeIcal(source.Description ?? string.Empty))
                });
            }
        }

        return results;
    }

    private static DateTime ToLocalDateTime(Ical.Net.DataTypes.CalDateTime value)
    {
        if (value.IsUtc)
        {
            return DateTime.SpecifyKind(value.AsUtc, DateTimeKind.Utc).ToLocalTime();
        }

        try
        {
            return value.ToTimeZone(TimeZoneInfo.Local.Id).Value;
        }
        catch
        {
            return value.Value;
        }
    }

    // Unescape iCal backslash sequences before HTML processing.
    private static string UnescapeIcal(string value)
    {
        return value
            .Replace("\\n", Environment.NewLine)
            .Replace("\\N", Environment.NewLine)
            .Replace("\\,", ",")
            .Replace("\\;", ";")
            .Replace("\\\\", "\\");
    }

    // Strip HTML tags and decode HTML entities so descriptions display as plain text.
    private static string StripHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return html;
        }

        var text = WebUtility.HtmlDecode(html);

        // Preserve paragraph breaks and list structure when stripping markup.
        text = Regex.Replace(text, @"<\s*br\s*/?\s*>", Environment.NewLine, RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<\s*(p|div|li|h\d)[^>]*>", string.Empty, RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"</\s*(p|div|li|h\d)\s*>", Environment.NewLine, RegexOptions.IgnoreCase);

        // Strip any remaining tags after block separators have been normalized.
        text = Regex.Replace(text, @"<[^>]+>", string.Empty);

        // Keep actual line breaks, but trim stray spaces around them.
        text = text.Replace("\r", string.Empty);
        text = Regex.Replace(text, @"[ \t]+\n", "\n");
        text = Regex.Replace(text, @"\n[ \t]+", "\n");
        text = Regex.Replace(text, @"\n{2,}", "\n");

        return text.Trim();
    }

    }
