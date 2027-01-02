// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed partial class OpsFindingsServiceTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_PublishedLayerWithRenamedColumn_RaisesCriticalFindingNamingLayerAndColumnAndClearsWhenFixed()
    {
        var probe = Substitute.For<ILayerSourceDriftProbe>();
        probe.ScanAsync(Arg.Any<CancellationToken>())
            .Returns(new LayerSourceDriftScanResult(
                [new LayerSourceDriftEntry(42, "parcels")
                {
                    QualifiedTableName = "public.parcels",
                    SourceMissing = false,
                    ChangedColumns = ["owner_name"],
                }]));

        var service = CreateDriftService(probe);
        var evaluation = await service.EvaluateWithEvidenceAsync();

        var finding = Assert.Single(evaluation.Findings, item => item.Rule == OpsFindingsService.RuleLayerSourceDrift);
        Assert.Equal(OpsFindingSeverity.Critical, finding.Severity);
        Assert.Contains("parcels", finding.Title, StringComparison.Ordinal);
        Assert.Contains("owner_name", finding.Explanation, StringComparison.Ordinal);
        Assert.Contains("column:owner_name", finding.EvidenceRefs, StringComparer.Ordinal);
        Assert.Equal([OpsFindingsService.LayerSourceDriftSourceId], OpsFindingEvidenceMap.RequiredSourceIds(finding));

        probe.ScanAsync(Arg.Any<CancellationToken>())
            .Returns(new LayerSourceDriftScanResult([]));

        var cleared = await service.EvaluateWithEvidenceAsync();
        Assert.DoesNotContain(cleared.Findings, item => item.Rule == OpsFindingsService.RuleLayerSourceDrift);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_LayerSourceDriftScanTruncatedOrPartiallyFailed_PublishesPartialEvidence()
    {
        var probe = Substitute.For<ILayerSourceDriftProbe>();
        probe.ScanAsync(Arg.Any<CancellationToken>())
            .Returns(new LayerSourceDriftScanResult([]) { Truncated = true, UncheckedLayerIds = [42] });

        var evaluation = await CreateDriftService(probe).EvaluateWithEvidenceAsync();

        var source = Assert.Single(
            evaluation.Posture.Sources,
            item => item.SourceId == OpsFindingsService.LayerSourceDriftSourceId);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Partial, source.Completeness);
        Assert.Contains(EvidencePostureVocabulary.ReasonCodes.Truncated, source.ReasonCodes);
        string[] layerRules = [OpsFindingsService.RuleLayerSourceDrift, OpsFindingsService.RuleLayerUnreadable, OpsFindingsService.RuleLayerEmptied];
        Assert.Equal(
            layerRules.Select(static rule => OpsFindingId.Create(rule, new OpsFindingSubject { WorkloadId = "layer:42" })).Order(StringComparer.Ordinal),
            evaluation.UncheckedFindingIds.Order(StringComparer.Ordinal));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_LayerSourceDriftProbeUnavailable_PublishesUnavailableEvidence()
    {
        var probe = Substitute.For<ILayerSourceDriftProbe>();
        probe.ScanAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<LayerSourceDriftScanResult>(new InvalidOperationException("catalog down")));

        var evaluation = await CreateDriftService(probe).EvaluateWithEvidenceAsync();

        var source = Assert.Single(
            evaluation.Posture.Sources,
            item => item.SourceId == OpsFindingsService.LayerSourceDriftSourceId);
        Assert.Equal(EvidencePostureVocabulary.Completeness.Unavailable, source.Completeness);
        Assert.Contains(EvidencePostureVocabulary.ReasonCodes.SourceUnavailable, source.ReasonCodes);
    }

    [UnitTheory]
    [Operation(Operations.TestInfrastructure)]
    [InlineData(OpsFindingSeverity.Critical, "Layer 'parcels' cannot be read")]
    [InlineData(OpsFindingSeverity.Warning, "Layer 'parcels' did not answer in time")]
    public async Task Evaluate_LayerThatCannotBeRead_IsCriticalOnlyWhenTheDatabaseRefusedTheRead(OpsFindingSeverity severity, string title)
    {
        var probe = Substitute.For<ILayerSourceDriftProbe>();
        probe.ScanAsync(Arg.Any<CancellationToken>())
            .Returns(new LayerSourceDriftScanResult([new LayerSourceDriftEntry(42, "parcels") { ReadFailure = "no answer", ReadRefused = severity == OpsFindingSeverity.Critical }]));

        var evaluation = await CreateDriftService(probe).EvaluateWithEvidenceAsync();

        var finding = Assert.Single(evaluation.Findings, item => item.Rule == OpsFindingsService.RuleLayerUnreadable);
        Assert.Equal(severity, finding.Severity);
        Assert.Equal(title, finding.Title);
    }

    private static OpsFindingsService CreateDriftService(ILayerSourceDriftProbe probe)
        => new(
            new StaticOptionsMonitor<OpsFindingsOptions>(new OpsFindingsOptions()),
            new StaticOptionsMonitor<ControlPlaneOptions>(new ControlPlaneOptions()),
            new FakeAlertDispatchHealth(),
            new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            extendedSignals: new OpsFindingsExtendedSignals { LayerSourceDriftProbe = probe });
}
