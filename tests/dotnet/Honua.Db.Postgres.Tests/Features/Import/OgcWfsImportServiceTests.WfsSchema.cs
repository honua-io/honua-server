// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.Migration;
using Honua.TestKit;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class OgcWfsImportServiceTests
{
    [Fact]
    public async Task ImportFeaturesAsync_WfsAttributeMatchingFeatureTypeName_RetainsColumnAndValue()
    {
        var schemaName = await fixture.CreateIsolatedSchemaAsync("wfs_same_attr");
        try
        {
            using var httpClient = new HttpClient(new ElevationWfsFullHandler());
            var service = CreateRealScannerService(httpClient, schemaName);

            var result = await service.ImportFeaturesAsync(new OgcWfsImportRequest
            {
                ServiceUrl = DefaultServiceUrl,
                TargetSchema = schemaName,
                ApplyMode = true,
                AllowUnsafeLocalUrls = true
            });

            result.Success.Should().BeTrue();
            var targetTable = result.FeatureTypes.Should().ContainSingle().Subject.TargetTable!;
            var columns = await ReadColumnTypesAsync(schemaName, targetTable);
            columns.Should().ContainKey("elevation").WhoseValue.Should().Be("double precision");

            var elevation = await ReadSingleDoubleAsync(schemaName, targetTable, "elevation");
            elevation.Should().BeApproximately(1234.5, 1e-6);
        }
        finally
        {
            await fixture.DropSchemaAsync(schemaName);
        }
    }

    private OgcWfsImportService CreateRealScannerService(HttpClient httpClient, string schemaName)
    {
        var scanner = new OgcServiceMigrationScanner(
            httpClient,
            new NullCrsRegistry(),
            NullLogger<OgcServiceMigrationScanner>.Instance,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));
        return new OgcWfsImportService(
            scanner,
            new FixtureConnectionProvider(fixture),
            httpClient,
            NullLogger<OgcWfsImportService>.Instance,
            ImportTestSchemaConfiguration.WithOperational(schemaName));
    }

    private async Task<double> ReadSingleDoubleAsync(string schemaName, string tableName, string columnName)
    {
        await using var connection = await fixture.GetConnectionAsync();
        await using var command = new NpgsqlCommand(
            $"SELECT {QuoteIdentifier(columnName)} FROM {QuoteIdentifier(schemaName)}.{QuoteIdentifier(tableName)}",
            connection);
        return Convert.ToDouble(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private sealed class NullCrsRegistry : ICrsRegistry
    {
        public ValueTask<CrsDefinition?> ResolveAsync(string? crsIdentifier, CancellationToken cancellationToken = default)
            => new((CrsDefinition?)null);

        public ValueTask<CrsDefinition?> ResolveBySridAsync(int srid, CancellationToken cancellationToken = default)
            => new((CrsDefinition?)null);

        public ValueTask<bool> IsSridSupportedAsync(int srid, CancellationToken cancellationToken = default)
            => new(false);
    }

    private sealed class ElevationWfsFullHandler : HttpMessageHandler
    {
        private const string Capabilities = """
            <wfs:WFS_Capabilities xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:ows="http://www.opengis.net/ows/1.1" version="2.0.0">
              <ows:ServiceIdentification><ows:Title>Elevation WFS</ows:Title></ows:ServiceIdentification>
              <wfs:FeatureTypeList>
                <wfs:FeatureType>
                  <wfs:Name>ns:elevation</wfs:Name>
                  <wfs:Title>Elevation</wfs:Title>
                  <wfs:DefaultCRS>EPSG:4326</wfs:DefaultCRS>
                </wfs:FeatureType>
              </wfs:FeatureTypeList>
            </wfs:WFS_Capabilities>
            """;

        private const string Schema = """
            <xsd:schema xmlns:xsd="http://www.w3.org/2001/XMLSchema" xmlns:gml="http://www.opengis.net/gml/3.2" targetNamespace="http://example.com/ns">
              <xsd:element name="elevation" substitutionGroup="gml:AbstractFeature" type="ns:elevationType" />
              <xsd:complexType name="elevationType">
                <xsd:complexContent>
                  <xsd:extension base="gml:AbstractFeatureType">
                    <xsd:sequence>
                      <xsd:element name="the_geom" minOccurs="0" nillable="true" type="gml:PointPropertyType" />
                      <xsd:element name="id" minOccurs="0" nillable="true" type="xsd:int" />
                      <xsd:element name="elevation" minOccurs="0" nillable="true" type="xsd:double" />
                    </xsd:sequence>
                  </xsd:extension>
                </xsd:complexContent>
              </xsd:complexType>
            </xsd:schema>
            """;

        private const string Features = """
            {"type":"FeatureCollection","numberMatched":1,"features":[{"type":"Feature","properties":{"id":7,"elevation":1234.5},"geometry":{"type":"Point","coordinates":[-157.85,21.30]}}]}
            """;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = request.RequestUri?.Query ?? string.Empty;
            var (body, mediaType) = query switch
            {
                var q when q.Contains("DescribeFeatureType", StringComparison.OrdinalIgnoreCase) => (Schema, "application/xml"),
                var q when q.Contains("GetFeature", StringComparison.OrdinalIgnoreCase) => (Features, "application/geo+json"),
                _ => (Capabilities, "application/xml")
            };
            return Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, mediaType)
            });
        }
    }
}
