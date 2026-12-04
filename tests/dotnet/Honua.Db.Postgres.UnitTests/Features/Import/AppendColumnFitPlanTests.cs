// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.Import;

[Protocol(ProtocolNames.TestQuality)]
public sealed class AppendColumnFitPlanTests
{
    [UnitTest]
    [Operation(Operations.Import)]
    public void From_ExactDecimalsInWholeNumberColumn_WidensToDecimalWithWarning()
    {
        var plan = AppendColumnFitPlan.From([WholeNumbers(new AppendMisfitValue(2, "1.5")) with { ExactDecimalMisfits = 1 }]);

        plan.ThrowIfRefused();
        plan.ColumnsToWidenToDecimal.Should().Equal("pop");
        plan.Warnings.Should().ContainSingle().Which.Should().Contain("'pop'").And.Contain("'1.5'");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void From_NumbersADecimalColumnWouldRound_RefusesInsteadOfRounding()
    {
        var plan = AppendColumnFitPlan.From([WholeNumbers(new AppendMisfitValue(2, "1.5")) with
        {
            ExactDecimalMisfits = 1,
            InexactNumbers = 1
        }]);

        plan.ColumnsToWidenToDecimal.Should().BeEmpty();
        plan.Invoking(static candidate => candidate.ThrowIfRefused())
            .Should().Throw<InvalidDataException>().WithMessage("*'pop'*'1.5' (feature 2)*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void From_TextInWholeNumberColumn_RefusesNamingCountAndFirstFeatures()
    {
        var plan = AppendColumnFitPlan.From([WholeNumbers(
            new AppendMisfitValue(1, "many"), new AppendMisfitValue(4, "12345678901234567890")) with { ExactDecimalMisfits = 0 }]);

        plan.Invoking(static candidate => candidate.ThrowIfRefused())
            .Should().Throw<InvalidDataException>()
            .WithMessage("*'pop' holds whole numbers, and 2 value(s) do not fit, first 'many' (feature 1), '12345678901234567890' (feature 4)*");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void From_MissingValueMarkersOnly_KeepsTypeAndCountsThem()
    {
        var plan = AppendColumnFitPlan.From([new AppendColumnFit
        {
            Column = "units",
            PostgresType = "double precision",
            MissingMarkers = 2,
            MissingExample = "n/a"
        }]);

        plan.ThrowIfRefused();
        plan.ColumnsToWidenToDecimal.Should().BeEmpty();
        plan.Warnings.Should().ContainSingle().Which.Should().Contain("'units': 2 value(s) such as 'n/a'");
    }

    private static AppendColumnFit WholeNumbers(params AppendMisfitValue[] misfits) => new()
    {
        Column = "pop",
        PostgresType = "bigint",
        Misfits = misfits.Length,
        Examples = misfits
    };
}
