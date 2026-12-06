// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Services;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Studio;

public sealed class StudioSourceReferenceMatcherTests
{
    private static readonly StudioSourceReferenceQuery _parcels = new()
    {
        SourceIds = new HashSet<string>(StringComparer.Ordinal) { "parcels/0" },
        Locators = [new StudioSourceLocator("parcels", 0)]
    };

    [UnitTheory]
    [InlineData("""{"body":{"layers":[{"sourceId":"parcels/0"}]}}""")]
    [InlineData("""{"dependencies":[{"kind":"layer","ref":"parcels/0"}]}""")]
    [InlineData("""{"body":{"sourceBindings":[{"sourceId":"a","locator":{"serviceId":"parcels","layerId":0}}]}}""")]
    [InlineData("""{"body":{"sourceBindings":[{"sourceId":"a","locator":{"serviceId":"parcels","layerId":"0"}}]}}""")]
    public void References_ContentNamingTheSource_IsTrue(string envelope)
    {
        using var document = JsonDocument.Parse(envelope);

        StudioSourceReferenceMatcher.References(document.RootElement, _parcels).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("""{"body":{"layers":[{"sourceId":"parcels/1"}]}}""")]
    [InlineData("""{"body":{"sourceBindings":[{"locator":{"serviceId":"roads","layerId":0}}]}}""")]
    [InlineData("""{"body":{"title":"parcels/0"}}""")]
    public void References_ContentNamingAnotherSource_IsFalse(string envelope)
    {
        using var document = JsonDocument.Parse(envelope);

        StudioSourceReferenceMatcher.References(document.RootElement, _parcels).Should().BeFalse();
    }

    [UnitTest]
    public void References_EmptyQuery_IsFalse()
    {
        using var document = JsonDocument.Parse("""{"body":{"layers":[{"sourceId":"parcels/0"}]}}""");
        var empty = new StudioSourceReferenceQuery { SourceIds = new HashSet<string>(), Locators = [] };

        StudioSourceReferenceMatcher.References(document.RootElement, empty).Should().BeFalse();
    }
}
