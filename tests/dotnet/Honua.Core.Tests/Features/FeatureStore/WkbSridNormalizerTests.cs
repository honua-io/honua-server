// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.FeatureStore;

public sealed class WkbSridNormalizerTests
{
    [UnitTest]
    public void RemoveEmbeddedSrid_StandardWkbWithoutSrid_ReturnsOriginalReference()
    {
        var wkb = new byte[1 + sizeof(uint) + (2 * sizeof(double))];
        wkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(1), 1u);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(5), 10.5);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(13), 20.25);

        var result = WkbSridNormalizer.RemoveEmbeddedSrid(wkb);

        Assert.Same(wkb, result);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(0xA0000001u, 3)]
    [InlineData(0x60000001u, 3)]
    [InlineData(0xE0000001u, 4)]
    public void RemoveEmbeddedSrid_PreservesDimensionalFlagsAndOrdinateBytes(uint rawType, int ordinates)
    {
        var ewkb = CreatePoint(rawType, ordinates);

        var result = WkbSridNormalizer.RemoveEmbeddedSrid(ewkb);

        Assert.Equal(rawType & ~0x20000000u, BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(1)));
        Assert.Equal(ewkb.AsSpan(9).ToArray(), result.AsSpan(5).ToArray());
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void RemoveEmbeddedSrid_RemovesNestedCollectionSridsWithoutChangingPayload()
    {
        var child = CreatePoint(0x20000001u, 2);
        var collection = new byte[1 + (3 * sizeof(uint)) + child.Length];
        collection[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(collection.AsSpan(1), 0x20000004u);
        BinaryPrimitives.WriteUInt32LittleEndian(collection.AsSpan(5), 4326u);
        BinaryPrimitives.WriteUInt32LittleEndian(collection.AsSpan(9), 1u);
        child.CopyTo(collection, 13);

        var result = WkbSridNormalizer.RemoveEmbeddedSrid(collection);

        Assert.Equal(collection.Length - (2 * sizeof(uint)), result.Length);
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(1)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(5)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(10)));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void RemoveEmbeddedSrid_TruncatedInput_ReturnsOriginalReference()
    {
        var truncated = new byte[] { 1, 1, 0, 0, 0x20, 0xE6, 0x10 };

        var result = WkbSridNormalizer.RemoveEmbeddedSrid(truncated);

        Assert.Same(truncated, result);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void RemoveEmbeddedSrid_TrailingJunk_ReturnsOriginalReference()
    {
        var valid = CreatePoint(0x20000001u, 2);
        var withJunk = valid.Concat(new byte[] { 0xCA, 0xFE }).ToArray();

        var result = WkbSridNormalizer.RemoveEmbeddedSrid(withJunk);

        Assert.Same(withJunk, result);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void RemoveEmbeddedSrid_UnsupportedGeometryType_ReturnsOriginalReference()
    {
        var unsupported = new byte[] { 1, 99, 0, 0, 0 };

        var result = WkbSridNormalizer.RemoveEmbeddedSrid(unsupported);

        Assert.Same(unsupported, result);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void RemoveEmbeddedSrid_MismatchedCollectionChildType_ReturnsOriginalReference()
    {
        var childLineString = new byte[] { 1, 2, 0, 0, 0, 0, 0, 0, 0 };
        var multiPoint = new byte[1 + sizeof(uint) + sizeof(uint) + childLineString.Length];
        multiPoint[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(multiPoint.AsSpan(1), 4u);
        BinaryPrimitives.WriteUInt32LittleEndian(multiPoint.AsSpan(5), 1u);
        childLineString.CopyTo(multiPoint, 9);

        var result = WkbSridNormalizer.RemoveEmbeddedSrid(multiPoint);

        Assert.Same(multiPoint, result);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(3u, false, false)]
    [InlineData(1003u, true, false)]
    [InlineData(2003u, false, true)]
    [InlineData(3007u, true, true)]
    [InlineData(0x80000007u, true, false)]
    [InlineData(0x40000007u, false, true)]
    public void TryGetDeclaredOrdinates_EmptyGeometry_UsesDeclaredType(uint type, bool expectedZ, bool expectedM)
    {
        var wkb = EmptyGeometry(type);
        Assert.True(WkbSridNormalizer.TryGetDeclaredOrdinates(wkb, out var hasZ, out var hasM));
        Assert.Equal(expectedZ, hasZ);
        Assert.Equal(expectedM, hasM);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(0xA0000001u, 3, true, false)]
    [InlineData(0x60000001u, 3, false, true)]
    [InlineData(0xE0000001u, 4, true, true)]
    public void TryGetDeclaredOrdinates_EwkbSrid_SkipsSridWord(uint type, int ordinates, bool expectedZ, bool expectedM)
    {
        var wkb = CreatePoint(type, ordinates);
        Assert.True(WkbSridNormalizer.TryGetDeclaredOrdinates(wkb, out var hasZ, out var hasM));
        Assert.Equal(expectedZ, hasZ);
        Assert.Equal(expectedM, hasM);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void TryGetDeclaredOrdinates_MixedEwkbZAndIsoM_PrefersIsoM()
    {
        var wkb = CreatePoint(0xA0000000u | 2001u, 3);
        Assert.True(WkbSridNormalizer.TryGetDeclaredOrdinates(wkb, out var hasZ, out var hasM));
        Assert.False(hasZ);
        Assert.True(hasM);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void TryGetDeclaredOrdinates_MixedEwkbMAndIsoZ_PrefersIsoZ()
    {
        var wkb = CreatePoint(0x60000000u | 1001u, 3);
        Assert.True(WkbSridNormalizer.TryGetDeclaredOrdinates(wkb, out var hasZ, out var hasM));
        Assert.True(hasZ);
        Assert.False(hasM);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void TryGetDeclaredOrdinates_NestedMixedEndianDimensions_AggregatesChildren()
    {
        var zChild = EmptyGeometry(1003u);
        var mChild = EmptyGeometry(2007u);
        mChild[0] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(mChild.AsSpan(1), 2007u);
        var collection = WrapCollection(zChild.Concat(mChild).ToArray(), 2);
        Assert.True(WkbSridNormalizer.TryGetDeclaredOrdinates(collection, out var hasZ, out var hasM));
        Assert.True(hasZ);
        Assert.True(hasM);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(127, true)]
    [InlineData(128, false)]
    public void TryGetDeclaredOrdinates_NestingBudget_IsBounded(int wrappers, bool expected)
    {
        var wkb = EmptyGeometry(1003u);
        for (var i = 0; i < wrappers; i++)
        {
            wkb = WrapCollection(wkb, 1);
        }

        Assert.Equal(expected, WkbSridNormalizer.TryGetDeclaredOrdinates(wkb, out var hasZ, out var hasM));
        Assert.Equal(expected, hasZ);
        Assert.False(hasM);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void TryGetDeclaredOrdinates_MalformedInput_ResetsFlags()
    {
        var valid = EmptyGeometry(1003u);
        byte[][] invalid = [[], valid[..^1], [.. valid, 1], EmptyGeometry(99u),
            WrapCollection([1, 1, 0, 0, 0], 1), WrapCollection(valid, uint.MaxValue)];
        foreach (var wkb in invalid)
        {
            Assert.False(WkbSridNormalizer.TryGetDeclaredOrdinates(wkb, out var hasZ, out var hasM));
            Assert.False(hasZ);
            Assert.False(hasM);
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ExtractCollectionGeometries_CollectionWithEmbeddedSrids_ReturnsNormalizedChildGeometries()
    {
        var first = CreatePoint(0x20000001u, 2);
        var second = CreatePoint(0x20000001u, 2);
        var collection = new byte[1 + (3 * sizeof(uint)) + first.Length + second.Length];
        collection[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(collection.AsSpan(1), 0x20000004u);
        BinaryPrimitives.WriteUInt32LittleEndian(collection.AsSpan(5), 4326u);
        BinaryPrimitives.WriteUInt32LittleEndian(collection.AsSpan(9), 2u);
        first.CopyTo(collection, 13);
        second.CopyTo(collection, 13 + first.Length);

        var parts = WkbSridNormalizer.ExtractCollectionGeometries(collection);

        Assert.NotNull(parts);
        Assert.Equal(2, parts.Count);
        Assert.Equal(WkbSridNormalizer.RemoveEmbeddedSrid(first), parts[0]);
        Assert.Equal(WkbSridNormalizer.RemoveEmbeddedSrid(second), parts[1]);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ExtractCollectionGeometries_NonCollectionOrMalformed_ReturnsNull()
    {
        var singlePoint = CreatePoint(0x20000001u, 2);
        var withTrailingJunk = WrapCollection(WkbSridNormalizer.RemoveEmbeddedSrid(singlePoint), 1).Concat(new byte[] { 0xFF }).ToArray();

        Assert.Null(WkbSridNormalizer.ExtractCollectionGeometries(singlePoint));
        Assert.Null(WkbSridNormalizer.ExtractCollectionGeometries([0x01]));
        Assert.Null(WkbSridNormalizer.ExtractCollectionGeometries(withTrailingJunk));
        Assert.Null(WkbSridNormalizer.ExtractCollectionGeometries(WrapCollection(EmptyGeometry(1003u), uint.MaxValue)));
    }

    private static byte[] EmptyGeometry(uint type)
    {
        var wkb = new byte[9];
        wkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(1), type);
        return wkb;
    }

    private static byte[] WrapCollection(byte[] children, uint count)
    {
        var wkb = new byte[9 + children.Length];
        wkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(1), 7u);
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(5), count);
        children.CopyTo(wkb, 9);
        return wkb;
    }

    private static byte[] CreatePoint(uint rawType, int ordinates)
    {
        var ewkb = new byte[1 + sizeof(uint) + sizeof(uint) + (ordinates * sizeof(double))];
        ewkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(ewkb.AsSpan(1), rawType);
        BinaryPrimitives.WriteUInt32LittleEndian(ewkb.AsSpan(5), 4326u);
        for (var ordinate = 0; ordinate < ordinates; ordinate++)
        {
            BinaryPrimitives.WriteDoubleLittleEndian(
                ewkb.AsSpan(9 + (ordinate * sizeof(double))),
                ordinate + 0.25);
        }

        return ewkb;
    }
}
