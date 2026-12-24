// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Server.Features.Admin;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.Tests.Shared;

namespace Honua.Server.Tests.Features.StagedUploads;

// Runs the published lifecycle contract against real state and storage, one step at a time.
public abstract partial class StagedUploadProcessingTests
{
    private static readonly TimeSpan _leaseTime = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions _contractJson = new(JsonSerializerDefaults.Web);

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    [Endpoint("DELETE /api/v1/admin/upload-sessions/{sessionId}")]
    public async Task Lifecycle_EveryContractScenario_BehavesAsPublished()
    {
        var json = await File.ReadAllTextAsync(RepositoryPaths.Resolve(
            "tests", "fixtures", "staged-uploads", "contracts", "staged-artifact-lifecycle.v1.json"));
        var contract = JsonSerializer.Deserialize<LifecycleContract>(json, _contractJson)!;
        contract.ContractVersion.Should().Be(StagedArtifactReference.CurrentContractVersion);
        contract.Scenarios.Should().NotBeEmpty();

        foreach (var scenario in contract.Scenarios)
        {
            await PlayAsync(scenario);
        }
    }

    private async Task PlayAsync(LifecycleScenario scenario)
    {
        var key = await UploadAllPartsAsync(StagedUploadSchema.Request(_content) with { IdempotencyKey = scenario.Name });
        if (scenario.Completed)
        {
            await NewCompleter(_schema.NewSessionStore()).CompleteAsync(key, default);
        }

        foreach (var (step, index) in scenario.Steps.Select((step, index) => (step, index)))
        {
            var because = $"of step {index + 1} ({step.Do}) in {scenario.Name}";
            (await OutcomeOfAsync(step, key)).Should().Be(step.Expect ?? "ok", because);
            if (step.Stored is { } stored)
            {
                (await StorageKeysAsync(string.Empty)).Count.Should().Be(stored ? 1 : 0, because);
            }
        }

        await _schema.ExecuteTemplateAsync("DELETE FROM {schema}.staged_upload_sessions");
        await NewContentStore().DeleteAllAsync(key.SessionId);
    }

    private async Task<string> OutcomeOfAsync(LifecycleStep step, StagedUploadSessionKey key)
    {
        try
        {
            return await PerformAsync(step, key);
        }
        catch (StagedUploadException exception)
        {
            return StagedUploadProblems.Describe(exception.Failure).Code;
        }
    }

    private async Task<string> PerformAsync(LifecycleStep step, StagedUploadSessionKey key)
    {
        if (step.Do == "get")
        {
            return (await _schema.NewSessionStore().GetAsync(key)).State.ToString().ToLowerInvariant();
        }

        var claim = new StagedArtifactClaim(ReferenceTo(key.SessionId), key.OwnerId, step.Holder ?? "unused");
        await (step.Do switch
        {
            "claim" => NewLeases().ClaimAsync(claim, _leaseTime),
            "renew" => NewLeases().RenewAsync(claim, _leaseTime),
            "release" => NewLeases().ReleaseAsync(claim),
            "read" => ShouldReadAsync(claim),
            "abort" => NewService(_schema.NewSessionStore()).AbortAsync(key, default),
            "complete" => NewCompleter(_schema.NewSessionStore()).CompleteAsync(key, default),
            "sweep" => NewMaintenance().RunOnceAsync(),
            "expire" => _schema.ExpireSessionAsync(key.SessionId),
            "expire-leases" => _schema.ExpireLeasesAsync(),
            "end-tombstone" => _schema.EndTombstoneAsync(key.SessionId),
            _ => throw new InvalidOperationException($"The lifecycle contract names an unknown step '{step.Do}'."),
        });
        return "ok";
    }

    private async Task ShouldReadAsync(StagedArtifactClaim claim)
        => (await ReadAllAsync(await NewLeases().OpenReadAsync(claim))).Should().Equal(_content);

    private static string ReferenceTo(Guid sessionId) => $"honua-staged:v1:{sessionId:N}";

    private sealed record LifecycleContract(int ContractVersion, IReadOnlyList<LifecycleScenario> Scenarios);

    private sealed record LifecycleScenario
    {
        public required string Name { get; init; }

        public required bool Completed { get; init; }

        public required IReadOnlyList<LifecycleStep> Steps { get; init; }
    }

    private sealed record LifecycleStep
    {
        public required string Do { get; init; }

        public string? Holder { get; init; }

        public string? Expect { get; init; }

        public bool? Stored { get; init; }
    }
}
