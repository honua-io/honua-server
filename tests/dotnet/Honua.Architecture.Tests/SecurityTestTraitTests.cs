// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class SecurityTestTraitTests
{
    [ArchitectureTest]
    [SecurityTest("Self-test verifying SecurityTestAttribute emits Category=Security via xUnit trait discovery.")]
    public void SecurityTestAttribute_ImplementsITraitAttribute_AndEmitsCategorySecurity()
    {
        var type = typeof(SecurityTestAttribute);
        type.Should().Implement<ITraitAttribute>();

        var discovererAttr = type.GetCustomAttribute<TraitDiscovererAttribute>();
        discovererAttr.Should().NotBeNull();

        var ctorArgs = type.CustomAttributes
            .Single(a => a.AttributeType == typeof(TraitDiscovererAttribute))
            .ConstructorArguments;
        ctorArgs.Should().HaveCount(2);
        ctorArgs[0].Value.Should().Be(typeof(SecurityTestDiscoverer).FullName);
        ctorArgs[1].Value.Should().Be(typeof(SecurityTestDiscoverer).Assembly.GetName().Name);

        var discoverer = new SecurityTestDiscoverer();
        var attributeData = typeof(SecurityTestTraitTests)
            .GetMethod(nameof(SecurityTestAttribute_ImplementsITraitAttribute_AndEmitsCategorySecurity))!
            .CustomAttributes
            .Single(a => a.AttributeType == typeof(SecurityTestAttribute));
        var attributeInfo = new ReflectionAttributeInfo(attributeData);
        var traits = discoverer.GetTraits(attributeInfo).ToArray();

        traits.Should().ContainSingle()
            .Which.Should().Be(new KeyValuePair<string, string>("Category", "Security"));
    }
}
