// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Core.Features.GeometryService.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Geometries;
using Honua.Protocols.GeoServices.GeometryService.Models;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Services;
using Honua.ServiceDefaults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using NetTopologySuite.Geometries;
using NetTopologySuite.Geometries.Prepared;
using NetTopologySuite.IO;
using NetTopologySuite.LinearReferencing;

namespace Honua.Protocols.GeoServices.GeometryService.Services;

internal sealed partial class GeometryServiceHandler(
    IGeometryOperationService operationService,
    IGeometryConverter geometryConverter,
    SpatialReferenceResolver spatialReferenceResolver,
    ILogger<GeometryServiceHandler> logger)
{
    // A class rather than a struct so numeric CRS factors do not cross async chains as structs on Native AOT.
    private sealed record MeasurementSpatialContext(bool IsGeographic, double MetersPerNativeUnit);

    private const int MaxGeometriesPerRequestUpperBound = 1000;
    private const int MaxGeometryJsonLengthUpperBound = 10_000_000;
    private const int MaxRelationPairsPerRequest = 100_000;
    private const double MaxSampledDistancePairs = 10_000_000;
    private const long MaxGeneralizeDistanceChecks = 50_000_000;
    internal const long MaxDistanceComparisons = 200_000_000;
    private const double MeanEarthRadiusMeters = 6_371_000d;

    private const double PreserveShapeSegmentMeters = 10_000d;

    private const string InvalidGeometryInputMessage = "Invalid geometry input.";
    private const string InvalidSpatialReferenceMessage =
        "must be a valid spatial reference WKID, EPSG code, CRS URI, WKT string, or spatial reference object.";

    private readonly IGeometryOperationService _operationService = operationService
        ?? throw new ArgumentNullException(nameof(operationService));
    private readonly IGeometryConverter _geometryConverter = geometryConverter
        ?? throw new ArgumentNullException(nameof(geometryConverter));
    private readonly SpatialReferenceResolver _spatialReferenceResolver = spatialReferenceResolver
        ?? throw new ArgumentNullException(nameof(spatialReferenceResolver));
    private readonly ILogger<GeometryServiceHandler> _logger = logger
        ?? throw new ArgumentNullException(nameof(logger));
    private static readonly Dictionary<string, double> _areaUnitDivisors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["esriSquareInches"] = 0.00064516,
        ["esriSquareMillimeters"] = 0.000001,
        ["esriSquareCentimeters"] = 0.0001,
        ["esriSquareDecimeters"] = 0.01,
        ["esriSquareMeters"] = 1.0,
        ["esriSquareKilometers"] = 1_000_000.0,
        ["esriSquareFeet"] = 0.09290304,
        ["esriSquareYards"] = 0.83612736,
        ["esriSquareMiles"] = 2_589_988.110336,
        ["esriAres"] = 100.0,
        ["esriHectares"] = 10_000.0,
        ["esriAcres"] = 4_046.8564224
    };

    private sealed record BufferSpatialInputs
    {
        public required ParsedGeometriesInput Geometries { get; init; }
        public required int InSrid { get; init; }
        public required int? OutSrid { get; init; }
        public required int? BufferSrid { get; init; }
        public double[] Distances { get; init; } = [];
    }

    private sealed record ProjectSpatialInputs(
        string[] Geometries,
        int InputSrid,
        int OutputSrid);

    public Task<IResult> HandleBufferAsync(HttpContext context, CancellationToken ct)
        => ExecuteOperationAsync(new GeometryOperationSpec(context, "buffer", ExecuteBufferRequestAsync), ct);

    private async Task<IResult> ExecuteBufferRequestAsync(GeometryOperationRequest request, CancellationToken ct)
    {
        var geomInput = ParseRequiredGeometries(request, "geometries", GeometryServiceRequestParser.GetValue(request.Values, "geometries"));
        if (geomInput.Error is not null)
        {
            return geomInput.Error;
        }

        var (spatialInputs, srError) = await ResolveBufferSpatialInputsAsync(request, geomInput, ct).ConfigureAwait(false);
        if (srError is not null)
        {
            return srError;
        }

        var (distances, distError) = ParseBufferDistances(request, geomInput.Geometries.Length);
        if (distError is not null)
        {
            return distError;
        }

        var (parameters, paramError) = await BuildBufferParametersAsync(
            request, spatialInputs! with { Distances = distances }, ct).ConfigureAwait(false);
        if (paramError is not null)
        {
            return paramError;
        }

        GeometryServiceLog.RequestParsed(_logger, "buffer", parameters!.GeometryJsonStrings.Length, parameters.GeometryType);
        return await ExecuteBufferAsync(parameters, request.Scope, ct);
    }

    private async Task<(BufferSpatialInputs? Inputs, IResult? Error)> ResolveBufferSpatialInputsAsync(
        GeometryOperationRequest request,
        ParsedGeometriesInput geomInput,
        CancellationToken ct)
    {
        var inSrInput = await ResolveRequiredSrAsync(request, "inSR", ct);
        if (inSrInput.Error is not null)
        {
            return (null, inSrInput.Error);
        }

        var outSrInput = await ResolveOptionalSrAsync(request, "outSR", ct);
        if (outSrInput.Error is not null)
        {
            return (null, outSrInput.Error);
        }

        var bufferSrInput = await ResolveOptionalSrAsync(request, "bufferSR", ct);
        if (bufferSrInput.Error is not null)
        {
            return (null, bufferSrInput.Error);
        }

        return (new BufferSpatialInputs
        {
            Geometries = geomInput,
            InSrid = inSrInput.Srid,
            OutSrid = outSrInput.Srid,
            BufferSrid = bufferSrInput.Srid
        }, null);
    }

    private (double[] Distances, IResult? Error) ParseBufferDistances(
        GeometryOperationRequest request,
        int geometryCount)
    {
        var (distances, distError) = GeometryServiceRequestParser.ParseDoubleArray(
            GeometryServiceRequestParser.GetValue(request.Values, "distances"),
            request.MaxGeometriesPerRequest);
        if (distError is not null)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "buffer", distError);
            return ([], CreateError(request.Context, 400, distError));
        }

        if (distances.Length == 0)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "buffer", "No distances provided");
            return ([], CreateError(request.Context, 400, "Parameter 'distances' is required and must contain at least one value."));
        }

        // The service descriptor advertises maxBufferCount; enforce it against the
        // RESULT count (geometries x distances) per GSR semantics, not just each
        // input list, so one request cannot trigger up to 10^6 buffer operations.
        if ((long)geometryCount * distances.Length > request.MaxGeometriesPerRequest)
        {
            var bufferCountError =
                $"The product of 'geometries' and 'distances' counts exceeds the maximum buffer count of {request.MaxGeometriesPerRequest}.";
            GeometryServiceLog.InvalidGeometryInput(_logger, "buffer", bufferCountError);
            return ([], CreateError(request.Context, 400, bufferCountError));
        }

        return (distances, null);
    }

    private async Task<(BufferParameters? Parameters, IResult? Error)> BuildBufferParametersAsync(
        GeometryOperationRequest request,
        BufferSpatialInputs inputs,
        CancellationToken ct)
    {
        var values = request.Values;
        var unit = GeometryServiceRequestParser.GetValue(values, "unit");
        // GSR buffer spec: when 'unit' is omitted the distance units derive from
        // bufferSR, else inSR — outSR never participates in unit derivation (it
        // only selects the buffering/output SR below).
        var distanceUnitToMetersFactor = await ResolveDistanceUnitToMetersFactorAsync(
            request.Context.RequestServices, inputs.BufferSrid ?? inputs.InSrid, unit, ct).ConfigureAwait(false);
        var parameters = new BufferParameters
        {
            GeometryJsonStrings = inputs.Geometries.Geometries,
            GeometryType = inputs.Geometries.GeometryType,
            InSR = inputs.InSrid,
            OutSR = inputs.OutSrid is > 0 ? inputs.OutSrid.Value : null,
            BufferSR = inputs.BufferSrid is > 0 ? inputs.BufferSrid.Value : null,
            Distances = inputs.Distances,
            Unit = unit,
            DistanceUnitToMetersFactor = distanceUnitToMetersFactor,
            UnionResults = GeometryServiceRequestParser.ParseBool(GeometryServiceRequestParser.GetValue(values, "unionResults")),
            Geodesic = GeometryServiceRequestParser.ParseBool(GeometryServiceRequestParser.GetValue(values, "geodesic")),
            ResultBudget = GeometryServiceResultBudget.Create(request.Context, inputs.Geometries.Geometries),
            OverlayBudget = GeometryServiceOverlayBudget.Create(request.Context)
        };

        return ValidateGeodesicBufferSr(request.Context, parameters) is { } conflictError
            ? (null, conflictError)
            : (parameters, null);
    }

    private IResult? ValidateGeodesicBufferSr(HttpContext context, BufferParameters parameters)
    {
        // Geodesic buffers always execute in geographic space (effectively EPSG:4326);
        // a client-supplied bufferSR would be silently ignored, so reject the conflict
        // up front rather than producing surprising output.
        if (parameters.Geodesic
            && parameters.BufferSR.HasValue
            && parameters.BufferSR.Value != parameters.InSR
            && parameters.BufferSR.Value != 4326)
        {
            const string conflictMessage =
                "Parameter 'bufferSR' is not compatible with 'geodesic=true'. "
                + "Geodesic buffers execute in geographic coordinates; omit 'bufferSR' or set geodesic=false.";
            GeometryServiceLog.InvalidGeometryInput(_logger, "buffer", conflictMessage);
            return CreateError(context, 400, conflictMessage);
        }

        return null;
    }

    public Task<IResult> HandleSimplifyAsync(HttpContext context, CancellationToken ct)
        => ExecuteOperationAsync(new GeometryOperationSpec(context, "simplify", ExecuteSimplifyRequestAsync), ct);

    private async Task<IResult> ExecuteSimplifyRequestAsync(GeometryOperationRequest request, CancellationToken ct)
    {
        var geomInput = ParseRequiredGeometries(request, "geometries", GeometryServiceRequestParser.GetValue(request.Values, "geometries"));
        if (geomInput.Error is not null)
        {
            return geomInput.Error;
        }

        // GSR simplify uses "sr" not "inSR"
        var srInput = await ResolveRequiredSrAsync(request, "sr", ct);
        if (srInput.Error is not null)
        {
            return srInput.Error;
        }

        var parameters = new SimplifyParameters
        {
            GeometryJsonStrings = geomInput.Geometries,
            GeometryType = geomInput.GeometryType,
            SR = srInput.Srid,
            ResultBudget = GeometryServiceResultBudget.Create(request.Context, geomInput.Geometries),
            OverlayBudget = GeometryServiceOverlayBudget.Create(request.Context)
        };

        GeometryServiceLog.RequestParsed(_logger, "simplify", parameters.GeometryJsonStrings.Length, parameters.GeometryType);

        return await ExecuteSimplifyAsync(parameters, request.Scope, ct);
    }

    internal static DatumTransformationSelection? SelectProjectDatumTransformation(
        string? transformationValue,
        DatumTransformationSelection? datumSelection,
        int inputSrid,
        int outputSrid,
        int geodeticInputSrid,
        int geodeticOutputSrid)
    {
        if (datumSelection is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(transformationValue) || datumSelection.RequiresCoordinateEpoch)
        {
            return datumSelection;
        }

        if (geodeticInputSrid == inputSrid &&
            geodeticOutputSrid == outputSrid &&
            datumSelection.ProjPipeline == "+proj=noop")
        {
            return datumSelection;
        }

        return null;
    }

    public Task<IResult> HandleProjectAsync(HttpContext context, CancellationToken ct)
        => ExecuteOperationAsync(new GeometryOperationSpec(context, "project", ExecuteProjectRequestAsync), ct);

    private async Task<IResult> ExecuteProjectRequestAsync(GeometryOperationRequest request, CancellationToken ct)
    {
        var geomInput = ParseRequiredGeometries(request, "geometries", GeometryServiceRequestParser.GetValue(request.Values, "geometries"));
        if (geomInput.Error is not null)
        {
            return geomInput.Error;
        }

        var inSrInput = await ResolveRequiredSrAsync(request, "inSR", ct);
        if (inSrInput.Error is not null)
        {
            return inSrInput.Error;
        }

        var outSrInput = await ResolveRequiredSrAsync(request, "outSR", ct);
        if (outSrInput.Error is not null)
        {
            return outSrInput.Error;
        }

        var (datumTransformation, datumError) = await ResolveProjectDatumTransformationAsync(
            request,
            new ProjectSpatialInputs(geomInput.Geometries, inSrInput.Srid, outSrInput.Srid),
            ct).ConfigureAwait(false);
        if (datumError is not null)
        {
            return datumError;
        }

        var parameters = new ProjectParameters
        {
            GeometryJsonStrings = geomInput.Geometries,
            GeometryType = geomInput.GeometryType,
            InSR = inSrInput.Srid,
            OutSR = outSrInput.Srid,
            DatumTransformation = datumTransformation,
            ResultBudget = GeometryServiceResultBudget.Create(request.Context, geomInput.Geometries)
        };

        GeometryServiceLog.RequestParsed(_logger, "project", parameters.GeometryJsonStrings.Length, parameters.GeometryType);
        return await ExecuteProjectAsync(parameters, request.Scope, ct);
    }

    private async Task<(DatumTransformationSelection? Selection, IResult? Error)> ResolveProjectDatumTransformationAsync(
        GeometryOperationRequest request,
        ProjectSpatialInputs inputs,
        CancellationToken ct)
    {
        var (transformationValue, transformForward, forwardError) = ParseProjectTransformationInputs(request);
        if (forwardError is not null)
        {
            return (null, forwardError);
        }

        var datumCatalog = request.Context.RequestServices
            .GetRequiredService<Core.Features.Infrastructure.Crs.IDatumTransformationCatalog>();
        var transformationInSr = await _spatialReferenceResolver.ResolveGeodeticBaseSridAsync(inputs.InputSrid, ct).ConfigureAwait(false);
        var transformationOutSr = await _spatialReferenceResolver.ResolveGeodeticBaseSridAsync(inputs.OutputSrid, ct).ConfigureAwait(false);
        var datumResolution = GeoServicesDatumTransformationResolver.Resolve(datumCatalog,
            new GeoServicesDatumTransformationResolver.ResolutionRequest
            {
                Value = transformationValue,
                Forward = transformForward,
                FromSrid = transformationInSr,
                ToSrid = transformationOutSr,
                Envelope = FindGeographicEnvelope(inputs),
                CoordinateEpoch = GeometryServiceRequestParser.GetValue(request.Values, "coordinateEpoch")
            });
        if (datumResolution.Error is { } datumError)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "project", datumError);
            return (null, CreateError(request.Context, 400, datumError));
        }

        // Explicit operations, including projected endpoints, execute through
        // ST_TransformPipeline. Composition with the defining conversion lives
        // in DatumTransformSql. With no requested operation, retain PROJ's
        // SRID-only choice except a geographic noop.
        return (SelectProjectDatumTransformation(
            transformationValue, datumResolution.Selection, inputs.InputSrid, inputs.OutputSrid, transformationInSr, transformationOutSr), null);
    }

    private DatumAreaEnvelope? FindGeographicEnvelope(ProjectSpatialInputs inputs)
        => TryGeographicGeometryEnvelope(inputs.Geometries, inputs.InputSrid, out var west, out var south, out var east, out var north)
            ? new DatumAreaEnvelope(west, south, east, north)
            : null;

    private static (string? TransformationValue, bool? TransformForward, IResult? Error) ParseProjectTransformationInputs(
        GeometryOperationRequest request)
    {
        // `datumTransformation` is accepted as an alias of `transformation`.
        var transformationValue = GeometryServiceRequestParser.GetValue(request.Values, "transformation");
        if (string.IsNullOrWhiteSpace(transformationValue))
        {
            transformationValue = GeometryServiceRequestParser.GetValue(request.Values, "datumTransformation");
        }

        var transformForwardValue = GeometryServiceRequestParser.GetValue(request.Values, "transformForward");
        if (string.IsNullOrWhiteSpace(transformForwardValue))
        {
            return (transformationValue, null, null);
        }

        if (!bool.TryParse(transformForwardValue, out var parsedTransformForward))
        {
            return (null, null, CreateError(request.Context, 400, "Parameter 'transformForward' must be a boolean."));
        }

        return (transformationValue, parsedTransformForward, null);
    }

    public Task<IResult> HandleUnionAsync(HttpContext context, CancellationToken ct)
        => ExecuteOperationAsync(new GeometryOperationSpec(context, "union", ExecuteUnionRequestAsync), ct);

    private async Task<IResult> ExecuteUnionRequestAsync(GeometryOperationRequest request, CancellationToken ct)
    {
        var geomInput = ParseRequiredGeometries(request, "geometries", GeometryServiceRequestParser.GetValue(request.Values, "geometries"));
        if (geomInput.Error is not null)
        {
            return geomInput.Error;
        }

        var srInput = await ResolveRequiredSrAsync(request, "sr", ct);
        if (srInput.Error is not null)
        {
            return srInput.Error;
        }

        var parameters = new UnionParameters
        {
            GeometryJsonStrings = geomInput.Geometries,
            GeometryType = geomInput.GeometryType,
            SR = srInput.Srid,
            ResultBudget = GeometryServiceResultBudget.Create(request.Context, geomInput.Geometries),
            OverlayBudget = GeometryServiceOverlayBudget.Create(request.Context)
        };

        GeometryServiceLog.RequestParsed(_logger, "union", parameters.GeometryJsonStrings.Length, parameters.GeometryType);
        return await ExecuteUnionAsync(parameters, request.Scope, ct);
    }

    private sealed record BinaryGeometryOperationSpec(
        string OperationName,
        Func<byte[], byte[], int, CancellationToken, Task<byte[]>> Operation,
        string OperatorParameterName = "geometry");

    public Task<IResult> HandleIntersectAsync(HttpContext context, CancellationToken ct)
        => HandleBinaryGeometryOperationAsync(
            context,
            new BinaryGeometryOperationSpec(
                "intersect",
                (target, other, srid, token) => _operationService.IntersectAsync(target, other, srid, token)),
            ct);

    public Task<IResult> HandleClipAsync(HttpContext context, CancellationToken ct)
        // The GeoServices clip operation clips each input geometry to an "envelope"
        // parameter (GSR envelope JSON: {xmin,ymin,xmax,ymax,spatialReference}). This
        // differs from the other binary ops, which take a "geometry" operand. The shared
        // geometry converter already materializes a GSR envelope into a polygon, so we
        // reuse the binary-operation pipeline with the envelope as the clipping operand.
        => HandleBinaryGeometryOperationAsync(
            context,
            new BinaryGeometryOperationSpec(
                "clip",
                (target, other, srid, token) => _operationService.ClipAsync(target, other, srid, token),
                OperatorParameterName: "envelope"),
            ct);

    private const string DifferenceOperationName = "difference";

    public Task<IResult> HandleDifferenceAsync(HttpContext context, CancellationToken ct)
        => HandleBinaryGeometryOperationAsync(
            context,
            new BinaryGeometryOperationSpec(
                DifferenceOperationName,
                (target, other, srid, token) => _operationService.DifferenceAsync(target, other, srid, token)),
            ct);

    public Task<IResult> HandleAreaAsync(HttpContext context, CancellationToken ct)
        => ExecuteOperationAsync(new GeometryOperationSpec(context, "area", ExecuteAreaRequestAsync), ct);

    private async Task<IResult> ExecuteAreaRequestAsync(GeometryOperationRequest request, CancellationToken ct)
    {
        var context = request.Context;
        var values = request.Values;

        var polygons = GetPreferredValue(values, "polygons", "geometries");
        if (string.IsNullOrWhiteSpace(polygons))
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "area", "Missing polygons");
            return CreateError(context, 400, "Parameter 'polygons' is required.");
        }

        var geomInput = ParseRequiredGeometries(request, "polygons", polygons);
        if (geomInput.Error is not null)
        {
            return geomInput.Error;
        }

        var srInput = await ResolveRequiredSrAsync(request, "sr", ct);
        if (srInput.Error is not null)
        {
            return srInput.Error;
        }

        var (calculationType, calculationError) = ResolveMeasurementCalculationType(values);
        if (calculationError is not null)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "area", calculationError);
            return CreateError(context, 400, calculationError);
        }

        var parameters = new MeasurementParameters
        {
            GeometryJsonStrings = geomInput.Geometries,
            SR = srInput.Srid,
            AreaUnit = GeometryServiceRequestParser.GetValue(values, "areaUnit"),
            LengthUnit = GeometryServiceRequestParser.GetValue(values, "lengthUnit"),
            CalculationType = calculationType,
            VertexBudget = GeometryServiceVertexBudget.Create(context)
        };

        var spatialContext = await ResolveMeasurementSpatialContextAsync(
            context.RequestServices,
            parameters.SR,
            ct).ConfigureAwait(false);

        return await ExecuteAreasAndLengthsAsync(parameters, spatialContext, request.Scope, ct);
    }

    public Task<IResult> HandleLengthAsync(HttpContext context, CancellationToken ct)
        => ExecuteOperationAsync(new GeometryOperationSpec(context, "length", ExecuteLengthRequestAsync), ct);

    private async Task<IResult> ExecuteLengthRequestAsync(GeometryOperationRequest request, CancellationToken ct)
    {
        var context = request.Context;
        var values = request.Values;

        var polylines = GetPreferredValue(values, "polylines", "geometries");
        if (string.IsNullOrWhiteSpace(polylines))
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "length", "Missing polylines");
            return CreateError(context, 400, "Parameter 'polylines' is required.");
        }

        var geomInput = ParseRequiredGeometries(request, "polylines", polylines);
        if (geomInput.Error is not null)
        {
            return geomInput.Error;
        }

        var srInput = await ResolveRequiredSrAsync(request, "sr", ct);
        if (srInput.Error is not null)
        {
            return srInput.Error;
        }

        var (calculationType, calculationError) = ResolveMeasurementCalculationType(values);
        if (calculationError is not null)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "length", calculationError);
            return CreateError(context, 400, calculationError);
        }

        var parameters = new MeasurementParameters
        {
            GeometryJsonStrings = geomInput.Geometries,
            SR = srInput.Srid,
            LengthUnit = GeometryServiceRequestParser.GetValue(values, "lengthUnit"),
            CalculationType = calculationType,
            VertexBudget = GeometryServiceVertexBudget.Create(context)
        };

        var spatialContext = await ResolveMeasurementSpatialContextAsync(
            context.RequestServices,
            parameters.SR,
            ct).ConfigureAwait(false);

        return await ExecuteLengthAsync(parameters, spatialContext, request.Scope, ct);
    }

    public Task<IResult> HandleDistanceAsync(HttpContext context, CancellationToken ct)
        => ExecuteOperationAsync(new GeometryOperationSpec(context, "distance", ExecuteDistanceRequestAsync), ct);

    private async Task<IResult> ExecuteDistanceRequestAsync(GeometryOperationRequest request, CancellationToken ct)
    {
        var geometry1 = ParseRequiredSingleGeometry(request, "geometry1");
        if (geometry1.Error is not null)
        {
            return geometry1.Error;
        }

        var geometry2 = ParseRequiredSingleGeometry(request, "geometry2");
        if (geometry2.Error is not null)
        {
            return geometry2.Error;
        }

        var srInput = await ResolveRequiredSrAsync(request, "sr", ct);
        var (calculationType, calculationError) = ResolveMeasurementCalculationType(request.Values);
        var inputError = srInput.Error ?? (calculationError is null ? null : CreateError(request.Context, 400, calculationError));
        if (inputError is not null)
        {
            return inputError;
        }

        var parameters = new DistanceParameters
        {
            Geometry1Json = geometry1.Geometry!,
            Geometry2Json = geometry2.Geometry!,
            SR = srInput.Srid,
            DistanceUnit = GeometryServiceRequestParser.GetValue(request.Values, "distanceUnit"),
            CalculationType = calculationType,
            VertexBudget = GeometryServiceVertexBudget.Create(request.Context),
            Comparisons = new GeometryWorkBudget(MaxDistanceComparisons, ct)
        };

        var spatialContext = await ResolveMeasurementSpatialContextAsync(
            request.Context.RequestServices,
            parameters.SR,
            ct).ConfigureAwait(false);

        return await ExecuteDistanceAsync(parameters, spatialContext, request.Scope, ct);
    }

    public Task<IResult> HandleRelationAsync(HttpContext context, CancellationToken ct)
        => ExecuteOperationAsync(new GeometryOperationSpec(context, "relation", ExecuteRelationRequestAsync), ct);

    private async Task<IResult> ExecuteRelationRequestAsync(GeometryOperationRequest request, CancellationToken ct)
    {
        var context = request.Context;
        var values = request.Values;

        var geom1Input = ParseGeometriesArray(request, "geometries1", GeometryServiceRequestParser.GetValue(values, "geometries1"));
        if (geom1Input.Error is not null)
        {
            return geom1Input.Error;
        }

        var geom2Input = ParseGeometriesArray(request, "geometries2", GeometryServiceRequestParser.GetValue(values, "geometries2"));
        if (geom2Input.Error is not null)
        {
            return geom2Input.Error;
        }

        if (ValidateRelationGeometryCounts(request, geom1Input.Geometries.Length, geom2Input.Geometries.Length) is { } countError)
        {
            return countError;
        }

        var srInput = await ResolveRequiredSrAsync(request, "sr", ct);
        if (srInput.Error is not null)
        {
            return srInput.Error;
        }

        var (relation, relationParam, relationError) = ValidateRelationOperator(request);
        if (relationError is not null)
        {
            return relationError;
        }

        var parameters = new RelationParameters
        {
            Geometries1Json = geom1Input.Geometries,
            Geometries2Json = geom2Input.Geometries,
            SR = srInput.Srid,
            Relation = relation!,
            RelationParam = relationParam,
            OverlayBudget = GeometryServiceOverlayBudget.Create(context)
        };

        return ExecuteRelation(parameters, request.Scope, ct);
    }

    private IResult? ValidateRelationGeometryCounts(GeometryOperationRequest request, int count1, int count2)
    {
        if (count1 == 0 || count2 == 0)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "relation", "No geometries provided");
            return CreateError(request.Context, 400, "Parameters 'geometries1' and 'geometries2' must each contain at least one geometry.");
        }

        // Each list is individually capped, but the operation is pairwise; cap the
        // product so one request cannot demand up to 10^6 synchronous DE-9IM
        // evaluations on a request thread.
        if ((long)count1 * count2 > MaxRelationPairsPerRequest)
        {
            var pairCountError =
                $"The product of 'geometries1' and 'geometries2' counts exceeds the maximum of {MaxRelationPairsPerRequest} pairs.";
            GeometryServiceLog.InvalidGeometryInput(_logger, "relation", pairCountError);
            return CreateError(request.Context, 400, pairCountError);
        }

        return null;
    }

    private (string? Relation, string? RelationParam, IResult? Error) ValidateRelationOperator(GeometryOperationRequest request)
    {
        var relation = GeometryServiceRequestParser.GetValue(request.Values, "relation");
        if (string.IsNullOrWhiteSpace(relation))
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "relation", "Missing relation");
            return (null, null, CreateError(request.Context, 400, "Parameter 'relation' is required."));
        }

        var relationParam = GeometryServiceRequestParser.GetValue(request.Values, "relationParam");
        if (RelationRequiresRelationParam(relation) && string.IsNullOrWhiteSpace(relationParam))
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "relation", "Missing relationParam");
            return (null, null, CreateError(
                request.Context,
                400,
                "Parameter 'relationParam' (a DE-9IM pattern) is required when 'relation' is 'esriGeometryRelationRelation'."));
        }

        if (!IsSupportedRelation(relation))
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "relation", $"Unsupported relation '{relation}'");
            return (null, null, CreateError(
                request.Context,
                400,
                $"Parameter 'relation' value '{relation}' is not supported."));
        }

        return (relation, relationParam, null);
    }

    public Task<IResult> HandleDensifyAsync(HttpContext context, CancellationToken ct)
        => ExecuteOperationAsync(new GeometryOperationSpec(context, "densify", ExecuteDensifyRequestAsync), ct);

    private async Task<IResult> ExecuteDensifyRequestAsync(GeometryOperationRequest request, CancellationToken ct)
    {
        var context = request.Context;
        var values = request.Values;

        var geomInput = ParseRequiredGeometries(request, "geometries", GeometryServiceRequestParser.GetValue(values, "geometries"));
        if (geomInput.Error is not null)
        {
            return geomInput.Error;
        }

        var srInput = await ResolveRequiredSrAsync(request, "sr", ct);
        if (srInput.Error is not null)
        {
            return srInput.Error;
        }

        var spatialContext = await ResolveMeasurementSpatialContextAsync(
            context.RequestServices,
            srInput.Srid,
            ct).ConfigureAwait(false);

        var (maxSegmentLengthNative, geodesicDensify, segmentError) = ParseDensifySegmentLength(request, spatialContext);
        if (segmentError is not null)
        {
            return segmentError;
        }

        var parameters = new DensifyParameters
        {
            GeometryJsonStrings = geomInput.Geometries,
            GeometryType = geomInput.GeometryType,
            SR = srInput.Srid,
            MaxSegmentLength = maxSegmentLengthNative,
            Geodesic = geodesicDensify,
            VertexBudget = GeometryServiceVertexBudget.Create(context),
            ResultBudget = GeometryServiceResultBudget.Create(context, geomInput.Geometries)
        };

        GeometryServiceLog.RequestParsed(_logger, "densify", parameters.GeometryJsonStrings.Length, parameters.GeometryType);
        return await ExecuteDensifyAsync(parameters, spatialContext, request.Scope, ct).ConfigureAwait(false);
    }

    private (double MaxSegmentLengthNative, bool Geodesic, IResult? Error) ParseDensifySegmentLength(
        GeometryOperationRequest request,
        MeasurementSpatialContext spatialContext)
    {
        var values = request.Values;
        var (maxSegmentLength, segmentError) = ParseRequiredPositiveDouble(
            GeometryServiceRequestParser.GetValue(values, "maxSegmentLength"),
            "maxSegmentLength");
        if (segmentError is not null)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "densify", segmentError);
            return (0, false, CreateError(request.Context, 400, segmentError));
        }

        // GSR densify spec: when geodesic=true, maxSegmentLength is expressed in
        // lengthUnit, which defaults to the unit of a projected SR and to meters on a geographic
        // one; when geodesic=false (or omitted) it is in SR units and lengthUnit is ignored.
        // geodesic=true: maxSegmentLength is a ground length. Vertices are inserted
        // along the spheroid. geodesic=false keeps planar densify in SR units.
        var geodesicDensify = GeometryServiceRequestParser.ParseBool(GeometryServiceRequestParser.GetValue(values, "geodesic"));
        var maxSegmentLengthNative = maxSegmentLength;
        if (geodesicDensify)
        {
            var lengthUnit = GeometryServiceRequestParser.GetValue(values, "lengthUnit");
            maxSegmentLengthNative = maxSegmentLength * GroundLengthUnitMeters(lengthUnit, spatialContext);
            if (!double.IsFinite(maxSegmentLengthNative) || maxSegmentLengthNative <= 0)
            {
                GeometryServiceLog.InvalidGeometryInput(_logger, "densify", "maxSegmentLength overflows after unit conversion.");
                return (0, false, CreateError(request.Context, 400, "Parameter 'maxSegmentLength' overflows after unit conversion."));
            }
        }

        return (maxSegmentLengthNative, geodesicDensify, null);
    }

    public Task<IResult> HandleConvexHullAsync(HttpContext context, CancellationToken ct)
        => ExecuteOperationAsync(new GeometryOperationSpec(context, "convexHull", ExecuteConvexHullRequestAsync), ct);

    private async Task<IResult> ExecuteConvexHullRequestAsync(GeometryOperationRequest request, CancellationToken ct)
    {
        var geomInput = ParseRequiredGeometries(request, "geometries", GeometryServiceRequestParser.GetValue(request.Values, "geometries"));
        if (geomInput.Error is not null)
        {
            return geomInput.Error;
        }

        var srInput = await ResolveRequiredSrAsync(request, "sr", ct);
        if (srInput.Error is not null)
        {
            return srInput.Error;
        }

        var parameters = new ConvexHullParameters
        {
            GeometryJsonStrings = geomInput.Geometries,
            GeometryType = geomInput.GeometryType,
            SR = srInput.Srid,
            ResultBudget = GeometryServiceResultBudget.Create(request.Context, geomInput.Geometries)
        };

        GeometryServiceLog.RequestParsed(_logger, "convexHull", parameters.GeometryJsonStrings.Length, parameters.GeometryType);
        return ExecuteConvexHull(parameters, request.Scope);
    }

    public Task<IResult> HandleGeneralizeAsync(HttpContext context, CancellationToken ct)
        => ExecuteOperationAsync(new GeometryOperationSpec(context, "generalize", ExecuteGeneralizeRequestAsync), ct);

    private async Task<IResult> ExecuteGeneralizeRequestAsync(GeometryOperationRequest request, CancellationToken ct)
    {
        var context = request.Context;
        var values = request.Values;

        var geomInput = ParseRequiredGeometries(request, "geometries", GeometryServiceRequestParser.GetValue(values, "geometries"));
        if (geomInput.Error is not null)
        {
            return geomInput.Error;
        }

        var srInput = await ResolveRequiredSrAsync(request, "sr", ct);
        if (srInput.Error is not null)
        {
            return srInput.Error;
        }

        var (maxDeviation, deviationError) = ParseRequiredPositiveDouble(
            GeometryServiceRequestParser.GetValue(values, "maxDeviation"),
            "maxDeviation");
        if (deviationError is not null)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "generalize", deviationError);
            return CreateError(context, 400, deviationError);
        }

        var conversion = LocalMetricConversion.Native(maxDeviation);
        var deviationUnit = GeometryServiceRequestParser.GetValue(values, "deviationUnit");
        if (!string.IsNullOrWhiteSpace(deviationUnit))
        {
            var spatialContext = await ResolveMeasurementSpatialContextAsync(context.RequestServices, srInput.Srid, ct)
                .ConfigureAwait(false);
            conversion = GeometryServiceLocalMetricSpace.ResolveLinearParameter(
                maxDeviation, deviationUnit, (srInput.Srid, spatialContext.IsGeographic, spatialContext.MetersPerNativeUnit));
            if (!double.IsFinite(conversion.Value) || conversion.Value <= 0)
            {
                GeometryServiceLog.InvalidGeometryInput(_logger, "generalize", "maxDeviation overflows after unit conversion.");
                return CreateError(context, 400, "Parameter 'maxDeviation' overflows after unit conversion.");
            }
        }

        var parameters = new GeneralizeParameters
        {
            GeometryJsonStrings = geomInput.Geometries,
            GeometryType = geomInput.GeometryType,
            SR = srInput.Srid,
            MaxDeviation = conversion.Value,
            MetricConversion = conversion,
            ResultBudget = GeometryServiceResultBudget.Create(context, geomInput.Geometries),
            OverlayBudget = GeometryServiceOverlayBudget.Create(context),
            LineBudget = new LineSimplificationBudget(MaxGeneralizeDistanceChecks, ct)
        };

        GeometryServiceLog.RequestParsed(_logger, "generalize", parameters.GeometryJsonStrings.Length, parameters.GeometryType);
        return ExecuteGeneralize(parameters, request.Scope);
    }

    public Task<IResult> HandleLabelPointsAsync(HttpContext context, CancellationToken ct)
        => ExecuteOperationAsync(new GeometryOperationSpec(context, "labelPoints", ExecuteLabelPointsRequestAsync), ct);

    private async Task<IResult> ExecuteLabelPointsRequestAsync(GeometryOperationRequest request, CancellationToken ct)
    {
        var polygons = GetPreferredValue(request.Values, "polygons", "geometries");
        if (string.IsNullOrWhiteSpace(polygons))
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "labelPoints", "Missing polygons");
            return CreateError(request.Context, 400, "Parameter 'polygons' is required.");
        }

        var geomInput = ParseRequiredGeometries(request, "polygons", polygons);
        if (geomInput.Error is not null)
        {
            return geomInput.Error;
        }

        var srInput = await ResolveRequiredSrAsync(request, "sr", ct);
        if (srInput.Error is not null)
        {
            return srInput.Error;
        }

        var parameters = new LabelPointsParameters
        {
            GeometryJsonStrings = geomInput.Geometries,
            SR = srInput.Srid,
            ResultBudget = GeometryServiceResultBudget.Create(request.Context, geomInput.Geometries)
        };

        GeometryServiceLog.RequestParsed(_logger, "labelPoints", parameters.GeometryJsonStrings.Length, "esriGeometryPolygon");
        return ExecuteLabelPoints(parameters, request.Scope);
    }

    public Task<IResult> HandleCutAsync(HttpContext context, CancellationToken ct)
        => ExecuteOperationAsync(new GeometryOperationSpec(context, "cut", ExecuteCutRequestAsync), ct);

    private async Task<IResult> ExecuteCutRequestAsync(GeometryOperationRequest request, CancellationToken ct)
    {
        var targetInput = ParseGeometriesArray(request, "target", GeometryServiceRequestParser.GetValue(request.Values, "target"));
        if (targetInput.Error is not null)
        {
            return targetInput.Error;
        }

        if (targetInput.Geometries.Length == 0)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "cut", "No target geometries provided");
            return CreateError(request.Context, 400, "Parameter 'target' must contain at least one geometry.");
        }

        var cutterInput = ParseRequiredSingleGeometry(request, "cutter");
        if (cutterInput.Error is not null)
        {
            return cutterInput.Error;
        }

        var srInput = await ResolveRequiredSrAsync(request, "sr", ct);
        if (srInput.Error is not null)
        {
            return srInput.Error;
        }

        var parameters = new CutParameters
        {
            TargetJsonStrings = targetInput.Geometries,
            GeometryType = targetInput.GeometryType,
            CutterJson = cutterInput.Geometry!,
            SR = srInput.Srid,
            ResultBudget = GeometryServiceResultBudget.Create(request.Context, targetInput.Geometries, [cutterInput.Geometry!]),
            OverlayBudget = GeometryServiceOverlayBudget.Create(request.Context)
        };

        GeometryServiceLog.RequestParsed(_logger, "cut", parameters.TargetJsonStrings.Length, parameters.GeometryType);
        return ExecuteCut(parameters, request.Scope);
    }

    public Task<IResult> HandleTrimExtendAsync(HttpContext context, CancellationToken ct)
        => ExecuteOperationAsync(new GeometryOperationSpec(context, "trimExtend", ExecuteTrimExtendRequestAsync), ct);

    private async Task<IResult> ExecuteTrimExtendRequestAsync(GeometryOperationRequest request, CancellationToken ct)
    {
        var polylineInput = ParseGeometriesArray(request, "polylines", GeometryServiceRequestParser.GetValue(request.Values, "polylines"));
        if (polylineInput.Error is not null)
        {
            return polylineInput.Error;
        }

        if (polylineInput.Geometries.Length == 0)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "trimExtend", "No polylines provided");
            return CreateError(request.Context, 400, "Parameter 'polylines' must contain at least one geometry.");
        }

        var trimInput = ParseRequiredSingleGeometry(request, "trimExtendTo");
        if (trimInput.Error is not null)
        {
            return trimInput.Error;
        }

        var srInput = await ResolveRequiredSrAsync(request, "sr", ct);
        if (srInput.Error is not null)
        {
            return srInput.Error;
        }

        var parameters = new TrimExtendParameters
        {
            PolylineJsonStrings = polylineInput.Geometries,
            TrimExtendToJson = trimInput.Geometry!,
            SR = srInput.Srid,
            ExtendHow = GeometryServiceRequestParser.GetValue(request.Values, "extendHow"),
            ResultBudget = GeometryServiceResultBudget.Create(request.Context, polylineInput.Geometries, [trimInput.Geometry!]),
            OverlayBudget = GeometryServiceOverlayBudget.Create(request.Context)
        };

        GeometryServiceLog.RequestParsed(_logger, "trimExtend", parameters.PolylineJsonStrings.Length, "esriGeometryPolyline");
        return ExecuteTrimExtend(parameters, request.Scope);
    }

    public Task<IResult> HandleOffsetAsync(HttpContext context, CancellationToken ct)
        => ExecuteOperationAsync(new GeometryOperationSpec(context, "offset", ExecuteOffsetRequestAsync), ct);

    private async Task<IResult> ExecuteOffsetRequestAsync(GeometryOperationRequest request, CancellationToken ct)
    {
        var context = request.Context;
        var values = request.Values;

        var geomInput = ParseRequiredGeometries(request, "geometries", GeometryServiceRequestParser.GetValue(values, "geometries"));
        if (geomInput.Error is not null)
        {
            return geomInput.Error;
        }

        var srInput = await ResolveRequiredSrAsync(request, "sr", ct);
        if (srInput.Error is not null)
        {
            return srInput.Error;
        }

        var offsetInput = await ParseOffsetInputAsync(request, srInput.Srid, ct).ConfigureAwait(false);
        if (offsetInput.Error is not null)
        {
            return offsetInput.Error;
        }

        var parameters = new OffsetParameters
        {
            GeometryJsonStrings = geomInput.Geometries,
            GeometryType = geomInput.GeometryType,
            SR = srInput.Srid,
            OffsetDistance = offsetInput.Conversion.Value,
            OffsetUnit = offsetInput.OffsetUnit,
            OffsetHow = GeometryServiceRequestParser.GetValue(values, "offsetHow"),
            MetricConversion = offsetInput.Conversion,
            ResultBudget = GeometryServiceResultBudget.Create(context, geomInput.Geometries),
            OverlayBudget = GeometryServiceOverlayBudget.Create(context)
        };

        GeometryServiceLog.RequestParsed(_logger, "offset", parameters.GeometryJsonStrings.Length, parameters.GeometryType);
        return ExecuteOffset(parameters, request.Scope);
    }

    // A class rather than a struct so parsed values do not cross async chains as a struct on Native AOT.
    private sealed record OffsetInput
    {
        public LocalMetricConversion Conversion { get; init; }
        public string? OffsetUnit { get; init; }
        public IResult? Error { get; init; }
    }

    private async Task<OffsetInput> ParseOffsetInputAsync(
        GeometryOperationRequest request,
        int srid,
        CancellationToken ct)
    {
        var values = request.Values;
        var offsetRaw = GeometryServiceRequestParser.GetValue(values, "offsetDistance");
        if (string.IsNullOrWhiteSpace(offsetRaw)
            || !double.TryParse(offsetRaw.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var offsetDistance)
            || double.IsNaN(offsetDistance) || double.IsInfinity(offsetDistance))
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "offset", "Invalid offsetDistance");
            return new OffsetInput { Error = CreateError(request.Context, 400, "Parameter 'offsetDistance' is required and must be a number.") };
        }

        // GSR offset spec: offsetUnit is the unit OF the supplied distance; when
        // omitted, units derive from sr. On geographic and Web Mercator CRSs, compute
        // in a per-geometry local tangent-plane metric space so meridian convergence and
        // sec(latitude) scale are respected.
        var offsetUnit = GeometryServiceRequestParser.GetValue(values, "offsetUnit");
        var conversion = LocalMetricConversion.Native(offsetDistance);
        if (!string.IsNullOrWhiteSpace(offsetUnit))
        {
            var spatialContext = await ResolveMeasurementSpatialContextAsync(request.Context.RequestServices, srid, ct)
                .ConfigureAwait(false);
            conversion = GeometryServiceLocalMetricSpace.ResolveLinearParameter(
                offsetDistance, offsetUnit, (srid, spatialContext.IsGeographic, spatialContext.MetersPerNativeUnit));
            if (!double.IsFinite(conversion.Value))
            {
                GeometryServiceLog.InvalidGeometryInput(_logger, "offset", "offsetDistance overflows after unit conversion.");
                return new OffsetInput { Error = CreateError(request.Context, 400, "Parameter 'offsetDistance' overflows after unit conversion.") };
            }
        }

        return new OffsetInput { Conversion = conversion, OffsetUnit = offsetUnit };
    }

    public Task<IResult> HandleAutoCompleteAsync(HttpContext context, CancellationToken ct)
        => ExecuteOperationAsync(new GeometryOperationSpec(context, "autoComplete", ExecuteAutoCompleteRequestAsync), ct);

    private async Task<IResult> ExecuteAutoCompleteRequestAsync(GeometryOperationRequest request, CancellationToken ct)
    {
        var polygonsRaw = GeometryServiceRequestParser.GetValue(request.Values, "polygons");
        var polygonStrings = Array.Empty<string>();
        if (!string.IsNullOrWhiteSpace(polygonsRaw))
        {
            var polygonInput = ParseGeometriesArray(request, "polygons", polygonsRaw);
            if (polygonInput.Error is not null)
            {
                return polygonInput.Error;
            }

            polygonStrings = polygonInput.Geometries;
        }

        var polylineInput = ParseGeometriesArray(request, "polylines", GeometryServiceRequestParser.GetValue(request.Values, "polylines"));
        if (polylineInput.Error is not null)
        {
            return polylineInput.Error;
        }

        if (polylineInput.Geometries.Length == 0)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "autoComplete", "No polylines provided");
            return CreateError(request.Context, 400, "Parameter 'polylines' must contain at least one geometry.");
        }

        var srInput = await ResolveRequiredSrAsync(request, "sr", ct);
        if (srInput.Error is not null)
        {
            return srInput.Error;
        }

        var parameters = new AutoCompleteParameters
        {
            PolygonJsonStrings = polygonStrings,
            PolylineJsonStrings = polylineInput.Geometries,
            SR = srInput.Srid,
            ResultBudget = GeometryServiceResultBudget.Create(request.Context, polygonStrings, polylineInput.Geometries),
            OverlayBudget = GeometryServiceOverlayBudget.Create(request.Context)
        };

        GeometryServiceLog.RequestParsed(_logger, "autoComplete", parameters.PolylineJsonStrings.Length, "esriGeometryPolygon");
        return ExecuteAutoComplete(parameters, request.Scope);
    }

    public Task<IResult> HandleReshapeAsync(HttpContext context, CancellationToken ct)
        => ExecuteOperationAsync(new GeometryOperationSpec(context, "reshape", ExecuteReshapeRequestAsync), ct);

    private async Task<IResult> ExecuteReshapeRequestAsync(GeometryOperationRequest request, CancellationToken ct)
    {
        var targetInput = ParseRequiredSingleGeometry(request, "target");
        if (targetInput.Error is not null)
        {
            return targetInput.Error;
        }

        var reshaperInput = ParseRequiredSingleGeometry(request, "reshaper");
        if (reshaperInput.Error is not null)
        {
            return reshaperInput.Error;
        }

        var srInput = await ResolveRequiredSrAsync(request, "sr", ct);
        if (srInput.Error is not null)
        {
            return srInput.Error;
        }

        var parameters = new ReshapeParameters
        {
            TargetJson = targetInput.Geometry!,
            ReshaperJson = reshaperInput.Geometry!,
            SR = srInput.Srid,
            ResultBudget = GeometryServiceResultBudget.Create(request.Context, [targetInput.Geometry!], [reshaperInput.Geometry!]),
            OverlayBudget = GeometryServiceOverlayBudget.Create(request.Context)
        };

        GeometryServiceLog.RequestParsed(_logger, "reshape", 1, null);
        return ExecuteReshape(parameters, request.Scope);
    }

    public Task<IResult> HandleFindTransformationsAsync(HttpContext context, CancellationToken ct)
        => ExecuteOperationAsync(new GeometryOperationSpec(context, "findTransformations", ExecuteFindTransformationsRequestAsync), ct);

    private async Task<IResult> ExecuteFindTransformationsRequestAsync(GeometryOperationRequest request, CancellationToken ct)
    {
        var inSrInput = await ResolveRequiredSrAsync(request, "inSR", ct);
        if (inSrInput.Error is not null)
        {
            return inSrInput.Error;
        }

        var outSrInput = await ResolveRequiredSrAsync(request, "outSR", ct);
        if (outSrInput.Error is not null)
        {
            return outSrInput.Error;
        }

        if (ParseNumOfResults(GeometryServiceRequestParser.GetValue(request.Values, "numOfResults")) is not { } numOfResults)
        {
            return CreateError(request.Context, 400, "Parameter 'numOfResults' must be -1 or a positive integer.");
        }

        var parameters = new FindTransformationsParameters
        {
            InSR = await _spatialReferenceResolver
                .ResolveGeodeticBaseSridAsync(inSrInput.Srid, ct)
                .ConfigureAwait(false),
            OutSR = await _spatialReferenceResolver
                .ResolveGeodeticBaseSridAsync(outSrInput.Srid, ct)
                .ConfigureAwait(false),
            NumOfResults = numOfResults
        };

        var datumCatalog = request.Context.RequestServices
            .GetRequiredService<Core.Features.Infrastructure.Crs.IDatumTransformationCatalog>();
        return ExecuteFindTransformations(parameters, datumCatalog, request.Scope);
    }

    private static int? ParseNumOfResults(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return 1;
        }

        return int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var count)
            && count is (-1 or > 0)
                ? count
                : null;
    }

    public Task<IResult> HandleToGeoCoordinateStringAsync(HttpContext context, CancellationToken ct)
        => ExecuteOperationAsync(new GeometryOperationSpec(context, "toGeoCoordinateString", ExecuteToGeoCoordinateStringRequestAsync), ct);

    private async Task<IResult> ExecuteToGeoCoordinateStringRequestAsync(GeometryOperationRequest request, CancellationToken ct)
    {
        var srInput = await ResolveRequiredSrAsync(request, "sr", ct);
        if (srInput.Error is not null)
        {
            return srInput.Error;
        }

        var (parameters, paramError) = BuildToGeoCoordinateStringParameters(request, srInput.Srid);
        if (paramError is not null)
        {
            return paramError;
        }

        return await ExecuteToGeoCoordinateStringAsync(parameters!, request.Scope, ct).ConfigureAwait(false);
    }

    private (ToGeoCoordinateStringParameters? Parameters, IResult? Error) BuildToGeoCoordinateStringParameters(
        GeometryOperationRequest request,
        int srid)
    {
        var values = request.Values;
        var (conversionType, typeError) = ResolveGeoCoordinateConversionType(values);
        if (typeError is not null)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "toGeoCoordinateString", typeError);
            return (null, CreateError(request.Context, 400, typeError));
        }

        var (coordinates, coordError) = ParseCoordinatePairs(
            GeometryServiceRequestParser.GetValue(values, "coordinates"), request.MaxGeometriesPerRequest);
        if (coordError is not null)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "toGeoCoordinateString", coordError);
            return (null, CreateError(request.Context, 400, coordError));
        }

        if (coordinates.Length == 0)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "toGeoCoordinateString", "No coordinates provided");
            return (null, CreateError(request.Context, 400, "Parameter 'coordinates' must contain at least one coordinate."));
        }

        var (numOfDigits, digitsError) = ParseNumOfDigits(GeometryServiceRequestParser.GetValue(values, "numOfDigits"));
        if (digitsError is not null)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "toGeoCoordinateString", digitsError);
            return (null, CreateError(request.Context, 400, digitsError));
        }

        var conversionMode = GeometryServiceRequestParser.GetValue(values, "conversionMode");
        var (oldStyle, zoneOneAt180, modeError) = ResolveMgrsConversionMode(conversionType, conversionMode);
        if (modeError is not null)
        {
            return (null, CreateError(request.Context, 400, modeError));
        }

        var addSpacesRaw = GeometryServiceRequestParser.GetValue(values, "addSpaces");
        var roundingRaw = GeometryServiceRequestParser.GetValue(values, "rounding");
        return (new ToGeoCoordinateStringParameters
        {
            Coordinates = coordinates,
            SR = srid,
            ConversionType = conversionType,
            ConversionMode = conversionMode,
            NumOfDigits = numOfDigits,
            AddSpaces = string.IsNullOrWhiteSpace(addSpacesRaw)
                ? string.Equals(conversionType, "USNG", StringComparison.OrdinalIgnoreCase)
                : GeometryServiceRequestParser.ParseBool(addSpacesRaw),
            Rounding = string.IsNullOrWhiteSpace(roundingRaw) || GeometryServiceRequestParser.ParseBool(roundingRaw),
            OldStyle = oldStyle,
            ZoneOneAt180 = zoneOneAt180
        }, null);
    }

    public Task<IResult> HandleFromGeoCoordinateStringAsync(HttpContext context, CancellationToken ct)
        => ExecuteOperationAsync(
            new GeometryOperationSpec(context, "fromGeoCoordinateString", ExecuteFromGeoCoordinateStringRequestAsync)
            {
                // MgrsConverter.FromMgrs reports malformed grid strings via FormatException
                // (and pathological numeric tails could overflow); these are client input
                // errors, not server faults.
                MatchesClientInputException = ex => ex is ArgumentException or FormatException or OverflowException,
                ClientInputErrorMessage = "Invalid grid reference string input."
            },
            ct);

    private async Task<IResult> ExecuteFromGeoCoordinateStringRequestAsync(GeometryOperationRequest request, CancellationToken ct)
    {
        var srInput = await ResolveRequiredSrAsync(request, "sr", ct);
        if (srInput.Error is not null)
        {
            return srInput.Error;
        }

        var (parameters, paramError) = BuildFromGeoCoordinateStringParameters(request, srInput.Srid);
        if (paramError is not null)
        {
            return paramError;
        }

        return await ExecuteFromGeoCoordinateStringAsync(parameters!, request.Scope, ct).ConfigureAwait(false);
    }

    private (FromGeoCoordinateStringParameters? Parameters, IResult? Error) BuildFromGeoCoordinateStringParameters(
        GeometryOperationRequest request,
        int srid)
    {
        var context = request.Context;
        var values = request.Values;

        var (conversionType, typeError) = ResolveGeoCoordinateConversionType(values);
        if (typeError is not null)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "fromGeoCoordinateString", typeError);
            return (null, CreateError(context, 400, typeError));
        }

        var (strings, stringsError) = ParseGeoCoordinateStrings(
            GeometryServiceRequestParser.GetValue(values, "strings"),
            request.MaxGeometriesPerRequest);
        if (stringsError is not null)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "fromGeoCoordinateString", stringsError);
            return (null, CreateError(context, 400, stringsError));
        }

        if (strings.Length == 0)
        {
            GeometryServiceLog.InvalidGeometryInput(_logger, "fromGeoCoordinateString", "No strings provided");
            return (null, CreateError(context, 400, "Parameter 'strings' must contain at least one grid reference string."));
        }

        var conversionMode = GeometryServiceRequestParser.GetValue(values, "conversionMode");
        var (oldStyle, _, modeError) = ResolveMgrsConversionMode(conversionType, conversionMode);
        if (modeError is not null)
        {
            return (null, CreateError(context, 400, modeError));
        }

        return (new FromGeoCoordinateStringParameters
        {
            Strings = strings,
            SR = srid,
            ConversionType = conversionType,
            ConversionMode = conversionMode,
            OldStyle = oldStyle
        }, null);
    }

    private async Task<IResult> ExecuteToGeoCoordinateStringAsync(
        ToGeoCoordinateStringParameters parameters,
        HonuaTelemetryScope scope,
        CancellationToken ct)
    {
        // MGRS and USNG are defined on geographic coordinates, so projected inputs go to WGS84 first.
        var strings = await GeometryServiceItemBatches.RunAsync(
            parameters.Coordinates.Length,
            index => WritePoint(parameters.Coordinates[index][0], parameters.Coordinates[index][1]),
            async points => (await ProjectItemsAsync(points, new ProjectionSrids(parameters.SR, 4326), ct).ConfigureAwait(false))
                .Select(point => FormatGridReference(ReadPoint(point), parameters))
                .ToArray()).ConfigureAwait(false);

        var response = new GeometryServiceToGeoCoordinateStringResponse { Strings = strings };
        GeometryServiceLog.BinaryOperationCompleted(_logger, "toGeoCoordinateString", strings.Length);
        scope.SetSuccess(strings.Length);
        return Results.Json(
            response,
            GeometryServiceJsonContext.Default.GeometryServiceToGeoCoordinateStringResponse,
            contentType: "application/json");
    }

    private async Task<IResult> ExecuteFromGeoCoordinateStringAsync(
        FromGeoCoordinateStringParameters parameters,
        HonuaTelemetryScope scope,
        CancellationToken ct)
    {
        var coordinates = await GeometryServiceItemBatches.RunAsync(
            parameters.Strings.Length,
            index =>
            {
                var (longitude, latitude) = MgrsConverter.FromMgrs(parameters.Strings[index], parameters.OldStyle);
                return WritePoint(longitude, latitude);
            },
            async points => (await ProjectItemsAsync(points, new ProjectionSrids(4326, parameters.SR), ct).ConfigureAwait(false))
                .Select(static point => ReadPoint(point))
                .Select(static point => ValidateFiniteCoordinatePair(point.X, point.Y))
                .ToArray()).ConfigureAwait(false);

        var response = new GeometryServiceFromGeoCoordinateStringResponse { Coordinates = coordinates };
        GeometryServiceLog.BinaryOperationCompleted(_logger, "fromGeoCoordinateString", coordinates.Length);
        scope.SetSuccess(coordinates.Length);
        return Results.Json(
            response,
            GeometryServiceJsonContext.Default.GeometryServiceFromGeoCoordinateStringResponse,
            contentType: "application/json");
    }

    private static double[] ValidateFiniteCoordinatePair(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y))
        {
            throw new ArgumentException("Decoded coordinates are not finite.");
        }

        return [x, y];
    }

    private static string FormatGridReference(Point point, ToGeoCoordinateStringParameters parameters)
        => MgrsConverter.ToMgrs(
            point.X,
            point.Y,
            parameters.NumOfDigits,
            parameters.AddSpaces,
            parameters.Rounding,
            parameters.OldStyle,
            parameters.ZoneOneAt180);

    private static byte[] WritePoint(double x, double y)
        => new GeometryWkbWriter().Write(
            NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory().CreatePoint(new Coordinate(x, y)));

    private static Point ReadPoint(byte[] wkb) => (Point)new WKBReader().Read(wkb);

    private async Task<IReadOnlyList<byte[]>> ProjectItemsAsync(
        IReadOnlyList<byte[]> wkbs,
        ProjectionSrids srids,
        CancellationToken ct)
        => srids.Source == srids.Target
            ? wkbs
            : await _operationService.ProjectManyAsync(wkbs, srids, ct).ConfigureAwait(false);

    private static (string ConversionType, string? Error) ResolveGeoCoordinateConversionType(
        IReadOnlyDictionary<string, StringValues> values)
    {
        var raw = GeometryServiceRequestParser.GetValue(values, "conversionType");
        if (string.IsNullOrWhiteSpace(raw))
        {
            // GSR defaults to MGRS when conversionType is omitted.
            return ("MGRS", null);
        }

        var normalized = raw.Trim();
        if (string.Equals(normalized, "MGRS", StringComparison.OrdinalIgnoreCase))
        {
            return ("MGRS", null);
        }

        if (string.Equals(normalized, "USNG", StringComparison.OrdinalIgnoreCase))
        {
            return ("USNG", null);
        }

        // UTM, GARS, and GEOREF are recognized GSR conversion types but are not yet
        // implemented; return a clear 400 rather than a 500.
        if (string.Equals(normalized, "UTM", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "GARS", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "GEOREF", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "DD", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "DDM", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "DMS", StringComparison.OrdinalIgnoreCase))
        {
            return (normalized, $"Conversion type '{normalized}' is not supported. Supported types: MGRS, USNG.");
        }

        return (normalized, $"Parameter 'conversionType' value '{normalized}' is not recognized. Supported types: MGRS, USNG.");
    }

    private static (bool OldStyle, bool ZoneOneAt180, string? Error) ResolveMgrsConversionMode(
        string conversionType,
        string? raw)
    {
        if (!string.Equals(conversionType, "MGRS", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(raw) ||
            string.Equals(raw, "mgrsDefault", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(raw, "mgrsNewStyle", StringComparison.OrdinalIgnoreCase))
        {
            return (false, false, null);
        }

        if (string.Equals(raw, "mgrsOldStyle", StringComparison.OrdinalIgnoreCase))
        {
            return (true, false, null);
        }

        if (string.Equals(raw, "mgrsNewWith180InZone01", StringComparison.OrdinalIgnoreCase))
        {
            return (false, true, null);
        }

        if (string.Equals(raw, "mgrsOldWith180InZone01", StringComparison.OrdinalIgnoreCase))
        {
            return (true, true, null);
        }

        return (false, false, $"Parameter 'conversionMode' value '{raw}' is not recognized.");
    }

    private static (double[][] Coordinates, string? Error) ParseCoordinatePairs(string? raw, int maxCoordinates)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return ([], "Parameter 'coordinates' is required.");
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return ([], "Parameter 'coordinates' must be a JSON array of [x, y] pairs.");
            }

            // Each pair costs a projection on non-4326 SRs; bound the count
            // like ParseGeometries does for the geometry operations.
            if (doc.RootElement.GetArrayLength() > maxCoordinates)
            {
                return ([], $"Parameter 'coordinates' exceeds the maximum of {maxCoordinates} coordinate pairs.");
            }

            var result = new List<double[]>(doc.RootElement.GetArrayLength());
            foreach (var pair in doc.RootElement.EnumerateArray())
            {
                if (pair.ValueKind != JsonValueKind.Array || pair.GetArrayLength() < 2)
                {
                    return ([], "Each entry in 'coordinates' must be an [x, y] array with at least two numbers.");
                }

                if (pair[0].ValueKind != JsonValueKind.Number || pair[1].ValueKind != JsonValueKind.Number
                    || !pair[0].TryGetDouble(out var x) || !pair[1].TryGetDouble(out var y)
                    || !double.IsFinite(x) || !double.IsFinite(y))
                {
                    return ([], "Each coordinate in 'coordinates' must contain finite numeric x and y values.");
                }

                result.Add([x, y]);
            }

            return (result.ToArray(), null);
        }
        catch (JsonException)
        {
            return ([], "Parameter 'coordinates' contains invalid JSON.");
        }
    }

    private static (string[] Strings, string? Error) ParseGeoCoordinateStrings(string? raw, int maxStrings)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return ([], "Parameter 'strings' is required.");
        }

        var trimmed = raw.TrimStart();
        if (trimmed.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    return ([], "Parameter 'strings' must be a JSON array of grid reference strings.");
                }

                // Each string costs a projection on non-4326 SRs; bound the
                // count like ParseGeometries does for the geometry operations.
                if (doc.RootElement.GetArrayLength() > maxStrings)
                {
                    return ([], $"Parameter 'strings' exceeds the maximum of {maxStrings} grid reference strings.");
                }

                var result = new List<string>(doc.RootElement.GetArrayLength());
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                    {
                        return ([], "Each entry in 'strings' must be a string.");
                    }

                    var value = item.GetString();
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        result.Add(value);
                    }
                }

                return (result.ToArray(), null);
            }
            catch (JsonException)
            {
                return ([], "Parameter 'strings' contains invalid JSON.");
            }
        }

        // Single bare string value (GET convenience form).
        return ([raw], null);
    }

    private static (int NumOfDigits, string? Error) ParseNumOfDigits(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (5, null);
        }

        if (!int.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out var digits))
        {
            return (5, "Parameter 'numOfDigits' must be an integer between 0 and 5.");
        }

        if (digits is < 0 or > 5)
        {
            return (5, "Parameter 'numOfDigits' must be between 0 and 5.");
        }

        return (digits, null);
    }

    private IResult ExecuteCut(CutParameters parameters, HonuaTelemetryScope scope)
    {
        var cutter = ReadGeometry(parameters.CutterJson);
        var writer = new GeometryWkbWriter();
        var resultWkbs = new List<byte[]>();
        var cutIndexes = new List<int>();

        for (var i = 0; i < parameters.TargetJsonStrings.Length; i++)
        {
            var target = ReadGeometry(parameters.TargetJsonStrings[i]);
            parameters.OverlayBudget.Check(target, cutter);
            foreach (var piece in CutGeometry(target, cutter))
            {
                resultWkbs.Add(parameters.ResultBudget.Add(writer.Write(piece)));
                cutIndexes.Add(i);
            }
        }

        var geometries = new JsonElement[resultWkbs.Count];
        for (var j = 0; j < resultWkbs.Count; j++)
        {
            geometries[j] = _geometryConverter.ConvertWkbToGeoServicesGeometry(resultWkbs[j], parameters.SR);
        }

        var response = new GeometryServiceCutResponse
        {
            Geometries = geometries,
            CutIndexes = cutIndexes.ToArray()
        };
        GeometryServiceLog.BinaryOperationCompleted(_logger, "cut", resultWkbs.Count);
        scope.SetSuccess(resultWkbs.Count);
        return Results.Json(response, GeometryServiceJsonContext.Default.GeometryServiceCutResponse, contentType: "application/json");
    }

    // Splits a target geometry by a cutter polyline. Polylines are split where the
    // cutter crosses them; polygons are split into the pieces formed by the cutter
    // dividing the area. Returns no pieces when no cut occurs.
    internal static Geometry[] CutGeometry(Geometry target, Geometry cutter)
    {
        // GSR /cut returns no pieces (and no cutIndexes) when the cutter does not actually
        // cut the target. A polygon is cut when the cutter divides at least one of its parts,
        // including a cutter whose ends lie on the boundary; a polyline is cut where the cutter
        // crosses it. A cutter that only touches, lies inside without dividing, or misses the
        // target produces no cut.
        if (target is IPolygonal ? !target.Intersects(cutter) : !target.Crosses(cutter))
        {
            return Array.Empty<Geometry>();
        }

        if (target is IPolygonal)
        {
            var boundary = target.Boundary;
            var nodedEdges = boundary.Union(cutter);
            var polygonizer = new NetTopologySuite.Operation.Polygonize.Polygonizer();
            polygonizer.Add(nodedEdges);
            // One cut makes a piece per crossing; test them against an indexed target. Every
            // part of the target comes back as at least one face, so only extra faces mean a cut.
            var preparedTarget = PreparedGeometryFactory.Prepare(target);
            var pieces = polygonizer.GetPolygons()
                .Cast<Geometry>()
                .Where(p => preparedTarget.Contains(p.InteriorPoint))
                .ToArray();
            return pieces.Length > target.NumGeometries ? pieces : Array.Empty<Geometry>();
        }

        if (target is ILineal)
        {
            return LineCutter.Cut(target, cutter);
        }

        return Array.Empty<Geometry>();
    }

    private IResult ExecuteTrimExtend(TrimExtendParameters parameters, HonuaTelemetryScope scope)
    {
        // Of the extendHow flags, only the two that keep an end from being extended apply.
        var extendableEnds = ParseExtendableEnds(parameters.ExtendHow);
        var trimLine = ReadGeometry(parameters.TrimExtendToJson);
        var writer = new GeometryWkbWriter();

        // Trimming tests each polyline segment against the trim line and keeps a piece per crossing.
        Geometry ReadChecked(string polylineJson)
        {
            var polyline = ReadGeometry(polylineJson);
            parameters.OverlayBudget.Check(polyline, trimLine);
            return polyline;
        }

        var results = parameters.PolylineJsonStrings
            .Select(polylineJson => parameters.ResultBudget.Add(writer.Write(TrimOrExtend(ReadChecked(polylineJson), trimLine, extendableEnds))))
            .ToList();

        var response = ConvertToResponse(results, parameters.SR, "esriGeometryPolyline");
        GeometryServiceLog.BinaryOperationCompleted(_logger, "trimExtend", results.Count);
        scope.SetSuccess(results.Count);
        return Results.Json(response, GeometryServiceJsonContext.Default.GeometryServiceResponse, contentType: "application/json");
    }

    private static PathEnds ParseExtendableEnds(string? extendHow)
    {
        const int NoExtendAtFrom = 8;
        const int NoExtendAtTo = 16;
        _ = int.TryParse(extendHow, System.Globalization.CultureInfo.InvariantCulture, out var flags);
        return ((flags & NoExtendAtFrom) == 0 ? PathEnds.From : PathEnds.None)
            | ((flags & NoExtendAtTo) == 0 ? PathEnds.To : PathEnds.None);
    }

    // Trims a polyline at its intersection with the trim line, or extends both ends of each
    // path to reach the trim line when they do not currently intersect. A polyline that is
    // neither trimmed nor extended comes back empty.
    // GSR keeps the part to the left of the oriented trim line. Each path is trimmed or
    // extended on its own so no segment joins the end of one path to the start of the next.
    internal static Geometry TrimOrExtend(Geometry polyline, Geometry trimLine, PathEnds extendableEnds = PathEnds.Both)
    {
        if (polyline.Coordinates.Length < 2)
        {
            return polyline;
        }

        if (!polyline.Intersects(trimLine) || trimLine.Coordinates.Length < 2)
        {
            var trimIndex = PathExtender.Index(trimLine);
            var extended = MapPaths(polyline, path => PathExtender.Extend(path, trimIndex, extendableEnds));
            return extended.NumPoints > polyline.NumPoints ? extended : polyline.Factory.CreateLineString();
        }

        var trimmed = MapPaths(polyline, path => TrimToLeftOfLine(trimLine, path.Factory, path.Coordinates));
        var isTrimmed = trimmed.Length < polyline.Length * (1d - 1e-12);
        return isTrimmed ? trimmed : polyline.Factory.CreateLineString();
    }

    private static Geometry MapPaths(Geometry polyline, Func<Geometry, Geometry> mapPath)
    {
        if (polyline.NumGeometries == 1)
        {
            return mapPath(polyline.GetGeometryN(0));
        }

        var paths = new List<LineString>();
        for (var part = 0; part < polyline.NumGeometries; part++)
        {
            var path = polyline.GetGeometryN(part);
            var mapped = path.Coordinates.Length < 2 ? path : mapPath(path);
            for (var piece = 0; piece < mapped.NumGeometries; piece++)
            {
                if (mapped.GetGeometryN(piece) is LineString { IsEmpty: false } line)
                {
                    paths.Add(line);
                }
            }
        }

        return polyline.Factory.CreateMultiLineString(paths.ToArray());
    }

    private static Geometry TrimToLeftOfLine(Geometry trimLine, GeometryFactory factory, Coordinate[] coords)
    {
        var trimCoords = trimLine.Coordinates;
        var kept = new List<List<Coordinate>>();
        var current = new List<Coordinate> { coords[0] };
        for (var i = 1; i < coords.Length; i++)
        {
            var segment = factory.CreateLineString(new[] { coords[i - 1], coords[i] });
            foreach (var cut in CutPointsAlongSegment(segment, trimLine))
            {
                if (SamePoint(cut, current[^1]))
                {
                    continue;
                }

                current.Add(cut);
                if (IsLeftOfTrim(current, trimCoords))
                {
                    kept.Add(current);
                }

                current = [new Coordinate(cut.X, cut.Y)];
            }

            if (!SamePoint(coords[i], current[^1]))
            {
                current.Add(coords[i]);
            }
        }

        if (current.Count >= 2 && IsLeftOfTrim(current, trimCoords))
        {
            kept.Add(current);
        }

        return AssembleKeptPieces(kept, factory);
    }

    private static List<Coordinate> CutPointsAlongSegment(LineString segment, Geometry trimLine)
    {
        var points = new List<Coordinate>();
        AppendCoordinates(segment.Intersection(trimLine), points);
        if (points.Count > 1)
        {
            var origin = segment.GetCoordinateN(0);
            points.Sort((left, right) => DistanceSquared(origin, left).CompareTo(DistanceSquared(origin, right)));
        }

        return points;
    }

    private static double DistanceSquared(Coordinate origin, Coordinate point)
    {
        var dx = point.X - origin.X;
        var dy = point.Y - origin.Y;
        return (dx * dx) + (dy * dy);
    }

    private static bool IsLeftOfTrim(List<Coordinate> piece, Coordinate[] trim)
    {
        if (piece.Count < 2 || trim.Length < 2)
        {
            return false;
        }

        var (origin, destination) = AbuttingTrimSegment(piece, trim);
        for (var i = 1; i < piece.Count; i++)
        {
            var probe = new Coordinate(
                (piece[i - 1].X + piece[i].X) / 2,
                (piece[i - 1].Y + piece[i].Y) / 2);
            var side = NetTopologySuite.Algorithm.Orientation.Index(origin, destination, probe);
            if (side == NetTopologySuite.Algorithm.OrientationIndex.CounterClockwise)
            {
                return true;
            }

            if (side == NetTopologySuite.Algorithm.OrientationIndex.Clockwise)
            {
                return false;
            }
        }

        return false;
    }

    private static (Coordinate Origin, Coordinate Destination) AbuttingTrimSegment(
        List<Coordinate> piece,
        Coordinate[] trim)
    {
        var best = 1;
        var bestDistance = double.MaxValue;
        for (var end = 0; end < 2; end++)
        {
            var point = end == 0 ? piece[0] : piece[^1];
            for (var i = 1; i < trim.Length; i++)
            {
                var distance = new LineSegment(trim[i - 1], trim[i]).Distance(point);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = i;
                }
            }
        }

        return (trim[best - 1], trim[best]);
    }

    private static Geometry AssembleKeptPieces(List<List<Coordinate>> kept, GeometryFactory factory)
    {
        var merged = new List<List<Coordinate>>();
        foreach (var piece in kept)
        {
            if (piece.Count < 2)
            {
                continue;
            }

            if (merged.Count > 0 && SamePoint(merged[^1][^1], piece[0]))
            {
                for (var i = 1; i < piece.Count; i++)
                {
                    merged[^1].Add(piece[i]);
                }
            }
            else
            {
                merged.Add(piece);
            }
        }

        if (merged.Count == 0)
        {
            return factory.CreateLineString();
        }

        if (merged.Count == 1)
        {
            return factory.CreateLineString(merged[0].ToArray());
        }

        var lines = new LineString[merged.Count];
        for (var i = 0; i < merged.Count; i++)
        {
            lines[i] = factory.CreateLineString(merged[i].ToArray());
        }

        return factory.CreateMultiLineString(lines);
    }

    private IResult ExecuteOffset(OffsetParameters parameters, HonuaTelemetryScope scope)
    {
        // OffsetDistance is already in SR native units for uniform-scale CRSs, or in
        // ground meters when MetricConversion.Mode != LocalMetricMode.Native.
        var writer = new GeometryWkbWriter();
        var joinStyle = ResolveOffsetJoinStyle(parameters.OffsetHow);

        var results = parameters.GeometryJsonStrings
            .Select(geomJson => parameters.ResultBudget.Add(writer.Write(GeometryServiceLocalMetricSpace.Transform(
                ReadGeometry(geomJson),
                (parameters.MetricConversion, LocalMetricScaling.EnvelopeCentre),
                part => GeometryServiceOffset.Draw(part, joinStyle, parameters)))))
            .ToList();

        var response = ConvertToResponse(results, parameters.SR, parameters.GeometryType);
        GeometryServiceLog.BinaryOperationCompleted(_logger, "offset", results.Count);
        scope.SetSuccess(results.Count);
        return Results.Json(response, GeometryServiceJsonContext.Default.GeometryServiceResponse, contentType: "application/json");
    }

    private static NetTopologySuite.Operation.Buffer.JoinStyle ResolveOffsetJoinStyle(string? offsetHow)
        => offsetHow?.ToLowerInvariant() switch
        {
            "esrigeometryoffsetbevelled" => NetTopologySuite.Operation.Buffer.JoinStyle.Bevel,
            "esrigeometryoffsetmitered" => NetTopologySuite.Operation.Buffer.JoinStyle.Mitre,
            _ => NetTopologySuite.Operation.Buffer.JoinStyle.Round
        };

    private IResult ExecuteAutoComplete(AutoCompleteParameters parameters, HonuaTelemetryScope scope)
    {
        var factory = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory();
        var inputPolygons = parameters.PolygonJsonStrings.Select(ReadGeometry).ToList();

        var edges = new List<Geometry>();
        edges.AddRange(inputPolygons.Select(polygon => polygon.Boundary));
        edges.AddRange(parameters.PolylineJsonStrings.Select(ReadGeometry));

        // Union all boundary/polyline edges to node them, then polygonize the closed regions.
        parameters.OverlayBudget.Check(edges.ToArray());
        Geometry noded = factory.CreateGeometryCollection(edges.ToArray());
        noded = NetTopologySuite.Operation.Union.UnaryUnionOp.Union(noded);

        var polygonizer = new NetTopologySuite.Operation.Polygonize.Polygonizer();
        polygonizer.Add(noded);

        // Polygonization returns every closed face, which includes faces coincident with the
        // existing input polygons. autoComplete must return ONLY the new gap-filling polygons,
        // so drop faces whose interior falls inside the union of the input polygons.
        IPreparedGeometry? inputUnion = null;
        if (inputPolygons.Count > 0)
        {
            Geometry inputCollection = factory.CreateGeometryCollection(inputPolygons.ToArray());
            inputUnion = PreparedGeometryFactory.Prepare(NetTopologySuite.Operation.Union.UnaryUnionOp.Union(inputCollection));
        }

        var writer = new GeometryWkbWriter();
        var results = new List<byte[]>();
        foreach (var polygon in polygonizer.GetPolygons().Cast<Geometry>())
        {
            if (inputUnion is not null && inputUnion.Covers(polygon.InteriorPoint))
            {
                continue;
            }

            results.Add(parameters.ResultBudget.Add(writer.Write(polygon)));
        }

        var response = ConvertToResponse(results, parameters.SR, "esriGeometryPolygon");
        GeometryServiceLog.BinaryOperationCompleted(_logger, "autoComplete", results.Count);
        scope.SetSuccess(results.Count);
        return Results.Json(response, GeometryServiceJsonContext.Default.GeometryServiceResponse, contentType: "application/json");
    }

    private IResult ExecuteReshape(ReshapeParameters parameters, HonuaTelemetryScope scope)
    {
        var target = ReadGeometry(parameters.TargetJson);
        var reshaper = ReadGeometry(parameters.ReshaperJson);
        parameters.OverlayBudget.Check(target, reshaper);
        var reshaped = ReshapeGeometry(target, reshaper);

        var reshapedWkb = parameters.ResultBudget.Add(new GeometryWkbWriter().Write(reshaped));
        var geometryElement = _geometryConverter.ConvertWkbToGeoServicesGeometry(reshapedWkb, parameters.SR);
        var response = new GeometryServiceGeometryResponse { Geometry = geometryElement };
        GeometryServiceLog.BinaryOperationCompleted(_logger, "reshape", 1);
        scope.SetSuccess(1);
        return Results.Json(response, GeometryServiceJsonContext.Default.GeometryServiceGeometryResponse, contentType: "application/json");
    }

    // Reshapes a polygon or polyline using a reshaper line. The reshaper must cross the
    // target; the boundary between the reshaper's first and last crossings is replaced
    // by the reshaper.
    internal static Geometry ReshapeGeometry(Geometry target, Geometry reshaper)
    {
        if (target is Polygon polygon)
        {
            return ReshapePolygon(polygon, reshaper);
        }

        if (target is MultiPolygon multiPolygon)
        {
            return ReshapeMultiPolygon(multiPolygon, reshaper);
        }

        if (target is ILineal)
        {
            return ReshapeLine(target, reshaper);
        }

        return target;
    }

    // Keep the target before the first crossing, splice in the reshaper oriented from
    // that crossing to the last, then keep the target after the last crossing.
    // Fewer than two crossings leaves the target unchanged.
    private static Geometry ReshapeLine(Geometry target, Geometry reshaper)
    {
        if (reshaper is not ILineal || reshaper.IsEmpty)
        {
            return target;
        }

        if (target is MultiLineString multiLine)
        {
            var parts = new LineString[multiLine.NumGeometries];
            var changed = false;
            for (var i = 0; i < parts.Length; i++)
            {
                var part = (LineString)multiLine.GetGeometryN(i);
                var reshaped = ReshapeLineString(part, reshaper);
                parts[i] = reshaped;
                changed |= !ReferenceEquals(reshaped, part);
            }

            return changed ? multiLine.Factory.CreateMultiLineString(parts) : target;
        }

        return target is LineString line ? ReshapeLineString(line, reshaper) : target;
    }

    private const int MaxReshapeCrossings = 2_000;

    private static LineString ReshapeLineString(LineString line, Geometry reshaper)
    {
        if (line.NumPoints < 2 || !line.Intersects(reshaper))
        {
            return line;
        }

        var lineIndexed = new LengthIndexedLine(line);
        var reshaperIndexed = new LengthIndexedLine(reshaper);
        var lineEpsilon = RingIndexEpsilon(line.Length);
        var crossings = BuildSortedReshapeCrossings(new ReshapeCrossingRequest
        {
            Line = line,
            Reshaper = reshaper,
            LineIndexed = lineIndexed,
            ReshaperIndexed = reshaperIndexed,
            LineEpsilon = lineEpsilon
        });
        if (crossings.Count < 2 || NumericTolerance.NearlyEqual(crossings[0].LineIndex, crossings[^1].LineIndex, lineEpsilon))
        {
            return line;
        }

        var head = LineCoordinates(lineIndexed.ExtractLine(lineIndexed.StartIndex, crossings[0].LineIndex));
        var splice = LineCoordinates(reshaperIndexed.ExtractLine(crossings[0].ReshaperIndex, crossings[^1].ReshaperIndex));
        var tail = LineCoordinates(lineIndexed.ExtractLine(crossings[^1].LineIndex, lineIndexed.EndIndex));
        var coordinates = CollapseAdjacentPoints(AppendChain(AppendChain(head, splice), tail));
        return coordinates.Count < 2 ? line : line.Factory.CreateLineString(coordinates.ToArray());
    }

    private readonly record struct ReshapeCrossingRequest
    {
        public required LineString Line { get; init; }
        public required Geometry Reshaper { get; init; }
        public required LengthIndexedLine LineIndexed { get; init; }
        public required LengthIndexedLine ReshaperIndexed { get; init; }
        public required double LineEpsilon { get; init; }
    }

    private static List<(double LineIndex, double ReshaperIndex)> BuildSortedReshapeCrossings(ReshapeCrossingRequest request)
    {
        var points = new List<Coordinate>();
        AppendCoordinates(request.Line.Intersection(request.Reshaper), points);
        if (points.Count > MaxReshapeCrossings)
        {
            throw new GeometryServiceLimitException(
                $"The reshaper crosses this line in more than {MaxReshapeCrossings} places. Send a simpler reshaper or target geometry.");
        }

        var raw = points.ConvertAll(point => (
            LineIndex: request.LineIndexed.Project(point),
            ReshaperIndex: request.ReshaperIndexed.Project(point)));
        raw.Sort(static (left, right) => left.LineIndex.CompareTo(right.LineIndex));
        var unique = new List<(double LineIndex, double ReshaperIndex)>(raw.Count);
        foreach (var crossing in raw)
        {
            if (unique.Count == 0 || !NumericTolerance.NearlyEqual(unique[^1].LineIndex, crossing.LineIndex, request.LineEpsilon))
            {
                unique.Add(crossing);
            }
        }

        return unique;
    }

    private static List<Coordinate> CollapseAdjacentPoints(List<Coordinate> combined)
    {
        var coordinates = new List<Coordinate>(combined.Count);
        foreach (var coordinate in combined)
        {
            if (coordinates.Count == 0 || !SamePoint(coordinates[^1], coordinate))
            {
                coordinates.Add(coordinate);
            }
        }

        return coordinates;
    }

    // GSR preserves the longest portion of the original ring between the reshaper's
    // first and last boundary crossings and replaces the shorter portion. An outward
    // reshaper therefore adds its lobe, and an inward one removes the bite on the
    // shorter boundary even when that bite is the larger face. Reshaper
    // orientation is not consulted.
    private static Geometry ReshapePolygon(Polygon polygon, Geometry reshaper)
    {
        if (reshaper is not ILineal || reshaper.IsEmpty || NumericTolerance.IsEffectivelyZero(polygon.Length))
        {
            return polygon;
        }

        var shell = polygon.ExteriorRing;
        if (!shell.Intersects(reshaper))
        {
            return polygon;
        }

        var perimeter = shell.Length;
        var boundaryIndexed = new LengthIndexedLine(shell);
        var reshaperIndexed = new LengthIndexedLine(reshaper);
        var crossings = CollectRingCrossings(shell, reshaper, boundaryIndexed, reshaperIndexed, perimeter);
        if (crossings.Count < 2)
        {
            return polygon;
        }

        crossings.Sort(static (left, right) => left.ReshaperIndex.CompareTo(right.ReshaperIndex));
        var first = crossings[0];
        var last = crossings[^1];
        var indexEpsilon = RingIndexEpsilon(perimeter);
        if (NumericTolerance.NearlyEqual(first.BoundaryIndex, last.BoundaryIndex, indexEpsilon)
            || NumericTolerance.NearlyEqual(first.ReshaperIndex, last.ReshaperIndex, RingIndexEpsilon(reshaper.Length)))
        {
            return polygon;
        }

        Coordinate[] preserved;
        Coordinate[] splice;
        var forward = ForwardRingLength(first.BoundaryIndex, last.BoundaryIndex, perimeter);
        if (forward >= perimeter - forward)
        {
            preserved = ExtractRingForward(boundaryIndexed, first.BoundaryIndex, last.BoundaryIndex, perimeter);
            splice = LineCoordinates(reshaperIndexed.ExtractLine(last.ReshaperIndex, first.ReshaperIndex));
        }
        else
        {
            preserved = ExtractRingForward(boundaryIndexed, last.BoundaryIndex, first.BoundaryIndex, perimeter);
            splice = LineCoordinates(reshaperIndexed.ExtractLine(first.ReshaperIndex, last.ReshaperIndex));
        }

        var ringCoordinates = CloseRing(AppendChain(preserved, splice));
        if (ringCoordinates.Length < 4)
        {
            return polygon;
        }

        LinearRing ring;
        try
        {
            ring = polygon.Factory.CreateLinearRing(ringCoordinates);
        }
        catch (ArgumentException)
        {
            return polygon;
        }

        return RebuildPolygon(polygon, ring);
    }

    private static MultiPolygon ReshapeMultiPolygon(MultiPolygon multiPolygon, Geometry reshaper)
    {
        var parts = new List<Polygon>(multiPolygon.NumGeometries);
        var changed = false;
        for (var i = 0; i < multiPolygon.NumGeometries; i++)
        {
            var part = (Polygon)multiPolygon.GetGeometryN(i);
            if (!changed && part.ExteriorRing.Intersects(reshaper))
            {
                var reshaped = ReshapePolygon(part, reshaper);
                changed = !ReferenceEquals(reshaped, part);
                for (var piece = 0; piece < reshaped.NumGeometries; piece++)
                {
                    if (reshaped.GetGeometryN(piece) is Polygon { IsEmpty: false } polygon)
                    {
                        parts.Add(polygon);
                    }
                }

                continue;
            }

            parts.Add(part);
        }

        return changed ? multiPolygon.Factory.CreateMultiPolygon(parts.ToArray()) : multiPolygon;
    }

    private readonly record struct RingCrossing(double BoundaryIndex, double ReshaperIndex);

    private static List<RingCrossing> CollectRingCrossings(
        Geometry shell,
        Geometry reshaper,
        LengthIndexedLine boundaryIndexed,
        LengthIndexedLine reshaperIndexed,
        double perimeter)
    {
        var points = new List<Coordinate>();
        AppendCoordinates(shell.Intersection(reshaper), points);
        var crossings = new List<RingCrossing>();
        var boundaryEpsilon = RingIndexEpsilon(perimeter);
        var reshaperEpsilon = RingIndexEpsilon(reshaper.Length);
        foreach (var point in points)
        {
            var boundaryIndex = NormalizeRingIndex(boundaryIndexed.Project(point), perimeter);
            var reshaperIndex = reshaperIndexed.Project(point);
            var duplicate = false;
            foreach (var existing in crossings)
            {
                if (NumericTolerance.NearlyEqual(existing.BoundaryIndex, boundaryIndex, boundaryEpsilon)
                    && NumericTolerance.NearlyEqual(existing.ReshaperIndex, reshaperIndex, reshaperEpsilon))
                {
                    duplicate = true;
                    break;
                }
            }

            if (!duplicate)
            {
                crossings.Add(new RingCrossing(boundaryIndex, reshaperIndex));
            }
        }

        return crossings;
    }

    private static double ForwardRingLength(double from, double to, double length)
    {
        from = NormalizeRingIndex(from, length);
        to = NormalizeRingIndex(to, length);
        return to >= from ? to - from : (length - from) + to;
    }

    private static Coordinate[] ExtractRingForward(LengthIndexedLine indexed, double from, double to, double length)
    {
        from = NormalizeRingIndex(from, length);
        to = NormalizeRingIndex(to, length);
        if (to > from)
        {
            return LineCoordinates(indexed.ExtractLine(from, to));
        }

        var head = LineCoordinates(indexed.ExtractLine(from, length));
        if (NumericTolerance.IsEffectivelyZero(to))
        {
            return head;
        }

        return AppendChain(head, LineCoordinates(indexed.ExtractLine(0, to))).ToArray();
    }

    private static double NormalizeRingIndex(double index, double length)
    {
        if (length <= 0)
        {
            return 0;
        }

        var epsilon = RingIndexEpsilon(length);
        if (index <= epsilon || length - index <= epsilon)
        {
            return 0;
        }

        return index;
    }

    private static double RingIndexEpsilon(double length)
        => Math.Max(1e-8, length * 1e-10);

    // Holes inside the new shell are kept, holes the new shell crosses are cut out of it,
    // and holes left outside it are dropped.
    private static Geometry RebuildPolygon(Polygon polygon, LinearRing shell)
    {
        var factory = polygon.Factory;
        if (polygon.NumInteriorRings == 0)
        {
            return factory.CreatePolygon(shell);
        }

        var shellPolygon = factory.CreatePolygon(shell);
        var enclosedHoles = new List<LinearRing>();
        var crossedHoles = new List<Polygon>();
        for (var i = 0; i < polygon.NumInteriorRings; i++)
        {
            var hole = (LinearRing)polygon.GetInteriorRingN(i);
            if (shellPolygon.Covers(hole))
            {
                enclosedHoles.Add(hole);
            }
            else if (shellPolygon.Intersects(hole))
            {
                crossedHoles.Add(factory.CreatePolygon(hole));
            }
        }

        Geometry rebuilt = enclosedHoles.Count == 0
            ? shellPolygon
            : factory.CreatePolygon(shell, enclosedHoles.ToArray());
        foreach (var hole in crossedHoles)
        {
            rebuilt = rebuilt.Difference(hole);
        }

        return rebuilt;
    }

    private static void AppendCoordinates(Geometry geometry, List<Coordinate> points)
    {
        if (geometry.IsEmpty)
        {
            return;
        }

        if (geometry is GeometryCollection collection)
        {
            for (var i = 0; i < collection.NumGeometries; i++)
            {
                AppendCoordinates(collection.GetGeometryN(i), points);
            }

            return;
        }

        foreach (var coordinate in geometry.Coordinates)
        {
            if (double.IsFinite(coordinate.X) && double.IsFinite(coordinate.Y))
            {
                points.Add(coordinate);
            }
        }
    }

    private static Coordinate[] LineCoordinates(Geometry geometry)
        => geometry.IsEmpty ? Array.Empty<Coordinate>() : geometry.Coordinates;

    private static List<Coordinate> AppendChain(IReadOnlyList<Coordinate> head, Coordinate[] tail)
    {
        var combined = new List<Coordinate>(head.Count + tail.Length);
        combined.AddRange(head);
        var start = combined.Count > 0 && tail.Length > 0 && SamePoint(combined[^1], tail[0]) ? 1 : 0;
        for (var i = start; i < tail.Length; i++)
        {
            combined.Add(tail[i]);
        }

        return combined;
    }

    private static Coordinate[] CloseRing(List<Coordinate> coordinates)
    {
        var cleaned = new List<Coordinate>(coordinates.Count + 1);
        foreach (var coordinate in coordinates)
        {
            if (cleaned.Count == 0 || !SamePoint(cleaned[^1], coordinate))
            {
                cleaned.Add(coordinate);
            }
        }

        if (cleaned.Count == 0)
        {
            return Array.Empty<Coordinate>();
        }

        if (!SamePoint(cleaned[0], cleaned[^1]))
        {
            cleaned.Add(new Coordinate(cleaned[0].X, cleaned[0].Y));
        }
        else
        {
            cleaned[^1] = new Coordinate(cleaned[0].X, cleaned[0].Y);
        }

        return cleaned.ToArray();
    }

    private static bool SamePoint(Coordinate left, Coordinate right)
        => NumericTolerance.NearlyEqual(left.X, right.X, 1e-8)
            && NumericTolerance.NearlyEqual(left.Y, right.Y, 1e-8);

    private bool TryGeographicGeometryEnvelope(
        string[] geometryJson,
        int srid,
        out double west,
        out double south,
        out double east,
        out double north)
    {
        west = south = east = north = 0;
        if (!GeographicSridClassifier.IsGeographicSrid(srid) || geometryJson.Length == 0)
        {
            return false;
        }

        var any = false;
        var minX = 0d;
        var minY = 0d;
        var maxX = 0d;
        var maxY = 0d;
        foreach (var json in geometryJson)
        {
            Geometry geometry;
            try
            {
                geometry = ReadGeometry(json);
            }
            catch (ArgumentException)
            {
                return false;
            }

            var envelope = geometry.EnvelopeInternal;
            if (envelope.IsNull)
            {
                continue;
            }

            if (!any)
            {
                minX = envelope.MinX;
                minY = envelope.MinY;
                maxX = envelope.MaxX;
                maxY = envelope.MaxY;
                any = true;
                continue;
            }

            minX = Math.Min(minX, envelope.MinX);
            minY = Math.Min(minY, envelope.MinY);
            maxX = Math.Max(maxX, envelope.MaxX);
            maxY = Math.Max(maxY, envelope.MaxY);
        }

        if (!any)
        {
            return false;
        }

        west = minX;
        south = minY;
        east = maxX;
        north = maxY;
        return true;
    }

    private IResult ExecuteFindTransformations(
        FindTransformationsParameters parameters,
        Core.Features.Infrastructure.Crs.IDatumTransformationCatalog datumCatalog,
        HonuaTelemetryScope scope)
    {
        GeometryServiceTransformation[] transformations = [];
        if (parameters.NumOfResults != 0 &&
            datumCatalog.TryGetDefault(parameters.InSR, parameters.OutSR, out var selection) &&
            selection.Wkid is { } wkid)
        {
            var transformation = new GeometryServiceTransformation { Wkid = wkid, LatestWkid = wkid, Name = selection.Name };
            transformations = [selection.TransformForward ? transformation : Reversed(transformation)];
        }

        var response = new GeometryServiceFindTransformationsResponse
        {
            Transformations = transformations
        };
        GeometryServiceLog.BinaryOperationCompleted(_logger, "findTransformations", transformations.Length);
        scope.SetSuccess(transformations.Length);
        return Results.Json(
            response,
            GeometryServiceJsonContext.Default.GeometryServiceFindTransformationsResponse,
            contentType: "application/json");
    }

    // A bare transformation is applied forward, so one applied in reverse is listed as a composite.
    private static GeometryServiceTransformation Reversed(GeometryServiceTransformation transformation)
        => new()
        {
            GeoTransforms =
            [
                new GeometryServiceTransformationStep
                {
                    Wkid = transformation.Wkid,
                    LatestWkid = transformation.LatestWkid,
                    Name = transformation.Name,
                    TransformForward = false
                }
            ]
        };

    private async Task<IResult> ExecuteDistanceAsync(
        DistanceParameters parameters,
        MeasurementSpatialContext spatialContext,
        HonuaTelemetryScope scope,
        CancellationToken ct)
    {
        var geometry1 = ReadGeometry(parameters.Geometry1Json);
        var geometry2 = ReadGeometry(parameters.Geometry2Json);

        double distance;
        if (parameters.CalculationType == MeasurementCalculationType.Planar)
        {
            distance = ConvertPlanarLengthFromNativeUnits(GeometryDistance.Between(geometry1, geometry2, parameters.Comparisons), spatialContext, parameters.DistanceUnit);
        }
        else
        {
            var (wkb1, wkb2) = parameters.CalculationType == MeasurementCalculationType.PreserveShape
                ? SampleShapes((geometry1, geometry2), spatialContext, parameters.VertexBudget)
                : (new GeometryWkbWriter().Write(geometry1), new GeometryWkbWriter().Write(geometry2));
            var meters = await _operationService.DistanceAsync(wkb1, wkb2, parameters.SR, ct).ConfigureAwait(false);
            distance = meters / GroundLengthUnitMeters(parameters.DistanceUnit, spatialContext);
        }

        if (!double.IsFinite(distance))
        {
            throw new ArgumentException("Computed distance is not finite.");
        }

        var response = new GeometryServiceDistanceResponse { Distance = distance };
        GeometryServiceLog.MeasurementOperationCompleted(_logger, "distance", 1);
        scope.SetSuccess(1);
        return Results.Json(response, GeometryServiceJsonContext.Default.GeometryServiceDistanceResponse, contentType: "application/json");
    }

    // A ground distance compares each segment of one geometry with each segment of the other.
    private static (byte[] First, byte[] Second) SampleShapes(
        (Geometry First, Geometry Second) geometries,
        MeasurementSpatialContext spatialContext,
        GeometryServiceVertexBudget vertexBudget)
    {
        double SampledVertices(Geometry geometry)
            => geometry.NumPoints
                + EstimateDensifiedVertices(geometry.Length, ResolvePreserveShapeSpacingNative(geometry, spatialContext), 1d);

        if (SampledVertices(geometries.First) * SampledVertices(geometries.Second) > MaxSampledDistancePairs)
        {
            throw new GeometryServiceLimitException(
                "The geometries are too detailed for calculationType=preserveShape. Use calculationType=geodesic or send simpler geometries.");
        }

        return (
            DensifyInRequestCrs(geometries.First, spatialContext, vertexBudget),
            DensifyInRequestCrs(geometries.Second, spatialContext, vertexBudget));
    }

    // Without a unit a ground length is in the unit of a projected CRS, or in meters on a geographic one.
    private static double GroundLengthUnitMeters(string? unit, MeasurementSpatialContext spatialContext)
    {
        if (!string.IsNullOrWhiteSpace(unit))
        {
            return GeometryServiceRequestParser.GetUnitMultiplier(unit);
        }

        return spatialContext.IsGeographic ? 1d : spatialContext.MetersPerNativeUnit;
    }

    private IResult ExecuteRelation(RelationParameters parameters, HonuaTelemetryScope scope, CancellationToken ct)
    {
        var geometries1 = new Geometry[parameters.Geometries1Json.Length];
        for (var i = 0; i < geometries1.Length; i++)
        {
            geometries1[i] = ReadGeometry(parameters.Geometries1Json[i]);
        }

        var geometries2 = new Geometry[parameters.Geometries2Json.Length];
        for (var j = 0; j < geometries2.Length; j++)
        {
            geometries2[j] = ReadGeometry(parameters.Geometries2Json[j]);
        }

        parameters.OverlayBudget.CheckRequestVertices(geometries1);
        parameters.OverlayBudget.CheckRequestVertices(geometries2);

        var matches = new List<GeometryServiceRelationPair>();
        for (var i = 0; i < geometries1.Length; i++)
        {
            // Synchronous NTS work cannot be interrupted by the limits timeout token on
            // its own; check per row so the request thread is actually released when the
            // configured request timeout fires.
            ct.ThrowIfCancellationRequested();
            for (var j = 0; j < geometries2.Length; j++)
            {
                ct.ThrowIfCancellationRequested();
                parameters.OverlayBudget.CheckCumulative(geometries1[i], geometries2[j]);
                if (EvaluateRelation(parameters.Relation, parameters.RelationParam, geometries1[i], geometries2[j]))
                {
                    matches.Add(new GeometryServiceRelationPair { Geometry1Index = i, Geometry2Index = j });
                }
            }
        }

        var response = new GeometryServiceRelationResponse { Relations = matches.ToArray() };
        GeometryServiceLog.BinaryOperationCompleted(_logger, "relation", matches.Count);
        scope.SetSuccess(matches.Count);
        return Results.Json(response, GeometryServiceJsonContext.Default.GeometryServiceRelationResponse, contentType: "application/json");
    }

    private async Task<IResult> ExecuteDensifyAsync(
        DensifyParameters parameters,
        MeasurementSpatialContext spatialContext,
        HonuaTelemetryScope scope,
        CancellationToken ct)
    {
        var writer = new GeometryWkbWriter();
        var densified = new List<byte[]>(parameters.GeometryJsonStrings.Length);
        for (var i = 0; i < parameters.GeometryJsonStrings.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var geometry = ReadGeometry(parameters.GeometryJsonStrings[i]);
            // NTS and geography segmentize add about one vertex per maxSegmentLength of line,
            // so the output size follows length and spacing, not request size. The whole
            // request is checked against the budget before any geometry is densified.
            // maxSegmentLength is already validated > 0 / finite.
            if (!parameters.VertexBudget.TryReserve(EstimateDensifiedVertices(
                    geometry.Length,
                    parameters.MaxSegmentLength,
                    parameters.Geodesic ? spatialContext.MetersPerNativeUnit : 1d)))
            {
                throw new GeometryServiceLimitException(
                    "maxSegmentLength is too small for these geometries: the result would pass the vertex limit. Use a larger maxSegmentLength or send fewer geometries.");
            }
        }

        // Reparse one geometry at a time after the whole request passes preflight.
        // Retaining every expanded NTS geometry here multiplies peak request memory.
        foreach (var geometryJson in parameters.GeometryJsonStrings)
        {
            ct.ThrowIfCancellationRequested();
            var geometry = ReadGeometry(geometryJson);
            if (parameters.Geodesic)
            {
                var geodesic = await _operationService.SegmentizeGeodesicAsync(
                    writer.Write(geometry),
                    parameters.SR,
                    parameters.MaxSegmentLength,
                    ct).ConfigureAwait(false);
                densified.Add(parameters.ResultBudget.Add(geodesic));
                continue;
            }

            var result = NetTopologySuite.Densify.Densifier.Densify(geometry, parameters.MaxSegmentLength);
            densified.Add(parameters.ResultBudget.Add(writer.Write(result)));
        }

        var response = ConvertToResponse(densified, parameters.SR, parameters.GeometryType);
        GeometryServiceLog.SimplifyOperationCompleted(_logger, parameters.GeometryJsonStrings.Length);
        scope.SetSuccess(densified.Count);
        return Results.Json(response, GeometryServiceJsonContext.Default.GeometryServiceResponse, contentType: "application/json");
    }

    private IResult ExecuteConvexHull(ConvexHullParameters parameters, HonuaTelemetryScope scope)
    {
        var factory = NetTopologySuite.NtsGeometryServices.Instance.CreateGeometryFactory();
        var geometries = new Geometry[parameters.GeometryJsonStrings.Length];
        for (var i = 0; i < geometries.Length; i++)
        {
            geometries[i] = ReadGeometry(parameters.GeometryJsonStrings[i]);
        }

        // convexHull computes a single hull over the union of all input geometries.
        var combined = geometries.Length == 1
            ? geometries[0]
            : factory.CreateGeometryCollection(geometries);
        var hull = combined.ConvexHull();
        var hullWkb = parameters.ResultBudget.Add(new GeometryWkbWriter().Write(hull));
        var hullElement = _geometryConverter.ConvertWkbToGeoServicesGeometry(hullWkb, parameters.SR);

        var response = new GeometryServiceGeometryResponse { Geometry = hullElement };
        GeometryServiceLog.BinaryOperationCompleted(_logger, "convexHull", parameters.GeometryJsonStrings.Length);
        scope.SetSuccess(1);
        return Results.Json(response, GeometryServiceJsonContext.Default.GeometryServiceGeometryResponse, contentType: "application/json");
    }

    private IResult ExecuteGeneralize(GeneralizeParameters parameters, HonuaTelemetryScope scope)
    {
        var writer = new GeometryWkbWriter();
        var generalized = parameters.GeometryJsonStrings
            .Select(geomJson => parameters.ResultBudget.Add(writer.Write(Generalize(ReadGeometry(geomJson), parameters))))
            .ToList();

        var response = ConvertToResponse(generalized, parameters.SR, parameters.GeometryType);
        GeometryServiceLog.SimplifyOperationCompleted(_logger, parameters.GeometryJsonStrings.Length);
        scope.SetSuccess(generalized.Count);
        return Results.Json(response, GeometryServiceJsonContext.Default.GeometryServiceResponse, contentType: "application/json");
    }

    // The simplifier repairs a polygon it made invalid with a zero-width buffer, which nodes it;
    // lines are simplified without a repair.
    private static Geometry Generalize(Geometry geometry, GeneralizeParameters parameters)
    {
        parameters.OverlayBudget.Check([.. NetTopologySuite.Geometries.Utilities.PolygonExtracter.GetPolygons(geometry)]);
        return GeometryServiceLocalMetricSpace.Transform(
            geometry,
            (parameters.MetricConversion, LocalMetricScaling.LargestInEnvelope),
            part => SimplifyLines(part, parameters));
    }

    private static Geometry SimplifyLines(Geometry geometry, GeneralizeParameters parameters)
    {
        try
        {
            return LineSimplification.Simplify(geometry, parameters.MaxDeviation, parameters.LineBudget);
        }
        catch (LineSimplificationLimitException)
        {
            throw new GeometryServiceLimitException(
                $"Generalizing these geometries needs more than {MaxGeneralizeDistanceChecks} distance checks. Send fewer vertices or raise maxDeviation.");
        }
    }

    private IResult ExecuteLabelPoints(LabelPointsParameters parameters, HonuaTelemetryScope scope)
    {
        var writer = new GeometryWkbWriter();
        // InteriorPoint is guaranteed to lie inside the polygon, matching the
        // semantics GSR uses for label placement points.
        var points = parameters.GeometryJsonStrings
            .Select(geomJson => parameters.ResultBudget.Add(writer.Write(ReadGeometry(geomJson).InteriorPoint)))
            .ToList();

        // The GSR /labelPoints operation returns the result points under a
        // `labelPoints` key (not the generic `geometries` array). Emitting the
        // array shape made the GSR client SDKs read labelPoints ->
        // undefined and return [].
        var labelPointElements = new JsonElement[points.Count];
        for (var i = 0; i < points.Count; i++)
        {
            labelPointElements[i] = _geometryConverter.ConvertWkbToGeoServicesGeometry(points[i], parameters.SR);
        }

        var response = new GeometryServiceLabelPointsResponse { LabelPoints = labelPointElements };
        GeometryServiceLog.BinaryOperationCompleted(_logger, "labelPoints", points.Count);
        scope.SetSuccess(points.Count);
        return Results.Json(response, GeometryServiceJsonContext.Default.GeometryServiceLabelPointsResponse, contentType: "application/json");
    }

    private Geometry ReadGeometry(string geometryJson)
    {
        var wkb = _geometryConverter.ConvertGeoServicesJsonToWkb(geometryJson);
        return new WKBReader().Read(wkb);
    }

    private static (double Value, string? Error) ParseRequiredPositiveDouble(string? raw, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (0, $"Parameter '{parameterName}' is required.");
        }

        if (!double.TryParse(raw.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value)
            || double.IsNaN(value) || double.IsInfinity(value) || value <= 0)
        {
            return (0, $"Parameter '{parameterName}' must be a positive number.");
        }

        return (value, null);
    }

    private static bool RelationRequiresRelationParam(string relation)
        => string.Equals(relation, "esriGeometryRelationRelation", StringComparison.OrdinalIgnoreCase);

    private static bool IsSupportedRelation(string relation)
        => relation.ToLowerInvariant() switch
        {
            "esrigeometryrelationcross" => true,
            "esrigeometryrelationdisjoint" => true,
            "esrigeometryrelationin" => true,
            "esrigeometryrelationinteriorintersection" => true,
            "esrigeometryrelationintersection" => true,
            "esrigeometryrelationlinetouch" => true,
            "esrigeometryrelationoverlap" => true,
            "esrigeometryrelationpointtouch" => true,
            "esrigeometryrelationtouch" => true,
            "esrigeometryrelationwithin" => true,
            "esrigeometryrelationrelation" => true,
            _ => false
        };

    private static bool EvaluateRelation(string relation, string? relationParam, Geometry geometry1, Geometry geometry2)
        => relation.ToLowerInvariant() switch
        {
            "esrigeometryrelationcross" => geometry1.Crosses(geometry2),
            "esrigeometryrelationdisjoint" => geometry1.Disjoint(geometry2),
            "esrigeometryrelationin" => geometry1.Within(geometry2),
            "esrigeometryrelationwithin" => geometry1.Within(geometry2),
            "esrigeometryrelationinteriorintersection" => geometry1.Relate(geometry2, "T********"),
            "esrigeometryrelationintersection" => geometry1.Intersects(geometry2),
            "esrigeometryrelationoverlap" => geometry1.Overlaps(geometry2),
            "esrigeometryrelationtouch" => geometry1.Touches(geometry2),
            // lineTouch: interiors disjoint and boundaries meet in a 1-dimensional (line) set.
            // "F***T****" also matched 0-dimensional corner-point boundary touches; "F***1****"
            // requires boundary∩boundary to be a curve.
            "esrigeometryrelationlinetouch" => geometry1.Relate(geometry2, "F***1****"),
            // pointTouch: interiors disjoint and boundaries meet in a 0-dimensional (point) set.
            // "FT*******" only constrained interior∩interior and interior∩boundary, matching edge
            // touches too; "F***0****" requires a point-dimensional boundary touch.
            "esrigeometryrelationpointtouch" => geometry1.Relate(geometry2, "F***0****"),
            "esrigeometryrelationrelation" => geometry1.Relate(geometry2, relationParam!),
            _ => false
        };

    private async Task<IResult> ExecuteBufferAsync(BufferParameters parameters, HonuaTelemetryScope scope, CancellationToken ct)
    {
        // Buffer in bufferSR ?? outSR ?? inSR, then project to outSR ?? bufferSR ?? inSR.
        var bufferSrid = parameters.BufferSR ?? parameters.OutSR ?? parameters.InSR;
        var outputSrid = parameters.OutSR ?? parameters.BufferSR ?? parameters.InSR;
        var bufferedGeometries = new List<byte[]>();
        var inputWkbs = parameters.GeometryJsonStrings.Select(_geometryConverter.ConvertGeoServicesJsonToWkb).ToArray();

        // Each distance buffers every geometry again. The inputs times the distances estimates
        // what the request builds; refuse before any buffer when that estimate is past the budget.
        // Each result is counted as it is built as well.
        if (!parameters.ResultBudget.Fits(inputWkbs.Sum(static wkb => (long)wkb.Length) * parameters.Distances.Length))
        {
            throw new GeometryServiceLimitException(GeometryServiceResultBudget.RefusalMessage);
        }

        var executionSrid = parameters.Geodesic ? 4326 : bufferSrid;
        var bufferPlanes = new BufferPlane?[inputWkbs.Length];

        foreach (var requestedDistance in parameters.Distances)
        {
            var distance = requestedDistance * parameters.DistanceUnitToMetersFactor;
            if (!double.IsFinite(distance))
            {
                throw new ArgumentException("Buffer distance overflows after unit conversion.");
            }

            var bufferedAtDistance = new List<byte[]>(inputWkbs.Length);

            for (var i = 0; i < inputWkbs.Length; i++)
            {
                var wkb = inputWkbs[i];
                if (executionSrid != parameters.InSR)
                {
                    wkb = await _operationService.ProjectAsync(wkb, parameters.InSR, executionSrid, ct).ConfigureAwait(false);
                }

                var plane = bufferPlanes[i] ??= await _operationService
                    .ProjectToBufferPlaneAsync(wkb, executionSrid, ct)
                    .ConfigureAwait(false);
                parameters.OverlayBudget.CheckBuffer(plane.Wkb, distance / plane.MetersPerUnit);

                var result = await _operationService.BufferAsync(
                    wkb,
                    executionSrid,
                    distance,
                    parameters.Geodesic,
                    ct).ConfigureAwait(false);

                if (executionSrid != outputSrid)
                {
                    result = await _operationService.ProjectAsync(result, executionSrid, outputSrid, ct).ConfigureAwait(false);
                }

                bufferedAtDistance.Add(parameters.ResultBudget.Add(result));
            }

            if (parameters.UnionResults && bufferedAtDistance.Count > 1)
            {
                parameters.OverlayBudget.Check(bufferedAtDistance.ToArray());
            }

            if (parameters.UnionResults)
            {
                var unionResult = bufferedAtDistance.Count == 1
                    ? bufferedAtDistance[0]
                    : parameters.ResultBudget.Add(await _operationService.UnionAsync(
                        bufferedAtDistance.ToArray(),
                        outputSrid,
                        ct).ConfigureAwait(false));
                bufferedGeometries.Add(unionResult);
                continue;
            }

            bufferedGeometries.AddRange(bufferedAtDistance);
        }

        var response = ConvertToResponse(bufferedGeometries, outputSrid, "esriGeometryPolygon");
        GeometryServiceLog.BufferOperationCompleted(
            _logger, parameters.GeometryJsonStrings.Length, parameters.Distances[0], parameters.Geodesic);
        scope.SetSuccess(bufferedGeometries.Count);
        return Results.Json(response, GeometryServiceJsonContext.Default.GeometryServiceResponse, contentType: "application/json");
    }

    private async Task<IResult> ExecuteSimplifyAsync(SimplifyParameters parameters, HonuaTelemetryScope scope, CancellationToken ct)
    {
        var simplifiedGeometries = new List<byte[]>();

        foreach (var geomJson in parameters.GeometryJsonStrings)
        {
            var wkb = _geometryConverter.ConvertGeoServicesJsonToWkb(geomJson);
            parameters.OverlayBudget.Check(wkb);
            var result = await _operationService.MakeValidAsync(wkb, parameters.SR, ct).ConfigureAwait(false);
            simplifiedGeometries.Add(parameters.ResultBudget.Add(result));
        }

        var response = ConvertToResponse(simplifiedGeometries, parameters.SR, parameters.GeometryType);
        GeometryServiceLog.SimplifyOperationCompleted(_logger, parameters.GeometryJsonStrings.Length);
        scope.SetSuccess(simplifiedGeometries.Count);
        return Results.Json(response, GeometryServiceJsonContext.Default.GeometryServiceResponse, contentType: "application/json");
    }

    private async Task<IResult> ExecuteProjectAsync(ProjectParameters parameters, HonuaTelemetryScope scope, CancellationToken ct)
    {
        var projectedGeometries = new List<byte[]>();

        foreach (var geomJson in parameters.GeometryJsonStrings)
        {
            var wkb = _geometryConverter.ConvertGeoServicesJsonToWkb(geomJson);
            var result = await _operationService.ProjectAsync(
                wkb,
                parameters.InSR,
                parameters.OutSR,
                parameters.DatumTransformation,
                ct).ConfigureAwait(false);
            projectedGeometries.Add(parameters.ResultBudget.Add(result));
        }

        var response = ConvertToResponse(projectedGeometries, parameters.OutSR, parameters.GeometryType);
        GeometryServiceLog.ProjectOperationCompleted(_logger, parameters.GeometryJsonStrings.Length, parameters.InSR, parameters.OutSR);
        scope.SetSuccess(projectedGeometries.Count);
        return Results.Json(response, GeometryServiceJsonContext.Default.GeometryServiceResponse, contentType: "application/json");
    }

    private async Task<IResult> ExecuteUnionAsync(UnionParameters parameters, HonuaTelemetryScope scope, CancellationToken ct)
    {
        var wkbs = new byte[parameters.GeometryJsonStrings.Length][];
        for (var i = 0; i < parameters.GeometryJsonStrings.Length; i++)
        {
            wkbs[i] = _geometryConverter.ConvertGeoServicesJsonToWkb(parameters.GeometryJsonStrings[i]);
        }

        parameters.OverlayBudget.Check(wkbs);
        var unionResult = parameters.ResultBudget.Add(
            await _operationService.UnionAsync(wkbs, parameters.SR, ct).ConfigureAwait(false));
        // The GSR /union operation returns a single `geometry`, not a `geometries`
        // array (union produces one merged geometry). The array shape broke the
        // GSR client SDKs, which reads result.geometry (singular).
        var geometryElement = _geometryConverter.ConvertWkbToGeoServicesGeometry(unionResult, parameters.SR);
        var response = new GeometryServiceGeometryResponse { Geometry = geometryElement };
        GeometryServiceLog.UnionOperationCompleted(_logger, parameters.GeometryJsonStrings.Length);
        scope.SetSuccess(1);
        return Results.Json(response, GeometryServiceJsonContext.Default.GeometryServiceGeometryResponse, contentType: "application/json");
    }

    private Task<IResult> HandleBinaryGeometryOperationAsync(
        HttpContext context,
        BinaryGeometryOperationSpec spec,
        CancellationToken ct)
        => ExecuteOperationAsync(new GeometryOperationSpec(context, spec.OperationName, async (request, token) =>
        {
            var geomInput = ParseRequiredGeometries(request, "geometries", GeometryServiceRequestParser.GetValue(request.Values, "geometries"));
            if (geomInput.Error is not null)
            {
                return geomInput.Error;
            }

            var operatorInput = ParseRequiredSingleGeometry(request, spec.OperatorParameterName);
            if (operatorInput.Error is not null)
            {
                return operatorInput.Error;
            }

            var srInput = await ResolveRequiredSrAsync(request, "sr", token);
            if (srInput.Error is not null)
            {
                return srInput.Error;
            }

            var parameters = new BinaryGeometryOperationParameters
            {
                GeometryJsonStrings = geomInput.Geometries,
                GeometryType = geomInput.GeometryType,
                OperatorGeometryJson = operatorInput.Geometry!,
                SR = srInput.Srid,
                ResultBudget = GeometryServiceResultBudget.Create(request.Context, geomInput.Geometries, [operatorInput.Geometry!]),
                OverlayBudget = GeometryServiceOverlayBudget.Create(request.Context)
            };

            GeometryServiceLog.RequestParsed(_logger, spec.OperationName, parameters.GeometryJsonStrings.Length, parameters.GeometryType);
            return await ExecuteBinaryOperationAsync(parameters, spec.OperationName, spec.Operation, request.Scope, token);
        }), ct);

    private async Task<IResult> ExecuteBinaryOperationAsync(
        BinaryGeometryOperationParameters parameters,
        string operationName,
        Func<byte[], byte[], int, CancellationToken, Task<byte[]>> operation,
        HonuaTelemetryScope scope,
        CancellationToken ct)
    {
        var operatorWkb = _geometryConverter.ConvertGeoServicesJsonToWkb(parameters.OperatorGeometryJson);
        var reader = new WKBReader();
        var operatorGeometry = reader.Read(operatorWkb);
        var resultShape = OverlayResultShape(operationName, parameters.GeometryType, operatorGeometry);
        var results = new List<byte[]>(parameters.GeometryJsonStrings.Length);

        foreach (var geomJson in parameters.GeometryJsonStrings)
        {
            var targetWkb = _geometryConverter.ConvertGeoServicesJsonToWkb(geomJson);
            parameters.OverlayBudget.Check(reader.Read(targetWkb), operatorGeometry);
            var result = await operation(targetWkb, operatorWkb, parameters.SR, ct).ConfigureAwait(false);
            results.Add(parameters.ResultBudget.Add(result));
        }

        var response = ConvertToResponse(results, parameters.SR, resultShape);
        GeometryServiceLog.BinaryOperationCompleted(_logger, operationName, parameters.GeometryJsonStrings.Length);
        scope.SetSuccess(results.Count);
        return Results.Json(response, GeometryServiceJsonContext.Default.GeometryServiceResponse, contentType: "application/json");
    }

    private async Task<IResult> ExecuteAreasAndLengthsAsync(
        MeasurementParameters parameters,
        MeasurementSpatialContext spatialContext,
        HonuaTelemetryScope scope,
        CancellationToken ct)
    {
        var measurements = parameters.CalculationType == MeasurementCalculationType.Planar
            ? Array.ConvertAll(
                parameters.GeometryJsonStrings,
                geometryJson => MeasurePlanarArea(geometryJson, parameters, spatialContext))
            : Array.ConvertAll(
                await GeometryServiceItemBatches.RunAsync(
                    parameters.GeometryJsonStrings.Length,
                    index => PrepareForSpheroid(parameters.GeometryJsonStrings[index], parameters, spatialContext),
                    wkbs => MeasureSpheroidAreasAsync(wkbs, parameters.SR, ct)).ConfigureAwait(false),
                meters => ConvertFromMeters(meters, parameters, spatialContext));

        var response = new GeometryServiceAreasAndLengthsResponse
        {
            Areas = Array.ConvertAll(measurements, static measurement => measurement.Area),
            Lengths = Array.ConvertAll(measurements, static measurement => measurement.Perimeter)
        };
        GeometryServiceLog.MeasurementOperationCompleted(_logger, "area", measurements.Length);
        scope.SetSuccess(measurements.Length);
        return Results.Json(response, GeometryServiceJsonContext.Default.GeometryServiceAreasAndLengthsResponse, contentType: "application/json");
    }

    private sealed record AreaMeasurement(double Area, double Perimeter);

    private AreaMeasurement MeasurePlanarArea(
        string geometryJson,
        MeasurementParameters parameters,
        MeasurementSpatialContext spatialContext)
    {
        var geometry = new WKBReader().Read(_geometryConverter.ConvertGeoServicesJsonToWkb(geometryJson));
        var planarLength = ConvertPlanarLengthFromNativeUnits(geometry.Length, spatialContext, parameters.LengthUnit);
        var planarArea = ConvertPlanarAreaFromNativeUnits(
            ApplyPlanarAreaOrientation(geometry.Area, geometryJson),
            spatialContext,
            parameters.AreaUnit);
        if (!double.IsFinite(planarLength) || !double.IsFinite(planarArea))
        {
            throw new ArgumentException("Computed planar area or length is not finite.");
        }

        return new AreaMeasurement(planarArea, planarLength);
    }

    private async Task<AreaMeasurement[]> MeasureSpheroidAreasAsync(
        IReadOnlyList<byte[]> wkbs,
        int srid,
        CancellationToken ct)
    {
        var projected = await ProjectItemsAsync(wkbs, new ProjectionSrids(srid, 4326), ct).ConfigureAwait(false);
        var boundaries = projected
            .Select(static wkb => new GeometryWkbWriter().Write(new WKBReader().Read(wkb).Boundary))
            .ToArray();
        var areas = await _operationService.AreaManyAsync(projected, 4326, ct).ConfigureAwait(false);
        var perimeters = await _operationService.LengthManyAsync(boundaries, 4326, ct).ConfigureAwait(false);

        return areas
            .Zip(perimeters, static (area, perimeter) => new AreaMeasurement(area, perimeter))
            .ToArray();
    }

    // Without a unit geodesic and preserveShape answer in the unit of a projected CRS; ground stays in meters.
    private static AreaMeasurement ConvertFromMeters(
        AreaMeasurement meters,
        MeasurementParameters parameters,
        MeasurementSpatialContext spatialContext)
    {
        var defaultUnitMeters = parameters.CalculationType == MeasurementCalculationType.Ground
            ? 1d
            : GroundLengthUnitMeters(unit: null, spatialContext);
        var area = string.IsNullOrWhiteSpace(parameters.AreaUnit)
            ? meters.Area / (defaultUnitMeters * defaultUnitMeters)
            : ConvertAreaFromMetersSquared(meters.Area, parameters.AreaUnit);
        var perimeter = string.IsNullOrWhiteSpace(parameters.LengthUnit)
            ? meters.Perimeter / defaultUnitMeters
            : ConvertLengthFromMeters(meters.Perimeter, parameters.LengthUnit);
        if (!double.IsFinite(area) || !double.IsFinite(perimeter))
        {
            throw new ArgumentException("Computed area or length is not finite.");
        }

        return new AreaMeasurement(area, perimeter);
    }

    // preserveShape samples the request-CRS shape. geodesic and ground measure
    // the input vertices on the existing spheroidal length and area path.
    private byte[] PrepareForSpheroid(
        string geometryJson,
        MeasurementParameters parameters,
        MeasurementSpatialContext spatialContext)
    {
        var wkb = _geometryConverter.ConvertGeoServicesJsonToWkb(geometryJson);
        return parameters.CalculationType == MeasurementCalculationType.PreserveShape
            ? DensifyInRequestCrs(new WKBReader().Read(wkb), spatialContext, parameters.VertexBudget)
            : wkb;
    }

    private async Task<IResult> ExecuteLengthAsync(
        MeasurementParameters parameters,
        MeasurementSpatialContext spatialContext,
        HonuaTelemetryScope scope,
        CancellationToken ct)
    {
        var values = parameters.CalculationType == MeasurementCalculationType.Planar
            ? Array.ConvertAll(
                parameters.GeometryJsonStrings,
                geometryJson => MeasurePlanarLength(geometryJson, parameters, spatialContext))
            : await GeometryServiceItemBatches.RunAsync(
                parameters.GeometryJsonStrings.Length,
                index => PrepareForSpheroid(parameters.GeometryJsonStrings[index], parameters, spatialContext),
                async wkbs =>
                {
                    var projected = await ProjectItemsAsync(wkbs, new ProjectionSrids(parameters.SR, 4326), ct).ConfigureAwait(false);
                    var lengths = await _operationService.LengthManyAsync(projected, 4326, ct).ConfigureAwait(false);
                    return lengths
                        .Select(length => ConvertSpheroidLengthFromMeters(length, parameters, spatialContext))
                        .ToArray();
                }).ConfigureAwait(false);

        var response = new GeometryServiceLengthResponse { Lengths = values };
        GeometryServiceLog.MeasurementOperationCompleted(_logger, "length", values.Length);
        scope.SetSuccess(values.Length);
        return Results.Json(response, GeometryServiceJsonContext.Default.GeometryServiceLengthResponse, contentType: "application/json");
    }

    private static double ConvertSpheroidLengthFromMeters(
        double meters,
        MeasurementParameters parameters,
        MeasurementSpatialContext spatialContext)
    {
        var divisor = string.IsNullOrWhiteSpace(parameters.LengthUnit)
            && parameters.CalculationType == MeasurementCalculationType.Ground
            ? 1d
            : GroundLengthUnitMeters(parameters.LengthUnit, spatialContext);
        var converted = meters / divisor;
        return double.IsFinite(converted)
            ? converted
            : throw new ArgumentException("Computed length is not finite.");
    }

    private double MeasurePlanarLength(
        string geometryJson,
        MeasurementParameters parameters,
        MeasurementSpatialContext spatialContext)
    {
        var geometry = new WKBReader().Read(_geometryConverter.ConvertGeoServicesJsonToWkb(geometryJson));
        var planarLength = ConvertPlanarLengthFromNativeUnits(geometry.Length, spatialContext, parameters.LengthUnit);
        return double.IsFinite(planarLength)
            ? planarLength
            : throw new ArgumentException("Computed planar length is not finite.");
    }

    private static async Task<MeasurementSpatialContext> ResolveMeasurementSpatialContextAsync(
        IServiceProvider serviceProvider,
        int srid,
        CancellationToken ct)
    {
        var crsRegistry = serviceProvider.GetService<ICrsRegistry>();
        var crsDefinition = crsRegistry is null
            ? null
            : await crsRegistry.ResolveBySridAsync(srid, ct).ConfigureAwait(false);
        var isGeographic = crsDefinition?.IsGeographic ?? SpatialReference.Create(srid).IsGeographic;
        var metersPerNativeUnit = ResolveMetersPerNativeUnit(crsDefinition?.Wkt, isGeographic);
        return new MeasurementSpatialContext(isGeographic, metersPerNativeUnit);
    }

    private static async Task<double> ResolveDistanceUnitToMetersFactorAsync(
        IServiceProvider serviceProvider,
        int srid,
        string? unit,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(unit))
        {
            return GeometryServiceRequestParser.GetUnitMultiplier(unit);
        }

        var spatialContext = await ResolveMeasurementSpatialContextAsync(serviceProvider, srid, ct).ConfigureAwait(false);
        return spatialContext.MetersPerNativeUnit;
    }

    private static (int MaxGeometriesPerRequest, int MaxGeometryJsonLength) ResolveRequestLimits(HttpContext context)
    {
        var limits = EffectiveLimits.For(context.RequestServices);

        return (
            MaxGeometriesPerRequest: Math.Clamp(
                limits.Query.MaxRecordCount,
                1,
                MaxGeometriesPerRequestUpperBound),
            MaxGeometryJsonLength: (int)Math.Clamp(
                limits.Geometry.MaxGeometrySize,
                1024L,
                MaxGeometryJsonLengthUpperBound));
    }

    private async Task<(int? Srid, string? Error)> ResolveSpatialReferenceAsync(
        IReadOnlyDictionary<string, StringValues> values,
        string parameterName,
        bool required,
        CancellationToken ct)
    {
        var raw = GeometryServiceRequestParser.GetValue(values, parameterName);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return required
                ? (null, $"Parameter '{parameterName}' must be a valid spatial reference WKID, EPSG code, CRS URI, WKT string, or spatial reference object.")
                : (null, null);
        }

        var srid = await _spatialReferenceResolver.ResolveSridAsync(raw, null, ct).ConfigureAwait(false);
        if (!srid.HasValue || srid.Value <= 0)
        {
            return (null, $"Parameter '{parameterName}' must be a valid spatial reference WKID, EPSG code, CRS URI, WKT string, or spatial reference object.");
        }

        return (srid, null);
    }

    private Task<(int? Srid, string? Error)> ResolveRequiredSpatialReferenceAsync(
        IReadOnlyDictionary<string, StringValues> values,
        string parameterName,
        CancellationToken ct)
        => ResolveSpatialReferenceAsync(values, parameterName, required: true, ct);

    private Task<(int? Srid, string? Error)> ResolveOptionalSpatialReferenceAsync(
        IReadOnlyDictionary<string, StringValues> values,
        string parameterName,
        CancellationToken ct)
        => ResolveSpatialReferenceAsync(values, parameterName, required: false, ct);

    // Unreadable or absent WKB reads as no geometry, which the response carries as an empty one.
    private static Geometry? ReadResultGeometry(byte[] wkb)
    {
        if (wkb is not { Length: > 0 })
        {
            return null;
        }

        try
        {
            return new WKBReader().Read(wkb);
        }
        catch (Exception ex) when (ex is ParseException or FormatException)
        {
            return null;
        }
    }

    private static Geometry? ReduceMixedCollection(Geometry collection, int targetDimension)
    {
        var components = new List<Geometry>();
        FlattenInto(collection, components);
        if (components.Count == 0)
        {
            return null;
        }

        if (targetDimension < 0)
        {
            targetDimension = components.Max(static c => (int)c.Dimension);
        }

        var matching = components.Where(c => (int)c.Dimension == targetDimension).ToList();
        if (matching.Count == 0)
        {
            return null;
        }

        return matching.Count == 1
            ? matching[0]
            : collection.Factory.BuildGeometry(matching);
    }

    private static void FlattenInto(Geometry geometry, List<Geometry> sink)
    {
        if (geometry.IsEmpty)
        {
            return;
        }

        if (geometry is GeometryCollection and not (MultiPoint or MultiLineString or MultiPolygon))
        {
            for (var i = 0; i < geometry.NumGeometries; i++)
            {
                FlattenInto(geometry.GetGeometryN(i), sink);
            }

            return;
        }

        sink.Add(geometry);
    }

    private static int TargetDimensionFor(string? geometryType)
        => NormalizeGeometryType(geometryType) switch
        {
            "esriGeometryPoint" or "esriGeometryMultipoint" => 0,
            "esriGeometryPolyline" => 1,
            "esriGeometryPolygon" or "esriGeometryEnvelope" => 2,
            _ => -1
        };

    private static string? NormalizeGeometryType(string? geometryType)
        => geometryType?.ToLowerInvariant() switch
        {
            "esrigeometrypoint" => "esriGeometryPoint",
            "esrigeometrymultipoint" => "esriGeometryMultipoint",
            "esrigeometrypolyline" => "esriGeometryPolyline",
            "esrigeometrypolygon" => "esriGeometryPolygon",
            "esrigeometryenvelope" => "esriGeometryEnvelope",
            _ => null
        };

    private static JsonElement CreateEmptyGeometryElement(string? geometryType, int srid)
    {
        var spatialReference = $"\"spatialReference\":{{\"wkid\":{srid.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"latestWkid\":{srid.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}";
        var json = NormalizeGeometryType(geometryType) switch
        {
            "esriGeometryPoint" => $"{{\"x\":null,\"y\":null,{spatialReference}}}",
            "esriGeometryMultipoint" => $"{{\"points\":[],{spatialReference}}}",
            "esriGeometryPolyline" => $"{{\"paths\":[],{spatialReference}}}",
            _ => $"{{\"rings\":[],{spatialReference}}}"
        };

        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    // Planar (calculationType=planar / geodesic=false) measures on a geographic CRS scale
    // native degrees to meters with a single equator-based constant per axis; this matches
    // GSR "planar on GCS" semantics and intentionally ignores cos(latitude) longitude
    // shrinkage, so meter-valued output for high-latitude data is an equator-scaled
    // approximation. calculationType=ground selects the spheroidal ground result.
    // calculationType=geodesic stays the vertex-geodesic path and is not retuned here.
    private static double ResolveMetersPerNativeUnit(string? wkt, bool isGeographic)
    {
        var unitFactor = CrsLinearUnitFactor.Resolve(proj4Text: null, wkt, isGeographic);
        return isGeographic ? MeanEarthRadiusMeters * unitFactor : unitFactor;
    }

    private static (MeasurementCalculationType CalculationType, string? Error) ResolveMeasurementCalculationType(
        IReadOnlyDictionary<string, StringValues> values)
    {
        var rawCalculationType = GeometryServiceRequestParser.GetValue(values, "calculationType");
        if (!string.IsNullOrWhiteSpace(rawCalculationType))
        {
            if (string.Equals(rawCalculationType, "planar", StringComparison.OrdinalIgnoreCase))
            {
                return (MeasurementCalculationType.Planar, null);
            }

            if (string.Equals(rawCalculationType, "geodesic", StringComparison.OrdinalIgnoreCase))
            {
                return (MeasurementCalculationType.Geodesic, null);
            }

            if (string.Equals(rawCalculationType, "preserveShape", StringComparison.OrdinalIgnoreCase))
            {
                return (MeasurementCalculationType.PreserveShape, null);
            }

            if (string.Equals(rawCalculationType, "ground", StringComparison.OrdinalIgnoreCase))
            {
                return (MeasurementCalculationType.Ground, null);
            }

            return (MeasurementCalculationType.Planar, "Parameter 'calculationType' must be one of: planar, geodesic, preserveShape, ground.");
        }

        return GeometryServiceRequestParser.ParseBool(GeometryServiceRequestParser.GetValue(values, "geodesic"))
            ? (MeasurementCalculationType.Geodesic, null)
            : (MeasurementCalculationType.Planar, null);
    }

    private static string? GetPreferredValue(IReadOnlyDictionary<string, StringValues> values, params string[] keys)
        => keys
            .Select(key => GeometryServiceRequestParser.GetValue(values, key))
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    // Vertices a densify adds: about one for every maxSegmentLength of line.
    internal static double EstimateDensifiedVertices(double length, double maxSegmentLength, double lengthUnitsPerNativeUnit)
        => length * lengthUnitsPerNativeUnit / maxSegmentLength;

    private static byte[] DensifyInRequestCrs(
        Geometry geometry,
        MeasurementSpatialContext spatialContext,
        GeometryServiceVertexBudget vertexBudget)
    {
        var spacingNative = ResolvePreserveShapeSpacingNative(geometry, spatialContext);
        if (!double.IsFinite(spacingNative) || spacingNative <= 0)
        {
            return new GeometryWkbWriter().Write(geometry);
        }

        // Sampling inserts vertices from a length and a spacing, as densify does.
        // Charge the running request-wide budget so repeated geometries cannot exceed it.
        if (!vertexBudget.TryReserve(EstimateDensifiedVertices(geometry.Length, spacingNative, 1d)))
        {
            throw new GeometryServiceLimitException(
                "A geometry is too long for calculationType=preserveShape: its samples would pass the vertex limit. Use calculationType=geodesic or split the geometry.");
        }

        var densified = NetTopologySuite.Densify.Densifier.Densify(geometry, spacingNative);
        return new GeometryWkbWriter().Write(densified);
    }

    private static double ResolvePreserveShapeSpacingNative(
        Geometry geometry,
        MeasurementSpatialContext spatialContext)
    {
        var spacingMeters = ResolvePreserveShapeSpacingMeters(geometry, spatialContext);
        var metersPerUnit = spatialContext.MetersPerNativeUnit;
        if (!double.IsFinite(metersPerUnit) || metersPerUnit <= 0)
        {
            return spacingMeters;
        }

        return spacingMeters / metersPerUnit;
    }

    private static double ResolvePreserveShapeSpacingMeters(
        Geometry geometry,
        MeasurementSpatialContext spatialContext)
    {
        var envelope = geometry.EnvelopeInternal;
        var extentNative = Math.Max(envelope.Width, envelope.Height);
        var extentMeters = extentNative * spatialContext.MetersPerNativeUnit;
        if (!double.IsFinite(extentMeters) || extentMeters <= 0)
        {
            return PreserveShapeSegmentMeters;
        }

        return Math.Min(PreserveShapeSegmentMeters, Math.Max(extentMeters / 8d, 1d));
    }

    private static double ConvertPlanarLengthFromNativeUnits(
        double nativeLength,
        MeasurementSpatialContext spatialContext,
        string? requestedUnit)
    {
        if (string.IsNullOrWhiteSpace(requestedUnit))
        {
            return nativeLength;
        }

        return ConvertLengthFromMeters(nativeLength * spatialContext.MetersPerNativeUnit, requestedUnit);
    }

    private static double ConvertPlanarAreaFromNativeUnits(
        double nativeArea,
        MeasurementSpatialContext spatialContext,
        string? requestedUnit)
    {
        if (string.IsNullOrWhiteSpace(requestedUnit))
        {
            return nativeArea;
        }

        return ConvertAreaFromMetersSquared(
            nativeArea * spatialContext.MetersPerNativeUnit * spatialContext.MetersPerNativeUnit,
            requestedUnit);
    }

    private static double ConvertLengthFromMeters(double meters, string? requestedUnit)
    {
        var divisor = GeometryServiceRequestParser.GetUnitMultiplier(requestedUnit);
        return meters / divisor;
    }

    private static double ConvertAreaFromMetersSquared(double squareMeters, string? requestedUnit)
    {
        var divisor = GetAreaUnitDivisor(requestedUnit);
        return squareMeters / divisor;
    }

    private static double GetAreaUnitDivisor(string? unit)
    {
        var normalized = NormalizeAreaUnit(unit);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return 1.0;
        }

        if (_areaUnitDivisors.TryGetValue(normalized, out var divisor))
        {
            return divisor;
        }

        var linearUnitMultiplier = GeometryServiceRequestParser.GetUnitMultiplier(normalized);
        return linearUnitMultiplier * linearUnitMultiplier;
    }

    private static string? NormalizeAreaUnit(string? unit)
    {
        if (string.IsNullOrWhiteSpace(unit))
        {
            return null;
        }

        var trimmed = unit.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return trimmed;
        }

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            if (!document.RootElement.TryGetProperty("areaUnit", out var areaUnitElement))
            {
                return trimmed;
            }

            return areaUnitElement.ValueKind switch
            {
                JsonValueKind.String => areaUnitElement.GetString(),
                JsonValueKind.Number => areaUnitElement.ToString(),
                _ => trimmed
            };
        }
        catch (JsonException)
        {
            return trimmed;
        }
    }

    private static double ApplyPlanarAreaOrientation(double areaMagnitude, string geometryJson)
    {
        if (!double.IsFinite(areaMagnitude))
        {
            throw new ArgumentException("Computed planar area is not finite.");
        }

        var signedArea = ComputeShoelaceSignedArea(geometryJson);
        if (!double.IsFinite(signedArea))
        {
            throw new ArgumentException("Computed planar signed area is not finite.");
        }

        return Math.Sign(signedArea) switch
        {
            0 => areaMagnitude,
            _ => areaMagnitude * -Math.Sign(signedArea)
        };
    }

    private static double ComputeShoelaceSignedArea(string geometryJson)
    {
        using var document = JsonDocument.Parse(geometryJson);
        if (!document.RootElement.TryGetProperty("rings", out var ringsElement) ||
            ringsElement.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        double total = 0;
        foreach (var ringElement in ringsElement.EnumerateArray())
        {
            if (ringElement.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var coordinates = ringElement.EnumerateArray()
                .Where(point => point.ValueKind == JsonValueKind.Array && point.GetArrayLength() >= 2)
                .Select(point => (X: point[0].GetDouble(), Y: point[1].GetDouble()))
                .ToArray();
            if (coordinates.Length < 3)
            {
                continue;
            }

            // Shift coordinates relative to the first vertex so large coordinate offsets do not overflow products unnecessarily.
            var origin = coordinates[0];
            for (var i = 0; i < coordinates.Length; i++)
            {
                var current = coordinates[i];
                var next = coordinates[(i + 1) % coordinates.Length];
                var cx = current.X - origin.X;
                var cy = current.Y - origin.Y;
                var nx = next.X - origin.X;
                var ny = next.Y - origin.Y;
                total += (cx * ny) - (nx * cy);
            }
        }

        return total / 2d;
    }

    // A limit refusal says what to change; other invalid input stays generic.
    private static string ClientMessage(ArgumentException exception)
        => exception is GeometryServiceLimitException or GeometryWorkLimitException ? exception.Message : InvalidGeometryInputMessage;

    private static IResult CreateError(HttpContext context, int code, string message)
    {
        var errorResponse = code switch
        {
            StatusCodes.Status400BadRequest => StandardErrorResponse.BadRequest(message),
            StatusCodes.Status404NotFound => StandardErrorResponse.NotFound(message),
            StatusCodes.Status415UnsupportedMediaType => new StandardErrorResponse(
                StatusCodes.Status415UnsupportedMediaType,
                "Unsupported Media Type",
                message),
            StatusCodes.Status409Conflict => StandardErrorResponse.Conflict(message),
            StatusCodes.Status413PayloadTooLarge => new StandardErrorResponse(
                StatusCodes.Status413PayloadTooLarge,
                "Request payload exceeds maximum allowed size",
                message),
            StatusCodes.Status503ServiceUnavailable => StandardErrorResponse.ServiceUnavailable(message),
            _ => StandardErrorResponse.InternalServerError(message)
        };

        return StandardErrorResponseFormatter.FormatError(context, errorResponse);
    }

    private static IResult CreateRequestParameterError(HttpContext context, string? parseError)
    {
        if (GeometryServiceRequestParser.TryGetUnsupportedMediaType(parseError, out var receivedContentType))
        {
            return CreateError(
                context,
                StatusCodes.Status415UnsupportedMediaType,
                $"Unsupported Content-Type '{receivedContentType ?? "(missing)"}'. Use application/json or application/x-www-form-urlencoded.");
        }

        if (string.Equals(parseError, GeometryServiceRequestParser.PayloadTooLargeError, StringComparison.Ordinal))
        {
            return CreateError(context, StatusCodes.Status413PayloadTooLarge, GeometryServiceRequestParser.PayloadTooLargeError);
        }

        return CreateError(context, StatusCodes.Status400BadRequest, parseError ?? "Request parameters are required.");
    }
}
