// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Newtonsoft.Json.Linq;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

internal static class OpsHealthSchemaContractFixtures
{
    private static readonly DateTimeOffset SampleTime =
        DateTimeOffset.Parse("2026-12-26T12:00:00Z", CultureInfo.InvariantCulture);

    public static string[] FindUndocumentedPropertyPaths(JObject payload, string schemaPath)
    {
        var schemaRoot = JObject.Parse(File.ReadAllText(schemaPath));
        var state = new SchemaWalkState(schemaRoot, new SortedSet<string>(StringComparer.Ordinal));
        CollectUndocumentedPaths(payload, new SchemaWalkCursor(schemaRoot, string.Empty), state);
        return state.Undocumented.ToArray();
    }

    public static string GetVendoredResourceSchemaPath(string fileName)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Join(dir.FullName, "Honua.sln")))
        {
            dir = dir.Parent;
        }

        dir.Should().NotBeNull("test output must be inside the honua-server repository");
        var path = Path.Join(
            dir!.FullName,
            "tests",
            "dotnet",
            "Honua.Ai.Tests",
            "ConformanceSchemas",
            "geospatial-mcp",
            "resources",
            fileName);
        File.Exists(path).Should().BeTrue($"vendored resource schema '{fileName}' must exist at {path}");
        return path;
    }

    public static OpsHealthSnapshotResponse CreateFullyPopulatedHealthSnapshot() =>
        new()
        {
            EvidencePosture = CreateSamplePosture(EvidencePostureVocabulary.SourceIds.ServingLatency),
            GeneratedAt = SampleTime,
            OverallStatus = "Healthy",
            Health = CreateHealthChecksSample(),
            ServingLatency = CreateServingLatencySample(),
            Geoprocessing = CreateGeoprocessingSample(),
            AlertDispatch = CreateAlertDispatchSample(),
            Deploy = CreateDeploySample(),
            Database = CreateDatabaseSample(errorRate: 0.0),
        };

    public static OpsHealthSnapshotResponse CreateHealthSnapshotWithNullErrorRate()
    {
        var baseSnapshot = CreateFullyPopulatedHealthSnapshot();
        return new OpsHealthSnapshotResponse
        {
            EvidencePosture = baseSnapshot.EvidencePosture,
            GeneratedAt = baseSnapshot.GeneratedAt,
            OverallStatus = baseSnapshot.OverallStatus,
            Health = baseSnapshot.Health,
            ServingLatency = baseSnapshot.ServingLatency,
            Geoprocessing = baseSnapshot.Geoprocessing,
            AlertDispatch = baseSnapshot.AlertDispatch,
            Deploy = baseSnapshot.Deploy,
            Database = CreateDatabaseSample(errorRate: null),
        };
    }

    public static OpsFindingsListResponse CreateFullyPopulatedFindingsResponse() =>
        new()
        {
            EvidencePosture = CreateSamplePosture(EvidencePostureVocabulary.SourceIds.Findings),
            GeneratedAt = SampleTime,
            Findings = [CreateFindingViewSample()],
        };

    internal static OpsFindingsEvaluation CreateFindingsEvaluation() =>
        new()
        {
            EvaluatedAt = SampleTime,
            Posture = CreateSamplePosture(EvidencePostureVocabulary.SourceIds.Findings),
            Findings = [CreateFindingDomainSample()],
        };

    private static void CollectUndocumentedPaths(
        JToken token,
        SchemaWalkCursor cursor,
        SchemaWalkState state)
    {
        var schemaNode = ResolveRef(cursor.SchemaNode, state.RootSchema);

        if (token is JObject obj && schemaNode["properties"] is JObject declaredProperties)
        {
            foreach (var property in obj.Properties())
            {
                var childPath = string.IsNullOrEmpty(cursor.Path) ? property.Name : $"{cursor.Path}.{property.Name}";
                if (declaredProperties[property.Name] is not JObject childSchema)
                {
                    state.Undocumented.Add(childPath);
                    continue;
                }

                CollectUndocumentedPaths(property.Value, new SchemaWalkCursor(childSchema, childPath), state);
            }

            return;
        }

        if (token is JArray array && schemaNode["items"] is JObject itemSchema)
        {
            for (var i = 0; i < array.Count; i++)
            {
                CollectUndocumentedPaths(array[i], new SchemaWalkCursor(itemSchema, $"{cursor.Path}[{i}]"), state);
            }
        }
    }

    private static JObject ResolveRef(JObject schemaNode, JObject rootSchema)
    {
        while (schemaNode["$ref"]?.Value<string>() is string reference
            && reference.StartsWith("#/", StringComparison.Ordinal))
        {
            JToken? target = rootSchema;
            foreach (var segment in reference[2..].Split('/'))
            {
                target = target?[segment];
            }

            if (target is not JObject resolved)
            {
                break;
            }

            schemaNode = resolved;
        }

        return schemaNode;
    }

    private static EvidencePosture CreateSamplePosture(string sourceId) =>
        new()
        {
            Status = "complete",
            Sources =
            [
                new EvidenceSourceEnvelope
                {
                    SourceId = sourceId,
                    BackendKind = EvidencePostureVocabulary.BackendKinds.InProcess,
                    BackendId = "unit-test",
                    ObservedAt = SampleTime,
                    LastSuccessfulAt = SampleTime,
                    Completeness = EvidencePostureVocabulary.Completeness.Complete,
                    Coverage = CreateSampleCoverage(),
                    MaximumAgeSeconds = 60,
                    ValidUntil = SampleTime.AddMinutes(1),
                },
            ],
        };

    private static EvidenceSourceCoverage CreateSampleCoverage() =>
        new()
        {
            RequestedFrom = SampleTime.AddMinutes(-5),
            RequestedTo = SampleTime,
            ReturnedFrom = SampleTime.AddMinutes(-5),
            ReturnedTo = SampleTime,
            ObservedReplicaCount = 1,
            ExpectedReplicaCount = 1,
        };

    private static OpsHealthChecksView CreateHealthChecksSample() =>
        new()
        {
            Status = "Healthy",
            TotalDurationMs = 12.5,
            Entries =
            [
                new OpsHealthCheckEntryView
                {
                    Name = "geoprocessing-output-store",
                    Status = "Healthy",
                    Description = "OK",
                    DurationMs = 3.2,
                    OutputStoreAttestation = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["provider"] = "local",
                    },
                },
            ],
        };

    private static OpsServingLatencyView CreateServingLatencySample() =>
        new()
        {
            WindowSeconds = 60,
            ClusterReplicaCount = 2,
            Protocols =
            [
                new OpsServingLatencyProtocolView
                {
                    Protocol = "FeatureServer",
                    RequestCount = 100,
                    ErrorCount = 1,
                    ErrorRate = 0.01,
                    P50Ms = 10,
                    P95Ms = 25,
                    P99Ms = 40,
                    MaxMs = 55,
                },
            ],
        };

    private static OpsGpQueueView CreateGeoprocessingSample() =>
        new()
        {
            TotalActive = 1,
            Available = true,
            FailedLast24h = 2,
            FailedByKindLast24h = new Dictionary<string, int>(StringComparer.Ordinal) { ["buffer"] = 2 },
            Buckets = [new OpsGpQueueBucketView { Status = "Running", Backend = "local", Count = 1 }],
        };

    private static OpsAlertDispatchView CreateAlertDispatchSample() =>
        new()
        {
            DispatcherRunning = true,
            DispatcherEnabled = true,
            StoragePollFailing = false,
            LastPollAt = SampleTime,
            BacklogObservedAt = SampleTime,
            PendingCount = 2,
            RetryingCount = 1,
            DeadLetteredCount = 0,
            OldestItemAgeSeconds = 30,
            Channels =
            [
                new OpsAlertDispatchChannelView
                {
                    Channel = "webhook",
                    Paused = false,
                    PendingCount = 2,
                    RetryingCount = 1,
                    DeadLetteredCount = 0,
                    OldestItemAgeSeconds = 30,
                },
            ],
        };

    private static OpsDeployReadinessView CreateDeploySample() =>
        new()
        {
            Status = "ready",
            ReadyForCoordinatedDeploy = true,
            PendingMigrationsCount = 0,
            PendingContractScriptsCount = 0,
            PlatformRelease = new OpsPlatformReleaseView
            {
                ReleaseVersion = "2026.12.26",
                ReleaseDeclared = true,
                IsCoVersioned = true,
                SkewedIds = [],
            },
        };

    private static OpsDatabaseView CreateDatabaseSample(double? errorRate) =>
        new()
        {
            ConnectionPoolUtilization = 0.25,
            HasConnectionPoolData = true,
            ActiveConnections = 5,
            ConnectionAcquisitionTimeouts = 0,
            ConnectionAcquisitionFailures = 0,
            CacheHitRatio = 0.99,
            CacheLookups = 100,
            ErrorRate = errorRate,
        };

    private static OpsFindingView CreateFindingViewSample() =>
        new()
        {
            Id = "finding-1",
            Rule = "serving-error-rate",
            Severity = "Warning",
            Title = "Elevated errors",
            Explanation = "Error rate exceeded threshold.",
            DetectedAt = SampleTime,
            RequiredSourceIds = [EvidencePostureVocabulary.SourceIds.Findings],
            ObservationWindow = CreateSampleCoverage(),
            Subject = new OpsFindingSubjectView
            {
                TargetId = "target-1",
                WorkloadId = "workload-1",
                Channel = "webhook",
                OperationId = "op-1",
                ReleaseVersion = "2026.12.26",
                Protocol = "FeatureServer",
            },
            EvidenceRefs = ["metrics:serving"],
            RecommendedAction = new OpsFindingActionView
            {
                Kind = "AdminConfigChange",
                Summary = "Review configuration",
                Reason = "Sustained error rate",
                AutoSafe = false,
                BlastRadius = 1,
            },
        };

    private static OpsFinding CreateFindingDomainSample() =>
        new()
        {
            Id = "finding-1",
            Rule = "serving-error-rate",
            Severity = OpsFindingSeverity.Warning,
            Title = "Elevated errors",
            Explanation = "Error rate exceeded threshold.",
            DetectedAt = SampleTime,
            Subject = new OpsFindingSubject
            {
                TargetId = "target-1",
                WorkloadId = "workload-1",
                Channel = "webhook",
                OperationId = "op-1",
                ReleaseVersion = "2026.12.26",
                Protocol = "FeatureServer",
            },
            EvidenceRefs = ["metrics:serving"],
            RecommendedAction = new OpsFindingRecommendedAction
            {
                Kind = OperationClass.AdminConfigChange,
                Summary = "Review configuration",
                ExecutionPayload = "{}",
                Reason = "Sustained error rate",
                AutoSafe = false,
                BlastRadius = 1,
            },
        };

    private sealed record SchemaWalkCursor(JObject SchemaNode, string Path);

    private sealed record SchemaWalkState(JObject RootSchema, SortedSet<string> Undocumented);
}
