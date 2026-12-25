// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Tests.Features.Security;

// A feature service and an image service.
public sealed class RasterCatalogFixture : IAsyncLifetime
{
    public enum CatalogOrder
    {
        FeaturesFirst,
        RasterFirst,
    }

    public const string Editor = "layer-editor";
    public const string FeatureService = "feature-service";
    public const string RasterService = "image-service";
    public const string RasterServiceName = "images";
    public const string FeatureDataset = "feature-dataset";
    public const string RasterDataset = "raster-dataset";
    private const string Referer = "https://raster-catalog.example/";
    private static readonly string[] _editing = ["Query", "Create", "Update", "Delete", "Editing", "Sync"];
    private static readonly MetadataV2ObjectEditing _withAttachments = new() { CanModify = true, SupportsAttachments = true };
    private MetadataV2Graph? _catalog;

    public WebAppFixture App { get; } = new WebAppFixture()
        .UsePrivateDatabase()
        .WithTestLicense(HonuaEdition.Enterprise)
        .WithTestAuthorization()
        .ConfigureWebHost(static builder => builder.UseSetting("Capabilities:Experimental:versioning.branch:Enabled", "true"))
        .ConfigureServices(InstalledFeatureWriter.Use);

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();
        await SqlAsync("""
            CREATE TABLE seeded_features AS SELECT * FROM features WHERE layer_id = 0;
            CREATE TABLE imagery AS SELECT objectid, geometry, attributes->>'name' AS name FROM seeded_features;
            ALTER TABLE honua.attachments
                ADD COLUMN IF NOT EXISTS attachment_origin TEXT,
                ADD COLUMN IF NOT EXISTS import_source TEXT,
                ADD COLUMN IF NOT EXISTS import_parent_id BIGINT,
                ADD COLUMN IF NOT EXISTS import_attachment_id BIGINT,
                ADD COLUMN IF NOT EXISTS import_generation UUID;
            INSERT INTO honua.attachments (id, layer_id, feature_id, filename, content_type, size, storage_path)
            VALUES (900001, 0, 1, 'kept.txt', 'text/plain', 4, 'kept.txt');
            CREATE TABLE seeded_attachments AS SELECT * FROM honua.attachments WHERE layer_id = 0;
            SELECT 1;
            """);
        _catalog = BuildCatalog();
    }

    private MetadataV2Graph BuildCatalog()
    {
        var published = App.GetCurrentV2GraphSnapshot().Graph.Publications;
        return new TestMetadataV2GraphBuilder()
            .AddResource(FeatureDataset, "places", MetadataV2ObjectType.FeatureDataset, Fields, spatial: Points)
            .AddResource(RasterDataset, "imagery", MetadataV2ObjectType.RasterDataset)
            .AddStorageBinding("feature-storage", FeatureDataset, "features", storageLayerId: 0, options: Columns(new()
            {
                ["attributesColumn"] = "attributes",
                ["layerDiscriminatorColumn"] = "layer_id",
            }))
            .AddStorageBinding("raster-storage", RasterDataset, "imagery", storageLayerId: 0, options: Columns(new()))
            .AddService(FeatureService, "test", protocols: [ServiceProtocols.FeatureServer])
            .AddService(RasterService, "test", protocols: [ServiceProtocols.ImageServer])
            .AddPublication("feature-layer", FeatureService, FeatureDataset, layerIndex: 0, serviceLocalId: "places",
                publicationType: published.Single(static layer => layer.Metadata.Id == "pub-feature-0").PublicationType)
            .AddPublication("raster-layer", RasterService, RasterDataset, layerIndex: 0, serviceLocalId: "imagery",
                publicationType: published.Single(static layer => layer.Metadata.Id == "pub-image-test").PublicationType)
            .Build();
    }

    private static MetadataV2Field[] Fields =>
    [
        new() { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
        new() { Name = "name", Type = MetadataV2FieldType.String, Nullable = true },
        new() { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = true, SemanticRoles = ["geometry"] },
    ];

    private static MetadataV2ObjectSpatial Points => new()
    {
        SpatialReference = MetadataV2SpatialReference.Wgs84,
        GeometryType = MetadataV2GeometryType.Point,
        PrimaryGeometryField = "shape",
        SupportedCrs = [MetadataV2SpatialReference.Wgs84],
    };

    private static Dictionary<string, JsonElement> Columns(Dictionary<string, string> more)
        => new Dictionary<string, string>(more) { ["primaryKeyColumn"] = "objectid", ["geometryColumn"] = "geometry" }
            .ToDictionary(static option => option.Key, static option => JsonSerializer.SerializeToElement(option.Value));

    public Task DisposeAsync() => App.DisposeAsync();

    public Task RestoreAsync()
        => SqlAsync("""
            DELETE FROM features WHERE layer_id = 0;
            INSERT INTO features SELECT * FROM seeded_features;
            DELETE FROM honua.attachments WHERE layer_id = 0;
            INSERT INTO honua.attachments SELECT * FROM seeded_attachments;
            SELECT 1;
            """);

    // Every service and layer has every protocol, declares editing and has the given access policy. Each service has its own name.
    public void PublishForEditing(AccessPolicy policy, CatalogOrder order = CatalogOrder.FeaturesFirst)
        => App.MutateV2Graph(current => InOrder(order, _catalog! with
        {
            Revision = current.Revision + 1,
            Environment = current.Environment,
            Services =
            [
                .. _catalog.Services.Select(service => service with
                {
                    Metadata = service.Metadata.Id == RasterService ? service.Metadata with { Name = RasterServiceName } : service.Metadata,
                    AccessPolicy = policy,
                    Protocols = ServiceProtocols.All,
                    Options = new Dictionary<string, JsonElement> { ["capabilities"] = JsonSerializer.SerializeToElement(_editing) },
                }),
            ],
            Publications = [.. _catalog.Publications.Select(static layer => layer with { Capabilities = _editing })],
            Resources = [.. _catalog.Resources.Select(resource => resource with { AccessPolicy = policy, Editing = _withAttachments })],
        }));

    private static MetadataV2Graph InOrder(CatalogOrder order, MetadataV2Graph graph)
        => order == CatalogOrder.FeaturesFirst
            ? graph
            : graph with
            {
                Resources = [.. graph.Resources.Reverse()],
                StorageBindings = [.. graph.StorageBindings.Reverse()],
                Services = [.. graph.Services.Reverse()],
                Publications = [.. graph.Publications.Reverse()],
            };

    // Removes the feature layer.
    public void WithdrawFeatureLayer()
        => App.MutateV2Graph(static graph => graph with
        {
            Publications = [.. graph.Publications.Where(static layer => layer.ResourceId != FeatureDataset)],
        });

    // The raster also declares the fields and geometry of the features.
    public void DescribeRasterAsFeatures()
        => App.MutateV2Graph(static graph => graph with
        {
            Resources =
            [
                .. graph.Resources.Select(static resource => resource.Metadata.Id == RasterDataset
                    ? resource with { SchemaFields = Fields, Spatial = Points }
                    : resource),
            ],
        });

    public void PublishCatalog()
        => App.MutateV2Graph(current => _catalog! with { Revision = current.Revision + 1, Environment = current.Environment });

    public void PublishRasterAsFeatureLayer()
    {
        var featureLayer = _catalog!.Publications.First(static layer => layer.ServiceId == FeatureService).PublicationType;
        App.MutateV2Graph(graph => graph with
        {
            Publications =
            [
                .. graph.Publications.Select(layer => layer.ServiceId == RasterService ? layer with { PublicationType = featureLayer } : layer),
            ],
        });
    }

    public async Task<HttpClient> EditorAsync()
    {
        var token = await App.GetService<IPortalTokenIssuer>().IssueAsync(
            new PortalTokenIssueRequest(
                Editor, Editor, TenantId: null, Roles: [Editor], PortalTokenClientType.Referer, Referer, DateTimeOffset.UtcNow.AddMinutes(30)),
            CancellationToken.None);
        return App.CreateClient(client =>
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            client.DefaultRequestHeaders.Referrer = new Uri(Referer);
        });
    }

    // The image service publishes the features too, as layer 1.
    public void AddFeatureLayerToTheImageService()
        => App.MutateV2Graph(static graph =>
        {
            var features = graph.Publications.Single(static layer => layer.ServiceId == FeatureService);
            return graph with
            {
                Publications =
                [
                    .. graph.Publications,
                    features with
                    {
                        Metadata = new MetadataV2ObjectMetadata { Id = "feature-layer-of-images", Name = "places" },
                        ServiceId = RasterService,
                        LayerIndex = 1,
                    },
                ],
            };
        });

    // The features of layer 0, their attachments and the edits that versions hold of them.
    public Task<string> StoredAsync()
        => SqlAsync("""
            SELECT concat_ws(' ',
                (SELECT md5(string_agg(f::text, ',' ORDER BY f::text)) FROM features f WHERE layer_id = 0),
                (SELECT md5(string_agg(a::text, ',' ORDER BY a::text)) FROM honua.attachments a WHERE layer_id = 0),
                (SELECT md5(string_agg(e::text, ',' ORDER BY e::text)) FROM honua.version_edits e WHERE layer_id = 0));
            """);

    private async Task<string> SqlAsync(string sql)
    {
        await using var connection = await App.Postgres.GetConnectionAsync(App.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture)!;
    }
}
