// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geometry.Domain;
using Honua.Infrastructure.Validation;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.IO;

namespace Honua.Server.Tests.Infrastructure.Validation;

public sealed class WkbGeometryValidatorCancellationTests
{
    private static readonly byte[] PointWkb = new WKBWriter().Write(new WKTReader().Read("POINT (1 2)"));

    [UnitTest]
    public async Task ValidateTopologyAsync_CallerCancellation_PropagatesOperationCanceledException()
    {
        using var callerCts = new CancellationTokenSource();
        callerCts.Cancel();
        var validator = CreateValidator(new CancelingTopologyValidator());

        var act = () => validator.ValidateTopologyAsync(PointWkb, callerCts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [UnitTest]
    public async Task RepairAsync_CallerCancellation_PropagatesOperationCanceledException()
    {
        using var callerCts = new CancellationTokenSource();
        callerCts.Cancel();
        var validator = CreateValidator(new CancelingTopologyValidator());

        var act = () => validator.RepairAsync(PointWkb, callerCts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [UnitTest]
    public async Task ValidateTopologyAsync_InternalTimeout_ReturnsValidationTimeout()
    {
        var validator = CreateValidator(new CancelingTopologyValidator());

        var result = await validator.ValidateTopologyAsync(PointWkb, CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Code.Should().Be(ValidationErrorCode.ValidationTimeout);
    }

    [UnitTest]
    public async Task RepairAsync_InternalTimeout_ReturnsTimeoutFailure()
    {
        var validator = CreateValidator(new CancelingTopologyValidator());

        var result = await validator.RepairAsync(PointWkb, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("timed out");
    }

    private static WkbGeometryValidator CreateValidator(IGeometryTopologyValidator topology) =>
        new(Options.Create(new LimitsOptions()), topology, NullLogger.Instance);

    private sealed class CancelingTopologyValidator : IGeometryTopologyValidator
    {
        public Task<GeometryValidationResult> ValidateTopologyAsync(byte[] wkb, CancellationToken cancellationToken = default) =>
            Task.FromException<GeometryValidationResult>(new OperationCanceledException(cancellationToken));

        public Task<GeometryRepairResult> RepairAsync(byte[] wkb, CancellationToken cancellationToken = default) =>
            Task.FromException<GeometryRepairResult>(new OperationCanceledException(cancellationToken));
    }
}
