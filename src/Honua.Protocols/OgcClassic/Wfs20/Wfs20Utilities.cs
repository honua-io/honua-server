// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using Honua.Core.Configuration;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Validation;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Classic.Wfs20;

internal static class Wfs20Utilities
{
    public const string Version = "2.0.0";

    public const string ServiceType = "WFS";

    public static string FormatUpdateSequence(long revision) =>
        revision.ToString(CultureInfo.InvariantCulture);

    public static readonly ImmutableArray<string> Crs84Identifiers =
    [
        "CRS:84",
        "urn:ogc:def:crs:OGC:1.3:CRS84",
        "http://www.opengis.net/def/crs/OGC/1.3/CRS84"
    ];

    public const string WfsNamespace = "http://www.opengis.net/wfs/2.0";

    public const string FesNamespace = "http://www.opengis.net/fes/2.0";

    public const string GmlNamespace = "http://www.opengis.net/gml/3.2";

    public const string OwsNamespace = "http://www.opengis.net/ows/1.1";

    public const string XLinkNamespace = "http://www.w3.org/1999/xlink";

    public const string XsiNamespace = "http://www.w3.org/2001/XMLSchema-instance";

    public const string XsdNamespace = "http://www.w3.org/2001/XMLSchema";

    public static class Operations
    {
        public const string GetCapabilities = "GetCapabilities";
        public const string DescribeFeatureType = "DescribeFeatureType";
        public const string GetFeature = "GetFeature";
        public const string GetPropertyValue = "GetPropertyValue";
        public const string Transaction = "Transaction";
        public const string ListStoredQueries = "ListStoredQueries";
        public const string DescribeStoredQueries = "DescribeStoredQueries";
        public const string CreateStoredQuery = "CreateStoredQuery";
        public const string DropStoredQuery = "DropStoredQuery";
        public const string LockFeature = "LockFeature";
        public const string GetFeatureWithLock = "GetFeatureWithLock";
    }

    public static class OutputFormats
    {
        public const string Gml32 = MediaTypes.Gml;
        public const string Gml32Simplified = "GML3.2";
        public const string GeoJson = "application/geo+json";
        public const string Csv = "text/csv";
        public const string Json = "application/json";
        public const string Shapefile = "application/x-shapefile";
        public const string GeoPackage = "application/geopackage+sqlite3";
        public const string FlatGeobuf = "application/flatgeobuf";

        public const string Default = Gml32;

        public static readonly ImmutableArray<string> All = ImmutableArray.Create(
            Gml32,
            Gml32Simplified,
            GeoJson,
            Csv,
            Json,
            Shapefile,
            GeoPackage,
            FlatGeobuf);

        public static string NormalizeOutputFormat(string? format)
        {
            if (string.IsNullOrEmpty(format))
                return Default;

            return format.ToLowerInvariant() switch
            {
                "gml3.2" or "gml32" or "gml" => Gml32,
                "application/gml+xml" => Gml32,
                "application/gml+xml;version=3.2" => Gml32,
                "application/gml+xml; version=3.2" => Gml32,
                "application/xml" or "text/xml" => Gml32,
                "geojson" or "application/geo+json" => GeoJson,
                "json" or "application/json" => Json,
                "csv" or "text/csv" => Csv,
                "shape-zip" or "shapefile" or "shp" or "application/x-shapefile" => Shapefile,
                "geopackage" or "gpkg" or "application/geopackage+sqlite3" => GeoPackage,
                "flatgeobuf" or "fgb" or "application/flatgeobuf" => FlatGeobuf,
                _ => format // Pass through unknown formats
            };
        }
    }

    public static class ParameterNames
    {
        // Common parameters
        public const string Service = "SERVICE";
        public const string Version = "VERSION";
        public const string Request = "REQUEST";
        public const string Namespace = "NAMESPACE";

        // GetCapabilities parameters
        public const string AcceptVersions = "ACCEPTVERSIONS";
        public const string Sections = "SECTIONS";
        public const string AcceptFormats = "ACCEPTFORMATS";
        public const string UpdateSequence = "UPDATESEQUENCE";

        // DescribeFeatureType parameters
        public const string TypeNames = "TYPENAMES";
        public const string TypeName = "TYPENAME";
        public const string OutputFormat = "OUTPUTFORMAT";

