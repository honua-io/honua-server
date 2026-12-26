// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Geometries;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.SharedCaching;
using Honua.Protocols.Ogc.Shared;
using Honua.ServiceDefaults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using NetTopologySuite.Geometries;
using Honua.Infrastructure.Rendering;

using Honua.Core.Features.Metadata.Services;

namespace Honua.Protocols.Ogc.Classic.Wcs20;

internal sealed partial class Wcs20Handler
{
    private static XDocument BuildCapabilitiesDocument(
        HttpContext context,
        CoverageListResult catalog,
        IReadOnlyList<string> supportedCrsUris,
        IReadOnlySet<string>? sections)
    {
        var coverages = catalog.Coverages;
        var metadata = catalog.Metadata ?? new MetadataV2ObjectMetadata();
        var rootChildren = new List<object>();

        if (IncludesSection(sections, "ServiceIdentification"))
        {
            rootChildren.Add(new XElement(Ows + "ServiceIdentification",
                new XElement(Ows + "Title", metadata.Title ?? "Honua WCS 2.0.1"),
                new XElement(Ows + "Abstract", metadata.Description ?? string.Empty),
                CatalogCapabilitiesXml.Keywords(metadata, Ows),
                new XElement(Ows + "ServiceType", "WCS"),
                new XElement(Ows + "ServiceTypeVersion", Wcs20Utilities.Version),
                new XElement(Ows + "Profile", "http://www.opengis.net/spec/WCS_protocol-binding_get-kvp/1.0"),
                new XElement(Ows + "Fees", metadata.Fees ?? string.Empty),
                new XElement(Ows + "AccessConstraints", metadata.AccessConstraints ?? string.Empty)));
        }

        if (IncludesSection(sections, "ServiceProvider"))
        {
            rootChildren.Add(CatalogCapabilitiesXml.Provider(metadata, Ows));
        }

        if (IncludesSection(sections, "OperationsMetadata"))
        {
            rootChildren.Add(BuildOperationsMetadata(context));
        }

        if (IncludesSection(sections, "ServiceMetadata"))
        {
            var serviceMetadataChildren = new List<object>
            {
                new XElement(Wcs + "formatSupported", Wcs20Utilities.TiffContentType),
                new XElement(Wcs + "formatSupported", Wcs20Utilities.PngContentType),
                new XElement(Wcs + "formatSupported", Wcs20Utilities.JpegContentType),
            };

            // WCS 2.0 CRS extension (OGC 11-053r1): advertise the transformable
            // output/subsetting CRS values inside the ServiceMetadata Extension slot.
            // wcsAll.xsd models Extension as xs:any, so this is purely additive and
            // keeps the document valid for the WCS core ETS. The CRS-extension
            // conformance class itself is deliberately NOT advertised (no ows:Profile
            // or OperationsMetadata entry) — advertisement values only.
            if (supportedCrsUris.Count > 0)
            {
                serviceMetadataChildren.Add(new XElement(Wcs + "Extension",
                    supportedCrsUris.Select(uri => new XElement(Crs + "crsSupported", uri))));
            }

            rootChildren.Add(new XElement(Wcs + "ServiceMetadata", serviceMetadataChildren));
        }

        if (IncludesSection(sections, "Contents"))
        {
            rootChildren.Add(new XElement(Wcs + "Contents",
                coverages.Select(BuildCoverageSummary)));
        }

        return new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(Wcs + "Capabilities",
                RootNamespaceAttributes(),
                new XAttribute("version", Wcs20Utilities.Version),
                new XAttribute(Xsi + "schemaLocation",
                    $"{Wcs20Utilities.WcsNamespace} http://schemas.opengis.net/wcs/2.0/wcsAll.xsd"),
                rootChildren));
    }

    private static XElement BuildOperationsMetadata(HttpContext context)
    {
        var endpoint = GetCurrentEndpointUrl(context);
        return new XElement(Ows + "OperationsMetadata",
            BuildOperation(Wcs20Utilities.Operations.GetCapabilities, endpoint,
                BuildAllowedValuesParameter("AcceptVersions", Wcs20Utilities.Version),
                BuildAllowedValuesParameter("AcceptFormats", Wcs20Utilities.XmlContentType, "text/xml")),
            BuildOperation(Wcs20Utilities.Operations.DescribeCoverage, endpoint,
                BuildAnyValueParameter(Wcs20Utilities.Parameters.CoverageId)),
            BuildOperation(Wcs20Utilities.Operations.GetCoverage, endpoint,
                BuildAnyValueParameter(Wcs20Utilities.Parameters.CoverageId),
                BuildAllowedValuesParameter(
                    Wcs20Utilities.Parameters.Format,
                    Wcs20Utilities.TiffContentType,
                    Wcs20Utilities.PngContentType,
                    Wcs20Utilities.JpegContentType)),
            BuildAllowedValuesParameter("service", Wcs20Utilities.ServiceType),
            BuildAllowedValuesParameter("version", Wcs20Utilities.Version));
    }

    private static XElement BuildOperation(string operationName, string endpoint, params XElement[] parameters)
        => new(Ows + "Operation",
            new XAttribute("name", operationName),
            new XElement(Ows + "DCP",
                new XElement(Ows + "HTTP",
                    new XElement(Ows + "Get",
                        new XAttribute(XLink + "href", endpoint)))),
            parameters);

    private static XElement BuildAllowedValuesParameter(string name, params string[] values)
        => new(Ows + "Parameter",
            new XAttribute("name", name),
            new XElement(Ows + "AllowedValues",
                values.Select(value => new XElement(Ows + "Value", value))));

    private static XElement BuildAnyValueParameter(string name)
        => new(Ows + "Parameter",
            new XAttribute("name", name),
            new XElement(Ows + "AnyValue"));

    private static XElement BuildCoverageSummary(WcsCoverage coverage)
    {
        var descriptive = coverage.Descriptive;
        var children = new List<object>
        {
            new XElement(Ows + "Title", descriptive.Title)
        };

        if (!string.IsNullOrWhiteSpace(descriptive.Description))
        {
            children.Add(new XElement(Ows + "Abstract", descriptive.Description));
        }

        children.AddRange(CatalogCapabilitiesXml.Keywords(descriptive.Keywords, Ows));

        var resourceSrid = coverage.Resource.ReadSrid();
        if (TryResolveExtent(coverage.Raster, out var extent) &&
            (extent.Srid ?? coverage.Raster.Srid ?? resourceSrid) == 4326)
        {
            children.Add(new XElement(Ows + "WGS84BoundingBox",
                new XElement(Ows + "LowerCorner", FormatPosition(extent.XMin, extent.YMin)),
                new XElement(Ows + "UpperCorner", FormatPosition(extent.XMax, extent.YMax))));
        }

        children.Add(new XElement(Wcs + "CoverageId", FormatCoverageId(coverage.PublicationLayerIndex ?? coverage.LayerId)));
        children.Add(new XElement(Wcs + "CoverageSubtype", "RectifiedGridCoverage"));

        return new XElement(Wcs + "CoverageSummary", children);
    }

    private static bool TryBuildCoverageDescription(
        WcsCoverage coverage,
        out XElement description,
        out string? error)
    {
        description = default!;
        error = null;

        if (!TryResolveExtent(coverage.Raster, out var extent))
        {
            error = "Coverage extent is not available.";
            return false;
        }

        var srid = coverage.Raster.Srid ?? extent.Srid ?? coverage.Resource.ReadSrid() ?? 0;
        if (srid <= 0)
        {
            error = "Coverage CRS is not available.";
            return false;
        }

        if (!TryResolveGridVectors(coverage.Raster, extent, out var origin, out var xVector, out var yVector))
        {
            error = "Coverage grid transform is not available.";
            return false;
        }

        var coverageId = FormatCoverageId(coverage.PublicationLayerIndex ?? coverage.LayerId);
        // Positions follow the axis order of the CRS that srsName declares. The grid axes stay columns, rows.
        var srsName = CreateCrsUri(srid);
        var northingFirst = IsNorthingFirst(srid);
        string Position(double x, double y) => northingFirst ? FormatPosition(y, x) : FormatPosition(x, y);
        description = new XElement(Wcs + "CoverageDescription",
            new XAttribute(Gml + "id", coverageId),
            new XElement(Gml + "boundedBy",
                new XElement(Gml + "Envelope",
                    new XAttribute("srsName", srsName),
                    new XAttribute("srsDimension", "2"),
                    new XAttribute("axisLabels", northingFirst ? "y x" : "x y"),
                    new XElement(Gml + "lowerCorner", Position(extent.XMin, extent.YMin)),
                    new XElement(Gml + "upperCorner", Position(extent.XMax, extent.YMax)))),
            new XElement(Wcs + "CoverageId", coverageId),
            new XElement(Gml + "domainSet",
                new XElement(Gml + "RectifiedGrid",
                    new XAttribute(Gml + "id", "grid_" + coverageId),
                    new XAttribute("dimension", "2"),
                    new XElement(Gml + "limits",
                        new XElement(Gml + "GridEnvelope",
                            new XElement(Gml + "low", "0 0"),
                            new XElement(Gml + "high",
                                $"{Math.Max(coverage.Raster.Width - 1, 0).ToString(CultureInfo.InvariantCulture)} {Math.Max(coverage.Raster.Height - 1, 0).ToString(CultureInfo.InvariantCulture)}"))),
                    new XElement(Gml + "axisLabels", "x y"),
                    new XElement(Gml + "origin",
                        new XElement(Gml + "Point",
                            new XAttribute(Gml + "id", "origin_" + coverageId),
                            new XAttribute("srsName", srsName),
                            new XElement(Gml + "pos", Position(origin.X, origin.Y)))),
                    new XElement(Gml + "offsetVector", new XAttribute("srsName", srsName), Position(xVector.X, xVector.Y)),
                    new XElement(Gml + "offsetVector", new XAttribute("srsName", srsName), Position(yVector.X, yVector.Y)))),
            new XElement(Gmlcov + "rangeType",
                new XElement(Swe + "DataRecord",
                    Enumerable.Range(1, Math.Max(coverage.Raster.BandCount, 1))
                        .Select(band => BuildBandField(coverage.Raster, band)))),
            new XElement(Wcs + "ServiceParameters",
                new XElement(Wcs + "CoverageSubtype", "RectifiedGridCoverage"),
                new XElement(Wcs + "nativeFormat", Wcs20Utilities.TiffContentType)));

        return true;
    }

    // EPSG:4326 coverages are published as CRS84, which is longitude first.
    private static bool IsNorthingFirst(int srid)
        => srid != 4326
           && SpatialReferenceHelpers.TryParseCrsDefinition(srid.ToString(CultureInfo.InvariantCulture), out var crs)
           && crs.AxisOrder == AxisOrder.NorthEast;

    private static XElement BuildBandField(RasterInfo raster, int band)
    {
        var quantityChildren = new List<object>
        {
            new XElement(Swe + "label", "Band " + band.ToString(CultureInfo.InvariantCulture)),
            new XElement(Swe + "description", "Pixel type: " + raster.PixelType),
            new XElement(Swe + "uom", new XAttribute("code", "unity"))
        };

        if (raster.NoDataValue.HasValue)
        {
            quantityChildren.Insert(2,
                new XElement(Swe + "nilValues",
                    new XElement(Swe + "NilValues",
                        new XElement(Swe + "nilValue",
                            new XAttribute("reason", "http://www.opengis.net/def/nil/OGC/0/NoData"),
                            FormatDouble(raster.NoDataValue.Value)))));
        }

        return new XElement(Swe + "field",
            new XAttribute("name", "band" + band.ToString(CultureInfo.InvariantCulture)),
            new XElement(Swe + "Quantity",
                new XAttribute("definition", "http://www.opengis.net/def/property/OGC/0/coverage-value"),
                quantityChildren));
    }


    private static IEnumerable<XAttribute> RootNamespaceAttributes()
    {
        // CoverageSubtype is a QName. Keep its GML coverage namespace binding
        // while using the unprefixed spelling accepted by desktop GSR clients' WCS driver.
        yield return new XAttribute("xmlns", Wcs20Utilities.GmlcovNamespace);
        yield return new XAttribute(XNamespace.Xmlns + "wcs", Wcs20Utilities.WcsNamespace);
        yield return new XAttribute(XNamespace.Xmlns + "ows", Wcs20Utilities.OwsNamespace);
        yield return new XAttribute(XNamespace.Xmlns + "crs", Wcs20Utilities.CrsNamespace);
        yield return new XAttribute(XNamespace.Xmlns + "gml", Wcs20Utilities.GmlNamespace);
        yield return new XAttribute(XNamespace.Xmlns + "gmlcov", Wcs20Utilities.GmlcovNamespace);
        yield return new XAttribute(XNamespace.Xmlns + "swe", Wcs20Utilities.SweNamespace);
        yield return new XAttribute(XNamespace.Xmlns + "xlink", Wcs20Utilities.XLinkNamespace);
        yield return new XAttribute(XNamespace.Xmlns + "xsi", Wcs20Utilities.XsiNamespace);
    }

    private static string GetCurrentEndpointUrl(HttpContext context)
    {
        var baseUrl = BaseUrlResolver.GetBaseUrl(context);
        var path = context.Request.Path.HasValue ? context.Request.Path.Value : string.Empty;
        return BaseUrlResolver.PreserveToken(context.Request, string.Concat(baseUrl, path));
    }

    private static string CreateEpsgUri(int srid)
        => FormattableString.Invariant($"http://www.opengis.net/def/crs/EPSG/0/{srid}");

    // SRID 4326 is advertised as CRS84 because these envelopes are longitude/latitude, and EPSG:4326 declares the opposite axis order.
    private static string CreateCrsUri(int srid)
        => srid == 4326 ? SpatialReferenceHelpers.Crs84Uri : CreateEpsgUri(srid);

    private static string FormatPosition(double x, double y)
        => string.Concat(FormatDouble(x), " ", FormatDouble(y));

    private static string FormatDouble(double value)
        => XmlConvert.ToString(value);

    private static string[] SplitCsv(string value)
        => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static IEnumerable<string> SplitCsvValues(IEnumerable<string?> values)
    {
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            foreach (var token in SplitCsv(value))
            {
                yield return token;
            }
        }
    }

    private static string? GetQueryValue(IQueryCollection query, string name)
    {
        var values = GetQueryValues(query, name);
        return values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    }

    private static StringValues GetQueryValues(IQueryCollection query, string name)
    {
        foreach (var pair in query.Where(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)))
        {
            return pair.Value;
        }

        return StringValues.Empty;
    }

    private static IResult Xml(XDocument document)
        => Results.Content(
            document.ToString(SaveOptions.DisableFormatting),
            Wcs20Utilities.XmlContentType,
            Encoding.UTF8);
}
