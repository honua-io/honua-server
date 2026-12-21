// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Db.Postgres.Features.StagedUploads;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Tests.Features.StagedUploads;

// Whole servers over one database and one store, restarted or side by side. Each storage provider derives
// from this class, so every provider resumes and replays uploads the same way.
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public abstract class StagedUploadRestartTests : IAsyncLifetime
{
    private const string LeaseHolder = "scene-job";
    private static readonly byte[] _content = "abcdefghij"u8.ToArray();
    private readonly RecordingLoggerProvider _logs = new();
    private WebAppFixture _fixture = null!;

    public async Task InitializeAsync()
    {
        await PrepareStorageAsync();
        _fixture = NewHost().UsePrivateDatabase()
            .ConfigureServices(services => services.AddSingleton<ILoggerProvider>(_logs));
        await _fixture.InitializeAsync();
    }

    public async Task DisposeAsync()
    {
        await _fixture.DisposeAsync();
        await RemoveStorageAsync();
    }

    protected abstract WebAppFixture UseStorage(WebAppFixture host);

    // Text that would reveal where or how content is stored if it reached a client, a row or a log.
    protected abstract IReadOnlyList<string> LocationMarkers(IServiceProvider services);

    protected abstract Task PrepareStorageAsync();

    protected abstract Task RemoveStorageAsync();

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/upload-sessions/{sessionId}/parts/{partNumber}")]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task InterruptedUpload_AfterServerRestart_ResumesAndReplaysTheReference()
    {
        Guid id;
        using (var client = new UploadSessionClient(_fixture.CreateAdminClient()))
        {
            id = (await client.CreateSessionAsync(_content)).SessionId;
            await PutAsync(client, id, 1);
        }

        await _fixture.RestartHostAsync();
        string reference;
        using (var client = new UploadSessionClient(_fixture.CreateAdminClient()))
        {
            (await client.GetSessionAsync(id)).AcknowledgedParts.Should().Equal(1);
            await PutAsync(client, id, 2);
            await PutAsync(client, id, 3);
            reference = (await client.CompleteSessionAsync(id)).Reference;
        }

        await _fixture.RestartHostAsync();
        using var later = new UploadSessionClient(_fixture.CreateAdminClient());
        var replayed = await later.CompleteSessionAsync(id);
        replayed.Reference.Should().Be(reference);
        var claim = new StagedArtifactClaim(reference, replayed.Submitter, LeaseHolder);
        var leases = _fixture.GetService<IStagedArtifactLeases>();
        await leases.ClaimAsync(claim, TimeSpan.FromMinutes(1));
        await using (var artifact = await leases.OpenReadAsync(claim))
        {
            using var copy = new MemoryStream();
            await artifact.CopyToAsync(copy);
            copy.ToArray().Should().Equal(_content);
        }

        await ShouldRevealNoLocationAsync(later, id);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task Upload_SpreadOverTwoServers_CompletesOnEither()
    {
        var second = NewHost().UseDatabaseOf(_fixture.Postgres).ShareSchemaWith(_fixture);
        await second.InitializeAsync();
        try
        {
            using var onFirst = new UploadSessionClient(_fixture.CreateAdminClient());
            using var onSecond = new UploadSessionClient(second.CreateAdminClient());
            var id = (await onFirst.CreateSessionAsync(_content)).SessionId;
            await PutAsync(onFirst, id, 1);
            await PutAsync(onSecond, id, 2);
            await PutAsync(onFirst, id, 3);

            var reference = await onSecond.CompleteSessionAsync(id);

            (await onFirst.CompleteSessionAsync(id)).Should().Be(reference);
        }
        finally
        {
            await second.DisposeAsync();
        }
    }

    private WebAppFixture NewHost() => UseStorage(new WebAppFixture().OverrideConfiguration(
        new Dictionary<string, string?> { ["StagedUploads:PartBytes"] = "4" }));

    private static async Task PutAsync(UploadSessionClient client, Guid id, int number)
    {
        using var response = await client.PutPartAsync(id, number, _content.Chunk(4).ElementAt(number - 1));
        await UploadSessionClient.ShouldSucceedAsync(response);
    }

    private async Task ShouldRevealNoLocationAsync(UploadSessionClient client, Guid id)
    {
        using var session = await client.GetAsync(id);
        var response = $"{session.Headers}{session.Content.Headers}{await session.Content.ReadAsStringAsync()}";
        var tables = _fixture.GetService<StagedUploadDatabase>();
        var rows = await StagedUploadSchema.DumpRowsAsync(_fixture.Postgres.DataSource, tables);
        var logs = _logs.Messages.Where(message => message.Contains("staged", StringComparison.OrdinalIgnoreCase)).ToList();

        response.Should().Contain("honua-staged:v1:");
        rows.Should().Contain("terrain.las").And.Contain(LeaseHolder).And.NotContain("://");
        foreach (var marker in LocationMarkers(_fixture.Services))
        {
            response.Should().NotContain(marker);
            rows.Should().NotContain(marker);
            logs.Should().NotContain(message => message.Contains(marker));
        }
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        private readonly RecordingLogger<RecordingLoggerProvider> _logger = new();

        public IReadOnlyCollection<string> Messages => _logger.Messages;

        public ILogger CreateLogger(string categoryName) => _logger;

        public void Dispose()
        {
        }
    }
}
