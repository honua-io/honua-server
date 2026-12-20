// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Fes20;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[global::Xunit.Trait("Tier", "Fast")]
public class Wfs20FilterCapabilitiesComplianceTests
{
    [Fact]
    public void FilterCapabilities_TemporalConformance_ShouldAdvertiseMinimumTemporalFilterSupport()
    {
        var filterCapabilities = Wfs20FilterCapabilitiesFactory.Build();
        var constraintDict = filterCapabilities.Conformance.Constraints
            .ToDictionary(c => c.Name, c => c.DefaultValue);

        filterCapabilities.TemporalCapabilities.Should().NotBeNull();
        filterCapabilities.TemporalCapabilities!.TemporalOperators!.Operators
            .Select(op => op.Name)
            .Should().BeEquivalentTo("After", "Before", "During", "TEquals");
        constraintDict["ImplementsMinTemporalFilter"].Should().Be("TRUE");
        constraintDict["ImplementsTemporalFilter"].Should().Be("FALSE");
        constraintDict.Should().NotContainKey("ImplementsTemporalInstant");
        constraintDict.Should().NotContainKey("ImplementsTemporalPeriod");
    }

    [Fact]
    public void FilterCapabilities_FunctionsAndCql2_ShouldAdvertiseRuntimeSupportedCapabilities()
    {
        var filterCapabilities = Wfs20FilterCapabilitiesFactory.Build();
        var constraintDict = filterCapabilities.Conformance.Constraints
            .ToDictionary(c => c.Name, c => c.DefaultValue);

        filterCapabilities.Functions.Should().BeNull();
        constraintDict["ImplementsFunctions"].Should().Be("FALSE");
        constraintDict["ImplementsExtendedOperators"].Should().Be("FALSE");
        constraintDict.Keys.Should().NotContain(
        [
            "ImplementsBBOX",
            "ImplementsDistanceBuffer",
            "ImplementsTemporalInstant",
            "ImplementsTemporalPeriod",
            "ImplementsArithmeticOperators",
            "ImplementsLogicalOperators",
            "ImplementsComparisonOperators",
            "ImplementsCQL2Text",
            "ImplementsCQL2JSON",
            "ImplementsCQL2BasicCQL",
            "ImplementsCQL2AdvancedComparison",
            "ImplementsCQL2BasicSpatial",
            "ImplementsCQL2SpatialOperators",
            "ImplementsCQL2TemporalOperators",
            "ImplementsCQL2ArrayOperators",
            "ImplementsCQL2Functions"
        ]);
    }

    [Fact]
    public void FilterCapabilities_SpatialAndComparisonOperators_ShouldMatchRuntimeSupport()
    {
        var filterCapabilities = Wfs20FilterCapabilitiesFactory.Build();

        var comparisonOperators = filterCapabilities.ScalarCapabilities!.ComparisonOperators!.Operators
            .Select(op => op.Name)
            .ToArray();
        foreach (var expected in new[]
                 {
                     "PropertyIsEqualTo",
                     "PropertyIsNotEqualTo",
                     "PropertyIsLessThan",
                     "PropertyIsGreaterThan",
                     "PropertyIsLessThanOrEqualTo",
                     "PropertyIsGreaterThanOrEqualTo",
                     "PropertyIsLike",
                     "PropertyIsNil",
                     "PropertyIsNull",
                     "PropertyIsBetween"
                 })
        {
            comparisonOperators.Should().Contain(expected);
        }
        comparisonOperators.Should().NotContain("PropertyIsIn");
        comparisonOperators.Should().NotContain("PropertyIsNotIn");

        var geometryOperands = filterCapabilities.SpatialCapabilities!.GeometryOperands!.Operands
            .Select(op => op.Name.Name)
            .ToArray();
        geometryOperands.Should().BeEquivalentTo("Envelope", "Point", "LineString", "Curve", "Polygon", "Surface");

        var spatialOperators = filterCapabilities.SpatialCapabilities.SpatialOperators!.Operators
            .Select(op => op.Name)
            .ToArray();
        foreach (var expected in new[]
                 {
                     "BBOX",
                     "Intersects",
                     "Contains",
                     "Within",
                     "Crosses",
                     "Touches",
                     "Overlaps",
                     "Disjoint",
                     "Equals",
                     "DWithin",
                     "Beyond"
                 })
        {
            spatialOperators.Should().Contain(expected);
        }
        spatialOperators.Should().NotContain("EnvelopeIntersects");
        spatialOperators.Should().NotContain("Relate");
    }

    [Fact]
    public void FilterCapabilities_EveryAdvertisedTemporalOperator_IsEvaluatedByTheFilterParser()
    {
        var advertised = Wfs20FilterCapabilitiesFactory.Build().TemporalCapabilities!.TemporalOperators!.Operators
            .Select(op => op.Name)
            .ToArray();

        advertised.Should().NotBeEmpty("Temporal_Capabilities must advertise at least one temporal operator");

        foreach (var name in advertised)
        {
            var filter = Fes20Parser.ParseFilter(
                "<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\" xmlns:gml=\"http://www.opengis.net/gml/3.2\">"
                + $"<fes:{name}><fes:ValueReference>observed_at</fes:ValueReference>"
                + "<gml:TimeInstant gml:id=\"t1\"><gml:timePosition>2026-03-15T12:00:00Z</gml:timePosition></gml:TimeInstant>"
                + $"</fes:{name}></fes:Filter>");

            filter.Should().BeOfType<TemporalPredicate>(because: $"{name} is advertised in Temporal_Capabilities");
        }
    }
}
