// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Server.Features.Admin.Models;

namespace Honua.Server.Tests.Features.StagedUploads;

// Speaks the upload-session HTTP contract the way an external client does.
internal sealed class UploadSessionClient(HttpClient http) : IDisposable
{
    public const string Path = "/api/v1/admin/upload-sessions";

    public static CreateUploadSessionRequest Describe(byte[] content) => new()
    {
        FileName = "terrain.las",
        MediaType = "application/octet-stream",
        SizeBytes = content.Length,
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(content)),
    };

    public async Task<HttpResponseMessage> CreateAsync(CreateUploadSessionRequest request, string? idempotencyKey)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, Path)
        {
            Content = JsonContent.Create(request, StagedUploadJsonContext.Default.CreateUploadSessionRequest),
        };
        if (idempotencyKey is not null)
        {
            message.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        return await http.SendAsync(message);
    }

    public async Task<UploadSessionResponse> CreateSessionAsync(byte[] content)
    {
        using var response = await CreateAsync(Describe(content), Guid.NewGuid().ToString("N"));
        return await ReadSessionAsync(response);
    }

    public Task<HttpResponseMessage> GetAsync(Guid sessionId) => http.GetAsync($"{Path}/{sessionId}");

    public async Task<UploadSessionResponse> GetSessionAsync(Guid sessionId)
    {
        using var response = await GetAsync(sessionId);
        return await ReadSessionAsync(response);
    }

    public Task<HttpResponseMessage> PutPartAsync(Guid sessionId, int number, byte[] part)
        => PutPartAsync(sessionId, number, new ByteArrayContent(part), SHA256.HashData(part));

    public Task<HttpResponseMessage> PutPartAsync(Guid sessionId, int number, HttpContent content, byte[]? sha256)
    {
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (sha256 is not null)
        {
            content.Headers.TryAddWithoutValidation("Content-Digest", $"sha-256=:{Convert.ToBase64String(sha256)}:");
        }

        return PutPartAsync(sessionId, number, content);
    }

    public async Task<HttpResponseMessage> PutPartAsync(Guid sessionId, int number, HttpContent content)
    {
        using var message = new HttpRequestMessage(HttpMethod.Put, $"{Path}/{sessionId}/parts/{number}") { Content = content };
        return await http.SendAsync(message);
    }

    public Task<HttpResponseMessage> CompleteAsync(Guid sessionId) => http.PostAsync($"{Path}/{sessionId}/complete", null);

    public async Task<StagedArtifactReference> CompleteSessionAsync(Guid sessionId)
    {
        using var response = await CompleteAsync(sessionId);
        await ShouldSucceedAsync(response);
        return (await response.Content.ReadFromJsonAsync(StagedUploadJsonContext.Default.StagedArtifactReference))!;
    }

    public Task<HttpResponseMessage> AbortAsync(Guid sessionId) => http.DeleteAsync($"{Path}/{sessionId}");

    public static async Task ShouldSucceedAsync(HttpResponseMessage response)
        => response.IsSuccessStatusCode.Should().BeTrue("{0}: {1}", response.StatusCode, await response.Content.ReadAsStringAsync());

    public static async Task<UploadSessionResponse> ReadSessionAsync(HttpResponseMessage response)
    {
        await ShouldSucceedAsync(response);
        return (await response.Content.ReadFromJsonAsync(StagedUploadJsonContext.Default.UploadSessionResponse))!;
    }

    public static async Task ShouldFailAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(status, body);
            response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
            using var problem = JsonDocument.Parse(body);
            problem.RootElement.GetProperty("code").GetString().Should().Be(code);
        }
    }

    public void Dispose() => http.Dispose();
}
