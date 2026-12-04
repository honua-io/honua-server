// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geometry.Domain;
using Honua.Infrastructure.Validation;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure.Validation;

// An edit that sends invalid geometry is refused with the reason and location PostGIS gives, whatever repair the
// topology validator could offer: edits never store a shape the client did not send.
[Protocol(TestProtocols.FeatureServer)]
[Protocol(TestProtocols.OgcApiFeatures)]
[Protocol(TestProtocols.Wfs20)]
[Operation(Operations.Create)]
public sealed class WkbGeometryValidatorEditRefusalTests
{
    private const string BowTie = "POLYGON ((0 0, 2 2, 2 0, 0 2, 0 0))";

    [UnitTest]
    public async Task ValidateCompleteAsync_InvalidGeometryUnderTheDefaultMode_IsRefusedWithItsReasonAndNeverRepaired()
    {
        var topology = Substitute.For<IGeometryTopologyValidator>();
        topology.ValidateTopologyAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(GeometryValidationResult.Failure(ValidationErrorCode.SelfIntersection, "Self-intersection[1 1]"));
        topology.RepairAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(GeometryRepairResult.Repaired(Wkb("MULTIPOLYGON (((0 0, 1 1, 0 2, 0 0)), ((1 1, 2 0, 2 2, 1 1)))")));
        var validator = new WkbGeometryValidator(Options.Create(new LimitsOptions()), topology, NullLogger.Instance);

        var result = await validator.ValidateCompleteAsync(Wkb(BowTie));

        result.IsValid.Should().BeFalse();
        result.WasRepaired.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Message.Should().Be("Self-intersection[1 1]");
        await topology.DidNotReceive().RepairAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>());
    }

    private static byte[] Wkb(string wkt) => new WKBWriter().Write(new WKTReader().Read(wkt));
}
