// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerDeleteMaskedFieldTests : IAsyncLifetime
{
    private const string MaskedFlag = "secret_flag";
    private const string UndeclaredFlag = "no_such_flag";

    private readonly WebAppFixture _fixture = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Pro)
        .ReplaceService<IFieldMaskSource>(new FixedFieldMaskSource(MaskedFlag));

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Create", "Update", "Delete"]);
        _fixture.UpdateV2ResourceSchemaField(WebAppFixture.TestLayerId, new MetadataV2Field
        {
            Name = MaskedFlag,
            Type = MetadataV2FieldType.Boolean,
            Nullable = true
        });
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData("{0}")]
    [InlineData("name = 'a' AND {0}")]
    [InlineData("{0} = TRUE")]
    [Operation(Operations.Delete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    public async Task DeleteFeatures_WhereNamesAMaskedField_ReadsAsAnUndeclaredField(string where)
    {
        var masked = await RefusalAsync(where.Replace("{0}", MaskedFlag, StringComparison.Ordinal));
        var undeclared = await RefusalAsync(where.Replace("{0}", UndeclaredFlag, StringComparison.Ordinal));

        masked.Should().StartWith("400 ");
        masked.Replace(MaskedFlag, UndeclaredFlag, StringComparison.Ordinal).Should().Be(undeclared);
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/deleteFeatures")]
    public async Task DeleteFeatures_WhereAndObjectIdsWhileAnotherFieldIsMasked_DeletesOnlyTheMatchingRow()
    {
        var matching = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "masked-delete-match");
        var other = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "masked-delete-other");

        var body = await DeleteAsync("name = 'masked-delete-match'", $"{matching},{other}");

        (await CountAsync("masked-delete-match")).Should().Be(0, body);
        (await CountAsync("masked-delete-other")).Should().Be(1, body);
    }

    // Later details carry the request's own correlation id and time.
    private async Task<string> RefusalAsync(string where)
    {
        using var body = JsonDocument.Parse(await DeleteAsync(where));
        var error = body.RootElement.GetProperty("error");
        return $"{error.GetProperty("code")} {error.GetProperty("message")} {error.GetProperty("details")[0]}";
    }

    private Task<long> CountAsync(string name) => _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, name);

    private async Task<string> DeleteAsync(string where, string objectIds = "")
    {
        using var content = new FormUrlEncodedContent(
            new Dictionary<string, string> { ["where"] = where, ["objectIds"] = objectIds, ["f"] = "json" });
        using var response = await _fixture.Client.PostAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/deleteFeatures", content);
        return await response.Content.ReadAsStringAsync();
    }
}
