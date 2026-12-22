// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

public sealed partial class ApplyEditsIdempotencyStoreTests
{
    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public void RequestFingerprint_CoversTheEditsAndInSr()
    {
        var baseline = ApplyEditsRequestFingerprint.Of(AddRequest("a"));

        ApplyEditsRequestFingerprint.Of(AddRequest("a")).Should().Be(baseline);
        ApplyEditsRequestFingerprint.Of(AddRequest("b")).Should().NotBe(baseline);
        var reprojected = AddRequest("a");
        reprojected.InSr = "3857";
        ApplyEditsRequestFingerprint.Of(reprojected).Should().NotBe(baseline);
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public void RequestFingerprint_KeepsTheJsonTypeOfAttributeValues()
    {
        static ApplyEditsRequest WithCode(string json)
            => new()
            {
                Adds = [new GeoServicesFeature { Attributes = new Dictionary<string, object?> { ["code"] = JsonElement.Parse(json) } }]
            };

        ApplyEditsRequestFingerprint.Of(WithCode("7")).Should().NotBe(ApplyEditsRequestFingerprint.Of(WithCode("\"7\"")));
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public void RequestFingerprint_TreatsAnObjectIdAsOneDeleteWhateverItsEncoding()
    {
        var asNumber = ApplyEditsRequestFingerprint.Of(new ApplyEditsRequest { Deletes = [42L] });

        ApplyEditsRequestFingerprint.Of(new ApplyEditsRequest { Deletes = ["42"] }).Should().Be(asNumber);
        ApplyEditsRequestFingerprint.Of(new ApplyEditsRequest { Deletes = [double.PositiveInfinity] }).Should().NotBe(asNumber);
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public void ServiceRequestFingerprint_ChangesWhenALayerIsAdded()
    {
        var options = new ApplyEditsRequest();
        var layerA = new ServiceLayerEdits { Id = 0, Adds = AddRequest("a").Adds };
        var layerC = new ServiceLayerEdits { Id = 2, Adds = AddRequest("c").Adds };

        ApplyEditsRequestFingerprint.Of(options, [layerA])
            .Should().NotBe(ApplyEditsRequestFingerprint.Of(options, [layerA, layerC]));
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public void ParameterFingerprint_IgnoresARefreshedToken()
    {
        static Dictionary<string, StringValues> Calculate(string token, string where)
            => new() { ["where"] = where, ["calcExpression"] = "[]", ["token"] = token };

        var first = ApplyEditsRequestFingerprint.Of("calculate", Calculate("t1", "a = 1"));

        ApplyEditsRequestFingerprint.Of("calculate", Calculate("t2", "a = 1")).Should().Be(first);
        ApplyEditsRequestFingerprint.Of("calculate", Calculate("t1", "a = 2")).Should().NotBe(first);
        ApplyEditsRequestFingerprint.Of("append", Calculate("t1", "a = 1")).Should().NotBe(first);
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public void TryResolveKey_NoHeader_ReturnsNullKeyWithoutError()
    {
        var context = new DefaultHttpContext();

        var ok = ApplyEditsIdempotency.TryResolveKey(context, out var key, out var error);

        ok.Should().BeTrue();
        key.Should().BeNull();
        error.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public void TryResolveKey_ValidHeader_ReturnsTrimmedKey()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[ApplyEditsIdempotency.HeaderName] = "  abc-123  ";

        var ok = ApplyEditsIdempotency.TryResolveKey(context, out var key, out var error);

        ok.Should().BeTrue();
        error.Should().BeNull();
        key.Should().Be("abc-123");
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public void TryResolveKey_EmptyHeader_ReturnsError()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[ApplyEditsIdempotency.HeaderName] = "   ";

        var ok = ApplyEditsIdempotency.TryResolveKey(context, out var key, out var error);

        ok.Should().BeFalse();
        key.Should().BeNull();
        error.Should().NotBeNullOrEmpty();
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public void TryResolveKey_TooLongHeader_ReturnsError()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[ApplyEditsIdempotency.HeaderName] =
            new string('x', ApplyEditsIdempotency.MaxKeyLength + 1);

        var ok = ApplyEditsIdempotency.TryResolveKey(context, out _, out var error);

        ok.Should().BeFalse();
        error.Should().NotBeNullOrEmpty();
    }

    [UnitTest]
    [Operation(Operations.ApplyEdits)]
    public void TryResolveKey_ControlCharacter_ReturnsError()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers[ApplyEditsIdempotency.HeaderName] = "abc\u0001def";

        var ok = ApplyEditsIdempotency.TryResolveKey(context, out _, out var error);

        ok.Should().BeFalse();
        error.Should().NotBeNullOrEmpty();
    }
}
