// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Observability.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using static Honua.Server.Tests.Features.Infrastructure.Monitoring.OpsExternalEventResourceConditionTests;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed class OpsReleaseFindingsTests
{
    private const string ReleaseRule = "ecs-deployment-failed";
    private const string Previous = "ecs-svc/100";
    private const string Release = "ecs-svc/200";
    private const string Undo = "ecs-svc/300";
    private const string MissingSecret = "ResourceInitializationError: unable to pull secrets";
    private const string FailedHealthChecks = "Task failed container health checks";

    public static TheoryData<string> UndoneReleases => new() { "cannot start", "unhealthy", "alarm" };

    [UnitTheory]
    [MemberData(nameof(UndoneReleases))]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_ReleaseThatWasUndone_IsOneFindingWhateverTheOrderOfDelivery(string cause)
    {
        var reports = UndoneRelease(cause);

        var inOrder = Findings(Start.AddMinutes(25), reports).Should().ContainSingle().Subject;
        var reversed = Findings(Start.AddMinutes(25), [.. reports.Reverse()]).Should().ContainSingle().Subject;
        var repeated = Findings(Start.AddMinutes(25), [.. reports, .. reports]).Should().ContainSingle().Subject;

        inOrder.Rule.Should().Be(ReleaseRule);
        inOrder.Severity.Should().Be(OpsFindingSeverity.Warning);
        inOrder.Title.Should().Be("A release failed and was undone");
        inOrder.Explanation.Should().Contain("The previous release is back");
        reversed.Id.Should().Be(inOrder.Id);
        repeated.Id.Should().Be(inOrder.Id);
        reversed.Explanation.Should().Be(inOrder.Explanation);
    }

    [UnitTheory]
    [MemberData(nameof(UndoneReleases))]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_ReleaseInTrouble_IsTheSameFindingInEveryStage(string cause)
    {
        var reports = UndoneRelease(cause);

        var identities = Enumerable.Range(1, reports.Length)
            .Select(count => Findings(Start + reports[count - 1].After, reports[..count]))
            .ToArray();

        identities.Should().OnlyContain(findings => findings.Count <= 1);
        identities.SelectMany(static findings => findings).Select(static finding => finding.Id).Distinct().Should().ContainSingle();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_ReleaseThatCannotStart_NamesTheReleaseAndItsCauseAndSaysThePreviousTasksServe()
    {
        var failing = UndoneRelease("cannot start")[..3];

        var finding = Findings(Start.AddMinutes(5), failing).Should().ContainSingle().Subject;

        finding.Title.Should().Be("A release is failing");
        finding.Explanation.Should().Contain("2 new tasks of server:42 failed").And.Contain("unable to pull secrets")
            .And.Contain("The previous tasks kept serving.").And.NotContain("fewer tasks");
        finding.DetectedAt.Should().Be(Start.AddMinutes(1));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_AlarmDuringARelease_IsTheCauseInTheReleaseFinding()
        => Findings(Start.AddMinutes(25), UndoneRelease("alarm")).Should().ContainSingle()
            .Which.Explanation.Should().Contain("Requests were affected during the release").And.Contain("Alarm stack-Target5xx is active");

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_AlarmThatOutlastsTheUndo_IsItsOwnFinding()
    {
        var stillActive = UndoneRelease("alarm").Where(static report => !report.Detail.Contains("\"OK\"", StringComparison.Ordinal)).ToArray();

        Findings(Start.AddMinutes(25), stillActive).Should().ContainSingle();
        Findings(Start.AddMinutes(40), stillActive).Select(static finding => finding.Rule).Should().BeEquivalentTo(ReleaseRule, "cloudwatch-alarm");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_AlarmWithoutARelease_IsItsOwnFinding()
        => Findings(Start.AddMinutes(30), Deployment(0, "COMPLETED", Release), ServingAlarm(20, "ALARM"))
            .Should().ContainSingle().Which.Rule.Should().Be("cloudwatch-alarm");

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_AlarmThatDoesNotMeasureRequests_StaysBesideTheRelease()
    {
        var storage = Report("aws.cloudwatch", "CloudWatch Alarm State Change",
            """{"alarmName":"stack-DatabaseStorage","state":{"value":"ALARM"},"configuration":{"metrics":[{"metricStat":{"metric":{"namespace":"AWS/RDS","name":"FreeStorageSpace"}}}]}}""") with
        { Resource = "arn:aws:cloudwatch:eu-north-1:123456789012:alarm:stack-DatabaseStorage", After = TimeSpan.FromMinutes(2) };

        Findings(Start.AddMinutes(25), [.. UndoneRelease("cannot start"), storage])
            .Select(static finding => finding.Rule).Should().BeEquivalentTo(ReleaseRule, "cloudwatch-alarm");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_UndoThatFails_IsCriticalAndAsksForAPerson()
    {
        var reports = UndoneRelease("cannot start");
        reports[^1] = Stack(20, "UPDATE_ROLLBACK_FAILED", "The previous image is gone");

        var finding = Findings(Start.AddMinutes(25), reports).Should().ContainSingle().Subject;

        finding.Severity.Should().Be(OpsFindingSeverity.Critical);
        finding.Explanation.Should().Contain("The previous image is gone").And.Contain("A person must finish the undo");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_FailedReleaseThatNothingUndoes_BecomesCritical()
    {
        EventReport[] failed = [Deployment(0, "IN_PROGRESS", Release), Deployment(10, "FAILED", Release)];

        Findings(Start.AddMinutes(24), failed).Should().ContainSingle().Which.Severity.Should().Be(OpsFindingSeverity.Warning);
        Findings(Start.AddMinutes(25), failed).Should().ContainSingle().Which.Severity.Should().Be(OpsFindingSeverity.Critical);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_NextReleaseThatSucceeds_ClosesTheFinding()
    {
        EventReport[] next = [Deployment(60, "IN_PROGRESS", "ecs-svc/400"), Deployment(65, "COMPLETED", "ecs-svc/400"), Stack(66, "UPDATE_COMPLETE", "")];

        Findings(Start.AddMinutes(61), [.. UndoneRelease("unhealthy"), next[0]]).Should().ContainSingle();
        Findings(Start.AddMinutes(70), [.. UndoneRelease("unhealthy"), .. next]).Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_ReleaseThatRecoversByItself_LeavesNoFinding()
        => Findings(Start.AddMinutes(10), Deployment(0, "IN_PROGRESS", Release), FailedTask(1, Release, MissingSecret), Deployment(5, "COMPLETED", Release))
            .Should().BeEmpty();

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_TaskOfThePreviousReleaseFailsToo_IsReportedBesideTheRelease()
    {
        var lost = FailedTask(3, Previous, MissingSecret);

        var findings = Findings(Start.AddMinutes(25), [Deployment(-60, "COMPLETED", Previous), lost, .. UndoneRelease("cannot start")]);

        findings.Should().HaveCount(2);
        findings.Single(static finding => finding.Rule == ReleaseRule).Explanation.Should().Contain("Tasks of the previous release also stopped");
        findings.Single(static finding => finding.Rule == "ecs-task-start-failed").Explanation.Should().Contain("The service runs with fewer tasks");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_TaskOfAnUnknownDeploymentCannotStart_DoesNotClaimThatTasksAreMissing()
        => Findings(Start.AddMinutes(5), FailedTask(1, Release, MissingSecret)).Should().ContainSingle()
            .Which.Explanation.Should().NotContain("fewer tasks").And.Contain("the previous tasks may still be serving");

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_ReplacementForALostTaskCannotStart_SaysFewerTasksRun()
        => Findings(Start.AddMinutes(65), Deployment(0, "COMPLETED", Release), FailedTask(60, Release, MissingSecret)).Should().ContainSingle()
            .Which.Explanation.Should().Contain("The service runs with fewer tasks until one starts.");

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_UndoneRelease_IsHistoryAfterADay()
        => Findings(Start.AddHours(25), UndoneRelease("cannot start")).Should().ContainSingle().Which.Severity.Should().Be(OpsFindingSeverity.Info);

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_UndoWhoseEndIsNeverReported_BecomesCriticalAndSaysWhereToLook()
    {
        var finding = Findings(Start.AddHours(4), UndoneRelease("cannot start")[..^1]).Should().ContainSingle().Subject;

        finding.Severity.Should().Be(OpsFindingSeverity.Critical);
        finding.Title.Should().Be("A release failed and its undo has not ended");
        finding.Explanation.Should().Contain("Check the stack in CloudFormation").And.NotContain("without your help");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_DeploymentWhoseStartWasNotReported_IsStillOneFinding()
        => Findings(Start.AddMinutes(25), UndoneRelease("cannot start")[1..]).Should().ContainSingle().Which.Rule.Should().Be(ReleaseRule);

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_AlarmLongAfterADeploymentWhoseEndWasNotReported_IsItsOwnFinding()
        => Findings(Start.AddHours(5), Deployment(0, "IN_PROGRESS", Release), ServingAlarm(290, "ALARM"))
            .Should().ContainSingle().Which.Rule.Should().Be("cloudwatch-alarm");

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_TaskOutOfMemoryDuringAReleaseThatCompletes_IsItsOwnFinding()
        => Findings(Start.AddMinutes(10), Deployment(0, "IN_PROGRESS", Release), FailedTask(1, Release, "OutOfMemory"), Deployment(5, "COMPLETED", Release))
            .Should().ContainSingle().Which.Rule.Should().Be("ecs-task-oom");

    internal static EventReport[] UndoneRelease(string cause) =>
    [
        Deployment(0, "IN_PROGRESS", Release),
        .. Trouble(cause),
        Stack(11, "UPDATE_ROLLBACK_IN_PROGRESS", "The following resource(s) failed to update: [Service]."),
        Deployment(12, "IN_PROGRESS", Undo),
        Deployment(15, "COMPLETED", Undo),
        .. cause == "alarm" ? new[] { ServingAlarm(16, "OK") } : [],
        Stack(20, "UPDATE_ROLLBACK_COMPLETE", ""),
    ];

    // In the alarm case ECS reports the deployment as completed one second before CloudFormation undoes it.
    private static EventReport[] Trouble(string cause) => cause switch
    {
        "cannot start" => [FailedTask(1, Release, MissingSecret), FailedTask(4, Release, MissingSecret), FailedTask(7, Release, MissingSecret), Deployment(10, "FAILED", Release)],
        "unhealthy" => [FailedTask(3, Release, FailedHealthChecks), FailedTask(6, Release, FailedHealthChecks), FailedTask(9, Release, FailedHealthChecks), Deployment(10, "FAILED", Release)],
        _ => [ServingAlarm(10, "ALARM"), Deployment(10.9, "COMPLETED", Release)],
    };

    private static EventReport Deployment(double minute, string status, string id)
        => Report("aws.ecs", "ECS Deployment State Change", $$"""{"eventName":"SERVICE_DEPLOYMENT_{{status}}","deploymentId":"{{id}}"}""") with
        { After = TimeSpan.FromMinutes(minute) };

    private static EventReport FailedTask(double minute, string deployment, string reason)
    {
        var stopCode = reason switch
        {
            MissingSecret => "TaskFailedToStart",
            FailedHealthChecks => "ServiceSchedulerInitiated",
            _ => "EssentialContainerExited",
        };
        return Report("aws.ecs", "ECS Task State Change",
            $$"""{"lastStatus":"STOPPED","stopCode":"{{stopCode}}","stoppedReason":"{{reason}}","taskArn":"task-{{minute}}","startedBy":"{{deployment}}","taskDefinitionArn":"arn:aws:ecs:eu-north-1:123456789012:task-definition/server:42","containers":[{"name":"honua"}]}""") with
        { After = TimeSpan.FromMinutes(minute) };
    }

    internal static EventReport ServingAlarm(double minute, string state)
        => Report("aws.cloudwatch", "CloudWatch Alarm State Change",
            $$$$"""{"alarmName":"stack-Target5xx","state":{"value":"{{{{state}}}}"},"configuration":{"metrics":[{"metricStat":{"metric":{"namespace":"AWS/ApplicationELB","name":"HTTPCode_Target_5XX_Count"}}}]}}""") with
        { Resource = "arn:aws:cloudwatch:eu-north-1:123456789012:alarm:stack-Target5xx", After = TimeSpan.FromMinutes(minute) };

    private static EventReport Stack(double minute, string status, string reason)
        => Report("aws.cloudformation", "CloudFormation Stack Status Change", $$$"""{"status-details":{"status":"{{{status}}}","status-reason":"{{{reason}}}"}}""") with
        { Resource = "arn:aws:cloudformation:eu-north-1:123456789012:stack/server/one", After = TimeSpan.FromMinutes(minute) };
}
