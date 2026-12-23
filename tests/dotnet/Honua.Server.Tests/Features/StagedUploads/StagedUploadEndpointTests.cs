// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Honua.Db.Postgres.Features.StagedUploads;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using static Honua.Server.Tests.Features.StagedUploads.UploadSessionClient;

namespace Honua.Server.Tests.Features.StagedUploads;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class StagedUploadEndpointTests(StagedUploadEndpointTests.SmallPartHost host)
    : IClassFixture<StagedUploadEndpointTests.SmallPartHost>
{
    private static readonly byte[] _content = "abcdefghij"u8.ToArray();

    public sealed class SmallPartHost : IAsyncLifetime
    {
        public const int MaxFileBytes = 64;
        private const string AdminPassword = "staged-upload-test-admin-key";

        public WebAppFixture Fixture { get; } = new WebAppFixture()
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            })
            .OverrideConfiguration(new Dictionary<string, string?>
            {
                ["StagedUploads:PartBytes"] = "4",
                ["StagedUploads:MaxFileBytes"] = MaxFileBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });

        public HttpClient CreateAdminClient() => CreateClient(AdminPassword);

        public HttpClient CreateClient(string apiKey)
            => Fixture.CreateClient(http => http.DefaultRequestHeaders.Add("X-API-Key", apiKey));

        public async Task<AdminApiKeySecretResponse> CreateApiKeyAsync(params string[] permissions)
        {
            using var admin = CreateAdminClient();
            using var response = await admin.PostAsJsonAsync(
                "/api/v1/admin/api-keys", new CreateAdminApiKeyRequest { Name = $"uploader-{Guid.NewGuid():N}", Permissions = permissions });
            await ShouldSucceedAsync(response);
            return (await response.Content.ReadFromJsonAsync<ApiResponse<AdminApiKeySecretResponse>>())!.Data!;
        }

        // Reads the store directly, for sessions whose owner can no longer ask.
        public async Task<IReadOnlyList<(int Number, string State)>> StoredPartsAsync(Guid sessionId)
        {
            await using var scope = Fixture.Services.CreateAsyncScope();
            await using var connection = await scope.ServiceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>().OpenConnectionAsync();
            var tables = scope.ServiceProvider.GetRequiredService<StagedUploadDatabase>();
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT p.part_number, s.state FROM {tables.Parts} p
                JOIN {tables.Sessions} s USING (session_id) WHERE session_id = '{sessionId}' ORDER BY 1
                """;
            await using var reader = await command.ExecuteReaderAsync();
            var parts = new List<(int, string)>();
            while (await reader.ReadAsync())
            {
                parts.Add((reader.GetInt32(0), reader.GetString(1)));
            }

            return parts;
        }

        public Task InitializeAsync() => Fixture.InitializeAsync();

        public Task DisposeAsync() => Fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions")]
    public async Task Create_NewThenRepeated_Returns201Then200WithTheSameSession()
    {
        using var client = NewClient();
        var request = UploadSessionClient.Describe(_content);
        var key = Guid.NewGuid().ToString("N");

        using var created = await client.CreateAsync(request, key);
        using var replayed = await client.CreateAsync(request, key);

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        replayed.StatusCode.Should().Be(HttpStatusCode.OK);
        var session = await UploadSessionClient.ReadSessionAsync(created);
        created.Headers.Location!.ToString().Should().EndWith($"{UploadSessionClient.Path}/{session.SessionId}");
        session.Should().BeEquivalentTo(new { State = "uploading", PartSizeBytes = 4, PartCount = 3, ContractVersion = 1 });
        (await UploadSessionClient.ReadSessionAsync(replayed)).SessionId.Should().Be(session.SessionId);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions")]
    public async Task Create_UnacceptableRequest_ReturnsTheStableCode()
    {
        using var client = NewClient();
        var valid = UploadSessionClient.Describe(_content);
        var key = Guid.NewGuid().ToString("N");
        await UploadSessionClient.ShouldSucceedAsync(await client.CreateAsync(valid, key));

        await ShouldFailAsync(await client.CreateAsync(valid, null), HttpStatusCode.BadRequest, "upload.invalid_request");
        await ShouldFailAsync(await client.CreateAsync(valid with { FileName = "../terrain.las" }, "a"), HttpStatusCode.BadRequest, "upload.invalid_request");
        await ShouldFailAsync(await client.CreateAsync(valid with { MediaType = "nonsense" }, "b"), HttpStatusCode.BadRequest, "upload.invalid_request");
        await ShouldFailAsync(await client.CreateAsync(valid with { Sha256 = "zz" }, "c"), HttpStatusCode.BadRequest, "upload.invalid_request");
        await ShouldFailAsync(await client.CreateAsync(valid with { SizeBytes = 0 }, "d"), HttpStatusCode.BadRequest, "upload.invalid_request");
        await ShouldFailAsync(
            await client.CreateAsync(valid with { SizeBytes = SmallPartHost.MaxFileBytes + 1 }, "e"),
            HttpStatusCode.RequestEntityTooLarge, "upload.too_large");
        await ShouldFailAsync(await client.CreateAsync(valid with { SizeBytes = 9 }, key), HttpStatusCode.Conflict, "upload.idempotency_conflict");
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/upload-sessions/{sessionId}/parts/{partNumber}")]
    public async Task PutPart_InvalidOrConflictingContent_ReturnsTheStableCode()
    {
        using var client = NewClient();
        var id = (await client.CreateSessionAsync(_content)).SessionId;
        await UploadSessionClient.ShouldSucceedAsync(await client.PutPartAsync(id, 1, "abcd"u8.ToArray()));
        await UploadSessionClient.ShouldSucceedAsync(await client.PutPartAsync(id, 1, "abcd"u8.ToArray()));

        await ShouldFailAsync(await client.PutPartAsync(id, 1, "abcx"u8.ToArray()), HttpStatusCode.Conflict, "upload.part_conflict");
        await ShouldFailAsync(await client.PutPartAsync(id, 2, "efg"u8.ToArray()), HttpStatusCode.UnprocessableEntity, "upload.size_mismatch");
        await ShouldFailAsync(await client.PutPartAsync(id, 4, "abcd"u8.ToArray()), HttpStatusCode.BadRequest, "upload.invalid_request");
        await ShouldFailAsync(
            await client.PutPartAsync(id, 2, new ByteArrayContent("efgh"u8.ToArray()), new byte[32]),
            HttpStatusCode.UnprocessableEntity, "upload.digest_mismatch");
        await ShouldFailAsync(
            await client.PutPartAsync(id, 2, new ByteArrayContent("efgh"u8.ToArray()), null), HttpStatusCode.BadRequest, "upload.invalid_request");
        (await client.GetSessionAsync(id)).AcknowledgedParts.Should().Equal(1);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    [Endpoint("GET /api/v1/admin/upload-sessions/{sessionId}")]
    public async Task Complete_AllParts_ReturnsTheSameReferenceEveryTime()
    {
        using var client = NewClient();
        var id = (await client.CreateSessionAsync(_content)).SessionId;
        await ShouldFailAsync(await client.CompleteAsync(id), HttpStatusCode.Conflict, "upload.incomplete");
        await PutPartsAsync(client, id, 3, 1, 2);

        var reference = await client.CompleteSessionAsync(id);

        (await client.CompleteSessionAsync(id)).Should().Be(reference);
        var session = await client.GetSessionAsync(id);
        session.State.Should().Be("completed");
        session.Artifact.Should().Be(reference);
        await ShouldFailAsync(await client.PutPartAsync(id, 1, "abcd"u8.ToArray()), HttpStatusCode.Conflict, "upload.invalid_state");
        await ShouldFailAsync(await client.AbortAsync(id), HttpStatusCode.Conflict, "upload.invalid_state");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task Complete_WrongDigestOrForbiddenContent_IsRejected()
    {
        using var client = NewClient();
        using var created = await client.CreateAsync(
            UploadSessionClient.Describe(_content) with { Sha256 = new string('0', 64) }, Guid.NewGuid().ToString("N"));
        var mismatched = (await UploadSessionClient.ReadSessionAsync(created)).SessionId;
        await PutPartsAsync(client, mismatched, 1, 2, 3);
        await ShouldFailAsync(await client.CompleteAsync(mismatched), HttpStatusCode.UnprocessableEntity, "upload.digest_mismatch");
        await ShouldFailAsync(await client.CompleteAsync(mismatched), HttpStatusCode.Conflict, "upload.invalid_state");

        var script = "<script>x</script>"u8.ToArray();
        using var scripted = await client.CreateAsync(
            UploadSessionClient.Describe(script) with { FileName = "notes.html", MediaType = "text/html" }, Guid.NewGuid().ToString("N"));
        var rejected = (await UploadSessionClient.ReadSessionAsync(scripted)).SessionId;
        foreach (var (part, index) in script.Chunk(4).Select((part, index) => (part, index)))
        {
            await UploadSessionClient.ShouldSucceedAsync(await client.PutPartAsync(rejected, index + 1, part));
        }

        await ShouldFailAsync(await client.CompleteAsync(rejected), HttpStatusCode.UnprocessableEntity, "upload.content_rejected");
    }

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/upload-sessions/{sessionId}")]
    public async Task Abort_Repeated_Returns204AndClosesTheSession()
    {
        using var client = NewClient();
        var id = (await client.CreateSessionAsync(_content)).SessionId;

        (await client.AbortAsync(id)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.AbortAsync(id)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await client.GetSessionAsync(id)).State.Should().Be("aborted");
        await ShouldFailAsync(await client.CompleteAsync(id), HttpStatusCode.Conflict, "upload.invalid_state");
        await ShouldFailAsync(await client.AbortAsync(Guid.NewGuid()), HttpStatusCode.NotFound, "upload.not_found");
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/upload-sessions/{sessionId}")]
    [Endpoint("DELETE /api/v1/admin/upload-sessions/{sessionId}")]
    public async Task EveryRoute_ForAnotherAdministrator_IsNotFound()
    {
        using var client = NewClient();
        var id = (await client.CreateSessionAsync(_content)).SessionId;
        using var other = new UploadSessionClient(host.CreateClient((await host.CreateApiKeyAsync("admin:*")).Key));

        await ShouldFailAsync(await other.GetAsync(id), HttpStatusCode.NotFound, "upload.not_found");
        await ShouldFailAsync(await other.PutPartAsync(id, 1, "abcd"u8.ToArray()), HttpStatusCode.NotFound, "upload.not_found");
        await ShouldFailAsync(await other.CompleteAsync(id), HttpStatusCode.NotFound, "upload.not_found");
        await ShouldFailAsync(await other.AbortAsync(id), HttpStatusCode.NotFound, "upload.not_found");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions")]
    public async Task Create_WithoutCredentials_IsUnauthorized()
    {
        using var client = new UploadSessionClient(host.Fixture.CreateClient());

        using var response = await client.CreateAsync(UploadSessionClient.Describe(_content), "key");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public void Complete_TakesNoBody_SoOnlyThePartRouteGetsTheUploadCeiling()
    {
        var streamed = host.Fixture.Services.GetServices<EndpointDataSource>()
            .SelectMany(source => source.Endpoints)
            .Where(endpoint => endpoint.Metadata.GetMetadata<StreamedUploadEndpointMetadata>() is not null)
            .Select(endpoint => endpoint.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName)
            .ToList();

        streamed.Should().Contain("PutUploadSessionPart").And.NotContain("CompleteUploadSession");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions")]
    [Endpoint("PUT /api/v1/admin/upload-sessions/{sessionId}/parts/{partNumber}")]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    [Endpoint("GET /api/v1/admin/upload-sessions/{sessionId}")]
    [Endpoint("DELETE /api/v1/admin/upload-sessions/{sessionId}")]
    public async Task DocumentedRoutes_CompleteOneSessionAndAbortAnother()
    {
        using var http = host.CreateAdminClient();
        using var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/admin/upload-sessions")
        {
            Content = JsonContent.Create(UploadSessionClient.Describe(_content), StagedUploadJsonContext.Default.CreateUploadSessionRequest),
        };
        create.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        var completed = (await UploadSessionClient.ReadSessionAsync(await http.SendAsync(create))).SessionId;
        using var client = NewClient();
        var aborted = (await client.CreateSessionAsync(_content)).SessionId;

        foreach (var (part, index) in _content.Chunk(4).Select((part, index) => (part, index)))
        {
            using var body = new ByteArrayContent(part);
            body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            body.Headers.TryAddWithoutValidation("Content-Digest", $"sha-256=:{Convert.ToBase64String(SHA256.HashData(part))}:");
            await UploadSessionClient.ShouldSucceedAsync(await http.PutAsync($"/api/v1/admin/upload-sessions/{completed}/parts/{index + 1}", body));
        }

        await UploadSessionClient.ShouldSucceedAsync(await http.PostAsync($"/api/v1/admin/upload-sessions/{completed}/complete", null));
        (await http.DeleteAsync($"/api/v1/admin/upload-sessions/{aborted}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await UploadSessionClient.ReadSessionAsync(await http.GetAsync($"/api/v1/admin/upload-sessions/{completed}"))).State.Should().Be("completed");
        (await UploadSessionClient.ReadSessionAsync(await http.GetAsync($"/api/v1/admin/upload-sessions/{aborted}"))).State.Should().Be("aborted");
    }

    private UploadSessionClient NewClient() => new(host.CreateAdminClient());

    private static async Task PutPartsAsync(UploadSessionClient client, Guid id, params int[] numbers)
    {
        foreach (var number in numbers)
        {
            await UploadSessionClient.ShouldSucceedAsync(await client.PutPartAsync(id, number, _content.Chunk(4).ElementAt(number - 1)));
        }
    }
}
