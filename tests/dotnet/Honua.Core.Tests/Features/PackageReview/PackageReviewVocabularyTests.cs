// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.PackageReview.Domain;

namespace Honua.Core.Tests.Features.PackageReview;

public sealed class PackageReviewVocabularyTests
{
    [Theory]
    [Trait("Tier", "Fast")]
    [InlineData("map")]
    [InlineData("app")]
    public void ReviewFamilies_AcceptCanonicalNames(string family)
        => PackageReviewFamilies.IsKnown(family).Should().BeTrue();

    [Theory]
    [Trait("Tier", "Fast")]
    [InlineData("map_package")]
    [InlineData("app_package")]
    public void ReviewFamilies_RejectRetiredNames(string family)
        => PackageReviewFamilies.IsKnown(family).Should().BeFalse();

    [Theory]
    [Trait("Tier", "Fast")]
    [InlineData("honua_publish_map", "publish_map")]
    [InlineData("honua_publish_service", "publish_service")]
    [InlineData("honua_publish_result", "publish_result")]
    public void CapabilityTools_UseCanonicalNames(string tool, string standardName)
    {
        var descriptor = new CapabilityRegistry().Find(CapabilityRegistry.McpToolIdPrefix + tool["honua_".Length..]);
        descriptor.Should().NotBeNull();
        descriptor!.StandardName.Should().Be(standardName);
    }

    [Theory]
    [Trait("Tier", "Fast")]
    [InlineData("published-services", "serviceId")]
    [InlineData("deployments", "deploymentId")]
    public void CapabilityResources_UseCanonicalNames(string family, string id)
    {
        var descriptor = new CapabilityRegistry().Find(CapabilityRegistry.McpResourceIdPrefix + family);
        descriptor.Should().NotBeNull();
        descriptor!.ResourceUriTemplates.Should().ContainSingle().Which.Should().Be($"honua://{family}/{{{id}}}");
    }
}
