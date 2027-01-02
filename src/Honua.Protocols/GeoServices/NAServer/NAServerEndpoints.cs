// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.GPServer;
using Honua.Routing.Features.Routing.Providers;
using Honua.Protocols.GeoServices.NAServer.Models;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Microsoft.Extensions.Options;

namespace Honua.Protocols.GeoServices.NAServer;

internal static class NAServerEndpoints
{
    private const string RouteBase = "/rest/services/{serviceId}/NAServer";
    private const string JsonContentType = "application/json";

    // Indented serializer options for f=pjson. Copies the source-generated context's
    // resolver so the AOT-safe metadata is reused, layering WriteIndented on top.
    private static readonly JsonSerializerOptions PrettyJsonOptions = new(NAServerJsonContext.Default.Options)
    {
        WriteIndented = true,
    };

    public static IEndpointRouteBuilder MapNAServerEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        GPServerEndpoints.MapNAServerAsyncRoutingEndpoints(endpoints);

        // ANONYMOUS by design: NAServer Route/ServiceArea solves are
        // stateless geospatial computations over a fixed routing capability — not a
        // metadata-published, per-tenant feature service — so there is no published
        // service to RBAC-gate. This mirrors the GeometryService buffer/simplify/project
        // compute endpoints, which are AllowAnonymous for the same reason. Marked
        // AllowAnonymous so the audit guard records the intentional decision.
        endpoints.MapGet($"{RouteBase}/Route/solve",
                static (HttpContext context, IRoutingProvider routing, IOptions<RoutingConfiguration> options, CancellationToken ct)
                    => HandleRouteSolve(context, routing, options.Value, ct))
            .WithDisplayName("NAServer Route Solve (GET)")
            .WithName("NAServerRouteSolveGet")
            .WithSummary("Solve a NAServer route from query parameters")
            .WithDescription("Solves a multi-stop route from query-string parameters through the shared routing pipeline and returns an Esri route feature set.")
            .WithTags("NAServer")
            .Produces<NAServerRouteSolveResponse>(StatusCodes.Status200OK, JsonContentType)
            .AllowAnonymous();

        endpoints.MapPost($"{RouteBase}/Route/solve",
                static (HttpContext context, IRoutingProvider routing, IOptions<RoutingConfiguration> options, CancellationToken ct)
                    => HandleRouteSolve(context, routing, options.Value, ct))
            .WithDisplayName("NAServer Route Solve")
            .WithName("NAServerRouteSolve")
            .WithSummary("Solve a NAServer route")
            .WithDescription("Solves a multi-stop route through the shared routing pipeline and returns an Esri route feature set.")
            .WithTags("NAServer")
            .Produces<NAServerRouteSolveResponse>(StatusCodes.Status200OK, JsonContentType)
            .AllowAnonymous();

        endpoints.MapGet($"{RouteBase}/ServiceArea/solveServiceArea",
                static (HttpContext context, IRoutingProvider routing, IOptions<RoutingConfiguration> options, CancellationToken ct)
                    => HandleServiceArea(context, routing, options.Value, ct))
            .WithDisplayName("NAServer Service Area Solve (GET)")
            .WithName("NAServerServiceAreaSolveGet")
            .WithSummary("Solve a NAServer service area from query parameters")
            .WithDescription("Solves service-area (isochrone) polygons from query-string parameters through the shared routing pipeline and returns an Esri saPolygons feature set.")
            .WithTags("NAServer")
            .Produces<NAServerServiceAreaResponse>(StatusCodes.Status200OK, JsonContentType)
            .AllowAnonymous();

        endpoints.MapPost($"{RouteBase}/ServiceArea/solveServiceArea",
                static (HttpContext context, IRoutingProvider routing, IOptions<RoutingConfiguration> options, CancellationToken ct)
                    => HandleServiceArea(context, routing, options.Value, ct))
            .WithDisplayName("NAServer Service Area Solve")
            .WithName("NAServerServiceAreaSolve")
            .WithSummary("Solve a NAServer service area")
            .WithDescription("Solves service-area (isochrone) polygons through the shared routing pipeline and returns an Esri saPolygons feature set.")
            .WithTags("NAServer")
            .Produces<NAServerServiceAreaResponse>(StatusCodes.Status200OK, JsonContentType)
            .AllowAnonymous();

