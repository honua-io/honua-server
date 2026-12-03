// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.OData.UnitTests.Services;

public sealed partial class ODataCrudOwnerEditPolicyTests
{
    [UnitTest]
    public async Task Create_AttributeCalculationRule_PopulatesCalculatedFieldBeforeWrite()
    {
        var reader = new OwnerReader();
        var writer = new CapturingWriter();
        var service = CreateService(reader, writer, Principal("alice", admin: false));
        var resource = GovernedResource(attributeRules:
        [
            new MetadataV2AttributeRule
            {
                Name = "calc-size",
                Type = MetadataV2AttributeRuleType.Calculation,
                FieldName = "size",
                ScriptExpression = "'S'",
                TriggeringEvents = ["insert", "update"],
                IsEnabled = true
            }
        ]);

        var created = await service.CreateFeatureAsync(new ODataCreateRequest(
            RouteLayerId,
            AttributesPayload(("name", "parcel"), ("color", "red")),
            "https://example.test",
            StorageLayerId,
            resource,
            reader), CancellationToken.None);

        created.IsSuccess.Should().BeTrue(created.ErrorMessage);
        writer.ApplyCount.Should().Be(1);
        writer.LastBatch.Creates.Should().ContainSingle().Which.Attributes["size"].Should().Be("S");
    }

    [UnitTest]
    public async Task CreateAndUpdate_AttributeConstraintRuleViolation_ReturnsBadRequestWithoutWriting()
    {
        var reader = new OwnerReader();
        var writer = new CapturingWriter();
        var service = CreateService(reader, writer, Principal("alice", admin: false));
        var resource = GovernedResource(attributeRules:
        [
            new MetadataV2AttributeRule
            {
                Name = "no-blocked-name",
                Type = MetadataV2AttributeRuleType.Constraint,
                ScriptExpression = "$feature.name != 'blocked'",
                ErrorMessage = "Blocked names are disallowed.",
                TriggeringEvents = ["insert", "update"],
                IsEnabled = true
            }
        ]);

        var created = await service.CreateFeatureAsync(new ODataCreateRequest(
            RouteLayerId,
            AttributesPayload(("name", "blocked"), ("color", "red"), ("size", "S")),
            "https://example.test",
            StorageLayerId,
            resource,
            reader), CancellationToken.None);
        var updated = await service.UpdateFeatureAsync(new ODataUpdateRequest(
            RouteLayerId,
            42,
            AttributesPayload(("name", "blocked")),
            "https://example.test",
            null,
            null,
            StorageLayerId,
            false,
            resource,
            reader), CancellationToken.None);

        created.IsSuccess.Should().BeFalse();
        created.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        created.ErrorMessage.Should().Contain("Blocked names are disallowed.");
        updated.IsSuccess.Should().BeFalse();
        updated.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        updated.ErrorMessage.Should().Contain("Blocked names are disallowed.");
        writer.ApplyCount.Should().Be(0);
    }

    [UnitTest]
    public async Task Delete_AttributeConstraintRuleViolation_UsesStoredSnapshotAndRejectsWithoutWriting()
    {
        var reader = new OwnerReader();
        var writer = new CapturingWriter();
        var service = CreateService(reader, writer, Principal("alice", admin: false));
        var resource = GovernedResource(attributeRules:
        [
            new MetadataV2AttributeRule
            {
                Name = "protect-visible",
                Type = MetadataV2AttributeRuleType.Constraint,
                ScriptExpression = "$feature.name != 'visible'",
                ErrorMessage = "Visible records cannot be deleted.",
                TriggeringEvents = ["delete"],
                IsEnabled = true
            }
        ]);

        var deleted = await service.DeleteFeatureAsync(new ODataDeleteRequest(
            RouteLayerId,
            42,
            null,
            null,
            StorageLayerId,
            resource,
            reader), CancellationToken.None);

        deleted.IsSuccess.Should().BeFalse();
        deleted.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        deleted.ErrorMessage.Should().Contain("Visible records cannot be deleted.");
        writer.ApplyCount.Should().Be(0);
    }

    [UnitTest]
    public async Task CreateAndUpdate_ContingentValueViolation_ReturnsBadRequestWithoutWriting()
    {
        var reader = new OwnerReader();
        var writer = new CapturingWriter();
        var service = CreateService(reader, writer, Principal("alice", admin: false));
        var resource = GovernedResource(contingentGroups: [RedSmallOnlyContingentGroup()]);

        var rejectedCreate = await service.CreateFeatureAsync(new ODataCreateRequest(
            RouteLayerId,
            AttributesPayload(("name", "bad"), ("color", "red"), ("size", "L")),
            "https://example.test",
            StorageLayerId,
            resource,
            reader), CancellationToken.None);
        var acceptedCreate = await service.CreateFeatureAsync(new ODataCreateRequest(
            RouteLayerId,
            AttributesPayload(("name", "good"), ("color", "red"), ("size", "S")),
            "https://example.test",
            StorageLayerId,
            resource,
            reader), CancellationToken.None);

        rejectedCreate.IsSuccess.Should().BeFalse();
        rejectedCreate.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        rejectedCreate.ErrorMessage.Should().Contain("colorSize");
        acceptedCreate.IsSuccess.Should().BeTrue(acceptedCreate.ErrorMessage);
        writer.ApplyCount.Should().Be(1);
    }

