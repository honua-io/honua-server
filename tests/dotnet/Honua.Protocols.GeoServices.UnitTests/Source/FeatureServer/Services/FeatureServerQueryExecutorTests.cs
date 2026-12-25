// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.TestKit.Attributes;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Db.GeoServicesRest.Features.FeatureStore;
using Honua.Db.GeoServicesRest.Features.FeatureStore.Models;
using Honua.Db.GeoServicesRest.Features.FeatureStore.Services;
using Honua.Plugins.Abstractions;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using System.Collections.Immutable;
using System.Text.Json;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

public sealed partial class FeatureServerQueryExecutorTests
{
    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task CountAsync_WhenLayerMappingIsNotSourceBacked_UsesCanonicalFeatureReader()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        featureReader.CountAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(3L);
        var providerReader = Substitute.For<IFeatureReader>();
        var router = CreateProviderRouter(providerReader);
        var sut = CreateSut(featureReader, providerQueryRouter: router);
        var service = CreateService();
        var resource = CreatePointResource();
        var publication = CreatePublication(service, resource);

        var count = await sut.CountAsync(service, resource, publication, 7, new FeatureQuery(), CancellationToken.None);

        count.Should().Be(3L);
        await providerReader.DidNotReceive()
            .CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task CountAsync_WhenLayerMappingIsSourceBackedWithoutConnection_UsesProviderReader()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        var providerReader = Substitute.For<IFeatureReader>();
        providerReader.CountAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(5L);
        var router = CreateProviderRouter(providerReader);
        var service = CreateService();
        var resource = CreatePointResource(storageBindingIds: ["binding-roads"]);
        var publication = CreatePublication(service, resource, storageBindingId: "binding-roads");
        var graphProvider = CreateGraphProvider(
            service,
            resource,
            publication,
            CreateStorageBinding(resource, "binding-roads"));
        var sut = CreateSut(featureReader, providerQueryRouter: router, metadataGraphProvider: graphProvider);

        var count = await sut.CountAsync(service, resource, publication, 7, new FeatureQuery(), CancellationToken.None);

