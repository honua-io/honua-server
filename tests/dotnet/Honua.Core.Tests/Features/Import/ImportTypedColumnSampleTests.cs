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
            .Contain("Column 'score' was kept as text").And.Contain("3 of 5").And.Contain("'high' (row 4)").And.Contain("'low' (row 5)")
            .And.Contain("below the 80% a number column needs").And.NotContain("a a ");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void ValueWarnings_OneOfTwoNonEmptyValuesIsNumeric_UsesSingularAndNoDoubledArticle()
    {
        var inference = Sampled("score", "91", "N/A", "high");
        Observe(inference, "score", "91", "N/A", "high");

        var columns = inference.Resolve();
        inference.ValueWarnings(columns).Should().ContainSingle().Which.Should()
            .Contain("only 1 of 2 non-empty values in the first rows is a number")
            .And.Contain("below the 80% a number column needs")
            .And.NotContain("a a ");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void ValueWarnings_UnreadableGeometryColumn_TextWithoutAColumnWarning()
    {
        var inference = new ImportTypedColumnInference();
        inference.Sample("longitude", "-157.8", 4);
        inference.Sample("longitude", "abc", 9);
        inference.KeepUnreadableGeometryAsText(["Longitude"]);
        inference.DecideSample();
        Observe(inference, "longitude", "-157.8", "abc", "-155.1");

        inference.Mismatch("longitude", "west").Should().BeNull();
        var columns = inference.Resolve();
        columns.Should().ContainSingle().Which.PostgresType.Should().Be("text");
        inference.ValueWarnings(columns).Should().BeEmpty();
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

    [UnitTheory]
    [Operation(Operations.Import)]
    [InlineData("0.12345678901234567")]
    [InlineData("12345678901234567890")]
    [InlineData("00501")]
    public void Mismatch_CodeAfterTheSampleInANumberColumn_KeepsTheRowAndTheColumnAsText(string code)
    {
        var inference = Sampled("reading", "1.5", "2.5");
        inference.Observe("reading", "1.5", 1);

        inference.Mismatch("reading", code).Should().BeNull();
        inference.Observe("reading", code, 1_001);
        inference.Mismatch("reading", "high").Should().Contain("is not a number");

        var columns = inference.Resolve();
        columns.Should().ContainSingle().Which.PostgresType.Should().Be("text");
        inference.ValueWarnings(columns).Should().ContainSingle().Which.Should()
            .Contain("Column 'reading' was kept as text").And.Contain($"'{code}' (row 1001)");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void Mismatch_CodeForAColumnTheTargetStoresAsNumbers_RejectsTheRow()
    {
        var inference = Sampled("reading", "1", "2");
        inference.KeepNumberColumns(["reading"]);

        inference.Mismatch("reading", "00501").Should().Contain("'00501'");
        inference.Mismatch("reading", "501").Should().BeNull();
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

    [UnitTest]
    [Operation(Operations.Import)]
    public void Mismatch_NamesDifferingOnlyByCase_NotEnforced()
    {
        var inference = new ImportTypedColumnInference(preserveStringScalars: true);
        for (var row = 1; row <= 4; row++)
        {
            inference.Sample("Score", row, row);
        }

        inference.Sample("score", "high", 5);
        inference.DecideSample();

        inference.Mismatch("score", "high").Should().BeNull();
        inference.Mismatch("Score", "low").Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void Mismatch_ManyEmptyPropertiesBeforeTheColumns_EnforcedAndCaseVariantsSeen()
    {
        var inference = new ImportTypedColumnInference(preserveStringScalars: true);
        for (var index = 0; index < 1_500; index++)
        {
            inference.Sample($"empty_{index}", null, 1);
        }

        for (var row = 1; row <= 4; row++)
        {
            inference.Sample("Score", row, row);
            inference.Sample("Depth", row, row);
        }

        inference.Sample("depth", "deep", 5);
        inference.DecideSample();

        inference.Mismatch("Score", "high").Should().Contain("'high'");
        inference.Mismatch("Depth", "shallow").Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void Mismatch_CaseVariantAfterTheSample_StopsEnforcingTheColumn()
    {
        var inference = Sampled("Score", "91", "88", "75", "82");
        Observe(inference, "Score", "91", "88", "75", "82");
        inference.Observe("score", "high", 1_001);

        inference.Mismatch("Score", "low").Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void SampledPostgresType_MixedNumericAndTextValues_ReturnsTextRegardlessOfRowOrder()
    {
        Sampled("key", "1", "A").SampledPostgresType("key").Should().Be("text");
        Sampled("key", "A", "1").SampledPostgresType("key").Should().Be("text");
        Sampled("key", "1", "2").SampledPostgresType("key").Should().Be("bigint");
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
