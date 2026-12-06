// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.OData;

// The OData seed holds one row with population = 0, so a ratio filter divides by zero in the
// database for that row. Every protocol must answer 400 with the reason, never a generic 500.
[Collection("Database")]
[Protocol(TestProtocols.ODataV4)]
public sealed class FilterDivisionByZeroEndpointTests(ODataProHost host) : IClassFixture<ODataProHost>
{
    private const string DivisionByZeroReason = "Division by zero";

    private readonly HttpClient _client = host.Fixture.Client;

    [IntegrationTheory]
    [InlineData("")]
    [InlineData("&$top=5000")]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /odata/Features({layerId})?$filter=a div b gt n")]
    public async Task ODataFilter_DividesByZeroColumn_ReturnsBadRequest(string paging)
    {
        var filter = Uri.EscapeDataString("founded_year div population gt 2");

        using var response = await _client.GetAsync($"/odata/Features(0)?$filter={filter}{paging}");

        await AssertDivisionByZeroRefusedAsync(response);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items?filter=a / b > n")]
    public async Task OgcFeaturesFilter_DividesByZeroColumn_ReturnsBadRequest()
    {
        var filter = Uri.EscapeDataString("founded_year / population > 2");

        using var response = await _client.GetAsync(
            $"/ogc/features/collections/0/items?filter={filter}&filter-lang=cql2-text");

        await AssertDivisionByZeroRefusedAsync(response);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query?where=a / b > n")]
    public async Task GeoServicesWhere_DividesByZeroColumn_ReturnsReason()
    {
        var where = Uri.EscapeDataString("founded_year / population > 2");

        using var response = await _client.GetAsync(
            $"/rest/services/test/FeatureServer/0/query?where={where}&f=json");

        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain(DivisionByZeroReason);
        body.Should().NotContain("22012");
    }

    private static async Task AssertDivisionByZeroRefusedAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain(DivisionByZeroReason);
        body.Should().NotContain("22012", "the SQL state and database text stay out of client responses");
    }
}
