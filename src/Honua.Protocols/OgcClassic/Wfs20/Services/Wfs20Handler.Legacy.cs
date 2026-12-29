// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Infrastructure.Xml;
using Honua.Core.Features.Metadata.Services;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Shared.Services;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Fes20;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Geometries;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Services;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Classic.Wfs20.Models;
using Honua.ServiceDefaults;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    private const string Wfs11Version = "1.1.0";
    private const string Wfs10Version = "1.0.0";
    private const string LegacyWfsNamespace = "http://www.opengis.net/wfs";
    private const string Ows10Namespace = "http://www.opengis.net/ows";
    private const string OgcFilterNamespace = "http://www.opengis.net/ogc";
    private const string GmlLegacyNamespace = "http://www.opengis.net/gml";
    private static readonly WKBReader LegacyWkbReader = new();

    internal async Task<string> HandleLegacyGetCapabilitiesAsync(
        HttpContext context,
        string version,
        string baseUrl,
        CancellationToken cancellationToken = default)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            IsWfs10(version) ? "wfs10.get_capabilities" : "wfs11.get_capabilities",
            ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, IsWfs10(version) ? "WFS-1.0.0" : "WFS-1.1.0");
        activity?.SetTag(HonuaTelemetry.Tags.Operation, Wfs20Utilities.Operations.GetCapabilities);

        var descriptors = await WithoutRefusedTypesAsync(context, SelectAdvertisedFeatureTypes(
            await GetPublishedFeatureTypesAsync(context, cancellationToken).ConfigureAwait(false)), cancellationToken).ConfigureAwait(false);
        var omissionRecorder = CreateOmissionRecorder(context);
        var featureTypes = await BuildFeatureTypesAsync(descriptors, omissionRecorder, cancellationToken).ConfigureAwait(false);
        var wfsUrl = BaseUrlResolver.PreserveToken(context.Request, $"{baseUrl.TrimEnd('/')}/wfs");

        var snapshot = await _metadataV2GraphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var metadata = PublishedMetadataProjection.ForCapabilities(snapshot.Graph, service: null);
        var legacyMetadata = new LegacyCapabilitiesMetadata(metadata, Wfs20Utilities.FormatUpdateSequence(snapshot.Revision));
        var capabilities = IsWfs10(version)
            ? BuildWfs10Capabilities(wfsUrl, featureTypes, legacyMetadata)
            : BuildWfs11Capabilities(wfsUrl, featureTypes, legacyMetadata);
        return DeclareFeatureNamespaces(capabilities, descriptors);
    }

    // Adds the xmlns attributes for the feature type namespaces next to the server namespace on
    // the root element, so the qualified feature type names resolve.
    private static string DeclareFeatureNamespaces(string capabilities, IEnumerable<WfsFeatureTypeDescriptor> descriptors)
    {
        var attributes = new StringBuilder();
        foreach (var descriptor in descriptors.DistinctBy(static descriptor => descriptor.NamespacePrefix))
        {
            attributes.Append(" xmlns:").Append(descriptor.NamespacePrefix)
                .Append("=\"").Append(XmlEscape(descriptor.NamespaceUri)).Append('"');
        }

        var serverNamespace = $"xmlns:{FeatureNamespacePrefix}=\"{FeatureNamespaceUri}\"";
        var position = capabilities.IndexOf(serverNamespace, StringComparison.Ordinal);
        return attributes.Length == 0 || position < 0
            ? capabilities
            : capabilities.Insert(position + serverNamespace.Length, attributes.ToString());
    }

    internal async Task<string> HandleLegacyDescribeFeatureTypeAsync(
        HttpContext context,
        string version,
        string? typeNames,
        CancellationToken cancellationToken = default)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            IsWfs10(version) ? "wfs10.describe_feature_type" : "wfs11.describe_feature_type",
            ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, IsWfs10(version) ? "WFS-1.0.0" : "WFS-1.1.0");
        activity?.SetTag(HonuaTelemetry.Tags.Operation, Wfs20Utilities.Operations.DescribeFeatureType);

        var requestedTypes = Wfs20Utilities.ParseTypeNames(typeNames);
        var publishedTypes = await GetPublishedFeatureTypesAsync(context, cancellationToken).ConfigureAwait(false);
        var unknownTypes = GetUnknownRequestedFeatureTypes(publishedTypes, requestedTypes);
        if (unknownTypes.Length > 0)
        {
            throw new ArgumentException(
                unknownTypes.Length == 1
                    ? $"Unknown feature type '{unknownTypes[0]}'."
                    : $"Unknown feature types: {string.Join(", ", unknownTypes.Select(type => $"'{type}'"))}.");
        }

        var describedTypes = SelectDescribedFeatureTypes(publishedTypes, requestedTypes);
        var selectedTypes = await WithCallerMasksAsync(
            context,
            requestedTypes.Length == 0 ? await WithoutRefusedTypesAsync(context, describedTypes, cancellationToken).ConfigureAwait(false) : describedTypes,
            cancellationToken).ConfigureAwait(false);
        RecordWfsLayerUsage(context, Wfs20Utilities.Operations.DescribeFeatureType, selectedTypes);
        if (selectedTypes.Length == 0 && requestedTypes.Length > 0)
        {
            throw new ArgumentException($"Requested feature type(s) not found: {string.Join(", ", requestedTypes)}.");
        }

        return GenerateLegacySchemaForTypes(selectedTypes, version, context);
    }

    internal async Task<IResult> HandleLegacyGetFeatureAsync(
        HttpContext context,
        string version,
        string? typeNames,
        string? outputFormat,
        string? maxFeatures,
        string? sortBy,
        string? bbox,
        string? filter,
        string? featureId,
        string? propertyName,
        string? srsName,
        string? resultType,
        CancellationToken cancellationToken = default)
    {
        using var cqlScope = WfsCqlFilterHelper.BeginScope(WfsCqlFilterHelper.GetRequestCqlFilter(context));
        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            IsWfs10(version) ? "wfs10.get_feature" : "wfs11.get_feature",
            ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, IsWfs10(version) ? "WFS-1.0.0" : "WFS-1.1.0");
        activity?.SetTag(HonuaTelemetry.Tags.Operation, Wfs20Utilities.Operations.GetFeature);

        if (!IsLegacyXmlOutputFormat(version, outputFormat))
        {
            return CreateLegacyWfsException(
                version,
                "InvalidParameterValue",
                $"Unsupported output format '{outputFormat}'. WFS {version} supports XML/GML output.",
                "outputFormat",
                IsWfs10(version) ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest);
        }

        if (!Wfs20Utilities.TryParseCount(maxFeatures, Wfs20Utilities.ResolveLimits(context), out var limit))
        {
            return CreateLegacyWfsException(
                version,
                "InvalidParameterValue",
                $"Invalid MAXFEATURES parameter '{maxFeatures}'. MAXFEATURES must be a non-negative integer.",
                "maxFeatures");
        }

        var requestedTypes = Wfs20Utilities.ParseTypeNames(typeNames);
        var isHitsRequest = string.Equals(resultType, "hits", StringComparison.OrdinalIgnoreCase);

        try
        {
            var normalizedFilter = NormalizeLegacyFilterXml(filter);
            var publishedTypes = await GetPublishedFeatureTypesAsync(context, cancellationToken).ConfigureAwait(false);
            var unknownTypes = GetUnknownRequestedFeatureTypes(publishedTypes, requestedTypes);
            if (unknownTypes.Length > 0)
            {
                if (await RequiresAuthenticationForWithheldTypesAsync(context, unknownTypes, cancellationToken)
                    .ConfigureAwait(false))
                {
                    AccessPolicyHelpers.AppendAuthenticationChallenge(context);
                    return CreateLegacyWfsException(
                        version,
                        "AccessDenied",
                        AccessPolicyHelpers.AuthRequiredMessage,
                        "typeName",
                        StatusCodes.Status401Unauthorized);
                }

                return CreateLegacyWfsException(
                    version,
                    "InvalidParameterValue",
                    unknownTypes.Length == 1
                        ? $"Unknown feature type '{unknownTypes[0]}'."
                        : $"Unknown feature types: {string.Join(", ", unknownTypes.Select(type => $"'{type}'"))}.",
                    "typeName");
            }

            var selectedTypes = await WithCallerMasksAsync(
                context,
                SelectRequestedFeatureTypes(publishedTypes, requestedTypes, ResourceIdSelectingTypes(featureId, normalizedFilter)),
                cancellationToken).ConfigureAwait(false);
            RecordWfsLayerUsage(context, Wfs20Utilities.Operations.GetFeature, selectedTypes);
            var planSet = await BuildLayerQueryPlansAsync(
                selectedTypes,
                new LayerQueryRequest(new LayerPage(0, limit))
                {
                    PropertyName = propertyName,
                    SortBy = sortBy,
                    Bbox = bbox,
                    Filter = normalizedFilter,
                    ResourceId = featureId,
                    SrsName = srsName,
                    WfsVersion = version
                },
                cancellationToken).ConfigureAwait(false);

            if (isHitsRequest)
            {
                return CreateLegacyFeatureCollectionResult(context, version, [], planSet.TotalMatched, reportMatchedCount: true);
            }

            return await BuildLegacyFeatureCollectionResultAsync(context, version, planSet, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ResourceAccessDeniedException)
        {
            return CreateLegacyRefusedTypeResult(version);
        }
        catch (Exception ex) when (IsRequestValidationFailure(ex))
        {
            Wfs20Log.ParameterValidationFailed(_logger, ex.Message);
            return CreateLegacyWfsException(version, "InvalidParameterValue", DescribeValidationFailure(ex));
        }
        catch (WfsQueryException ex)
        {
            Wfs20Log.ParameterValidationFailed(_logger, ex.Message);
            return CreateLegacyWfsException(version, ex.ExceptionCode, ex.Message, ex.Locator);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException &&
                                   (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
        {
            // Intentional catch-all: outermost legacy (WFS 1.0/1.1) GetFeature request
            // boundary. Already logged (with exception) and mapped to a ServiceException.
            Wfs20Log.DatabaseQueryFailed(_logger, ex, Wfs20Utilities.Operations.GetFeature, ex.Message);
            return CreateLegacyWfsFailure(version, ex, "Failed to process GetFeature request.");
        }
    }

    // A retryable outage or layer source refusal keeps its mapped status and message; any other failure is a generic 500.
    internal static IResult CreateLegacyWfsFailure(string version, Exception exception, string internalErrorDetail)
    {
        if (exception is ServiceUnavailableException serviceUnavailable)
        {
            var xml = IsWfs10(version)
                ? BuildWfs10Exception("NoApplicableCode", "The service is temporarily unavailable. Please try again later.", null)
                : BuildWfs11Exception("NoApplicableCode", "The service is temporarily unavailable. Please try again later.", null);
            return new LegacyXmlResult(xml, "application/xml", StatusCodes.Status503ServiceUnavailable)
            {
                RetryAfterSeconds = serviceUnavailable.RetryAfterSeconds
            };
        }

        if (!ExceptionMapper.IsLayerSourceRefusal(exception))
        {
            return CreateLegacyWfsException(version, "NoApplicableCode", internalErrorDetail, statusCode: StatusCodes.Status500InternalServerError);
        }

        var mapped = ExceptionMapper.Map(exception);
        return CreateLegacyWfsException(version, "NoApplicableCode", mapped.Detail, statusCode: mapped.StatusCode);
    }

    internal static IResult CreateLegacyWfsException(
        string version,
        string code,
        string message,
        string? locator = null,
        int statusCode = StatusCodes.Status400BadRequest)
    {
        var xml = IsWfs10(version)
            ? BuildWfs10Exception(code, message, locator)
            : BuildWfs11Exception(code, message, locator);
        return new LegacyXmlResult(xml, "application/xml", statusCode);
    }

    private readonly record struct LegacyCapabilitiesMetadata(MetadataV2ObjectMetadata Metadata, string UpdateSequence);

    internal string BuildWfs11Capabilities(string wfsUrl, IReadOnlyList<FeatureType> featureTypes, MetadataV2ObjectMetadata metadata) =>
        BuildWfs11Capabilities(wfsUrl, featureTypes, new LegacyCapabilitiesMetadata(metadata, Wfs20Utilities.FormatUpdateSequence(0)));

    private string BuildWfs11Capabilities(string wfsUrl, IReadOnlyList<FeatureType> featureTypes, LegacyCapabilitiesMetadata input)
    {
        var metadata = input.Metadata;
        var edits = _featureReader is IFeatureDataProvider provider
            ? provider.Capabilities.Edits
            : FeatureProviderEditCapabilities.ReadOnly;
        var sb = new StringBuilder(8192);
        sb.AppendLine("""<?xml version="1.0" encoding="UTF-8"?>""");
        sb.AppendLine($"""<wfs:WFS_Capabilities xmlns:wfs="{LegacyWfsNamespace}" xmlns:ows="{Ows10Namespace}" xmlns:ogc="{OgcFilterNamespace}" xmlns:gml="{GmlLegacyNamespace}" xmlns:{FeatureNamespacePrefix}="{FeatureNamespaceUri}" xmlns:xlink="{Wfs20Utilities.XLinkNamespace}" xmlns:xsi="{Wfs20Utilities.XsiNamespace}" version="1.1.0" updateSequence="{input.UpdateSequence}" xsi:schemaLocation="{LegacyWfsNamespace} http://schemas.opengis.net/wfs/1.1.0/wfs.xsd">""");
        sb.AppendLine("  <ows:ServiceIdentification>");
        sb.Append("    <ows:Title>").Append(XmlEscape(metadata.Title ?? "Honua WFS 1.1.0")).AppendLine("</ows:Title>");
        sb.Append("    <ows:Abstract>").Append(XmlEscape(metadata.Description ?? string.Empty)).AppendLine("</ows:Abstract>");
        foreach (var keywords in CatalogCapabilitiesXml.Keywords(metadata, Ows10Namespace))
            sb.AppendLine(keywords.ToString());
        sb.AppendLine("    <ows:ServiceType>WFS</ows:ServiceType>");
        sb.AppendLine("    <ows:ServiceTypeVersion>1.1.0</ows:ServiceTypeVersion>");
        sb.Append("    <ows:Fees>").Append(XmlEscape(metadata.Fees ?? string.Empty)).AppendLine("</ows:Fees>");
        sb.Append("    <ows:AccessConstraints>").Append(XmlEscape(metadata.AccessConstraints ?? string.Empty)).AppendLine("</ows:AccessConstraints>");
        sb.AppendLine("  </ows:ServiceIdentification>");
        sb.AppendLine(CatalogCapabilitiesXml.Provider(metadata, Ows10Namespace).ToString());
        AppendWfs11OperationsMetadata(sb, wfsUrl);
        AppendWfs11FeatureTypeList(sb, featureTypes, edits);
        AppendWfs11FilterCapabilities(sb);
        sb.AppendLine("</wfs:WFS_Capabilities>");
        return sb.ToString();
    }

    private string BuildWfs10Capabilities(string wfsUrl, IReadOnlyList<FeatureType> featureTypes, LegacyCapabilitiesMetadata input)
    {
        var metadata = input.Metadata;
        var edits = _featureReader is IFeatureDataProvider provider
            ? provider.Capabilities.Edits
            : FeatureProviderEditCapabilities.ReadOnly;
        var sb = new StringBuilder(8192);
        sb.AppendLine("""<?xml version="1.0" encoding="UTF-8"?>""");
        sb.AppendLine($"""<WFS_Capabilities xmlns="{LegacyWfsNamespace}" xmlns:ogc="{OgcFilterNamespace}" xmlns:gml="{GmlLegacyNamespace}" xmlns:{FeatureNamespacePrefix}="{FeatureNamespaceUri}" xmlns:xlink="{Wfs20Utilities.XLinkNamespace}" xmlns:xsi="{Wfs20Utilities.XsiNamespace}" version="1.0.0" updateSequence="{input.UpdateSequence}" xsi:schemaLocation="{LegacyWfsNamespace} http://schemas.opengis.net/wfs/1.0.0/WFS-capabilities.xsd">""");
        sb.AppendLine("  <Service>");
        sb.AppendLine("    <Name>Honua WFS</Name>");
        sb.Append("    <Title>").Append(XmlEscape(metadata.Title ?? "Honua WFS 1.0.0")).AppendLine("</Title>");
        sb.Append("    <Abstract>").Append(XmlEscape(metadata.Description ?? string.Empty)).AppendLine("</Abstract>");
        // WFS 1.0.0 Service/OnlineResource is the top-level URL of this service, so it is
        // the deployment's own endpoint (Public:BaseUrl), never a vendor site: customers
        // serve Honua on their own domains.
        sb.AppendLine($"""    <OnlineResource>{XmlEscape(wfsUrl)}</OnlineResource>""");
        sb.Append("    <Fees>").Append(XmlEscape(metadata.Fees ?? string.Empty)).AppendLine("</Fees>");
        sb.Append("    <AccessConstraints>").Append(XmlEscape(metadata.AccessConstraints ?? string.Empty)).AppendLine("</AccessConstraints>");
        sb.AppendLine("  </Service>");
        sb.AppendLine("  <Capability>");
        sb.AppendLine("    <Request>");
        AppendWfs10Operation(sb, "GetCapabilities", wfsUrl, includeSchemaDescriptionLanguage: false, includeResultFormat: false);
        AppendWfs10Operation(sb, "DescribeFeatureType", wfsUrl, includeSchemaDescriptionLanguage: true, includeResultFormat: false);
        AppendWfs10Operation(sb, "GetFeature", wfsUrl, includeSchemaDescriptionLanguage: false, includeResultFormat: true);
        AppendWfs10Operation(sb, "Transaction", wfsUrl, includeSchemaDescriptionLanguage: false, includeResultFormat: false, includeGet: false);
        sb.AppendLine("    </Request>");
        sb.AppendLine("  </Capability>");
        AppendWfs10FeatureTypeList(sb, featureTypes, edits);
        AppendWfs10FilterCapabilities(sb);
        sb.AppendLine("</WFS_Capabilities>");
        return sb.ToString();
    }

    private static void AppendWfs11OperationsMetadata(StringBuilder sb, string wfsUrl)
    {
        sb.AppendLine("  <ows:OperationsMetadata>");
        AppendWfs11Operation(sb, "GetCapabilities", wfsUrl);
        AppendWfs11Operation(sb, "DescribeFeatureType", wfsUrl);
        AppendWfs11Operation(sb, "GetFeature", wfsUrl);
        AppendWfs11Operation(sb, "Transaction", wfsUrl, includeGet: false);
        sb.AppendLine("  </ows:OperationsMetadata>");
    }

    private static void AppendWfs11Operation(StringBuilder sb, string name, string wfsUrl, bool includeGet = true)
    {
        sb.Append("    <ows:Operation name=\"").Append(XmlEscape(name)).AppendLine("\">");
        sb.AppendLine("      <ows:DCP>");
        sb.AppendLine("        <ows:HTTP>");
        if (includeGet)
        {
            sb.Append("          <ows:Get xlink:href=\"").Append(XmlEscape(wfsUrl)).AppendLine("\" />");
        }
        sb.Append("          <ows:Post xlink:href=\"").Append(XmlEscape(wfsUrl)).AppendLine("\" />");
        sb.AppendLine("        </ows:HTTP>");
        sb.AppendLine("      </ows:DCP>");
        sb.AppendLine("    </ows:Operation>");
    }

    private static void AppendWfs10Operation(
        StringBuilder sb,
        string name,
        string wfsUrl,
        bool includeSchemaDescriptionLanguage,
        bool includeResultFormat,
        bool includeGet = true)
    {
        sb.Append("      <").Append(name).AppendLine(">");
        if (includeSchemaDescriptionLanguage)
        {
            sb.AppendLine("        <SchemaDescriptionLanguage>");
            sb.AppendLine("          <XMLSCHEMA />");
            sb.AppendLine("        </SchemaDescriptionLanguage>");
        }

        if (includeResultFormat)
        {
            sb.AppendLine("        <ResultFormat>");
            sb.AppendLine("          <GML2 />");
            sb.AppendLine("        </ResultFormat>");
        }

        sb.AppendLine("        <DCPType>");
        sb.AppendLine("          <HTTP>");
        if (includeGet)
        {
            sb.Append("            <Get onlineResource=\"").Append(XmlEscape(wfsUrl)).AppendLine("\" />");
        }
        sb.Append("            <Post onlineResource=\"").Append(XmlEscape(wfsUrl)).AppendLine("\" />");
        sb.AppendLine("          </HTTP>");
        sb.AppendLine("        </DCPType>");
        sb.Append("      </").Append(name).AppendLine(">");
    }

    private static void AppendWfs11FeatureTypeList(StringBuilder sb, IReadOnlyList<FeatureType> featureTypes, FeatureProviderEditCapabilities edits)
    {
        sb.AppendLine("  <wfs:FeatureTypeList>");
        sb.AppendLine("    <wfs:Operations>");
        sb.AppendLine("      <wfs:Operation>Query</wfs:Operation>");
        if (edits.SupportsCreate)
        {
            sb.AppendLine("      <wfs:Operation>Insert</wfs:Operation>");
        }
        if (edits.SupportsUpdate)
        {
            sb.AppendLine("      <wfs:Operation>Update</wfs:Operation>");
        }
        if (edits.SupportsDelete)
        {
            sb.AppendLine("      <wfs:Operation>Delete</wfs:Operation>");
        }
        sb.AppendLine("    </wfs:Operations>");
        foreach (var featureType in featureTypes)
        {
            sb.AppendLine("    <wfs:FeatureType>");
            sb.Append("      <wfs:Name>").Append(XmlEscape(featureType.Name)).AppendLine("</wfs:Name>");
            sb.Append("      <wfs:Title>").Append(XmlEscape(featureType.Title)).AppendLine("</wfs:Title>");
            if (!string.IsNullOrWhiteSpace(featureType.Abstract))
            {
                sb.Append("      <wfs:Abstract>").Append(XmlEscape(featureType.Abstract!)).AppendLine("</wfs:Abstract>");
            }

            sb.Append("      <wfs:DefaultSRS>").Append(XmlEscape(featureType.DefaultCRS)).AppendLine("</wfs:DefaultSRS>");
            if (featureType.OtherCRS is not null)
            {
                foreach (var otherCrs in featureType.OtherCRS)
                {
                    sb.Append("      <wfs:OtherSRS>").Append(XmlEscape(otherCrs)).AppendLine("</wfs:OtherSRS>");
                }
            }

            AppendWgs84BoundingBox(sb, featureType.WGS84BoundingBox, "      ", "ows");
            sb.AppendLine("    </wfs:FeatureType>");
        }

        sb.AppendLine("  </wfs:FeatureTypeList>");
    }

    private static void AppendWfs10FeatureTypeList(StringBuilder sb, IReadOnlyList<FeatureType> featureTypes, FeatureProviderEditCapabilities edits)
    {
        sb.AppendLine("  <FeatureTypeList>");
        sb.AppendLine("    <Operations>");
        sb.AppendLine("      <Query />");
        if (edits.SupportsCreate)
        {
            sb.AppendLine("      <Insert />");
        }
        if (edits.SupportsUpdate)
        {
            sb.AppendLine("      <Update />");
        }
        if (edits.SupportsDelete)
        {
            sb.AppendLine("      <Delete />");
        }
        sb.AppendLine("    </Operations>");
        foreach (var featureType in featureTypes)
        {
            sb.AppendLine("    <FeatureType>");
            sb.Append("      <Name>").Append(XmlEscape(featureType.Name)).AppendLine("</Name>");
            sb.Append("      <Title>").Append(XmlEscape(featureType.Title)).AppendLine("</Title>");
            if (!string.IsNullOrWhiteSpace(featureType.Abstract))
            {
                sb.Append("      <Abstract>").Append(XmlEscape(featureType.Abstract!)).AppendLine("</Abstract>");
            }

            sb.Append("      <SRS>").Append(XmlEscape(ToLegacyEpsgSrs(featureType.DefaultCRS))).AppendLine("</SRS>");
            AppendLatLongBoundingBox(sb, featureType.WGS84BoundingBox, "      ");
            sb.AppendLine("    </FeatureType>");
        }

        sb.AppendLine("  </FeatureTypeList>");
    }

    private static void AppendWfs10FilterCapabilities(StringBuilder sb)
    {
        sb.AppendLine("  <ogc:Filter_Capabilities>");
        sb.AppendLine("    <ogc:Spatial_Capabilities>");
        sb.AppendLine("      <ogc:Spatial_Operators>");
        sb.AppendLine("        <ogc:BBOX />");
        sb.AppendLine("        <ogc:Intersect />");
        sb.AppendLine("      </ogc:Spatial_Operators>");
        sb.AppendLine("    </ogc:Spatial_Capabilities>");
        sb.AppendLine("    <ogc:Scalar_Capabilities>");
        sb.AppendLine("      <ogc:Logical_Operators />");
        sb.AppendLine("      <ogc:Comparison_Operators>");
        sb.AppendLine("        <ogc:Simple_Comparisons />");
        sb.AppendLine("        <ogc:Like />");
        sb.AppendLine("        <ogc:Between />");
        sb.AppendLine("        <ogc:NullCheck />");
        sb.AppendLine("      </ogc:Comparison_Operators>");
        sb.AppendLine("    </ogc:Scalar_Capabilities>");
        sb.AppendLine("  </ogc:Filter_Capabilities>");
    }

    private static void AppendWfs11FilterCapabilities(StringBuilder sb)
    {
        sb.AppendLine("  <ogc:Filter_Capabilities>");
        sb.AppendLine("    <ogc:Spatial_Capabilities>");
        sb.AppendLine("      <ogc:GeometryOperands>");
        sb.AppendLine("        <ogc:GeometryOperand>gml:Envelope</ogc:GeometryOperand>");
        sb.AppendLine("        <ogc:GeometryOperand>gml:Point</ogc:GeometryOperand>");
        sb.AppendLine("        <ogc:GeometryOperand>gml:LineString</ogc:GeometryOperand>");
        sb.AppendLine("        <ogc:GeometryOperand>gml:Polygon</ogc:GeometryOperand>");
        sb.AppendLine("      </ogc:GeometryOperands>");
        sb.AppendLine("      <ogc:SpatialOperators>");
        sb.AppendLine("        <ogc:SpatialOperator name=\"BBOX\" />");
        sb.AppendLine("        <ogc:SpatialOperator name=\"Intersects\" />");
        sb.AppendLine("      </ogc:SpatialOperators>");
        sb.AppendLine("    </ogc:Spatial_Capabilities>");
        sb.AppendLine("    <ogc:Scalar_Capabilities>");
        sb.AppendLine("      <ogc:LogicalOperators />");
        sb.AppendLine("      <ogc:ComparisonOperators>");
        sb.AppendLine("        <ogc:ComparisonOperator>LessThan</ogc:ComparisonOperator>");
        sb.AppendLine("        <ogc:ComparisonOperator>GreaterThan</ogc:ComparisonOperator>");
        sb.AppendLine("        <ogc:ComparisonOperator>LessThanEqualTo</ogc:ComparisonOperator>");
        sb.AppendLine("        <ogc:ComparisonOperator>GreaterThanEqualTo</ogc:ComparisonOperator>");
        sb.AppendLine("        <ogc:ComparisonOperator>EqualTo</ogc:ComparisonOperator>");
        sb.AppendLine("        <ogc:ComparisonOperator>NotEqualTo</ogc:ComparisonOperator>");
        sb.AppendLine("        <ogc:ComparisonOperator>Like</ogc:ComparisonOperator>");
        sb.AppendLine("        <ogc:ComparisonOperator>Between</ogc:ComparisonOperator>");
        sb.AppendLine("        <ogc:ComparisonOperator>NullCheck</ogc:ComparisonOperator>");
        sb.AppendLine("      </ogc:ComparisonOperators>");
        sb.AppendLine("    </ogc:Scalar_Capabilities>");
        sb.AppendLine("    <ogc:Id_Capabilities>");
        sb.AppendLine("      <ogc:FID />");
        sb.AppendLine("      <ogc:EID />");
        sb.AppendLine("    </ogc:Id_Capabilities>");
        sb.AppendLine("  </ogc:Filter_Capabilities>");
    }

    private static void AppendWgs84BoundingBox(StringBuilder sb, WGS84BoundingBox? bbox, string indent, string prefix)
    {
        if (bbox is null)
        {
            return;
        }

        sb.Append(indent).Append('<').Append(prefix).AppendLine(":WGS84BoundingBox>");
        sb.Append(indent).Append("  <").Append(prefix).Append(":LowerCorner>").Append(XmlEscape(bbox.LowerCorner)).Append("</").Append(prefix).AppendLine(":LowerCorner>");
        sb.Append(indent).Append("  <").Append(prefix).Append(":UpperCorner>").Append(XmlEscape(bbox.UpperCorner)).Append("</").Append(prefix).AppendLine(":UpperCorner>");
        sb.Append(indent).Append("</").Append(prefix).AppendLine(":WGS84BoundingBox>");
    }

    private static void AppendLatLongBoundingBox(StringBuilder sb, WGS84BoundingBox? bbox, string indent)
    {
        if (bbox is null ||
            !TryParseCornerPair(bbox.LowerCorner, out var minX, out var minY) ||
            !TryParseCornerPair(bbox.UpperCorner, out var maxX, out var maxY))
        {
            return;
        }

        sb.Append(indent)
            .Append("<LatLongBoundingBox minx=\"")
            .Append(minX.ToString("0.###############", CultureInfo.InvariantCulture))
            .Append("\" miny=\"")
            .Append(minY.ToString("0.###############", CultureInfo.InvariantCulture))
            .Append("\" maxx=\"")
            .Append(maxX.ToString("0.###############", CultureInfo.InvariantCulture))
            .Append("\" maxy=\"")
            .Append(maxY.ToString("0.###############", CultureInfo.InvariantCulture))
            .AppendLine("\" />");
    }

    private async Task<IResult> BuildLegacyFeatureCollectionResultAsync(
        HttpContext context,
        string version,
        LayerQueryPlanSet planSet,
        CancellationToken cancellationToken)
    {
        var queryResults = new List<(LayerQueryPlan Plan, ImmutableArray<Feature> Features)>(planSet.Plans.Length);
        foreach (var plan in planSet.Plans)
        {
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(plan.Descriptor.Publication);
            var result = await ReaderFor(plan).QueryAsync(plan.Descriptor.StorageLayerId, plan.GmlQuery, cancellationToken)
                .ConfigureAwait(false);
            queryResults.Add((plan, result.Items));
        }

        var returnedCount = queryResults.Sum(entry => entry.Features.Length);
        return CreateLegacyFeatureCollectionResult(context, version, queryResults, planSet.TotalMatched, returnedCount);
    }

    private static LegacyXmlResult CreateLegacyFeatureCollectionResult(
        HttpContext context,
        string version,
        IReadOnlyList<(LayerQueryPlan Plan, ImmutableArray<Feature> Features)> queryResults,
        long totalMatched,
        int? returnedCount = null,
        bool reportMatchedCount = false)
    {
        var count = returnedCount ?? queryResults.Sum(entry => entry.Features.Length);
        var numberOfFeatures = reportMatchedCount ? totalMatched : count;
        var xml = WriteXmlDocument(writer =>
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("wfs", "FeatureCollection", LegacyWfsNamespace);
            writer.WriteAttributeString("xmlns", "gml", null, GmlLegacyNamespace);
            writer.WriteAttributeString("xmlns", FeatureNamespacePrefix, null, FeatureNamespaceUri);
            WriteFeatureTypeNamespaces(writer, queryResults.Select(entry => entry.Plan.Descriptor));

            writer.WriteAttributeString("xmlns", "xsi", null, Wfs20Utilities.XsiNamespace);
            writer.WriteAttributeString(
                "xsi",
                "schemaLocation",
                Wfs20Utilities.XsiNamespace,
                BuildLegacyFeatureCollectionSchemaLocation(context, version, queryResults.Select(entry => entry.Plan.Descriptor)));
            if (!IsWfs10(version))
            {
                writer.WriteAttributeString("timeStamp", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                writer.WriteAttributeString("numberOfFeatures", numberOfFeatures.ToString(CultureInfo.InvariantCulture));
            }

            if (IsWfs10(version))
            {
                WriteLegacyNullBoundedBy(writer);
            }

            foreach (var queryResult in queryResults)
            {
                if (queryResult.Features.IsEmpty)
                {
                    continue;
                }

                var projection = new GmlProjection(queryResult.Plan, version);
                foreach (var feature in queryResult.Features)
                {
                    WriteLegacyFeatureMember(writer, projection, feature);
                }
            }

            writer.WriteEndElement();
            writer.WriteEndDocument();
        });

        return new LegacyXmlResult(xml, GetLegacyGmlMediaType(version));
    }

    private static void WriteLegacyNullBoundedBy(XmlWriter writer)
    {
        writer.WriteStartElement("gml", "boundedBy", GmlLegacyNamespace);
        writer.WriteElementString("gml", "null", GmlLegacyNamespace, "unknown");
        writer.WriteEndElement();
    }

    private static string BuildLegacyFeatureCollectionSchemaLocation(
        HttpContext context,
        string version,
        IEnumerable<WfsFeatureTypeDescriptor> descriptors)
    {
        var wfsUrl = $"{BaseUrlResolver.GetBaseUrl(context)}/wfs";
        var wfsSchema = IsWfs10(version)
            ? "http://schemas.opengis.net/wfs/1.0.0/WFS-basic.xsd"
            : "http://schemas.opengis.net/wfs/1.1.0/wfs.xsd";

        var values = new List<string>();
        foreach (var group in descriptors
            .GroupBy(descriptor => descriptor.NamespaceUri)
            .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var typeNames = string.Join(",", group.Select(descriptor => descriptor.QualifiedName));
            var schemaUrl = $"{wfsUrl}?service=WFS&version={Uri.EscapeDataString(version)}&request=DescribeFeatureType&typeName={Uri.EscapeDataString(typeNames)}";
            values.Add(group.Key);
            values.Add(schemaUrl);
        }

        values.Add(LegacyWfsNamespace);
        values.Add(wfsSchema);
        return string.Join(" ", values);
    }

    private static string GetLegacyGmlMediaType(string version)
        => IsWfs10(version)
            ? "text/xml;subtype=gml/2.1.2"
            : "text/xml;subtype=gml/3.1.1";

    private static void WriteLegacyFeatureMember(XmlWriter writer, GmlProjection projection, Feature feature)
    {
        var version = projection.Version;
        var plan = projection.Plan;
        writer.WriteStartElement("gml", "featureMember", GmlLegacyNamespace);
        writer.WriteStartElement(plan.Descriptor.NamespacePrefix, plan.Descriptor.LocalName, plan.Descriptor.NamespaceUri);
        if (IsWfs10(version))
        {
            writer.WriteAttributeString("fid", BuildFeatureId(plan.Descriptor, feature.Id));
        }
        else
        {
            writer.WriteAttributeString("gml", "id", GmlLegacyNamespace, BuildFeatureId(plan.Descriptor, feature.Id));
        }

        var declared = plan.Descriptor.Declared;
        var writeGeometryAfterAttributes = declared.GeometryAfterAttributes;
        if (IsWfs10(version) && declared.Wfs10BoundedBy is { } boundedBy)
        {
            WriteWfs10DeclaredBoundedBy(writer, boundedBy);
        }

        if (!writeGeometryAfterAttributes)
        {
            WriteLegacyGeometryField(writer, projection, feature);
        }

        foreach (var (field, localName) in projection.Attributes)
        {
            var value = OgcExposedFieldMapping.IsComputed(field)
                ? projection.ExposedFields.EvaluateComputed(field, feature.Attributes)
                : feature.Attributes.TryGetValue(field.Name, out var rawValue) ? rawValue : null;
            var hasValue = !IsNullValue(value);
            if (!hasValue && field.Nullable && declared.OmitNullProperties)
            {
                continue;
            }

            writer.WriteStartElement(
                GetFieldNamespacePrefix(plan.Descriptor, field),
                localName,
                GetFieldNamespaceUri(plan.Descriptor, field));
            if (!hasValue)
            {
                if (field.Nullable)
                {
                    writer.WriteAttributeString("xsi", "nil", Wfs20Utilities.XsiNamespace, XmlConvert.ToString(true));
                }
            }
            else
            {
                writer.WriteString(ConvertToInvariantString(value!));
            }

            writer.WriteEndElement();
        }

        if (writeGeometryAfterAttributes)
        {
            WriteLegacyGeometryField(writer, projection, feature);
        }

        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static void WriteLegacyGeometryField(XmlWriter writer, GmlProjection projection, Feature feature)
    {
        var geometryPropertyName = projection.GeometryName;
        var version = projection.Version;
        var plan = projection.Plan;
        if (geometryPropertyName is null || feature.Geometry is null)
        {
            return;
        }

        // An empty geometry is written like a missing one: the feature carries no geometry property.
        var geometry = LegacyWkbReader.Read(feature.Geometry);
        if (geometry.IsEmpty)
        {
            return;
        }

        var geometryField = plan.Descriptor.Resource.FindPrimaryGeometryField();
        writer.WriteStartElement(
            geometryField is null ? plan.Descriptor.NamespacePrefix : GetFieldNamespacePrefix(plan.Descriptor, geometryField),
            geometryPropertyName,
            geometryField is null ? plan.Descriptor.NamespaceUri : GetFieldNamespaceUri(plan.Descriptor, geometryField));
        WriteLegacyGeometry(writer, version, plan, geometry);
        writer.WriteEndElement();
    }

    private static IEnumerable<MetadataV2Field> GetLegacyProjectedAttributeFields(
        WfsFeatureTypeDescriptor descriptor,
        FeatureQuery query)
    {
        var fields = GetProjectedAttributeFields(descriptor.Resource, query);
        return descriptor.Declared.HiddenFields.Length > 0
            ? fields.Where(field => !descriptor.Declared.IsHidden(field.Name))
            : fields;
    }

    // A declared application schema can require a fixed gml:boundedBy on every WFS 1.0 feature.
    private static void WriteWfs10DeclaredBoundedBy(XmlWriter writer, WfsDeclaredBoundedBy boundedBy)
    {
        writer.WriteStartElement("gml", "boundedBy", GmlLegacyNamespace);
        writer.WriteStartElement("gml", "Box", GmlLegacyNamespace);
        writer.WriteAttributeString("srsName", boundedBy.SrsName);
        writer.WriteElementString("gml", "coordinates", GmlLegacyNamespace, boundedBy.Coordinates);
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    // A field the declared schema takes from GML (gml:pointProperty, gml:name) is written in the GML namespace.
    private static string GetFieldNamespacePrefix(WfsFeatureTypeDescriptor descriptor, MetadataV2Field field)
        => descriptor.Declared.IsGmlField(field.Name) ? "gml" : descriptor.NamespacePrefix;

    private static string GetFieldNamespaceUri(WfsFeatureTypeDescriptor descriptor, MetadataV2Field field)
        => descriptor.Declared.IsGmlField(field.Name) ? GmlLegacyNamespace : descriptor.NamespaceUri;

    private static void WriteLegacyGeometry(XmlWriter writer, string version, LayerQueryPlan plan, Geometry geometry)
    {
        var outputSrid = plan.Query.OutputSrid ??
            plan.Query.SpatialReferenceSrid ??
            plan.Descriptor.Resource.ReadSrid() ??
            SpatialReference.WGS84.Wkid;
        var axisOrder = IsWfs10(version) ? AxisOrder.EastNorth : plan.Query.OutputAxisOrder ?? AxisOrder.EastNorth;
        // WFS 1.0.0 KVP CRS identifiers are always the short EPSG form and always
        // longitude/latitude, so no axis-order disambiguation applies there. For
        // 1.1.0/2.0 the identifier must agree with the axis order actually written.
        var srsName = IsWfs10(version)
            ? $"EPSG:{outputSrid.ToString(CultureInfo.InvariantCulture)}"
            : FormatCrs(outputSrid, axisOrder);

        if (IsWfs10(version))
        {
            WriteGml2Geometry(writer, geometry, srsName, axisOrder, includeSrsName: true);
        }
        else
        {
            WriteGml31Geometry(writer, geometry, new Gml3Format(srsName, axisOrder, GmlLegacyNamespace));
        }
    }

    private readonly record struct Gml3Format(string? SrsName, AxisOrder AxisOrder, string Namespace)
    {
        public bool WritesLinesAsCurves { get; init; }

        public static Gml3Format ForSource(LayerQueryPlan plan)
        {
            var outputSrid = plan.Query.OutputSrid ??
                plan.Query.SpatialReferenceSrid ??
                plan.Descriptor.Resource.ReadSrid() ??
                SpatialReference.WGS84.Wkid;
            var axisOrder = plan.Query.OutputAxisOrder ?? AxisOrder.EastNorth;
            var srsName = FormatCrs(outputSrid, axisOrder);
            if (srsName == Crs84Urn && IsCrs84Request(plan.RequestedSrsName))
            {
                srsName = plan.RequestedSrsName;
            }

            return new Gml3Format(srsName, axisOrder, Wfs20Utilities.GmlNamespace)
            {
                WritesLinesAsCurves = plan.WritesLinesAsCurves
            };
        }

        public void WriteStart(XmlWriter writer, string elementName, string? geometryId)
        {
            writer.WriteStartElement("gml", elementName, Namespace);
            if (geometryId is not null)
            {
                writer.WriteAttributeString("gml", "id", Namespace, geometryId);
            }

            if (SrsName is null)
            {
                return;
            }

            writer.WriteAttributeString("srsName", SrsName);
            if (Namespace == Wfs20Utilities.GmlNamespace)
            {
                // GML 3.2 properties retain the standalone fragment's namespace on the outer geometry.
                writer.WriteAttributeString("xmlns", "gml", null, Namespace);
            }
        }
    }

    private static string? BuildGeometryGmlFragment(byte[]? geometryWkb, LayerQueryPlan plan)
    {
        if (geometryWkb is null || geometryWkb.Length == 0)
        {
            return null;
        }

        // A fresh reader: NTS WKBReader is not safe to share across requests.
        var geometry = RingWindingNormalizer.NormalizeToRightHandRule(new WKBReader().Read(geometryWkb));
        if (geometry.IsEmpty)
        {
            return null;
        }

        var settings = new XmlWriterSettings
        {
            OmitXmlDeclaration = true,
            ConformanceLevel = ConformanceLevel.Fragment,
            Indent = false
        };
        var builder = new StringBuilder();
        using (var writer = OutputXmlWriter.Open(builder, settings))
        {
            WriteGml31Geometry(writer, geometry, Gml3Format.ForSource(plan));
            writer.Flush();
        }

        return builder.ToString();
    }

    // Traverse nested aggregates in the same order as GmlGeometryIds.Assign on provider markup.
    private static int WriteGml31Geometry(
        XmlWriter writer, Geometry geometry, Gml3Format format, string? baseId = null, int ordinal = 0)
    {
        var gmlNamespace = format.Namespace;
        var geometryId = baseId is null ? null : GmlGeometryIds.ForOrdinal(baseId, ordinal++);
        switch (geometry)
        {
            case Point point:
                format.WriteStart(writer, "Point", geometryId);
                WriteGml3Position(writer, point.Coordinate, format);
                writer.WriteEndElement();
                break;
            case LineString line when format.WritesLinesAsCurves:
                format.WriteStart(writer, "Curve", geometryId);
                writer.WriteStartElement("gml", "segments", gmlNamespace);
                writer.WriteStartElement("gml", "LineStringSegment", gmlNamespace);
                WriteGml3PositionList(writer, line.Coordinates, format);
                writer.WriteEndElement();
                writer.WriteEndElement();
                writer.WriteEndElement();
                break;
            case LineString line:
                format.WriteStart(writer, "LineString", geometryId);
                WriteGml3PositionList(writer, line.Coordinates, format);
                writer.WriteEndElement();
                break;
            case Polygon polygon:
                format.WriteStart(writer, "Polygon", geometryId);
                WriteGml3PolygonRings(writer, polygon, format);
                writer.WriteEndElement();
                break;
            // NTS models MultiPoint, MultiLineString and MultiPolygon as GeometryCollection
            // subclasses, so these cases must precede the collection case; otherwise a
            // homogeneous aggregate is emitted as gml:MultiGeometry and a client infers a
            // mixed-geometry layer instead of the advertised multi-geometry one. GML 3.0
            // deprecated gml:MultiLineString and gml:MultiPolygon in favour of MultiCurve
            // and MultiSurface, which is also what MapGeometryPropertyType advertises for
            // these geometry types; the GML 2 writer below keeps the older spellings.
            case MultiPoint multiPoint:
                WriteAggregate(multiPoint, "MultiPoint", "pointMember");
                break;
            case MultiLineString multiLineString:
                WriteAggregate(multiLineString, "MultiCurve", "curveMember");
                break;
            case MultiPolygon multiPolygon:
                WriteAggregate(multiPolygon, "MultiSurface", "surfaceMember");
                break;
            case GeometryCollection collection:
                WriteAggregate(collection, "MultiGeometry", "geometryMember");
                break;
        }

        return ordinal;

        void WriteAggregate(GeometryCollection aggregate, string elementName, string memberElementName)
        {
            format.WriteStart(writer, elementName, geometryId);
            var nested = format with { SrsName = null };
            for (var i = 0; i < aggregate.NumGeometries; i++)
            {
                writer.WriteStartElement("gml", memberElementName, gmlNamespace);
                ordinal = WriteGml31Geometry(writer, aggregate.GetGeometryN(i), nested, baseId, ordinal);
                writer.WriteEndElement();
            }

            writer.WriteEndElement();
        }
    }

    private static void WriteGml3PolygonRings(XmlWriter writer, Polygon polygon, Gml3Format format)
    {
        WriteRing("exterior", polygon.ExteriorRing);
        for (var i = 0; i < polygon.NumInteriorRings; i++)
        {
            WriteRing("interior", polygon.GetInteriorRingN(i));
        }

        void WriteRing(string role, LineString ring)
        {
            writer.WriteStartElement("gml", role, format.Namespace);
            writer.WriteStartElement("gml", "LinearRing", format.Namespace);
            WriteGml3PositionList(writer, ring.Coordinates, format);
            writer.WriteEndElement();
            writer.WriteEndElement();
        }
    }

    private static void WriteGml2Geometry(XmlWriter writer, Geometry geometry, string srsName, AxisOrder axisOrder, bool includeSrsName)
    {
        switch (geometry)
        {
            case Point point:
                writer.WriteStartElement("gml", "Point", GmlLegacyNamespace);
                WriteSrsName(writer, srsName, includeSrsName);
                writer.WriteElementString("gml", "coordinates", GmlLegacyNamespace, FormatCoordinatePair(point.Coordinate, axisOrder, separator: ","));
                writer.WriteEndElement();
                break;
            case LineString line:
                writer.WriteStartElement("gml", "LineString", GmlLegacyNamespace);
                WriteSrsName(writer, srsName, includeSrsName);
                writer.WriteElementString("gml", "coordinates", GmlLegacyNamespace, FormatCoordinates(line.Coordinates, axisOrder));
                writer.WriteEndElement();
                break;
            case Polygon polygon:
                writer.WriteStartElement("gml", "Polygon", GmlLegacyNamespace);
                WriteSrsName(writer, srsName, includeSrsName);
                writer.WriteStartElement("gml", "outerBoundaryIs", GmlLegacyNamespace);
                writer.WriteStartElement("gml", "LinearRing", GmlLegacyNamespace);
                writer.WriteElementString("gml", "coordinates", GmlLegacyNamespace, FormatCoordinates(polygon.ExteriorRing.Coordinates, axisOrder));
                writer.WriteEndElement();
                writer.WriteEndElement();
                foreach (var interior in Enumerable.Range(0, polygon.NumInteriorRings).Select(polygon.GetInteriorRingN))
                {
                    writer.WriteStartElement("gml", "innerBoundaryIs", GmlLegacyNamespace);
                    writer.WriteStartElement("gml", "LinearRing", GmlLegacyNamespace);
                    writer.WriteElementString("gml", "coordinates", GmlLegacyNamespace, FormatCoordinates(interior.Coordinates, axisOrder));
                    writer.WriteEndElement();
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
                break;
            case MultiPoint multiPoint:
                writer.WriteStartElement("gml", "MultiPoint", GmlLegacyNamespace);
                WriteSrsName(writer, srsName, includeSrsName);
                for (var i = 0; i < multiPoint.NumGeometries; i++)
                {
                    writer.WriteStartElement("gml", "pointMember", GmlLegacyNamespace);
                    WriteGml2Geometry(writer, multiPoint.GetGeometryN(i), srsName, axisOrder, includeSrsName: false);
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
                break;
            case MultiLineString multiLineString:
                writer.WriteStartElement("gml", "MultiLineString", GmlLegacyNamespace);
                WriteSrsName(writer, srsName, includeSrsName);
                for (var i = 0; i < multiLineString.NumGeometries; i++)
                {
                    writer.WriteStartElement("gml", "lineStringMember", GmlLegacyNamespace);
                    WriteGml2Geometry(writer, multiLineString.GetGeometryN(i), srsName, axisOrder, includeSrsName: false);
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
                break;
            case MultiPolygon multiPolygon:
                writer.WriteStartElement("gml", "MultiPolygon", GmlLegacyNamespace);
                WriteSrsName(writer, srsName, includeSrsName);
                for (var i = 0; i < multiPolygon.NumGeometries; i++)
                {
                    writer.WriteStartElement("gml", "polygonMember", GmlLegacyNamespace);
                    WriteGml2Geometry(writer, multiPolygon.GetGeometryN(i), srsName, axisOrder, includeSrsName: false);
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
                break;
            case GeometryCollection collection:
                writer.WriteStartElement("gml", "MultiGeometry", GmlLegacyNamespace);
                WriteSrsName(writer, srsName, includeSrsName);
                for (var i = 0; i < collection.NumGeometries; i++)
                {
                    writer.WriteStartElement("gml", "geometryMember", GmlLegacyNamespace);
                    WriteGml2Geometry(writer, collection.GetGeometryN(i), srsName, axisOrder, includeSrsName: false);
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
                break;
        }
    }

    private static string GenerateLegacySchemaForTypes(
        IReadOnlyList<WfsFeatureTypeDescriptor> featureTypes,
        string version,
        HttpContext context)
    {
        if (IsWfs10(version) && SelectDeclaredWfs10Schema(featureTypes) is { } declaredSchema)
        {
            return declaredSchema;
        }

        return GenerateFeatureSchema(featureTypes, context, version);
    }

    // A WFS 1.0 schema document describes one namespace. When the selection spans several
    // declared schemas, the one for the first namespace in ordinal order is served.
    private static string? SelectDeclaredWfs10Schema(IReadOnlyList<WfsFeatureTypeDescriptor> featureTypes)
        => featureTypes
            .Where(static featureType => featureType.Declared.Wfs10Schema is not null)
            .OrderBy(static featureType => featureType.NamespaceUri, StringComparer.Ordinal)
            .Select(static featureType => featureType.Declared.Wfs10Schema)
            .FirstOrDefault();

    // The Filter Encoding 1.1 rewrite is depth-bounded here because it runs before the shared expression-depth guard.
    private const int MaxLegacyFilterElementDepth = FilterExpressionNormalizer.MaxExpressionDepth + 16;

    // A WFS 2.0 FILTER that still uses Filter Encoding 1.1 is rewritten, because many clients keep sending that encoding after negotiating 2.0.0.
    internal static string? NormalizeOgcFilterEncoding(string? filter)
    {
        // Cheap pre-check: an element can only be in the ogc namespace if the namespace URI
        // appears in the text, so FES 2.0 filters are not parsed an extra time.
        if (string.IsNullOrWhiteSpace(filter) ||
            !filter.Contains(OgcFilterNamespace, StringComparison.Ordinal))
        {
            return filter;
        }

        XDocument document;
        try
        {
            document = SecureXmlDocumentParser.Parse(filter, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException ex)
        {
            ThrowIfLegacyXmlLimitExceeded(ex);
            return filter;
        }

        var root = document.Root;
        if (root is null ||
            !string.Equals(root.Name.NamespaceUri(), OgcFilterNamespace, StringComparison.Ordinal) ||
            !string.Equals(root.Name.LocalName, "Filter", StringComparison.Ordinal))
        {
            return filter;
        }

        return XmlDocumentSerializer.Serialize(NormalizeLegacyFilterElement(root));
    }

    private static void ThrowIfLegacyXmlLimitExceeded(XmlException ex)
    {
        if (ex.Message.Contains("nesting depth", StringComparison.Ordinal))
        {
            throw Fes20ParseException.Reportable(
                $"Filter exceeds the maximum XML nesting depth of {MaxLegacyFilterElementDepth} elements.", ex);
        }

        if (ex.Message.Contains("element count", StringComparison.Ordinal)
            || ex.Message.Contains("namespace declaration", StringComparison.Ordinal))
        {
            throw Fes20ParseException.Reportable(
                "Filter exceeds the maximum geometry complexity and XML element limits.", ex);
        }
    }

    private static string? NormalizeLegacyFilterXml(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return null;
        }

        try
        {
            var document = SecureXmlDocumentParser.Parse(filter, LoadOptions.PreserveWhitespace);
            var root = document.Root ?? throw Fes20ParseException.Reportable("FILTER must contain a root element.");
            return XmlDocumentSerializer.Serialize(NormalizeLegacyFilterElement(root));
        }
        catch (XmlException ex)
        {
            throw Fes20ParseException.Reportable("FILTER is not well-formed XML.", ex);
        }
    }

    private static XElement NormalizeLegacyFilterElement(XElement element, int depth = 1)
    {
        if (depth > MaxLegacyFilterElementDepth)
        {
            throw Fes20ParseException.Reportable(
                $"Filter exceeds the maximum XML nesting depth of {MaxLegacyFilterElementDepth} elements.");
        }

        if (TryCreateLegacyCoordinateGeometry(element, out var normalizedGeometry))
        {
            return normalizedGeometry;
        }

        var normalized = new XElement(GetNormalizedLegacyElementName(element));
        CopyNormalizedLegacyAttributes(element, normalized);

        foreach (var node in element.Nodes())
        {
            switch (node)
            {
                case XElement child:
                    normalized.Add(NormalizeLegacyFilterElement(child, depth + 1));
                    break;
                case XCData cdata:
                    normalized.Add(new XCData(cdata.Value));
                    break;
                case XText text:
                    normalized.Add(new XText(text.Value));
                    break;
            }
        }

        return normalized;
    }

    private static XName GetNormalizedLegacyElementName(XElement element)
    {
        var localName = element.Name.LocalName switch
        {
            "PropertyName" => "ValueReference",
            "FeatureId" or "GmlObjectId" => "ResourceId",
            "outerBoundaryIs" => "exterior",
            "innerBoundaryIs" => "interior",
            _ => element.Name.LocalName
        };

        if (IsLegacyGmlElement(element) || IsKnownGmlElement(localName))
        {
            return element.Name.RenamedTo(localName, Wfs20Utilities.GmlNamespace);
        }

        if (IsLegacyFilterElement(element) || IsKnownFilterElement(localName))
        {
            return element.Name.RenamedTo(localName, Wfs20Utilities.FesNamespace);
        }

        return element.Name;
    }

    private static void CopyNormalizedLegacyAttributes(XElement source, XElement target)
    {
        foreach (var attribute in source.Attributes())
        {
            if (attribute.DeclaresNamespace())
            {
                continue;
            }

            var attributeName = attribute.Name;
            if (IsLegacyFeatureIdentifier(source.Name.LocalName, attribute.Name))
            {
                attributeName = "rid";
            }
            else if (string.Equals(attribute.Name.NamespaceUri(), GmlLegacyNamespace, StringComparison.Ordinal))
            {
                attributeName = attribute.Name.RenamedTo(attribute.Name.LocalName, Wfs20Utilities.GmlNamespace);
            }

            target.SetAttributeValue(attributeName, attribute.Value);
        }
    }

    private static bool IsLegacyFeatureIdentifier(string elementName, XName attributeName)
        => elementName switch
        {
            "FeatureId" => string.Equals(attributeName.LocalName, "fid", StringComparison.OrdinalIgnoreCase),
            "GmlObjectId" => attributeName == XName.Get("id", GmlLegacyNamespace),
            _ => false
        };

    private static bool TryCreateLegacyCoordinateGeometry(XElement element, out XElement normalizedGeometry)
    {
        normalizedGeometry = null!;
        if (!IsLegacyGmlElement(element) && !IsKnownGmlElement(element.Name.LocalName))
        {
            return false;
        }

        if (string.Equals(element.Name.LocalName, "Box", StringComparison.OrdinalIgnoreCase))
        {
            normalizedGeometry = CreateEnvelopeFromLegacyBox(element);
            return true;
        }

        if (!TryReadLegacyCoordinateTuples(element, out var coordinates))
        {
            return false;
        }

        if (string.Equals(element.Name.LocalName, "Point", StringComparison.OrdinalIgnoreCase))
        {
            normalizedGeometry = CreateNormalizedGmlElement(element, "Point");
            normalizedGeometry.Add(new XElement(
                XName.Get("pos", Wfs20Utilities.GmlNamespace),
                FormatLegacyCoordinate(coordinates[0])));
            return true;
        }

        if (string.Equals(element.Name.LocalName, "LineString", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(element.Name.LocalName, "LinearRing", StringComparison.OrdinalIgnoreCase))
        {
            normalizedGeometry = CreateNormalizedGmlElement(element, element.Name.LocalName);
            normalizedGeometry.Add(new XElement(
                XName.Get("posList", Wfs20Utilities.GmlNamespace),
                FormatLegacyCoordinateSequence(coordinates)));
            return true;
        }

        return false;
    }

    private static XElement CreateEnvelopeFromLegacyBox(XElement box)
    {
        if (!TryReadLegacyCoordinateTuples(box, out var coordinates) || coordinates.Length < 2)
        {
            throw Fes20ParseException.Reportable("GML Box must contain at least two coordinate tuples.");
        }

        var envelope = CreateNormalizedGmlElement(box, "Envelope");
        envelope.Add(new XElement(
            XName.Get("lowerCorner", Wfs20Utilities.GmlNamespace),
            FormatLegacyCoordinate(coordinates[0])));
        envelope.Add(new XElement(
            XName.Get("upperCorner", Wfs20Utilities.GmlNamespace),
            FormatLegacyCoordinate(coordinates[^1])));
        return envelope;
    }

    private static XElement CreateNormalizedGmlElement(XElement source, string localName)
    {
        var element = new XElement(source.Name.RenamedTo(localName, Wfs20Utilities.GmlNamespace));
        CopyNormalizedLegacyAttributes(source, element);
        return element;
    }

    private static bool TryReadLegacyCoordinateTuples(XElement element, out Coordinate[] coordinates)
    {
        var coordinatesElement = element.Elements()
            .FirstOrDefault(child => string.Equals(child.Name.LocalName, "coordinates", StringComparison.OrdinalIgnoreCase));
        if (coordinatesElement is not null)
        {
            coordinates = ParseLegacyCoordinatesElement(coordinatesElement);
            return true;
        }

        var coordElements = element.Elements()
            .Where(child => string.Equals(child.Name.LocalName, "coord", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (coordElements.Length > 0)
        {
            Fes20Parser.EnsureCoordinateCountWithinLimits(coordElements.Length);
            coordinates = coordElements.Select(ParseLegacyCoordElement).ToArray();
            return true;
        }

        coordinates = [];
        return false;
    }

    private static Coordinate[] ParseLegacyCoordinatesElement(XElement coordinatesElement)
    {
        var coordinateSeparator = coordinatesElement.Attribute("cs")?.Value ?? ",";
        var tupleSeparator = coordinatesElement.Attribute("ts")?.Value ?? " ";
        var decimalSeparator = coordinatesElement.Attribute("decimal")?.Value ?? ".";

        // Apply the shared filter-geometry limits before splitting and rewriting, so an
        // oversized list is rejected without materialising it.
        var coordinateText = coordinatesElement.Value;
        Fes20Parser.EnsureGeometryTextWithinLimits(coordinateText);
        var tuples = SplitLegacyCoordinateTuples(coordinateText, tupleSeparator);
        if (tuples.Length == 0)
        {
            throw Fes20ParseException.Reportable("GML coordinates must contain at least one coordinate tuple.");
        }

        Fes20Parser.EnsureCoordinateCountWithinLimits(tuples.Length);

        var coordinates = new Coordinate[tuples.Length];
        for (var index = 0; index < tuples.Length; index++)
        {
            var ordinates = tuples[index].Split(
                coordinateSeparator,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (ordinates.Length < 2)
            {
                throw Fes20ParseException.Reportable("GML coordinate tuple must contain at least two ordinates.");
            }

            coordinates[index] = new Coordinate(
                ParseLegacyOrdinate(ordinates[0], decimalSeparator),
                ParseLegacyOrdinate(ordinates[1], decimalSeparator));
        }

        return coordinates;
    }

    private static string[] SplitLegacyCoordinateTuples(string value, string tupleSeparator)
    {
        if (string.IsNullOrWhiteSpace(tupleSeparator))
        {
            return value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        return string.Equals(tupleSeparator, " ", StringComparison.Ordinal)
            ? value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : value.Split(tupleSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static Coordinate ParseLegacyCoordElement(XElement coordElement)
    {
        var x = coordElement.Elements()
            .FirstOrDefault(child => string.Equals(child.Name.LocalName, "X", StringComparison.OrdinalIgnoreCase))
            ?.Value;
        var y = coordElement.Elements()
            .FirstOrDefault(child => string.Equals(child.Name.LocalName, "Y", StringComparison.OrdinalIgnoreCase))
            ?.Value;
        if (string.IsNullOrWhiteSpace(x) || string.IsNullOrWhiteSpace(y))
        {
            throw Fes20ParseException.Reportable("GML coord must contain X and Y ordinates.");
        }

        return new Coordinate(ParseLegacyOrdinate(x, "."), ParseLegacyOrdinate(y, "."));
    }

    private static double ParseLegacyOrdinate(string value, string decimalSeparator)
    {
        if (!string.Equals(decimalSeparator, ".", StringComparison.Ordinal))
        {
            value = value.Replace(decimalSeparator, ".", StringComparison.Ordinal);
        }

        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var ordinate) ||
            !double.IsFinite(ordinate))
        {
            throw Fes20ParseException.Reportable("GML coordinate ordinate must be a finite number.");
        }

        return ordinate;
    }

    private static string FormatLegacyCoordinate(Coordinate coordinate)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"{coordinate.X:R} {coordinate.Y:R}");

    private static string FormatLegacyCoordinateSequence(Coordinate[] coordinates)
    {
        var builder = new StringBuilder(coordinates.Length * 24);
        for (var index = 0; index < coordinates.Length; index++)
        {
            if (index > 0)
            {
                builder.Append(' ');
            }

            builder.Append(coordinates[index].X.ToString("R", CultureInfo.InvariantCulture));
            builder.Append(' ');
            builder.Append(coordinates[index].Y.ToString("R", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    private static bool IsLegacyFilterElement(XElement element)
        => string.Equals(element.Name.NamespaceUri(), OgcFilterNamespace, StringComparison.Ordinal) ||
           string.Equals(element.Name.NamespaceUri(), Wfs20Utilities.FesNamespace, StringComparison.Ordinal);

    private static bool IsLegacyGmlElement(XElement element)
        => string.Equals(element.Name.NamespaceUri(), GmlLegacyNamespace, StringComparison.Ordinal) ||
           string.Equals(element.Name.NamespaceUri(), Wfs20Utilities.GmlNamespace, StringComparison.Ordinal);

    private static bool IsKnownFilterElement(string localName)
        => localName is
            "Filter" or
            "And" or
            "Or" or
            "Not" or
            "PropertyIsEqualTo" or
            "PropertyIsNotEqualTo" or
            "PropertyIsLessThan" or
            "PropertyIsGreaterThan" or
            "PropertyIsLessThanOrEqualTo" or
            "PropertyIsGreaterThanOrEqualTo" or
            "PropertyIsLike" or
            "PropertyIsNil" or
            "PropertyIsNull" or
            "PropertyIsBetween" or
            "LowerBoundary" or
            "UpperBoundary" or
            "BBOX" or
            "Intersects" or
            "Contains" or
            "Within" or
            "Crosses" or
            "Touches" or
            "Overlaps" or
            "Disjoint" or
            "Equals" or
            "DWithin" or
            "Beyond" or
            "Distance" or
            "ValueReference" or
            "Literal" or
            "ResourceId";

    private static bool IsKnownGmlElement(string localName)
        => localName is
            "Envelope" or
            "Box" or
            "lowerCorner" or
            "upperCorner" or
            "Point" or
            "LineString" or
            "Curve" or
            "Polygon" or
            "Surface" or
            "exterior" or
            "interior" or
            "outerBoundaryIs" or
            "innerBoundaryIs" or
            "LinearRing" or
            "pos" or
            "posList" or
            "coordinates" or
            "coord" or
            "X" or
            "Y";

    private static bool IsLegacyXmlOutputFormat(string version, string? outputFormat)
    {
        if (string.IsNullOrWhiteSpace(outputFormat))
        {
            return true;
        }

        var normalized = outputFormat.Trim();
        if (string.Equals(normalized, "text/xml", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "application/xml", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, MediaTypes.Gml, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (TryGetTextXmlGmlSubtype(normalized, out var subtype))
        {
            return IsWfs10(version)
                ? string.Equals(subtype, "gml/2.1.2", StringComparison.OrdinalIgnoreCase)
                : string.Equals(subtype, "gml/3.1.1", StringComparison.OrdinalIgnoreCase);
        }

        return IsWfs10(version)
            ? string.Equals(normalized, "GML2", StringComparison.OrdinalIgnoreCase)
            : string.Equals(normalized, "GML3", StringComparison.OrdinalIgnoreCase) ||
              string.Equals(normalized, "GML3.1", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetTextXmlGmlSubtype(string outputFormat, out string subtype)
    {
        subtype = string.Empty;
        var parts = outputFormat.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2 || !string.Equals(parts[0], "text/xml", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        foreach (var part in parts[1..])
        {
            var separatorIndex = part.IndexOf('=');
            if (separatorIndex <= 0 || separatorIndex == part.Length - 1)
            {
                continue;
            }

            var key = part[..separatorIndex].Trim();
            if (!string.Equals(key, "subtype", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            subtype = part[(separatorIndex + 1)..].Trim().Trim('"', '\'');
            return true;
        }

        return false;
    }

    private static void WriteSrsName(XmlWriter writer, string srsName, bool includeSrsName)
    {
        if (includeSrsName)
        {
            writer.WriteAttributeString("srsName", srsName);
        }
    }

    private static string FormatCoordinates(IEnumerable<Coordinate> coordinates, AxisOrder axisOrder)
        => string.Join(" ", coordinates.Select(coordinate => FormatCoordinatePair(coordinate, axisOrder, separator: ",")));

    private static void WriteGml3Position(XmlWriter writer, Coordinate coordinate, Gml3Format format)
    {
        writer.WriteStartElement("gml", "pos", format.Namespace);
        var position = FormatCoordinatePair(coordinate, format.AxisOrder, separator: " ");
        var height = coordinate.Z;
        if (!double.IsNaN(height))
        {
            writer.WriteAttributeString("srsDimension", "3");
            position += " " + FormatOrdinate(height);
        }

        writer.WriteString(position);
        writer.WriteEndElement();
    }

    // A geometry with heights writes them as the third ordinate of every position and says so with
    // srsDimension, as GML 3 requires for positions longer than two ordinates.
    private static void WriteGml3PositionList(XmlWriter writer, Coordinate[] coordinates, Gml3Format format)
    {
        var axisOrder = format.AxisOrder;
        var hasZ = Array.Exists(coordinates, static coordinate => !double.IsNaN(coordinate.Z));
        writer.WriteStartElement("gml", "posList", format.Namespace);
        if (hasZ)
        {
            writer.WriteAttributeString("srsDimension", "3");
        }

        writer.WriteString(string.Join(" ", coordinates.Select(coordinate => hasZ
            ? FormatCoordinatePair(coordinate, axisOrder, separator: " ") + " " + FormatOrdinate(double.IsNaN(coordinate.Z) ? 0 : coordinate.Z)
            : FormatCoordinatePair(coordinate, axisOrder, separator: " "))));
        writer.WriteEndElement();
    }

    private static string FormatCoordinatePair(Coordinate coordinate, AxisOrder axisOrder, string separator)
    {
        var first = axisOrder == AxisOrder.NorthEast ? coordinate.Y : coordinate.X;
        var second = axisOrder == AxisOrder.NorthEast ? coordinate.X : coordinate.Y;
        return FormatOrdinate(first) + separator + FormatOrdinate(second);
    }

    private static string FormatOrdinate(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static bool TryParseCornerPair(string value, out double first, out double second)
    {
        first = 0;
        second = 0;
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 2 &&
               double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out first) &&
               double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out second);
    }

    private static string ToLegacyEpsgSrs(string crs)
    {
        var marker = crs.LastIndexOf(':');
        return marker >= 0 && marker + 1 < crs.Length
            ? "EPSG:" + crs[(marker + 1)..]
            : crs;
    }

    private static bool IsWfs10(string? version)
        => string.Equals(version, Wfs10Version, StringComparison.OrdinalIgnoreCase);

    private static bool IsWfs11(string? version)
        => string.Equals(version, Wfs11Version, StringComparison.OrdinalIgnoreCase);

    private static string BuildWfs11Exception(string code, string message, string? locator)
        => OwsExceptionReport.Build(
            OwsExceptionEnvelope.Ows10WithSchema,
            new OwsExceptionPayload(code, message) { Locator = locator });

    private static string BuildWfs10Exception(string code, string message, string? locator)
    {
        var locatorAttribute = string.IsNullOrWhiteSpace(locator)
            ? string.Empty
            : $" locator=\"{XmlEscape(locator!)}\"";
        return $$"""
<?xml version="1.0" encoding="UTF-8"?>
<ogc:ServiceExceptionReport xmlns:ogc="http://www.opengis.net/ogc" version="1.2.0">
  <ogc:ServiceException code="{{XmlEscape(code)}}"{{locatorAttribute}}>{{XmlEscape(message)}}</ogc:ServiceException>
</ogc:ServiceExceptionReport>
""";
    }

    private sealed class LegacyXmlResult(string xml, string contentType, int statusCode = StatusCodes.Status200OK) : IResult
    {
        public int? RetryAfterSeconds { get; init; }

        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = statusCode;
            httpContext.Response.Headers.ContentType = contentType;
            if (RetryAfterSeconds is > 0 and var retryAfter)
            {
                httpContext.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);
            }

            await httpContext.Response.WriteAsync(xml, Encoding.UTF8, httpContext.RequestAborted).ConfigureAwait(false);
        }
    }
}
