// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Geocoding.Features.Geocoding.Abstractions;
using Honua.Geocoding.Features.Geocoding.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Licensing;
using Honua.Ai.Protocols.Mcp.Location;
using Honua.Ai.Protocols.Mcp.Models;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal sealed class GeocodeTool : IMcpTool
{
    public const string ToolName = "honua_geocode_address";
    public const string FailoverEntitlementKey = FeatureCatalog.GeocodingFailoverKey;

    private readonly IGeoprocessingJobService _jobService;
    private readonly ILogger<GeocodeTool> _logger;

    public GeocodeTool(IGeoprocessingJobService jobService, ILogger<GeocodeTool> logger)
    {
        _jobService = jobService;
        _logger = logger;
    }

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Execution;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Geocode address",
        Description = "Forward-geocode a freeform address and return ranked candidate locations with coordinates and match scores.",
        InputSchema = LocationToolSchemas.GeocodeArgumentSchema,
        OutputSchema = McpToolOutputSchemas.GeocodeOutputSchema,
        // Read-only lookup; open-world because resolution can route to external
        // geocoding providers rather than the server's closed catalog.
        Annotations = McpToolAnnotationSets.ReadOnlyOpenWorld("Geocode address")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("GeocodeAddress");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        var principal = McpAuthorizationHelper.EnsurePrincipal(httpContext);
        await _jobService
            .EnsureCallerAuthorizedAsync(principal, OperatorResourceType.Process, OperatorOperation.Execute, cancellationToken)
            .ConfigureAwait(false);

        // No entitlement gate: forward geocoding is a Community capability.
        var argument = McpToolHelpers.ParseArguments(arguments, LocationJsonContext.Default.McpGeocodeArgument);
        var (request, outSrid) = ToDomainRequest(argument);
        var providerName = string.IsNullOrWhiteSpace(argument.Provider) ? null : argument.Provider.Trim();

        // IGeocodeCoordinatorService is scoped (it composes scoped provider
        // registrations), so it is resolved from the request scope instead of
        // being captured by this singleton tool.
        var coordinator = httpContext.RequestServices.GetRequiredService<IGeocodeCoordinatorService>();
        var allowFailover = LicenseGate
            .CheckEntitlement(httpContext.RequestServices, FailoverEntitlementKey)
            .IsActive;
        var result = await coordinator
            .ForwardGeocodeAsync(request, providerName, allowFailover, cancellationToken)
            .ConfigureAwait(false);

        if (!result.IsSuccess)
        {
            // A named provider that is not registered must fail closed. Store-unavailable
            // would look retryable and could hide a silent Nominatim substitution.
            if (result.ErrorMessage?.StartsWith("provider_unavailable:", StringComparison.Ordinal) == true)
            {
                throw new GeoprocessingPreconditionFailedException(result.ErrorMessage);
            }

            throw new GeoprocessingStoreUnavailableException(
                $"Geocoding failed: {result.ErrorMessage ?? "no provider produced a result."}");
        }

        var projection = new GeocodeOutputProjection(httpContext.RequestServices, outSrid);
        var output = new McpGeocodeOutput
        {
            Provider = result.ProviderName,
            Candidates = await ProjectCandidatesAsync(projection, result.Data, cancellationToken).ConfigureAwait(false)
        };

        return McpToolHelpers.SuccessUntrustedResult(output, LocationJsonContext.Default.McpGeocodeOutput);
    }

    private static async Task<List<McpGeocodeCandidate>> ProjectCandidatesAsync(
        GeocodeOutputProjection projection,
        IReadOnlyList<GeocodeCandidate> found,
        CancellationToken cancellationToken)
    {
        var candidates = new List<McpGeocodeCandidate>(found.Count);
        foreach (var candidate in found)
        {
            var (x, y) = await projection
                .ToOutputSridAsync((candidate.X, candidate.Y), cancellationToken)
                .ConfigureAwait(false);
            candidates.Add(new McpGeocodeCandidate
            {
                Address = candidate.Address,
                X = x,
                Y = y,
                Score = candidate.Score,
                Srid = projection.OutSrid,
                MatchLevel = candidate.MatchLevel,
                AddressType = candidate.AddressType
            });
        }

        return candidates;
    }

    private static (ForwardGeocodeRequest Request, int OutSrid) ToDomainRequest(McpGeocodeArgument argument)
    {
        if (string.IsNullOrWhiteSpace(argument.Address))
        {
            throw new GeoprocessingValidationException("'address' is required and must be non-empty.");
        }

        var maxResults = argument.MaxResults ?? LocationToolSchemas.DefaultGeocodeResults;
        if (maxResults is < LocationToolSchemas.MinGeocodeResults or > LocationToolSchemas.MaxGeocodeResults)
        {
            throw new GeoprocessingValidationException(
                $"'maxResults' must be between {LocationToolSchemas.MinGeocodeResults} and {LocationToolSchemas.MaxGeocodeResults}.");
        }

        var outSrid = argument.OutSrid ?? 4326;
        if (outSrid <= 0)
        {
            throw new GeoprocessingValidationException("'outSrid' must be a positive SRID/WKID.");
        }

        if (!GeocodeCountryCodes.TryParse(argument.CountryCodes, out _))
        {
            throw new GeoprocessingValidationException(GeocodeCountryCodes.InvalidMessage);
        }

        var request = new ForwardGeocodeRequest(
            Query: argument.Address.Trim(),
            MaxResults: maxResults,
            SpatialReferenceWkid: GeocodeOutputProjection.ProviderSrid,
            CountryCodes: string.IsNullOrWhiteSpace(argument.CountryCodes) ? null : argument.CountryCodes.Trim());
        return (request, outSrid);
    }
}
