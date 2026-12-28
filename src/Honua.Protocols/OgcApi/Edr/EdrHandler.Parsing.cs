// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Validation;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.Ogc.Api.Edr.Models;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Api.Edr;

internal sealed partial class EdrHandler
{
    // ---- parsing helpers ----

    private readonly record struct PositionParseResult
    {
        public bool IsValid { get; init; }
        public (double Lon, double Lat)[] Positions { get; init; }
        public bool IsMultiPoint { get; init; }
        public bool ExceededMaxPositions { get; init; }
    }

    private static PositionParseResult ParsePositions(string coords)
    {
        if (string.IsNullOrWhiteSpace(coords))
        {
            return new PositionParseResult { Positions = [] };
        }

        var trimmed = coords.Trim();
        if (!trimmed.StartsWith("MULTIPOINT", StringComparison.OrdinalIgnoreCase))
        {
            return TryParsePoint(trimmed, out var lon, out var lat)
                ? new PositionParseResult { IsValid = true, Positions = [(lon, lat)] }
                : new PositionParseResult { Positions = [] };
        }

        var open = trimmed.IndexOf('(');
        if (open < "MULTIPOINT".Length || trimmed[^1] != ')')
        {
            return new PositionParseResult { Positions = [], IsMultiPoint = true };
        }

        var qualifier = trimmed["MULTIPOINT".Length..open].Trim();
        if (qualifier.Length > 0 && !string.Equals(qualifier, "Z", StringComparison.OrdinalIgnoreCase))
        {
            return new PositionParseResult { Positions = [], IsMultiPoint = true };
        }

        return ParseMultiPointBody(trimmed[open..]);
    }

    private static PositionParseResult ParseMultiPointBody(string body)
    {
        if (body.Length < 2 || body[0] != '(' || body[^1] != ')')
        {
            return new PositionParseResult { Positions = [], IsMultiPoint = true };
        }

        var rawMembers = body[1..^1].Split(',', StringSplitOptions.TrimEntries);
        if (rawMembers.Length > MaxPositionPoints)
        {
            return new PositionParseResult { Positions = [], IsMultiPoint = true, ExceededMaxPositions = true };
        }

        var parsed = new List<(double Lon, double Lat)>(rawMembers.Length);
        foreach (var rawMember in rawMembers)
        {
            if (ParseMultiPointMember(rawMember) is not { } position)
            {
                return new PositionParseResult { Positions = [], IsMultiPoint = true };
            }

            parsed.Add(position);
        }

        var positions = parsed.ToArray();
        return new PositionParseResult { IsValid = positions.Length > 0, Positions = positions, IsMultiPoint = true };
    }

    private static (double Lon, double Lat)? ParseMultiPointMember(string rawMember)
    {
        if (string.IsNullOrWhiteSpace(rawMember))
        {
            return null;
        }

        string inner;
        if (rawMember.StartsWith('(') || rawMember.EndsWith(')'))
        {
            if (!rawMember.StartsWith('(') || !rawMember.EndsWith(')') || rawMember.Length < 2)
            {
                return null;
            }

            inner = rawMember[1..^1].Trim();
        }
        else
        {
            inner = rawMember;
        }

        if (inner.Contains('(') || inner.Contains(')') || inner.Contains(',')
            || !TryParseOrdinates(inner.Split(' ', StringSplitOptions.RemoveEmptyEntries), out var lon, out var lat))
        {
            return null;
        }

        return (lon, lat);
    }

