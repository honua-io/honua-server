// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using System.Text.Json;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;
using Honua.Core.Features.Licensing.Domain;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[Collection("Database")]
[Protocol(TestProtocols.Wfs20)]
public sealed partial class Wfs20EndpointsTests
{
    private const string GetFeatureByIdStoredQueryId = "urn:ogc:def:query:OGC-WFS::GetFeatureById";

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetCapabilities")]
    public async Task Wfs_GetCapabilities_ReturnsXmlWithTransactionOperation()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("WFS_Capabilities");
        var document = XDocument.Parse(content);
        long.TryParse(
            ReadUpdateSequence(content),
            System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture,
            out var updateSeq).Should().BeTrue(content);
        updateSeq.Should().BeGreaterThanOrEqualTo(0);
        content.Should().Contain("xmlns:honua=\"http://honua.io/wfs\"");
        content.Should().Contain("Operation name=\"GetFeature\"");
        content.Should().Contain("Operation name=\"GetPropertyValue\"");
        content.Should().Contain("Operation name=\"Transaction\"");
        content.Should().Contain("Operation name=\"ListStoredQueries\"");
        content.Should().Contain("Operation name=\"DescribeStoredQueries\"");
        content.Should().Contain("Operation name=\"CreateStoredQuery\"");
        content.Should().Contain("Operation name=\"DropStoredQuery\"");
        content.Should().Contain("name=\"ImplementsBasicWFS\"");
        content.Should().Contain("name=\"ImplementsTransactionalWFS\"");
        content.Should().Contain("name=\"KVPEncoding\"");
        content.Should().Contain("name=\"XMLEncoding\"");
        content.Should().Contain("ImplementsSpatialFilter");
        AssertTrueConstraintAdvertisesDefault(document, "ImplementsTransactionalWFS");
        content.Should().Contain("SpatialOperator name=\"Intersects\"");
        content.Should().Contain("SpatialOperator name=\"DWithin\"");
        AssertTrueConstraintAdvertisesDefault(document, "ImplementsResultPaging");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetCapabilities")]
    public async Task Wfs_GetCapabilities_DoesNotAdvertiseLocking()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().NotContain("Operation name=\"LockFeature\"");
        content.Should().NotContain("Operation name=\"GetFeatureWithLock\"");
        content.Should().NotContain(Wfs20Utilities.ConformanceClasses.LockingWfs);
        XDocument.Parse(content)
            .Descendants()
            .Single(element => element.Name.LocalName == "Constraint" &&
                (string?)element.Attribute("name") == "ImplementsLockingWFS")
            .Descendants()
            .Single(element => element.Name.LocalName == "DefaultValue")
            .Value.Should().Be("FALSE");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Operation(Operations.Query)]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "DescribeFeatureType")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    public async Task Wfs_PrefixedField_AdvertisedNcNameRoundTripsAndRejectsUnknownNames()
    {
        const string typeName = "prefixed_fields:Prefixed_Fields_Layer";
        const string ogcCollectionId = "res-prefixed-fields-layer";
        const string canonicalName = "eo:cloud_cover";
        const string unknownName = "missing_x003A_field";
        var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IMetadataV2GraphProvider>(BuildPrefixedFieldMetadataProvider())
            .ShareSchemaWith(_fixture);

        try
        {
            await fixture.InitializeAsync();

            var schemaResponse = await fixture.Client.GetAsync(
                $"/wfs?SERVICE=WFS&REQUEST=DescribeFeatureType&VERSION=2.0.0&TYPENAMES={typeName}");
            var schemaContent = await schemaResponse.Content.ReadAsStringAsync();
            schemaResponse.StatusCode.Should().Be(HttpStatusCode.OK, schemaContent);

            var advertisedName = XDocument.Parse(schemaContent)
                .Descendants()
                .Where(element => element.Name.LocalName == "element")
                .Select(element => element.Attribute("name")?.Value)
                .Single(name => string.Equals(name, "eo_x003A_cloud_cover", StringComparison.Ordinal))!;
            advertisedName.Should().NotBe(canonicalName);

            var queryablesResponse = await fixture.Client.GetAsync(
                $"/ogc/features/collections/{ogcCollectionId}/queryables");
            var queryablesContent = await queryablesResponse.Content.ReadAsStringAsync();
            queryablesResponse.StatusCode.Should().Be(HttpStatusCode.OK, queryablesContent);
            using (var queryables = JsonDocument.Parse(queryablesContent))
            {
                var properties = queryables.RootElement.GetProperty("properties");
                properties.TryGetProperty(canonicalName, out _).Should().BeTrue();
                properties.TryGetProperty(advertisedName, out _).Should().BeFalse();
            }

            var encodedAdvertisedName = Uri.EscapeDataString(advertisedName);
            var propertyNameResponse = await fixture.Client.GetAsync(
                $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={typeName}&PROPERTYNAME={encodedAdvertisedName}&COUNT=1");
            var propertyNameContent = await propertyNameResponse.Content.ReadAsStringAsync();
            propertyNameResponse.StatusCode.Should().Be(HttpStatusCode.OK, propertyNameContent);
            propertyNameContent.Should().Contain(advertisedName);

            var filter = $"""
                <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
                  <fes:PropertyIsNull><fes:ValueReference>{advertisedName}</fes:ValueReference></fes:PropertyIsNull>
                </fes:Filter>
                """;
            var valueReferenceResponse = await fixture.Client.GetAsync(
                $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={typeName}&FILTER={Uri.EscapeDataString(filter)}&COUNT=1");
            var valueReferenceContent = await valueReferenceResponse.Content.ReadAsStringAsync();
            valueReferenceResponse.StatusCode.Should().Be(HttpStatusCode.OK, valueReferenceContent);
            valueReferenceContent.Should().Contain("numberReturned=\"1\"");

            var getPropertyValueResponse = await fixture.Client.GetAsync(
                $"/wfs?SERVICE=WFS&REQUEST=GetPropertyValue&VERSION=2.0.0&TYPENAMES={typeName}&VALUEREFERENCE={encodedAdvertisedName}&COUNT=1");
            var getPropertyValueContent = await getPropertyValueResponse.Content.ReadAsStringAsync();
            getPropertyValueResponse.StatusCode.Should().Be(HttpStatusCode.OK, getPropertyValueContent);
            getPropertyValueContent.Should().Contain("ValueCollection");

            var sortByResponse = await fixture.Client.GetAsync(
                $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={typeName}&SORTBY={encodedAdvertisedName}%20A&COUNT=1");
            var sortByContent = await sortByResponse.Content.ReadAsStringAsync();
            sortByResponse.StatusCode.Should().Be(HttpStatusCode.OK, sortByContent);

            var unknownFilter = $"""
                <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
                  <fes:PropertyIsNull><fes:ValueReference>{unknownName}</fes:ValueReference></fes:PropertyIsNull>
                </fes:Filter>
                """;
            var unknownRequests = new[]
            {
                $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={typeName}&PROPERTYNAME={unknownName}",
                $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={typeName}&FILTER={Uri.EscapeDataString(unknownFilter)}",
                $"/wfs?SERVICE=WFS&REQUEST=GetPropertyValue&VERSION=2.0.0&TYPENAMES={typeName}&VALUEREFERENCE={unknownName}",
                $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={typeName}&SORTBY={unknownName}%20A",
            };

            foreach (var requestUri in unknownRequests)
            {
                var response = await fixture.Client.GetAsync(requestUri);
                var content = await response.Content.ReadAsStringAsync();
                response.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{requestUri}: {content}");
                content.Should().Contain("ExceptionReport");
            }
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetCapabilities")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetCapabilities_AdvertisedCrs84IdentifiersAreAcceptedAndPreservedByGetFeature()
    {
        var capabilitiesResponse = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0");
        var capabilitiesContent = await capabilitiesResponse.Content.ReadAsStringAsync();
        capabilitiesResponse.StatusCode.Should().Be(HttpStatusCode.OK, capabilitiesContent);

        var document = XDocument.Parse(capabilitiesContent);
        var crs84Identifiers = document
            .Descendants()
            .Where(element => element.Name.LocalName == "OtherCRS")
            .Select(element => element.Value)
            .Where(value => value.Contains("CRS84", StringComparison.OrdinalIgnoreCase) ||
                            value.Equals("CRS:84", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        crs84Identifiers.Should().BeEquivalentTo(
            "CRS:84",
            "urn:ogc:def:crs:OGC:1.3:CRS84",
            "http://www.opengis.net/def/crs/OGC/1.3/CRS84");

        var acceptedCrs84Identifiers = crs84Identifiers.Concat(
        [
            "CRS84",
            "OGC:CRS84",
            "urn:ogc:def:crs:OGC::CRS84",
            "urn:ogc:def:crs:OGC:CRS84"
        ]);

        foreach (var crs84Identifier in acceptedCrs84Identifiers)
        {
            var requestUri =
                $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&COUNT=1&SRSNAME={Uri.EscapeDataString(crs84Identifier)}";
            var response = await _fixture.Client.GetAsync(requestUri);
            var content = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.OK, $"GetFeature should accept advertised CRS '{crs84Identifier}': {content}");
            content.Should().Contain($"srsName=\"{crs84Identifier}\"");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_RejectsSrsNameThatOnlyContainsCrs84()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&COUNT=1&SRSNAME=CRS84%22%20injected%3D%22true");
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("InvalidParameterValue");
        content.Should().NotContain("injected=\"true");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetCapabilities")]
    public async Task Wfs_GetCapabilities_AdvertisesStoredQueryManagementWithoutVersioningConformance()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        var document = XDocument.Parse(content);
        var operations = document
            .Descendants()
            .Where(element => element.Name.LocalName == "Operation")
            .Select(element => element.Attribute("name")?.Value)
            .Where(name => name is not null)
            .ToArray();

        operations.Should().Contain("ListStoredQueries");
        operations.Should().Contain("DescribeStoredQueries");
        operations.Should().Contain("CreateStoredQuery");
        operations.Should().Contain("DropStoredQuery");

        AssertTrueConstraintAdvertisesDefault(document, "ManageStoredQueries");
        AssertFalseConstraintDoesNotAdvertiseTrue(document, "ImplementsFeatureVersioning");
        AssertFalseConstraintDoesNotAdvertiseTrue(document, "ImplementsVersionNav");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetCapabilities")]
    public async Task Wfs_GetCapabilities_WithoutServiceParameter_ReturnsExceptionReport()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?REQUEST=GetCapabilities&VERSION=2.0.0");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("ExceptionReport");
        content.Should().Contain("exceptionCode=\"MissingParameterValue\"");
        content.Should().Contain("locator=\"service\"");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetCapabilities")]
    public async Task Wfs_GetCapabilities_WithProjectedExtent_UsesTransformFallbackForWgs84BoundingBox()
    {
        var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IMetadataV2GraphProvider>(BuildProjectedMetadataProvider())
            .ShareSchemaWith(_fixture);

        try
        {
            await fixture.InitializeAsync();

            var response = await fixture.Client.GetAsync(
                "/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0");

            var content = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, content);
            content.Should().Contain("<ows:WGS84BoundingBox");
            content.Should().Contain("<ows:LowerCorner>-");
            content.Should().Contain("<ows:UpperCorner>-");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static TestMetadataV2GraphProvider BuildProjectedMetadataProvider()
    {
        const string ResourceId = "res-projected-metadata-layer";
        const string StorageBindingId = "binding-projected-metadata-layer";
        const string ServiceId = "svc-projected-metadata-wfs";

        var spatialReference = new MetadataV2SpatialReference
        {
            Srid = ProjectedExtentLayerCatalog.LayerSrid,
            Crs = $"EPSG:{ProjectedExtentLayerCatalog.LayerSrid}",
            IsGeographic = false
        };

        var graph = new TestMetadataV2GraphBuilder()
            .AddResource(
                ResourceId,
                "Projected Metadata Layer",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true },
                    new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = false }
                ],
                spatial: new MetadataV2ObjectSpatial
                {
                    SpatialReference = spatialReference,
                    GeometryType = MetadataV2GeometryType.Point,
                    Bbox = new MetadataV2Bbox
                    {
                        West = 500_000d,
                        South = 4_100_000d,
                        East = 600_000d,
                        North = 4_200_000d
                    }
                })
            .AddStorageBinding(
                StorageBindingId,
                ResourceId,
                "projected_metadata_layer",
                storageLayerId: ProjectedExtentLayerCatalog.LayerId)
            .AddService(
                ServiceId,
                ProjectedExtentLayerCatalog.ServiceId,
                protocols: [MetadataV2ServiceProtocols.Wfs20])
            .AddPublication(
                "pub-projected-metadata-wfs",
                ServiceId,
                ResourceId,
                layerIndex: ProjectedExtentLayerCatalog.LayerId,
                storageBindingId: StorageBindingId,
                serviceLocalId: "projected_metadata_layer",
                publicationType: MetadataV2LayerType.WfsFeatureType)
            .Build();

        return new TestMetadataV2GraphProvider(graph);
    }

    private static TestMetadataV2GraphProvider BuildPrefixedFieldMetadataProvider()
    {
        const string ResourceId = "res-prefixed-fields-layer";
        const string StorageBindingId = "binding-prefixed-fields-layer";
        const string WfsServiceId = "svc-prefixed-fields-wfs";
        const string OgcFeaturesServiceId = "svc-prefixed-fields-ogc-features";

        var graph = new TestMetadataV2GraphBuilder()
            .AddResource(
                ResourceId,
                "Prefixed Fields Layer",
                MetadataV2ObjectType.FeatureDataset,
                accessPolicy: new AccessPolicy { AllowAnonymous = true },
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                    new MetadataV2Field { Name = "eo:cloud_cover", Type = MetadataV2FieldType.Double },
                    new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry }
                ],
                spatial: new MetadataV2ObjectSpatial
                {
                    SpatialReference = MetadataV2SpatialReference.Wgs84,
                    GeometryType = MetadataV2GeometryType.Point,
                    SupportedCrs = [MetadataV2SpatialReference.Wgs84]
                })
            .AddStorageBinding(
                StorageBindingId,
                ResourceId,
                "features",
                storageLayerId: WebAppFixture.TestLayerId)
            .AddService(
                WfsServiceId,
                "prefixed_fields",
                accessPolicy: new AccessPolicy { AllowAnonymous = true },
                protocols: [MetadataV2ServiceProtocols.Wfs20])
            .AddService(
                OgcFeaturesServiceId,
                "prefixed_fields",
                route: "/ogc/features",
                accessPolicy: new AccessPolicy { AllowAnonymous = true },
                protocols: [MetadataV2ServiceProtocols.OgcFeatures])
            .AddPublication(
                "pub-prefixed-fields-wfs",
                WfsServiceId,
                ResourceId,
                layerIndex: WebAppFixture.TestLayerId,
                storageBindingId: StorageBindingId,
                serviceLocalId: "prefixed_fields_layer",
                publicationType: MetadataV2LayerType.WfsFeatureType)
            .AddPublication(
                "pub-prefixed-fields-ogc-features",
                OgcFeaturesServiceId,
                ResourceId,
                storageBindingId: StorageBindingId,
                serviceLocalId: "prefixed_fields_layer",
                publicationType: MetadataV2LayerType.OgcCollection)
            .Build();

        return new TestMetadataV2GraphProvider(graph);
    }

    private static TestMetadataV2GraphProvider BuildFieldTypeMetadataProvider()
    {
        const string ResourceId = "res-field-types";
        const string StorageBindingId = "binding-field-types";
        const string ServiceId = "svc-field-types-wfs";

        var fields = Enum.GetValues<MetadataV2FieldType>()
            .Where(type => type is not MetadataV2FieldType.Geography)
            .Select(type => new MetadataV2Field
            {
                Name = type.ToString().ToLowerInvariant(),
                Type = type,
                Nullable = true
            })
            .ToArray();
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource(
                ResourceId,
                "Field Types",
                MetadataV2ObjectType.FeatureDataset,
                accessPolicy: new AccessPolicy { AllowAnonymous = true },
                fields: fields,
                spatial: new MetadataV2ObjectSpatial
                {
                    SpatialReference = MetadataV2SpatialReference.Wgs84,
                    GeometryType = MetadataV2GeometryType.Point
                })
            .AddStorageBinding(StorageBindingId, ResourceId, "field_types", storageLayerId: 0)
            .AddService(
                ServiceId,
                "field_types",
                accessPolicy: new AccessPolicy { AllowAnonymous = true },
                protocols: [MetadataV2ServiceProtocols.Wfs20])
            .AddPublication(
                "pub-field-types-wfs",
                ServiceId,
                ResourceId,
                layerIndex: 0,
                storageBindingId: StorageBindingId,
                serviceLocalId: "field_types",
                publicationType: MetadataV2LayerType.WfsFeatureType)
            .Build();

        return new TestMetadataV2GraphProvider(graph);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "DescribeFeatureType")]
    public async Task Wfs_DescribeFeatureType_MapsEveryDeclaredAttributeTypeToConcreteXsdType()
    {
        var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IMetadataV2GraphProvider>(BuildFieldTypeMetadataProvider())
            .ShareSchemaWith(_fixture);

        try
        {
            await fixture.InitializeAsync();

            var response = await fixture.Client.GetAsync(
                "/wfs?SERVICE=WFS&REQUEST=DescribeFeatureType&VERSION=2.0.0&TYPENAMES=field_types:Field_Types");
            var content = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, content);

            XNamespace xsd = "http://www.w3.org/2001/XMLSchema";
            var servedTypes = XDocument.Parse(content)
                .Descendants(xsd + "element")
                .Where(element => element.Attribute("name") is not null && element.Attribute("type") is not null)
                .ToDictionary(
                    element => element.Attribute("name")!.Value,
                    element => element.Attribute("type")!.Value,
                    StringComparer.Ordinal);

            var expected = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["unknown"] = "xsd:string",
                ["string"] = "xsd:string",
                ["integer"] = "xsd:int",
                ["biginteger"] = "xsd:long",
                ["double"] = "xsd:double",
                ["float"] = "xsd:float",
                ["decimal"] = "xsd:decimal",
                ["boolean"] = "xsd:boolean",
                ["datetime"] = "xsd:dateTime",
                ["timestampoffset"] = "xsd:dateTime",
                ["date"] = "xsd:date",
                ["time"] = "xsd:time",
                ["json"] = "xsd:string",
                ["binary"] = "xsd:base64Binary",
                ["uuid"] = "xsd:string",
                ["geometry"] = "gml:PointPropertyType"
            };

            servedTypes.Should().Contain(expected);
            servedTypes.Values.Should().NotContain("xsd:anyType");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    // The service "geometry_from_type" and its resource "Geometry Only Layer" name the feature type.
    private const string GeometryFromTypeTypeName = "geometry_from_type:Geometry_Only_Layer";

    private static TestMetadataV2GraphProvider BuildGeometryFromTypeMetadataProvider()
    {
        const string ResourceId = "res-geometry-from-type";
        const string StorageBindingId = "binding-geometry-from-type";
        const string ServiceId = "svc-geometry-from-type-wfs";
        const int SeededPointStorageLayerId = 0;

        var graph = new TestMetadataV2GraphBuilder()
            .AddResource(
                ResourceId,
                "Geometry Only Layer",
                MetadataV2ObjectType.FeatureDataset,
                accessPolicy: new AccessPolicy { AllowAnonymous = true },
                fields:
                [
                    // Deliberately no geometry field — mirrors browser_points, whose
                    // layer_fields only registered objectid + name.
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true },
                ],
                spatial: new MetadataV2ObjectSpatial
                {
                    SpatialReference = MetadataV2SpatialReference.Wgs84,
                    GeometryType = MetadataV2GeometryType.Point,
                    SupportedCrs = [MetadataV2SpatialReference.Wgs84],
                })
            .AddStorageBinding(
                StorageBindingId,
                ResourceId,
                "features",
                storageLayerId: SeededPointStorageLayerId,
                options: new Dictionary<string, JsonElement>
                {
                    ["geometryColumn"] = JsonSerializer.SerializeToElement("geometry"),
                    ["attributesColumn"] = JsonSerializer.SerializeToElement("attributes"),
                })
            .AddService(
                ServiceId,
                "geometry_from_type",
                accessPolicy: new AccessPolicy { AllowAnonymous = true },
                protocols: [MetadataV2ServiceProtocols.Wfs20])
            .AddPublication(
                "pub-geometry-from-type-wfs",
                ServiceId,
                ResourceId,
                layerIndex: SeededPointStorageLayerId,
                storageBindingId: StorageBindingId,
                serviceLocalId: "pub-geometry-from-type-wfs",
                publicationType: MetadataV2LayerType.WfsFeatureType)
            .Build();

        return new TestMetadataV2GraphProvider(graph);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "DescribeFeatureType")]
    public async Task Wfs_DescribeFeatureType_LayerWithGeometryTypeButNoGeometryField_IncludesGeometryElement()
    {
        var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IMetadataV2GraphProvider>(BuildGeometryFromTypeMetadataProvider())
            .ShareSchemaWith(_fixture);

        try
        {
            await fixture.InitializeAsync();

            var response = await fixture.Client.GetAsync(
                $"/wfs?SERVICE=WFS&REQUEST=DescribeFeatureType&VERSION=2.0.0&TYPENAMES={GeometryFromTypeTypeName}");

            var content = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, content);

            // A point layer with no explicit geometry schema field must still advertise a
            // geometry element (named after the storage binding's geometry column).
            content.Should().Contain(
                "<xsd:element name=\"geometry\" type=\"gml:PointPropertyType\"",
                content);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_LayerWithGeometryTypeButNoGeometryField_ReturnsGmlGeometry()
    {
        var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IMetadataV2GraphProvider>(BuildGeometryFromTypeMetadataProvider())
            .ShareSchemaWith(_fixture);

        try
        {
            await fixture.InitializeAsync();

            var response = await fixture.Client.GetAsync(
                $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={GeometryFromTypeTypeName}&COUNT=1");

            var content = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, content);

            // Geometry must be emitted in a geometry property containing a gml:Point.
            content.Should().Contain("<geometry_from_type:geometry>", content);
            content.Should().Contain("<gml:Point", content);
            content.Should().Contain("<gml:pos", content);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_NullAttribute_EmitsXsiNilNotEmptyString()
    {
        // Seed feature test.Test_Layer.5 has an explicit null event_date (tests/seed/server.yaml).
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&RESOURCEID=test.Test_Layer.5");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        // The null value must be surfaced as xsi:nil per GML, never as an empty element or
        // the literal text "null".
        content.Should().Contain("<test:event_date xsi:nil=\"true\"", content);
        content.Should().NotContain("<test:event_date></test:event_date>", content);
        content.Should().NotContain("<test:event_date>null</test:event_date>", content);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    public async Task Wfs_GetCapabilities_InvalidAcceptVersions_ReturnsExceptionReport()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetCapabilities&ACCEPTVERSIONS=9.9.9");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("ExceptionReport");
        content.Should().Contain("exceptionCode=\"VersionNegotiationFailed\"");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetCapabilities")]
    public async Task Wfs_GetCapabilities_WithExplicitlyRejectedXmlAccept_ReturnsNotAcceptable()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0");
        request.Headers.TryAddWithoutValidation("Accept", "application/json;q=1, application/xml;q=0");

        var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetCapabilities")]
    public async Task Wfs_GetCapabilities_WithJsonAccept_ReturnsXml()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0");
        request.Headers.TryAddWithoutValidation("Accept", "application/json");

        var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetCapabilities")]
    public async Task Wfs_GetCapabilities_WithXmlPreferredOverRejectedWildcard_ReturnsXml()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0");
        request.Headers.TryAddWithoutValidation("Accept", "application/xml;q=0.5, */*;q=0");

        var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "DescribeFeatureType")]
    public async Task Wfs_DescribeFeatureType_WithExplicitlyRejectedXmlAccept_ReturnsNotAcceptable()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/wfs?SERVICE=WFS&REQUEST=DescribeFeatureType&VERSION=2.0.0&TYPENAMES=Test_Layer");
        request.Headers.TryAddWithoutValidation("Accept", "application/json;q=1, application/xml;q=0");

        var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetCapabilities")]
    public async Task Wfs_GetCapabilities_SectionsFeatureTypeList_ReturnsRequestedSectionOnly()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0&SECTIONS=FeatureTypeList");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("<FeatureTypeList>");
        content.Should().NotContain("<ows:ServiceIdentification>");
        content.Should().NotContain("<ows:ServiceProvider>");
        content.Should().NotContain("<ows:OperationsMetadata>");
        content.Should().NotContain("Filter_Capabilities");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    public async Task Wfs_GetCapabilities_UpdateSequenceHigher_ReturnsInvalidUpdateSequence()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0&UPDATESEQUENCE=999999999");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidUpdateSequence\"");
        content.Should().Contain("locator=\"updateSequence\"");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    public async Task Wfs_GetCapabilities_UpdateSequenceCurrent_ReturnsCurrentUpdateSequence()
    {
        var initialXml = await GetCapabilitiesOkAsync(
            _fixture,
            "/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0");
        var currentUpdateSequence = ReadUpdateSequence(initialXml);

        var response = await _fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0&UPDATESEQUENCE={currentUpdateSequence}");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"CurrentUpdateSequence\"");
        content.Should().Contain("locator=\"updateSequence\"");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    public async Task Wfs_GetCapabilities_UnsupportedAcceptFormats_ReturnsExceptionReport()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0&ACCEPTFORMATS=application/json");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("locator=\"acceptFormats\"");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "DescribeFeatureType")]
    public async Task Wfs_DescribeFeatureType_UnsupportedOutputFormat_ReturnsExceptionReport()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=DescribeFeatureType&VERSION=2.0.0&OUTPUTFORMAT=application/json");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("ExceptionReport");
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("locator=\"outputFormat\"");
        content.Should().Contain("DescribeFeatureType requires XML-based formats");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "DescribeFeatureType")]
    public async Task Wfs_DescribeFeatureType_OneOfSeveralTypesIsUnknown_ReportsTheUnknownOne()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=DescribeFeatureType&VERSION=2.0.0&TYPENAMES=Test_Layer,Missing_Layer");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("ExceptionReport");
        content.Should().Contain("Requested feature type(s) not found: Missing_Layer");
        content.Should().NotContain("Test_Layer");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_GeoJsonOutput_ReturnsFeatureCollection()
    {
        const string outputFormat = "application/geo%2Bjson";
        var response = await _fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&OUTPUTFORMAT={outputFormat}&COUNT=1");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/geo+json");

        using var document = JsonDocument.Parse(content);
        document.RootElement.GetProperty("type").GetString().Should().Be("FeatureCollection");
        var features = document.RootElement.GetProperty("features");
        features.ValueKind.Should().Be(JsonValueKind.Array);
        document.RootElement.GetProperty("numberReturned").GetInt32().Should().BeLessOrEqualTo(1);

        var feature = features.EnumerateArray().Single();
        feature.GetProperty("id").GetString().Should().StartWith("test.Test_Layer.");
        feature.GetProperty("properties").TryGetProperty("id", out _).Should().BeFalse();
        feature.GetProperty("properties").TryGetProperty("objectid", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_LegacyTypeNameAndMaxFeaturesAliases_ReturnFeatureCollection()
    {
        const string outputFormat = "application/geo%2Bjson";
        var response = await _fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAME=Test_Layer&OUTPUTFORMAT={outputFormat}&MAXFEATURES=1");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/geo+json");

        using var document = JsonDocument.Parse(content);
        document.RootElement.GetProperty("type").GetString().Should().Be("FeatureCollection");
        document.RootElement.GetProperty("features").ValueKind.Should().Be(JsonValueKind.Array);
        document.RootElement.GetProperty("numberReturned").GetInt32().Should().BeLessOrEqualTo(1);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_BlankTypeNamesAndCount_FallsBackToMixedCaseAliases()
    {
        using var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TyPeNaMeS=%20&TyPeNaMe=Test_Layer&CoUnT=&MaXfEaTuReS=1&OUTPUTFORMAT=application/geo%2Bjson");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        using var document = JsonDocument.Parse(content);
        document.RootElement.GetProperty("features").GetArrayLength().Should().Be(1);
        document.RootElement.GetProperty("numberReturned").GetInt32().Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_ExplicitBlankResolveDepth_ReturnsExceptionReport()
    {
        using var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&resolveDepth=");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("locator=\"resolveDepth\"");
    }

    [Theory]
    [InlineData("1.0.0")]
    [InlineData("1.1.0")]
    [InlineData("2.0.0")]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_PropertyNameWildcard_ReturnsAllProperties(string version)
    {
        var response = await _fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION={version}&TYPENAME=Test_Layer&PROPERTYNAME=%2A&MAXFEATURES=1");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().NotContain("ExceptionReport");
        content.Should().Contain("name");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_ResultTypeHits_ReturnsCountWithoutFeatures()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAME=Test_Layer&RESULTTYPE=hits");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/gml+xml");
        content.Should().Contain("FeatureCollection");
        content.Should().Contain("numberReturned=\"0\"");
        content.Should().Contain("numberMatched=");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_DefaultGmlOutput_ReturnsFeatureCollection()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAME=Test_Layer&COUNT=1");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/gml+xml");
        content.Should().Contain("FeatureCollection");
        content.Should().Contain("Test_Layer");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_DateTimeAttribute_UsesXmlSchemaOffsetLexicalForm()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&RESOURCEID=test.Test_Layer.1");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("<test:timestamp>2023-01-02T00:00:00+00:00</test:timestamp>");
        content.Should().NotContain("<test:timestamp>2023-01-02T00:00:00Z</test:timestamp>");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_Gml4326Output_UsesLatitudeLongitudeCoordinates()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAME=Test_Layer&COUNT=1&SRSNAME=urn:ogc:def:crs:EPSG::4326");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/gml+xml");
        content.Should().Contain("37.5 -122.5");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_BboxWithoutSrsName_UsesLayerAxisOrder()
    {
        const string outputFormat = "application/geo%2Bjson";
        var response = await _fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&BBOX=37.7,-122.5,37.8,-122.3&OUTPUTFORMAT={outputFormat}&COUNT=1");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/geo+json");

        using var document = JsonDocument.Parse(content);
        var features = document.RootElement.GetProperty("features");
        features.GetArrayLength().Should().BeGreaterThan(0, content);
        features[0].GetProperty("properties").GetProperty("name").GetString().Should().Be("Fifth Feature");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_InvalidCount_ReturnsExceptionReport()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAME=Test_Layer&COUNT=abc");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("locator=\"count\"");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_InvalidStartIndex_ReturnsExceptionReport()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAME=Test_Layer&STARTINDEX=-1");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("locator=\"startIndex\"");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_NotValueReferenceFilter_ReturnsExceptionReport()
    {
        const string notFilter = "<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\"><fes:Not><fes:ValueReference>category</fes:ValueReference></fes:Not></fes:Filter>";
        var response = await _fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&FILTER={Uri.EscapeDataString(notFilter)}");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("Invalid WFS parameter value");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    public async Task Wfs_GetPropertyValue_NotValueReferenceFilter_ReturnsExceptionReport()
    {
        const string notFilter = "<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\"><fes:Not><fes:ValueReference>category</fes:ValueReference></fes:Not></fes:Filter>";
        var response = await _fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetPropertyValue&VERSION=2.0.0&TYPENAMES=Test_Layer&VALUEREFERENCE=name&FILTER={Uri.EscapeDataString(notFilter)}");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("Invalid WFS parameter value");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_OgcFilterEncoding_MatchesEquivalentFesFilter()
    {
        const string fesFilter = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:PropertyIsEqualTo><fes:ValueReference>category</fes:ValueReference><fes:Literal>test</fes:Literal></fes:PropertyIsEqualTo>
            </fes:Filter>
            """;
        const string ogcFilter = """
            <ogc:Filter xmlns:ogc="http://www.opengis.net/ogc">
              <ogc:PropertyIsEqualTo><ogc:PropertyName>category</ogc:PropertyName><ogc:Literal>test</ogc:Literal></ogc:PropertyIsEqualTo>
            </ogc:Filter>
            """;

        var fesMatched = await GetMatchedCountAsync(fesFilter);
        var ogcMatched = await GetMatchedCountAsync(ogcFilter);
        var unfilteredMatched = await GetMatchedCountAsync(filter: null);

        fesMatched.Should().BePositive();
        fesMatched.Should().BeLessThan(unfilteredMatched, "the filter must be applied by the server");
        ogcMatched.Should().Be(fesMatched);

        async Task<int> GetMatchedCountAsync(string? filter)
        {
            var filterParameter = filter is null ? string.Empty : $"&FILTER={Uri.EscapeDataString(filter)}";
            var response = await _fixture.Client.GetAsync(
                $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&RESULTTYPE=hits{filterParameter}");
            var content = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, content);
            var numberMatched = XDocument.Parse(content).Root!.Attribute("numberMatched")!.Value;
            return int.Parse(numberMatched, System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    public async Task Wfs_UnsupportedFilterOperator_ReportsOperatorWithoutEchoingInput()
    {
        const string fesFilter = """
            <fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0">
              <fes:PropertyIsSimilarTo><fes:ValueReference>name</fes:ValueReference><fes:Literal>value-not-reported</fes:Literal></fes:PropertyIsSimilarTo>
            </fes:Filter>
            """;
        const string ogcFilter = """
            <ogc:Filter xmlns:ogc="http://www.opengis.net/ogc">
              <ogc:PropertyIsSimilarTo><ogc:PropertyName>name</ogc:PropertyName><ogc:Literal>value-not-reported</ogc:Literal></ogc:PropertyIsSimilarTo>
            </ogc:Filter>
            """;
        var requests = new[]
        {
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&FILTER={Uri.EscapeDataString(fesFilter)}",
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&FILTER={Uri.EscapeDataString(ogcFilter)}",
            $"/wfs?SERVICE=WFS&REQUEST=GetPropertyValue&VERSION=2.0.0&TYPENAMES=Test_Layer&VALUEREFERENCE=name&FILTER={Uri.EscapeDataString(fesFilter)}",
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=1.1.0&TYPENAME=Test_Layer&FILTER={Uri.EscapeDataString(ogcFilter)}",
        };

        foreach (var requestUri in requests)
        {
            var response = await _fixture.Client.GetAsync(requestUri);
            var content = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{requestUri}: {content}");
            content.Should().Contain("exceptionCode=\"InvalidParameterValue\"", requestUri);
            var exceptionText = XDocument.Parse(content)
                .Descendants()
                .Single(element => element.Name.LocalName == "ExceptionText")
                .Value;
            exceptionText.Should().Be("Unsupported filter operator 'PropertyIsSimilarTo'.", requestUri);
            content.Should().NotContain("value-not-reported", requestUri);
            content.Should().NotContain("see logs", requestUri);
        }
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_InvalidResultType_ReturnsExceptionReport()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAME=Test_Layer&RESULTTYPE=summary");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("locator=\"resultType\"");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_TypeNameOfAnUnpublishedService_IsUnknownRatherThanTheSameNamedLayer()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=gone:Test_Layer");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("Unknown feature type");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_ClientPrefixBoundByNamespaces_ResolvesThePublishedType()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=t:Test_Layer&COUNT=1" +
            "&NAMESPACES=xmlns(t,http%3A%2F%2Fhonua.io%2Fwfs%2Ftest)");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("test:Test_Layer");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_UnknownTypeNames_ReturnsExceptionReport()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=missing_layer");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("ExceptionReport");
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("locator=\"typeNames\"");
        content.Should().Contain("Unknown feature type");
        content.Should().Contain("missing_layer");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_MultiTypeUnqualifiedResourceId_ReturnsExceptionReport()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer,Related_Test_Layer_1&RESOURCEID=101");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("must be qualified when multiple feature types are requested");
    }

    [Theory]
    [InlineData("RESOURCEID")]
    [InlineData("FEATUREID")]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_QualifiedResourceIdWithoutTypeNames_ReturnsFeature(string identifierParameter)
    {
        var response = await _fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&{identifierParameter}=test.Test_Layer.1");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        var document = XDocument.Parse(content);
        XNamespace wfs = "http://www.opengis.net/wfs/2.0";
        XNamespace gml = "http://www.opengis.net/gml/3.2";
        var member = document.Root!.Elements(wfs + "member").Should().ContainSingle().Subject;
        member.Elements().Should().ContainSingle().Subject.Attribute(gml + "id")!
            .Value.Should().Be("test.Test_Layer.1");
    }

    [IntegrationTest]
    [Operation(Operations.SecurityTesting)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_KvpMultiQuery_ProtectedTypeChallengesAnonymous()
    {
        await using var fixture = new WebAppFixture()
            .ConfigureWebHost(builder =>
                builder.UseSetting("HONUA_DEV_AUTH", "false")
                    .UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false"));
        await fixture.InitializeAsync();
        fixture.UpdateV2ResourceMetadata(
            WebAppFixture.TestLayerId,
            accessPolicy: new AccessPolicy { AllowAnonymous = false });

        using var client = fixture.CreateClient();
        var response = await client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0" +
            "&TYPENAMES=Test_Layer,Related_Test_Layer_1" +
            "&PROPERTYNAME=name%3Bname&FILTER=name%3D%27missing%27%3Bname%3D%27missing%27");
        var content = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, content);
        response.Headers.WwwAuthenticate.Should().NotBeEmpty();
        content.Should().Contain("AccessDenied");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_MixedValidAndMalformedResourceIds_ReturnsExceptionReport()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&RESOURCEID=test.Test_Layer.1,test.Test_Layer.bad");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("locator=\"RESOURCEID\"");
        content.Should().Contain("is malformed");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_UnknownUnqualifiedResourceId_ReturnsEmptyFeatureCollection()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&RESOURCEID=test-not-found");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("FeatureCollection");
        content.Should().Contain("numberMatched=\"0\"");
        content.Should().Contain("numberReturned=\"0\"");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    public async Task Wfs_GetPropertyValue_MissingValueReference_ReturnsExceptionReport()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetPropertyValue&VERSION=2.0.0&TYPENAMES=Test_Layer");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("exceptionCode=\"MissingParameterValue\"");
        content.Should().Contain("locator=\"valueReference\"");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    public async Task Wfs_GetPropertyValue_UnknownTypeNames_ReturnsExceptionReport()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetPropertyValue&VERSION=2.0.0&TYPENAMES=missing_layer&VALUEREFERENCE=name");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("ExceptionReport");
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("locator=\"typeNames\"");
        content.Should().Contain("Unknown feature type");
        content.Should().Contain("missing_layer");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    public async Task Wfs_MissingRequestParam_ReturnsExceptionReport()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&VERSION=2.0.0");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("ExceptionReport");
        content.Should().Contain("exceptionCode=\"MissingParameterValue\"");
    }

    [IntegrationTheory]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InlineData("LockFeature")]
    [InlineData("GetFeatureWithLock")]
    public async Task Wfs_UnsupportedOperation_ReturnsExceptionReport(string operation)
    {
        var response = await _fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST={operation}&VERSION=2.0.0");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.NotImplemented, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("ExceptionReport");
        content.Should().Contain("exceptionCode=\"OperationNotSupported\"");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "CreateStoredQuery")]
    public async Task Wfs_CreateStoredQuery_WithSupportedQueryLanguage_ReturnsOk()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        var storedQueryId = $"urn:honua:test:create:{Guid.NewGuid():N}";
        var requestBody = $$"""
            <wfs:CreateStoredQuery service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
              <wfs:StoredQueryDefinition id="{{storedQueryId}}">
                <wfs:Title>GetFeatureByTypeName</wfs:Title>
                <wfs:Parameter name="typeName" type="xsd:QName" />
                <wfs:QueryExpressionText returnFeatureTypes=""
                    language="urn:ogc:def:queryLanguage:OGC-WFS::WFSQueryExpression" isPrivate="false">
                  <wfs:Query typeNames="${typeName}" />
                </wfs:QueryExpressionText>
              </wfs:StoredQueryDefinition>
            </wfs:CreateStoredQuery>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("CreateStoredQueryResponse");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_XmlStoredQueryParameterIsApplied()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        const string marker = "BH0170StoredQueryParameter";
        var storedQueryId = $"urn:honua:test:parameter:{Guid.NewGuid():N}";
        await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, marker);

        var createBody = $$"""
            <wfs:CreateStoredQuery service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0"
                xmlns:xsd="http://www.w3.org/2001/XMLSchema">
              <wfs:StoredQueryDefinition id="{{storedQueryId}}">
                <wfs:Parameter name="name" type="xsd:string" />
                <wfs:QueryExpressionText returnFeatureTypes="test:Test_Layer"
                    language="urn:ogc:def:queryLanguage:OGC-WFS::WFSQueryExpression">
                  <wfs:Query typeNames="Test_Layer">
                    <fes:Filter><fes:PropertyIsEqualTo>
                      <fes:ValueReference>name</fes:ValueReference><fes:Literal>${name}</fes:Literal>
                    </fes:PropertyIsEqualTo></fes:Filter>
                  </wfs:Query>
                </wfs:QueryExpressionText>
              </wfs:StoredQueryDefinition>
            </wfs:CreateStoredQuery>
            """;
        using var createContent = new StringContent(createBody, Encoding.UTF8, "application/xml");
        var createResponse = await fixture.Client.PostAsync("/wfs", createContent);
        var createXml = await createResponse.Content.ReadAsStringAsync();
        createResponse.StatusCode.Should().Be(HttpStatusCode.OK, createXml);

        try
        {
            var getBody = $$"""
                <wfs:GetFeature service="WFS" version="2.0.0"
                    xmlns:wfs="http://www.opengis.net/wfs/2.0">
                  <wfs:StoredQuery id="{{storedQueryId}}"><wfs:Parameter name="name">{{marker}}</wfs:Parameter></wfs:StoredQuery>
                </wfs:GetFeature>
                """;
            using var getContent = new StringContent(getBody, Encoding.UTF8, "application/xml");
            var response = await fixture.Client.PostAsync("/wfs", getContent);
            var content = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.OK, content);
            content.Should().Contain(marker);
            content.Should().Contain("numberMatched=\"1\"");
        }
        finally
        {
            await fixture.Client.GetAsync(
                $"/wfs?SERVICE=WFS&REQUEST=DropStoredQuery&VERSION=2.0.0&STOREDQUERY_ID={Uri.EscapeDataString(storedQueryId)}");
        }
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "CreateStoredQuery")]
    public async Task Wfs_CreateStoredQuery_WithDuplicateId_ReturnsDuplicateIdLocator()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        var storedQueryId = $"urn:honua:test:duplicate:{Guid.NewGuid():N}";
        var requestBody = $$"""
            <wfs:CreateStoredQuery service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
              <wfs:StoredQueryDefinition id="{{storedQueryId}}">
                <wfs:Title>GetFeatureByTypeName</wfs:Title>
                <wfs:Parameter name="typeName" type="xsd:QName" />
                <wfs:QueryExpressionText returnFeatureTypes=""
                    language="urn:ogc:def:queryLanguage:OGC-WFS::WFSQueryExpression" isPrivate="false">
                  <wfs:Query typeNames="${typeName}" />
                </wfs:QueryExpressionText>
              </wfs:StoredQueryDefinition>
            </wfs:CreateStoredQuery>
            """;

        using var firstRequestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var firstResponse = await fixture.Client.PostAsync("/wfs", firstRequestContent);
        var firstContent = await firstResponse.Content.ReadAsStringAsync();
        firstResponse.StatusCode.Should().Be(HttpStatusCode.OK, firstContent);

        using var duplicateRequestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", duplicateRequestContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("exceptionCode=\"DuplicateStoredQueryIdValue\"");
        content.Should().Contain($"locator=\"{storedQueryId}\"");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "DropStoredQuery")]
    public async Task Wfs_DropStoredQuery_WithExistingQuery_ReturnsOk()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        var storedQueryId = $"urn:honua:test:drop:{Guid.NewGuid():N}";
        var requestBody = $$"""
            <wfs:CreateStoredQuery service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
              <wfs:StoredQueryDefinition id="{{storedQueryId}}">
                <wfs:Title>GetFeatureByTypeName</wfs:Title>
                <wfs:Parameter name="typeName" type="xsd:QName" />
                <wfs:QueryExpressionText returnFeatureTypes=""
                    language="urn:ogc:def:queryLanguage:OGC-WFS::WFSQueryExpression" isPrivate="false">
                  <wfs:Query typeNames="${typeName}" />
                </wfs:QueryExpressionText>
              </wfs:StoredQueryDefinition>
            </wfs:CreateStoredQuery>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var createResponse = await fixture.Client.PostAsync("/wfs", requestContent);
        var createContent = await createResponse.Content.ReadAsStringAsync();
        createResponse.StatusCode.Should().Be(HttpStatusCode.OK, createContent);

        var response = await fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=DropStoredQuery&VERSION=2.0.0&STOREDQUERY_ID={Uri.EscapeDataString(storedQueryId)}");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("DropStoredQueryResponse");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "ListStoredQueries")]
    public async Task Wfs_ListStoredQueries_ReturnsGetFeatureByIdDefinition()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=ListStoredQueries&VERSION=2.0.0");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("ListStoredQueriesResponse");
        content.Should().Contain($"id=\"{GetFeatureByIdStoredQueryId}\"");
        content.Should().Contain("<wfs:ReturnFeatureType>test:Test_Layer</wfs:ReturnFeatureType>");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "ListStoredQueries")]
    public async Task Wfs_ListStoredQueries_WithExplicitlyRejectedXmlAccept_ReturnsNotAcceptable()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/wfs?SERVICE=WFS&REQUEST=ListStoredQueries&VERSION=2.0.0");
        request.Headers.TryAddWithoutValidation("Accept", "application/xml;q=0");

        var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "DescribeStoredQueries")]
    public async Task Wfs_DescribeStoredQueries_ReturnsGetFeatureByIdDefinition()
    {
        var response = await _fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=DescribeStoredQueries&VERSION=2.0.0&STOREDQUERY_ID={Uri.EscapeDataString(GetFeatureByIdStoredQueryId)}");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("DescribeStoredQueriesResponse");
        content.Should().Contain($"StoredQueryDescription id=\"{GetFeatureByIdStoredQueryId}\"");
        content.Should().Contain("Parameter name=\"id\" type=\"xsd:string\"");
        content.Should().Contain("QueryExpressionText");
        content.Should().Contain("rid=\"${id}\"");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "DescribeStoredQueries")]
    public async Task Wfs_DescribeStoredQueries_WithExplicitlyRejectedXmlAccept_ReturnsNotAcceptable()
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/wfs?SERVICE=WFS&REQUEST=DescribeStoredQueries&VERSION=2.0.0&STOREDQUERY_ID={Uri.EscapeDataString(GetFeatureByIdStoredQueryId)}");
        request.Headers.TryAddWithoutValidation("Accept", "application/xml;q=0");

        var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    public async Task Wfs_InvalidServiceParam_ReturnsExceptionReport()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WCS&REQUEST=GetCapabilities&VERSION=2.0.0");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("ExceptionReport");
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
    }

    [IntegrationTheory]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    [InlineData("lockId=\"abc123\" releaseAction=\"ALL\"", "lockId")]
    [InlineData("releaseAction=\"SOME\"", "releaseAction")]
    public async Task Wfs_Transaction_WithXmlLockingAttribute_ReturnsExceptionReport(
        string lockingAttributes,
        string expectedLocator)
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        var requestBody = $"""
            <wfs:Transaction service="WFS" version="2.0.0" {lockingAttributes}
                xmlns:wfs="http://www.opengis.net/wfs/2.0" />
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain($"locator=\"{expectedLocator}\"");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_WithExplicitlyRejectedXmlAccept_ReturnsNotAcceptable()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        const string requestBody = """
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0" />
            """;

        using var request = new HttpRequestMessage(HttpMethod.Post, "/wfs")
        {
            Content = new StringContent(requestBody, Encoding.UTF8, "application/xml")
        };
        request.Headers.TryAddWithoutValidation("Accept", "application/xml;q=0");

        var response = await fixture.Client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.NotAcceptable);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_Insert_ReturnsTransactionResponseAndCreatesFeature()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        const string requestBody = """
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:gml="http://www.opengis.net/gml/3.2"
                xmlns:test="http://honua.io/wfs/test">
              <wfs:Insert handle="insert-feature">
                <test:Test_Layer>
                  <test:name>WFS Transaction Insert</test:name>
                  <test:shape>
                    <gml:Point srsName="urn:ogc:def:crs:EPSG::4326">
                      <gml:pos>37.123 -122.456</gml:pos>
                    </gml:Point>
                  </test:shape>
                </test:Test_Layer>
              </wfs:Insert>
            </wfs:Transaction>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("TransactionResponse");
        content.Should().Contain("<wfs:totalInserted>1</wfs:totalInserted>");
        content.Should().Contain("handle=\"insert-feature\"");

        var resourceIdMatch = Regex.Match(content, "rid=\"(?<rid>test\\.Test_Layer\\.\\d+)\"", RegexOptions.CultureInvariant);
        resourceIdMatch.Success.Should().BeTrue(content);
        var resourceId = resourceIdMatch.Groups["rid"].Value;

        var queryResponse = await fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&RESOURCEID={resourceId}");
        var queryContent = await queryResponse.Content.ReadAsStringAsync();

        queryResponse.StatusCode.Should().Be(HttpStatusCode.OK, queryContent);
        queryContent.Should().Contain("WFS Transaction Insert");
        queryContent.Should().Contain(resourceId);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_Insert_WithUnparseableSrsName_ReturnsExceptionReport()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        // A present but unparseable/unsupported srsName on an insert geometry is a
        // transaction failure (OGC exception), not a silent fall back to the layer CRS.
        const string requestBody = """
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:gml="http://www.opengis.net/gml/3.2"
                xmlns:test="http://honua.io/wfs/test">
              <wfs:Insert handle="insert-feature">
                <test:Test_Layer>
                  <test:name>Bad SRS Insert</test:name>
                  <test:shape>
                    <gml:Point srsName="not-a-crs">
                      <gml:pos>37.123 -122.456</gml:pos>
                    </gml:Point>
                  </test:shape>
                </test:Test_Layer>
              </wfs:Insert>
            </wfs:Transaction>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_AllowAnonymousWritePolicy_AllowsInsertWithoutRbac()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        // Per-resource access policy lives on
        // MetadataV2Object.AccessPolicy. Seed it directly via the test fixture.
        fixture.UpdateV2ResourceMetadata(
            WebAppFixture.TestLayerId,
            accessPolicy: new AccessPolicy { AllowAnonymousWrite = true });
        await Task.CompletedTask;

        const string requestBody = """
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:gml="http://www.opengis.net/gml/3.2"
                xmlns:test="http://honua.io/wfs/test">
              <wfs:Insert handle="anonymous-write">
                <test:Test_Layer>
                  <test:name>WFS Anonymous Write Insert</test:name>
                  <test:shape>
                    <gml:Point srsName="urn:ogc:def:crs:EPSG::4326">
                      <gml:pos>37.223 -122.556</gml:pos>
                    </gml:Point>
                  </test:shape>
                </test:Test_Layer>
              </wfs:Insert>
            </wfs:Transaction>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("TransactionResponse");
        content.Should().Contain("<wfs:totalInserted>1</wfs:totalInserted>");
        content.Should().Contain("anonymous-write");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /wfs")]
    public async Task Wfs_Transaction_WithInsertUpdateAndDelete_ReturnsTransactionSummary()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        var updateId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "WFS Transaction Update Target");
        var deleteId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "WFS Transaction Delete Target");

        var requestBody = $$"""
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:fes="http://www.opengis.net/fes/2.0"
                xmlns:gml="http://www.opengis.net/gml/3.2"
                xmlns:test="http://honua.io/wfs/test">
              <wfs:Insert>
                <test:Test_Layer>
                  <test:name>WFS Transaction Mixed Insert</test:name>
                  <test:shape>
                    <gml:Point srsName="urn:ogc:def:crs:EPSG::4326">
                      <gml:pos>37.124 -122.457</gml:pos>
                    </gml:Point>
                  </test:shape>
                </test:Test_Layer>
              </wfs:Insert>
              <wfs:Update typeName="Test_Layer">
                <wfs:Property>
                  <wfs:ValueReference>name</wfs:ValueReference>
                  <wfs:Value>WFS Transaction Updated</wfs:Value>
                </wfs:Property>
                <fes:Filter>
                  <fes:ResourceId rid="test.Test_Layer.{{updateId}}" />
                </fes:Filter>
              </wfs:Update>
              <wfs:Delete typeName="Test_Layer">
                <fes:Filter>
                  <fes:ResourceId rid="test.Test_Layer.{{deleteId}}" />
                </fes:Filter>
              </wfs:Delete>
            </wfs:Transaction>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        var responseBody = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, responseBody);
        responseBody.Should().Contain("TransactionResponse");
        responseBody.Should().Contain("<wfs:totalInserted>1</wfs:totalInserted>");
        responseBody.Should().Contain("<wfs:totalUpdated>1</wfs:totalUpdated>");
        responseBody.Should().Contain("<wfs:totalDeleted>1</wfs:totalDeleted>");

        var updatedFeatureBody = await GetTestLayerFeatureByIdAsync(fixture, updateId);
        updatedFeatureBody.Should().Contain("WFS Transaction Updated");
        var deletedFeatureBody = await GetTestLayerFeatureByIdAsync(fixture, deleteId);
        deletedFeatureBody.Should().Contain("numberMatched=\"0\"");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_WithNamedFeature_UsesApplicationNameWithoutDuplicateGmlName()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&COUNT=1");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("<test:name>Test Feature</test:name>");
        content.Should().NotContain("<gml:name>Test Feature</gml:name>");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_GetFeatureByIdStoredQuery_Kvp_ReturnsSingleFeatureElement()
    {
        var response = await _fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&STOREDQUERY_ID={Uri.EscapeDataString(GetFeatureByIdStoredQueryId)}&ID=test.Test_Layer.1");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/gml+xml");
        content.Should().Contain("<test:Test_Layer");
        content.Should().Contain("gml:id=\"test.Test_Layer.1\"");
        content.Should().Contain("<gml:name>Test Feature</gml:name>");
        content.Should().NotContain("FeatureCollection");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_Post_GetFeature_GetFeatureByIdStoredQuery_ReturnsSingleFeatureElement()
    {
        var requestBody = $$"""
            <wfs:GetFeature service="WFS" version="2.0.0" count="1"
                xmlns:wfs="http://www.opengis.net/wfs/2.0">
              <wfs:StoredQuery id="{{GetFeatureByIdStoredQueryId}}">
                <wfs:Parameter name="id">test.Test_Layer.1</wfs:Parameter>
              </wfs:StoredQuery>
            </wfs:GetFeature>
            """;

        using var content = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await _fixture.Client.PostAsync("/wfs", content);

        var responseBody = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, responseBody);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/gml+xml");
        responseBody.Should().Contain("<test:Test_Layer");
        responseBody.Should().Contain("gml:id=\"test.Test_Layer.1\"");
        responseBody.Should().NotContain("FeatureCollection");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_GetFeatureByIdStoredQuery_UnknownId_Returns404ExceptionReport()
    {
        var response = await _fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&STOREDQUERY_ID={Uri.EscapeDataString(GetFeatureByIdStoredQueryId)}&ID=test.Test_Layer.999999");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.NotFound, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("ExceptionReport");
        content.Should().Contain("exceptionCode=\"NotFound\"");
        content.Should().Contain("locator=\"id\"");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    public async Task Wfs_GetFeature_UnknownStoredQuery_ReturnsInvalidParameterValueException()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&STOREDQUERY_ID=urn:ogc:def:query:OGC-WFS::UnknownQuery&ID=test.Test_Layer.1");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("ExceptionReport");
        content.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        content.Should().Contain("locator=\"storedquery_id\"");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_MultiLayerWithoutRollback_ReturnsTransactionResponseAndCreatesFeatures()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        const string requestBody = """
            <wfs:Transaction service="WFS" version="2.0.0" rollbackOnFailure="false"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:gml="http://www.opengis.net/gml/3.2"
                xmlns:test="http://honua.io/wfs/test">
              <wfs:Insert handle="insert-primary">
                <test:Test_Layer>
                  <test:name>WFS Multi Layer Primary Insert</test:name>
                  <test:shape>
                    <gml:Point srsName="urn:ogc:def:crs:EPSG::4326">
                      <gml:pos>37.101 -122.401</gml:pos>
                    </gml:Point>
                  </test:shape>
                </test:Test_Layer>
              </wfs:Insert>
              <wfs:Insert handle="insert-related">
                <test:Related_Test_Layer_1>
                  <test:name>WFS Multi Layer Related Insert</test:name>
                  <test:related_id>1</test:related_id>
                  <test:shape>
                    <gml:Point srsName="urn:ogc:def:crs:EPSG::4326">
                      <gml:pos>37.202 -122.502</gml:pos>
                    </gml:Point>
                  </test:shape>
                </test:Related_Test_Layer_1>
              </wfs:Insert>
            </wfs:Transaction>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        content.Should().Contain("TransactionResponse");
        content.Should().Contain("<wfs:totalInserted>2</wfs:totalInserted>");
        content.Should().Contain("handle=\"insert-primary\"");
        content.Should().Contain("handle=\"insert-related\"");

        var primaryRidMatch = Regex.Match(content, "rid=\"(?<rid>test\\.Test_Layer\\.\\d+)\"", RegexOptions.CultureInvariant);
        primaryRidMatch.Success.Should().BeTrue(content);
        var relatedRidMatch = Regex.Match(content, "rid=\"(?<rid>test\\.Related_Test_Layer_1\\.\\d+)\"", RegexOptions.CultureInvariant);
        relatedRidMatch.Success.Should().BeTrue(content);

        var primaryRid = primaryRidMatch.Groups["rid"].Value;
        var relatedRid = relatedRidMatch.Groups["rid"].Value;

        var primaryQueryResponse = await fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&RESOURCEID={primaryRid}");
        var primaryQueryContent = await primaryQueryResponse.Content.ReadAsStringAsync();
        primaryQueryResponse.StatusCode.Should().Be(HttpStatusCode.OK, primaryQueryContent);
        primaryQueryContent.Should().Contain("WFS Multi Layer Primary Insert");

        var relatedQueryResponse = await fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Related_Test_Layer_1&RESOURCEID={relatedRid}");
        var relatedQueryContent = await relatedQueryResponse.Content.ReadAsStringAsync();
        relatedQueryResponse.StatusCode.Should().Be(HttpStatusCode.OK, relatedQueryContent);
        relatedQueryContent.Should().Contain("WFS Multi Layer Related Insert");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_UpdateGmlNameXPathReference_UpdatesStoredQueryResult()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        var featureId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "WFS XPath Name Original");

        var requestBody = $$"""
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:fes="http://www.opengis.net/fes/2.0">
              <wfs:Update typeName="Test_Layer">
                <wfs:Property>
                  <wfs:ValueReference>gml:name[1]</wfs:ValueReference>
                  <wfs:Value>WFS XPath Name Updated</wfs:Value>
                </wfs:Property>
                <fes:Filter>
                  <fes:ResourceId rid="test.Test_Layer.{{featureId}}" />
                </fes:Filter>
              </wfs:Update>
            </wfs:Transaction>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("<wfs:totalUpdated>1</wfs:totalUpdated>");

        var queryResponse = await fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&STOREDQUERY_ID={Uri.EscapeDataString(GetFeatureByIdStoredQueryId)}&ID=test.Test_Layer.{featureId}");
        var queryContent = await queryResponse.Content.ReadAsStringAsync();

        queryResponse.StatusCode.Should().Be(HttpStatusCode.OK, queryContent);
        queryContent.Should().Contain("<test:Test_Layer");
        queryContent.Should().Contain("<gml:name>WFS XPath Name Updated</gml:name>");
        queryContent.Should().NotContain("FeatureCollection");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_Replace_ReturnsReplaceSummaryAndUpdatesFeature()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        var featureId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "WFS Replace Original");
        var reader = fixture.GetService<IFeatureReader>();
        var original = (await reader.GetAsync(WebAppFixture.TestLayerId, featureId))!.Value;
        await fixture.GetService<IFeatureWriter>().UpdateAsync(WebAppFixture.TestLayerId,
            original with
            {
                Geometry = new WKBWriter().Write(new Point(-157.8, 21.3) { SRID = 4326 }),
                Attributes = original.Attributes.SetItem("population", 12345L)
            });
        var replacementIdentifier = Guid.NewGuid().ToString();

        var requestBody = $$"""
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:fes="http://www.opengis.net/fes/2.0"
                xmlns:gml="http://www.opengis.net/gml/3.2"
                xmlns:test="http://honua.io/wfs/test">
              <wfs:Replace>
                <test:Test_Layer gml:id="test.Test_Layer.{{featureId}}">
                  <gml:description>WFS Replace Description</gml:description>
                  <gml:identifier>{{replacementIdentifier}}</gml:identifier>
                  <gml:name>WFS Replace Name</gml:name>
                  <test:name>WFS Replace Name</test:name>
                </test:Test_Layer>
                <fes:Filter>
                  <fes:ResourceId rid="test.Test_Layer.{{featureId}}" />
                </fes:Filter>
              </wfs:Replace>
            </wfs:Transaction>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("<wfs:totalReplaced>1</wfs:totalReplaced>");
        content.Should().Contain("<wfs:ReplaceResults>");
        content.Should().Contain($"rid=\"test.Test_Layer.{featureId}\"");

        await using var connection = await fixture.Postgres.GetConnectionAsync(fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT NOT (attributes ? 'population') AND geometry IS NULL FROM features WHERE layer_id = @layerId AND objectid = @objectId";
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("objectId", featureId);
        (await command.ExecuteScalarAsync()).Should().Be(true);

        var queryResponse = await fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&STOREDQUERY_ID={Uri.EscapeDataString(GetFeatureByIdStoredQueryId)}&ID=test.Test_Layer.{featureId}");
        var queryContent = await queryResponse.Content.ReadAsStringAsync();

        queryResponse.StatusCode.Should().Be(HttpStatusCode.OK, queryContent);
        queryContent.Should().Contain("<test:Test_Layer");
        queryContent.Should().Contain("WFS Replace Name");
        queryContent.Should().Contain("WFS Replace Description");
        // gml:identifier is gml:CodeWithAuthorityType; codeSpace is mandatory. When the transaction
        // omits an authority the serializer falls back to the feature namespace URI so the emitted
        // GML remains schema-valid.
        queryContent.Should().Contain(
            $"<gml:identifier codeSpace=\"{WebAppFixture.TestWfsNamespaceUri}\">{replacementIdentifier}</gml:identifier>");
        queryContent.Should().NotContain("FeatureCollection");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_Replace_RoundTripsGmlDescriptionAndIdentifierCodeSpace()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        // Mirrors the WFS 2.0 ETS ReplaceTests flow: the harness replaces a feature with
        // standard gml:description / gml:identifier properties (the identifier carrying a CITE
        // codeSpace) and then asserts they survive a GetFeatureById read-back. gml:identifier is
        // gml:CodeWithAuthorityType, so the codeSpace authority must round-trip too.
        var featureId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "WFS Replace CodeSpace Original");
        var replacementIdentifier = Guid.NewGuid().ToString();
        const string codeSpace = "http://cite.opengeospatial.org/";

        var requestBody = $$"""
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:fes="http://www.opengis.net/fes/2.0"
                xmlns:gml="http://www.opengis.net/gml/3.2"
                xmlns:test="http://honua.io/wfs/test">
              <wfs:Replace>
                <test:Test_Layer gml:id="test.Test_Layer.{{featureId}}">
                  <gml:description>Lorem ipsum dolor sit amet.</gml:description>
                  <gml:identifier codeSpace="{{codeSpace}}">{{replacementIdentifier}}</gml:identifier>
                  <gml:name>WFS Replace CodeSpace Name</gml:name>
                  <test:name>WFS Replace CodeSpace Name</test:name>
                </test:Test_Layer>
                <fes:Filter>
                  <fes:ResourceId rid="test.Test_Layer.{{featureId}}" />
                </fes:Filter>
              </wfs:Replace>
            </wfs:Transaction>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("<wfs:totalReplaced>1</wfs:totalReplaced>");

        var queryResponse = await fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&STOREDQUERY_ID={Uri.EscapeDataString(GetFeatureByIdStoredQueryId)}&ID=test.Test_Layer.{featureId}");
        var queryContent = await queryResponse.Content.ReadAsStringAsync();

        queryResponse.StatusCode.Should().Be(HttpStatusCode.OK, queryContent);
        queryContent.Should().Contain("<gml:description>Lorem ipsum dolor sit amet.</gml:description>");
        queryContent.Should().Contain(
            $"<gml:identifier codeSpace=\"{codeSpace}\">{replacementIdentifier}</gml:identifier>");
        queryContent.Should().NotContain("FeatureCollection");
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_Delete_DeletedFeatureStoredQueryReturns404ExceptionReport()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        var featureId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "WFS Delete Target");

        var requestBody = $$"""
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:fes="http://www.opengis.net/fes/2.0">
              <wfs:Delete typeName="Test_Layer">
                <fes:Filter>
                  <fes:ResourceId rid="test.Test_Layer.{{featureId}}" />
                </fes:Filter>
              </wfs:Delete>
            </wfs:Transaction>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("<wfs:totalDeleted>1</wfs:totalDeleted>");

        var queryResponse = await fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&STOREDQUERY_ID={Uri.EscapeDataString(GetFeatureByIdStoredQueryId)}&ID=test.Test_Layer.{featureId}");
        var queryContent = await queryResponse.Content.ReadAsStringAsync();

        queryResponse.StatusCode.Should().Be(HttpStatusCode.NotFound, queryContent);
        queryResponse.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        queryContent.Should().Contain("ExceptionReport");
        queryContent.Should().Contain("exceptionCode=\"NotFound\"");
        queryContent.Should().Contain("locator=\"id\"");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_UpdateBoundedBy_WithInvalidValue_ReturnsInvalidValueException()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        var updateId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "WFS BoundedBy Target");

        var requestBody = $$"""
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:fes="http://www.opengis.net/fes/2.0"
                xmlns:kml="http://www.opengis.net/kml/2.2">
              <wfs:Update typeName="Test_Layer">
                <wfs:Property>
                  <wfs:ValueReference>gml:boundedBy</wfs:ValueReference>
                  <wfs:Value>
                    <kml:Point>
                      <kml:coordinates>-122.456,37.123</kml:coordinates>
                    </kml:Point>
                  </wfs:Value>
                </wfs:Property>
                <fes:Filter>
                  <fes:ResourceId rid="test.Test_Layer.{{updateId}}" />
                </fes:Filter>
              </wfs:Update>
            </wfs:Transaction>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, content);
        content.Should().Contain("ExceptionReport");
        content.Should().Contain("exceptionCode=\"InvalidValue\"");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetCapabilities")]
    public async Task Wfs_Post_GetCapabilities_ReturnsXml()
    {
        // WFS dispatcher binds parameters from query string; POST body is for XML payloads.
        var response = await _fixture.Client.PostAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0", null);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("WFS_Capabilities");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetCapabilities")]
    public async Task Wfs_Post_GetCapabilities_XmlBody_ReturnsXml()
    {
        const string requestBody = """
            <wfs:GetCapabilities service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0" />
            """;

        using var content = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await _fixture.Client.PostAsync("/wfs", content);

        var responseBody = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, responseBody);
        responseBody.Should().Contain("WFS_Capabilities");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /wfs")]
    public async Task Wfs_Post_InvalidXmlBody_ReturnsSanitizedExceptionReport()
    {
        const string requestBody = """
            <wfs:GetCapabilities service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0">
            """;

        using var content = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await _fixture.Client.PostAsync("/wfs", content);

        var responseBody = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, responseBody);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        responseBody.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        responseBody.Should().Contain("Invalid WFS XML request body.");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /wfs")]
    public async Task Wfs_Post_XmlBodyWithDtd_ReturnsSanitizedExceptionReport()
    {
        const string requestBody = """
            <!DOCTYPE wfs:GetCapabilities [
              <!ENTITY xxe SYSTEM "file:///etc/passwd">
            ]>
            <wfs:GetCapabilities service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0" />
            """;

        using var content = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await _fixture.Client.PostAsync("/wfs", content);

        var responseBody = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, responseBody);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/xml");
        responseBody.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        responseBody.Should().Contain("Invalid WFS XML request body.");
        responseBody.Should().NotContain("/etc/passwd");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_Post_GetFeature_WithMultipleQueries_ReturnsFeatureCollection()
    {
        const string requestBody = """
            <wfs:GetFeature service="WFS" version="2.0.0" outputFormat="application/geo+json" count="100"
                xmlns:wfs="http://www.opengis.net/wfs/2.0">
              <wfs:Query typeNames="Test_Layer">
                <wfs:PropertyName>name</wfs:PropertyName>
              </wfs:Query>
              <wfs:Query typeNames="Test_Layer">
                <wfs:PropertyName>category</wfs:PropertyName>
              </wfs:Query>
            </wfs:GetFeature>
            """;

        using var content = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await _fixture.Client.PostAsync("/wfs", content);

        var responseBody = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, responseBody);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/geo+json");

        using var document = JsonDocument.Parse(responseBody);
        var features = document.RootElement.GetProperty("features").EnumerateArray().ToArray();
        features.Any(feature =>
        {
            var properties = feature.GetProperty("properties");
            return properties.TryGetProperty("name", out _) &&
                   !properties.TryGetProperty("category", out _);
        }).Should().BeTrue();
        features.Any(feature =>
        {
            var properties = feature.GetProperty("properties");
            return properties.TryGetProperty("category", out _) &&
                   !properties.TryGetProperty("name", out _);
        }).Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_Post_GetFeature_QueryWithoutTypeNames_ReturnsExceptionReport()
    {
        const string requestBody = """
            <wfs:GetFeature service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0">
              <wfs:Query />
            </wfs:GetFeature>
            """;

        using var content = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await _fixture.Client.PostAsync("/wfs", content);

        var responseBody = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, responseBody);
        responseBody.Should().Contain("exceptionCode=\"MissingParameterValue\"");
        responseBody.Should().Contain("locator=\"typeNames\"");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_Post_GetFeature_WithXmlSortBy_AppliesQuerySortOrder()
    {
        const string requestBody = """
            <wfs:GetFeature service="WFS" version="2.0.0" outputFormat="application/geo+json" count="1"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:fes="http://www.opengis.net/fes/2.0">
              <wfs:Query typeNames="Test_Layer">
                <fes:SortBy>
                  <fes:SortProperty>
                    <fes:ValueReference>objectid</fes:ValueReference>
                    <fes:SortOrder>DESC</fes:SortOrder>
                  </fes:SortProperty>
                </fes:SortBy>
              </wfs:Query>
            </wfs:GetFeature>
            """;

        using var content = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await _fixture.Client.PostAsync("/wfs", content);

        var responseBody = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, responseBody);
        using var document = JsonDocument.Parse(responseBody);
        var feature = document.RootElement.GetProperty("features").EnumerateArray().Single();
        feature.GetProperty("id").GetString().Should().EndWith(".5");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_Post_GetFeature_AfterTimePeriodWithUtcZ_ReturnsLaterFeatures()
    {
        const string requestBody = """
            <wfs:GetFeature service="WFS" version="2.0.0" outputFormat="application/geo+json" count="10"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:fes="http://www.opengis.net/fes/2.0"
                xmlns:gml="http://www.opengis.net/gml/3.2">
              <wfs:Query typeNames="Test_Layer">
                <fes:Filter>
                  <fes:After>
                    <fes:ValueReference>timestamp</fes:ValueReference>
                    <gml:TimePeriod>
                      <gml:beginPosition>2023-01-01T00:00:00Z</gml:beginPosition>
                      <gml:endPosition>2023-01-10T00:00:00Z</gml:endPosition>
                    </gml:TimePeriod>
                  </fes:After>
                </fes:Filter>
              </wfs:Query>
            </wfs:GetFeature>
            """;

        using var content = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await _fixture.Client.PostAsync("/wfs", content);

        var responseBody = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, responseBody);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/geo+json");

        var names = ReadGeoJsonFeatureNames(responseBody);
        names.Should().Contain("Third Feature");
        names.Should().Contain("Fifth Feature");
        names.Should().NotContain("Test Feature");
        names.Should().NotContain("Another Feature");
        names.Should().NotContain("Fourth Feature");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_Post_GetFeature_BeforeTimePeriodWithUtcZ_ReturnsEarlierFeatures()
    {
        const string requestBody = """
            <wfs:GetFeature service="WFS" version="2.0.0" outputFormat="application/geo+json" count="10"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:fes="http://www.opengis.net/fes/2.0"
                xmlns:gml="http://www.opengis.net/gml/3.2">
              <wfs:Query typeNames="Test_Layer">
                <fes:Filter>
                  <fes:Before>
                    <fes:ValueReference>timestamp</fes:ValueReference>
                    <gml:TimePeriod>
                      <gml:beginPosition>2023-01-10T00:00:00Z</gml:beginPosition>
                      <gml:endPosition>2023-01-31T00:00:00Z</gml:endPosition>
                    </gml:TimePeriod>
                  </fes:Before>
                </fes:Filter>
              </wfs:Query>
            </wfs:GetFeature>
            """;

        using var content = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await _fixture.Client.PostAsync("/wfs", content);

        var responseBody = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, responseBody);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/geo+json");

        var names = ReadGeoJsonFeatureNames(responseBody);
        names.Should().Contain("Test Feature");
        names.Should().Contain("Another Feature");
        names.Should().Contain("Fourth Feature");
        names.Should().NotContain("Third Feature");
        names.Should().NotContain("Fifth Feature");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    public async Task Wfs_GetPropertyValue_WithGeoJsonOutput_ReturnsFeatureCollection()
    {
        const string outputFormat = "application/geo%2Bjson";
        var response = await _fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetPropertyValue&VERSION=2.0.0&TYPENAMES=Test_Layer&VALUEREFERENCE=name&OUTPUTFORMAT={outputFormat}&COUNT=1");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/geo+json");

        using var document = JsonDocument.Parse(content);
        document.RootElement.GetProperty("type").GetString().Should().Be("FeatureCollection");
        var features = document.RootElement.GetProperty("features");
        features.GetArrayLength().Should().Be(1);

        var feature = features[0];
        feature.GetProperty("id").GetString().Should().StartWith("test.Test_Layer.");
        var properties = feature.GetProperty("properties");
        properties.GetProperty("name").GetString().Should().NotBeNullOrWhiteSpace();
        properties.TryGetProperty("id", out _).Should().BeFalse();
        properties.TryGetProperty("objectid", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    public async Task Wfs_GetPropertyValue_GeometryWithCrs84_RelabelsGeometrySrsName()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetPropertyValue&VERSION=2.0.0&TYPENAMES=Test_Layer" +
            "&VALUEREFERENCE=geometry&SRSNAME=urn:ogc:def:crs:OGC:1.3:CRS84&COUNT=1");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("srsName=\"urn:ogc:def:crs:OGC:1.3:CRS84\"");
        content.Should().NotContain("srsName=\"urn:ogc:def:crs:EPSG::4326\"");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    public async Task Wfs_GetPropertyValue_WithLocalResolve_ReturnsValueCollection()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetPropertyValue&VERSION=2.0.0&TYPENAMES=Test_Layer&VALUEREFERENCE=name&RESOLVE=local");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("ValueCollection");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    public async Task Wfs_Post_GetPropertyValue_WithResolveDepth_ReturnsExceptionReport()
    {
        const string requestBody = """
            <wfs:GetPropertyValue service="WFS" version="2.0.0" valueReference="name" resolveDepth="1"
                xmlns:wfs="http://www.opengis.net/wfs/2.0">
              <wfs:Query typeNames="Test_Layer" />
            </wfs:GetPropertyValue>
            """;

        using var content = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await _fixture.Client.PostAsync("/wfs", content);

        var responseBody = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, responseBody);
        responseBody.Should().Contain("exceptionCode=\"InvalidParameterValue\"");
        responseBody.Should().Contain("locator=\"resolveDepth\"");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    public async Task Wfs_Post_GetPropertyValue_XmlBody_ReturnsValueCollection()
    {
        const string requestBody = """
            <wfs:GetPropertyValue service="WFS" version="2.0.0" valueReference="name"
                xmlns:wfs="http://www.opengis.net/wfs/2.0">
              <wfs:Query typeNames="Test_Layer" />
            </wfs:GetPropertyValue>
            """;

        using var content = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await _fixture.Client.PostAsync("/wfs", content);

        var responseBody = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, responseBody);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/gml+xml");
        responseBody.Should().Contain("ValueCollection");
    }

    private static void AssertFalseConstraintDoesNotAdvertiseTrue(XDocument document, string name)
    {
        var constraint = document
            .Descendants()
            .Single(element => element.Name.LocalName == "Constraint" &&
                               element.Attribute("name")?.Value == name);

        constraint.Descendants()
            .Where(element => element.Name.LocalName == "DefaultValue")
            .Select(element => element.Value.Trim())
            .Should()
            .ContainSingle()
            .Which
            .Should()
            .Be("FALSE");

        var allowedValues = constraint
            .Descendants()
            .Where(element => element.Name.LocalName == "Value")
            .Select(element => element.Value.Trim())
            .ToArray();

        allowedValues.Should().Contain("FALSE");
        allowedValues.Should().NotContain("TRUE");
    }

    private static void AssertTrueConstraintAdvertisesDefault(XDocument document, string name)
    {
        var constraint = document
            .Descendants()
            .Single(element => element.Name.LocalName == "Constraint" &&
                               element.Attribute("name")?.Value == name);

        constraint.Descendants()
            .Where(element => element.Name.LocalName == "DefaultValue")
            .Select(element => element.Value.Trim())
            .Should()
            .ContainSingle()
            .Which
            .Should()
            .Be("TRUE");

        var allowedValues = constraint
            .Descendants()
            .Where(element => element.Name.LocalName == "Value")
            .Select(element => element.Value.Trim())
            .ToArray();

        allowedValues.Should().Contain("TRUE");
        allowedValues.Should().Contain("FALSE");
    }


    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_Delete_ZeroMatchFilter_ReturnsSuccessWithZeroDeleted()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        const string requestBody = """
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:fes="http://www.opengis.net/fes/2.0">
              <wfs:Delete typeName="Test_Layer">
                <fes:Filter>
                  <fes:ResourceId rid="test.Test_Layer.999999999" />
                </fes:Filter>
              </wfs:Delete>
            </wfs:Transaction>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        var content = await response.Content.ReadAsStringAsync();
        // Must be 200, not 400 — zero-match is a valid no-op per ISO 19142 §15.2.5.3.
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("TransactionResponse");
        content.Should().Contain("<wfs:totalDeleted>0</wfs:totalDeleted>");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_Update_ZeroMatchFilter_ReturnsSuccessWithZeroUpdated()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        const string requestBody = """
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:fes="http://www.opengis.net/fes/2.0">
              <wfs:Update typeName="Test_Layer">
                <wfs:Property>
                  <wfs:ValueReference>name</wfs:ValueReference>
                  <wfs:Value>should-not-be-written</wfs:Value>
                </wfs:Property>
                <fes:Filter>
                  <fes:ResourceId rid="test.Test_Layer.999999999" />
                </fes:Filter>
              </wfs:Update>
            </wfs:Transaction>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("TransactionResponse");
        content.Should().Contain("<wfs:totalUpdated>0</wfs:totalUpdated>");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_MultiLayer_DefaultRollbackOnFailure_CommitsEveryLayer()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        // rollbackOnFailure defaults to true when the attribute is omitted (ISO 19142 §15.2.5.2).
        const string requestBody = """
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:gml="http://www.opengis.net/gml/3.2"
                xmlns:test="http://honua.io/wfs/test">
              <wfs:Insert handle="insert-primary">
                <test:Test_Layer>
                  <test:name>BH009 Primary Layer Feature</test:name>
                  <test:shape>
                    <gml:Point srsName="urn:ogc:def:crs:EPSG::4326">
                      <gml:pos>37.150 -122.450</gml:pos>
                    </gml:Point>
                  </test:shape>
                </test:Test_Layer>
              </wfs:Insert>
              <wfs:Insert handle="insert-related">
                <test:Related_Test_Layer_1>
                  <test:name>BH009 Related Layer Feature</test:name>
                  <test:related_id>1</test:related_id>
                  <test:shape>
                    <gml:Point srsName="urn:ogc:def:crs:EPSG::4326">
                      <gml:pos>37.250 -122.550</gml:pos>
                    </gml:Point>
                  </test:shape>
                </test:Related_Test_Layer_1>
              </wfs:Insert>
            </wfs:Transaction>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("TransactionResponse");
        content.Should().Contain("<wfs:totalInserted>2</wfs:totalInserted>");
        content.Should().Contain("handle=\"insert-primary\"");
        content.Should().Contain("handle=\"insert-related\"");

        var primaryRidMatch = Regex.Match(
            content,
            "rid=\"(?<rid>test\\.Test_Layer\\.\\d+)\"",
            RegexOptions.CultureInvariant);
        var relatedRidMatch = Regex.Match(
            content,
            "rid=\"(?<rid>test\\.Related_Test_Layer_1\\.\\d+)\"",
            RegexOptions.CultureInvariant);
        primaryRidMatch.Success.Should().BeTrue(content);
        relatedRidMatch.Success.Should().BeTrue(content);

        var primaryRid = primaryRidMatch.Groups["rid"].Value;
        var relatedRid = relatedRidMatch.Groups["rid"].Value;

        var primary = await fixture.Client.GetStringAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&RESOURCEID={primaryRid}");
        var related = await fixture.Client.GetStringAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Related_Test_Layer_1&RESOURCEID={relatedRid}");
        primary.Should().Contain("BH009 Primary Layer Feature");
        related.Should().Contain("BH009 Related Layer Feature");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_XmlQueryWithFilter_PagingNextLinkPreservesFilter()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        // Insert two features with the same distinctive name so both match the filter and
        // COUNT=1 forces a next-page link.
        const string marker = "BH010PagingFilter";
        await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, $"{marker} A");
        await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, $"{marker} B");

        var requestBody = $"""
            <wfs:GetFeature service="WFS" version="2.0.0" count="1"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:fes="http://www.opengis.net/fes/2.0">
              <wfs:Query typeNames="Test_Layer">
                <fes:Filter>
                  <fes:PropertyIsLike wildCard="%" singleChar="_" escapeChar="\\">
                    <fes:ValueReference>name</fes:ValueReference>
                    <fes:Literal>{marker}%</fes:Literal>
                  </fes:PropertyIsLike>
                </fes:Filter>
              </wfs:Query>
            </wfs:GetFeature>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        // Parse the XML response; wfs:FeatureCollection must have a 'next' attribute that
        // includes the FILTER parameter so page 2 still applies the same predicate.
        var doc = XDocument.Parse(content);
        var featureCollection = doc.Root;
        featureCollection.Should().NotBeNull();

        var nextAttribute = featureCollection!
            .Attributes()
            .FirstOrDefault(a => string.Equals(a.Name.LocalName, "next", StringComparison.OrdinalIgnoreCase));
        nextAttribute.Should().NotBeNull("a second page exists so a 'next' paging link must be present");

        var nextHref = nextAttribute!.Value;
        nextHref.Should().Contain("FILTER", "the paging link must carry the original per-query filter");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_MultiQueryPagingNextLinkCanBeFollowed()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        const string firstMarker = "BH0169PagingFirst";
        const string secondMarker = "BH0169PagingSecond";
        await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, firstMarker);
        await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, secondMarker);

        var requestBody = $$"""
            <wfs:GetFeature service="WFS" version="2.0.0" count="1"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:fes="http://www.opengis.net/fes/2.0">
              <wfs:Query typeNames="Test_Layer">
                <wfs:PropertyName>name</wfs:PropertyName>
                <fes:Filter><fes:PropertyIsLike wildCard="%" singleChar="_" escapeChar="\\">
                  <fes:ValueReference>name</fes:ValueReference><fes:Literal>{{firstMarker}}</fes:Literal>
                </fes:PropertyIsLike></fes:Filter>
              </wfs:Query>
              <wfs:Query typeNames="Test_Layer">
                <wfs:PropertyName>name</wfs:PropertyName>
                <fes:Filter><fes:PropertyIsLike wildCard="%" singleChar="_" escapeChar="\\">
                  <fes:ValueReference>name</fes:ValueReference><fes:Literal>{{secondMarker}}</fes:Literal>
                </fes:PropertyIsLike></fes:Filter>
              </wfs:Query>
            </wfs:GetFeature>
            """;
        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        var document = XDocument.Parse(content);
        var nextHref = document.Root?.Attributes()
            .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "next", StringComparison.OrdinalIgnoreCase))?.Value
            ?? throw new InvalidOperationException(content);
        nextHref.Should().Contain("%3B", "per-query FILTER values must be encoded as a KVP multi-query list");

        var nextResponse = await fixture.Client.GetAsync(new Uri(nextHref).PathAndQuery);
        var nextContent = await nextResponse.Content.ReadAsStringAsync();
        nextResponse.StatusCode.Should().Be(HttpStatusCode.OK, nextContent);
        XNamespace featureNamespace = WebAppFixture.TestWfsNamespaceUri;
        var returnedNames = XDocument.Parse(nextContent)
            .Descendants(featureNamespace + "name")
            .Select(element => element.Value)
            .ToArray();
        returnedNames.Should().Contain(secondMarker).And.NotContain(firstMarker);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_Insert_3dGmlPosList_EvenVertexCount_StoresCorrectGeometry()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        fixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, spatial: new MetadataV2ObjectSpatial
        {
            SpatialReference = MetadataV2SpatialReference.Wgs84,
            GeometryType = MetadataV2GeometryType.LineString,
            PrimaryGeometryField = "shape",
            SupportedCrs = [MetadataV2SpatialReference.Wgs84]
        });

        // A two-vertex 3D LineString has six ordinates: x1 y1 z1 x2 y2 z2.
        const string requestBody = """
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:gml="http://www.opengis.net/gml/3.2"
                xmlns:test="http://honua.io/wfs/test">
              <wfs:Insert handle="insert-3d-line">
                <test:Test_Layer>
                  <test:name>BH011 3D LineString</test:name>
                  <test:shape>
                    <gml:LineString srsName="urn:ogc:def:crs:EPSG::4326" srsDimension="3">
                      <gml:posList srsDimension="3">37.1 -122.1 10.0 37.2 -122.2 20.0</gml:posList>
                    </gml:LineString>
                  </test:shape>
                </test:Test_Layer>
              </wfs:Insert>
            </wfs:Transaction>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        var content = await response.Content.ReadAsStringAsync();
        // The three-dimensional transaction must preserve its geometry.
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("TransactionResponse");
        content.Should().Contain("<wfs:totalInserted>1</wfs:totalInserted>");

        // Retrieve the feature and verify the geometry is a 2-vertex LineString, not 3.
        var ridMatch = Regex.Match(content, "rid=\"(?<rid>test\\.Test_Layer\\.\\d+)\"", RegexOptions.CultureInvariant);
        ridMatch.Success.Should().BeTrue(content);
        var rid = ridMatch.Groups["rid"].Value;

        var queryResponse = await fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&RESOURCEID={rid}&OUTPUTFORMAT=application%2Fjson");
        var queryContent = await queryResponse.Content.ReadAsStringAsync();
        queryResponse.StatusCode.Should().Be(HttpStatusCode.OK, queryContent);

        using var json = JsonDocument.Parse(queryContent);
        var coordinates = json.RootElement
            .GetProperty("features")[0]
            .GetProperty("geometry")
            .GetProperty("coordinates");

        // Check the stored vertex order as well as the one GeoJSON returns.
        var featureId = long.Parse(rid.AsSpan("test.Test_Layer.".Length), System.Globalization.CultureInfo.InvariantCulture);
        var stored = await fixture.GetService<IFeatureReader>().GetAsync(WebAppFixture.TestLayerId, featureId);
        stored.Should().NotBeNull();
        var storedLine = new WKBReader().Read(stored!.Value.Geometry)
            .Should().BeOfType<LineString>().Subject;
        storedLine.NumPoints.Should().Be(2);
        storedLine.GetCoordinateN(0).X.Should().BeApproximately(-122.1, 1e-9);
        storedLine.GetCoordinateN(0).Y.Should().BeApproximately(37.1, 1e-9);
        storedLine.GetCoordinateN(1).X.Should().BeApproximately(-122.2, 1e-9);
        storedLine.GetCoordinateN(1).Y.Should().BeApproximately(37.2, 1e-9);

        coordinates.GetArrayLength().Should().Be(2,
            "a 3D GML posList with 2 vertices must produce a 2-point LineString, not 3");
        var returnedVertices = coordinates.EnumerateArray()
            .Select(coordinate => (X: coordinate[0].GetDouble(), Y: coordinate[1].GetDouble()))
            .ToArray();
        returnedVertices[0].X.Should().BeApproximately(-122.1, 1e-9, queryContent);
        returnedVertices[0].Y.Should().BeApproximately(37.1, 1e-9, queryContent);
        returnedVertices[1].X.Should().BeApproximately(-122.2, 1e-9, queryContent);
        returnedVertices[1].Y.Should().BeApproximately(37.2, 1e-9, queryContent);
    }

    private static string?[] ReadGeoJsonFeatureNames(string responseBody)
    {
        using var document = JsonDocument.Parse(responseBody);
        return document.RootElement
            .GetProperty("features")
            .EnumerateArray()
            .Select(feature => feature.GetProperty("properties").GetProperty("name").GetString())
            .ToArray();
    }


    // An invalid FES 2.0 filter in a WFS-T transaction must return
    // 400 InvalidParameterValue.
    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_Delete_WithInvalidFesFilter_ReturnsBadRequest()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        const string requestBody = """
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:fes="http://www.opengis.net/fes/2.0">
              <wfs:Delete typeName="Test_Layer">
                <fes:Filter>
                  <fes:PropertyIsEqualTo>
                    <fes:ValueReference>%%%INVALID%%%</fes:ValueReference>
                    <fes:Literal>boom</fes:Literal>
                    <fes:UnknownElement/>
                  </fes:PropertyIsEqualTo>
                </fes:Filter>
              </wfs:Delete>
            </wfs:Transaction>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "an unparseable FES 2.0 filter must produce 400, not 500");
    }

    // Reject an empty WFS-T Delete filter with 400 to prevent an unbounded delete.
    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_Delete_WithEmptyFesFilter_ReturnsBadRequest()
    {
        await using var fixture = await StartIsolatedApplicationAsync();
        const string requestBody = """
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:fes="http://www.opengis.net/fes/2.0">
              <wfs:Delete typeName="Test_Layer">
                <fes:Filter/>
              </wfs:Delete>
            </wfs:Transaction>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "an empty <fes:Filter/> must be rejected with 400, not treated as a match-all");
    }

}
