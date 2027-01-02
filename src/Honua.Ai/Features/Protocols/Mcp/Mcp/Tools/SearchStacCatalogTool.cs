// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Domain;
using Honua.Geoprocessing;
using Microsoft.Extensions.Options;

namespace Honua.Ai.Protocols.Mcp.Tools;

// Preserves the allowlisted STAC host and HTTP status across McpErrorMapper, which collapses plain InvalidOperationException.
internal sealed class StacCatalogRequestException : InvalidOperationException
{
    private StacCatalogRequestException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }

    public bool Retryable { get; private init; }

    public static StacCatalogRequestException Transient(string message, Exception? innerException = null)
        => new(message, innerException) { Retryable = true };

    public static StacCatalogRequestException Permanent(string message, Exception? innerException = null)
        => new(message, innerException);
}

internal sealed partial class SearchStacCatalogTool : IMcpTool
{
    public const string ToolName = "honua_search_stac";
    public const string HttpClientName = "honua-stac-search";
    internal const int MaxResponseBytes = 4 * 1024 * 1024; // 4 MiB hard response ceiling
    private const int MaxLimit = 20;

    private static readonly JsonElement InputSchemaDoc = JsonElement.Parse(
        """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["bbox", "datetime"],
          "properties": {
            "bbox": {
              "type": "array",
              "minItems": 4,
              "maxItems": 4,
              "items": { "type": "number" },
              "description": "Caller-supplied WGS84 bounding box [minLon, minLat, maxLon, maxLat]."
            },
            "datetime": {
              "type": "string",
              "minLength": 4,
              "maxLength": 128,
              "description": "Caller-supplied RFC 3339 timestamp or start/end interval."
            },
            "collections": {
              "type": "array",
              "minItems": 1,
              "maxItems": 10,
              "items": { "type": "string" }
            },
            "maxCloudCover": {
              "type": "number",
              "minimum": 0,
              "maximum": 100
            },
            "catalogId": {
              "type": "string",
              "pattern": "^[a-z0-9][a-z0-9._-]{0,63}$",
              "description": "Optional allowlisted STAC catalog identifier or hostname (never an arbitrary URL)."
            },
            "limit": {
              "type": "integer",
              "minimum": 1,
              "maximum": 20,
              "default": 10
            }
          }
        }
        """);

    private readonly IGeoprocessingJobService _jobService;
    private readonly IOptionsMonitor<GpuPacksOptions> _gpuOptions;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<SearchStacCatalogTool> _logger;

    public SearchStacCatalogTool(
        IGeoprocessingJobService jobService,
        IOptionsMonitor<GpuPacksOptions> gpuOptions,
        IHttpClientFactory httpClientFactory,
        ILogger<SearchStacCatalogTool> logger)
    {
        _jobService = jobService;
        _gpuOptions = gpuOptions;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Planning;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Search STAC catalog",
        Description = "Read-only bounded STAC item discovery (limit <= 20) over operator-allowlisted HTTPS STAC hosts. "
            + "Verify item id, datetime, cloudCover, and selfHref before calling honua_start_process.",
        InputSchema = InputSchemaDoc,
        OutputSchema = McpToolOutputSchemas.SearchStacOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Search STAC catalog")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("SearchStacCatalog");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        await _jobService
            .EnsureCallerAuthorizedAsync(principal, OperatorResourceType.Process, OperatorOperation.Read, cancellationToken)
            .ConfigureAwait(false);

        var options = _gpuOptions.CurrentValue;
        if (!options.Enabled)
        {
            throw new GeoprocessingPreconditionFailedException(
                "STAC catalog discovery is disabled (enable Features:GpuPacks:Enabled).");
        }

        var args = McpToolHelpers.ParseArguments(arguments, McpJsonContext.Default.McpSearchStacArgument);
        var (trimmedDatetime, limit) = ValidateSearchArguments(args);
        var allowedHosts = options.AllowedStacHosts;
        if (allowedHosts is null || allowedHosts.Length == 0)
        {
            throw new GeoprocessingValidationException(
                "No STAC hosts are allowlisted (configure Features:GpuPacks:AllowedStacHosts).");
        }

        var normalizedAllowedHosts = ExtractAllowedHostnames(allowedHosts);
        var (searchUrl, selectedHost, resolvedCatalogId) = ResolveSearchEndpoint(
            args.CatalogId,
            allowedHosts,
            normalizedAllowedHosts,
            options.StacCatalogEndpoints);
        PackAdmissionValidator.ValidateAllowedStacUrl(searchUrl, "stac_search_url", normalizedAllowedHosts);

        using var client = _httpClientFactory.CreateClient(HttpClientName);
        client.Timeout = Timeout.InfiniteTimeSpan;

        using var payloadStream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(payloadStream))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("bbox");
            writer.WriteStartArray();
            foreach (var coord in args.Bbox) writer.WriteNumberValue(coord);
            writer.WriteEndArray();
            writer.WriteString("datetime", trimmedDatetime);
            writer.WriteNumber("limit", limit);
            if (args.Collections is { Length: > 0 })
            {
                writer.WritePropertyName("collections");
                writer.WriteStartArray();
                foreach (var col in args.Collections) writer.WriteStringValue(col);
                writer.WriteEndArray();
            }