        // GetFeature parameters
        public const string Count = "COUNT";
        public const string MaxFeatures = "MAXFEATURES";
        public const string StartIndex = "STARTINDEX";
        public const string SortBy = "SORTBY";
        public const string Filter = "FILTER";
        public const string CqlFilter = "CQL_FILTER";
        public const string ViewParams = "VIEWPARAMS";
        public const string BBox = "BBOX";
        public const string ResourceId = "RESOURCEID";
        public const string FeatureId = "FEATUREID";
        public const string ResultType = "RESULTTYPE";
        public const string StoredQueryId = "STOREDQUERY_ID";
        public const string Id = "ID";
        public const string PropertyName = "PROPERTYNAME";
        public const string ValueReference = "VALUEREFERENCE";
        public const string Srs = "SRS";
        public const string SrsName = "SRSNAME";
        public const string Resolve = "RESOLVE";
        public const string ResolveDepth = "RESOLVEDEPTH";
        public const string ResolveTimeout = "RESOLVETIMEOUT";

        // Transaction parameters
        public const string LockId = "LOCKID";
        public const string ReleaseAction = "RELEASEACTION";
    }

    public static class AllowedQueryParameters
    {
        public static readonly ImmutableHashSet<string> GetCapabilities = ImmutableHashSet.Create(
            StringComparer.OrdinalIgnoreCase,
            ParameterNames.Service,
            ParameterNames.Version,
            ParameterNames.Request,
            ParameterNames.AcceptVersions,
            ParameterNames.Sections,
            ParameterNames.AcceptFormats,
            ParameterNames.UpdateSequence);

        public static readonly ImmutableHashSet<string> DescribeFeatureType = ImmutableHashSet.Create(
            StringComparer.OrdinalIgnoreCase,
            ParameterNames.Service,
            ParameterNames.Version,
            ParameterNames.Request,
            ParameterNames.TypeNames,
            ParameterNames.TypeName,
            ParameterNames.Namespace,
            ParameterNames.OutputFormat);

        public static readonly ImmutableHashSet<string> GetFeature = ImmutableHashSet.Create(
            StringComparer.OrdinalIgnoreCase,
            ParameterNames.Service,
            ParameterNames.Version,
            ParameterNames.Request,
            ParameterNames.TypeNames,
            ParameterNames.TypeName,
            ParameterNames.Namespace,
            ParameterNames.OutputFormat,
            ParameterNames.Count,
            ParameterNames.MaxFeatures,
            ParameterNames.StartIndex,
            ParameterNames.SortBy,
            ParameterNames.Filter,
            ParameterNames.CqlFilter,
            ParameterNames.BBox,
            ParameterNames.ResourceId,
            ParameterNames.FeatureId,
            ParameterNames.ResultType,
            ParameterNames.StoredQueryId,
            ParameterNames.Id,
            ParameterNames.PropertyName,
            ParameterNames.Srs,
            ParameterNames.SrsName,
            ParameterNames.Resolve);

        public static readonly ImmutableHashSet<string> GetPropertyValue = ImmutableHashSet.Create(
            StringComparer.OrdinalIgnoreCase,
            ParameterNames.Service,
            ParameterNames.Version,
            ParameterNames.Request,
            ParameterNames.TypeNames,
            ParameterNames.TypeName,
            ParameterNames.Namespace,
            ParameterNames.OutputFormat,
            ParameterNames.Count,
            ParameterNames.MaxFeatures,
            ParameterNames.StartIndex,
            ParameterNames.Filter,
            ParameterNames.CqlFilter,
            ParameterNames.BBox,
            ParameterNames.ResourceId,
            ParameterNames.FeatureId,
            ParameterNames.StoredQueryId,
            ParameterNames.Id,
            ParameterNames.PropertyName,
            ParameterNames.ValueReference,
            ParameterNames.Srs,
            ParameterNames.SrsName,
            ParameterNames.Resolve);
    }

    public static readonly ImmutableHashSet<string> GetCapabilitiesSections = ImmutableHashSet.Create(
        StringComparer.OrdinalIgnoreCase,
        "All",
        "ServiceIdentification",
        "ServiceProvider",
        "OperationsMetadata",
        "FeatureTypeList",
        "Filter_Capabilities");

