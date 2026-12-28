// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Web;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Migration;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class OgcWfsImportServiceTests
{
    private const string WebMercatorPoint = "[-17477160.05454395,2391878.587944315]";

    [Theory]
    [InlineData(4326, 3857)]
    [InlineData(3857, 4326)]
    [InlineData(4326, null)]
    public async Task ImportFeaturesAsync_TargetSrid_KeepsTheRealWorldPosition(int sourceSrid, int? targetSrid)
    {
        await using var schema = await CreateTemporarySchemaAsync("wfs_srid");
        var coordinates = sourceSrid == 3857 ? WebMercatorPoint : "[-157,21]";

        var result = await ImportAsync(
            WithSourceSrid(sourceSrid), new FakeWfsHandler(SinglePoint(coordinates)), RequestInto(schema.Name) with { TargetSrid = targetSrid });

        result.Success.Should().BeTrue(result.ErrorMessage);
        await AssertPointIsAtHonoluluMeridianAsync(schema.Name, targetSrid ?? sourceSrid);
    }

    [Fact]
    public async Task ImportFeaturesAsync_ResponseDeclaresAnotherCrs_ConvertsFromTheResponseCrs()
    {
        await using var schema = await CreateTemporarySchemaAsync("wfs_crs");
        var payload = SinglePoint(WebMercatorPoint, """
            "crs":{"type":"name","properties":{"name":"urn:ogc:def:crs:EPSG::3857"}},
            """);

        var result = await ImportAsync(WithSourceSrid(4326), new FakeWfsHandler(payload), RequestInto(schema.Name));

        result.Success.Should().BeTrue(result.ErrorMessage);
        await AssertPointIsAtHonoluluMeridianAsync(schema.Name, 4326);
    }

    [Fact]
    public async Task ImportFeaturesAsync_TypesSharingALocalName_EachKeepTheirOwnTable()
    {
        await using var schema = await CreateTemporarySchemaAsync("wfs_names");
        var inventory = WithFeatureTypes("north:roads", "south:roads");

        var both = await ImportAsync(inventory, new NamedFeatureHandler(), RequestInto(schema.Name));

        both.Success.Should().BeTrue(both.ErrorMessage);
        both.FeaturesCopied.Should().Be(2);
        var tables = both.FeatureTypes.ToDictionary(type => type.SourceName, type => type.TargetTable!);
        await AssertOnlyRowAsync(tables["north:roads"], "north:roads");
        await AssertOnlyRowAsync(tables["south:roads"], "south:roads");

        var southOnly = await ImportAsync(inventory, new NamedFeatureHandler(),
            RequestInto(schema.Name) with { FeatureTypeNames = ["south:roads"], OverwriteExisting = true });

        southOnly.FeatureTypes.Should().ContainSingle().Which.TargetTable.Should().Be(tables["south:roads"]);
        await AssertOnlyRowAsync(tables["north:roads"], "north:roads");

        async Task AssertOnlyRowAsync(string table, string expectedName)
            => (await ReadCityRowsAsync(schema.Name, table)).Should().ContainSingle().Which.Name.Should().Be(expectedName);
    }

    [Fact]
    public async Task ImportFeaturesAsync_SourceGainsATypeWithTheSameLocalName_RefreshesTheExistingTable()
    {
        await using var schema = await CreateTemporarySchemaAsync("wfs_gain");
        var overwrite = RequestInto(schema.Name) with { OverwriteExisting = true };
        var alone = await ImportAsync(WithFeatureTypes("north:roads"), new NamedFeatureHandler(), overwrite);

        var joined = await ImportAsync(WithFeatureTypes("north:roads", "south:roads"), new NamedFeatureHandler(), overwrite);
        var separated = await ImportAsync(WithFeatureTypes("south:roads"), new NamedFeatureHandler(), overwrite);

        TableOf(joined, "north:roads").Should().Be(TableOf(alone, "north:roads"));
        TableOf(joined, "south:roads").Should().NotBe(TableOf(alone, "north:roads"));
        TableOf(separated, "south:roads").Should().Be(TableOf(joined, "south:roads"));
        (await FindTablesLikeAsync(schema.Name, "wfs_%")).Should().HaveCount(2);
    }

    [Theory]
    [InlineData("https://example.com/services/wfs?map=first", "https://example.com/services/wfs?map=second")]
    [InlineData("https://example.com/services/wfs", "https://other.example/services/wfs")]
    public async Task ImportFeaturesAsync_TwoServicesWithTheSameTypeName_EachKeepTheirOwnTable(string firstUrl, string secondUrl)
    {
        await using var schema = await CreateTemporarySchemaAsync("wfs_services");
        var inventory = WithFeatureTypes("demo:roads");
        var first = await ImportAsync(inventory, NamedPoint("first"), RequestInto(schema.Name) with { ServiceUrl = firstUrl });

        var second = await ImportAsync(inventory, NamedPoint("second"),
            RequestInto(schema.Name) with { ServiceUrl = secondUrl, OverwriteExisting = true });

        second.Success.Should().BeTrue(second.ErrorMessage);
        second.FeaturesCopied.Should().Be(1);
        (await ReadCityRowsAsync(schema.Name, TableOf(first, "demo:roads"))).Should().ContainSingle().Which.Name.Should().Be("first");
        (await ReadCityRowsAsync(schema.Name, TableOf(second, "demo:roads"))).Should().ContainSingle().Which.Name.Should().Be("second");
        second.FeatureTypes.Single().Warnings.Should().Contain(warning => warning.Contains("another source", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImportFeaturesAsync_OverwriteUnrecordedExistingDefaultTable_EmitsWarning()
    {
        await using var schema = await CreateTemporarySchemaAsync("wfs_unrecorded");
        var inventory = WithFeatureTypes("demo:roads");
        var first = await ImportAsync(inventory, NamedPoint("first"), RequestInto(schema.Name));
        var table = TableOf(first, "demo:roads");
        await using (var connection = await fixture.GetConnectionAsync())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"DELETE FROM {ImportSourceScopes.QualifiedTable(schema.Name)} WHERE table_name = @table";
            command.Parameters.AddWithValue("table", table);
            await command.ExecuteNonQueryAsync();
        }

        var replaced = await ImportAsync(
            inventory,
            NamedPoint("second"),
            RequestInto(schema.Name) with { ServiceUrl = "https://other.example/services/wfs", OverwriteExisting = true });

        replaced.Success.Should().BeTrue(replaced.ErrorMessage);
        replaced.FeatureTypes.Single().Warnings.Should().Contain(
            warning => warning.Contains("no recorded source service", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImportFeaturesAsync_ServiceMovedToANewAddress_ContinuesItsTable()
    {
        await using var schema = await CreateTemporarySchemaAsync("wfs_moved");
        var inventory = WithFeatureTypes("demo:roads");
        var first = await ImportAsync(inventory, NamedPoint("first"), RequestInto(schema.Name));
        var moved = RequestInto(schema.Name) with
        {
            ServiceUrl = "https://new.example/services/wfs",
            MovedFromServiceUrl = DefaultServiceUrl,
            OverwriteExisting = true,
        };

        var planned = await ImportAsync(inventory, NamedPoint("second"), moved with { DryRun = true });
        var second = await ImportAsync(inventory, NamedPoint("second"), moved);
        var again = await ImportAsync(inventory, NamedPoint("third"), moved with { MovedFromServiceUrl = null });

        new[] { planned, second, again }.Should().AllSatisfy(
            result => TableOf(result, "demo:roads").Should().Be(TableOf(first, "demo:roads")));
        (await ReadCityRowsAsync(schema.Name, TableOf(first, "demo:roads"))).Should().ContainSingle().Which.Name.Should().Be("third");
    }

    [Theory]
    [InlineData("subscription-key=one", "subscription-key=two")]
    [InlineData("x-api-key=one&pass=one", "x-api-key=two&pass=two")]
    [InlineData("map=roads", "map=roads&acceptVersions=2.0.0&SessionId=two")]
    public async Task ImportFeaturesAsync_CredentialOrProtocolParameterChanged_RefreshesTheSameTable(string firstQuery, string secondQuery)
    {
        await using var schema = await CreateTemporarySchemaAsync("wfs_credentials");
        var inventory = WithFeatureTypes("demo:roads");
        var overwrite = RequestInto(schema.Name) with { OverwriteExisting = true };

        var first = await ImportAsync(inventory, NamedPoint("first"), overwrite with { ServiceUrl = $"{DefaultServiceUrl}?{firstQuery}" });
        var second = await ImportAsync(inventory, NamedPoint("second"), overwrite with { ServiceUrl = $"{DefaultServiceUrl}?{secondQuery}" });

        TableOf(second, "demo:roads").Should().Be(TableOf(first, "demo:roads"));
        (await ReadCityRowsAsync(schema.Name, TableOf(first, "demo:roads"))).Should().ContainSingle().Which.Name.Should().Be("second");
    }

    [Theory]
    [InlineData(DefaultServiceUrl)]
    [InlineData("https://new.example/services/wfs")]
    public async Task ImportFeaturesAsync_TypePrefixRenamed_ContinuesItsTable(string currentUrl)
    {
        await using var schema = await CreateTemporarySchemaAsync("wfs_renamed");
        var overwrite = RequestInto(schema.Name) with { OverwriteExisting = true };
        var first = await ImportAsync(WithFeatureTypes("old:roads"), NamedPoint("first"), overwrite);

        var continued = await ImportAsync(WithFeatureTypes("new:roads"), NamedPoint("second"),
            overwrite with { ServiceUrl = currentUrl, MovedFromServiceUrl = DefaultServiceUrl });

        TableOf(continued, "new:roads").Should().Be(TableOf(first, "old:roads"));
        (await ReadCityRowsAsync(schema.Name, TableOf(first, "old:roads"))).Should().ContainSingle().Which.Name.Should().Be("second");
    }

    [Theory]
    [InlineData("old:roads")]
    [InlineData("state:roads")]
    public async Task ImportFeaturesAsync_SeveralPublishedTypesShareTheName_DoesNotTakeTheEarlierTable(string otherType)
    {
        await using var schema = await CreateTemporarySchemaAsync("wfs_both");
        var overwrite = RequestInto(schema.Name) with { OverwriteExisting = true };
        var first = await ImportAsync(WithFeatureTypes("old:roads"), NamedPoint("first"), overwrite);

        var second = await ImportAsync(WithFeatureTypes(otherType, "new:roads"), NamedPoint("second"),
            overwrite with { MovedFromServiceUrl = DefaultServiceUrl, FeatureTypeNames = ["new:roads"] });

        TableOf(second, "new:roads").Should().NotBe(TableOf(first, "old:roads"));
        (await ReadCityRowsAsync(schema.Name, TableOf(first, "old:roads"))).Should().ContainSingle().Which.Name.Should().Be("first");
    }

    [Fact]
    public async Task ImportFeaturesAsync_IndexSlowerThanTheServingLimits_ImportsTheType()
    {
        await using var schema = await CreateTemporarySchemaAsync("wfs_slow_index");
        await using var slowIndex = await SlowIndexBuilds.InSchemaAsync(fixture, schema.Name);
        using var client = new HttpClient(NamedPoint("first"));
        var service = CreateService(
            client, WithFeatureTypes("demo:roads"), (schema.Name, new ServingTimeoutsConnectionProvider(fixture.ConnectionString)));

        var result = await service.ImportFeaturesAsync(RequestInto(schema.Name));

        result.Success.Should().BeTrue(result.ErrorMessage);
        result.FeaturesCopied.Should().Be(1);
    }

    [Fact]
    public async Task ImportFeaturesAsync_MoveNamedAfterASeparateImport_ContinuesTheEarlierTable()
    {
        await using var schema = await CreateTemporarySchemaAsync("wfs_late");
        var inventory = WithFeatureTypes("demo:roads");
        var overwrite = RequestInto(schema.Name) with { OverwriteExisting = true };
        var moved = overwrite with { ServiceUrl = "https://new.example/services/wfs" };
        var first = await ImportAsync(inventory, NamedPoint("first"), overwrite);
        var separate = await ImportAsync(inventory, NamedPoint("separate"), moved);

        var continued = await ImportAsync(inventory, NamedPoint("second"), moved with { MovedFromServiceUrl = overwrite.ServiceUrl });
        var again = await ImportAsync(inventory, NamedPoint("third"), moved);

        TableOf(separate, "demo:roads").Should().NotBe(TableOf(first, "demo:roads"));
        TableOf(continued, "demo:roads").Should().Be(TableOf(first, "demo:roads"));
        TableOf(again, "demo:roads").Should().Be(TableOf(first, "demo:roads"));
        continued.FeatureTypes.Single().Warnings.Should().Contain(warning => warning.Contains(TableOf(separate, "demo:roads"), StringComparison.Ordinal));
        (await ReadCityRowsAsync(schema.Name, TableOf(first, "demo:roads"))).Should().ContainSingle().Which.Name.Should().Be("third");
        (await ReadCityRowsAsync(schema.Name, TableOf(separate, "demo:roads"))).Should().ContainSingle().Which.Name.Should().Be("separate");
    }

    [Fact]
    public async Task ImportFeaturesAsync_MovedServiceGainsATypeAnotherServiceOwns_LeavesThatTableAlone()
    {
        await using var schema = await CreateTemporarySchemaAsync("wfs_unrelated");
        var overwrite = RequestInto(schema.Name) with { OverwriteExisting = true };
        await ImportAsync(WithFeatureTypes("demo:roads"), NamedPoint("roads"), overwrite);
        var unrelated = await ImportAsync(WithFeatureTypes("demo:parcels"), NamedPoint("unrelated"),
            overwrite with { ServiceUrl = "https://unrelated.example/wfs" });

        var moved = await ImportAsync(WithFeatureTypes("demo:roads", "demo:parcels"), NamedPoint("moved"),
            overwrite with { ServiceUrl = "https://new.example/services/wfs", MovedFromServiceUrl = overwrite.ServiceUrl });

        moved.Success.Should().BeTrue(moved.ErrorMessage);
        TableOf(moved, "demo:parcels").Should().NotBe(TableOf(unrelated, "demo:parcels"));
        moved.FeatureTypes.Single(type => type.SourceName == "demo:parcels").Warnings.Should().Contain(
            warning => warning.StartsWith("No table is recorded", StringComparison.Ordinal));
        (await ReadCityRowsAsync(schema.Name, TableOf(unrelated, "demo:parcels"))).Should().ContainSingle().Which.Name.Should().Be("unrelated");
    }

    [Fact]
    public async Task RequireNotTakenAsync_AnotherSourceFilledTheTableMeanwhile_Throws()
    {
        await using var schema = await CreateTemporarySchemaAsync("wfs_taken");
        var filled = await ImportAsync(WithFeatureTypes("demo:roads"), NamedPoint("first"), RequestInto(schema.Name));
        var table = TableOf(filled, "demo:roads");
        await using var connection = await fixture.GetConnectionAsync();
        var target = new WfsTargetTable(schema.Name, table, new ImportSourceScope(table, "demo:roads", "s=other|wfs"));

        var check = () => WfsTargetTables.RequireNotTakenAsync(connection, target, CancellationToken.None);

        await check.Should().ThrowAsync<WfsTargetTableTakenException>().WithMessage("*Run this import again.");
    }

    [Fact]
    public async Task ImportFeaturesAsync_OnlyCredentialParametersChange_KeepsTheSameTable()
    {
        await using var schema = await CreateTemporarySchemaAsync("wfs_token");
        var request = RequestInto(schema.Name) with { OverwriteExisting = true };
        var inventory = WithFeatureTypes("demo:roads");

        var first = await ImportAsync(inventory, NamedPoint("first"), request with { ServiceUrl = "https://example.com/wfs?map=a&token=one" });
        var second = await ImportAsync(inventory, NamedPoint("second"), request with { ServiceUrl = "https://example.com/wfs?TOKEN=two&MAP=a" });

        TableOf(second, "demo:roads").Should().Be(TableOf(first, "demo:roads"));
        second.FeatureTypes.Single().Warnings.Should().BeEmpty();
    }

    private static string TableOf(OgcWfsImportResult result, string featureType)
        => result.FeatureTypes.Single(type => type.SourceName == featureType).TargetTable!;

    private static FakeWfsHandler NamedPoint(string name) => new(BuildPointFeatureCollection((name, 1, -157, 21)));

    [Fact]
    public async Task ImportFeaturesAsync_ServerStoppedBetweenPages_RerunCopiesEveryFeature()
    {
        await using var schema = await CreateTemporarySchemaAsync("wfs_stop");
        var secondPage = BuildPointFeatureCollection(("Lanai", 2, -156.92, 20.83));
        var firstPage = BuildPointFeatureCollection(("Maui", 1, -156.33, 20.80))
            .Replace("\"numberMatched\":1", "\"numberMatched\":2", StringComparison.Ordinal);

        var stopped = await ImportAsync(BuildPointInventory(),
            new StoppedAfterFirstPageHandler(firstPage, async () =>
            {
                await TerminateImportSessionAsync(schema.Name);
                return secondPage;
            }), RequestInto(schema.Name));
        stopped.Success.Should().BeFalse();
        stopped.FeatureTypes.Should().ContainSingle().Which.Warnings.Should().Contain("PostGIS write failed for this feature type.");

        var rerun = await ImportAsync(BuildPointInventory(), new SequencedWfsHandler(firstPage, secondPage), RequestInto(schema.Name));

        rerun.Success.Should().BeTrue(rerun.ErrorMessage);
        rerun.FeaturesCopied.Should().Be(2);
        (await ReadCityRowsAsync(schema.Name, "wfs_cities")).Select(row => row.Name).Should().Equal("Maui", "Lanai");
        (await FindTablesLikeAsync(schema.Name, "__honua_wfs_stage_%")).Should().BeEmpty();
    }

    [Fact]
    public async Task ImportFeaturesAsync_PlainNameEqualsAGeneratedName_EachTypeKeepsItsOwnTable()
    {
        var colliding = await DryRunTablesAsync("north:roads", "south:roads");
        var lookalike = "other:" + colliding["north:roads"]["wfs_".Length..];

        var tables = await DryRunTablesAsync("north:roads", "south:roads", lookalike);

        tables.Values.Should().OnlyHaveUniqueItems();
        tables["north:roads"].Should().Be(colliding["north:roads"]);

        async Task<Dictionary<string, string>> DryRunTablesAsync(params string[] names)
        {
            var result = await ImportAsync(WithFeatureTypes(names), new NamedFeatureHandler(),
                RequestInto("honua_data") with { DryRun = true, ApplyMode = false });
            return result.FeatureTypes.ToDictionary(type => type.SourceName, type => type.TargetTable!);
        }
    }

    [Fact]
    public async Task ImportFeaturesAsync_SkippedRerun_DropsALeftoverStagingTable()
    {
        await using var schema = await CreateTemporarySchemaAsync("wfs_leftover");
        var payload = BuildPointFeatureCollection(("Maui", 1, -156.33, 20.80));
        await ImportAsync(BuildPointInventory(), new FakeWfsHandler(payload), RequestInto(schema.Name));
        await using (var connection = await fixture.GetConnectionAsync())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = $"CREATE TABLE {QuoteIdentifier(schema.Name)}.\"__honua_wfs_stage_wfs_cities\" (partial text); "
                + ImportTableOwnership.MarkSql(schema.Name, "__honua_wfs_stage_wfs_cities");
            await command.ExecuteNonQueryAsync();
        }

        var skipped = await ImportAsync(BuildPointInventory(), new FakeWfsHandler(payload), RequestInto(schema.Name));

        skipped.Success.Should().BeTrue(skipped.ErrorMessage);
        skipped.FeaturesCopied.Should().Be(0);
        (await FindTablesLikeAsync(schema.Name, "__honua_wfs_stage_%")).Should().BeEmpty();
        (await ReadCityRowsAsync(schema.Name, "wfs_cities")).Should().ContainSingle();
    }

    [Fact]
    public async Task ImportFeaturesAsync_SourceFailsAfterConnectionLoss_ReportsTheSourceFailure()
    {
        await using var schema = await CreateTemporarySchemaAsync("wfs_lost");
        var source = new StoppedAfterFirstPageHandler(BuildPointFeatureCollection(("Maui", 1, -156.33, 20.80))
            .Replace("\"numberMatched\":1", "\"numberMatched\":2", StringComparison.Ordinal), async () =>
            {
                await TerminateImportSessionAsync(schema.Name);
                throw new HttpRequestException("source went away");
            });

        var result = await ImportAsync(BuildPointInventory(), source, RequestInto(schema.Name));

        result.FeatureTypes.Should().ContainSingle().Which.Warnings.Should().NotContain("PostGIS write failed for this feature type.")
            .And.Contain(warning => warning.Contains("WFS", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImportFeaturesAsync_ResponseDeclaresUnknownCrs_ImportsNothing()
    {
        await using var schema = await CreateTemporarySchemaAsync("wfs_unknown_crs");
        var payload = SinglePoint("[1,2]", """
            "crs":{"type":"name","properties":{"name":"LOCAL:102003"}},
            """);

        var result = await ImportAsync(BuildPointInventory(), new FakeWfsHandler(payload), RequestInto(schema.Name));

        var featureType = result.FeatureTypes.Should().ContainSingle().Subject;
        featureType.Classification.Should().Be(MigrationFidelityAutomationStatuses.ManualReview);
        featureType.Warnings.Should().Contain(warning => warning.Contains("coordinate reference system", StringComparison.Ordinal));
        (await TableExistsAsync(schema.Name, "wfs_cities")).Should().BeFalse();
    }

    private async Task<OgcWfsImportResult> ImportAsync(
        MigrationSourceInventoryArtifact inventory, HttpMessageHandler source, OgcWfsImportRequest request)
    {
        using var client = new HttpClient(source);
        return await CreateService(client, inventory, request.TargetSchema).ImportFeaturesAsync(request);
    }

    private static OgcWfsImportRequest RequestInto(string schema) => new()
    {
        ServiceUrl = DefaultServiceUrl,
        TargetSchema = schema,
        ApplyMode = true,
        AllowUnsafeLocalUrls = true
    };

    private static MigrationSourceInventoryArtifact WithFeatureTypes(params string[] names)
    {
        var inventory = BuildPointInventory();
        return inventory with
        {
            Resources = [.. names.Select(name => inventory.Resources[0] with { Id = $"feature-type:{name}", Name = name })]
        };
    }

    private static MigrationSourceInventoryArtifact WithSourceSrid(int srid)
    {
        var inventory = BuildPointInventory();
        var resource = inventory.Resources[0];
        return inventory with
        {
            Resources = [resource with { SpatialReferences = [resource.SpatialReferences[0] with { Srid = srid, SourceValue = $"EPSG:{srid}" }] }]
        };
    }

    private static string SinglePoint(string coordinates, string crsMember = "")
        => $$$"""{"type":"FeatureCollection",{{{crsMember}}}"numberMatched":1,"features":[{"type":"Feature","properties":{"name":"point","population":1},"geometry":{"type":"Point","coordinates":{{{coordinates}}}}}]}""";

    private async Task AssertPointIsAtHonoluluMeridianAsync(string schema, int expectedSrid)
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT ST_SRID(geom), ST_X(ST_Transform(geom, 4326)), ST_Y(ST_Transform(geom, 4326))
            FROM {QuoteIdentifier(schema)}.wfs_cities
            """;
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        reader.GetInt32(0).Should().Be(expectedSrid);
        reader.GetDouble(1).Should().BeApproximately(-157, 1e-6);
        reader.GetDouble(2).Should().BeApproximately(21, 1e-6);
    }

    // Ends the import's database session from outside, so none of its own cleanup can run.
    private async Task TerminateImportSessionAsync(string schema)
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT count(pg_terminate_backend(pid, 5000)) FROM pg_stat_activity
            WHERE pid <> pg_backend_pid() AND query LIKE 'INSERT INTO "' || @schema || '"%'
            """;
        command.Parameters.AddWithValue("schema", schema);
        (await command.ExecuteScalarAsync()).Should().Be(1L);
    }

    private async Task<TemporarySchema> CreateTemporarySchemaAsync(string prefix)
        => new(await fixture.CreateIsolatedSchemaAsync(prefix), name => fixture.DropSchemaAsync(name));

    private sealed record TemporarySchema(string Name, Func<string, Task> Drop) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await Drop(Name);
    }

    private sealed class NamedFeatureHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var typeName = HttpUtility.ParseQueryString(request.RequestUri!.Query)["typeNames"]!;
            return Task.FromResult<HttpResponseMessage>(GeoJsonResponse(BuildPointFeatureCollection((typeName, 1, -157, 21))));
        }
    }

    private sealed class StoppedAfterFirstPageHandler(string firstPage, Func<Task<string>> stopServer) : HttpMessageHandler
    {
        private bool _firstPageSent;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_firstPageSent)
            {
                return GeoJsonResponse(await stopServer());
            }

            _firstPageSent = true;
            return GeoJsonResponse(firstPage);
        }
    }

    private static Honua.TestKit.CallerOwnedHttpResponseMessage GeoJsonResponse(string payload)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/geo+json")
        };
}
