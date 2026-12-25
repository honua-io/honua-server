// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Observability.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using static Honua.Server.Tests.Features.Infrastructure.Monitoring.OpsExternalEventResourceConditionTests;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed class OpsPlatformEventFindingsTests
{
    private const string TaskEvent = "ECS Task State Change";
    private const string UnhealthyTarget = "Task failed ELB health checks in (target-group arn:aws:elasticloadbalancing:eu-north-1:123456789012:targetgroup/server/1)";
    private const string ErrorExit = """{"lastStatus":"STOPPED","stopCode":"EssentialContainerExited","stoppedReason":"Essential container in task exited","taskArn":"TASK","containers":[{"name":"honua","exitCode":139}]}""";

    [UnitTheory]
    [InlineData(TaskEvent, ErrorExit, "Essential container in task exited; container honua: exit code 139")]
    [InlineData(TaskEvent, """{"lastStatus":"STOPPED","containers":[{"name":"honua","exitCode":137,"reason":"OutOfMemoryError: container killed due to memory usage"}]}""", "container honua: exit code 137, OutOfMemoryError: container killed due to memory usage")]
    [InlineData(TaskEvent, """{"lastStatus":"STOPPED","stoppedReason":"CannotPullContainerError: manifest unknown"}""", "CannotPullContainerError: manifest unknown")]
    [InlineData("ECS Deployment State Change", """{"eventName":"SERVICE_DEPLOYMENT_FAILED","reason":"ECS deployment circuit breaker: task failed to start."}""", "ECS deployment circuit breaker: task failed to start.")]
    [InlineData("Batch Job State Change", """{"status":"FAILED","statusReason":"Host EC2 terminated","container":{"exitCode":1,"reason":"killed"}}""", "Host EC2 terminated; container: exit code 1, killed")]
    [InlineData("Backup Job State Change", """{"state":"FAILED","statusMessage":"The backup vault does not exist"}""", "The backup vault does not exist")]
    [InlineData("RDS DB Instance Event", """{"EventCategories":["failure"],"Message":"The DB instance has invalid parameters"}""", "The DB instance has invalid parameters")]
    [InlineData("CloudWatch Alarm State Change", """{"state":{"value":"ALARM","reason":"Threshold Crossed: 3 datapoints"}}""", "Threshold Crossed: 3 datapoints")]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_EventWithAReason_ShowsTheReason(string type, string detail, string reason)
        => Findings(Start.AddMinutes(1), Report(SourceOf(type), type, detail))
            .Should().ContainSingle().Which.Explanation.Should().Contain($"AWS reported: {reason}");

    private static string SourceOf(string type) => type.Split(' ')[0] switch
    {
        "ECS" => "aws.ecs",
        "Batch" => "aws.batch",
        "Backup" => "aws.backup",
        "RDS" => "aws.rds",
        _ => "aws.cloudwatch",
    };

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_ReasonWithACredentialOrOfAnyLength_IsRedactedOnOneShortLine()
    {
        var detail = """{"lastStatus":"STOPPED","containers":[{"exitCode":1}],"stoppedReason":"bad setting\nHost=db;Password=hunter2; PADDING"}"""
            .Replace("PADDING", new string('x', 4000), StringComparison.Ordinal);

        var explanation = Findings(Start.AddMinutes(1), Report("aws.ecs", TaskEvent, detail)).Should().ContainSingle().Which.Explanation;

        explanation.Should().Contain("bad setting Host=db;Password=").And.NotContain("hunter2").And.NotContain("\n");
        explanation.Length.Should().BeLessThan(800);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_LongReason_IsNeverCutInsideACharacter()
    {
        for (var padding = 480; padding < 500; padding++)
        {
            var detail = $$"""{"state":"FAILED","statusMessage":"{{new string('x', padding)}}{{string.Concat(Enumerable.Repeat("🗺", 20))}}"}""";

            var explanation = Findings(Start.AddMinutes(1), Report("aws.backup", "Backup Job State Change", detail)).Single().Explanation;

            explanation.EnumerateRunes().Should().NotContain(Rune.ReplacementChar);
        }
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_AlarmNameAndDescriptionWithACredential_AreRedacted()
    {
        const string detail = """{"alarmName":"stack Password=hunter2;","state":{"value":"ALARM"},"configuration":{"description":"Watches Host=db;Password=hunter3; for errors"}}""";

        var finding = Findings(Start.AddMinutes(1), Report("aws.cloudwatch", "CloudWatch Alarm State Change", detail)).Should().ContainSingle().Subject;

        finding.Title.Should().Contain("Alarm stack Password=").And.NotContain("hunter");
        finding.Explanation.Should().Contain("Watches Host=db;Password=").And.NotContain("hunter");
    }

    [UnitTheory]
    [InlineData("Watches the queue")]
    [InlineData("Watches the queue.")]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_AlarmDescription_EndsBeforeTheNextSentence(string description)
    {
        var detail = $$$"""{"state":{"value":"ALARM"},"configuration":{"description":"{{{description}}}"}}""";

        Findings(Start.AddMinutes(1), Report("aws.cloudwatch", "CloudWatch Alarm State Change", detail))
            .Should().ContainSingle().Which.Explanation.Should().Contain("description: Watches the queue. Review");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_TwoActiveAlarms_NameTheAlarmAndSayWhatItWatches()
    {
        var storage = Report("aws.cloudwatch", "CloudWatch Alarm State Change",
            """{"alarmName":"stack-ops-DatabaseStorage","state":{"value":"ALARM"},"configuration":{"description":"Database storage is nearly full."}}""") with
        { Resource = "arn:aws:cloudwatch:eu-north-1:123456789012:alarm:stack-ops-DatabaseStorage" };
        var silent = Report("aws.cloudwatch", "CloudWatch Alarm State Change",
            """{"alarmName":"stack-ops-QueueAge","state":{"value":"INSUFFICIENT_DATA"}}""") with
        { Resource = "arn:aws:cloudwatch:eu-north-1:123456789012:alarm:stack-ops-QueueAge" };

        var findings = Findings(Start.AddMinutes(1), storage, silent);

        findings.Should().HaveCount(2);
        findings.Should().ContainSingle(f => f.Title.Contains("stack-ops-DatabaseStorage") && f.Explanation.Contains("Database storage is nearly full."));
        findings.Should().ContainSingle(f => f.Title.Contains("stack-ops-QueueAge"));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_TaskThatCannotStart_IsReportedWithItsReasonAndCountsAsACrash()
    {
        const string detail = """{"lastStatus":"STOPPED","stopCode":"TaskFailedToStart","stoppedReason":"ResourceInitializationError: unable to pull secrets","taskArn":"TASK","containers":[{"name":"honua"}]}""";

        Findings(Start.AddMinutes(1), StoppedTask(detail, "one")).Should().ContainSingle(f =>
            f.Rule == "ecs-task-start-failed" && f.Severity == OpsFindingSeverity.Warning && f.Explanation.Contains("unable to pull secrets"));
        Findings(Start.AddMinutes(3), StoppedTasks(detail, count: 3, apart: TimeSpan.FromMinutes(1)))
            .Should().ContainSingle(f => f.Rule == "ecs-task-crash-loop" && f.Explanation.Contains("unable to pull secrets"));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_CrashesOfOneService_AreOneFindingWithACountAndTheLatestReason()
    {
        var first = StoppedTask(ErrorExit, "one");
        var second = StoppedTask(ErrorExit.Replace("139", "134", StringComparison.Ordinal), "two") with { After = TimeSpan.FromHours(1) };
        var otherService = StoppedTask(ErrorExit, "three") with { Resource = "arn:aws:ecs:eu-north-1:123456789012:service/stack/other" };

        var findings = Findings(Start.AddHours(1), first, second, otherService);

        findings.Should().HaveCount(2);
        var repeated = findings.Single(f => f.Subject.TargetId == first.Resource);
        repeated.Id.Should().Be(Findings(Start, first).Single().Id);
        repeated.DetectedAt.Should().Be(Start);
        repeated.Explanation.Should().Contain("2 tasks").And.Contain("exit code 134").And.NotContain("exit code 139");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_CrashLoop_HoldsTheFindingsOfItsTasks()
    {
        var crashes = StoppedTasks(ErrorExit, count: 3, apart: TimeSpan.FromMinutes(1));

        Findings(Start.AddMinutes(3), crashes).Should().ContainSingle().Which.Rule.Should().Be("ecs-task-crash-loop");
        Findings(Start.AddHours(1), crashes).Should().ContainSingle().Which.Rule.Should().Be("ecs-task-stopped");
    }

    [UnitTheory]
    [InlineData("ServiceSchedulerInitiated", UnhealthyTarget)]
    [InlineData("ServiceSchedulerInitiated", "Task failed container health checks")]
    [InlineData("EssentialContainerExited", UnhealthyTarget)]
    [InlineData("", UnhealthyTarget)]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_TasksRepeatedlyReplacedAfterFailedHealthChecks_AreOneFinding(string stopCode, string reason)
    {
        var detail = $$"""{"lastStatus":"STOPPED","stopCode":"{{stopCode}}","stoppedReason":"{{reason}}","taskArn":"TASK","containers":[{"name":"honua","exitCode":137}]}""";
        var replaced = StoppedTasks(detail, count: 3, apart: TimeSpan.FromMinutes(5));

        Findings(Start.AddMinutes(1), replaced[0]).Should().BeEmpty();
        Findings(Start.AddMinutes(1), replaced[0], replaced[0]).Should().BeEmpty("one task may be reported twice");
        var finding = Findings(Start.AddMinutes(11), replaced).Should().ContainSingle().Subject;
        finding.Rule.Should().Be("ecs-task-unhealthy");
        finding.Severity.Should().Be(OpsFindingSeverity.Warning);
        finding.Explanation.Should().Contain("3 tasks").And.Contain(reason);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_ReplacementsMoreThanADayApart_AreNotReported()
    {
        var detail = $$"""{"lastStatus":"STOPPED","stopCode":"ServiceSchedulerInitiated","stoppedReason":"{{UnhealthyTarget}}","taskArn":"TASK"}""";

        Findings(Start.AddDays(3), StoppedTasks(detail, count: 3, apart: TimeSpan.FromHours(25))).Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_DeploymentsAndScaleIn_RaiseNothing()
    {
        const string detail = """{"lastStatus":"STOPPED","stopCode":"ServiceSchedulerInitiated","stoppedReason":"Scaling activity initiated by (deployment ecs-svc/6072597177557303032)","taskArn":"TASK","containers":[{"name":"honua","exitCode":143}]}""";

        Findings(Start.AddMinutes(5), StoppedTasks(detail, count: 5, apart: TimeSpan.FromMinutes(1))).Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("RDS-EVENT-0219", "failure")]
    [InlineData("RDS-EVENT-0220", "failure")]
    [InlineData("RDS-EVENT-0237", "failure")]
    [InlineData("RDS-EVENT-0420", "failure")]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_DatabaseEventThatNeedsNoAction_IsNotActionable(string eventId, string category)
        => Findings(Start.AddMinutes(1), DatabaseEvent(eventId, category)).Should().NotContain(f => f.Severity > OpsFindingSeverity.Info);

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_DatabaseLosesItsKey_IsCriticalUntilTheKeyIsAccessibleAgain()
    {
        var losing = DatabaseEvent("RDS-EVENT-0418", "failure");
        var lost = DatabaseEvent("RDS-EVENT-0419", "availability") with { After = TimeSpan.FromHours(1) };
        var restored = DatabaseEvent("RDS-EVENT-0420", "failure") with { After = TimeSpan.FromHours(2) };

        Findings(Start.AddHours(1), losing, lost).Should().ContainSingle(f =>
            f.Rule == "rds-key-inaccessible" && f.Severity == OpsFindingSeverity.Critical);
        Findings(Start.AddHours(3), losing, lost, restored).Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("""{"status":"FAILED","isCancelled":true,"statusReason":"no longer needed"}""")]
    [InlineData("""{"status":"FAILED","statusReason":"Cancelled by Honua control plane"}""")]
    [InlineData("""{"status":"FAILED","statusReason":"Host EC2 terminated","container":{"environment":[{"name":"HONUA_OPERATION_ID","value":"job-1"}]}}""")]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_CancelledOrServerSubmittedBatchJob_IsLeftToTheFailedJobsFinding(string detail)
        => Findings(Start.AddMinutes(1), Report("aws.batch", "Batch Job State Change", detail)).Should().BeEmpty();

    private static EventReport DatabaseEvent(string eventId, string category)
        => Report("aws.rds", "RDS DB Instance Event", $$"""{"EventCategories":["{{category}}"],"EventID":"{{eventId}}"}""") with
        { Resource = "arn:aws:rds:eu-north-1:123456789012:db:honua" };

    private static EventReport StoppedTask(string detail, string task)
        => Report("aws.ecs", TaskEvent, detail.Replace("TASK", task, StringComparison.Ordinal));

    private static EventReport[] StoppedTasks(string detail, int count, TimeSpan apart)
        => [.. Enumerable.Range(0, count).Select(index => StoppedTask(detail, $"task-{index}") with { After = apart * index })];
}
