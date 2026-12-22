// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.ControlPlane;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Geoprocessing.Execution;

// This re-encodes and never transforms coordinates, and an EWKB SRID is the only CRS available because the catalog declares no srid parameter.
internal sealed partial class GeometryFormatConvertJobExecutor : IProcessExecutor
{
    internal const string HandledProcessId = "conversion.geometry-format";

    private const string ScalarDataUriPrefix = "data:application/json;base64,";

    private readonly IOptionsMonitor<GeoprocessingExecutorOptions> _options;
    private readonly ILogger<GeometryFormatConvertJobExecutor> _logger;

    public GeometryFormatConvertJobExecutor(
        IOptionsMonitor<GeoprocessingExecutorOptions> options,
        ILogger<GeometryFormatConvertJobExecutor> logger)
    {
        _options = options;
        _logger = logger;
    }

    public IReadOnlySet<string> ProcessIds { get; } =
        new HashSet<string>(StringComparer.Ordinal) { HandledProcessId };

    public ExecutionJobKind Kind => ExecutionJobKind.Geoprocessing;

    public async Task<JobExecutionResult> ExecuteAsync(
        ExecutionJobRecord job,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(context);

        var parameters = job.Spec.Parameters;
        var processId = GeoprocessingDispatchHelper.ResolveProcessId(parameters);
        if (!string.Equals(processId, HandledProcessId, StringComparison.Ordinal))
        {
            Log.UnsupportedProcessId(_logger, job.OperationId, processId ?? "<none>");
            return JobExecutionResult.Failed(
                $"Process id '{processId ?? "<none>"}' is not handled by the conversion.geometry-format executor.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(5, "Parsing geometry conversion inputs", cancellationToken).ConfigureAwait(false);

        if (!TryReadInputs(parameters, out var inputs, out var inputError))
        {
            Log.InvalidInputs(_logger, job.OperationId, inputError);
            return JobExecutionResult.InvalidInput($"Invalid geometry conversion inputs: {inputError}");
        }

        Geometry geometry;
        try
        {
            // HandleSRID accepts both plain WKB and PostGIS EWKB. A plain WKB input
            // leaves SRID 0, which the encodings below report as "no SRID" rather
            // than inventing a default.
            geometry = GeometryExecutorSupport.ReadBoundedWkb(inputs.WkbBytes);
        }
        catch (Exception ex) when (ex is ParseException or ArgumentException or IndexOutOfRangeException)
        {
            Log.InvalidWkb(_logger, job.OperationId, ex.Message);
            return JobExecutionResult.InvalidInput("Invalid geometry conversion inputs: WKB payload could not be decoded.");
        }

        if (geometry is null)
        {
            return JobExecutionResult.InvalidInput("Invalid geometry conversion inputs: WKB payload decoded to no geometry.");
        }

        // NTS leaves a plain (non-EWKB) input at its factory's default SRID, which is
        // -1, not 0. PostGIS spells "no SRID" as 0 and every output below keys off that,
        // so normalise once here rather than leaking a negative sentinel into the
        // envelope or letting it trip the WGS 84 gate.
        if (geometry.SRID < 0)
        {
            geometry.SRID = 0;
        }

        // RFC 7946 fixes the GeoJSON coordinate reference system as WGS 84 lon/lat and
        // has no CRS member, so emitting projected ordinates under that label would
        // place the geometry wherever a standard consumer reads metres as degrees. An
        // SRID-less input is admitted: the caller has asserted no CRS to contradict.
        if (string.Equals(inputs.Target, "geojson", StringComparison.Ordinal)
            && geometry.SRID is not (0 or Wgs84Srid))
        {
            Log.InvalidInputs(_logger, job.OperationId, $"projected SRID {geometry.SRID} for the geojson target");
            return JobExecutionResult.InvalidInput(
                $"Invalid geometry conversion inputs: the 'geojson' target is RFC 7946, which is always WGS 84 " +
                $"longitude/latitude, but the input declares SRID {geometry.SRID.ToString(CultureInfo.InvariantCulture)}. " +
                "Reproject with 'geometry.project' first, or request 'ewkt' to keep the SRID inside the value.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(50, "Encoding geometry", cancellationToken).ConfigureAwait(false);

        string encoded;
        string encoding;
        try
        {
            (encoded, encoding) = Encode(geometry, inputs.Target);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.EncodingFailed(_logger, job.OperationId, inputs.Target, ex);
            return JobExecutionResult.Failed(
                $"Geometry conversion to '{inputs.Target}' failed: {ex.GetType().Name}.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(75, "Encoding conversion artifact", cancellationToken).ConfigureAwait(false);

        var payload = BuildResultPayload(geometry, inputs.Target, encoding, encoded);
        var maxBytes = _options.CurrentValue.MaxArtifactBytes;
        if (payload.Length > maxBytes)
        {
            Log.ArtifactTooLarge(_logger, job.OperationId, payload.Length, maxBytes);
            return JobExecutionResult.Failed(
                $"Geometry conversion artifact size {payload.Length} bytes exceeds configured MaxArtifactBytes={maxBytes}.");
        }

        await context.PublishArtifactAsync(BuildDataUri(payload), cancellationToken).ConfigureAwait(false);
        await context.ReportProgressAsync(100, "Geometry conversion completed", cancellationToken).ConfigureAwait(false);

        return JobExecutionResult.Succeeded();
    }

    // RFC 7946 GeoJSON carries only WGS 84.
    private const int Wgs84Srid = 4326;

    private static (string Value, string Encoding) Encode(Geometry geometry, string target)
    {
        switch (target)
        {
            case "wkt":
                // ISO WKT carries no SRID by definition; the envelope reports it.
                return (CreateWktWriter(geometry).Write(geometry), "text");
            case "ewkt":
                // PostGIS EWKT: "SRID=<n>;<WKT>". SRID 0 means "unknown" in PostGIS
                // and is written as bare WKT rather than as a false SRID=0 claim.
                var wkt = CreateWktWriter(geometry).Write(geometry);
                return (geometry.SRID > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"SRID={geometry.SRID};{wkt}")
                    : wkt, "text");
            case "geojson":
                // RFC 7946 geometry object. GeoJSON has no SRID member, and section
                // 3.1.6 fixes right-hand-rule winding, which the raw writer preserves
                // from the input rather than enforcing.
                return (new GeoJsonWriter().Write(EnforceRightHandRule(geometry)), "text");
            case "wkb":
                // STANDARD WKB, never PostGIS EWKB: 'ewkb' is not an advertised target,
                // and a WKB-only consumer rejects the SRID flag or misreads the type
                // word it sets. The SRID is reported on the envelope instead; ask for
                // 'ewkt' when the SRID must travel inside the value.
                var writer = new WKBWriter(
                    ByteOrder.LittleEndian,
                    handleSRID: false,
                    emitZ: HasOrdinate(geometry, Ordinate.Z),
                    emitM: HasOrdinate(geometry, Ordinate.M));
                return (Convert.ToBase64String(writer.Write(geometry)), "base64");
            default:
                throw new ArgumentOutOfRangeException(nameof(target), target, "Unsupported target encoding.");
        }
    }

    // NTS rejects an ordinate mask its dimension cannot hold, so both come from the same inspection.
    private static WKTWriter CreateWktWriter(Geometry geometry)
    {
        var ordinates = OutputOrdinates(geometry);
        var dimension = ordinates.HasFlag(Ordinates.M) ? 4 : ordinates.HasFlag(Ordinates.Z) ? 3 : 2;
        return new WKTWriter(dimension) { OutputOrdinates = ordinates };
    }

    private static Ordinates OutputOrdinates(Geometry geometry)
    {
        var ordinates = Ordinates.XY;
        if (HasOrdinate(geometry, Ordinate.Z))
        {
            ordinates |= Ordinates.Z;
        }

        if (HasOrdinate(geometry, Ordinate.M))
        {
            ordinates |= Ordinates.M;
        }

        return ordinates;
    }

    // Exterior rings are forced counter-clockwise because stored polygons are often clockwise and RFC 7946 requires the opposite.
    private static Geometry EnforceRightHandRule(Geometry geometry) => geometry switch
    {
        Polygon polygon => geometry.Factory.CreatePolygon(
            OrientRing(polygon.Shell, counterClockwise: true),
            polygon.InteriorRings.Cast<LinearRing>()
                .Select(ring => OrientRing(ring, counterClockwise: false)).ToArray()),
        MultiPolygon multi => geometry.Factory.CreateMultiPolygon(
            multi.Geometries.Cast<Polygon>()
                .Select(polygon => (Polygon)EnforceRightHandRule(polygon)).ToArray()),
        GeometryCollection collection when collection.GetType() == typeof(GeometryCollection) =>
            geometry.Factory.CreateGeometryCollection(
                collection.Geometries.Select(EnforceRightHandRule).ToArray()),
        _ => geometry
    };

    // The upcast targets Geometry.Reverse(); LinearRing's override of it carries
    // [Obsolete("Call Geometry.Reverse()")] in NetTopologySuite.
    private static LinearRing OrientRing(LinearRing ring, bool counterClockwise) =>
        ring.IsCCW == counterClockwise ? ring : (LinearRing)((Geometry)ring).Reverse();

    private static bool HasOrdinate(Geometry geometry, Ordinate ordinate) =>
        geometry.Coordinates
            .Select(coordinate => ordinate == Ordinate.Z ? coordinate.Z : coordinate.M)
            .Any(value => !double.IsNaN(value));

    private static bool TryReadInputs(
        IReadOnlyDictionary<string, string> parameters,
        out ConversionInputs inputs,
        out string error)
    {
        inputs = default;
        var prefix = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.";

        if (!parameters.TryGetValue(prefix + "geometry", out var geometry) || string.IsNullOrWhiteSpace(geometry))
        {
            error = "missing required input 'geometry'";
            return false;
        }

        if (!parameters.TryGetValue(prefix + "target", out var targetRaw) || string.IsNullOrWhiteSpace(targetRaw))
        {
            error = "missing required input 'target'";
            return false;
        }

        var target = targetRaw.Trim();
        if (!ProcessValueDomains.GeometryFormat.Contains(target))
        {
            error = $"input 'target' must be one of {string.Join(", ", ProcessValueDomains.GeometryFormat)}";
            return false;
        }

        byte[] wkbBytes;
        try
        {
            wkbBytes = Convert.FromBase64String(geometry);
        }
        catch (FormatException)
        {
            error = "input 'geometry' is not valid base64";
            return false;
        }

        if (wkbBytes.Length == 0)
        {
            error = "input 'geometry' decoded to zero bytes";
            return false;
        }

        inputs = new ConversionInputs(wkbBytes, target);
        error = "";
        return true;
    }

    private static byte[] BuildResultPayload(Geometry geometry, string target, string encoding, string value)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "GeometryFormatResult");
            writer.WriteString("processId", HandledProcessId);
            writer.WriteString("target", target);
            writer.WriteString("valueEncoding", encoding);
            writer.WriteNumber("srid", geometry.SRID);
            writer.WriteString("geometryType", geometry.GeometryType);
            writer.WriteString("value", value);
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private static string BuildDataUri(byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var sb = new StringBuilder(payload.Length * 2 + ScalarDataUriPrefix.Length);
        sb.Append(ScalarDataUriPrefix);
        sb.Append(Convert.ToBase64String(payload));
        return sb.ToString();
    }

    private readonly record struct ConversionInputs(byte[] WkbBytes, string Target);

    private static partial class Log
    {
        [LoggerMessage(9330, LogLevel.Warning,
            "Geometry format executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9331, LogLevel.Warning,
            "Geometry format executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidInputs(ILogger logger, string operationId, string reason);

        [LoggerMessage(9332, LogLevel.Warning,
            "Geometry format executor rejected job {OperationId}: WKB decode failed: {Reason}")]
        public static partial void InvalidWkb(ILogger logger, string operationId, string reason);

        [LoggerMessage(9333, LogLevel.Error,
            "Geometry format executor failed job {OperationId} encoding target '{Target}'")]
        public static partial void EncodingFailed(ILogger logger, string operationId, string target, Exception exception);

        [LoggerMessage(9334, LogLevel.Warning,
            "Geometry format executor refused job {OperationId}: artifact size {ActualBytes} exceeds limit {MaxBytes}")]
        public static partial void ArtifactTooLarge(ILogger logger, string operationId, long actualBytes, long maxBytes);
    }
}
