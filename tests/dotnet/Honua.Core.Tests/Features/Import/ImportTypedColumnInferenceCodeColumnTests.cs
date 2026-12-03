// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.Core.Features.FileImport.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Core.Tests.Features.Import;

[Protocol(ProtocolNames.TestQuality)]
public sealed class ImportTypedColumnInferenceCodeColumnTests
{
    [UnitTheory]
    [Operation(Operations.Import)]
    [InlineData("02134", "96813")]
    [InlineData("06037101110", "15003000100")]
    [InlineData("12345678901234567890", "12345678901234567891")]
    [InlineData("-0012", "15")]
    [InlineData("+15", "16")]
    [InlineData("007.5", "1.5")]
    [InlineData("9007199254740993", "1.5")]
    [InlineData("12345678901234567.5", "1.5")]
    [InlineData("1e-400", "1.5")]
    public void Resolve_CsvCodeLikeNumbers_StayText(string first, string second)
    {
        var inference = CsvInference();
        inference.Observe("code", first);
        inference.Observe("code", second);

        inference.Resolve().Single().PostgresType.Should().Be("text");
    }

    [UnitTheory]
    [Operation(Operations.Import)]
    [InlineData("0", "15", "bigint")]
    [InlineData("-42", "9223372036854775807", "bigint")]
    [InlineData("0.5", "-0.25", "double precision")]
    [InlineData("12", "3.75", "double precision")]
    [InlineData("1.50", "2e3", "double precision")]
    [InlineData("0.0", "-1.5", "double precision")]
    public void Resolve_CsvOrdinaryNumbers_StayNumeric(string first, string second, string expectedType)
    {
        var inference = CsvInference();
        inference.Observe("measure", first);
        inference.Observe("measure", second);

        inference.Resolve().Single().PostgresType.Should().Be(expectedType);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task Resolve_CsvFileWithCodesAndMeasures_TypesEachColumnFromItsValues()
    {
        const string csv =
            "zip,geoid,big,population,area,lon,lat\n" +
            "02134,06037101110,12345678901234567890,1200,3.5,-71,42\n" +
            "96813,15003000100,12345678901234567891,880,12.25,-157,21\n";
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));

        var inference = CsvInference();
        await foreach (var feature in CsvFormatReader.ReadStreamingAsync(stream, CancellationToken.None))
        {
            foreach (var name in feature.Attributes.GetNames())
            {
                inference.Observe(name, feature.Attributes[name]);
            }
        }

        inference.Resolve()
            .Where(column => column.Name is "zip" or "geoid" or "big" or "population" or "area")
            .ToDictionary(column => column.Name, column => column.PostgresType)
            .Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["zip"] = "text",
                ["geoid"] = "text",
                ["big"] = "text",
                ["population"] = "bigint",
                ["area"] = "double precision"
            });
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void Resolve_LargeIntegerThenFraction_StaysText()
    {
        var inference = CsvInference();
        inference.Observe("value", 9_007_199_254_740_993L);
        inference.Observe("value", 1.5);

        inference.Resolve().Single().PostgresType.Should().Be("text");
    }

    private static ImportTypedColumnInference CsvInference()
        => new(preserveStringScalars: false, inferTemporalStrings: true);
}
