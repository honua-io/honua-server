// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed class OpsExternalEventResourceConditionTests
{
    private const string Certificate = "arn:aws:acm:eu-north-1:123456789012:certificate/one";
    private const string OtherCertificate = "arn:aws:acm:eu-north-1:123456789012:certificate/two";
    private const string Database = "arn:aws:rds:eu-north-1:123456789012:db:honua";
    private const string LowStorage = """{"EventCategories":["low storage"]}""";
    internal static readonly DateTimeOffset Start = new(2026, 11, 14, 0, 0, 0, TimeSpan.Zero);

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_HealthEventNamingAnotherResourceInItsUpdate_IsOneFindingAndCloses()
    {
        const string open = """{"eventArn":"arn:aws:health:eu-north-1::event/one","statusCode":"open"}""";
        var first = Report("aws.health", "AWS Health Event", open) with { Resource = "arn:aws:ec2:eu-north-1:123456789012:instance/a" };
        var update = first with { Resource = "arn:aws:ec2:eu-north-1:123456789012:instance/b", After = TimeSpan.FromHours(1) };
        var closed = update with { Detail = open.Replace("open", "closed", StringComparison.Ordinal), After = TimeSpan.FromHours(2) };

        Findings(Start.AddHours(3), first, update).Should().ContainSingle();
        Findings(Start.AddHours(3), first, update, closed).Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("aws.acm", "ACM Certificate Approaching Expiration", "{}", "certificate-expiring")]
    [InlineData("aws.acm", "ACM Certificate Renewal Action Required", "{}", "certificate-renewal-action-required")]
    [InlineData("aws.acm", "ACM Certificate Expired", "{}", "certificate-expired")]
    [InlineData("aws.rds", "RDS DB Instance Event", LowStorage, "rds-storage")]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_ConditionReportedAgain_IsOneFindingFirstSeen(string source, string type, string detail, string rule)
    {
        var first = Report(source, type, detail) with { Resource = Certificate };
        var again = first with { After = TimeSpan.FromDays(1) };
        var otherResource = again with { Resource = OtherCertificate };

        var findings = Findings(Start.AddDays(1), first, again, otherResource);

        findings.Should().HaveCount(2).And.OnlyContain(f => f.Rule == rule && f.Severity >= OpsFindingSeverity.Warning);
        findings.Select(f => f.Id).Should().OnlyHaveUniqueItems();
        findings.Single(f => f.Subject.TargetId == Certificate).DetectedAt.Should().Be(Start);
    }

    [UnitTheory]
    [InlineData("ACM Certificate Approaching Expiration")]
    [InlineData("ACM Certificate Renewal Action Required")]
    [InlineData("ACM Certificate Expired")]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_CertificateAvailable_ClosesOnlyThatCertificatesEarlierFindings(string type)
    {
        var problem = Report("aws.acm", type, "{}") with { Resource = Certificate };
        var otherCertificate = problem with { Resource = OtherCertificate };
        var renewed = problem with { Type = "ACM Certificate Available", After = TimeSpan.FromHours(1) };
        var problemAgain = problem with { After = TimeSpan.FromHours(2) };

        Findings(Start.AddHours(3), problem, otherCertificate, renewed)
            .Should().ContainSingle().Which.Subject.TargetId.Should().Be(OtherCertificate);
        Findings(Start.AddHours(3), problem, renewed, problemAgain)
            .Should().ContainSingle().Which.DetectedAt.Should().Be(Start.AddHours(2));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_CertificateThatExpired_ReplacesItsEarlierWarnings()
    {
        var expiring = Report("aws.acm", "ACM Certificate Approaching Expiration", "{}") with { Resource = Certificate };
        var renewalBlocked = expiring with { Type = "ACM Certificate Renewal Action Required", After = TimeSpan.FromHours(1) };
        var expired = expiring with { Type = "ACM Certificate Expired", After = TimeSpan.FromHours(2) };

        Findings(Start.AddHours(3), expiring, renewalBlocked, expired)
            .Should().ContainSingle().Which.Rule.Should().Be("certificate-expired");
    }

    [UnitTheory]
    [InlineData("RDS-EVENT-0017")]
    [InlineData("RDS-EVENT-0218")]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_StorageExtended_ClosesLowStorage(string eventId)
    {
        var lowStorage = Report("aws.rds", "RDS DB Instance Event", LowStorage) with { Resource = Database };
        var extended = lowStorage with
        {
            Detail = $$"""{"EventCategories":["configuration change"],"EventID":"{{eventId}}"}""",
            After = TimeSpan.FromHours(1),
        };

        Findings(Start.AddHours(2), lowStorage, extended).Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_DatabaseStoppedByFullStorage_StaysCriticalUntilStorageIsExtended()
    {
        var full = Report("aws.rds", "RDS DB Instance Event", """{"EventCategories":["availability"],"EventID":"RDS-EVENT-0221"}""") with { Resource = Database };
        var restarted = full with { Detail = """{"EventCategories":["availability"],"EventID":"RDS-EVENT-0006"}""", After = TimeSpan.FromHours(1) };
        var extended = full with { Detail = """{"EventCategories":["configuration change"],"EventID":"RDS-EVENT-0218"}""", After = TimeSpan.FromHours(2) };

        Findings(Start.AddDays(3), full, restarted)
            .Should().ContainSingle(f => f.Rule == "rds-storage" && f.Severity == OpsFindingSeverity.Critical);
        Findings(Start.AddHours(3), full, extended).Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("RDS-EVENT-0223")]
    [InlineData("RDS-EVENT-0224")]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_StorageAutoscalingLimit_MapsToStorageWarningAndClosesWhenExtended(string eventId)
    {
        var limitReached = Report(
            "aws.rds",
            "RDS DB Instance Event",
            $$"""{"EventCategories":["failure"],"EventID":"{{eventId}}"}""") with
        {
            Resource = Database
        };
        var extended = limitReached with
        {
            Detail = """{"EventCategories":["configuration change"],"EventID":"RDS-EVENT-0218"}""",
            After = TimeSpan.FromHours(1),
        };

        Findings(Start.AddMinutes(30), limitReached)
            .Should().ContainSingle(f => f.Rule == "rds-storage" && f.Severity == OpsFindingSeverity.Warning);
        Findings(Start.AddHours(2), limitReached, extended).Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData(LowStorage)]
    [InlineData("""{"EventCategories":["availability"],"EventID":"RDS-EVENT-0221"}""")]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_StorageAutoscalingLimitAfterCriticalStorageReport_StaysCriticalUntilStorageIsExtended(string criticalReport)
    {
        var critical = Report("aws.rds", "RDS DB Instance Event", criticalReport) with { Resource = Database };
        var limitReached = critical with
        {
            Detail = """{"EventCategories":["failure"],"EventID":"RDS-EVENT-0223"}""",
            After = TimeSpan.FromHours(1),
        };
        var extended = critical with
        {
            Detail = """{"EventCategories":["configuration change"],"EventID":"RDS-EVENT-0218"}""",
            After = TimeSpan.FromHours(2),
        };
        var limitReachedAgain = limitReached with { After = TimeSpan.FromHours(3) };

        var open = Findings(Start.AddHours(2), critical, limitReached).Should().ContainSingle().Subject;
        open.Severity.Should().Be(OpsFindingSeverity.Critical);
        open.Title.Should().Be(Findings(Start.AddHours(2), critical).Single().Title);
        open.EvidenceRefs.Should().HaveCount(2);
        Findings(Start.AddHours(4), critical, limitReached, extended, limitReachedAgain)
            .Should().ContainSingle().Which.Severity.Should().Be(OpsFindingSeverity.Warning, "the extended storage closed the critical report");
    }

    [UnitTheory]
    [InlineData("aws.batch", "Batch Job State Change", """{"status":"FAILED"}""", 24)]
    [InlineData("aws.ecs", "ECS Task State Change", """{"lastStatus":"STOPPED","containers":[{"exitCode":1}]}""", 24)]
    [InlineData("aws.ecs", "ECS Task State Change", """{"lastStatus":"STOPPED","stoppedReason":"CannotPullContainerError: denied"}""", 24)]
    [InlineData("aws.acm", "ACM Certificate Approaching Expiration", "{}", 48)]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_ReportNotRepeated_BecomesInformation(string source, string type, string detail, int actionableHours)
    {
        var report = Report(source, type, detail);

        Findings(Start.AddHours(actionableHours).AddMinutes(-1), report)
            .Should().ContainSingle().Which.Severity.Should().Be(OpsFindingSeverity.Warning);
        Findings(Start.AddHours(actionableHours), report)
            .Should().ContainSingle().Which.Severity.Should().Be(OpsFindingSeverity.Info);
    }

    internal sealed record EventReport(string Source, string Type, string Detail)
    {
        public string Resource { get; init; } = "arn:aws:ecs:eu-north-1:123456789012:service/stack/server";

        public TimeSpan After { get; init; }
    }

    internal static EventReport Report(string source, string type, string detail) => new(source, type, detail);

    internal static IReadOnlyList<OpsFinding> Findings(DateTimeOffset now, params EventReport[] reports)
        => OpsExternalEventMapper.MapRecent(EventsOf(reports), now);

    internal static OpsExternalEvent[] EventsOf(params EventReport[] reports)
        => [.. reports.Select(static report => OpsExternalEventMapper.Parse(
            $$"""
            {"id":"event-{{report.GetHashCode():x}}","source":"{{report.Source}}","detail-type":"{{report.Type}}","time":"{{Start + report.After:yyyy-MM-ddTHH:mm:ssZ}}","resources":["{{report.Resource}}"],"detail":{{report.Detail}}}
            """))];
}
