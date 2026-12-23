// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Assets;

public sealed partial class WorkTaskCompletionTests
{
    private readonly RecordingWritebackHooks _editHooks = new();

    private void ConfigureWritebackHooks(IServiceCollection services)
    {
        services.RemoveAll<IFeatureEditHooks>();
        services.AddSingleton<IFeatureEditHooks>(_editHooks);
        services.RemoveAll<IOutboxCapabilityProvider>();
        services.AddSingleton<IOutboxCapabilityProvider, TransactionalOutboxCapability>();
    }

    private sealed class TransactionalOutboxCapability : IOutboxCapabilityProvider
    {
        public bool SupportsTransactionalOutbox => true;
        public string? CapabilityLimitationDescription => null;
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_MappedUpdateRejectedByConstraintRule_DoesNotWriteCompletion()
    {
        await MapInspectionFieldsAsync();
        await _fixture.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, resource => resource with
        {
            AttributeRules = [new MetadataV2AttributeRule
            {
                Name = "condition cap", Type = MetadataV2AttributeRuleType.Constraint,
                ScriptExpression = "$feature.population < 3", TriggeringEvents = ["update"], IsEnabled = true,
            }],
        });
        var assetId = _assets[0].AssetId;
        var taskId = await StartedInspectionAsync(assetId);
        var before = await ReadMappedFeatureAsync(assetId);
        var request = Completion(3, Later, 4);

        var refused = await CompleteAsync(taskId, request);

        refused.StatusCode.Should().NotBe(HttpStatusCode.OK);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("was rejected by the layer");
        await AssertMappedRollbackAsync(taskId, (assetId, before), request.CommandId!.Value);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_MappedValueOutsideFieldDomain_DoesNotWriteCompletion()
    {
        await MapInspectionFieldsAsync();
        await RestrictConditionDomainAsync();
        var assetId = _assets[0].AssetId;
        var taskId = await StartedInspectionAsync(assetId);
        var before = await ReadMappedFeatureAsync(assetId);
        var request = Completion(3, Later, 4);

        var refused = await CompleteAsync(taskId, request);

        refused.StatusCode.Should().NotBe(HttpStatusCode.OK);
        await AssertMappedRollbackAsync(taskId, (assetId, before), request.CommandId!.Value);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_MappedUpdate_StampsEditorTracking()
    {
        await MapInspectionFieldsAsync();
        await _fixture.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, resource => resource with
        {
            Editing = (resource.Editing ?? new MetadataV2ObjectEditing()) with
            {
                EditorField = "last_edited_user",
                UpdatedAtField = "last_edited_date",
            },
            SchemaFields =
            [
                .. resource.SchemaFields,
                .. new[]
                {
                    new MetadataV2Field { Name = "last_edited_user", Type = MetadataV2FieldType.String, Nullable = true },
                    new MetadataV2Field { Name = "last_edited_date", Type = MetadataV2FieldType.DateTime, Nullable = true },
                }.Where(field => resource.SchemaFields.All(existing => existing.Name != field.Name)),
            ],
        });
        var assetId = _assets[0].AssetId;
        var taskId = await StartedInspectionAsync(assetId);

        var accepted = await CompleteAsync(taskId, Completion(3, Later, 4));

        accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
        using var stored = JsonDocument.Parse((string)(await ReadStoredMappedFeatureAsync(assetId))!);
        stored.RootElement.GetProperty("last_edited_user").GetString().Should().NotBeNullOrEmpty();
        stored.RootElement.GetProperty("last_edited_date").ValueKind.Should().NotBe(JsonValueKind.Null);
        stored.RootElement.GetProperty("population").GetInt32().Should().Be(4);
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_OlderObservationOutsideFieldDomain_KeepsEvidenceWithoutWrite()
    {
        await MapInspectionFieldsAsync();
        await RestrictConditionDomainAsync();
        var assetId = _assets[0].AssetId;
        var newer = await StartedInspectionAsync(assetId);
        var older = await StartedInspectionAsync(assetId);
        var accepted = await CompleteAsync(newer, Completion(3, Later, 2));
        accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
        var after = await ReadMappedFeatureAsync(assetId);

        var late = await CompleteAsync(older, Completion(3, Earlier, 4));

        late.StatusCode.Should().Be(HttpStatusCode.OK, await late.Content.ReadAsStringAsync());
        (await ReadMappedFeatureAsync(assetId)).Should().Be(after);
        (await SummaryAsync(assetId)).Should().Be((2, 1L));
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_MappedWriteback_RunsAfterEditHooksOnlyWhenWriteCommits()
    {
        await MapInspectionFieldsAsync();
        var assetId = _assets[0].AssetId;
        var newer = await StartedInspectionAsync(assetId);
        var older = await StartedInspectionAsync(assetId);
        var firstRequest = Completion(3, Later, 4);

        var accepted = await CompleteAsync(newer, firstRequest);
        accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
        _editHooks.AfterCalls.Should().ContainSingle();
        _editHooks.AfterCalls[0].Scope.LayerId.Should().Be(WebAppFixture.TestLayerId);
        _editHooks.AfterCalls[0].Outcome.Result.UpdatedCount.Should().Be(1);
        _editHooks.AfterCalls[0].Outcome.Batch.Updates.Should().ContainSingle();

        // Replayed receipts and older observations that skip write-back must not invoke after-edit hooks.
        var replay = await CompleteAsync(newer, firstRequest);
        replay.StatusCode.Should().Be(HttpStatusCode.OK, await replay.Content.ReadAsStringAsync());
        var late = await CompleteAsync(older, Completion(3, Earlier, 1));
        late.StatusCode.Should().Be(HttpStatusCode.OK, await late.Content.ReadAsStringAsync());
        _editHooks.AfterCalls.Should().ContainSingle();
    }

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_ConstraintReadsPreservedCreatorField_PassesWhenStoredCreatorMatches()
    {
        await MapInspectionFieldsAsync();
        await _fixture.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, resource => resource with
        {
            Editing = (resource.Editing ?? new MetadataV2ObjectEditing()) with
            {
                CreatorField = "created_user",
                EditorField = "last_edited_user",
            },
            AttributeRules = [new MetadataV2AttributeRule
            {
                Name = "creator check", Type = MetadataV2AttributeRuleType.Constraint,
                ScriptExpression = "$feature.created_user == 'original-inspector'", TriggeringEvents = ["update"], IsEnabled = true,
            }],
            SchemaFields =
            [
                .. resource.SchemaFields,
                .. new[]
                {
                    new MetadataV2Field { Name = "created_user", Type = MetadataV2FieldType.String, Nullable = true },
                    new MetadataV2Field { Name = "last_edited_user", Type = MetadataV2FieldType.String, Nullable = true },
                }.Where(field => resource.SchemaFields.All(existing => existing.Name != field.Name)),
            ],
        });
        var assetId = _assets[0].AssetId;
        await AssetTestData.ExecuteAsync(_fixture,
            $"UPDATE \"{_fixture.CurrentSchema}\".features SET attributes = attributes || '{{\"created_user\":\"original-inspector\"}}'::jsonb WHERE layer_id = {WebAppFixture.TestLayerId} AND objectid = {long.Parse(assetId, System.Globalization.CultureInfo.InvariantCulture)}");
        var taskId = await StartedInspectionAsync(assetId);

        var accepted = await CompleteAsync(taskId, Completion(3, Later, 4));

        accepted.StatusCode.Should().Be(HttpStatusCode.OK, await accepted.Content.ReadAsStringAsync());
        using var stored = JsonDocument.Parse((string)(await ReadStoredMappedFeatureAsync(assetId))!);
        stored.RootElement.GetProperty("created_user").GetString().Should().Be("original-inspector");
        stored.RootElement.GetProperty("population").GetInt32().Should().Be(4);
    }

    [IntegrationTheory]
    [InlineData(4, HttpStatusCode.OK)]
    [InlineData(2, HttpStatusCode.BadRequest)]
    [Operation(Operations.Update)]
    [Endpoint("POST /api/v1/tasks/{taskId}/completion")]
    public async Task Complete_MappedValue_IsJudgedByTheStoredSubtypesDomain(int condition, HttpStatusCode expected)
    {
        await MapInspectionFieldsAsync();
        await RestrictConditionDomainAsync();
        await _fixture.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, resource => resource with
        {
            SchemaFields = [.. resource.SchemaFields, new MetadataV2Field { Name = "asset_kind", Type = MetadataV2FieldType.Integer, Nullable = true }],
            Subtypes = ConditionSubtypes(),
        });
        var assetId = _assets[0].AssetId;
        await AssetTestData.ExecuteAsync(_fixture,
            $"UPDATE \"{_fixture.CurrentSchema}\".features SET attributes = attributes || '{{\"asset_kind\":7}}'::jsonb WHERE layer_id = {WebAppFixture.TestLayerId} AND objectid = {long.Parse(assetId, System.Globalization.CultureInfo.InvariantCulture)}");
        var taskId = await StartedInspectionAsync(assetId);

        var response = await CompleteAsync(taskId, Completion(3, Later, condition));

        response.StatusCode.Should().Be(expected, await response.Content.ReadAsStringAsync());
    }

