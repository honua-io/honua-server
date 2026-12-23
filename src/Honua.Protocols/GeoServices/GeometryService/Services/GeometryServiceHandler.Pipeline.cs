// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ServiceDefaults;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.GeometryService.Services;

internal sealed partial class GeometryServiceHandler
{
    // A class rather than a struct so request state does not cross async chains as a struct on Native AOT.
    private sealed record GeometryOperationRequest
    {
        public required HttpContext Context { get; init; }
        public required string OperationName { get; init; }
        public required IReadOnlyDictionary<string, StringValues> Values { get; init; }
        public required int MaxGeometriesPerRequest { get; init; }
        public required int MaxGeometryJsonLength { get; init; }
        public required HonuaTelemetryScope Scope { get; init; }
    }

    private sealed record ParsedGeometriesInput(
        string[] Geometries,
        string? GeometryType,
        IResult? Error);

    private sealed record ParsedSingleGeometryInput(
        string? Geometry,
        IResult? Error);

    private sealed record ResolvedSpatialReferenceInput(
        int Srid,
        IResult? Error);

    private sealed record ResolvedOptionalSpatialReferenceInput(
        int? Srid,
        IResult? Error);

    private sealed record GeometryOperationSpec(
        HttpContext Context,
        string OperationName,
        Func<GeometryOperationRequest, CancellationToken, Task<IResult>> Action)
    {
        public Func<Exception, bool>? MatchesClientInputException { get; init; }
        public string? ClientInputErrorMessage { get; init; }
    }

    private async Task<IResult> ExecuteOperationAsync(
        GeometryOperationSpec spec,
        CancellationToken ct)
    {
        var context = spec.Context;
        var operationName = spec.OperationName;
        using var scope = HonuaTelemetryScope.StartFeature(
            operationName, HonuaTelemetry.Protocols.GeometryService, "geometry");

        try
        {
            var (request, error) = await TryReadOperationRequestAsync(spec, scope, ct).ConfigureAwait(false);
            return error ?? await spec.Action(request!, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (spec.MatchesClientInputException?.Invoke(ex) == true)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, operationName, ex.Message);
            scope.RecordException(ex);
            return CreateError(context, 400, spec.ClientInputErrorMessage!);
        }
        catch (ArgumentException ex)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, operationName, ex.Message);
            scope.RecordException(ex);
            return CreateError(context, 400, ClientMessage(ex));
        }
        // Intentionally generic: this is a top-level protocol request handler; any
        // unexpected failure (parsing bugs, provider errors, etc.) must map to a
        // generic 500 rather than crash the host or leak internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            GeometryServiceLog.GeometryOperationFailed(_logger, operationName, ex.Message, ex);
            scope.RecordException(ex);
            return CreateError(context, 500, $"An internal error occurred during the {operationName} operation.");
        }
    }

    private async Task<(GeometryOperationRequest? Request, IResult? Error)> TryReadOperationRequestAsync(
        GeometryOperationSpec spec,
        HonuaTelemetryScope scope,
        CancellationToken ct)
    {
        var context = spec.Context;
        var (values, parseError) = await GeometryServiceRequestParser.TryReadRequestValuesAsync(context.Request, ct);
        var requestLimits = ResolveRequestLimits(context);
        if (values is null)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, spec.OperationName, parseError ?? "No parameters");
            return (null, CreateRequestParameterError(context, parseError));
        }

        var formatError = GeometryServiceRequestParser.ValidateFormat(
            GeometryServiceRequestParser.GetValue(values, "f"));
        if (formatError is not null)
        {
            return (null, CreateError(context, 400, formatError));
        }

        var request = new GeometryOperationRequest
        {
            Context = context,
            OperationName = spec.OperationName,
            Values = values,
            MaxGeometriesPerRequest = requestLimits.MaxGeometriesPerRequest,
            MaxGeometryJsonLength = requestLimits.MaxGeometryJsonLength,
            Scope = scope
        };
        return (request, null);
    }

    private ParsedGeometriesInput ParseGeometriesArray(
        GeometryOperationRequest request,
        string parameterName,
        string? rawValue)
    {
        var (geomStrings, geomType, geomError) = GeometryServiceRequestParser.ParseGeometries(
            rawValue,
            request.MaxGeometriesPerRequest,
            request.MaxGeometryJsonLength);
        if (geomError is not null)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, request.OperationName, geomError);
            var clientMessage = parameterName == "geometries"
                ? geomError
                : geomError.Replace("'geometries'", $"'{parameterName}'", StringComparison.Ordinal);
            return new ParsedGeometriesInput([], null, CreateError(request.Context, 400, clientMessage));
        }

        return new ParsedGeometriesInput(geomStrings, geomType, null);
    }

    private ParsedGeometriesInput ParseRequiredGeometries(
        GeometryOperationRequest request,
        string parameterName,
        string? rawValue)
    {
        var parsed = ParseGeometriesArray(request, parameterName, rawValue);
        if (parsed.Error is not null)
        {
            return parsed;
        }

        if (parsed.Geometries.Length == 0)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, request.OperationName, "No geometries provided");
            return new ParsedGeometriesInput(
                [],
                null,
                CreateError(request.Context, 400, $"Parameter '{parameterName}' must contain at least one geometry."));
        }

        return parsed;
    }

    private ParsedSingleGeometryInput ParseRequiredSingleGeometry(
        GeometryOperationRequest request,
        string parameterName)
    {
        var (geometry, error) = GeometryServiceRequestParser.ParseSingleGeometry(
            GeometryServiceRequestParser.GetValue(request.Values, parameterName),
            parameterName: parameterName,
            maxGeometryJsonLength: request.MaxGeometryJsonLength);
        if (error is not null || string.IsNullOrWhiteSpace(geometry))
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, request.OperationName, error ?? $"Missing {parameterName}");
            return new ParsedSingleGeometryInput(
                null,
                CreateError(request.Context, 400, error ?? $"Parameter '{parameterName}' is required."));
        }

        return new ParsedSingleGeometryInput(geometry, null);
    }

    private async Task<ResolvedSpatialReferenceInput> ResolveRequiredSrAsync(
        GeometryOperationRequest request,
        string parameterName,
        CancellationToken ct)
    {
        var (sr, srError) = await ResolveRequiredSpatialReferenceAsync(request.Values, parameterName, ct);
        if (srError is not null)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, request.OperationName, srError);
            return new ResolvedSpatialReferenceInput(0, CreateError(request.Context, 400, srError));
        }

        return new ResolvedSpatialReferenceInput(sr!.Value, null);
    }

    private async Task<ResolvedOptionalSpatialReferenceInput> ResolveOptionalSrAsync(
        GeometryOperationRequest request,
        string parameterName,
        CancellationToken ct)
    {
        var (sr, srError) = await ResolveOptionalSpatialReferenceAsync(request.Values, parameterName, ct);
        if (srError is not null)
        {
            return new ResolvedOptionalSpatialReferenceInput(null, CreateError(request.Context, 400, srError));
        }

        return new ResolvedOptionalSpatialReferenceInput(sr, null);
    }
}
