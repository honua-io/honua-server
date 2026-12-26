// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class OgcWfsImportServiceTests
{
    public sealed record SourceChange(string ExpectedReason)
    {
        public string GeometryType { get; init; } = "Point";

        public string? DroppedField { get; init; }

        public int TargetSrid { get; init; } = 4326;

        public string Features { get; init; } = FeatureWithoutGeometry;

        public string OriginalGeometryType { get; init; } = "Point";

        public string? LayerKey { get; init; }
    }

    public static TheoryData<SourceChange> ChangesALayerCannotServe =>
    [
        new SourceChange("field 'population' is missing") { DroppedField = "population" },
        new SourceChange("EPSG:4326 to EPSG:3857") { TargetSrid = 3857 },
        new SourceChange("geometry changes from POINT to POLYGON") { GeometryType = "Polygon" },
        new SourceChange("cannot be converted to EPSG:3857") { Features = BuildPointFeatureCollection(("Second", 2, -157.85, 121.30)) },
        new SourceChange("Key column 'population' repeats or is null")
        {
            LayerKey = "population",
            Features = BuildPointFeatureCollection(("Second", 7, -157.85, 21.30), ("Third", 7, -155.08, 19.71))
        },
        new SourceChange("Key column 'population' repeats or is null")
        {
            LayerKey = "population",
            Features = FeatureWithoutGeometry.Replace("\"population\":2", "\"population\":null", StringComparison.Ordinal)
        },
        new SourceChange("layer '{schema}' serves points, but the new rows hold polygons")
        {
            OriginalGeometryType = "Geometry",
            GeometryType = "Geometry",
            Features = PolygonFeature
        },
    ];

    [Theory]
    [MemberData(nameof(ChangesALayerCannotServe))]
    public async Task ImportFeaturesAsync_OverwriteThePublishedLayerCannotServe_KeepsThePriorRows(SourceChange change)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("wfs_published");
        try
        {
            using var client = new HttpClient(new FakeWfsHandler(BuildPointFeatureCollection(("First", 1, -157.85, 21.30))));
            using var changed = new HttpClient(new FakeWfsHandler(change.Features));
            var request = OverwriteInto(schemaName);
            await CreateService(client, InventoryOf(change with { GeometryType = change.OriginalGeometryType, DroppedField = null }), targetSchema: schemaName)
                .ImportFeaturesAsync(request);
            await PublishCitiesAsync(schemaName, new() { KeyColumn = change.LayerKey });
            var before = await ReadCityRowsAsync(schemaName, "wfs_cities");

            var result = await CreateService(changed, InventoryOf(change), targetSchema: schemaName)
                .ImportFeaturesAsync(request with { TargetSrid = change.TargetSrid });

            (await ReadCityRowsAsync(schemaName, "wfs_cities")).Should().BeEquivalentTo(before);
            result.Success.Should().BeFalse();
            result.ErrorCode.Should().Be(WfsPublishedContractException.Code);
            result.FeaturesCopied.Should().Be(0);
            result.FeatureTypes.Should().ContainSingle().Which.Warnings.Should().Contain(
                warning => warning.Contains(change.ExpectedReason.Replace("{schema}", schemaName)) && warning.Contains("existing table was kept"));
        }
        finally
        {
            await fixture.ApplyGlobalSeedSqlAsync($"DELETE FROM honua.layers WHERE table_schema = '{schemaName}';");
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ImportFeaturesAsync_LayerOfAnotherDatabaseReadsATableWithTheSameName_ReplacesTheRows()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("wfs_other_database");
        try
        {
            using var client = new HttpClient(new FakeWfsHandler(BuildPointFeatureCollection(("First", 1, -157.85, 21.30))));
            using var changed = new HttpClient(new FakeWfsHandler(BuildPointFeatureCollection(("Second", 2, -155.08, 19.71))));
            await CreateService(client, BuildPointInventory(), schemaName).ImportFeaturesAsync(OverwriteInto(schemaName));
            await PublishCitiesAsync(schemaName, new() { SourceConnectionId = Guid.NewGuid(), ServedField = "only_in_the_other_database" });

            var result = await CreateService(changed, BuildPointInventory(), schemaName).ImportFeaturesAsync(OverwriteInto(schemaName));

            result.Success.Should().BeTrue($"{result.ErrorMessage} {string.Join("; ", result.FeatureTypes.SelectMany(type => type.Warnings))}");
            (await ReadCityRowsAsync(schemaName, "wfs_cities")).Should().ContainSingle().Which.Name.Should().Be("Second");
        }
        finally
        {
            await fixture.ApplyGlobalSeedSqlAsync($"DELETE FROM honua.layers WHERE table_schema = '{schemaName}';");
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [IntegrationTest]
    public async Task ImportFeaturesAsync_LaterTypeIsCommittedButNotRefreshed_ReportsThatOverAnEarlierRefusal()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("wfs_failure_order");
        try
        {
            await fixture.ApplyGlobalSeedSqlAsync($"CREATE TABLE \"{schemaName}\".wfs_cities (kept text);");
            using var client = new HttpClient(new FakeWfsHandler(BuildPointFeatureCollection(("First", 1, -157.85, 21.30))));
            var cities = BuildPointInventory();
            var inventory = cities with
            {
                Resources = [cities.Resources[0], cities.Resources[0] with { Id = "feature-type:demo:towns", Name = "demo:towns" }]
            };
            var service = CreateService(client, inventory, schemaName);
            service.RefreshPublishedLayers = _ => Task.FromResult(false);

            var result = await service.ImportFeaturesAsync(OverwriteInto(schemaName));

            result.FeatureTypesImported.Should().Be(1);
            result.ErrorCode.Should().Be(ImportFailureCodes.PublishedLayerNotRefreshed);
            result.ErrorMessage.Should().Be(ImportFailureCodes.PublishedLayerNotRefreshedMessage);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task ImportFeaturesAsync_FirstImportFromAnIncompleteResponse_CreatesNoTable()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("wfs_first_short");
        try
        {
            using var client = new HttpClient(new SequencedWfsHandler([PageOfOne("Only", matched: 3), EmptyPage(matched: 3)]));

            var result = await CreateService(client, BuildPointInventory(), targetSchema: schemaName).ImportFeaturesAsync(OverwriteInto(schemaName));

            result.Success.Should().BeFalse("one of the three features the source reported arrived");
            result.FeaturesCopied.Should().Be(0);
            result.FeatureTypes.Should().ContainSingle().Which.Warnings.Should().Contain(
                warning => warning.Contains("reported 3 feature(s) but returned 1"));
            (await FindTablesLikeAsync(schemaName, "%cities%")).Should().BeEmpty();
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task ImportFeaturesAsync_Overwrite_RefreshesThePublishedLayersOnceTheRowsAreCommitted()
    {
        var result = await OverwriteAndRefreshAsync(_ => Task.FromResult(true));

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.ErrorCode.Should().BeNull();
    }

    [Fact]
    public async Task ImportFeaturesAsync_PublishedLayersNotRefreshed_ReportsTheCommittedImportAsFailed()
    {
        var result = await OverwriteAndRefreshAsync(_ => Task.FromResult(false));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(ImportFailureCodes.PublishedLayerNotRefreshed);
    }

    private async Task<OgcWfsImportResult> OverwriteAndRefreshAsync(
        Func<ImportedSnapshotRefresher.ImportedTable, Task<bool>> refresh)
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("wfs_refresh");
        try
        {
            CityRow[] rowsAtRefresh = [];
            using var client = new HttpClient(new FakeWfsHandler(BuildPointFeatureCollection(("First", 1, -157.85, 21.30))));
            var service = CreateService(client, BuildPointInventory(), schemaName);
            service.RefreshPublishedLayers = async table =>
            {
                rowsAtRefresh = await ReadCityRowsAsync(table.Schema!, table.PhysicalTable);
                return await refresh(table);
            };

            var result = await service.ImportFeaturesAsync(OverwriteInto(schemaName));

            rowsAtRefresh.Should().ContainSingle();
            result.FeaturesCopied.Should().Be(1);
            return result;
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private const string FeatureWithoutGeometry = """
        {"type":"FeatureCollection","numberMatched":1,"features":[
        {"type":"Feature","geometry":null,"properties":{"name":"Second","population":2}}]}
        """;

    private const string PolygonFeature = """
        {"type":"FeatureCollection","numberMatched":1,"features":[
        {"type":"Feature","geometry":{"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1],[0,0]]]},"properties":{"name":"Second","population":2}}]}
        """;

    private static OgcWfsImportRequest OverwriteInto(string schemaName) => new()
    {
        ServiceUrl = DefaultServiceUrl,
        TargetSchema = schemaName,
        ApplyMode = true,
        AllowUnsafeLocalUrls = true,
        OverwriteExisting = true,
    };

    private static MigrationSourceInventoryArtifact InventoryOf(SourceChange change)
    {
        var inventory = BuildPointInventory();
        return inventory with
        {
            Resources = [.. inventory.Resources.Select(resource => resource with
            {
                GeometryType = change.GeometryType,
                Fields = [.. resource.Fields.Where(field => field.Name != change.DroppedField)]
            })]
        };
    }

    private sealed record PublishedCities
    {
        public string? KeyColumn { get; init; }

        public Guid? SourceConnectionId { get; init; }

        public string ServedField { get; init; } = "population";
    }

    private async Task PublishCitiesAsync(string schemaName, PublishedCities published)
    {
        await using var command = fixture.DataSource.CreateCommand("""
            WITH layer AS (
                INSERT INTO honua.layers (
                    layer_id, layer_name, table_schema, table_name, geometry_type, srid, storage_srid, primary_key_column, source_connection_id)
                SELECT COALESCE(max(layer_id), 0) + 100000, @schema, @schema, 'wfs_cities', 'Point', 3857, 4326,
                    COALESCE(@key, 'honua_objectid'), @connection FROM honua.layers
                RETURNING layer_id)
            INSERT INTO honua.layer_fields (layer_id, field_name, field_type, field_order, nullable, description)
            SELECT layer_id, field.name, field.type, field.position, true, ''
            FROM layer CROSS JOIN (VALUES ('name', 'String', 0), (@field, 'BigInteger', 1)) AS field(name, type, position);
            """);
        command.Parameters.AddWithValue("schema", schemaName);
        command.Parameters.AddWithValue("field", published.ServedField);
        command.Parameters.AddWithValue("key", NpgsqlTypes.NpgsqlDbType.Text, (object?)published.KeyColumn ?? DBNull.Value);
        command.Parameters.AddWithValue("connection", NpgsqlTypes.NpgsqlDbType.Uuid, published.SourceConnectionId is { } connection ? connection : DBNull.Value);
        (await command.ExecuteNonQueryAsync()).Should().Be(2);
    }
}
