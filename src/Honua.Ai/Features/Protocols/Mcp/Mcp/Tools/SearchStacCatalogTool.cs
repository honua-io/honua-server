// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Domain;
using Honua.Geoprocessing;
using Microsoft.Extensions.Options;

namespace Honua.Ai.Protocols.Mcp.Tools;

/// <summary>
/// ADR-0033 (<c>eo-gpu</c> profile): read-only, bounded STAC scene discovery strictly constrained
/// to operator-allowlisted HTTPS STAC hosts (<see cref="GpuPacksOptions.AllowedStacHosts"/>).
/// </summary>
internal sealed class SearchStacCatalogTool : IMcpTool
{
    public const string ToolName = "honua_search_stac";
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
              "description": "WGS84 bounding box [minLon, minLat, maxLon, maxLat]."
            },
            "datetime": {
              "type": "string",
              "minLength": 4,
              "maxLength": 128,
              "description": "RFC 3339 timestamp or start/end interval."
            },
            "collections": {
              "type": "array",
              "items": { "type": "string" }
            },
            "maxCloudCover": {
              "type": "number",
              "minimum": 0,
              "maximum": 100
            },
            "catalogId": {
              "type": "string",
              "description": "Optional allowlisted STAC host identifier (never an arbitrary URL)."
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
            + "Verify item id, datetime, cloud cover, and selfHref before calling honua_start_process.",
        InputSchema = InputSchemaDoc,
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

        var args = McpToolHelpers.ParseArguments(arguments, McpJsonContext.Default.McpSearchStacArgument);
        if (args.Bbox is not { Length: 4 }
            || args.Bbox[0] < -180 || args.Bbox[2] > 180 || args.Bbox[1] < -90 || args.Bbox[3] > 90
            || args.Bbox[2] <= args.Bbox[0] || args.Bbox[3] <= args.Bbox[1])
        {
            throw new GeoprocessingValidationException("bbox must be a valid WGS84 [minLon, minLat, maxLon, maxLat] array.");
        }

        if (string.IsNullOrWhiteSpace(args.Datetime))
        {
            throw new GeoprocessingValidationException("datetime is required.");
        }

        var limit = Math.Clamp(args.Limit ?? 10, 1, MaxLimit);
        var allowedHosts = _gpuOptions.CurrentValue.AllowedStacHosts;
        if (allowedHosts is null || allowedHosts.Length == 0)
        {
            throw new GeoprocessingValidationException(
                "No STAC hosts are allowlisted (configure Features:GpuPacks:AllowedStacHosts).");
        }

        var selectedHost = ResolveAllowedHost(args.CatalogId, allowedHosts);
        var searchUrl = $"https://{selectedHost}/v1/search";
        PackAdmissionValidator.ValidateAllowedStacUrl(searchUrl, "stac_search_url", allowedHosts);

        using var client = _httpClientFactory.CreateClient("honua-stac-search");
        client.Timeout = TimeSpan.FromSeconds(15);

        using var payloadStream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(payloadStream))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("bbox");
            writer.WriteStartArray();
            foreach (var coord in args.Bbox) writer.WriteNumberValue(coord);
            writer.WriteEndArray();
            writer.WriteString("datetime", args.Datetime.Trim());
            writer.WriteNumber("limit", limit);
            if (args.Collections is { Length: > 0 })
            {
                writer.WritePropertyName("collections");
                writer.WriteStartArray();
                foreach (var col in args.Collections.Take(10)) writer.WriteStringValue(col);
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, searchUrl)
        {
            Content = new ByteArrayContent(payloadStream.ToArray())
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Allowlisted STAC endpoint '{selectedHost}' returned HTTP {(int)response.StatusCode}.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);

        var items = new List<McpStacItemSummary>();
        if (doc.RootElement.TryGetProperty("features", out var features) && features.ValueKind == JsonValueKind.Array)
        {
            foreach (var feature in features.EnumerateArray())
            {
                if (items.Count >= limit) break;
                double? cloud = null;
                string? dt = null;
                if (feature.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
                {
                    if (props.TryGetProperty("datetime", out var dtProp) && dtProp.ValueKind == JsonValueKind.String)
                        dt = dtProp.GetString();
                    if (props.TryGetProperty("eo:cloud_cover", out var ccProp) && ccProp.TryGetDouble(out var ccVal))
                        cloud = ccVal;
                }

                if (args.MaxCloudCover.HasValue && cloud.HasValue && cloud.Value > args.MaxCloudCover.Value)
                {
                    continue;
                }

                string? selfHref = null;
                if (feature.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array)
                {
                    foreach (var link in links.EnumerateArray())
                    {
                        if (link.TryGetProperty("rel", out var rel) && rel.GetString() == "self"
                            && link.TryGetProperty("href", out var href) && href.ValueKind == JsonValueKind.String)
                        {
                            selfHref = href.GetString();
                            break;
                        }
                    }
                }

                var assetKeys = new List<string>();
                if (feature.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Object)
                {
                    foreach (var asset in assets.EnumerateObject()) assetKeys.Add(asset.Name);
                }

                items.Add(new McpStacItemSummary
                {
                    Id = feature.TryGetProperty("id", out var idProp) ? idProp.GetString() ?? string.Empty : string.Empty,
                    Collection = feature.TryGetProperty("collection", out var colProp) ? colProp.GetString() : null,
                    Datetime = dt,
                    CloudCover = cloud,
                    SelfHref = selfHref,
                    AssetKeys = assetKeys,
                });
            }
        }

        var output = new McpSearchStacOutput
        {
            EndpointHost = selectedHost,
            Returned = items.Count,
            Items = items,
        };

        return McpToolHelpers.SuccessResult(output, McpJsonContext.Default.McpSearchStacOutput);
    }

    private static string ResolveAllowedHost(string? catalogId, string[] allowedHosts)
    {
        if (string.IsNullOrWhiteSpace(catalogId))
        {
            return allowedHosts[0].Trim().TrimEnd('.').ToLowerInvariant();
        }

        var requested = catalogId.Trim().TrimEnd('.').ToLowerInvariant();
        var match = allowedHosts.FirstOrDefault(h =>
            string.Equals(h.Trim().TrimEnd('.'), requested, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            throw new GeoprocessingValidationException(
                $"catalogId '{catalogId}' is not in the operator-configured STAC host allowlist.");
        }

        return match.Trim().TrimEnd('.').ToLowerInvariant();
    }
}