    private static MetadataV2Subtypes ConditionSubtypes()
        => new()
        {
            SubtypeField = "asset_kind",
            Subtypes =
            [
                new MetadataV2Subtype
                {
                    Code = JsonElement.Parse("7"),
                    Name = "Valve",
                    FieldOverrides = new Dictionary<string, MetadataV2SubtypeFieldOverride>
                    {
                        ["population"] = new() { Domain = CodedConditions(4) },
                    },
                },
            ],
        };

    private static MetadataV2FieldDomain CodedConditions(params int[] codes)
        => new()
        {
            Name = "ConditionDomain",
            Type = "codedValue",
            CodedValues = [.. codes.Select(code => new MetadataV2CodedValue { Code = JsonSerializer.SerializeToElement(code), Name = $"Condition {code}" })],
        };

    private sealed class RecordingWritebackHooks : IFeatureEditHooks
    {
        public List<(FeatureEditHookScope Scope, FeatureEditOutcome Outcome)> AfterCalls { get; } = [];
        public bool HasHooks => true;

        public Task<IReadOnlyList<FeatureEditHookRejection>> RunBeforeAsync(
            FeatureEditHookScope scope, FeatureEditBatch batch, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<FeatureEditHookRejection>>([]);

        public Task RunAfterAsync(FeatureEditHookScope scope, FeatureEditOutcome outcome, CancellationToken cancellationToken)
        {
            AfterCalls.Add((scope, outcome));
            return Task.CompletedTask;
        }
    }

    private Task RestrictConditionDomainAsync()
        => _fixture.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, resource => resource with
        {
            SchemaFields = [.. resource.SchemaFields.Select(field => field.Name == "population"
                ? field with
                {
                    Domain = CodedConditions(1, 2),
                }
                : field)],
        });
}
