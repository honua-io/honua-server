// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Admin;

// A parcels layer stored in a server-database table, an inspections table that references it, and a layer kept in
// the managed feature store, published on one FeatureServer and MapServer service.
internal static class LayerSettingsTestHost
{
    internal const string ServiceName = "parcels-svc";
    internal const string ParcelsResourceId = "res-parcels";
    internal const string InspectionsResourceId = "res-inspections";
    internal const int ParcelsLayerId = 500;
    internal const int InspectionsLayerId = 501;
    internal const int ManagedLayerId = 502;
    private const string AdminPassword = "layer-settings-test-admin-key";

    internal static async Task<WebAppFixture> StartAsync(MetadataV2Graph graph, Action<IServiceCollection>? configure = null)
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
                configure?.Invoke(services);
            });
        await fixture.InitializeAsync();
        return fixture;
    }

    internal static HttpClient CreateAdminClient(WebAppFixture fixture)
        => fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

    internal static async Task<HttpResponseMessage> PutJsonAsync(HttpClient client, string path, string payload)
    {
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        return await client.PutAsync(path, content);
    }

    internal static async Task<JsonElement> ReadDataAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("data").Clone();
    }

    internal static MetadataV2Graph Graph()
    {
        var graph = WithParcels(Builder().Build(), parcels => parcels with
        {
            Display = new MetadataV2ObjectDisplay { MinScale = 25000, MaxScale = 500, DisplayField = "parcel_name" }
        });
        return graph with
        {
            StorageBindings = [.. graph.StorageBindings.Select(binding => binding.Metadata.Id == "bind-parcels"
                ? binding with { Capabilities = [MetadataV2StorageBindingCapability.Edit] }
                : binding)]
        };
    }

    internal static MetadataV2Graph GraphWithInspectionsRelationship() => WithParcels(Graph(), parcels => parcels with
    {
        Relationships =
        [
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
    });

    internal static MetadataV2Graph WithParcels(MetadataV2Graph graph, Func<MetadataV2Object, MetadataV2Object> change) => graph with
    {
        Resources = [.. graph.Resources.Select(resource => resource.Metadata.Id == ParcelsResourceId ? change(resource) : resource)]
    };

    private static TestMetadataV2GraphBuilder Builder()
    {
        var access = new AccessPolicy { AllowAnonymous = true, AllowAnonymousWrite = false };
        return new TestMetadataV2GraphBuilder()
            .AddResource(ParcelsResourceId, "Parcels", MetadataV2ObjectType.FeatureDataset, ParcelFields(), access,
                temporal: new MetadataV2ObjectTemporal { StartTimeField = "observed_at" })
            .AddResource(InspectionsResourceId, "Inspections", MetadataV2ObjectType.Table,
                [Field("id", MetadataV2FieldType.Integer), Field("parcel_id", MetadataV2FieldType.Integer)], access)
            .AddResource("res-managed", "Managed Notes", MetadataV2ObjectType.FeatureDataset,
                [Field("objectid", MetadataV2FieldType.Integer), Field("title", MetadataV2FieldType.String)], access)
            .WithEditing(ParcelsResourceId, new MetadataV2ObjectEditing { GlobalIdField = "global_id", CanModify = true })
            .AddStorageBinding("bind-parcels", ParcelsResourceId, "public.parcels", storageLayerId: ParcelsLayerId)
            .AddStorageBinding("bind-inspections", InspectionsResourceId, "public.inspections", storageLayerId: InspectionsLayerId)
            .AddStorageBinding("bind-managed", "res-managed", "public.features", storageLayerId: ManagedLayerId, options: ManagedStoreOptions())
            .AddService("svc-parcels", ServiceName, protocols: [ServiceProtocols.FeatureServer, ServiceProtocols.MapServer], accessPolicy: access)
            .AddPublication("pub-parcels-fs", "svc-parcels", ParcelsResourceId,
                layerIndex: 0, storageBindingId: "bind-parcels", publicationType: MetadataV2LayerType.EsriFeatureLayer)
            .AddPublication("pub-parcels-ms", "svc-parcels", ParcelsResourceId,
                layerIndex: 0, storageBindingId: "bind-parcels", publicationType: MetadataV2LayerType.EsriMapLayer)
            .AddPublication("pub-managed-fs", "svc-parcels", "res-managed",
                layerIndex: 1, storageBindingId: "bind-managed", publicationType: MetadataV2LayerType.EsriFeatureLayer)
            .WithPublicationCapabilities("pub-parcels-fs", "Query", "Create", "Update");
    }

    private static MetadataV2Field[] ParcelFields() =>
    [
        Field("objectid", MetadataV2FieldType.Integer),
        Field("global_id", MetadataV2FieldType.Uuid),
        Field("parcel_name", MetadataV2FieldType.String),
        Field("owner_name", MetadataV2FieldType.String),
        Field("observed_at", MetadataV2FieldType.DateTime),
        Field("updated_at", MetadataV2FieldType.DateTime),
        Field("geom", MetadataV2FieldType.Geometry),
    ];

    private static MetadataV2Field Field(string name, MetadataV2FieldType type) => new() { Name = name, Type = type };

    private static Dictionary<string, JsonElement> ManagedStoreOptions() => new()
    {
        ["attributesColumn"] = JsonElement.Parse("\"attributes\""),
        ["layerDiscriminatorColumn"] = JsonElement.Parse("\"layer_id\""),
    };
}
