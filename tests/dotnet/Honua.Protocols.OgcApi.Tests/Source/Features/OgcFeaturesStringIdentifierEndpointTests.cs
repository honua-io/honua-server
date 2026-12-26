// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geometry.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Events;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.TestKit.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

[Protocol(TestProtocols.OgcApiFeatures)]
public sealed class OgcFeaturesStringIdentifierEndpointTests
{
    private const int StringIdLayerId = 99;

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_WithStringIds_ReturnsMatchingFeature()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        var response = await client.GetAsync($"/ogc/features/collections/{StringIdLayerId}/items?ids=alpha-1");

        response.Be200Ok();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var features = document.RootElement.GetProperty("features").EnumerateArray().ToArray();
        features.Should().ContainSingle();
        features[0].GetProperty("id").GetString().Should().Be("alpha-1");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_WithStringCollectionId_ReturnsMatchingFeature()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/ogc/features/collections/String%20ID%20Layer/items?ids=alpha-1");

        response.Be200Ok();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var features = document.RootElement.GetProperty("features").EnumerateArray().ToArray();
        features.Should().ContainSingle();
        features[0].GetProperty("id").GetString().Should().Be("alpha-1");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task GetItems_WithNumericLookingStringCollectionId_ResolvesCollectionName()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/ogc/features/collections/123/items?ids=alpha-1");

        response.Be200Ok();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var features = document.RootElement.GetProperty("features").EnumerateArray().ToArray();
        features.Should().ContainSingle();
        features[0].GetProperty("properties").GetProperty("name").GetString().Should().Be("Numeric Collection Name Alpha");
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task GetItem_WithStringFeatureId_ReturnsFeature()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        var response = await client.GetAsync($"/ogc/features/collections/{StringIdLayerId}/items/alpha-1");

