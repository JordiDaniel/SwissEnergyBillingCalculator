using System.Globalization;
using System.Text;
using Microsoft.VisualBasic.FileIO;
using ZevEbixWeb.Models;

namespace ZevEbixWeb.Services;

public sealed class PvGenerationService(
    AppStateStore store,
    HomeAssistantEntityService homeAssistant,
    ILogger<PvGenerationService> logger) : BackgroundService
{
    public const string FilePrefix = "vzev-pv-generation-";
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    private static readonly TimeZoneInfo SwissTime = TimeZoneInfo.FindSystemTimeZoneById("Europe/Zurich");
    private readonly string _directory = Environment.GetEnvironmentVariable("JORDI_VZEV_PV_DIRECTORY") ?? "/share/vzev-pv-generation";
    private readonly SemaphoreSlim _fileGate = new(1, 1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            var next = new DateTimeOffset((now.Ticks / Interval.Ticks + 1) * Interval.Ticks, TimeSpan.Zero);
            await Task.Delay(next - now, stoppingToken);
            try
            {
                await RecordAsync(next, stoppingToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogError(ex, "PV generation readings could not be saved to {Directory}", _directory);
            }
        }
    }

    private async Task RecordAsync(DateTimeOffset timestamp, CancellationToken cancellationToken)
    {
        var mappings = store.Config.PropertyMappings
            .Where(x => !string.IsNullOrWhiteSpace(x.PropertyName) && !string.IsNullOrWhiteSpace(x.TotalProductionEntityId))
            .Select(x => (Property: x.PropertyName.Trim(), Entity: x.TotalProductionEntityId.Trim()))
            .ToArray();
        foreach (var mapping in mappings)
        {
            var state = await homeAssistant.GetEntityStateAsync(mapping.Entity, cancellationToken);
            if (state is null)
            {
                continue;
            }

            if (!decimal.TryParse(state.State, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value < 0)
            {
                logger.LogWarning("Invalid cumulative PV generation value for {Entity}: {Value}", mapping.Entity, state.State);
                continue;
            }

            var unit = state.UnitOfMeasurement?.Trim();
            if (string.Equals(unit, "Wh", StringComparison.OrdinalIgnoreCase))
            {
                value /= 1000m;
            }
            else if (!string.Equals(unit, "kWh", StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("Unsupported cumulative PV generation unit for {Entity}: {Unit}; expected Wh or kWh", mapping.Entity, unit);
                continue;
            }

            await _fileGate.WaitAsync(cancellationToken);
            try
            {
                Directory.CreateDirectory(_directory);
                var local = TimeZoneInfo.ConvertTime(timestamp, SwissTime);
                var path = Path.Combine(_directory, FilePrefix + local.ToString("yyyy-MM", CultureInfo.InvariantCulture) + ".csv");
                var newFile = !File.Exists(path) || new FileInfo(path).Length == 0;
                await using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                if (newFile)
                {
                    await writer.WriteLineAsync("timestamp_utc,property,entity,total_kwh".AsMemory(), cancellationToken);
                }
                var line = $"{timestamp:O},{Quote(mapping.Property)},{Quote(mapping.Entity)},{value.ToString(CultureInfo.InvariantCulture)}";
                await writer.WriteLineAsync(line.AsMemory(), cancellationToken);
            }
            finally
            {
                _fileGate.Release();
            }
        }
    }

    public async Task<Dictionary<DateTime, decimal>> GetProductionAsync(
        string property, string entity, DateOnly from, DateOnly to, ConsumptionGrouping grouping, CancellationToken cancellationToken)
    {
        var readings = new List<(DateTimeOffset Timestamp, decimal Value)>();
        await _fileGate.WaitAsync(cancellationToken);
        try
        {
            if (!Directory.Exists(_directory))
            {
                return [];
            }

            var month = new DateOnly(from.Year, from.Month, 1).AddMonths(-1);
            var endMonth = new DateOnly(to.Year, to.Month, 1).AddMonths(1);
            while (month <= endMonth)
            {
                var path = Path.Combine(_directory, FilePrefix + month.ToString("yyyy-MM", CultureInfo.InvariantCulture) + ".csv");
                if (File.Exists(path))
                {
                    using var parser = new TextFieldParser(path, Encoding.UTF8) { TextFieldType = FieldType.Delimited, HasFieldsEnclosedInQuotes = true };
                    parser.SetDelimiters(",");
                    var header = parser.ReadFields();
                    if (header is null || string.Join(',', header) != "timestamp_utc,property,entity,total_kwh")
                    {
                        throw new InvalidDataException($"Invalid PV generation CSV header: {path}");
                    }
                    while (!parser.EndOfData)
                    {
                        var fields = parser.ReadFields();
                        if (fields is null || fields.Length != 4
                            || !DateTimeOffset.TryParseExact(fields[0], "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp)
                            || !decimal.TryParse(fields[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                        {
                            throw new InvalidDataException($"Invalid PV generation CSV row in {path} at line {parser.LineNumber}.");
                        }
                        if (string.Equals(fields[1], property, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(fields[2], entity, StringComparison.OrdinalIgnoreCase))
                        {
                            readings.Add((timestamp, value));
                        }
                    }
                }
                month = month.AddMonths(1);
            }
        }
        finally
        {
            _fileGate.Release();
        }

        var result = new Dictionary<DateTime, decimal>();
        var ordered = readings.OrderBy(x => x.Timestamp).ToList();
        for (var i = 1; i < ordered.Count; i++)
        {
            var previous = ordered[i - 1];
            var current = ordered[i];
            if (current.Timestamp - previous.Timestamp != Interval || current.Value < previous.Value)
            {
                continue;
            }
            var local = TimeZoneInfo.ConvertTime(previous.Timestamp, SwissTime).DateTime;
            var date = DateOnly.FromDateTime(local);
            if (date < from || date > to)
            {
                continue;
            }
            var bucket = Bucket(local, grouping);
            result[bucket] = result.GetValueOrDefault(bucket) + current.Value - previous.Value;
        }
        return result;
    }

    public static DateTime Bucket(DateTime value, ConsumptionGrouping grouping) => grouping switch
    {
        ConsumptionGrouping.Hour => new DateTime(value.Year, value.Month, value.Day, value.Hour, 0, 0),
        ConsumptionGrouping.Day => value.Date,
        ConsumptionGrouping.Month => new DateTime(value.Year, value.Month, 1),
        ConsumptionGrouping.Year => new DateTime(value.Year, 1, 1),
        _ => throw new ArgumentOutOfRangeException(nameof(grouping))
    };

    public static string Label(DateTime value, ConsumptionGrouping grouping) => grouping switch
    {
        ConsumptionGrouping.Hour => value.ToString("HH:00", CultureInfo.InvariantCulture),
        ConsumptionGrouping.Day => value.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture),
        ConsumptionGrouping.Month => value.ToString("MMM yyyy", CultureInfo.InvariantCulture),
        ConsumptionGrouping.Year => value.ToString("yyyy", CultureInfo.InvariantCulture),
        _ => throw new ArgumentOutOfRangeException(nameof(grouping))
    };

    private static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
}