    public static class ConformanceClasses
    {
        public const string Core = "http://www.opengis.net/spec/wfs-2/2.0/conf/Core";
        public const string KvpEncoding = "http://www.opengis.net/spec/wfs-2/2.0/conf/KVP-WFS";
        public const string XmlEncoding = "http://www.opengis.net/spec/wfs-2/2.0/conf/XML-WFS";
        public const string BasicWfs = "http://www.opengis.net/spec/wfs-2/2.0/conf/Basic-WFS";
        public const string TransactionalWfs = "http://www.opengis.net/spec/wfs-2/2.0/conf/Transactional-WFS";
        public const string LockingWfs = "http://www.opengis.net/spec/wfs-2/2.0/conf/Locking-WFS";
        public const string InheritanceWfs = "http://www.opengis.net/spec/wfs-2/2.0/conf/Inheritance-WFS";
        public const string RemoteResolveWfs = "http://www.opengis.net/spec/wfs-2/2.0/conf/Remote-Resolve-WFS";
        public const string ResponsePagingWfs = "http://www.opengis.net/spec/wfs-2/2.0/conf/Response-Paging-WFS";
        public const string StandardJoinsWfs = "http://www.opengis.net/spec/wfs-2/2.0/conf/Standard-Joins-WFS";
        public const string SpatialJoinsWfs = "http://www.opengis.net/spec/wfs-2/2.0/conf/Spatial-Joins-WFS";
        public const string TemporalJoinsWfs = "http://www.opengis.net/spec/wfs-2/2.0/conf/Temporal-Joins-WFS";
        public const string FeatureVersionsWfs = "http://www.opengis.net/spec/wfs-2/2.0/conf/Feature-Versions-WFS";
        public const string ManageStoredQueriesWfs = "http://www.opengis.net/spec/wfs-2/2.0/conf/Manage-Stored-Queries-WFS";

        // FES 2.0 conformance classes
        public const string QueryFilter = "http://www.opengis.net/spec/filter-2/2.0/conf/Query";
        public const string AdHocQuery = "http://www.opengis.net/spec/filter-2/2.0/conf/AdHocQuery";
        public const string ResourceIdentification = "http://www.opengis.net/spec/filter-2/2.0/conf/ResourceIdentification";
        public const string MinimumStandardFilter = "http://www.opengis.net/spec/filter-2/2.0/conf/MinStandardFilter";
        public const string StandardFilter = "http://www.opengis.net/spec/filter-2/2.0/conf/StandardFilter";
        public const string MinimumSpatialFilter = "http://www.opengis.net/spec/filter-2/2.0/conf/MinSpatialFilter";
        public const string SpatialFilter = "http://www.opengis.net/spec/filter-2/2.0/conf/SpatialFilter";
        public const string MinimumTemporalFilter = "http://www.opengis.net/spec/filter-2/2.0/conf/MinTemporalFilter";
        public const string TemporalFilter = "http://www.opengis.net/spec/filter-2/2.0/conf/TemporalFilter";
        public const string VersionNav = "http://www.opengis.net/spec/filter-2/2.0/conf/VersionNav";
        public const string SortingWfs = "http://www.opengis.net/spec/filter-2/2.0/conf/Sorting";
        public const string ExtendedOperators = "http://www.opengis.net/spec/filter-2/2.0/conf/ExtendedOperators";
        public const string MinimumXPath = "http://www.opengis.net/spec/filter-2/2.0/conf/MinXPath";
        public const string SchemaElementFunc = "http://www.opengis.net/spec/filter-2/2.0/conf/SchemaElementFunc";
    }

    public const int DefaultMaxFeatures = 1000;

    public const int MaxFeaturesPerRequest = 10000;

    public const string DefaultSrs = "EPSG:4326";

    public static string? GetQueryValue(IQueryCollection query, string primaryName, params string[] aliases)
    {
        var value = query[primaryName].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        foreach (var alias in aliases)
        {
            value = query[alias].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    public static bool TryParseSections(
        string? sections,
        out ImmutableHashSet<string>? requestedSections,
        out string? errorMessage)
    {
        requestedSections = null;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(sections))
        {
            return true;
        }

        var parts = sections.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Any(string.IsNullOrWhiteSpace))
        {
            errorMessage = "SECTIONS contains an empty section name.";
            return false;
        }

        var parsedSections = ImmutableHashSet.CreateBuilder<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var section in parts)
        {
            if (!GetCapabilitiesSections.Contains(section))
            {
                errorMessage = $"Unsupported SECTIONS value '{section}'.";
                return false;
            }

            parsedSections.Add(section);
        }

