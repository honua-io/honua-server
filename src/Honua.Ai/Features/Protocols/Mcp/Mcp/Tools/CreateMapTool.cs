// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;
using Honua.Core.Features.Studio.Drafts;
using Honua.Core.Features.Studio.Services;
using Honua.Geoprocessing;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Studio;

namespace Honua.Ai.Protocols.Mcp.Tools;

// The factory is a constructor dependency so a missing registration fails at startup instead of advertising a tool that always returns unavailable.
// The Map is also a Studio map draft, so the person can open in Studio what the agent made.
internal sealed class CreateMapTool : StudioDraftToolBase, IMcpTool
{
    public const string ToolName = "honua_create_map";

    private readonly MapDraftFactory _drafts;
    private readonly IPackageDraftStore _draftStore;
    private readonly ILogger<CreateMapTool> _logger;

    public CreateMapTool(
        IGeoprocessingJobService jobService,
        MapDraftFactory drafts,
        IPackageDraftStore draftStore,
        ILogger<CreateMapTool> logger)
        : base(jobService, logger)
    {
        _drafts = drafts;
        _draftStore = draftStore;
        _logger = logger;
    }

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Execution;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.DraftAuthoring;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Create Map",
        Description = "Create a Studio Map from structured input (templateId, sourceBindings, styleId, themeId, "
            + "initialView); no model inference. Returns the map_… id, honua://maps/{id}, Studio draftId and generation, "
            + "and warnings.",
        InputSchema = McpToolSchemas.CreateMapArgumentSchema,
        OutputSchema = McpToolOutputSchemas.CreateMapOutputSchema,
        // Write tool: it authors a new Map draft. Not destructive (it
        // creates rather than destroys state) and not idempotent — the draft is
        // a pure function of the input except for its freshly minted identity,
        // so a replay yields an equivalent Map under a new map_… id.
        Annotations = McpToolAnnotationSets.Write("Create Map", destructive: false, idempotent: false)
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("CreateMap");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        await JobService
            .EnsureCallerAuthorizedAsync(principal, OperatorResourceType.Package, OperatorOperation.Create, cancellationToken)
            .ConfigureAwait(false);
        var ownerId = PackageDraftCaller.RequireOwnerId(principal);

        var argument = McpToolHelpers.ParseArguments(arguments, McpJsonContext.Default.McpCreateMapArgument);
        var catalogSources = CatalogSources(argument.SourceBindings);

        var result = _drafts.CreateDraft(new MapDraftRequest
        {
            TemplateId = argument.TemplateId,
            StyleId = argument.StyleId,
            ThemeId = argument.ThemeId,
            SourceBindings = MapSourceBindings(argument.SourceBindings?.Where(binding => binding is null || !catalogSources.Contains(binding)).ToList()),
            InitialView = MapInitialView(argument.InitialView)
        });

        if (result.Map is null)
        {
            throw new GeoprocessingValidationException(McpPackageDraftProjection.DescribeErrors(
                "Map draft input is invalid", result.Errors));
        }

        var map = JsonSerializer.SerializeToElement(result.Map, PackagingJsonContext.Default.Map);
        var studioDraft = await CreateStudioMapAsync(httpContext, result.Map.MapId, map, catalogSources, cancellationToken)
            .ConfigureAwait(false);

        // Persist before returning: ADR-0076 promises a package "addressable at
        // its honua://maps/{id} URI", and MapResource can only
        // honour that for a deployment-less draft if the draft was recorded.
        await _draftStore.SaveMapDraftAsync(result.Map, ownerId, cancellationToken).ConfigureAwait(false);

        var output = new McpMapDraftOutput
        {
            MapId = result.Map.MapId,
            ResourceUri = McpResourceUris.MapUri(result.Map.MapId),
            DraftId = studioDraft?.DraftId,
            Generation = studioDraft?.Generation,
            Map = map,
            Warnings = McpPackageDraftProjection.MapFindings(result.Warnings)
        };

        return McpToolHelpers.SuccessResult(output, McpJsonContext.Default.McpMapDraftOutput);
    }

    private async Task<StudioPackageDraft?> CreateStudioMapAsync(
        HttpContext httpContext,
        string mapId,
        JsonElement map,
        IReadOnlyList<McpSourceBindingArgument> catalogSources,
        CancellationToken cancellationToken)
    {
        var principal = await EnsureAuthorizedAsync(
                httpContext, OperatorOperation.Create, StudioAuthorizationOperation.CreateDraft, cancellationToken)
            .ConfigureAwait(false);
        var layers = catalogSources
            .Select((source, index) => new StudioCompositionLayer
            {
                Id = string.Create(CultureInfo.InvariantCulture, $"layer-{index + 1}"),
                SourceId = source.SourceId ?? source.BindingId,
            })
            .ToList();
        var envelope = StudioCompositionBodyEditor.WriteBody(
            NewEnvelope(RequireLifecycleService(httpContext), StudioPackageFamily.Map, schemaVersion: null, map),
            StudioCompositionBody.Empty with { Layers = layers });
        var receipt = await CreateDraftAsync(
                httpContext, principal, new StudioDraftCreation(mapId, envelope), ToolName, cancellationToken)
            .ConfigureAwait(false);
        return receipt.Value;
    }

    // Catalog layers from honua_list_layers are drawn by Studio from their studioSourceId, so they need no locator.
    private static List<McpSourceBindingArgument> CatalogSources(IReadOnlyList<McpSourceBindingArgument?>? bindings)
        => bindings?
            .OfType<McpSourceBindingArgument>()
            .Where(binding => string.IsNullOrWhiteSpace(binding.Url)
                && (binding.SourceId ?? binding.BindingId) is { } sourceId
                && StudioCatalogSourceIdentity.IsCatalogId(sourceId))
            .ToList() ?? [];

    private static List<SourceBindingInput> MapSourceBindings(
        List<McpSourceBindingArgument?>? bindings)
    {
        if (bindings is not { Count: > 0 })
        {
            return [];
        }

        var mapped = new List<SourceBindingInput>(bindings.Count);
        foreach (var binding in bindings)
        {
            mapped.Add(new SourceBindingInput
            {
                // The vendored standard fixture spells the identifier bindingId;
                // the canonical SourceBinding spells it sourceId. Accept both.
                SourceId = binding?.SourceId ?? binding?.BindingId,
                Protocol = binding?.Protocol,
                Url = binding?.Url,
                ServiceId = binding?.ServiceId,
                LayerId = binding?.LayerId,
                Filter = binding?.Filter,
                Metadata = binding?.Metadata
            });
        }

        return mapped;
    }

    private static MapInitialViewInput? MapInitialView(McpInitialViewArgument? initialView)
    {
        if (initialView is null)
        {
            return null;
        }

        return new MapInitialViewInput
        {
            Bbox = initialView.Bbox,
            Crs = NormalizeCrs(initialView.Crs)
        };
    }

    private static string? NormalizeCrs(JsonElement? crs) => crs?.ValueKind switch
    {
        JsonValueKind.String => crs.Value.GetString(),
        JsonValueKind.Number when crs.Value.TryGetInt32(out var code) => "EPSG:" + code.ToString(System.Globalization.CultureInfo.InvariantCulture),
        JsonValueKind.Null or JsonValueKind.Undefined or null => null,

        // Anything else is surfaced verbatim so the shared factory rejects it as
        // an unsupported CRS rather than the adapter silently coercing it.
        _ => crs.Value.GetRawText()
    };
}
