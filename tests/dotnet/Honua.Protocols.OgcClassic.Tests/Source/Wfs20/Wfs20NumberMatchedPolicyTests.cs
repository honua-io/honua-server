// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Configuration;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed class Wfs20NumberMatchedPolicyTestsFixture : IAsyncLifetime
{
    public WebAppFixture App { get; } = new WebAppFixture()
        .ConfigureWebHost(builder =>
            builder.ConfigureAppConfiguration((_, configBuilder) =>
                configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Wfs20:NumberMatchedPolicy"] = "UnknownWhenExpensive"
                })));

    public Task InitializeAsync() => App.InitializeAsync();

    public Task DisposeAsync() => App.DisposeAsync();
}

[Protocol(TestProtocols.Wfs20)]
[Operation(Operations.Query)]
[Collection("Database")]
public sealed class Wfs20NumberMatchedPolicyTests : IClassFixture<Wfs20NumberMatchedPolicyTestsFixture>
{
    private readonly WebAppFixture _fixture;

    public Wfs20NumberMatchedPolicyTests(Wfs20NumberMatchedPolicyTestsFixture fixture)
    {
        _fixture = fixture.App;
    }

    [IntegrationTest]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_GeoJsonOutput_WithUnknownNumberMatchedPolicy_OmitsNumberMatched()
    {
        const string outputFormat = "application/geo%2Bjson";
        var response = await _fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES=Test_Layer&OUTPUTFORMAT={outputFormat}&COUNT=1");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);

        using var document = JsonDocument.Parse(content);
        document.RootElement.GetProperty("type").GetString().Should().Be("FeatureCollection");
        document.RootElement.TryGetProperty("numberMatched", out _).Should().BeFalse();
        document.RootElement.GetProperty("numberReturned").GetInt32().Should().Be(1);

        var features = document.RootElement.GetProperty("features").EnumerateArray().ToArray();
        features.Should().HaveCount(1);
        features[0].GetProperty("id").ValueKind.Should().BeOneOf(JsonValueKind.String, JsonValueKind.Number);
        features[0].GetProperty("properties").TryGetProperty("id", out _).Should().BeFalse();
        features[0].GetProperty("properties").TryGetProperty("objectid", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_ResultTypeHits_WithUnknownNumberMatchedPolicy_StillReturnsExactCount()
    {
        var response = await _fixture.Client.GetAsync(
            "/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAME=Test_Layer&RESULTTYPE=hits");

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("numberMatched=");
        content.Should().NotContain("numberMatched=\"unknown\"");
    }

    [IntegrationTest]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_CsvWithAliasAndUnknownNumberMatchedPolicy_UsesExposedHeadersAndEvaluatedValues()
    {
        var original = _fixture.GetCurrentV2GraphSnapshot().Graph;
        Wfs20EndpointsTests.ConfigureCsvAliasAndComputedField(_fixture);
        try
        {
            await Wfs20EndpointsTests.AssertCsvUsesExposedFieldsAsync(_fixture.Client);
        }
        finally
        {
            _fixture.MutateV2Graph(_ => original);
        }
    }
}
