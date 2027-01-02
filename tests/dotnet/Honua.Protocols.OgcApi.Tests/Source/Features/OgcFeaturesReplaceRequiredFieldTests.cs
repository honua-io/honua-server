// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

// The fixture's field mask withholds "notes" from the caller.
[Collection("Database")]
[Protocol(TestProtocols.OgcApiFeatures)]
public sealed class OgcFeaturesReplaceRequiredFieldTests(OgcFeaturesWithheldFieldSchemaTestsFixture fixture)
    : IClassFixture<OgcFeaturesWithheldFieldSchemaTestsFixture>, IAsyncLifetime
{
    private const int LayerId = 0;
    private const string MaskedField = OgcFeaturesWithheldFieldSchemaTestsFixture.MaskedField;
    private const string ItemsPath = "/ogc/features/collections/0/items";

    public Task InitializeAsync()
    {
        DeclareField(TextField("name") with { Nullable = false });
        DeclareField(TextField(MaskedField) with { Nullable = false });
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await fixture.App.UpdateV2ResourceAttributeRulesAsync(LayerId, []);
        DeclareField(TextField("name"));
        DeclareField(TextField(MaskedField));
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task ReplaceFeature_OmittingAMaskedRequiredField_SucceedsAndKeepsTheStoredValue()
    {
        using var response = await PutAsync(11, """{"name":"renamed"}""");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().NotContain(MaskedField).And.NotContain("withheld-");
        (await ReadStoredAsync(11)).Should().Be(("renamed", "withheld-11"));
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task ReplaceFeature_OmittingVisibleAndMaskedRequiredFields_NamesOnlyTheVisibleField()
    {
        using var response = await PutAsync(12, "{}");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("Required attribute(s) missing for replace operation: name").And.NotContain(MaskedField);
        (await ReadStoredAsync(12)).Should().Be(("n-12", "withheld-12"));
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task ReplaceFeature_OmittingARequiredFieldCalculatedOnUpdate_StoresTheCalculatedValue()
    {
        await fixture.App.UpdateV2ResourceAttributeRulesAsync(LayerId,
        [
            new MetadataV2AttributeRule
            {
                Name = "calc-name",
                Type = MetadataV2AttributeRuleType.Calculation,
                FieldName = "name",
                ScriptExpression = "'calculated'",
                TriggeringEvents = ["update"]
            }
        ]);

        using var response = await PutAsync(13, "{}");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await ReadStoredAsync(13)).Should().Be(("calculated", "withheld-13"));
    }

    [IntegrationTest]
    [Operation(Operations.BulkUpdate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public async Task Batch_UpdatesOmittingAMaskedRequiredField_SucceedAndKeepTheStoredValues()
    {
        using var response = await PostUpdatesAsync((21, """{"name":"renamed-21"}"""), (22, """{"name":"renamed-22"}"""));

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().NotContain(MaskedField).And.NotContain("withheld-");
        (await ReadStoredAsync(21)).Should().Be(("renamed-21", "withheld-21"));
        (await ReadStoredAsync(22)).Should().Be(("renamed-22", "withheld-22"));
    }

    [IntegrationTest]
    [Operation(Operations.BulkUpdate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public async Task Batch_UpdateOmittingVisibleAndMaskedRequiredFields_NamesOnlyTheVisibleField()
    {
        using var response = await PostUpdatesAsync((23, "{}"));

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity, body);
        body.Should().Contain("Required attribute(s) missing for replace operation: name").And.NotContain(MaskedField);
        (await ReadStoredAsync(23)).Should().Be(("n-23", "withheld-23"));
    }

    [IntegrationTest]
    [Operation(Operations.BulkUpdate)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/items/batch")]
    public async Task Batch_RefusedOnItsLastUpdate_ResolvesTheCallerSchemaOnce()
    {
        var before = fixture.OriginMaskResolutions;
        using var single = await PostUpdatesAsync((24, "{}"));
        var resolutionsForOne = fixture.OriginMaskResolutions - before;

        using var several = await PostUpdatesAsync((25, """{"name":"a"}"""), (26, """{"name":"b"}"""), (27, "{}"));

        single.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        several.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        resolutionsForOne.Should().BePositive();
        (fixture.OriginMaskResolutions - before - resolutionsForOne).Should().Be(resolutionsForOne);
    }

    private void DeclareField(MetadataV2Field field) => fixture.App.UpdateV2ResourceSchemaField(LayerId, field);

    private static MetadataV2Field TextField(string name)
        => new() { Name = name, Type = MetadataV2FieldType.String, Nullable = true };

    private async Task<HttpResponseMessage> PutAsync(long objectId, string properties)
    {
        using var content = new StringContent(ReplacementBody(properties), Encoding.UTF8, MediaTypes.GeoJson);
        return await fixture.App.Client.PutAsync($"{ItemsPath}/{objectId}", content);
    }

    private async Task<HttpResponseMessage> PostUpdatesAsync(params (long ObjectId, string Properties)[] updates)
    {
        var operations = updates.Select(update =>
            $$"""{"id":"op-{{update.ObjectId}}","type":"UPDATE","featureId":"{{update.ObjectId}}","feature":{{ReplacementBody(update.Properties)}}}""");
        using var content = new StringContent(
            $$"""{"operations":[{{string.Join(',', operations)}}]}""", Encoding.UTF8, MediaTypes.Json);
        return await fixture.App.Client.PostAsync($"{ItemsPath}/batch", content);
    }

    private static string ReplacementBody(string properties)
        => $$"""{"type":"Feature","geometry":{"type":"Point","coordinates":[-122.4,37.7]},"properties":{{properties}}}""";

    private async Task<(string? Name, string? Notes)> ReadStoredAsync(long objectId)
    {
        await using var connection = await fixture.App.Postgres.GetConnectionAsync(fixture.App.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT attributes->>'name', attributes->>'notes' FROM features WHERE objectid = @id";
        command.Parameters.AddWithValue("id", objectId);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();
        return (reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }
}
