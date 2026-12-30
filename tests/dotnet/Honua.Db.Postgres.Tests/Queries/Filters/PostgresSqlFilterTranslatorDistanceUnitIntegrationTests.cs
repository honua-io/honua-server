// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Fes20;
using Honua.Db.Postgres.Queries.Filters;
using Honua.TestKit;

namespace Honua.Db.Postgres.Tests.Queries.Filters;

[Collection("Database")]
public sealed class PostgresSqlFilterTranslatorDistanceUnitIntegrationTests(PostgresFixture fixture)
{
    private const int FootSrid = 2264;

    [Theory]
    [InlineData("DWithin", "m", 20, new long[] { 1 })]
    [InlineData("Beyond", "m", 20, new long[] { 2 })]
    [InlineData("DWithin", "ft", 65, new long[] { 1 })]
    [InlineData("DWithin", "km", 0.04, new long[] { 1, 2 })]
    public async Task FesDistanceOnUsFootLayer_MeasuresTheRequestedUnit(
        string operation, string uom, double distance, long[] expected)
    {
        var filter = Fes20Parser.ParseFilter(
            System.Xml.Linq.XElement.Parse(FormattableString.Invariant($"""
                <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
                  <fes:{operation}>
                    <fes:ValueReference>geom</fes:ValueReference>
                    <gml:Point srsName="urn:ogc:def:crs:EPSG::2264"><gml:pos>2000000 700000</gml:pos></gml:Point>
                    <fes:Distance uom="{uom}">{distance}</fes:Distance>
                  </fes:{operation}>
                </fes:Filter>
                """)),
            FootSrid);

        var ids = await SelectAsync(filter);

        ids.Should().Equal(expected);
    }

    [Fact]
    public async Task FesDistanceWithoutUom_KeepsNativeUnitSemantics()
    {
        // A missing uom is tolerated as a raw value; on a projected layer that value has always
        // been read in the CRS unit, so 60 here means 60 ftUS.
        var filter = Fes20Parser.ParseFilter(
            System.Xml.Linq.XElement.Parse("""
                <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
                  <fes:DWithin>
                    <fes:ValueReference>geom</fes:ValueReference>
                    <gml:Point srsName="urn:ogc:def:crs:EPSG::2264"><gml:pos>2000000 700000</gml:pos></gml:Point>
                    <fes:Distance>60</fes:Distance>
                  </fes:DWithin>
                </fes:Filter>
                """),
            FootSrid);

        var ids = await SelectAsync(filter);

        ids.Should().Equal(1);
    }

    [Theory]
    [InlineData("DWithin", new long[] { 1 })]
    [InlineData("Beyond", new long[] { 2 })]
    public async Task FesDistanceOnSirgas2000Layer_MeasuresMetersNotDegrees(
        string operation, long[] expected)
    {
        const int sirgas2000Srid = 4674;
        var filter = Fes20Parser.ParseFilter(
            System.Xml.Linq.XElement.Parse(FormattableString.Invariant($"""
                <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">
                  <fes:{operation}>
                    <fes:ValueReference>geom</fes:ValueReference>
                    <gml:Point srsName="urn:ogc:def:crs:EPSG::4674"><gml:pos>-15.8 -47.9</gml:pos></gml:Point>
                    <fes:Distance uom="m">1000</fes:Distance>
                  </fes:{operation}>
                </fes:Filter>
                """)),
            sirgas2000Srid);

        var ids = await SelectSirgasAsync(filter, sirgas2000Srid);

        ids.Should().Equal(expected);
    }

    private async Task<long[]> SelectSirgasAsync(FilterExpression filter, int srid)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("FesDistanceSirgas");
        try
        {
            await fixture.ExecuteAsync($"""
                CREATE TABLE {schema}.features (objectid bigint PRIMARY KEY, geom geometry(Point, {srid}));
                INSERT INTO {schema}.features VALUES
                    (1, ST_SetSRID(ST_MakePoint(-47.9, -15.804), {srid})),
                    (2, ST_SetSRID(ST_MakePoint(-47.9, -15.85), {srid}));
                """);

            var context = FilterTranslationContext.FromResource(CreateSirgasResource(srid));
            var fragment = new PostgresSqlFilterTranslator(geometryColumn: "geom").Translate(filter, context);
            return await ExecuteIdsAsync(schema, fragment);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private static MetadataV2Object CreateSirgasResource(int srid) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res-sirgas-layer", Name = "SirgasParcels" },
        Type = MetadataV2ObjectType.FeatureDataset,
        Spatial = new MetadataV2ObjectSpatial
        {
            SpatialReference = new MetadataV2SpatialReference
            {
                Srid = srid,
                Crs = $"EPSG:{srid}",
                IsGeographic = false,
            },
            GeometryType = MetadataV2GeometryType.Point,
            PrimaryGeometryField = "geom",
        },
        SchemaFields =
        [
            new MetadataV2Field
            {
                Name = "objectid",
                Type = MetadataV2FieldType.BigInteger,
                Nullable = false,
                SemanticRoles = ["id.primary"],
            },
            new MetadataV2Field
            {
                Name = "geom",
                Type = MetadataV2FieldType.Geometry,
                Nullable = false,
                SemanticRoles = ["geometry.primary"],
            },
        ],
    };

    private async Task<long[]> ExecuteIdsAsync(string schema, SqlFragment fragment)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT objectid FROM {schema}.features WHERE {fragment.Sql} ORDER BY objectid";
        for (var i = 0; i < fragment.Parameters.Count; i++)
        {
            command.Parameters.AddWithValue($"p{i}", fragment.Parameters[i]!);
        }

        var ids = new List<long>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(reader.GetInt64(0));
        }

        return [.. ids];
    }

    private async Task<long[]> SelectAsync(FilterExpression filter)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("FesDistanceUnits");
        try
        {
            await fixture.ExecuteAsync($"""
                CREATE TABLE {schema}.features (objectid bigint PRIMARY KEY, geom geometry(Point, {FootSrid}));
                INSERT INTO {schema}.features VALUES
                    (1, ST_SetSRID(ST_MakePoint(2000050, 700000), {FootSrid})),
                    (2, ST_SetSRID(ST_MakePoint(2000100, 700000), {FootSrid}));
                """);

            var context = FilterTranslationContext.FromColumns(
                [
                    new FilterTranslationContext.ContextField("objectid", MetadataV2FieldType.BigInteger, IsGeometry: false, IsPrimaryKey: true),
                    new FilterTranslationContext.ContextField("geom", MetadataV2FieldType.Geometry, IsGeometry: true, IsPrimaryKey: false)
                ],
                primaryKeyName: "objectid",
                geometryColumnName: "geom",
                wkid: FootSrid,
                geometryType: GeometryType.Point,
                resourceName: "parcels",
                isGeographic: false);
            var fragment = new PostgresSqlFilterTranslator(geometryColumn: "geom").Translate(filter, context);
            return await ExecuteIdsAsync(schema, fragment);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }
}
