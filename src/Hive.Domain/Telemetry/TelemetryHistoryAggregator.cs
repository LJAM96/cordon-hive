namespace Hive.Domain.Telemetry;

public sealed record TelemetryTrendBucket(
    DateTimeOffset BucketStartUtc,
    double? AvgCpuPercent,
    double? MaxCpuPercent,
    double? AvgMemoryUsedPercent,
    double? MaxMemoryUsedPercent,
    double? AvgDiskActivePercent,
    int SampleCount);

/// <summary>
/// Aggregates raw telemetry metric samples into aligned time buckets while preserving null for unknown sensors.
/// </summary>
public static class TelemetryHistoryAggregator
{
    public static IReadOnlyList<TelemetryTrendBucket> AggregateBuckets(
        IReadOnlyList<DeviceMetricSample> samples,
        DateTimeOffset windowStartUtc,
        DateTimeOffset windowEndUtc,
        TimeSpan bucketSize)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (bucketSize <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(bucketSize), "Bucket size must be positive.");
        }

        if (windowEndUtc < windowStartUtc)
        {
            throw new ArgumentOutOfRangeException(nameof(windowEndUtc), "Window end must not precede window start.");
        }

        var bucketTicks = bucketSize.Ticks;
        var grouped = new SortedDictionary<DateTimeOffset, List<DeviceMetricSample>>();

        foreach (var sample in samples)
        {
            if (sample.SampledAtUtc < windowStartUtc || sample.SampledAtUtc > windowEndUtc)
            {
                continue;
            }

            var offsetTicks = sample.SampledAtUtc.Ticks - windowStartUtc.Ticks;
            var bucketIndex = offsetTicks / bucketTicks;
            var bucketStart = new DateTimeOffset(windowStartUtc.Ticks + (bucketIndex * bucketTicks), TimeSpan.Zero);

            if (!grouped.TryGetValue(bucketStart, out var list))
            {
                list = [];
                grouped[bucketStart] = list;
            }

            list.Add(sample);
        }

        var results = new List<TelemetryTrendBucket>(grouped.Count);
        foreach (var (bucketStart, bucketSamples) in grouped)
        {
            var cpuValues = bucketSamples.Where(s => s.CpuPercent.HasValue).Select(s => s.CpuPercent!.Value).ToArray();
            var memValues = bucketSamples.Where(s => s.MemoryUsedPercent.HasValue).Select(s => s.MemoryUsedPercent!.Value).ToArray();
            var diskValues = bucketSamples.Where(s => s.DiskActivePercent.HasValue).Select(s => s.DiskActivePercent!.Value).ToArray();

            results.Add(new TelemetryTrendBucket(
                bucketStart,
                cpuValues.Length > 0 ? Math.Round(cpuValues.Average(), 2, MidpointRounding.AwayFromZero) : null,
                cpuValues.Length > 0 ? Math.Round(cpuValues.Max(), 2, MidpointRounding.AwayFromZero) : null,
                memValues.Length > 0 ? Math.Round(memValues.Average(), 2, MidpointRounding.AwayFromZero) : null,
                memValues.Length > 0 ? Math.Round(memValues.Max(), 2, MidpointRounding.AwayFromZero) : null,
                diskValues.Length > 0 ? Math.Round(diskValues.Average(), 2, MidpointRounding.AwayFromZero) : null,
                bucketSamples.Count));
        }

        return results;
    }
}
