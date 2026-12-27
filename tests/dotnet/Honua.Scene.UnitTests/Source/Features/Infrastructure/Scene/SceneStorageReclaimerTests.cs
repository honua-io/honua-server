// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Scene;
using Honua.TestKit.Attributes;

namespace Honua.Scene.UnitTests.Source.Features.Infrastructure.Scene;

public sealed class SceneStorageReclaimerTests
{
    [UnitTest]
    public void IsReferencedOrContainsReferencedRoot_ProtectsExactAndNestedRootsOnly()
    {
        var sep = Path.DirectorySeparatorChar;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Join(Path.GetTempPath(), "scene-reclaim-root")));
        var referenced = new HashSet<string>(StringComparer.Ordinal)
        {
            $"{root}{sep}active",
            $"{root}{sep}parent{sep}nested-child",
        };

        SceneStorageReclaimer.IsReferencedOrContainsReferencedRoot($"{root}{sep}active", referenced)
            .Should().BeTrue();
        SceneStorageReclaimer.IsReferencedOrContainsReferencedRoot($"{root}{sep}parent", referenced)
            .Should().BeTrue("recursive delete of a parent directory would wipe the nested active AssetRoot");
        SceneStorageReclaimer.IsReferencedOrContainsReferencedRoot($"{root}{sep}active-old", referenced)
            .Should().BeFalse("sibling directories sharing a name prefix must still be reclaimable");
        SceneStorageReclaimer.IsReferencedOrContainsReferencedRoot($"{root}{sep}orphan", referenced)
            .Should().BeFalse();
    }
}
