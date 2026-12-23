// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Queries.Filters;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerLayerFilterEditTests : IAsyncLifetime
{
    private const string StoredName = "layer-filter-stored";
    private const string ChangedName = "layer-filter-changed";
    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);
    private long _objectId;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Create", "Update", "Delete"]);
        _objectId = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, StoredName);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/append")]
    public async Task Append_UpsertOfARowOnlyASiblingLayerHides_UpdatesIt()
    {
        _fixture.HideRowsThroughASiblingLayer();

        var body = await UpsertStoredNameAsync();

        ErrorCode(body).Should().BeNull(body);
        (await CountAsync(StoredName)).Should().Be(1, body);
    }

    [IntegrationTest]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/append")]
    public async Task Append_UpsertOfARowTheLayerHides_IsRefusedAndAddsNothing()
    {
        _fixture.HideRowsThroughTheTestLayer();

        var body = await UpsertStoredNameAsync();

        ErrorCode(body).Should().Be(400, body);
        (await CountAsync(StoredName)).Should().Be(1, body);
    }

    [IntegrationTest]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/append")]
    public async Task Append_UpsertOfARowNoLayerServes_AddsItWithoutDisclosingTheStoredRow()
    {
        _fixture.HideRowsThroughTheResource();

        var body = await UpsertStoredNameAsync();

        ErrorCode(body).Should().BeNull(body);
        (await CountAsync(StoredName)).Should().Be(2, body);
    }

    [IntegrationTest]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/append")]
    public async Task Append_UpsertOfARowWithheldByRowSecurity_AddsWithoutDisclosingTheStoredRow()
    {
        var rowSecurity = new FixedRowLevelSecurityFilterSource(new SqlFragment("attributes->>'description' = 'alice'", []));
        var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IRowLevelSecurityFilterSource>(rowSecurity);
        await fixture.InitializeAsync();
        try
        {
            fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Create", "Update", "Delete"]);
            var objectId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, StoredName);
            await SetStoredDescriptionAsync(fixture, objectId, "bob");
            fixture.HideRowsThroughASiblingLayer();

            var body = await PostUpsertWithDescriptionAsync(fixture, "alice");

            ErrorCode(body).Should().BeNull(body);
            (await fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, StoredName)).Should().Be(2, body);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task SetStoredDescriptionAsync(WebAppFixture fixture, long objectId, string description)
    {
        await using var connection = await fixture.Postgres.GetConnectionAsync(fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE features SET attributes = attributes || jsonb_build_object('description', @description) WHERE objectid = @objectId";
        command.Parameters.AddWithValue("description", description);
        command.Parameters.AddWithValue("objectId", objectId);
        (await command.ExecuteNonQueryAsync()).Should().Be(1);
    }

    private static async Task<string> PostUpsertWithDescriptionAsync(WebAppFixture fixture, string description)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["edits"] = JsonSerializer.Serialize(new[]
            {
                new
                {
                    attributes = new Dictionary<string, object?> { ["name"] = StoredName, ["description"] = description },
                    geometry = new { x = -157.8, y = 21.3 },
                },
            }),
            ["upsert"] = "true",
            ["upsertMatchingField"] = "name",
            ["f"] = "json",
        });
        using var response = await fixture.Client.PostAsync(
            string.Create(CultureInfo.InvariantCulture, $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/append"),
            form);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }

    private sealed class FixedRowLevelSecurityFilterSource(SqlFragment filter) : IRowLevelSecurityFilterSource
    {
        public Task<SqlFragment?> ResolveAsync(
            Honua.Core.Features.Metadata.Domain.V2.MetadataV2Object resource,
            CancellationToken cancellationToken = default)
            => Task.FromResult<SqlFragment?>(filter);
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    public async Task DeleteFeatures_WhereMatchesARowOnlyASiblingLayerHides_DeletesIt()
    {
        _fixture.HideRowsThroughASiblingLayer();

        var body = await DeleteStoredByWhereAsync();

        (await CountAsync(StoredName)).Should().Be(0, body);
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    public async Task DeleteFeatures_WhereMatchesARowTheLayerHides_LeavesIt()
    {
        _fixture.HideRowsThroughTheTestLayer();

        var body = await DeleteStoredByWhereAsync();

        (await CountAsync(StoredName)).Should().Be(1, body);
    }

    [IntegrationTest]
    [Operation(Operations.Calculate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/calculate")]
    public async Task Calculate_ARowOnlyASiblingLayerHides_ChangesIt()
    {
        _fixture.HideRowsThroughASiblingLayer();

        var body = await CalculateAsync();

        (await CountAsync(ChangedName)).Should().Be(1, body);
    }

    [IntegrationTest]
    [Operation(Operations.Calculate)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/calculate")]
    public async Task Calculate_ARowTheLayerHides_LeavesIt()
    {
        _fixture.HideRowsThroughTheTestLayer();

        var body = await CalculateAsync();

        (await CountAsync(ChangedName)).Should().Be(0, body);
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_UpdateOfARowOnlyASiblingLayerHides_ChangesIt()
    {
        _fixture.HideRowsThroughASiblingLayer();

        var body = await UpdateStoredAsync();

        (await CountAsync(ChangedName)).Should().Be(1, body);
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_UpdateOfARowTheLayerHides_LeavesIt()
    {
        _fixture.HideRowsThroughTheTestLayer();

        var body = await UpdateStoredAsync();

        (await CountAsync(ChangedName)).Should().Be(0, body);
    }

    private Task<string> UpsertStoredNameAsync() => PostAsync("append", new()
    {
        ["edits"] = JsonSerializer.Serialize(new[]
        {
            new { attributes = new Dictionary<string, object?> { ["name"] = StoredName }, geometry = new { x = -157.8, y = 21.3 } },
        }),
        ["upsert"] = "true",
        ["upsertMatchingField"] = "name",
    });

    private Task<string> DeleteStoredByWhereAsync() => PostAsync("deleteFeatures", new() { ["where"] = $"name = '{StoredName}'" });

    private Task<string> CalculateAsync() => PostAsync("calculate", new()
    {
        ["where"] = $"name = '{StoredName}'",
        ["calcExpression"] = JsonSerializer.Serialize(new[] { new { field = "name", value = ChangedName } }),
    });

    private Task<string> UpdateStoredAsync() => PostAsync("applyEdits", new()
    {
        ["updates"] = JsonSerializer.Serialize(new[]
        {
            new { attributes = new Dictionary<string, object?> { ["objectid"] = _objectId, ["name"] = ChangedName } },
        }),
    });

    private async Task<string> PostAsync(string operation, Dictionary<string, string> values)
    {
        values["f"] = "json";
        using var form = new FormUrlEncodedContent(values);
        using var response = await _fixture.Client.PostAsync(
            string.Create(CultureInfo.InvariantCulture, $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/{operation}"), form);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }

    private static int? ErrorCode(string body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.TryGetProperty("error", out var error) ? error.GetProperty("code").GetInt32() : null;
    }

    private Task<long> CountAsync(string name) => _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, name);
}
