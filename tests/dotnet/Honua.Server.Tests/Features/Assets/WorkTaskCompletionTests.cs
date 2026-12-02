// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Assets;
using Honua.Core.Features.Forms.Packages;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Assets;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
public sealed partial class WorkTaskCompletionTests : IAsyncLifetime
{
    private const string TasksPath = "/api/v1/tasks";

    private static readonly DateTimeOffset Earlier = new(2026, 10, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Later = new(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);

    private readonly WebAppFixture _fixture = new();
    private Guid _profileId;
    private IReadOnlyList<(string AssetId, double X)> _assets = [];
    private WorkTaskFormReference _form = null!;

    public async Task InitializeAsync()
    {
        await _fixture.ConfigureServices(ConfigureWritebackHooks).InitializeAsync();
        await AssetTestData.ResetAsync(_fixture);
        _form = await AssetTestData.PublishFormAsync(_fixture);
        _assets = await AssetTestData.DiscoverAssetsAsync(_fixture);
        _profileId = await AssetTestData.CreateActiveProfileAsync(_fixture, _form);
    }

    public async Task DisposeAsync()
    {
        foreach (var table in new[] { "asset_inspections", "asset_summaries", "features", "work_tasks", "work_task_history", "asset_command_receipts", "feature_change_outbox" })
        {
            await AssetTestData.ExecuteAsync(_fixture, $"DROP TRIGGER IF EXISTS fail_completion_write ON {CompletionFaultTable(table)}");
        }

        await AssetTestData.ResetAsync(_fixture);
        await _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_Inspection_WritesRecordAndSummaryOnceAcrossReplays()
    {
        var taskId = await StartedInspectionAsync(_assets[0].AssetId);
        var request = Completion(expectedVersion: 3, Later, condition: 2);

        var completed = await CompleteAsync(taskId, request);
        var replay = await CompleteAsync(taskId, request);

        completed.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await AssetTestData.ReadJsonAsync(completed);
        body["task"]!["status"]!.GetValue<string>().Should().Be(WorkTaskStatus.Completed);
        body["inspectionId"].Should().NotBeNull();
        (await AssetTestData.ReadJsonAsync(replay))["outcome"]!.GetValue<string>().Should().Be(AssetCommandOutcome.Duplicate);
        (await AssetTestData.CountAsync(_fixture, "asset_inspections")).Should().Be(1);
        (await SummaryAsync(_assets[0].AssetId)).Should().Be((2, 1L));
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_OlderObservationArrivesLate_DoesNotRegressTheSummary()
    {
        var newer = await StartedInspectionAsync(_assets[1].AssetId);
        var older = await StartedInspectionAsync(_assets[1].AssetId);

        (await CompleteAsync(newer, Completion(3, Later, condition: 4))).StatusCode.Should().Be(HttpStatusCode.OK);
        var late = await CompleteAsync(older, Completion(3, Earlier, condition: 1) with { SummaryRevision = 0 });

        late.StatusCode.Should().Be(HttpStatusCode.OK);
        (await AssetTestData.CountAsync(_fixture, "asset_inspections")).Should().Be(2);
        (await SummaryAsync(_assets[1].AssetId)).Should().Be((4, 1L));
    }

    // The record insert comes first; a failure at each later write must leave none of the completion behind.
    [IntegrationTheory]
    [InlineData("asset_summaries", "")]
    [InlineData("work_task_history", "WHEN (NEW.action = 'complete')")]
    [InlineData("asset_command_receipts", "WHEN (NEW.action = 'complete')")]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_LaterWriteFails_RollsBackEveryRecord(string table, string when)
    {
        var taskId = await StartedInspectionAsync(_assets[2].AssetId);
        await AssetTestData.ExecuteAsync(_fixture, $"""
            CREATE OR REPLACE FUNCTION honua.fail_completion_write() RETURNS trigger AS $$
            BEGIN RAISE EXCEPTION 'injected completion failure'; END; $$ LANGUAGE plpgsql;
            CREATE TRIGGER fail_completion_write BEFORE INSERT OR UPDATE ON {CompletionFaultTable(table)}
                FOR EACH ROW {when} EXECUTE FUNCTION honua.fail_completion_write();
            """);

        var failed = await CompleteAsync(taskId, Completion(3, Later, condition: 3));

        failed.IsSuccessStatusCode.Should().BeFalse();
        (await failed.Content.ReadAsStringAsync()).Should().NotContain("injected");
        (await AssetTestData.CountAsync(_fixture, "asset_inspections")).Should().Be(0);
        (await AssetTestData.CountAsync(_fixture, "asset_summaries")).Should().Be(0);
        (await AssetTestData.CountAsync(_fixture, "work_task_history")).Should().Be(3);
        (await AssetTestData.ScalarAsync(_fixture, $"SELECT status FROM honua.work_tasks WHERE task_id = '{taskId}'"))
            .Should().Be(WorkTaskStatus.InProgress);
        (await AssetTestData.CountAsync(_fixture, "asset_command_receipts")).Should().Be(4, "the profile and three task commands");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_ServiceAfterInspection_AdvancesItsOwnWatermarkOnly()
    {
        var inspection = await StartedInspectionAsync(_assets[0].AssetId);
        (await CompleteAsync(inspection, Completion(3, Later, condition: 4))).StatusCode.Should().Be(HttpStatusCode.OK);
        var maintenance = await StartedTaskAsync(_assets[0].AssetId, WorkTaskType.Maintenance);

        var serviced = await CompleteAsync(maintenance, Completion(3, Earlier, condition: null));

        serviced.StatusCode.Should().Be(HttpStatusCode.OK, await serviced.Content.ReadAsStringAsync());
        (await AssetTestData.ReadJsonAsync(serviced))["serviceRecordId"].Should().NotBeNull();
        (await AssetTestData.CountAsync(_fixture, "asset_service_records")).Should().Be(1);
        (await SummaryAsync(_assets[0].AssetId)).Should().Be((4, 2L), "the service group advanced; the inspection group kept its newer value");
        (await AssetTestData.ScalarAsync(_fixture, $"SELECT last_serviced_at = '{Earlier:O}'::timestamptz FROM honua.asset_summaries WHERE asset_id = '{_assets[0].AssetId}'"))
            .Should().Be(true);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_InvalidCompletions_AreRejectedWithoutWrites()
    {
        var notStarted = await CreateInspectionAsync(_assets[0].AssetId);
        var started = await StartedInspectionAsync(_assets[0].AssetId);

        var fromAssigned = await CompleteAsync(notStarted, Completion(1, Later, condition: 3));
        var wrongForm = await CompleteAsync(started, Completion(3, Later, condition: 3) with { Form = _form with { Version = _form.Version + 1 } });
        var future = await CompleteAsync(started, Completion(3, DateTimeOffset.UtcNow.AddDays(1), condition: 3));
        var outOfRange = await CompleteAsync(started, Completion(3, Later, condition: 6));
        var noCondition = await CompleteAsync(started, Completion(3, Later, condition: null));
        var nulNotes = await CompleteAsync(started, Completion(3, Later, condition: 3) with { Notes = "bad\0note" });
        var missingAnswers = await CompleteAsync(started, Completion(3, Later, condition: 3) with { Answers = null });
        var emptyAnswers = await CompleteAsync(started, Completion(3, Later, condition: 3) with { Answers = JsonElement.Parse("{}") });
        var wrongAnswerType = await CompleteAsync(started, Completion(3, Later, condition: 3) with { Answers = JsonElement.Parse("""{"name":123}""") });
        var unknownField = await CompleteAsync(started, Completion(3, Later, condition: 3) with { Answers = JsonElement.Parse("""{"name":"Sign","extra":true}""") });
        var duplicateField = await CompleteAsync(started, Completion(3, Later, condition: 3) with { Answers = JsonElement.Parse("""{"name":"Sign","NAME":"Other"}""") });
        var nulAnswer = await CompleteAsync(started, Completion(3, Later, condition: 3) with { Answers = JsonElement.Parse("""{"name":"bad\u0000value"}""") });

        fromAssigned.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        wrongForm.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        future.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        outOfRange.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        noCondition.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        nulNotes.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        missingAnswers.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        emptyAnswers.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        wrongAnswerType.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        unknownField.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        duplicateField.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        nulAnswer.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await AssetTestData.CountAsync(_fixture, "asset_inspections")).Should().Be(0);
        (await AssetTestData.CountAsync(_fixture, "asset_summaries")).Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_LiteralEscapedBackslashZeroSequenceInAnswer_IsAccepted()
    {
        var taskId = await StartedInspectionAsync(_assets[0].AssetId);
        var request = Completion(3, Later, condition: 4) with
        {
            Answers = JsonElement.Parse("""{"name":"literal \\u0000 text"}"""),
        };

        var completed = await CompleteAsync(taskId, request);

        completed.StatusCode.Should().Be(HttpStatusCode.OK, await completed.Content.ReadAsStringAsync());
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_StaleVersionOrReusedCommand_ConflictsWithoutWrites()
    {
        var taskId = await StartedInspectionAsync(_assets[0].AssetId);
        var request = Completion(3, Later, condition: 2);

        var stale = await CompleteAsync(taskId, request with { CommandId = Guid.NewGuid(), ExpectedVersion = 2 });
        (await CompleteAsync(taskId, request)).StatusCode.Should().Be(HttpStatusCode.OK);
        var refreshedSummary = await CompleteAsync(taskId, request with { SummaryRevision = 7 });
        var reused = await CompleteAsync(taskId, request with { Notes = "A different observation." });

        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        refreshedSummary.StatusCode.Should().Be(HttpStatusCode.OK, "summaryRevision is informational and outside the command hash");
        (await AssetTestData.ReadJsonAsync(refreshedSummary))["outcome"]!.GetValue<string>().Should().Be(AssetCommandOutcome.Duplicate);
        reused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await AssetTestData.CountAsync(_fixture, "asset_inspections")).Should().Be(1);
        (await SummaryAsync(_assets[0].AssetId)).Should().Be((2, 1L));
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_ConcurrentCompletions_OnlyOneWins()
    {
        var taskId = await StartedInspectionAsync(_assets[1].AssetId);

        var responses = await Task.WhenAll(
            CompleteAsync(taskId, Completion(3, Later, condition: 3)),
            CompleteAsync(taskId, Completion(3, Later, condition: 5)));

        responses.Select(response => response.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);
        (await AssetTestData.CountAsync(_fixture, "asset_inspections")).Should().Be(1);
        (await SummaryAsync(_assets[1].AssetId)).Revision.Should().Be(1L);
    }

    [IntegrationTheory]
    [InlineData(0)]
    [InlineData(6)]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_PinnedRangeDomain_RejectsOutsideBoundsWithoutWrites(int answer)
    {
        var (taskId, request) = await RangeCompletionAsync(answer);

        var response = await CompleteAsync(taskId, request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        (await AssetTestData.CountAsync(_fixture, "asset_inspections")).Should().Be(0);
        (await AssetTestData.CountAsync(_fixture, "asset_summaries")).Should().Be(0);
        (await AssetTestData.ScalarAsync(_fixture, $"SELECT status FROM honua.work_tasks WHERE task_id = '{taskId}'"))
            .Should().Be(WorkTaskStatus.InProgress);
    }

    [IntegrationTheory]
    [InlineData(1)]
    [InlineData(5)]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_PinnedRangeDomain_AcceptsInclusiveBounds(int answer)
    {
        var (taskId, request) = await RangeCompletionAsync(answer);

        var response = await CompleteAsync(taskId, request);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await AssetTestData.CountAsync(_fixture, "asset_inspections")).Should().Be(1);
        (await AssetTestData.CountAsync(_fixture, "asset_summaries")).Should().Be(1);
        (await AssetTestData.ScalarAsync(_fixture, $"SELECT status FROM honua.work_tasks WHERE task_id = '{taskId}'"))
            .Should().Be(WorkTaskStatus.Completed);
    }

    private async Task<(Guid TaskId, WorkTaskCompletionRequest Request)> RangeCompletionAsync(int answer)
    {
        _form = await AssetTestData.PublishFormAsync(_fixture,
        [
            new FormFieldDefinition
            {
                FieldId = "score", Label = "Score", Type = "integer", TargetField = "population", Required = true,
                Domain = new FormFieldDomainDefinition
                {
                    Type = "range", Min = JsonElement.Parse("1"), Max = JsonElement.Parse("5"),
                },
            },
        ]);
        await AssetTestData.ExecuteAsync(_fixture,
            $"UPDATE honua.asset_profiles SET inspection_form_id = '{_form.FormId}', service_form_id = '{_form.FormId}', version = version + 1 WHERE profile_id = '{_profileId}'");
        var taskId = await StartedInspectionAsync(_assets[0].AssetId);
        return (taskId, Completion(3, Later, condition: 3) with
        {
            Answers = JsonSerializer.SerializeToElement(new { score = answer }),
        });
    }

    [IntegrationTheory]
    [InlineData(3)]
    [InlineData(4)]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_SecondPayload_RetainsCandidateAndReplaysConflict(long expectedVersion)
    {
        var taskId = await StartedInspectionAsync(_assets[0].AssetId);
        (await CompleteAsync(taskId, Completion(3, Later, condition: 4))).StatusCode.Should().Be(HttpStatusCode.OK);
        var candidate = Completion(expectedVersion, Earlier, condition: 2) with { Notes = "Second crew observation" };

        var conflict = await CompleteAsync(taskId, candidate);
        var replay = await CompleteAsync(taskId, candidate);

        conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
        replay.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await AssetTestData.ReadJsonAsync(conflict);
        body["candidateId"]!.GetValue<Guid>().Should().Be(candidate.CommandId!.Value);
        body["candidate"]!["notes"]!.GetValue<string>().Should().Be(candidate.Notes);
        (await replay.Content.ReadAsStringAsync()).Should().Be(await conflict.Content.ReadAsStringAsync());
        var stored = (string)(await AssetTestData.ScalarAsync(_fixture,
            $"SELECT response::text FROM honua.asset_command_receipts WHERE command_id = '{candidate.CommandId}'"))!;
        JsonElement.Parse(stored).GetProperty("candidate").GetProperty("condition").GetInt32().Should().Be(2);
        (await AssetTestData.CountAsync(_fixture, "asset_inspections")).Should().Be(1);
        (await AssetTestData.CountAsync(_fixture, "work_task_history")).Should().Be(4);
        (await SummaryAsync(_assets[0].AssetId)).Should().Be((4, 1L));
        (await CompleteAsync(taskId, candidate with { Notes = "Changed payload" })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await AssetTestData.CountAsync(_fixture, "asset_command_receipts")).Should().Be(6);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_CandidateReceiptFails_RetriesWithoutChangingCanonicalCompletion()
    {
        var taskId = await StartedInspectionAsync(_assets[0].AssetId);
        (await CompleteAsync(taskId, Completion(3, Later, condition: 4))).StatusCode.Should().Be(HttpStatusCode.OK);
        var candidate = Completion(3, Earlier, condition: 2);
        await AssetTestData.ExecuteAsync(_fixture, """
            CREATE OR REPLACE FUNCTION honua.fail_completion_write() RETURNS trigger AS $$
            BEGIN RAISE EXCEPTION 'injected candidate failure'; END; $$ LANGUAGE plpgsql;
            CREATE TRIGGER fail_completion_write BEFORE INSERT ON honua.asset_command_receipts
                FOR EACH ROW WHEN (NEW.status_code = 409) EXECUTE FUNCTION honua.fail_completion_write();
            """);

        var failed = await CompleteAsync(taskId, candidate);

        failed.IsSuccessStatusCode.Should().BeFalse();
        (await failed.Content.ReadAsStringAsync()).Should().NotContain("injected");
        (await AssetTestData.CountAsync(_fixture, "asset_command_receipts")).Should().Be(5);
        await AssetTestData.ExecuteAsync(_fixture, "DROP TRIGGER fail_completion_write ON honua.asset_command_receipts");
        (await CompleteAsync(taskId, candidate)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await AssetTestData.CountAsync(_fixture, "asset_command_receipts")).Should().Be(6);
        (await AssetTestData.CountAsync(_fixture, "asset_inspections")).Should().Be(1);
        (await SummaryAsync(_assets[0].AssetId)).Should().Be((4, 1L));
    }

    private Task<Guid> StartedInspectionAsync(string assetId) => StartedTaskAsync(assetId, WorkTaskType.Inspection);

    private async Task<Guid> StartedTaskAsync(string assetId, string type)
    {
        var taskId = await CreateTaskAsync(assetId, type);
        var started = await _fixture.Client.PostAsJsonAsync(
            $"{TasksPath}/{taskId}/transitions",
            new WorkTaskTransitionRequest { CommandId = Guid.NewGuid(), ExpectedVersion = 1, Action = WorkTaskAction.Start },
            AssetsJsonContext.Default.WorkTaskTransitionRequest);
        started.StatusCode.Should().Be(HttpStatusCode.OK, await started.Content.ReadAsStringAsync());

        // A reassignment gives every started task the same version arithmetic: create 1, start 2, reassign 3.
        var reassigned = await _fixture.Client.PostAsJsonAsync(
            $"{TasksPath}/{taskId}/transitions",
            new WorkTaskTransitionRequest { CommandId = Guid.NewGuid(), ExpectedVersion = 2, Action = WorkTaskAction.Reassign, Assignee = "crew-b" },
            AssetsJsonContext.Default.WorkTaskTransitionRequest);
        reassigned.StatusCode.Should().Be(HttpStatusCode.OK, await reassigned.Content.ReadAsStringAsync());
        return taskId;
    }

    private Task<Guid> CreateInspectionAsync(string assetId) => CreateTaskAsync(assetId, WorkTaskType.Inspection);

    private async Task<Guid> CreateTaskAsync(string assetId, string type)
    {
        var response = await _fixture.Client.PostAsJsonAsync(
            TasksPath,
            new WorkTaskCreateRequest
            {
                CommandId = Guid.NewGuid(),
                TaskId = Guid.NewGuid(),
                ServiceId = WebAppFixture.TestServiceId,
                Type = type,
                Title = type + " " + assetId,
                ProfileId = _profileId,
                AssetId = assetId,
                Assignee = "crew-a",
            },
            AssetsJsonContext.Default.WorkTaskCreateRequest);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        return Guid.Parse((await AssetTestData.ReadJsonAsync(response))["task"]!["taskId"]!.GetValue<string>());
    }

    private WorkTaskCompletionRequest Completion(long expectedVersion, DateTimeOffset observedAt, int? condition) => new()
    {
        CommandId = Guid.NewGuid(),
        ExpectedVersion = expectedVersion,
        ObservedAt = observedAt,
        Form = _form,
        Condition = condition,
        Answers = JsonElement.Parse("""{"name":"Sign inspection"}"""),
        Notes = "Post leaning slightly.",
    };

    private Task<HttpResponseMessage> CompleteAsync(Guid taskId, WorkTaskCompletionRequest request)
        => _fixture.Client.PostAsJsonAsync($"{TasksPath}/{taskId}/completion", request, AssetsJsonContext.Default.WorkTaskCompletionRequest);

    private async Task<(int Condition, long Revision)> SummaryAsync(string assetId)
    {
        var condition = await AssetTestData.ScalarAsync(_fixture, $"SELECT condition FROM honua.asset_summaries WHERE asset_id = '{assetId}'");
        var revision = await AssetTestData.ScalarAsync(_fixture, $"SELECT revision FROM honua.asset_summaries WHERE asset_id = '{assetId}'");
        return (Convert.ToInt32(condition, System.Globalization.CultureInfo.InvariantCulture), (long)revision!);
    }
}
