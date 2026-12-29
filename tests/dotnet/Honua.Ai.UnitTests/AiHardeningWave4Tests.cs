// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Ai.AnalysisContent;
using Honua.Ai.Protocols.Mcp;
using Honua.Core.Features.AnalysisContent.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Ai.UnitTests;

public sealed class AiHardeningWave4Tests
{
    [UnitTest]
    public void McpSessionManager_Terminate_ReturnsCanceledTokenWithoutObjectDisposed()
    {
        var manager = new McpSessionManager();
        manager.TryCreateSession("user-1", false, out var sessionId).Should().BeTrue();

        var tokenBefore = manager.GetLifetimeToken(sessionId);
        tokenBefore.IsCancellationRequested.Should().BeFalse();

        manager.Terminate(sessionId).Should().BeTrue();

        tokenBefore.IsCancellationRequested.Should().BeTrue();
        manager.GetLifetimeToken(sessionId).Should().Be(CancellationToken.None);
    }

    [UnitTest]
    public async Task InMemoryAnalysisContentStore_EnforcesArtifactCapacity()
    {
        var store = new InMemoryAnalysisContentStore(TimeProvider.System);
        var expiresAt = DateTimeOffset.UtcNow.AddHours(1);

        for (var i = 0; i < 10_000; i++)
        {
            await store.UpsertArtifactAsync(CreateArtifact($"art-{i}", expiresAt));
        }

        var act = () => store.UpsertArtifactAsync(CreateArtifact("art-overflow", expiresAt));
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    private static ResultArtifactRecord CreateArtifact(string artifactId, DateTimeOffset expiresAt) => new()
    {
        ArtifactId = artifactId,
        ResultPackageId = "pkg-1",
        JobId = "job-1",
        SourceItemId = "item-1",
        SourceVersion = 1,
        SourceVersionId = "item-1:v1",
        Kind = ArtifactKind.Table,
        Label = "test",
        CreatedAt = DateTimeOffset.UtcNow,
        ExpiresAt = expiresAt,
    };
}
