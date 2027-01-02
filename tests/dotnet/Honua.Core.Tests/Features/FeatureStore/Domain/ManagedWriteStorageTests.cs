// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Core.Tests.Features.FeatureStore.Domain;

[Protocol(ProtocolNames.TestQuality)]
public sealed class ManagedWriteStorageTests
{
    private const string Graph = """
        {"services":[{"metadata":{"id":"svc","name":"svc"},"options":{"capabilities":["Query","Create","Update","Delete","Editing"]}}],
         "connections":[{"metadata":{"id":"conn"},"type":"managed"}],
         "resources":[{"metadata":{"id":"src","name":"src"},"storageBindingIds":["b-src"]},
                      {"metadata":{"id":"man","name":"man"},"storageBindingIds":["b-man"]}],
         "storageBindings":[
           {"metadata":{"id":"b-src"},"resourceId":"src","connectionId":"conn","storageType":"relational-table",
            "locator":"honua_data.imported_points","storageLayerId":7,"options":{"sourceBacked":true}},
           {"metadata":{"id":"b-man"},"resourceId":"man","storageType":"relational-table","locator":"features",
            "storageLayerId":8,"options":{"attributesColumn":"attributes","layerDiscriminatorColumn":"layer_id"}}],
         "publications":[{"metadata":{"id":"p-src"},"resourceId":"src","serviceId":"svc"},
                         {"metadata":{"id":"p-man"},"resourceId":"man","serviceId":"svc"},
                         {"metadata":{"id":"p-none"},"resourceId":"none","serviceId":"svc"}]}
        """;

