// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Styling;

namespace Honua.Infrastructure.Helpers;

// Names the style as served, glyphs included: a client that cached it without them must not be told its copy is current.
internal static class ServedStyleEntityTag
{
    public static string Of(int storedVersion, string canonicalMapLibreJson)
        => SharedStyleIdentity.EntityTag(
            storedVersion,
            SharedStyleIdentity.ContentHash(StyleGlyphs.EnsureReferenced(canonicalMapLibreJson)));
}
