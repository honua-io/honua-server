// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Hosting;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed class SupportTelemetryFindingsStatusTests
{
    [UnitTheory]
    [InlineData("complete")]
    [InlineData("partial")]
    [InlineData("unavailable")]
    [Operation(Operations.TestInfrastructure)]
    public async Task CollectAsync_EmptyFindings_CarryTheEvidenceStatus(string status)
    {
        var findings = Substitute.For<IOpsFindingsEvidenceSource>();
        var now = DateTimeOffset.UtcNow;
        findings.EvaluateWithEvidenceAsync(Arg.Any<CancellationToken>()).Returns(new OpsFindingsEvaluation
        {
            EvaluatedAt = now,
            Findings = [],
            Posture = EvidencePostureFactory.Build(now,
                Source("honua_ops_findings", "unavailable", now), Source("compose", status, now), Source("optional", "notConfigured", now)),
        });

        var snapshot = await CollectAsync(findings);

        snapshot.GetProperty("opsFindings").GetArrayLength().Should().Be(0);
        snapshot.GetProperty("opsFindingsStatus").GetString().Should().Be(status);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task CollectAsync_FindingsWithoutEvidence_ArePartial()
    {
        var findings = Substitute.For<IOpsFindingsService>();
        findings.EvaluateAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<OpsFinding>());

        (await CollectAsync(findings)).GetProperty("opsFindingsStatus").GetString().Should().Be("partial");
    }

    [UnitTheory]
    [InlineData(true, "notConfigured")]
    [InlineData(false, "disabled")]
    [Operation(Operations.TestInfrastructure)]
    public async Task CollectAsync_FindingsNotRead_SaysWhy(bool includeOpsFindings, string expected)
        => (await CollectAsync(findings: null, new SupportTelemetryPushOptions { IncludeOpsFindings = includeOpsFindings }))
            .GetProperty("opsFindingsStatus").GetString().Should().Be(expected);

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task CollectAsync_NoReadinessCheck_ReportsUnknownNotHealthy()
    {
        var health = (await CollectAsync(findings: null)).GetProperty("health");

        health.GetProperty("readiness").GetString().Should().Be("unknown");
        health.GetProperty("overallStatus").GetString().Should().Be("unknown");
    }

    private static EvidenceSourceEnvelope Source(string id, string completeness, DateTimeOffset observedAt) => new()
    {
        SourceId = id,
        BackendKind = EvidencePostureVocabulary.BackendKinds.Composite,
        BackendId = $"{id}-store",
        Completeness = completeness,
        ReasonCodes = completeness switch
        {
            "partial" => [EvidencePostureVocabulary.ReasonCodes.PartialResult],
            "unavailable" => [EvidencePostureVocabulary.ReasonCodes.SourceUnavailable],
            "notConfigured" => [EvidencePostureVocabulary.ReasonCodes.NotConfigured],
            _ => [],
        },
        ObservedAt = observedAt,
        LastSuccessfulAt = observedAt,
    };

    private static async Task<JsonElement> CollectAsync(IOpsFindingsService? findings, SupportTelemetryPushOptions? pushOptions = null)
    {
        var services = new ServiceCollection();
        if (findings is not null)
        {
            services.AddScoped(_ => findings);
        }

        await using var provider = services.BuildServiceProvider();
        var identity = Substitute.For<IServerInstanceIdentity>();
        identity.InstanceId.Returns("instance-1");
        var options = Substitute.For<IOptionsMonitor<SupportTelemetryPushOptions>>();
        options.CurrentValue.Returns(pushOptions ?? new SupportTelemetryPushOptions { IncludeOpsFindings = true });
        var collector = new SupportTelemetrySnapshotCollector(
            new SupportTelemetrySnapshotSources(
                identity,
                new RecentErrorBuffer(Options.Create(new RecentErrorBufferOptions { Capacity = 5 })),
                provider.GetRequiredService<IServiceScopeFactory>()),
            options);

        return JsonSerializer.SerializeToElement(
            await collector.CollectAsync(CancellationToken.None),
            SupportTelemetryJsonContext.Default.SupportTelemetrySnapshotPayload);
    }
}
