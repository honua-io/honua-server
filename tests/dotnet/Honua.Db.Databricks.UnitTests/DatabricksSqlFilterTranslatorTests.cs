// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Db.Databricks;
using Honua.Db.Databricks.Queries.Filters;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Db.Databricks.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class DatabricksSqlFilterTranslatorTests
{
    [Fact]
    public void Translate_IsNullUnaryForUnknownField_ThrowsTypedException()
    {
        var filter = new UnaryExpression(
            UnaryOperator.IsNull,
            new PropertyReference("collection_specific_field"));

        var exception = Assert.Throws<UnknownFilterFieldException>(
            () => new DatabricksSqlFilterTranslator().Translate(
                filter,
                FilterTranslationContext.FromResource(CreateResource())));

        Assert.Equal("collection_specific_field", exception.PropertyName);
    }

    [Fact]
    public void Translate_SpatialUnknownField_ThrowsTypedException()
    {
        var filter = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("collection_specific_field"),
            new PropertyReference("geometry"));

        var exception = Assert.Throws<UnknownFilterFieldException>(
            () => new DatabricksSqlFilterTranslator().Translate(
                filter,
                FilterTranslationContext.FromResource(CreateResource())));

        Assert.Equal("collection_specific_field", exception.PropertyName);
    }

    [Fact]
    public void Translate_DWithinWithDistanceInMetersOnGeographicSrid_FailsClosed()
    {
        var filter = new SpatialDistancePredicate(
            SpatialOperator.DWithin,
            new PropertyReference("geometry"),
            new GeometryLiteral([0x01, 0x01, 0x00, 0x00, 0x00], 4326, "POINT"),
            new Literal(500.0, LiteralType.Number))
        {
            DistanceInMeters = true,
        };

        Assert.Throws<NotSupportedException>(
            () => new DatabricksSqlFilterTranslator().Translate(
                filter,
                FilterTranslationContext.FromResource(CreateSpatialResource())));
    }

    [Fact]
    public void Translate_GeodesicSpatialPredicate_ThrowsNotSupported()
    {
        var filter = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geometry"),
            new GeometryLiteral([0x01, 0x01, 0x00, 0x00, 0x00], 4326, "POINT"))
        {
            Geodesic = true,
        };

        Assert.Throws<NotSupportedException>(
            () => new DatabricksSqlFilterTranslator().Translate(
                filter,
                FilterTranslationContext.FromResource(CreateSpatialResource())));
    }

    [Fact]
    public void Translate_CrossSridGeometryLiteral_ThrowsNotSupported()
    {
        var filter = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geometry"),
            new GeometryLiteral([0x01, 0x01, 0x00, 0x00, 0x00], 3857, "POINT"));

        var ex = Assert.Throws<NotSupportedException>(
            () => new DatabricksSqlFilterTranslator().Translate(
                filter,
                FilterTranslationContext.FromResource(CreateSpatialResource())));

        Assert.Contains("Cross-SRID", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Translate_EwkbGeometryLiteral_StripsEmbeddedSridAndPassesLayerSrid()
    {
        // Little-endian EWKB POINT with SRID flag (0x20000001) and embedded SRID 4326.
        byte[] ewkbPoint =
        [
            0x01,
            0x01, 0x00, 0x00, 0x20,
            0xE6, 0x10, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
        ];
        var filter = new SpatialPredicate(
            SpatialOperator.Intersects,
            new PropertyReference("geometry"),
            new GeometryLiteral(ewkbPoint, 4326, "POINT"));

        var fragment = new DatabricksSqlFilterTranslator().Translate(
            filter,
            FilterTranslationContext.FromResource(CreateSpatialResource()));

        Assert.Contains("st_geomfromwkb(unhex(:p0), 4326)", fragment.Sql, StringComparison.Ordinal);
        var boundHex = Assert.IsType<string>(Assert.Single(fragment.Parameters));
        // Normalized OGC WKB has 21 bytes (42 hex chars), not 25 bytes (50 hex chars).
        Assert.Equal(42, boundHex.Length);
        Assert.StartsWith("0101000000", boundHex, StringComparison.Ordinal);
    }

    [Fact]
    public void Translate_ResourceOverload_NullArguments_ThrowArgumentNullException()
    {
        var translator = new DatabricksSqlFilterTranslator();
        var filter = new UnaryExpression(UnaryOperator.IsNull, new PropertyReference("name"));
        var resource = CreateResource();

        Assert.Throws<ArgumentNullException>(() => translator.Translate(null!, resource));
        Assert.Throws<ArgumentNullException>(() => translator.Translate(filter, (MetadataV2Object)null!));
    }

    [Fact]
    public void Translate_Cql2Filter_ProducesParameterizedDatabricksSql()
    {
        var service = CreateFilterService();
        var resource = CreateTypedResource();

        var parsed = service.ParseAndNormalize(
            FilterLanguage.Cql2Text,
            "type = 'commercial' AND area > 100",
            resource);
        Assert.True(parsed.IsSuccess, parsed.ErrorMessage);

        var translated = service.Translate(parsed.Expression!, resource);
        Assert.True(translated.IsSuccess, translated.ErrorMessage);
        Assert.Equal("(`type` = :p0 AND `area` > :p1)", translated.SqlFilter!.Sql);
        Assert.Equal(["commercial", 100], translated.SqlFilter.Parameters);
    }

    [Fact]
    public void Translate_ODataFilter_ProducesParameterizedDatabricksSql()
    {
        var service = CreateFilterService();
        var resource = CreateTypedResource();

        var parsed = service.ParseAndNormalize(
            FilterLanguage.OData,
            "type eq 'commercial' and area ge 50",
            resource);
        Assert.True(parsed.IsSuccess, parsed.ErrorMessage);

        var translated = service.Translate(parsed.Expression!, resource);
        Assert.True(translated.IsSuccess, translated.ErrorMessage);
        Assert.Equal("(`type` = :p0 AND `area` >= :p1)", translated.SqlFilter!.Sql);
        Assert.Equal(["commercial", 50], translated.SqlFilter.Parameters);
    }

    [Fact]
    public void Translate_ODataInjectionPayload_BindsValueAsParameter()
    {
        var service = CreateFilterService();
        var resource = CreateTypedResource();

        var parsed = service.ParseAndNormalize(
            FilterLanguage.OData,
            "type eq 'commercial'' OR 1=1--'",
            resource);
        Assert.True(parsed.IsSuccess, parsed.ErrorMessage);

        var translated = service.Translate(parsed.Expression!, resource);
        Assert.True(translated.IsSuccess, translated.ErrorMessage);
        Assert.Equal("`type` = :p0", translated.SqlFilter!.Sql);
        Assert.DoesNotContain("OR 1=1", translated.SqlFilter.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("commercial' OR 1=1--", Assert.Single(translated.SqlFilter.Parameters));
    }

    [Fact]
    public void Translate_EmptyInAndNotIn_ShortCircuitToBooleanConstants()
    {
        var translator = new DatabricksSqlFilterTranslator();
        var resource = CreateResource();
        var emptyList = new ValueList([]);

        var inFragment = translator.Translate(
            new BinaryExpression(new PropertyReference("name"), BinaryOperator.In, emptyList),
            resource);
        var notInFragment = translator.Translate(
            new BinaryExpression(new PropertyReference("name"), BinaryOperator.NotIn, emptyList),
            resource);

        Assert.Equal("FALSE", inFragment.Sql);
        Assert.Equal("TRUE", notInFragment.Sql);
    }

    [Fact]
    public void AddDatabricksFeatureProvider_PrimaryTranslatorRegistered_KeepsPrimaryTranslator()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Databricks:Enabled"] = "false" })
            .Build();
        var services = new ServiceCollection();
        services.AddScoped<ISqlFilterTranslator, StubPrimaryTranslator>();

        services.AddDatabricksFeatureProvider(configuration);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        Assert.IsType<StubPrimaryTranslator>(scope.ServiceProvider.GetRequiredService<ISqlFilterTranslator>());
    }

    private static FilterExpressionService CreateFilterService()
        => new(new FilterExpressionTranslator(new DatabricksSqlFilterTranslator()));

    private static MetadataV2Object CreateTypedResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-parcels", Name = "parcels" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "type", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "area", Type = MetadataV2FieldType.Double },
            ],
        };

    private sealed class StubPrimaryTranslator : ISqlFilterTranslator
    {
        public SqlFragment Translate(FilterExpression filter, MetadataV2Object resource)
            => new("1 = 1", []);
    }

    [Fact]
    public void Translate_NestedComparisonPredicate_ParenthesizesInnerComparison()
    {
        var translator = new DatabricksSqlFilterTranslator();
        var context = FilterTranslationContext.FromResource(CreateResource());
        var inner = new BinaryExpression(new PropertyReference("name"), BinaryOperator.Equal, new Literal("a", LiteralType.Text));
        var flag = new Literal(true, LiteralType.Boolean);

        Assert.Equal("(`name` = :p0) = :p1", translator.Translate(new BinaryExpression(inner, BinaryOperator.Equal, flag), context).Sql);
        Assert.Equal(":p0 = (`name` = :p1)", translator.Translate(new BinaryExpression(flag, BinaryOperator.Equal, inner), context).Sql);
        Assert.Equal("(`name` IS NULL) IS NULL", translator.Translate(new UnaryExpression(UnaryOperator.IsNull, new UnaryExpression(UnaryOperator.IsNull, new PropertyReference("name"))), context).Sql);
        Assert.Equal("(`name` = :p0) IS NOT NULL", translator.Translate(new UnaryExpression(UnaryOperator.IsNotNull, inner), context).Sql);

        var service = CreateFilterService();
        var parsed = service.ParseAndNormalize(FilterLanguage.OData, "(name eq null) ne true", CreateTypedResource());
        Assert.True(parsed.IsSuccess, parsed.ErrorMessage);
        var translated = service.Translate(parsed.Expression!, CreateTypedResource());
        Assert.True(translated.IsSuccess, translated.ErrorMessage);
        Assert.Equal("((`name` IS NULL) <> :p0 OR (`name` IS NULL) IS NULL)", translated.SqlFilter!.Sql);
    }

    private static MetadataV2Object CreateSpatialResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-parcels", Name = "parcels" },
            Type = MetadataV2ObjectType.FeatureDataset,
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.Polygon,
                PrimaryGeometryField = "geometry",
            },
            SchemaFields =
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "geometry", Type = MetadataV2FieldType.Geometry },
            ],
        };

    private static MetadataV2Object CreateResource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-parcels", Name = "parcels" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
            ],
        };
}
