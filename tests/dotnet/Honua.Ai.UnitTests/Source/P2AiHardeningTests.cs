// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Honua.Ai.AnalysisContent;
using Honua.Ai.Grounding.Spec;
using Honua.Core.Features.AnalysisContent;
using Honua.Core.Features.AnalysisContent.Domain;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Query;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Ai.UnitTests;

public sealed class P2AiHardeningTests
{
    [UnitTest]
    public async Task RerunAnalysisPackageAsync_OverridesWithEmbeddedNewline_DoNotShareRerunIdentity()
    {
        const string itemId = "rerun-delimiter-collision";
        var store = new InMemoryAnalysisContentStore(TimeProvider.System);
        await SeedPackageAsync(store, itemId);
        var jobs = CreateEchoingJobService();
        var sut = CreateService(store, jobs);

        var first = await sut.RerunAnalysisPackageAsync(
            itemId,
            1,
            new RerunAnalysisContentVersionCommand(
                "same-key",
                RerunOfJobId: null,
                RerunOfResultPackageId: null,
                new Dictionary<string, string> { ["a"] = "1\nb=2" }),
            new ClaimsPrincipal(new ClaimsIdentity("Test")),
            CancellationToken.None);

        var second = await sut.RerunAnalysisPackageAsync(
            itemId,
            1,
            new RerunAnalysisContentVersionCommand(
                "same-key",
                RerunOfJobId: null,
                RerunOfResultPackageId: null,
                new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" }),
            new ClaimsPrincipal(new ClaimsIdentity("Test")),
            CancellationToken.None);

        var firstIdentity = first.Version.AnalysisPackage!.Metadata[AnalysisContentMetadataKeys.RerunIdentity];
        var secondIdentity = second.Version.AnalysisPackage!.Metadata[AnalysisContentMetadataKeys.RerunIdentity];
        Assert.NotEqual(firstIdentity, secondIdentity);
        Assert.NotEqual(first.Version.VersionId, second.Version.VersionId);
    }

    [UnitTest]
    public async Task ListArtifactsForJobAsync_ExpiredArtifact_IsExcluded()
    {
        var clock = new AdvanceableTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
        var store = new InMemoryAnalysisContentStore(clock);

        await store.UpsertArtifactAsync(CreateArtifact("active", clock.GetUtcNow().AddMinutes(5)));
        await store.UpsertArtifactAsync(CreateArtifact("expired", clock.GetUtcNow().AddSeconds(10)));
        clock.Advance(TimeSpan.FromSeconds(30));

        var listed = await store.ListArtifactsForJobAsync("job-1");

        var single = Assert.Single(listed);
        Assert.Equal("active", single.ArtifactId);
    }

    [UnitTest]
    public void ParseCanonicalSpec_DeeplyNestedWkt_ReturnsErrorInsteadOfThrowing()
    {
        var nestedWkt = new string('(', 128) + "0 0" + new string(')', 128);
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            version = "1.0",
            sources = new[] { new { id = "s1", @ref = "catalog:layer:1" } },
            outputs = new[]
            {
                new
                {
                    id = "o1",
                    expr = new { type = "geometry", wkt = nestedWkt }
                }
            }
        }));

        var method = typeof(SpecGroundingEndpointExtensions).GetMethod(
            "ParseCanonicalSpec",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);

        var result = method!.Invoke(null, [document.RootElement, (ILogger?)NullLogger.Instance]);
        Assert.NotNull(result);
        var error = result!.GetType().GetProperty("Error")?.GetValue(result) as string;
        Assert.Equal("spec could not be read.", error);
    }

    [UnitTest]
    public void WithinPattern_HasBoundedMatchTimeout()
    {
        var method = typeof(SpecGroundingService).GetMethod(
            "WithinPattern",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);

        var regex = Assert.IsAssignableFrom<Regex>(method!.Invoke(null, null));
        Assert.NotEqual(Regex.InfiniteMatchTimeout, regex.MatchTimeout);
        Assert.True(regex.MatchTimeout <= TimeSpan.FromSeconds(1));
    }

    [UnitTest]
    public void TryMatchWithin_RegexTimeout_ReturnsFalseWithoutThrowing()
    {
        var backtracking = new Regex("^(a+)+$", RegexOptions.None, TimeSpan.FromMilliseconds(5));
        var hostileInput = new string('a', 40) + "!";

        var matched = SpecGroundingService.TryMatchWithin(backtracking, hostileInput, out var match);

        Assert.False(matched);
        Assert.False(match.Success);
    }

    private static async Task SeedPackageAsync(InMemoryAnalysisContentStore store, string itemId)
    {
        var now = DateTimeOffset.UtcNow;
        var item = new AnalysisContentItem
        {
            ItemId = itemId,
            Kind = AnalysisContentKind.AnalysisPackage,
            Name = itemId,
            CurrentVersion = 1,
            CurrentVersionId = $"{itemId}:v1",
            CreatedAt = now,
            UpdatedAt = now
        };
        await store.CreateItemAsync(item, CreatePackageVersion(itemId, now));
    }

    private static AnalysisContentVersion CreatePackageVersion(string itemId, DateTimeOffset now) => new()
    {
        VersionId = $"{itemId}:v1",
        ItemId = itemId,
        Version = 1,
        Kind = AnalysisContentKind.AnalysisPackage,
        AnalysisPackage = new AnalysisPackageContent
        {
            Plan = new AnalysisPlan
            {
                PlanId = "plan-1",
                IntentId = "intent-1",
                Steps =
                [
                    new AnalysisPlanStep
                    {
                        StepId = "step-1",
                        Kind = AnalysisPlanStepKind.Geoprocess,
                        ProcessId = "geometry.buffer",
                        Inputs = new Dictionary<string, string> { ["a"] = "0", ["b"] = "0" }
                    }
                ]
            }
        },
        ContentHash = "hash-1",
        CreatedAt = now
    };

    private static IGeoprocessingJobService CreateEchoingJobService()
    {
        var jobs = Substitute.For<IGeoprocessingJobService>();
        jobs.SubmitJobAsync(
                Arg.Any<AnalysisPlan>(),
                Arg.Any<string?>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<IReadOnlyDictionary<string, string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var metadata = call.Arg<IReadOnlyDictionary<string, string>?>();
                var now = DateTimeOffset.UtcNow;
                return new ExecutionJobRecord
                {
                    OperationId = "job-" + Guid.NewGuid().ToString("N"),
                    Status = ExecutionJobStatus.Queued,
                    CreatedAt = now,
                    UpdatedAt = now,
                    Spec = new ExecutionJobSpec
                    {
                        TargetKind = BatchComputeTargetKind.KubernetesJob,
                        Backend = "test",
                        Kind = ExecutionJobKind.Geoprocessing,
                        WorkloadName = "test",
                        Parameters = metadata is null
                            ? new Dictionary<string, string>()
                            : new Dictionary<string, string>(metadata, StringComparer.Ordinal)
                    }
                };
            });
        return jobs;
    }

    private static AnalysisContentService CreateService(
        InMemoryAnalysisContentStore store,
        IGeoprocessingJobService jobs)
        => new(
            store,
            Substitute.For<IMetadataV2GraphProvider>(),
            Substitute.For<IQueryProcessor>(),
            new StorageLayerFeatureReaders(Substitute.For<IFeatureReader>()),
            jobs,
            Array.Empty<IExecutionLogStore>(),
            TimeProvider.System,
            NullLogger<AnalysisContentService>.Instance,
            Substitute.For<ILayerAccessAuthorizer>());

    private static ResultArtifactRecord CreateArtifact(string artifactId, DateTimeOffset expiresAt) => new()
    {
        ArtifactId = artifactId,
        ResultPackageId = "pkg-1",
        JobId = "job-1",
        SourceItemId = "item-1",
        SourceVersion = 1,
        SourceVersionId = "item-1:v1",
        Kind = ArtifactKind.FeatureLayer,
        Label = artifactId,
        CreatedAt = expiresAt.AddMinutes(-10),
        ExpiresAt = expiresAt
    };

    private sealed class AdvanceableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
