// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin, TestProtocols.FeatureServer, TestProtocols.MapServer)]
[Operation(Operations.Metadata)]
public sealed class LayerSettingsHydrationFkSyncTests
{
    private const string AdminPassword = "layer-settings-fk-sync-test-key";
    private const string ServiceName = "parcels-svc";
    private const string ParcelsResourceId = "res-parcels";
    private const string InspectionsResourceId = "res-inspections";
    private const string ManagedResourceId = "res-managed-jsonb";
    private const int ParcelsLayerId = 500;
    private const int InspectionsLayerId = 501;
    private const int ManagedLayerId = 502;

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/metadata")]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/metadata")]
    public async Task ServiceLayerMetadata_HydratesEditingPolicyDisplayAndTimeInfo_AndSavesCombinedSettings()
    {
        await using var fixture = await CreateFixtureAsync(BuildGraph());
        using var client = CreateAdminClient(fixture);

        const string path = $"/api/v1/admin/services/{ServiceName}/layers/0/metadata";

        // 1. Initial GET hydrates editingPolicy (publication capabilities), display, and timeInfo.
        using var initialResponse = await client.GetAsync(path);
        initialResponse.Be200Ok();
        using var initialDoc = JsonDocument.Parse(await initialResponse.Content.ReadAsStringAsync());
        var initialData = initialDoc.RootElement.GetProperty("data");

        var initialPolicy = initialData.GetProperty("editingPolicy");
        initialPolicy.GetProperty("allowCreate").GetBoolean().Should().BeTrue();
        initialPolicy.GetProperty("allowUpdate").GetBoolean().Should().BeTrue();
        initialPolicy.GetProperty("allowDelete").GetBoolean().Should().BeFalse();
        initialPolicy.GetProperty("supportsAttachments").GetBoolean().Should().BeFalse();
        initialPolicy.GetProperty("globalIdField").GetString().Should().Be("global_id");
        initialPolicy.GetProperty("canModify").GetBoolean().Should().BeTrue();

        var initialDisplay = initialData.GetProperty("display");
        initialDisplay.GetProperty("minScale").GetDouble().Should().Be(25000);
        initialDisplay.GetProperty("maxScale").GetDouble().Should().Be(500);
        initialDisplay.GetProperty("displayField").GetString().Should().Be("parcel_name");
        initialDisplay.GetProperty("defaultVisibility").GetBoolean().Should().BeTrue();

        initialData.GetProperty("timeInfo").GetProperty("startTimeField").GetString().Should().Be("observed_at");

        // 2. Combined PUT updates display + timeInfo + editing policy atomically.
        const string updatePayload = """
        {
            "display": {
                "minScale": 100000,
                "maxScale": 1000,
                "displayField": "owner_name",
                "defaultVisibility": false
            },
            "timeInfo": {
                "startTimeField": "updated_at"
            },
            "editing": {
                "create": false,
                "update": true,
                "delete": true,
                "supportsAttachments": true
            }
        }
        """;
        using var putResponse = await PutJsonAsync(client, path, updatePayload);
        putResponse.Be200Ok();
        using var putDoc = JsonDocument.Parse(await putResponse.Content.ReadAsStringAsync());
        var putData = putDoc.RootElement.GetProperty("data");

        var putPolicy = putData.GetProperty("editingPolicy");
        putPolicy.GetProperty("allowCreate").GetBoolean().Should().BeFalse();
        putPolicy.GetProperty("allowUpdate").GetBoolean().Should().BeTrue();
        putPolicy.GetProperty("allowDelete").GetBoolean().Should().BeTrue();
        putPolicy.GetProperty("supportsAttachments").GetBoolean().Should().BeTrue();
        putPolicy.GetProperty("globalIdField").GetString().Should().Be("global_id");

        var putDisplay = putData.GetProperty("display");
        putDisplay.GetProperty("minScale").GetDouble().Should().Be(100000);
        putDisplay.GetProperty("maxScale").GetDouble().Should().Be(1000);
        putDisplay.GetProperty("displayField").GetString().Should().Be("owner_name");
        putDisplay.GetProperty("defaultVisibility").GetBoolean().Should().BeFalse();

        putData.GetProperty("timeInfo").GetProperty("startTimeField").GetString().Should().Be("updated_at");

        // 3. Re-read via GET confirms persisted hydration.
        using var reloadedResponse = await client.GetAsync(path);
        reloadedResponse.Be200Ok();
        using var reloadedDoc = JsonDocument.Parse(await reloadedResponse.Content.ReadAsStringAsync());
        var reloadedData = reloadedDoc.RootElement.GetProperty("data");
        reloadedData.GetProperty("editingPolicy").GetProperty("allowCreate").GetBoolean().Should().BeFalse();
        reloadedData.GetProperty("editingPolicy").GetProperty("allowDelete").GetBoolean().Should().BeTrue();
        reloadedData.GetProperty("editingPolicy").GetProperty("supportsAttachments").GetBoolean().Should().BeTrue();
        reloadedData.GetProperty("display").GetProperty("minScale").GetDouble().Should().Be(100000);
        reloadedData.GetProperty("display").GetProperty("displayField").GetString().Should().Be("owner_name");
        reloadedData.GetProperty("timeInfo").GetProperty("startTimeField").GetString().Should().Be("updated_at");
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/metadata")]
    public async Task ServiceLayerMetadata_InvalidDisplay_RejectsWithBadRequestWithoutMutation()
    {
        await using var fixture = await CreateFixtureAsync(BuildGraph());
        using var client = CreateAdminClient(fixture);
        var beforeEtag = fixture.GetCurrentV2GraphSnapshot().Etag;

        using var response = await PutJsonAsync(
            client,
            $"/api/v1/admin/services/{ServiceName}/layers/0/metadata",
            """{"display":{"displayField":"nonexistent_column"}}""");
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        fixture.GetCurrentV2GraphSnapshot().Etag.Should().Be(beforeEtag);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/display")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/display")]
    public async Task LayerDisplay_SupportsTimeInfoAndClearScale()
    {
        await using var fixture = await CreateFixtureAsync(BuildGraph());
        using var client = CreateAdminClient(fixture);

        var path = $"/api/v1/admin/metadata/layers/{ParcelsLayerId}/display";
        using var getInitial = await client.GetAsync(path);
        getInitial.Be200Ok();
        using var initialDoc = JsonDocument.Parse(await getInitial.Content.ReadAsStringAsync());
        initialDoc.RootElement.GetProperty("data").GetProperty("timeInfo").GetProperty("startTimeField").GetString()
            .Should().Be("observed_at");

        using var putClear = await PutJsonAsync(
            client,
            path,
            """{"clearMinScale":true,"clearMaxScale":true,"timeInfo":{"startTimeField":"","endTimeField":"","trackIdField":""}}""");
        putClear.Be200Ok();
        using var clearedDoc = JsonDocument.Parse(await putClear.Content.ReadAsStringAsync());
        var clearedData = clearedDoc.RootElement.GetProperty("data");
        clearedData.GetProperty("minScale").ValueKind.Should().Be(JsonValueKind.Null);
        clearedData.GetProperty("maxScale").ValueKind.Should().Be(JsonValueKind.Null);
        clearedData.TryGetProperty("timeInfo", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/metadata/layers/{storageLayerId}/sync-schema")]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/fields")]
    public async Task SyncSchema_AddsNewColumns_MarksRemoved_AndPreservesAliasesDomainsAndVisibility()
    {
        var domain = new MetadataV2FieldDomain
        {
            Name = "ZoningDomain",
            Type = "codedValue",
            CodedValues =
            [
                new MetadataV2CodedValue { Code = JsonElement.Parse("\"R1\""), Name = "Residential" }
            ]
        };

        var fieldStore = new InMemoryLayerFieldConfigurationStore(
        [
            new LayerFieldConfiguration("parcel_name", "Parcel Name", domain, Hidden: false),
            new LayerFieldConfiguration("owner_name", "Owner", null, Hidden: true),
            new LayerFieldConfiguration("legacy_notes", "Legacy Notes", null, Hidden: false),
        ]);

        var introspection = new StubLayerTableIntrospectionService
        {
            ColumnsByTable =
            {
                [("public", "parcels")] =
                [
                    new IntrospectedTableColumn("objectid", "integer", "int4", MetadataV2FieldType.Integer, false, null, true, false, false),
                    new IntrospectedTableColumn("global_id", "uuid", "uuid", MetadataV2FieldType.Uuid, false, null, false, false, false),
                    new IntrospectedTableColumn("parcel_name", "character varying", "varchar", MetadataV2FieldType.String, true, 250, false, false, false),
                    new IntrospectedTableColumn("owner_name", "text", "text", MetadataV2FieldType.String, true, null, false, false, false),
                    new IntrospectedTableColumn("observed_at", "timestamp with time zone", "timestamptz", MetadataV2FieldType.DateTime, true, null, false, false, false),
                    new IntrospectedTableColumn("updated_at", "timestamp with time zone", "timestamptz", MetadataV2FieldType.DateTime, true, null, false, false, false),
                    new IntrospectedTableColumn("geom", "USER-DEFINED", "geometry", MetadataV2FieldType.Geometry, true, null, false, true, false),
                    // Newly added PostGIS columns:
                    new IntrospectedTableColumn("zoning_code", "character varying", "varchar", MetadataV2FieldType.String, true, 32, false, false, false),
                    new IntrospectedTableColumn("assessed_value", "double precision", "float8", MetadataV2FieldType.Double, true, null, false, false, false),
                    // Note: legacy_notes was dropped from PostGIS!
                ]
            }
        };

        await using var fixture = await CreateFixtureAsync(BuildGraph(), introspection, fieldStore);
        using var client = CreateAdminClient(fixture);

        using var syncResponse = await client.PostAsync(
            $"/api/v1/admin/metadata/layers/{ParcelsLayerId}/sync-schema",
            content: null);
        syncResponse.Be200Ok();

        using var syncDoc = JsonDocument.Parse(await syncResponse.Content.ReadAsStringAsync());
        var data = syncDoc.RootElement.GetProperty("data");
        data.GetProperty("storageLayerId").GetInt32().Should().Be(ParcelsLayerId);
        data.GetProperty("layerId").GetInt32().Should().Be(ParcelsLayerId);
        data.GetProperty("addedFields").EnumerateArray().Select(e => e.GetString())
            .Should().BeEquivalentTo(["zoning_code", "assessed_value"]);
        data.GetProperty("removedFields").EnumerateArray().Select(e => e.GetString())
            .Should().BeEquivalentTo(["legacy_notes"]);
        data.GetProperty("updatedFields").EnumerateArray().Select(e => e.GetString())
            .Should().Contain("parcel_name");

        var fields = data.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("name").GetString()!);
        fields.Should().ContainKey("zoning_code");
        fields["zoning_code"].GetProperty("removed").GetBoolean().Should().BeFalse();
        fields["zoning_code"].GetProperty("hidden").GetBoolean().Should().BeFalse();

        // Preserved alias, domain, and visibility on untouched columns:
        fields["parcel_name"].GetProperty("alias").GetString().Should().Be("Parcel Name");
        fields["parcel_name"].GetProperty("domain").GetProperty("name").GetString().Should().Be("ZoningDomain");
        fields["parcel_name"].GetProperty("hidden").GetBoolean().Should().BeFalse();
        fields["owner_name"].GetProperty("alias").GetString().Should().Be("Owner");
        fields["owner_name"].GetProperty("hidden").GetBoolean().Should().BeTrue();

        // Dropped column is marked removed & hidden while preserving alias:
        fields["legacy_notes"].GetProperty("removed").GetBoolean().Should().BeTrue();
        fields["legacy_notes"].GetProperty("hidden").GetBoolean().Should().BeTrue();
        fields["legacy_notes"].GetProperty("alias").GetString().Should().Be("Legacy Notes");

        // Subsequent GET /fields reflects the synced state:
        using var getFieldsResponse = await client.GetAsync($"/api/v1/admin/metadata/layers/{ParcelsLayerId}/fields");
        getFieldsResponse.Be200Ok();
        using var fieldsDoc = JsonDocument.Parse(await getFieldsResponse.Content.ReadAsStringAsync());
        var fetched = fieldsDoc.RootElement.GetProperty("data").GetProperty("fields")
            .EnumerateArray().ToDictionary(f => f.GetProperty("name").GetString()!);
        fetched.Should().ContainKey("assessed_value");
        fetched["legacy_notes"].GetProperty("removed").GetBoolean().Should().BeTrue();
        fetched["legacy_notes"].GetProperty("hidden").GetBoolean().Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/metadata/layers/{storageLayerId}/sync-schema")]
    public async Task SyncSchema_ManagedJsonbLayer_ReturnsConflict()
    {
        await using var fixture = await CreateFixtureAsync(BuildGraph(), new StubLayerTableIntrospectionService());
        using var client = CreateAdminClient(fixture);

        using var response = await client.PostAsync(
            $"/api/v1/admin/metadata/layers/{ManagedLayerId}/sync-schema",
            content: null);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/foreign-keys")]
    public async Task ForeignKeys_ReturnsPublishedAndUnpublishedCandidates_WithAlreadyConfiguredStatus()
    {
        var introspection = new StubLayerTableIntrospectionService
        {
            ForeignKeysByTable =
            {
                [("public", "parcels")] =
                [
                    new IntrospectedForeignKey(
                        ConstraintName: "fk_inspections_parcel_id",
                        IsIncoming: true,
                        OriginField: "objectid",
                        DestinationField: "parcel_id",
                        RelatedSchemaName: "public",
                        RelatedTableName: "inspections"),
                    new IntrospectedForeignKey(
                        ConstraintName: "fk_parcels_district_id",
                        IsIncoming: false,
                        OriginField: "district_id",
                        DestinationField: "id",
                        RelatedSchemaName: "public",
                        RelatedTableName: "districts")
                ]
            }
        };

        await using var fixture = await CreateFixtureAsync(BuildGraph(withExistingRelationship: true), introspection);
        using var client = CreateAdminClient(fixture);

        using var response = await client.GetAsync($"/api/v1/admin/metadata/layers/{ParcelsLayerId}/foreign-keys");
        response.Be200Ok();

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var data = doc.RootElement.GetProperty("data");
        data.GetProperty("storageLayerId").GetInt32().Should().Be(ParcelsLayerId);
        data.GetProperty("layerId").GetInt32().Should().Be(ParcelsLayerId);
        data.GetProperty("schemaName").GetString().Should().Be("public");
        data.GetProperty("tableName").GetString().Should().Be("parcels");

        var fks = data.GetProperty("foreignKeys").EnumerateArray().ToArray();
        fks.Should().HaveCount(2);

        var inspectionsFk = fks.Single(fk => fk.GetProperty("constraintName").GetString() == "fk_inspections_parcel_id");
        inspectionsFk.GetProperty("direction").GetString().Should().Be("incoming");
        inspectionsFk.GetProperty("originField").GetString().Should().Be("objectid");
        inspectionsFk.GetProperty("destinationField").GetString().Should().Be("parcel_id");
        inspectionsFk.GetProperty("relatedStorageLayerId").GetInt32().Should().Be(InspectionsLayerId);
        inspectionsFk.GetProperty("relatedLayerId").GetInt32().Should().Be(InspectionsLayerId);
        inspectionsFk.GetProperty("relatedLayerName").GetString().Should().Be("Inspections");
        inspectionsFk.GetProperty("suggestedRole").GetString().Should().Be("origin");
        inspectionsFk.GetProperty("suggestedCardinality").GetString().Should().Be("one-to-many");
        inspectionsFk.GetProperty("alreadyConfigured").GetBoolean().Should().BeTrue();

        var districtsFk = fks.Single(fk => fk.GetProperty("constraintName").GetString() == "fk_parcels_district_id");
        districtsFk.GetProperty("direction").GetString().Should().Be("outgoing");
        districtsFk.GetProperty("relatedTableName").GetString().Should().Be("districts");
        districtsFk.TryGetProperty("relatedStorageLayerId", out _).Should().BeFalse();
        districtsFk.GetProperty("suggestedRole").GetString().Should().Be("destination");
        districtsFk.GetProperty("alreadyConfigured").GetBoolean().Should().BeFalse();

        // Managed JSONB layer gracefully returns 200 with empty foreignKeys:
        using var managedResponse = await client.GetAsync($"/api/v1/admin/metadata/layers/{ManagedLayerId}/foreign-keys");
        managedResponse.Be200Ok();
        using var managedDoc = JsonDocument.Parse(await managedResponse.Content.ReadAsStringAsync());
        managedDoc.RootElement.GetProperty("data").GetProperty("foreignKeys").GetArrayLength().Should().Be(0);
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}")]
    public async Task GeoServicesRoots_RespectPrettyJsonFormatParameter_AndDoNotPoisonCompactCache()
    {
        await using var fixture = await CreateFixtureAsync(BuildGraph());
        using var client = fixture.CreateClient();

        // FeatureServer root: compact then pretty then compact again (cache isolation)
        var fsCompact = await client.GetStringAsync($"/rest/services/{ServiceName}/FeatureServer?f=json");
        var fsPretty = await client.GetStringAsync($"/rest/services/{ServiceName}/FeatureServer?f=pjson");
        var fsCompactAgain = await client.GetStringAsync($"/rest/services/{ServiceName}/FeatureServer?f=json");

        fsCompact.Should().NotContain("\n  \"");
        fsPretty.Should().Contain("\n  \"");
        fsCompactAgain.Should().NotContain("\n  \"");

        // FeatureServer layer metadata:
        var fsLayerPretty = await client.GetStringAsync($"/rest/services/{ServiceName}/FeatureServer/0?f=pjson");
        fsLayerPretty.Should().Contain("\n  \"");

        // MapServer root and layer metadata:
        var msCompact = await client.GetStringAsync($"/rest/services/{ServiceName}/MapServer?f=json");
        var msPretty = await client.GetStringAsync($"/rest/services/{ServiceName}/MapServer?f=pjson");
        var msLayerPretty = await client.GetStringAsync($"/rest/services/{ServiceName}/MapServer/0?f=pjson");

        msCompact.Should().NotContain("\n  \"");
        msPretty.Should().Contain("\n  \"");
        msLayerPretty.Should().Contain("\n  \"");
    }

    private static HttpClient CreateAdminClient(WebAppFixture fixture)
        => fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

    private static async Task<HttpResponseMessage> PutJsonAsync(HttpClient client, string path, string payload)
    {
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        return await client.PutAsync(path, content);
    }

    private static async Task<WebAppFixture> CreateFixtureAsync(
        MetadataV2Graph graph,
        ILayerTableIntrospectionService? introspection = null,
        ILayerFieldConfigurationStore? fieldStore = null)
    {
        var provider = new TestMetadataV2GraphProvider(graph);
        var fixture = new WebAppFixture()
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            })
            .ConfigureServices(services =>
            {
                services.RemoveAll<IMetadataV2GraphProvider>();
                services.RemoveAll<IMetadataV2GraphStore>();
                services.AddSingleton(provider);
                services.AddSingleton<IMetadataV2GraphProvider>(provider);
                services.AddSingleton<IMetadataV2GraphStore>(provider);
                if (introspection is not null)
                {
                    services.RemoveAll<ILayerTableIntrospectionService>();
                    services.AddSingleton(introspection);
                }

                if (fieldStore is not null)
                {
                    services.RemoveAll<ILayerFieldConfigurationStore>();
                    services.AddSingleton(fieldStore);
                }
            });

        await fixture.InitializeAsync();
        return fixture;
    }

    private static MetadataV2Graph BuildGraph(bool withExistingRelationship = false)
    {
        var access = new AccessPolicy { AllowAnonymous = true, AllowAnonymousWrite = false };
        var builder = new TestMetadataV2GraphBuilder()
            .AddResource(
                ParcelsResourceId,
                "Parcels",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
                    new MetadataV2Field { Name = "global_id", Type = MetadataV2FieldType.Uuid },
                    new MetadataV2Field { Name = "parcel_name", Type = MetadataV2FieldType.String, Length = 100 },
                    new MetadataV2Field { Name = "owner_name", Type = MetadataV2FieldType.String },
                    new MetadataV2Field { Name = "legacy_notes", Type = MetadataV2FieldType.String },
                    new MetadataV2Field { Name = "observed_at", Type = MetadataV2FieldType.DateTime },
                    new MetadataV2Field { Name = "updated_at", Type = MetadataV2FieldType.DateTime },
                    new MetadataV2Field { Name = "geom", Type = MetadataV2FieldType.Geometry },
                ],
                accessPolicy: access)
            .AddResource(
                InspectionsResourceId,
                "Inspections",
                MetadataV2ObjectType.Table,
                fields:
                [
                    new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.Integer },
                    new MetadataV2Field { Name = "parcel_id", Type = MetadataV2FieldType.Integer },
                ],
                accessPolicy: access)
            .AddResource(
                ManagedResourceId,
                "Managed Notes",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
                    new MetadataV2Field { Name = "title", Type = MetadataV2FieldType.String },
                ],
                accessPolicy: access)
            .AddStorageBinding("bind-parcels", ParcelsResourceId, "public.parcels", storageLayerId: ParcelsLayerId)
            .AddStorageBinding("bind-inspections", InspectionsResourceId, "public.inspections", storageLayerId: InspectionsLayerId)
            .AddStorageBinding("bind-managed", ManagedResourceId, "public.features", storageLayerId: ManagedLayerId)
            .AddService("svc-parcels", ServiceName, protocols: [ServiceProtocols.FeatureServer, ServiceProtocols.MapServer], accessPolicy: access)
            .AddPublication("pub-parcels-fs", "svc-parcels", ParcelsResourceId,
                layerIndex: 0, storageBindingId: "bind-parcels", publicationType: MetadataV2LayerType.EsriFeatureLayer)
            .AddPublication("pub-parcels-ms", "svc-parcels", ParcelsResourceId,
                layerIndex: 0, storageBindingId: "bind-parcels", publicationType: MetadataV2LayerType.EsriMapLayer)
            .AddPublication("pub-managed-fs", "svc-parcels", ManagedResourceId,
                layerIndex: 1, storageBindingId: "bind-managed", publicationType: MetadataV2LayerType.EsriFeatureLayer);

        var graph = builder.Build();

        return graph with
        {
            Resources = graph.Resources.Select(res => res.Metadata.Id switch
            {
                ParcelsResourceId => res with
                {
                    Display = new MetadataV2ObjectDisplay
                    {
                        MinScale = 25000,
                        MaxScale = 500,
                        DisplayField = "parcel_name",
                        DefaultVisibility = true,
                        Queryable = true,
                    },
                    Temporal = new MetadataV2ObjectTemporal
                    {
                        StartTimeField = "observed_at"
                    },
                    Editing = new MetadataV2ObjectEditing
                    {
                        GlobalIdField = "global_id",
                        CanModify = true,
                        SupportsAttachments = false,
                        SupportsRelatedRecords = true
                    },
                    Relationships = withExistingRelationship
                        ? [
                            new MetadataV2Relationship
                            {
                                Id = "rel-parcels-inspections",
                                Name = "Parcels to Inspections",
                                RelatedResourceId = InspectionsResourceId,
                                Role = "origin",
                                Cardinality = "one-to-many",
                                OriginField = "objectid",
                                DestinationField = "parcel_id",
                                GeoServicesRelationshipId = 1,
                            }
                        ]
                        : []
                },
                _ => res
            }).ToArray(),
            StorageBindings = graph.StorageBindings.Select(binding => binding.Metadata.Id switch
            {
                "bind-parcels" => binding with
                {
                    Capabilities = [MetadataV2StorageBindingCapability.Edit]
                },
                "bind-managed" => binding with
                {
                    Options = new Dictionary<string, JsonElement>
                    {
                        ["attributesColumn"] = JsonElement.Parse("\"attributes\""),
                        ["layerDiscriminatorColumn"] = JsonElement.Parse("\"layer_id\""),
                    }
                },
                _ => binding
            }).ToArray(),
            Publications = graph.Publications.Select(pub => pub.Metadata.Id == "pub-parcels-fs"
                ? pub with { Capabilities = ["Query", "Create", "Update"] }
                : pub).ToArray()
        };
    }

    private sealed class StubLayerTableIntrospectionService : ILayerTableIntrospectionService
    {
        public Dictionary<(string Schema, string Table), IReadOnlyList<IntrospectedTableColumn>> ColumnsByTable { get; } = new();

        public Dictionary<(string Schema, string Table), IReadOnlyList<IntrospectedForeignKey>> ForeignKeysByTable { get; } = new();

        public Task<IReadOnlyList<IntrospectedTableColumn>?> GetTableColumnsAsync(
            LayerTableIntrospectionTarget target,
            CancellationToken cancellationToken = default)
        {
            var key = (target.SchemaName.ToLowerInvariant(), target.TableName.ToLowerInvariant());
            return Task.FromResult(ColumnsByTable.TryGetValue(key, out var columns) ? columns : null);
        }

        public Task<IReadOnlyList<IntrospectedForeignKey>> GetForeignKeysAsync(
            LayerTableIntrospectionTarget target,
            CancellationToken cancellationToken = default)
        {
            var key = (target.SchemaName.ToLowerInvariant(), target.TableName.ToLowerInvariant());
            return Task.FromResult(ForeignKeysByTable.TryGetValue(key, out var fks)
                ? fks
                : Array.Empty<IntrospectedForeignKey>());
        }
    }

    private sealed class InMemoryLayerFieldConfigurationStore(IReadOnlyList<LayerFieldConfiguration> initial)
        : ILayerFieldConfigurationStore
    {
        private List<LayerFieldConfiguration> _rows = initial.ToList();

        public Task<IReadOnlyList<LayerFieldConfiguration>> GetFieldConfigurationsAsync(
            int layerId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<LayerFieldConfiguration>>(_rows.ToArray());

        public Task<IReadOnlyList<LayerFieldConfiguration>> UpdateFieldConfigurationsAsync(
            int layerId,
            IReadOnlyList<LayerFieldConfigurationUpdate> updates,
            CancellationToken cancellationToken = default)
        {
            foreach (var update in updates)
            {
                var idx = _rows.FindIndex(r => string.Equals(r.Name, update.Name, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    var current = _rows[idx];
                    _rows[idx] = current with
                    {
                        Alias = update.Alias,
                        Domain = update.Domain,
                        Hidden = update.Hidden ?? current.Hidden
                    };
                }
            }

            return Task.FromResult<IReadOnlyList<LayerFieldConfiguration>>(_rows.ToArray());
        }
    }
}
