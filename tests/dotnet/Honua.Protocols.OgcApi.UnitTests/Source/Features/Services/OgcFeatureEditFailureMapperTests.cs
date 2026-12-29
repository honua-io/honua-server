// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features.Services;

public sealed class OgcFeatureEditFailureMapperTests
{
    [UnitTheory]
    [InlineData("Operation rolled back.", 1000, 424)]
    [InlineData("Feature not found.", 1000, 404)]
    [InlineData("The operation conflicted with existing data.", 1000, 409)]
    [InlineData("Invalid feature data.", 1000, 400)]
    [InlineData("Geometry is required for create operation on a spatial layer", 1000, 400)]
    [InlineData("Create failed.", 1000, 500)]
    [InlineData("Something else.", 422, 400)]
    [InlineData("Parcel owner not found in the registry.", 400, 400)]
    [InlineData("Feature is owned by another principal and cannot be modified under the owner-based edit policy.", 403, 403)]
    public void DetermineStatus_ClassifiesSafeWriterMessages(string message, int code, int expected)
    {
        var status = OgcFeatureEditFailureMapper.DetermineStatus(
            EditOperationResult.Failure(message, code));

        status.Should().Be(expected);
    }

    [UnitTest]
    public void MapDeleteFailure_RejectionWordedAsNotFound_StaysAClientError()
    {
        var result = Honua.Protocols.Ogc.Api.Features.OgcFeaturesCrudHandler.MapDeleteFailure(
            new DefaultHttpContext(),
            EditOperationResult.Failure("Parent asset not found.", Honua.Core.Features.Edit.FeatureEditGate.RejectedErrorCode, 42),
            "42");

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public void ToResult_ConflictMessage_ReturnsConflict()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/ogc/features/collections/test/items";

        var result = OgcFeatureEditFailureMapper.ToResult(
            context,
            EditOperationResult.Failure("The operation conflicted with existing data."),
            "An error occurred while creating the feature.");

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    [UnitTest]
    public async Task ToResult_OwnerDenial_ReturnsForbiddenWithThePolicyReason()
    {
        const string denial = "Feature is owned by another principal and cannot be modified under the owner-based edit policy.";
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = "/ogc/features/collections/cities/items/42";
        context.Response.Body = new MemoryStream();

        var result = OgcFeatureEditFailureMapper.ToResult(
            context,
            EditOperationResult.Failure(denial, EditOperationResult.NotPermittedErrorCode),
            "An error occurred while updating the feature.");
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        var body = await reader.ReadToEndAsync();
        body.Should().Contain(denial);
        body.Should().NotContain("alice");
    }

    [UnitTest]
    public async Task ToResult_UnknownCommitOutcome_ReturnsProblemDetailStatingWriteMayHaveApplied()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = "/ogc/features/collections/cities/items";
        context.Response.Body = new MemoryStream();

        var result = OgcFeatureEditFailureMapper.ToResult(
            context,
            EditOperationResult.FailureWithUnknownCommitOutcome("commit acknowledgement lost"),
            "An error occurred while creating the feature.");
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        var body = await reader.ReadToEndAsync();
        body.Should().Contain("commit outcome is unknown");
        body.Should().Contain("may have been applied");
    }

    [UnitTest]
    public async Task MapDeleteFailure_UnknownCommitOutcome_ReturnsProblemDetailStatingWriteMayHaveApplied()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = "/ogc/features/collections/cities/items/42";
        context.Response.Body = new MemoryStream();

        var result = Honua.Protocols.Ogc.Api.Features.OgcFeaturesCrudHandler.MapDeleteFailure(
            context,
            EditOperationResult.FailureWithUnknownCommitOutcome("commit acknowledgement lost", objectId: 42),
            "42");
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        var body = await reader.ReadToEndAsync();
        body.Should().Contain("commit outcome is unknown");
        body.Should().Contain("may have been applied");
    }
}