        // ANONYMOUS by design (same rationale as Route/ServiceArea): a stateless
        // closest-facility computation over the shared routing provider.
        endpoints.MapPost($"{RouteBase}/ClosestFacility/solveClosestFacility",
                static (HttpContext context, IRoutingProvider routing, IOptions<RoutingConfiguration> options, CancellationToken ct)
                    => HandleClosestFacility(context, routing, options.Value, ct))
            .WithDisplayName("NAServer Closest Facility Solve")
            .WithName("NAServerClosestFacilitySolve")
            .WithSummary("Solve a NAServer closest facility")
            .WithDescription("Ranks facilities by network impedance per incident over the shared routing pipeline and returns ranked Esri routes.")
            .WithTags("NAServer")
            .Produces<NAServerClosestFacilityResponse>(StatusCodes.Status200OK, JsonContentType)
            .AllowAnonymous();

        endpoints.MapPost($"{RouteBase}/ODCostMatrix/solveODCostMatrix",
                static (HttpContext context, IRoutingProvider routing, IOptions<RoutingConfiguration> options, CancellationToken ct)
                    => HandleOdCostMatrix(context, routing, options.Value, ct))
            .WithDisplayName("NAServer OD Cost Matrix Solve")
            .WithName("NAServerOdCostMatrixSolve")
            .WithSummary("Solve a NAServer OD cost matrix")
            .WithDescription("Computes an origins×destinations impedance matrix over the shared routing pipeline. Supports cost-only and straight-line odLines; true-shape network lines return a precise 400.")
            .WithTags("NAServer")
            .Produces<NAServerOdCostMatrixResponse>(StatusCodes.Status200OK, JsonContentType)
            .AllowAnonymous();

        endpoints.MapPost($"{RouteBase}/LocationAllocation/solveLocationAllocation",
                static (HttpContext context, IRoutingProvider routing, IOptions<RoutingConfiguration> options, CancellationToken ct)
                    => HandleLocationAllocation(context, routing, options.Value, ct))
            .WithDisplayName("NAServer Location Allocation Solve")
            .WithName("NAServerLocationAllocationSolve")
            .WithSummary("Solve a NAServer location-allocation problem")
            .WithDescription("Chooses facilities to minimize impedance, maximize coverage, or greedily minimize facilities within a cutoff over the shared routing pipeline. Objectives requiring capacity, competitor, or impedance-transformation inputs return a precise 400.")
            .WithTags("NAServer")
            .Produces<NAServerLocationAllocationResponse>(StatusCodes.Status200OK, JsonContentType)
            .AllowAnonymous();

        // Anonymous stateless computation, matching Route/solve and the GPServer alias.
        // Both URLs use one adapter, so format, option and provider gates are identical.
        endpoints.MapMethods($"{RouteBase}/FindRoutes/execute", ["GET", "POST"],
                static (HttpContext context, CancellationToken ct) => FindRoutesWebTool.ExecuteAsync(context, ct))
            .WithDisplayName("NAServer FindRoutes Execute")
            .WithName("NAServerFindRoutesExecute")
            .WithSummary("Execute the ordered-stop, minutes-only FindRoutes tool")
            .WithTags("NAServer")
            .Produces(StatusCodes.Status200OK, contentType: JsonContentType)
            .AllowAnonymous();

        endpoints.MapMethods($"{RouteBase}/GenerateServiceAreas/execute", ["GET", "POST"],
                static (HttpContext context, CancellationToken ct) => GenerateServiceAreasWebTool.ExecuteAsync(context, ct))
            .WithDisplayName("NAServer Generate Service Areas Execute")
            .WithName("NAServerGenerateServiceAreasExecute")
            .WithSummary("Execute the synchronous, minutes-only service-area tool")
            .WithTags("NAServer")
            .Produces(StatusCodes.Status200OK, contentType: JsonContentType)
            .AllowAnonymous();

