// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;

namespace Honua.TestKit.Extensions;

public static class GeoServicesSuccessAssertions
{
    public static async Task<JsonElement> ReadGeoServicesSuccessAsync(this HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "{0}", body);

        using var document = JsonDocument.Parse(body);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse(
            "a GeoServices error is also sent with status 200: {0}", body);
        return document.RootElement.Clone();
    }

    public static JsonElement[] FeatureAttributes(this JsonElement featureSet)
        => [.. featureSet.GetProperty("features").EnumerateArray().Select(static feature => feature.GetProperty("attributes"))];

    public static long[] ObjectIds(this JsonElement featureSet)
        => [.. featureSet.FeatureAttributes().Select(static attributes => attributes.GetProperty("objectid").GetInt64())];
}