            if (args.MaxCloudCover.HasValue)
            {
                // Push cloud-cover filtering upstream to STAC search so limit applies to clear scenes.
                writer.WritePropertyName("query");
                writer.WriteStartObject();
                writer.WritePropertyName("eo:cloud_cover");
                writer.WriteStartObject();
                writer.WriteNumber("lte", args.MaxCloudCover.Value);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, searchUrl)
        {
            Content = new ByteArrayContent(payloadStream.ToArray())
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

        var responseBytes = await ExecuteSearchHttpAsync(
            new StacSearchCall(client, request, selectedHost), cancellationToken).ConfigureAwait(false);
        using var doc = ParseStacResponse(responseBytes, selectedHost);

        var items = ParseStacItems(doc.RootElement, new StacItemFilter(limit, args.MaxCloudCover, normalizedAllowedHosts));

        var output = new McpSearchStacOutput
        {
            EndpointHost = selectedHost,
            CatalogId = resolvedCatalogId,
            Returned = items.Count,
            Items = items,
        };

        return McpToolHelpers.SuccessResult(output, McpJsonContext.Default.McpSearchStacOutput);
    }

    private static (string TrimmedDatetime, int Limit) ValidateSearchArguments(McpSearchStacArgument args)
    {
        if (args.Bbox is not { Length: 4 }
            || args.Bbox[0] < -180 || args.Bbox[2] > 180 || args.Bbox[1] < -90 || args.Bbox[3] > 90
            || args.Bbox[2] <= args.Bbox[0] || args.Bbox[3] <= args.Bbox[1])
        {
            throw new GeoprocessingValidationException("bbox must be a valid WGS84 [minLon, minLat, maxLon, maxLat] array.");
        }

        var trimmedDatetime = ValidateDatetime(args.Datetime);
        if (args.MaxCloudCover is < 0 or > 100)
        {
            throw new GeoprocessingValidationException("maxCloudCover must be between 0 and 100.");
        }

        if (args.Limit is < 1 or > MaxLimit)
        {
            throw new GeoprocessingValidationException(
                $"limit must be between 1 and {MaxLimit.ToString(CultureInfo.InvariantCulture)}.");
        }

        if (args.Collections is { Length: > MaxCollections })
        {
            throw new GeoprocessingValidationException(
                $"collections must contain at most {MaxCollections.ToString(CultureInfo.InvariantCulture)} entries.");
        }

        return (trimmedDatetime, args.Limit ?? 10);
    }

