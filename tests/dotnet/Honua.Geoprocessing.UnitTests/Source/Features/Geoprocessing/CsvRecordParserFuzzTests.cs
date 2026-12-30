// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;
using Honua.TestKit.Fuzzing;

namespace Honua.Server.Tests.Features.Geoprocessing;

public sealed class CsvRecordParserFuzzTests
{
    private const int Iterations = 10_000;
    private const int MaxRows = 5_000;

    [UnitTest]
    public void CsvRecordParser_ChangedText_IsReadOrRefusedInAFiniteNumberOfRows()
    {
        char[] delimiters = [',', ';', '\t', '|', '"'];
        string[] seeds =
        [
            "a,b,c\n1,2,3",
            "\uFEFF\"a\",\"b\"\"c\",\"d\ne\"\r\n1,2,3",
            "\"unclosed\nrow",
            "\"a\"trailing,b\n1,2",
            "  \"quoted\",  plain  \r1,2",
            "\"a\nb\"bad,c"
        ];
        string[] tokens = ["\"", "\"\"", ",", ";", "\r", "\n", "\r\n", "\uFEFF", "\0", "\ud800"];
        var mutator = new FuzzMutator(new Random(20260420), tokens, "\",;\t|\r\n ab\0");
        var records = new FuzzTarget("CsvRecordParser", typeof(TransformInputException));
        var findings = new FuzzFindings();
        findings.Repeat(Iterations, i =>
        {
            var text = mutator.Next(seeds, i);
            findings.Check(records, text, () =>
            {
                var parser = new CsvRecordParser(text, delimiters[i % delimiters.Length]);
                var rows = 0;
                while (rows <= MaxRows && parser.ReadNext(CancellationToken.None) is not null)
                {
                    rows++;
                }

                if (rows > MaxRows)
                {
                    findings.Record("CsvRecordParser:too-many-rows", text);
                }

                return rows > 0;
            });
        });

        findings.AssertEmpty();
    }
}
