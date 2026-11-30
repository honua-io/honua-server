// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Raster.Admission;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class AdminRasterLimitsEndpointTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.Client;
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/limits/raster")]
    public async Task GetRasterLimits_AuthorizedAdmin_ReturnsConfiguredBudgets()
    {
        var response = await _client.GetAsync("/api/v1/admin/limits/raster");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        root.GetProperty("maxOutputCells").GetInt64().Should().Be(RasterAdmissionOptions.DefaultMaxOutputCells);
        root.GetProperty("maxSources").GetInt32().Should().Be(RasterAdmissionOptions.DefaultMaxSources);
        root.GetProperty("maxBands").GetInt32().Should().Be(RasterAdmissionOptions.DefaultMaxBands);
        root.GetProperty("maxDecodedBytes").GetInt64().Should().Be(RasterAdmissionOptions.DefaultMaxDecodedBytes);
        root.GetProperty("maxDbReadBytes").GetInt64().Should().Be(RasterAdmissionOptions.DefaultMaxDbReadBytes);
        root.GetProperty("maxObjectRangeBytes").GetInt64().Should().Be(RasterAdmissionOptions.DefaultMaxObjectRangeBytes);
        root.GetProperty("maxRanges").GetInt32().Should().Be(RasterAdmissionOptions.DefaultMaxRanges);
        root.GetProperty("maxConcurrentGlobal").GetInt32().Should().Be(RasterAdmissionOptions.DefaultMaxConcurrentGlobal);
        root.GetProperty("maxConcurrentPerTenant").GetInt32().Should().Be(RasterAdmissionOptions.DefaultMaxConcurrentPerTenant);
    }
}