    internal static string ValidateDatetime(string? datetime)
    {
        if (string.IsNullOrWhiteSpace(datetime))
            throw new GeoprocessingValidationException("datetime is required.");

        var trimmed = datetime.Trim();
        var slashIndex = trimmed.IndexOf('/', StringComparison.Ordinal);
        if (slashIndex < 0)
        {
            if (ParseRfc3339(trimmed) is null)
                throw new GeoprocessingValidationException(
                    "datetime must be a valid RFC 3339 timestamp or start/end interval.");
            return trimmed;
        }

        if (trimmed.IndexOf('/', slashIndex + 1) >= 0)
            throw new GeoprocessingValidationException(
                "datetime interval must contain a single '/' separating start and end.");

        var startRaw = trimmed[..slashIndex];
        var endRaw = trimmed[(slashIndex + 1)..];
        var startOpen = startRaw == "..";
        var endOpen = endRaw == "..";
        if (startOpen && endOpen)
            throw new GeoprocessingValidationException("datetime interval must bound at least one endpoint.");

        var start = startOpen ? null : ParseRfc3339(startRaw);
        var end = endOpen ? null : ParseRfc3339(endRaw);
        if ((!startOpen && start is null) || (!endOpen && end is null))
            throw new GeoprocessingValidationException(
                "datetime interval endpoints must be RFC 3339 timestamps or '..'.");

        if (start is { } s && end is { } e && s > e)
            throw new GeoprocessingValidationException("datetime interval start must not be after end.");

        return trimmed;
    }

