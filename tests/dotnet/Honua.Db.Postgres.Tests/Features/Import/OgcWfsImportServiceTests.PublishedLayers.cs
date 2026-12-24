// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class OgcWfsImportServiceTests
{
    public sealed record SourceChange(string ExpectedReason)
    {
        public string GeometryType { get; init; } = "Point";

        public string? DroppedField { get; init; }

        public int TargetSrid { get; init; } = 4326;

        public string Features { get; init; } = FeatureWithoutGeometry;
    }

    public static TheoryData<SourceChange> ChangesALayerCannotServe =>
    [
        new SourceChange("field 'population' is missing") { DroppedField = "population" },
        new SourceChange("EPSG:4326 to EPSG:3857") { TargetSrid = 3857 },
        new SourceChange("geometry changes from POINT to POLYGON") { GeometryType = "Polygon" },
        new SourceChange("cannot be converted to EPSG:3857") { Features = BuildPointFeatureCollection(("Second", 2, -157.85, 121.30)) },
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
            await CreateService(client, BuildPointInventory(), targetSchema: schemaName).ImportFeaturesAsync(request);
            await PublishCitiesAsync(schemaName);
            var before = await ReadCityRowsAsync(schemaName, "wfs_cities");

            var result = await CreateService(changed, InventoryOf(change), targetSchema: schemaName)
                .ImportFeaturesAsync(request with { TargetSrid = change.TargetSrid });

            (await ReadCityRowsAsync(schemaName, "wfs_cities")).Should().BeEquivalentTo(before);
            result.Success.Should().BeFalse();
            result.ErrorCode.Should().Be(WfsPublishedContractException.Code);
            result.FeaturesCopied.Should().Be(0);
            result.FeatureTypes.Should().ContainSingle().Which.Warnings.Should().Contain(
                warning => warning.Contains(change.ExpectedReason) && warning.Contains("existing table was kept"));
        }
        finally
        {
            await fixture.ApplyGlobalSeedSqlAsync($"DELETE FROM honua.layers WHERE table_schema = '{schemaName}';");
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

    private async Task PublishCitiesAsync(string schemaName)
    {
        await using var command = fixture.DataSource.CreateCommand("""
            WITH layer AS (
                INSERT INTO honua.layers (layer_id, layer_name, table_schema, table_name, geometry_type, srid, storage_srid)
                SELECT COALESCE(max(layer_id), 0) + 100000, @schema, @schema, 'wfs_cities', 'Point', 3857, 4326 FROM honua.layers
                RETURNING layer_id)
            INSERT INTO honua.layer_fields (layer_id, field_name, field_type, field_order, nullable, description)
            SELECT layer_id, field.name, field.type, field.position, true, ''
            FROM layer CROSS JOIN (VALUES ('name', 'String', 0), ('population', 'BigInteger', 1)) AS field(name, type, position);
            """);
        command.Parameters.AddWithValue("schema", schemaName);
        (await command.ExecuteNonQueryAsync()).Should().Be(2);
    }
}
