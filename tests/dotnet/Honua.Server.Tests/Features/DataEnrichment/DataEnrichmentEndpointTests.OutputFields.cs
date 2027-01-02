// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.DataEnrichment;

public sealed partial class DataEnrichmentEndpointTests
{
    [IntegrationTheory]
    [InlineData("outputFields")]
    [InlineData("attributes")]
    [InlineData("aggregates")]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_UnknownDatasetField_ReturnsSameBadRequestAsHiddenField(string surface)
    {
        const string unknownField = "popluation";
        const string hiddenField = "description";
        var originalFields = _fixture.GetCurrentV2GraphSnapshot().Index.ResourcesByStorageLayerId[1].SchemaFields;
        try
        {
            _fixture.UpdateV2ResourceSchemaField(1, new MetadataV2Field
            {
                Name = hiddenField,
                Type = MetadataV2FieldType.String,
                Nullable = true,
                Hidden = true,
            });

            var (unknownStatus, unknownTitle, unknownDetail) = await PostEnrichErrorAsync(surface, unknownField);
            var (hiddenStatus, hiddenTitle, hiddenDetail) = await PostEnrichErrorAsync(surface, hiddenField);

            unknownStatus.Should().Be(HttpStatusCode.BadRequest);
            hiddenStatus.Should().Be(HttpStatusCode.BadRequest);
            unknownTitle.Should().Be(hiddenTitle);
            unknownDetail.Replace(unknownField, "<field>", StringComparison.Ordinal)
                .Should().Be(hiddenDetail.Replace(hiddenField, "<field>", StringComparison.Ordinal));
        }
        finally
        {
            _fixture.RestoreV2ResourceSchemaFields(1, originalFields);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_ObjectIdField_IsAllowedInAggregates()
    {
        var payload = JsonSerializer.Serialize(new
        {
            datasetKey = DatasetKey,
            sourceLayerId = WebAppFixture.TestLayerId,
            aggregates = new[] { new { statisticType = "count", onField = "objectid", outName = "cnt_oid" } },
        });

        using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await _fixture.Client.PostAsync("/api/enrich", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTheory]
    [InlineData("outputFields", "objectid")]
    [InlineData("attributes", "objectid")]
    [InlineData("outputFields", "matchCount")]
    [InlineData("attributes", "geometry")]
    [InlineData("outputFields", "attributes")]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_CarriedFieldNamedLikeAnOutputField_IsRefusedInsteadOfReplacingIt(string surface, string fieldName)
    {
        var (statusCode, _, detail) = await PostEnrichErrorAsync(surface, fieldName);

        statusCode.Should().Be(HttpStatusCode.BadRequest);
        detail.Should().Contain($"Invalid {surface}").And.Contain("collides with a reserved enrichment output field");
    }

    [IntegrationTheory]
    [InlineData("objectId")]
    [InlineData("MATCHCOUNT")]
    [InlineData("attributes")]
    [InlineData(" geometry ")]
    [Operation(Operations.Enrich)]
    [Endpoint("POST /api/enrich")]
    public async Task Enrich_AggregateNamedLikeAnOutputField_IsRefusedInsteadOfReplacingIt(string outName)
    {
        var payload = JsonSerializer.Serialize(new
        {
            datasetKey = DatasetKey,
            sourceLayerId = WebAppFixture.TestLayerId,
            aggregates = new[] { new { statisticType = "count", onField = "objectid", outName } },
        });
        using var requestContent = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await _fixture.Client.PostAsync("/api/enrich", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("collides with a reserved enrichment output field");
    }

    private async Task<(HttpStatusCode StatusCode, string Title, string Detail)> PostEnrichErrorAsync(
        string surface,
        string fieldName)
    {
        using var requestContent = new StringContent(
            BuildFieldSurfacePayload(surface, fieldName),
            Encoding.UTF8,
            "application/json");
        using var response = await _fixture.Client.PostAsync("/api/enrich", requestContent);
        var body = await response.Content.ReadAsStringAsync();
        if (response.StatusCode != HttpStatusCode.BadRequest)
        {
            return (response.StatusCode, string.Empty, body);
        }

        using var doc = JsonDocument.Parse(body);
        var title = doc.RootElement.TryGetProperty("title", out var titleEl) ? titleEl.GetString() ?? string.Empty : string.Empty;
        var detail = doc.RootElement.TryGetProperty("detail", out var detailEl) ? detailEl.GetString() ?? string.Empty : string.Empty;
        return (response.StatusCode, title, detail);
    }

    private static string BuildFieldSurfacePayload(string surface, string fieldName)
        => surface switch
        {
            "outputFields" => JsonSerializer.Serialize(new
            {
                datasetKey = DatasetKey,
                sourceLayerId = WebAppFixture.TestLayerId,
                outputFields = new[] { fieldName },
            }),
            "attributes" => JsonSerializer.Serialize(new
            {
                datasetKey = DatasetKey,
                sourceLayerId = WebAppFixture.TestLayerId,
                attributes = new[] { fieldName },
            }),
            _ => JsonSerializer.Serialize(new
            {
                datasetKey = DatasetKey,
                sourceLayerId = WebAppFixture.TestLayerId,
                aggregates = new[] { new { statisticType = "count", onField = fieldName, outName = "cnt" } },
            }),
        };
}
