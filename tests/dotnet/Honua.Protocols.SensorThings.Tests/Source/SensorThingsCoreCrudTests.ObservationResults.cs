// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.SensorThings;

public sealed partial class SensorThingsCoreCrudTests
{
    private static readonly string ExpandedLargeResult = "1" + new string('0', 400);
    private static readonly string ExpandedTinyResult = "0." + new string('0', 399) + "1";

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /sta/v1.1/Observations")]
    [Endpoint("PATCH /sta/v1.1/Observations({id})")]
    [Endpoint("GET /sta/v1.1/Observations({id})")]
    public async Task OmObservation_OutOfRangeJsonNumberResult_PreservesJsonOnCreateAndPatch()
    {
        var feature = await SensorThingsTestData.CreateFeatureAsync(_fixture);
        var streamBody = Datastream(1);
        streamBody["observationType"] = "http://www.opengis.net/def/observationType/OGC-OM/2.0/OM_Observation";
        var stream = await CreateAsync("Datastreams", streamBody);

        using var admin = _fixture.CreateAdminClient();
        var createPayload = $"{{\"result\":1e400,\"Datastream\":{{\"@iot.id\":{Id(stream)}}},\"FeatureOfInterest\":{{\"@iot.id\":{feature}}}}}";
        using var createResponse = await admin.PostAsync(
            "/sta/v1.1/Observations",
            new StringContent(createPayload, Encoding.UTF8, "application/json"));
        var createBody = await createResponse.Content.ReadAsStringAsync();
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created, createBody);

        long observationId;
        using (var createdDoc = JsonDocument.Parse(createBody))
        {
            observationId = createdDoc.RootElement.GetProperty("@iot.id").GetInt64();
            AssertStoredJsonNumber(createdDoc.RootElement.GetProperty("result"), "1e400", ExpandedLargeResult);
        }

        await AssertFetchedResultNumberAsync(observationId, "1e400", ExpandedLargeResult);

        using var patchResponse = await admin.PatchAsync(
            $"/sta/v1.1/Observations({observationId})",
            new StringContent("""{"result":1e-400}""", Encoding.UTF8, "application/json"));
        var patchBody = await patchResponse.Content.ReadAsStringAsync();
        patchResponse.StatusCode.Should().Be(HttpStatusCode.OK, patchBody);

        await AssertFetchedResultNumberAsync(observationId, "1e-400", ExpandedTinyResult);
    }

    private async Task AssertFetchedResultNumberAsync(long observationId, string scientificForm, string expandedForm)
    {
        using var response = await _fixture.Client.GetAsync($"/sta/v1.1/Observations({observationId})");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var doc = JsonDocument.Parse(body);
        AssertStoredJsonNumber(doc.RootElement.GetProperty("result"), scientificForm, expandedForm);
    }

    private static void AssertStoredJsonNumber(JsonElement result, string scientificForm, string expandedForm)
    {
        result.ValueKind.Should().Be(JsonValueKind.Number);
        result.GetRawText().Should().BeOneOf(scientificForm, expandedForm);
    }
}
