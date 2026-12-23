// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geometry.Domain;
using Honua.Infrastructure.Validation;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure.Validation;

public sealed class WkbGeometryValidatorTrailingBytesTests
{
    [UnitTest]
    public void ValidateWkb_TrailingBytesOrConcatenatedGeometry_ReturnsInvalidWkbStructure()
    {
        var point = new WKBWriter().Write(new GeometryFactory().CreatePoint(new Coordinate(1, 2)));
        var validator = new WkbGeometryValidator(
            Options.Create(new LimitsOptions()),
            Substitute.For<IGeometryTopologyValidator>(),
            NullLogger.Instance);

        validator.ValidateWkb([.. point, 0x00]).Errors.Should().ContainSingle()
            .Which.Code.Should().Be(ValidationErrorCode.InvalidWkbStructure);
        validator.ValidateWkb([.. point, .. point]).Errors.Should().ContainSingle()
            .Which.Code.Should().Be(ValidationErrorCode.InvalidWkbStructure);
        validator.ValidateWkb(point).IsValid.Should().BeTrue();
    }

    [UnitTest]
    public void ValidateWkb_MixedEwkbAndIsoFlags_PrefersIsoDimension()
    {
        var wkb = new byte[1 + 4 + (3 * 8)];
        wkb[0] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(wkb.AsSpan(1), 0x80000000u | 2001u);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(5), 1.0);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(13), 2.0);
        BinaryPrimitives.WriteDoubleLittleEndian(wkb.AsSpan(21), 3.0);

        var validator = new WkbGeometryValidator(
            Options.Create(new LimitsOptions()),
            Substitute.For<IGeometryTopologyValidator>(),
            NullLogger.Instance);

        validator.ValidateWkb(wkb).IsValid.Should().BeTrue();
    }
}
