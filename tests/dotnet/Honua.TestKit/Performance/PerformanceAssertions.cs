// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;

namespace Honua.TestKit.Performance;

public static class PerformanceAssertions
{
    public static async Task<T> ShouldCompleteWithin<T>(
        this Task<T> operation,
        TimeSpan timeLimit,
        string? because = null)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = await operation;
        stopwatch.Stop();

        stopwatch.Elapsed.Should().BeLessOrEqualTo(timeLimit, because);
        return result;
    }

    public static async Task<(T Result, TimeSpan Duration)> MeasureAsync<T>(Func<Task<T>> operation)
    {
        var stopwatch = Stopwatch.StartNew();
        var result = await operation();
        stopwatch.Stop();
        return (result, stopwatch.Elapsed);
    }

    public static class Thresholds
    {
        public static readonly TimeSpan MetadataQuery = TimeSpan.FromMilliseconds(100);

        public static readonly TimeSpan SmallFeatureQuery = TimeSpan.FromMilliseconds(500);

        public static readonly TimeSpan MediumFeatureQuery = TimeSpan.FromSeconds(2);

        public static readonly TimeSpan LargeSpatialQuery = TimeSpan.FromSeconds(5);

        public static readonly TimeSpan ComplexFilter = TimeSpan.FromSeconds(1);

        public static readonly TimeSpan DatabaseConnection = TimeSpan.FromSeconds(1);

        public static readonly TimeSpan TileGeneration = TimeSpan.FromSeconds(3);
    }

    public static Task<PerformanceResult> BenchmarkAsync<T>(
        Func<Task<T>> operation,
        int iterations = 10,
        string? operationName = null) =>
        BenchmarkAsync(operation, new BenchmarkOptions(iterations, operationName));

    public static async Task<PerformanceResult> BenchmarkAsync<T>(
        Func<Task<T>> operation,
        BenchmarkOptions options)
    {
        await RunWarmupAsync(operation, options.WarmupIterations).ConfigureAwait(false);

        var durations = new List<TimeSpan>();
        var errors = new List<Exception>();

        for (int i = 0; i < options.Iterations; i++)
        {
            await MeasureIterationAsync(operation, durations, errors).ConfigureAwait(false);
            await Task.Delay(10).ConfigureAwait(false);
        }

        return new PerformanceResult
        {
            OperationName = options.OperationName ?? "Unknown",
            Iterations = options.Iterations,
            SuccessCount = durations.Count,
            ErrorCount = errors.Count,
            Durations = durations,
            Errors = errors
        };
    }

    private static async Task RunWarmupAsync<T>(Func<Task<T>> operation, int warmupIterations)
    {
        for (int i = 0; i < warmupIterations; i++)
        {
            try
            {
                var result = await operation().ConfigureAwait(false);
                await DisposeAndValidateResultAsync(result).ConfigureAwait(false);
            }
            catch (Exception caughtException) when (caughtException is not OutOfMemoryException)
            {
                // Warmup failures are ignored here and surfaced by measured iterations.
            }
        }
    }

    private static async Task MeasureIterationAsync<T>(
        Func<Task<T>> operation,
        List<TimeSpan> durations,
        List<Exception> errors)
    {
        try
        {
            var (result, duration) = await MeasureAsync(operation).ConfigureAwait(false);
            await DisposeAndValidateResultAsync(result).ConfigureAwait(false);
            durations.Add(duration);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            errors.Add(ex);
        }
    }

    private static async Task DisposeAndValidateResultAsync<T>(T result)
    {
        if (result is not HttpResponseMessage response)
        {
            return;
        }

        using (response)
        {
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (ContainsProtocolErrorEnvelope(body))
            {
                throw new InvalidOperationException($"HTTP 200 response contained a protocol error envelope: {body}");
            }
        }
    }

    private static bool ContainsProtocolErrorEnvelope(string body)
    {
        var trimmed = body.AsSpan().TrimStart();
        if (trimmed.IsEmpty || trimmed[0] != '{')
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var errorElement)
                && errorElement.ValueKind != JsonValueKind.Null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static void ShouldMeetCriteria(
        this PerformanceResult result,
        TimeSpan maxAverageTime,
        TimeSpan? maxP95Time = null,
        double minSuccessRate = 0.95)
    {
        result.SuccessRate.Should().BeGreaterOrEqualTo(minSuccessRate,
            $"operation '{result.OperationName}' should have at least {minSuccessRate:P0} success rate");

        if (result.Durations.Count > 0)
        {
            result.AverageTime.Should().BeLessOrEqualTo(maxAverageTime,
                $"operation '{result.OperationName}' average time should be under {maxAverageTime.TotalMilliseconds}ms");

            if (maxP95Time.HasValue && result.Durations.Count >= 20)
            {
                result.P95Time.Should().BeLessOrEqualTo(maxP95Time.Value,
                    $"operation '{result.OperationName}' P95 time should be under {maxP95Time.Value.TotalMilliseconds}ms");
            }
        }
    }
}

public sealed record BenchmarkOptions(int Iterations = 10, string? OperationName = null, int WarmupIterations = 3);

public class PerformanceResult
{
    public string OperationName { get; init; } = "";
    public int Iterations { get; init; }
    public int SuccessCount { get; init; }
    public int ErrorCount { get; init; }
    public List<TimeSpan> Durations { get; init; } = new();
    public List<Exception> Errors { get; init; } = new();

    public double SuccessRate => Iterations > 0 ? (double)SuccessCount / Iterations : 0;

    public TimeSpan AverageTime => Durations.Count > 0
        ? TimeSpan.FromMilliseconds(Durations.Average(d => d.TotalMilliseconds))
        : TimeSpan.Zero;

    public TimeSpan MinTime => Durations.Count > 0 ? Durations.Min() : TimeSpan.Zero;
    public TimeSpan MaxTime => Durations.Count > 0 ? Durations.Max() : TimeSpan.Zero;

    public TimeSpan P95Time
    {
        get
        {
            if (Durations.Count == 0)
            {
                return TimeSpan.Zero;
            }

            var sorted = Durations.OrderBy(d => d).ToList();
            var index = (int)Math.Ceiling(sorted.Count * 0.95) - 1;
            return sorted[Math.Max(0, Math.Min(index, sorted.Count - 1))];
        }
    }

    public TimeSpan P99Time
    {
        get
        {
            if (Durations.Count == 0)
            {
                return TimeSpan.Zero;
            }

            var sorted = Durations.OrderBy(d => d).ToList();
            var index = (int)Math.Ceiling(sorted.Count * 0.99) - 1;
            return sorted[Math.Max(0, Math.Min(index, sorted.Count - 1))];
        }
    }

    public override string ToString()
    {
        return $"Performance Result for '{OperationName}': " +
               $"Success Rate: {SuccessRate:P1}, " +
               $"Average: {AverageTime.TotalMilliseconds:F1}ms, " +
               $"P95: {P95Time.TotalMilliseconds:F1}ms, " +
               $"Min: {MinTime.TotalMilliseconds:F1}ms, " +
               $"Max: {MaxTime.TotalMilliseconds:F1}ms";
    }
}
