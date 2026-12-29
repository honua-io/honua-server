// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Honua.Core.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Core.Features.Infrastructure.Monitoring;

public sealed partial class AdaptiveSampler : IDisposable
{
    private readonly AdaptiveSamplingOptions _options;
    private readonly ISystemMetricsCollector _metricsCollector;
    private readonly ILogger<AdaptiveSampler> _logger;
    private readonly SmartSamplingRules? _smartSamplingRules;
    private readonly Timer? _evaluationTimer;

    private double _currentSamplingRate;
    private volatile bool _disposed;

    // ML-based intelligence data structures
    private readonly HistoricalPatternTracker _patternTracker;
    private readonly TemporalPatternAnalyzer _temporalAnalyzer;
    private readonly PredictiveLoadForecaster _loadForecaster;
    private readonly MLSamplingDecisionEngine _mlEngine;
    private readonly ConcurrentDictionary<string, OperationPattern> _operationPatterns;

    internal const int MaxOperationPatterns = 1000;

    public AdaptiveSampler(
        IOptions<AdaptiveSamplingOptions> options,
        ISystemMetricsCollector metricsCollector,
        ILogger<AdaptiveSampler> logger,
        SmartSamplingRules? smartSamplingRules = null)
    {
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _metricsCollector = metricsCollector ?? throw new ArgumentNullException(nameof(metricsCollector));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _smartSamplingRules = smartSamplingRules;

        Volatile.Write(ref _currentSamplingRate, SanitizeRate(_options.BaseSamplingRate, 1.0));

        // Initialize ML-based intelligence components
        _patternTracker = new HistoricalPatternTracker(_logger);
        _temporalAnalyzer = new TemporalPatternAnalyzer();
        _loadForecaster = new PredictiveLoadForecaster();
        _mlEngine = new MLSamplingDecisionEngine(_logger);
        _operationPatterns = new ConcurrentDictionary<string, OperationPattern>();

        // Start evaluation timer if adaptive sampling is enabled
        if (_options.Enabled)
        {
            _evaluationTimer = new Timer(EvaluateAndAdjustSamplingRate, null,
                _options.EvaluationWindow, _options.EvaluationWindow);

            Log.AdaptiveSamplingInitialized(
                _logger,
                _options.BaseSamplingRate,
                _options.MinSamplingRate,
                _options.MaxSamplingRate,
                _options.EvaluationWindow);
        }
        else
        {
            Log.AdaptiveSamplingDisabled(_logger, _options.BaseSamplingRate);
        }
    }

    public bool ShouldSample(string operationName, ActivityKind activityKind = ActivityKind.Internal)
    {
        if (_disposed)
        {
            return false;
        }

        if (!_options.Enabled)
        {
            // Fallback to base sampling rate if adaptive sampling is disabled
            return Random.Shared.NextDouble() < _options.BaseSamplingRate;
        }

        var importance = ClassifyOperation(operationName);

        // Use ML-enhanced sampling decision
        var samplingDecision = _mlEngine.MakeSamplingDecision(new MLSamplingContext
        {
            OperationName = operationName,
            Importance = importance,
            AdaptiveSamplingRate = CalculateEffectiveSamplingRate(importance),
            ActivityKind = activityKind,
            Timestamp = DateTime.UtcNow,
            CurrentMetrics = _metricsCollector.GetCurrentMetrics(),
            HistoricalPattern = HistoricalPatternTracker.GetPattern(),
            TemporalContext = TemporalPatternAnalyzer.GetCurrentContext(),
            PredictedLoad = _loadForecaster.GetPredictedLoad()
        });

        // Record operation pattern for learning
        RecordOperationPattern(operationName, samplingDecision.EffectiveSamplingRate, samplingDecision.WasSampled);

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            Log.MLSamplingDecision(_logger, operationName, importance, samplingDecision.EffectiveSamplingRate,
                samplingDecision.WasSampled, samplingDecision.MLContribution, samplingDecision.Confidence);
        }

