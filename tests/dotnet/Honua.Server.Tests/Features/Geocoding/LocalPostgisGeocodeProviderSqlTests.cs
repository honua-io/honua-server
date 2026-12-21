// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Geocoding.Features.Geocoding.Providers;
using Honua.TestKit.Attributes;
using Xunit;

namespace Honua.Server.Tests.Features.Geocoding;

public sealed class LocalPostgisGeocodeProviderSqlTests
{
    [UnitTest]
    public void BuildForwardGeocodeSql_UsesRankingWindowParameter()
    {
        var sql = LocalPostgisGeocodeProvider.BuildForwardGeocodeSql("\"public\".\"addrs\"", "search_text LIKE @t0");

        Assert.Contains("LIMIT @ranking_window", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("LIMIT {", sql, StringComparison.Ordinal);
    }

    [UnitTest]
    public void BuildSuggestSql_UsesLimitParameter()
    {
        var sql = LocalPostgisGeocodeProvider.BuildSuggestSql("\"public\".\"addrs\"");

        Assert.Contains("LIMIT @limit", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("LIMIT {", sql, StringComparison.Ordinal);
    }
}
