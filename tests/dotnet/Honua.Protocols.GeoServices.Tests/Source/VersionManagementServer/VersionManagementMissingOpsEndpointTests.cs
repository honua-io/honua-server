// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.VersionManagementServer;

[Collection("Database")]
[Protocol(TestProtocols.VersionManagementServer)]
public sealed partial class VersionManagementMissingOpsEndpointTests
    : IClassFixture<VersionManagementServerEndpointTests.VersioningHost>, IAsyncLifetime
{
    private const string ServiceBase = "/rest/services/" + WebAppFixture.TestServiceId + "/VersionManagementServer";
    private const string DefaultVersionGuid = "{BD3F4817-9A00-41AC-B0CC-58F78DBAE0A1}";

    private readonly VersionManagementServerEndpointTests.VersioningHost _host;
    private readonly WebAppFixture _fixture;

    public VersionManagementMissingOpsEndpointTests(VersionManagementServerEndpointTests.VersioningHost host)
    {
        _host = host;
        _fixture = host.Application;
    }

    public Task InitializeAsync() => _host.RestoreSeededStateAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/differences")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "differences")]
    public async Task Differences_ReturnsFilteredPagedChanges_AndRejectsNegativeMoment()
    {
        var versionGuid = await CreateVersionGuidAsync($"diff_{Guid.NewGuid():N}");
        await InsertOverlayEditAsync(new OverlayEditSeed { VersionId = Guid.Parse(versionGuid), LayerId = 0, ObjectId = 1001, AttributesJson = "{\"name\":\"one\"}" });
        await InsertOverlayEditAsync(new OverlayEditSeed { VersionId = Guid.Parse(versionGuid), LayerId = 0, ObjectId = 1002, AttributesJson = "{\"name\":\"two\"}" });

        using var bad = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{versionGuid}/differences",
            ("moment", "-1"), ("f", "json"));
        await bad.AssertGeoServicesErrorAsync(400);

        using var page = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{versionGuid}/differences",
            ("differenceType", "inserts"),
            ("layers", "0"),
            ("resultRecordCount", "1"),
            ("f", "json"));
        page.StatusCode.Should().Be(HttpStatusCode.OK, await page.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await page.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("totalCount").GetInt32().Should().Be(2);
        doc.RootElement.GetProperty("exceededTransferLimit").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("differences").GetArrayLength().Should().Be(1);

        using var defaultDiff = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{DefaultVersionGuid}/differences",
            ("f", "json"));
        defaultDiff.StatusCode.Should().Be(HttpStatusCode.OK);
        using var defaultDoc = JsonDocument.Parse(await defaultDiff.Content.ReadAsStringAsync());
        defaultDoc.RootElement.GetProperty("differences").GetArrayLength().Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/restoreRows")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "restoreRows")]
    public async Task RestoreRows_RemovesBranchInsert_AndValidatesPayload()
    {
        var versionGuid = await CreateVersionGuidAsync($"restore_{Guid.NewGuid():N}");
        await InsertOverlayEditAsync(new OverlayEditSeed { VersionId = Guid.Parse(versionGuid), LayerId = 0, ObjectId = 2001, AttributesJson = "{\"name\":\"inserted\"}" });

        using var invalid = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{versionGuid}/restoreRows",
            ("rows", "not-json"), ("f", "json"));
        await invalid.AssertGeoServicesErrorAsync(400);

        using var restored = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{versionGuid}/restoreRows",
            ("rows", "[{\"layerId\":0,\"objectId\":2001}]"),
            ("f", "json"));
        var body = await restored.Content.ReadAsStringAsync();
        restored.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("restoredCount").GetInt32().Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/startReading")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/startEditing")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/purgeLock")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "purgeLock")]
    public async Task SessionsAndPurgeLock_PersistSessionTokensAndClearLocks()
    {
        var versionGuid = await CreateVersionGuidAsync($"purge_{Guid.NewGuid():N}");

        using var read = await PostFormAsync($"{ServiceBase}/versions/{versionGuid}/startReading", ("f", "json"));
        var readBody = await read.Content.ReadAsStringAsync();
        read.StatusCode.Should().Be(HttpStatusCode.OK, readBody);
        using var readDoc = JsonDocument.Parse(readBody);
        readDoc.RootElement.TryGetProperty("sessionId", out var readSid).Should().BeTrue();
        Guid.TryParse(readSid.GetString(), out _).Should().BeTrue();

        using var edit = await PostFormAsync($"{ServiceBase}/versions/{versionGuid}/startEditing", ("f", "json"));
        var editBody = await edit.Content.ReadAsStringAsync();
        edit.StatusCode.Should().Be(HttpStatusCode.OK, editBody);
        using var editDoc = JsonDocument.Parse(editBody);
        editDoc.RootElement.TryGetProperty("sessionId", out var editSid).Should().BeTrue();
        Guid.TryParse(editSid.GetString(), out _).Should().BeTrue();

        using var purge = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{versionGuid}/purgeLock",
            ("f", "json"));
        var purgeBody = await purge.Content.ReadAsStringAsync();
        purge.StatusCode.Should().Be(HttpStatusCode.OK, purgeBody);
        using var purgeDoc = JsonDocument.Parse(purgeBody);
        purgeDoc.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
        purgeDoc.RootElement.GetProperty("purgedSessionCount").GetInt32().Should().Be(2);
        purgeDoc.RootElement.GetProperty("lockReleased").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/startEditing")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/reconcile")]
    public async Task Reconcile_WithOwnEditSessionUnderResolvedOwner_DoesNotSelfLock()
    {
        await using var fixture = CreateSubjectOnlyFixture();
        await fixture.InitializeAsync();
        using var client = fixture.CreateClient();
        using var createForm = Form(("versionName", $"selflock_{Guid.NewGuid():N}"), ("accessPermission", "public"), ("f", "json"));
        using var create = await client.PostAsync($"{ServiceBase}/create", createForm);
        var createBody = await create.Content.ReadAsStringAsync();
        create.StatusCode.Should().Be(HttpStatusCode.OK, createBody);
        createBody.Should().NotContain("\"error\"");
        using var doc = JsonDocument.Parse(createBody);
        var versionGuid = doc.RootElement.GetProperty("versionInfo").GetProperty("versionGuid").GetString()!;

        using var editForm = Form(("f", "json"));
        using var edit = await client.PostAsync($"{ServiceBase}/versions/{versionGuid}/startEditing", editForm);
        edit.StatusCode.Should().Be(HttpStatusCode.OK, await edit.Content.ReadAsStringAsync());

        using var reconcileForm = Form(("f", "json"));
        using var reconcile = await client.PostAsync($"{ServiceBase}/versions/{versionGuid}/reconcile", reconcileForm);
        var reconcileBody = await reconcile.Content.ReadAsStringAsync();
        reconcile.StatusCode.Should().Be(HttpStatusCode.OK, reconcileBody);
        reconcileBody.Should().NotContain("\"error\"");
    }

    private static WebAppFixture CreateSubjectOnlyFixture() =>
        new WebAppFixture().WithTestLicense(HonuaEdition.Enterprise).ConfigureWebHost(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.ConfigureTestServices(services =>
            {
                services.AddAuthentication()
                    .AddScheme<AuthenticationSchemeOptions, SubjectOnlyAuthHandler>(SubjectOnlyAuthHandler.SchemeName, _ => { });
                services.PostConfigureAll<AuthenticationOptions>(options =>
                {
                    options.DefaultAuthenticateScheme = SubjectOnlyAuthHandler.SchemeName;
                    options.DefaultChallengeScheme = SubjectOnlyAuthHandler.SchemeName;
                    options.DefaultScheme = SubjectOnlyAuthHandler.SchemeName;
                });
            });
        });

    private static FormUrlEncodedContent Form(params (string Key, string Value)[] fields) =>
        new(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));

    private sealed class SubjectOnlyAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "SubjectOnlyTest";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "sub-alice"), new Claim(ClaimTypes.Role, "admin")],
                SchemeName);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
        }
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/create")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/alter")]
    public async Task AccessPermission_InvalidValue_Returns400OnCreateAndAlter()
    {
        using var badCreate = await PostFormAsync(
            $"{ServiceBase}/create",
            ("versionName", $"bad_access_{Guid.NewGuid():N}"),
            ("accessPermission", "world"),
            ("f", "json"));
        await badCreate.AssertGeoServicesErrorAsync(400);

        var versionGuid = await CreateVersionGuidAsync($"valid_access_{Guid.NewGuid():N}");
        using var badAlter = await PostFormAsync(
            $"{ServiceBase}/versions/{versionGuid}/alter",
            ("accessPermission", "everyone"),
            ("f", "json"));
        await badAlter.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/delete")]
    public async Task CrossServiceVersion_IsHiddenAsNotFound()
    {
        var versionId = Guid.NewGuid();
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO honua.gdb_versions (version_id, version_name, owner, access, service_id)
            VALUES (@id, @name, 'admin', 2, 'other-service');
            """, connection);
        cmd.Parameters.AddWithValue("id", versionId);
        cmd.Parameters.AddWithValue("name", $"other_{Guid.NewGuid():N}");
        await cmd.ExecuteNonQueryAsync();

        using var response = await PostFormAsync(
            $"{ServiceBase}/versions/{versionId:B}/delete", ("f", "json"));
        await response.AssertGeoServicesErrorAsync(404);
    }

    private async Task<string> CreateVersionGuidAsync(string name)
    {
        using var response = await PostFormAsync(
            $"{ServiceBase}/create",
            ("versionName", name),
            ("accessPermission", "private"),
            ("f", "json"));
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("versionInfo").GetProperty("versionGuid").GetString()!;
    }

    private readonly record struct OverlayEditSeed
    {
        public required Guid VersionId { get; init; }
        public required int LayerId { get; init; }
        public required long ObjectId { get; init; }
        public required string AttributesJson { get; init; }
    }

    private async Task InsertOverlayEditAsync(OverlayEditSeed seed)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO honua.version_edits (version_id, layer_id, objectid, operation, geometry, attributes)
            VALUES (@vid, @lid, @oid, 1, ST_SetSRID(ST_Point(1, 2), 4326), @attrs::jsonb);
            """, connection);
        cmd.Parameters.AddWithValue("vid", seed.VersionId);
        cmd.Parameters.AddWithValue("lid", seed.LayerId);
        cmd.Parameters.AddWithValue("oid", seed.ObjectId);
        cmd.Parameters.AddWithValue("attrs", seed.AttributesJson);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<HttpResponseMessage> PostFormAsync(string url, params (string Key, string Value)[] fields)
    {
        using var content = new FormUrlEncodedContent(
            fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));
        return await _fixture.Client.PostAsync(url, content);
    }
}