    [UnitTest]
    public async Task Create_FeatureEditHooks_RunBeforeAndAfterWrite()
    {
        var reader = new OwnerReader();
        var writer = new CapturingWriter();
        var hooks = new RecordingEditHooks();
        var httpContext = Principal("alice", admin: false);
        httpContext.RequestServices = new ServiceCollection()
            .AddOptions()
            .AddSingleton<IFeatureEditHooks>(hooks)
            .BuildServiceProvider();
        var service = CreateService(reader, writer, httpContext);
        var resource = GovernedResource();

        var rejected = await service.CreateFeatureAsync(new ODataCreateRequest(
            RouteLayerId,
            AttributesPayload(("name", "reject-me"), ("color", "red"), ("size", "S")),
            "https://example.test",
            StorageLayerId,
            resource,
            reader), CancellationToken.None);
        var accepted = await service.CreateFeatureAsync(new ODataCreateRequest(
            RouteLayerId,
            AttributesPayload(("name", "allow-me"), ("color", "red"), ("size", "S")),
            "https://example.test",
            StorageLayerId,
            resource,
            reader), CancellationToken.None);

        rejected.IsSuccess.Should().BeFalse();
        rejected.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        rejected.ErrorMessage.Should().Be("Hook rejected row.");
        accepted.IsSuccess.Should().BeTrue(accepted.ErrorMessage);
        hooks.BeforeCount.Should().Be(2);
        hooks.AfterCount.Should().Be(1);
        hooks.Scopes.Should().OnlyContain(scope => scope.LayerId == RouteLayerId);
        writer.ApplyCount.Should().Be(1);
    }

    [UnitTest]
    public async Task Delete_FeatureEditHooks_ReceiveStoredFeatureUnderPublicLayerId()
    {
        var reader = new OwnerReader();
        var writer = new CapturingWriter();
        var hooks = new RecordingEditHooks();
        var httpContext = Principal("alice", admin: false);
        httpContext.RequestServices = new ServiceCollection()
            .AddOptions()
            .AddSingleton<IFeatureEditHooks>(hooks)
            .BuildServiceProvider();
        var service = CreateService(reader, writer, httpContext);

        var deleted = await service.DeleteFeatureAsync(new ODataDeleteRequest(
            RouteLayerId, 42, null, null, StorageLayerId, GovernedResource(), reader), CancellationToken.None);

        deleted.IsSuccess.Should().BeTrue(deleted.ErrorMessage);
        hooks.AfterCount.Should().Be(1);
        hooks.Scopes.Should().HaveCount(2).And.OnlyContain(scope =>
            scope.LayerId == RouteLayerId &&
            scope.StoredRows != null &&
            Equals(scope.StoredRows[42].Attributes["name"], "visible"));
    }

    private static ParsedFeaturePayload AttributesPayload(params (string Name, object? Value)[] entries)
    {
        var attributes = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in entries)
        {
            attributes[name] = value;
        }

        return new ParsedFeaturePayload { Attributes = attributes };
    }

    private static MetadataV2Object GovernedResource(
        IReadOnlyList<MetadataV2AttributeRule>? attributeRules = null,
        IReadOnlyList<MetadataV2ContingentValueGroup>? contingentGroups = null)
        => Resource(null) with
        {
            SchemaFields =
            [
                new() { Name = "name", Type = MetadataV2FieldType.String, Editable = true },
                new() { Name = "color", Type = MetadataV2FieldType.String, Editable = true },
                new() { Name = "size", Type = MetadataV2FieldType.String, Editable = true, Nullable = true }
            ],
            AttributeRules = attributeRules ?? [],
            ContingentValueGroups = contingentGroups ?? []
        };

    private static MetadataV2ContingentValueGroup RedSmallOnlyContingentGroup()
        => new()
        {
            Name = "colorSize",
            Restrictive = true,
            Fields = ["color", "size"],
            ContingentValues =
            [
                new MetadataV2ContingentValue
                {
                    Id = 1,
                    Values = new Dictionary<string, MetadataV2ContingentFieldValue>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["color"] = new() { Type = "code", Code = JsonElement.Parse("\"red\"") },
                        ["size"] = new() { Type = "code", Code = JsonElement.Parse("\"S\"") }
                    }
                }
            ]
        };

    private sealed class RecordingEditHooks : IFeatureEditHooks
    {
        public bool HasHooks => true;

        public int BeforeCount { get; private set; }

        public int AfterCount { get; private set; }

        public List<FeatureEditHookScope> Scopes { get; } = [];

        public Task<IReadOnlyList<FeatureEditHookRejection>> RunBeforeAsync(
            FeatureEditHookScope scope,
            FeatureEditBatch batch,
            CancellationToken cancellationToken)
        {
            BeforeCount++;
            Scopes.Add(scope);
            var rejections = new List<FeatureEditHookRejection>();
            for (var i = 0; i < batch.Creates.Length; i++)
            {
                if (Equals(batch.Creates[i].Attributes.GetValueOrDefault("name"), "reject-me"))
                {
                    rejections.Add(new FeatureEditHookRejection(FeatureEditOperationKind.Create, i, "Hook rejected row."));
                }
            }

            return Task.FromResult<IReadOnlyList<FeatureEditHookRejection>>(rejections);
        }

        public Task RunAfterAsync(FeatureEditHookScope scope, FeatureEditOutcome outcome, CancellationToken cancellationToken)
        {
            AfterCount++;
            Scopes.Add(scope);
            return Task.CompletedTask;
        }
    }
}
