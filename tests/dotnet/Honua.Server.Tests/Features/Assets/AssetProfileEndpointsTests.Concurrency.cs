// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.Core.Features.Assets;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Assets;

public sealed partial class AssetProfileEndpointsTests
{
    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/assets/profiles")]
    public async Task CreateProfile_ConcurrentReplay_CreatesOneProfileAndReceipt()
    {
        var request = ProfileRequest(Guid.NewGuid());
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            _fixture.Client.PostAsJsonAsync("/api/v1/assets/profiles", request, AssetsJsonContext.Default.AssetProfileWriteRequest)));

        responses.Should().OnlyContain(response => response.StatusCode == HttpStatusCode.Created);
        var bodies = await Task.WhenAll(responses.Select(AssetTestData.ReadJsonAsync));
        bodies.Select(body => body["profile"]!["profileId"]!.GetValue<string>()).Distinct().Should().ContainSingle();
        bodies.Count(body => body["outcome"]!.GetValue<string>() == AssetCommandOutcome.Accepted).Should().Be(1);
        (await AssetTestData.CountAsync(_fixture, "asset_profiles")).Should().Be(1);
        (await AssetTestData.CountAsync(_fixture, "asset_command_receipts")).Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("PUT /api/v1/assets/profiles/{profileId}")]
    public async Task UpdateProfile_ConcurrentExpectedVersion_OneEditWins()
    {
        var profileId = await CreateProfileAsync();
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(index =>
            _fixture.Client.PutAsJsonAsync($"{ProfilesPath}/{profileId}", new AssetProfileWriteRequest
            {
                CommandId = Guid.NewGuid(),
                ExpectedVersion = 1,
                Name = $"Edit {index}",
            }, AssetsJsonContext.Default.AssetProfileWriteRequest)));

        responses.Count(response => response.StatusCode == HttpStatusCode.OK).Should().Be(1);
        responses.Count(response => response.StatusCode == HttpStatusCode.Conflict).Should().Be(7);
        var stored = await _fixture.Client.GetFromJsonAsync($"{ProfilesPath}/{profileId}", AssetsJsonContext.Default.AssetProfile);
        stored!.Version.Should().Be(2);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("GET /api/v1/assets/profiles")]
    [Endpoint("GET /api/v1/assets/profiles/{profileId}")]
    public async Task ProfileReads_RestrictedLayer_HideProfilesFromReadOnlyKeysWhileAdministratorPasses()
    {
        await using var authFixture = new WebAppFixture().WithTestAuthorization();
        await authFixture.InitializeAsync();
        ConfigureAssetFields(authFixture);
        await AssetTestData.ResetAsync(authFixture);

        using var administrator = authFixture.CreateAdminClient();
        var created = await administrator.PostAsJsonAsync(ProfilesPath, ProfileRequest(Guid.NewGuid()), AssetsJsonContext.Default.AssetProfileWriteRequest);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var profileId = Guid.Parse((await AssetTestData.ReadJsonAsync(created))["profile"]!["profileId"]!.GetValue<string>());

        authFixture.UpdateV2ResourceMetadata(WebAppFixture.TestLayerId, accessPolicy: new AccessPolicy
        {
            AllowedWriteRoles = ["asset-specialist"],
        });
        using var readOnly = await CreateReadOnlyAdminClientAsync(authFixture);

        var hidden = await readOnly.GetAsync($"{ProfilesPath}/{profileId}");
        var hiddenList = await readOnly.GetFromJsonAsync($"{ProfilesPath}?serviceId={WebAppFixture.TestServiceId}", AssetsJsonContext.Default.AssetProfileListResult);
        var administratorRead = await administrator.GetAsync($"{ProfilesPath}/{profileId}");

        hidden.StatusCode.Should().Be(HttpStatusCode.NotFound);
        hiddenList!.Items.Should().BeEmpty();
        administratorRead.StatusCode.Should().Be(HttpStatusCode.OK, "a full administrator passes every layer role list");
    }

    private static void ConfigureAssetFields(WebAppFixture fixture)
    {
        fixture.UpdateV2ResourceSchemaField(WebAppFixture.TestLayerId, new MetadataV2Field { Name = "sign_id", Type = MetadataV2FieldType.String });
        fixture.UpdateV2ResourceSchemaField(WebAppFixture.TestLayerId, new MetadataV2Field { Name = "condition_score", Type = MetadataV2FieldType.Integer, Nullable = true });
        fixture.UpdateV2ResourceSchemaField(WebAppFixture.TestLayerId, new MetadataV2Field { Name = "inspected_on", Type = MetadataV2FieldType.DateTime, Nullable = true });
    }

    private static async Task<HttpClient> CreateReadOnlyAdminClientAsync(WebAppFixture fixture)
    {
        var key = await fixture.Services.GetRequiredService<IAdminApiKeyStore>().CreateAsync(
            $"asset-reader-{Guid.NewGuid():N}", ["admin:read"], DateTimeOffset.UtcNow.AddMinutes(30), "asset-profile-test", CancellationToken.None);
        return fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", key.Key));
    }
}
