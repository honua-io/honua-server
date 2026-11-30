// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Core.Features.Raster.Admission;

public sealed class InMemoryRasterAdmissionPolicy : IRasterAdmissionPolicy
{
    private const string AnonymousTenantKey = "__anonymous__";
    private const string MeterName = "Honua.Raster.Admission";

    private static readonly Meter AdmissionMeter = new(MeterName);
    private static readonly Counter<long> AdmittedCounter =
        AdmissionMeter.CreateCounter<long>("honua_raster_admission_admitted_total");
    private static readonly Counter<long> RejectedCounter =
        AdmissionMeter.CreateCounter<long>("honua_raster_admission_rejected_total");
    private static readonly Counter<long> PromotedCounter =
        AdmissionMeter.CreateCounter<long>("honua_raster_admission_promoted_total");

    private readonly IOptionsMonitor<RasterAdmissionOptions>? _optionsMonitor;
    private readonly RasterAdmissionOptions _staticOptions;
    private readonly ConcurrentDictionary<string, TenantCounter> _tenantCounters = new(StringComparer.Ordinal);
    private int _activeGlobal;

    [ActivatorUtilitiesConstructor]
    public InMemoryRasterAdmissionPolicy(IOptionsMonitor<RasterAdmissionOptions> optionsMonitor)
    {
        _optionsMonitor = optionsMonitor ?? throw new ArgumentNullException(nameof(optionsMonitor));
        _staticOptions = optionsMonitor.CurrentValue;
    }

    public InMemoryRasterAdmissionPolicy(RasterAdmissionOptions? options = null)
    {
        _staticOptions = options ?? new RasterAdmissionOptions();
    }

    public RasterAdmissionOptions CurrentOptions => _optionsMonitor?.CurrentValue ?? _staticOptions;

    public RasterAdmissionDecision Estimate(RasterWorkEstimate estimate)
    {
        ArgumentNullException.ThrowIfNull(estimate);
        var options = CurrentOptions;
        var breach = FindStaticBreach(estimate, options);
        if (breach is not null)
        {
            return CreateBudgetExceededDecision(estimate, options, breach);
        }

        return new RasterAdmissionDecision
        {
            Outcome = RasterAdmissionOutcome.Admitted,
            StatusCode = 200,
            Surface = estimate.Surface,
            Operation = estimate.Operation
        };
    }

    public RasterAdmissionDecision Admit(RasterWorkEstimate estimate)
    {
        ArgumentNullException.ThrowIfNull(estimate);
        var options = CurrentOptions;
        var breach = FindStaticBreach(estimate, options);
        if (breach is not null)
        {
            var denied = CreateBudgetExceededDecision(estimate, options, breach);
            RecordDenialMetric(denied);
            return denied;
        }

        var tenantKey = NormalizeTenantKey(estimate.TenantId);
        var concurrencyBreach = TryAcquireConcurrencySlots(tenantKey, options);
        if (concurrencyBreach is not null)
        {
            var throttled = CreateConcurrencyDecision(estimate, options, concurrencyBreach);
            RecordDenialMetric(throttled);
            return throttled;
        }

        AdmittedCounter.Add(1, CreateMetricTags(estimate, dimension: null));
        return new RasterAdmissionDecision
        {
            Outcome = RasterAdmissionOutcome.Admitted,
            StatusCode = 200,
            Surface = estimate.Surface,
            Operation = estimate.Operation,
            Lease = new ConcurrencyLease(this, tenantKey)
        };
    }

    private static RasterAdmissionLimitBreach? FindStaticBreach(
        RasterWorkEstimate estimate,
        RasterAdmissionOptions options)
    {
        if (estimate.OutputCells > options.MaxOutputCells)
        {
            return new RasterAdmissionLimitBreach("maxOutputCells", estimate.OutputCells, options.MaxOutputCells);
        }

        if (estimate.Sources > options.MaxSources)
        {
            return new RasterAdmissionLimitBreach("maxSources", estimate.Sources, options.MaxSources);
        }

        if (estimate.Bands > options.MaxBands)
        {
            return new RasterAdmissionLimitBreach("maxBands", estimate.Bands, options.MaxBands);
        }

        if (estimate.DecodedBytes > options.MaxDecodedBytes)
        {
            return new RasterAdmissionLimitBreach("maxDecodedBytes", estimate.DecodedBytes, options.MaxDecodedBytes);
        }

        if (estimate.DbReadBytes > options.MaxDbReadBytes)
        {
            return new RasterAdmissionLimitBreach("maxDbReadBytes", estimate.DbReadBytes, options.MaxDbReadBytes);
        }

        if (estimate.ObjectRangeBytes > options.MaxObjectRangeBytes)
        {
            return new RasterAdmissionLimitBreach("maxObjectRangeBytes", estimate.ObjectRangeBytes, options.MaxObjectRangeBytes);
        }

        if (estimate.RangeCount > options.MaxRanges)
        {
            return new RasterAdmissionLimitBreach("maxRanges", estimate.RangeCount, options.MaxRanges);
        }

        return null;
    }

