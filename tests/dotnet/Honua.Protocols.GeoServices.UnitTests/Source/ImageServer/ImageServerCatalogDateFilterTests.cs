// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;

public sealed class ImageServerCatalogDateFilterTests
{
    [UnitTest]
    public void Apply_DateLiteralComparisons_AreChronologicalAndExcludeNulls()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
        CultureInfo.CurrentUICulture = CultureInfo.CurrentCulture;
        try
        {
            var evaluator = new ImageServerCatalogFilterEvaluator();

            evaluator.Apply(Items(), "AcquisitionDate > DATE '2023-06-01'")
                .Select(item => item.ObjectId).Should().Equal(2);
            evaluator.Apply(Items(), "AcquisitionDate = DATE '2024-01-15'")
                .Select(item => item.ObjectId).Should().Equal(2);
            evaluator.Apply(Items(), "AcquisitionDate <> DATE '2024-01-15'")
                .Select(item => item.ObjectId).Should().Equal(1);
            evaluator.Apply(Items(), "AcquisitionDate < DATE '2023-06-01'")
                .Select(item => item.ObjectId).Should().Equal(1);
            evaluator.Apply(Items(), "AcquisitionDate <= DATE '2023-01-01'")
                .Select(item => item.ObjectId).Should().Equal(1);
            evaluator.Apply(Items(), "AcquisitionDate IS NULL")
                .Select(item => item.ObjectId).Should().Equal(3);
            evaluator.Apply(Items(), "AcquisitionDate IS NOT NULL")
                .Select(item => item.ObjectId).Should().Equal(1, 2);
            evaluator.Apply(Items(), "AcquisitionDate > TIMESTAMP '2023-06-01 00:00:00'")
                .Select(item => item.ObjectId).Should().Equal(2);
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [UnitTest]
    public void Apply_DateStringAndEpochComparisons_AreChronological()
    {
        var evaluator = new ImageServerCatalogFilterEvaluator();

        evaluator.Apply(Items(), "AcquisitionDate > '2023-06-01'")
            .Select(item => item.ObjectId).Should().Equal(2);
        evaluator.Apply(Items(), "AcquisitionDate = '2024-01-15'")
            .Select(item => item.ObjectId).Should().Equal(2);
        evaluator.Apply(Items(), "AcquisitionDate = '2024-01-15T00:00:00Z'")
            .Select(item => item.ObjectId).Should().Equal(2);
        evaluator.Apply(Items(), "AcquisitionDate < '2023-06-01'")
            .Select(item => item.ObjectId).Should().Equal(1);
        evaluator.Apply(Items(), "AcquisitionDate >= 1704067200000")
            .Select(item => item.ObjectId).Should().Equal(2);
        evaluator.Apply(Items(), "AcquisitionDate < 1685577600000")
            .Select(item => item.ObjectId).Should().Equal(1);
        evaluator.Apply(Items(), "AcquisitionDate = 1705276800000")
            .Select(item => item.ObjectId).Should().Equal(2);
    }

    [UnitTest]
    public void Apply_WhereExceedingMaxFilterTextLength_ThrowsFilterException()
    {
        var evaluator = new ImageServerCatalogFilterEvaluator();
        var oversizedWhere = "Name = '" + new string('a', 256 * 1024) + "'";

        var act = () => evaluator.Apply(Items(), oversizedWhere);

        act.Should().Throw<ImageServerCatalogFilterException>()
            .WithMessage("*maximum length*");
    }

    private static ImageServerCatalogItem[] Items() =>
    [
        new()
        {
            ObjectId = 1,
            Name = "early",
            PixelType = "8BUI",
            AcquisitionDate = new DateTimeOffset(2023, 1, 1, 0, 0, 0, TimeSpan.Zero),
        },
        new()
        {
            ObjectId = 2,
            Name = "late",
            PixelType = "8BUI",
            AcquisitionDate = new DateTimeOffset(2024, 1, 15, 0, 0, 0, TimeSpan.Zero),
        },
        new()
        {
            ObjectId = 3,
            Name = "undated",
            PixelType = "8BUI",
            AcquisitionDate = null,
        },
    ];
}
