// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geometry.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Validation;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NetTopologySuite.Operation.Valid;

namespace Honua.Server.Tests.Infrastructure.Validation;

public sealed class FeatureMutationValidatorAntimeridianTests
{
    private const string CrossingPolygonWithHole =
        "POLYGON ((170 0, -170 0, -170 10, 170 10, 170 0), (-176 2, -174 2, -174 8, -176 8, -176 2))";

    private const string CrossingConcavePolygon =
        "POLYGON ((170 0, -170 0, -170 2, 175 2, 175 8, -170 8, -170 10, 170 10, 170 0))";

    private const string CrossingBowtiePolygon =
        "POLYGON ((170 0, -170 10, -170 0, 170 10, 170 0))";

    private const string CrossingPolygonWithHoleCrossingShell =
        "POLYGON ((170 0, -170 0, -170 10, 170 10, 170 0), (-172 2, -168 2, -168 8, -172 8, -172 2))";

    private const string ValidInlandPolygon =
        "POLYGON ((10 0, 20 0, 20 10, 10 10, 10 0))";

    private const string InvalidBowtiePolygon =
        "POLYGON ((10 0, 20 10, 20 0, 10 10, 10 0))";

    [UnitTest]
    public async Task ValidateGeometryAsync_ValidAntimeridianPolygonWithHole_ChecksTopologyAfterCutAndSucceeds()
    {
        var uncut = new WKTReader().Read(CrossingPolygonWithHole);
        new IsValidOp(uncut).IsValid.Should().BeFalse("the planar uncut ring puts the west hole outside the complement shell");
        var topology = new NtsTopologyValidator();
        var validator = CreateValidator(topology);

        var result = await validator.ValidateGeometryAsync(
            Wgs84PolygonResource(),
            ToWkb(CrossingPolygonWithHole),
            CancellationToken.None);

        result.IsValid.Should().BeTrue(result.ErrorMessage);
        topology.ValidatedCount.Should().Be(1);
        var stored = new WKBReader().Read(result.Geometry!);
        stored.Should().BeOfType<MultiPolygon>();
        stored.NumGeometries.Should().Be(2);
        stored.IsValid.Should().BeTrue();
        stored.Area.Should().BeApproximately((20d * 10d) - (2d * 6d), 1e-6);
    }

    [UnitTest]
    public async Task ValidateGeometryAsync_ValidConcaveAntimeridianPolygon_ChecksTopologyAfterCutAndSucceeds()
    {
        var uncut = new WKTReader().Read(CrossingConcavePolygon);
        new IsValidOp(uncut).IsValid.Should().BeFalse("the planar uncut ring self-intersects before cutting");
        var topology = new NtsTopologyValidator();
        var validator = CreateValidator(topology);

        var result = await validator.ValidateGeometryAsync(
            Wgs84PolygonResource(),
            ToWkb(CrossingConcavePolygon),
            CancellationToken.None);

        result.IsValid.Should().BeTrue(result.ErrorMessage);
        topology.ValidatedCount.Should().Be(1);
        var stored = new WKBReader().Read(result.Geometry!);
        stored.Should().BeOfType<MultiPolygon>();
        stored.NumGeometries.Should().Be(3);
        stored.IsValid.Should().BeTrue();
        stored.Area.Should().BeApproximately(110d, 1e-6);
    }

    [UnitTheory]
    [InlineData(CrossingBowtiePolygon, "Self-intersection")]
    [InlineData(CrossingPolygonWithHoleCrossingShell, "Self-intersection")]
    public async Task ValidateGeometryAsync_InvalidAntimeridianPolygons_AreRejectedByTopology(
        string wkt,
        string expectedReason)
    {
        var topology = new NtsTopologyValidator();
        var validator = CreateValidator(topology);

        var result = await validator.ValidateGeometryAsync(
            Wgs84PolygonResource(),
            ToWkb(wkt),
            CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Contain(expectedReason);
        result.Geometry.Should().BeNull();
        topology.ValidatedCount.Should().Be(1);
    }

    [UnitTest]
    public async Task ValidateGeometryAsync_OrdinaryValidAndInvalidPolygons_KeepExistingBehavior()
    {
        var topology = new NtsTopologyValidator();
        var validator = CreateValidator(topology);

        var valid = await validator.ValidateGeometryAsync(
            Wgs84PolygonResource(),
            ToWkb(ValidInlandPolygon),
            CancellationToken.None);
        var invalid = await validator.ValidateGeometryAsync(
            Wgs84PolygonResource(),
            ToWkb(InvalidBowtiePolygon),
            CancellationToken.None);

        valid.IsValid.Should().BeTrue(valid.ErrorMessage);
        invalid.IsValid.Should().BeFalse();
        invalid.ErrorMessage.Should().Contain("Self-intersection");
    }

    [UnitTest]
    public async Task ValidateGeometryAsync_CutExceedingVertexLimit_FailsBeforeTopologyValidation()
    {
        var topology = new NtsTopologyValidator();
        var limits = new LimitsOptions
        {
            Validation = new GeometryValidationOptions
            {
                Mode = ValidationMode.Strict,
                MaxVertices = 10,
            },
            Geometry = new GeometryLimits { MaxVerticesPerGeometry = 6 },
        };
        var validator = CreateValidator(topology, limits);

        var result = await validator.ValidateGeometryAsync(
            Wgs84PolygonResource(),
            ToWkb("POLYGON ((170 0, -170 0, -170 10, 170 10, 170 0))"),
            CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Contain("vertices");
        topology.ValidatedCount.Should().Be(0);
    }

    private static FeatureMutationValidator CreateValidator(
        IGeometryTopologyValidator topology,
        LimitsOptions? limits = null)
    {
        var resolved = limits ?? new LimitsOptions
        {
            Validation = new GeometryValidationOptions { Mode = ValidationMode.Strict },
        };
        var wkbValidator = new WkbGeometryValidator(
            Options.Create(resolved),
            topology,
            NullLogger.Instance);
        return new FeatureMutationValidator(wkbValidator);
    }

    private static MetadataV2Object Wgs84PolygonResource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "layer", Name = "layer" },
        Spatial = new MetadataV2ObjectSpatial
        {
            SpatialReference = MetadataV2SpatialReference.Wgs84,
            GeometryType = MetadataV2GeometryType.Polygon,
        },
    };

    private static byte[] ToWkb(string wkt) => new WKBWriter().Write(new WKTReader().Read(wkt));

    private sealed class NtsTopologyValidator : IGeometryTopologyValidator
    {
        public int ValidatedCount { get; private set; }

        public Task<GeometryValidationResult> ValidateTopologyAsync(
            byte[] wkb,
            CancellationToken cancellationToken = default)
        {
            ValidatedCount++;
            var geometry = new WKBReader().Read(wkb);
            var validOp = new IsValidOp(geometry);
            if (validOp.IsValid)
            {
                return Task.FromResult(GeometryValidationResult.Success());
            }

            return Task.FromResult(GeometryValidationResult.Failure(
                ValidationErrorCode.SelfIntersection,
                validOp.ValidationError?.Message ?? "Invalid geometry topology"));
        }

        public Task<GeometryRepairResult> RepairAsync(
            byte[] wkb,
            CancellationToken cancellationToken = default)
            => Task.FromResult(GeometryRepairResult.Failed("Not used in edit validation."));
    }
}
