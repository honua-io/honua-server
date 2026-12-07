// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.OData;

[Collection("Database")]
[Protocol(TestProtocols.ODataV4)]
public sealed class ODataDynamicPropertyTypingEndpointTests(ODataProHost host) : IClassFixture<ODataProHost>
{
    private readonly HttpClient _client = host.Fixture.Client;

    [IntegrationTheory]
    [InlineData("")]
    [InlineData("&$top=1500")]
    [Operation(Operations.Query)]
    [Endpoint("GET /odata/Layers({layerId})/Features")]
    public async Task Features_DateAndTimestampFields_CarryTypeAnnotations(string paging)
    {
        var sanFrancisco = await GetFirstFeatureAsync($"/odata/Layers(0)/Features?$filter=ObjectId eq 1{paging}");

        sanFrancisco.GetProperty("created_date@odata.type").GetString().Should().Be("#Date");
        sanFrancisco.GetProperty("created_date").GetString().Should().Be("2024-06-15");
        sanFrancisco.GetProperty("event_date@odata.type").GetString().Should().Be("#DateTimeOffset");
        DateTimeOffset.Parse(sanFrancisco.GetProperty("event_date").GetString()!, System.Globalization.CultureInfo.InvariantCulture)
            .Should().Be(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero));
        sanFrancisco.GetProperty("event_date").GetString().Should().MatchRegex(@"(Z|[+-]\d{2}:\d{2})$");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /odata/Layers({layerId})/Features?$select=...")]
    public async Task Features_SelectedDateField_KeepsItsAnnotation()
    {
        var feature = await GetFirstFeatureAsync("/odata/Layers(0)/Features?$filter=ObjectId eq 1&$select=created_date");

        feature.GetProperty("created_date@odata.type").GetString().Should().Be("#Date");
        feature.TryGetProperty("event_date@odata.type", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /odata/Layers({layerId})/Features (odata.metadata=none)")]
    public async Task Features_NoMetadata_OmitsTypeAnnotations()
    {
        var feature = await GetFirstFeatureAsync(
            "/odata/Layers(0)/Features?$filter=ObjectId eq 1&$format=application/json;odata.metadata=none");

        feature.TryGetProperty("created_date@odata.type", out _).Should().BeFalse();
    }

    private async Task<JsonElement> GetFirstFeatureAsync(string path)
    {
        using var response = await _client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("value")[0].Clone();
    }
}
