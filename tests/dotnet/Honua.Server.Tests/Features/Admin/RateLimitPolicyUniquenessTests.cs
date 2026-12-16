// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Security)]
public sealed class RateLimitPolicyUniquenessTests : IAsyncLifetime
{
    private const string AdminPassword = "ratelimit-uniqueness-admin-key";

    private readonly WebAppFixture _fixture;
    private HttpClient _client = null!;

    public RateLimitPolicyUniquenessTests()
    {
        _fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            });
    }

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/rate-limits")]
    [Endpoint("GET /api/v1/admin/rate-limits")]
    public async Task CreatePolicy_DuplicateEnabledScopeAndKey_ReturnsConflictNamingExistingPolicy()
    {
        var key = $"tenant-{Guid.NewGuid():N}";
        var existingId = await CreatePolicyAsync(new("tenant", key, 1000, Enabled: true));

        var exactDuplicate = await PostPolicyAsync(new("tenant", key, 10, Enabled: true));
        exactDuplicate.StatusCode.Should().Be(HttpStatusCode.Conflict);
        await AssertConflictNamesPolicyAsync(exactDuplicate, existingId);

        var caseInsensitiveDuplicate = await PostPolicyAsync(new("TENANT", key.ToUpperInvariant(), 5, Enabled: true));
        caseInsensitiveDuplicate.StatusCode.Should().Be(HttpStatusCode.Conflict);
        await AssertConflictNamesPolicyAsync(caseInsensitiveDuplicate, existingId);

        using var listDoc = JsonDocument.Parse(await _client.GetStringAsync("/api/v1/admin/rate-limits"));
        var matching = listDoc.RootElement.GetProperty("data").EnumerateArray()
            .Where(policy => string.Equals(policy.GetProperty("key").GetString(), key, StringComparison.OrdinalIgnoreCase))
            .ToList();
        matching.Should().ContainSingle();
        matching[0].GetProperty("policyId").GetGuid().Should().Be(existingId);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/rate-limits")]
    public async Task CreatePolicy_DisabledDuplicateOrDifferentScope_IsAllowed()
    {
        var key = $"shared-{Guid.NewGuid():N}";
        await CreatePolicyAsync(new("tenant", key, 1000, Enabled: true));

        var disabledSameScope = await PostPolicyAsync(new("tenant", key, 50, Enabled: false));
        disabledSameScope.StatusCode.Should().Be(HttpStatusCode.Created);

        var enabledDifferentScope = await PostPolicyAsync(new("api-key", key, 250, Enabled: true));
        enabledDifferentScope.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/rate-limits")]
    [Endpoint("PUT /api/v1/admin/rate-limits/{id}")]
    public async Task UpdatePolicy_EnablingDuplicateScopeAndKey_ReturnsConflictUntilExistingIsDisabled()
    {
        var key = $"tenant-{Guid.NewGuid():N}";
        var activeId = await CreatePolicyAsync(new("tenant", key, 1000, Enabled: true));
        var stagedId = await CreatePolicyAsync(new("tenant", key, 10, Enabled: false));

        (await _client.PutAsJsonAsync($"/api/v1/admin/rate-limits/{activeId}", new { requestsPerWindow = 500, enabled = true }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await _client.PutAsJsonAsync($"/api/v1/admin/rate-limits/{stagedId}", new { requestsPerWindow = 25 }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var enableConflict = await _client.PutAsJsonAsync($"/api/v1/admin/rate-limits/{stagedId}", new { enabled = true });
        enableConflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
        await AssertConflictNamesPolicyAsync(enableConflict, activeId);

        using (var stagedDoc = JsonDocument.Parse(await _client.GetStringAsync($"/api/v1/admin/rate-limits/{stagedId}")))
        {
            stagedDoc.RootElement.GetProperty("data").GetProperty("enabled").GetBoolean().Should().BeFalse();
        }

        (await _client.PutAsJsonAsync($"/api/v1/admin/rate-limits/{activeId}", new { enabled = false }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await _client.PutAsJsonAsync($"/api/v1/admin/rate-limits/{stagedId}", new { enabled = true }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/rate-limits")]
    [Endpoint("DELETE /api/v1/admin/rate-limits/{id}")]
    public async Task CreatePolicy_AfterDeletingExistingEnabledPolicy_IsAllowed()
    {
        var key = $"tenant-{Guid.NewGuid():N}";
        var firstId = await CreatePolicyAsync(new("tenant", key, 100, Enabled: true));

        var deleteResponse = await _client.DeleteAsync($"/api/v1/admin/rate-limits/{firstId}");
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var replacement = await PostPolicyAsync(new("tenant", key, 50, Enabled: true));
        replacement.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/rate-limits")]
    public async Task CreatePolicy_ConcurrentDuplicateEnabledRequests_AdmitsOnlyOne()
    {
        var key = $"concurrent-tenant-{Guid.NewGuid():N}";
        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(index =>
            PostPolicyAsync(new("tenant", key, 100 + index, Enabled: true))));

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).Should().Be(1);
        responses.Count(r => r.StatusCode == HttpStatusCode.Conflict).Should().Be(5);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/rate-limits/{id}/undo")]
    public async Task UndoPolicy_WhenAnotherEnabledPolicyCoversSameScopeAndKey_ReturnsConflict()
    {
        var disableKey = $"undo-disable-{Guid.NewGuid():N}";
        var disabledId = await CreatePolicyAsync(new("tenant", disableKey, 100, Enabled: true));
        (await _client.PutAsJsonAsync($"/api/v1/admin/rate-limits/{disabledId}", new { enabled = false }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        var replacementId = await CreatePolicyAsync(new("tenant", disableKey, 500, Enabled: true));
        var disableRev = await GetLatestRevisionIdAsync(disabledId);

        var undoDisable = await _client.PostAsJsonAsync(
            $"/api/v1/admin/rate-limits/{disabledId}/undo",
            new { expectedRevisionId = disableRev });
        undoDisable.StatusCode.Should().Be(HttpStatusCode.Conflict);
        await AssertConflictNamesPolicyAsync(undoDisable, replacementId);

        var deleteKey = $"undo-delete-{Guid.NewGuid():N}";
        var deletedId = await CreatePolicyAsync(new("tenant", deleteKey, 100, Enabled: true));
        (await _client.DeleteAsync($"/api/v1/admin/rate-limits/{deletedId}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var activeId = await CreatePolicyAsync(new("tenant", deleteKey, 500, Enabled: true));
        var deleteRev = await GetLatestRevisionIdAsync(deletedId);

        var undoDelete = await _client.PostAsJsonAsync(
            $"/api/v1/admin/rate-limits/{deletedId}/undo",
            new { expectedRevisionId = deleteRev });
        undoDelete.StatusCode.Should().Be(HttpStatusCode.Conflict);
        await AssertConflictNamesPolicyAsync(undoDelete, activeId);
        (await _client.GetAsync($"/api/v1/admin/rate-limits/{deletedId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private async Task<Guid> CreatePolicyAsync(PolicySpec spec)
    {
        var response = await PostPolicyAsync(spec);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("data").GetProperty("policyId").GetGuid();
    }

    private Task<HttpResponseMessage> PostPolicyAsync(PolicySpec spec)
        => _client.PostAsJsonAsync("/api/v1/admin/rate-limits", new
        {
            name = $"policy-{Guid.NewGuid():N}",
            scope = spec.Scope,
            key = spec.Key,
            requestsPerWindow = spec.RequestsPerWindow,
            windowDurationSeconds = 60d,
            enabled = spec.Enabled,
        });

    private async Task<long> GetLatestRevisionIdAsync(Guid policyId)
    {
        using var document = JsonDocument.Parse(await _client.GetStringAsync($"/api/v1/admin/rate-limits/{policyId}/revisions"));
        return document.RootElement.GetProperty("data")[0].GetProperty("revisionId").GetInt64();
    }

    private static async Task AssertConflictNamesPolicyAsync(HttpResponseMessage response, Guid existingPolicyId)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
        document.RootElement.GetProperty("message").GetString()
            .Should().Contain(existingPolicyId.ToString("D"));
    }

    private readonly record struct PolicySpec(string Scope, string Key, int RequestsPerWindow, bool Enabled);
}
