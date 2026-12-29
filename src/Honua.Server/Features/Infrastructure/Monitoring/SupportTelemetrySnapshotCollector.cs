// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Health;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Hosting;
using Honua.Infrastructure.Monitoring;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Infrastructure.Monitoring;

internal sealed record SupportTelemetrySnapshotSources(
    IServerInstanceIdentity InstanceIdentity,
    RecentErrorBuffer RecentErrorBuffer,
    IServiceScopeFactory ScopeFactory);

internal sealed class SupportTelemetrySnapshotCollector(
    SupportTelemetrySnapshotSources sources,
    IOptionsMonitor<SupportTelemetryPushOptions> optionsMonitor)
{
    internal const string FindingsDisabled = "disabled";

    private const string Healthy = "healthy";
    private const string Unhealthy = "unhealthy";
    private const string Unknown = "unknown";

    private sealed record OpsFindingsSection(string Status, IReadOnlyList<SupportTelemetryOpsFindingPayload> Findings)
    {
        public static OpsFindingsSection Empty(string status) => new(status, []);
    }

    public async Task<SupportTelemetrySnapshotPayload> CollectAsync(CancellationToken cancellationToken)
    {
        var options = optionsMonitor.CurrentValue;
        await using var scope = sources.ScopeFactory.CreateAsyncScope();
        var sp = scope.ServiceProvider;

        var health = await CollectHealthAsync(sp, options, cancellationToken).ConfigureAwait(false);
        var findings = options.IncludeOpsFindings
            ? await CollectOpsFindingsSafeAsync(sp, cancellationToken).ConfigureAwait(false)
            : OpsFindingsSection.Empty(FindingsDisabled);

        return new SupportTelemetrySnapshotPayload
        {
            InstanceId = ResolveInstanceId(options),
            InstanceUrl = SupportTelemetryIdentifiers.InstanceUrl(options.InstanceUrl),
            Health = health,
            RecentErrors = CollectErrors(options.EffectiveMaxRecentErrors),
            Metrics = CollectMetrics(sp),
            OpsFindings = findings.Findings,
            OpsFindingsStatus = findings.Status,
        };
    }

    private string ResolveInstanceId(SupportTelemetryPushOptions options) =>
        !string.IsNullOrWhiteSpace(options.InstanceId)
            ? options.InstanceId.Trim()
            : SupportTelemetryIdentifiers.InstanceId(sources.InstanceIdentity);

    private static async Task<SupportTelemetryHealthPayload> CollectHealthAsync(
        IServiceProvider sp,
        SupportTelemetryPushOptions options,
        CancellationToken cancellationToken)
    {
        var configuration = sp.GetService<IConfiguration>();
        var migrationState = sp.GetService<MigrationState>();
        var readiness = await CheckReadinessSafeAsync(sp, cancellationToken).ConfigureAwait(false);

        return new SupportTelemetryHealthPayload
        {
            Readiness = readiness,
            Liveness = Healthy,
            Version = ServerArtifactMetadata.GetServerVersion(typeof(SupportTelemetrySnapshotCollector).Assembly),
            MetadataSchemaVersion = MetadataV2Constants.SchemaVersion,
            OverallStatus = readiness == Unhealthy ? ResolveNotReadyStatus(migrationState) : readiness,
            MigrationStatus = migrationState is null
                ? Unknown
                : DeployPreflightProbe.GetMigrationStatusLabel(migrationState.Status),
            ArtifactDigest = SupportTelemetryIdentifiers.Sha256Digest(
                ServerArtifactMetadata.ResolveArtifactDigest(configuration, options.ArtifactDigest)),
            PlatformLockDigest = SupportTelemetryIdentifiers.Sha256Digest(
                ServerArtifactMetadata.ResolvePlatformLockDigest(configuration, options.PlatformLockDigest)),
        };
    }

    private static string ResolveNotReadyStatus(MigrationState? migrationState)
    {
        if (migrationState?.IsFailed == true)
        {
            return Unhealthy;
        }

        return migrationState is not null && (migrationState.IsRunning || !migrationState.IsReady)
            ? "initializing"
            : Unhealthy;
    }

    private static async Task<string> CheckReadinessSafeAsync(IServiceProvider sp, CancellationToken cancellationToken)
    {
        var readinessCheck = sp.GetService<IReadinessCheckService>();
        if (readinessCheck is null)
        {
            return Unknown;
        }

        try
        {
            var result = await readinessCheck.CheckReadinessAsync(cancellationToken).ConfigureAwait(false);
            return result.IsReady ? Healthy : Unhealthy;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Unhealthy;
        }
    }

    private static SupportTelemetryMetricsPayload CollectMetrics(IServiceProvider sp)
    {
        var memory = MemoryMonitor.GetMemoryUsage();
        var http = sp.GetService<IHttpRequestMetricsSnapshotProvider>()?.GetHttpRequestMetricsSnapshot();
        var db = sp.GetService<IDatabasePerformanceMetricsProvider>()?.GetMetrics();
        var minSampleCount = sp.GetService<IOptionsMonitor<OpsFindingsOptions>>()?.CurrentValue.ServingLatencyMinSampleCount
            ?? new OpsFindingsOptions().ServingLatencyMinSampleCount;
        var hasEnoughSamples = http is not null && http.TotalRequests >= Math.Max(1, minSampleCount);

        return new SupportTelemetryMetricsPayload
        {
            HttpP95DurationMs = hasEnoughSamples ? http!.P95DurationMs : null,
            HttpAvgDurationMs = hasEnoughSamples ? http!.AvgDurationMs : null,
            HttpServerErrorRate = http is null
                ? null
                : ProductionMetricsCollector.WindowedErrorRate(http.TotalRequests, http.TotalServerErrors, minSampleCount),
            HttpTotalRequests = http?.TotalRequests,
            HttpSlowRequests = http?.SlowRequestCount,
            MemoryUsageMB = Environment.WorkingSet / (1024.0 * 1024.0),
            MemoryPressurePercent = memory.MemoryPressurePercentage,
            DbCacheHitRate = db?.CacheHitRate,
            DbCacheHits = db?.CacheHits,
            DbCacheMisses = db?.CacheMisses,
        };
    }

    private List<SupportTelemetryErrorPayload> CollectErrors(int maxEntries)
    {
        if (maxEntries <= 0)
        {
            return [];
        }

        var snapshot = sources.RecentErrorBuffer.Snapshot();
        var count = Math.Min(snapshot.Count, maxEntries);
        var results = new List<SupportTelemetryErrorPayload>(count);
        for (var i = 0; i < count; i++)
        {
            var entry = snapshot[i];
            results.Add(new SupportTelemetryErrorPayload
            {
                Timestamp = entry.Timestamp,
                ErrorType = entry.ErrorType,
                CorrelationId = SupportTelemetryIdentifiers.CorrelationId(entry.CorrelationId),
                RouteTemplate = entry.RouteTemplate,
                StatusCode = entry.StatusCode,
            });
        }

        return results;
    }

    private static async Task<OpsFindingsSection> CollectOpsFindingsSafeAsync(
        IServiceProvider sp,
        CancellationToken cancellationToken)
    {
        var findingsService = sp.GetService<IOpsFindingsService>();
        if (findingsService is null)
        {
            return OpsFindingsSection.Empty(EvidencePostureVocabulary.Completeness.NotConfigured);
        }

        try
        {
            if (findingsService is IOpsFindingsEvidenceSource evidenceSource)
            {
                var evaluation = await evidenceSource.EvaluateWithEvidenceAsync(cancellationToken).ConfigureAwait(false);
                return new(ConfiguredSourcesStatus(evaluation), evaluation.Findings.Select(MapFinding).ToArray());
            }

            // Without evidence nothing shows which sources were read, so the list may be missing findings.
            var findings = await findingsService.EvaluateAsync(cancellationToken).ConfigureAwait(false);
            return new(EvidencePostureVocabulary.Completeness.Partial, findings.Select(MapFinding).ToArray());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return OpsFindingsSection.Empty(EvidencePostureVocabulary.Completeness.Unavailable);
        }
    }

    // A source this server does not use says nothing about the findings that were read.
    private static string ConfiguredSourcesStatus(OpsFindingsEvaluation evaluation)
        => EvidencePostureFactory.Build(
            evaluation.EvaluatedAt,
            evaluation.IndividualSources.Where(source =>
                source.Completeness != EvidencePostureVocabulary.Completeness.NotConfigured).ToArray()).Status;

    private static SupportTelemetryOpsFindingPayload MapFinding(OpsFinding finding) => new()
    {
        FindingId = SupportTelemetryIdentifiers.FindingId(finding),
        Rule = finding.Rule,
        Severity = finding.Severity.ToString(),
        RecommendedAction = finding.RecommendedAction?.Kind.ToString(),
        DetectedAt = finding.DetectedAt,
    };
}