        return samplingDecision.WasSampled;
    }

    public bool ShouldSample(SamplingContext context)
    {
        if (_disposed)
        {
            return false;
        }

        // First, try smart sampling rules if available
        if (_smartSamplingRules != null)
        {
            var smartDecision = _smartSamplingRules.EvaluateSampling(context);

            if (smartDecision.ShouldSample.HasValue)
            {
                // Record smart decision for ML learning
                RecordSmartDecisionForLearning(context, smartDecision);

                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    Log.SmartSamplingDecision(_logger,
                        context.OperationName ?? "unknown",
                        smartDecision.ShouldSample.Value,
                        smartDecision.Reason,
                        smartDecision.ConfidenceScore);
                }

                return smartDecision.ShouldSample.Value;
            }
        }

        // Fallback to ML-enhanced adaptive sampling
        return ShouldSample(context.OperationName ?? "unknown", ActivityKind.Internal);
    }

    public double GetCurrentSamplingRate()
    {
        return Volatile.Read(ref _currentSamplingRate);
    }

    private void EvaluateAndAdjustSamplingRate(object? state)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            var metrics = _metricsCollector.GetCurrentMetrics();
            var errorRate = _metricsCollector.GetCurrentErrorRate();

            // Traditional adaptive rate calculation
            var traditionalRate = CalculateAdaptiveSamplingRate(metrics, errorRate);

            // ML-enhanced rate calculation
            var mlEnhancedRate = CalculateMLEnhancedSamplingRate(metrics, errorRate, traditionalRate);

            var currentRate = Volatile.Read(ref _currentSamplingRate);

            // Update ML components with new data
            UpdateMLComponents(metrics, errorRate, currentRate);

            if (Math.Abs(mlEnhancedRate - currentRate) > 0.01) // Only log significant changes
            {
                Log.MLEnhancedSamplingRateAdjusted(
                    _logger,
                    currentRate,
                    mlEnhancedRate,
                    traditionalRate,
                    metrics.CpuUsagePercentage,
                    metrics.MemoryUsagePercentage,
                    metrics.ActiveRequests,
                    metrics.AverageResponseTimeMs,
                    errorRate);
            }

            if (!double.IsFinite(mlEnhancedRate))
            {
                mlEnhancedRate = SanitizeRate(currentRate, _options.BaseSamplingRate);
            }

            Volatile.Write(ref _currentSamplingRate, mlEnhancedRate);
        }
        // Intentional broad catch: this runs as a background Timer callback with no caller to
        // observe an exception. A failed rate evaluation must be logged and swallowed so the
        // sampler keeps using its last-known-good rate instead of crashing the process.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.SamplingEvaluationFailed(_logger, ex, Volatile.Read(ref _currentSamplingRate));
        }
    }

    private double CalculateAdaptiveSamplingRate(SystemMetrics metrics, double errorRate)
    {
        var baseRate = _options.BaseSamplingRate;

        // Calculate system load factor (0.0 = no load, 1.0 = high load)
        var loadFactor = CalculateSystemLoad(metrics);

        // Calculate error factor (increases sampling during errors)
        var errorFactor = CalculateErrorFactor(errorRate);

        // Apply load reduction (higher load = lower sampling)
        var loadAdjustedRate = baseRate * Math.Max(1.0 - loadFactor, 0.1);

        // Apply error boost (higher errors = higher sampling)
        var errorAdjustedRate = loadAdjustedRate * errorFactor;

        // Clamp to configured bounds
        return Math.Clamp(errorAdjustedRate, _options.MinSamplingRate, _options.MaxSamplingRate);
    }

    private double CalculateSystemLoad(SystemMetrics metrics)
    {
        var cpuLoad = NormalizedLoad(metrics.CpuUsagePercentage, 20.0, _options.Load.CpuThreshold);
        var memoryLoad = NormalizedLoad(metrics.MemoryUsagePercentage, 30.0, _options.Load.MemoryThreshold);
        var requestLoad = NormalizedLoad(metrics.ActiveRequests, 10.0, _options.Load.ActiveRequestThreshold);
        var latencyLoad = NormalizedLoad(metrics.AverageResponseTimeMs, 100.0, _options.Load.ResponseTimeThresholdMs);

        // Weighted average of load factors
        var weighted = (cpuLoad * 0.3) + (memoryLoad * 0.2) + (requestLoad * 0.3) + (latencyLoad * 0.2);
        return double.IsFinite(weighted) ? Math.Min(1.0, weighted) : 0.0;
    }

    private static double NormalizedLoad(double value, double baseline, double threshold)
        => threshold > 0 && double.IsFinite(threshold) && double.IsFinite(value)
            ? Math.Max(0, (value - baseline) / threshold)
            : 0.0;

    private double CalculateErrorFactor(double errorRate)
    {
        var threshold = _options.Error.ErrorRateThreshold;
        if (threshold <= 0 || !double.IsFinite(threshold) || !double.IsFinite(errorRate) || errorRate < threshold)
        {
            return 1.0; // No error boost
        }

        // Linear scaling from threshold to multiplier
        var excessErrorRate = errorRate - threshold;
        var boostFactor = 1.0 + (excessErrorRate / threshold) *
            (_options.Error.ErrorMultiplier - 1.0);

        return double.IsFinite(boostFactor)
            ? Math.Min(boostFactor, _options.Error.ErrorMultiplier)
            : _options.Error.ErrorMultiplier;
    }

    private double SanitizeRate(double rate, double fallback)
    {
        var candidate = double.IsFinite(rate) ? rate : fallback;
        var min = double.IsFinite(_options.MinSamplingRate) ? _options.MinSamplingRate : 0.0;
        var max = double.IsFinite(_options.MaxSamplingRate) ? _options.MaxSamplingRate : 1.0;
        if (min > max)
        {
            (min, max) = (max, min);
        }

        return double.IsFinite(candidate) ? Math.Clamp(candidate, min, max) : min;
    }

    private double CalculateEffectiveSamplingRate(OperationImportance importance)
    {
        if (!_options.Operations.Enabled)
        {
            return Volatile.Read(ref _currentSamplingRate);
        }

        var baseRate = importance switch
        {
            OperationImportance.Critical => _options.Operations.CriticalRate,
            OperationImportance.Important => _options.Operations.ImportantRate,
            OperationImportance.Normal => _options.Operations.NormalRate,
            OperationImportance.Background => _options.Operations.BackgroundRate,
            _ => _options.Operations.NormalRate
        };

        // For critical operations, use the configured rate without adaptive adjustment
        if (importance == OperationImportance.Critical)
        {
            return baseRate;
        }

        // For other operations, blend with current adaptive rate
        return Math.Min(baseRate, _currentSamplingRate * 2.0); // Allow up to 2x current rate for important ops
    }

    private static OperationImportance ClassifyOperation(string operationName)
    {
        // Use ReadOnlySpan for efficient string operations
        var span = operationName.AsSpan();

        return span switch
        {
            // Critical operations - authentication, security, data modification
            var s when s.Contains("auth", StringComparison.OrdinalIgnoreCase) => OperationImportance.Critical,
            var s when s.Contains("security", StringComparison.OrdinalIgnoreCase) => OperationImportance.Critical,
            var s when s.Contains("create", StringComparison.OrdinalIgnoreCase) => OperationImportance.Critical,
            var s when s.Contains("update", StringComparison.OrdinalIgnoreCase) => OperationImportance.Critical,
            var s when s.Contains("delete", StringComparison.OrdinalIgnoreCase) => OperationImportance.Critical,
            var s when s.Contains("edit", StringComparison.OrdinalIgnoreCase) => OperationImportance.Critical,

            // Important operations - complex queries, spatial operations
            var s when s.Contains("spatial", StringComparison.OrdinalIgnoreCase) => OperationImportance.Important,
            var s when s.Contains("bulk", StringComparison.OrdinalIgnoreCase) => OperationImportance.Important,
            var s when s.Contains("import", StringComparison.OrdinalIgnoreCase) => OperationImportance.Important,
            var s when s.Contains("tile", StringComparison.OrdinalIgnoreCase) => OperationImportance.Important,

            // Background operations - monitoring, health checks
            var s when s.Contains("health", StringComparison.OrdinalIgnoreCase) => OperationImportance.Background,
            var s when s.Contains("metrics", StringComparison.OrdinalIgnoreCase) => OperationImportance.Background,
            var s when s.Contains("ping", StringComparison.OrdinalIgnoreCase) => OperationImportance.Background,

            // Default to normal for everything else
            _ => OperationImportance.Normal
        };
    }

    private double CalculateMLEnhancedSamplingRate(SystemMetrics metrics, double errorRate, double traditionalRate)
    {
        var temporalContext = TemporalPatternAnalyzer.GetCurrentContext();
        var predictedLoad = _loadForecaster.GetPredictedLoad();

        // Get historical pattern adjustment
        var historicalAdjustment = _patternTracker.GetHistoricalAdjustment(DateTime.UtcNow.TimeOfDay, DateTime.UtcNow.DayOfWeek);

        // Get temporal pattern adjustment
        var temporalAdjustment = _temporalAnalyzer.GetSamplingAdjustment(temporalContext);

        // Get predictive load adjustment
        var predictiveAdjustment = PredictiveLoadForecaster.GetPredictiveAdjustment(predictedLoad, metrics);

        // Combine adjustments with weights
        var mlAdjustment = (historicalAdjustment * 0.4) + (temporalAdjustment * 0.3) + (predictiveAdjustment * 0.3);

        // Apply ML adjustment to traditional rate
        var mlEnhancedRate = traditionalRate * (1.0 + mlAdjustment);

        // Clamp to configured bounds
        return SanitizeRate(mlEnhancedRate, traditionalRate);
    }

    private void UpdateMLComponents(SystemMetrics metrics, double errorRate, double currentRate)
    {
        var timestamp = DateTime.UtcNow;

        // Update historical patterns
        _patternTracker.RecordDataPoint(timestamp, metrics, errorRate, currentRate);

        // Update temporal analysis
        _temporalAnalyzer.RecordTemporalData(timestamp, metrics, currentRate);

        // Update load forecaster
        _loadForecaster.RecordLoadData(timestamp, metrics, errorRate);

        // Trigger learning if enough data collected
        if (timestamp.Minute % 5 == 0) // Every 5 minutes
        {
            _mlEngine.TriggerLearning(_operationPatterns.Values.ToList());
        }
    }

    private void RecordOperationPattern(string operationName, double samplingRate, bool wasSampled)
    {
        // Mutating a shared pattern inside AddOrUpdate is not thread-safe (the update factory can
        // run concurrently and provides no mutual exclusion), so record through Interlocked
        // counters on the pattern instance instead.
        if (!_operationPatterns.TryGetValue(operationName, out var pattern))
        {
            if (_operationPatterns.Count >= MaxOperationPatterns)
            {
                // At capacity: skip tracking further new operation names rather than
                // growing _operationPatterns without bound. Already-tracked operations
                // keep accumulating normally.
                return;
            }

            pattern = _operationPatterns.GetOrAdd(
                operationName,
                static name => new OperationPattern { OperationName = name });
        }

        pattern.Record(samplingRate, wasSampled);
    }

    private void RecordSmartDecisionForLearning(SamplingContext context, SmartSamplingDecision decision)
    {
        if (string.IsNullOrEmpty(context.OperationName))
            return;

        _mlEngine.RecordSmartDecision(new MLSmartDecisionRecord
        {
            OperationName = context.OperationName,
            Decision = decision.ShouldSample ?? false,
            Confidence = decision.ConfidenceScore,
            Reason = decision.Reason,
            Timestamp = DateTime.UtcNow,
            Context = context
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _evaluationTimer?.Dispose();

        // Dispose ML components
        _patternTracker?.Dispose();
        _temporalAnalyzer?.Dispose();
        _loadForecaster?.Dispose();
        _mlEngine?.Dispose();

        Log.AdaptiveSamplerDisposed(_logger);
    }

    internal static partial class Log
    {
        [LoggerMessage(
            EventId = 1,
            Level = LogLevel.Information,
            Message = "Adaptive sampling initialized with base rate {BaseSamplingRate:P2}, range [{MinRate:P2} - {MaxRate:P2}], evaluation window {EvaluationWindow}")]
        public static partial void AdaptiveSamplingInitialized(
            ILogger logger,
            double baseSamplingRate,
            double minRate,
            double maxRate,
            TimeSpan evaluationWindow);

        [LoggerMessage(
            EventId = 2,
            Level = LogLevel.Information,
            Message = "Adaptive sampling disabled, using static rate {SamplingRate:P2}")]
        public static partial void AdaptiveSamplingDisabled(ILogger logger, double samplingRate);

        [LoggerMessage(
            EventId = 3,
            Level = LogLevel.Debug,
            Message = "Sampling decision for {OperationName}: importance={Importance}, effectiveRate={EffectiveRate:P3}, shouldSample={ShouldSample}")]
        public static partial void SamplingDecision(
            ILogger logger,
            string operationName,
            OperationImportance importance,
            double effectiveRate,
            bool shouldSample);

        [LoggerMessage(
            EventId = 5,
            Level = LogLevel.Warning,
            Message = "Error during adaptive sampling evaluation, maintaining current rate {CurrentRate:P2}")]
        public static partial void SamplingEvaluationFailed(ILogger logger, Exception exception, double currentRate);

        [LoggerMessage(
            EventId = 6,
            Level = LogLevel.Information,
            Message = "Adaptive sampler disposed")]
        public static partial void AdaptiveSamplerDisposed(ILogger logger);

        [LoggerMessage(
            EventId = 7,
            Level = LogLevel.Debug,
            Message = "Smart sampling decision for {OperationName}: shouldSample={ShouldSample}, reason={Reason}, confidence={ConfidenceScore:F2}")]
        public static partial void SmartSamplingDecision(
            ILogger logger,
            string operationName,
            bool shouldSample,
            string reason,
            double confidenceScore);

        // ML-enhanced logging
        [LoggerMessage(
            EventId = 8,
            Level = LogLevel.Debug,
            Message = "ML sampling decision for {OperationName}: importance={Importance}, effectiveRate={EffectiveRate:P3}, shouldSample={ShouldSample}, mlContribution={MLContribution:F2}, confidence={Confidence:F2}")]
        public static partial void MLSamplingDecision(
            ILogger logger,
            string operationName,
            OperationImportance importance,
            double effectiveRate,
            bool shouldSample,
            double mlContribution,
            double confidence);

        [LoggerMessage(
            EventId = 9,
            Level = LogLevel.Information,
            Message = "ML-enhanced sampling rate adjusted from {OldRate:P2} to {NewRate:P2} (traditional={TraditionalRate:P2}) (Load: CPU={CpuUsage:F1}%, Memory={MemoryUsage:F1}%, Requests={ActiveRequests}, AvgResponse={AvgResponseTime:F1}ms, ErrorRate={ErrorRate:F1}%)")]
        public static partial void MLEnhancedSamplingRateAdjusted(
            ILogger logger,
            double oldRate,
            double newRate,
            double traditionalRate,
            double cpuUsage,
            double memoryUsage,
            int activeRequests,
            double avgResponseTime,
            double errorRate);

        [LoggerMessage(
            EventId = 10,
            Level = LogLevel.Debug,
            Message = "ML learning triggered: patterns={PatternCount}, avgSuccess={AvgSuccess:F2}, globalConfidence={GlobalConfidence:F2}")]
        public static partial void MLLearningTriggered(
            ILogger logger,
            int patternCount,
            double avgSuccess,
            double globalConfidence);

        [LoggerMessage(
            EventId = 11,
            Level = LogLevel.Warning,
            Message = "Error during historical pattern analysis")]
        public static partial void HistoricalPatternAnalysisFailed(ILogger logger, Exception exception);
    }
}

// ML-based intelligence component classes

internal sealed class HistoricalPatternTracker : IDisposable
{
    private readonly ConcurrentQueue<HistoricalDataPoint> _dataPoints = new();
    private readonly Dictionary<(TimeSpan TimeOfDay, DayOfWeek DayOfWeek), PatternStatistics> _patterns = new();
    private readonly object _analysisLock = new object();
    private readonly ILogger? _logger;
    private readonly Timer _analysisTimer;
    private volatile bool _disposed;

    public HistoricalPatternTracker(ILogger? logger = null)
    {
        _logger = logger;
        // Analyze patterns every hour
        _analysisTimer = new Timer(AnalyzePatterns, null, TimeSpan.FromHours(1), TimeSpan.FromHours(1));
    }

    public void RecordDataPoint(DateTime timestamp, SystemMetrics metrics, double errorRate, double samplingRate)
    {
        var dataPoint = new HistoricalDataPoint
        {
            Timestamp = timestamp,
            Metrics = metrics,
            ErrorRate = errorRate,
            SamplingRate = samplingRate
        };

        _dataPoints.Enqueue(dataPoint);

        // Keep only recent data (last 7 days)
        while (_dataPoints.Count > 10080) // 7 days * 24 hours * 60 minutes
        {
            _dataPoints.TryDequeue(out _);
        }
    }

    public double GetHistoricalAdjustment(TimeSpan timeOfDay, DayOfWeek dayOfWeek)
    {
        lock (_analysisLock)
        {
            var key = (RoundToHour(timeOfDay), dayOfWeek);
            if (_patterns.TryGetValue(key, out var pattern))
            {
                // Return adjustment based on historical load patterns
                return pattern.LoadFactor - 1.0; // -1.0 to 1.0 range
            }
        }

        return 0.0; // No adjustment if no pattern found
    }

    // Simple constant pattern for now - could be enhanced with operation-specific patterns.
    // A single cached instance is returned because GetPattern sits on the per-Activity sampling
    // hot path and consumers only read the constant load-factor/hours data.
    private static readonly HistoricalPattern DefaultPattern = new()
    {
        OperationName = string.Empty,
        AverageLoadFactor = 1.0,
        PeakHours = new[] { TimeSpan.FromHours(9), TimeSpan.FromHours(14) },
        LowActivityHours = new[] { TimeSpan.FromHours(2), TimeSpan.FromHours(5) }
    };

    public static HistoricalPattern GetPattern() => DefaultPattern;

    internal void AnalyzePatterns(object? state)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            AnalyzePatternsCore();
        }
        // Intentional broad catch: this runs as a background System.Threading.Timer callback with
        // no caller to observe an exception. Log and absorb non-fatal failures so pattern analysis
        // cannot crash the host process.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_logger is not null)
            {
                AdaptiveSampler.Log.HistoricalPatternAnalysisFailed(_logger, ex);
            }
        }
    }

    private void AnalyzePatternsCore()
    {
        lock (_analysisLock)
        {
            var dataPointsList = _dataPoints.ToArray();

            var groupedData = dataPointsList
                .GroupBy(dp => (RoundToHour(dp.Timestamp.TimeOfDay), dp.Timestamp.DayOfWeek))
                .ToList();

            foreach (var group in groupedData)
            {
                var stats = new PatternStatistics
                {
                    LoadFactor = group.Average(dp => CalculateLoadFactor(dp.Metrics)),
                    ErrorRate = group.Average(dp => dp.ErrorRate),
                    SamplingRate = group.Average(dp => dp.SamplingRate),
                    SampleCount = group.Count()
                };

                _patterns[group.Key] = stats;
            }
        }
    }

    private static double CalculateLoadFactor(SystemMetrics metrics)
    {
        // ActiveRequests is multiplied before conversion to double; force the
        // multiplication into double arithmetic so a large request count can't
        // silently overflow the 32-bit int multiply before being scaled down.
        return (metrics.CpuUsagePercentage + metrics.MemoryUsagePercentage + (metrics.ActiveRequests * 2.0)) / 100.0;
    }

    private static TimeSpan RoundToHour(TimeSpan time)
    {
        return TimeSpan.FromHours(time.Hours);
    }

    public void Dispose()
    {
        _disposed = true;
        _analysisTimer?.Dispose();
    }
}

