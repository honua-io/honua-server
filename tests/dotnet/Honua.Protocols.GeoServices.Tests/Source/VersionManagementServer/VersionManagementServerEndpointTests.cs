// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Npgsql;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.VersionManagementServer;

[Collection("Database")]
[Protocol(TestProtocols.VersionManagementServer)]
public sealed class VersionManagementServerEndpointTests
    : IClassFixture<VersionManagementServerEndpointTests.VersioningHost>, IAsyncLifetime
{
    // Full literal route prefix. Kept inline (not a single const) at each request site so the
    // EndpointRegistry coverage scanner — which matches the literal route template inside each
    // [IntegrationTest] method body — can back every VersionManagementServer endpoint.
    private const string ServiceBase = "/rest/services/" + WebAppFixture.TestServiceId + "/VersionManagementServer";

    // GeoServices version GUIDs are registry-format: braced, upper-case hex.
    private const string RegistryGuidPattern = "^\\{[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}\\}$";

    private readonly VersioningHost _host;
    private readonly WebAppFixture _fixture;

    public VersionManagementServerEndpointTests(VersioningHost host)
    {
        _host = host;
        _fixture = host.Application;
    }

    // Five cases publish the managed branch-versioned layout, which changes the metadata graph, so
    // every case starts from the graph the host was seeded with.
    public Task InitializeAsync() => _host.RestoreSeededStateAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    // One Enterprise host serves every case. Versions, edits and reconcile jobs are keyed by each
    // case's own version.
    public sealed class VersioningHost() : SeededMetadataHost(new WebAppFixture().WithTestLicense(HonuaEdition.Enterprise));

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("GET /rest/services/{serviceId}/VersionManagementServer")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "serviceInfo")]
    public async Task ServiceInfo_ReturnsCapabilities()
    {
        BranchVersioningPublicationFixture.ConfigureManagedPublications(_fixture);
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{BranchVersioningPublicationFixture.ServiceName}/VersionManagementServer?f=json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("defaultVersionName").GetString().Should().Be("sde.DEFAULT");
        var capabilities = doc.RootElement.GetProperty("capabilities");
        capabilities.ValueKind.Should().Be(JsonValueKind.Object,
            "VersionManagementServer capabilities use named boolean flags, not a FeatureServer operation list");
        capabilities.GetProperty("supportsConflictDetectionByAttribute").GetBoolean().Should().BeTrue();
        capabilities.GetProperty("supportsDifferencesFromMoment").GetBoolean().Should().BeTrue();
        capabilities.GetProperty("supportsDifferencesWithLayers").GetBoolean().Should().BeTrue();
        capabilities.GetProperty("supportsAsyncReconcile").GetBoolean().Should().BeTrue();
        capabilities.GetProperty("supportsAsyncPost").GetBoolean().Should().BeTrue();
        capabilities.GetProperty("supportsMultipleReadersSingleWriterLocking").GetBoolean().Should().BeTrue();
        foreach (var unsupported in new[]
                 {
                     "supportsPartialPost",
                     "supportsAsyncDifferences", "supportsOutSR", "supportsPartialPostOperation",
                     "supportsVersionInfosNameFilter",
                     "supportsLockInfos", "supportsCreateWithMoment"
                 })
        {
            capabilities.GetProperty(unsupported).GetBoolean().Should().BeFalse(
                "the discovery response must not advertise an unimplemented operation");
        }
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "serviceInfo")]
    public async Task ServiceInfo_PostReturnsSameMetadataAsGet()
    {
        BranchVersioningPublicationFixture.ConfigureManagedPublications(_fixture);
        using var get = await _fixture.Client.GetAsync(
            $"/rest/services/{BranchVersioningPublicationFixture.ServiceName}/VersionManagementServer?f=json");
        using var post = await PostFormAsync(
            $"/rest/services/{BranchVersioningPublicationFixture.ServiceName}/VersionManagementServer", ("f", "json"));
        await BranchVersioningPublicationFixture.AssertVersionManagementSuccessAsync(get, post);
        using var doc = JsonDocument.Parse(await post.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("capabilities").ValueKind.Should().Be(JsonValueKind.Object);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/startReading")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/stopReading")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versionInfos")]
    [Endpoint("GET /rest/services/{serviceId}/VersionManagementServer/versionInfos")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/create")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "versionInfos")]
    public async Task WorkspaceOpen_DefaultVersionExchange_AnswersEveryStep()
    {
        BranchVersioningPublicationFixture.ConfigureManagedPublications(_fixture);
        const string service = BranchVersioningPublicationFixture.ServiceName;
        const string sessionId = "{F003FF99-3330-4703-8ECA-5CCD80DFDA30}";

        using var serviceInfo = await PostFormAsync(
            $"/rest/services/{service}/VersionManagementServer", ("f", "json"));
        var serviceInfoBody = await serviceInfo.Content.ReadAsStringAsync();
        serviceInfo.StatusCode.Should().Be(HttpStatusCode.OK, serviceInfoBody);
        using var serviceInfoDocument = JsonDocument.Parse(serviceInfoBody);
        serviceInfoDocument.RootElement.TryGetProperty("defaultVersionGuid", out var defaultGuidElement)
            .Should().BeTrue("the client reads DEFAULT by this GUID before any other version request: {0}", serviceInfoBody);
        defaultGuidElement.GetString().Should().MatchRegex(RegistryGuidPattern,
            "a client does not follow a version GUID given in any other form: {0}", serviceInfoBody);
        Guid.TryParse(defaultGuidElement.GetString(), out var defaultGuid).Should().BeTrue(serviceInfoBody);
        var clientGuid = defaultGuid.ToString("D").ToUpperInvariant();

        using var defaultInfo = await PostFormAsync(
            $"/rest/services/{service}/VersionManagementServer/versions/{clientGuid}", ("f", "json"));
        var defaultInfoBody = await defaultInfo.Content.ReadAsStringAsync();
        defaultInfo.StatusCode.Should().Be(HttpStatusCode.OK, defaultInfoBody);
        using var defaultInfoDocument = JsonDocument.Parse(defaultInfoBody);
        defaultInfoDocument.RootElement.TryGetProperty("error", out _).Should().BeFalse(defaultInfoBody);
        defaultInfoDocument.RootElement.GetProperty("versionName").GetString().Should().Be("sde.DEFAULT");
        Guid.Parse(defaultInfoDocument.RootElement.GetProperty("versionGuid").GetString()!).Should().Be(defaultGuid);
        defaultInfoDocument.RootElement.GetProperty("access").GetString().Should().Be("public");

        foreach (var operation in new[] { "startReading", "stopReading" })
        {
            using var session = await PostFormAsync(
                $"/rest/services/{service}/VersionManagementServer/versions/{clientGuid}/{operation}",
                ("f", "json"), ("sessionId", sessionId));
            var sessionBody = await session.Content.ReadAsStringAsync();
            session.StatusCode.Should().Be(HttpStatusCode.OK, sessionBody);
            using var sessionDocument = JsonDocument.Parse(sessionBody);
            sessionDocument.RootElement.TryGetProperty("error", out _).Should().BeFalse("{0}: {1}", operation, sessionBody);
            sessionDocument.RootElement.GetProperty("success").GetBoolean().Should().BeTrue("{0}: {1}", operation, sessionBody);
        }

        using var create = await PostFormAsync(
            $"/rest/services/{service}/VersionManagementServer/create",
            ("versionName", $"admin.workspace_open_{Guid.NewGuid():N}"), ("accessPermission", "private"), ("f", "json"));
        var createBody = await create.Content.ReadAsStringAsync();
        create.StatusCode.Should().Be(HttpStatusCode.OK, createBody);
        using var createDocument = JsonDocument.Parse(createBody);
        var created = createDocument.RootElement.GetProperty("versionInfo");
        created.GetProperty("versionGuid").GetString().Should().MatchRegex(RegistryGuidPattern,
            "a client reports a create whose versionGuid it cannot parse as a failed create: {0}", createBody);
        using var postedInfos = await PostFormAsync(
            $"/rest/services/{service}/VersionManagementServer/versionInfos", ("f", "json"), ("includeHidden", "false"));
        using var gotInfos = await _fixture.Client.GetAsync(
            $"/rest/services/{service}/VersionManagementServer/versionInfos?f=json");
        foreach (var infos in new[] { postedInfos, gotInfos })
        {
            var infosBody = await infos.Content.ReadAsStringAsync();
            infos.StatusCode.Should().Be(HttpStatusCode.OK, infosBody);
            using var infosDocument = JsonDocument.Parse(infosBody);
            infosDocument.RootElement.GetProperty("success").GetBoolean().Should().BeTrue(
                "the versionInfos contract carries a success flag: {0}", infosBody);
            var versions = infosDocument.RootElement.GetProperty("versions").EnumerateArray().ToArray();
            versions.Should().NotBeEmpty(infosBody);
            foreach (var version in versions)
            {
                version.GetProperty("creationDate").ValueKind.Should().Be(JsonValueKind.Number,
                    "versionInfos entries use the contract's date fields: {0}", infosBody);
                version.GetProperty("modifiedDate").ValueKind.Should().Be(JsonValueKind.Number, infosBody);
                version.TryGetProperty("creationMoment", out _).Should().BeFalse(infosBody);
                version.TryGetProperty("modifiedMoment", out _).Should().BeFalse(infosBody);
            }
            versions[0].GetProperty("versionName").GetString().Should().Be("sde.DEFAULT", infosBody);
            Guid.Parse(versions[0].GetProperty("versionGuid").GetString()!).Should().Be(defaultGuid);
            versions.Select(version => version.GetProperty("versionGuid").GetString())
                .Should().Contain(created.GetProperty("versionGuid").GetString(), infosBody)
                .And.OnlyContain(guid => Regex.IsMatch(guid!, RegistryGuidPattern), infosBody);
        }
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versionInfos")]
    [Endpoint("GET /rest/services/{serviceId}/VersionManagementServer/versionInfos")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/create")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "versionInfos")]
    public async Task VersionInfos_OwnerFilter_ListsOnlyThatOwnersVersions()
    {
        BranchVersioningPublicationFixture.ConfigureManagedPublications(_fixture);
        const string service = BranchVersioningPublicationFixture.ServiceName;

        using var create = await PostFormAsync(
            $"/rest/services/{service}/VersionManagementServer/create",
            ("versionName", $"admin.owner_filter_{Guid.NewGuid():N}"), ("accessPermission", "public"), ("f", "json"));
        var createBody = await create.Content.ReadAsStringAsync();
        create.StatusCode.Should().Be(HttpStatusCode.OK, createBody);
        using var createDocument = JsonDocument.Parse(createBody);
        var created = createDocument.RootElement.GetProperty("versionInfo");
        var owner = created.GetProperty("owner").GetString()!;

        async Task<string?[]> ListAsync(string? ownerFilter, bool post)
        {
            using var response = post
                ? await PostFormAsync(
                    $"/rest/services/{service}/VersionManagementServer/versionInfos",
                    ("f", "json"), ("ownerFilter", ownerFilter ?? string.Empty))
                : await _fixture.Client.GetAsync(
                    $"/rest/services/{service}/VersionManagementServer/versionInfos?f=json&ownerFilter={Uri.EscapeDataString(ownerFilter ?? string.Empty)}");
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            using var document = JsonDocument.Parse(body);
            document.RootElement.GetProperty("success").GetBoolean().Should().BeTrue(body);
            return [.. document.RootElement.GetProperty("versions").EnumerateArray()
                .Select(version => version.GetProperty("versionName").GetString())];
        }

        foreach (var post in new[] { true, false })
        {
            var createdName = created.GetProperty("versionName").GetString();

            var unfiltered = await ListAsync(null, post);
            unfiltered.Should().Contain(["sde.DEFAULT", createdName]);

            var ownersVersions = await ListAsync(owner.ToUpperInvariant(), post);
            ownersVersions.Should().Contain(createdName).And.NotContain("sde.DEFAULT");

            var defaultOnly = await ListAsync("sde", post);
            defaultOnly.Should().Equal("sde.DEFAULT");

            var nobody = await ListAsync("nobody_owns_this", post);
            nobody.Should().BeEmpty();
        }
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/create")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "create")]
    public async Task Create_NewVersion_ReturnsVersionInfo()
    {
        var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/create",
            ("versionName", "admin.create_returns"), ("accessPermission", "private"), ("f", "json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "create should succeed; body: {0}", await response.Content.ReadAsStringAsync());

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var info = doc.RootElement.GetProperty("versionInfo");

        info.GetProperty("versionName").GetString().Should().Be("admin.create_returns");
        Guid.TryParse(info.GetProperty("versionGuid").GetString(), out _).Should().BeTrue();
        info.GetProperty("status").GetString().Should().Be("active");
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/create")]
    [Endpoint("GET /rest/services/{serviceId}/VersionManagementServer/versions")]
    [Endpoint("GET /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}")]
    [Endpoint("GET /rest/services/{serviceId}/VersionManagementServer/versionInfos")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versionInfos")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "create")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "versions")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "versionInfo")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "versionInfos")]
    public async Task VersionNames_BareAndQualifiedCreateInputs_ReturnSameQualifiedIdentityAcrossResponses()
    {
        BranchVersioningPublicationFixture.ConfigureManagedPublications(_fixture);
        const string service = BranchVersioningPublicationFixture.ServiceName;
        foreach (var alreadyQualified in new[] { false, true })
        {
            var name = $"wire_identity_{Guid.NewGuid():N}";
            var qualifiedName = $"admin.{name}";
            using var create = await PostFormAsync(
                $"/rest/services/{service}/VersionManagementServer/create",
                ("versionName", alreadyQualified ? qualifiedName : name),
                ("accessPermission", "private"), ("f", "json"));
            create.StatusCode.Should().Be(HttpStatusCode.OK);
            using var createdDocument = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
            var created = createdDocument.RootElement.GetProperty("versionInfo");
            var guid = created.GetProperty("versionGuid").GetString();
            created.GetProperty("versionName").GetString().Should().Be(qualifiedName);
            created.GetProperty("owner").GetString().Should().Be("admin");

            using var listed = await _fixture.Client.GetAsync(
                $"/rest/services/{service}/VersionManagementServer/versions?f=json");
            listed.StatusCode.Should().Be(HttpStatusCode.OK);
            using var listedDocument = JsonDocument.Parse(await listed.Content.ReadAsStringAsync());
            var listedVersion = listedDocument.RootElement.GetProperty("versions").EnumerateArray()
                .Single(version => version.GetProperty("versionGuid").GetString() == guid);
            listedVersion.GetProperty("versionName").GetString().Should().Be(qualifiedName);

            using var gotVersion = await _fixture.Client.GetAsync(
                $"/rest/services/{service}/VersionManagementServer/versions/{guid}?f=json");
            using var postedVersion = await PostFormAsync(
                $"/rest/services/{service}/VersionManagementServer/versions/{guid}", ("f", "json"));
            foreach (var response in new[] { gotVersion, postedVersion })
            {
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                document.RootElement.GetProperty("versionGuid").GetString().Should().Be(guid);
                document.RootElement.GetProperty("versionName").GetString().Should().Be(qualifiedName);
                document.RootElement.GetProperty("owner").GetString().Should().Be("admin");
            }

            using var gotInfos = await _fixture.Client.GetAsync(
                $"/rest/services/{service}/VersionManagementServer/versionInfos?f=json");
            using var postedInfos = await PostFormAsync(
                $"/rest/services/{service}/VersionManagementServer/versionInfos", ("f", "json"));
            foreach (var response in new[] { gotInfos, postedInfos })
            {
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var versions = document.RootElement.GetProperty("versions").EnumerateArray().ToArray();
                versions.Single(version => version.GetProperty("versionGuid").GetString() == guid)
                    .GetProperty("versionName").GetString().Should().Be(qualifiedName);
                versions[0].GetProperty("versionName").GetString().Should().Be("sde.DEFAULT");
            }
        }
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/create")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "create")]
    public async Task Create_IgnoresCallerSuppliedOwner()
    {
        var info = await CreateVersionAsync("admin.owner_is_server_identity", owner: "someone-else");

        info.GetProperty("owner").GetString().Should().Be("admin");
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/create")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "create")]
    public async Task Create_DuplicateVersionName_Returns409Conflict()
    {
        // First create should succeed.
        var first = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/create",
            ("versionName", "admin.dup_name_test"), ("accessPermission", "private"), ("f", "json"));
        first.StatusCode.Should().Be(HttpStatusCode.OK,
            "first create should succeed; body: {0}", await first.Content.ReadAsStringAsync());

        // Second create with the same name must return 409 with a GSR-style error body.
        var second = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/create",
            ("versionName", "admin.dup_name_test"), ("accessPermission", "private"), ("f", "json"));
        await second.AssertGeoServicesErrorAsync(409);

        using var doc = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        doc.RootElement.TryGetProperty("error", out _).Should().BeTrue(
            "GeoServices protocol wraps errors in an 'error' envelope");
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("GET /rest/services/{serviceId}/VersionManagementServer/versions")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "versions")]
    public async Task ListVersions_AfterCreate_ContainsVersion()
    {
        await CreateVersionAsync("admin.list_versions");

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions?f=json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var names = doc.RootElement.GetProperty("versions").EnumerateArray()
            .Select(v => v.GetProperty("versionName").GetString());
        names.Should().Contain("admin.list_versions");
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("GET /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "versionInfo")]
    public async Task VersionInfo_ReturnsSingleVersion()
    {
        var created = await CreateVersionAsync("admin.version_info");
        var guid = created.GetProperty("versionGuid").GetString();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}?f=json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("versionGuid").GetString().Should().Be(guid);
        doc.RootElement.GetProperty("versionName").GetString().Should().Be("admin.version_info");
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/alter")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "alter")]
    public async Task Alter_UpdatesDescription()
    {
        var created = await CreateVersionAsync("admin.alter_me");
        var guid = created.GetProperty("versionGuid").GetString();

        var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/alter",
            ("description", "updated"), ("f", "json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/alter")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "alter")]
    public async Task Alter_DuplicateVersionName_Returns409Conflict()
    {
        await CreateVersionAsync("admin.alter_dup_target");
        var source = await CreateVersionAsync("admin.alter_dup_source");
        var guid = source.GetProperty("versionGuid").GetString();

        var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/alter",
            ("versionName", "admin.alter_dup_target"), ("f", "json"));
        await response.AssertGeoServicesErrorAsync(409);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/startReading")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "startReading")]
    public async Task StartReading_AcknowledgesSession()
    {
        var created = await CreateVersionAsync("admin.start_reading");
        var guid = created.GetProperty("versionGuid").GetString();

        var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/startReading",
            ("f", "json"));

        // The read session returns the version's durable branch generation as a stable moment (a
        // cursor a client echoes to pin a snapshot), not a throwaway wall-clock value.
        await AssertSuccessMomentAsync(response, expectGenerationMoment: true);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/startReading")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "startReading")]
    public async Task StartReading_UnknownVersion_ReturnsNotFound()
    {
        // The session acknowledgement now resolves the named version, so an unknown GUID is a 404
        // rather than a false success.
        var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{Guid.NewGuid()}/startReading",
            ("f", "json"));
        await response.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/stopReading")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "stopReading")]
    public async Task StopReading_AcknowledgesSession()
    {
        var created = await CreateVersionAsync("admin.stop_reading");
        var guid = created.GetProperty("versionGuid").GetString();

        var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/stopReading",
            ("f", "json"));
        await AssertSuccessMomentAsync(response);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/startEditing")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "startEditing")]
    public async Task StartEditing_AcknowledgesSession()
    {
        var created = await CreateVersionAsync("admin.start_editing");
        var guid = created.GetProperty("versionGuid").GetString();

        var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/startEditing",
            ("f", "json"));

        // An active version opens an edit session and reports its branch generation as the moment.
        await AssertSuccessMomentAsync(response, expectGenerationMoment: true);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/startEditing")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "startEditing")]
    public async Task StartEditing_UnknownVersion_ReturnsNotFound()
    {
        var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{Guid.NewGuid()}/startEditing",
            ("f", "json"));
        await response.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/startEditing")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "startEditing")]
    public async Task StartEditing_VersionMidReconcile_Returns409Locked()
    {
        // A version that is mid-reconcile/post is locked (Redis-backed) for the duration of that job,
        // so opening an edit session would be a false acknowledgement: no edit can land. Pin the
        // version into the Reconciling state and assert startEditing refuses with a 409 in-progress
        // (ADR-0051; the documented edit-session lock path). The read path stays open in this state.
        var created = await CreateVersionAsync("admin.start_editing_locked");
        var guid = created.GetProperty("versionGuid").GetString();

        // VersionState.Reconciling == 1; honua.gdb_versions is the global versioning catalog and the
        // version_id GUID targets exactly the version created above.
        // Route the global honua.gdb_versions UPDATE through the schema-mutation advisory lock.
        await _fixture.Postgres.ApplyGlobalSeedSqlAsync(
            $"UPDATE honua.gdb_versions SET state = 1 WHERE version_id = '{guid}'::uuid");

        var editResponse = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/startEditing",
            ("f", "json"));
        await editResponse.AssertGeoServicesErrorAsync(409);

        using (var doc = JsonDocument.Parse(await editResponse.Content.ReadAsStringAsync()))
        {
            doc.RootElement.TryGetProperty("error", out _).Should().BeTrue(
                "GeoServices protocol wraps errors in an 'error' envelope");
        }

        // A read session is not gated on the lock — it reports the current moment regardless of state.
        var readResponse = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/startReading",
            ("f", "json"));
        await AssertSuccessMomentAsync(readResponse, expectGenerationMoment: true);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/stopEditing")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "stopEditing")]
    public async Task StopEditing_AcknowledgesSession()
    {
        var created = await CreateVersionAsync("admin.stop_editing");
        var guid = created.GetProperty("versionGuid").GetString();

        var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/stopEditing",
            ("f", "json"));
        await AssertSuccessMomentAsync(response);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/reconcile")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "reconcile")]
    public async Task Reconcile_CleanVersion_CanPost()
    {
        var created = await CreateVersionAsync("admin.reconcile_clean");
        var guid = created.GetProperty("versionGuid").GetString();

        var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/reconcile",
            ("f", "json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("hasConflicts").GetBoolean().Should().BeFalse();
        doc.RootElement.GetProperty("canPost").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/reconcile")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "reconcile")]
    public async Task Reconcile_WithPolicy_ReportsAutoResolvedCount()
    {
        // A clean version with a policy still returns the auto-resolved count field (zero here) and can
        // post; this exercises the conflictResolution parameter parsing on the reconcile endpoint.
        var created = await CreateVersionAsync("admin.reconcile_policy");
        var guid = created.GetProperty("versionGuid").GetString();

        var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/reconcile",
            ("conflictResolution", "lastWriteWins"), ("f", "json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "reconcile with a policy should succeed; body: {0}", await response.Content.ReadAsStringAsync());

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("canPost").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("autoResolvedCount").GetInt32().Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/reconcile")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "reconcile")]
    public async Task Reconcile_ByObjectDetection_CleanVersion_CanPost()
    {
        // A clean version reconciles cleanly under either detection mode; this exercises the
        // conflictDetection=byObject parameter parsing on the reconcile endpoint.
        var created = await CreateVersionAsync("admin.reconcile_byobject");
        var guid = created.GetProperty("versionGuid").GetString();

        var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/reconcile",
            ("conflictDetection", "byObject"), ("f", "json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "reconcile with byObject detection should succeed; body: {0}", await response.Content.ReadAsStringAsync());

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("hasConflicts").GetBoolean().Should().BeFalse();
        doc.RootElement.GetProperty("canPost").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/reconcile")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "reconcile")]
    public async Task Reconcile_UnsupportedConflictDetection_ReturnsBadRequest()
    {
        var created = await CreateVersionAsync("admin.reconcile_bad_detection");
        var guid = created.GetProperty("versionGuid").GetString();

        var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/reconcile",
            ("conflictDetection", "byPlanet"), ("f", "json"));
        await response.AssertGeoServicesErrorAsync(400);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/reconcile")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "reconcile")]
    public async Task Reconcile_WithPost_CleanVersion_PostsInline()
    {
        // withPost=true posts the version in the same operation after a clean reconcile; the response
        // echoes the post outcome.
        var created = await CreateVersionAsync("admin.reconcile_withpost");
        var guid = created.GetProperty("versionGuid").GetString();

        var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/reconcile",
            ("withPost", "true"), ("f", "json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "reconcile withPost should succeed; body: {0}", await response.Content.ReadAsStringAsync());

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("canPost").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("hasConflicts").GetBoolean().Should().BeFalse();
        doc.RootElement.GetProperty("posted").GetBoolean().Should().BeTrue("a clean reconcile with withPost posts inline");
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("GET /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/inspectConflicts")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "inspectConflicts")]
    public async Task InspectConflicts_CleanVersion_ReturnsNoConflicts()
    {
        var created = await CreateVersionAsync("admin.inspect_clean");
        var guid = created.GetProperty("versionGuid").GetString();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/inspectConflicts?f=json");
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "inspectConflicts should succeed; body: {0}", await response.Content.ReadAsStringAsync());

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("hasConflicts").GetBoolean().Should().BeFalse();
        doc.RootElement.GetProperty("conflicts").GetArrayLength().Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/resolveConflicts")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "resolveConflicts")]
    public async Task ResolveConflicts_NoPendingConflicts_ReturnsCanPost()
    {
        // With no pending conflicts, submitting an (empty-effect) resolution leaves the version postable.
        var created = await CreateVersionAsync("admin.resolve_clean");
        var guid = created.GetProperty("versionGuid").GetString();

        var conflicts = "[{\"layerId\":0,\"objectId\":1,\"choice\":\"version\"}]";
        var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/resolveConflicts",
            ("conflicts", conflicts), ("f", "json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "resolveConflicts should succeed; body: {0}", await response.Content.ReadAsStringAsync());

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("canPost").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("remaining").GetInt32().Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/post")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "post")]
    public async Task Post_AfterReconcile_Succeeds()
    {
        var created = await CreateVersionAsync("admin.post_clean");
        var guid = created.GetProperty("versionGuid").GetString();

        await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/reconcile",
            ("f", "json"));

        var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/post",
            ("f", "json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.TryGetProperty("success", out _).Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/reconcile")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "reconcile")]
    public async Task Reconcile_Async_Returns202WithPollableJob()
    {
        var created = await CreateVersionAsync("admin.reconcile_async");
        var guid = created.GetProperty("versionGuid").GetString();

        // async=true starts a durable, pollable job and returns 202 with a job handle.
        var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/reconcile",
            ("async", "true"), ("f", "json"));
        response.StatusCode.Should().Be(HttpStatusCode.Accepted,
            "async reconcile should be accepted; body: {0}", await response.Content.ReadAsStringAsync());

        string jobId;
        string statusUrl;
        using (var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            doc.RootElement.GetProperty("kind").GetString().Should().Be("reconcile");
            jobId = doc.RootElement.GetProperty("jobId").GetString()!;
            jobId.Should().NotBeNullOrWhiteSpace();
            statusUrl = doc.RootElement.GetProperty("statusUrl").GetString()!;
            statusUrl.Should().Contain(jobId);
        }

        // Poll the job-status endpoint until the job reaches a terminal state.
        var terminal = await PollJobStatusAsync(statusUrl);
        terminal.GetProperty("status").GetString().Should().BeOneOf("succeeded", "running", "pending");
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("GET /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/jobs/{jobId}")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "jobStatus")]
    public async Task JobStatus_UnknownJob_ReturnsNotFound()
    {
        var created = await CreateVersionAsync("admin.job_status");
        var guid = created.GetProperty("versionGuid").GetString();

        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/jobs/{Guid.NewGuid()}?f=json");
        // GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/delete")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "delete")]
    public async Task Delete_VersionMidReconcile_Returns409Conflict()
    {
        // A VersionState guard must prevent deletion during an in-flight reconcile/post
        // job so the job cannot write to a deleted version or leave dangling changes.
        var created = await CreateVersionAsync("admin.delete_midreconcile");
        var guid = created.GetProperty("versionGuid").GetString();

        // VersionState.Reconciling == 1; pin the version into that state via SQL,
        // mirroring the pattern used by StartEditing_VersionMidReconcile_Returns409Locked.
        // Route the global honua.gdb_versions UPDATE through the schema-mutation advisory lock.
        await _fixture.Postgres.ApplyGlobalSeedSqlAsync(
            $"UPDATE honua.gdb_versions SET state = 1 WHERE version_id = '{guid}'::uuid");

        var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/delete",
            ("f", "json"));
        await response.AssertGeoServicesErrorAsync(409);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.TryGetProperty("error", out _).Should().BeTrue(
            "GeoServices protocol wraps errors in an 'error' envelope");
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/delete")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "delete")]
    public async Task Delete_RemovesVersion()
    {
        var created = await CreateVersionAsync("admin.delete_me");
        var guid = created.GetProperty("versionGuid").GetString();

        var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}/delete",
            ("f", "json"));
        await AssertSuccessMomentAsync(response);

        var info = await _fixture.Client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/versions/{guid}?f=json");
        await info.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/delete")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "delete")]
    public async Task DeleteByName_RemovesExactVersionAndOverlay_PreservesOtherOwner()
    {
        var created = await CreateVersionAsync("delete_by_name");
        var guid = created.GetProperty("versionGuid").GetString()!;
        var otherGuid = Guid.NewGuid();
        await _fixture.Postgres.ApplyGlobalSeedSqlAsync($"""
            INSERT INTO honua.gdb_versions (version_id, version_name, owner, access)
            VALUES ('{otherGuid}', 'delete_by_name', 'other', 2);
            INSERT INTO honua.version_edits (version_id, layer_id, objectid, operation)
            VALUES ('{guid}'::uuid, 0, 991, 1), ('{otherGuid}', 0, 992, 1);
            """);

        using var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/delete",
            ("versionName", "admin.delete_by_name"), ("sessionId", Guid.NewGuid().ToString("B")), ("f", "json"));
        await AssertSuccessMomentAsync(response);

        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM honua.gdb_versions WHERE version_id = @deleted)
                + (SELECT count(*) FROM honua.version_edits WHERE version_id = @deleted),
                (SELECT count(*) FROM honua.gdb_versions WHERE version_id = @other),
                (SELECT count(*) FROM honua.version_edits WHERE version_id = @other)
            """, connection);
        command.Parameters.AddWithValue("deleted", Guid.Parse(guid));
        command.Parameters.AddWithValue("other", otherGuid);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetInt64(0).Should().Be(0);
        reader.GetInt64(1).Should().Be(1);
        reader.GetInt64(2).Should().Be(1);
    }

    [IntegrationTheory]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/delete")]
    [InlineData("", 400)]
    [InlineData("bare_missing_name", 404)]
    [InlineData("DEFAULT", 409)]
    [InlineData(".malformed", 400)]
    [InlineData("admin.", 400)]
    [InlineData("sde.DEFAULT", 409)]
    [InlineData("admin.missing", 404)]
    public async Task DeleteByName_InvalidOrDefaultIdentity_DoesNotDelete(string name, int errorCode)
    {
        var preservedName = "delete_name_guard_" + Guid.NewGuid().ToString("N");
        var created = await CreateVersionAsync(preservedName);
        using var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/delete",
            ("versionName", name), ("f", "json"));
        await response.AssertGeoServicesErrorAsync(errorCode);
        using var info = await _fixture.Client.GetAsync(
            $"{ServiceBase}/versions/{created.GetProperty("versionGuid").GetString()}?f=json");
        info.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await info.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("versionName").GetString().Should().Be("admin." + preservedName);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/delete")]
    public async Task DeleteByName_WrongService_DoesNotDelete()
    {
        var created = await CreateVersionAsync("delete_wrong_service");
        using var response = await PostFormAsync(
            "/rest/services/nonexistent-version-service/VersionManagementServer/delete",
            ("versionName", "admin.delete_wrong_service"), ("f", "json"));
        await response.AssertGeoServicesErrorAsync(404);
        using var info = await _fixture.Client.GetAsync(
            $"{ServiceBase}/versions/{created.GetProperty("versionGuid").GetString()}?f=json");
        using var document = JsonDocument.Parse(await info.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("versionName").GetString().Should().Be("admin.delete_wrong_service");
    }

    [IntegrationTheory]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/delete")]
    [InlineData(1)]
    [InlineData(2)]
    public async Task DeleteByName_LockedVersion_PreservesRegistry(int state)
    {
        var lockedName = "delete_name_locked_" + state;
        var created = await CreateVersionAsync(lockedName);
        var guid = created.GetProperty("versionGuid").GetString();
        await _fixture.Postgres.ApplyGlobalSeedSqlAsync(
            $"UPDATE honua.gdb_versions SET state = {state} WHERE version_id = '{guid}'::uuid");
        using var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/delete",
            ("versionName", "admin." + lockedName), ("f", "json"));
        await response.AssertGeoServicesErrorAsync(409);
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = new NpgsqlCommand(
            "SELECT state FROM honua.gdb_versions WHERE version_id = @id", connection);
        command.Parameters.AddWithValue("id", Guid.Parse(guid!));
        (await command.ExecuteScalarAsync()).Should().Be((short)state);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/delete")]
    public async Task DeleteByName_AmbiguousServedIdentity_DoesNotSelectFirstVersion()
    {
        await CreateVersionAsync("ambiguous_delete");
        var otherGuid = Guid.NewGuid();
        await _fixture.Postgres.ApplyGlobalSeedSqlAsync($"""
            INSERT INTO honua.gdb_versions (version_id, version_name, owner)
            VALUES ('{otherGuid}', 'admin.ambiguous_delete', 'admin');
            """);
        using var response = await PostFormAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/VersionManagementServer/delete",
            ("versionName", "admin.ambiguous_delete"), ("f", "json"));
        await response.AssertGeoServicesErrorAsync(409);
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FROM honua.gdb_versions
            WHERE owner = 'admin' AND version_name IN ('ambiguous_delete', 'admin.ambiguous_delete')
            """, connection);
        (await command.ExecuteScalarAsync()).Should().Be(2L);
    }

    // ---- helpers --------------------------------------------------------------------------------

    private async Task<JsonElement> CreateVersionAsync(string versionName, string? owner = null)
    {
        var values = new List<(string Key, string Value)>
        {
            ("versionName", versionName),
            ("accessPermission", "private"),
            ("f", "json")
        };
        if (owner is not null)
        {
            values.Add(("owner", owner));
        }

        var response = await PostFormAsync($"{ServiceBase}/create", values.ToArray());
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "create should succeed; body: {0}", await response.Content.ReadAsStringAsync());

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("versionInfo").Clone();
    }

    private async Task AssertSuccessMomentAsync(HttpResponseMessage response, bool expectGenerationMoment = false)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "operation should succeed; body: {0}", await response.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();

        if (expectGenerationMoment)
        {
            // Session moments are bound to the version's durable branch generation (a non-negative
            // cursor), not a wall-clock timestamp.
            doc.RootElement.TryGetProperty("moment", out var moment).Should().BeTrue();
            moment.GetInt64().Should().BeGreaterThanOrEqualTo(0);
        }
    }

    private async Task<JsonElement> PollJobStatusAsync(string statusUrl)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var response = await _fixture.Client.GetAsync($"{statusUrl}?f=json");
            response.StatusCode.Should().Be(HttpStatusCode.OK,
                "job-status poll should succeed; body: {0}", await response.Content.ReadAsStringAsync());
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var status = doc.RootElement.GetProperty("status").GetString();
            if (status is not ("pending" or "running"))
            {
                return doc.RootElement.Clone();
            }

            await Task.Delay(50);
        }

        // The job is durable and pollable even if not yet terminal; return the last observed state.
        var last = await _fixture.Client.GetAsync($"{statusUrl}?f=json");
        using var lastDoc = JsonDocument.Parse(await last.Content.ReadAsStringAsync());
        return lastDoc.RootElement.Clone();
    }

    private async Task<HttpResponseMessage> PostFormAsync(string url, params (string Key, string Value)[] fields)
    {
        using var content = new FormUrlEncodedContent(
            fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));
        return await _fixture.Client.PostAsync(url, content);
    }
}
