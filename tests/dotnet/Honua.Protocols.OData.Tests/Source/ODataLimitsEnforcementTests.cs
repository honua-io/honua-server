// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Protocols.OData;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Protocols.OData;

[Collection("Database")]
[Protocol(TestProtocols.ODataV4)]
public sealed class ODataLimitsEnforcementTests : IAsyncLifetime
{
    private const int ConfiguredMaxPageSize = 5;
    private readonly WebAppFixture _fixture = new WebAppFixture()
        .ConfigureWebHost(builder => builder
            .UseSetting("OData:MaxPageSize", ConfiguredMaxPageSize.ToString(CultureInfo.InvariantCulture)));
    private const int TestLayerId = 0;

    public async Task InitializeAsync()
    {
        // All segments are relative literal path fragments (not user input), so none can be
        // rooted and silently drop earlier arguments.
        _fixture.UseSeed(Path.Join("tests", "seed", "odata.yaml"));
        await _fixture.InitializeAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Pagination)]
    [Endpoint("GET /odata/Features({layerId})?$top={max+1}")]
    public async Task Features_WithTopExceedingMaxRecordCount_ReturnsPageClampedToMaxPageSize()
    {
        var limits = _fixture.GetService<IOptions<LimitsOptions>>().Value;
        var odataOptions = _fixture.GetService<IOptions<ODataOptions>>().Value;
        odataOptions.MaxPageSize.Should().Be(ConfiguredMaxPageSize);
        var excessiveTop = limits.Query.MaxRecordCount + 1;

        var response = await _fixture.Client.GetAsync(
            $"/odata/Features({TestLayerId})?$top={excessiveTop}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("value").GetArrayLength()
            .Should().Be(ConfiguredMaxPageSize);
        document.RootElement.TryGetProperty("@odata.nextLink", out var nextLink).Should().BeTrue();
        nextLink.GetString().Should().NotBeNullOrWhiteSpace();
    }

    [IntegrationTest]
    [Operation(Operations.Pagination)]
    [Endpoint("GET /odata/Features({layerId})?$skip={max+1}")]
    public async Task Features_WithSkipExceedingMaxOffset_ReturnsBadRequest()
    {
        var limits = _fixture.GetService<IOptions<LimitsOptions>>().Value;
        var excessiveSkip = limits.Query.MaxOffset + 1;

        var response = await _fixture.Client.GetAsync(
            $"/odata/Features({TestLayerId})?$skip={excessiveSkip}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await AssertODataErrorAsync(response, "Maximum offset");
    }

    private static async Task AssertODataErrorAsync(HttpResponseMessage response, string expectedMessageFragment)
    {
        var content = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(content);

        document.RootElement.TryGetProperty("error", out var error).Should().BeTrue();
        error.TryGetProperty("details", out var details).Should().BeTrue();

        var messages = details.EnumerateArray()
            .Select(detail => detail.GetProperty("message").GetString())
            .Where(message => !string.IsNullOrWhiteSpace(message))
            .ToArray();

        messages.Should().Contain(message => message!.Contains(expectedMessageFragment));
    }
}