internal sealed class TemporalPatternAnalyzer : IDisposable
{
    private readonly ConcurrentQueue<TemporalDataPoint> _temporalData = new();
    private readonly Dictionary<TimeSpan, double> _hourlyPatterns = new();
    private readonly Dictionary<DayOfWeek, double> _dailyPatterns = new();
    private readonly object _patternLock = new object();

    public void RecordTemporalData(DateTime timestamp, SystemMetrics metrics, double samplingRate)
    {
        var dataPoint = new TemporalDataPoint
        {
            Timestamp = timestamp,
            LoadFactor = CalculateLoadFactor(metrics),
            SamplingRate = samplingRate
        };

        _temporalData.Enqueue(dataPoint);

        // Keep only last 24 hours of data
        while (_temporalData.Count > 1440) // 24 hours * 60 minutes
        {
            _temporalData.TryDequeue(out _);
        }

        UpdatePatterns();
    }

    // Cached per minute: GetCurrentContext sits on the per-Activity sampling hot path and every
    // consumer reads the context at hour-or-coarser granularity, so a fresh allocation per call
    // is pure GC pressure. The minute stamp lives inside the instance so the check is atomic.
    private static TemporalContext? _cachedContext;

    public static TemporalContext GetCurrentContext()
    {
        var now = DateTime.UtcNow;
        var minuteStamp = now.Ticks / TimeSpan.TicksPerMinute;
        var cached = Volatile.Read(ref _cachedContext);
        if (cached is not null && cached.MinuteStamp == minuteStamp)
        {
            return cached;
        }

        var context = new TemporalContext
        {
            MinuteStamp = minuteStamp,
            TimeOfDay = now.TimeOfDay,
            DayOfWeek = now.DayOfWeek,
            IsBusinessHours = IsBusinessHours(now),
            IsWeekend = now.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday
        };
        Volatile.Write(ref _cachedContext, context);
        return context;
    }

