// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

// A discovery edit reaches every catalog encoding: the new title replaces the import-time title the publication
// was given at publish, and the record's metadata date moves so incremental harvesters pick the edit up.
public sealed partial class AdminDiscoveryMetadataEndpointsTests
{
    private const string EditedTitle = "County Tax Parcels 2024";
    private static readonly DateTimeOffset PublishedAt = new(2024, 1, 15, 0, 0, 0, TimeSpan.Zero);

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/discovery")]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items")]
    [Endpoint("GET /ogc/records/collections/{collectionId}/items/{recordId}")]
    public async Task UpdateLayerTitle_PublishedWithImportName_ReachesRecordsIsoAndDcat()
    {
        var recordId = SeedPublishedImportTitle();
        var client = _fixture.CreateAdminClient();
        const string path = "/api/v1/admin/metadata/layers/0/discovery";

        var response = await client.PutAsJsonAsync(path, new DiscoveryMetadataUpdateRequest
        {
            Etag = (await ReadAsync(client, path)).Etag,
            Title = EditedTitle,
            Keywords = [],
        }, DiscoveryMetadataJsonContext.Default.DiscoveryMetadataUpdateRequest);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        var recordPath = $"/ogc/records/collections/honua-catalog/items/{Uri.EscapeDataString(recordId)}";
        using (var record = JsonDocument.Parse(await client.GetStringAsync(recordPath)))
        {
            record.RootElement.GetProperty("properties").GetProperty("title").GetString().Should().Be(EditedTitle);
        }

        using (var dcat = JsonDocument.Parse(await client.GetStringAsync($"{recordPath}?f=dcat")))
        {
            dcat.RootElement.GetProperty("dct:title").GetString().Should().Be(EditedTitle);
            DateTimeOffset.Parse(dcat.RootElement.GetProperty("dct:modified").GetProperty("@value").GetString()!,
                System.Globalization.CultureInfo.InvariantCulture).Should().BeAfter(PublishedAt);
        }

        var iso = XDocument.Parse(await client.GetStringAsync($"{recordPath}?f=iso19139"));
        iso.Descendants().Should().Contain(element => element.Name.LocalName == "CharacterString" && element.Value == EditedTitle);
        DateTimeOffset.Parse(iso.Descendants().Single(element => element.Name.LocalName == "dateStamp").Value,
            System.Globalization.CultureInfo.InvariantCulture).Should().BeAfter(PublishedAt);

        using var search = JsonDocument.Parse(await client.GetStringAsync(
            $"/ogc/records/collections/honua-catalog/items?limit=1000&q={Uri.EscapeDataString(EditedTitle)}"));
        search.RootElement.GetProperty("features").EnumerateArray().Select(feature => feature.GetProperty("id").GetString())
            .Should().Contain(recordId);
    }

    [UnitTest]
    public void Apply_DatasetTitleEdit_PublicationsCarryingTheOldTitleFollowAndOthersKeepTheirs()
    {
        var editedAt = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var dataset = new MetadataV2ObjectMetadata { Id = "res-parcels", Name = "parcels_2024", Title = "parcels_2024", UpdatedAt = PublishedAt };
        MetadataV2Layer Publication(string id, string title) => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = id, Name = "0", Title = title, UpdatedAt = PublishedAt },
            ResourceId = dataset.Id,
        };
        var graph = new MetadataV2Graph
        {
            Resources = [new MetadataV2Object { Metadata = dataset }],
            Publications = [Publication("pub-import", " parcels_2024 "), Publication("pub-web", "Parcels for the web")],
        };
        var target = new Honua.Server.Features.Admin.DiscoveryMetadataTarget(
            dataset, new HashSet<string> { dataset.Id }, new HashSet<string>(), []);

        var edited = target.Apply(graph, new DiscoveryMetadataUpdateRequest { Etag = "e", Title = EditedTitle, Keywords = [] }, editedAt);

        edited.Resources.Single().Metadata.Should().Match<MetadataV2ObjectMetadata>(metadata =>
            metadata.Title == EditedTitle && metadata.UpdatedAt == editedAt);
        var followed = edited.Publications.Single(publication => publication.Metadata.Id == "pub-import").Metadata;
        followed.Title.Should().Be(EditedTitle);
        followed.UpdatedAt.Should().Be(editedAt);
        edited.Publications.Single(publication => publication.Metadata.Id == "pub-web").Metadata
            .Should().BeEquivalentTo(graph.Publications[1].Metadata);
    }

    // Publish gives each publication the import-time layer name as its own title and stamps every item with
    // the publish time; the seed reproduces that state for layer 0.
    private string SeedPublishedImportTitle()
    {
        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var resource = snapshot.Index.ResourcesByStorageLayerId[0];
        const string importName = "parcels_2024";
        _fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>().SetGraph(snapshot.Graph with
        {
            Revision = snapshot.Revision + 1,
            Resources = snapshot.Graph.Resources.Select(candidate => candidate.Metadata.Id == resource.Metadata.Id
                ? candidate with { Metadata = Published(candidate.Metadata) with { Title = importName } }
                : candidate).ToArray(),
            Publications = snapshot.Graph.Publications.Select(publication => publication.ResourceId == resource.Metadata.Id
                ? publication with { Metadata = Published(publication.Metadata) with { Title = importName } }
                : publication).ToArray(),
        }, schema: _fixture.MetadataGraphSchema);

        var seeded = _fixture.GetCurrentV2GraphSnapshot();
        var routable = seeded.Graph.Publications
            .Where(publication => publication.ResourceId == resource.Metadata.Id && seeded.IsRoutable(publication))
            .ToArray();
        return "layer:" + (routable.FirstOrDefault(publication => publication.IsPrimary) ?? routable.First()).Metadata.Id;
    }

    private static MetadataV2ObjectMetadata Published(MetadataV2ObjectMetadata metadata)
        => metadata with { CreatedAt = PublishedAt, UpdatedAt = PublishedAt };
}
