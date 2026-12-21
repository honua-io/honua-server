// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Migration;
using Honua.TestKit;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

[Collection("Database")]
public sealed partial class GeoservicesImportReplacementTests(PostgresFixture fixture)
{
    private const string TableName = "geoservices_replace_target";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportLayerAsync_DependentViewOrForeignKey_RefusesAndPreservesOriginal(bool foreignKey)
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("ImportDependencies");
        try
        {
            await SeedPriorTargetAsync(schema);
            await using var connection = await fixture.DataSource.OpenConnectionAsync();
            var dependencySql = foreignKey
                ? $"CREATE TABLE \"{schema}\".dependent (target_id bigint REFERENCES \"{schema}\".\"{TableName}\"(objectid)); INSERT INTO \"{schema}\".dependent VALUES (1)"
                : $"CREATE MATERIALIZED VIEW \"{schema}\".dependent AS SELECT code FROM \"{schema}\".\"{TableName}\"";
            await using (var create = new NpgsqlCommand(dependencySql, connection))
            {
                await create.ExecuteNonQueryAsync();
            }
            var service = CreateService(new ReplacementFeatureServerHandler(["CCC"]), targetSchema: schema);

            var result = await service.ImportLayerAsync(BuildRequest(schema, overwrite: true));

            result.Success.Should().BeFalse();
            result.ErrorCode.Should().Be("IMPORT_TARGET_HAS_DEPENDENCIES");
            result.ErrorMessage.Should().Contain("Existing data and dependencies were retained").And.NotContain("DROP TABLE").And.NotContain("CASCADE");
            (await ReadCodesAsync(schema)).Should().Equal("AAA", "BBB");
            await using var verify = new NpgsqlCommand(foreignKey
                ? $"SELECT count(*) FROM pg_constraint WHERE conrelid = '\"{schema}\".dependent'::regclass AND contype = 'f'"
                : $"SELECT count(*) FROM \"{schema}\".dependent", connection);
            (await verify.ExecuteScalarAsync()).Should().Be(foreignKey ? 1L : 2L);
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_UnownedExistingTarget_RefusesWithoutChangingRows()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync("UnownedImport");
        try
        {
            await SeedPriorTargetAsync(schema);
            await using (var connection = await fixture.DataSource.OpenConnectionAsync())
            await using (var command = new NpgsqlCommand($"COMMENT ON TABLE \"{schema}\".\"{TableName}\" IS NULL", connection))
            {
                await command.ExecuteNonQueryAsync();
            }
            var service = CreateService(new ReplacementFeatureServerHandler(["CCC"]), targetSchema: schema);
            var result = await service.ImportLayerAsync(BuildRequest(schema, overwrite: true));
            result.Success.Should().BeFalse();
            result.ErrorCode.Should().Be(ImportTableOwnershipException.Code);
            result.ErrorMessage.Should().Contain("IMPORT_TARGET_NOT_OWNED").And.Contain(TableName);
            (await ReadCodesAsync(schema)).Should().Equal("AAA", "BBB");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_ReplacingExistingTargetWhenARecordFailsToLoad_RetainsPriorTargetAndFails()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("ImportReplacementRefused");
        try
        {
            await SeedPriorTargetAsync(schemaName);
            var service = CreateService(new ReplacementFeatureServerHandler(["CCC", "TOOLONG"]), targetSchema: schemaName);

            var result = await service.ImportLayerAsync(BuildRequest(schemaName, overwrite: true));

            (await ReadCodesAsync(schemaName)).Should().Equal(
                ["AAA", "BBB"],
                "a replacement that lost a source record must leave the complete prior target untouched");

            result.Success.Should().BeFalse();
            result.NeedsReview.Should().BeFalse("nothing was published or committed, so there is nothing to review");
            result.FeatureCount.Should().Be(0, "the loaded record was rolled back with the refused replacement");
            result.FailedFeatures.Should().Be(1);
            result.ErrorMessage.Should().Contain("Replacement refused").And.Contain("1 of 2").And.Contain("retained");
            // The job keeps why the row was rejected (redacted to category + SQLSTATE).
            result.Warnings.Should().Contain(warning =>
                warning.Contains("first rejection: value rejected by the target database (SQLSTATE 22001)", StringComparison.Ordinal));
            result.Warnings.Should().NotContain(warning => warning.Contains("TOOLONG", StringComparison.Ordinal));
            result.FidelityVerdict.Should().Be(MigrationFidelityVerdicts.Incomplete);

            var difference = result.FidelityDifferences.Should().ContainSingle(d =>
                d.Code == MigrationFidelityDifferenceCodes.RecordsLost).Subject;
            difference.Code.Should().Be(MigrationFidelityDifferenceCodes.RecordsLost);
            difference.Severity.Should().Be(MigrationFidelityDifferenceSeverities.Blocking);
            difference.Actual.Should().Be("1 dropped source records");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_ReplacingExistingTargetWhenEveryRecordLoads_ReplacesPriorTarget()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("ImportReplacementCommitted");
        try
        {
            await SeedPriorTargetAsync(schemaName);
            var service = CreateService(new ReplacementFeatureServerHandler(["CCC", "DDD"]), targetSchema: schemaName);

            var result = await service.ImportLayerAsync(BuildRequest(schemaName, overwrite: true));

            result.Success.Should().BeTrue(result.ErrorMessage);
            result.FeatureCount.Should().Be(2);
            result.FailedFeatures.Should().Be(0);
            (await ReadCodesAsync(schemaName)).Should().Equal("CCC", "DDD");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_FirstImportWhenARecordFailsToLoad_KeepsLoadedRecordsAndRoutesToReview()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("ImportReplacementFirst");
        try
        {
            var service = CreateService(new ReplacementFeatureServerHandler(["CCC", "TOOLONG"]), targetSchema: schemaName);

            var result = await service.ImportLayerAsync(BuildRequest(schemaName, overwrite: true));

            (await ReadCodesAsync(schemaName)).Should().Equal("CCC");
            result.Success.Should().BeFalse();
            result.NeedsReview.Should().BeTrue();
            result.FeatureCount.Should().Be(1);
            result.FailedFeatures.Should().Be(1);
            result.FidelityVerdict.Should().Be(MigrationFidelityVerdicts.Incomplete);
            result.FidelityDifferences.Should().Contain(d => d.Code == MigrationFidelityDifferenceCodes.RecordsLost);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_ReplacingExistingTargetWhenCancelledMidTransfer_RetainsPriorTargetAndSurfacesCancellation()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("ImportReplacementCancelled");
        try
        {
            await SeedPriorTargetAsync(schemaName);
            using var cancellation = new CancellationTokenSource();
            var handler = new ReplacementFeatureServerHandler(["EEE", "FFF"])
            {
                SupportsPagination = false,
                OnObjectIdWindow = objectId =>
                {
                    if (objectId == 2)
                    {
                        cancellation.Cancel();
                    }
                }
            };
            var service = CreateService(handler, targetSchema: schemaName);

            var act = () => service.ImportLayerAsync(
                BuildRequest(schemaName, overwrite: true) with { BatchSize = 1 },
                progress: null,
                cancellation.Token);

            await act.Should().ThrowAsync<OperationCanceledException>();
            handler.ObjectIdWindowsServed.Should().Contain(1, "the first window must have loaded before cancellation");
            (await ReadCodesAsync(schemaName)).Should().Equal("AAA", "BBB");
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private static GeoservicesImportRequest BuildRequest(string schemaName, bool overwrite) => new()
    {
        ServiceUrl = "https://example.com/arcgis/rest/services/Replacement/FeatureServer",
        LayerId = 0,
        TableName = TableName,
        TargetSchema = schemaName,
        TargetSrid = 4326,
        BatchSize = 10,
        RequestTimeoutSeconds = 5,
        MaxRetries = 0,
        OverwriteExisting = overwrite,
        AutoPublish = false,
        ImportAttachments = false
    };

    private GeoservicesImportService CreateService(HttpMessageHandler handler, string? targetSchema = null)
    {
        var restClient = new GeoServicesRestClient(
            new HttpClient(handler),
            NullLogger<GeoServicesRestClient>.Instance,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        return new GeoservicesImportService(
            restClient,
            new FixtureConnectionProvider(fixture),
            new Mock<ICrsRegistry>(MockBehavior.Loose).Object,
            new GeoServicesConstructCapabilityRegistry(GeoServicesConstructCapabilityRegistry.BuiltInDescriptors),
            NullLogger<GeoservicesImportService>.Instance,
            new GeoservicesLayerPublicationService(NullLogger<GeoservicesLayerPublicationService>.Instance),
            schemaConfiguration: ImportTestSchemaConfiguration.WithOperational(targetSchema));
    }

    private async Task SeedPriorTargetAsync(string schemaName)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"""
            CREATE TABLE "{schemaName}"."{TableName}" (
                objectid BIGSERIAL PRIMARY KEY,
                code VARCHAR(3),
                geom geometry(Point, 4326));
            COMMENT ON TABLE "{schemaName}"."{TableName}" IS 'honua:import-owned:v1';
            INSERT INTO "{schemaName}"."{TableName}" (code, geom) VALUES
                ('AAA', ST_SetSRID(ST_MakePoint(-157.0, 21.0), 4326)),
                ('BBB', ST_SetSRID(ST_MakePoint(-157.5, 21.5), 4326));
            """,
            connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string[]> ReadCodesAsync(string schemaName)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"""SELECT code FROM "{schemaName}"."{TableName}" ORDER BY code""",
            connection);
        await using var reader = await command.ExecuteReaderAsync();
        var codes = new List<string>();
        while (await reader.ReadAsync())
        {
            codes.Add(reader.GetString(0));
        }

        return codes.ToArray();
    }

    private sealed class ReplacementFeatureServerHandler(string[] codes) : HttpMessageHandler
    {
        public bool SupportsPagination { get; init; } = true;

        public Action<long>? OnObjectIdWindow { get; init; }

        public List<long> ObjectIdWindowsServed { get; } = [];

        public long[]? SourceObjectIds { get; init; }

        private long[] ObjectIds => SourceObjectIds ?? Enumerable.Range(1, codes.Length).Select(static id => (long)id).ToArray();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var pathAndQuery = request.RequestUri?.PathAndQuery ?? string.Empty;
            var returnsObjectId = RequestsObjectIdField(pathAndQuery);

            string payload;
            if (pathAndQuery.EndsWith("/FeatureServer/0?f=json", StringComparison.Ordinal))
            {
                payload = $$"""
                    {
                      "id": 0,
                      "name": "Replacement Layer",
                      "geometryType": "esriGeometryPoint",
                      "maxRecordCount": 10,
                      "hasAttachments": false,
                      "advancedQueryCapabilities": { "supportsPagination": {{(SupportsPagination ? "true" : "false")}} },
                      "extent": { "xmin": -158, "ymin": 21, "xmax": -157, "ymax": 22, "spatialReference": { "wkid": 4326 } },
                      "fields": [
                        { "name": "OBJECTID", "type": "esriFieldTypeOID", "nullable": false },
                        { "name": "code", "type": "esriFieldTypeString", "length": 3, "nullable": true }
                      ]
                    }
                    """;
            }
            else if (pathAndQuery.Contains("returnIdsOnly=true", StringComparison.Ordinal))
            {
                var ids = string.Join(",", ObjectIds);
                payload = $$"""{ "objectIdFieldName": "OBJECTID", "objectIds": [{{ids}}] }""";
            }
            else if (TryReadObjectIdWindow(pathAndQuery, out var objectId))
            {
                ObjectIdWindowsServed.Add(objectId);
                OnObjectIdWindow?.Invoke(objectId);
                payload = FeaturePage([objectId], returnsObjectId);
            }
            else if (pathAndQuery.Contains("resultOffset=0", StringComparison.Ordinal))
            {
                payload = FeaturePage(ObjectIds, returnsObjectId);
            }
            else if (pathAndQuery.Contains("resultOffset=", StringComparison.Ordinal))
            {
                payload = FeaturePage([], returnsObjectId);
            }
            else
            {
                throw new InvalidOperationException($"Unexpected ArcGIS request path: {pathAndQuery}");
            }

            // Ownership of the HttpResponseMessage transfers to the HttpClient pipeline that invokes
            // this handler; it is disposed by the caller, not here (cs/local-not-disposed false positive).
            return Task.FromResult<HttpResponseMessage>(
                new CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                });
        }

        private string FeaturePage(long[] objectIds, bool returnsObjectId)
        {
            var features = objectIds.Select(id => $$"""
                {
                  "attributes": { {{(returnsObjectId ? $"\"OBJECTID\": {id}, " : string.Empty)}}"code": "{{codes[Array.IndexOf(ObjectIds, id)]}}" },
                  "geometry": { "x": -157.{{Array.IndexOf(ObjectIds, id) + 1}}, "y": 21.{{Array.IndexOf(ObjectIds, id) + 1}} }
                }
                """);
            return $$"""
                {
                  "features": [{{string.Join(",", features)}}],
                  "exceededTransferLimit": false,
                  "spatialReference": { "wkid": 4326 }
                }
                """;
        }

        private static bool RequestsObjectIdField(string pathAndQuery)
        {
            const string marker = "outFields=";
            var start = pathAndQuery.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0)
            {
                return true;
            }

            start += marker.Length;
            var end = pathAndQuery.IndexOf('&', start);
            var fields = Uri.UnescapeDataString(end < 0 ? pathAndQuery[start..] : pathAndQuery[start..end]).Split(',');
            return fields.Any(static field => field is "*" or "OBJECTID");
        }

        private static bool TryReadObjectIdWindow(string pathAndQuery, out long objectId)
        {
            objectId = 0;
            const string marker = "objectIds=";
            var start = pathAndQuery.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0)
            {
                return false;
            }

            start += marker.Length;
            var end = pathAndQuery.IndexOf('&', start);
            var value = Uri.UnescapeDataString(end < 0 ? pathAndQuery[start..] : pathAndQuery[start..end]);
            return long.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out objectId);
        }
    }

    private sealed class FixtureConnectionProvider(PostgresFixture postgresFixture) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString()
            => new NpgsqlConnectionStringBuilder(postgresFixture.ConnectionString)
            {
                SearchPath = "honua,public"
            }.ConnectionString;

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
            => await postgresFixture.DataSource.OpenConnectionAsync(cancellationToken);

        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var connection = await OpenConnectionAsync(cancellationToken);
            try
            {
                var transaction = await connection.BeginTransactionAsync(isolationLevel, cancellationToken);
                return (connection, transaction);
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(
            Func<Task<T>> operation,
            CancellationToken cancellationToken = default)
            => operation();

        public Task ExecuteWithDeadlockRetryAsync(
            Func<Task> operation,
            CancellationToken cancellationToken = default)
            => operation();
    }
}
