// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.ControlPlane;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Tests.Features.Protocols.Mcp;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed class McpOpsObservabilityReaderTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task GetOpsHealth_Authorized_UsesOpsReadPolicyAndReturnsSnapshot()
    {
        var principal = CreatePrincipal();
        var health = Substitute.For<IOpsHealthSnapshotService>();
        var authorization = CreateAuthorization(AuthorizationResult.Success());
        health.GetAsync(Arg.Any<CancellationToken>()).Returns(CreateHealthSnapshot());

        using var services = CreateServices();
        var reader = CreateReader(health, authorization, services);

        var result = await reader.GetOpsHealthAsync(principal, CancellationToken.None);

        result.GetProperty("overallStatus").GetString().Should().Be("Healthy");
        await authorization.Received(1).AuthorizeAsync(
            principal,
            Arg.Is<object>(resource => IsOpsReadResource(resource, principal)),
            AuthenticationExtensions.OpsReadPolicy);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task GetOpsHealth_ErrorRateNotMeasured_IsPresentAsNull()
    {
        var health = Substitute.For<IOpsHealthSnapshotService>();
        health.GetAsync(Arg.Any<CancellationToken>()).Returns(CreateHealthSnapshot().WithUnmeasuredErrorRate());
        using var services = CreateServices();
        var reader = CreateReader(health, CreateAuthorization(AuthorizationResult.Success()), services);

        var result = await reader.GetOpsHealthAsync(CreatePrincipal(), CancellationToken.None);

        result.GetProperty("database").GetProperty("errorRate").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task GetOpsHealth_Unauthorized_ThrowsBeforeReadingSnapshot()
    {
        var principal = CreatePrincipal();
        var health = Substitute.For<IOpsHealthSnapshotService>();
        var authorization = CreateAuthorization(AuthorizationResult.Failed());

        using var services = CreateServices();
        var reader = CreateReader(health, authorization, services);

        var act = () => reader.GetOpsHealthAsync(principal, CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        await health.DidNotReceive().GetAsync(Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ListAlertEvents_TranslatesFiltersAndReturnsMappedPage()
    {
        var principal = CreatePrincipal();
        var authorization = CreateAuthorization(AuthorizationResult.Success());
        var alertQuery = Substitute.For<IAlertEventQuery>();
        AlertEventFilter? capturedFilter = null;
        alertQuery.ListAsync(Arg.Any<AlertEventFilter>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedFilter = call.Arg<AlertEventFilter>();
                return new AlertEventPage
                {
                    Items =
                    [
                        new AlertEventSummary
                        {
                            EventId = 42,
                            RuleId = 17,
                            RuleName = "geofence-breach",
                            ServiceId = "vessels",
                            LayerId = 0,
                            ObjectId = 100821,
                            TriggerType = AlertTriggerType.Enter,
                            Severity = AlertSeverity.Critical,
                            OccurredAt = DateTimeOffset.Parse(
                                "2026-07-06T14:22:10Z",
                                CultureInfo.InvariantCulture),
                            IncidentStatus = AlertIncidentStatus.Ongoing,
                            IncidentDurationMs = 45_000,
                            LifecycleStatus = AlertLifecycleStatus.Open,
                        },
                    ],
                    NextCursor = "cursor-2",
                };
            });

        using var services = CreateServices(alertQuery);
        var reader = CreateReader(authorization: authorization, services: services);
        var argument = new McpAlertEventsArgument
        {
            Source = "gis",
            Severity = "critical",
            Rule = "17",
            LifecycleState = "open",
            From = DateTimeOffset.Parse("2026-07-01T00:00:00Z", CultureInfo.InvariantCulture),
            To = DateTimeOffset.Parse("2026-07-02T00:00:00Z", CultureInfo.InvariantCulture),
            PageSize = 999,
            Cursor = "cursor-1",
        };

        var result = await reader.ListAlertEventsAsync(principal, argument, CancellationToken.None);

        capturedFilter.Should().NotBeNull();
        capturedFilter!.RuleId.Should().Be(17);
        capturedFilter.Source.Should().Be(AlertEventSource.Gis);
        capturedFilter.Severities.Should().BeEquivalentTo([AlertSeverity.Critical]);
        capturedFilter.LifecycleStatuses.Should().BeEquivalentTo([AlertLifecycleStatus.Open]);
        capturedFilter.PageSize.Should().Be(200);
        capturedFilter.Cursor.Should().Be("cursor-1");
        result.GetProperty("nextCursor").GetString().Should().Be("cursor-2");
        var item = result.GetProperty("items").EnumerateArray().Should().ContainSingle().Subject;
        item.GetProperty("eventId").GetInt64().Should().Be(42);
        item.GetProperty("resourceRef").GetString().Should().Be("alert/42");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ListAlertEvents_OperationsNotificationWithoutRule_MatchesTheDeclaredOutputSchema()
    {
        var alertQuery = Substitute.For<IAlertEventQuery>();
        alertQuery.ListAsync(Arg.Any<AlertEventFilter>(), Arg.Any<CancellationToken>())
            .Returns(new AlertEventPage
            {
                Items =
                [
                    new AlertEventSummary
                    {
                        EventId = 43,
                        RuleId = null,
                        ServiceId = "operations",
                        LayerId = 0,
                        ObjectId = 0,
                        TriggerType = AlertTriggerType.Enter,
                        Severity = AlertSeverity.Warning,
                        OccurredAt = DateTimeOffset.UnixEpoch,
                        IncidentStatus = AlertIncidentStatus.Ongoing,
                        IncidentDurationMs = 0,
                        LifecycleStatus = AlertLifecycleStatus.Open,
                    },
                ],
            });
        using var services = CreateServices(alertQuery);
        var reader = CreateReader(authorization: CreateAuthorization(AuthorizationResult.Success()), services: services);

        var result = await reader.ListAlertEventsAsync(CreatePrincipal(), new McpAlertEventsArgument(), CancellationToken.None);

        JsonSchemaShape.Violations(McpOpsObservabilitySchemas.AlertEventsOutputSchema, result).Should().BeEmpty();
        result.GetProperty("items")[0].GetProperty("ruleId").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ListAlertEvents_SourceAndRuleName_AreAppliedByTheStoreBeforeThePageIsCut()
    {
        var alertQuery = Substitute.For<IAlertEventQuery>();
        alertQuery.ListAsync(Arg.Any<AlertEventFilter>(), Arg.Any<CancellationToken>()).Returns(new AlertEventPage { Items = [] });
        using var services = CreateServices(alertQuery);
        var reader = CreateReader(authorization: CreateAuthorization(AuthorizationResult.Success()), services: services);

        await reader.ListAlertEventsAsync(
            CreatePrincipal(), new McpAlertEventsArgument { Source = "OPS", Rule = " harbour " }, CancellationToken.None);

        await alertQuery.Received(1).ListAsync(
            Arg.Is<AlertEventFilter>(filter => filter.Source == AlertEventSource.Ops && filter.RuleName == "harbour" && filter.RuleId == null),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ListOperateEvents_TranslatesFiltersAndReturnsMappedPage()
    {
        var principal = CreatePrincipal();
        var authorization = CreateAuthorization(AuthorizationResult.Success());
        var operateEvents = Substitute.For<IOperateEventFeed>();
        OperateEventFilter? capturedFilter = null;
        operateEvents.ListAsync(Arg.Any<OperateEventFilter>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedFilter = call.Arg<OperateEventFilter>();
                return new OperateEventPage
                {
                    Items =
                    [
                        new OperateEvent
                        {
                            EventId = "release:2026.07.01",
                            Kind = OperateEventKind.Release,
                            Severity = OperateEventSeverity.Notice,
                            OccurredAt = DateTimeOffset.Parse(
                                "2026-07-06T14:20:00Z",
                                CultureInfo.InvariantCulture),
                            Title = "Release promoted",
                            CorrelationId = "corr-1",
                            OperationId = "op-1",
                            ReleaseId = "2026.07.01",
                            ResourceRef = "release/2026.07.01",
                        },
                    ],
                    PartialResult = true,
                    SourceErrors = new Dictionary<OperateEventKind, string>
                    {
                        [OperateEventKind.Log] = "log source unavailable",
                    },
                };
            });

        using var services = CreateServices();
        var reader = CreateReader(authorization: authorization, operateEvents: operateEvents, services: services);
        var argument = new McpOperateEventsArgument
        {
            Kind = ["release", "job"],
            CorrelationId = " corr-1 ",
            OperationId = "op-1",
            ReleaseId = "2026.07.01",
            PageSize = 0,
        };

        var result = await reader.ListOperateEventsAsync(principal, argument, CancellationToken.None);

        capturedFilter.Should().NotBeNull();
        capturedFilter!.Kinds.Should().BeEquivalentTo([OperateEventKind.Release, OperateEventKind.Job]);
        capturedFilter.CorrelationId.Should().Be("corr-1");
        capturedFilter.OperationId.Should().Be("op-1");
        capturedFilter.ReleaseId.Should().Be("2026.07.01");
        capturedFilter.PageSize.Should().Be(1);
        result.GetProperty("partialResult").GetBoolean().Should().BeTrue();
        result.GetProperty("sourceErrors").GetProperty("log").GetString().Should().Be("log source unavailable");
        var item = result.GetProperty("items").EnumerateArray().Should().ContainSingle().Subject;
        item.GetProperty("kind").GetString().Should().Be("release");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ListOperateEvents_WhenFeedReturnsNextCursor_SerializesNextCursorAndMarksHasMore()
    {
        var sampleEvent = new OperateEvent
        {
            EventId = "release:2026.07.01",
            Kind = OperateEventKind.Release,
            Severity = OperateEventSeverity.Notice,
            OccurredAt = DateTimeOffset.UtcNow,
            Title = "Release promoted",
        };
        var nextCursor = OperateEventCursor.BuildNext([sampleEvent], previous: null)!;
        var operateEvents = Substitute.For<IOperateEventFeed>();
        operateEvents.ListAsync(Arg.Any<OperateEventFilter>(), Arg.Any<CancellationToken>())
            .Returns(new OperateEventPage
            {
                Items = [sampleEvent],
                Truncated = true,
                NextCursor = nextCursor,
            });
        using var services = CreateServices();
        var reader = CreateReader(operateEvents: operateEvents, services: services);

        var result = await reader.ListOperateEventsAsync(
            CreatePrincipal(),
            new McpOperateEventsArgument { PageSize = 1 },
            CancellationToken.None);

        result.TryGetProperty("nextCursor", out var returnedCursor).Should().BeTrue();
        returnedCursor.GetString().Should().Be(nextCursor);
        var coverage = result.GetProperty("evidencePosture").GetProperty("sources")[0].GetProperty("coverage");
        coverage.GetProperty("hasMore").GetBoolean().Should().BeTrue();
        McpOpsObservabilitySchemas.OperateEventsInputSchema
            .GetProperty("properties").TryGetProperty("cursor", out _).Should().BeTrue();
        McpOpsObservabilitySchemas.OperateEventsOutputSchema
            .GetProperty("properties").TryGetProperty("nextCursor", out _).Should().BeTrue();
        JsonSchemaShape.Violations(McpOpsObservabilitySchemas.OperateEventsOutputSchema, result).Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ListOperateEvents_ForwardsCursorAndRejectsInvalidCursor()
    {
        var sampleEvent = new OperateEvent
        {
            EventId = "release:2026.07.01",
            Kind = OperateEventKind.Release,
            Severity = OperateEventSeverity.Notice,
            OccurredAt = DateTimeOffset.UtcNow,
            Title = "Release promoted",
        };
        var validCursor = OperateEventCursor.BuildNext([sampleEvent], previous: null)!;
        var operateEvents = Substitute.For<IOperateEventFeed>();
        OperateEventFilter? capturedFilter = null;
        operateEvents.ListAsync(Arg.Any<OperateEventFilter>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedFilter = call.Arg<OperateEventFilter>();
                return new OperateEventPage { Items = [] };
            });
        using var services = CreateServices();
        var reader = CreateReader(operateEvents: operateEvents, services: services);

        await reader.ListOperateEventsAsync(
            CreatePrincipal(),
            new McpOperateEventsArgument { Cursor = $" {validCursor} " },
            CancellationToken.None);

        capturedFilter.Should().NotBeNull();
        capturedFilter!.Cursor.Should().Be(validCursor);

        var invalid = () => reader.ListOperateEventsAsync(
            CreatePrincipal(),
            new McpOperateEventsArgument { Cursor = "not-a-valid-cursor" },
            CancellationToken.None);
        await invalid.Should().ThrowAsync<GeoprocessingValidationException>();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task GetOpsFindings_OpenEpisode_ReportsWhenTheFindingWasFirstSeen()
    {
        var firstSeen = DateTimeOffset.Parse("2026-12-08T09:00:00Z", CultureInfo.InvariantCulture);
        var evaluatedAt = DateTimeOffset.Parse("2026-12-11T06:13:15Z", CultureInfo.InvariantCulture);
        var findings = Substitute.For<IOpsFindingsEvidenceSource>();
        findings.EvaluateWithEvidenceAsync(Arg.Any<CancellationToken>()).Returns(new OpsFindingsEvaluation
        {
            EvaluatedAt = evaluatedAt,
            Findings =
            [
                new OpsFinding
                {
                    Id = "ops-alert-subscription-unconfirmed-1",
                    Rule = "ops-alert-subscription-unconfirmed",
                    Severity = OpsFindingSeverity.Critical,
                    Title = "No operations email: alerts are going nowhere",
                    Explanation = "Subscribe an operations email address.",
                    DetectedAt = evaluatedAt,
                    Subject = new OpsFindingSubject { WorkloadId = "ops-alert-topic" },
                    EvidenceRefs = ["ops-alert-subscription-unconfirmed"],
                },
            ],
            Posture = EvidencePostureFactory.Build(evaluatedAt),
        });
        var episodes = Substitute.For<IOpsFindingEpisodeReader>();
        episodes.ReadOpenFindingEpisodesAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, OpsFindingEpisode>
            {
                ["ops-alert-subscription-unconfirmed-1"] = new(firstSeen, null, null),
            });
        var collection = new ServiceCollection();
        collection.AddSingleton(episodes);
        using var services = collection.BuildServiceProvider();
        var reader = CreateReader(services: services, findings: findings);

        var result = await reader.GetOpsFindingsAsync(CreatePrincipal(), new McpOpsFindingsArgument(), CancellationToken.None);

        result.GetProperty("findings")[0].GetProperty("detectedAt").GetDateTimeOffset().Should().Be(firstSeen);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ListAlertEvents_EventsOlderThanFiveMinutes_ReportsCompletePostureWithReturnedWindow()
    {
        var occurredAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var beforeCall = DateTimeOffset.UtcNow.AddSeconds(-1);
        var alertQuery = Substitute.For<IAlertEventQuery>();
        alertQuery.ListAsync(Arg.Any<AlertEventFilter>(), Arg.Any<CancellationToken>())
            .Returns(new AlertEventPage
            {
                Items =
                [
                    new AlertEventSummary
                    {
                        EventId = 101,
                        RuleId = 7,
                        RuleName = "stale-check",
                        ServiceId = "vessels",
                        LayerId = 0,
                        ObjectId = 1,
                        TriggerType = AlertTriggerType.Enter,
                        Severity = AlertSeverity.Warning,
                        OccurredAt = occurredAt,
                        IncidentStatus = AlertIncidentStatus.Ongoing,
                        IncidentDurationMs = 1_000,
                        LifecycleStatus = AlertLifecycleStatus.Open,
                    },
                ],
            });
        using var services = CreateServices(alertQuery);
        var reader = CreateReader(services: services);

        var result = await reader.ListAlertEventsAsync(CreatePrincipal(), new McpAlertEventsArgument(), CancellationToken.None);

        AssertHealthyEventPosture(result.GetProperty("evidencePosture"), beforeCall, occurredAt);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ListOperateEvents_EventsOlderThanFiveMinutes_ReportsCompletePostureWithReturnedWindow()
    {
        var occurredAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var beforeCall = DateTimeOffset.UtcNow.AddSeconds(-1);
        var operateEvents = Substitute.For<IOperateEventFeed>();
        operateEvents.ListAsync(Arg.Any<OperateEventFilter>(), Arg.Any<CancellationToken>())
            .Returns(new OperateEventPage
            {
                Items =
                [
                    new OperateEvent
                    {
                        EventId = "release:2026.12.28",
                        Kind = OperateEventKind.Release,
                        Severity = OperateEventSeverity.Notice,
                        OccurredAt = occurredAt,
                        Title = "Release promoted",
                    },
                ],
                PartialResult = false,
            });
        using var services = CreateServices();
        var reader = CreateReader(operateEvents: operateEvents, services: services);

        var result = await reader.ListOperateEventsAsync(CreatePrincipal(), new McpOperateEventsArgument(), CancellationToken.None);

        AssertHealthyEventPosture(result.GetProperty("evidencePosture"), beforeCall, occurredAt);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void BuildEventPosture_EventsOlderThanFiveMinutesAndPartial_ReportsPartialWithoutStale()
    {
        var occurredAt = DateTimeOffset.UtcNow.AddMinutes(-10);

        var posture = McpOpsObservabilityReader.BuildEventPosture(
            EvidencePostureVocabulary.SourceIds.OperateEvents,
            "operate-event-feed",
            requestedFrom: null,
            requestedTo: null,
            observations: [occurredAt],
            hasMore: false,
            partial: true);

        posture.Status.Should().Be(EvidencePostureVocabulary.Completeness.Partial);
        var source = posture.Sources.Should().ContainSingle().Subject;
        source.Completeness.Should().Be(EvidencePostureVocabulary.Completeness.Partial);
        source.ReasonCodes.Should().Contain(EvidencePostureVocabulary.ReasonCodes.PartialResult);
        source.ReasonCodes.Should().NotContain(EvidencePostureVocabulary.ReasonCodes.Stale);
        source.Coverage!.ReturnedTo.Should().Be(occurredAt);
    }

    private static void AssertHealthyEventPosture(
        JsonElement posture,
        DateTimeOffset beforeCall,
        DateTimeOffset expectedReturnedAt)
    {
        posture.GetProperty("status").GetString().Should().Be(EvidencePostureVocabulary.Completeness.Complete);
        var source = posture.GetProperty("sources").EnumerateArray().Should().ContainSingle().Subject;
        source.GetProperty("completeness").GetString().Should().Be(EvidencePostureVocabulary.Completeness.Complete);
        source.GetProperty("reasonCodes").EnumerateArray().Should().BeEmpty();
        source.GetProperty("observedAt").GetDateTimeOffset().Should().BeOnOrAfter(beforeCall);
        source.GetProperty("lastSuccessfulAt").GetDateTimeOffset().Should().BeOnOrAfter(beforeCall);
        source.GetProperty("coverage").GetProperty("returnedFrom").GetDateTimeOffset().Should().Be(expectedReturnedAt);
        source.GetProperty("coverage").GetProperty("returnedTo").GetDateTimeOffset().Should().Be(expectedReturnedAt);
    }

    private static McpOpsObservabilityReader CreateReader(
        IOpsHealthSnapshotService? health = null,
        IAuthorizationService? authorization = null,
        IServiceProvider? services = null,
        IOpsFindingsEvidenceSource? findings = null,
        IOperateEventFeed? operateEvents = null) =>
        new(
            health ?? Substitute.For<IOpsHealthSnapshotService>(),
            findings ?? Substitute.For<IOpsFindingsEvidenceSource>(),
            operateEvents ?? Substitute.For<IOperateEventFeed>(),
            authorization ?? CreateAuthorization(AuthorizationResult.Success()),
            services ?? CreateServices());

    private static IAuthorizationService CreateAuthorization(AuthorizationResult result)
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.AuthorizeAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<object>(),
                AuthenticationExtensions.OpsReadPolicy)
            .Returns(result);
        authorization.AuthorizeAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<object>(),
                AuthenticationExtensions.AdminPolicy)
            .Returns(result);
        return authorization;
    }

    private static ServiceProvider CreateServices(IAlertEventQuery? alertQuery = null)
    {
        var services = new ServiceCollection();
        if (alertQuery is not null)
        {
            services.AddSingleton(alertQuery);
        }

        return services.BuildServiceProvider();
    }

    private static ClaimsPrincipal CreatePrincipal() =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "ops-reader")], "test"));

    private static bool IsOpsReadResource(object resource, ClaimsPrincipal principal) =>
        resource is DefaultHttpContext context &&
        ReferenceEquals(context.User, principal) &&
        string.Equals(context.Request.Method, HttpMethods.Get, StringComparison.Ordinal);

    private static OpsHealthSnapshotResponse CreateHealthSnapshot() =>
        new()
        {
            GeneratedAt = DateTimeOffset.Parse("2026-07-06T14:00:00Z", CultureInfo.InvariantCulture),
            OverallStatus = "Healthy",
            Health = new OpsHealthChecksView
            {
                Status = "Healthy",
                TotalDurationMs = 1,
                Entries = [],
            },
            ServingLatency = new OpsServingLatencyView
            {
                WindowSeconds = 60,
                Protocols = [],
            },
            Geoprocessing = new OpsGpQueueView
            {
                TotalActive = 0,
                Available = true,
                Buckets = [],
            },
            AlertDispatch = new OpsAlertDispatchView
            {
                DispatcherRunning = true,
                DispatcherEnabled = true,
                StoragePollFailing = false,
            },
            Deploy = new OpsDeployReadinessView
            {
                Status = "ready",
                ReadyForCoordinatedDeploy = true,
                PendingMigrationsCount = 0,
                PendingContractScriptsCount = 0,
                PlatformRelease = new OpsPlatformReleaseView
                {
                    ReleaseDeclared = false,
                    IsCoVersioned = true,
                    SkewedIds = [],
                },
            },
            Database = new OpsDatabaseView
            {
                HasConnectionPoolData = false,
                ActiveConnections = 0,
                ConnectionAcquisitionTimeouts = 0,
                ConnectionAcquisitionFailures = 0,
                CacheHitRatio = 1,
                CacheLookups = 0,
                ErrorRate = 0,
            },
        };
}