    private static bool TryParsePoint(string coords, out double lon, out double lat)
    {
        lon = 0;
        lat = 0;
        if (string.IsNullOrWhiteSpace(coords))
        {
            return false;
        }

        var trimmed = coords.Trim();
        var open = trimmed.IndexOf('(');
        var close = trimmed.IndexOf(')');
        if (!trimmed.StartsWith("POINT", StringComparison.OrdinalIgnoreCase)
            || open < "POINT".Length
            || close <= open
            || close != trimmed.Length - 1)
        {
            return false;
        }

        var qualifier = trimmed["POINT".Length..open].Trim();
        if (qualifier.Length > 0 && !string.Equals(qualifier, "Z", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var inner = trimmed[(open + 1)..close];
        if (inner.Contains('(') || inner.Contains(')') || inner.Contains(','))
        {
            return false;
        }

        return TryParseOrdinates(
            inner.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            out lon,
            out lat);
    }

    private static bool TryParseOrdinates(string[] ordinates, out double lon, out double lat)
    {
        lon = 0;
        lat = 0;
        return ordinates.Length is 2 or 3
            && double.TryParse(ordinates[0], NumberStyles.Float, CultureInfo.InvariantCulture, out lon)
            && double.IsFinite(lon)
            && double.TryParse(ordinates[1], NumberStyles.Float, CultureInfo.InvariantCulture, out lat)
            && double.IsFinite(lat)
            && (ordinates.Length == 2
                || (double.TryParse(ordinates[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var z)
                    && double.IsFinite(z)));
    }

    private static bool TryParseBbox(string bbox, out double minX, out double minY, out double maxX, out double maxY)
    {
        minX = minY = maxX = maxY = 0;
        var parsed = BoundingBoxOrdinates.Parse(bbox);
        if (!parsed.Succeeded || !parsed.Ordinates.All(double.IsFinite))
        {
            return false;
        }

        if (parsed.Ordinates.Length == 6 && parsed.Ordinates[2] > parsed.Ordinates[5])
        {
            return false;
        }

        (minX, minY, maxX, maxY) = BoundingBoxOrdinates.Horizontal(parsed.Ordinates);
        return maxX > minX
            && maxY > minY
            && minX >= -180.0
            && maxX <= 180.0
            && minY >= -90.0
            && maxY <= 90.0;
    }

    private static string[] ParseParameterNames(string value) =>
        string.IsNullOrWhiteSpace(value)
            ? Array.Empty<string>()
            : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static IResult? ValidateDatetime(HttpContext context, RasterInfo raster, out bool intersects)
    {
        intersects = true;
        var datetime = context.Request.Query["datetime"].ToString();
        if (string.IsNullOrWhiteSpace(datetime))
        {
            return null;
        }

        if (!IsRfc3339InstantOrInterval(datetime) ||
            !OgcTemporalFilterParser.TryParseRange(datetime, out var start, out var end, out _))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "Query parameter 'datetime' must be an RFC 3339 instant or an interval 'start/end' where either end may be '..', e.g. datetime=2024-05-01T00:00:00Z/..");
        }

        var instant = ResolveRasterInstant(raster);
        intersects = (start is not { } from || instant >= from)
            && (end is not { } to || instant <= to);
        return null;
    }

    private static bool IsRfc3339InstantOrInterval(string datetime)
    {
        var parts = datetime.Split('/');
        return parts.Length switch
        {
            1 => Rfc3339DateTime().IsMatch(parts[0]),
            2 => parts.All(static part => part is "" or ".." || Rfc3339DateTime().IsMatch(part)),
            _ => false
        };
    }

    // RFC 3339 date-time: full-date "T" partial-time with optional fractional seconds and a
    // mandatory "Z" or numeric UTC offset.
    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}[Tt][0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]+)?([Zz]|[+-][0-9]{2}:[0-9]{2})$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex Rfc3339DateTime();

    private static DateTimeOffset ResolveRasterInstant(RasterInfo raster)
        => raster.AcquisitionDate ?? raster.CreatedAt;

    private static bool TryResolveCubeSampleCount(HttpContext context, out int sampleCount, out IResult? error)
    {
        if (!context.Request.Query.TryGetValue("resolution-x", out var resolutionValues))
        {
            sampleCount = DefaultCubeAxisSamples;
            error = null;
            return true;
        }

        var raw = resolutionValues.ToString().Trim();
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) || count <= 0)
        {
            sampleCount = 0;
            error = StandardErrorHelpers.CreateBadRequest(
                context,
                "Query parameter 'resolution-x' must be a positive integer.");
            return false;
        }

        sampleCount = Math.Min(count, MaxCubeAxisSamples);
        error = null;
        return true;
    }

    private static double[] AxisValues(double min, double max, int count)
    {
        if (count <= 1)
        {
            return [(min * 0.5) + (max * 0.5)];
        }

        var step = (max / count) - (min / count);
        var values = new double[count];
        for (var i = 0; i < count; i++)
        {
            // Cell-centre sampling.
            values[i] = min + (step * (i + 0.5));
        }

        return values;
    }

    // RasterInfo.Extent is populated in the raster's storage SRID, not CRS84.
    private async Task<(double MinLon, double MinLat, double MaxLon, double MaxLat)?> ResolveCrs84ExtentAsync(
        RasterInfo raster,
        CancellationToken cancellationToken)
    {
        if (raster.Extent is not { } e)
        {
            return null;
        }

        return await OgcExtentTransformer
            .TryTransformExtentToCrs84Async(
                e.XMin,
                e.YMin,
                e.XMax,
                e.YMax,
                ResolveStorageSrid(raster),
                _coordinateTransformService,
                cancellationToken)
            .ConfigureAwait(false);
    }

    private static int ResolveStorageSrid(RasterInfo raster)
        => raster.Extent?.Srid ?? raster.Srid ?? 4326;

    private static bool WithinExtent(
        (double MinLon, double MinLat, double MaxLon, double MaxLat)? extent,
        double lon,
        double lat)
    {
        if (extent is not { } e)
        {
            return true; // No declared or transformable extent: accept and let the store decide.
        }

        return lon >= e.MinLon && lon <= e.MaxLon && lat >= e.MinLat && lat <= e.MaxLat;
    }

    private static int BandIndex(string parameterName)
    {
        var underscore = parameterName.LastIndexOf('_');
        return underscore >= 0
            && int.TryParse(parameterName[(underscore + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var band)
            && band > 0
                ? band
                : 1;
    }

    private static double? ToDouble(object? value) => value switch
    {
        null => null,
        double d => double.IsFinite(d) ? d : null,
        float f => float.IsFinite(f) ? f : null,
        int i => i,
        long l => l,
        short s => s,
        byte b => b,
        decimal m => (double)m,
        IConvertible convertible => convertible.ToDouble(CultureInfo.InvariantCulture) is var converted && double.IsFinite(converted)
            ? converted
            : null,
        _ => null
    };

    // UTC RFC 3339 instant. Fractional seconds are kept (and omitted with their period when zero)
    // so an advertised time round-trips exactly through the datetime parameter.
    private static string Iso(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);

    // CoverageJSON puts the t-axis values (ISO strings) on the domain alongside numeric
    // x/y axes; the source-gen NdArray axis dictionary is numeric-only, so the time axis is
    // merged into the serialized document via a post-step that adds the "t" string axis.
    private static System.Text.Json.Nodes.JsonNode ToCoverageNode(CoverageJson coverage, string instant)
    {
        var node = System.Text.Json.JsonSerializer.SerializeToNode(coverage, EdrJsonContext.Default.CoverageJson)!;
        var axes = node["domain"]!["axes"]!.AsObject();
        var timeAxis = System.Text.Json.JsonSerializer.SerializeToNode(
            new CoverageJsonTimeAxis { Values = ImmutableArray.Create(instant) },
            EdrJsonContext.Default.CoverageJsonTimeAxis)!;
        axes["t"] = timeAxis;
        return node;
    }

    private static IResult CoverageJsonResult(System.Text.Json.Nodes.JsonNode document)
        => Results.Text(document.ToJsonString(), CoverageJsonMediaType);
}