    public double GetSamplingAdjustment(TemporalContext context)
    {
        lock (_patternLock)
        {
            var hourlyAdjustment = _hourlyPatterns.TryGetValue(TimeSpan.FromHours(context.TimeOfDay.Hours), out var hourly) ? hourly : 0.0;
            var dailyAdjustment = _dailyPatterns.TryGetValue(context.DayOfWeek, out var daily) ? daily : 0.0;

            // Business hours and weekend adjustments
            var businessHoursAdjustment = context.IsBusinessHours ? 0.1 : -0.1;
            var weekendAdjustment = context.IsWeekend ? -0.2 : 0.0;

            return (hourlyAdjustment + dailyAdjustment + businessHoursAdjustment + weekendAdjustment) / 4.0;
        }
    }

    private void UpdatePatterns()
    {
        lock (_patternLock)
        {
            var data = _temporalData.ToArray();

            // Update hourly patterns
            var hourlyGroups = data.GroupBy(d => TimeSpan.FromHours(d.Timestamp.Hour));
            foreach (var group in hourlyGroups)
            {
                var avgLoad = group.Average(d => d.LoadFactor);
                _hourlyPatterns[group.Key] = (avgLoad - 1.0) * 0.5; // Convert to adjustment factor
            }

            // Update daily patterns
            var dailyGroups = data.GroupBy(d => d.Timestamp.DayOfWeek);
            foreach (var group in dailyGroups)
            {
                var avgLoad = group.Average(d => d.LoadFactor);
                _dailyPatterns[group.Key] = (avgLoad - 1.0) * 0.3; // Convert to adjustment factor
            }
        }
    }

