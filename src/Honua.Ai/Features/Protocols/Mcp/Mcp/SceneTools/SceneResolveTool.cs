// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Licensing;

namespace Honua.Ai.Protocols.Mcp.SceneTools;

internal sealed class SceneResolveTool : IMcpTool
{
    public const string ToolName = "honua_scene_resolve";

    private const string ThreeDTilesCapabilityKey = "serve.3d-tiles-scene";

    private readonly IGeoprocessingJobService _jobService;
    private readonly ILogger<SceneResolveTool> _logger;

    public SceneResolveTool(IGeoprocessingJobService jobService, ILogger<SceneResolveTool> logger)
    {
        _jobService = jobService;
        _logger = logger;
    }

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Results;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Resolve 3D scene endpoints",
        Description = "Resolve a 3D scene to its runtime render endpoints and credential-free access-session POST affordance when protected. Never emits credentials or access tokens.",
        InputSchema = SceneToolSchemas.SceneResolveArgumentSchema,
        OutputSchema = SceneToolSchemas.SceneResolveOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Resolve 3D scene endpoints")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("SceneResolve");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        await _jobService
            .EnsureCallerAuthorizedAsync(principal, OperatorResourceType.Process, OperatorOperation.Read, cancellationToken)
            .ConfigureAwait(false);

        var arg = McpToolHelpers.ParseArguments(arguments, SceneToolJsonContext.Default.McpSceneResolveArgument);
        if (string.IsNullOrWhiteSpace(arg.SceneId))
        {
            throw new GeoprocessingValidationException("'sceneId' is required.");
        }

        var preferred = ParsePreferredFormats(arg.PreferredFormats);

        var catalogReader = httpContext.RequestServices.GetRequiredService<ISceneCatalogReader>();
        var entry = await catalogReader.FindActiveAsync(arg.SceneId.Trim(), cancellationToken).ConfigureAwait(false);
        if (entry is null)
        {
            throw new GeoprocessingNotFoundException($"Scene '{arg.SceneId}' was not found.");
        }

        SceneToolProjection.EnsureReadable(httpContext, entry);

        var baseUrl = SceneToolProjection.ResolveBaseUrl(httpContext);
        var resolution = catalogReader.ResolveEndpoints(entry, baseUrl);
        var (projectedResolution, permittedEndpoints) = await ApplyDeliveryPolicyAsync(
            httpContext.RequestServices,
            entry.Id,
            resolution,
            cancellationToken).ConfigureAwait(false);
        var endpoints = OrderEndpoints(permittedEndpoints, preferred);
        var output = SceneToolProjection.ToResolveOutput(projectedResolution, endpoints);

        return McpToolHelpers.SuccessResult(output, SceneToolJsonContext.Default.McpSceneResolveOutput);
    }

    private static async Task<(SceneCatalogResolution Resolution, IReadOnlyList<SceneCatalogEndpoint> Endpoints)>
        ApplyDeliveryPolicyAsync(
            IServiceProvider services,
            string sceneId,
            SceneCatalogResolution resolution,
            CancellationToken cancellationToken)
    {
        var registration = services.GetService<ISceneRegistrationService>();
        var record = registration is null
            ? null
            : await registration.GetBySceneIdAsync(sceneId, cancellationToken).ConfigureAwait(false);
        var permitted = await FilterPermittedEndpointsAsync(
            services,
            record?.EditionGate,
            resolution.Endpoints).ConfigureAwait(false);
        var hasThreeDTiles = permitted.Any(static endpoint =>
            string.Equals(
                endpoint.EndpointFormat,
                SceneServingProjection.ThreeDTilesWireFormat,
                StringComparison.Ordinal));
        return (hasThreeDTiles ? resolution : resolution with { TilesetUrl = null }, permitted);
    }

    private static Task<IReadOnlyList<SceneCatalogEndpoint>> FilterPermittedEndpointsAsync(
        IServiceProvider services,
        string? editionGate,
        IReadOnlyList<SceneCatalogEndpoint> endpoints)
    {
        if (!IsEditionGateSatisfied(services, editionGate))
        {
            return Task.FromResult<IReadOnlyList<SceneCatalogEndpoint>>([]);
        }

        var configuration = services.GetService<IConfiguration>();
        var sceneServingEnabled = configuration is null
            || CapabilityFlagOptions.IsExperimentalEnabled(configuration, ThreeDTilesCapabilityKey);
        return Task.FromResult(sceneServingEnabled ? endpoints : ExcludeSceneEndpointsBackedFormats(endpoints));
    }

    private static SceneCatalogEndpoint[] ExcludeSceneEndpointsBackedFormats(
        IReadOnlyList<SceneCatalogEndpoint> endpoints)
        => endpoints
            .Where(static endpoint => !IsSceneEndpointsBackedFormat(endpoint.EndpointFormat))
            .ToArray();

    private static bool IsSceneEndpointsBackedFormat(string endpointFormat)
        => string.Equals(endpointFormat, SceneServingProjection.ThreeDTilesWireFormat, StringComparison.Ordinal)
            || string.Equals(endpointFormat, SceneServingProjection.CopcWireFormat, StringComparison.Ordinal);

    private static bool IsEditionGateSatisfied(IServiceProvider services, string? editionGate)
    {
        if (string.IsNullOrWhiteSpace(editionGate))
        {
            return true;
        }

        var normalized = editionGate.Trim().ToLowerInvariant();
        if (string.Equals(normalized, "community", StringComparison.Ordinal))
        {
            return true;
        }

        HonuaEdition? requiredEdition = normalized switch
        {
            "pro" => HonuaEdition.Pro,
            "enterprise" => HonuaEdition.Enterprise,
            _ => null,
        };
        return requiredEdition is { } edition
            ? LicenseGate.HasActiveEdition(services, edition)
            : LicenseGate.CheckEntitlement(services, normalized).IsActive;
    }

    private static string[] ParsePreferredFormats(string[]? rawFormats)
    {
        if (rawFormats is null || rawFormats.Length == 0)
        {
            return [];
        }

        var normalized = new string[rawFormats.Length];
        for (var i = 0; i < rawFormats.Length; i++)
        {
            if (!SceneServingProjection.TryParseServingFormat(rawFormats[i], out var parsed))
            {
                throw new GeoprocessingValidationException($"Unknown preferredFormat '{rawFormats[i]}'.");
            }
            normalized[i] = SceneServingProjection.ToWireValue(parsed);
        }

        return normalized;
    }

    private static IReadOnlyList<SceneCatalogEndpoint> OrderEndpoints(
        IReadOnlyList<SceneCatalogEndpoint> endpoints,
        string[] preferredFormats)
    {
        if (preferredFormats.Length == 0 || endpoints.Count <= 1)
        {
            return endpoints;
        }

        return endpoints
            .OrderBy(endpoint =>
            {
                var idx = Array.FindIndex(
                    preferredFormats,
                    preferred => string.Equals(preferred, endpoint.EndpointFormat, StringComparison.OrdinalIgnoreCase));
                return idx < 0 ? int.MaxValue : idx;
            })
            .ToArray();
    }
}
