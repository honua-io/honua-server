// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using static Honua.Server.Tests.Features.Protocols.Grpc.GrpcRefusal;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

[Protocol(TestProtocols.Grpc)]
[Operation(Operations.ApplyEdits)]
public sealed class GrpcRepeatedFieldTests
{
    private const string ApplyEdits = "ApplyEdits";
    private const string SubmitJob = "SubmitJob";
    private const int Adds = 3;
    private const int Attributes = 2;
    private const int Geometry = 3;
    private const int Plan = 1;
    private const int Steps = 4;

    private static readonly string _geometryKind = Proto.Geometry.Descriptor.FindFieldByNumber(3).RealContainingOneof.Name;

    [UnitTest]
    public void ApplyEdits_RepeatedGeometryKind_IsRefused()
    {
        const int polyline = 3;
        byte[] geometry =
        [
            .. GrpcWireMessages.Entry(polyline, GrpcWireMessages.EmptyEntries(field: 1, count: 50_000)),
            .. GrpcWireMessages.EmptyEntries(polyline, 1_000),
        ];

        ShouldRefuse<Proto.ApplyEditsRequest>(
            RegisteredRequestParser.Anonymous(),
            new RefusedMessage(ApplyEdits, GrpcWireMessages.Entry(Adds, GrpcWireMessages.Entry(Geometry, geometry)), SetTwice(_geometryKind)));
    }

    [UnitTest]
    public void ApplyEdits_GeometryKindsAlternating_IsRefused()
    {
        byte[] kinds = [.. GrpcWireMessages.Entry(3, []), .. GrpcWireMessages.Entry(5, [])];
        var feature = GrpcWireMessages.Entry(Geometry, GrpcWireMessages.Repeat(kinds, 50_000));

        ShouldRefuse<Proto.ApplyEditsRequest>(
            RegisteredRequestParser.Anonymous(),
            new RefusedMessage(ApplyEdits, GrpcWireMessages.Entry(Adds, feature), SetTwice(_geometryKind)));
    }

    [UnitTest]
    public void ApplyEdits_GeometryKindRepeatedOverSeveralGeometries_IsRefused()
    {
        var geometry = GrpcWireMessages.Entry(Geometry, GrpcWireMessages.Entry(3, GrpcWireMessages.EmptyEntries(field: 1, count: 1)));
        var feature = GrpcWireMessages.Repeat(geometry, 50_000);

        ShouldRefuse<Proto.ApplyEditsRequest>(
            RegisteredRequestParser.Anonymous(),
            new RefusedMessage(ApplyEdits, GrpcWireMessages.Entry(Adds, feature), SetTwice("geometry")));
    }

    [UnitTest]
    public void ApplyEdits_SameGeometryKindInEveryFeature_IsParsed()
    {
        var feature = GrpcWireMessages.Entry(Adds, GrpcWireMessages.Entry(Geometry, GrpcWireMessages.Entry(3, [])));

        RegisteredRequestParser.Anonymous().Parse<Proto.ApplyEditsRequest>(ApplyEdits, GrpcWireMessages.Repeat(feature, 500))
            .Adds.Should().HaveCount(500);
    }

    [UnitTest]
    public void SubmitJob_RepeatedPlan_IsRefused()
    {
        byte[] message =
        [
            .. GrpcWireMessages.Entry(Plan, GrpcWireMessages.EmptyEntries(Steps, 50_000)),
            .. GrpcWireMessages.EmptyEntries(Plan, 100_000),
        ];

        ShouldRefuse<Proto.SubmitJobRequest>(
            RegisteredRequestParser.Anonymous(), new RefusedMessage(SubmitJob, message, SetTwice("plan")));
    }

    [UnitTest]
    public void ApplyEdits_RepeatedValueInAMapEntry_IsRefused()
    {
        var attribute = GrpcWireMessages.Entry(Attributes, GrpcWireMessages.EmptyEntries(field: 2, count: 2));

        ShouldRefuse<Proto.ApplyEditsRequest>(
            RegisteredRequestParser.Anonymous(),
            new RefusedMessage(ApplyEdits, GrpcWireMessages.Entry(Adds, attribute), SetTwice("value")));
    }

    private static string SetTwice(string field) => $"Field '{field}' is set more than once in a message.";
}
