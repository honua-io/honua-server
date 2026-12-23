// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using static Honua.Server.Tests.Features.StagedUploads.UploadSessionClient;

namespace Honua.Server.Tests.Features.StagedUploads;

// What happens to an upload when its caller changes, and what the audit log keeps of it.
[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class StagedUploadAccessTests(StagedUploadEndpointTests.SmallPartHost host)
    : IClassFixture<StagedUploadEndpointTests.SmallPartHost>
{
    private static readonly byte[] _content = "abcdefgh"u8.ToArray();

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/upload-sessions/{sessionId}/parts/{partNumber}")]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task EveryRoute_AfterTheCallersKeyIsRevoked_IsUnauthorizedAndStoresNothing()
    {
        var key = await host.CreateApiKeyAsync("admin:*");
        using var uploader = new UploadSessionClient(host.CreateClient(key.Key));
        var id = await BeginWithFirstPartAsync(uploader);
        using var admin = host.CreateAdminClient();
        await ShouldSucceedAsync(await admin.PostAsync($"/api/v1/admin/api-keys/{key.ApiKey.Id}/revoke", null));

        await ShouldRefuseEveryRouteAsync(uploader, id, HttpStatusCode.Unauthorized);

        await ShouldHoldOnlyTheFirstPartAsync(id);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/upload-sessions/{sessionId}/parts/{partNumber}")]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task EveryRoute_AfterTheCallersKeyIsRestricted_IsRefusedUntilTheRestrictionIsLifted()
    {
        var key = await host.CreateApiKeyAsync("admin:*");
        using var uploader = new UploadSessionClient(host.CreateClient(key.Key));
        var id = await BeginWithFirstPartAsync(uploader);
        await RestrictAsync(key, ["https://elsewhere.example"]);

        await ShouldRefuseEveryRouteAsync(uploader, id, HttpStatusCode.Unauthorized);
        await ShouldHoldOnlyTheFirstPartAsync(id);

        await RestrictAsync(key, []);
        await ShouldSucceedAsync(await uploader.PutPartAsync(id, 2, _content[4..]));
        (await uploader.CompleteSessionAsync(id)).SizeBytes.Should().Be(_content.Length);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions")]
    [Endpoint("GET /api/v1/admin/upload-sessions/{sessionId}")]
    [Endpoint("PUT /api/v1/admin/upload-sessions/{sessionId}/parts/{partNumber}")]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    [Endpoint("DELETE /api/v1/admin/upload-sessions/{sessionId}")]
    public async Task EveryRoute_ForAReadOnlyKey_NeitherWritesNorShowsAnotherCallersUpload()
    {
        using var owner = new UploadSessionClient(host.CreateAdminClient());
        var id = await BeginWithFirstPartAsync(owner);
        using var reader = new UploadSessionClient(host.CreateClient((await host.CreateApiKeyAsync("admin:read")).Key));

        (await reader.CreateAsync(Describe(_content), "read-only")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await reader.PutPartAsync(id, 2, _content[4..])).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await reader.CompleteAsync(id)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await reader.AbortAsync(id)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await ShouldFailAsync(await reader.GetAsync(id), HttpStatusCode.NotFound, "upload.not_found");
        await ShouldHoldOnlyTheFirstPartAsync(id);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/upload-sessions/{sessionId}/parts/{partNumber}")]
    public async Task PutPart_WithAnotherContentType_IsUnsupportedAndNotStored()
    {
        using var client = new UploadSessionClient(host.CreateAdminClient());
        var id = (await client.CreateSessionAsync(_content)).SessionId;

        using var response = await client.PutPartAsync(id, 1, new ByteArrayContent(_content[..4]) { Headers = { ContentType = new("image/tiff") } });

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        (await client.GetSessionAsync(id)).AcknowledgedParts.Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task Complete_BinaryContentUnderATextName_IsRejectedAndClosesTheSession()
    {
        using var client = new UploadSessionClient(host.CreateAdminClient());
        byte[] binary = [0, 1, 2, 0, 255, 254, 0, 3];
        using var created = await client.CreateAsync(
            Describe(binary) with { FileName = "places.geojson", MediaType = "application/geo+json" }, Guid.NewGuid().ToString("N"));
        var id = (await ReadSessionAsync(created)).SessionId;
        await ShouldSucceedAsync(await client.PutPartAsync(id, 1, binary[..4]));
        await ShouldSucceedAsync(await client.PutPartAsync(id, 2, binary[4..]));

        await ShouldFailAsync(await client.CompleteAsync(id), HttpStatusCode.UnprocessableEntity, "upload.content_rejected");

        (await client.GetSessionAsync(id)).State.Should().Be("aborted");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions")]
    [Endpoint("PUT /api/v1/admin/upload-sessions/{sessionId}/parts/{partNumber}")]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    [Endpoint("DELETE /api/v1/admin/upload-sessions/{sessionId}")]
    public async Task AuditLog_JoinsEveryChangeOfAnUploadToItsCallerAndSession()
    {
        var key = await host.CreateApiKeyAsync("admin:*");
        using var uploader = new UploadSessionClient(host.CreateClient(key.Key));
        var id = await BeginWithFirstPartAsync(uploader);
        await ShouldFailAsync(await uploader.PutPartAsync(id, 1, "abcx"u8.ToArray()), HttpStatusCode.Conflict, "upload.part_conflict");
        await ShouldSucceedAsync(await uploader.PutPartAsync(id, 2, _content[4..]));
        var reference = await uploader.CompleteSessionAsync(id);
        var abandoned = await BeginWithFirstPartAsync(uploader);
        await ShouldSucceedAsync(await uploader.AbortAsync(abandoned));

        var events = (await ReadAuditAsync(id)).OrderBy(item => item.AuditId).ToList();

        events.Select(item => (item.Action, item.ResourceId, item.Outcome)).Should().Equal(
            ("admin.post", UploadSessionClient.Path, AuditOutcome.Success),
            ("admin.put", $"{UploadSessionClient.Path}/{id}/parts/1", AuditOutcome.Success),
            ("admin.put", $"{UploadSessionClient.Path}/{id}/parts/1", AuditOutcome.Failure),
            ("admin.put", $"{UploadSessionClient.Path}/{id}/parts/2", AuditOutcome.Success),
            ("admin.post", $"{UploadSessionClient.Path}/{id}/complete", AuditOutcome.Success));
        (await ReadAuditAsync(abandoned)).Should().Contain(
            item => item.Action == "admin.delete" && item.ResourceId == $"{UploadSessionClient.Path}/{abandoned}" && item.Outcome == AuditOutcome.Success);
        events.Should().OnlyContain(item => item.Actor.Contains(key.ApiKey.Id.ToString()));
        string.Concat(events.Select(item => item.Details)).Should().NotContain(key.Key).And.NotContain(reference.Submitter);
    }

    private async Task<IReadOnlyList<AuditEventRecord>> ReadAuditAsync(Guid sessionId)
    {
        await using var scope = host.Fixture.Services.CreateAsyncScope();
        var page = await scope.ServiceProvider.GetRequiredService<IAuditLogReader>().ListAsync(
            new AuditLogFilter { EventTypes = [AuditEventType.AdminAction], PageSize = 200 });
        return [.. page.Items.Where(item => $"{item.ResourceId} {item.Details}".Contains(sessionId.ToString()))];
    }

    private static async Task<Guid> BeginWithFirstPartAsync(UploadSessionClient client)
    {
        var id = (await client.CreateSessionAsync(_content)).SessionId;
        await ShouldSucceedAsync(await client.PutPartAsync(id, 1, _content[..4]));
        return id;
    }

    private static async Task ShouldRefuseEveryRouteAsync(UploadSessionClient client, Guid id, HttpStatusCode status)
    {
        (await client.CreateAsync(Describe(_content), "refused")).StatusCode.Should().Be(status);
        (await client.GetAsync(id)).StatusCode.Should().Be(status);
        (await client.PutPartAsync(id, 2, _content[4..])).StatusCode.Should().Be(status);
        (await client.CompleteAsync(id)).StatusCode.Should().Be(status);
        (await client.AbortAsync(id)).StatusCode.Should().Be(status);
    }

    private async Task ShouldHoldOnlyTheFirstPartAsync(Guid id)
    {
        (await host.StoredPartsAsync(id)).Should().Equal((1, "uploading"));
    }

    private async Task RestrictAsync(AdminApiKeySecretResponse key, IReadOnlyList<string> referrers)
    {
        using var admin = host.CreateAdminClient();
        await ShouldSucceedAsync(await admin.PatchAsJsonAsync(
            $"/api/v1/admin/api-keys/{key.ApiKey.Id}/restrictions",
            new UpdateAdminApiKeyRestrictionsRequest { AllowedReferrers = referrers }));
    }
}
