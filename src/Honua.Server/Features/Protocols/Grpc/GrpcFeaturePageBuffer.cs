// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Google.Protobuf;
using Grpc.Core;
using Proto = Geospatial.V1;

namespace Honua.Server.Features.Protocols.Grpc;

// Fills one response message with features until either the row cap or the send-size budget
// is reached, so a page of detailed geometries never exceeds the transport limit.
internal sealed class GrpcFeaturePageBuffer
{
    private const int MaxMessageHeadroomBytes = 4 * 1024;
    private const int MinimumHeadroomDivisor = 16;
    private const int RepeatedFieldTagBytes = 2;

    private readonly int _featureByteBudget;
    private readonly int _maxFeatures;
    private int _featureBytes;

    internal GrpcFeaturePageBuffer(int maxMessageBytes, int maxFeatures, IMessage envelope)
    {
        var headroom = Math.Min(MaxMessageHeadroomBytes, maxMessageBytes / MinimumHeadroomDivisor);
        _featureByteBudget = maxMessageBytes - envelope.CalculateSize() - headroom;
        _maxFeatures = maxFeatures;
    }

    internal List<Proto.Feature> Features { get; } = [];

    internal bool TryAdd(Proto.Feature feature)
    {
        var size = WireSize(feature);
        if (Features.Count >= _maxFeatures || (Features.Count > 0 && _featureBytes + size > _featureByteBudget))
        {
            return false;
        }

        if (size > _featureByteBudget)
        {
            throw OversizedFeature(feature.Id, _featureByteBudget);
        }

        Features.Add(feature);
        _featureBytes += size;
        return true;
    }

    private static int WireSize(Proto.Feature feature)
    {
        var size = feature.CalculateSize();
        return RepeatedFieldTagBytes + CodedOutputStream.ComputeLengthSize(size) + size;
    }

    private static RpcException OversizedFeature(long objectId, int budget) =>
        new(new Status(StatusCode.FailedPrecondition, string.Create(CultureInfo.InvariantCulture,
            $"Feature {objectId} is larger than one gRPC message allows ({budget} bytes). Request it with a generalized geometry or fewer fields.")));
}
