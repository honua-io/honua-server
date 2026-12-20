// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Db.Postgres.Features.StagedUploads;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.StagedUploads;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class StagedUploadRestartTests : IAsyncLifetime
{
    private const string LeaseHolder = "scene-job";
    private static readonly byte[] _content = "abcdefghij"u8.ToArray();
    private readonly RecordingLoggerProvider _logs = new();
    private readonly WebAppFixture _fixture;

    public StagedUploadRestartTests()
        => _fixture = NewHost().UsePrivateDatabase()
            .ConfigureServices(services => services.AddSingleton<ILoggerProvider>(_logs));

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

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
        await _fixture.GetService<IStagedArtifactLeases>().ClaimAsync(
            new StagedArtifactClaim(reference, replayed.Submitter, LeaseHolder), TimeSpan.FromMinutes(1));
        await StateAndLogsShouldHoldNoLocationAsync();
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

    private static WebAppFixture NewHost() => new WebAppFixture().OverrideConfiguration(
        new Dictionary<string, string?> { ["StagedUploads:PartBytes"] = "4" });

    private static async Task PutAsync(UploadSessionClient client, Guid id, int number)
    {
        using var response = await client.PutPartAsync(id, number, _content.Chunk(4).ElementAt(number - 1));
        await UploadSessionClient.ShouldSucceedAsync(response);
    }

    private async Task StateAndLogsShouldHoldNoLocationAsync()
    {
        var root = _fixture.GetService<IOptions<LocalStorageOptions>>().Value.ResolveBasePath();
        var tables = _fixture.GetService<StagedUploadDatabase>();
        var rows = await StagedUploadSchema.DumpRowsAsync(_fixture.Postgres.DataSource, tables);

        rows.Should().Contain("terrain.las").And.Contain(LeaseHolder).And.NotContain(root).And.NotContain("://");
        _logs.Messages.Where(message => message.Contains("staged", StringComparison.OrdinalIgnoreCase))
            .Should().NotContain(message => message.Contains(root));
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