    private static bool IsBusinessHours(DateTime time)
    {
        return time.Hour >= 9 && time.Hour <= 17 && time.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
    }

    private static double CalculateLoadFactor(SystemMetrics metrics)
    {
        return (metrics.CpuUsagePercentage + metrics.MemoryUsagePercentage) / 200.0 + 1.0;
    }

    public void Dispose()
    {
        // No resources to dispose currently
    }
}

internal sealed class PredictiveLoadForecaster : IDisposable
{
    private readonly ConcurrentQueue<LoadDataPoint> _loadHistory = new();
    private readonly LinearRegression _cpuPredictor = new();
    private readonly LinearRegression _memoryPredictor = new();
    private readonly LinearRegression _requestPredictor = new();
    private PredictedLoad? _cachedPrediction;

    public void RecordLoadData(DateTime timestamp, SystemMetrics metrics, double errorRate)
    {
        var dataPoint = new LoadDataPoint
        {
            Timestamp = timestamp,
            CpuUsage = metrics.CpuUsagePercentage,
            MemoryUsage = metrics.MemoryUsagePercentage,
            ActiveRequests = metrics.ActiveRequests,
            ErrorRate = errorRate
        };

        _loadHistory.Enqueue(dataPoint);

        // Keep last 2 hours of data
        while (_loadHistory.Count > 120) // 2 hours * 60 minutes
        {
            _loadHistory.TryDequeue(out _);
        }

        UpdatePredictors();

        // Invalidate the cached prediction so the next GetPredictedLoad reflects the refresh.
        Volatile.Write(ref _cachedPrediction, null);
    }

