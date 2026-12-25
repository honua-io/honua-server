// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml.Linq;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Microsoft.Extensions.DependencyInjection;
using NtsEnvelope = NetTopologySuite.Geometries.Envelope;

namespace Honua.Protocols.Ogc.Classic.Wcs20;

internal sealed partial class Wcs20Handler
{
    private readonly record struct EnvelopeTransform(NtsEnvelope Envelope, int FromSrid, int ToSrid);

    // Null when the extent has no known position in WGS84: native coordinates must not be labelled as WGS84.
    private static async Task<XElement?> BuildWcs10LonLatEnvelopeAsync(
        HttpContext context,
        WcsCoverage coverage,
        CancellationToken cancellationToken)
    {
        if (!TryResolveExtent(coverage.Raster, out var extent))
        {
            return null;
        }

        var srid = extent.Srid ?? coverage.Raster.Srid ?? coverage.Resource.ReadSrid();
        if (srid is not > 0)
        {
            return null;
        }

        var envelope = await TransformEnvelopeAsync(
            context,
            new(new NtsEnvelope(extent.XMin, extent.XMax, extent.YMin, extent.YMax), srid.Value, 4326),
            cancellationToken).ConfigureAwait(false);
        if (envelope is null)
        {
            return null;
        }

        return new XElement(Wcs10 + "lonLatEnvelope",
            new XAttribute("srsName", "urn:ogc:def:crs:OGC:1.3:CRS84"),
            new XElement(Gml10 + "pos", FormatPosition(envelope.MinX, envelope.MinY)),
            new XElement(Gml10 + "pos", FormatPosition(envelope.MaxX, envelope.MaxY)));
    }

    private static async Task<NtsEnvelope?> TransformEnvelopeAsync(
        HttpContext context, EnvelopeTransform requested, CancellationToken cancellationToken)
    {
        var (envelope, fromSrid, toSrid) = requested;
        if (fromSrid == toSrid)
        {
            return envelope;
        }

        if (context.RequestServices.GetService<ICoordinateTransformService>() is not { } transforms)
        {
            return null;
        }

        var transformed = await transforms.TransformExtentAsync(
            envelope.MinX, envelope.MinY, envelope.MaxX, envelope.MaxY,
            fromSrid, toSrid, cancellationToken).ConfigureAwait(false);
        return transformed is { } box ? new NtsEnvelope(box.MinX, box.MaxX, box.MinY, box.MaxY) : null;
    }

    // RESX and RESY are measured in the response CRS. Null when the box has no known position there.
    private static async Task<NtsEnvelope?> ResolveWcs10SizeEnvelopeAsync(
        HttpContext context, EnvelopeTransform requested, CancellationToken cancellationToken)
    {
        var query = context.Request.Query;
        var hasResolution = !string.IsNullOrWhiteSpace(GetQueryValue(query, Wcs20Utilities.Parameters10.ResX))
            || !string.IsNullOrWhiteSpace(GetQueryValue(query, Wcs20Utilities.Parameters10.ResY));
        return hasResolution
            ? await TransformEnvelopeAsync(context, requested, cancellationToken).ConfigureAwait(false)
            : requested.Envelope;
    }

    private static IResult CreateUnknownResolutionError()
        => Wcs10ErrorResults.CreateBadRequest(
            Wcs20Utilities.ExceptionCodes10.InvalidParameterValue,
            "BBOX cannot be expressed in RESPONSE_CRS, so RESX and RESY have no meaning. Use WIDTH and HEIGHT.",
            Wcs20Utilities.Parameters.BBox);
}
