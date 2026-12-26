// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Edit.Receipts;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

// A layer in an external database: its writer has transactions but cannot commit an answer with an edit.
[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerExternalLayerRetryTests
{
    private readonly IFeatureWriter _writer = Substitute.For<IFeatureWriter>();
    private readonly IFeatureWriterTransaction _transaction = Substitute.For<IFeatureWriterTransaction>();

    public FeatureServerExternalLayerRetryTests()
    {
        _writer.BeginTransactionAsync(default, default).ReturnsForAnyArgs(_transaction);
        _transaction.ApplyEditsAsync(default, default, default).ReturnsForAnyArgs(
            FeatureEditResult.Success(1, 0, 0, createdIds: [42], createResults: [EditOperationResult.Success(42)]));
        _transaction.CommitAsync(default(CancellationToken)).ReturnsForAnyArgs(FeatureWriterTransactionCommitOutcome.Committed);
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_RetryAfterTheDatabaseWasUnreachable_IsApplied()
    {
        _writer.BeginTransactionAsync(default, default).ReturnsForAnyArgs(
            _ => throw new InvalidOperationException("The database is unreachable."),
            _ => _transaction);
        await using var fixture = await StartAsync(new WebAppFixture());

        var failed = await PostKeyedEditAsync(fixture);
        var retry = await PostKeyedEditAsync(fixture);

        FeatureServerApplyEditsIdempotencyReleaseTests.ReadErrorCode(failed).Should().Be(500, failed);
        retry.Should().Contain("\"success\":true");
    }

    [IntegrationTest]
    [Operation(Operations.ApplyEdits)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_KeyCannotBeHeld_IsRefusedAndWritesNothing()
    {
        var reservations = Substitute.For<IIdempotencyReservationStore>();
        reservations.FindReceiptAsync(default!, default).ReturnsForAnyArgs((byte[]?)null);
        reservations.TryReserveAsync(default!, default, default).ReturnsForAnyArgs(
            new IdempotencyReservation("scope", "token"));
        reservations.ExtendAsync(default, default, default).ThrowsAsyncForAnyArgs(new TimeoutException());
        await using var fixture = await StartAsync(
            new WebAppFixture().DecorateService<IIdempotencyReservationStore>(_ => reservations));

        var refused = await PostKeyedEditAsync(fixture);

        FeatureServerApplyEditsIdempotencyReleaseTests.ReadErrorCode(refused).Should().Be(503, refused);
        await _transaction.DidNotReceiveWithAnyArgs().CommitAsync(default(CancellationToken));
    }

    private async Task<WebAppFixture> StartAsync(WebAppFixture fixture)
    {
        fixture.WithTestLicense(HonuaEdition.Pro).ReplaceService(_writer);
        await fixture.InitializeAsync();
        fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Create", "Update", "Delete"]);
        return fixture;
    }

    private static async Task<string> PostKeyedEditAsync(WebAppFixture fixture)
    {
        using var message = new HttpRequestMessage(
            HttpMethod.Post,
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/0/applyEdits")
        {
            Content = new StringContent(
                """{"adds":[{"attributes":{"name":"external"},"geometry":{"x":-122.4,"y":37.7}}]}""",
                Encoding.UTF8,
                "application/json")
        };
        message.Headers.Add("Idempotency-Key", "external-layer-edit");
        using var response = await fixture.Client.SendAsync(message);
        return await response.Content.ReadAsStringAsync();
    }
}
