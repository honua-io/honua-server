// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Grpc.Core;
using NetTopologySuite.Geometries;
using Proto = Geospatial.V1;

namespace Honua.Server.Features.Protocols.Grpc;

internal static partial class GrpcConversionHelpers
{
    private static Coordinate[] ReadInputCoordinates(Proto.CoordinateSequence sequence)
    {
        ValidateInputCoordinates(sequence);
        if (sequence.Ordinates.Count == 0)
        {
            return sequence.Coords.Select(ToCoordinate).ToArray();
        }

        var stride = (int)sequence.Stride;
        var coordinates = new Coordinate[sequence.Ordinates.Count / stride];
        for (var vertex = 0; vertex < coordinates.Length; vertex++)
        {
            var offset = vertex * stride;
            coordinates[vertex] = CreateCoordinate(
                sequence.Ordinates[offset],
                sequence.Ordinates[offset + 1],
                sequence.HasZ,
                sequence.HasZ ? sequence.Ordinates[offset + 2] : 0,
                sequence.HasM,
                sequence.HasM ? sequence.Ordinates[offset + stride - 1] : 0);
        }
        return coordinates;
    }

    private static void ValidateInputCoordinates(Proto.CoordinateSequence sequence)
    {
        // Requests carry no CoordinateTransform with which to decode quantized deltas.
        if (sequence.DeltaCoords.Count != 0)
        {
            throw InvalidInputCoordinates("Delta coordinates are not supported on input.");
        }
        if (sequence.Ordinates.Count == 0)
        {
            return;
        }
        if (sequence.Coords.Count != 0)
        {
            throw InvalidInputCoordinates("Use either per-vertex coordinates or packed ordinates.");
        }
        var expectedStride = 2 + (sequence.HasZ ? 1 : 0) + (sequence.HasM ? 1 : 0);
        if (sequence.Stride != expectedStride || sequence.Ordinates.Count % expectedStride != 0)
        {
            throw InvalidInputCoordinates("Packed ordinates must contain complete vertices with a stride matching has_z and has_m.");
        }
    }

    private static RpcException InvalidInputCoordinates(string detail) =>
        new(new Status(StatusCode.InvalidArgument, detail));
}
