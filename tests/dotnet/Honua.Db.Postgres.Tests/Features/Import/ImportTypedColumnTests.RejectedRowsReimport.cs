// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task ImportFileAsync_AppendCorrectedRejectedRowsDownload_DropsTheDiagnosticColumns()
    {
        var target = await CreateAppendTargetAsync(
            "rejected_retry", "base.csv", "name,units,longitude,latitude\nbase-1,10,-157.1,21.3\nbase-2,20,-157.2,21.3\n");
        const string correctedDownload = """
            name,units,wkt,_honua_row,_honua_reason,_honua_field
            fixed-3,30,POINT(-157.3 21.3),3,"'units' value 'many' is not a number",units
            """;

        var appended = await target.AppendAsync("base-rejected-rows.csv", correctedDownload);

        appended.Success.Should().BeTrue(appended.ErrorMessage);
        appended.TypedColumns.Should().NotContain(column => column.Name.StartsWith("_honua_", StringComparison.Ordinal));
        (await ScalarAsync(target, """
            SELECT coalesce(string_agg(column_name::text, ','), '') FROM information_schema.columns
            WHERE table_schema = '{1}' AND table_name = '{2}' AND column_name LIKE '\_honua\_%'
            """)).Should().BeEmpty();
        (await ScalarAsync(target, "SELECT count(*)::text FROM {0} WHERE properties ?| array['_honua_row', '_honua_reason', '_honua_field']")).Should().Be("0");
        (await ScalarAsync(target, "SELECT units::text FROM {0} WHERE name = 'fixed-3'")).Should().Be("30");
    }
}
