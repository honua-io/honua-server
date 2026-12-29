// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geometry.Domain;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class GeometryValidatorTests
{
    [Fact]
    public void ValidateGsrJson_RingClosureWithinTolerance_DoesNotWarn()
    {
        var options = Options.Create(new LimitsOptions
        {
            Validation = new GeometryValidationOptions
            {
                RingClosureTolerance = 1e-6
            }
        });
        var topologyValidator = Substitute.For<IGeometryTopologyValidator>();
        var validator = new GeometryValidator(options, topologyValidator, NullLogger<GeometryValidator>.Instance);

        var geometry = new GeoServicesGeometry
        {
            Rings = new[]
            {
                new[]
                {
                    new[] { 0.0, 0.0 },
                    new[] { 0.0, 1.0 },
                    new[] { 1.0, 1.0 },
                    new[] { 0.0000005, 0.0 }
                }
            }
        };

        var result = ValidateJson(validator, geometry);

        result.IsValid.Should().BeTrue();
        result.Warnings.Should().NotContain(warning => warning.Code == ValidationErrorCode.UnclosedRing);
    }

    [Fact]
    public void ValidateGsrJson_RingClosureOutsideTolerance_Warns()
    {
        var options = Options.Create(new LimitsOptions
        {
            Validation = new GeometryValidationOptions
            {
                RingClosureTolerance = 1e-6
            }
        });
        var topologyValidator = Substitute.For<IGeometryTopologyValidator>();
        var validator = new GeometryValidator(options, topologyValidator, NullLogger<GeometryValidator>.Instance);

        var geometry = new GeoServicesGeometry
        {
            Rings = new[]
            {
                new[]
                {
                    new[] { 0.0, 0.0 },
                    new[] { 0.0, 1.0 },
                    new[] { 1.0, 1.0 },
                    new[] { 0.0001, 0.0 }
                }
            }
        };

        var result = ValidateJson(validator, geometry);

        result.IsValid.Should().BeTrue();
        result.Warnings.Should().Contain(warning => warning.Code == ValidationErrorCode.UnclosedRing);
    }

    [Fact]
    public void ValidateGsrJson_EmptyGeometryAndInfiniteOrdinates_AreRejected()
    {
        var validator = new GeometryValidator(
            Options.Create(new LimitsOptions()),
            Substitute.For<IGeometryTopologyValidator>(),
            NullLogger<GeometryValidator>.Instance);

        ValidateJson(validator, new GeoServicesGeometry()).IsValid.Should().BeFalse();
        ValidateJson(validator, new GeoServicesGeometry { X = 1, Y = 2, M = double.PositiveInfinity }).IsValid.Should().BeFalse();
        ValidateJson(validator, new GeoServicesGeometry { Points = [[1, 2, double.PositiveInfinity]] }).IsValid.Should().BeFalse();
        ValidateJson(validator, new GeoServicesGeometry { Paths = [[[0, 0, double.NegativeInfinity], [1, 1, 0]]] }).IsValid.Should().BeFalse();
        ValidateJson(validator, new GeoServicesGeometry
        {
            Rings = [[[0, 0, 0, double.PositiveInfinity], [1, 0, 0, 0], [1, 1, 0, 0], [0, 0, 0, 0]]]
        }).IsValid.Should().BeFalse();
    }

    private static GeometryValidationResult ValidateJson(GeometryValidator validator, object? geometry)
        => validator.ValidateEsriJson(geometry);
}
