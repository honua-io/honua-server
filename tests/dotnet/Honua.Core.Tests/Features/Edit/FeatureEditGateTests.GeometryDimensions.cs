// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Edit;

public sealed partial class FeatureEditGateTests
{
    private const uint IsoPointZ = 1001;
    private const uint FlatPoint = 1;

    [UnitTest]
    public void ValidateGeometryDimensions_ZLayer_RejectsOnlyGeometriesWithoutZ()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "elevated", Name = "Elevated" },
            Display = new MetadataV2ObjectDisplay { HasZ = true },
        };
        var batch = FeatureEditBatch.Create(
            creates: [Feature.Create(0, PointWkb(FlatPoint))],
            updates: [Feature.Create(7, PointWkb(IsoPointZ)), Feature.Create(8, null, ImmutableDictionary<string, object?>.Empty)]);

        var rejections = FeatureEditGate.ValidateGeometryDimensions(resource, batch);

        rejections.Should().ContainSingle().Which.Should().Be(new FeatureEditHookRejection(
            FeatureEditOperationKind.Create, 0, "Layer 'Elevated' has z values; the geometry must include z."));
    }

    [UnitTest]
    public void ValidateGeometryDimensions_LayerWithoutZ_AcceptsEveryGeometry()
    {
        var batch = FeatureEditBatch.Create(creates: [Feature.Create(0, PointWkb(FlatPoint)), Feature.Create(0, PointWkb(IsoPointZ))]);

        FeatureEditGate.ValidateGeometryDimensions(Resource(), batch).Should().BeEmpty();
    }

    private static byte[] PointWkb(uint type)
    {
        var ordinates = type == IsoPointZ ? 3 : 2;
        var wkb = new byte[5 + (ordinates * sizeof(double))];
        wkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(1), type);
        for (var ordinate = 0; ordinate < ordinates; ordinate++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(5 + (ordinate * sizeof(double))), ordinate + 1);
        }

        return wkb;
    }
}
