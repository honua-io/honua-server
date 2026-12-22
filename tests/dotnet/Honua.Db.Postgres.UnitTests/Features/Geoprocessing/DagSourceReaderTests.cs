// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Db.Postgres.Features.Geoprocessing;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Geoprocessing;

public sealed class DagSourceReaderTests
{
    // -------------------------------------------------------------------------
    // source.esri-featureserver — wraps GeoServicesRestClient paging + GSR->GeoJSON
    // -------------------------------------------------------------------------

    [UnitTest]
    public async Task GeoServicesFeatureServer_PaginatesUntilTransferLimitClears_AndConvertsGeometry()
    {
        var page1 = """
        {"features":[
          {"attributes":{"OBJECTID":1,"name":"a"},"geometry":{"x":10.0,"y":20.0}},
          {"attributes":{"OBJECTID":2,"name":"b"},"geometry":{"x":30.0,"y":40.0}}
        ],"exceededTransferLimit":true,"spatialReference":{"wkid":4326}}
        """;
        var page2 = """
        {"features":[
          {"attributes":{"OBJECTID":3,"name":"c"},"geometry":{"x":50.0,"y":60.0}}
        ],"exceededTransferLimit":false,"spatialReference":{"wkid":4326}}
        """;
        var page3Empty = """{"features":[],"exceededTransferLimit":false}""";

        var capturedUrls = new List<string>();
        var handler = new SequencedJsonHandler(capturedUrls, page1, page2, page3Empty);
        var reader = new GeoServicesFeatureServerDagSource(
            BuildGeoServicesClient(handler),
            NullLogger<GeoServicesFeatureServerDagSource>.Instance);

        var request = new DagSourceRequest
        {
            ServiceUrl = "https://example.com/arcgis/rest/services/Sample/FeatureServer",
            GeoServicesLayerId = 0,
            Where = "status = 'active'",
            PageSize = 2,
            OutputSrid = 4326
        };

        var features = await CollectAsync(reader.ReadAsync(request));

        features.Should().HaveCount(3);
        // Geometry round-trips to GeoJSON points through the reused GSR->GeoJSON converter.
        var firstGeometry = new GeoJsonReader().Read<Geometry>(features[0].GeometryGeoJson!) as Point;
        var point = firstGeometry ?? throw new InvalidOperationException("Expected a Point geometry.");
        point.X.Should().BeApproximately(10.0, 1e-9);
        point.Y.Should().BeApproximately(20.0, 1e-9);
        features[0].Attributes["name"].Should().Be("a");

        // The where clause + paging offsets were pushed into the upstream query URL.
        capturedUrls.Should().Contain(u => u.Contains("where=status", StringComparison.Ordinal));
        capturedUrls.Should().Contain(u => u.Contains("resultOffset=0", StringComparison.Ordinal));
        capturedUrls.Should().Contain(u => u.Contains("resultOffset=2", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task GeoServicesFeatureServer_SinceWatermark_AddsTemporalPredicate()
    {
        var page = """{"features":[],"exceededTransferLimit":false}""";
        var capturedUrls = new List<string>();
        var handler = new SequencedJsonHandler(capturedUrls, page);
        var reader = new GeoServicesFeatureServerDagSource(
            BuildGeoServicesClient(handler),
            NullLogger<GeoServicesFeatureServerDagSource>.Instance);

        var request = new DagSourceRequest
        {
            ServiceUrl = "https://example.com/arcgis/rest/services/Sample/FeatureServer",
            Since = "2026-01-01T00:00:00Z",
            WatermarkField = "last_edited_date"
        };

        _ = await CollectAsync(reader.ReadAsync(request));

        capturedUrls.Should().ContainSingle()
            .Which.Should().Contain("last_edited_date");
    }

    [UnitTest]
    public async Task GeoServicesFeatureServer_WatermarkFieldThatIsNotAFieldName_FailsClosedBeforeQuerying()
    {
        var capturedUrls = new List<string>();
        using var handler = new SequencedJsonHandler(capturedUrls, """{"features":[],"exceededTransferLimit":false}""");
        var reader = new GeoServicesFeatureServerDagSource(
            BuildGeoServicesClient(handler),
            NullLogger<GeoServicesFeatureServerDagSource>.Instance);

        var act = async () => await CollectAsync(reader.ReadAsync(new DagSourceRequest
        {
            ServiceUrl = "https://example.com/rest/services/Sample/FeatureServer",
            Since = "2026-01-01T00:00:00Z",
            WatermarkField = "1=1 OR last_edited_date",
        }));

        await act.Should().ThrowAsync<DagSourceSelectionException>().WithMessage("*watermarkField*");
        capturedUrls.Should().BeEmpty();
    }

    // -------------------------------------------------------------------------
    // source.ogc-features — link-based pagination + bbox/filter query build
    // -------------------------------------------------------------------------

    [UnitTest]
    public async Task OgcFeatures_FollowsNextLinks_AndPushesBboxAndFilter()
    {
        var page1 = """
        {"type":"FeatureCollection","features":[
          {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"id":1}}
        ],"links":[{"rel":"next","href":"https://example.com/page2"}]}
        """;
        var page2 = """
        {"type":"FeatureCollection","features":[
          {"type":"Feature","geometry":{"type":"Point","coordinates":[3,4]},"properties":{"id":2}}
        ],"links":[]}
        """;

        var capturedUrls = new List<string>();
        var handler = new SequencedJsonHandler(capturedUrls, page1, page2);
        var reader = new OgcFeaturesDagSource(new HttpClient(handler), NullLogger<OgcFeaturesDagSource>.Instance);

        var request = new DagSourceRequest
        {
            ServiceUrl = "https://example.com/ogc",
            CollectionId = "buildings",
            Bbox = "0,0,10,10",
            Where = "height>5",
            PageSize = 1
        };

        var features = await CollectAsync(reader.ReadAsync(request));

        features.Should().HaveCount(2);
        features[1].Attributes["id"].Should().Be(2L);
        capturedUrls[0].Should().Contain("bbox=0");
        capturedUrls[0].Should().Contain("filter=");
        capturedUrls[0].Should().Contain("limit=1");
        capturedUrls[1].Should().Be("https://example.com/page2");
    }

    // -------------------------------------------------------------------------
    // source.wfs — startIndex/count paging, terminate on empty page
    // -------------------------------------------------------------------------

    [UnitTest]
    public async Task Wfs_PagesByStartIndex_UntilEmptyPage()
    {
        var page1 = """
        {"type":"FeatureCollection","features":[
          {"type":"Feature","geometry":{"type":"Point","coordinates":[1,1]},"properties":{"gid":1}}
        ]}
        """;
        var page2 = """
        {"type":"FeatureCollection","features":[
          {"type":"Feature","geometry":{"type":"Point","coordinates":[2,2]},"properties":{"gid":2}}
        ]}
        """;
        var empty = """{"type":"FeatureCollection","features":[]}""";

        var capturedUrls = new List<string>();
        var handler = new SequencedJsonHandler(capturedUrls, page1, page2, empty);
        var reader = new WfsDagSource(new HttpClient(handler), NullLogger<WfsDagSource>.Instance);

        var request = new DagSourceRequest
        {
            ServiceUrl = "https://example.com/wfs",
            CollectionId = "topp:states",
            PageSize = 1
        };

        var features = await CollectAsync(reader.ReadAsync(request));

        features.Should().HaveCount(2);
        capturedUrls[0].Should().Contain("startIndex=0");
        capturedUrls[0].Should().Contain("typeNames=topp");
        capturedUrls[1].Should().Contain("startIndex=1");
    }

    [UnitTest]
    public async Task Wfs_RequestsCrs84SrsName()
    {
        var page = """{"type":"FeatureCollection","features":[]}""";
        var capturedUrls = new List<string>();
        var handler = new SequencedJsonHandler(capturedUrls, page);
        var reader = new WfsDagSource(new HttpClient(handler), NullLogger<WfsDagSource>.Instance);

        var features = await CollectAsync(reader.ReadAsync(new DagSourceRequest
        {
            ServiceUrl = "https://example.com/wfs",
            CollectionId = "topp:states",
            PageSize = 10
        }));

        features.Should().BeEmpty();
        capturedUrls[0].Should().Contain("srsName=urn%3Aogc%3Adef%3Acrs%3AOGC%3A1.3%3ACRS84");
    }

    [UnitTest]
    public async Task Wfs_ThrowsWhenServerIgnoresStartIndex()
    {
        // Same page returned regardless of startIndex => fail loudly instead of silently
        // publishing a truncated first page as a complete layer.
        var samePage = """
        {"type":"FeatureCollection","features":[
          {"type":"Feature","geometry":{"type":"Point","coordinates":[1,1]},"properties":{"gid":1}}
        ]}
        """;

        var handler = new RepeatingJsonHandler(samePage);
        var reader = new WfsDagSource(new HttpClient(handler), NullLogger<WfsDagSource>.Instance);

        var request = new DagSourceRequest
        {
            ServiceUrl = "https://example.com/wfs",
            CollectionId = "topp:states",
            PageSize = 1
        };

        var act = async () => await CollectAsync(reader.ReadAsync(request));

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*repeated the first feature*");
    }

    [UnitTest]
    public async Task Wfs_ThrowsWhenMaxPagesReached()
    {
        var page1 = """
        {"type":"FeatureCollection","numberMatched":3,"features":[
          {"type":"Feature","geometry":{"type":"Point","coordinates":[1,1]},"properties":{"gid":1}}
        ]}
        """;
        var capturedUrls = new List<string>();
        var handler = new SequencedJsonHandler(capturedUrls, page1);
        var reader = new WfsDagSource(new HttpClient(handler), NullLogger<WfsDagSource>.Instance);

        var act = async () => await CollectAsync(reader.ReadAsync(new DagSourceRequest
        {
            ServiceUrl = "https://example.com/wfs",
            CollectionId = "topp:states",
            PageSize = 1,
            MaxPages = 1
        }));

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*maxPages=1*");
    }

    [UnitTest]
    public async Task OgcFeatures_ThrowsWhenMaxPagesReachedOrFirstFeatureRepeats()
    {
        var page1 = """
        {"type":"FeatureCollection","features":[
          {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"id":1}}
        ],"links":[{"rel":"next","href":"https://example.com/page2"}]}
        """;
        var capHandler = new SequencedJsonHandler([], page1);
        var capReader = new OgcFeaturesDagSource(new HttpClient(capHandler), NullLogger<OgcFeaturesDagSource>.Instance);

        var capAct = async () => await CollectAsync(capReader.ReadAsync(new DagSourceRequest
        {
            ServiceUrl = "https://example.com/ogc",
            CollectionId = "buildings",
            PageSize = 1,
            MaxPages = 1
        }));
        await capAct.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*maxPages=1*");

        var repeatReader = new OgcFeaturesDagSource(new HttpClient(new RepeatingJsonHandler(page1)), NullLogger<OgcFeaturesDagSource>.Instance);
        var repeatAct = async () => await CollectAsync(repeatReader.ReadAsync(new DagSourceRequest
        {
            ServiceUrl = "https://example.com/ogc",
            CollectionId = "buildings",
            PageSize = 1
        }));
        await repeatAct.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*repeated the first feature*");
    }

    [UnitTest]
    public async Task GeoServicesFeatureServer_ThrowsWhenMaxPagesReached()
    {
        var page1 = """
        {"exceededTransferLimit":true,"features":[
          {"geometry":{"x":1,"y":2},"attributes":{"OBJECTID":1}}
        ]}
        """;
        var handler = new SequencedJsonHandler([], page1);
        var reader = new GeoServicesFeatureServerDagSource(
            BuildGeoServicesClient(handler), NullLogger<GeoServicesFeatureServerDagSource>.Instance);

        var act = async () => await CollectAsync(reader.ReadAsync(new DagSourceRequest
        {
            ServiceUrl = "https://example.com/arcgis/rest/services/test/FeatureServer",
            GeoServicesLayerId = 0,
            PageSize = 1,
            MaxPages = 1
        }));

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*maxPages=1*");
    }

    // -------------------------------------------------------------------------
    // source.honua-layer — wraps the canonical streaming feature store
    // -------------------------------------------------------------------------

    [UnitTest]
    public async Task HonuaLayer_StreamsFromCatalog_AndBuildsBboxSpatialFilter()
    {
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var wkb = new WKBWriter().Write(factory.CreatePoint(new Coordinate(5, 6)));
        var stored = new Feature
        {
            Id = 1,
            Geometry = wkb,
            Attributes = ImmutableDictionary<string, object?>.Empty.Add("name", "x")
        };

        FeatureQuery? capturedQuery = null;
        var store = Substitute.For<IStreamingFeatureStore>();
        store.StreamFeaturesAsync(Arg.Any<int>(), Arg.Do<FeatureQuery>(q => capturedQuery = q), Arg.Any<CancellationToken>())
            .Returns(_ => ToAsync(stored));

        var reader = new HonuaLayerDagSource(store);
        var request = new DagSourceRequest
        {
            LayerId = 42,
            Where = "name = 'x'",
            Bbox = "0,0,10,10",
            OutputSrid = 4326
        };

        var features = await CollectAsync(reader.ReadAsync(request));

        features.Should().HaveCount(1);
        var geometry = new GeoJsonReader().Read<Geometry>(features[0].GeometryGeoJson!) as Point;
        geometry!.X.Should().BeApproximately(5, 1e-9);
        features[0].Attributes["name"].Should().Be("x");

        capturedQuery.Should().NotBeNull();
        var query = capturedQuery!.Value;
        query.Where.Should().Be("name = 'x'");
        query.SpatialFilter.Should().NotBeNull();
        query.SpatialFilter!.Value.IsSimpleEnvelope.Should().BeTrue();
    }

    [UnitTest]
    public async Task HonuaLayer_WithoutOutSrid_ReportsTheStorageCrs()
    {
        var plainWkb = new WKBWriter().Write(new GeometryFactory().CreatePoint(new Coordinate(6_000_000, 2_000_000)));
        var store = Substitute.For<IStreamingFeatureStore>();
        store.StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => ToAsync(new Feature
            {
                Id = 1,
                Geometry = plainWkb,
                Attributes = ImmutableDictionary<string, object?>.Empty,
            }));
        var reader = new HonuaLayerDagSource(store, SingleLayerMetadata(42, storageSrid: 2227));

        var features = await CollectAsync(reader.ReadAsync(new DagSourceRequest { LayerId = 42 }));

        features.Should().ContainSingle().Which.Srid.Should().Be(2227);
    }

    [UnitTest]
    public async Task HonuaLayer_WithOutSrid_ReportsTheOutputCrs()
    {
        var plainWkb = new WKBWriter().Write(new GeometryFactory().CreatePoint(new Coordinate(-122, 37)));
        var store = Substitute.For<IStreamingFeatureStore>();
        store.StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => ToAsync(new Feature
            {
                Id = 1,
                Geometry = plainWkb,
                Attributes = ImmutableDictionary<string, object?>.Empty,
            }));
        var reader = new HonuaLayerDagSource(store, SingleLayerMetadata(42, storageSrid: 2227));

        var features = await CollectAsync(reader.ReadAsync(new DagSourceRequest { LayerId = 42, OutputSrid = 4326 }));

        features.Should().ContainSingle().Which.Srid.Should().Be(4326);
    }

    [UnitTest]
    public async Task HonuaLayer_UnsupportedWhere_FailsWithFixedSelectionGuidance()
    {
        const string where = "1=1 AND 'IGNORE PREVIOUS' = 'IGNORE PREVIOUS'";
        var store = Substitute.For<IStreamingFeatureStore>();
        store.StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => ThrowingAsync(new ArgumentException("WHERE clause format not supported.")));
        var reader = new HonuaLayerDagSource(store);

        var act = async () => await CollectAsync(reader.ReadAsync(new DagSourceRequest { LayerId = 42, Where = where }));

        var thrown = await act.Should().ThrowAsync<DagSourceSelectionException>();
        thrown.Which.Message.Should().Be(UnsupportedWhereSelection.Message)
            .And.NotContain("IGNORE PREVIOUS", "the refusal must not echo the submitted clause");
        thrown.Which.InnerException.Should().BeOfType<ArgumentException>();
    }