    private static DateTimeOffset? ParseRfc3339(string value)
        => Rfc3339Regex().IsMatch(value)
           && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp)
            ? timestamp
            : null;

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}[Tt]\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:[Zz]|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex Rfc3339Regex();

    private const int MaxCollections = 10;

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private sealed record StacSearchCall(HttpClient Client, HttpRequestMessage Request, string SelectedHost);

    private static async Task<byte[]> ExecuteSearchHttpAsync(
        StacSearchCall call,
        CancellationToken callerCancellationToken)
    {
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(callerCancellationToken);
        deadlineCts.CancelAfter(RequestTimeout);
        try
        {
            using var response = await SendSearchRequestAsync(call, deadlineCts.Token).ConfigureAwait(false);
            return await ReadBoundedResponseBytesAsync(response, call.SelectedHost, deadlineCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!callerCancellationToken.IsCancellationRequested)
        {
            throw StacCatalogRequestException.Transient(
                $"Allowlisted STAC endpoint '{call.SelectedHost}' timed out.", ex);
        }
    }

    private static async Task<HttpResponseMessage> SendSearchRequestAsync(
        StacSearchCall call,
        CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await call.Client
                .SendAsync(call.Request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            var reason = ex.StatusCode is { } code ? $"HTTP {(int)code}" : ex.HttpRequestError.ToString();
            var message = $"Allowlisted STAC endpoint '{call.SelectedHost}' request failed ({reason}).";
            throw IsRetryableStatus(ex.StatusCode)
                ? StacCatalogRequestException.Transient(message, ex)
                : StacCatalogRequestException.Permanent(message, ex);
        }

        ValidateSearchResponse(response, call.SelectedHost);
        return response;
    }

    private static bool IsRetryableStatus(System.Net.HttpStatusCode? statusCode)
        => statusCode is null || (int)statusCode >= 500 || (int)statusCode == 429;

    private static void ValidateSearchResponse(HttpResponseMessage response, string selectedHost)
    {
        var statusCode = (int)response.StatusCode;
        if (statusCode is >= 300 and < 400)
        {
            response.Dispose();
            throw StacCatalogRequestException.Permanent(
                $"Allowlisted STAC endpoint '{selectedHost}' attempted an HTTP {statusCode} redirect, which is refused.");
        }

        if (!response.IsSuccessStatusCode)
        {
            var reason = string.IsNullOrWhiteSpace(response.ReasonPhrase)
                ? $"HTTP {statusCode}"
                : $"HTTP {statusCode} ({response.ReasonPhrase})";
            response.Dispose();
            var message = $"Allowlisted STAC endpoint '{selectedHost}' returned {reason}.";
            throw IsRetryableStatus(response.StatusCode)
                ? StacCatalogRequestException.Transient(message)
                : StacCatalogRequestException.Permanent(message);
        }
    }

    private static JsonDocument ParseStacResponse(byte[] responseBytes, string selectedHost)
    {
        try
        {
            return JsonDocument.Parse(responseBytes);
        }
        catch (JsonException ex)
        {
            throw StacCatalogRequestException.Permanent(
                $"Allowlisted STAC endpoint '{selectedHost}' returned invalid JSON.", ex);
        }
    }

    private sealed record StacItemFilter(int Limit, double? MaxCloudCover, string[] NormalizedAllowedHosts);

    private static List<McpStacItemSummary> ParseStacItems(JsonElement root, StacItemFilter filter)
    {
        var items = new List<McpStacItemSummary>();
        if (!root.TryGetProperty("features", out var features) || features.ValueKind != JsonValueKind.Array)
        {
            return items;
        }

        foreach (var feature in features.EnumerateArray())
        {
            if (items.Count >= filter.Limit)
            {
                break;
            }

            var item = ParseStacItem(feature, filter);
            if (item is not null)
            {
                items.Add(item);
            }
        }

        return items;
    }

    private static McpStacItemSummary? ParseStacItem(JsonElement feature, StacItemFilter filter)
    {
        var (dt, cloud) = ReadItemProperties(feature);
        if (filter.MaxCloudCover.HasValue && cloud.HasValue && cloud.Value > filter.MaxCloudCover.Value)
        {
            return null;
        }

        return new McpStacItemSummary
        {
            Id = ReadOptionalString(feature, "id") ?? string.Empty,
            Collection = ReadOptionalString(feature, "collection"),
            Datetime = dt,
            CloudCover = cloud,
            SelfHref = ReadSelfHref(feature, filter.NormalizedAllowedHosts),
            Bbox = ReadItemBbox(feature),
            AssetKeys = ReadAssetKeys(feature),
        };
    }

    private static (string? Datetime, double? CloudCover) ReadItemProperties(JsonElement feature)
    {
        if (!feature.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }

        var dt = ReadOptionalString(props, "datetime");
        double? cloud = null;
        if (props.TryGetProperty("eo:cloud_cover", out var ccProp)
            && ccProp.ValueKind == JsonValueKind.Number
            && ccProp.TryGetDouble(out var ccVal)
            && double.IsFinite(ccVal))
        {
            cloud = ccVal;
        }

        return (dt, cloud);
    }

    private static string? ReadOptionalString(JsonElement obj, string propertyName)
        => obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static string? ReadSelfHref(JsonElement feature, string[] normalizedAllowedHosts)
    {
        if (!feature.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var link in links.EnumerateArray())
        {
            if (link.TryGetProperty("rel", out var rel)
                && rel.ValueKind == JsonValueKind.String
                && rel.GetString() == "self"
                && link.TryGetProperty("href", out var href)
                && href.ValueKind == JsonValueKind.String)
            {
                var candidateHref = href.GetString();
                return !string.IsNullOrWhiteSpace(candidateHref)
                    && IsAllowlistedStacUrl(candidateHref, normalizedAllowedHosts)
                    ? candidateHref
                    : null;
            }
        }

        return null;
    }

    private static double[]? ReadItemBbox(JsonElement feature)
    {
        if (!feature.TryGetProperty("bbox", out var bboxProp)
            || bboxProp.ValueKind != JsonValueKind.Array
            || bboxProp.GetArrayLength() is not (4 or 6))
        {
            return null;
        }

        var parsedBbox = new double[bboxProp.GetArrayLength()];
        var idx = 0;
        foreach (var coord in bboxProp.EnumerateArray())
        {
            if (coord.ValueKind != JsonValueKind.Number
                || !coord.TryGetDouble(out var val)
                || !double.IsFinite(val))
            {
                return null;
            }

            parsedBbox[idx++] = val;
        }

        return parsedBbox;
    }

    private static List<string> ReadAssetKeys(JsonElement feature)
    {
        var assetKeys = new List<string>();
        if (feature.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Object)
        {
            foreach (var asset in assets.EnumerateObject())
            {
                assetKeys.Add(asset.Name);
            }
        }

        return assetKeys;
    }

    private static async Task<byte[]> ReadBoundedResponseBytesAsync(
        HttpResponseMessage response,
        string selectedHost,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is long declaredLength && declaredLength > MaxResponseBytes)
        {
            throw StacCatalogRequestException.Permanent(
                $"Allowlisted STAC endpoint '{selectedHost}' response exceeded maximum allowed size of {MaxResponseBytes} bytes.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return buffer.ToArray();
            }

            if (buffer.Length + read > MaxResponseBytes)
            {
                throw StacCatalogRequestException.Permanent(
                    $"Allowlisted STAC endpoint '{selectedHost}' response exceeded maximum allowed size of {MaxResponseBytes} bytes.");
            }

            buffer.Write(chunk, 0, read);
        }
    }

    private static bool IsAllowlistedStacUrl(string url, string[] allowedHosts)
    {
        try
        {
            PackAdmissionValidator.ValidateAllowedStacUrl(url, "selfHref", allowedHosts);
            return true;
        }
        catch (GeoprocessingValidationException)
        {
            return false;
        }
    }

    private static string[] ExtractAllowedHostnames(string[] allowedEntries)
    {
        var hosts = new List<string>(allowedEntries.Length);
        foreach (var raw in allowedEntries)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var trimmed = raw.Trim();
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
                && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                hosts.Add(uri.IdnHost.Trim().TrimEnd('.').ToLowerInvariant());
            }
            else
            {
                hosts.Add(trimmed.TrimEnd('.').ToLowerInvariant());
            }
        }

        return hosts.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static (string SearchUrl, string EndpointHost, string? CatalogId) ResolveSearchEndpoint(
        string? catalogId,
        string[] rawAllowedEntries,
        string[] normalizedAllowedHosts,
        Dictionary<string, string>? catalogEndpoints)
    {
        var requested = string.IsNullOrWhiteSpace(catalogId) ? null : catalogId.Trim().TrimEnd('.').ToLowerInvariant();

        if (catalogEndpoints is { Count: > 0 })
        {
            if (requested is not null && catalogEndpoints.TryGetValue(requested, out var mappedUrl) && !string.IsNullOrWhiteSpace(mappedUrl))
            {
                var fullSearchUrl = NormalizeSearchUrl(mappedUrl);
                var uri = new Uri(fullSearchUrl);
                return (fullSearchUrl, uri.IdnHost.Trim().TrimEnd('.').ToLowerInvariant(), requested);
            }

            if (requested is null)
            {
                var first = catalogEndpoints.FirstOrDefault(static kv => !string.IsNullOrWhiteSpace(kv.Value));
                if (!string.IsNullOrWhiteSpace(first.Value))
                {
                    var fullSearchUrl = NormalizeSearchUrl(first.Value);
                    var uri = new Uri(fullSearchUrl);
                    return (fullSearchUrl, uri.IdnHost.Trim().TrimEnd('.').ToLowerInvariant(), first.Key.Trim().ToLowerInvariant());
                }
            }
        }

        string selectedEntry;
        if (requested is null)
        {
            selectedEntry = rawAllowedEntries[0].Trim();
        }
        else
        {
            var match = rawAllowedEntries.FirstOrDefault(entry =>
            {
                var trimmed = entry.Trim();
                if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
                    && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    return string.Equals(uri.IdnHost.Trim().TrimEnd('.'), requested, StringComparison.OrdinalIgnoreCase);
                }

                return string.Equals(trimmed.TrimEnd('.'), requested, StringComparison.OrdinalIgnoreCase);
            });
            if (match is null)
            {
                throw new GeoprocessingValidationException(
                    $"catalogId '{catalogId}' is not in the operator-configured STAC catalog allowlist.");
            }

            selectedEntry = match.Trim();
        }

        if (Uri.TryCreate(selectedEntry, UriKind.Absolute, out var entryUri)
            && string.Equals(entryUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            var searchUrl = NormalizeSearchUrl(selectedEntry);
            var host = entryUri.IdnHost.Trim().TrimEnd('.').ToLowerInvariant();
            return (searchUrl, host, requested ?? host);
        }

        var normalizedHost = selectedEntry.TrimEnd('.').ToLowerInvariant();
        if (!normalizedAllowedHosts.Contains(normalizedHost, StringComparer.OrdinalIgnoreCase))
        {
            throw new GeoprocessingValidationException(
                $"catalogId '{catalogId}' is not in the operator-configured STAC host allowlist.");
        }

        return ($"https://{normalizedHost}/v1/search", normalizedHost, requested ?? normalizedHost);
    }

    private static string NormalizeSearchUrl(string configuredUrl)
    {
        var trimmed = configuredUrl.Trim().TrimEnd('/');
        return trimmed.EndsWith("/search", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : trimmed + "/search";
    }
}
