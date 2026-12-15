using System.Globalization;
using System.Text.RegularExpressions;

namespace ZevEbixWeb.Services;

public sealed class MonthlyFileCleanupService(AppStateStore store, ILogger<MonthlyFileCleanupService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MinimumFileAge = TimeSpan.FromMinutes(2);
    private static readonly TimeZoneInfo SwissTime = TimeZoneInfo.FindSystemTimeZoneById("Europe/Zurich");
    private static readonly Regex FileNamePattern = new(
        @"^(?<series>.+)_Einzelmesswerte_(?<kind>monatlich_plausibel|taeglich_unplausibel)_(?<start>\d{2}\.\d{2}\.\d{4})_(?<end>\d{2}\.\d{2}\.\d{4})\.csv$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await store.InitializeAsync(stoppingToken);
                CleanDirectory(store.Config.DataFolderPath, stoppingToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogError(ex, "Die Bereinigung der Verbrauchsdateien ist fehlgeschlagen.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private void CleanDirectory(string directory, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            logger.LogWarning("Der CSV-Dateiordner {Directory} ist für die automatische Bereinigung nicht verfügbar.", directory);
            return;
        }

        var files = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
            .Select(ParseFileName)
            .Where(file => file is not null)
            .Select(file => file!)
            .ToList();
        var monthly = new Dictionary<(string Series, DateTime Month), CsvData>();
        foreach (var file in files.Where(file => file.IsMonthly && file.Start.Day == 1 && file.End == file.Start.AddMonths(1)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var data = ReadStableCsv(file);
                if (data is not null && IsCompleteMonth(file, data))
                {
                    monthly[(file.Series.ToUpperInvariant(), file.Start)] = data;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Monatsdatei {File} konnte nicht geprüft werden.", file.Path);
            }
        }

        foreach (var file in files.Where(file => !file.IsMonthly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var daily = ReadStableCsv(file);
                if (daily is null || daily.Rows.Count == 0) continue;
                var matchingMonths = new Dictionary<DateTime, CsvData>();
                var fullyCovered = true;
                for (var month = new DateTime(file.Start.Year, file.Start.Month, 1); month < file.End; month = month.AddMonths(1))
                {
                    if (!monthly.TryGetValue((file.Series.ToUpperInvariant(), month), out var data))
                    {
                        fullyCovered = false;
                        break;
                    }
                    matchingMonths.Add(month, data);
                }
                if (!fullyCovered) continue;

                if (daily.Rows.Any(row =>
                {
                    var periodStart = row.Key.AddMinutes(-15);
                    var month = new DateTime(periodStart.Year, periodStart.Month, 1);
                    return !matchingMonths.TryGetValue(month, out var data)
                        || !daily.Meters.IsSubsetOf(data.Meters)
                        || !data.Rows.TryGetValue(row.Key, out var coveredCount)
                        || row.Value > coveredCount;
                })) continue;

                if (!IsUnchanged(file.Path, daily)) continue;
                if (matchingMonths.Values.Any(data => !IsUnchanged(data.Path, data))) continue;
                File.Delete(file.Path);
                logger.LogInformation("Ersetzte Tagesdatei gelöscht: {File}", file.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Tagesdatei {File} konnte nicht bereinigt werden.", file.Path);
            }
        }
    }

    private static FileDescription? ParseFileName(string path)
    {
        var match = FileNamePattern.Match(Path.GetFileName(path));
        if (!match.Success
            || !DateTime.TryParseExact(match.Groups["start"].Value, "dd.MM.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            || !DateTime.TryParseExact(match.Groups["end"].Value, "dd.MM.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
            || end <= start || end.Year >= 9999) return null;

        return new FileDescription(path, match.Groups["series"].Value, match.Groups["kind"].Value.Equals("monatlich_plausibel", StringComparison.OrdinalIgnoreCase), start, end);
    }

    private static CsvData? ReadStableCsv(FileDescription file)
    {
        var info = new FileInfo(file.Path);
        if (!info.Exists || DateTime.UtcNow - info.LastWriteTimeUtc < MinimumFileAge) return null;
        var length = info.Length;
        var lastWrite = info.LastWriteTimeUtc;
        var lines = File.ReadAllLines(file.Path);
        var header = lines.Select(line => line.Split(';')).FirstOrDefault(row => row.Length > 1 && row[0].Trim().Equals("Metering-Code", StringComparison.OrdinalIgnoreCase));
        if (header is null) return null;
        var columns = header.Select((value, index) => (Meter: value.Trim(), Index: index))
            .Where(column => column.Index > 0 && column.Meter.Length > 0).ToArray();
        if (columns.Length == 0 || columns.Select(column => column.Meter).Distinct(StringComparer.OrdinalIgnoreCase).Count() != columns.Length) return null;
        var meters = columns.Select(column => column.Meter).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = new Dictionary<DateTime, int>();
        var dataStarted = false;
        foreach (var line in lines)
        {
            var row = line.Split(';');
            var firstColumn = row[0].Trim();
            if (!DateTime.TryParseExact(firstColumn, "dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp))
            {
                if ((dataStarted && !string.IsNullOrWhiteSpace(line)) || (firstColumn.Length > 0 && char.IsDigit(firstColumn[0]))) return null;
                continue;
            }
            dataStarted = true;
            if (timestamp <= file.Start || timestamp > file.End || timestamp.Minute % 15 != 0) return null;
            foreach (var column in columns)
            {
                if (column.Index >= row.Length || !decimal.TryParse(row[column.Index].Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out _)) return null;
            }
            rows[timestamp] = rows.GetValueOrDefault(timestamp) + 1;
        }
        var result = new CsvData(file.Path, length, lastWrite, meters, rows);
        return IsUnchanged(file.Path, result) ? result : null;
    }

    private static bool IsCompleteMonth(FileDescription file, CsvData data)
    {
        for (var timestamp = file.Start.AddMinutes(15); timestamp <= file.End; timestamp = timestamp.AddMinutes(15))
        {
            var requiredCount = SwissTime.IsInvalidTime(timestamp) ? 0 : SwissTime.IsAmbiguousTime(timestamp) ? 2 : 1;
            if (data.Rows.GetValueOrDefault(timestamp) < requiredCount) return false;
        }
        return true;
    }

    private static bool IsUnchanged(string path, CsvData data)
    {
        var info = new FileInfo(path);
        return info.Exists && info.Length == data.Length && info.LastWriteTimeUtc == data.LastWriteUtc;
    }

    private sealed record FileDescription(string Path, string Series, bool IsMonthly, DateTime Start, DateTime End);
    private sealed record CsvData(string Path, long Length, DateTime LastWriteUtc, HashSet<string> Meters, Dictionary<DateTime, int> Rows);
}
