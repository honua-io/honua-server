// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using static Honua.Server.Tests.Features.StagedUploads.UploadSessionClient;

namespace Honua.Server.Tests.Features.StagedUploads;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class StagedUploadLimitEndpointTests : IAsyncLifetime
{
    private const int MaxOpenSessions = 3;
    private static readonly byte[] _content = "abcdefgh"u8.ToArray();
    private readonly WebAppFixture _first = NewHost().UsePrivateDatabase();
    private WebAppFixture _second = null!;

    public async Task InitializeAsync()
    {
        await _first.InitializeAsync();
        _second = NewHost().UseDatabaseOf(_first.Postgres).ShareSchemaWith(_first);
        await _second.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await _second.DisposeAsync();
        await _first.DisposeAsync();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions")]
    public async Task Create_RacingOnTwoServersForTheLastSlot_AdmitsOneAndAsksTheOthersToWait()
    {
        using var first = new UploadSessionClient(_first.CreateAdminClient());
        using var second = new UploadSessionClient(_second.CreateAdminClient());
        await first.CreateSessionAsync(_content);
        await second.CreateSessionAsync(_content);

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(
            racer => (racer % 2 == 0 ? first : second).CreateAsync(Describe(_content), $"racer-{racer}")));

        responses.Count(response => response.StatusCode == HttpStatusCode.Created).Should().Be(1);
        foreach (var refused in responses.Where(response => response.StatusCode != HttpStatusCode.Created))
        {
            refused.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromMinutes(1));
            await ShouldFailAsync(refused, HttpStatusCode.TooManyRequests, "upload.session_limit");
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions")]
    public async Task Create_BeyondTheStagedBytes_IsRefusedOnEveryServerAndNotRetried()
    {
        using var first = new UploadSessionClient(_first.CreateAdminClient());
        using var second = new UploadSessionClient(_second.CreateAdminClient());
        await first.CreateSessionAsync(new byte[20]);

        using var response = await second.CreateAsync(Describe(new byte[13]), "too-many-bytes");

        response.Headers.RetryAfter.Should().BeNull();
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        problem.RootElement.GetProperty("retryable").GetBoolean().Should().BeFalse();
        await ShouldFailAsync(response, HttpStatusCode.InsufficientStorage, "upload.staged_bytes_limit");
        await second.CreateSessionAsync(new byte[12]);
    }

    private static WebAppFixture NewHost() => new WebAppFixture().OverrideConfiguration(new Dictionary<string, string?>
    {
        ["StagedUploads:PartBytes"] = "4",
        ["StagedUploads:MaxFileBytes"] = "32",
        ["StagedUploads:MaxStagedBytes"] = "32",
        ["StagedUploads:MaxOpenSessions"] = MaxOpenSessions.ToString(System.Globalization.CultureInfo.InvariantCulture),
    });
}