        // Metadata resources: the service resource and the per-solver analysis
        // layer resources desktop GSR clients read before they will bind a
        // stand-alone routing service. They describe the same provider the solves run
        // on and carry no per-tenant data, so they are anonymous for the same reason.
        endpoints.MapMethods(RouteBase, ["GET", "POST"],
                static (HttpContext context, IRoutingProvider routing, CancellationToken ct)
                    => HandleServiceResource(context, routing, ct))
            .WithDisplayName("NAServer Service Resource")
            .WithName("NAServerServiceResource")
            .WithSummary("Describe the NAServer service")
            .WithDescription("Lists the analysis layers (Route, ServiceArea, ClosestFacility, ODCostMatrix, LocationAllocation) the configured routing provider supports, in the Esri network service resource shape.")
            .WithTags("NAServer")
            .Produces(StatusCodes.Status200OK, contentType: JsonContentType)
            .AllowAnonymous();

        endpoints.MapMethods($"{RouteBase}/{{layerName}}", ["GET", "POST"],
                static (HttpContext context, IRoutingProvider routing, INetworkDatasetResolver datasets, IOptions<RoutingConfiguration> options, CancellationToken ct)
                    => HandleLayerResource(context, routing, datasets, options.Value, ct))
            .WithDisplayName("NAServer Analysis Layer Resource")
            .WithName("NAServerLayerResource")
            .WithSummary("Describe an NAServer analysis layer")
            .WithDescription("Returns the Esri network analysis layer resource for a supported solver: impedance, travel modes, network dataset attributes, input classes and service limits.")
            .WithTags("NAServer")
            .Produces(StatusCodes.Status200OK, contentType: JsonContentType)
            .Produces(StatusCodes.Status404NotFound, contentType: JsonContentType)
            .AllowAnonymous();

