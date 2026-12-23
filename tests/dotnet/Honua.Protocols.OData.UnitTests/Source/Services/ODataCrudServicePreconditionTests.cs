// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Protocols.OData.Tests.Services;

[Protocol(ProtocolNames.ODataV4)]
public sealed class ODataCrudServicePreconditionTests
{
    private const string Stale = "\"stale\"";
    private const string AnyVersion = "*";
    private const string StaleMessage = "ETag does not match the current resource.";
    private const string UnchangedMessage = "Resource has not changed.";

    [UnitTheory]
    [InlineData(Stale, null, StaleMessage)]
    [InlineData(null, AnyVersion, UnchangedMessage)]
    [InlineData(Stale, AnyVersion, StaleMessage)]
    [InlineData(AnyVersion, AnyVersion, UnchangedMessage)]
    public async Task AFailedPrecondition_StopsTheWrite(string? ifMatch, string? ifNoneMatch, string expected)
    {
        var writer = ODataCrudServiceFixture.SucceedingUpdateWriter();

        var update = await UpdateAsync(writer, ifMatch, ifNoneMatch);
        var delete = await DeleteAsync(writer, ifMatch, ifNoneMatch);

        update.StatusCode.Should().Be(412);
        update.ErrorMessage.Should().Be(expected);
        delete.StatusCode.Should().Be(412);
        delete.ErrorMessage.Should().Be(expected);
        writer.AppliedBatch.Should().BeNull();
    }

    [UnitTheory]
    [InlineData(null, null)]
    [InlineData(" ", " ")]
    [InlineData(AnyVersion, Stale)]
    public async Task AMetPrecondition_LetsTheWriteThrough(string? ifMatch, string? ifNoneMatch)
    {
        var writer = ODataCrudServiceFixture.SucceedingUpdateWriter();

        var update = await UpdateAsync(writer, ifMatch, ifNoneMatch);

        update.StatusCode.Should().NotBe(412);
        writer.AppliedBatch.Should().NotBeNull();
    }

    [UnitTest]
    public async Task AnUnreadableGeometry_IsRefusedWithItsReason()
    {
        var writer = ODataCrudServiceFixture.SucceedingUpdateWriter();
        var payload = new ParsedFeaturePayload { GeometrySpecified = true, Geometry = new ODataSpatialGeometry { Type = "Point" } };

        var update = await UpdateAsync(writer, null, null, payload);

        update.StatusCode.Should().Be(400);
        update.ErrorMessage.Should().Be("Geometry coordinates are required.");
        writer.AppliedBatch.Should().BeNull();
    }

    private static Task<ODataCrudResult<Dictionary<string, object?>>> UpdateAsync(
        IFeatureWriter writer, string? ifMatch, string? ifNoneMatch, ParsedFeaturePayload? payload = null)
    {
        var reader = StoredRow();
        return Service(reader, writer).UpdateFeatureAsync(
            new ODataUpdateRequest(
                ODataCrudServiceFixture.LayerId,
                ODataCrudServiceFixture.ObjectId,
                payload ?? ODataCrudServiceFixture.Payload(new Dictionary<string, object?> { ["name"] = "south" }),
                "https://example.test",
                ifMatch,
                ifNoneMatch,
                ODataCrudServiceFixture.LayerId,
                false,
                ODataCrudServiceFixture.CreateNamedResource(),
                reader),
            CancellationToken.None);
    }

    private static Task<ODataCrudResult<object>> DeleteAsync(IFeatureWriter writer, string? ifMatch, string? ifNoneMatch)
    {
        var reader = StoredRow();
        return Service(reader, writer).DeleteFeatureAsync(
            new ODataDeleteRequest(
                ODataCrudServiceFixture.LayerId,
                ODataCrudServiceFixture.ObjectId,
                ifMatch,
                ifNoneMatch,
                ODataCrudServiceFixture.LayerId,
                ODataCrudServiceFixture.CreateNamedResource(),
                reader),
            CancellationToken.None);
    }

    private static IFeatureReader StoredRow()
        => ODataCrudServiceFixture.ReaderWithStoredRow(new Dictionary<string, object?> { ["name"] = "north" });

    private static ODataCrudService Service(IFeatureReader reader, IFeatureWriter writer)
        => ODataCrudServiceFixture.CreateCommittedService(reader, writer, new Honua.Infrastructure.Caching.ETagService());
}
