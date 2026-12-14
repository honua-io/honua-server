// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Styling;

// The seeded test layer's own OGC API style, addressed by the layer's catalog id.
internal static class TestLayerStyle
{
    public static string Id(WebAppFixture fixture)
        => fixture.GetCurrentV2GraphSnapshot().Index.ResourcesByStorageLayerId[WebAppFixture.TestLayerId].Metadata.Id;

    // Every feature collection publishes a style, so the list holds more than the seeded one:
    // resolve the seeded layer's own style id and prove it is listed.
    public static async Task<string> ListedIdAsync(WebAppFixture fixture, HttpClient adminClient)
    {
        var styleId = Id(fixture);
        var response = await adminClient.GetAsync("/ogc/styles");
        response.Be200Ok();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("styles").EnumerateArray()
            .Select(style => style.GetProperty("id").GetString())
            .Should().Contain(styleId);
        return styleId;
    }
}
