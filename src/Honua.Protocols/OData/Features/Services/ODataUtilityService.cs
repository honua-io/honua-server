// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal static class ODataUtilityService
{
    internal const string TrackChangesContinuationParameter = "honua_track_changes";
    internal const string TrackChangesSnapshotParameter = "honua_track_changes_snapshot";
    internal const string TrackChangesPreferenceValue = "odata.track-changes";

    private const string ODataMediaType = "application/json";
    private const string ODataMetadataMinimal = "minimal";
    private const string ODataMetadataFull = "full";
    private const string ODataMetadataNone = "none";
    // OData v4 spec (OASIS OData-JSON-Format-v4.0 §3.1) requires the parameter name to be
    // "odata.metadata", not "metadata" (which is the OData 3.0 convention).
    private const string ODataContentType = $"{ODataMediaType};odata.metadata={ODataMetadataMinimal}";

    public const string ParquetContentType = "application/vnd.apache.parquet";

    private static readonly FrozenSet<string> _allowedFormats = new[]
        {
            "json",
            "application/json",
            "json;metadata=minimal",
            "json;metadata=none",
            "json;odata.metadata=minimal",
            "json;odata.metadata=none",
            "application/json;metadata=minimal",
            "application/json;metadata=none",
            "application/json;odata.metadata=minimal",
            "application/json;odata.metadata=none",
            "parquet",
            "geoparquet",
            ParquetContentType
        }
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> _parquetFormats = new[]
        {
            "parquet",
            "geoparquet",
            ParquetContentType
        }
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> _reservedFeatureProperties = new[]
        {
            "ObjectId",
            "LayerId",
            "Geometry",
            "@odata.context",
            "@odata.type",
            "@odata.id",
            "@odata.etag",
            "Attributes"
        }
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> _keyProperties = new[]
        {
            "ObjectId",
            "LayerId",
            "Id"
        }
        .ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static void SetODataHeaders(HttpContext context, string? etag = null)
    {
        ODataProtocolHeaders.SetVersionHeader(context);
        if (etag != null)
        {
            context.Response.Headers.ETag = NormalizeEtagHeader(etag);
        }
    }

    // A retryable outage, a refused layer, or a layer source refusal keeps its mapped status and message; any other failure is a generic 500.
    public static IResult CreateODataFailure(HttpContext context, Exception exception, string internalErrorMessage)
    {
        if (exception is not Honua.Core.Exceptions.ResourceAccessDeniedException
            && !ExceptionMapper.IsRetryableServiceUnavailable(exception)
            && !ExceptionMapper.IsLayerSourceRefusal(exception))
        {
            return CreateODataError(context, "InternalServerError", internalErrorMessage, StatusCodes.Status500InternalServerError);
        }

        var mapped = ExceptionMapper.Map(exception);
        return CreateODataError(context, MapODataCode(mapped.StatusCode), mapped.Detail, mapped.StatusCode);
    }

    public static IResult CreateODataError(
        HttpContext context,
        string code,
        string message,
        int statusCode = 400,
        string? target = null,
        ErrorDetail[]? details = null)
    {
        // Convert to standardized error response
        var additionalDetails = details?.Select(d => d.Message).ToList();
        var errorResponse = statusCode switch
        {
            StatusCodes.Status400BadRequest => StandardErrorResponse.BadRequest(message, additionalDetails),
            StatusCodes.Status401Unauthorized => StandardErrorResponse.Unauthorized(message, additionalDetails),
            StatusCodes.Status403Forbidden => StandardErrorResponse.Forbidden(message, additionalDetails),
            StatusCodes.Status404NotFound => StandardErrorResponse.NotFound(message, additionalDetails),
            StatusCodes.Status409Conflict => StandardErrorResponse.Conflict(message, additionalDetails),
            StatusCodes.Status500InternalServerError => StandardErrorResponse.InternalServerError(message, additionalDetails),
            StatusCodes.Status503ServiceUnavailable => StandardErrorResponse.ServiceUnavailable(message, null, additionalDetails),
            _ => new StandardErrorResponse(statusCode, code, message, additionalDetails)
        };

        return StandardErrorResponseFormatter.FormatError(
            context,
            errorResponse,
            new ErrorResponseFormatterOptions
            {
                ODataErrorCode = code
            });
    }

    public static string GenerateNextLink(
        HttpRequest request,
        int nextSkip,
        int? top,
        string? filter,
        string? select,
        string? orderby,
        bool? count,
        string? expand = null,
        ODataPageCursor cursor = default,
        string? compute = null,
        string? format = null,
        bool trackChanges = false,
        ODataDeltaService.DeltaQueryState? trackChangesState = null,
        string? search = null)
    {
        var baseUrl = BaseUrlResolver.GetBaseUrl(request);
        var queryParams = new List<string>
        {
            BuildContinuationParameter(request, nextSkip, (cursor, filter, orderby))
        };

        if (top.HasValue)
        {
            queryParams.Add($"$top={top.Value}");
        }

        var bbox = request.Query["bbox"].ToString();
        if (!string.IsNullOrWhiteSpace(bbox))
        {
            queryParams.Add($"bbox={Uri.EscapeDataString(bbox)}");
        }

        if (!string.IsNullOrWhiteSpace(filter))
        {
            queryParams.Add($"$filter={Uri.EscapeDataString(filter)}");
        }

        if (!string.IsNullOrWhiteSpace(select))
        {
            queryParams.Add($"$select={Uri.EscapeDataString(select)}");
        }

        if (!string.IsNullOrWhiteSpace(orderby))
        {
            queryParams.Add($"$orderby={Uri.EscapeDataString(orderby)}");
        }

        // A keyset continuation reads only the rows after its cursor, so it cannot report the
        // collection total; the first page carries @odata.count.
        if (count == true && !cursor.AfterObjectId.HasValue)
        {
            queryParams.Add("$count=true");
        }

        if (!string.IsNullOrWhiteSpace(expand))
        {
            queryParams.Add($"$expand={Uri.EscapeDataString(expand)}");
        }

        if (!string.IsNullOrWhiteSpace(compute))
        {
            queryParams.Add($"$compute={Uri.EscapeDataString(compute)}");
        }

        if (!string.IsNullOrWhiteSpace(format))
        {
            queryParams.Add($"$format={Uri.EscapeDataString(format)}");
        }

        if (trackChanges)
        {
            queryParams.Add($"{TrackChangesContinuationParameter}=true");
            if (trackChangesState != null)
            {
                queryParams.Add($"{TrackChangesSnapshotParameter}={Uri.EscapeDataString(ODataDeltaService.Encode(trackChangesState))}");
            }
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            queryParams.Add($"$search={Uri.EscapeDataString(search)}");
        }

        return $"{baseUrl}{request.Path}?{string.Join("&", queryParams)}";
    }

    private static string BuildContinuationParameter(
        HttpRequest request,
        int nextSkip,
        (ODataPageCursor Cursor, string? Filter, string? OrderBy) continuation)
    {
        if (continuation.Cursor.AfterObjectId is { } afterObjectId)
        {
            var keysetToken = ODataSkipTokenService.EncodeKeyset(
                afterObjectId,
                new ODataSkipTokenScope(
                    continuation.Filter,
                    ODataRequestValidation.ResolveSkipTokenDiscriminator(request.HttpContext),
                    request.Query["bbox"].ToString()));
            return $"$skiptoken={Uri.EscapeDataString(keysetToken)}";
        }

        if (continuation.Cursor.UseSkipToken)
        {
            var opaqueToken = ODataSkipTokenService.Encode(
                nextSkip,
                continuation.Filter,
                continuation.OrderBy,
                ODataRequestValidation.ResolveSkipTokenDiscriminator(request.HttpContext),
                request.Query["bbox"].ToString());
            return $"$skiptoken={Uri.EscapeDataString(opaqueToken)}";
        }

        return $"$skip={nextSkip}";
    }

    public static string GenerateDeltaLink(
        HttpRequest request,
        ODataDeltaService.DeltaQueryState state)
    {
        return ODataDeltaService.GenerateDeltaLink(
            request,
            BaseUrlResolver.GetBaseUrl(request),
            state);
    }

    public static string GenerateDeltaNextLink(
        HttpRequest request,
        ODataDeltaService.DeltaQueryState deltaState,
        int nextSkip,
        int top,
        bool useSkipToken,
        string? filter,
        string? orderby)
    {
        var baseUrl = BaseUrlResolver.GetBaseUrl(request);
        var queryParams = new List<string>
        {
            $"$deltatoken={Uri.EscapeDataString(ODataDeltaService.Encode(deltaState))}",
            $"$top={top}"
        };

        if (useSkipToken)
        {
            queryParams.Add($"$skiptoken={Uri.EscapeDataString(ODataSkipTokenService.Encode(
                nextSkip,
                filter,
                orderby,
                ODataRequestValidation.ResolveSkipTokenDiscriminator(request.HttpContext)))}");
        }
        else
        {
            queryParams.Add($"$skip={nextSkip}");
        }

        return $"{baseUrl}{request.Path}?{string.Join("&", queryParams)}";
    }

    public static CancellationToken GetTimeoutAwareCancellationToken(HttpContext context)
        => TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);

    public static string BuildContextUrl(
        string baseUrl,
        string entityType,
        bool isSingle = false,
        string? select = null,
        string? expand = null)
    {
        var segment = entityType;
        var selection = ODataContextSelection.BuildContextSelection(select, expand);
        if (!string.IsNullOrWhiteSpace(selection))
        {
            segment = $"{segment}({selection})";
        }

        var suffix = isSingle ? "/$entity" : "";
        return $"{baseUrl}/odata/$metadata#{segment}{suffix}";
    }

    public static ODataResponse CreateODataResponse(
        string baseUrl,
        string entityType,
        object[] value,
        long? totalCount = null,
        string? nextLink = null,
        string? select = null,
        string? expand = null,
        bool includeContext = true)
    {
        return new ODataResponse
        {
            Context = includeContext ? BuildContextUrl(baseUrl, entityType, isSingle: false, select, expand) : null,
            Count = totalCount,
            NextLink = nextLink,
            Value = value
        };
    }

    public static string GetBaseUrl(HttpRequest request)
    {
        return BaseUrlResolver.GetBaseUrl(request);
    }

    public static string GetODataContentType()
    {
        return ODataContentType;
    }

    public static string GetODataContentType(HttpRequest request, string? format)
    {
        var metadataLevel = ResolveMetadataLevel(request, format);
        var ieee754 = ODataProtocolHeaders.IsIeee754Compatible(request, format)
            ? ";IEEE754Compatible=true"
            : string.Empty;
        return $"{ODataMediaType};odata.metadata={metadataLevel}{ieee754}";
    }

    public static bool HasContinueOnErrorPreference(string? preferHeader)
    {
        if (string.IsNullOrWhiteSpace(preferHeader))
        {
            return false;
        }

        return preferHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(static token => token.Equals("odata.continue-on-error", StringComparison.OrdinalIgnoreCase) ||
                                 token.Equals("continue-on-error", StringComparison.OrdinalIgnoreCase));
    }

    public static bool HasTrackChangesPreference(string? preferHeader)
    {
        if (string.IsNullOrWhiteSpace(preferHeader))
        {
            return false;
        }

        return preferHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(token => token.Equals(TrackChangesPreferenceValue, StringComparison.OrdinalIgnoreCase) ||
                          token.Equals("track-changes", StringComparison.OrdinalIgnoreCase));
    }

    public static bool RequestsTrackChanges(HttpRequest request)
    {
        if (HasTrackChangesPreference(request.Headers["Prefer"].ToString()))
        {
            return true;
        }

        if (request.Query.TryGetValue(TrackChangesContinuationParameter, out var values))
        {
            var raw = values.ToString();
            return raw.Equals("1", StringComparison.OrdinalIgnoreCase) ||
                   raw.Equals("true", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    public static void ApplyTrackChangesPreference(HttpContext context)
    {
        context.Response.Headers["Preference-Applied"] = TrackChangesPreferenceValue;
    }

    public static bool ShouldIncludeContext(HttpRequest request, string? format)
        => !string.Equals(
            ResolveMetadataLevel(request, format),
            ODataMetadataNone,
            StringComparison.OrdinalIgnoreCase);

    public static IReadOnlySet<string> GetAllowedFormats()
    {
        return _allowedFormats;
    }

    // A caller error surfaced while the query runs: a rejected argument or a filter value the
    // database cannot evaluate (division by zero, overflow, bad conversion).
    public static bool IsInvalidQueryException(Exception exception) =>
        exception is ArgumentException or Honua.Core.Exceptions.ValidationException
        || ExceptionMapper.IsDataException(exception);

    public static bool IsParquetFormat(string? format)
        => !string.IsNullOrWhiteSpace(format) && _parquetFormats.Contains(format.Trim());

    public static bool TryGetUnsupportedMetadataLevel(HttpRequest request, string? format, out string level)
    {
        level = string.Empty;

        if (TryResolveMetadataLevel(format, out var formatLevel))
        {
            if (IsUnsupportedMetadataLevel(formatLevel))
            {
                level = formatLevel;
                return true;
            }

            // $format takes precedence over Accept when present and parseable.
            return false;
        }

        var acceptHeader = request.Headers.Accept.ToString();
        if (TryResolveMetadataLevelFromAccept(acceptHeader, out _))
        {
            // A supported Accept metadata level is available; negotiate that level.
            return false;
        }

        if (TryResolveUnsupportedMetadataLevelFromAccept(acceptHeader, out var acceptLevel))
        {
            level = acceptLevel;
            return true;
        }

        return false;
    }

    public static bool ShouldPaginate(int resultCount, int currentSkip, long totalCount, int? top)
    {
        return (long)currentSkip + resultCount < totalCount;
    }

    // A client $top is a ceiling on the whole collection, so a next link carries the remaining budget instead of replacing it with the server page size.
    public static bool TryGetContinuationTop(int? requestedTop, int returnedCount, out int? continuationTop)
    {
        continuationTop = null;
        if (requestedTop is not { } top)
        {
            return true;
        }

        var remaining = top - returnedCount;
        if (remaining <= 0)
        {
            return false;
        }

        continuationTop = remaining;
        return true;
    }

    public static int CalculateNextSkip(int currentSkip, int? top)
    {
        var currentTop = top ?? 1000;
        return currentSkip + currentTop;
    }

    public static string CreateLocationHeader(string baseUrl, int layerId, long objectId)
    {
        return $"{baseUrl}/odata/Features(LayerId={layerId},ObjectId={objectId})";
    }

    public static IResult CreateResultFromCrudResult<T>(
        HttpContext context,
        ODataCrudResult<T> crudResult,
        string? format = null)
    {
        if (!crudResult.IsSuccess)
        {
            var code = MapODataCode(crudResult.StatusCode);
            return CreateODataError(context, code, crudResult.ErrorMessage ?? "An error occurred", crudResult.StatusCode);
        }

        SetODataHeaders(context, crudResult.ETag);

        if (crudResult.LocationHeader != null)
        {
            context.Response.Headers.Location = crudResult.LocationHeader;
            context.Response.Headers["OData-EntityId"] = crudResult.LocationHeader;
            context.Response.Headers["EntityId"] = crudResult.LocationHeader;
        }

        if (crudResult.StatusCode == 204)
        {
            return Results.NoContent();
        }

        var contentType = GetODataContentType(context.Request, format);
        if (crudResult.Data is Dictionary<string, object?> dictionary)
        {
            return Results.Json(
                dictionary,
                ODataJsonContext.Default.DictionaryStringObject,
                contentType: contentType,
                statusCode: crudResult.StatusCode);
        }

        if (crudResult.Data is null)
        {
            return Results.StatusCode(crudResult.StatusCode);
        }

        return Results.Json(
            (object)crudResult.Data,
            ODataJsonContext.Default.Object,
            contentType: contentType,
            statusCode: crudResult.StatusCode);
    }

    public sealed class ODataFeaturePayloadRequest
    {
        public required int LayerId { get; init; }
        public required Feature Feature { get; init; }
        public ODataSpatialGeometry? Geometry { get; init; }
        public IReadOnlyDictionary<string, object?>? Attributes { get; init; }
        public IReadOnlySet<string>? HiddenFields { get; init; }
        public ODataDynamicPropertyTypes PropertyTypes { get; init; } = ODataDynamicPropertyTypes.None;
    }

    public static Dictionary<string, object?> BuildFeaturePayload(
        int layerId,
        Feature feature,
        ODataSpatialGeometry? geometry)
        => BuildFeaturePayload(new ODataFeaturePayloadRequest
        {
            LayerId = layerId,
            Feature = feature,
            Geometry = geometry
        });

    public static Dictionary<string, object?> BuildFeaturePayload(ODataFeaturePayloadRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var capacity = request.Attributes is null ? request.Feature.Attributes.Count + 3 : 0;
        var payload = capacity > 0
            ? new Dictionary<string, object?>(capacity, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        payload["ObjectId"] = request.Feature.Id;
        payload["LayerId"] = request.LayerId;
        payload["Geometry"] = request.Geometry;

        if (request.Attributes is not null)
        {
            CopyFeatureAttributes(payload, request.Attributes, request.HiddenFields);
            return payload;
        }

        CopyTypedFeatureAttributes(payload, request);
        return payload;
    }

    private static void CopyFeatureAttributes(
        Dictionary<string, object?> payload,
        IReadOnlyDictionary<string, object?> attributes,
        IReadOnlySet<string>? hiddenFields)
    {
        foreach (var (key, value) in attributes)
        {
            if (!IsReservedFeatureProperty(key) && (hiddenFields is null || !hiddenFields.Contains(key)))
            {
                payload[key] = value;
            }
        }
    }

    private static void CopyTypedFeatureAttributes(Dictionary<string, object?> payload, ODataFeaturePayloadRequest request)
    {
        foreach (var (key, value) in request.Feature.Attributes)
        {
            if (IsReservedFeatureProperty(key) || request.HiddenFields?.Contains(key) == true)
            {
                continue;
            }

            var typed = request.PropertyTypes.Convert(key, value);
            if (typed.TypeName is not null)
            {
                payload[ODataDynamicPropertyTypes.AnnotationName(key)] = typed.TypeName;
            }

            payload[key] = typed.Value;
        }
    }

    public static Dictionary<string, object?> BuildLayerPayload(
        MetadataV2Object resource,
        int layerIndex,
        MetadataV2Layer? publication)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Id"] = layerIndex,
            ["Name"] = resource.Metadata.Name,
            ["Description"] = DescriptiveMetadataResolver.DatasetDescription(resource, publication),
            ["GeometryType"] = resource.ReadGeometryType().ToString(),
            ["Srid"] = resource.ReadSrid() ?? 0
        };
    }

    public static HashSet<string>? ParseSelect(string? select)
    {
        if (string.IsNullOrWhiteSpace(select))
        {
            return null;
        }

        var fields = select.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(field => !string.IsNullOrWhiteSpace(field))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return fields.Contains("*") ? null : fields;
    }

    public static Dictionary<string, object?> ApplySelect(Dictionary<string, object?> payload, string select)
    {
        var fields = ParseSelect(select);
        if (fields == null)
        {
            return payload;
        }

        var filtered = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in payload)
        {
            if (key.StartsWith("@odata.", StringComparison.OrdinalIgnoreCase))
            {
                filtered[key] = value;
                continue;
            }

            if (IsKeyProperty(key) || fields.Contains(key))
            {
                filtered[key] = value;
            }
        }

        return filtered;
    }

    public static bool IsReservedFeatureProperty(string? propertyName)
    {
        if (string.IsNullOrWhiteSpace(propertyName))
        {
            return true;
        }

        if (FeatureAttributeVisibility.IsInternalAttribute(propertyName))
        {
            return true;
        }

        return _reservedFeatureProperties.Contains(propertyName);
    }

    public static bool IsKeyProperty(string? propertyName)
    {
        if (string.IsNullOrWhiteSpace(propertyName))
        {
            return false;
        }

        return _keyProperties.Contains(propertyName);
    }

    public static string SanitizeIdentifier(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Identifier";
        }

        var sb = new System.Text.StringBuilder();
        var started = false;

        foreach (var c in name)
        {
            if (!started && char.IsLetter(c))
            {
                sb.Append(c);
                started = true;
            }
            else if (started && (char.IsLetterOrDigit(c) || c == '_'))
            {
                sb.Append(c);
            }
        }

        return sb.Length > 0 ? sb.ToString() : "Identifier";
    }

    public static string BuildRelationshipMetadataNameForV2(string relationshipName, string relationshipId)
    {
        var sanitizedName = SanitizeIdentifier(relationshipName);
        var sanitizedId = SanitizeIdentifier(relationshipId);
        return $"{sanitizedName}_r{sanitizedId}";
    }

    private static string MapODataCode(int statusCode) => statusCode switch
    {
        StatusCodes.Status400BadRequest => "BadRequest",
        StatusCodes.Status401Unauthorized => "Unauthorized",
        StatusCodes.Status403Forbidden => "Forbidden",
        StatusCodes.Status404NotFound => "ResourceNotFound",
        StatusCodes.Status408RequestTimeout => "RequestTimeout",
        StatusCodes.Status413PayloadTooLarge => "PayloadTooLarge",
        StatusCodes.Status429TooManyRequests => "TooManyRequests",
        StatusCodes.Status412PreconditionFailed => "PreconditionFailed",
        StatusCodes.Status500InternalServerError => "InternalServerError",
        StatusCodes.Status503ServiceUnavailable => "ServiceUnavailable",
        _ => "Error"
    };

    public static bool MethodSupportsBody(string method)
    {
        return method.Equals("POST", StringComparison.OrdinalIgnoreCase) ||
               method.Equals("PUT", StringComparison.OrdinalIgnoreCase) ||
               method.Equals("PATCH", StringComparison.OrdinalIgnoreCase);
    }

    public static bool ShouldReturnMinimal(string? preferHeader)
    {
        if (string.IsNullOrWhiteSpace(preferHeader))
        {
            return false;
        }

        return preferHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(token => token.Equals("return=minimal", StringComparison.OrdinalIgnoreCase));
    }

    public static object? NormalizeForEtag(object? value)
    {
        if (value is null)
        {
            return null;
        }

        if (value is IReadOnlyDictionary<string, object?> readOnlyDict)
        {
            var sorted = new SortedDictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in readOnlyDict)
            {
                sorted[kvp.Key] = NormalizeForEtag(kvp.Value);
            }

            return sorted;
        }

        if (value is IDictionary<string, object?> dict)
        {
            var sorted = new SortedDictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in dict)
            {
                sorted[kvp.Key] = NormalizeForEtag(kvp.Value);
            }

            return sorted;
        }

        if (value is System.Collections.IEnumerable enumerable && value is not string)
        {
            var list = new List<object?>();
            foreach (var item in enumerable)
            {
                list.Add(NormalizeForEtag(item));
            }

            return list.ToArray();
        }

        return value;
    }

    public static byte[] SerializeForEtag(IReadOnlyDictionary<string, object?> payload)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var canonical = NormalizeForEtag(payload);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteEtagValue(writer, canonical);
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteEtagValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case SortedDictionary<string, object?> dict:
                writer.WriteStartObject();
                foreach (var kvp in dict)
                {
                    writer.WritePropertyName(kvp.Key);
                    WriteEtagValue(writer, kvp.Value);
                }

                writer.WriteEndObject();
                break;
            case object?[] array:
                writer.WriteStartArray();
                foreach (var item in array)
                {
                    WriteEtagValue(writer, item);
                }

                writer.WriteEndArray();
                break;
            case string s:
                writer.WriteStringValue(s);
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case byte bt:
                writer.WriteNumberValue(bt);
                break;
            case short sh:
                writer.WriteNumberValue(sh);
                break;
            case int i:
                writer.WriteNumberValue(i);
                break;
            case long l:
                writer.WriteNumberValue(l);
                break;
            case float f:
                writer.WriteNumberValue(f);
                break;
            case double d:
                writer.WriteNumberValue(d);
                break;
            case decimal dec:
                writer.WriteNumberValue(dec);
                break;
            case DateTime dt:
                writer.WriteStringValue(dt.ToString("O", CultureInfo.InvariantCulture));
                break;
            case DateTimeOffset dto:
                writer.WriteStringValue(dto.ToString("O", CultureInfo.InvariantCulture));
                break;
            case Guid g:
                writer.WriteStringValue(g);
                break;
            case ODataSpatialGeometry geometry:
                // Geometry is a known, source-generated type — serialize it through its
                // JsonTypeInfo so geometry changes still affect the ETag (AOT-safe).
                JsonSerializer.Serialize(writer, geometry, ODataJsonContext.Default.ODataSpatialGeometry);
                break;
            default:
                // Last-resort for unanticipated complex attribute values: the
                // source-generated Object type info, matching the streaming writer's
                // AOT-safe fallback. Avoids the reflection-based serializer overload.
                JsonSerializer.Serialize(writer, value, ODataJsonContext.Default.Object);
                break;
        }
    }

    private static string NormalizeEtagHeader(string etag)
    {
        var trimmed = etag.Trim();
        if (trimmed.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
        {
            var rest = trimmed[2..].TrimStart();
            if (rest.StartsWith('"') && rest.EndsWith('"'))
            {
                return $"W/{rest}";
            }

            return $"W/\"{rest}\"";
        }

        if (trimmed.StartsWith('"') && trimmed.EndsWith('"'))
        {
            return trimmed;
        }

        return $"\"{trimmed}\"";
    }

    private static bool TryResolveMetadataLevel(string? format, out string level)
    {
        level = ODataMetadataMinimal;
        if (string.IsNullOrWhiteSpace(format))
        {
            return false;
        }

        var mediaType = format.Trim();
        if (string.Equals(mediaType, "json", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mediaType, ODataMediaType, StringComparison.OrdinalIgnoreCase))
        {
            level = ODataMetadataMinimal;
            return true;
        }

        return TryResolveMetadataLevelFromMediaType(mediaType, out level);
    }

    private static bool TryResolveMetadataLevelFromAccept(string? acceptHeader, out string level)
    {
        level = ODataMetadataMinimal;
        if (string.IsNullOrWhiteSpace(acceptHeader))
        {
            return false;
        }

        var selectedLevel = string.Empty;
        var selectedQuality = double.MinValue;

        var mediaTypes = acceptHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var mediaType in mediaTypes)
        {
            if (!TryResolveMetadataLevelFromMediaType(mediaType, out var candidateLevel))
            {
                continue;
            }

            if (IsUnsupportedMetadataLevel(candidateLevel))
            {
                continue;
            }

            var candidateQuality = ResolveQualityFactor(mediaType);
            if (candidateQuality <= 0)
            {
                continue;
            }

            if (candidateQuality > selectedQuality)
            {
                selectedQuality = candidateQuality;
                selectedLevel = candidateLevel;
            }
        }

        if (selectedQuality < 0 || string.IsNullOrEmpty(selectedLevel))
        {
            return false;
        }

        level = selectedLevel;
        return true;
    }

    private static bool TryResolveUnsupportedMetadataLevelFromAccept(string? acceptHeader, out string level)
    {
        level = string.Empty;
        if (string.IsNullOrWhiteSpace(acceptHeader))
        {
            return false;
        }

        var selectedLevel = string.Empty;
        var selectedQuality = double.MinValue;

        var mediaTypes = acceptHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var mediaType in mediaTypes)
        {
            if (!TryResolveMetadataLevelFromMediaType(mediaType, out var candidateLevel) ||
                !IsUnsupportedMetadataLevel(candidateLevel))
            {
                continue;
            }

            var candidateQuality = ResolveQualityFactor(mediaType);
            if (candidateQuality <= 0)
            {
                continue;
            }

            if (candidateQuality > selectedQuality)
            {
                selectedQuality = candidateQuality;
                selectedLevel = candidateLevel;
            }
        }

        if (selectedQuality < 0 || string.IsNullOrEmpty(selectedLevel))
        {
            return false;
        }

        level = selectedLevel;
        return true;
    }

    private static bool TryResolveMetadataLevelFromMediaType(string mediaType, out string level)
    {
        level = ODataMetadataMinimal;

        var parts = mediaType.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            return false;
        }

        var type = parts[0];
        if (!type.Equals("json", StringComparison.OrdinalIgnoreCase) &&
            !type.Equals(ODataMediaType, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (parts.Length == 1)
        {
            level = ODataMetadataMinimal;
            return true;
        }

        foreach (var kvp in parts.Skip(1).Select(parameter => parameter.Split('=', 2, StringSplitOptions.TrimEntries)))
        {
            if (kvp.Length != 2)
            {
                continue;
            }

            if (!kvp[0].Equals("metadata", StringComparison.OrdinalIgnoreCase) &&
                !kvp[0].Equals("odata.metadata", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var candidate = kvp[1].Trim().Trim('"').ToLowerInvariant();
            if (candidate is ODataMetadataMinimal or ODataMetadataFull or ODataMetadataNone)
            {
                level = candidate;
                return true;
            }
        }

        return false;
    }

    private static double ResolveQualityFactor(string mediaType)
    {
        var parameters = mediaType.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var kvp in parameters.Skip(1).Select(parameter => parameter.Split('=', 2, StringSplitOptions.TrimEntries)))
        {
            if (kvp.Length != 2 || !kvp[0].Equals("q", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var candidate = kvp[1].Trim().Trim('"');
            if (double.TryParse(candidate, NumberStyles.Float, CultureInfo.InvariantCulture, out var quality) &&
                quality is >= 0 and <= 1)
            {
                return quality;
            }

            return 1.0;
        }

        return 1.0;
    }

    private static string ResolveMetadataLevel(HttpRequest request, string? format)
    {
        if (TryResolveMetadataLevel(format, out var formatLevel) ||
            TryResolveMetadataLevelFromAccept(request.Headers.Accept.ToString(), out formatLevel))
        {
            return formatLevel;
        }

        return ODataMetadataMinimal;
    }

    private static bool IsUnsupportedMetadataLevel(string level)
        => string.Equals(level, ODataMetadataFull, StringComparison.OrdinalIgnoreCase);

    public static (bool isValid, string? errorMessage) ValidateFeatureRequest(ODataFeatureRequest? request, string method)
    {
        if (!MethodSupportsBody(method))
        {
            return (true, null); // No body validation needed for GET/DELETE
        }

        if (request == null)
        {
            return (false, "Request body is required for this operation.");
        }

        // Additional validation could be added here based on layer schema
        return (true, null);
    }
}
