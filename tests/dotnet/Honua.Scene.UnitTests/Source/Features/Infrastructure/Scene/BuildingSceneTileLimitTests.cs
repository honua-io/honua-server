// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Scene.Bim;
using Honua.Core.Features.Scene.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

public sealed class BuildingSceneTileLimitTests
{
    [UnitTest]
    public void Build_ProjectedTileRefused_BuildsNoTile()
    {
        var model = CityGmlReader.Read(CityGmlSceneFixtures.SingleBuildingGeographic());
        long? projected = null;
        var refusal = new SceneLimitExceededException(new SceneLimitDiagnostic(SceneLimit.OutputBytes, 1, 2));

        var act = () => BuildingSceneLayerBuilder.Build(
            model,
            (x, y, z) => (x, y, z),
            ensureTileFits: tileBytes =>
            {
                projected = tileBytes;
                throw refusal;
            });

        act.Should().Throw<SceneLimitExceededException>().Which.Should().BeSameAs(refusal);
        projected.Should().BePositive();
    }
}