    private static RasterAdmissionDecision CreateBudgetExceededDecision(
        RasterWorkEstimate estimate,
        RasterAdmissionOptions options,
        RasterAdmissionLimitBreach breach)
    {
        var hasDurableTarget = options.PromotionEnabled && !string.IsNullOrWhiteSpace(estimate.PromotionProcessId);
        var promotion = hasDurableTarget
            ? new RasterPromotionSpec(
                estimate.PromotionProcessId!,
                $"/ogc/processes/{Uri.EscapeDataString(estimate.PromotionProcessId!)}/execution",
                "Submit this request as an asynchronous geoprocessing job or reduce the requested extent, resolution, or band count.")
            : null;

        var outcome = estimate.AsyncRequested && promotion is not null
            ? RasterAdmissionOutcome.Promote
            : RasterAdmissionOutcome.Reject;
        var reason = string.Create(
            CultureInfo.InvariantCulture,
            $"Raster request exceeds synchronous {breach.Dimension} budget ({breach.Requested} > {breach.Limit}). Reduce the requested extent, resolution, or band count.");

        return new RasterAdmissionDecision
        {
            Outcome = outcome,
            StatusCode = 413,
            Surface = estimate.Surface,
            Operation = estimate.Operation,
            Reason = reason,
            Breach = breach,
            Promotion = promotion
        };
    }

    private static RasterAdmissionDecision CreateConcurrencyDecision(
        RasterWorkEstimate estimate,
        RasterAdmissionOptions options,
        RasterAdmissionLimitBreach breach)
    {
        var reason = string.Create(
            CultureInfo.InvariantCulture,
            $"Raster concurrency limit reached for {breach.Dimension} ({breach.Requested} > {breach.Limit}). Retry later.");

        return new RasterAdmissionDecision
        {
            Outcome = RasterAdmissionOutcome.ConcurrencyLimited,
            StatusCode = 429,
            Surface = estimate.Surface,
            Operation = estimate.Operation,
            Reason = reason,
            Breach = breach,
            RetryAfterSeconds = options.ConcurrencyRetryAfterSeconds
        };
    }

    private RasterAdmissionLimitBreach? TryAcquireConcurrencySlots(
        string tenantKey,
        RasterAdmissionOptions options)
    {
        var globalActive = Interlocked.Increment(ref _activeGlobal);
        if (globalActive > options.MaxConcurrentGlobal)
        {
            Interlocked.Decrement(ref _activeGlobal);
            return new RasterAdmissionLimitBreach("maxConcurrentGlobal", globalActive, options.MaxConcurrentGlobal);
        }

        var counter = _tenantCounters.GetOrAdd(tenantKey, static _ => new TenantCounter());
        var tenantActive = counter.Increment();
        if (tenantActive > options.MaxConcurrentPerTenant)
        {
            counter.Decrement();
            Interlocked.Decrement(ref _activeGlobal);
            return new RasterAdmissionLimitBreach("maxConcurrentPerTenant", tenantActive, options.MaxConcurrentPerTenant);
        }

        return null;
    }

    private void ReleaseConcurrencySlots(string tenantKey)
    {
        if (_tenantCounters.TryGetValue(tenantKey, out var counter))
        {
            counter.Decrement();
        }

        Interlocked.Decrement(ref _activeGlobal);
    }

    private static void RecordDenialMetric(RasterAdmissionDecision decision)
    {
        var tags = new TagList
        {
            { "surface", SurfaceTag(decision.Surface) },
            { "operation", decision.Operation },
            { "dimension", decision.Breach?.Dimension ?? "unknown" }
        };

        if (decision.Outcome == RasterAdmissionOutcome.Promote)
        {
            PromotedCounter.Add(1, tags);
        }
        else
        {
            RejectedCounter.Add(1, tags);
        }
    }

    private static TagList CreateMetricTags(RasterWorkEstimate estimate, string? dimension)
    {
        var tags = new TagList
        {
            { "surface", SurfaceTag(estimate.Surface) },
            { "operation", estimate.Operation }
        };

        if (dimension is not null)
        {
            tags.Add("dimension", dimension);
        }

        return tags;
    }

    private static string SurfaceTag(RasterSurface surface) => surface switch
    {
        RasterSurface.ImageServer => "imageserver",
        RasterSurface.Wms => "wms",
        RasterSurface.OgcCoverages => "ogc-coverages",
        RasterSurface.Wcs => "wcs",
        RasterSurface.Cog => "cog",
        RasterSurface.Zarr => "zarr",
        RasterSurface.Elevation => "elevation",
        _ => "raster"
    };

    private static string NormalizeTenantKey(string? tenantId)
        => string.IsNullOrWhiteSpace(tenantId) ? AnonymousTenantKey : tenantId.Trim();

    private sealed class TenantCounter
    {
        private int _count;

        public int Increment() => Interlocked.Increment(ref _count);

        public int Decrement() => Interlocked.Decrement(ref _count);
    }

    private sealed class ConcurrencyLease : IDisposable
    {
        private readonly InMemoryRasterAdmissionPolicy _owner;
        private readonly string _tenantKey;
        private int _disposed;

        public ConcurrencyLease(InMemoryRasterAdmissionPolicy owner, string tenantKey)
        {
            _owner = owner;
            _tenantKey = tenantKey;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _owner.ReleaseConcurrencySlots(_tenantKey);
        }
    }
}
