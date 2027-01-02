// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Observability.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
public sealed class OpsExternalEventTests
{
    public sealed record MappingCase(string Source, string Type, string Detail)
    {
        public required string Rule { get; init; }
    }

    public static TheoryData<MappingCase> MappingCases => new()
    {
        new("aws.ecs", "ECS Task State Change", "{\"lastStatus\":\"STOPPED\",\"containers\":[{\"exitCode\":137,\"reason\":\"OutOfMemoryError\"}]}") { Rule = "ecs-task-oom" },
        new("aws.ecs", "ECS Task State Change", "{\"lastStatus\":\"STOPPED\",\"stoppedReason\":\"CannotPullContainerError: denied\"}") { Rule = "image-pull-failed" },
        new("aws.ecs", "ECS Task State Change", "{\"lastStatus\":\"STOPPED\",\"stoppedReason\":\"Task failed to start\",\"containers\":[{\"reason\":\"CannotPullContainerError: denied\"}]}") { Rule = "image-pull-failed" },
        new("aws.ecs", "ECS Deployment State Change", "{\"eventName\":\"SERVICE_DEPLOYMENT_FAILED\"}") { Rule = "ecs-deployment-failed" },
        new("aws.ecs", "ECS Deployment State Change", "{\"eventName\":\"SERVICE_DEPLOYMENT_COMPLETED\"}") { Rule = "ecs-deployment-completed" },
        new("aws.backup", "Backup Job State Change", "{\"state\":\"FAILED\"}") { Rule = "backup-job-failed" },
        new("aws.backup", "Copy Job State Change", "{\"state\":\"FAILED\"}") { Rule = "backup-copy-failed" },
        new("aws.rds", "RDS DB Instance Event", "{\"EventCategories\":[\"maintenance\"]}") { Rule = "rds-maintenance" },
        new("aws.batch", "Batch Job State Change", "{\"status\":\"FAILED\"}") { Rule = "gp-job-failed" },
        new("aws.acm", "ACM Certificate Approaching Expiration", "{}") { Rule = "certificate-expiring" },
        new("aws.health", "AWS Health Event", "{}") { Rule = "aws-health-event" },
        new("aws.ce", "Anomaly Detected", "{}") { Rule = "cost-anomaly" },
        new("aws.acm", "ACM Certificate Expired", "{}") { Rule = "certificate-expired" },
        new("aws.acm", "ACM Certificate Renewal Action Required", "{}") { Rule = "certificate-renewal-action-required" },
        new("aws.rds", "RDS DB Instance Event", "{\"EventCategories\":[\"failure\"]}") { Rule = "rds-failure" },
        new("aws.rds", "RDS DB Instance Event", "{\"EventCategories\":[\"availability\"]}") { Rule = "rds-availability" },
        new("aws.cloudwatch", "CloudWatch Alarm State Change", "{\"state\":{\"value\":\"ALARM\"}}") { Rule = "cloudwatch-alarm" },
    };

