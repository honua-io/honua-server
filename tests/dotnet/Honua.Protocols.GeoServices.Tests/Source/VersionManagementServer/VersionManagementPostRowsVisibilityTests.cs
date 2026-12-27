// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Http.Headers;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.VersionManagementServer;

// Alice sees only the rows that carry her name. An administrator sees every row.
[Collection("Database")]
[Protocol(TestProtocols.VersionManagementServer)]
[Operation(Operations.VersionManagement)]
public sealed class VersionManagementPostRowsVisibilityTests : IAsyncLifetime
{
    private const string ServiceName = BranchVersioningPublicationFixture.ServiceName;
    private const string Alice = "alice";
    private const string RestrictedRole = "own-rows-reader";
    private const string Referer = "https://vms-post-rows.example/";

    private readonly WebAppFixture _fixture = new();
    private string _serviceMetadataId = null!;
    private string _aliceToken = null!;
    private RlsPolicy? _policy;

    public async Task InitializeAsync()
    {
        _fixture.WithTestLicense(HonuaEdition.Enterprise);
        _fixture.ConfigureWebHost(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        });
        await _fixture.InitializeAsync();
        _fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Create", "Update", "Delete"]);
        BranchVersioningPublicationFixture.ConfigureManagedPublications(_fixture);
        _serviceMetadataId = _fixture.GetCurrentV2GraphSnapshot().Index.ServicesByName[ServiceName].Metadata.Id;
        _aliceToken = await IssueAliceTokenAsync();
    }

    public async Task DisposeAsync()
    {
        if (_policy is not null)
        {
            await _fixture.GetService<IRlsPolicyStore>().DeletePolicyAsync(_policy.PolicyId);
        }

        await _fixture.DisposeAsync();
    }

    [IntegrationTheory]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/post")]
    [InlineData("false")]
    [InlineData("true")]
    public async Task PostRows_ServiceAddressedByItsMetadataId_PostsOnlyRowsTheCallerSees(string async)
    {
        var ownRow = await AddRowAsync(Alice);
        var otherRow = await AddRowAsync("bob");
        var post = await CreateVersionWithEditsAsync(ownRow, otherRow) + "/post";
        await ShowAliceOnlyHerRowsAsync();

        var otherByAlice = await PostRowAsync(_aliceToken, post, (otherRow, async));
        var ownByAlice = await PostRowAsync(_aliceToken, post, (ownRow, async));
        var otherByAdmin = await PostRowAsync(null, post, (otherRow, async));

        _serviceMetadataId.Should().NotBe(ServiceName);
        AppliedChangesOf(otherByAlice).Should().Be(0, otherByAlice);
        otherByAlice.Should().ContainAny("\"code\":403", "\"status\":\"failed\"");
        AppliedChangesOf(ownByAlice).Should().Be(1, ownByAlice);
        AppliedChangesOf(otherByAdmin).Should().Be(1, otherByAdmin);
    }

    [IntegrationTheory]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/post")]
    [InlineData("false")]
    [InlineData("true")]
    public async Task FullPost_BranchContainsRowOutsideCallerRlsScope_IsRefusedForCallerAndAllowedForAdmin(string async)
    {
        var ownRow = await AddRowAsync(Alice);
        var otherRow = await AddRowAsync("bob");
        var mixedPost = await CreateVersionWithEditsAsync(ownRow, otherRow) + "/post";
        await ShowAliceOnlyHerRowsAsync();

        var mixedByAlice = await PostFullAsync(_aliceToken, mixedPost, async);
        var mixedByAdmin = await PostFullAsync(null, mixedPost, async);
        var ownOnlyPost = await CreateVersionWithEditsAsync(ownRow) + "/post";
        var ownByAlice = await PostFullAsync(_aliceToken, ownOnlyPost, async);

        AppliedChangesOf(mixedByAlice).Should().Be(0, mixedByAlice);
        mixedByAlice.Should().ContainAny("\"code\":403", "\"status\":\"failed\"");
        AppliedChangesOf(mixedByAdmin).Should().Be(2, mixedByAdmin);
        AppliedChangesOf(ownByAlice).Should().Be(1, ownByAlice);
    }

    private async Task<string> PostFullAsync(string? token, string post, string async)
        => await PollIfAsyncAsync(token, await SendFormAsync(token, post, ("async", async)));

    private async Task<string> CreateVersionWithEditsAsync(params long[] rows)
    {
        var versionManagement = $"/rest/services/{_serviceMetadataId}/VersionManagementServer";
        using var created = JsonDocument.Parse(await SendFormAsync(
            _aliceToken, versionManagement + "/create",
            ("versionName", $"post_rows_{Guid.NewGuid():N}"), ("accessPermission", "private")));
        var version = created.RootElement.GetProperty("versionInfo").GetProperty("versionGuid").GetString()!;
        var updates = JsonSerializer.Serialize(rows.Select(static objectid => new { attributes = new { objectid, description = "branch" } }));
        (await EditAsync(_aliceToken, ("updates", updates), ("gdbVersion", version))).Should().NotContain("\"success\":false").And.NotContain("\"error\"");
        return $"{versionManagement}/versions/{version}";
    }

    private async Task ShowAliceOnlyHerRowsAsync()
    {
        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var layer = snapshot.Graph.Publications.Single(layer => layer.ServiceId == _serviceMetadataId && layer.LayerIndex == 0);
        _policy = await _fixture.GetService<IRlsPolicyStore>().CreatePolicyAsync(new RlsPolicy
        {
            Role = RestrictedRole,
            Service = ServiceName,
            Layer = snapshot.Index.ResourcesById[layer.ResourceId].Metadata.Name,
            Attribute = "name",
            ClaimType = "display_name",
        });
    }

    private async Task<string> PostRowAsync(string? token, string post, (long ObjectId, string Async) row)
        => await PollIfAsyncAsync(token, await SendFormAsync(
            token, post, ("rows", $"[{{\"layerId\":0,\"objectId\":{row.ObjectId}}}]"), ("async", row.Async)));

    private async Task<string> PollIfAsyncAsync(string? token, string body)
    {
        using var answer = JsonDocument.Parse(body);
        if (!answer.RootElement.TryGetProperty("statusUrl", out var status))
        {
            return body;
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        do
        {
            await Task.Delay(100, timeout.Token);
            using var request = new HttpRequestMessage(HttpMethod.Get, status.GetString());
            body = await SendAsync(token, request);
        }
        while (body.Contains("\"status\":\"pending\"") || body.Contains("\"status\":\"running\""));

        return body;
    }

    private static int AppliedChangesOf(string body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.TryGetProperty("appliedChanges", out var applied) && applied.ValueKind == JsonValueKind.Number
            ? applied.GetInt32()
            : 0;
    }

    private async Task<long> AddRowAsync(string name)
    {
        var body = await EditAsync(null, ("adds", JsonSerializer.Serialize(new[] { new { attributes = new { name } } })));
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("addResults")[0].GetProperty("objectId").GetInt64();
    }

    private Task<string> EditAsync(string? token, params (string Key, string Value)[] fields)
        => SendFormAsync(token, $"/rest/services/{ServiceName}/FeatureServer/0/applyEdits", fields);

    private async Task<string> SendFormAsync(string? token, string url, params (string Key, string Value)[] fields)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(
                fields.Append(("f", "json")).Select(static field => new KeyValuePair<string, string>(field.Item1, field.Item2))),
        };
        return await SendAsync(token, request);
    }

    // Without a token the request is the administrator's.
    private async Task<string> SendAsync(string? token, HttpRequestMessage request)
    {
        using var client = token is null ? _fixture.CreateAdminClient() : _fixture.CreateClient();
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Referrer = new Uri(Referer);
        }

        using var response = await client.SendAsync(request);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<string> IssueAliceTokenAsync()
        => (await _fixture.GetService<IPortalTokenIssuer>().IssueAsync(
            new PortalTokenIssueRequest(
                Alice,
                Alice,
                TenantId: null,
                Roles: ["data-editor:" + ServiceName, "data-editor:" + WebAppFixture.TestServiceId, RestrictedRole],
                PortalTokenClientType.Referer,
                Referer,
                DateTimeOffset.UtcNow.AddMinutes(30)),
            CancellationToken.None)).Token;
}
