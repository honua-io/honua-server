// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Core.Tests.Features.Import;

[Protocol(ProtocolNames.TestQuality)]
public sealed class ImportTypedColumnMissingValueTests
{
    [UnitTest]
    [Operation(Operations.Import)]
    public void ValueWarnings_MissingValueMarkers_StoredEmptyInATypedColumn()
    {
        var inference = new ImportTypedColumnInference();
        foreach (var value in new[] { "1.5", "N/A", "2.25", "NA" })
        {
            inference.Observe("depth", value);
        }

        var columns = inference.Resolve();
        columns.Should().ContainSingle().Which.PostgresType.Should().Be("double precision");
        inference.ValueWarnings(columns).Should().ContainSingle().Which.Should().Contain("2 value(s) such as 'N/A'");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void Resolve_OnlyMissingValueMarkers_StaysText()
    {
        var inference = new ImportTypedColumnInference();
        inference.Observe("depth", "NA");
        inference.Observe("depth", "-");

        var columns = inference.Resolve();
        columns.Should().ContainSingle().Which.PostgresType.Should().Be("text");
        inference.ValueWarnings(columns).Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void ValueWarnings_DateTimesWithoutOffset_NamesTheColumnReadAsUtc()
    {
        var inference = new ImportTypedColumnInference();
        inference.Observe("observed_at", "2024-03-15 08:30:00");
        inference.Observe("observed_at", "2024-03-16 09:00:00");

        var columns = inference.Resolve();
        columns.Should().ContainSingle().Which.PostgresType.Should().Be("timestamp with time zone");
        inference.ValueWarnings(columns).Should().ContainSingle().Which.Should()
            .Contain("Column 'observed_at'").And.Contain("'2024-03-15 08:30:00'").And.Contain("read as UTC");
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public void ValueWarnings_DateTimesWithOffset_NoTimeZoneNotice()
    {
        var inference = new ImportTypedColumnInference();
        inference.Observe("observed_at", "2024-03-15T08:30:00-10:00");
        inference.Observe("observed_at", "2024-03-15T18:30:00Z");
        inference.Observe("logged_at", DateTimeOffset.UnixEpoch);

        inference.ValueWarnings(inference.Resolve()).Should().BeEmpty();
    }
}