        count.Should().Be(5L);
        await featureReader.DidNotReceive()
            .CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryWithValidationAsync_WhenReaderThrowsArgumentException_ThrowsInvalidOperationException()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        featureReader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<QueryResult<Feature>>(new ArgumentException("Invalid where clause")));

        var sut = CreateSut(featureReader);

        Func<Task> act = () => sut.QueryWithValidationAsync(1, default, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Invalid query.");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryWithValidationAsync_WhenReaderThrowsSqlWordedException_PropagatesOriginalException()
    {
        var expected = new TimeoutException("SQL connection dropped unexpectedly");
        var featureReader = Substitute.For<IFeatureReader>();
        featureReader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<QueryResult<Feature>>(expected));

        var sut = CreateSut(featureReader);

        Func<Task> act = () => sut.QueryWithValidationAsync(1, default, CancellationToken.None);

        var thrown = await act.Should().ThrowExactlyAsync<TimeoutException>();
        thrown.Which.Should().BeSameAs(expected);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryFlatGeobufWithValidationAsync_WhenReaderThrowsArgumentException_ThrowsInvalidOperationException()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        featureReader.QueryFlatGeobufAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<byte[]?>(new ArgumentException("Invalid where clause")));

        var sut = CreateSut(featureReader);

        Func<Task> act = () => sut.QueryFlatGeobufWithValidationAsync(1, default, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Invalid query.");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryFlatGeobufWithValidationAsync_WhenReaderThrowsSqlWordedException_PropagatesOriginalException()
    {
        var expected = new TimeoutException("SQL connection dropped unexpectedly");
        var featureReader = Substitute.For<IFeatureReader>();
        featureReader.QueryFlatGeobufAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<byte[]?>(expected));

        var sut = CreateSut(featureReader);

        Func<Task> act = () => sut.QueryFlatGeobufWithValidationAsync(1, default, CancellationToken.None);

        var thrown = await act.Should().ThrowExactlyAsync<TimeoutException>();
        thrown.Which.Should().BeSameAs(expected);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryFlatGeobufWithValidationAsync_WhenReaderThrowsProviderException_PropagatesOriginalException()
    {
        var expected = new InvalidOperationException("Provider connection dropped");
        var featureReader = Substitute.For<IFeatureReader>();
        featureReader.QueryFlatGeobufAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<byte[]?>(expected));

        var sut = CreateSut(featureReader);

        Func<Task> act = () => sut.QueryFlatGeobufWithValidationAsync(1, default, CancellationToken.None);

        var thrown = await act.Should().ThrowExactlyAsync<InvalidOperationException>();
        thrown.Which.Should().BeSameAs(expected);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryGeobufWithValidationAsync_WhenReaderThrowsArgumentException_ThrowsInvalidOperationException()
    {
        var featureReader = Substitute.For<IFeatureReader, IGeobufFeatureStore>();
        ((IGeobufFeatureStore)featureReader).QueryGeobufAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<byte[]?>(new ArgumentException("Invalid where clause")));

        var sut = CreateSut(featureReader);

        Func<Task> act = () => sut.QueryGeobufWithValidationAsync(1, default, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Invalid query.");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryGeobufWithValidationAsync_WhenStoreNotSupported_ThrowsInvalidOperationException()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        var sut = CreateSut(featureReader);

        Func<Task> act = () => sut.QueryGeobufWithValidationAsync(1, default, CancellationToken.None);

        await act.Should().ThrowExactlyAsync<InvalidOperationException>()
            .WithMessage("Geobuf output is not supported by the configured feature store.");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryGeobufWithValidationAsync_WhenReaderThrowsProviderException_PropagatesOriginalException()
    {
        var expected = new InvalidOperationException("Provider connection dropped");
        var featureReader = Substitute.For<IFeatureReader, IGeobufFeatureStore>();
        ((IGeobufFeatureStore)featureReader).QueryGeobufAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<byte[]?>(expected));

        var sut = CreateSut(featureReader);

        Func<Task> act = () => sut.QueryGeobufWithValidationAsync(1, default, CancellationToken.None);

        var thrown = await act.Should().ThrowExactlyAsync<InvalidOperationException>();
        thrown.Which.Should().BeSameAs(expected);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryWithValidationAsync_WhenReaderThrowsProviderException_PropagatesOriginalException()
    {
        var expected = new InvalidOperationException("Provider connection dropped");
        var featureReader = Substitute.For<IFeatureReader>();
        featureReader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<QueryResult<Feature>>(expected));

        var sut = CreateSut(featureReader);

        Func<Task> act = () => sut.QueryWithValidationAsync(1, default, CancellationToken.None);

        var thrown = await act.Should().ThrowExactlyAsync<InvalidOperationException>();
        thrown.Which.Should().BeSameAs(expected);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryWithValidationAsync_WhenPagedQuerySupported_UsesPagedFastPath()
    {
        var featureReader = Substitute.For<IFeatureReader, IPagedFeatureReader>();
        var expectedItems = ImmutableArray.Create(CreateFeature(1, "alpha"), CreateFeature(2, "beta"));
        ((IPagedFeatureReader)featureReader)
            .QueryPageAsync(5, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(PagedQueryResult<Feature>.Create(expectedItems, hasMoreResults: true)));

        var sut = CreateSut(featureReader);
        var query = new FeatureQuery { Limit = 2 };

        var result = await sut.QueryWithValidationAsync(5, query, CancellationToken.None);

        result.Items.Should().BeEquivalentTo(expectedItems);
        result.HasMoreResults.Should().BeTrue();
        result.TotalCount.Should().Be(3);
        await ((IPagedFeatureReader)featureReader).Received(1).QueryPageAsync(5, query, Arg.Any<CancellationToken>());
        await featureReader.DidNotReceive().QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryWithValidationAsync_WhenLimitIsZero_UsesPagedFastPathAndPropagatesHasMoreResults()
    {
        var featureReader = Substitute.For<IFeatureReader, IPagedFeatureReader>();
        ((IPagedFeatureReader)featureReader)
            .QueryPageAsync(5, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(PagedQueryResult<Feature>.Create(ImmutableArray<Feature>.Empty, hasMoreResults: true)));

        var sut = CreateSut(featureReader);
        var query = new FeatureQuery { Limit = 0 };

        var result = await sut.QueryWithValidationAsync(5, query, CancellationToken.None);

        result.Items.Should().BeEmpty();
        result.HasMoreResults.Should().BeTrue();
        result.TotalCount.Should().Be(1);
        await ((IPagedFeatureReader)featureReader).Received(1).QueryPageAsync(5, query, Arg.Any<CancellationToken>());
        await featureReader.DidNotReceive().QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task StreamIdsAsync_NonStreamingReaderWithLimit_ProbesExtraRowAndWritesExceededTransferLimit()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        featureReader.QueryObjectIdsAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create(10L, 20L, 30L));
        var sut = CreateSut(featureReader);
        var context = CreateHttpContext();

        await sut.StreamIdsAsync(
            7,
            new FeatureQuery { Limit = 2 },
            "objectid",
            context,
            CancellationToken.None);

        var json = await ReadResponseAsync(context);
        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("objectIds").EnumerateArray().Select(e => e.GetInt64()).Should().Equal(10L, 20L);
        document.RootElement.GetProperty("exceededTransferLimit").GetBoolean().Should().BeTrue();
        await featureReader.Received(1).QueryObjectIdsAsync(
            7,
            Arg.Is<FeatureQuery>(q => q.Limit == 3 && q.ReturnPublicObjectIds),
            Arg.Any<CancellationToken>());
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryWithValidationAsync_WhenPagedQueryNotSupported_FallsBackToRegularQuery()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        var expected = QueryResult<Feature>.Create(
            totalCount: 2,
            items: ImmutableArray.Create(CreateFeature(1, "alpha"), CreateFeature(2, "beta")));
        featureReader.QueryAsync(5, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(expected));

        var sut = CreateSut(featureReader);
        var query = new FeatureQuery { Limit = 2 };

        var result = await sut.QueryWithValidationAsync(5, query, CancellationToken.None);

        result.Should().Be(expected);
        await featureReader.Received(1).QueryAsync(5, query, Arg.Any<CancellationToken>());
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task TryQueryRawGeoServicesPointJsonWithValidationAsync_SanitizesStoredAttributesAndInjectsObjectId()
    {
        var featureReader = Substitute.For<IFeatureReader, IPagedRawGeoServicesFeatureStore>();
        var rawStore = (IPagedRawGeoServicesFeatureStore)featureReader;
        var rawFeatures = ImmutableArray.Create(
            RawGeoServicesFeature.Create(
                42,
                "123",
                """{"id":999,"name":"alpha","extra":"leak","__internal":"secret"}""",
                1.5,
                2.5));
        rawStore.QueryGeoServicesRawPointPageAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(PagedQueryResult<RawGeoServicesFeature>.Create(rawFeatures)));

        var sut = CreateSut(featureReader);
        var resource = CreatePointResourceWithCustomObjectId();

        var result = await sut.TryQueryRawGeoServicesPointJsonWithValidationAsync(
            CreateQueryTarget(resource), new FeatureQuery { Limit = 1 }, CancellationToken.None);

        result.Should().NotBeNull();
        var (payload, count) = result!.Value;
        using var buffer = payload;
        count.Should().Be(1);
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        var feature = document.RootElement.GetProperty("features")[0];
        var attributes = feature.GetProperty("attributes");
        attributes.GetProperty("id").GetInt64().Should().Be(123);
        attributes.GetProperty("name").GetString().Should().Be("alpha");
        attributes.TryGetProperty("extra", out _).Should().BeFalse();
        attributes.TryGetProperty("__internal", out _).Should().BeFalse();
        feature.GetProperty("geometry").GetProperty("x").GetDouble().Should().Be(1.5);
        feature.GetProperty("geometry").GetProperty("y").GetDouble().Should().Be(2.5);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task TryQueryRawGeoServicesPointJsonWithValidationAsync_ComplexFields_ReturnJsonStrings()
    {
        var featureReader = Substitute.For<IFeatureReader, IPagedRawGeoServicesFeatureStore>();
        var rawStore = (IPagedRawGeoServicesFeatureStore)featureReader;
        var rawFeatures = ImmutableArray.Create(RawGeoServicesFeature.Create(42,
            attributesJson: """{"object_value":{"name":"A"},"array_value":[1,2],"empty":null,"number":12}""", x: 1.5, y: 2.5));
        rawStore.QueryGeoServicesRawPointPageAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(PagedQueryResult<RawGeoServicesFeature>.Create(rawFeatures)));
        var sut = CreateSut(featureReader);
        var resource = CreatePointResource() with
        {
            SchemaFields = [
                new MetadataV2Field { Name = "object_value", Type = MetadataV2FieldType.Json },
                new MetadataV2Field { Name = "array_value", Type = MetadataV2FieldType.Json },
                new MetadataV2Field { Name = "empty", Type = MetadataV2FieldType.Json },
                new MetadataV2Field { Name = "number", Type = MetadataV2FieldType.Integer }
            ]
        };
        var result = await sut.TryQueryRawGeoServicesPointJsonWithValidationAsync(
            CreateQueryTarget(resource), new FeatureQuery { Limit = 1 }, CancellationToken.None);

        result.Should().NotBeNull();
        var (payload, count) = result!.Value;
        using var buffer = payload;
        count.Should().Be(1);
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        var attributes = document.RootElement.GetProperty("features")[0].GetProperty("attributes");
        attributes.GetProperty("object_value").GetString().Should().Be("""{"name":"A"}""");
        attributes.GetProperty("array_value").GetString().Should().Be("[1,2]");
        attributes.GetProperty("empty").ValueKind.Should().Be(JsonValueKind.Null);
        attributes.GetProperty("number").GetInt32().Should().Be(12);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task TryQueryRawGeoServicesPointJsonWithValidationAsync_TemporalFields_PreserveCalendarDateAndEpoch()
    {
        var featureReader = Substitute.For<IFeatureReader, IPagedRawGeoServicesFeatureStore>();
        var rawStore = (IPagedRawGeoServicesFeatureStore)featureReader;
        var rawFeatures = ImmutableArray.Create(RawGeoServicesFeature.Create(42,
            attributesJson: """{"day":"2024-02-29T00:00:00+14:00","nullable_day":null,"timestamp":"2024-02-29T00:00:00Z"}""", x: 1.5, y: 2.5));
        rawStore.QueryGeoServicesRawPointPageAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(PagedQueryResult<RawGeoServicesFeature>.Create(rawFeatures)));
        var sut = CreateSut(featureReader);
        var resource = CreatePointResource() with
        {
            SchemaFields = [
                new MetadataV2Field { Name = "day", Type = MetadataV2FieldType.Date },
                new MetadataV2Field { Name = "nullable_day", Type = MetadataV2FieldType.Date },
                new MetadataV2Field { Name = "timestamp", Type = MetadataV2FieldType.DateTime }
            ]
        };
        var result = await sut.TryQueryRawGeoServicesPointJsonWithValidationAsync(
            CreateQueryTarget(resource), new FeatureQuery { Limit = 1 }, CancellationToken.None);

        result.Should().NotBeNull();
        var (payload, count) = result!.Value;
        using var buffer = payload;
        count.Should().Be(1);
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        var attributes = document.RootElement.GetProperty("features")[0].GetProperty("attributes");
        attributes.GetProperty("day").GetString().Should().Be("2024-02-29");
        attributes.GetProperty("nullable_day").ValueKind.Should().Be(JsonValueKind.Null);
        attributes.GetProperty("timestamp").GetInt64().Should().Be(new DateTimeOffset(2024, 2, 29, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds());
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task TryQueryRawGeoServicesPointJsonWithValidationAsync_WithNoStoredAttributes_InjectsInternalObjectId()
    {
        var featureReader = Substitute.For<IFeatureReader, IPagedRawGeoServicesFeatureStore>();
        var rawStore = (IPagedRawGeoServicesFeatureStore)featureReader;
        var rawFeatures = ImmutableArray.Create(RawGeoServicesFeature.Create(42, attributesJson: null, x: 1.5, y: 2.5));
        rawStore.QueryGeoServicesRawPointPageAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(PagedQueryResult<RawGeoServicesFeature>.Create(rawFeatures)));

        var sut = CreateSut(featureReader);
        var resource = CreatePointResource();

        var result = await sut.TryQueryRawGeoServicesPointJsonWithValidationAsync(
            CreateQueryTarget(resource), new FeatureQuery { Limit = 1 }, CancellationToken.None);

        result.Should().NotBeNull();
        var (payload, count) = result!.Value;
        using var buffer = payload;
        count.Should().Be(1);
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        var attributes = document.RootElement
            .GetProperty("features")[0]
            .GetProperty("attributes");
        attributes.GetProperty(FieldNames.ObjectId).GetInt64().Should().Be(42);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task TryQueryRawGeoServicesPointJsonWithValidationAsync_WhenReturnGeometryFalse_OmitsGeometry()
    {
        var featureReader = Substitute.For<IFeatureReader, IPagedRawGeoServicesFeatureStore>();
        var rawStore = (IPagedRawGeoServicesFeatureStore)featureReader;
        var rawFeatures = ImmutableArray.Create(
            RawGeoServicesFeature.Create(
                42,
                "123",
                """{"id":999,"name":"alpha"}""",
                1.5,
                2.5));
        rawStore.QueryGeoServicesRawPointPageAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(PagedQueryResult<RawGeoServicesFeature>.Create(rawFeatures)));

        var sut = CreateSut(featureReader);
        var resource = CreatePointResourceWithCustomObjectId();

        var result = await sut.TryQueryRawGeoServicesPointJsonWithValidationAsync(
            CreateQueryTarget(resource), new FeatureQuery { Limit = 1, ExcludeGeometry = true }, CancellationToken.None);

        result.Should().NotBeNull();
        var (payload, count) = result!.Value;
        using var buffer = payload;
        count.Should().Be(1);
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        var feature = document.RootElement.GetProperty("features")[0];
        feature.GetProperty("attributes").GetProperty("id").GetInt64().Should().Be(123);
        feature.TryGetProperty("geometry", out _).Should().BeFalse();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task StreamQueryAsync_WithPagedQuery_UsesLimitProbeInsteadOfCount()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        featureReader.CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<long>(new InvalidOperationException("CountAsync should not be called for paged streaming queries.")));

        var streamingStore = Substitute.For<IStreamingFeatureStore>();
        FeatureQuery? capturedQuery = null;
        streamingStore.StreamFeaturesAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                capturedQuery = callInfo.ArgAt<FeatureQuery>(1);
                return (IAsyncEnumerable<Feature>)StreamFeatures(
                [
                    CreateFeature(1, "alpha"),
                    CreateFeature(2, "beta"),
                    CreateFeature(3, "gamma")
                ]);
            });

        var sut = CreateSut(featureReader, streamingStore);
        var context = CreateHttpContext();
        var service = CreateService();
        var resource = CreateResource();
        var publication = CreatePublication(service, resource);

        await sut.StreamQueryAsync(
            service,
            resource,
            publication,
            7,
            new FeatureQuery { Limit = 2 },
            new QueryParameters { F = "geojson", ReturnGeometry = false },
            outputSrid: null,
            context: context,
            cancellationToken: CancellationToken.None);

        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.Limit.Should().Be(3);
        featureReader.ReceivedCalls().Should().NotContain(call => call.GetMethodInfo().Name == nameof(IFeatureReader.CountAsync));

        var json = await ReadResponseAsync(context);
        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("features").GetArrayLength().Should().Be(2);
        document.RootElement.GetProperty("exceededTransferLimit").GetBoolean().Should().BeTrue();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task StreamQueryAsync_WithPagedQueryThatFits_EmitsExceededTransferLimitFalse()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        featureReader.CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<long>(new InvalidOperationException("CountAsync should not be called for paged streaming queries.")));

        var streamingStore = Substitute.For<IStreamingFeatureStore>();
        streamingStore.StreamFeaturesAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => (IAsyncEnumerable<Feature>)StreamFeatures(
            [
                CreateFeature(1, "alpha"),
                CreateFeature(2, "beta")
            ]));

        var sut = CreateSut(featureReader, streamingStore);
        var context = CreateHttpContext();
        var service = CreateService();
        var resource = CreateResource();
        var publication = CreatePublication(service, resource);

        await sut.StreamQueryAsync(
            service,
            resource,
            publication,
            7,
            new FeatureQuery { Limit = 2 },
            new QueryParameters { F = "json", ReturnGeometry = false },
            outputSrid: null,
            context: context,
            cancellationToken: CancellationToken.None);

        featureReader.ReceivedCalls().Should().NotContain(call => call.GetMethodInfo().Name == nameof(IFeatureReader.CountAsync));

        var json = await ReadResponseAsync(context);
        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("features").GetArrayLength().Should().Be(2);
        // the GSR query contract always emits exceededTransferLimit, including the false case.
        document.RootElement.TryGetProperty("exceededTransferLimit", out var exceeded).Should().BeTrue();
        exceeded.GetBoolean().Should().BeFalse();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task StreamQueryAsync_GeoJsonFalseCase_AlwaysEmitsExceededTransferLimit()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        var streamingStore = Substitute.For<IStreamingFeatureStore>();
        streamingStore.StreamFeaturesAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => (IAsyncEnumerable<Feature>)StreamFeatures([CreateFeature(1, "alpha")]));

        var sut = CreateSut(featureReader, streamingStore);
        var context = CreateHttpContext();
        var service = CreateService();
        var resource = CreateResource();
        var publication = CreatePublication(service, resource);

        await sut.StreamQueryAsync(
            service,
            resource,
            publication,
            7,
            new FeatureQuery { Limit = 5 },
            new QueryParameters { F = "geojson", ReturnGeometry = false },
            outputSrid: null,
            context: context,
            cancellationToken: CancellationToken.None);

        var json = await ReadResponseAsync(context);
        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("type").GetString().Should().Be("FeatureCollection");
        document.RootElement.GetProperty("features").GetArrayLength().Should().Be(1);
        document.RootElement.TryGetProperty("exceededTransferLimit", out var exceeded).Should().BeTrue();
        exceeded.ValueKind.Should().Be(JsonValueKind.False);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task StreamQueryAsync_WithLowercaseObjectId_DoesNotEmitCaseVariantAlias()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        var streamingStore = Substitute.For<IStreamingFeatureStore>();
        streamingStore.StreamFeaturesAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => (IAsyncEnumerable<Feature>)StreamFeatures(
            [
                Feature.Create(
                    42,
                    geometry: null,
                    ImmutableDictionary<string, object?>.Empty
                        .Add("objectid", 42L)
                        .Add("name", "alpha"))
            ]));

        var sut = CreateSut(featureReader, streamingStore);
        var context = CreateHttpContext();
        var service = CreateService();
        var resource = CreateResource();
        var publication = CreatePublication(service, resource);

        await sut.StreamQueryAsync(
            service,
            resource,
            publication,
            7,
            new FeatureQuery { Limit = 1 },
            new QueryParameters { F = "json", ReturnGeometry = false },
            outputSrid: null,
            context: context,
            cancellationToken: CancellationToken.None);

        using var document = JsonDocument.Parse(await ReadResponseAsync(context));
        var attributes = document.RootElement.GetProperty("features")[0].GetProperty("attributes");
        attributes.GetProperty("objectid").GetInt64().Should().Be(42);
        attributes.TryGetProperty("OBJECTID", out _).Should().BeFalse();
    }

    [UnitTest]
    public async Task StreamQueryAsync_BooleanAttributes_WriteTheDeclaredSmallInteger()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        var streamingStore = Substitute.For<IStreamingFeatureStore>();
        streamingStore.StreamFeaturesAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => (IAsyncEnumerable<Feature>)StreamFeatures(
            [
                Feature.Create(1, geometry: null, ImmutableDictionary<string, object?>.Empty
                    .Add("objectid", 1L).Add("active", true).Add("vacant", JsonElement.Parse("false")))
            ]));
        var resource = CreateResource(
            "test-layer",
            MetadataV2GeometryType.None,
            null,
            new MetadataV2Field { Name = FieldNames.ObjectId, Type = MetadataV2FieldType.Integer, Nullable = false },
            new MetadataV2Field { Name = "active", Type = MetadataV2FieldType.Boolean },
            new MetadataV2Field { Name = "vacant", Type = MetadataV2FieldType.Boolean });
        var service = CreateService();
        var context = CreateHttpContext();

        await CreateSut(featureReader, streamingStore).StreamQueryAsync(
            service,
            resource,
            CreatePublication(service, resource),
            7,
            new FeatureQuery { Limit = 1 },
            new QueryParameters { F = "json", ReturnGeometry = false },
            outputSrid: null,
            context: context,
            cancellationToken: CancellationToken.None);

        using var document = JsonDocument.Parse(await ReadResponseAsync(context));
        var attributes = document.RootElement.GetProperty("features")[0].GetProperty("attributes");
        attributes.GetProperty("active").GetInt32().Should().Be(1);
        attributes.GetProperty("vacant").GetInt32().Should().Be(0);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task StreamQueryAsync_WithOutputSrid_SetsTopLevelSpatialReferenceOnly()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        var streamingStore = Substitute.For<IStreamingFeatureStore>();
        streamingStore.StreamFeaturesAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => (IAsyncEnumerable<Feature>)StreamFeatures(
            [
                CreateFeature(1, "alpha", CreatePointGeometry(1, 2, 4326))
            ]));

        var sut = CreateSut(featureReader, streamingStore);
        var context = CreateHttpContext();
        var service = CreateService();
        var resource = CreatePointResource();
        var publication = CreatePublication(service, resource);

        await sut.StreamQueryAsync(
            service,
            resource,
            publication,
            7,
            new FeatureQuery { Limit = 1 },
            new QueryParameters { F = "json", ReturnGeometry = true },
            outputSrid: 3857,
            context: context,
            cancellationToken: CancellationToken.None);

        var json = await ReadResponseAsync(context);
        using var document = JsonDocument.Parse(json);
        document.RootElement
            .GetProperty("spatialReference")
            .GetProperty("wkid")
            .GetInt32()
            .Should()
            .Be(3857);
        document.RootElement
            .GetProperty("features")[0]
            .GetProperty("geometry")
            .TryGetProperty("spatialReference", out _)
            .Should()
            .BeFalse();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task StreamQueryAsync_WithPointGeometryPrecision_RoundsCoordinates()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        var streamingStore = Substitute.For<IStreamingFeatureStore>();
        streamingStore.StreamFeaturesAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => (IAsyncEnumerable<Feature>)StreamFeatures(
            [
                CreateFeature(1, "alpha", CreatePointGeometry(1.1234567, 2.7654321, 4326))
            ]));

        var sut = CreateSut(featureReader, streamingStore);
        var context = CreateHttpContext();
        var service = CreateService();
        var resource = CreatePointResource();
        var publication = CreatePublication(service, resource);

        await sut.StreamQueryAsync(
            service,
            resource,
            publication,
            7,
            new FeatureQuery { Limit = 1 },
            new QueryParameters { F = "json", ReturnGeometry = true, GeometryPrecision = 2 },
            outputSrid: 4326,
            context: context,
            cancellationToken: CancellationToken.None);

        var json = await ReadResponseAsync(context);
        using var document = JsonDocument.Parse(json);
        var geometry = document.RootElement
            .GetProperty("features")[0]
            .GetProperty("geometry");
        geometry.GetProperty("x").GetDouble().Should().Be(1.12);
        geometry.GetProperty("y").GetDouble().Should().Be(2.77);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task StreamQueryAsync_WithGeoJson_UsesSharedIdAndObjectIdProperties()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        var streamingStore = Substitute.For<IStreamingFeatureStore>();
        streamingStore.StreamFeaturesAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => (IAsyncEnumerable<Feature>)StreamFeatures(
            [
                CreateFeature(42, "alpha")
            ]));

        var sut = CreateSut(featureReader, streamingStore);
        var context = CreateHttpContext();
        var service = CreateService();
        var resource = CreateResource();
        var publication = CreatePublication(service, resource);

        await sut.StreamQueryAsync(
            service,
            resource,
            publication,
            7,
            new FeatureQuery { Limit = 1 },
            new QueryParameters { F = "geojson", ReturnGeometry = false, OutFields = "name" },
            outputSrid: null,
            context: context,
            cancellationToken: CancellationToken.None);

        var json = await ReadResponseAsync(context);
        using var document = JsonDocument.Parse(json);
        var feature = document.RootElement.GetProperty("features")[0];
        feature.GetProperty("id").GetInt64().Should().Be(42);
        var properties = feature.GetProperty("properties");
        properties.GetProperty("objectid").GetInt64().Should().Be(42);
        properties.GetProperty("name").GetString().Should().Be("alpha");
        properties.TryGetProperty("OBJECTID", out _).Should().BeFalse();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task StreamQueryAsync_WithGeoJson_AllFields_PreservesObjectIdAlias()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        var streamingStore = Substitute.For<IStreamingFeatureStore>();
        streamingStore.StreamFeaturesAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => (IAsyncEnumerable<Feature>)StreamFeatures(
            [
                CreateFeature(42, "alpha")
            ]));

        var sut = CreateSut(featureReader, streamingStore);
        var context = CreateHttpContext();
        var service = CreateService();
        var resource = CreateResource();
        var publication = CreatePublication(service, resource);

        await sut.StreamQueryAsync(
            service,
            resource,
            publication,
            7,
            new FeatureQuery { Limit = 1 },
            new QueryParameters { F = "geojson", ReturnGeometry = false },
            outputSrid: null,
            context: context,
            cancellationToken: CancellationToken.None);

        var json = await ReadResponseAsync(context);
        using var document = JsonDocument.Parse(json);
        var feature = document.RootElement.GetProperty("features")[0];
        feature.GetProperty("id").GetInt64().Should().Be(42);
        var properties = feature.GetProperty("properties");
        properties.GetProperty("objectid").GetInt64().Should().Be(42);
        // GeoJSON properties mirror the f=json attributes (lowercase objectid only);
        // the synthetic uppercase OBJECTID alias is intentionally suppressed.
        properties.TryGetProperty("OBJECTID", out _).Should().BeFalse();
        properties.GetProperty("name").GetString().Should().Be("alpha");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryWithValidationAsync_V2_WithComputedFieldPipeline_ProjectsComputedFields()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        featureReader.QueryAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(
                totalCount: 1,
                items: ImmutableArray.Create(CreateFeature(1, "alpha")))));

        var pipeline = new StubComputedFieldPipeline("computed", "value");
        var sut = CreateSut(featureReader, computedFieldPipeline: pipeline);
        var service = CreateService();
        var resource = CreateResource();
        var publication = CreatePublication(service, resource);

        var result = await sut.QueryWithValidationAsync(
            service,
            resource,
            publication,
            7,
            new FeatureQuery(),
            actor: "tester",
            CancellationToken.None);

        result.Items.Should().HaveCount(1);
        result.Items[0].Attributes.Should().ContainKey("computed").WhoseValue.Should().Be("value");
        result.Items[0].Attributes.Should().ContainKey("name");
        result.TotalCount.Should().Be(1);
        pipeline.LastContext.Should().NotBeNull();
        pipeline.LastContext!.ServiceId.Should().Be(resource.Metadata.Id);
        pipeline.LastContext.LayerId.Should().Be(7);
        pipeline.LastContext.Actor.Should().Be("tester");
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task QueryWithValidationAsync_V2_WithoutComputedFields_LeavesFeaturesUnchanged()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        var feature = CreateFeature(1, "alpha");
        featureReader.QueryAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(
                totalCount: 1,
                items: ImmutableArray.Create(feature))));

        // Default executor uses the no-op pipeline (no Enterprise plugin SDK / no providers).
        var sut = CreateSut(featureReader);
        var service = CreateService();
        var resource = CreateResource();
        var publication = CreatePublication(service, resource);

        var result = await sut.QueryWithValidationAsync(
            service,
            resource,
            publication,
            7,
            new FeatureQuery(),
            actor: null,
            CancellationToken.None);

        result.Items.Should().ContainSingle().Which.Should().Be(feature);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task StreamIdsAsync_NonStreamingReaderOverOneThousandRows_ReturnsObjectIds()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        var providerReader = Substitute.For<IFeatureReader>();
        var ids = Enumerable.Range(1, 1001).Select(id => (long)id).ToImmutableArray();
        providerReader.QueryObjectIdsAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(ids);
        var router = CreateProviderRouter(providerReader);
        var service = CreateService();
        var resource = CreatePointResource(storageBindingIds: ["binding-roads"]);
        var publication = CreatePublication(service, resource, storageBindingId: "binding-roads");
        var graphProvider = CreateGraphProvider(
            service,
            resource,
            publication,
            CreateStorageBinding(resource, "binding-roads"));
        var sut = CreateSut(featureReader, providerQueryRouter: router, metadataGraphProvider: graphProvider);
        var context = CreateHttpContext();

        await sut.StreamIdsAsync(
            service,
            resource,
            publication,
            7,
            new FeatureQuery { PublicIdAttributeName = "source_id" },
            "objectid",
            context,
            CancellationToken.None);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        var json = await ReadResponseAsync(context);
        using var document = JsonDocument.Parse(json);
        var objectIds = document.RootElement.GetProperty("objectIds");
        objectIds.GetArrayLength().Should().Be(1001);
        objectIds[0].GetInt64().Should().Be(1);
        objectIds[1000].GetInt64().Should().Be(1001);
        document.RootElement.GetProperty("exceededTransferLimit").GetBoolean().Should().BeFalse();
        await providerReader.Received(1).QueryObjectIdsAsync(7,
            Arg.Is<FeatureQuery>(query => query.ReturnPublicObjectIds && query.PublicIdAttributeName == "source_id"),
            Arg.Any<CancellationToken>());
        await featureReader.DidNotReceive().QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        await providerReader.DidNotReceive().QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task StreamIdsAsync_FederatedGeoServicesLayer_RequestsIdsOnlyAndStopsAtCeiling()
    {
        // An anonymous returnIdsOnly query on a federated GSR layer must ask the
        // upstream for ids only (never features or geometry) and stop at a hard ceiling,
        // reporting exceededTransferLimit, instead of materialising the whole upstream layer.
        var upstreamTotal = FeatureServerQueryExecutor.MaxNonStreamingObjectIds + 5_000;
        var upstream = new RecordingGeoServicesRestClient(upstreamTotal);
        var (sut, service, resource, publication) = CreateFederatedGeoServicesSut(upstream);
        var context = CreateHttpContext();

        await sut.StreamIdsAsync(
            service,
            resource,
            publication,
            7,
            new FeatureQuery(),
            "objectid",
            context,
            CancellationToken.None);

        upstream.FeatureRequests.Should().BeEmpty("an ids-only query must never page full features from the upstream");
        upstream.ObjectIdsRequests.Should().NotBeEmpty();
        upstream.ObjectIdsRequests.Should().OnlyContain(url =>
            url.Contains("returnIdsOnly=true", StringComparison.Ordinal)
            && url.Contains("returnGeometry=false", StringComparison.Ordinal)
            && !url.Contains("returnGeometry=true", StringComparison.Ordinal));
        upstream.IdsServed.Should().BeLessThanOrEqualTo(
            FeatureServerQueryExecutor.MaxNonStreamingObjectIds + GeoServicesRestFeatureStore.DefaultPageSize,
            "the upstream id paging must stop at the ceiling, not drain the layer");

        var json = await ReadResponseAsync(context);
        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("objectIds").GetArrayLength()
            .Should().Be(FeatureServerQueryExecutor.MaxNonStreamingObjectIds);
        document.RootElement.GetProperty("exceededTransferLimit").GetBoolean().Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task QueryBufferedObjectIdsAsync_FederatedGeoServicesLayer_ReturnsBoundedIdsWithoutFeatureReads()
    {
        var upstream = new RecordingGeoServicesRestClient(totalIds: 25);
        var (sut, service, resource, publication) = CreateFederatedGeoServicesSut(upstream);
        var target = new V2LayerQueryTarget
        {
            Service = service,
            Resource = resource,
            Publication = publication,
            StorageLayerId = 7
        };

        var bounded = await sut.QueryBufferedObjectIdsAsync(
            target,
            new FeatureQuery { Limit = 10 },
            CancellationToken.None);

        bounded.ObjectIds.Should().Equal(Enumerable.Range(0, 10).Select(id => (long)id));
        bounded.ExceededTransferLimit.Should().BeTrue();
        upstream.FeatureRequests.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task QueryBufferedObjectIdsAsync_UnroutedReader_ProbesPublicIdsAndForwardsCancellation()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        var sut = CreateSut(featureReader);
        using var cancellation = new CancellationTokenSource();
        featureReader.QueryObjectIdsAsync(7, Arg.Any<FeatureQuery>(), cancellation.Token)
            .Returns(ImmutableArray.Create(4L, 9L));

        var bounded = await sut.QueryBufferedObjectIdsAsync(
            CreateQueryTarget(CreateResource()),
            new FeatureQuery { Limit = 1 },
            cancellation.Token);

        bounded.ObjectIds.Should().Equal(4L);
        bounded.ExceededTransferLimit.Should().BeTrue();
        await featureReader.Received(1).QueryObjectIdsAsync(
            7,
            Arg.Is<FeatureQuery>(query => query.Limit == 2 && query.ReturnPublicObjectIds),
            cancellation.Token);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task QueryBufferedObjectIdsAsync_UnroutedReader_PreservesValidationErrors()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        featureReader.QueryObjectIdsAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<ImmutableArray<long>>(new FormatException("Invalid where clause")));
        var sut = CreateSut(featureReader);

        Func<Task> act = () => sut.QueryBufferedObjectIdsAsync(
            CreateQueryTarget(CreateResource()),
            new FeatureQuery(),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("Invalid query format.");
    }

    private static (FeatureServerQueryExecutor Sut, MetadataV2Service Service, MetadataV2Object Resource, MetadataV2Layer Publication)
        CreateFederatedGeoServicesSut(IGeoServicesRestFeatureClient upstream)
    {
        var service = CreateService();
        var resource = CreatePointResource(storageBindingIds: ["binding-roads"]);
        var publication = CreatePublication(service, resource, storageBindingId: "binding-roads");
        var storageBinding = CreateStorageBinding(resource, "binding-roads");
        var connection = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Provider = DataProviderNames.GeoServicesRest,
            Name = "remote-roads",
            // Public address literal. The service-root validator vets the host with a live DNS
            // lookup and fail-closes when resolution is unavailable, which is what CI did for
            // services.example.com. An address literal is vetted without contacting a resolver.
            ConnectionString = "https://93.184.216.34/arcgis/rest/services/roads/FeatureServer"
        };
        var store = new GeoServicesRestFeatureStore(
            upstream,
            NullLogger<GeoServicesRestFeatureStore>.Instance,
            new LayerReadSecurityResolver(null, null, null, null));
        var reader = ((IBindableFeatureDataProvider)store).CreateReaderForBinding(new FeatureProviderBinding(
            service,
            resource,
            publication,
            storageBinding,
            FeatureStorageMapping.FromMetadata(resource, storageBinding),
            7,
            store,
            connection));
        var graphProvider = CreateGraphProvider(service, resource, publication, storageBinding);
        var sut = CreateSut(
            Substitute.For<IFeatureReader>(),
            providerQueryRouter: CreateProviderRouter(reader),
            metadataGraphProvider: graphProvider);
        return (sut, service, resource, publication);
    }

    private sealed class RecordingGeoServicesRestClient(int totalIds) : IGeoServicesRestFeatureClient
    {
        public List<string> FeatureRequests { get; } = [];

        public List<string> ObjectIdsRequests { get; } = [];

        public long IdsServed { get; private set; }

        public Task<GeoServicesRestQueryResponse> QueryAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            FeatureRequests.Add(url);
            return Task.FromResult(new GeoServicesRestQueryResponse { Features = [] });
        }

        public Task<GeoServicesRestObjectIdsResponse> QueryObjectIdsAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
        {
            ObjectIdsRequests.Add(url);
            var offset = ReadInt(url, "resultOffset") ?? 0;
            var recordCount = ReadInt(url, "resultRecordCount") ?? int.MaxValue;
            var take = Math.Max(0, Math.Min(recordCount, totalIds - offset));
            var ids = new long[take];
            for (var i = 0; i < take; i++)
            {
                ids[i] = offset + i;
            }

            IdsServed += take;
            return Task.FromResult(new GeoServicesRestObjectIdsResponse { ObjectIdFieldName = "objectid", ObjectIds = ids });
        }

        public Task<GeoServicesRestCountResponse> QueryCountAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestCountResponse { Count = totalIds });

        public Task<GeoServicesRestExtentResponse> QueryExtentAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestExtentResponse());

        public Task<GeoServicesRestLayerResponse> GetLayerMetadataAsync(string url, string? authorizationHeader, CancellationToken cancellationToken)
            => Task.FromResult(new GeoServicesRestLayerResponse());

        private static int? ReadInt(string url, string key)
        {
            var query = url[(url.IndexOf('?', StringComparison.Ordinal) + 1)..];
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=', StringComparison.Ordinal);
                if (eq > 0 && pair[..eq] == key
                    && int.TryParse(pair[(eq + 1)..], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value))
                {
                    return value;
                }
            }

            return null;
        }
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task QueryObjectIdsWithValidationAsync_ReadsIdsWithoutMaterializingFeatures()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        featureReader.QueryObjectIdsAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create(4L, 9L));
        var pipeline = new StubComputedFieldPipeline("computed", "value");
        var sut = CreateSut(featureReader, computedFieldPipeline: pipeline);
        var service = CreateService();
        var resource = CreateResource();
        var publication = CreatePublication(service, resource);

        var ids = await sut.QueryObjectIdsWithValidationAsync(
            service,
            resource,
            publication,
            7,
            new FeatureQuery { PublicIdAttributeName = "source_id" },
            CancellationToken.None);

        ids.Should().Equal(4L, 9L);
        await featureReader.Received(1).QueryObjectIdsAsync(7,
            Arg.Is<FeatureQuery>(query => query.ReturnPublicObjectIds && query.PublicIdAttributeName == "source_id"),
            Arg.Any<CancellationToken>());
        pipeline.LastContext.Should().BeNull();
        await featureReader.DidNotReceive().QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task StreamQueryAsync_NonStreamingReader_MaterializesPage()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        var providerReader = Substitute.For<IFeatureReader>();
        providerReader.QueryAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(
                2,
                ImmutableArray.Create(CreateFeature(1, "alpha"), CreateFeature(2, "beta"))));
        var router = CreateProviderRouter(providerReader);
        var service = CreateService();
        var resource = CreatePointResource(storageBindingIds: ["binding-roads"]);
        var publication = CreatePublication(service, resource, storageBindingId: "binding-roads");
        var graphProvider = CreateGraphProvider(
            service,
            resource,
            publication,
            CreateStorageBinding(resource, "binding-roads"));
        var sut = CreateSut(featureReader, providerQueryRouter: router, metadataGraphProvider: graphProvider);
        var context = CreateHttpContext();

        await sut.StreamQueryAsync(
            service,
            resource,
            publication,
            7,
            new FeatureQuery { Limit = 2 },
            new QueryParameters { F = "json", ReturnGeometry = false },
            outputSrid: null,
            context,
            cancellationToken: CancellationToken.None);

        var json = await ReadResponseAsync(context);
        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("features").GetArrayLength().Should().Be(2);
        document.RootElement.GetProperty("exceededTransferLimit").GetBoolean().Should().BeFalse();
    }

    private sealed class StubComputedFieldPipeline(string fieldName, object? value) : IComputedFieldPipeline
    {
        public ComputedFieldContext? LastContext { get; private set; }

        public bool HasComputedFields => true;

        public ValueTask<Feature> ProjectAsync(Feature feature, ComputedFieldContext context, CancellationToken cancellationToken)
        {
            LastContext = context;
            return ValueTask.FromResult(feature with { Attributes = feature.Attributes.SetItem(fieldName, value) });
        }
    }

    private static FeatureServerQueryExecutor CreateSut(
        IFeatureReader featureReader,
        IStreamingFeatureStore? streamingStore = null,
        FeatureProviderQueryRouter? providerQueryRouter = null,
        IMetadataV2GraphProvider? metadataGraphProvider = null,
        IComputedFieldPipeline? computedFieldPipeline = null)
    {
        streamingStore ??= Substitute.For<IStreamingFeatureStore>();
        var formatter = new StreamingQueryFormatter(Options.Create(new LimitsOptions()));

        return new FeatureServerQueryExecutor(
            featureReader,
            streamingStore,
            formatter,
            providerQueryRouter,
            metadataGraphProvider,
            computedFieldPipeline);
    }

    private static FeatureProviderQueryRouter CreateProviderRouter(
        IFeatureReader reader, FeatureProviderCapabilities? capabilities = null)
    {
        var provider = Substitute.For<IFeatureDataProvider>();
        provider.ProviderName.Returns(DataProviderNames.Postgis);
        provider.Capabilities.Returns(capabilities ?? FeatureProviderCapabilities.ReadOnlyAnalytical);
        provider.Reader.Returns(reader);
        var providerRegistry = new FeatureDataProviderRegistry([provider]);
        var connectionRegistry = Substitute.For<ISecureConnectionRegistry>();

        return new FeatureProviderQueryRouter(connectionRegistry, providerRegistry);
    }

    private static MetadataV2Service CreateService()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "maps", Name = "Maps" },
            SpatialReference = MetadataV2SpatialReference.Wgs84
        };

    private static V2LayerQueryTarget CreateQueryTarget(MetadataV2Object resource)
    {
        var service = CreateService();
        return new V2LayerQueryTarget
        {
            Service = service,
            Resource = resource,
            Publication = CreatePublication(service, resource),
            StorageLayerId = 7
        };
    }

    private static MetadataV2Layer CreatePublication(
        MetadataV2Service service,
        MetadataV2Object resource,
        string? storageBindingId = null)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"{service.Metadata.Id}-{resource.Metadata.Id}", Name = resource.Metadata.Name },
            ServiceId = service.Metadata.Id,
            ResourceId = resource.Metadata.Id,
            StorageBindingId = storageBindingId,
            Identifier = new MetadataV2LayerIdentifier
            {
                Value = "7",
                IsNumeric = true
            },
            PublicationType = MetadataV2LayerType.EsriFeatureLayer
        };

    private static TestMetadataV2GraphProvider CreateGraphProvider(
        MetadataV2Service service,
        MetadataV2Object resource,
        MetadataV2Layer publication,
        MetadataV2StorageBinding? storageBinding = null)
        => new(new MetadataV2Graph
        {
            Revision = 1,
            Environment = "test",
            GeneratedAt = DateTimeOffset.UtcNow,
            Resources = [resource],
            Services = [service],
            Publications = [publication],
            StorageBindings = storageBinding is null ? [] : [storageBinding]
        });

    private static MetadataV2StorageBinding CreateStorageBinding(
        MetadataV2Object resource,
        string id,
        int storageLayerId = 7)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = id, Name = id },
            ResourceId = resource.Metadata.Id,
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = "public.roads",
            StorageLayerId = storageLayerId
        };

    private static MetadataV2Object CreateResource(IReadOnlyList<string>? storageBindingIds = null)
        => CreateResource(
            "test-layer",
            MetadataV2GeometryType.None,
            storageBindingIds,
            new MetadataV2Field { Name = FieldNames.ObjectId, Type = MetadataV2FieldType.Integer, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 128 });

    private static MetadataV2Object CreatePointResource(IReadOnlyList<string>? storageBindingIds = null)
        => CreateResource(
            "test-layer",
            MetadataV2GeometryType.Point,
            storageBindingIds,
            new MetadataV2Field { Name = FieldNames.ObjectId, Type = MetadataV2FieldType.Integer, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 128 });

    private static MetadataV2Object CreatePointResourceWithCustomObjectId()
        => CreateResource(
            "test-layer",
            MetadataV2GeometryType.Point,
            null,
            new MetadataV2Field { Name = "id", Type = MetadataV2FieldType.Integer, Nullable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Length = 128 });

    private static MetadataV2Object CreateResource(
        string name,
        MetadataV2GeometryType geometryType,
        IReadOnlyList<string>? storageBindingIds,
        params MetadataV2Field[] fields)
    {
        var schemaFields = new List<MetadataV2Field>(fields);
        MetadataV2ObjectSpatial? spatial = null;
        if (geometryType is not MetadataV2GeometryType.None)
        {
            schemaFields.Add(new MetadataV2Field
            {
                Name = "shape",
                Type = MetadataV2FieldType.Geometry,
                Nullable = true,
                SemanticRoles = ["geometry.primary"]
            });
            spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = geometryType,
                PrimaryGeometryField = "shape"
            };
        }

        return new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = name, Name = name },
            Type = MetadataV2ObjectType.FeatureDataset,
            StorageBindingIds = storageBindingIds ?? [],
            SchemaFields = schemaFields,
            Spatial = spatial
        };
    }

    private static Feature CreateFeature(long id, string name, byte[]? geometry = null)
        => Feature.Create(
            id,
            geometry,
            ImmutableDictionary<string, object?>.Empty.Add("name", name));

    private static byte[] CreatePointGeometry(double x, double y, int srid)
    {
        var writer = new WKBWriter();
        var point = new Point(x, y) { SRID = srid };
        return writer.Write(point);
    }

    private static DefaultHttpContext CreateHttpContext()
    {
        var context = new DefaultHttpContext();
        context.Request.Protocol = "HTTP/1.1";
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task<string> ReadResponseAsync(HttpContext context)
    {
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(context.Response.Body);
        return await reader.ReadToEndAsync();
    }

    private static async IAsyncEnumerable<Feature> StreamFeatures(IEnumerable<Feature> features)
    {
        foreach (var feature in features)
        {
            yield return feature;
        }
    }
}