        if (parsedSections.Count == 0 || parsedSections.Contains("All"))
        {
            return true;
        }

        requestedSections = parsedSections.ToImmutable();
        return true;
    }

    public static int CompareUpdateSequence(string? requestedUpdateSequence, string currentUpdateSequence)
    {
        if (string.IsNullOrWhiteSpace(requestedUpdateSequence))
        {
            return -1;
        }

        if (long.TryParse(requestedUpdateSequence, NumberStyles.Integer, CultureInfo.InvariantCulture, out var requestedLong) &&
            long.TryParse(currentUpdateSequence, NumberStyles.Integer, CultureInfo.InvariantCulture, out var currentLong))
        {
            return requestedLong.CompareTo(currentLong);
        }

        return string.Compare(requestedUpdateSequence, currentUpdateSequence, StringComparison.Ordinal);
    }

    public static bool IsXmlCapabilitiesFormat(string format)
    {
        var normalized = format.Split(';', 2)[0].Trim();
        return string.Equals(normalized, "application/xml", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(normalized, "text/xml", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith("+xml", StringComparison.OrdinalIgnoreCase);
    }

    public static string[] ParseTypeNames(string? typeNames)
    {
        if (string.IsNullOrEmpty(typeNames))
            return Array.Empty<string>();

        return typeNames.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public static LimitsOptions? ResolveLimits(HttpContext? context)
        => context is null ? null : EffectiveLimits.For(context.RequestServices);

    public static int ResolveMaxFeatures(LimitsOptions? limits)
        => limits?.Query.MaxRecordCount is > 0 ? limits.Query.MaxRecordCount : MaxFeaturesPerRequest;

    public static int ResolveDefaultFeatures(LimitsOptions? limits)
    {
        var max = ResolveMaxFeatures(limits);
        var defaultCount = limits?.Query.DefaultRecordCount is > 0 ? limits.Query.DefaultRecordCount : DefaultMaxFeatures;
        return Math.Min(defaultCount, max);
    }

    public static bool TryParseCount(string? count, LimitsOptions? limits, out int value)
    {
        var defaultValue = ResolveDefaultFeatures(limits);
        if (string.IsNullOrWhiteSpace(count))
        {
            value = defaultValue;
            return true;
        }

        if (!int.TryParse(count, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedValue) || parsedValue < 0)
        {
            value = defaultValue;
            return false;
        }

        value = Math.Min(parsedValue, ResolveMaxFeatures(limits));
        return true;
    }

    public static bool TryParseStartIndex(string? startIndex, out int value)
    {
        if (string.IsNullOrWhiteSpace(startIndex))
        {
            value = 0;
            return true;
        }

        if (!int.TryParse(startIndex, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedValue) || parsedValue < 0)
        {
            value = 0;
            return false;
        }

        value = parsedValue;
        return true;
    }

    public static bool TryNormalizeResultType(string? resultType, out string normalizedResultType)
    {
        normalizedResultType = "results";

        if (string.IsNullOrWhiteSpace(resultType))
        {
            return true;
        }

        if (string.Equals(resultType, "results", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(resultType, "hits", StringComparison.OrdinalIgnoreCase))
        {
            normalizedResultType = "hits";
            return true;
        }

        normalizedResultType = resultType;
        return false;
    }

    public static bool AcceptHeaderExplicitlyRejectsXml(HttpRequest request)
    {
        var acceptHeader = request.Headers.Accept;
        if (XmlContentNegotiation.IsXmlAccepted(acceptHeader.ToString(), ["application/xml"]))
        {
            return false;
        }

        var ranges = ContentNegotiationHelpers.ParseAcceptHeader(acceptHeader);
        return ranges.Any(range => range.Quality <= 0 && CouldMatchApplicationXml(range));
    }

    private static bool CouldMatchApplicationXml(ContentNegotiationHelpers.AcceptMediaRange range)
    {
        if (string.Equals(range.Type, "*", StringComparison.Ordinal))
        {
            return range.Subtype is "*" or "xml";
        }

        if (!string.Equals(range.Type, "application", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return range.Subtype is "*" or "xml";
    }
}

internal sealed record Wfs20XmlQueryParameters(
    string? TypeNames,
    string? PropertyName,
    string? SrsName,
    string? Filter,
    string? SortBy);
