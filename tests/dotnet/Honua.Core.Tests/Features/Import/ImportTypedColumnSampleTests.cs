// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Core.Tests.Features.Import;

[Protocol(ProtocolNames.TestQuality)]
public sealed class ImportTypedColumnSampleTests
{
    [UnitTest]
    [Operation(Operations.Import)]
    public void Mismatch_ColumnAtTheThreshold_TypedAndTheOddValueRejected()
    {
        var inference = Sampled("score", "91", "88", "75", "82", "eighty");

        inference.Mismatch("score", "eighty").Should().Contain("'eighty'").And.Contain("numbers").And.Contain("80%");
        inference.Mismatch("score", "64").Should().BeNull();
        inference.Mismatch("score", "").Should().BeNull();
        Observe(inference, "score", "91", "88", "75", "82");
        inference.Resolve().Should().ContainSingle().Which.PostgresType.Should().Be("bigint");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void ValueWarnings_ColumnBelowTheThreshold_KeptAsTextWithExamplesAndRows()
    {
        var inference = Sampled("score", "91", "88", "75", "high", "low");
        Observe(inference, "score", "91", "88", "75", "high", "low");

        inference.Mismatch("score", "high").Should().BeNull();
        var columns = inference.Resolve();
        columns.Should().ContainSingle().Which.PostgresType.Should().Be("text");
        inference.ValueWarnings(columns).Should().ContainSingle().Which.Should()
            .Contain("Column 'score' was kept as text").And.Contain("3 of 5").And.Contain("'high' (row 4)").And.Contain("'low' (row 5)");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void Mismatch_LeadingZeroCodesInTheSample_ColumnStaysTextWithoutRejections()
    {
        var inference = Sampled("zip", "96813", "02134", "96720", "96740", "96815");

        inference.Mismatch("zip", "ABC").Should().BeNull();
        Observe(inference, "zip", "96813", "02134");
        var columns = inference.Resolve();
        columns.Should().ContainSingle().Which.PostgresType.Should().Be("text");
        inference.ValueWarnings(columns).Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void Mismatch_NumberTooLongToStore_RejectedInANumberColumn()
    {
        var inference = Sampled("depth", "1.5", "2.5");

        inference.Mismatch("depth", "1." + new string('0', 70)).Should().Contain("is not a number");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void ValueWarnings_ColumnFirstSeenAfterTheSample_KeptAsTextAndNamed()
    {
        var inference = Sampled("name", "alpha");
        inference.Observe("rank", "1", 1_001);
        inference.Observe("rank", "first", 1_002);

        var columns = inference.Resolve();
        columns.Single(column => column.Name == "rank").PostgresType.Should().Be("text");
        inference.ValueWarnings(columns).Should().ContainSingle().Which.Should()
            .Contain("Column 'rank' first appears after the sampled rows").And.Contain("'first' (row 1002)");
    }

    private static ImportTypedColumnInference Sampled(string column, params string[] values)
    {
        var inference = new ImportTypedColumnInference();
        for (var index = 0; index < values.Length; index++)
        {
            inference.Sample(column, values[index], index + 1);
        }

        inference.DecideSample();
        return inference;
    }

    private static void Observe(ImportTypedColumnInference inference, string column, params string[] values)
    {
        for (var index = 0; index < values.Length; index++)
        {
            inference.Observe(column, values[index], index + 1);
        }
    }
}