    public PredictedLoad GetPredictedLoad()
    {
        // The prediction only changes when the regressions are refreshed (once per evaluation
        // window, in RecordLoadData), while this getter runs on the per-Activity sampling hot
        // path — so reuse the cached instance between refreshes instead of allocating per call.
        var cached = Volatile.Read(ref _cachedPrediction);
        if (cached is not null)
        {
            return cached;
        }

        var now = DateTime.UtcNow;
        var futureTimestamp = now.AddMinutes(5); // 5-minute prediction

        var rawRequests = _requestPredictor.Predict();
        var prediction = new PredictedLoad
        {
            PredictionTime = futureTimestamp,
            PredictedCpuUsage = _cpuPredictor.Predict(),
            PredictedMemoryUsage = _memoryPredictor.Predict(),
            PredictedActiveRequests = double.IsFinite(rawRequests)
                ? (int)Math.Clamp(rawRequests, 0.0, int.MaxValue)
                : 0,
            Confidence = CalculatePredictionConfidence()
        };
        Volatile.Write(ref _cachedPrediction, prediction);
        return prediction;
    }

    public static double GetPredictiveAdjustment(PredictedLoad predicted, SystemMetrics current)
    {
        var cpuTrend = (predicted.PredictedCpuUsage - current.CpuUsagePercentage) / 100.0;
        var memoryTrend = (predicted.PredictedMemoryUsage - current.MemoryUsagePercentage) / 100.0;
        var requestTrend = (predicted.PredictedActiveRequests - current.ActiveRequests) / Math.Max(current.ActiveRequests, 1.0);

        var overallTrend = (cpuTrend + memoryTrend + requestTrend) / 3.0;

        // If load is predicted to increase, reduce sampling proactively
        return -overallTrend * 0.5; // Scale down for conservative adjustment
    }