        response.Be200Ok();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("id").GetString().Should().Be("alpha-1");
        document.RootElement.GetProperty("properties").GetProperty("name").GetString().Should().Be("String ID Alpha");
    }

    [IntegrationTheory]
    [InlineData("O'Brien & Sons")]
    [InlineData("transcript--2026")]
    [InlineData("50%25 slope")]
    [InlineData("roads/main")]
    [Operation(Operations.GetById)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task GetItem_WithPunctuationInTheId_ReturnsFeature(string id)
    {
        var stored = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("id", id).Add("name", "Named"));
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(StringIdLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [stored]));
        reader.GetAsync(StringIdLayerId, 1, Arg.Any<CancellationToken>()).Returns(stored);
        using var factory = CreateFactory(reader);
        using var client = factory.CreateClient();

        var response = await client.GetAsync(
            $"/ogc/features/collections/{StringIdLayerId}/items/{Uri.EscapeDataString(id)}");

        response.Be200Ok();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("id").GetString().Should().Be(id);
    }

    [IntegrationTheory]
    [InlineData(false, "alpha-1", 1)]
    [InlineData(true, "alpha-1", 0)]
    [InlineData(true, "other", 1)]
    [Operation(Operations.GetById)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task GetItem_WithPagedPublicId_OnlyReusesMatchingStorageSnapshotsForGml(
        bool returnsSnapshots, string lookupId, int expectedGets)
    {
        var reader = Substitute.For<IFeatureReader, IPagedFeatureReader>();
        var attributes = ImmutableDictionary<string, object?>.Empty.Add("id", "alpha-1").Add("name", "String ID Alpha");
        var snapshot = Feature.Create(1, null, attributes);
        var lookup = returnsSnapshots
            ? Feature.Create(1, null, attributes.SetItem("id", lookupId))
            : Feature.Create(1, null, attributes.Remove("name"));
        var pages = (IPagedFeatureReader)reader;
        var publications = new List<string?>();
        T RecordRead<T>(T row)
        {
            publications.Add(LayerDefinitionFilterScope.Current?.Metadata.Id);
            return row;
        }

        pages.ReturnsStorageSnapshots(Arg.Any<FeatureQuery>()).Returns(returnsSnapshots);
        pages.QueryPageAsync(StringIdLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => RecordRead(PagedQueryResult<Feature>.Create([lookup])));
        reader.GetAsync(StringIdLayerId, 1, Arg.Any<CancellationToken>()).Returns(_ => RecordRead(snapshot));
        using var factory = CreateFactory(reader);
        using var client = factory.CreateClient();

        var response = await client.GetAsync($"/ogc/features/collections/{StringIdLayerId}/items/alpha-1?f=gml");

        response.Be200Ok();
        var gml = await response.Content.ReadAsStringAsync();
        gml.Should().Contain("alpha-1").And.Contain("String ID Alpha");
        publications.Should().HaveCount(1 + expectedGets).And.OnlyContain(id => id == "pub-string-id-layer");
        await pages.Received(1).QueryPageAsync(StringIdLayerId,
            Arg.Is<FeatureQuery>(query => query.Limit == 1 && query.SqlFilter != null), Arg.Any<CancellationToken>());
        await reader.DidNotReceive().QueryAsync(StringIdLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        await reader.Received(expectedGets).GetAsync(StringIdLayerId, 1, Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task GetItem_WithNumericStringFeatureId_UsesPublicIdentifierBeforeObjectId()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        var response = await client.GetAsync($"/ogc/features/collections/{StringIdLayerId}/items/1");

        response.Be200Ok();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("id").GetString().Should().Be("1");
        document.RootElement.GetProperty("properties").GetProperty("name").GetString().Should().Be("String ID Numeric Collision");
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task GetItem_WithNumericObjectIdButNoPublicIdentifier_ReturnsNotFound()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        var response = await client.GetAsync($"/ogc/features/collections/{StringIdLayerId}/items/2");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task GetItem_WithLeadingZeroStringFeatureId_PreservesIdentifier()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        var response = await client.GetAsync($"/ogc/features/collections/{StringIdLayerId}/items/001");

        response.Be200Ok();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("id").GetString().Should().Be("001");
        document.RootElement.GetProperty("properties").GetProperty("name").GetString().Should().Be("String ID Leading Zero");
    }

    [IntegrationTest]
    [Operation(Operations.GetById)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task GetItem_WithSpaceInStringFeatureId_EscapesLinks()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        var response = await client.GetAsync($"/ogc/features/collections/{StringIdLayerId}/items/space%20id");

        response.Be200Ok();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("id").GetString().Should().Be("space id");

        var links = document.RootElement.GetProperty("links").EnumerateArray().ToArray();
        var selfHref = links.Single(link => link.GetProperty("rel").GetString() == "self").GetProperty("href").GetString();
        selfHref.Should().Contain("/items/space%20id");
        selfHref.Should().NotContain("/items/space id");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task PutItem_WithStringFeatureId_UsesPublicIdentifier()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var feature = new GeoJsonFeature
        {
            Type = "Feature",
            Id = "alpha-1",
            Geometry = new SimpleGeoJsonGeometry
            {
                Type = "Point",
                CoordinatesJson = "[-122.1, 37.1]"
            },
            Properties = new Dictionary<string, object?>
            {
                ["id"] = "alpha-1",
                ["name"] = "String ID Alpha Updated"
            }
        };

        using var content = new StringContent(JsonSerializer.Serialize(feature), Encoding.UTF8);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(MediaTypes.GeoJson);

        var response = await client.PutAsync(
            $"/ogc/features/collections/{StringIdLayerId}/items/alpha-1",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("id").GetString().Should().Be("alpha-1");
        document.RootElement.GetProperty("properties").GetProperty("name").GetString().Should().Be("String ID Alpha Updated");
    }

    [IntegrationTest]
    [Operation(Operations.Create, Operations.GetById)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task CreateItem_WithTopLevelStringFeatureId_StoresPublicIdentifier()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        const string publicId = "top-level-created";
        var feature = new GeoJsonFeature
        {
            Type = "Feature",
            Id = publicId,
            Geometry = new SimpleGeoJsonGeometry
            {
                Type = "Point",
                CoordinatesJson = "[-122.7, 37.7]"
            },
            Properties = new Dictionary<string, object?>
            {
                ["name"] = "Top Level ID Created"
            }
        };

        using var content = new StringContent(JsonSerializer.Serialize(feature), Encoding.UTF8);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(MediaTypes.GeoJson);

        var response = await client.PostAsync(
            $"/ogc/features/collections/{StringIdLayerId}/items",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        using var createDocument = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        createDocument.RootElement.GetProperty("id").GetString().Should().Be(publicId);
        createDocument.RootElement.GetProperty("properties").GetProperty("id").GetString().Should().Be(publicId);

        var getResponse = await client.GetAsync(
            $"/ogc/features/collections/{StringIdLayerId}/items/{publicId}");

        getResponse.Be200Ok();
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items")]
    public async Task CreateItem_WithConflictingTopLevelAndPropertyIds_ReturnsBadRequest()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var feature = new GeoJsonFeature
        {
            Type = "Feature",
            Id = "top-level-id",
            Geometry = new SimpleGeoJsonGeometry
            {
                Type = "Point",
                CoordinatesJson = "[-122.7, 37.7]"
            },
            Properties = new Dictionary<string, object?>
            {
                ["id"] = "property-id",
                ["name"] = "Conflicting IDs"
            }
        };

        using var content = new StringContent(JsonSerializer.Serialize(feature), Encoding.UTF8);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(MediaTypes.GeoJson);

        var response = await client.PostAsync(
            $"/ogc/features/collections/{StringIdLayerId}/items",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task PutItem_WithTopLevelOnlyStringFeatureId_PreservesPublicIdentifier()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var feature = new GeoJsonFeature
        {
            Type = "Feature",
            Id = "alpha-1",
            Geometry = new SimpleGeoJsonGeometry
            {
                Type = "Point",
                CoordinatesJson = "[-122.1, 37.1]"
            },
            Properties = new Dictionary<string, object?>
            {
                ["name"] = "Top Level Only Updated"
            }
        };

        using var content = new StringContent(JsonSerializer.Serialize(feature), Encoding.UTF8);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(MediaTypes.GeoJson);

        var response = await client.PutAsync(
            $"/ogc/features/collections/{StringIdLayerId}/items/alpha-1",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("id").GetString().Should().Be("alpha-1");
        document.RootElement.GetProperty("properties").GetProperty("id").GetString().Should().Be("alpha-1");
        document.RootElement.GetProperty("properties").GetProperty("name").GetString().Should().Be("Top Level Only Updated");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task PutItem_WithInternalObjectIdPayloadId_ReturnsBadRequest()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var feature = new GeoJsonFeature
        {
            Type = "Feature",
            Id = 1,
            Geometry = new SimpleGeoJsonGeometry
            {
                Type = "Point",
                CoordinatesJson = "[-122.1, 37.1]"
            },
            Properties = new Dictionary<string, object?>
            {
                ["id"] = "alpha-1",
                ["name"] = "Should Not Update"
            }
        };

        using var content = new StringContent(JsonSerializer.Serialize(feature), Encoding.UTF8);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(MediaTypes.GeoJson);

        var response = await client.PutAsync(
            $"/ogc/features/collections/{StringIdLayerId}/items/alpha-1",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task PutItem_WithMismatchedPublicIdProperty_ReturnsBadRequest()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var feature = new GeoJsonFeature
        {
            Type = "Feature",
            Id = "alpha-1",
            Geometry = new SimpleGeoJsonGeometry
            {
                Type = "Point",
                CoordinatesJson = "[-122.1, 37.1]"
            },
            Properties = new Dictionary<string, object?>
            {
                ["id"] = "beta-2",
                ["name"] = "Should Not Update"
            }
        };

        using var content = new StringContent(JsonSerializer.Serialize(feature), Encoding.UTF8);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(MediaTypes.GeoJson);

        var response = await client.PutAsync(
            $"/ogc/features/collections/{StringIdLayerId}/items/alpha-1",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task PatchItem_WithMismatchedPublicIdProperty_ReturnsBadRequest()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Patch,
            $"/ogc/features/collections/{StringIdLayerId}/items/alpha-1")
        {
            Content = new StringContent(
                """
                {
                  "properties": {
                    "id": "beta-2",
                    "name": "Should Not Update"
                  }
                }
                """,
                Encoding.UTF8,
                "application/merge-patch+json")
        };

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Operation(Operations.BulkUpdate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public async Task BatchUpdate_WithMismatchedPayloadPublicId_ReturnsUnprocessableEntity()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        var batchRequest = new BatchRequest
        {
            Operations =
            [
                new BatchOperation
                {
                    Id = "update-mismatched-id",
                    Type = "UPDATE",
                    FeatureId = "alpha-1",
                    Feature = new GeoJsonFeature
                    {
                        Type = "Feature",
                        Id = "beta-2",
                        Geometry = new SimpleGeoJsonGeometry
                        {
                            Type = "Point",
                            CoordinatesJson = "[-122.6, 37.6]"
                        },
                        Properties = new Dictionary<string, object?>
                        {
                            ["id"] = "beta-2",
                            ["name"] = "Should Not Update"
                        }
                    }
                }
            ]
        };

        using var content = new StringContent(
            JsonSerializer.Serialize(batchRequest, OgcJsonContext.Default.BatchRequest),
            Encoding.UTF8);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(MediaTypes.Json);

        var response = await client.PostAsync(
            $"/ogc/features/collections/{StringIdLayerId}/items/batch",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var responseContent = await response.Content.ReadAsStringAsync();
        var batchResponse = JsonSerializer.Deserialize(responseContent, OgcJsonContext.Default.BatchOperationResponse);
        batchResponse.Should().NotBeNull();
        batchResponse!.HasErrors.Should().BeTrue();
        batchResponse.Results.Should().ContainSingle(result =>
            result.OperationId == "update-mismatched-id" &&
            !result.IsSuccess &&
            result.StatusCode == 400);
    }

    [IntegrationTest]
    [Operation(Operations.BulkCreate, Operations.GetById)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task BatchCreate_WithStringFeatureId_ReturnsPublicIdentifierUsableForGet()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();
        const string publicId = "created-public-1";
        var batchRequest = new BatchRequest
        {
            Operations =
            [
                new BatchOperation
                {
                    Id = "create-string-id",
                    Type = "CREATE",
                    Feature = new GeoJsonFeature
                    {
                        Type = "Feature",
                        Id = publicId,
                        Geometry = new SimpleGeoJsonGeometry
                        {
                            Type = "Point",
                            CoordinatesJson = "[-122.6, 37.6]"
                        },
                        Properties = new Dictionary<string, object?>
                        {
                            ["id"] = publicId,
                            ["name"] = "String ID Batch Created"
                        }
                    }
                }
            ]
        };

        using var content = new StringContent(
            JsonSerializer.Serialize(batchRequest, OgcJsonContext.Default.BatchRequest),
            Encoding.UTF8);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(MediaTypes.Json);

        var response = await client.PostAsync(
            $"/ogc/features/collections/{StringIdLayerId}/items/batch",
            content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var responseContent = await response.Content.ReadAsStringAsync();
        var batchResponse = JsonSerializer.Deserialize(responseContent, OgcJsonContext.Default.BatchOperationResponse);
        batchResponse.Should().NotBeNull();
        batchResponse!.HasErrors.Should().BeFalse();
        batchResponse.Results.Should().ContainSingle();

        var result = batchResponse.Results.Single();
        result.OperationId.Should().Be("create-string-id");
        result.IsSuccess.Should().BeTrue();
        result.StatusCode.Should().Be(201);
        result.FeatureId.Should().Be(publicId);

        var getResponse = await client.GetAsync(
            $"/ogc/features/collections/{StringIdLayerId}/items/{Uri.EscapeDataString(result.FeatureId!)}");

        getResponse.Be200Ok();
        using var document = JsonDocument.Parse(await getResponse.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("id").GetString().Should().Be(publicId);
        document.RootElement.GetProperty("properties").GetProperty("name").GetString().Should().Be("String ID Batch Created");
    }

    private static WebApplicationFactory<Program> CreateFactory(IFeatureReader? reader = null)
    {
        return TestWebApplicationFactory.CreateForEnvironment("Test", builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TestFeatureStore>();
                services.RemoveAll<IFeatureReader>();
                services.RemoveAll<IFeatureWriter>();
                services.RemoveAll<ITileProvider>();
                services.RemoveAll<IRelationshipStore>();
                services.RemoveAll<IStreamingFeatureStore>();
                services.RemoveAll<ICrsRegistry>();
                services.RemoveAll<ICoordinateTransformService>();
                services.RemoveAll<IGeometryTopologyValidator>();
                services.RemoveAll<ISqlFilterTranslator>();
                services.AddSingleton<TestFeatureStore>();
                services.AddSingleton<IFeatureReader>(provider => reader ?? provider.GetRequiredService<TestFeatureStore>());
                services.AddSingleton<IFeatureWriter>(provider => provider.GetRequiredService<TestFeatureStore>());
                services.AddSingleton<ITileProvider>(provider => provider.GetRequiredService<TestFeatureStore>());
                services.AddSingleton<IRelationshipStore>(provider => provider.GetRequiredService<TestFeatureStore>());
                services.AddSingleton<IStreamingFeatureStore>(provider => provider.GetRequiredService<TestFeatureStore>());
                services.AddSingleton<ICrsRegistry, StringIdCrsRegistry>();
                services.AddSingleton<ICoordinateTransformService, IdentityCoordinateTransformService>();
                services.AddSingleton<IGeometryTopologyValidator, NoOpGeometryTopologyValidator>();
                services.AddScoped<ISqlFilterTranslator, StringIdSqlFilterTranslator>();
                services.Replace(ServiceDescriptor.Singleton(Substitute.For<IFeatureChangeEventPublisher>()));

                // V2-ported OGC API Features endpoints resolve collections through
                // IMetadataV2GraphProvider; mirror the v1 StringIdLayerCatalog content
                // on the V2 graph so the V2 ValidateCollectionWithAccessV2Async + storage
                // layer id resolution match the layers this fixture exposes.
                services.RemoveAll<IMetadataV2GraphProvider>();
                services.AddSingleton<IMetadataV2GraphProvider>(_ => BuildStringIdGraphProvider());

                // OGC API Features writes are Community; these string-id tests should
                // reach validation and edit behavior without a paid edit entitlement.
            });
        });
    }

    private sealed class StringIdSqlFilterTranslator : ISqlFilterTranslator
    {
        public SqlFragment Translate(FilterExpression filter, MetadataV2Object resource)
            => TranslateCore(filter);

        private static SqlFragment TranslateCore(FilterExpression filter)
        {
            if (filter is BinaryExpression
                {
                    Left: PropertyReference { PropertyName: "id" },
                    Operator: BinaryOperator.In,
                    Right: ValueList valueList
                })
            {
                var values = valueList.Values
                    .OfType<Literal>()
                    .Select(static literal => literal.Value)
                    .ToArray();
                var parameterNames = values
                    .Select(static (_, index) => $"@p{index}")
                    .ToArray();

                return new SqlFragment(
                    $"id IN ({string.Join(", ", parameterNames)})",
                    values);
            }

            return new SqlFragment("1=1", Array.Empty<object?>());
        }
    }

    private sealed class IdentityCoordinateTransformService : ICoordinateTransformService
    {
        public ValueTask<(double MinX, double MinY, double MaxX, double MaxY)?> TransformExtentAsync(
            double minX,
            double minY,
            double maxX,
            double maxY,
            int fromSrid,
            int toSrid,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<(double MinX, double MinY, double MaxX, double MaxY)?>((minX, minY, maxX, maxY));

        public ValueTask<(double X, double Y)?> TransformPointAsync(
            double x,
            double y,
            int fromSrid,
            int toSrid,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<(double X, double Y)?>((x, y));
    }

    private sealed class NoOpGeometryTopologyValidator : IGeometryTopologyValidator
    {
        public Task<GeometryValidationResult> ValidateTopologyAsync(byte[] wkb, CancellationToken cancellationToken = default)
            => Task.FromResult(GeometryValidationResult.Success());

        public Task<GeometryRepairResult> RepairAsync(byte[] wkb, CancellationToken cancellationToken = default)
            => Task.FromResult(GeometryRepairResult.NotNeeded(wkb));
    }

    private sealed class StringIdCrsRegistry : ICrsRegistry
    {
        private static readonly CrsDefinition Crs84 = new(
            "http://www.opengis.net/def/crs/OGC/1.3/CRS84",
            4326,
            AxisOrder.EastNorth,
            true);

        private static readonly CrsDefinition Epsg4326 = new(
            "http://www.opengis.net/def/crs/EPSG/0/4326",
            4326,
            AxisOrder.NorthEast,
            true);

        public ValueTask<CrsDefinition?> ResolveAsync(string? crsIdentifier, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(crsIdentifier) ||
                crsIdentifier.Equals(Crs84.Uri, StringComparison.OrdinalIgnoreCase) ||
                crsIdentifier.Equals("CRS84", StringComparison.OrdinalIgnoreCase))
            {
                return ValueTask.FromResult<CrsDefinition?>(Crs84);
            }

            if (crsIdentifier.Equals(Epsg4326.Uri, StringComparison.OrdinalIgnoreCase) ||
                crsIdentifier.Equals("EPSG:4326", StringComparison.OrdinalIgnoreCase))
            {
                return ValueTask.FromResult<CrsDefinition?>(Epsg4326);
            }

            return ValueTask.FromResult<CrsDefinition?>(null);
        }

        public ValueTask<CrsDefinition?> ResolveBySridAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<CrsDefinition?>(srid == 4326 ? Epsg4326 : null);

        public ValueTask<bool> IsSridSupportedAsync(int srid, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(srid == 4326);
    }

    private static TestMetadataV2GraphProvider BuildStringIdGraphProvider()
    {
        // Mirror the v1 StringIdLayerCatalog content (StringIdLayerId=99 + 100).
        // Both layers carry a string-typed public id field plus an integer object id
        // so the V2 OGC API Features routes can resolve string/feature-id lookups.
        var openAccessPolicy = new Honua.Core.Features.Security.Domain.AccessPolicy
        {
            AllowAnonymous = true,
            AllowAnonymousWrite = true,
        };
        MetadataV2Field[] fields =
        [
            new()
            {
                Name = "id",
                Type = MetadataV2FieldType.String,
                Nullable = false,
                Length = 64,
                SemanticRoles = new[] { "id.primary" },
            },
            new() { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
            new() { Name = "name", Type = MetadataV2FieldType.String, Length = 255 },
        ];

        return new TestMetadataV2GraphBuilder()
            .AddService(
                "svc-string-ids",
                "string-ids",
                route: "/ogc/features",
                protocols: new[] { MetadataV2ServiceProtocols.OgcFeatures },
                accessPolicy: openAccessPolicy)
            .AddResource(
                "res-string-id-layer",
                "String ID Layer",
                MetadataV2ObjectType.FeatureDataset,
                fields: fields,
                accessPolicy: openAccessPolicy)
            .AddResource(
                "res-numeric-name-layer",
                "123",
                MetadataV2ObjectType.FeatureDataset,
                fields: fields,
                accessPolicy: openAccessPolicy)
            .AddPublication(
                id: "pub-string-id-layer",
                serviceId: "svc-string-ids",
                resourceId: "res-string-id-layer",
                layerIndex: StringIdLayerId,
                path: "String ID Layer",
                serviceLocalId: StringIdLayerId.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .AddPublication(
                id: "pub-numeric-name-layer",
                serviceId: "svc-string-ids",
                resourceId: "res-numeric-name-layer",
                layerIndex: 100,
                serviceLocalId: "123")
            .BuildProvider();
    }
}
