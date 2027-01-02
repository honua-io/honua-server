// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class ObservabilityEventEndpointsTests : IAsyncLifetime
{
    private readonly StubAuditReader _auditReader = new();
    private readonly StubAuditExporter _auditExporter = new();
    private readonly StubAuditLog _auditLog = new();
    private readonly StubAuditVerifier _auditVerifier = new();
    private readonly StubGapAttestor _gapAttestor = new();
    private readonly StubOperateFeed _feed = new();
    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public ObservabilityEventEndpointsTests()
    {
        _fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IDatabaseMigrationRunner>();
                services.AddSingleton<IDatabaseMigrationRunner>(new NoopMigrationRunner());

                services.RemoveAll<IAuditLogReader>();
                services.RemoveAll<IAuditLogExporter>();
                services.RemoveAll<IAuditLog>();
                services.RemoveAll<IAuditLogIntegrityVerifier>();
                services.RemoveAll<IAuditChainGapAttestor>();
                services.RemoveAll<IOperateEventFeed>();
                services.AddSingleton<IAuditLogReader>(_auditReader);
                services.AddSingleton<IAuditLogExporter>(_auditExporter);
                services.AddSingleton<IAuditLog>(_auditLog);
                services.AddSingleton<IAuditLogIntegrityVerifier>(_auditVerifier);
                services.AddSingleton<IAuditChainGapAttestor>(_gapAttestor);
                services.AddSingleton<IOperateEventFeed>(_feed);
            });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateAdminClient();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/events")]
    public async Task ListEvents_NormalizesItemsAndPropagatesPartialResult()
    {
        _feed.Page = new OperateEventPage
        {
            Items = new[]
            {
                new OperateEvent
                {
                    EventId = "audit:1",
                    Kind = OperateEventKind.Audit,
                    Severity = OperateEventSeverity.Notice,
                    OccurredAt = DateTimeOffset.UtcNow,
                    Title = "alert.acknowledge",
                    Actor = "alice",
                    CorrelationId = "corr-1",
                    ResourceRef = "alert_event/42"
                }
            },
            PartialResult = true,
            SourceErrors = new Dictionary<OperateEventKind, string>
            {
                [OperateEventKind.Job] = "job source unavailable"
            }
        };

        var response = await _client.GetAsync("/api/v1/admin/observability/events");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = doc.RootElement.GetProperty("items");
        items.GetArrayLength().Should().Be(1);
        items[0].GetProperty("kind").GetString().Should().Be("audit");
        items[0].GetProperty("severity").GetString().Should().Be("notice");
        items[0].GetProperty("resourceRef").GetString().Should().Be("alert_event/42");
        doc.RootElement.GetProperty("partialResult").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("sourceErrors").GetProperty("job").GetString().Should().Be("job source unavailable");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/events")]
    public async Task ListEvents_EventsOlderThanFiveMinutes_ReturnsCompleteEvidencePosture()
    {
        var occurredAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var beforeCall = DateTimeOffset.UtcNow.AddSeconds(-1);
        _feed.Page = new OperateEventPage
        {
            Items = new[]
            {
                new OperateEvent
                {
                    EventId = "audit:old",
                    Kind = OperateEventKind.Audit,
                    Severity = OperateEventSeverity.Notice,
                    OccurredAt = occurredAt,
                    Title = "alert.acknowledge"
                }
            },
            PartialResult = false,
        };

        var response = await _client.GetAsync("/api/v1/admin/observability/events");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var posture = doc.RootElement.GetProperty("evidencePosture");
        posture.GetProperty("status").GetString().Should().Be("complete");
        var source = posture.GetProperty("sources").EnumerateArray().Should().ContainSingle().Subject;
        source.GetProperty("completeness").GetString().Should().Be("complete");
        source.GetProperty("reasonCodes").EnumerateArray().Should().BeEmpty();
        source.GetProperty("observedAt").GetDateTimeOffset().Should().BeOnOrAfter(beforeCall);
        source.GetProperty("coverage").GetProperty("returnedTo").GetDateTimeOffset().Should().Be(occurredAt);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/events")]
    public async Task ListEvents_RejectsDefinedNumericKind()
    {
        var response = await _client.GetAsync("/api/v1/admin/observability/events?kind=1");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/events")]
    public async Task ListEvents_RejectsDefinedNumericMinimumSeverity()
    {
        var response = await _client.GetAsync("/api/v1/admin/observability/events?minSeverity=3");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/audit")]
    public async Task ListAudit_ReturnsItemsAndPaginates()
    {
        _auditReader.Page = new AuditEventPage
        {
            Items = new[]
            {
                new AuditEventRecord
                {
                    AuditId = 1,
                    Timestamp = DateTimeOffset.UtcNow,
                    EventType = AuditEventType.AdminAction,
                    Actor = "bob",
                    ActorType = AuditActorType.UserId,
                    ActorAgent = "agent-7",
                    ResourceType = "alert_event",
                    ResourceId = "42",
                    Action = "alert.resolve",
                    Outcome = AuditOutcome.Success,
                    CorrelationId = "corr-2"
                }
            }
        };

        var response = await _client.GetAsync("/api/v1/admin/observability/audit?pageSize=10&actorAgent=agent-7");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = doc.RootElement.GetProperty("items");
        items.GetArrayLength().Should().Be(1);
        items[0].GetProperty("action").GetString().Should().Be("alert.resolve");
        items[0].GetProperty("actor").GetString().Should().Be("bob");
        items[0].GetProperty("actorAgent").GetString().Should().Be("agent-7");
        _auditReader.LastFilter!.ActorAgent.Should().Be("agent-7");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/audit")]
    public async Task ListAudit_MalformedCursor_ReturnsBadRequest()
    {
        _auditReader.Exception = new InvalidAuditLogCursorException();

        var response = await _client.GetAsync("/api/v1/admin/observability/audit?cursor=malformed");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/logs")]
    public async Task ListLogs_ReturnsInstanceMetadataAndItems()
    {
        var response = await _client.GetAsync("/api/v1/admin/observability/logs");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("instanceId").GetString().Should().NotBeNullOrWhiteSpace();
        doc.RootElement.GetProperty("capacity").GetInt32().Should().BeGreaterThanOrEqualTo(0);
        doc.RootElement.GetProperty("items").ValueKind.Should().Be(JsonValueKind.Array);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/audit/export")]
    public async Task ExportAudit_DefaultFormat_StreamsJsonLines()
    {
        _auditExporter.Records = new[]
        {
            ExportRecord(1, "auth.success") with { ActorAgent = "agent-7" },
            ExportRecord(2, "layer.delete"),
        };

        var response = await _client.GetAsync("/api/v1/admin/observability/audit/export?actorAgent=agent-7");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/x-ndjson");

        var body = await response.Content.ReadAsStringAsync();
        var lines = body.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Should().HaveCount(2);

        using var first = JsonDocument.Parse(lines[0]);
        first.RootElement.GetProperty("auditId").GetInt64().Should().Be(1);
        first.RootElement.GetProperty("action").GetString().Should().Be("auth.success");
        first.RootElement.GetProperty("actorAgent").GetString().Should().Be("agent-7");
        _auditExporter.LastFilter!.ActorAgent.Should().Be("agent-7");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/audit/export")]
    public async Task ExportAudit_CefFormat_StreamsCefLines()
    {
        _auditExporter.Records = new[] { ExportRecord(7, "layer.delete") };

        var response = await _client.GetAsync("/api/v1/admin/observability/audit/export?format=cef");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/plain");

        var body = await response.Content.ReadAsStringAsync();
        body.Trim().Should().StartWith("CEF:0|Honua|Honua Server|");
        body.Should().Contain("act=layer.delete");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/audit/export")]
    public async Task ExportAudit_SetsTruncationTrailer_WhenTrailersSupported()
    {
        _auditExporter.Records = [ExportRecord(1, "a1"), ExportRecord(2, "a2"), ExportRecord(3, "a3")];

        var truncated = await _client.GetAsync("/api/v1/admin/observability/audit/export?limit=2");
        truncated.StatusCode.Should().Be(HttpStatusCode.OK);
        (await truncated.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(2);
        truncated.TrailingHeaders.GetValues("X-Audit-Export-Truncated").Should().ContainSingle().Which.Should().Be("true");

        var complete = await _client.GetAsync("/api/v1/admin/observability/audit/export?limit=3");
        complete.StatusCode.Should().Be(HttpStatusCode.OK);
        (await complete.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(3);
        complete.TrailingHeaders.GetValues("X-Audit-Export-Truncated").Should().ContainSingle().Which.Should().Be("false");
    }

    [UnitTest]
    [Endpoint("GET /api/v1/admin/observability/audit/export")]
    public async Task ExportAudit_SetsTruncationHeader_WhenTrailersUnsupported()
    {
        var exporter = new StubAuditExporter
        {
            Records = [ExportRecord(1, "a1"), ExportRecord(2, "a2"), ExportRecord(3, "a3")]
        };

        var truncatedContext = CreateHttp1ExportContext("?limit=2");
        await Honua.Server.Features.Admin.ObservabilityAuditEndpoints.HandleExport(
            truncatedContext, exporter, new StubAuditLog(), CancellationToken.None);
        truncatedContext.Response.Headers["X-Audit-Export-Truncated"].ToString().Should().Be("true");

        var completeContext = CreateHttp1ExportContext("?limit=3");
        await Honua.Server.Features.Admin.ObservabilityAuditEndpoints.HandleExport(
            completeContext, exporter, new StubAuditLog(), CancellationToken.None);
        completeContext.Response.Headers["X-Audit-Export-Truncated"].ToString().Should().Be("false");
    }

    private static Microsoft.AspNetCore.Http.DefaultHttpContext CreateHttp1ExportContext(string queryString)
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.QueryString = new Microsoft.AspNetCore.Http.QueryString(queryString);
        context.Response.Body = new MemoryStream();
        return context;
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/audit/export")]
    public async Task ExportAudit_RejectsUnknownFormat()
    {
        var response = await _client.GetAsync("/api/v1/admin/observability/audit/export?format=xml");
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTheory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("1000001")]
    [Endpoint("GET /api/v1/admin/observability/audit/export")]
    public async Task ExportAudit_RejectsOutOfRangeLimit(string limit)
    {
        var response = await _client.GetAsync($"/api/v1/admin/observability/audit/export?limit={limit}");
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/audit/export")]
    public async Task ExportAudit_WhenExportIsInterrupted_StillRecordsAuditEvent()
    {
        _auditExporter.Records = [ExportRecord(1, "auth.success")];
        _auditExporter.ThrowAfterFirst = true;

        try
        {
            using var response = await _client.GetAsync("/api/v1/admin/observability/audit/export");
            _ = await response.Content.ReadAsStringAsync();
        }
        catch (Exception)
        {
            // Streaming failure may surface as an aborted response depending on the test host transport.
        }

        var recorded = _auditLog.Events.LastOrDefault(e => e.Action == "audit.export");
        recorded.Should().NotBeNull();
        recorded!.Outcome.Should().Be(AuditOutcome.Failure);
        recorded.Details.Should().Contain("\"completed\":false");
        recorded.Details.Should().Contain("\"rowsExported\":1");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/observability/audit/verify")]
    public async Task VerifyAudit_ReturnsIntegrityReport()
    {
        _auditVerifier.Report = new AuditIntegrityReport
        {
            Verified = true,
            RowsChecked = 12,
            UnhashedRows = 0,
        };

        var response = await _client.GetAsync("/api/v1/admin/observability/audit/verify");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("verified").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("rowsChecked").GetInt64().Should().Be(12);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/observability/audit/gap-attestations")]
    public async Task AttestGap_ReturnsCreatedDeclarationAndVerification()
    {
        _gapAttestor.Outcome = new AuditChainGapAttestationOutcome
        {
            Status = AuditChainGapAttestationStatus.Attested,
            Attestation = new AuditChainGapAttestation
            {
                AttestationAuditId = 912,
                AnchorAuditId = 286,
                AnchorEntryHash = new string('a', 64),
                GapFirstAuditId = 287,
                GapLastAuditId = 301,
                GapRowCount = 15,
                ResumeAuditId = 302,
                Reason = "rollback",
            },
            Report = new AuditIntegrityReport { Verified = true, RowsChecked = 912, UnhashedRows = 0, AttestedGapRows = 15 },
        };

        var response = await _client.PostAsync(
            "/api/v1/admin/observability/audit/gap-attestations",
            JsonContent("""{"gapFirstAuditId":287,"reason":"2026-06-30 rollback to a pre-hash-chain release"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("attestationAuditId").GetInt64().Should().Be(912);
        doc.RootElement.GetProperty("gapLastAuditId").GetInt64().Should().Be(301);
        doc.RootElement.GetProperty("verification").GetProperty("verified").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("verification").GetProperty("attestedGapRows").GetInt64().Should().Be(15);
        _gapAttestor.LastRequest!.GapFirstAuditId.Should().Be(287);
        _gapAttestor.LastRequest.Reason.Should().Be("2026-06-30 rollback to a pre-hash-chain release");
        _gapAttestor.LastRequest.Actor.Should().NotBeNullOrWhiteSpace();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/observability/audit/gap-attestations")]
    public async Task AttestGap_WithoutChainKey_ReturnsConflict()
    {
        _gapAttestor.Outcome = new AuditChainGapAttestationOutcome
        {
            Status = AuditChainGapAttestationStatus.KeyNotConfigured,
            Detail = "AuditLog:ChainVerification:Key is not configured.",
        };

        var response = await _client.PostAsync(
            "/api/v1/admin/observability/audit/gap-attestations",
            JsonContent("""{"gapFirstAuditId":287,"reason":"rollback"}"""));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("ChainVerification");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/observability/audit/gap-attestations")]
    public async Task AttestGap_WithoutReason_ReturnsBadRequestAndDoesNotAttest()
    {
        var response = await _client.PostAsync(
            "/api/v1/admin/observability/audit/gap-attestations",
            JsonContent("""{"gapFirstAuditId":287}"""));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _gapAttestor.LastRequest.Should().BeNull();
    }

    private static StringContent JsonContent(string json)
        => new(json, System.Text.Encoding.UTF8, "application/json");

    private static AuditEventRecord ExportRecord(long id, string action) => new()
    {
        AuditId = id,
        Timestamp = DateTimeOffset.UtcNow,
        EventType = AuditEventType.AdminAction,
        Actor = "bob",
        ActorType = AuditActorType.UserId,
        ResourceType = "layer",
        ResourceId = "roads",
        Action = action,
        Outcome = AuditOutcome.Success,
        CorrelationId = "corr-export",
        RemoteIp = "10.0.0.1",
        UserAgent = "agent/1.0",
        Details = "{}",
    };

    private sealed class StubAuditReader : IAuditLogReader
    {
        public AuditEventPage Page { get; set; } = new() { Items = Array.Empty<AuditEventRecord>() };
        public Exception? Exception { get; set; }
        public AuditLogFilter? LastFilter { get; private set; }

        public Task<AuditEventPage> ListAsync(AuditLogFilter filter, CancellationToken cancellationToken = default)
        {
            LastFilter = filter;
            return Exception is null ? Task.FromResult(Page) : Task.FromException<AuditEventPage>(Exception);
        }
    }

    private sealed class StubAuditExporter : IAuditLogExporter
    {
        public AuditEventRecord[] Records { get; set; } = [];
        public AuditExportFilter? LastFilter { get; private set; }
        public bool ThrowAfterFirst { get; set; }

        public Task<bool?> CheckTruncatedAsync(
            AuditExportFilter filter,
            CancellationToken cancellationToken = default)
        {
            var limit = filter.Limit ?? AuditExportLimits.MaxRows;
            return Task.FromResult<bool?>(Records.Length > limit);
        }

        public IAsyncEnumerable<AuditEventRecord> ExportAsync(
            AuditExportFilter filter,
            CancellationToken cancellationToken = default)
            => ExportAsync(filter, new AuditExportStatus(), cancellationToken);

        public async IAsyncEnumerable<AuditEventRecord> ExportAsync(
            AuditExportFilter filter,
            AuditExportStatus status,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastFilter = filter;
            var limit = filter.Limit ?? AuditExportLimits.MaxRows;
            var emitted = 0;
            foreach (var record in Records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (emitted >= limit)
                {
                    status.Truncated = true;
                    yield break;
                }

                yield return record;
                emitted++;
                if (ThrowAfterFirst && emitted == 1)
                {
                    throw new OperationCanceledException("client disconnected");
                }
            }

            await Task.CompletedTask;
        }
    }

    private sealed class StubAuditLog : IAuditLog
    {
        public List<AuditEvent> Events { get; } = [];

        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            lock (Events)
            {
                Events.Add(auditEvent);
            }

            return Task.FromResult<string?>(null);
        }
    }

    private sealed class StubAuditVerifier : IAuditLogIntegrityVerifier
    {
        public AuditIntegrityReport Report { get; set; } = new()
        {
            Verified = true,
            RowsChecked = 0,
            UnhashedRows = 0,
        };

        public Task<AuditIntegrityReport> VerifyAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(Report);
    }

    private sealed class StubGapAttestor : IAuditChainGapAttestor
    {
        public AuditChainGapAttestationOutcome Outcome { get; set; } = new()
        {
            Status = AuditChainGapAttestationStatus.Refused,
            Detail = "not configured in this test",
        };

        public AuditChainGapAttestationRequest? LastRequest { get; private set; }

        public Task<AuditChainGapAttestationOutcome> AttestAsync(
            AuditChainGapAttestationRequest request,
            CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(Outcome);
        }
    }

    private sealed class StubOperateFeed : IOperateEventFeed
    {
        public OperateEventPage Page { get; set; } = new() { Items = Array.Empty<OperateEvent>() };

        public Task<OperateEventPage> ListAsync(OperateEventFilter filter, CancellationToken cancellationToken = default)
            => Task.FromResult(Page);
    }

    private sealed class NoopMigrationRunner : IDatabaseMigrationRunner
    {
        public Task<DatabaseMigrationPlan> PlanMigrationsAsync(string connectionString,
            System.Reflection.Assembly migrationsAssembly, CancellationToken cancellationToken = default)
            => Task.FromResult(DatabaseMigrationPlan.Succeeded());

        public Task<DatabaseMigrationResult> RunMigrationsAsync(string connectionString,
            System.Reflection.Assembly migrationsAssembly, CancellationToken cancellationToken = default)
            => Task.FromResult(DatabaseMigrationResult.Succeeded());
    }
}