    private void UpdatePredictors()
    {
        var data = _loadHistory.ToArray();
        if (data.Length < 10) return;

        var timestamps = data.Select((d, i) => (double)i).ToArray();
        var cpuValues = data.Select(d => d.CpuUsage).ToArray();
        var memoryValues = data.Select(d => d.MemoryUsage).ToArray();
        var requestValues = data.Select(d => (double)d.ActiveRequests).ToArray();

        _cpuPredictor.Update(timestamps, cpuValues);
        _memoryPredictor.Update(timestamps, memoryValues);
        _requestPredictor.Update(timestamps, requestValues);
    }

    private double CalculatePredictionConfidence()
    {
        var dataCount = _loadHistory.Count;
        if (dataCount < 10) return 0.1;
        if (dataCount < 30) return 0.5;
        if (dataCount < 60) return 0.8;
        return 0.9;
    }

    public void Dispose()
    {
        // No resources to dispose currently
    }
}

internal sealed class MLSamplingDecisionEngine : IDisposable
{
    private readonly ILogger _logger;
    private readonly ConcurrentQueue<MLSmartDecisionRecord> _smartDecisions = new();
    private readonly ConcurrentDictionary<string, double> _operationSuccessRates = new();
    private double _globalConfidence = 0.5;

    public MLSamplingDecisionEngine(ILogger logger)
    {
        _logger = logger;
    }

    public MLSamplingDecision MakeSamplingDecision(MLSamplingContext context)
    {
        var baseRate = context.AdaptiveSamplingRate > 0
            ? context.AdaptiveSamplingRate
            : CalculateBaseSamplingRate(context);
        var mlAdjustment = CalculateMLAdjustment(context);
        var confidence = CalculateDecisionConfidence(context);

        var effectiveRate = Math.Clamp(baseRate * (1.0 + mlAdjustment), 0.001, 1.0);
        var shouldSample = Random.Shared.NextDouble() < effectiveRate;

        return new MLSamplingDecision
        {
            WasSampled = shouldSample,
            EffectiveSamplingRate = effectiveRate,
            BaseSamplingRate = baseRate,
            MLContribution = mlAdjustment,
            Confidence = confidence,
            DecisionTime = DateTime.UtcNow
        };
    }

    public void RecordSmartDecision(MLSmartDecisionRecord record)
    {
        _smartDecisions.Enqueue(record);

        // Keep only recent decisions
        while (_smartDecisions.Count > 1000)
        {
            _smartDecisions.TryDequeue(out _);
        }

        // Update operation success rates within the same cardinality bound as operation patterns.
        if (_operationSuccessRates.ContainsKey(record.OperationName)
            || _operationSuccessRates.Count < AdaptiveSampler.MaxOperationPatterns)
        {
            _operationSuccessRates.AddOrUpdate(record.OperationName,
                record.Confidence,
                (_, existing) => (existing + record.Confidence) / 2.0);
        }
    }

    public void TriggerLearning(List<OperationPattern> patterns)
    {
        // Simple learning algorithm - could be enhanced with more sophisticated ML.
        // Filter zero-invocation patterns: a pattern can be observed between its GetOrAdd and
        // first Record, and 0/0 would poison the average (and _globalConfidence) with NaN.
        var measurable = patterns.Where(p => p.TotalInvocations > 0).ToList();
        var avgSuccessRate = measurable.Count > 0 ? measurable.Average(p => (double)p.SampledCount / p.TotalInvocations) : 0.5;

        // Adjust global confidence based on success patterns
        _globalConfidence = (_globalConfidence + avgSuccessRate) / 2.0;

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            AdaptiveSampler.Log.MLLearningTriggered(_logger, patterns.Count, avgSuccessRate, _globalConfidence);
        }
    }

    private static double CalculateBaseSamplingRate(MLSamplingContext context)
    {
        return context.Importance switch
        {
            OperationImportance.Critical => 0.8,
            OperationImportance.Important => 0.4,
            OperationImportance.Normal => 0.1,
            OperationImportance.Background => 0.05,
            _ => 0.1
        };
    }

    private static double CalculateMLAdjustment(MLSamplingContext context)
    {
        var historicalAdjustment = context.HistoricalPattern?.AverageLoadFactor switch
        {
            > 1.5 => -0.2, // High historical load, reduce sampling
            < 0.7 => 0.1,  // Low historical load, increase sampling
            _ => 0.0
        };

        var temporalAdjustment = context.TemporalContext?.IsBusinessHours == true ? 0.1 : -0.05;

        var predictiveAdjustment = context.PredictedLoad?.Confidence > 0.7
            ? (context.PredictedLoad.PredictedCpuUsage > 80 ? -0.15 : 0.05)
            : 0.0;

        return historicalAdjustment + temporalAdjustment + predictiveAdjustment;
    }

    private double CalculateDecisionConfidence(MLSamplingContext context)
    {
        var operationConfidence = _operationSuccessRates.TryGetValue(context.OperationName, out var opConfidence) ? opConfidence : 0.5;
        var temporalConfidence = context.TemporalContext != null ? 0.8 : 0.3;
        var predictiveConfidence = context.PredictedLoad?.Confidence ?? 0.3;

        return (operationConfidence + temporalConfidence + predictiveConfidence + _globalConfidence) / 4.0;
    }

    public void Dispose()
    {
        // No resources to dispose currently
    }
}

