// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Forms;

public sealed partial class FormPackageEndpointsTests
{
    private readonly RecordingSubmissionHooks _editHooks = new();
    private readonly RecordingOutputCacheStore _outputCache = new();

    private void ObserveEditPipeline(IServiceCollection services)
    {
        services.RemoveAll<IFeatureEditHooks>();
        services.AddSingleton<IFeatureEditHooks>(_editHooks);
        services.RemoveAll<IOutputCacheStore>();
        services.AddSingleton<IOutputCacheStore>(_outputCache);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/forms/{formId}/submissions")]
    public async Task SubmitForm_AcceptedCreate_PublishesOneChangeEventAndEvictsTheLayer()
    {
        var published = await PublishPackageAsync(CreatePackage("Change event"));
        var submission = CreateSubmission("pipeline-event-1", "Observed feature");
        _outputCache.EvictedTags.Clear();

        var accepted = await SubmitAsync(published, submission, HttpStatusCode.OK);
        var replay = await SubmitAsync(published, submission, HttpStatusCode.OK);

        accepted.Status.Should().Be("accepted");
        replay.IdempotentReplay.Should().BeTrue();
        var outbox = await ScalarAsync($"""
            SELECT string_agg(service_id || '/' || layer_id || '/' || object_id || '/' || operation, ',')
            FROM honua.feature_change_outbox WHERE request_id = '{accepted.SubmissionId:D}'
            """);
        outbox.Should().Be(string.Create(CultureInfo.InvariantCulture,
            $"{WebAppFixture.TestServiceId}/{WebAppFixture.TestLayerId}/{accepted.TargetFeatureId}/create"));
        _outputCache.EvictedTags.Should().Contain($"layer:{WebAppFixture.TestLayerId}");
        var after = _editHooks.AfterCalls.Should().ContainSingle().Subject;
        after.Scope.LayerId.Should().Be(WebAppFixture.TestLayerId);
        after.Scope.ServiceId.Should().Be(WebAppFixture.TestServiceId);
        after.Outcome.Result.CreatedCount.Should().Be(1);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/forms/{formId}/submissions")]
    public async Task SubmitForm_LayerWithEditorTracking_StampsTheSubmitter()
    {
        await _fixture.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, resource => resource with
        {
            Editing = (resource.Editing ?? new MetadataV2ObjectEditing()) with
            {
                CreatorField = "created_user",
                EditorField = "last_edited_user",
            },
            SchemaFields =
            [
                .. resource.SchemaFields,
                .. new[] { "created_user", "last_edited_user" }
                    .Where(name => resource.SchemaFields.All(field => field.Name != name))
                    .Select(static name => new MetadataV2Field { Name = name, Type = MetadataV2FieldType.String, Nullable = true }),
            ],
        });
        var published = await PublishPackageAsync(CreatePackage("Editor tracking"));

        var accepted = await SubmitAsync(published, CreateSubmission("pipeline-tracking-1", "Tracked feature"), HttpStatusCode.OK);

        accepted.Status.Should().Be("accepted");
        using var stored = JsonDocument.Parse((string)(await ScalarAsync(string.Create(CultureInfo.InvariantCulture,
            $"SELECT attributes::text FROM \"{_fixture.CurrentSchema}\".features WHERE layer_id = {WebAppFixture.TestLayerId} AND objectid = {accepted.TargetFeatureId}")))!);
        stored.RootElement.GetProperty("created_user").GetString().Should().NotBeNullOrEmpty();
        stored.RootElement.GetProperty("last_edited_user").GetString().Should().NotBeNullOrEmpty();
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/forms/{formId}/submissions")]
    public async Task SubmitForm_ConstraintRuleViolation_IsRejectedWithoutAWrite()
    {
        await _fixture.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, resource => resource with
        {
            AttributeRules = [new MetadataV2AttributeRule
            {
                Name = "approved name", Type = MetadataV2AttributeRuleType.Constraint,
                ScriptExpression = "$feature.name == 'Approved'", TriggeringEvents = ["insert"], IsEnabled = true,
            }],
        });
        var published = await PublishPackageAsync(CreatePackage("Constraint rule"));

        var rejected = await SubmitAsync(published, CreateSubmission("pipeline-rule-1", "Unapproved"), HttpStatusCode.BadRequest);

        rejected.ValidationIssues.Should().ContainSingle(issue => issue.Code == "targetEditRejected");
        await AssertNothingWrittenAsync("Unapproved");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/forms/{formId}/submissions")]
    public async Task SubmitForm_RejectedByAPluginHook_ReportsTheReasonWithoutAWrite()
    {
        var published = await PublishPackageAsync(CreatePackage("Plugin hook"));
        _editHooks.RejectionMessage = "Name is reserved.";

        var rejected = await SubmitAsync(published, CreateSubmission("pipeline-hook-1", "Reserved"), HttpStatusCode.BadRequest);

        rejected.ValidationIssues.Should().ContainSingle(issue => issue.Code == "targetEditRejected")
            .Which.Message.Should().Be("Name is reserved.");
        await AssertNothingWrittenAsync("Reserved");
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/forms/{formId}/submissions")]
    public async Task SubmitForm_UpdateToAMissingFeature_IsRejectedAsNotFound()
    {
        const long missingFeatureId = 987_654_321;
        var published = await PublishPackageAsync(
            CreatePackage("Missing target", allowedOperation: FormSubmissionOperations.Update));
        var submission = CreateSubmission(
            "pipeline-missing-1", "Missing target row", FormSubmissionOperations.Update, targetFeatureId: missingFeatureId);

        var rejected = await SubmitAsync(published, submission, HttpStatusCode.BadRequest);

        rejected.ValidationIssues.Should().ContainSingle(issue => issue.Code == "targetFeatureNotFound");
        await AssertNothingWrittenAsync("Missing target row");
    }

    private async Task AssertNothingWrittenAsync(string name)
    {
        (await ScalarAsync($"SELECT count(*) FROM \"{_fixture.CurrentSchema}\".features WHERE attributes->>'name' = '{name}'"))
            .Should().Be(0L);
        _editHooks.AfterCalls.Should().BeEmpty();
    }

    private async Task<FormSubmissionResponse> SubmitAsync(
        FormPackageVersion published,
        FormSubmissionRequest submission,
        HttpStatusCode expectedStatus)
    {
        using var content = JsonContent(submission);
        using var response = await _fixture.Client.PostAsync($"/api/v1/forms/{published.FormId}/submissions", content);
        response.StatusCode.Should().Be(expectedStatus, await response.Content.ReadAsStringAsync());
        return await ReadJsonAsync(response, FormPackageJsonContext.Default.FormSubmissionResponse);
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync();
    }

    private sealed class RecordingSubmissionHooks : IFeatureEditHooks
    {
        public string? RejectionMessage { get; set; }

        public List<(FeatureEditHookScope Scope, FeatureEditOutcome Outcome)> AfterCalls { get; } = [];

        public bool HasHooks => true;

        public Task<IReadOnlyList<FeatureEditHookRejection>> RunBeforeAsync(
            FeatureEditHookScope scope, FeatureEditBatch batch, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<FeatureEditHookRejection>>(RejectionMessage is { } message
                ? [new FeatureEditHookRejection(FeatureEditOperationKind.Create, 0, message)]
                : []);

        public Task RunAfterAsync(FeatureEditHookScope scope, FeatureEditOutcome outcome, CancellationToken cancellationToken)
        {
            AfterCalls.Add((scope, outcome));
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingOutputCacheStore : IOutputCacheStore
    {
        public ConcurrentBag<string> EvictedTags { get; } = [];

        public ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken)
        {
            EvictedTags.Add(tag);
            return ValueTask.CompletedTask;
        }

        public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken) => ValueTask.FromResult<byte[]?>(null);

        public ValueTask SetAsync(string key, byte[] value, string[]? tags, TimeSpan validFor, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }
}