    [UnitTheory]
    [MemberData(nameof(MappingCases))]
    [Operation(Operations.TestInfrastructure)]
    public void Mapping_HasStableIdentityAndPlainLanguageTemplate(MappingCase scenario)
    {
        var body = Envelope(scenario.Source, scenario.Type, scenario.Detail);
        var finding = OpsExternalEventMapper.Map(body);
        finding.Should().NotBeNull();
        finding!.Rule.Should().Be(scenario.Rule);
        finding.Title.Should().NotBeNullOrWhiteSpace();
        finding.Explanation.Should().NotBeNullOrWhiteSpace();
        finding.Id.Should().Be(OpsExternalEventMapper.Map(body)!.Id);
        finding.RecommendedAction.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("UserInitiated")]
    [InlineData("ServiceSchedulerInitiated")]
    [InlineData("SpotInterruption")]
    [InlineData("TerminationNotice")]
    [Operation(Operations.TestInfrastructure)]
    public void RequestedShutdown_DoesNotProduceCrashFindings(string stopCode)
    {
        var detail = $$"""{"lastStatus":"STOPPED","stopCode":"{{stopCode}}","containers":[{"exitCode":137}]}""";
        var body = Envelope("aws.ecs", "ECS Task State Change", detail);
        var events = Enumerable.Range(0, 3).Select(i => OpsExternalEventMapper.Parse(
            body.Replace("7a92fa24", $"7a92fa2{i}", StringComparison.Ordinal))).ToArray();
        OpsExternalEventMapper.MapRecent(events, DateTimeOffset.Parse("2026-11-14T00:05:00Z", CultureInfo.InvariantCulture))
            .Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void Exit137WithoutMemoryEvidence_IsGenericCrash()
    {
        var body = Envelope("aws.ecs", "ECS Task State Change", """{"lastStatus":"STOPPED","containers":[{"exitCode":137}]}""");
        OpsExternalEventMapper.Map(body)!.Rule.Should().Be("ecs-task-stopped");
    }

    [UnitTheory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("not json")]
    [Operation(Operations.TestInfrastructure)]
    public void MalformedEnvelope_IsRejected(string body)
    {
        var parse = () => OpsExternalEventMapper.Parse(body);
        parse.Should().Throw<JsonException>();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task DuplicateDelivery_PersistsOneEventAndAcknowledgesBothReceipts()
    {
        var store = new MemoryStore();
        var queue = new FakeQueue();
        await using var services = new ServiceCollection().AddSingleton<IOpsExternalEventStore>(store).BuildServiceProvider();
        using var service = CreateService(queue, services);
        var body = Envelope("aws.batch", "Batch Job State Change", "{\"status\":\"FAILED\"}");
        await service.ProcessAsync(new OpsEventQueueMessage("first", body), CancellationToken.None);
        await service.ProcessAsync(new OpsEventQueueMessage("second", body), CancellationToken.None);
        store.Events.Should().HaveCount(1);
        queue.Deleted.Should().Equal("first", "second");
        OpsExternalEventMapper.MapRecent(store.Events.Values.ToArray(), DateTimeOffset.UtcNow).Should().ContainSingle();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task ChangedReplay_DispatchesOriginalDurableEvent()
    {
        var store = new MemoryStore();
        var handler = new CapturingHandler();
        var queue = new FakeQueue();
        await using var services = new ServiceCollection().AddSingleton<IOpsExternalEventStore>(store)
            .AddSingleton<IOpsExternalEventConsumer>(handler).BuildServiceProvider();
        using var service = CreateService(queue, services);
        var original = Envelope("aws.ecs", "ECS Deployment State Change", "{\"eventName\":\"SERVICE_DEPLOYMENT_FAILED\"}");
        await service.ProcessAsync(new OpsEventQueueMessage("first", original), CancellationToken.None);
        var changed = original.Replace("SERVICE_DEPLOYMENT_FAILED", "SERVICE_DEPLOYMENT_COMPLETED", StringComparison.Ordinal);
        await service.ProcessAsync(new OpsEventQueueMessage("replay", changed), CancellationToken.None);
        handler.Events.Should().HaveCount(2).And.OnlyContain(e => e.Body == original);
        queue.Deleted.Should().Equal("first", "replay");
    }

    [UnitTheory]
    [InlineData("task-one")]
    [InlineData("")]
    [Operation(Operations.TestInfrastructure)]
    public void RepeatedTaskOrMissingIdentity_DoesNotCreateCrashLoop(string taskArn)
    {
        var detail = $$"""{"lastStatus":"STOPPED","taskArn":"{{taskArn}}","clusterArn":"cluster","group":"service:server","containers":[{"exitCode":1}]}""";
        var body = Envelope("aws.ecs", "ECS Task State Change", detail);
        var events = Enumerable.Range(0, 3).Select(i => OpsExternalEventMapper.Parse(
            body.Replace("7a92fa24", $"7a92fa2{i}", StringComparison.Ordinal))).ToArray();
        OpsExternalEventMapper.MapRecent(events, DateTimeOffset.Parse("2026-11-14T00:05:00Z", CultureInfo.InvariantCulture))
            .Should().NotContain(f => f.Rule == "ecs-task-crash-loop");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task StoreFailure_DoesNotAcknowledgeMessage()
    {
        var queue = new FakeQueue();
        await using var services = new ServiceCollection().AddSingleton<IOpsExternalEventStore>(new MemoryStore { Fail = true }).BuildServiceProvider();
        using var service = CreateService(queue, services);
        var process = () => service.ProcessAsync(new OpsEventQueueMessage("receipt", Envelope("aws.health", "AWS Health Event", "{}")), CancellationToken.None);
        await process.Should().ThrowAsync<InvalidOperationException>();
        queue.Deleted.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task PoisonMessage_RemainsForQueueRedrive()
    {
        var queue = new FakeQueue();
        await using var services = new ServiceCollection().AddSingleton<IOpsExternalEventStore>(new MemoryStore()).BuildServiceProvider();
        using var service = CreateService(queue, services);
        var process = () => service.ProcessAsync(new OpsEventQueueMessage("poison", "not json"), CancellationToken.None);
        await process.Should().ThrowAsync<JsonException>();
        queue.Deleted.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ThreeDistinctCrashesInFifteenMinutes_CreateCrashLoopFinding()
    {
        var body = Envelope("aws.ecs", "ECS Task State Change", "{\"lastStatus\":\"STOPPED\",\"taskArn\":\"task-0\",\"clusterArn\":\"cluster\",\"group\":\"service:server\",\"containers\":[{\"exitCode\":1}]}");
        var events = Enumerable.Range(0, 3).Select(i => OpsExternalEventMapper.Parse(body.Replace("7a92fa24", $"7a92fa2{i}", StringComparison.Ordinal)
            .Replace("task-0", $"task-{i}", StringComparison.Ordinal))).ToArray();
        var findings = OpsExternalEventMapper.MapRecent(events, DateTimeOffset.Parse("2026-11-14T00:05:00Z", CultureInfo.InvariantCulture));
        findings.Should().ContainSingle(f => f.Rule == "ecs-task-crash-loop" && f.Severity == OpsFindingSeverity.Critical);
        OpsExternalEventMapper.MapRecent(events, DateTimeOffset.Parse("2026-11-14T00:16:00Z", CultureInfo.InvariantCulture))
            .Should().NotContain(f => f.Rule == "ecs-task-crash-loop");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task HandlerFailure_RetriesPersistedEventBeforeAcknowledgment()
    {
        var store = new MemoryStore();
        var handler = new RetryingHandler(store);
        var queue = new FakeQueue();
        await using var services = new ServiceCollection().AddSingleton<IOpsExternalEventStore>(store)
            .AddSingleton<IOpsExternalEventConsumer>(handler).BuildServiceProvider();
        using var service = CreateService(queue, services);
        var body = Envelope("aws.ecs", "ECS Deployment State Change", "{\"eventName\":\"SERVICE_DEPLOYMENT_COMPLETED\"}");
        var process = () => service.ProcessAsync(new OpsEventQueueMessage("first", body), CancellationToken.None);
        await process.Should().ThrowAsync<InvalidOperationException>();
        queue.Deleted.Should().BeEmpty();
        await service.ProcessAsync(new OpsEventQueueMessage("retry", body), CancellationToken.None);
        store.Events.Should().ContainSingle();
        handler.Calls.Should().Be(2);
        queue.Deleted.Should().Equal("retry");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void AlarmRecovery_ClosesEarlierActiveAlarmRegardlessOfDeliveryOrder()
    {
        var alarm = OpsExternalEventMapper.Parse(Envelope("aws.cloudwatch", "CloudWatch Alarm State Change", "{\"state\":{\"value\":\"ALARM\"}}"));
        var recovered = OpsExternalEventMapper.Parse(alarm.Body.Replace("7a92fa24", "8a92fa24", StringComparison.Ordinal)
            .Replace("00:00:00Z", "00:01:00Z", StringComparison.Ordinal).Replace("ALARM", "OK", StringComparison.Ordinal));
        var findings = OpsExternalEventMapper.MapRecent([recovered, alarm], DateTimeOffset.Parse("2026-11-14T00:05:00Z", CultureInfo.InvariantCulture));
        findings.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_NewAlarmsSettlingToOk_CreateNoOpenFinding()
    {
        var created = OpsExternalEventMapper.Parse(Envelope("aws.cloudwatch", "CloudWatch Alarm State Change", "{\"state\":{\"value\":\"INSUFFICIENT_DATA\"}}"));
        var settled = OpsExternalEventMapper.Parse(created.Body.Replace("7a92fa24", "8a92fa24", StringComparison.Ordinal)
            .Replace("00:00:00Z", "00:01:00Z", StringComparison.Ordinal).Replace("INSUFFICIENT_DATA", "OK", StringComparison.Ordinal));
        var recoveredOnly = OpsExternalEventMapper.Parse(settled.Body.Replace("8a92fa24", "9a92fa24", StringComparison.Ordinal)
            .Replace("service/stack/server", "alarm:other", StringComparison.Ordinal));

        var findings = OpsExternalEventMapper.MapRecent([created, settled, recoveredOnly], DateTimeOffset.Parse("2026-11-14T00:05:00Z", CultureInfo.InvariantCulture));

        findings.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void Map_JsonbSeparatorExpansion_DoesNotRejectAcceptedEvent()
    {
        var detail = "{\"status\":\"FAILED\",\"padding\":[" + string.Join(",", Enumerable.Repeat("0", 100000)) + "]}";
        var wire = Envelope("aws.batch", "Batch Job State Change", detail);
        OpsExternalEventMapper.Parse(wire);
        var persisted = wire.Replace(",", ", ", StringComparison.Ordinal);
        System.Text.Encoding.UTF8.GetByteCount(persisted).Should().BeGreaterThan(262144);
        OpsExternalEventMapper.Map(persisted)!.Rule.Should().Be("gp-job-failed");
        var ingest = () => OpsExternalEventMapper.Parse(persisted);
        ingest.Should().Throw<JsonException>();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_CompletedDeployment_RetiresFailureForOnlyThatService()
    {
        var failed = OpsExternalEventMapper.Parse(Envelope("aws.ecs", "ECS Deployment State Change", "{\"eventName\":\"SERVICE_DEPLOYMENT_FAILED\"}"));
        var recovered = OpsExternalEventMapper.Parse(failed.Body.Replace("7a92fa24", "8a92fa24", StringComparison.Ordinal)
            .Replace("00:00:00Z", "00:01:00Z", StringComparison.Ordinal).Replace("SERVICE_DEPLOYMENT_FAILED", "SERVICE_DEPLOYMENT_COMPLETED", StringComparison.Ordinal));
        var other = OpsExternalEventMapper.Parse(failed.Body.Replace("7a92fa24", "9a92fa24", StringComparison.Ordinal)
            .Replace("service/stack/server", "service/stack/other", StringComparison.Ordinal));
        var findings = OpsExternalEventMapper.MapRecent([recovered, other, failed], DateTimeOffset.Parse("2026-11-14T00:05:00Z", CultureInfo.InvariantCulture));
        findings.Should().ContainSingle().Which.Subject.TargetId.Should().EndWith("/other");
        findings.Should().NotContain(f => f.Rule == "ecs-deployment-completed");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_RollbackAfterFailedDeployment_KeepsFailureFindingOpen()
    {
        var failed = OpsExternalEventMapper.Parse(Envelope("aws.ecs", "ECS Deployment State Change", "{\"eventName\":\"SERVICE_DEPLOYMENT_FAILED\"}"));
        var rollback = OpsExternalEventMapper.Parse(failed.Body.Replace("7a92fa24", "8a92fa24", StringComparison.Ordinal)
            .Replace("00:00:00Z", "00:01:00Z", StringComparison.Ordinal).Replace("SERVICE_DEPLOYMENT_FAILED", "SERVICE_DEPLOYMENT_ROLLBACK_COMPLETED", StringComparison.Ordinal));

        var findings = OpsExternalEventMapper.MapRecent([rollback, failed], DateTimeOffset.Parse("2026-11-14T00:05:00Z", CultureInfo.InvariantCulture));

        findings.Should().ContainSingle().Which.Rule.Should().Be("ecs-deployment-failed");
    }

    [UnitTheory]
    [InlineData("UPDATE_ROLLBACK_COMPLETE", "cloudformation-update-rollback", OpsFindingSeverity.Warning)]
    [InlineData("UPDATE_ROLLBACK_FAILED", "cloudformation-update-rollback-failed", OpsFindingSeverity.Critical)]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_CloudFormationRollback_RaisesFindingWithReason(string status, string rule, OpsFindingSeverity severity)
    {
        var detail = $"{{\"status-details\":{{\"status\":\"{status}\",\"status-reason\":\"Health check failed\"}}}}";
        var stackEvent = OpsExternalEventMapper.Parse(Envelope("aws.cloudformation", "CloudFormation Stack Status Change", detail));

        var findings = OpsExternalEventMapper.MapRecent([stackEvent], DateTimeOffset.Parse("2026-11-14T00:05:00Z", CultureInfo.InvariantCulture));

        var finding = findings.Should().ContainSingle().Subject;
        finding.Rule.Should().Be(rule);
        finding.Severity.Should().Be(severity);
        finding.Explanation.Should().Contain("Health check failed");
    }

    [UnitTheory]
    [InlineData("ACM Certificate Expired", OpsFindingSeverity.Critical)]
    [InlineData("ACM Certificate Renewal Action Required", OpsFindingSeverity.Warning)]
    [Operation(Operations.TestInfrastructure)]
    public void Map_SeriousCertificateEvents_AreNotDropped(string type, OpsFindingSeverity severity)
    {
        OpsExternalEventMapper.Map(Envelope("aws.acm", type, "{}"))!.Severity.Should().Be(severity);
    }

    [UnitTheory]
    [InlineData("failure", OpsFindingSeverity.Critical)]
    [InlineData("availability", OpsFindingSeverity.Warning)]
    [Operation(Operations.TestInfrastructure)]
    public void Map_SeriousDatabaseEvents_AreNotDropped(string category, OpsFindingSeverity severity)
    {
        var detail = "{\"EventCategories\":[\"" + category + "\"]}";
        OpsExternalEventMapper.Map(Envelope("aws.rds", "RDS DB Instance Event", detail))!.Severity.Should().Be(severity);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_ClosedHealthEventAndRecoveredDatabase_LeaveNothingToRemindAbout()
    {
        var healthOpen = OpsExternalEventMapper.Parse(Envelope("aws.health", "AWS Health Event",
            "{\"eventArn\":\"arn:aws:health:global::event/one\",\"statusCode\":\"open\"}"));
        var healthClosed = Later(healthOpen, "8a92fa24", "00:30:00Z").Body.Replace("\"open\"", "\"closed\"", StringComparison.Ordinal);
        var failure = OpsExternalEventMapper.Parse(Envelope("aws.rds", "RDS DB Instance Event", "{\"EventCategories\":[\"failure\"]}")
            .Replace("7a92fa24", "6a92fa24", StringComparison.Ordinal));
        var recovered = Later(failure, "5a92fa24", "02:00:00Z").Body.Replace("\"failure\"", "\"recovery\"", StringComparison.Ordinal);
        var now = DateTimeOffset.Parse("2026-11-15T01:00:00Z", CultureInfo.InvariantCulture);

        var findings = OpsExternalEventMapper.MapRecent(
            [healthOpen, OpsExternalEventMapper.Parse(healthClosed), failure, OpsExternalEventMapper.Parse(recovered)], now);

        findings.Should().NotContain(f => f.Severity >= OpsFindingSeverity.Warning);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_DatabaseRecovery_LeavesLowStorageOpen()
    {
        var lowStorage = OpsExternalEventMapper.Parse(Envelope("aws.rds", "RDS DB Instance Event", "{\"EventCategories\":[\"low storage\"]}"));
        var recovered = Later(lowStorage, "5a92fa24", "02:00:00Z").Body.Replace("low storage", "recovery", StringComparison.Ordinal);
        var now = DateTimeOffset.Parse("2026-11-15T01:00:00Z", CultureInfo.InvariantCulture);

        var findings = OpsExternalEventMapper.MapRecent([lowStorage, OpsExternalEventMapper.Parse(recovered)], now);

        findings.Should().ContainSingle(f => f.Rule == "rds-storage" && f.Severity == OpsFindingSeverity.Critical);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_OneTimeEvents_BecomeInformationAfterADay()
    {
        var health = OpsExternalEventMapper.Parse(Envelope("aws.health", "AWS Health Event", "{\"eventArn\":\"arn:aws:health:global::event/two\"}"));
        var update = Later(health, "8a92fa24", "00:10:00Z");
        var backup = OpsExternalEventMapper.Parse(Envelope("aws.backup", "Backup Job State Change", "{\"state\":\"FAILED\"}")
            .Replace("7a92fa24", "6a92fa24", StringComparison.Ordinal));
        var start = DateTimeOffset.Parse("2026-11-14T00:30:00Z", CultureInfo.InvariantCulture);

        var fresh = OpsExternalEventMapper.MapRecent([health, update, backup], start);
        var aged = OpsExternalEventMapper.MapRecent([health, update, backup], start.AddDays(1));

        fresh.Should().HaveCount(2).And.OnlyContain(f => f.Severity == OpsFindingSeverity.Warning);
        fresh.Single(f => f.Rule == "aws-health-event").Id.Should().Be(OpsExternalEventMapper.Map(health.Body)!.Id);
        aged.Should().HaveCount(2).And.OnlyContain(f => f.Severity == OpsFindingSeverity.Info);
    }

    private const string CostAnomalyDetail = """
        {"anomalyId":"5e1c9f0a-anomaly","anomalyStartDate":"2026-12-08T00:00:00Z","anomalyEndDate":"2026-12-09T00:00:00Z",
         "impact":{"totalActualSpend":412.5,"totalExpectedSpend":120,"totalImpact":292.5,"totalImpactPercentage":243.75},
         "rootCauses":[{"service":"Amazon Elastic Container Service","region":"eu-north-1","usageType":"Fargate-vCPU-Hours"}]}
        """;

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_SameCostAnomalyReportedTwice_IsOneFindingFirstSeen()
    {
        var first = OpsExternalEventMapper.Parse(Envelope("aws.ce", "Anomaly Detected", CostAnomalyDetail));
        var repeat = Later(first, "8a92fa24", "00:00:29Z");

        var findings = OpsExternalEventMapper.MapRecent([repeat, first], first.OccurredAt.AddMinutes(5));

        findings.Should().ContainSingle(f => f.Rule == "cost-anomaly")
            .Which.DetectedAt.Should().Be(first.OccurredAt);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void MapRecent_CostAnomalyStillReportedWithinADay_StaysActionableAndKeepsFirstSeen()
    {
        var first = OpsExternalEventMapper.Parse(Envelope("aws.ce", "Anomaly Detected", CostAnomalyDetail));
        var latest = Later(first, "8a92fa24", "23:00:00Z");

        var findings = OpsExternalEventMapper.MapRecent([first, latest], first.OccurredAt.AddHours(25));

        var finding = findings.Should().ContainSingle(f => f.Rule == "cost-anomaly").Which;
        finding.Severity.Should().Be(OpsFindingSeverity.Warning);
        finding.DetectedAt.Should().Be(first.OccurredAt);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void Map_CostAnomaly_NamesServiceImpactAndWindow()
    {
        var finding = OpsExternalEventMapper.Map(Envelope("aws.ce", "Anomaly Detected", CostAnomalyDetail))!;

        finding.Subject.TargetId.Should().Be("Amazon Elastic Container Service");
        finding.Explanation.Should().Contain("Amazon Elastic Container Service").And.Contain("eu-north-1")
            .And.Contain("412.50").And.Contain("120.00").And.Contain("292.50")
            .And.Contain("2026-12-08").And.Contain("2026-12-09");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void Map_CostAnomalyWithoutDetail_SaysWhatToCheck()
    {
        var finding = OpsExternalEventMapper.Map(Envelope("aws.ce", "Anomaly Detected", """{"anomalyId":"5e1c9f0a-anomaly"}"""))!;

        finding.Explanation.Should().Contain("5e1c9f0a-anomaly").And.Contain("Cost Anomaly Detection")
            .And.Contain("no service, amount or time window");
    }

    private static OpsExternalEvent Later(OpsExternalEvent original, string idPrefix, string time)
        => OpsExternalEventMapper.Parse(original.Body.Replace(original.Id[..8], idPrefix, StringComparison.Ordinal)
            .Replace(original.OccurredAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "Z", time, StringComparison.Ordinal));

    private sealed class CapturingHandler : IOpsExternalEventConsumer
    {
        internal List<OpsExternalEvent> Events { get; } = [];
        public Task HandleAsync(OpsExternalEvent externalEvent, CancellationToken cancellationToken)
        {
            Events.Add(externalEvent);
            return Task.CompletedTask;
        }
    }

    private sealed class RetryingHandler(MemoryStore store) : IOpsExternalEventConsumer
    {
        internal int Calls { get; private set; }
        public Task HandleAsync(OpsExternalEvent externalEvent, CancellationToken cancellationToken)
        {
            store.Events.Should().ContainKey(externalEvent.Id);
            if (++Calls == 1)
            {
                throw new InvalidOperationException("Handler temporarily unavailable");
            }

            return Task.CompletedTask;
        }
    }

    private static OpsEventIngestionService CreateService(FakeQueue queue, ServiceProvider services) =>
        new(queue, services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OpsEventIngestionService>.Instance);

    private sealed class MemoryStore : IOpsExternalEventStore
    {
        internal Dictionary<string, OpsExternalEvent> Events { get; } = new(StringComparer.Ordinal);
        internal bool Fail { get; init; }

        public Task<OpsExternalEvent> AppendAsync(OpsExternalEvent externalEvent, CancellationToken cancellationToken = default)
        {
            if (Fail)
            {
                throw new InvalidOperationException("Database unavailable");
            }

            Events.TryAdd(externalEvent.Id, externalEvent);
            return Task.FromResult(Events[externalEvent.Id]);
        }

        public Task<IReadOnlyList<OpsExternalEvent>> ReadRecentAsync(OpsExternalEventQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpsExternalEvent>>(Events.Values.Where(e => e.OccurredAt >= query.Since).ToArray());

        public Task<OpsStoredEventPage> ListStoredAsync(OpsStoredEventQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new OpsStoredEventPage([], null));

        public Task<IReadOnlyList<OpsExternalEvent>> ReadUnchangedConditionsAsync(DateTimeOffset unchangedSince, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OpsExternalEvent>>([]);
    }

    private sealed class FakeQueue : IOpsEventQueueClient
    {
        internal List<string> Deleted { get; } = [];
        public Task<IReadOnlyList<OpsEventQueueMessage>> ReceiveAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<OpsEventQueueMessage>>([]);
        public Task DeleteAsync(string receiptHandle, CancellationToken cancellationToken)
        {
            Deleted.Add(receiptHandle);
            return Task.CompletedTask;
        }
    }

    internal static string Envelope(string source, string type, string detail) =>
        $$"""{"id":"7a92fa24-ff98-4aaa-a495-952e7802d201","source":"{{source}}","detail-type":"{{type}}","time":"2026-11-14T00:00:00Z","resources":["arn:aws:ecs:eu-north-1:123456789012:service/stack/server"],"detail":{{detail}}} """;
}
