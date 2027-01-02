// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Plugins;
using Honua.Plugins.Abstractions;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Protocol(TestProtocols.FeatureServer)]
[Collection("Database")]
public sealed class FeatureServerPluginValidationTests : IAsyncLifetime
{
    // Enterprise grants the FeatureServer editing gate that fronts GeoServices writes
    // as well as the plugin.sdk entitlement.
    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Enterprise);
    private const string TestServiceId = "test";
    private const int TestLayerId = 0;
    private const string RejectedName = "REJECT";
    private const string RejectedDeleteName = "REJECT_DELETE";
    private ServiceProvider? _pluginServices;

    public async Task InitializeAsync()
    {
        var featureStore = new TestFeatureStore();
        _fixture.UseInMemoryFeatureProvider(featureStore);
        _fixture.ReplaceService<IFeatureReader>(featureStore);
        _fixture.ReplaceService<IFeatureWriter>(featureStore);
        _fixture.ReplaceService<ITileProvider>(featureStore);
        _fixture.ReplaceService<IRelationshipStore>(featureStore);
        _fixture.ReplaceService<IStreamingFeatureStore>(featureStore);

        // Build the real plugin edit pipeline (Enterprise + a custom validator) through the public
        // AddHonuaPlugins API and inject it, so the FeatureServer edit path exercises genuine
        // plugin validation rather than the default no-op.
        _pluginServices = new ServiceCollection()
            .AddLogging()
            .AddSingleton<ILicenseEntitlementService>(new TestLicenseEntitlementService(HonuaEdition.Enterprise))
            .AddSingleton<IAuditLog, NullAuditLog>()
            .AddHonuaPlugins(new ConfigurationBuilder().Build(), p => p.Add<RejectByNamePlugin>())
            .BuildServiceProvider();
        _fixture.ReplaceService(_pluginServices.GetRequiredService<IPluginEditPipeline>());

        await _fixture.InitializeAsync();
        _fixture.EnableV2ServiceEditingCapabilities(
            TestServiceId,
            ["Create", "Update", "Delete"]);
    }

    public async Task DisposeAsync()
    {
        await _fixture.DisposeAsync();
        if (_pluginServices is not null)
        {
            await _pluginServices.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_FeatureRejectedByPlugin_IsNotWritten()
    {
        var before = await CountFeaturesAsync();

        var response = await PostApplyEditsAsync(new ApplyEditsRequest
        {
            Adds = [Point(RejectedName)]
        });

        response.Be200Ok();
        var result = await ReadApplyEditsAsync(response);

        result.Success.Should().BeFalse();
        result.AddResults.Should().ContainSingle();
        result.AddResults![0].Success.Should().BeFalse();
        result.AddResults[0].Error!.Description.Should().Contain("not permitted");

        var after = await CountFeaturesAsync();
        after.Should().Be(before, "a plugin-rejected feature must not be written");
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_FeatureAllowedByPlugin_Succeeds()
    {
        var before = await CountFeaturesAsync();

        var response = await PostApplyEditsAsync(new ApplyEditsRequest
        {
            Adds = [Point("Acceptable Feature")]
        });

        response.Be200Ok();
        var result = await ReadApplyEditsAsync(response);

        result.AddResults.Should().ContainSingle();
        result.AddResults![0].Success.Should().BeTrue();

        var after = await CountFeaturesAsync();
        after.Should().Be(before + 1, "an allowed feature is written");
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_RollbackOnFailure_PluginRejection_RollsBackEntireBatch()
    {
        var before = await CountFeaturesAsync();

        var response = await PostApplyEditsAsync(new ApplyEditsRequest
        {
            RollbackOnFailure = true,
            Adds =
            [
                Point(RejectedName),       // rejected by the plugin
                Point("Otherwise Valid")   // would succeed on its own
            ]
        });

        response.Be200Ok();
        var result = await ReadApplyEditsAsync(response);

        result.Success.Should().BeFalse();
        result.AddResults.Should().HaveCount(2);
        result.AddResults!.Should().OnlyContain(r => !r.Success, "rollbackOnFailure fails the whole batch");

        var after = await CountFeaturesAsync();
        after.Should().Be(before, "rollback must not persist the otherwise-valid feature");
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_WithUseGlobalIds_PluginRejectionsReturnSlotGlobalIds()
    {
        ConfigureGlobalIdField("GlobalID");
        const string rejectedAddGuid = "11111111-1111-1111-1111-111111111111";
        const string updateTargetGuid = "22222222-2222-2222-2222-222222222222";
        const string deleteTargetGuid = "33333333-3333-3333-3333-333333333333";

        var seedResponse = await PostApplyEditsAsync(new ApplyEditsRequest
        {
            UseGlobalIds = true,
            Adds =
            [
                PointWithGlobalId("Update Target", updateTargetGuid),
                PointWithGlobalId(RejectedDeleteName, deleteTargetGuid),
            ],
        });
        seedResponse.Be200Ok();
        (await ReadApplyEditsAsync(seedResponse)).Success.Should().BeTrue();

        var response = await PostApplyEditsAsync(new ApplyEditsRequest
        {
            UseGlobalIds = true,
            RollbackOnFailure = false,
            Adds = [PointWithGlobalId(RejectedName, rejectedAddGuid)],
            Updates = [PointWithGlobalId(RejectedName, updateTargetGuid)],
            Deletes = [deleteTargetGuid],
        });

        response.Be200Ok();
        var result = await ReadApplyEditsAsync(response);

        result.Success.Should().BeFalse();
        result.AddResults.Should().ContainSingle().Which.Should().Match<EditResult>(
            entry => !entry.Success && entry.GlobalId == rejectedAddGuid);
        result.UpdateResults.Should().ContainSingle().Which.Should().Match<EditResult>(
            entry => !entry.Success && entry.GlobalId == updateTargetGuid);
        result.DeleteResults.Should().ContainSingle().Which.Should().Match<EditResult>(
            entry => !entry.Success && entry.GlobalId == deleteTargetGuid);
    }

    private void ConfigureGlobalIdField(string fieldName)
    {
        _fixture.UpdateV2ResourceSchemaField(TestLayerId, new MetadataV2Field
        {
            Name = fieldName,
            Type = MetadataV2FieldType.Uuid,
            Nullable = true,
            Description = "Global ID",
        });
        _fixture.UpdateV2ResourceEditing(TestLayerId, new MetadataV2ObjectEditing
        {
            GlobalIdField = fieldName,
        });
    }

    private static GeoServicesFeature PointWithGlobalId(string name, string globalId)
        => new()
        {
            Attributes = new Dictionary<string, object?> { ["name"] = name, ["GlobalID"] = globalId },
            Geometry = new GeoServicesGeometry { X = -122.4194, Y = 37.7749 },
        };

    private static GeoServicesFeature Point(string name)
        => new()
        {
            Attributes = new Dictionary<string, object?> { ["name"] = name },
            Geometry = new GeoServicesGeometry { X = -122.4194, Y = 37.7749 }
        };

    private async Task<HttpResponseMessage> PostApplyEditsAsync(ApplyEditsRequest request)
    {
        var json = JsonSerializer.Serialize(request, FeatureServerJsonContext.Default.ApplyEditsRequest);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await _fixture.Client.PostAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/applyEdits", content);
    }

    private static async Task<ApplyEditsResponse> ReadApplyEditsAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        var parsed = JsonSerializer.Deserialize<ApplyEditsResponse>(
            body, FeatureServerJsonContext.Default.ApplyEditsResponse);
        parsed.Should().NotBeNull();
        return parsed!;
    }

    private async Task<long> CountFeaturesAsync()
    {
        var response = await _fixture.Client.GetAsync(
            $"/rest/services/{TestServiceId}/FeatureServer/{TestLayerId}/query?where=1%3D1&returnCountOnly=true&f=json");
        response.Be200Ok();
        var body = await response.Content.ReadAsStringAsync();
        var parsed = JsonSerializer.Deserialize<QueryResponse>(body, FeatureServerJsonContext.Default.QueryResponse);
        return parsed!.Count ?? 0;
    }

    [Plugin("test-reject-by-name", "1.0.0")]
    private sealed class RejectByNamePlugin : IFeatureValidator
    {
        public ValueTask<PluginValidationResult> ValidateAsync(
            Feature feature, PluginValidationContext context, CancellationToken cancellationToken)
        {
            foreach (var (key, value) in feature.Attributes)
            {
                if (IsRejectedAttribute(key, value, context.EditKind))
                {
                    return ValueTask.FromResult(PluginValidationResult.Error($"name '{value}' is not permitted"));
                }
            }

            return ValueTask.FromResult(PluginValidationResult.Success());
        }

        private static bool IsRejectedAttribute(string key, object? value, EditKind editKind)
            => string.Equals(key, "name", StringComparison.OrdinalIgnoreCase)
                && value is string text
                && (string.Equals(text, RejectedName, StringComparison.Ordinal)
                    || (editKind == EditKind.Delete && string.Equals(text, RejectedDeleteName, StringComparison.Ordinal)));
    }
}
