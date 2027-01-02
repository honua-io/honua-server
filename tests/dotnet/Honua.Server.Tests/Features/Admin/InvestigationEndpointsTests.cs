// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Authentication;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed partial class InvestigationEndpointsTests : IAsyncLifetime
{
    private readonly InMemoryInvestigationStore _store = new();
    private readonly CapturingAuditLog _audit = new();
    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public InvestigationEndpointsTests()
    {
        _fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IDatabaseMigrationRunner>();
                services.AddSingleton<IDatabaseMigrationRunner>(new NoopMigrationRunner());

                services.RemoveAll<IInvestigationStore>();
                services.RemoveAll<IAuditLog>();
                services.AddSingleton<IInvestigationStore>(_store);
                services.AddSingleton<IAuditLog>(_audit);
            });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateAdminClient();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/investigations")]
    public async Task CreateInvestigation_ReturnsCreated_AndAudits()
    {
        var response = await _client.PostAsJsonAsync("/api/v1/admin/investigations",
            new { title = "incident-1", summary = "investigating" });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = doc.RootElement.GetProperty("investigationId").GetString();
        id.Should().NotBeNullOrWhiteSpace();
        doc.RootElement.GetProperty("status").GetString().Should().Be("open");

        // The shared AuditLogMiddleware also records an "admin.post" event for the request itself,
        // so filter to the investigation.* domain events before asserting.
        var investigationAudits = _audit.Recorded
            .Where(e => e.Action.StartsWith("investigation.", StringComparison.Ordinal)).ToList();
        investigationAudits.Should().ContainSingle();
        investigationAudits[0].Action.Should().Be("investigation.create");
        investigationAudits[0].ResourceId.Should().Be(id);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/investigations")]
    public async Task CreateInvestigation_WithManagedApiKey_AuditsApiKeyActorAndType()
    {
        var store = new InMemoryInvestigationStore();
        var audit = new CapturingAuditLog();
        await using var apiKeyFixture = new WebAppFixture()
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", "investigation-audit-bootstrap");
            })
            .ConfigureServices(services =>
            {
                services.RemoveAll<IDatabaseMigrationRunner>();
                services.AddSingleton<IDatabaseMigrationRunner>(new NoopMigrationRunner());
                services.RemoveAll<IInvestigationStore>();
                services.RemoveAll<IAuditLog>();
                services.AddSingleton<IInvestigationStore>(store);
                services.AddSingleton<IAuditLog>(audit);
            });
        await apiKeyFixture.InitializeAsync();
        var key = await apiKeyFixture.Services.GetRequiredService<IAdminApiKeyStore>().CreateAsync(
            "investigation-audit-key", ["admin"], null, "test", CancellationToken.None);
        using var apiKeyClient = apiKeyFixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", key.Key));

        var response = await apiKeyClient.PostAsJsonAsync("/api/v1/admin/investigations",
            new { title = "incident-apikey" });
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var entry = audit.Recorded.Should().ContainSingle(e => e.Action == "investigation.create").Subject;
        entry.ActorType.Should().Be(AuditActorType.ApiKey);
        entry.Actor.Should().NotBe("admin");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/investigations/{investigationId}/pins")]
    public async Task AddPin_LinksEventOnInvestigation()
    {
        var created = await _client.PostAsJsonAsync("/api/v1/admin/investigations", new { title = "incident-2" });
        var createdJson = await created.Content.ReadAsStringAsync();
        var id = JsonElement.Parse(createdJson).GetProperty("investigationId").GetString()!;

        var response = await _client.PostAsJsonAsync($"/api/v1/admin/investigations/{id}/pins",
            new
            {
                eventRef = "alert:42",
                eventKind = "alert",
                occurredAt = DateTimeOffset.UtcNow,
                note = "looks related"
            });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var pins = doc.RootElement.GetProperty("pins");
        pins.GetArrayLength().Should().Be(1);
        pins[0].GetProperty("eventRef").GetString().Should().Be("alert:42");
        pins[0].GetProperty("eventKind").GetString().Should().Be("alert");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/investigations/{investigationId}/links")]
    public async Task AddLink_RecordsAudit()
    {
        var created = await _client.PostAsJsonAsync("/api/v1/admin/investigations", new { title = "incident-3" });
        var id = JsonElement.Parse(await created.Content.ReadAsStringAsync()).GetProperty("investigationId").GetString()!;
        _audit.Recorded.Clear();

        var response = await _client.PostAsJsonAsync($"/api/v1/admin/investigations/{id}/links",
            new { resourceKind = "job", resourceId = "abc-123" });
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // The shared AuditLogMiddleware also records an "admin.post" event for the request itself,
        // so filter to the investigation.* domain events before asserting.
        var investigationAudits = _audit.Recorded
            .Where(e => e.Action.StartsWith("investigation.", StringComparison.Ordinal)).ToList();
        investigationAudits.Should().ContainSingle();
        investigationAudits[0].Action.Should().Be("investigation.link.add");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/investigations")]
    public async Task ListInvestigations_ReturnsPage()
    {
        var (firstId, secondId, thirdId) = await SeedInvestigationsForListingAsync();

        using var page1Doc = await GetJsonDocumentAsync("/api/v1/admin/investigations?pageSize=2");
        var page1Items = page1Doc.RootElement.GetProperty("items");
        page1Items.GetArrayLength().Should().Be(2);
        page1Items[0].GetProperty("investigationId").GetString().Should().Be(thirdId);
        page1Items[0].GetProperty("title").GetString().Should().Be("beta disk");
        page1Items[0].GetProperty("status").GetString().Should().Be("open");
        page1Items[0].GetProperty("createdBy").GetString().Should().Be("alice");
        page1Items[0].GetProperty("summary").GetString().Should().Be("summary-3");
        page1Items[1].GetProperty("investigationId").GetString().Should().Be(secondId);
        page1Items[1].GetProperty("linkCount").GetInt32().Should().Be(1);

        var nextCursor = page1Doc.RootElement.GetProperty("nextCursor").GetString();
        nextCursor.Should().NotBeNullOrWhiteSpace();
        using var page2Doc = await GetJsonDocumentAsync($"/api/v1/admin/investigations?pageSize=2&cursor={Uri.EscapeDataString(nextCursor!)}");
        var page2Items = page2Doc.RootElement.GetProperty("items");
        page2Items.GetArrayLength().Should().Be(1);
        page2Items[0].GetProperty("investigationId").GetString().Should().Be(firstId);
        page2Items[0].GetProperty("pinCount").GetInt32().Should().Be(1);
        if (page2Doc.RootElement.TryGetProperty("nextCursor", out var trailingCursor))
        {
            trailingCursor.ValueKind.Should().Be(JsonValueKind.Null);
        }

        using var filteredDoc = await GetJsonDocumentAsync("/api/v1/admin/investigations?status=closed&createdBy=bob&titleContains=alpha");
        var filteredItems = filteredDoc.RootElement.GetProperty("items");
        filteredItems.GetArrayLength().Should().Be(1);
        filteredItems[0].GetProperty("investigationId").GetString().Should().Be(secondId);
    }

    private async Task<(string FirstId, string SecondId, string ThirdId)> SeedInvestigationsForListingAsync()
    {
        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-10);
        var first = await _store.CreateAsync("alpha outage", "alice", "summary-1", baseTime);
        await _store.AddPinAsync(first.InvestigationId, "alert:1", OperateEventKind.Alert, baseTime, null, "alice", baseTime);
        var second = await _store.CreateAsync("alpha latency", "bob", "summary-2", baseTime.AddMinutes(1));
        await _store.UpdateAsync(second.InvestigationId, null, null, InvestigationStatus.Closed, baseTime.AddMinutes(2));
        await _store.AddLinkAsync(second.InvestigationId, InvestigationResourceKind.Release, "2027.01", null, "bob", baseTime.AddMinutes(3));
        var third = await _store.CreateAsync("beta disk", "alice", "summary-3", baseTime.AddMinutes(4));
        return (first.InvestigationId, second.InvestigationId, third.InvestigationId);
    }

    private async Task<JsonDocument> GetJsonDocumentAsync(string path)
    {
        var response = await _client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/investigations/{investigationId}")]
    public async Task GetInvestigation_ReturnsRecord()
    {
        var created = await _client.PostAsJsonAsync("/api/v1/admin/investigations", new { title = "incident-get" });
        var id = JsonElement.Parse(await created.Content.ReadAsStringAsync()).GetProperty("investigationId").GetString()!;

        var response = await _client.GetAsync($"/api/v1/admin/investigations/{id}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("investigationId").GetString().Should().Be(id);
    }

    [IntegrationTest]
    [Endpoint("PATCH /api/v1/admin/investigations/{investigationId}")]
    public async Task UpdateInvestigation_PersistsStatusChange()
    {
        var created = await _client.PostAsJsonAsync("/api/v1/admin/investigations", new { title = "incident-update" });
        var id = JsonElement.Parse(await created.Content.ReadAsStringAsync()).GetProperty("investigationId").GetString()!;

        using var patch = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/admin/investigations/{id}")
        {
            Content = JsonContent.Create(new { status = "closed", summary = "done" })
        };
        var response = await _client.SendAsync(patch);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("status").GetString().Should().Be("closed");
        doc.RootElement.GetProperty("summary").GetString().Should().Be("done");
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/investigations/{investigationId}/pins/{pinId}")]
    public async Task RemovePin_DeletesPinned()
    {
        var created = await _client.PostAsJsonAsync("/api/v1/admin/investigations", new { title = "incident-rm-pin" });
        var id = JsonElement.Parse(await created.Content.ReadAsStringAsync()).GetProperty("investigationId").GetString()!;

        var pinned = await _client.PostAsJsonAsync($"/api/v1/admin/investigations/{id}/pins",
            new
            {
                eventRef = "alert:5",
                eventKind = "alert",
                occurredAt = DateTimeOffset.UtcNow
            });
        var pinId = JsonElement.Parse(await pinned.Content.ReadAsStringAsync())
            .GetProperty("pins")[0].GetProperty("pinId").GetInt64();

        var response = await _client.DeleteAsync($"/api/v1/admin/investigations/{id}/pins/{pinId}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("pins").GetArrayLength().Should().Be(0);

        var fetched = await _client.GetAsync($"/api/v1/admin/investigations/{id}");
        fetched.StatusCode.Should().Be(HttpStatusCode.OK);
        using var fetchedDoc = JsonDocument.Parse(await fetched.Content.ReadAsStringAsync());
        fetchedDoc.RootElement.GetProperty("pins").GetArrayLength().Should().Be(0);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/investigations/{investigationId}/pins")]
    public async Task AddPin_RejectsDefinedNumericEventKind()
    {
        var created = await _client.PostAsJsonAsync("/api/v1/admin/investigations", new { title = "incident-num" });
        var id = JsonElement.Parse(await created.Content.ReadAsStringAsync()).GetProperty("investigationId").GetString()!;

        var response = await _client.PostAsJsonAsync($"/api/v1/admin/investigations/{id}/pins",
            new
            {
                eventRef = "alert:1",
                eventKind = "1",
                occurredAt = DateTimeOffset.UtcNow
            });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("PATCH /api/v1/admin/investigations/{investigationId}")]
    public async Task UpdateInvestigation_RejectsDefinedNumericStatus()
    {
        var created = await _client.PostAsJsonAsync("/api/v1/admin/investigations", new { title = "incident-status-num" });
        var id = JsonElement.Parse(await created.Content.ReadAsStringAsync()).GetProperty("investigationId").GetString()!;

        using var patch = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/admin/investigations/{id}")
        {
            Content = JsonContent.Create(new { status = "1" })
        };
        var response = await _client.SendAsync(patch);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("PATCH /api/v1/admin/investigations/{investigationId}")]
    public async Task UpdateInvestigation_RejectsWhitespaceTitle()
    {
        var created = await _client.PostAsJsonAsync("/api/v1/admin/investigations", new { title = "incident-ws" });
        var id = JsonElement.Parse(await created.Content.ReadAsStringAsync()).GetProperty("investigationId").GetString()!;

        using var patch = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/admin/investigations/{id}")
        {
            Content = JsonContent.Create(new { title = "   " })
        };
        var response = await _client.SendAsync(patch);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/investigations/{investigationId}/links")]
    public async Task AddLink_PreservesCamelCaseAndEscapesJsonDetails()
    {
        var created = await _client.PostAsJsonAsync("/api/v1/admin/investigations", new { title = "incident-link-camel" });
        var id = JsonElement.Parse(await created.Content.ReadAsStringAsync()).GetProperty("investigationId").GetString()!;
        _audit.Recorded.Clear();

        var hostileResourceId = "rel\"\\bad";
        var response = await _client.PostAsJsonAsync($"/api/v1/admin/investigations/{id}/links",
            new { resourceKind = "changeSet", resourceId = hostileResourceId });
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("links")[0].GetProperty("resourceKind").GetString().Should().Be("changeSet");

        // The shared AuditLogMiddleware also records an "admin.post" event for the request itself,
        // so filter to the investigation.* domain events before asserting.
        var investigationAudits = _audit.Recorded
            .Where(e => e.Action.StartsWith("investigation.", StringComparison.Ordinal)).ToList();
        investigationAudits.Should().ContainSingle();
        // Audit detail must be valid JSON with escaped operator input.
        using var detailsDoc = JsonDocument.Parse(investigationAudits[0].Details);
        detailsDoc.RootElement.GetProperty("resourceKind").GetString().Should().Be("changeSet");
        detailsDoc.RootElement.GetProperty("resourceId").GetString().Should().Be(hostileResourceId);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/investigations/{investigationId}/links")]
    public async Task AddLink_RejectsDefinedNumericResourceKind()
    {
        var created = await _client.PostAsJsonAsync("/api/v1/admin/investigations", new { title = "incident-link-num" });
        var id = JsonElement.Parse(await created.Content.ReadAsStringAsync()).GetProperty("investigationId").GetString()!;

        var response = await _client.PostAsJsonAsync($"/api/v1/admin/investigations/{id}/links",
            new { resourceKind = "1", resourceId = "42" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/investigations/{investigationId}/pins")]
    public async Task AddPin_EscapesHostileEventRefInAuditJson()
    {
        var created = await _client.PostAsJsonAsync("/api/v1/admin/investigations", new { title = "incident-pin-escape" });
        var id = JsonElement.Parse(await created.Content.ReadAsStringAsync()).GetProperty("investigationId").GetString()!;
        _audit.Recorded.Clear();

        var hostileEventRef = "alert:7\"\\evil";
        var response = await _client.PostAsJsonAsync($"/api/v1/admin/investigations/{id}/pins",
            new
            {
                eventRef = hostileEventRef,
                eventKind = "syncConflict",
                occurredAt = DateTimeOffset.UtcNow
            });
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("pins")[0].GetProperty("eventKind").GetString().Should().Be("syncConflict");

        // The shared AuditLogMiddleware also records an "admin.post" event for the request itself,
        // so filter to the investigation.* domain events before asserting.
        var investigationAudits = _audit.Recorded
            .Where(e => e.Action.StartsWith("investigation.", StringComparison.Ordinal)).ToList();
        investigationAudits.Should().ContainSingle();
        using var detailsDoc = JsonDocument.Parse(investigationAudits[0].Details);
        detailsDoc.RootElement.GetProperty("eventRef").GetString().Should().Be(hostileEventRef);
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/investigations/{investigationId}/links/{linkId}")]
    public async Task RemoveLink_DeletesLinked()
    {
        var created = await _client.PostAsJsonAsync("/api/v1/admin/investigations", new { title = "incident-rm-link" });
        var id = JsonElement.Parse(await created.Content.ReadAsStringAsync()).GetProperty("investigationId").GetString()!;

        var linked = await _client.PostAsJsonAsync($"/api/v1/admin/investigations/{id}/links",
            new { resourceKind = "release", resourceId = "2026.05.21" });
        var linkId = JsonElement.Parse(await linked.Content.ReadAsStringAsync())
            .GetProperty("links")[0].GetProperty("linkId").GetInt64();

        var response = await _client.DeleteAsync($"/api/v1/admin/investigations/{id}/links/{linkId}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("links").GetArrayLength().Should().Be(0);
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/investigations/{investigationId}/pins/{pinId}")]
    public async Task RemovePin_MissingPin_ReturnsNotFoundWithoutAudit()
    {
        var created = await _client.PostAsJsonAsync("/api/v1/admin/investigations", new { title = "incident-missing-pin" });
        var id = JsonElement.Parse(await created.Content.ReadAsStringAsync()).GetProperty("investigationId").GetString()!;
        _audit.Recorded.Clear();

        var response = await _client.DeleteAsync($"/api/v1/admin/investigations/{id}/pins/99999");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        _audit.Recorded.Where(e => e.Action == "investigation.pin.remove").Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/investigations/{investigationId}/links/{linkId}")]
    public async Task RemoveLink_MissingLink_ReturnsNotFoundWithoutAudit()
    {
        var created = await _client.PostAsJsonAsync("/api/v1/admin/investigations", new { title = "incident-missing-link" });
        var id = JsonElement.Parse(await created.Content.ReadAsStringAsync()).GetProperty("investigationId").GetString()!;
        _audit.Recorded.Clear();

        var response = await _client.DeleteAsync($"/api/v1/admin/investigations/{id}/links/99999");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        _audit.Recorded.Where(e => e.Action == "investigation.link.remove").Should().BeEmpty();
    }

    private sealed class InMemoryInvestigationStore : IInvestigationStore
    {
        private readonly Dictionary<string, InvestigationRecord> _records = new();
        private long _nextId = 1;

        public Task<InvestigationRecord> CreateAsync(string title, string createdBy, string? summary,
            DateTimeOffset createdAt, CancellationToken cancellationToken = default)
        {
            var id = "inv_" + Guid.NewGuid().ToString("N")[..10];
            var record = new InvestigationRecord
            {
                InvestigationId = id,
                Title = title,
                Status = InvestigationStatus.Open,
                CreatedAt = createdAt,
                CreatedBy = createdBy,
                UpdatedAt = createdAt,
                Summary = summary,
                Pins = ImmutableArray<InvestigationPin>.Empty,
                Links = ImmutableArray<InvestigationLink>.Empty
            };
            _records[id] = record;
            return Task.FromResult(record);
        }

        public Task<InvestigationRecord?> GetAsync(string investigationId, CancellationToken cancellationToken = default)
            => Task.FromResult(_records.GetValueOrDefault(investigationId));

        public Task<InvestigationPage> ListAsync(InvestigationFilter filter, CancellationToken cancellationToken = default)
        {
            var pageSize = Math.Clamp(filter.PageSize <= 0 ? 50 : filter.PageSize, 1, 200);
            var ordered = _records.Values
                .Where(record => MatchesFilter(record, filter))
                .OrderByDescending(record => record.UpdatedAt)
                .ThenByDescending(record => record.InvestigationId, StringComparer.Ordinal)
                .ToList();
            var offset = ParseOffset(filter.Cursor);
            var slice = ordered.Skip(offset).Take(pageSize).Select(ToSummary).ToArray();
            var nextCursor = offset + pageSize < ordered.Count ? (offset + pageSize).ToString() : null;
            return Task.FromResult(new InvestigationPage { Items = slice, NextCursor = nextCursor });
        }

        private static bool MatchesFilter(InvestigationRecord record, InvestigationFilter filter)
            => (filter.Status is not { } status || record.Status == status)
                && (string.IsNullOrWhiteSpace(filter.CreatedBy) || string.Equals(record.CreatedBy, filter.CreatedBy, StringComparison.Ordinal))
                && (string.IsNullOrWhiteSpace(filter.TitleContains) || record.Title.Contains(filter.TitleContains, StringComparison.OrdinalIgnoreCase));

        private static int ParseOffset(string? cursor)
            => !string.IsNullOrWhiteSpace(cursor) && int.TryParse(cursor, out var parsed) && parsed >= 0 ? parsed : 0;

        private static InvestigationSummary ToSummary(InvestigationRecord record) => new()
        {
            InvestigationId = record.InvestigationId,
            Title = record.Title,
            Status = record.Status,
            CreatedAt = record.CreatedAt,
            CreatedBy = record.CreatedBy,
            UpdatedAt = record.UpdatedAt,
            Summary = record.Summary,
            PinCount = record.Pins.Length,
            LinkCount = record.Links.Length
        };

        public Task<InvestigationRecord?> UpdateAsync(string investigationId, string? title, string? summary,
            InvestigationStatus? status, DateTimeOffset updatedAt, CancellationToken cancellationToken = default)
        {
            if (!_records.TryGetValue(investigationId, out var record))
            {
                return Task.FromResult<InvestigationRecord?>(null);
            }

            var updated = record with
            {
                Title = title ?? record.Title,
                Summary = summary ?? record.Summary,
                Status = status ?? record.Status,
                UpdatedAt = updatedAt
            };
            _records[investigationId] = updated;
            return Task.FromResult<InvestigationRecord?>(updated);
        }

        public Task<InvestigationRecord?> AddPinAsync(string investigationId, string eventRef,
            OperateEventKind eventKind, DateTimeOffset occurredAt, string? note, string actor,
            DateTimeOffset createdAt, CancellationToken cancellationToken = default)
        {
            if (!_records.TryGetValue(investigationId, out var record))
            {
                return Task.FromResult<InvestigationRecord?>(null);
            }

            var pin = new InvestigationPin
            {
                PinId = _nextId++,
                EventRef = eventRef,
                EventKind = eventKind,
                OccurredAt = occurredAt,
                Note = note,
                CreatedAt = createdAt,
                CreatedBy = actor
            };
            var updated = record with
            {
                Pins = record.Pins.Add(pin),
                UpdatedAt = createdAt
            };
            _records[investigationId] = updated;
            return Task.FromResult<InvestigationRecord?>(updated);
        }

        public Task<InvestigationItemRemovalResult> RemovePinAsync(string investigationId, long pinId,
            DateTimeOffset updatedAt, CancellationToken cancellationToken = default)
        {
            if (!_records.TryGetValue(investigationId, out var record))
            {
                return Task.FromResult(new InvestigationItemRemovalResult(InvestigationItemRemovalStatus.InvestigationNotFound));
            }

            var remaining = record.Pins.RemoveAll(p => p.PinId == pinId);
            if (remaining.Length == record.Pins.Length)
            {
                return Task.FromResult(new InvestigationItemRemovalResult(InvestigationItemRemovalStatus.ItemNotFound));
            }

            var updated = record with
            {
                Pins = remaining,
                UpdatedAt = updatedAt
            };
            _records[investigationId] = updated;
            return Task.FromResult(new InvestigationItemRemovalResult(InvestigationItemRemovalStatus.Removed, updated));
        }

        public Task<InvestigationRecord?> AddLinkAsync(string investigationId,
            InvestigationResourceKind resourceKind, string resourceId, string? note, string actor,
            DateTimeOffset createdAt, CancellationToken cancellationToken = default)
        {
            if (!_records.TryGetValue(investigationId, out var record))
            {
                return Task.FromResult<InvestigationRecord?>(null);
            }

            var link = new InvestigationLink
            {
                LinkId = _nextId++,
                ResourceKind = resourceKind,
                ResourceId = resourceId,
                Note = note,
                CreatedAt = createdAt,
                CreatedBy = actor
            };
            var updated = record with
            {
                Links = record.Links.Add(link),
                UpdatedAt = createdAt
            };
            _records[investigationId] = updated;
            return Task.FromResult<InvestigationRecord?>(updated);
        }

        public Task<InvestigationItemRemovalResult> RemoveLinkAsync(string investigationId, long linkId,
            DateTimeOffset updatedAt, CancellationToken cancellationToken = default)
        {
            if (!_records.TryGetValue(investigationId, out var record))
            {
                return Task.FromResult(new InvestigationItemRemovalResult(InvestigationItemRemovalStatus.InvestigationNotFound));
            }

            var remaining = record.Links.RemoveAll(l => l.LinkId == linkId);
            if (remaining.Length == record.Links.Length)
            {
                return Task.FromResult(new InvestigationItemRemovalResult(InvestigationItemRemovalStatus.ItemNotFound));
            }

            var updated = record with
            {
                Links = remaining,
                UpdatedAt = updatedAt
            };
            _records[investigationId] = updated;
            return Task.FromResult(new InvestigationItemRemovalResult(InvestigationItemRemovalStatus.Removed, updated));
        }
    }

    private sealed class CapturingAuditLog : IAuditLog
    {
        public List<AuditEvent> Recorded { get; } = new();

        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            Recorded.Add(auditEvent);
            return Task.FromResult<string?>("audit-test");
        }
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
