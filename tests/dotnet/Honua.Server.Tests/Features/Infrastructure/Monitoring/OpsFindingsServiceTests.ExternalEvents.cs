// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Db.Postgres.Features.Observability;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed partial class OpsFindingsServiceTests
{
    private const string WatchdogObservation =
        """{"source":"honua.watchdog","detail-type":"Honua watchdog observation","detail":{"schemaVersion":1}}""";

    private const string FinishedBatchJob =
        """{"source":"aws.batch","detail-type":"Batch Job State Change","detail":{"status":"SUCCEEDED"}}""";

    private const string FailedBatchJob =
        """{"source":"aws.batch","detail-type":"Batch Job State Change","detail":{"status":"FAILED"}}""";

    private const string ActiveAlarm =
        """{"source":"aws.cloudwatch","detail-type":"CloudWatch Alarm State Change","detail":{"state":{"value":"ALARM"}}}""";

    private const string OtherActiveAlarm =
        """{"source":"aws.cloudwatch","detail-type":"CloudWatch Alarm State Change","resources":["arn:other-alarm"],"detail":{"state":{"value":"ALARM"}}}""";

    private const string LowDatabaseStorage =
        """{"source":"aws.rds","detail-type":"RDS DB Instance Event","detail":{"EventCategories":["low storage"]}}""";

    private const string DatabaseStorageExtended =
        """{"source":"aws.rds","detail-type":"RDS DB Instance Event","detail":{"EventCategories":["configuration change"],"EventID":"RDS-EVENT-0017"}}""";

    private const string CertificateExpired =
        """{"source":"aws.acm","detail-type":"ACM Certificate Expired","detail":{}}""";

    private const string CertificateAvailable =
        """{"source":"aws.acm","detail-type":"ACM Certificate Available","detail":{}}""";

    private static string DatabaseKeyEvent(string eventId)
        => $$$"""{"source":"aws.rds","detail-type":"RDS DB Instance Event","detail":{"EventCategories":["failure"],"EventID":"{{{eventId}}}"}}""";

    [IntegrationTheory]
    [InlineData(WatchdogObservation)]
    [InlineData(FinishedBatchJob)]
    [Operation(Operations.TestInfrastructure)]
    public Task Evaluate_AlarmOlderThanManyEventsWithoutFindings_KeepsTheAlarmAndCompleteEvidence(string laterEvent)
        => WithExternalEventStoreAsync(async database =>
        {
            await database.SeedAsync(ActiveAlarm, count: 1, age: TimeSpan.FromDays(5));
            await database.SeedAsync(laterEvent, count: 2500, age: TimeSpan.FromDays(4));

            var evaluation = await EvaluateExternalEventsAsync(database.Store);

            Assert.Contains(evaluation.Findings, finding => finding.Rule == "cloudwatch-alarm");
            Assert.Equal(EvidencePostureVocabulary.Completeness.Complete, ExternalEventCompleteness(evaluation));
        });

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public Task Evaluate_ConditionsFixedAfterManyHeartbeats_ClosesThemAndKeepsTheActiveAlarm()
        => WithExternalEventStoreAsync(async database =>
        {
            foreach (var problem in new[] { ActiveAlarm, LowDatabaseStorage, CertificateExpired })
            {
                await database.SeedAsync(problem, count: 1, age: TimeSpan.FromDays(5));
            }

            await database.SeedAsync(WatchdogObservation, count: 2500, age: TimeSpan.FromDays(4));
            var whileBroken = await EvaluateExternalEventsAsync(database.Store);
            await database.SeedAsync(DatabaseStorageExtended, count: 1, age: TimeSpan.FromDays(1));
            await database.SeedAsync(CertificateAvailable, count: 1, age: TimeSpan.FromDays(1));
            var onceFixed = await EvaluateExternalEventsAsync(database.Store);

            Assert.Equal(["certificate-expired", "cloudwatch-alarm", "rds-storage"], ExternalEventRules(whileBroken));
            Assert.Equal(["cloudwatch-alarm"], ExternalEventRules(onceFixed));
        });

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public Task Evaluate_AlarmUnchangedLongerThanTheEventWindow_StaysOpenUntilItRecovers()
        => WithExternalEventStoreAsync(async database =>
        {
            await database.SeedAsync(ActiveAlarm, count: 1, age: TimeSpan.FromDays(40));
            await database.SeedAsync(OtherActiveAlarm, count: 1, age: TimeSpan.FromDays(30));
            await database.SeedAsync(FailedBatchJob, count: 1, age: TimeSpan.FromDays(40));
            await database.Store.AppendAsync(new OpsExternalEvent("later", DateTimeOffset.UtcNow, WatchdogObservation));
            var whileActive = await EvaluateExternalEventsAsync(database.Store);
            await database.SeedAsync(ActiveAlarm.Replace("ALARM", "OK", StringComparison.Ordinal), count: 1, age: TimeSpan.FromDays(20));
            var onceOneRecovered = await EvaluateExternalEventsAsync(database.Store);

            Assert.Equal(["cloudwatch-alarm", "cloudwatch-alarm"], ExternalEventRules(whileActive));
            Assert.Equal(EvidencePostureVocabulary.Completeness.Complete, ExternalEventCompleteness(whileActive));
            Assert.Equal("arn:other-alarm", Assert.Single(onceOneRecovered.Findings, f => f.Rule == "cloudwatch-alarm").Subject.TargetId);
        });

    [IntegrationTheory]
    [InlineData(OpsDatabaseKeyEventIds.LosingAccess, OpsDatabaseKeyEventIds.Accessible)]
    [InlineData(OpsDatabaseKeyEventIds.Inaccessible, OpsDatabaseKeyEventIds.Accessible)]
    [InlineData(OpsDatabaseKeyEventIds.Inaccessible, OpsDatabaseKeyEventIds.DatabaseDeleted)]
    [Operation(Operations.TestInfrastructure)]
    public Task Evaluate_DatabaseKeyLostLongerThanTheEventWindow_StaysOpenUntilItIsAccessibleOrTheDatabaseIsDeleted(string lost, string closing)
        => WithExternalEventStoreAsync(async database =>
        {
            await database.SeedAsync(DatabaseKeyEvent(lost), count: 1, age: TimeSpan.FromDays(40));
            await database.SeedAsync(LowDatabaseStorage, count: 1, age: TimeSpan.FromDays(30));
            await database.Store.AppendAsync(new OpsExternalEvent("later", DateTimeOffset.UtcNow, WatchdogObservation));
            var whileLost = await EvaluateExternalEventsAsync(database.Store);
            await database.SeedAsync(DatabaseKeyEvent(closing), count: 1, age: TimeSpan.FromDays(20));
            var onceClosed = await EvaluateExternalEventsAsync(database.Store);

            Assert.Equal(["rds-key-inaccessible"], ExternalEventRules(whileLost));
            Assert.Empty(ExternalEventRules(onceClosed));
        });

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public Task Evaluate_FailedDeployment_ShowsItsReasonInTheInboxAndTheNotice()
        => WithExternalEventStoreAsync(async database =>
        {
            const string reason = "ECS deployment circuit breaker: tasks failed to start.";
            await database.SeedAsync(
                $$$"""{"source":"aws.ecs","detail-type":"ECS Deployment State Change","detail":{"eventName":"SERVICE_DEPLOYMENT_FAILED","reason":"{{{reason}}}"}}""",
                count: 1, age: TimeSpan.FromMinutes(5));

            var finding = Assert.Single((await EvaluateExternalEventsAsync(database.Store)).Findings, f => f.Rule == "ecs-deployment-failed");
            var schedule = new OpsNotificationSchedule
            {
                Source = "finding",
                SubjectId = finding.Id,
                EpisodeId = Guid.NewGuid(),
                FirstSeenAt = finding.DetectedAt,
                Severity = finding.Severity,
                NoticeNumber = 0,
                Revision = 1,
            };

            Assert.Contains(reason, OpsFindingResponseMapper.Map(finding).Explanation, StringComparison.Ordinal);
            Assert.Contains(reason, OpsReminderNotices.ForFinding(schedule, finding).Body, StringComparison.Ordinal);
        });

    [IntegrationTest]
    [Operation(Operations.TestInfrastructure)]
    public Task Evaluate_MoreReportableEventsThanOnePassKeeps_PublishesPartialEvidence()
        => WithExternalEventStoreAsync(async database =>
        {
            await database.SeedAsync(ActiveAlarm, count: 1, age: TimeSpan.FromDays(5));
            await database.SeedAsync(FailedBatchJob, count: 10_000, age: TimeSpan.FromDays(4));

            var evaluation = await EvaluateExternalEventsAsync(database.Store);

            Assert.Equal(EvidencePostureVocabulary.Completeness.Partial, ExternalEventCompleteness(evaluation));
        });

    private static Task<OpsFindingsEvaluation> EvaluateExternalEventsAsync(IOpsExternalEventStore store)
        => new OpsFindingsService(
            new StaticOptionsMonitor<OpsFindingsOptions>(new OpsFindingsOptions()),
            new StaticOptionsMonitor<ControlPlaneOptions>(new ControlPlaneOptions()),
            new FakeAlertDispatchHealth(), new FakeDeployPreflightProbe(BuildDeploySnapshot()),
            extendedSignals: new OpsFindingsExtendedSignals { ExternalEventStore = store }).EvaluateWithEvidenceAsync();

    private static IEnumerable<string> ExternalEventRules(OpsFindingsEvaluation evaluation)
        => evaluation.Findings
            .Where(finding => finding.EvidenceRefs.Any(reference => reference.StartsWith("aws-event:", StringComparison.Ordinal)))
            .Select(finding => finding.Rule).Order(StringComparer.Ordinal);

    private static string ExternalEventCompleteness(OpsFindingsEvaluation evaluation)
        => Assert.Single(evaluation.Posture.Sources,
            source => source.SourceId == EvidencePostureVocabulary.SourceIds.FindingsExternalEvents).Completeness;

    private static async Task WithExternalEventStoreAsync(Func<ExternalEventDatabase, Task> test)
    {
        var fixture = new PostgresFixture();
        await fixture.InitializeAsync();
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(OpsFindingsServiceTests));
        try
        {
            var migration = await File.ReadAllTextAsync(
                RepositoryPaths.Resolve("src", "Honua.Server", "Migrations", "161_CreateOpsExternalEvents.sql"));
            await using (var command = fixture.DataSource.CreateCommand(
                migration.Replace("$HonuaSchema$", $"\"{schema}\"", StringComparison.Ordinal)))
            {
                await command.ExecuteNonQueryAsync();
            }

            await test(new ExternalEventDatabase(fixture, schema));
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
            await fixture.DisposeAsync();
        }
    }

    private sealed class ExternalEventDatabase(PostgresFixture fixture, string schema)
    {
        public PostgresOpsExternalEventStore Store { get; } = new(
            new TestDatabaseConnectionProvider(fixture.DataSource, () => schema), schema);

        public async Task SeedAsync(string envelope, int count, TimeSpan age)
        {
            await using var command = fixture.DataSource.CreateCommand($"""
                INSERT INTO "{schema}".ops_external_events (event_id, occurred_at, received_at, body)
                SELECT id, occurred_at, occurred_at, jsonb_build_object('resources', jsonb_build_array('arn:test')) || @envelope::jsonb || jsonb_build_object('id', id, 'time', occurred_at)
                FROM (
                    SELECT gen_random_uuid()::text AS id, now() - @age + make_interval(secs => number) AS occurred_at
                    FROM generate_series(1, @count) AS number
                ) AS seeded
                """);
            command.Parameters.AddWithValue("envelope", envelope);
            command.Parameters.AddWithValue("age", age);
            command.Parameters.AddWithValue("count", count);
            await command.ExecuteNonQueryAsync();
        }
    }
}
