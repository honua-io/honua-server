// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.Ogc.Classic.Wfs20.Models;
using System.Xml;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[global::Xunit.Trait("Tier", "Fast")]
public class Wfs20ComplianceValidationTests
{
    [Fact]
    public void FilterCapabilities_ShouldAdvertiseOnlyRuntimeSupportedOptionalCapabilities()
    {
        var filterCapabilities = Wfs20FilterCapabilitiesFactory.Build();
        var constraintValues = filterCapabilities.Conformance.Constraints
            .ToDictionary(c => c.Name, c => c.DefaultValue);

        constraintValues["ImplementsQuery"].Should().Be("TRUE");
        constraintValues["ImplementsAdHocQuery"].Should().Be("TRUE");
        constraintValues["ImplementsResourceId"].Should().Be("TRUE");
        constraintValues["ImplementsStandardFilter"].Should().Be("TRUE");
        constraintValues["ImplementsSpatialFilter"].Should().Be("TRUE");
        constraintValues["ImplementsMinTemporalFilter"].Should().Be("TRUE");
        constraintValues["ImplementsTemporalFilter"].Should().Be("FALSE");
        constraintValues["ImplementsExtendedOperators"].Should().Be("FALSE");
        constraintValues["ImplementsFunctions"].Should().Be("FALSE");
        constraintValues.Keys.Should().NotContain(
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
    public void WfsCapabilities_WithFilterCapabilities_ShouldValidateBasicXmlShape()
    {
        var capabilities = CreateSampleWfsCapabilities();
        var isValid = ValidateBasicXmlShape(capabilities, out var validationErrors);

        validationErrors.Should().BeEmpty();
        isValid.Should().BeTrue();
    }

    [Fact]
    public void TemporalCapabilities_ShouldAdvertiseMinimumTemporalOperators()
    {
        var filterCapabilities = Wfs20FilterCapabilitiesFactory.Build();

        filterCapabilities.TemporalCapabilities.Should().NotBeNull();
        filterCapabilities.TemporalCapabilities!.TemporalOperators!.Operators
            .Select(op => op.Name)
            .Should().BeEquivalentTo("After", "Before", "During", "TEquals");
    }

    [Fact]
    public void FunctionDefinitions_ShouldBeOmittedWhenFunctionsConformanceIsFalse()
    {
        var filterCapabilities = Wfs20FilterCapabilitiesFactory.Build();

        filterCapabilities.Functions.Should().BeNull();
        filterCapabilities.Conformance.Constraints
            .Single(c => c.Name == "ImplementsFunctions")
            .DefaultValue.Should().Be("FALSE");
    }

    private static WfsCapabilities CreateSampleWfsCapabilities()
    {
        return new WfsCapabilities
        {
            ServiceIdentification = new ServiceIdentification(),
            ServiceProvider = new ServiceProvider(),
            FilterCapabilities = Wfs20FilterCapabilitiesFactory.Build()
        };
    }

    private static bool ValidateBasicXmlShape(WfsCapabilities capabilities, out List<string> errors)
    {
        errors = new List<string>();

        try
        {
            var serializer = new System.Xml.Serialization.XmlSerializer(typeof(WfsCapabilities));
            using var stringWriter = new StringWriter();
            using var xmlWriter = XmlWriter.Create(stringWriter, new XmlWriterSettings { Indent = true });

            serializer.Serialize(xmlWriter, capabilities);
            var xml = stringWriter.ToString();

            var xmlDoc = new XmlDocument();
            xmlDoc.LoadXml(xml);

            if (xmlDoc.SelectSingleNode("//*[local-name()='Filter_Capabilities']") == null)
            {
                errors.Add("Missing Filter_Capabilities element");
            }

            if (xmlDoc.SelectSingleNode("//*[local-name()='Conformance']") == null)
            {
                errors.Add("Missing Conformance element");
            }

            return errors.Count == 0;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional broad catch: this helper reports serialization/validation failures as
            // assertable errors via `out errors` rather than letting the test crash with a raw exception.
            errors.Add($"XML serialization/validation error: {ex.Message}");
            return false;
        }
    }
}
