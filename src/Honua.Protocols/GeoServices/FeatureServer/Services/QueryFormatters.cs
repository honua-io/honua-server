// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.IO.Pipelines;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.GeoJson;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Services;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices;
using Microsoft.Extensions.Options;
using NetTopologySuite.Algorithm;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NtsGeometryType = NetTopologySuite.IO.GeometryType;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

internal sealed class QueryFormatter
{
    private static readonly HashSet<string> UndeclaredObjectIdProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        FieldNames.ObjectId
    };

    private readonly GeometryLimits _geometryLimits;
    private readonly GeoParquetLimits _geoParquetLimits;
    private readonly PbfQueryFormatter _pbfFormatter;
    private readonly ILogger<QueryFormatter> _logger;

    public QueryFormatter(IOptions<LimitsOptions> limitsOptions, PbfQueryFormatter pbfFormatter, ILogger<QueryFormatter> logger)
    {
        _geometryLimits = limitsOptions?.Value?.Geometry ?? new GeometryLimits();
        _geoParquetLimits = (limitsOptions?.Value?.GeoParquet ?? new GeoParquetLimits()).ForQuery();
        _pbfFormatter = pbfFormatter;
        _logger = logger;
    }

    public ValueTask<(object response, string contentType)> FormatQueryResultAsync(
        QueryResult<Feature> result,
        MetadataV2Object resource,
        string format,
        bool returnGeometry,
        int? outputSrid,
        bool returnZ,
        bool returnM,
        int? geometryPrecision,
        double? maxAllowableOffset,
        string[]? outFields = null,
        bool suppressObjectId = false,
        bool returnCentroid = false,
        int? requestedOutputSrid = null,
        QuantizationTransform? quantizationTransform = null)
    {
        ArgumentNullException.ThrowIfNull(resource);

        var effectiveLimits = GeometryOutputProcessor.CreateGeoServicesEffectiveLimits(
            _geometryLimits,
            new GeometryOutputProcessor.GeoServicesGeometryLimitOptions
            {
                PrecisionOverride = geometryPrecision,
                MaxAllowableOffset = maxAllowableOffset,
                GeometrySrid = outputSrid ?? resource.ReadSrid() ?? SpatialReference.WGS84.Wkid
            });

        return format.ToLowerInvariant() switch
        {
            "pbf" => ValueTask.FromResult<(object response, string contentType)>(
                _pbfFormatter.FormatAsPbfStream(result, resource, new PbfStreamEncodingOptions
                {
                    ReturnGeometry = returnGeometry,
                    ReturnCentroid = returnCentroid,
                    OutputSrid = outputSrid,
                    RequestedOutputSrid = requestedOutputSrid,
                    ReturnZ = returnZ,
                    ReturnM = returnM,
                    GeometryPrecision = geometryPrecision,
                    MaxAllowableOffset = maxAllowableOffset,
                    OutFields = outFields,
                    QuantizationTransform = quantizationTransform
                })),
            // GeoJSON carries a declared Z as its optional third ordinate (RFC 7946 §3.1.1) whatever
            // returnZ says, as every other GeoJSON output does; returnZ still governs the JSON formats.
            "geojson" => ValueTask.FromResult<(object response, string contentType)>(
                FormatAsGeoJson(result, resource, returnGeometry, returnZ || resource.Display?.HasZ == true, returnM, effectiveLimits, outFields)),
            "json" => ValueTask.FromResult<(object response, string contentType)>(
                FormatAsGeoServicesJson(result, resource, returnGeometry, outputSrid, returnZ, returnM, effectiveLimits, outFields, suppressObjectId, returnCentroid, requestedOutputSrid)),
            "parquet" => new ValueTask<(object response, string contentType)>(
                FormatParquetAsync(new GeoParquetPage(result, resource), new GeoParquetStreamEncodingOptions
                {
                    ReturnGeometry = returnGeometry,
                    OutputSrid = outputSrid,
                    ReturnZ = returnZ,
                    ReturnM = returnM,
                    GeometryLimits = effectiveLimits,
                    OutFields = outFields,
                })),
            "arrow" => new ValueTask<(object response, string contentType)>(
                FormatArrowAsync(
                    result,
                    resource,
                    returnGeometry,
                    outputSrid,
                    returnZ,
                    returnM,
                    effectiveLimits,
                    outFields)),
            // T6: do NOT silently fall back to GeoServices JSON for an unknown or
            // gated-off output format. The `f`/output-format value is validated (and
            // capability-gated) at the endpoint seam (TryValidateOutputFormat) before dispatch,
            // so only a supported format reaches here; an unrecognised token is a programming
            // error, not a request to coerce to JSON. Fail loudly instead of returning a
            // wrong-format 200.
            _ => throw new NotSupportedException(
                $"Output format '{format}' is not a supported GeoServices query output format.")
        };
    }

    private async Task<(object response, string contentType)> FormatParquetAsync(
        GeoParquetPage page, GeoParquetStreamEncodingOptions options)
    {
        var (response, contentType) = await GeoParquetFeatureWriter.FormatAsGeoParquetStreamAsync(page, options with
        {
            ObjectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(page.Resource),
            Logger = _logger,
            EncodingLimits = _geoParquetLimits
        }).ConfigureAwait(false);

        return (Results.Stream(response, contentType), contentType);
    }

    private static async Task<(object response, string contentType)> FormatArrowAsync(
        QueryResult<Feature> result,
        MetadataV2Object resource,
        bool returnGeometry,
        int? outputSrid,
        bool returnZ,
        bool returnM,
        GeometryLimits effectiveLimits,
        string[]? outFields)
    {
        var (response, contentType) = await GeoArrowQueryFormatter.FormatAsGeoArrowAsync(
            result,
            resource,
            returnGeometry,
            outputSrid,
            returnZ,
            returnM,
            effectiveLimits,
            outFields);

        return (response, contentType);
    }

    private static (object response, string contentType) FormatAsGeoServicesJson(
        QueryResult<Feature> result,
        MetadataV2Object resource,
        bool returnGeometry,
        int? outputSrid,
        bool returnZ,
        bool returnM,
        GeometryLimits geometryLimits,
        string[]? outFields,
        bool suppressObjectId = false,
        bool returnCentroid = false,
        int? requestedOutputSrid = null)
    {
        var objectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource);
        var allDeclaredAttributeFields = resource.SchemaFields
            .Where(static field => !IsGeometryField(field))
            .Select(static field => field.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var visibleDeclaredAttributeFields = resource.SchemaFields
            .Where(static field => !field.Hidden && !IsGeometryField(field))
            .Select(static field => field.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var runtimeFields = DetectRuntimeFields(result.Items, allDeclaredAttributeFields, objectIdFieldName);
        var runtimeFieldNames = runtimeFields
            .Select(field => field.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Preserve the distinct timestamp and calendar-date wire representations.
        var temporalFieldTypes = GeoServicesFieldConventions.ResolveTemporalFieldTypes(resource);
        GeoServicesFeature[] features = result.Items
            .Select(f => ConvertToGeoServicesFeature(
                f,
                returnGeometry,
                ShouldReturnCentroid(resource, returnCentroid),
                outputSrid,
                outFields,
                visibleDeclaredAttributeFields,
                runtimeFieldNames,
                temporalFieldTypes,
                objectIdFieldName,
                returnZ,
                returnM,
                geometryLimits,
                suppressObjectId))
            .ToArray();
        var queryFields = BuildQueryFields(resource, outFields, objectIdFieldName, runtimeFields, suppressObjectId);
        var displayFieldName = ResolveDisplayFieldName(resource, queryFields, objectIdFieldName);
        var geometryType = resource.ReadGeometryType();
        var hasGeometry = geometryType != MetadataV2GeometryType.None || resource.FindPrimaryGeometryField() is not null;
        var hasZ = false;
        var hasM = false;
        if (hasGeometry && returnGeometry)
        {
            hasZ = features.Any(feature => feature.Geometry?.HasZ == true);
            hasM = features.Any(feature => feature.Geometry?.HasM == true);
        }

        var srid = outputSrid ?? resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
        // GSR convention: wkid echoes the client's requested identifier while latestWkid
        // carries the canonical EPSG code. When the client requested a Web Mercator alias
        // (e.g. outSR=102100) that normalized to EPSG:3857, echo {wkid:102100, latestWkid:3857}.
        // Absent an aliased request, both fields carry the canonical SRID.
        var spatialReference = hasGeometry
            ? requestedOutputSrid.HasValue
                ? new GeoServicesSpatialReference { Wkid = requestedOutputSrid.Value, LatestWkid = srid }
                : new GeoServicesSpatialReference { Wkid = srid, LatestWkid = srid }
            : null;

        var response = new QueryResponse
        {
            ObjectIdFieldName = objectIdFieldName,
            GeometryType = hasGeometry ? MapGeometryType(geometryType) : null,
            SpatialReference = spatialReference,
            DisplayFieldName = displayFieldName,
            Fields = queryFields,
            HasZ = hasZ,
            HasM = hasM,
            Features = features,
            ExceededTransferLimit = result.HasMoreResults
        };

        return (response, "application/json");
    }

    private static (object response, string contentType) FormatAsGeoJson(
        QueryResult<Feature> result,
        MetadataV2Object resource,
        bool returnGeometry,
        bool returnZ,
        bool returnM,
        GeometryLimits geometryLimits,
        string[]? outFields)
    {
        var projectedProperties = CreateProjectedProperties(outFields);
        var buildOptions = CreateFeatureServerGeoJsonBuildOptions(resource, projectedProperties);
        var items = result.Items;
        var features = new GeoJsonFeature[items.Length];
        for (var i = 0; i < features.Length; i++)
        {
            features[i] = ConvertToGeoJsonFeature(items[i], resource, returnGeometry, buildOptions, returnZ, returnM, geometryLimits);
        }

        var exceededTransferLimit = result.HasMoreResults;
        var response = new GeoJsonFeatureSet
        {
            Features = features,
            // Emit exceededTransferLimit once at the top level only. The nested
            // `properties` object is non-standard GeoJSON and duplicated the flag.
            ExceededTransferLimit = exceededTransferLimit,
            Properties = null
        };

        return (response, "application/geo+json");
    }

    private static GeoServicesFeature ConvertToGeoServicesFeature(
        Feature feature,
        bool returnGeometry,
        bool returnCentroid,
        int? outputSrid,
        string[]? outFields,
        IReadOnlySet<string> declaredAttributeFields,
        IReadOnlySet<string> runtimeAttributeFields,
        IReadOnlyDictionary<string, MetadataV2FieldType> temporalFieldTypes,
        string objectIdFieldName,
        bool returnZ,
        bool returnM,
        GeometryLimits geometryLimits,
        bool suppressObjectId = false)
    {
        Dictionary<string, object?> attributes = FilterAttributes(
            feature.Attributes,
            outFields,
            declaredAttributeFields,
            runtimeAttributeFields,
                objectIdFieldName,
                GeoServicesObjectIdFieldResolver.ResolveObjectIdValue(feature, objectIdFieldName),
                suppressObjectId);

        // The object serialization path loses field-type context downstream, so
        // normalize timestamps and calendar dates while the schema is available.
        GeoServicesFieldConventions.CoerceTemporalAttributes(attributes, temporalFieldTypes);

        return new GeoServicesFeature
        {
            Attributes = attributes,
            IncludeGeometry = returnGeometry,
            Geometry = returnGeometry
                ? GeoServicesGeometryConverter.ConvertWkbToGeoServicesGeometry(
                    feature.Geometry,
                    srid: null,
                    geometryLimits,
                    returnZ,
                    returnM)
                : null,
            Centroid = returnCentroid
                ? GeoServicesGeometryConverter.ConvertWkbToGeoServicesCentroid(
                    feature.Geometry,
                    srid: null,
                    geometryLimits)
                : null
        };
    }

    private static GeoJsonFeature ConvertToGeoJsonFeature(
        Feature feature,
        MetadataV2Object resource,
        bool returnGeometry,
        GeoJsonFeatureBuildOptions buildOptions,
        bool returnZ,
        bool returnM,
        GeometryLimits geometryLimits)
    {
        var featureBase = GeoJsonFeatureBaseBuilder.Create(feature, resource, buildOptions);
        var geometry = returnGeometry ? ConvertGeometryToGeoJsonFormat(feature.Geometry, geometryLimits, returnZ, returnM) : null;
        return featureBase.ToGeoJsonFeatureWithOwnedProperties(geometry);
    }

    private static Dictionary<string, object?> FilterAttributes(
        ImmutableDictionary<string, object?> attributes,
        string[]? outFields,
        IReadOnlySet<string> declaredAttributeFields,
        IReadOnlySet<string> runtimeAttributeFields,
        string objectIdFieldName,
        long objectIdValue,
        bool suppressObjectId = false)
    {
        if (outFields == null || outFields.Length == 0 ||
            (outFields.Length == 1 && outFields[0].Equals("*", StringComparison.Ordinal)))
        {
            var all = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in attributes)
            {
                if (ShouldIncludeGeoServicesAttribute(name, declaredAttributeFields, runtimeAttributeFields))
                {
                    all[name] = GeoServicesAttributeProjection.ToWireValue(value);
                }
            }

            // returnDistinctValues has no stable OID; do not force-append it.
            if (!suppressObjectId)
            {
                if (!all.TryGetValue(objectIdFieldName, out var storedObjectId) || storedObjectId is null)
                {
                    all[objectIdFieldName] = objectIdValue;
                }
                AddObjectIdAlias(all, objectIdFieldName);
            }

            return all;
        }

        var filtered = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        // Always include objectid field for GeoServices compatibility, except for
        // distinct results which intentionally carry only the requested outFields.
        if (!suppressObjectId)
        {
            filtered[objectIdFieldName] = attributes.TryGetValue(objectIdFieldName, out object? objectIdFromAttributes)
                ? GeoServicesAttributeProjection.ToWireValue(objectIdFromAttributes) ?? objectIdValue
                : objectIdValue;
        }

        foreach (string field in outFields)
        {
            if (!ShouldIncludeGeoServicesAttribute(field, declaredAttributeFields, runtimeAttributeFields))
            {
                continue;
            }

            if (attributes.TryGetValue(field, out var exact))
            {
                filtered[field] = GeoServicesAttributeProjection.ToWireValue(exact);
                continue;
            }

            foreach (var (name, value) in attributes)
            {
                if (!name.Equals(field, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                filtered[name] = GeoServicesAttributeProjection.ToWireValue(value);
                break;
            }
        }

        if (!suppressObjectId && filtered[objectIdFieldName] is null)
        {
            filtered[objectIdFieldName] = objectIdValue;
        }

        return filtered;
    }

    private static bool ShouldIncludeGeoServicesAttribute(
        string fieldName,
        IReadOnlySet<string> declaredAttributeFields,
        IReadOnlySet<string> runtimeAttributeFields)
    {
        if (IsInternalAttribute(fieldName))
        {
            return false;
        }

        return declaredAttributeFields.Contains(fieldName)
            || runtimeAttributeFields.Contains(fieldName);
    }

    private static bool IsInternalAttribute(string fieldName)
        => fieldName.StartsWith("__", StringComparison.Ordinal);

    private static void AddObjectIdAlias(Dictionary<string, object?> target, string objectIdFieldName)
    {
        if (!objectIdFieldName.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (target.ContainsKey("OBJECTID"))
        {
            return;
        }

        if (target.TryGetValue(objectIdFieldName, out var objectIdValue))
        {
            target["OBJECTID"] = objectIdValue;
        }
    }

    internal static IReadOnlySet<string>? CreateProjectedProperties(string[]? outFields)
    {
        if (outFields == null || outFields.Length == 0)
        {
            return null;
        }

        return outFields.Length == 1 && outFields[0].Equals("*", StringComparison.Ordinal)
            ? null
            : outFields.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    internal static GeoJsonFeatureBuildOptions CreateFeatureServerGeoJsonBuildOptions(
        MetadataV2Object resource,
        IReadOnlySet<string>? projectedProperties)
        => GeoJsonFeatureBaseBuilder.PrepareOptions(resource, new(
            ProjectedProperties: projectedProperties,
            IncludeObjectIdProperty: true,
            // FeatureServer exposes the declared OID without a synthetic uppercase alias.
            IncludeObjectIdAlias: false,
            IncludeAdditionalAttributes: true,
            ResolveIdFromProperties: true,
            ExcludedAdditionalProperties: resource.SchemaFields.Any(field =>
                !IsGeometryField(field) && field.Name.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase))
                ? null
                : UndeclaredObjectIdProperties));

    internal static GeoServicesFieldInfo[] BuildQueryFields(
        MetadataV2Object resource,
        string[]? outFields,
        string objectIdFieldName,
        IReadOnlyCollection<GeoServicesFieldInfo>? runtimeFields = null,
        bool suppressObjectId = false)
    {
        var includeAllFields = outFields == null || outFields.Length == 0
            || (outFields.Length == 1 && outFields[0].Equals("*", StringComparison.Ordinal));

        HashSet<string>? requestedFields = null;
        if (!includeAllFields)
        {
            requestedFields = new HashSet<string>(outFields!, StringComparer.OrdinalIgnoreCase);
            if (!suppressObjectId)
            {
                requestedFields.Add(objectIdFieldName);
            }
        }

        var mappedFields = resource.SchemaFields
            .Where(static field => !IsGeometryField(field))
            .Where(static field => !field.Hidden)
            .Where(field => includeAllFields || requestedFields!.Contains(field.Name))
            .Select(field => MapFieldInfo(field, objectIdFieldName))
            .ToList();

        if (!suppressObjectId &&
            !mappedFields.Any(field => field.Name.Equals(objectIdFieldName, StringComparison.OrdinalIgnoreCase)))
        {
            mappedFields.Add(new GeoServicesFieldInfo
            {
                Name = objectIdFieldName,
                Type = "esriFieldTypeOID",
                Alias = objectIdFieldName,
                Nullable = false,
                Editable = false
            });
        }

        if (runtimeFields is { Count: > 0 })
        {
            foreach (var runtimeField in runtimeFields)
            {
                if (!includeAllFields && !requestedFields!.Contains(runtimeField.Name))
                {
                    continue;
                }

                if (mappedFields.Any(field => field.Name.Equals(runtimeField.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                mappedFields.Add(runtimeField);
            }
        }

        return mappedFields.ToArray();
    }

    internal static List<GeoServicesFieldInfo> DetectRuntimeFields(
        ImmutableArray<Feature> features,
        HashSet<string> declaredAttributeFields,
        string objectIdFieldName)
    {
        var runtimeFields = new List<GeoServicesFieldInfo>();
        var seenFieldNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var feature in features)
        {
            foreach (var (name, value) in feature.Attributes)
            {
                if (seenFieldNames.Contains(name)
                    || declaredAttributeFields.Contains(name)
                    || name.Equals(objectIdFieldName, StringComparison.OrdinalIgnoreCase)
                    || name.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase)
                    || IsInternalAttribute(name))
                {
                    continue;
                }

                var runtimeField = MapRuntimeFieldInfo(name, value);
                if (runtimeField is null)
                {
                    continue;
                }

                runtimeFields.Add(runtimeField);
                seenFieldNames.Add(name);
            }
        }

        return runtimeFields;
    }

    private static GeoServicesFieldInfo? MapRuntimeFieldInfo(string name, object? value)
    {
        return value switch
        {
            sbyte or byte or short or ushort or int or uint => CreateRuntimeFieldInfo(name, "esriFieldTypeInteger", "sqlTypeInteger"),
            long or ulong => CreateRuntimeFieldInfo(name, "esriFieldTypeBigInteger", "sqlTypeOther"),
            float => CreateRuntimeFieldInfo(name, "esriFieldTypeSingle", "sqlTypeFloat"),
            double or decimal => CreateRuntimeFieldInfo(name, "esriFieldTypeDouble", "sqlTypeFloat"),
            bool => CreateRuntimeFieldInfo(name, "esriFieldTypeSmallInteger", "sqlTypeOther"),
            DateTimeOffset or DateTime => CreateRuntimeFieldInfo(name, "esriFieldTypeDate", "sqlTypeOther"),
            DateOnly => CreateRuntimeFieldInfo(name, "esriFieldTypeDateOnly", "sqlTypeOther"),
            TimeOnly or TimeSpan => CreateRuntimeFieldInfo(name, "esriFieldTypeString", "sqlTypeNVarchar"),
            Guid => CreateRuntimeFieldInfo(name, "esriFieldTypeGUID", "sqlTypeOther"),
            byte[] => CreateRuntimeFieldInfo(name, "esriFieldTypeBlob", "sqlTypeOther"),
            string => CreateRuntimeFieldInfo(name, "esriFieldTypeString", "sqlTypeNVarchar"),
            _ => null
        };
    }

    private static GeoServicesFieldInfo CreateRuntimeFieldInfo(
        string name,
        string type,
        string sqlType,
        int? length = null)
    {
        return new GeoServicesFieldInfo
        {
            Name = name,
            Type = type,
            SqlType = sqlType,
            Alias = name,
            Length = type == "esriFieldTypeString"
                ? GeoServicesFieldConventions.ResolveStringFieldLength(length)
                : length,
            Nullable = true,
            Editable = false
        };
    }

    internal static string ResolveDisplayFieldName(
        MetadataV2Object resource,
        IReadOnlyList<GeoServicesFieldInfo> fields,
        string objectIdFieldName)
    {
        // The query response must echo the layer's configured display field (matching the
        // FeatureServer/{id} descriptor), NOT a field derived from the requested outFields.
        var configuredDisplayField = resource.Display?.DisplayField;
        if (!string.IsNullOrWhiteSpace(configuredDisplayField))
        {
            return configuredDisplayField;
        }

        if (fields.Count == 0)
        {
            return objectIdFieldName;
        }

        var preferredNameField = fields.FirstOrDefault(
            field => field.Name.Equals("name", StringComparison.OrdinalIgnoreCase));
        if (preferredNameField != null)
        {
            return preferredNameField.Name;
        }

        var firstStringField = fields.FirstOrDefault(
            field => field.Type.Equals("esriFieldTypeString", StringComparison.OrdinalIgnoreCase));
        return firstStringField?.Name ?? objectIdFieldName;
    }

    internal static GeoServicesFieldInfo MapFieldInfo(MetadataV2Field field, string objectIdFieldName)
    {
        var isGeometry = IsGeometryField(field);
        // The layer's object-id field must be typed esriFieldTypeOID regardless of its
        // SQL type so GSR clients can locate the OID field by type.
        var isObjectId = field.Name.Equals(objectIdFieldName, StringComparison.OrdinalIgnoreCase);
        var geoServicesType = isObjectId
            ? "esriFieldTypeOID"
            : GeoServicesFieldConventions.MapFieldType(field.Type);
        // Decided from the MAPPED GSR type, not the logical one: a Json or Time column is
        // published as esriFieldTypeString and needs a positive length just as much as a
        // String column does. Keying off MetadataV2FieldType.String left those two with a
        // null length in query responses while the layer resource gave them 256.
        var isString = !isObjectId && geoServicesType == "esriFieldTypeString";
        return new GeoServicesFieldInfo
        {
            Name = field.Name,
            Type = geoServicesType,
            SqlType = GeoServicesSqlType(field),
            Precision = field.Precision,
            Scale = field.Scale,
            Alias = field.Alias ?? field.Title ?? field.Name,
            // GSR clients (desktop scripting, .NET SDK) require a positive length on string fields;
            // a null length is mapped to 0 and breaks inserts. Fall back to the
            // GSR-conventional default when the column declares none.
            Length = isString ? GeoServicesFieldConventions.ResolveStringFieldLength(field.Length) : field.Length,
            Nullable = field.Nullable && !isObjectId,
            Editable = field.Editable && !isGeometry && !isObjectId,
            DefaultValue = GeoServicesFieldConventions.NormalizeFieldDefault(field),
            Domain = GeoServicesFieldDomainMapper.Map(field.Domain),
            Visible = !field.Hidden
        };
    }

    private static bool IsGeometryField(MetadataV2Field field)
        => field.Type is MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography;

    // Clients treat a provider type name in sqlType as unreadable, so the query response uses the same GSR enumeration as the layer resource.
    private static string GeoServicesSqlType(MetadataV2Field field)
        => GeoServicesFieldConventions.MapSqlType(field.Type);


    internal static GeoJsonGeometry? ConvertGeometryToGeoJsonFormat(
        byte[]? wkbGeometry,
        GeometryLimits geometryLimits,
        bool returnZ,
        bool returnM)
    {
        // GeoJSON/RFC 7946 positions may include altitude, but not M as a fourth ordinate.
        returnM = false;

        if (wkbGeometry == null || wkbGeometry.Length == 0)
            return null;

        var reader = WkbReaderCache.Get();
        Geometry geometry;

        try
        {
            geometry = reader.Read(wkbGeometry);
        }
        catch (Exception ex) when (ex is ParseException or FormatException)
        {
            return null;
        }

        if (geometry == null || geometry.IsEmpty)
        {
            return null;
        }

        geometry = GeometryOutputProcessor.ApplyGeoServicesLimitsInPlace(geometry, geometryLimits) ?? geometry;
        if (!returnZ || !returnM)
        {
            geometry = GeometryOutputProcessor.ApplyDimensionFilterInPlace(geometry, returnZ, returnM);
        }
        return ConvertGeometryToGeoJsonGeometry(geometry);
    }

    internal static GeoJsonGeometry ConvertGeometryToGeoJsonGeometry(Geometry geometry)
    {
        // A multipart GSR geometry surfaces here as an NTS GeometryCollection whose
        // members are all the same single-part type. RFC 7946 §3.1.4–3.1.7 requires a
        // homogeneous multipart geometry to be tagged MultiPoint / MultiLineString /
        // MultiPolygon, not GeometryCollection — strict consumers (QGIS, ogr2ogr) switch
        // on the geometry `type` and mishandle the GeometryCollection form. Only a
        // genuinely mixed-type collection stays a GeometryCollection.
        if (geometry is GeometryCollection collection && geometry is not (MultiPoint or MultiLineString or MultiPolygon))
        {
            var multi = HomogeneousCollection.Collapse(collection);
            if (!ReferenceEquals(multi, collection))
            {
                return new GeoJsonGeometry
                {
                    Type = MapGeoJsonType(multi),
                    Coordinates = BuildGeoJsonCoordinates(multi)
                };
            }

            return new GeoJsonGeometry
            {
                Type = "GeometryCollection",
                Coordinates = null,
                Geometries = collection.Geometries.Select(ConvertGeometryToGeoJsonGeometry).ToArray()
            };
        }

        return new GeoJsonGeometry
        {
            Type = MapGeoJsonType(geometry),
            Coordinates = BuildGeoJsonCoordinates(geometry)
        };
    }

    private static string MapGeoJsonType(Geometry geometry)
    {
        return geometry.OgcGeometryType switch
        {
            OgcGeometryType.Point => "Point",
            OgcGeometryType.LineString => "LineString",
            OgcGeometryType.Polygon => "Polygon",
            OgcGeometryType.MultiPoint => "MultiPoint",
            OgcGeometryType.MultiLineString => "MultiLineString",
            OgcGeometryType.MultiPolygon => "MultiPolygon",
            _ => geometry.GeometryType
        };
    }

    private static object BuildGeoJsonCoordinates(Geometry geometry)
    {
        return geometry switch
        {
            Point point => BuildPointCoordinates(point),
            LineString lineString => BuildLineStringCoordinates(lineString),
            Polygon polygon => BuildPolygonCoordinates(polygon),
            MultiPoint multiPoint => BuildMultiPointCoordinates(multiPoint),
            MultiLineString multiLineString => BuildMultiLineStringCoordinates(multiLineString),
            MultiPolygon multiPolygon => BuildMultiPolygonCoordinates(multiPolygon),
            _ => throw new ArgumentException($"Unsupported geometry type: {geometry.GeometryType}")
        };
    }

    private static double[] BuildPointCoordinates(Point point)
    {
        var sequence = point.CoordinateSequence;
        return BuildCoordinate(sequence, 0);
    }

    private static double[][] BuildLineStringCoordinates(LineString lineString)
    {
        var sequence = lineString.CoordinateSequence;
        var coords = new double[sequence.Count][];
        for (var i = 0; i < sequence.Count; i++)
        {
            coords[i] = BuildCoordinate(sequence, i);
        }

        return coords;
    }

    private static double[][][] BuildPolygonCoordinates(Polygon polygon)
    {
        var rings = new List<double[][]>();

        // RFC 7946 §3.1.6 (right-hand rule): exterior rings MUST be counter-clockwise
        // and holes clockwise. Stored geometry commonly carries the GSR convention
        // (CW exteriors) unchanged from applyEdits, so normalize here — the mirror
        // image of GeoServicesGeometryConverter.BuildRingCoordinates on the GSR JSON path.
        if (polygon.ExteriorRing != null && !polygon.ExteriorRing.IsEmpty)
        {
            rings.Add(BuildGeoJsonRingCoordinates(polygon.ExteriorRing, counterClockwise: true));
        }

        for (var i = 0; i < polygon.NumInteriorRings; i++)
        {
            var interiorRing = polygon.GetInteriorRingN(i);
            if (interiorRing != null && !interiorRing.IsEmpty)
            {
                rings.Add(BuildGeoJsonRingCoordinates(interiorRing, counterClockwise: false));
            }
        }

        return rings.ToArray();
    }

    private static double[][] BuildGeoJsonRingCoordinates(LineString ring, bool counterClockwise)
    {
        var coords = BuildLineStringCoordinates(ring);
        if (coords.Length < 4)
        {
            return coords;
        }

        var isCcw = Orientation.IsCCW(ring.CoordinateSequence);
        if (counterClockwise != isCcw)
        {
            Array.Reverse(coords);
        }

        return coords;
    }

    private static double[][] BuildMultiPointCoordinates(MultiPoint multiPoint)
    {
        var coords = new double[multiPoint.NumGeometries][];
        for (var i = 0; i < multiPoint.NumGeometries; i++)
        {
            coords[i] = BuildPointCoordinates((Point)multiPoint.GetGeometryN(i));
        }

        return coords;
    }

    private static double[][][] BuildMultiLineStringCoordinates(MultiLineString multiLineString)
    {
        var lines = new double[multiLineString.NumGeometries][][];
        for (var i = 0; i < multiLineString.NumGeometries; i++)
        {
            lines[i] = BuildLineStringCoordinates((LineString)multiLineString.GetGeometryN(i));
        }

        return lines;
    }

    private static double[][][][] BuildMultiPolygonCoordinates(MultiPolygon multiPolygon)
    {
        var polygons = new double[multiPolygon.NumGeometries][][][];
        for (var i = 0; i < multiPolygon.NumGeometries; i++)
        {
            polygons[i] = BuildPolygonCoordinates((Polygon)multiPolygon.GetGeometryN(i));
        }

        return polygons;
    }

    private static double[] BuildCoordinate(CoordinateSequence sequence, int index)
    {
        Span<double> buf = stackalloc double[4];
        buf[0] = sequence.GetX(index);
        buf[1] = sequence.GetY(index);
        var count = 2;

        if (sequence.Dimension > 2)
        {
            var z = sequence.GetOrdinate(index, Ordinate.Z);
            if (!double.IsNaN(z))
            {
                buf[count++] = z;
            }
        }

        if (sequence.Measures > 0)
        {
            var m = sequence.GetOrdinate(index, Ordinate.M);
            if (!double.IsNaN(m))
            {
                buf[count++] = m;
            }
        }

        return buf[..count].ToArray();
    }

    internal static string? MapGeometryType(MetadataV2GeometryType geometryType)
        => geometryType switch
        {
            MetadataV2GeometryType.Point => "esriGeometryPoint",
            MetadataV2GeometryType.LineString => "esriGeometryPolyline",
            MetadataV2GeometryType.Polygon => "esriGeometryPolygon",
            MetadataV2GeometryType.MultiPoint => "esriGeometryMultipoint",
            MetadataV2GeometryType.MultiLineString => "esriGeometryPolyline",
            MetadataV2GeometryType.MultiPolygon => "esriGeometryPolygon",
            _ => null
        };

    internal static bool ShouldReturnCentroid(MetadataV2Object resource, bool returnCentroid)
        => returnCentroid &&
           (resource.ReadGeometryType() is MetadataV2GeometryType.Polygon or MetadataV2GeometryType.MultiPolygon);

}

internal sealed class StreamingQueryFormatter
{
    private const int FlushInterval = 32;
    private readonly GeometryLimits _geometryLimits;
    private readonly GeoParquetLimits _geoParquetLimits;

    public StreamingQueryFormatter(IOptions<LimitsOptions> limitsOptions)
    {
        _geometryLimits = limitsOptions?.Value?.Geometry ?? new GeometryLimits();
        _geoParquetLimits = (limitsOptions?.Value?.GeoParquet ?? new GeoParquetLimits()).ForQuery();
        PbfFormatter = new PbfQueryFormatter(limitsOptions!);
    }

    internal PbfQueryFormatter PbfFormatter { get; }

    internal GeometryLimits GeometryLimits => _geometryLimits;

    internal GeoParquetLimits GeoParquetLimits => _geoParquetLimits;

    public Task StreamAsGeoServicesJsonAsync(
        IAsyncEnumerable<Feature> features,
        MetadataV2Object resource,
        bool returnGeometry,
        int? outputSrid,
        bool returnZ,
        bool returnM,
        int? geometryPrecision,
        double? maxAllowableOffset,
        string[]? outFields,
        bool hasMoreResults,
        PipeWriter outputStream,
        bool returnCentroid = false,
        CancellationToken cancellationToken = default)
        => StreamAsGeoServicesJsonAsync(
            features,
            resource,
            returnGeometry,
            outputSrid,
            returnZ,
            returnM,
            geometryPrecision,
            maxAllowableOffset,
            outFields,
            () => hasMoreResults,
            outputStream,
            returnCentroid,
            cancellationToken);

    // exceededTransferLimit is written after the features are enumerated, so a pass-through limit probe can set it without buffering the result.
    public async Task StreamAsGeoServicesJsonAsync(
        IAsyncEnumerable<Feature> features,
        MetadataV2Object resource,
        bool returnGeometry,
        int? outputSrid,
        bool returnZ,
        bool returnM,
        int? geometryPrecision,
        double? maxAllowableOffset,
        string[]? outFields,
        Func<bool> hasMoreResults,
        PipeWriter outputStream,
        bool returnCentroid = false,
        CancellationToken cancellationToken = default)
    {
        // Acquire the source before writing JSON so admission failures can still
        // produce a complete protocol error. Keep only the current feature buffered.
        await using var enumerator = features.GetAsyncEnumerator(cancellationToken);
        var hasFeature = await enumerator.MoveNextAsync().ConfigureAwait(false);

        using var writer = new Utf8JsonWriter(outputStream, new JsonWriterOptions
        {
            Indented = false,
            SkipValidation = false
        });

        var objectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource);
        var outFieldLookup = CreateFieldLookup(outFields);
        var srid = outputSrid ?? resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
        var queryFields = QueryFormatter.BuildQueryFields(resource, outFields, objectIdFieldName);
        var allDeclaredAttributeFields = resource.SchemaFields
            .Where(static field => field.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography))
            .Select(static field => field.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var visibleDeclaredAttributeFields = resource.SchemaFields
            .Where(static field => !field.Hidden &&
                                   field.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography))
            .Select(static field => field.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Capture temporal types so the value writer distinguishes timestamp epochs
        // from ISO calendar dates, including values that crossed a JSON cache boundary.
        var temporalFieldTypes = GeoServicesFieldConventions.ResolveTemporalFieldTypes(resource);
        var displayFieldName = QueryFormatter.ResolveDisplayFieldName(resource, queryFields, objectIdFieldName);
        var geometryType = resource.ReadGeometryType();
        var hasGeometry = geometryType != MetadataV2GeometryType.None || resource.FindPrimaryGeometryField() is not null;
        var shouldReturnCentroid = QueryFormatter.ShouldReturnCentroid(resource, returnCentroid);

        writer.WriteStartObject();

        writer.WriteString("objectIdFieldName", objectIdFieldName);
        writer.WriteString("displayFieldName", displayFieldName);
        writer.WritePropertyName("fields");
        JsonSerializer.Serialize(writer, queryFields, FeatureServerJsonContext.Default.GeoServicesFieldInfoArray);

        if (hasGeometry)
        {
            var wireGeometryType = MapGeometryType(geometryType);
            if (wireGeometryType is not null)
            {
                writer.WriteString("geometryType", wireGeometryType);
            }
            writer.WriteStartObject("spatialReference");
            writer.WriteNumber("wkid", srid);
            writer.WriteNumber("latestWkid", srid);
            writer.WriteEndObject();
        }

        var effectiveLimits = GeometryOutputProcessor.CreateGeoServicesEffectiveLimits(
            _geometryLimits,
            new GeometryOutputProcessor.GeoServicesGeometryLimitOptions
            {
                PrecisionOverride = geometryPrecision,
                MaxAllowableOffset = maxAllowableOffset,
                GeometrySrid = srid
            });

        writer.WriteStartArray("features");
        var featuresSinceFlush = 0;
        var observedDimensions = (HasZ: false, HasM: false);

        while (hasFeature)
        {
            var feature = enumerator.Current;
            WriteGeoServicesFeature(
                writer,
                feature,
                returnGeometry,
                shouldReturnCentroid,
                outputSrid,
                outFieldLookup,
                allDeclaredAttributeFields,
                visibleDeclaredAttributeFields,
                temporalFieldTypes,
                objectIdFieldName,
                returnZ,
                returnM,
                effectiveLimits,
                cancellationToken);
            observedDimensions = ObserveGeometryDimensions(
                feature.Geometry,
                (returnGeometry && returnZ, returnGeometry && returnM),
                observedDimensions);

            if (++featuresSinceFlush >= FlushInterval)
            {
                // Utf8JsonWriter only advances the pipe; flushing the pipe is what sends the bytes.
                await writer.FlushAsync(cancellationToken);
                await outputStream.FlushAsync(cancellationToken);
                featuresSinceFlush = 0;
            }

            hasFeature = await enumerator.MoveNextAsync().ConfigureAwait(false);
        }

        writer.WriteEndArray();
        if (hasGeometry && returnGeometry)
        {
            WriteObservedGeometryDimensions(writer, observedDimensions);
        }

        // Always emit exceededTransferLimit (including false). the GSR GeoServices query
        // contract always returns this field; omitting the false case made the GSR API
        // for Python paginator dereference a missing value (fetched >= None -> TypeError).
        writer.WriteBoolean("exceededTransferLimit", hasMoreResults());

        writer.WriteEndObject();

        await writer.FlushAsync(cancellationToken);
    }

    private static (bool HasZ, bool HasM) ObserveGeometryDimensions(
        byte[]? wkbGeometry,
        (bool ReturnZ, bool ReturnM) requested,
        (bool HasZ, bool HasM) observed)
    {
        if (wkbGeometry is null || (!requested.ReturnZ && !requested.ReturnM))
        {
            return observed;
        }

        var (wkbHasZ, wkbHasM) = GeoServicesGeometryConverter.DetectWkbDimensions(wkbGeometry);
        return (observed.HasZ || (requested.ReturnZ && wkbHasZ), observed.HasM || (requested.ReturnM && wkbHasM));
    }

    private static void WriteObservedGeometryDimensions(
        Utf8JsonWriter writer,
        (bool HasZ, bool HasM) observed)
    {
        if (observed.HasZ)
        {
            writer.WriteBoolean("hasZ", true);
        }

        if (observed.HasM)
        {
            writer.WriteBoolean("hasM", true);
        }
    }

    public Task StreamAsGeoJsonAsync(
        IAsyncEnumerable<Feature> features,
        MetadataV2Object resource,
        bool returnGeometry,
        bool returnZ,
        bool returnM,
        int? geometryPrecision,
        double? maxAllowableOffset,
        string[]? outFields,
        bool hasMoreResults,
        PipeWriter outputStream,
        CancellationToken cancellationToken = default)
        => StreamAsGeoJsonAsync(
            features,
            resource,
            returnGeometry,
            returnZ,
            returnM,
            geometryPrecision,
            maxAllowableOffset,
            outFields,
            () => hasMoreResults,
            outputStream,
            cancellationToken);

    // The GeoJSON exceededTransferLimit flag is written after the features are enumerated, so a pass-through limit probe can set it without buffering the result.
    public async Task StreamAsGeoJsonAsync(
        IAsyncEnumerable<Feature> features,
        MetadataV2Object resource,
        bool returnGeometry,
        bool returnZ,
        bool returnM,
        int? geometryPrecision,
        double? maxAllowableOffset,
        string[]? outFields,
        Func<bool> hasMoreResults,
        PipeWriter outputStream,
        CancellationToken cancellationToken = default)
    {
        // Acquire the source before writing JSON so admission failures can still
        // produce a complete protocol error. Keep only the current feature buffered.
        await using var enumerator = features.GetAsyncEnumerator(cancellationToken);
        var hasFeature = await enumerator.MoveNextAsync().ConfigureAwait(false);

        using var writer = new Utf8JsonWriter(outputStream, new JsonWriterOptions
        {
            Indented = false,
            SkipValidation = false
        });

        var projectedProperties = QueryFormatter.CreateProjectedProperties(outFields);
        var buildOptions = QueryFormatter.CreateFeatureServerGeoJsonBuildOptions(resource, projectedProperties);

        writer.WriteStartObject();
        writer.WriteString("type", "FeatureCollection");

        writer.WriteStartArray("features");

        var effectiveLimits = GeometryOutputProcessor.CreateGeoServicesEffectiveLimits(
            _geometryLimits,
            new GeometryOutputProcessor.GeoServicesGeometryLimitOptions
            {
                PrecisionOverride = geometryPrecision,
                MaxAllowableOffset = maxAllowableOffset,
                GeometrySrid = SpatialReference.WGS84.Wkid
            });
        var includeZ = returnZ || resource.Display?.HasZ == true;
        var featuresSinceFlush = 0;

        while (hasFeature)
        {
            var feature = enumerator.Current;
            WriteGeoJsonFeature(
                writer,
                feature,
                resource,
                returnGeometry,
                buildOptions,
                includeZ,
                returnM,
                effectiveLimits,
                cancellationToken);

            if (++featuresSinceFlush >= FlushInterval)
            {
                // Utf8JsonWriter only advances the pipe; flushing the pipe is what sends the bytes.
                await writer.FlushAsync(cancellationToken);
                await outputStream.FlushAsync(cancellationToken);
                featuresSinceFlush = 0;
            }

            hasFeature = await enumerator.MoveNextAsync().ConfigureAwait(false);
        }

        writer.WriteEndArray();

        // Always emit exceededTransferLimit (including false) so clients can distinguish a
        // complete reply from a capped reply without issuing an extra count request.
        // Top-level only; the nested `properties` object duplicated this flag and is
        // not part of the GeoJSON spec.
        writer.WriteBoolean("exceededTransferLimit", hasMoreResults());

        writer.WriteEndObject();

        await writer.FlushAsync(cancellationToken);
    }

    private static void WriteGeoServicesFeature(
        Utf8JsonWriter writer,
        Feature feature,
        bool returnGeometry,
        bool returnCentroid,
        int? outputSrid,
        HashSet<string>? outFieldLookup,
        IReadOnlySet<string> allDeclaredAttributeFields,
        IReadOnlySet<string> visibleDeclaredAttributeFields,
        IReadOnlyDictionary<string, MetadataV2FieldType> temporalFieldTypes,
        string objectIdFieldName,
        bool returnZ,
        bool returnM,
        GeometryLimits geometryLimits,
        CancellationToken cancellationToken)
    {
        writer.WriteStartObject();

        // Write attributes
        writer.WriteStartObject("attributes");

        // Ensure objectId is always present in attributes
        var objectIdWritten = false;
        var hasObjectIdAliasKey = false;
        if (feature.Attributes != null)
        {
            foreach (var kvp in feature.Attributes)
            {
                var fieldName = kvp.Key;
                hasObjectIdAliasKey |= fieldName.Equals("OBJECTID", StringComparison.OrdinalIgnoreCase);

                // Skip fields not in outFields if specified
                if (outFieldLookup != null && !outFieldLookup.Contains(fieldName))
                {
                    continue;
                }

                if (!ShouldWriteStreamingAttribute(fieldName, allDeclaredAttributeFields, visibleDeclaredAttributeFields))
                {
                    continue;
                }

                if (string.Equals(fieldName, objectIdFieldName, StringComparison.OrdinalIgnoreCase))
                {
                    objectIdWritten = true;
                    var objectId = kvp.Value is null or JsonElement { ValueKind: JsonValueKind.Null }
                        ? GeoServicesObjectIdFieldResolver.ResolveObjectIdValue(feature, objectIdFieldName)
                        : kvp.Value;
                    WriteJsonValue(writer, fieldName, objectId, stringifyComplexValues: true, temporalFieldTypes, cancellationToken);
                    continue;
                }

                WriteJsonValue(writer, fieldName, FeatureAttributeValueNormalizer.NormalizeBoolean(kvp.Value), stringifyComplexValues: true, temporalFieldTypes, cancellationToken);
            }
        }

        if (!objectIdWritten)
        {
            writer.WriteNumber(objectIdFieldName, GeoServicesObjectIdFieldResolver.ResolveObjectIdValue(feature, objectIdFieldName));
        }

        // The materialized GeoServices formatter exposes the GSR conventional
        // uppercase OBJECTID alias when all fields are requested. Keep the streaming
        // path byte-for-byte equivalent for that common default projection.
        if (outFieldLookup is null &&
            objectIdFieldName.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase) &&
            !hasObjectIdAliasKey)
        {
            writer.WriteNumber("OBJECTID", GeoServicesObjectIdFieldResolver.ResolveObjectIdValue(feature, objectIdFieldName));
        }

        writer.WriteEndObject(); // End attributes

        // Write geometry if requested, even when null (matches GeoServices expectations)
        if (returnGeometry)
        {
            writer.WritePropertyName("geometry");
            if (feature.Geometry == null)
            {
                writer.WriteNullValue();
            }
            else if (!GeoServicesGeometryConverter.TryWriteWkbAsGeoServicesGeometry(
                         writer,
                         feature.Geometry,
                         srid: null,
                         geometryLimits,
                         returnZ,
                         returnM))
            {
                var geoServicesGeometry = GeoServicesGeometryConverter.ConvertWkbToGeoServicesGeometry(
                    feature.Geometry,
                    srid: null,
                    geometryLimits,
                    returnZ,
                    returnM);
                JsonSerializer.Serialize(writer, geoServicesGeometry, FeatureServerJsonContext.Default.GeoServicesGeometry);
            }
        }

        if (returnCentroid)
        {
            var centroid = GeoServicesGeometryConverter.ConvertWkbToGeoServicesCentroid(
                feature.Geometry,
                srid: null,
                geometryLimits);
            if (centroid is not null)
            {
                writer.WritePropertyName("centroid");
                JsonSerializer.Serialize(writer, centroid, FeatureServerJsonContext.Default.GeoServicesGeometry);
            }
        }

        writer.WriteEndObject(); // End feature
    }

    private static bool ShouldWriteStreamingAttribute(
        string fieldName,
        IReadOnlySet<string> allDeclaredAttributeFields,
        IReadOnlySet<string> visibleDeclaredAttributeFields)
    {
        if (fieldName.StartsWith("__", StringComparison.Ordinal))
        {
            return false;
        }

        if (visibleDeclaredAttributeFields.Contains(fieldName))
        {
            return true;
        }

        return !allDeclaredAttributeFields.Contains(fieldName);
    }

    private static void WriteGeoJsonFeature(
        Utf8JsonWriter writer,
        Feature feature,
        MetadataV2Object resource,
        bool returnGeometry,
        GeoJsonFeatureBuildOptions buildOptions,
        bool returnZ,
        bool returnM,
        GeometryLimits geometryLimits,
        CancellationToken cancellationToken)
    {
        var featureBase = GeoJsonFeatureBaseBuilder.Create(feature, resource, buildOptions);

        writer.WriteStartObject();
        writer.WriteString("type", "Feature");
        writer.WritePropertyName("id");
        JsonSerializer.Serialize(writer, featureBase.Id, FeatureServerJsonContext.Default.Object);

        if (returnGeometry && feature.Geometry != null)
        {
            writer.WritePropertyName("geometry");
            var geoJsonGeometry = QueryFormatter.ConvertGeometryToGeoJsonFormat(
                feature.Geometry,
                geometryLimits,
                returnZ,
                returnM);
            if (geoJsonGeometry == null)
            {
                writer.WriteNullValue();
            }
            else
            {
                JsonSerializer.Serialize(writer, geoJsonGeometry, FeatureServerJsonContext.Default.GeoJsonGeometry);
            }
        }
        else
        {
            writer.WriteNull("geometry");
        }

        writer.WriteStartObject("properties");
        foreach (var kvp in featureBase.Properties)
        {
            WriteJsonValue(writer, kvp.Key, kvp.Value, stringifyComplexValues: false, temporalFieldTypes: null, cancellationToken);
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static HashSet<string>? CreateFieldLookup(string[]? outFields)
    {
        if (outFields == null || outFields.Length == 0 ||
            (outFields.Length == 1 && outFields[0].Equals("*", StringComparison.Ordinal)))
        {
            return null;
        }

        return new HashSet<string>(outFields, StringComparer.OrdinalIgnoreCase);
    }

    private static void WriteJsonValue(
        Utf8JsonWriter writer,
        string propertyName,
        object? value,
        bool stringifyComplexValues,
        IReadOnlyDictionary<string, MetadataV2FieldType>? temporalFieldTypes,
        CancellationToken cancellationToken)
    {
        // Use schema semantics even when the CLR representation changed in a cache.
        if (value is not null
            && temporalFieldTypes is not null
            && temporalFieldTypes.TryGetValue(propertyName, out var temporalType)
            && GeoServicesFieldConventions.TryWriteTemporalValue(writer, new TemporalAttribute(propertyName, value, temporalType)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        switch (value)
        {
            case null:
                writer.WriteNull(propertyName);
                break;
            case string s:
                writer.WriteString(propertyName, s);
                break;
            case int i:
                writer.WriteNumber(propertyName, i);
                break;
            case long l:
                writer.WriteNumber(propertyName, l);
                break;
            case double d:
                writer.WriteNumber(propertyName, d);
                break;
            case float f:
                writer.WriteNumber(propertyName, f);
                break;
            case decimal dec:
                writer.WriteNumber(propertyName, dec);
                break;
            case bool b:
                writer.WriteBoolean(propertyName, b);
                break;
            case DateTime dt:
                writer.WriteNumber(propertyName, GeoServicesFieldConventions.ToEpochMilliseconds(dt));
                break;
            case DateTimeOffset dto:
                writer.WriteNumber(propertyName, dto.ToUnixTimeMilliseconds());
                break;
            case DateOnly dateOnly:
                GeoServicesFieldConventions.WriteCalendarDate(writer, propertyName, dateOnly);
                break;
            // GeoServices has no array or object field type, so a column whose values are
            // complex is published as esriFieldTypeString and the value has to agree. The
            // default arm below writes complex values as raw JSON, which emits an array
            // for a field the same response declares a string. Desktop GSR clients stop reading
            // the feature array at the first such row: a cursor over a layer whose first
            // nine rows are strings and whose tenth is an array returns nine rows, and one
            // whose first row is an array returns none - silently, with no error. See
            // GeoServicesAttributeProjection.
            case JsonElement { ValueKind: JsonValueKind.Array or JsonValueKind.Object } element when stringifyComplexValues:
                writer.WriteString(propertyName, element.GetRawText());
                break;
            default:
                // For complex objects, serialize to JSON and write as raw JSON
                writer.WritePropertyName(propertyName);
                JsonSerializer.Serialize(writer, value, FeatureServerJsonContext.Default.Object);
                break;
        }

        // Allow for cancellation during long attribute writing
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static string? MapGeometryType(MetadataV2GeometryType geometryType)
        => QueryFormatter.MapGeometryType(geometryType);

}
