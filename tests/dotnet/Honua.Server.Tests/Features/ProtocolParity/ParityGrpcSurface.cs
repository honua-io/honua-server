// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.TestKit;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.ProtocolParity;

public sealed class GrpcQuerySurface : IParitySurface
{
    private const string Operation = "geospatial.v1.FeatureService/QueryFeatures";
    private const string CorrelationTrailer = "x-correlation-id";
    private const string GrpcMediaType = "application/grpc";

    public string Name => "grpc";

    public bool Serves(ParityQuery query) => true;

    public Task<ParityOutcome> ReadAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityQuery query)
        => QueryAsync(fixture, layer, CreateRequest(layer, query));

    private static async Task<ParityOutcome> QueryAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, Proto.QueryFeaturesRequest request)
    {
        using var channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, fixture.Host.CreateHandler()),
        });
        var client = new Proto.FeatureService.FeatureServiceClient(channel);
        var description = $"{Operation} {request}";
        try
        {
            var response = await client.QueryFeaturesAsync(request, Headers(fixture.Host));
            var srid = response.SpatialReference is { } reference
                ? (reference.LatestWkid != 0 ? reference.LatestWkid : reference.Wkid)
                : ParityNormalizer.Wgs84;
            var features = response.Features.Select(feature => new CanonicalFeature(
                feature.Id,
                ParityNormalizer.Attributes(layer.Layer, field =>
                    feature.Attributes.TryGetValue(field.Name, out var value) ? (true, ToText(field, value)) : (false, null)),
                Vertices(feature.Geometry, srid == 0 ? ParityNormalizer.Wgs84 : srid))).ToArray();
            return ParityOutcome.Answered(description, response.ToString(), features);
        }
        catch (RpcException exception)
        {
            var correlationId = exception.Trailers.GetValue(CorrelationTrailer);
            return ParityOutcome.Refused(description, new(HttpStatus(exception.StatusCode), exception.Status.Detail, correlationId)
            {
                IsStructured = exception.StatusCode != StatusCode.Unknown && !string.IsNullOrWhiteSpace(exception.Status.Detail),
            });
        }
    }

    // gRPC has one method per call path and its own message size limit, so it reports only these two.
    public bool Raises(ParityError error) => error is ParityError.MalformedParameter or ParityError.UnknownResource;

    public async Task<ParityErrorAnswer> ProvokeAsync(ProtocolParityFixture fixture, PublishedParityLayer layer, ParityError error)
    {
        var request = error switch
        {
            ParityError.MalformedParameter => CreateRequest(layer, ParityQuery.InvalidLimit),
            ParityError.UnknownResource => new Proto.QueryFeaturesRequest { ServiceId = $"{layer.ServiceName}_{ParityErrors.UnknownSegment}", LayerId = layer.ServiceLayerIndex },
            _ => throw new ArgumentOutOfRangeException(nameof(error), error, null),
        };
        var outcome = await QueryAsync(fixture, layer, request);
        return outcome.Refusal is { } refusal
            ? new(outcome.Request, refusal.Status) { MediaType = GrpcMediaType, Body = refusal.Body, IsErrorDocument = refusal.IsStructured }
            : new(outcome.Request, (int)System.Net.HttpStatusCode.OK) { MediaType = GrpcMediaType, Body = outcome.Excerpt, IsErrorDocument = false };
    }

    private static Metadata Headers(WebAppFixture host)
    {
        var headers = new Metadata { { "X-API-Key", WebAppFixture.SharedAdminPassword } };
        if (host.CurrentSchema is not null)
        {
            headers.Add("X-Honua-Test-Schema", host.CurrentSchema);
        }

        return headers;
    }

    private static Proto.QueryFeaturesRequest CreateRequest(PublishedParityLayer layer, ParityQuery query)
    {
        var request = new Proto.QueryFeaturesRequest
        {
            ServiceId = layer.ServiceName,
            LayerId = layer.ServiceLayerIndex,
            ReturnGeometry = true,
            Where = "1=1",
        };
        request.OutFields.Add("*");
        switch (query)
        {
            case ParityQuery.SubsetBbox:
                request.SpatialFilter = Envelope(layer.Layer.SubsetBbox);
                break;
            case ParityQuery.WorldBbox:
                request.SpatialFilter = Envelope(ParityBbox.World);
                break;
            case ParityQuery.AttributeFilter:
                request.Where = OgcFeaturesSurface.PopulationAboveThreshold;
                break;
            case ParityQuery.SingleId:
                request.ObjectIds.Add(ParityLayer.SingleFeatureId);
                break;
            case ParityQuery.PageBeyondEnd:
                request.ResultOffsetLong = ParityQueries.PageBeyondEndOffset;
                request.ResultRecordCountLong = ParityQueries.PageSize;
                break;
            case ParityQuery.InvalidLimit:
                request.ResultRecordCountLong = -1;
                break;
        }

        return request;
    }

    private static Proto.SpatialFilter Envelope(ParityBbox bbox)
    {
        var ring = new Proto.CoordinateSequence();
        ring.Coords.Add(bbox.Ring().Select(static corner => new Proto.Coordinate { X = corner.X, Y = corner.Y }));
        var polygon = new Proto.PolygonGeometry();
        polygon.Rings.Add(ring);
        return new Proto.SpatialFilter
        {
            Geometry = new Proto.Geometry { Polygon = polygon },
            SpatialRelationship = Proto.SpatialRelationship.Intersects,
            SpatialReference = new Proto.SpatialReference { Wkid = ParityNormalizer.Wgs84 },
        };
    }

    private static string? ToText(ParityField field, Proto.AttributeValue value) => value.ValueCase switch
    {
        Proto.AttributeValue.ValueOneofCase.None or Proto.AttributeValue.ValueOneofCase.NullValue => null,
        Proto.AttributeValue.ValueOneofCase.StringValue => ParityNormalizer.FromText(field, value.StringValue),
        Proto.AttributeValue.ValueOneofCase.Int32Value => ParityNormalizer.FromText(field, value.Int32Value.ToString(CultureInfo.InvariantCulture)),
        Proto.AttributeValue.ValueOneofCase.Int64Value => ParityNormalizer.FromText(field, value.Int64Value.ToString(CultureInfo.InvariantCulture)),
        Proto.AttributeValue.ValueOneofCase.DoubleValue => ParityNormalizer.FromText(field, value.DoubleValue.ToString("R", CultureInfo.InvariantCulture)),
        Proto.AttributeValue.ValueOneofCase.DatetimeValue => ParityNormalizer.FromEpochMilliseconds(field, value.DatetimeValue),
        Proto.AttributeValue.ValueOneofCase.DateValue => ParityNormalizer.FromText(field, value.DateValue),
        Proto.AttributeValue.ValueOneofCase.TimestampOffsetValue => ParityNormalizer.FromText(field, value.TimestampOffsetValue),
        Proto.AttributeValue.ValueOneofCase.DecimalValue => ParityNormalizer.FromText(field, value.DecimalValue),
        _ => value.ToString(),
    };

    private static ParityVertex[] Vertices(Proto.Geometry? geometry, int srid)
    {
        if (geometry is null)
        {
            return [];
        }

        if (geometry.ShapeCase == Proto.Geometry.ShapeOneofCase.Point)
        {
            var point = geometry.Point;
            return [ParityNormalizer.ToWgs84(new(point.X, point.Y, point.HasZ ? point.Z : null), srid)];
        }

        IEnumerable<Proto.CoordinateSequence> sequences = geometry.ShapeCase switch
        {
            Proto.Geometry.ShapeOneofCase.Polyline => geometry.Polyline.Paths,
            Proto.Geometry.ShapeOneofCase.Polygon => geometry.Polygon.Rings,
            Proto.Geometry.ShapeOneofCase.MultiPolygon => geometry.MultiPolygon.Polygons.SelectMany(static polygon => polygon.Rings),
            _ => [],
        };
        return sequences.SelectMany(sequence => Positions(sequence, srid)).ToArray();
    }

    private static IEnumerable<ParityVertex> Positions(Proto.CoordinateSequence sequence, int srid)
    {
        foreach (var coordinate in sequence.Coords)
        {
            yield return ParityNormalizer.ToWgs84(new(coordinate.X, coordinate.Y, coordinate.HasZ ? coordinate.Z : null), srid);
        }

        var stride = (int)Math.Max(sequence.Stride, 2);
        for (var index = 0; index + stride <= sequence.Ordinates.Count; index += stride)
        {
            double? z = sequence.HasZ ? sequence.Ordinates[index + 2] : null;
            yield return ParityNormalizer.ToWgs84(new(sequence.Ordinates[index], sequence.Ordinates[index + 1], z), srid);
        }
    }

    private static int HttpStatus(StatusCode code) => code switch
    {
        StatusCode.InvalidArgument or StatusCode.OutOfRange or StatusCode.FailedPrecondition => 400,
        StatusCode.Unauthenticated => 401,
        StatusCode.PermissionDenied => 403,
        StatusCode.NotFound => 404,
        _ => 500,
    };
}
