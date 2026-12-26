// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;

namespace Honua.Protocols.Ogc.Common;

internal static class OgcConformanceUris
{
    internal static readonly ImmutableArray<string> Common = ImmutableArray.Create(
        "http://www.opengis.net/spec/ogcapi-common-1/1.0/conf/core",
        "http://www.opengis.net/spec/ogcapi-common-1/1.0/conf/landing-page",
        "http://www.opengis.net/spec/ogcapi-common-1/1.0/conf/json",
        "http://www.opengis.net/spec/ogcapi-common-1/1.0/conf/html",
        "http://www.opengis.net/spec/ogcapi-common-2/1.0/conf/collections");

    // S_DWITHIN is outside CQL2 1.0; its third argument is a distance in meters.
    internal const string Cql2DistanceInMeters = "http://honua.dev/spec/ogcapi-features/1.0/conf/cql2-s-dwithin";

    internal static readonly ImmutableArray<string> VendorExtensions = ImmutableArray.Create(
        "http://honua.dev/spec/ogcapi-features/1.0/conf/ids-parameter",
        "http://honua.dev/spec/ogcapi-features/1.0/conf/properties-parameter",
        "http://honua.dev/spec/ogcapi-features/1.0/conf/batch-operations",
        "http://honua.dev/spec/ogcapi-features/1.0/conf/adhoc-query",
        Cql2DistanceInMeters);
}