        return endpoints;
    }

    private static async Task<IResult> HandleServiceResource(
        HttpContext context,
        IRoutingProvider routing,
        CancellationToken ct)
    {
        EnrichActivity("ServiceResource");
        var (parsed, readError) = await GPServerParameterTranslation.TryReadJsonParametersAsync(context, ct).ConfigureAwait(false);
        if (readError is not null) return readError;
        var parameters = parsed!;

        var publicName = GeoServicesServicePath.FromRequest(context)?.PublicName
            ?? context.Request.RouteValues["serviceId"]?.ToString() ?? string.Empty;
        var capabilities = await routing.GetCapabilitiesAsync(ct).ConfigureAwait(false);
        var document = NAServerMetadata.BuildServiceResource(publicName, capabilities);
        return Results.Text(
            NAServerMetadata.Serialize(document, IsPrettyJson(context, parameters)),
            JsonContentType);
    }

    private static async Task<IResult> HandleLayerResource(
        HttpContext context,
        IRoutingProvider routing,
        INetworkDatasetResolver datasets,
        RoutingConfiguration configuration,
        CancellationToken ct)
    {
        EnrichActivity("LayerResource");
        var (parsed, readError) = await GPServerParameterTranslation.TryReadJsonParametersAsync(context, ct).ConfigureAwait(false);
        if (readError is not null) return readError;
        var parameters = parsed!;

        var layerName = context.Request.RouteValues["layerName"]?.ToString() ?? string.Empty;

        // Ready-to-use routing tools are addressed against the NAServer URL, not the
        // utility GPServer: GSR clients that compose FindRoutes themselves request
        // "{naServerUrl}/FindRoutes" and refuse
        // the stand-alone binding when it 404s, with "Portal ... is not configured with
        // the 'Route' web tool". Publishing the task on the GPServer alone was not
        // enough - measured, the client never asks there for it. Same document
        // either way, so the two spellings cannot disagree.
        if (NAServerMetadata.IsRoutingWebTool(layerName))
        {
            return await HandleRoutingWebToolResourceAsync(
                new RoutingWebToolRequest(context, routing, parameters), ct).ConfigureAwait(false);
        }

        var capabilities = await routing.GetCapabilitiesAsync(ct).ConfigureAwait(false);
        var dataset = await ResolveDatasetAsync(datasets, configuration, ct).ConfigureAwait(false);
        var document = NAServerMetadata.BuildLayerResource(layerName, capabilities, dataset, configuration);
        if (document is null)
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateNotFound(
                    context,
                    NAServerMetadata.IsKnownLayer(layerName)
                        ? $"The configured routing provider does not support the '{layerName}' analysis layer."
                        : $"NAServer layer '{layerName}' was not found."),
                "NAServer layer not found");
        }

        return Results.Text(
            NAServerMetadata.Serialize(document, IsPrettyJson(context, parameters)),
            JsonContentType);
    }

    private sealed record RoutingWebToolRequest(
        HttpContext Context,
        IRoutingProvider Routing,
        IReadOnlyDictionary<string, string> Parameters);

    private static async Task<IResult> HandleRoutingWebToolResourceAsync(
        RoutingWebToolRequest request,
        CancellationToken ct)
    {
        var layerName = request.Context.Request.RouteValues["layerName"]?.ToString() ?? string.Empty;
        if (RoutingAsyncWebTools.IsTask(layerName))
        {
            return await HandleAsyncRoutingToolInfoAsync(request.Context, layerName, ct).ConfigureAwait(false);
        }

        var capabilities = await request.Routing.GetCapabilitiesAsync(ct).ConfigureAwait(false);
        if (!IsRoutingWebToolSupported(layerName, capabilities))
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateNotFound(
                    request.Context,
                    $"The configured routing provider does not support the '{layerName}' routing web tool."),
                "NAServer routing web tool unsupported by provider");
        }

        return Results.Text(
            NAServerMetadata.Serialize(
                NAServerMetadata.BuildUtilityTaskInfo(layerName),
                IsPrettyJson(request.Context, request.Parameters)),
            JsonContentType);
    }

    private static async Task<IResult> HandleAsyncRoutingToolInfoAsync(
        HttpContext context,
        string layerName,
        CancellationToken ct)
    {
        context.Request.RouteValues["taskName"] = layerName;
        var previousProtocol = GPServerEndpoints.SetRequiredProtocol(context, "NAServer");
        try
        {
            return await GPServerEndpoints.HandleTaskInfo(context, ct).ConfigureAwait(false);
        }
        finally
        {
            GPServerEndpoints.SetRequiredProtocol(context, previousProtocol);
        }
    }

    private static bool IsRoutingWebToolSupported(string layerName, RoutingProviderCapabilities capabilities)
        => layerName.Equals(NAServerMetadata.FindRoutesTask, StringComparison.OrdinalIgnoreCase)
            ? capabilities.SupportsRoute
            : layerName.Equals(NAServerMetadata.GenerateServiceAreasTask, StringComparison.OrdinalIgnoreCase)
                ? capabilities.SupportsServiceArea
                : capabilities.SupportsRoute || capabilities.SupportsServiceArea;

    internal static async Task<NetworkDataset> ResolveDatasetAsync(
        INetworkDatasetResolver datasets,
        RoutingConfiguration configuration,
        CancellationToken ct)
    {
        var datasetId = string.IsNullOrWhiteSpace(configuration.NetworkDatasetId)
            ? NetworkDataset.DefaultId
            : configuration.NetworkDatasetId;
        NetworkDataset? dataset = null;
        try
        {
            dataset = await datasets.ResolveAsync(datasetId, ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A registry that cannot be read (no Postgres, no table yet) must not take
            // the metadata down with it; the default topology description still holds.
            Activity.Current?.SetTag("honua.routing.dataset_resolution_failed", exception.GetType().Name);
        }

        return dataset ?? NetworkDataset.Default;
    }

    private static async Task<IResult> HandleRouteSolve(
        HttpContext context,
        IRoutingProvider routing,
        RoutingConfiguration configuration,
        CancellationToken ct)
    {
        ct = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        EnrichActivity("RouteSolve");

        var (parsed, readError) = await GPServerParameterTranslation.TryReadJsonParametersAsync(context, ct).ConfigureAwait(false);
        if (readError is not null) return readError;
        var parameters = parsed!;

        // Capability gate: read from the SAME provider instance we solve with so the
        // guard reflects the engine that would run. If route solves are not advertised,
        // emit the standard GSR 400 error rather than attempting the solve.
        var capabilities = await routing.GetCapabilitiesAsync(ct).ConfigureAwait(false);
        if (!capabilities.SupportsRoute)
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(
                    context,
                    "Route solves are not supported by the configured routing provider."),
                "NAServer route solves unsupported by provider");
        }

        try
        {
            var caps = NAServerInputCaps.FromConfiguration(
                configuration,
                context.RequestServices.GetService<IOptions<LimitsOptions>>()?.Value);
            var request = NAServerParameterTranslation.BuildRouteSolveRequest(parameters, caps);
            var output = new NAServerRouteOutput
            {
                OutSrid = request.OutSrid,
                IncludeRoutes = ReadBool(parameters, "returnRoutes", defaultValue: true),
                IncludeDirections = ReadBool(parameters, "returnDirections", defaultValue: false),
                DirectionsLengthUnit = NAServerParameterTranslation.ParseDirectionsLengthUnits(parameters),
            };

            request = request with
            {
                TravelMode = AdvertisedTravelMode.Resolve(request.TravelMode, capabilities)
            };
            var capabilityError = ValidateProviderCapabilities(
                context, capabilities, request.Barriers, request.TravelMode);
            if (capabilityError is not null)
            {
                return capabilityError;
            }

            var result = await routing.SolveRouteAsync(request, ct);
            var response = NAServerResultMapping.MapRoute(result, output);

            return WriteResponse(
                context,
                parameters,
                response,
                NAServerJsonContext.Default.NAServerRouteSolveResponse);
        }
        catch (NAServerParameterTranslation.NAServerParameterException)
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(context, "Invalid NAServer route parameters."),
                "Invalid NAServer route parameters");
        }
        catch (Exception ex) when (TryMapRoutingSolveGuard(context, ex, "route", out var guard))
        {
            return guard!;
        }
        catch (Exception ex) when (IsRoutingInvalidSpatialReferenceException(ex))
        {
            return CreateInvalidSpatialReferenceResult(context, "route");
        }
    }

    private static async Task<IResult> HandleServiceArea(
        HttpContext context,
        IRoutingProvider routing,
        RoutingConfiguration configuration,
        CancellationToken ct)
    {
        ct = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        EnrichActivity("ServiceAreaSolve");

        var (parsed, readError) = await GPServerParameterTranslation.TryReadJsonParametersAsync(context, ct).ConfigureAwait(false);
        if (readError is not null) return readError;
        var parameters = parsed!;

        // Capability gate: read from the SAME provider instance we solve with. If
        // service-area solves are not advertised, emit the standard GSR 400 error.
        var capabilities = await routing.GetCapabilitiesAsync(ct).ConfigureAwait(false);
        if (!capabilities.SupportsServiceArea)
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(
                    context,
                    "Service-area solves are not supported by the configured routing provider."),
                "NAServer service-area solves unsupported by provider");
        }

        try
        {
            var caps = NAServerInputCaps.FromConfiguration(
                configuration,
                context.RequestServices.GetService<IOptions<LimitsOptions>>()?.Value);
            var request = NAServerParameterTranslation.BuildServiceAreaSolveRequest(parameters, caps);

            // Validate the requested travel direction against the provider's advertised
            // directions. The direction was parsed by BuildServiceAreaSolveRequest above,
            // so this gates the same value the provider would solve with.
            if (!capabilities.SupportedTravelDirections.Contains(request.TravelDirection))
            {
                return SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreateBadRequest(
                        context,
                        $"travelDirection '{request.TravelDirection}' is not supported by the configured routing provider."),
                    "NAServer travelDirection unsupported by provider");
            }

            request = request with
            {
                TravelMode = AdvertisedTravelMode.Resolve(request.TravelMode, capabilities)
            };
            var capabilityError = ValidateProviderCapabilities(
                context, capabilities, request.Barriers, request.TravelMode);
            if (capabilityError is not null)
            {
                return capabilityError;
            }

            var result = await routing.SolveServiceAreaAsync(request, ct);
            var response = NAServerResultMapping.MapServiceArea(result, request.OutSrid);

            return WriteResponse(
                context,
                parameters,
                response,
                NAServerJsonContext.Default.NAServerServiceAreaResponse);
        }
        catch (NAServerParameterTranslation.NAServerParameterException)
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(context, "Invalid NAServer service-area parameters."),
                "Invalid NAServer service-area parameters");
        }
        catch (Exception ex) when (TryMapRoutingSolveGuard(context, ex, "service-area", out var guard))
        {
            return guard!;
        }
        catch (Exception ex) when (IsRoutingInvalidSpatialReferenceException(ex))
        {
            return CreateInvalidSpatialReferenceResult(context, "service-area");
        }
    }

    private static IResult? ValidateProviderCapabilities(
        HttpContext context,
        RoutingProviderCapabilities capabilities,
        IReadOnlyList<RouteBarrier> barriers,
        string? travelMode)
    {
        var error = RoutingRequestValidation.ValidateCapabilities(capabilities, barriers, travelMode);
        return error is null
            ? null
            : SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(context, error),
                "NAServer input unsupported by provider");
    }

    private static IResult WriteResponse<T>(
        HttpContext context,
        IReadOnlyDictionary<string, string> parameters,
        T response,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        if (IsPrettyJson(context, parameters))
        {
            var prettyTypeInfo = PrettyJsonOptions.GetTypeInfo<T>();
            return Results.Json(response, prettyTypeInfo, contentType: JsonContentType);
        }

        return Results.Json(response, typeInfo, contentType: JsonContentType);
    }

    private static bool IsPrettyJson(HttpContext context, IReadOnlyDictionary<string, string> parameters)
    {
        string? format = null;
        if (parameters.TryGetValue("f", out var parameterFormat))
        {
            format = parameterFormat;
        }
        else if (context.Request.Query.TryGetValue("f", out var queryFormat))
        {
            format = queryFormat.ToString();
        }

        return format is not null && format.Trim().Equals("pjson", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<IResult> HandleClosestFacility(
        HttpContext context,
        IRoutingProvider routing,
        RoutingConfiguration configuration,
        CancellationToken ct)
    {
        ct = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        EnrichActivity("ClosestFacilitySolve");

        var (parsed, readError) = await GPServerParameterTranslation.TryReadJsonParametersAsync(context, ct).ConfigureAwait(false);
        if (readError is not null) return readError;
        var parameters = parsed!;

        var capabilities = await routing.GetCapabilitiesAsync(ct).ConfigureAwait(false);
        if (!capabilities.SupportsClosestFacility)
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(
                    context,
                    "Closest-facility solves are not supported by the configured routing provider."),
                "NAServer closest-facility solves unsupported by provider");
        }

        try
        {
            var caps = NAServerInputCaps.FromConfiguration(
                configuration,
                context.RequestServices.GetService<IOptions<LimitsOptions>>()?.Value);
            var request = NAServerParameterTranslation.BuildClosestFacilitySolveRequest(parameters, caps);
            var output = new NAServerRouteOutput
            {
                OutSrid = request.OutSrid,
                IncludeDirections = ReadBool(parameters, "returnDirections", defaultValue: false),
                DirectionsLengthUnit = NAServerParameterTranslation.ParseDirectionsLengthUnits(parameters),
            };

            request = request with
            {
                TravelMode = AdvertisedTravelMode.Resolve(request.TravelMode, capabilities)
            };
            var capabilityError = ValidateProviderCapabilities(
                context, capabilities, request.Barriers, request.TravelMode);
            if (capabilityError is not null)
            {
                return capabilityError;
            }

            var result = await routing.SolveClosestFacilityAsync(request, ct);
            var response = NAServerResultMapping.MapClosestFacility(result, output);

            return WriteResponse(
                context,
                parameters,
                response,
                NAServerJsonContext.Default.NAServerClosestFacilityResponse);
        }
        catch (NAServerParameterTranslation.NAServerParameterException ex)
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(context, "Invalid NAServer closest-facility parameters.", [ex.Message]),
                "Invalid NAServer closest-facility parameters");
        }
        catch (Exception ex) when (TryMapRoutingSolveGuard(context, ex, "closest-facility", out var guard))
        {
            return guard!;
        }
        catch (Exception ex) when (IsRoutingInvalidSpatialReferenceException(ex))
        {
            return CreateInvalidSpatialReferenceResult(context, "closest-facility");
        }
    }

    private static async Task<IResult> HandleOdCostMatrix(
        HttpContext context,
        IRoutingProvider routing,
        RoutingConfiguration configuration,
        CancellationToken ct)
    {
        ct = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        EnrichActivity("OdCostMatrixSolve");

        var (parsed, readError) = await GPServerParameterTranslation.TryReadJsonParametersAsync(context, ct).ConfigureAwait(false);
        if (readError is not null) return readError;
        var parameters = parsed!;

        var capabilities = await routing.GetCapabilitiesAsync(ct).ConfigureAwait(false);
        if (!capabilities.SupportsOdCostMatrix)
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(
                    context,
                    "OD cost matrix solves are not supported by the configured routing provider."),
                "NAServer OD cost matrix solves unsupported by provider");
        }

        try
        {
            var caps = NAServerInputCaps.FromConfiguration(
                configuration,
                context.RequestServices.GetService<IOptions<LimitsOptions>>()?.Value);
            var request = NAServerParameterTranslation.BuildOdCostMatrixSolveRequest(parameters, caps);
            Activity.Current?.SetTag("honua.routing.od_output_type", request.OutputType.ToString());

            if (request.OutputType == OdLineOutputType.StraightLines &&
                !capabilities.SupportsOdStraightLines)
            {
                return SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreateBadRequest(
                        context,
                        "Straight-line OD geometry is not supported by the configured routing provider. " +
                        "Use outputType=esriNAODOutputNoLines."),
                    "NAServer OD straight lines unsupported by provider");
            }

            request = request with
            {
                TravelMode = AdvertisedTravelMode.Resolve(request.TravelMode, capabilities)
            };
            var capabilityError = ValidateProviderCapabilities(
                context, capabilities, request.Barriers, request.TravelMode);
            if (capabilityError is not null)
            {
                return capabilityError;
            }

            var result = await routing.SolveOdCostMatrixAsync(request, ct);
            var response = NAServerResultMapping.MapOdCostMatrix(result, request.OutputType, request.OutSrid);

            return WriteResponse(
                context,
                parameters,
                response,
                NAServerJsonContext.Default.NAServerOdCostMatrixResponse);
        }
        catch (NAServerParameterTranslation.NAServerParameterException ex)
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(context, "Invalid NAServer OD cost matrix parameters.", [ex.Message]),
                "Invalid NAServer OD cost matrix parameters");
        }
        catch (Exception ex) when (TryMapRoutingSolveGuard(context, ex, "OD cost matrix", out var guard))
        {
            return guard!;
        }
        catch (Exception ex) when (IsRoutingInvalidSpatialReferenceException(ex))
        {
            return CreateInvalidSpatialReferenceResult(context, "OD cost matrix");
        }
    }

    private static async Task<IResult> HandleLocationAllocation(
        HttpContext context,
        IRoutingProvider routing,
        RoutingConfiguration configuration,
        CancellationToken ct)
    {
        ct = TimeoutTokenHelper.GetTimeoutAwareCancellationToken(context);
        EnrichActivity("LocationAllocationSolve");

        var (parsed, readError) = await GPServerParameterTranslation.TryReadJsonParametersAsync(context, ct).ConfigureAwait(false);
        if (readError is not null) return readError;
        var parameters = parsed!;

        var capabilities = await routing.GetCapabilitiesAsync(ct).ConfigureAwait(false);
        if (!capabilities.SupportsLocationAllocation)
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(
                    context,
                    "Location-allocation solves are not supported by the configured routing provider."),
                "NAServer location-allocation solves unsupported by provider");
        }

        try
        {
            var caps = NAServerInputCaps.FromConfiguration(
                configuration,
                context.RequestServices.GetService<IOptions<LimitsOptions>>()?.Value);
            var request = NAServerParameterTranslation.BuildLocationAllocationSolveRequest(parameters, caps);

            // Gate the requested problem type against the provider's advertised set.
            if (!capabilities.SupportedLocationAllocationProblemTypes.Contains(request.ProblemType))
            {
                return SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreateBadRequest(
                        context,
                        $"location-allocation problem type '{request.ProblemType}' is not supported by the configured routing provider."),
                    "NAServer location-allocation problem type unsupported by provider");
            }

            request = request with
            {
                TravelMode = AdvertisedTravelMode.Resolve(request.TravelMode, capabilities)
            };
            var capabilityError = ValidateProviderCapabilities(
                context, capabilities, request.Barriers, request.TravelMode);
            if (capabilityError is not null)
            {
                return capabilityError;
            }

            var result = await routing.SolveLocationAllocationAsync(request, ct);
            var outputRequest = await NAServerLocationAllocationProjection.ProjectOutputAsync(
                request, context.RequestServices.GetRequiredService<ICoordinateTransformService>(), ct);
            if (outputRequest is null)
            {
                return CreateInvalidSpatialReferenceResult(context, "location-allocation");
            }

            var response = NAServerResultMapping.MapLocationAllocation(result, outputRequest, request.OutSrid);

            return WriteResponse(
                context,
                parameters,
                response,
                NAServerJsonContext.Default.NAServerLocationAllocationResponse);
        }
        catch (NAServerParameterTranslation.NAServerParameterException ex)
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(context, "Invalid NAServer location-allocation parameters.", [ex.Message]),
                "Invalid NAServer location-allocation parameters");
        }
        catch (Exception ex) when (TryMapRoutingSolveGuard(context, ex, "location-allocation", out var guard))
        {
            return guard!;
        }
        catch (Exception ex) when (IsRoutingInvalidSpatialReferenceException(ex))
        {
            return CreateInvalidSpatialReferenceResult(context, "location-allocation");
        }
    }

    internal static IResult? TryMapWebToolException(
        HttpContext context,
        Exception exception,
        string operation)
    {
        if (exception is NAServerParameterTranslation.NAServerParameterException parameter)
        {
            return SetSpanErrorAndReturn(
                StandardErrorHelpers.CreateBadRequest(context, parameter.Message),
                $"Invalid NAServer {operation} parameters");
        }

        if (TryMapRoutingSolveGuard(context, exception, operation, out var guard))
        {
            return guard;
        }

        return IsRoutingInvalidSpatialReferenceException(exception)
            ? CreateInvalidSpatialReferenceResult(context, operation)
            : null;
    }

    private static bool TryMapRoutingSolveGuard(
        HttpContext context,
        Exception exception,
        string operation,
        out IResult? result)
    {
        switch (exception)
        {
            case RoutingSolveBudgetExceededException budget:
                result = SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreateBadRequest(context, budget.Message),
                    $"NAServer {operation} exceeded the configured pair budget");
                return true;
            case RoutingSolveCapacityExceededException capacity:
                result = SetSpanErrorAndReturn(
                    StandardErrorHelpers.CreateServiceUnavailable(
                        context,
                        capacity.Message,
                        RoutingSolveCapacityLimiter.RetryAfterSeconds),
                    $"NAServer {operation} capacity exhausted");
                return true;
            default:
                result = null;
                return false;
        }
    }

    private static bool ReadBool(IReadOnlyDictionary<string, string> parameters, string key, bool defaultValue)
    {
        if (!parameters.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "true" or "1" or "yes" => true,
            "false" or "0" or "no" => false,
            _ => defaultValue,
        };
    }

    private static IResult CreateInvalidSpatialReferenceResult(HttpContext context, string operation)
        => SetSpanErrorAndReturn(
            StandardErrorHelpers.CreateBadRequest(
                context,
                $"Invalid NAServer {operation} spatial reference.",
                ["The requested input or output spatial reference is not supported by the configured routing provider."]),
            $"Invalid NAServer {operation} spatial reference");

    private static bool IsRoutingInvalidSpatialReferenceException(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            var message = current.Message;
            if (ContainsSpatialReferenceSignal(message) && ContainsInvalidSpatialReferenceSignal(message))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsSpatialReferenceSignal(string message)
        => message.Contains("SRID", StringComparison.OrdinalIgnoreCase)
           || message.Contains("spatial reference", StringComparison.OrdinalIgnoreCase)
           || message.Contains("spatial_ref_sys", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsInvalidSpatialReferenceSignal(string message)
        => message.Contains("invalid", StringComparison.OrdinalIgnoreCase)
           || message.Contains("unknown", StringComparison.OrdinalIgnoreCase)
           || message.Contains("not found", StringComparison.OrdinalIgnoreCase)
           || message.Contains("cannot find", StringComparison.OrdinalIgnoreCase)
           || message.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
           || message.Contains("does not exist", StringComparison.OrdinalIgnoreCase);

    private static IResult SetSpanErrorAndReturn(IResult result, string? message = null)
    {
        var activity = Activity.Current;
        if (activity is not null)
        {
            activity.SetStatus(ActivityStatusCode.Error, message);
        }

        return result;
    }

    private static void EnrichActivity(string operation)
    {
        var activity = Activity.Current;
        if (activity is null)
        {
            return;
        }

        activity.SetTag("honua.protocol", "NAServer");
        activity.SetTag("honua.operation", operation);
    }
}
