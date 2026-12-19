// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Db.Postgres.Features.SensorThings;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.SensorThings;

public sealed class SensorThingsParseBodyTests
{
    [UnitTheory]
    [InlineData("""{"name":"a","name":"b"}""")]
    [InlineData("""{"name":"a","properties":{"k":"1","k":"2"}}""")]
    [InlineData("""{"name":"a","items":[{"x":1,"x":2}]}""")]
    public void ParseBody_WithDuplicateJsonKeys_ThrowsValidationException(string json)
    {
        using var document = JsonDocument.Parse(json);

        var act = () => PostgresObservationStore.ParseBody(document.RootElement);

        act.Should().Throw<SensorThingsValidationException>()
            .WithMessage("*duplicate property names*");
    }

    [UnitTest]
    public void ParseBody_WithValidObject_ReturnsJsonObject()
    {
        using var document = JsonDocument.Parse("""{"name":"sensor-1","properties":{"k":"v"}}""");

        var parsed = PostgresObservationStore.ParseBody(document.RootElement);

        parsed["name"]!.GetValue<string>().Should().Be("sensor-1");
    }
}