    [UnitTest]
    [Operation(Operations.Create)]
    public void SourceTableOf_NamesOnlyTheSourceBackedPublication()
    {
        var snapshot = Snapshot();

        ManagedWriteStorage.SourceTableOf(snapshot, Publication(snapshot, "p-src")).Should().Be("honua_data.imported_points");
        ManagedWriteStorage.SourceTableOf(snapshot, Publication(snapshot, "p-man")).Should().BeNull();
        ManagedWriteStorage.SourceTableOf(snapshot, Publication(snapshot, "p-none")).Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public void SourceTableOf_ExternalConnectionWithoutSourceBackedOption_NamesTheSourceTable()
    {
        var node = JsonNode.Parse(Graph)!;
        node["storageBindings"]![0]!["options"] = new JsonObject();
        var snapshot = new MetadataV2GraphSnapshot(
            JsonSerializer.Deserialize(node.ToJsonString(), MetadataV2JsonContext.Default.MetadataV2Graph)!,
            "etag",
            DateTimeOffset.UnixEpoch);

        ManagedWriteStorage.SourceTableOf(snapshot, Publication(snapshot, "p-src"))
            .Should().Be("honua_data.imported_points");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public void SourceTableOf_ManagedSentinelConnectionWithoutSourceBackedOption_ReturnsNull()
    {
        var node = JsonNode.Parse(Graph)!;
        node["storageBindings"]![0]!["connectionId"] = "managed";
        node["storageBindings"]![0]!["options"] = new JsonObject();
        var snapshot = new MetadataV2GraphSnapshot(
            JsonSerializer.Deserialize(node.ToJsonString(), MetadataV2JsonContext.Default.MetadataV2Graph)!,
            "etag",
            DateTimeOffset.UnixEpoch);

        ManagedWriteStorage.SourceTableOf(snapshot, Publication(snapshot, "p-src")).Should().BeNull();
    }

    [UnitTheory]
    [Operation(Operations.Create)]
    [InlineData(null)]
    [InlineData("managed")]
    public void SourceTableOf_SourceBackedExternalSchemaFeaturesWithManagedColumns_ReturnsSourceTable(string? connectionId)
    {
        var node = JsonNode.Parse(Graph)!;
        var binding = node["storageBindings"]![0]!;
        binding["connectionId"] = connectionId is null ? null : JsonValue.Create(connectionId);
        binding["locator"] = "external_schema.features";
        binding["options"] = JsonNode.Parse("""
            {"sourceBacked":true,"schemaName":"external_schema","tableName":"features",
             "attributesColumn":"attributes","layerDiscriminatorColumn":"layer_id"}
            """);
        var snapshot = Snapshot(node).WithManagedFeatureSchema("honua");

        ManagedWriteStorage.SourceTableOf(snapshot, Publication(snapshot, "p-src"))
            .Should().Be("external_schema.features");
    }

    [UnitTheory]
    [Operation(Operations.Create)]
    [InlineData("acme", null)]
    [InlineData("honua", "honua.features")]
    public void SourceTableOf_CustomManagedSchema_ServesOnlyTheTableInThatSchema(string bindingSchema, string? expected)
    {
        var node = JsonNode.Parse(Graph)!;
        var binding = node["storageBindings"]![0]!;
        binding["connectionId"] = null;
        binding["locator"] = $"{bindingSchema}.features";
        binding["options"] = new JsonObject
        {
            ["sourceBacked"] = true,
            ["schemaName"] = bindingSchema,
            ["tableName"] = "features",
            ["attributesColumn"] = "attributes",
            ["layerDiscriminatorColumn"] = "layer_id"
        };
        var snapshot = Snapshot(node).WithManagedFeatureSchema("acme");

        ManagedWriteStorage.SourceTableOf(snapshot, Publication(snapshot, "p-src")).Should().Be(expected);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void WithoutUnservableEdits_SourceBackedPublication_KeepsOnlyReadCapabilities()
    {
        var snapshot = Snapshot();
        var service = snapshot.Graph.Services.Single();

        var advertised = ManagedWriteStorage.WithoutUnservableEdits(snapshot, service, Publication(snapshot, "p-src"));

        advertised.Capabilities.Should().Equal("Query");
        MetadataV2EditCapabilities.Supports(service, advertised, MetadataV2EditCapabilities.Create).Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void WithoutUnservableEdits_ManagedPublication_IsUnchanged()
    {
        var snapshot = Snapshot();
        var publication = Publication(snapshot, "p-man");

        ManagedWriteStorage.WithoutUnservableEdits(snapshot, snapshot.Graph.Services.Single(), publication)
            .Should().BeSameAs(publication);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void WithoutUnservableEdits_OnlyPreservesEditCapabilitiesForTheBoundPublication()
    {
        var snapshot = Snapshot();
        var publication = Publication(snapshot, "p-src");
        var service = snapshot.Graph.Services.Single();
        new PublicationEditAvailability(snapshot, new HashSet<string> { "p-src" }).Project(service, publication)
            .Should().BeSameAs(publication);
        new PublicationEditAvailability(snapshot, new HashSet<string> { "p-man" }).Project(service, publication)
            .Capabilities.Should().Equal("Query");
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public void Raster_IsNeverWrittenAsFeatures()
    {
        var node = JsonNode.Parse(Graph)!;
        node["resources"]!.AsArray().Add(JsonNode.Parse("""{"metadata":{"id":"ras","name":"ras"},"type":"raster-dataset","storageBindingIds":["b-ras"]}"""));
        node["storageBindings"]!.AsArray().Add(JsonNode.Parse("""
            {"metadata":{"id":"b-ras"},"resourceId":"ras","storageType":"relational-table","locator":"honua.raster_data","storageLayerId":9}
            """));
        node["publications"]!.AsArray().Add(JsonNode.Parse("""{"metadata":{"id":"p-ras"},"resourceId":"ras","serviceId":"svc"}"""));
        var snapshot = Snapshot(node);
        var publication = Publication(snapshot, "p-ras");

        ManagedWriteStorage.SourceTableOf(snapshot, publication).Should().Be("honua.raster_data");
        ManagedWriteStorage.WithoutUnservableEdits(snapshot, snapshot.Graph.Services.Single(), publication)
            .Capabilities.Should().Equal("Query");
        ManagedWriteStorage.SourceTableOf(snapshot, Publication(snapshot, "p-man")).Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public void SourceTableOf_NonRelationalOrUnmappableBinding_FailsClosed()
    {
        var node = JsonNode.Parse(Graph)!;
        node["resources"]!.AsArray().Add(JsonNode.Parse("""{"metadata":{"id":"file","name":"file"},"storageBindingIds":["b-file"]}"""));
        node["storageBindings"]!.AsArray().Add(JsonNode.Parse("""
            {"metadata":{"id":"b-file"},"resourceId":"file","storageType":"geojson","locator":"data/points.geojson","storageLayerId":10}
            """));
        node["publications"]!.AsArray().Add(JsonNode.Parse("""{"metadata":{"id":"p-file"},"resourceId":"file","serviceId":"svc"}"""));
        node["resources"]!.AsArray().Add(JsonNode.Parse("""{"metadata":{"id":"bad","name":"bad"},"storageBindingIds":["b-bad"]}"""));
        node["storageBindings"]!.AsArray().Add(JsonNode.Parse("""
            {"metadata":{"id":"b-bad"},"resourceId":"bad","storageType":"relational-table","locator":"","storageLayerId":11}
            """));
        node["publications"]!.AsArray().Add(JsonNode.Parse("""{"metadata":{"id":"p-bad"},"resourceId":"bad","serviceId":"svc"}"""));
        var snapshot = Snapshot(node);

        ManagedWriteStorage.SourceTableOf(snapshot, Publication(snapshot, "p-file")).Should().Be("data/points.geojson");
        ManagedWriteStorage.SourceTableOf(snapshot, Publication(snapshot, "p-bad")).Should().Be("b-bad");
    }

    private static MetadataV2Layer Publication(MetadataV2GraphSnapshot snapshot, string id)
        => snapshot.Graph.Publications.Single(publication => publication.Metadata.Id == id);

    private static MetadataV2GraphSnapshot Snapshot() => Snapshot(JsonNode.Parse(Graph)!);

    private static MetadataV2GraphSnapshot Snapshot(JsonNode graph)
        => new(JsonSerializer.Deserialize(graph.ToJsonString(), MetadataV2JsonContext.Default.MetadataV2Graph)!,
            "etag", DateTimeOffset.UnixEpoch);
}