internal sealed class LinearRegression
{
    private sealed record Snapshot(double Slope, double Intercept, int DataPoints);

    private Snapshot _snapshot = new(0.0, 0.0, 0);

    public void Update(double[] x, double[] y)
    {
        if (x.Length != y.Length || x.Length == 0) return;

        var n = x.Length;
        var sumX = x.Sum();
        var sumY = y.Sum();
        var sumXY = x.Zip(y, (a, b) => a * b).Sum();
        var sumX2 = x.Sum(a => a * a);

        var denominator = n * sumX2 - sumX * sumX;
        if (Math.Abs(denominator) < 1e-10) return;

        var slope = (n * sumXY - sumX * sumY) / denominator;
        var intercept = (sumY - slope * sumX) / n;
        if (!double.IsFinite(slope) || !double.IsFinite(intercept)) return;

        Volatile.Write(ref _snapshot, new Snapshot(slope, intercept, n));
    }

    public double Predict()
    {
        var snapshot = Volatile.Read(ref _snapshot);
        return snapshot.Intercept + (snapshot.Slope * snapshot.DataPoints);
    }
}

// Data structures for ML intelligence

internal sealed class HistoricalDataPoint
{
    public DateTime Timestamp { get; set; }
    public SystemMetrics Metrics { get; set; } = new();
    public double ErrorRate { get; set; }
    public double SamplingRate { get; set; }
}

internal sealed class PatternStatistics
{
    public double LoadFactor { get; set; }
    public double ErrorRate { get; set; }
    public double SamplingRate { get; set; }
    public int SampleCount { get; set; }
}

internal sealed class HistoricalPattern
{
    public string OperationName { get; set; } = string.Empty;
    public double AverageLoadFactor { get; set; }
    public TimeSpan[] PeakHours { get; set; } = Array.Empty<TimeSpan>();
    public TimeSpan[] LowActivityHours { get; set; } = Array.Empty<TimeSpan>();
}

internal sealed class TemporalDataPoint
{
    public DateTime Timestamp { get; set; }
    public double LoadFactor { get; set; }
    public double SamplingRate { get; set; }
}

internal sealed class TemporalContext
{
    public long MinuteStamp { get; set; }
    public TimeSpan TimeOfDay { get; set; }
    public DayOfWeek DayOfWeek { get; set; }
    public bool IsBusinessHours { get; set; }
    public bool IsWeekend { get; set; }
}

internal sealed class LoadDataPoint
{
    public DateTime Timestamp { get; set; }
    public double CpuUsage { get; set; }
    public double MemoryUsage { get; set; }
    public int ActiveRequests { get; set; }
    public double ErrorRate { get; set; }
}

internal sealed class PredictedLoad
{
    public DateTime PredictionTime { get; set; }
    public double PredictedCpuUsage { get; set; }
    public double PredictedMemoryUsage { get; set; }
    public int PredictedActiveRequests { get; set; }
    public double Confidence { get; set; }
}

internal sealed class OperationPattern
{
    private long _totalInvocations;
    private long _sampledCount;
    private long _lastSeenTicks;
    private double _averageSamplingRate;

    public string OperationName { get; set; } = string.Empty;
    public long TotalInvocations => Volatile.Read(ref _totalInvocations);
    public long SampledCount => Volatile.Read(ref _sampledCount);
    public DateTime LastSeen => new(Volatile.Read(ref _lastSeenTicks), DateTimeKind.Utc);
    public double AverageSamplingRate => Volatile.Read(ref _averageSamplingRate);

    public void Record(double samplingRate, bool wasSampled)
    {
        var total = Interlocked.Increment(ref _totalInvocations);
        if (wasSampled)
        {
            Interlocked.Increment(ref _sampledCount);
        }

        Volatile.Write(ref _lastSeenTicks, DateTime.UtcNow.Ticks);

        // Incremental running average. A lost update under contention only nudges telemetry
        // quality; the counters above stay exact.
        var current = Volatile.Read(ref _averageSamplingRate);
        Volatile.Write(ref _averageSamplingRate, current + ((samplingRate - current) / total));
    }
}

internal sealed class MLSamplingContext
{
    public string OperationName { get; set; } = string.Empty;
    public OperationImportance Importance { get; set; }
    public double AdaptiveSamplingRate { get; set; }
    public ActivityKind ActivityKind { get; set; }
    public DateTime Timestamp { get; set; }
    public SystemMetrics CurrentMetrics { get; set; } = new();
    public HistoricalPattern? HistoricalPattern { get; set; }
    public TemporalContext? TemporalContext { get; set; }
    public PredictedLoad? PredictedLoad { get; set; }
}

internal sealed class MLSamplingDecision
{
    public bool WasSampled { get; set; }
    public double EffectiveSamplingRate { get; set; }
    public double BaseSamplingRate { get; set; }
    public double MLContribution { get; set; }
    public double Confidence { get; set; }
    public DateTime DecisionTime { get; set; }
}

internal sealed class MLSmartDecisionRecord
{
    public string OperationName { get; set; } = string.Empty;
    public bool Decision { get; set; }
    public double Confidence { get; set; }
    public string Reason { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; }
    public SamplingContext Context { get; set; } = new();
}
