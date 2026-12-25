// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Import.FileImport;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;

namespace Honua.Import.UnitTests;

[Collection(ProcessMeasurement.Name)]
public sealed class ImportRejectedRowsDownloadTests
{
    [UnitTest]
    public void CsvValues_RowsWithManyColumns_AreWrittenInLinearTime()
    {
        const int columns = 10_000;
        const int rows = 60;
        string[] names = [.. Enumerable.Range(0, columns).Select(index => $"column_{index:D5}")];
        var row = new ImportRejectedRow
        {
            Reason = "invalid",
            SourcePropertiesJson = JsonSerializer.Serialize(names.ToDictionary(name => name, name => name))
        };

        var (written, used) = ProcessorTime.Measure(
            () => Enumerable.Range(0, rows).Select(_ => ImportRejectedRowsDownload.CsvValues(row, names)).ToList());

        used.Should().BeLessThan(TimeSpan.FromSeconds(4));
        written.Should().OnlyContain(values => values.Take(columns).SequenceEqual(names));
    }

    [UnitTest]
    public void CsvValues_RowWithoutSomeOfTheColumns_LeavesThemEmpty()
    {
        string[] names = ["first", "second", "third"];
        var row = new ImportRejectedRow { Reason = "invalid", SourceRow = 7, SourcePropertiesJson = """{"second":2,"third":null}""" };

        ImportRejectedRowsDownload.CsvValues(row, names).Should().Equal("", "2", "", "", "7", "invalid", "");
        ImportRejectedRowsDownload.CsvValues(row with { SourcePropertiesJson = null }, names).Should().Equal("", "", "", "", "7", "invalid", "");
    }
}
