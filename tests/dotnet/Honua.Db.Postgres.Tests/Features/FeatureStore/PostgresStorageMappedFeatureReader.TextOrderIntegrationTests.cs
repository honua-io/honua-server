// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

public sealed partial class PostgresStorageMappedFeatureReaderEncodedFormatsIntegrationTests
{
    [IntegrationTest]
    public async Task Query_TextOrderedByCodePoint_IgnoresTheDatabaseCollation()
    {
        await _fixture.ExecuteAsync($"""
            INSERT INTO {_schema}.cities (objectid, name) VALUES (21, 'b'), (22, 'A'), (23, 'a'), (24, 'B'), (25, '_');
            """);
        var reader = CreateOmissionReader(CreateEnabledOmissionLogger(), "res-text-order");
        var order = new OrderByClause("name", ascending: true, MetadataV2FieldType.String) { ByCodePoint = true };

        var page = await reader.QueryPageAsync(1, new FeatureQuery { ObjectIds = [21L, 22L, 23L, 24L, 25L], OrderBy = [order], Limit = 10 });

        page.Items.Select(item => Convert.ToString(item.Attributes["name"], CultureInfo.InvariantCulture))
            .Should().Equal("A", "B", "_", "a", "b");
    }
}
