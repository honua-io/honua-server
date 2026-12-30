// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.Shared.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class OgcServiceMigrationScannerTests
{
    private const string ElevationWfsCapabilities = """
        <wfs:WFS_Capabilities xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:ows="http://www.opengis.net/ows/1.1" version="2.0.0">
          <ows:ServiceIdentification>
            <ows:Title>Elevation WFS</ows:Title>
          </ows:ServiceIdentification>
          <wfs:FeatureTypeList>
            <wfs:FeatureType>
              <wfs:Name>ns:elevation</wfs:Name>
              <wfs:Title>Elevation</wfs:Title>
              <wfs:DefaultCRS>EPSG:4326</wfs:DefaultCRS>
            </wfs:FeatureType>
          </wfs:FeatureTypeList>
        </wfs:WFS_Capabilities>
        """;

    private const string ElevationWfsSchema = """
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

    private const string ElevationWfsSchemaWithoutSubstitutionGroup = """
        <xsd:schema xmlns:xsd="http://www.w3.org/2001/XMLSchema" xmlns:gml="http://www.opengis.net/gml/3.2" targetNamespace="http://example.com/ns">
          <xsd:element name="elevation" type="ns:elevationType" />
          <xsd:complexType name="elevationType">
            <xsd:sequence>
              <xsd:element name="the_geom" minOccurs="0" nillable="true" type="gml:PointPropertyType" />
              <xsd:element name="elevation" minOccurs="0" nillable="true" type="xsd:double" />
            </xsd:sequence>
          </xsd:complexType>
        </xsd:schema>
        """;

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ScanSourceAsync_WfsAttributeMatchingFeatureTypeName_PreservesAttributeField()
    {
        using var httpClient = new HttpClient(new WfsDocumentHandler(
            ElevationWfsCapabilities,
            ElevationWfsSchema));
        var scanner = CreateStubScanner(httpClient);

        var artifact = await scanner.ScanSourceAsync(new OgcServiceScanRequest
        {
            ServiceType = "WFS",
            ServiceUrl = "https://example.com/geoserver/wfs",
            Version = "2.0.0",
            TimeoutSeconds = 10
        });

        var resource = artifact.Resources.Should().ContainSingle(r => r.Name == "ns:elevation").Subject;
        resource.Fields.Should().ContainSingle(f => f.Name == "elevation" && f.FieldType == "xsd:double" && f.Nullable == true);
        resource.Fields.Should().ContainSingle(f => f.Name == "id" && f.FieldType == "xsd:int");
        resource.Fields.Should().ContainSingle(f => f.Name == "the_geom");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ScanSourceAsync_WfsTopLevelElementWithoutSubstitutionGroup_ExcludesOnlyTopLevelDeclaration()
    {
        using var httpClient = new HttpClient(new WfsDocumentHandler(
            ElevationWfsCapabilities,
            ElevationWfsSchemaWithoutSubstitutionGroup));
        var scanner = CreateStubScanner(httpClient);

        var artifact = await scanner.ScanSourceAsync(new OgcServiceScanRequest
        {
            ServiceType = "WFS",
            ServiceUrl = "https://example.com/geoserver/wfs",
            Version = "2.0.0",
            TimeoutSeconds = 10
        });

        var resource = artifact.Resources.Should().ContainSingle(r => r.Name == "ns:elevation").Subject;
        resource.Fields.Should().ContainSingle(f => f.Name == "elevation" && f.FieldType == "xsd:double");
        resource.Fields.Should().NotContain(f => f.FieldType == "ns:elevationType");
    }

    private static OgcServiceMigrationScanner CreateStubScanner(HttpClient httpClient)
        => new(
            httpClient,
            new NullCrsRegistry(),
            NullLogger<OgcServiceMigrationScanner>.Instance,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }));

    private sealed class NullCrsRegistry : ICrsRegistry
    {
        public ValueTask<CrsDefinition?> ResolveAsync(string? crsIdentifier, CancellationToken cancellationToken = default)
            => new((CrsDefinition?)null);

        public ValueTask<CrsDefinition?> ResolveBySridAsync(int srid, CancellationToken cancellationToken = default)
            => new((CrsDefinition?)null);

        public ValueTask<bool> IsSridSupportedAsync(int srid, CancellationToken cancellationToken = default)
            => new(false);
    }

    private sealed class WfsDocumentHandler(string capabilitiesXml, string schemaXml) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var isDescribe = request.RequestUri?.Query.Contains("DescribeFeatureType", StringComparison.OrdinalIgnoreCase) == true;
            return Task.FromResult<HttpResponseMessage>(new Honua.TestKit.CallerOwnedHttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(isDescribe ? schemaXml : capabilitiesXml)
            });
        }
    }
}
