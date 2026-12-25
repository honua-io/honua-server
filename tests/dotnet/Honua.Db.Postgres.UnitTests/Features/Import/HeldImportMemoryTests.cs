// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

[Collection(ProcessMeasurement.Name)]
public sealed class HeldImportMemoryTests
{
    [UnitTest]
    public void Add_MoreKeysThanTheLimit_IsRefusedWithTheLimit()
    {
        var keys = new SeenImportKeys(maxKeys: 2);
        keys.Add("a").Should().BeTrue();
        keys.Add("b").Should().BeTrue();

        var addThird = () => keys.Add("c");

        addThird.Should().Throw<InvalidDataException>().WithMessage("*more than 2 different values in its key field*");
    }

    [UnitTest]
    public void Add_RepeatedKey_IsReportedAsSeen()
    {
        var keys = new SeenImportKeys(maxKeys: 2);

        keys.Add("a").Should().BeTrue();
        keys.Add("a").Should().BeFalse();
    }

    [UnitTest]
    public void Add_LongKeys_KeepsTheSameMemoryForEach()
    {
        const int count = 2_000;
        const long retainedAllowance = 5_000_000;
        var keys = new SeenImportKeys();
        var retainedBefore = GC.GetTotalMemory(forceFullCollection: true);

        for (var key = 0; key < count; key++)
        {
            keys.Add(key.ToString("D10000", System.Globalization.CultureInfo.InvariantCulture)).Should().BeTrue();
        }

        (GC.GetTotalMemory(forceFullCollection: true) - retainedBefore).Should().BeLessThan(retainedAllowance);
        GC.KeepAlive(keys);
    }

    [UnitTest]
    public void IsSpent_GeometryTextAndJson_AllCountTowardTheBudget()
    {
        using var document = JsonDocument.Parse($"[\"{new string('j', 1_000)}\"]");
        var line = new LineString([.. Enumerable.Range(0, 100).Select(index => new Coordinate(index, 0))]);

        IsSpentBy(new Feature(line, new AttributesTable())).Should().BeTrue();
        IsSpentBy(new Feature(null, new AttributesTable { { "text", new string('t', 1_000) } })).Should().BeTrue();
        IsSpentBy(new Feature(null, new AttributesTable { { "json", document.RootElement } })).Should().BeTrue();
        IsSpentBy(new Feature(new Point(1, 2), new AttributesTable { { "number", 1 } })).Should().BeFalse();
    }

    private static bool IsSpentBy(Feature feature)
    {
        var budget = new HeldFeatureBudget(maxBytes: 1_000);
        budget.Add(feature);
        return budget.IsSpent;
    }
}
