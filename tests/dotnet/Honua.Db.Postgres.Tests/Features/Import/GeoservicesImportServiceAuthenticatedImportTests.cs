// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Honua.Db.Postgres.Tests.Features.Import;

[Collection("Database")]
public sealed class GeoservicesImportServiceAuthenticatedImportTests(PostgresFixture fixture)
{
    [Fact]
    public async Task ImportLayerAsync_WithTokenCredential_PagesPrivateLayerIntoPostgisWithoutPersistingSecrets()
    {
        const string accessToken = "private-import-token";
        const string secretReference = "env:HONUA_PRIVATE_ARCGIS_TOKEN";
        const string tableName = "private_geoservices_import";
        var schemaName = await fixture.CreateIsolatedSchemaAsync(nameof(GeoservicesImportServiceAuthenticatedImportTests));
        var handler = new PrivateFeatureServerHandler(accessToken);
        var service = CreateService(handler, targetSchema: schemaName);

        try
        {
            var result = await service.ImportLayerAsync(new GeoservicesImportRequest
            {
                ServiceUrl = "https://example.com/arcgis/rest/services/Private/FeatureServer",
                LayerId = 0,
                TableName = tableName,
                TargetSchema = schemaName,
                TargetSrid = 4326,
                BatchSize = 1,
                RequestTimeoutSeconds = 5,
                MaxRetries = 0,
                AutoPublish = false,
                Credentials = new GeoservicesCredentialDescriptor
                {
                    Mode = GeoservicesAuthenticationModes.Token,
                    AccessToken = accessToken,
                    AccessTokenSecretReference = secretReference,
                    ResolvedSecretOrigins = [new Uri("https://example.com")]
                }
            });

            result.Success.Should().BeTrue(result.ErrorMessage);
            result.FeatureCount.Should().Be(2);
            result.SourceServiceUrl.Should().NotContain(accessToken);
            result.SourceServiceUrl.Should().NotContain(secretReference);
            handler.SanitizedPaths.Should().Equal(
                "/arcgis/rest/services/Private/FeatureServer/0?f=json",
                "/arcgis/rest/services/Private/FeatureServer/0/query?where=1%3D1&f=json&returnCountOnly=true",
                "/arcgis/rest/services/Private/FeatureServer/0/query?where=1%3D1&f=json&outFields=%2A&returnGeometry=true&returnZ=true&returnM=true&resultOffset=0&resultRecordCount=1&outSR=4326",
                "/arcgis/rest/services/Private/FeatureServer/0/query?where=1%3D1&f=json&outFields=%2A&returnGeometry=true&returnZ=true&returnM=true&resultOffset=1&resultRecordCount=1&outSR=4326",
                "/arcgis/rest/services/Private/FeatureServer/0/query?where=1%3D1&f=json&outFields=%2A&returnGeometry=true&returnZ=true&returnM=true&resultOffset=2&resultRecordCount=1&outSR=4326",
                // The source is re-counted after the last page to detect changes during the transfer.
                "/arcgis/rest/services/Private/FeatureServer/0/query?where=1%3D1&f=json&returnCountOnly=true");
            handler.SanitizedPaths.Should().NotContain(path => path.Contains(accessToken, StringComparison.Ordinal));

            var rows = await ReadImportedRowsAsync(schemaName, tableName);
            rows.Should().Equal(
                new ImportedRow("Alpha", 7, -157.1, 21.3),
                new ImportedRow("Beta", 11, -157.2, 21.4));
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    [Fact]
    public async Task ImportLayerAsync_WhenPagingRequestReturns401_ReturnsCredentialDeniedFailureWithoutLeakingSecret()
    {
        const string accessToken = "expired-import-token";
        const string secretReference = "env:HONUA_PRIVATE_ARCGIS_TOKEN";
        const string tableName = "expired_token_geoservices_import";
        var schemaName = await fixture.CreateIsolatedSchemaAsync(
            nameof(GeoservicesImportServiceAuthenticatedImportTests) + "_Expired");
        var handler = new ExpiredTokenFeatureServerHandler(accessToken);
        var service = CreateService(handler, targetSchema: schemaName);

        try
        {
            var result = await service.ImportLayerAsync(new GeoservicesImportRequest
            {
                ServiceUrl = "https://example.com/arcgis/rest/services/Private/FeatureServer",
                LayerId = 0,
                TableName = tableName,
                TargetSchema = schemaName,
                TargetSrid = 4326,
                BatchSize = 1,
                RequestTimeoutSeconds = 5,
                MaxRetries = 0,
                AutoPublish = false,
                Credentials = new GeoservicesCredentialDescriptor
                {
                    Mode = GeoservicesAuthenticationModes.Token,
                    AccessToken = accessToken,
                    AccessTokenSecretReference = secretReference,
                    ResolvedSecretOrigins = [new Uri("https://example.com")]
                }
            });

            result.Success.Should().BeFalse();
            result.ErrorMessage.Should().NotBeNullOrEmpty();
            result.ErrorMessage.Should().Contain(ImportCompatibilityCodes.GeoServicesAccessDenied);
            result.ErrorMessage.Should().NotContain(accessToken);
            result.ErrorMessage.Should().NotContain(secretReference);
            result.SourceServiceUrl.Should().NotContain(accessToken);
            result.SourceServiceUrl.Should().NotContain(secretReference);
            handler.SanitizedPaths.Should().NotContain(path => path.Contains(accessToken, StringComparison.Ordinal));
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private GeoservicesImportService CreateService(HttpMessageHandler handler, string? targetSchema = null)
    {
        var restClient = new GeoServicesRestClient(
            new HttpClient(handler),
            NullLogger<GeoServicesRestClient>.Instance,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

        var crsRegistry = new Mock<ICrsRegistry>(MockBehavior.Strict);
        crsRegistry.Setup(registry => registry.ResolveBySridAsync(4326, It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<CrsDefinition?>(new CrsDefinition(
                "http://www.opengis.net/def/crs/EPSG/0/4326",
                4326,
                AxisOrder.EastNorth,
                true)));

        return new GeoservicesImportService(
            restClient,
            new FixtureConnectionProvider(fixture),
            crsRegistry.Object,
            new GeoServicesConstructCapabilityRegistry(GeoServicesConstructCapabilityRegistry.BuiltInDescriptors),
            NullLogger<GeoservicesImportService>.Instance,
            new GeoservicesLayerPublicationService(NullLogger<GeoservicesLayerPublicationService>.Instance),
            schemaConfiguration: ImportTestSchemaConfiguration.WithOperational(targetSchema));
    }

    private async Task<ImportedRow[]> ReadImportedRowsAsync(string schemaName, string tableName)
    {
        var rows = new List<ImportedRow>();
        await using var connection = await fixture.GetConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT name, value, ST_X(geom), ST_Y(geom)
            FROM {QuoteIdentifier(schemaName)}.{QuoteIdentifier(tableName)}
            ORDER BY value;
            """;

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new ImportedRow(
                reader.GetString(0),
                reader.GetInt32(1),
                reader.GetDouble(2),
                reader.GetDouble(3)));
        }

        return rows.ToArray();
    }

    private static string QuoteIdentifier(string identifier) => $"\"{identifier.Replace("\"", "\"\"")}\"";

    private sealed record ImportedRow(string Name, int Value, double X, double Y);

    private sealed class PrivateFeatureServerHandler(string expectedToken) : HttpMessageHandler
    {
        private readonly string _expectedAuthorization = $"Bearer {expectedToken}";

        public List<string> SanitizedPaths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var pathAndQuery = request.RequestUri?.PathAndQuery ?? string.Empty;
            request.Headers.TryGetValues("X-Esri-Authorization", out var values).Should().BeTrue();
            values!.Single().Should().Be(_expectedAuthorization);
            pathAndQuery.Should().NotContain(_expectedAuthorization);
            request.Headers.Authorization.Should().BeNull();

            var sanitizedPath = pathAndQuery;
            SanitizedPaths.Add(sanitizedPath);

            var payload = sanitizedPath switch
            {
                "/arcgis/rest/services/Private/FeatureServer/0?f=json" => """
                    {
                      "id": 0,
                      "name": "Private Parcels",
                      "geometryType": "esriGeometryPoint",
                      "maxRecordCount": 1,
                      "fields": [
                        { "name": "OBJECTID", "type": "esriFieldTypeOID", "nullable": false },
                        { "name": "Name", "type": "esriFieldTypeString", "nullable": true },
                        { "name": "Value", "type": "esriFieldTypeInteger", "nullable": true }
                      ]
                    }
                    """,
                "/arcgis/rest/services/Private/FeatureServer/0/query?where=1%3D1&f=json&returnCountOnly=true" => """{"count":2}""",
                "/arcgis/rest/services/Private/FeatureServer/0/query?where=1%3D1&f=json&outFields=%2A&returnGeometry=true&returnZ=true&returnM=true&resultOffset=0&resultRecordCount=1&outSR=4326" => """
                    {
                      "features": [
                        {
                          "attributes": { "OBJECTID": 1, "Name": "Alpha", "Value": 7 },
                          "geometry": { "x": -157.1, "y": 21.3 }
                        }
                      ],
                      "exceededTransferLimit": true,
                      "spatialReference": { "wkid": 4326 }
                    }
                    """,
                "/arcgis/rest/services/Private/FeatureServer/0/query?where=1%3D1&f=json&outFields=%2A&returnGeometry=true&returnZ=true&returnM=true&resultOffset=1&resultRecordCount=1&outSR=4326" => """
                    {
                      "features": [
                        {
                          "attributes": { "OBJECTID": 2, "Name": "Beta", "Value": 11 },
                          "geometry": { "x": -157.2, "y": 21.4 }
                        }
                      ],
                      "exceededTransferLimit": false,
                      "spatialReference": { "wkid": 4326 }
                    }
                    """,
                "/arcgis/rest/services/Private/FeatureServer/0/query?where=1%3D1&f=json&outFields=%2A&returnGeometry=true&returnZ=true&returnM=true&resultOffset=2&resultRecordCount=1&outSR=4326" => """
                    {
                      "features": [],
                      "exceededTransferLimit": false,
                      "spatialReference": { "wkid": 4326 }
                    }
                    """,
                _ => throw new InvalidOperationException($"Unexpected ArcGIS request path: {sanitizedPath}")
            };

            // Ownership of the HttpResponseMessage transfers to the HttpClient pipeline that invokes
            // this handler; it is disposed by the caller, not here (cs/local-not-disposed false positive).
            return Task.FromResult<System.Net.Http.HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class ExpiredTokenFeatureServerHandler(string expectedToken) : HttpMessageHandler
    {
        private readonly string _expectedAuthorization = $"Bearer {expectedToken}";

        public List<string> SanitizedPaths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var pathAndQuery = request.RequestUri?.PathAndQuery ?? string.Empty;
            request.Headers.TryGetValues("X-Esri-Authorization", out var values).Should().BeTrue();
            values!.Single().Should().Be(_expectedAuthorization);
            pathAndQuery.Should().NotContain(_expectedAuthorization);
            request.Headers.Authorization.Should().BeNull();

            var sanitizedPath = pathAndQuery;
            SanitizedPaths.Add(sanitizedPath);

            // Metadata + count succeed; the first paged query rejects the token with 401.
            // Ownership of the HttpResponseMessage instances returned below transfers to the HttpClient
            // pipeline that invokes this handler; they are disposed by the caller, not here
            // (cs/local-not-disposed false positive).
            return sanitizedPath switch
            {
                "/arcgis/rest/services/Private/FeatureServer/0?f=json" => Task.FromResult<System.Net.Http.HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """
                        {
                          "id": 0,
                          "name": "Private Parcels",
                          "geometryType": "esriGeometryPoint",
                          "maxRecordCount": 1,
                          "fields": [
                            { "name": "OBJECTID", "type": "esriFieldTypeOID", "nullable": false },
                            { "name": "Name", "type": "esriFieldTypeString", "nullable": true },
                            { "name": "Value", "type": "esriFieldTypeInteger", "nullable": true }
                          ]
                        }
                        """,
                        Encoding.UTF8,
                        "application/json")
                }),
                "/arcgis/rest/services/Private/FeatureServer/0/query?where=1%3D1&f=json&returnCountOnly=true" => Task.FromResult<System.Net.Http.HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"count":2}""", Encoding.UTF8, "application/json")
                }),
                _ => Task.FromResult<System.Net.Http.HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("Unauthorized", Encoding.UTF8, "text/plain")
                })
            };
        }
    }

    private sealed class FixtureConnectionProvider(PostgresFixture postgresFixture) : IAdoNetDatabaseConnectionProvider
    {
        public string GetConnectionString() => postgresFixture.ConnectionString;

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
