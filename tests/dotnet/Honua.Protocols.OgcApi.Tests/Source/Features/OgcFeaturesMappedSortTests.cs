// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Honua.TestKit.Providers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

[Collection("Database")]
[Protocol(TestProtocols.OgcApiFeatures)]
[Operation(Operations.Query)]
public sealed class OgcFeaturesMappedSortTests : IAsyncLifetime
{
    private const string Page = "/ogc/features/collections/1/items?f=json&limit=1&sortby=";
    private const string Table = "sort_parcels";
    private readonly WebAppFixture _fixture = new();
    private readonly FieldMasks _masks = new();

    public async Task InitializeAsync()
    {
        _fixture.ReplaceService<IFieldMaskSource>(_masks);
        _fixture.ReplaceService<IOptions<LimitsOptions>>(Options.Create(new LimitsOptions { Query = new QueryLimits { MaxOffset = 3 } }));
        await _fixture.InitializeAsync();
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        // The extra columns sort oppositely to the primary key. Only some publications expose them.
        command.CommandText = $"""
            CREATE TABLE {Table} (
                objectid bigint PRIMARY KEY, geom geometry(Point, 4326) NOT NULL,
                name text, area double precision, type text, id bigint, created_at timestamptz
            );
            INSERT INTO {Table} VALUES
                (1, ST_SetSRID(ST_MakePoint(-122.39, 37.78), 4326), 'first', 1, 'office', 20, '2025-02-01'),
                (2, ST_SetSRID(ST_MakePoint(-122.38, 37.79), 4326), 'second', 2, 'office', 10, '2025-01-01');
            """;
        await command.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_PublicationAlias_ReturnsOnlyProjectedNameAndExactCount()
    {
        BindAliasedSource();
        using var client = _fixture.CreateClient();
        using var json = JsonDocument.Parse(await client.GetStringAsync(Page + "-label&properties=label"));
        json.RootElement.GetProperty("numberMatched").GetInt32().Should().Be(2);
        var feature = json.RootElement.GetProperty("features").EnumerateArray().Single();
        var property = feature.GetProperty("properties").EnumerateObject().Single();
        property.Name.Should().Be("label");
        property.Value.GetString().Should().Be("second");
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_CsvPublicationAlias_ReturnsOnlyProjectedColumnAndValue()
    {
        BindAliasedSource();
        using var client = _fixture.CreateClient();
        using var reader = new StringReader(await client.GetStringAsync(
            "/ogc/features/collections/1/items?f=csv&limit=1&sortby=-label&properties=label"));
        reader.ReadLine().Should().Be("id,label,geometry");
        reader.ReadLine().Should().StartWith("2,second,");
        reader.ReadLine().Should().BeNull();
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_CsvAliasedIdentifier_FillsProjectedIdentifierColumn()
    {
        BindAliasedSource(new Dictionary<string, string> { ["objectid"] = "parcel_id" });
        using var client = _fixture.CreateClient();
        using var reader = new StringReader(await client.GetStringAsync(
            "/ogc/features/collections/1/items?f=csv&limit=1&sortby=-name&properties=parcel_id"));
        reader.ReadLine().Should().Be("id,parcel_id,geometry");
        reader.ReadLine().Should().StartWith("2,2,");
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_PublicationAliasMatchingPhysicalName_ProjectsOnlySelectedProperty()
    {
        BindAliasedSource(new Dictionary<string, string> { ["name"] = "type", ["type"] = "category" });
        using var client = _fixture.CreateClient();
        using var json = JsonDocument.Parse(await client.GetStringAsync(Page + "-type&properties=category"));
        json.RootElement.GetProperty("numberMatched").GetInt32().Should().Be(2);
        var feature = json.RootElement.GetProperty("features").EnumerateArray().Single();
        var property = feature.GetProperty("properties").EnumerateObject().Single();
        property.Name.Should().Be("category");
        property.Value.GetString().Should().Be("office");
    }

    [IntegrationTheory]
    [InlineData("category")]
    [InlineData("land&\"use")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_OverlappingAliases_FiltersAndLinksUsePublishedName(string alias)
    {
        BindAliasedSource(new Dictionary<string, string> { ["name"] = "type", ["type"] = alias });
        await _fixture.Postgres.ExecuteAsync($"INSERT INTO {Table} (objectid, geom, name, type) " +
            $"SELECT objectid + 2, geom, name, CASE WHEN objectid = 1 THEN type ELSE 'retail' END FROM {Table}", _fixture.CurrentSchema!);
        using var client = _fixture.CreateClient();
        var predicate = Uri.EscapeDataString(alias) + "=office";
        using var json = JsonDocument.Parse(await client.GetStringAsync(Page + "-type&offset=1&" + predicate));
        json.RootElement.GetProperty("numberMatched").GetInt32().Should().Be(3);
        var links = json.RootElement.GetProperty("links").EnumerateArray().ToArray();
        string Href(string rel) => links.Single(l => l.GetProperty("rel").GetString() == rel).GetProperty("href").GetString()!;
        Href("prev").Should().EndWith($"?sortby=-type&{predicate}&limit=1&offset=0&f=json");
        Href("next").Should().EndWith($"?sortby=-type&{predicate}&limit=1&offset=2&f=json");
        links.Where(l => l.GetProperty("rel").GetString() == "alternate").Should().NotBeEmpty()
            .And.OnlyContain(l => l.GetProperty("href").GetString()!.Contains("&" + predicate + "&f=", StringComparison.Ordinal));
        using var next = JsonDocument.Parse(await client.GetStringAsync(Href("next")));
        next.RootElement.GetProperty("numberMatched").GetInt32().Should().Be(3);
        next.RootElement.GetProperty("features")[0].GetProperty("properties").GetProperty(alias).GetString().Should().Be("office");
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_CsvPublicationAliasMatchingPhysicalName_ProjectsOnlySelectedColumn()
    {
        BindAliasedSource(new Dictionary<string, string> { ["name"] = "type", ["type"] = "category" });
        using var client = _fixture.CreateClient();
        using var reader = new StringReader(await client.GetStringAsync(
            "/ogc/features/collections/1/items?f=csv&limit=1&sortby=-type&properties=category"));
        reader.ReadLine().Should().Be("id,category,geometry");
        reader.ReadLine().Should().StartWith("2,office,");
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_CsvComputedAlias_UsesUnprojectedOperandsWithoutReturningThem()
    {
        BindComputedArea();
        using var client = _fixture.CreateClient();
        using var reader = new StringReader(await client.GetStringAsync(
            "/ogc/features/collections/1/items?f=csv&limit=1&sortby=-name&properties=total"));
        reader.ReadLine().Should().Be("id,total,geometry");
        reader.ReadLine().Should().StartWith("2,4,");
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_DefaultProjection_CalculatesAliasWithoutBackingColumn()
    {
        BindComputedArea();
        using var client = _fixture.CreateClient();
        using var json = JsonDocument.Parse(await client.GetStringAsync(Page + "-name"));
        json.RootElement.GetProperty("numberMatched").GetInt32().Should().Be(2);
        var properties = json.RootElement.GetProperty("features")[0].GetProperty("properties");
        properties.GetProperty("area").GetDouble().Should().Be(2);
        properties.GetProperty("total").GetDouble().Should().Be(4);
        properties.TryGetProperty("double_area", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_PublicIdOtherThanTheRowKey_ContinuesByPublishedIdCursor()
    {
        await _fixture.Postgres.ExecuteAsync(
            $"INSERT INTO {Table} (objectid, geom, name, type, id) SELECT n, ST_SetSRID(ST_MakePoint(n, n), 4326), 'row', 'office', 90 - n FROM generate_series(3, 8) n",
            _fixture.CurrentSchema!);
        BindSource(new MetadataV2Field
        {
            Name = "public_key",
            SourceColumn = "id",
            Type = MetadataV2FieldType.BigInteger,
            Nullable = false,
            SemanticRoles = ["id.primary"]
        });
        var nextLink = await NextLinkAtMaximumOffsetAsync();
        nextLink.Should().Contain("cursor=83");

        using var client = _fixture.CreateClient();
        using var nextJson = JsonDocument.Parse(await client.GetStringAsync(nextLink!));
        nextJson.RootElement.GetProperty("features")[0].GetProperty("id").GetInt64().Should().Be(84);

        BindSource();
        (await NextLinkAtMaximumOffsetAsync()).Should().Contain("cursor=");
    }

    private async Task<string?> NextLinkAtMaximumOffsetAsync()
    {
        using var client = _fixture.CreateClient();
        using var response = await client.GetAsync("/ogc/features/collections/1/items?f=json&limit=1&offset=3");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK, body);
        using var json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("features").GetArrayLength().Should().Be(1);
        return json.RootElement.GetProperty("links").EnumerateArray()
            .Where(link => link.GetProperty("rel").GetString() == "next")
            .Select(link => link.GetProperty("href").GetString())
            .SingleOrDefault();
    }

    private void BindComputedArea()
    {
        var aliases = new Dictionary<string, string> { ["double_area"] = "total" };
        var computed = new MetadataV2Field
        {
            Name = "double_area",
            Type = MetadataV2FieldType.Double,
            Expression = "$feature.area * 2"
        };
        BindAliasedSource(aliases, computed);
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_MappedIdAliases_OrderByPublishedKeyPreservingDirectionAndPrecedence()
    {
        BindSource();
        using var client = _fixture.CreateClient();
        (await FirstNameAsync(client, "id")).Should().Be("first");
        (await FirstNameAsync(client, "type,-ID")).Should().Be("second");
        (await FirstNameAsync(client, "area,-id")).Should().Be("first");
        (await FirstNameAsync(client, "-object_id")).Should().Be("second");
        (await FirstNameAsync(client, "objectid")).Should().Be("first");
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_MappedPublishedFields_TakePrecedenceOverCoreAliases()
    {
        BindSource(new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.BigInteger },
            new MetadataV2Field { Name = "created_at", Type = MetadataV2FieldType.DateTime });
        using var client = _fixture.CreateClient();
        (await FirstNameAsync(client, "ID")).Should().Be("second");
        (await FirstNameAsync(client, "created_at")).Should().Be("second");
        (await FirstNameAsync(client, "objectid")).Should().Be("first");
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_MappedImplicitObjectId_PreservesStorageKeyAliases()
    {
        var graph = ProviderSmokeGraph.Build(Table, "unregistered", "postgis");
        SetSource(graph, graph.Resources.Single().SchemaFields.Where(field => field.Name != "objectid").ToArray());
        using var client = _fixture.CreateClient();
        (await FirstNameAsync(client, "objectid")).Should().Be("first");
        (await FirstNameAsync(client, "-object_id")).Should().Be("second");
        (await FirstNameAsync(client, "id")).Should().Be("first");
    }

    [IntegrationTheory]
    [InlineData("created_at")]
    [InlineData("name,-UPDATED_AT")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_UnpublishedTimestamps_AllowedOnlyOnManagedStorage(string sort)
    {
        using var client = _fixture.CreateClient();
        using var managed = await client.GetAsync("/ogc/features/collections/0/items?f=json&limit=1&sortby=" + sort);
        managed.StatusCode.Should().Be(HttpStatusCode.OK);
        BindSource();
        using var mapped = await client.GetAsync(Page + sort);
        mapped.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_HiddenIdField_DoesNotFallBackToVisibleKey()
    {
        BindSource(new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.BigInteger, Hidden = true });
        using var client = _fixture.CreateClient();
        using var response = await client.GetAsync(Page + "-ID");
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await FirstNameAsync(client, "objectid")).Should().Be("first");
    }

    [IntegrationTheory]
    [InlineData("-id")]
    [InlineData("object_id")]
    [InlineData("objectid")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_MaskedPrimaryKey_RejectsSortThroughEveryAlias(string sort)
    {
        _masks.Names = ["objectid"];
        BindSource();
        using var client = _fixture.CreateClient();
        using var response = await client.GetAsync(Page + sort);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTheory]
    [InlineData("id", null, HttpStatusCode.OK)]
    [InlineData("-object_id", null, HttpStatusCode.OK)]
    [InlineData("id", "objectid", HttpStatusCode.BadRequest)]
    [InlineData("-object_id", "objectid", HttpStatusCode.BadRequest)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_ManagedKeyAliases_RespectPhysicalKeyMask(string sort, string? mask, HttpStatusCode expected)
    {
        _masks.Names = mask is null ? [] : [mask];
        using var client = _fixture.CreateClient();
        using var response = await client.GetAsync("/ogc/features/collections/0/items?f=json&limit=1&sortby=" + sort);
        response.StatusCode.Should().Be(expected);
    }

    [IntegrationTheory]
    [InlineData(null)]
    [InlineData("public_key")]
    [InlineData("objectid")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_MappedDistinctPublicAndPhysicalIds_CheckTheirOwnMasks(string? mask)
    {
        _masks.Names = mask is null ? [] : [mask];
        BindSource(new MetadataV2Field
        {
            Name = "public_key",
            SourceColumn = "id",
            Type = MetadataV2FieldType.BigInteger,
            Nullable = false,
            SemanticRoles = ["id.primary"]
        });
        using var client = _fixture.CreateClient();
        using var published = await client.GetAsync(Page + "id");
        using var physical = await client.GetAsync(Page + "object_id");
        published.StatusCode.Should().Be(mask == "public_key" ? HttpStatusCode.BadRequest : HttpStatusCode.OK);
        // Even an allowed sort cannot return features with a masked public ID.
        physical.StatusCode.Should().Be(mask is null ? HttpStatusCode.OK : HttpStatusCode.BadRequest);
        if (mask is null)
        {
            (await FirstNameAsync(client, "id")).Should().Be("second");
            (await FirstNameAsync(client, "object_id")).Should().Be("first");
        }
    }

    [IntegrationTheory]
    [InlineData("id", "A")]
    [InlineData("-id", "Z")]
    [InlineData("attributes", "A")]
    [InlineData("-attributes", "Z")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_PublicIdNamedLikeDocumentColumn_IgnoresMaskedSiblingWhenSorting(string sort, string expected)
    {
        _masks.Names = ["a"];
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            ALTER TABLE {Table} ADD COLUMN attributes jsonb;
            UPDATE {Table} SET attributes = jsonb_build_object(
                'a', objectid, 'attributes', CASE WHEN objectid = 1 THEN 'Z' ELSE 'A' END, 'name', name);
            """;
        await command.ExecuteNonQueryAsync();
        BindDocumentSource();

        using var client = _fixture.CreateClient();
        await AssertDocumentIdAsync(client, sort, expected);
        command.CommandText = $"UPDATE {Table} SET attributes = attributes || jsonb_build_object('a', 3 - objectid)";
        await command.ExecuteNonQueryAsync();
        await AssertDocumentIdAsync(client, sort, expected);
    }

    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_ShadowedPublicSortKeyWithMaskedPhysicalSibling_SortsAndFiltersByPublishedColumn()
    {
        await _fixture.Postgres.ExecuteAsync($"""
            ALTER TABLE {Table} ADD COLUMN priority integer, ADD COLUMN display_priority integer;
            UPDATE {Table} SET priority = objectid, display_priority = 3 - objectid;
            """, _fixture.CurrentSchema!);
        BindSource(
            new MetadataV2Field { Name = "staff_priority", SourceColumn = "priority", Type = MetadataV2FieldType.Integer },
            new MetadataV2Field { Name = "priority", SourceColumn = "display_priority", Type = MetadataV2FieldType.Integer });

        _masks.Names = ["staff_priority"];
        using var client = _fixture.CreateClient();
        using var asc = JsonDocument.Parse(await client.GetStringAsync(Page + "priority"));
        var ascFeature = asc.RootElement.GetProperty("features").EnumerateArray().Single();
        ascFeature.GetProperty("id").GetInt64().Should().Be(2);
        ascFeature.GetProperty("properties").GetProperty("priority").GetInt32().Should().Be(1);
        ascFeature.GetProperty("properties").TryGetProperty("staff_priority", out _).Should().BeFalse();

        using var filtered = JsonDocument.Parse(await client.GetStringAsync(
            "/ogc/features/collections/1/items?f=json&limit=10&filter=priority=1&sortby=priority"));
        filtered.RootElement.GetProperty("numberMatched").GetInt32().Should().Be(1);
        filtered.RootElement.GetProperty("features").EnumerateArray().Single().GetProperty("id").GetInt64().Should().Be(2);

        using var maskedSort = await client.GetAsync(Page + "staff_priority");
        maskedSort.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        _masks.Names = ["priority"];
        using var maskedPublishedSort = await client.GetAsync(Page + "priority");
        maskedPublishedSort.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        using var visibleSibling = JsonDocument.Parse(await client.GetStringAsync(Page + "staff_priority"));
        var siblingFeature = visibleSibling.RootElement.GetProperty("features").EnumerateArray().Single();
        siblingFeature.GetProperty("id").GetInt64().Should().Be(1);
        siblingFeature.GetProperty("properties").GetProperty("staff_priority").GetInt32().Should().Be(1);
        siblingFeature.GetProperty("properties").TryGetProperty("priority", out _).Should().BeFalse();
    }

    private void BindDocumentSource()
    {
        var graph = ProviderSmokeGraph.Build(Table, "unregistered", "postgis");
        var binding = graph.StorageBindings.Single();
        var options = new Dictionary<string, JsonElement>(binding.Options)
        {
            ["attributesColumn"] = JsonSerializer.SerializeToElement("attributes")
        };
        var fields = graph.Resources.Single().SchemaFields
            .Select(field => field.Name == "objectid" ? field with { SemanticRoles = [] } : field);
        SetSource(graph with { StorageBindings = [binding with { Options = options }] },
        [
            .. fields,
            new() { Name = "attributes", Type = MetadataV2FieldType.String, Nullable = false, SemanticRoles = ["id.primary"] },
            new() { Name = "a", Type = MetadataV2FieldType.BigInteger }
        ]);
    }

    private static async Task AssertDocumentIdAsync(HttpClient client, string sort, string expected)
    {
        using var json = JsonDocument.Parse(await client.GetStringAsync(Page + sort));
        var feature = json.RootElement.GetProperty("features")[0];
        feature.GetProperty("id").GetString().Should().Be(expected);
        feature.GetProperty("properties").TryGetProperty("a", out _).Should().BeFalse();
    }

    private void BindAliasedSource(IReadOnlyDictionary<string, string>? aliases = null, params MetadataV2Field[] extraFields)
    {
        var graph = ProviderSmokeGraph.Build(Table, "unregistered", "postgis");
        aliases ??= new Dictionary<string, string> { ["name"] = "label" };
        var publications = graph.Publications.Select(layer => layer with { FieldAliases = aliases }).ToArray();
        SetSource(graph with { Publications = publications }, [.. graph.Resources.Single().SchemaFields, .. extraFields]);
    }

    private void BindSource(params MetadataV2Field[] extraFields)
    {
        var graph = ProviderSmokeGraph.Build(Table, "unregistered", "postgis");
        var fields = graph.Resources.Single().SchemaFields;
        if (extraFields.Any(field => field.SemanticRoles.Contains("id.primary")))
        {
            fields = fields.Select(field => field.Name == "objectid" ? field with { SemanticRoles = [] } : field).ToArray();
        }

        SetSource(graph, [.. fields, .. extraFields]);
    }

    private void SetSource(MetadataV2Graph graph, IReadOnlyList<MetadataV2Field> fields)
    {
        var schema = _fixture.CurrentSchema!;
        var binding = graph.StorageBindings.Single();
        var options = new Dictionary<string, JsonElement>(binding.Options)
        {
            ["schemaName"] = JsonSerializer.SerializeToElement(schema),
            ["tableName"] = JsonSerializer.SerializeToElement(Table),
            ["sourceBacked"] = JsonSerializer.SerializeToElement(true)
        };
        _fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>().SetGraph(graph with
        {
            Resources = [graph.Resources.Single() with { SchemaFields = fields }],
            StorageBindings = [binding with { Options = options }]
        }, schema: schema);
    }

    private static async Task<string?> FirstNameAsync(HttpClient client, string sort)
    {
        using var json = JsonDocument.Parse(await client.GetStringAsync(Page + sort));
        return json.RootElement.GetProperty("features")[0].GetProperty("properties").GetProperty("name").GetString();
    }

    private sealed class FieldMasks : IFieldMaskSource
    {
        public ImmutableArray<string> Names { get; set; } = [];

        public Task<ImmutableArray<string>> ResolveAsync(
            MetadataV2Object resource, CancellationToken cancellationToken = default) => Task.FromResult(Names);
    }
}
