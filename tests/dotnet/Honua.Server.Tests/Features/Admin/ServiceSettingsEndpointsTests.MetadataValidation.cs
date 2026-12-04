// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class ServiceSettingsEndpointsTests
{
    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/metadata")]
    public async Task UpdateLayerMetadata_UnknownTimeField_ReturnsBadRequestNamingTheFieldAndSavesNothing()
    {
        var store = _fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>();
        var before = await store.GetCurrentAsync();
        store.ValidatesSaves = true;
        try
        {
            using var response = await _client.PutAsJsonAsync(
                "/api/v1/admin/services/test/layers/0/metadata",
                new { timeInfo = new { startTimeField = "no_such_time_field" } });

            var payload = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, payload);
            payload.Should().Contain("no_such_time_field").And.Contain("startTimeField").And.Contain("not declared");
            (await store.GetCurrentAsync()).Etag.Should().Be(before.Etag);
        }
        finally
        {
            store.ValidatesSaves = false;
        }
    }
}