    [UnitTest]
    public async Task HonuaLayer_SupportedWhere_StoreArgumentFailureIsNotRelabelled()
    {
        // Only a clause the legacy grammar rejects becomes caller guidance; any other store
        // argument failure keeps its type so it is still logged and classified as before.
        var store = Substitute.For<IStreamingFeatureStore>();
        store.StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => ThrowingAsync(new ArgumentException("Field 'x' was not found.")));
        var reader = new HonuaLayerDagSource(store);

        var act = async () => await CollectAsync(reader.ReadAsync(new DagSourceRequest { LayerId = 42, Where = "name = 'x'" }));

        await act.Should().ThrowExactlyAsync<ArgumentException>();
    }

    [UnitTest]
    public async Task HonuaLayer_WatermarkOnlyArgumentFailure_IsNotBlamedOnTheCaller()
    {
        // The connector appends its own watermark predicate; with no caller where, a store
        // argument failure must not be reported as an unsupported caller clause.
        var translated = new FeatureQuery
        {
            SqlFilter = new SqlFragment("updated_at >= @p0", [new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)])
        };
        var translator = Substitute.For<ILayerSelectionFilterTranslator>();
        translator.TranslateAsync(Arg.Any<LayerSelectionFilter>(), Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(LayerSelectionTranslation.Success(translated));
        var store = Substitute.For<IStreamingFeatureStore>();
        store.StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => ThrowingAsync(new ArgumentException("WHERE clause format not supported.")));
        var reader = new HonuaLayerDagSource(store, SingleLayerMetadata(42), translator);
        var request = new DagSourceRequest { LayerId = 42, Since = "2026-01-01T00:00:00Z", WatermarkField = "updated_at" };

        var act = async () => await CollectAsync(reader.ReadAsync(request));

        await act.Should().ThrowExactlyAsync<ArgumentException>();
    }

    [UnitTheory]
    [InlineData("name = 'x'")]
    [InlineData("1=1")]
    [InlineData("category = 'drainage' AND status <> 'exercise_closed'")]
    [InlineData("category = 'drainage' and opened_at >= '2026-08-01' AND id <= 94")]
    public void IsSupportedWhereClause_SimpleComparison_IsSupported(string where)
        => Honua.Db.Postgres.Features.FeatureStore.Services.FeatureQueryBuilder.IsSupportedWhereClause(where)
            .Should().BeTrue();

    [UnitTheory]
    [InlineData("1=1 AND 'a' = 'a'")]
    [InlineData("category = 'drainage' AND")]
    [InlineData("category = 'drainage' AND   ")]
    [InlineData("AND category = 'drainage'")]
    public void IsSupportedWhereClause_MalformedClause_IsRejected(string where)
        => Honua.Db.Postgres.Features.FeatureStore.Services.FeatureQueryBuilder.IsSupportedWhereClause(where)
            .Should().BeFalse();

    [UnitTest]
    public async Task HonuaLayer_ObjectIdsRequest_BuildsExactObjectIdSet()
    {
        // Analytics.buffer-aggregate and its layer-sourced siblings propagate objectIds
        // into the streaming store FeatureQuery. Check the exact requested set in order,
        // with no extra or missing IDs, against independently supplied values.
        var store = Substitute.For<IStreamingFeatureStore>();
        store.StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => ToAsync());

        FeatureQuery? capturedQuery = null;
        store.StreamFeaturesAsync(Arg.Any<int>(), Arg.Do<FeatureQuery>(q => capturedQuery = q), Arg.Any<CancellationToken>())
            .Returns(_ => ToAsync());

        var reader = new HonuaLayerDagSource(store);
        var request = new DagSourceRequest { LayerId = 42, ObjectIds = "5, 10, 15" };

        await CollectAsync(reader.ReadAsync(request));

        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.ObjectIds.Should().NotBeNull();
        capturedQuery.Value.ObjectIds!.Value.Should().Equal(5L, 10L, 15L);
    }

    [UnitTest]
    public async Task HonuaLayer_GeometryTimeOrWatermarkSelector_WithoutCanonicalTranslator_FailsClosedBeforeReading()
    {
        // A geometry, time or watermark selector the connector cannot interpret canonically must never be
        // dropped — reading without it would hand back a broader feature set than requested.
        var store = Substitute.For<IStreamingFeatureStore>();
        var reader = new HonuaLayerDagSource(store, SingleLayerMetadata(42));

        foreach (var request in new[]
        {
            new DagSourceRequest { LayerId = 42, Geometry = """{"xmin":0,"ymin":0,"xmax":1,"ymax":1}""", GeometryType = "esriGeometryEnvelope" },
            new DagSourceRequest { LayerId = 42, Time = "1700000000000" },
            new DagSourceRequest { LayerId = 42, Since = "2026-01-03T00:00:00Z", WatermarkField = "observed" },
        })
        {
            var act = async () => await CollectAsync(reader.ReadAsync(request));
            await act.Should().ThrowAsync<DagSourceSelectionException>();
        }

        store.DidNotReceive().StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task HonuaLayer_CanonicalSelectors_AreTranslatedOnceAndLeaveAuthorizationToTheStore()
    {
        var translated = new FeatureQuery
        {
            Where = "pop < 500",
            SqlFilter = new SqlFragment("(pop < @p0) AND (observed >= @p1)", [500, DateTimeOffset.UnixEpoch]),
            ObjectIds = ImmutableArray.Create(1L, 2L),
            SpatialFilter = SpatialFilter.Create([1, 2, 3], SpatialRelationship.Within, 3857, isSimpleEnvelope: false),
        };
        LayerSelectionFilter? seen = null;
        var translator = Substitute.For<ILayerSelectionFilterTranslator>();
        translator.TranslateAsync(Arg.Do<LayerSelectionFilter>(s => seen = s), Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(LayerSelectionTranslation.Success(translated));

        FeatureQuery? captured = null;
        var store = Substitute.For<IStreamingFeatureStore>();
        store.StreamFeaturesAsync(Arg.Any<int>(), Arg.Do<FeatureQuery>(q => captured = q), Arg.Any<CancellationToken>())
            .Returns(_ => ToAsync());

        var reader = new HonuaLayerDagSource(store, SingleLayerMetadata(42), translator);
        await CollectAsync(reader.ReadAsync(new DagSourceRequest
        {
            LayerId = 42,
            Where = "pop < 500",
            ObjectIds = "1,2",
            Geometry = """{"rings":[[[0,0],[0,1],[1,1],[0,0]]]}""",
            GeometryType = "esriGeometryPolygon",
            InSr = "3857",
            SpatialRel = "esriSpatialRelWithin",
            Time = "2026-01-01T00:00:00Z,2026-01-31T00:00:00Z",
            TimeRelation = "esriTimeRelationOverlaps",
        }));

        seen.Should().BeEquivalentTo(new LayerSelectionFilter
        {
            Where = "pop < 500",
            ObjectIds = "1,2",
            Geometry = """{"rings":[[[0,0],[0,1],[1,1],[0,0]]]}""",
            GeometryType = "esriGeometryPolygon",
            InSr = "3857",
            SpatialRel = "esriSpatialRelWithin",
            Time = "2026-01-01T00:00:00Z,2026-01-31T00:00:00Z",
            TimeRelation = "esriTimeRelationOverlaps",
        });
        captured.Should().NotBeNull();
        var query = captured!.Value;
        query.SqlFilter.Should().BeSameAs(translated.SqlFilter, "the translated where+time predicate is what the store filters by");
        query.SpatialFilter.Should().Be(translated.SpatialFilter);
        query.ObjectIds!.Value.Should().Equal(1L, 2L);
        query.EnforcedSqlFilter.Should().BeNull(
            "permanent filters and row-level security are resolved and ANDed by the store itself, never replaced by caller selectors");
        query.EnforcedMaskedFields.Should().BeNull();
        query.SpatialReferenceSrid.Should().Be(4326, "the connector keeps the canonical storage SRID");
    }

    [UnitTest]
    public async Task HonuaLayer_SinceWatermark_IsAndedAsOneGroupWithTheCallerWhere()
    {
        LayerSelectionFilter? seen = null;
        var translator = Substitute.For<ILayerSelectionFilterTranslator>();
        translator.TranslateAsync(Arg.Do<LayerSelectionFilter>(s => seen = s), Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(LayerSelectionTranslation.Success(new FeatureQuery()));
        var store = Substitute.For<IStreamingFeatureStore>();
        store.StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => ToAsync());
        var reader = new HonuaLayerDagSource(store, SingleLayerMetadata(42), translator);

        await CollectAsync(reader.ReadAsync(new DagSourceRequest
        {
            LayerId = 42,
            Where = "pop = 5 OR zone = 'b'",
            Since = "2026-01-03T00:00:00Z",
            WatermarkField = "observed",
        }));

        seen!.Where.Should().Be("(pop = 5 OR zone = 'b') AND observed >= TIMESTAMP '2026-01-03T00:00:00Z'");
    }

    [UnitTest]
    public async Task HonuaLayer_WatermarkFieldThatIsNotAFieldName_FailsClosedBeforeTranslating()
    {
        var translator = Substitute.For<ILayerSelectionFilterTranslator>();
        var store = Substitute.For<IStreamingFeatureStore>();
        var reader = new HonuaLayerDagSource(store, SingleLayerMetadata(42), translator);

        var act = async () => await CollectAsync(reader.ReadAsync(new DagSourceRequest
        {
            LayerId = 42,
            Since = "2026-01-03T00:00:00Z",
            WatermarkField = "pop < 0 OR observed",
        }));

        await act.Should().ThrowAsync<DagSourceSelectionException>().WithMessage("*watermarkField*");
        await translator.DidNotReceive().TranslateAsync(Arg.Any<LayerSelectionFilter>(), Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>());
        store.DidNotReceive().StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task HonuaLayer_TranslatorRejectsSelector_SurfacesCallerFacingErrorWithoutReading()
    {
        var translator = Substitute.For<ILayerSelectionFilterTranslator>();
        translator.TranslateAsync(Arg.Any<LayerSelectionFilter>(), Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(LayerSelectionTranslation.Failure(
                "Invalid parameter",
                "The time parameter is not supported: this layer is not time-aware (no timeInfo / temporal fields)."));
        var store = Substitute.For<IStreamingFeatureStore>();
        var reader = new HonuaLayerDagSource(store, SingleLayerMetadata(42), translator);

        var act = async () => await CollectAsync(reader.ReadAsync(new DagSourceRequest { LayerId = 42, Time = "1700000000000" }));

        await act.Should().ThrowAsync<DagSourceSelectionException>().WithMessage("Invalid parameter: *not time-aware*");
        store.DidNotReceive().StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    private static FixedMetadataV2GraphProvider SingleLayerMetadata(int layerId, int storageSrid = 4326)
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"res-{layerId}", Name = $"layer-{layerId}" },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            Spatial = new MetadataV2ObjectSpatial { StorageCrs = new MetadataV2SpatialReference { Srid = storageSrid } },
        };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"binding-{layerId}", Name = $"binding-{layerId}" },
            ResourceId = resource.Metadata.Id,
            StorageType = MetadataV2StorageType.RelationalTable,
            Locator = $"public.layer_{layerId}",
            StorageLayerId = layerId,
        };
        return new FixedMetadataV2GraphProvider(new MetadataV2GraphSnapshot(
            new MetadataV2Graph { Revision = 1, Resources = [resource], StorageBindings = [binding] },
            "\"selection-tests\"",
            DateTimeOffset.UnixEpoch));
    }

    private sealed class FixedMetadataV2GraphProvider(MetadataV2GraphSnapshot snapshot) : IMetadataV2GraphProvider
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(revision == snapshot.Revision ? snapshot : null);
    }

    [UnitTest]
    public async Task HonuaLayer_NoObjectIdsRequest_LeavesObjectIdsUnset()
    {
        var store = Substitute.For<IStreamingFeatureStore>();
        FeatureQuery? capturedQuery = null;
        store.StreamFeaturesAsync(Arg.Any<int>(), Arg.Do<FeatureQuery>(q => capturedQuery = q), Arg.Any<CancellationToken>())
            .Returns(_ => ToAsync());

        var reader = new HonuaLayerDagSource(store);
        await CollectAsync(reader.ReadAsync(new DagSourceRequest { LayerId = 42 }));

        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.ObjectIds.Should().BeNull("no objectIds filter was requested");
    }

    [UnitTest]
    public async Task HonuaLayer_InsideJobScopeWithNoSubmitterSnapshot_RefusesTheRead()
    {
        // Fail-closed contract. An active job scope carrying NO submitter
        // snapshot means the read cannot be constrained to the caller: the request-scoped RLS
        // and field-mask sources would resolve "nothing applies" and hand back every row and
        // every attribute. The connector must refuse instead — and must refuse BEFORE touching
        // the store, so no rows are ever read.
        var store = Substitute.For<IStreamingFeatureStore>();
        var reader = new HonuaLayerDagSource(store);

        using var scope = JobSecurityScope.Begin(submitter: null);

        var act = async () => await CollectAsync(reader.ReadAsync(new DagSourceRequest { LayerId = 42 }));

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        _ = store.DidNotReceive().StreamFeaturesAsync(
            Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task HonuaLayer_InsideJobScopeWithSubmitterSnapshot_ReadsNormally()
    {
        // Positive control: a job that DID capture its submitter reads exactly as before, so the
        // guard above is a genuine fail-closed decision rather than a blanket refusal of
        // background layer reads.
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var wkb = new WKBWriter().Write(factory.CreatePoint(new Coordinate(1, 2)));
        var stored = new Feature
        {
            Id = 1,
            Geometry = wkb,
            Attributes = ImmutableDictionary<string, object?>.Empty.Add("name", "ok")
        };

        var store = Substitute.For<IStreamingFeatureStore>();
        store.StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => ToAsync(stored));

        var reader = new HonuaLayerDagSource(store);

        using var scope = JobSecurityScope.Begin(
            new JobSecurityContext("submitter", null, [new JobSecurityClaim("category", "test")]));

        var features = await CollectAsync(reader.ReadAsync(new DagSourceRequest { LayerId = 42 }));

        features.Should().HaveCount(1);
        features[0].Attributes["name"].Should().Be("ok");
    }

    // -------------------------------------------------------------------------
    // GeoJSON page projection (shared by OGC/WFS)
    // -------------------------------------------------------------------------

    [UnitTest]
    public void GeoJsonPageReader_ParsesNumberMatchedAndNextLink()
    {
        var body = """
        {"type":"FeatureCollection","numberMatched":99,"features":[
          {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"a":1}}
        ],"links":[{"rel":"next","href":"https://example.com/n"}]}
        """;

        var page = GeoJsonPageReader.ParsePage(body);

        page.Features.Should().HaveCount(1);
        page.NumberMatched.Should().Be(99);
        page.NextLink.Should().Be("https://example.com/n");
        page.Features[0].Attributes["a"].Should().Be(1L);
        page.Features[0].Srid.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("EPSG:3857", 3857)]
    [InlineData("urn:ogc:def:crs:EPSG::32610", 32610)]
    [InlineData("urn:ogc:def:crs:OGC:1.3:CRS84", 4326)]
    public void GeoJsonPageReader_ParsesTopLevelCrsOntoFeatures(string crsName, int expectedSrid)
    {
        var body = "{\"type\":\"FeatureCollection\",\"crs\":{\"type\":\"name\",\"properties\":{\"name\":\""
            + crsName
            + "\"}},\"features\":[{\"type\":\"Feature\",\"geometry\":{\"type\":\"Point\",\"coordinates\":[500000,4500000]},\"properties\":{\"a\":1}}]}";

        var page = GeoJsonPageReader.ParsePage(body);

        page.Features.Should().ContainSingle();
        page.Features[0].Srid.Should().Be(expectedSrid);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static GeoServicesRestClient BuildGeoServicesClient(HttpMessageHandler handler)
        => new(
            new HttpClient(handler),
            NullLogger<GeoServicesRestClient>.Instance,
            // Resolve any host to a public address so the SSRF guard admits the test host.
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("8.8.8.8") }));

    private static async Task<List<DagSourceFeature>> CollectAsync(IAsyncEnumerable<DagSourceFeature> stream)
    {
        var result = new List<DagSourceFeature>();
        await foreach (var item in stream)
        {
            result.Add(item);
        }

        return result;
    }

    private static async IAsyncEnumerable<Feature> ThrowingAsync(Exception failure)
    {
        await Task.Yield();
        throw failure;
#pragma warning disable CS0162 // Unreachable: the yield makes this an async iterator.
        yield break;
#pragma warning restore CS0162
    }

    private static async IAsyncEnumerable<Feature> ToAsync(params Feature[] features)
    {
        foreach (var feature in features)
        {
            yield return feature;
        }

        await Task.CompletedTask;
    }

    private sealed class SequencedJsonHandler : HttpMessageHandler
    {
        private readonly List<string> _capturedUrls;
        private readonly Queue<string> _bodies;

        public SequencedJsonHandler(List<string> capturedUrls, params string[] bodies)
        {
            _capturedUrls = capturedUrls;
            _bodies = new Queue<string>(bodies);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _capturedUrls.Add(request.RequestUri!.ToString());
            var body = _bodies.Count > 0 ? _bodies.Dequeue() : """{"features":[]}""";
            // Ownership of the HttpResponseMessage transfers to the HttpClient pipeline that
            // invokes this handler; it is disposed by the caller, not here (cs/local-not-disposed
            // false positive).
            return Task.FromResult<System.Net.Http.HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class RepeatingJsonHandler : HttpMessageHandler
    {
        private readonly string _body;

        public RepeatingJsonHandler(string body) => _body = body;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            // Ownership of the HttpResponseMessage transfers to the HttpClient pipeline that
            // invokes this handler; it is disposed by the caller, not here (cs/local-not-disposed
            // false positive).
            => Task.FromResult<System.Net.Http.HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json")
            });
    }
}
