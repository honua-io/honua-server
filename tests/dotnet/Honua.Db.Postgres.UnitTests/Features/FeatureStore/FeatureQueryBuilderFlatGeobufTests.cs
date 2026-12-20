// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureExport;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Microsoft.Extensions.ObjectPool;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using FeatureStoreStringBuilderPooledObjectPolicy = Honua.Db.Postgres.Features.FeatureStore.Services.StringBuilderPooledObjectPolicy;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class FeatureQueryBuilderFlatGeobufTests
{
    [Fact]
    public void BuildSelectFlatGeobufQuery_UsesPostGisEncoder()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);
        var resource = CreateResource();

        var result = queryBuilder.BuildSelectFlatGeobufQuery(resource, layerId: 1, query: new FeatureQuery());

        result.Sql.Should().Contain("SELECT ST_AsFlatGeobuf(q, true, 'geometry') FROM (");
        result.Sql.Should().NotContain("ST_AsBinary(");
        result.Sql.Should().Contain("AS geometry");
        result.Sql.Should().NotContain("attributes::text AS attributes");
        result.Sql.Should().Contain("attributes->> $2 AS \"name\"");
        result.Sql.Should().Contain("NULLIF(attributes->> $3, '')::integer AS \"population\"");
        result.Sql.Should().Contain("NULLIF(attributes->> $4, '')::boolean AS \"active\"");
        result.WhereParameters.Should().Equal("name", "population", "active");
    }

    [Theory]
    [InlineData("XY", "'GEOMETRYCOLLECTION EMPTY'::geometry")]
    [InlineData("XYZ", "'GEOMETRYCOLLECTION Z EMPTY'::geometry")]
    [InlineData("XYZM", "'GEOMETRYCOLLECTION ZM EMPTY'::geometry")]
    public void BuildSelectGeobufQuery_RowWithoutGeometry_IsEncodedWithTheLayerDimensions(string dimensions, string empty)
    {
        var queryBuilder = new FeatureQueryBuilder(
            new DefaultObjectPoolProvider().Create(new FeatureStoreStringBuilderPooledObjectPolicy()), new GeometryProcessor());
        var resource = CreateResource() with
        {
            Display = new MetadataV2ObjectDisplay { HasZ = dimensions.Contains('Z'), HasM = dimensions.Contains('M') }
        };

        var result = queryBuilder.BuildSelectGeobufQuery(resource, layerId: 1, query: new FeatureQuery());

        result.Sql.Should().Contain("SELECT ST_AsGeobuf(q, 'geometry') FROM (").And.Contain($", {empty}) AS geometry");
    }

    [Fact]
    public void BuildSelectFlatGeobufQuery_WithOutFields_ProjectsRequestedAttributes()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);
        var resource = CreateResource();
        var query = new FeatureQuery
        {
            OutFields = ImmutableArray.Create("active", "population")
        };

        var result = queryBuilder.BuildSelectFlatGeobufQuery(resource, layerId: 1, query: query);

        result.Sql.Should().Contain("NULLIF(attributes->> $2, '')::boolean AS \"active\"");
        result.Sql.Should().Contain("NULLIF(attributes->> $3, '')::integer AS \"population\"");
        result.Sql.Should().NotContain(" AS \"name\"");
        result.WhereParameters.Should().Equal("active", "population");
    }

    [Fact]
    public void BuildSelectFlatGeobufQuery_WithKnnFilter_AppliesNearestNeighborOrderingAndLimit()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var geometryProcessor = new GeometryProcessor();
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, geometryProcessor);
        var resource = CreateResource();
        var query = new FeatureQuery
        {
            SpatialReferenceSrid = 4326,
            SpatialFilter = SpatialFilter.CreateKnnFilter(new byte[] { 1, 2, 3 }, count: 5, srid: 4326)
        };

        var result = queryBuilder.BuildSelectFlatGeobufQuery(resource, layerId: 1, query: query);

        result.Sql.Should().Contain("ORDER BY ST_Distance(");
        result.Sql.Should().Contain("::geography");
        result.Sql.Should().Contain(" LIMIT $");
    }

    [Fact]
    public void BuildSelectFlatGeobufQuery_WithOverlongAlias_RejectsInsteadOfTruncating()
    {
        var poolProvider = new DefaultObjectPoolProvider();
        var stringBuilderPool = poolProvider.Create(new FeatureStoreStringBuilderPooledObjectPolicy());
        var queryBuilder = new FeatureQueryBuilder(stringBuilderPool, new GeometryProcessor());
        var resource = CreateResource(Field(new string('a', 64), MetadataV2FieldType.String));

        var build = () => queryBuilder.BuildSelectFlatGeobufQuery(
            resource, layerId: 1, query: new FeatureQuery());

        build.Should().Throw<ArgumentException>()
            .WithMessage("*cannot be represented as a PostgreSQL binary projection alias*");
    }

    [Fact]
    public void WriteFlatGeobuf_NativeStorage_PreservesSemanticStringId()
    {
        var resource = new MetadataV2Object
        {
            SchemaFields =
            [
                Field("objectid", MetadataV2FieldType.BigInteger),
                Field("public_id", MetadataV2FieldType.String, semanticRoles: ["id.primary"])
            ]
        };
        var feature = Feature.Create(1, null,
            ImmutableDictionary<string, object?>.Empty.Add("public_id", "public-1"));
        var payload = FlatGeobufFeatureWriter.Write([feature], new FlatGeobufFeatureWriter.ExportOptions
        {
            Resource = resource,
            Query = new FeatureQuery(),
            ProjectedFields = resource.SchemaFields,
            OutputSrid = 4326
        }, CancellationToken.None);
        var encoded = FlatGeobuf.NTS.FeatureCollectionConversions.Deserialize(payload).Should().ContainSingle().Subject;
        encoded.Attributes["objectid"].Should().Be(1L);
        encoded.Attributes["public_id"].Should().Be("public-1");
    }

    [Fact]
    public void WriteFlatGeobuf_SingleGeometryType_DeclaresItInTheHeader()
    {
        var header = WriteHeader(Point(1, 2), Point(3, 4), null);

        header.GeometryType.Should().Be(FlatGeobuf.GeometryType.Point);
    }

    [Fact]
    public void WriteFlatGeobuf_MixedGeometryTypes_KeepsUnknownInTheHeader()
    {
        var line = new WKBWriter().Write(new GeometryFactory().CreateLineString([new Coordinate(0, 0), new Coordinate(1, 1)]));

        var header = WriteHeader(Point(1, 2), line);

        header.GeometryType.Should().Be(FlatGeobuf.GeometryType.Unknown);
    }

    [Fact]
    public void WriteFlatGeobuf_DatesOutsideTheFormatRange_LogsOneLineNamingEachFieldAndCount()
    {
        var resource = CreateResource(Field("opened", MetadataV2FieldType.DateTime), Field("closed", MetadataV2FieldType.Date));
        var logger = new RecordingLogger();
        static Feature Row(long id, object opened, object closed)
            => Feature.Create(id, null, ImmutableDictionary<string, object?>.Empty.Add("opened", opened).Add("closed", closed));

        var payload = FlatGeobufFeatureWriter.Write(
            [Row(1, "infinity", "-infinity"), Row(2, "10000-01-01 00:00:00+00", "2024-05-01"), Row(3, "2024-05-01T00:00:00Z", "2024-05-02")],
            new FlatGeobufFeatureWriter.ExportOptions
            {
                Resource = resource,
                Query = new FeatureQuery(),
                ProjectedFields = resource.SchemaFields,
                OutputSrid = 4326,
                Logger = logger
            },
            CancellationToken.None);

        FlatGeobuf.NTS.FeatureCollectionConversions.Deserialize(payload).Should().HaveCount(3);
        logger.Messages.Should().ContainSingle().Which.Should().Contain("FlatGeobuf").And.EndWith("closed (1), opened (2)");
    }

    [Fact]
    public void WriteFlatGeobuf_OutOfRangeEpochDateTime_KeepsTextAndReportsWarning()
    {
        var resource = CreateResource(Field("opened", MetadataV2FieldType.DateTime));
        var logger = new RecordingLogger();
        var rows = new[]
        {
            Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("opened", long.MaxValue)),
            Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("opened", long.MinValue)),
        };

        var payload = FlatGeobufFeatureWriter.Write(
            rows,
            new FlatGeobufFeatureWriter.ExportOptions
            {
                Resource = resource,
                Query = new FeatureQuery(),
                ProjectedFields = resource.SchemaFields,
                OutputSrid = 4326,
                Logger = logger
            },
            CancellationToken.None);

        FlatGeobuf.NTS.FeatureCollectionConversions.Deserialize(payload).Should().HaveCount(2);
        logger.Messages.Should().ContainSingle().Which.Should().Contain("FlatGeobuf").And.EndWith("opened (2)");
    }

    private sealed class RecordingLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }

    private static FlatGeobuf.Header WriteHeader(params byte[]?[] geometries)
    {
        var resource = CreateResource();
        var features = geometries.Select((wkb, index) => Feature.Create(index + 1, wkb)).ToList();
        var payload = FlatGeobufFeatureWriter.Write(features, new FlatGeobufFeatureWriter.ExportOptions
        {
            Resource = resource,
            Query = new FeatureQuery(),
            ProjectedFields = [],
            OutputSrid = 4326
        }, CancellationToken.None);
        using var stream = new MemoryStream(payload);
        return FlatGeobuf.Helpers.ReadHeader(stream);
    }

    private static byte[] Point(double x, double y)
        => new WKBWriter().Write(new GeometryFactory().CreatePoint(new Coordinate(x, y)));

    private static MetadataV2Object CreateResource(params MetadataV2Field[] additionalFields)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-test-layer", Name = "Test Layer" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.Point,
                PrimaryGeometryField = "shape",
            },
            SchemaFields =
            [
                Field("objectid", MetadataV2FieldType.Integer, nullable: false, semanticRoles: ["id.primary"]),
                Field("shape", MetadataV2FieldType.Geometry, nullable: true, semanticRoles: ["geometry.primary"]),
                Field("name", MetadataV2FieldType.String),
                Field("population", MetadataV2FieldType.Integer),
                Field("active", MetadataV2FieldType.Boolean),
                .. additionalFields,
            ],
        };

    private static MetadataV2Field Field(
        string name,
        MetadataV2FieldType type,
        bool nullable = true,
        params string[] semanticRoles)
        => new()
        {
            Name = name,
            Type = type,
            Nullable = nullable,
            SemanticRoles = semanticRoles,
        };
}
