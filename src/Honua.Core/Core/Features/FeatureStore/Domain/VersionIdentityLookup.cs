// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FeatureStore.Domain;

public enum VersionVisibilityScope
{
    CallerVisible,
    IncludePrivate,
}

public readonly record struct VersionIdentityLookup(
    string? GdbVersion,
    string? CallerOwner,
    VersionVisibilityScope Visibility = VersionVisibilityScope.CallerVisible);
