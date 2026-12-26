// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerApplyEditsConflictCodeTests
{
    // --- Pure classifier coverage (one assertion per conflict class) -----------------------------

    [UnitTest]
    public void ClassifyWriterFailure_PreconditionFailure_IsUpdateConflict()
    {
        var result = EditOperationResult.PreconditionFailed(objectId: 7);

        GeoServicesEditErrorCodes.ClassifyWriterFailure(result, FeatureEditOperationKind.Update)
            .Should().Be(GeoServicesEditErrorCodes.UpdateConflict);
    }

    [UnitTest]
    public void ClassifyWriterFailure_PreconditionErrorCodeWithoutFlag_IsUpdateConflict()
    {
        // A writer that reports the well-known precondition code numerically (without the typed
        // flag) is still classified as an update-update conflict.
        var result = EditOperationResult.Failure(
            "conflict",
            errorCode: EditOperationResult.PreconditionFailedErrorCode,
            objectId: 7);

        GeoServicesEditErrorCodes.ClassifyWriterFailure(result, FeatureEditOperationKind.Update)
            .Should().Be(GeoServicesEditErrorCodes.UpdateConflict);
    }

    [UnitTest]
    public void ClassifyWriterFailure_LockCode_IsFeatureLocked()
    {
        var result = EditOperationResult.Failure("locked", errorCode: 423, objectId: 7);

        GeoServicesEditErrorCodes.ClassifyWriterFailure(result, FeatureEditOperationKind.Update)
            .Should().Be(GeoServicesEditErrorCodes.FeatureLocked);
    }

    [UnitTest]
    public void ClassifyWriterFailure_NotFoundCode_MapsByOperationKind()
    {
        var result = EditOperationResult.Failure("gone", errorCode: 404, objectId: 7);

        GeoServicesEditErrorCodes.ClassifyWriterFailure(result, FeatureEditOperationKind.Update)
            .Should().Be(GeoServicesEditErrorCodes.NotFound);
        GeoServicesEditErrorCodes.ClassifyWriterFailure(result, FeatureEditOperationKind.Delete)
            .Should().Be(GeoServicesEditErrorCodes.DeleteNotFound);
    }

    [UnitTest]
    public void ClassifyWriterFailure_UnknownCode_IsGenericFallback()
    {
        var result = EditOperationResult.Failure("boom", objectId: 7);

        GeoServicesEditErrorCodes.ClassifyWriterFailure(result, FeatureEditOperationKind.Create)
            .Should().Be(GeoServicesEditErrorCodes.GenericFailure);
    }

    [UnitTest]
    public void ClassifyWriterFailure_CommitOutcomeUnknown_Is3005()
    {
        var result = EditOperationResult.FailureWithUnknownCommitOutcome("unknown", objectId: 7);

        GeoServicesEditErrorCodes.ClassifyWriterFailure(result, FeatureEditOperationKind.Update)
            .Should().Be(3005);
    }

    [UnitTest]
    public void StableCodes_MatchPublishedTableAndAreDistinctExceptMissingObject()
    {
        GeoServicesEditErrorCodes.GenericFailure.Should().Be(1000);
        GeoServicesEditErrorCodes.InvalidObjectId.Should().Be(3001);
        GeoServicesEditErrorCodes.NotFound.Should().Be(1011);
        GeoServicesEditErrorCodes.DeleteNotFound.Should().Be(1011);
        GeoServicesEditErrorCodes.UpdateConflict.Should().Be(3002);
        GeoServicesEditErrorCodes.FeatureLocked.Should().Be(3003);
        GeoServicesEditErrorCodes.ValidationFailed.Should().Be(3004);
        GeoServicesEditErrorCodes.NotPermitted.Should().Be(1007);
        GeoServicesEditErrorCodes.OperationRolledBack.Should().Be(1003);
        GeoServicesEditErrorCodes.CommitOutcomeUnknown.Should().Be(3005);

        int[] distinctCodes =
        [
            GeoServicesEditErrorCodes.GenericFailure,
            GeoServicesEditErrorCodes.InvalidObjectId,
            GeoServicesEditErrorCodes.NotFound,
            GeoServicesEditErrorCodes.UpdateConflict,
            GeoServicesEditErrorCodes.FeatureLocked,
            GeoServicesEditErrorCodes.ValidationFailed,
            GeoServicesEditErrorCodes.NotPermitted,
            GeoServicesEditErrorCodes.OperationRolledBack,
            GeoServicesEditErrorCodes.CommitOutcomeUnknown,
        ];

        distinctCodes.Should().OnlyHaveUniqueItems();
    }

    // --- HTTP envelope coverage for handler-determined classes -----------------------------------

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_UpdateMissingFeature_ReturnsNotFoundCode()
    {
        await using var harness = await EditHarness.CreateAsync();

        var response = await harness.PostApplyEditsAsync(new ApplyEditsRequest
        {
            Updates =
            [
                new GeoServicesFeature
                {
                    Attributes = new Dictionary<string, object?> { ["objectid"] = 999_999, ["name"] = "ghost" }
                }
            ]
        });

        response.Be200Ok();
        var result = await harness.ReadAsync(response);
        result.Success.Should().BeFalse();
        result.UpdateResults.Should().ContainSingle();
        result.UpdateResults![0].Success.Should().BeFalse();
        result.UpdateResults[0].Error!.Code.Should().Be(GeoServicesEditErrorCodes.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_DeleteMissingFeature_ReturnsDeleteConflictCode()
    {
        await using var harness = await EditHarness.CreateAsync();

        var response = await harness.PostApplyEditsAsync(new ApplyEditsRequest
        {
            Deletes = [999_999]
        });

        response.Be200Ok();
        var result = await harness.ReadAsync(response);
        result.Success.Should().BeFalse();
        result.DeleteResults.Should().ContainSingle();
        result.DeleteResults![0].Success.Should().BeFalse();
        result.DeleteResults[0].Error!.Code.Should().Be(GeoServicesEditErrorCodes.DeleteNotFound);
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_DeleteNonNumericObjectId_ReturnsInvalidObjectIdCode()
    {
        await using var harness = await EditHarness.CreateAsync();

        var response = await harness.PostApplyEditsAsync(new ApplyEditsRequest
        {
            Deletes = ["not-a-number"]
        });

        response.Be200Ok();
        var result = await harness.ReadAsync(response);
        result.Success.Should().BeFalse();
        result.DeleteResults.Should().ContainSingle();
        result.DeleteResults![0].Success.Should().BeFalse();
        result.DeleteResults[0].Error!.Code.Should().Be(GeoServicesEditErrorCodes.InvalidObjectId);
    }

    private sealed class EditHarness : IAsyncDisposable
    {
        private const string ServiceId = "test";
        private const int LayerId = 0;

        private readonly WebAppFixture _fixture;

        private EditHarness(WebAppFixture fixture) => _fixture = fixture;

        public static async Task<EditHarness> CreateAsync()
        {
            var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);
            var store = new TestFeatureStore();
            fixture.ReplaceService<IFeatureReader>(store);
            fixture.ReplaceService<IFeatureWriter>(store);
            fixture.ReplaceService<ITileProvider>(store);
            fixture.ReplaceService<IRelationshipStore>(store);
            fixture.ReplaceService<IStreamingFeatureStore>(store);
            await fixture.InitializeAsync();
            fixture.EnableV2ServiceEditingCapabilities(
                ServiceId,
                ["Create", "Update", "Delete"]);
            return new EditHarness(fixture);
        }

        public async Task<HttpResponseMessage> PostApplyEditsAsync(ApplyEditsRequest request)
        {
            var json = JsonSerializer.Serialize(request, FeatureServerJsonContext.Default.ApplyEditsRequest);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            return await _fixture.Client.PostAsync(
                $"/rest/services/{ServiceId}/FeatureServer/{LayerId}/applyEdits", content);
        }

        public async Task<ApplyEditsResponse> ReadAsync(HttpResponseMessage response)
        {
            var body = await response.Content.ReadAsStringAsync();
            var parsed = JsonSerializer.Deserialize(body, FeatureServerJsonContext.Default.ApplyEditsResponse);
            parsed.Should().NotBeNull();
            return parsed!;
        }

        public async ValueTask DisposeAsync() => await _fixture.DisposeAsync();
    }
}
