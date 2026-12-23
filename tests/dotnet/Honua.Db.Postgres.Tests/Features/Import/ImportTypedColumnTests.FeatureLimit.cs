// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTheory]
    [Operation(Operations.Import)]
    [InlineData(ImportLoadMode.Append)]
    [InlineData(ImportLoadMode.Upsert)]
    [InlineData(ImportLoadMode.Replace)]
    public async Task ImportFileAsync_GeoJsonAboveTheFeatureLimit_IsRefusedAndTheTableIsUnchanged(ImportLoadMode mode)
    {
        const string threePlaces = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1,2]},"properties":{"name":"a","pop":1}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[3,4]},"properties":{"name":"b","pop":2}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[5,6]},"properties":{"name":"c","pop":3}}]}
            """;
        var target = await CreateAppendTargetAsync(new AppendTargetSource("feature_limit", "places.geojson", WholeNumberPopulation)
        {
            Limits = ImportLimits.Default with { MaxFeaturesPerFile = 2 },
        });

        var refused = await target.LoadAsync(mode, "next.geojson", threePlaces);

        refused.Success.Should().BeFalse("importing only part of the file must not look like a finished import");
        refused.ErrorCode.Should().Be(ImportValidationErrorCodes.FeatureLimitExceeded);
        refused.ErrorMessage.Should().Contain("more than 2 features");
        (await ScalarAsync(target, "SELECT string_agg(name, ',' ORDER BY name) FROM {0}")).Should().Be("base-1,base-2");
    }
}
