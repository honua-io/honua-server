// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.VersionManagementServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerGdbVersionFlowTests : IAsyncLifetime
{
    private const string ServiceId = BranchVersioningPublicationFixture.ServiceName;
    private const string VmsBase = "/rest/services/" + ServiceId + "/VersionManagementServer";
    private const string LayerBase = "/rest/services/" + ServiceId + "/FeatureServer/0";

    private readonly WebAppFixture _fixture = new();

    public async Task InitializeAsync()
    {
        _fixture.WithTestLicense(HonuaEdition.Enterprise);
        await _fixture.InitializeAsync();
        _fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Create", "Update", "Delete"]);
        BranchVersioningPublicationFixture.ConfigureManagedPublications(_fixture);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task GdbVersionFlow_EditQueryReconcilePost_IsolatesThenMerges()
    {
        var marker = "vflow_" + Guid.NewGuid().ToString("N")[..8];
        var versionGuid = await CreateVersionAsync("admin." + marker);

        // Edit on the branch version.
        var addResponse = await PostFormAsync($"{LayerBase}/applyEdits",
            ("adds", BuildAddsJson(marker)),
            ("gdbVersion", versionGuid),
            ("f", "json"));
        addResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "versioned applyEdits should succeed; body: {0}", await addResponse.Content.ReadAsStringAsync());
        (await CountByMarkerAsync(addResponse)).Should().Be(1, "the add should have committed to the version");

        // The versioned query sees the branch edit.
        (await QueryCountAsync(marker, versionGuid)).Should().Be(1,
            "querying with gdbVersion must surface the version's edit");

        // DEFAULT is unaffected (gdbVersion absent).
        (await QueryCountAsync(marker, gdbVersion: null)).Should().Be(0,
            "DEFAULT must not see the version's uncommitted edit");

        // Reconcile clean, then post.
        var reconcile = await PostFormAsync($"{VmsBase}/versions/{versionGuid}/reconcile", ("f", "json"));
        reconcile.StatusCode.Should().Be(HttpStatusCode.OK);

        var post = await PostFormAsync($"{VmsBase}/versions/{versionGuid}/post", ("f", "json"));
        post.StatusCode.Should().Be(HttpStatusCode.OK,
            "post should succeed after a clean reconcile; body: {0}", await post.Content.ReadAsStringAsync());

        // DEFAULT now reflects the posted change.
        (await QueryCountAsync(marker, gdbVersion: null)).Should().Be(1,
            "DEFAULT must reflect the version's changes after post");
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/applyEdits")]
    public async Task ServiceApplyEdits_FormGdbVersion_RoutesEditToBranch()
    {
        var marker = "vform_" + Guid.NewGuid().ToString("N")[..8];
        var versionGuid = await CreateVersionAsync("admin." + marker);
        var edits = $"[{{\"id\":0,\"adds\":{BuildAddsJson(marker)}}}]";

        var addResponse = await PostFormAsync(
            "/rest/services/" + ServiceId + "/FeatureServer/applyEdits",
            ("edits", edits),
            ("gdbVersion", versionGuid),
            ("f", "json"));

        addResponse.StatusCode.Should().Be(HttpStatusCode.OK,
            "service-level applyEdits should honor form gdbVersion; body: {0}",
            await addResponse.Content.ReadAsStringAsync());
        var responseBody = await addResponse.Content.ReadAsStringAsync();
        using (var document = JsonDocument.Parse(responseBody))
        {
            document.RootElement.ValueKind.Should().Be(JsonValueKind.Array,
                "service-level applyEdits should return per-layer results; body: {0}", responseBody);
            document.RootElement[0]
                .GetProperty("addResults")[0]
                .GetProperty("success").GetBoolean().Should().BeTrue();
        }

        (await QueryCountAsync(marker, versionGuid)).Should().Be(1,
            "the form-body gdbVersion must route the add into the branch");
        (await QueryCountAsync(marker, gdbVersion: null)).Should().Be(0,
            "the form-body gdbVersion must not leak the add into DEFAULT");
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_PartialUpdateInVersion_LeavesTheOtherNumbersAsStored()
    {
        const string numbers = "123456789012345678901234|0.123456789012345678901|9223372036854775808";
        var marker = "vnum_" + Guid.NewGuid().ToString("N")[..8];
        var seed = await PostFormAsync($"{LayerBase}/applyEdits", ("adds", BuildAddsJson(marker)), ("f", "json"));
        var objectId = await FirstAddObjectIdAsync(seed);
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($$"""
            UPDATE "{{_fixture.CurrentSchema}}".features
            SET attributes = attributes || '{"pin":123456789012345678901234,"rate":0.123456789012345678901,"serial":9223372036854775808}'
            WHERE objectid = {{objectId}};
            """);
        var versionGuid = await CreateVersionAsync("admin." + marker);

        foreach (var name in new[] { marker + "_1", marker + "_2" })
        {
            var update = await PostFormAsync($"{LayerBase}/applyEdits",
                ("updates", BuildUpdateJson(objectId, name)), ("gdbVersion", versionGuid), ("f", "json"));
            var body = await update.Content.ReadAsStringAsync();
            using var reply = JsonDocument.Parse(body);
            reply.RootElement.GetProperty("updateResults")[0].GetProperty("success").GetBoolean().Should().BeTrue(body);
            (await ReadNumbersAsync($"(SELECT * FROM honua.version_edits WHERE version_id = '{versionGuid}') AS edits", objectId)).Should().Be(numbers);
        }

        (await PostFormAsync($"{VmsBase}/versions/{versionGuid}/reconcile", ("f", "json"))).EnsureSuccessStatusCode();
        (await PostFormAsync($"{VmsBase}/versions/{versionGuid}/post", ("f", "json"))).EnsureSuccessStatusCode();
        (await QueryCountAsync(marker + "_2", gdbVersion: null)).Should().Be(1);
        (await ReadNumbersAsync($"\"{_fixture.CurrentSchema}\".features", objectId)).Should().Be(numbers);
        (await ReadNumbersAsync(
            "(SELECT DISTINCT objectid, committed_attributes AS attributes FROM honua.feature_changes WHERE committed_attributes ? 'pin') AS history",
            objectId)).Should().Be(numbers);
    }

    private async Task<string> ReadNumbersAsync(string table, long objectId)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT string_agg(DISTINCT concat_ws('|', attributes->>'pin', attributes->>'rate', attributes->>'serial'), ' and ')
            FROM {table} WHERE objectid = {objectId};
            """;
        return (string)(await command.ExecuteScalarAsync())!;
    }

    [IntegrationTest]
    [Operation(Operations.Calculate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/calculate")]
    public async Task Calculate_WithGdbVersion_ReadsAndWritesBranchOnly()
    {
        // Calculate must read candidates from the named version and write the
        // updates there; DEFAULT must stay untouched.
        var marker = "vcalc_" + Guid.NewGuid().ToString("N")[..8];
        var seed = await PostFormAsync($"{LayerBase}/applyEdits", ("adds", BuildAddsJson(marker)), ("f", "json"));
        seed.StatusCode.Should().Be(HttpStatusCode.OK, "seed add; body: {0}", await seed.Content.ReadAsStringAsync());
        (await CountByMarkerAsync(seed)).Should().Be(1);

        var versionGuid = await CreateVersionAsync("admin." + marker);

        // A branch-only row: visible to a version-aware candidate read, invisible to DEFAULT.
        var branchAdd = await PostFormAsync($"{LayerBase}/applyEdits",
            ("adds", BuildAddsJson(marker)), ("gdbVersion", versionGuid), ("f", "json"));
        (await CountByMarkerAsync(branchAdd)).Should().Be(1, "the branch-only add should commit to the version");

        var calculated = marker + "_calc";
        var calcExpression = JsonSerializer.Serialize(new[] { new { field = "name", value = calculated } });
        var response = await PostFormAsync($"{LayerBase}/calculate",
            ("where", $"name='{marker}'"),
            ("calcExpression", calcExpression),
            ("gdbVersion", versionGuid),
            ("f", "json"));
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "versioned calculate; body: {0}", body);
        using (var doc = JsonDocument.Parse(body))
        {
            doc.RootElement.TryGetProperty("error", out _).Should().BeFalse("calculate must succeed: {0}", body);
            doc.RootElement.GetProperty("success").GetBoolean().Should().BeTrue(body);
            doc.RootElement.GetProperty("updatedFeatureCount").GetInt32().Should().Be(2,
                "candidates must be read from the version (the DEFAULT row plus the branch-only row): {0}", body);
        }

        (await QueryCountAsync(calculated, versionGuid)).Should().Be(2,
            "both version rows must carry the calculated value");
        (await QueryCountAsync(calculated, gdbVersion: null)).Should().Be(0,
            "calculate with gdbVersion must not write into DEFAULT");
        (await QueryCountAsync(marker, gdbVersion: null)).Should().Be(1,
            "the DEFAULT row must keep its original value");
    }

    [IntegrationTest]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/append")]
    public async Task Append_WithGdbVersion_UpsertsWithinBranchOnly()
    {
        // Append must match upserts within the named version and write adds and
        // updates there; DEFAULT must stay untouched.
        var marker = "vappend_" + Guid.NewGuid().ToString("N")[..8];
        var versionGuid = await CreateVersionAsync("admin." + marker);

        // A branch-only row that the upsert must match (a DEFAULT read finds nothing).
        var branchAdd = await PostFormAsync($"{LayerBase}/applyEdits",
            ("adds", BuildAddsJson(marker)), ("gdbVersion", versionGuid), ("f", "json"));
        (await CountByMarkerAsync(branchAdd)).Should().Be(1, "the branch-only add should commit to the version");

        var added = marker + "_new";
        var edits = JsonSerializer.Serialize(new[]
        {
            new { attributes = new Dictionary<string, object?> { ["name"] = marker } },
            new { attributes = new Dictionary<string, object?> { ["name"] = added } }
        });
        var response = await PostFormAsync($"{LayerBase}/append",
            ("edits", edits),
            ("upsert", "true"),
            ("upsertMatchingField", "name"),
            ("gdbVersion", versionGuid),
            ("f", "json"));
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "versioned append; body: {0}", body);
        using (var doc = JsonDocument.Parse(body))
        {
            doc.RootElement.TryGetProperty("error", out _).Should().BeFalse("append must succeed: {0}", body);
            doc.RootElement.GetProperty("success").GetBoolean().Should().BeTrue(body);
            doc.RootElement.GetProperty("numFeaturesAppended").GetInt32().Should().Be(2, body);
        }

        (await QueryCountAsync(marker, versionGuid)).Should().Be(1,
            "the upsert must update the branch row it matched, not add a duplicate");
        (await QueryCountAsync(added, versionGuid)).Should().Be(1,
            "the unmatched feature must be added to the version");
        (await QueryCountAsync(marker, gdbVersion: null)).Should().Be(0,
            "append with gdbVersion must not write the upserted row into DEFAULT");
        (await QueryCountAsync(added, gdbVersion: null)).Should().Be(0,
            "append with gdbVersion must not write the added row into DEFAULT");
    }

    [IntegrationTest]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/append")]
    public async Task Append_TwoUpsertsOfOneNewKeyAtOnceInAVersion_AddItOnce()
    {
        var marker = "vrace_" + Guid.NewGuid().ToString("N")[..8];
        var versionGuid = await CreateVersionAsync("admin." + marker);
        var edits = JsonSerializer.Serialize(new[] { new { attributes = new Dictionary<string, object?> { ["name"] = marker } } });

        await using (var heldInserts = await HeldTransaction.HoldInsertsAsync(_fixture, "honua.version_edits"))
        {
            var appends = Enumerable.Range(0, 2)
                .Select(_ => PostFormAsync($"{LayerBase}/append",
                    ("edits", edits), ("upsert", "true"), ("upsertMatchingField", "name"), ("gdbVersion", versionGuid), ("f", "json")))
                .ToArray();
            await heldInserts.ReleaseOnceBothWaitAsync();

            foreach (var response in await Task.WhenAll(appends))
            {
                var body = await response.Content.ReadAsStringAsync();
                using var document = JsonDocument.Parse(body);
                document.RootElement.TryGetProperty("error", out _).Should().BeFalse(body);
                document.RootElement.GetProperty("numFeaturesFailed").GetInt32().Should().Be(0, body);
            }
        }

        (await QueryCountAsync(marker, versionGuid)).Should().Be(1);
    }

    [IntegrationTheory]
    [InlineData(1)]
    [InlineData(0)]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/append")]
    public async Task Append_UpsertWhileAnotherEditorChangesTheRowInAVersion_KeepsBothChanges(int earlierEdits)
    {
        var marker = "vboth_" + Guid.NewGuid().ToString("N")[..8];
        var seed = await PostFormAsync($"{LayerBase}/applyEdits", ("adds", BuildDescribedAddsJson(marker)), ("f", "json"));
        var objectId = await FirstAddObjectIdAsync(seed);
        var versionGuid = await CreateVersionAsync("admin." + marker);
        if (earlierEdits > 0)
        {
            await PostFormAsync($"{LayerBase}/applyEdits",
                ("updates", BuildUpdateJson(objectId, marker)), ("gdbVersion", versionGuid), ("f", "json"));
        }

        await using (var otherEdit = await BeginDescribingInVersionAsync(objectId, versionGuid))
        {
            var append = PostFormAsync($"{LayerBase}/append",
                ("edits", BuildUpsertJson(marker, marker + "_new")), ("upsert", "true"), ("upsertMatchingField", "name"),
                ("gdbVersion", versionGuid), ("f", "json"));
            await otherEdit.CommitOnceARequestWaitsAsync();
            var body = await (await append).Content.ReadAsStringAsync();
            using var document = JsonDocument.Parse(body);
            document.RootElement.GetProperty("numFeaturesFailed").GetInt32().Should().Be(0, body);
        }

        (await QueryCountAsync(marker + "_new", versionGuid)).Should().Be(1);
        var stored = await _fixture.Client.GetStringAsync(
            $"{LayerBase}/query?where=name%3D%27{marker}%27&outFields=*&outSR=4326&gdbVersion={Uri.EscapeDataString(versionGuid)}&f=json");
        using var storedDocument = JsonDocument.Parse(stored);
        var feature = storedDocument.RootElement.GetProperty("features").EnumerateArray().Single();
        feature.GetProperty("attributes").GetProperty("description").GetString().Should().Be("theirs");
        feature.GetProperty("geometry").GetProperty("x").GetDouble().Should().BeApproximately(-157.8, 1e-6);
    }

    [IntegrationTheory]
    [InlineData(0)]
    [InlineData(1)]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/append")]
    public async Task Append_UpsertWaitingForARow_DoesNotHoldTheLayerLockYet(int versions)
    {
        var marker = "vorder_" + Guid.NewGuid().ToString("N")[..8];
        var objectId = await FirstAddObjectIdAsync(
            await PostFormAsync($"{LayerBase}/applyEdits", ("adds", BuildAddsJson(marker)), ("f", "json")));
        var version = versions > 0 ? await CreateVersionAsync("admin." + marker) : string.Empty;
        var layerLock = await ReadLayerLockAsync(marker + "_probe");

        await using (var otherUpsert = await HeldTransaction.BeginAsync(
            _fixture, "SELECT 1 FROM features WHERE objectid = $1 FOR UPDATE", objectId))
        {
            var append = PostUpsertAsync(version, marker, marker + "_new");
            await otherUpsert.WaitForARequestAsync();
            await otherUpsert.ExecuteAsync("SELECT pg_advisory_xact_lock($1)", layerLock);
            await otherUpsert.CommitOnceARequestWaitsAsync();
            await AssertNothingFailedAsync(await append);
        }

        (await QueryCountAsync(marker + "_new", version)).Should().Be(1);
    }

    private async Task<long> ReadLayerLockAsync(string newName)
    {
        await using var heldInserts = await HeldTransaction.HoldInsertsAsync(_fixture, "features");
        var append = PostUpsertAsync(string.Empty, newName);
        var layerLock = await heldInserts.ReadAdvisoryLockOfTheWaiterAsync();
        await heldInserts.CommitOnceARequestWaitsAsync();
        await AssertNothingFailedAsync(await append);
        return layerLock;
    }

    private Task<HttpResponseMessage> PostUpsertAsync(string gdbVersion, params string[] names)
        => PostFormAsync($"{LayerBase}/append",
            ("edits", BuildUpsertJson(names)), ("upsert", "true"), ("upsertMatchingField", "name"), ("gdbVersion", gdbVersion), ("f", "json"));

    private static async Task AssertNothingFailedAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse(body);
        document.RootElement.GetProperty("numFeaturesFailed").GetInt32().Should().Be(0, body);
    }

    private Task<HeldTransaction> BeginDescribingInVersionAsync(long objectId, string versionGuid)
        => HeldTransaction.BeginAsync(
            _fixture,
            """
            WITH version AS (SELECT version_id FROM honua.gdb_versions WHERE version_id = $2 FOR SHARE)
            INSERT INTO honua.version_edits
                (version_id, layer_id, objectid, operation, geometry, attributes, base_geometry, base_attributes)
            SELECT version_id, layer_id, objectid, 2, geometry, attributes || '{"description":"theirs"}', geometry, attributes
            FROM features, version
            WHERE objectid = $1
            ON CONFLICT (version_id, layer_id, objectid) DO UPDATE SET attributes = EXCLUDED.attributes
            """,
            objectId,
            Guid.Parse(versionGuid));

    private static string BuildDescribedAddsJson(string name)
        => JsonSerializer.Serialize(new[] { new { attributes = new Dictionary<string, object?> { ["name"] = name, ["description"] = "before" } } });

    private static string BuildUpsertJson(params string[] names)
        => JsonSerializer.Serialize(names.Select(static name => new
        {
            attributes = new Dictionary<string, object?> { ["name"] = name },
            geometry = new { x = -157.8, y = 21.3, spatialReference = new { wkid = 4326 } },
        }));

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task Query_WithoutGdbVersion_IsUnaffectedByVersioning()
    {
        // The DEFAULT query path must work exactly as before when gdbVersion is absent.
        var response = await _fixture.Client.GetAsync($"{LayerBase}/query?where=1%3D1&returnCountOnly=true&f=json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.TryGetProperty("error", out _).Should().BeFalse(
            "the request must succeed: {0}", doc.RootElement.GetRawText());
        doc.RootElement.GetProperty("count").GetInt32().Should().BeGreaterThanOrEqualTo(0);
    }

    [IntegrationTest]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    public async Task ServiceMetadata_AdvertisesBranchVersioning()
    {
        var response = await _fixture.Client.GetAsync($"/rest/services/{ServiceId}/FeatureServer?f=json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.TryGetProperty("error", out _).Should().BeFalse(
            "the request must succeed: {0}", doc.RootElement.GetRawText());
        doc.RootElement.GetProperty("supportsBranchVersioning").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("hasVersionedData").GetBoolean().Should().BeTrue();
        doc.RootElement.GetProperty("versionManagementServerUrl").GetString()
            .Should().Be($"/rest/services/{ServiceId}/VersionManagementServer");
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/resolveConflicts")]
    [InterfaceOperation(TestProtocols.VersionManagementServer, "resolveConflicts")]
    public async Task ConflictFlow_InspectThenResolveTakeVersion_PostsVersionValue()
    {
        var marker = "vconf_" + Guid.NewGuid().ToString("N")[..8];

        // Seed a DEFAULT feature, then branch.
        var seed = await PostFormAsync($"{LayerBase}/applyEdits", ("adds", BuildAddsJson(marker)), ("f", "json"));
        seed.StatusCode.Should().Be(HttpStatusCode.OK, "seed add; body: {0}", await seed.Content.ReadAsStringAsync());
        var objectId = await FirstAddObjectIdAsync(seed);

        var versionGuid = await CreateVersionAsync("admin." + marker);

        // Branch edits the feature's name; DEFAULT edits the SAME feature's name => overlapping conflict.
        var branchEdit = await PostFormAsync($"{LayerBase}/applyEdits",
            ("updates", BuildUpdateJson(objectId, marker + "_branch")), ("gdbVersion", versionGuid), ("f", "json"));
        branchEdit.StatusCode.Should().Be(HttpStatusCode.OK, "branch edit; body: {0}", await branchEdit.Content.ReadAsStringAsync());

        var defaultEdit = await PostFormAsync($"{LayerBase}/applyEdits",
            ("updates", BuildUpdateJson(objectId, marker + "_default")), ("f", "json"));
        defaultEdit.StatusCode.Should().Be(HttpStatusCode.OK, "default edit; body: {0}", await defaultEdit.Content.ReadAsStringAsync());

        // Reconcile detects the conflict and blocks post.
        var reconcile = await PostFormAsync($"{VmsBase}/versions/{versionGuid}/reconcile", ("f", "json"));
        using (var reconcileDoc = JsonDocument.Parse(await reconcile.Content.ReadAsStringAsync()))
        {
            reconcileDoc.RootElement.GetProperty("hasConflicts").GetBoolean().Should().BeTrue();
            reconcileDoc.RootElement.GetProperty("canPost").GetBoolean().Should().BeFalse();
        }

        // inspectConflicts returns the persisted 3-way conflict report.
        var inspect = await _fixture.Client.GetAsync($"{VmsBase}/versions/{versionGuid}/inspectConflicts?f=json");
        inspect.StatusCode.Should().Be(HttpStatusCode.OK, "inspect; body: {0}", await inspect.Content.ReadAsStringAsync());
        using (var inspectDoc = JsonDocument.Parse(await inspect.Content.ReadAsStringAsync()))
        {
            inspectDoc.RootElement.GetProperty("hasConflicts").GetBoolean().Should().BeTrue();
            var conflict = inspectDoc.RootElement.GetProperty("conflicts").EnumerateArray().Single();
            conflict.GetProperty("objectId").GetInt64().Should().Be(objectId);
            conflict.GetProperty("versionAttributes").GetString().Should().Contain(marker + "_branch");
            conflict.GetProperty("defaultAttributes").GetString().Should().Contain(marker + "_default");
        }

        // Resolve taking the version side; post then succeeds and DEFAULT carries the branch value.
        var conflicts = $"[{{\"layerId\":0,\"objectId\":{objectId},\"choice\":\"version\"}}]";
        var resolve = await PostFormAsync($"{VmsBase}/versions/{versionGuid}/resolveConflicts",
            ("conflicts", conflicts), ("f", "json"));
        resolve.StatusCode.Should().Be(HttpStatusCode.OK, "resolve; body: {0}", await resolve.Content.ReadAsStringAsync());
        using (var resolveDoc = JsonDocument.Parse(await resolve.Content.ReadAsStringAsync()))
        {
            resolveDoc.RootElement.GetProperty("resolved").GetInt32().Should().Be(1);
            resolveDoc.RootElement.GetProperty("canPost").GetBoolean().Should().BeTrue();
        }

        var post = await PostFormAsync($"{VmsBase}/versions/{versionGuid}/post", ("f", "json"));
        post.StatusCode.Should().Be(HttpStatusCode.OK, "post; body: {0}", await post.Content.ReadAsStringAsync());

        (await QueryCountAsync(marker + "_branch", gdbVersion: null)).Should().Be(1,
            "DEFAULT reflects the version value chosen by the manual resolution");
    }

    // ---- helpers --------------------------------------------------------------------------------

    private async Task<string> CreateVersionAsync(string versionName)
    {
        var response = await PostFormAsync($"{VmsBase}/create",
            ("versionName", versionName), ("accessPermission", "private"), ("f", "json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "create should succeed; body: {0}", await response.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.TryGetProperty("error", out _).Should().BeFalse(
            "the request must succeed: {0}", doc.RootElement.GetRawText());
        return doc.RootElement.GetProperty("versionInfo").GetProperty("versionGuid").GetString()!;
    }

    private async Task<int> QueryCountAsync(string marker, string? gdbVersion)
    {
        var url = $"{LayerBase}/query?where=name%3D%27{marker}%27&returnCountOnly=true&f=json";
        if (!string.IsNullOrEmpty(gdbVersion))
        {
            url += $"&gdbVersion={Uri.EscapeDataString(gdbVersion)}";
        }

        var response = await _fixture.Client.GetAsync(url);
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "query should succeed; body: {0}", await response.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.TryGetProperty("error", out _).Should().BeFalse(
            "the request must succeed: {0}", doc.RootElement.GetRawText());
        return doc.RootElement.GetProperty("count").GetInt32();
    }

    private static async Task<int> CountByMarkerAsync(HttpResponseMessage applyEditsResponse)
    {
        using var doc = JsonDocument.Parse(await applyEditsResponse.Content.ReadAsStringAsync());
        doc.RootElement.TryGetProperty("error", out _).Should().BeFalse(
            "the request must succeed: {0}", doc.RootElement.GetRawText());
        if (!doc.RootElement.TryGetProperty("addResults", out var addResults))
        {
            return 0;
        }

        return addResults.EnumerateArray().Count(r => r.GetProperty("success").GetBoolean());
    }

    private static string BuildAddsJson(string marker)
    {
        var adds = new[]
        {
            new { attributes = new Dictionary<string, object?> { ["name"] = marker } }
        };
        return JsonSerializer.Serialize(adds);
    }

    private static string BuildUpdateJson(long objectId, string name)
    {
        var updates = new[]
        {
            new { attributes = new Dictionary<string, object?> { ["objectid"] = objectId, ["name"] = name } }
        };
        return JsonSerializer.Serialize(updates);
    }

    private static async Task<long> FirstAddObjectIdAsync(HttpResponseMessage applyEditsResponse)
    {
        using var doc = JsonDocument.Parse(await applyEditsResponse.Content.ReadAsStringAsync());
        doc.RootElement.TryGetProperty("error", out _).Should().BeFalse(
            "the request must succeed: {0}", doc.RootElement.GetRawText());
        var add = doc.RootElement.GetProperty("addResults").EnumerateArray().First();
        return add.GetProperty("objectId").GetInt64();
    }

    private async Task<HttpResponseMessage> PostFormAsync(string url, params (string Key, string Value)[] fields)
    {
        using var content = new FormUrlEncodedContent(
            fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));
        return await _fixture.Client.PostAsync(url, content);
    }
}
