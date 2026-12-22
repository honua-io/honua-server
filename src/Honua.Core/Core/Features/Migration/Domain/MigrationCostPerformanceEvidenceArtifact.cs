// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Migration.Domain;

public static class MigrationCostPerformancePhases
{
    public const string Scan = "scan";

    public const string Manifest = "manifest";

    public const string Apply = "apply";

    public const string Import = "import";
}

public static class MigrationCostPerformanceSourceFamilies
{
    public const string GeoServicesRest = MigrationSourceKinds.GeoServicesRest;

    public const string GeoServerRest = "geoserver-rest";

    public const string OgcFeature = "ogc-feature";

    public const string OgcMapTileMetadata = "ogc-map-tile-metadata";

    public const string Coverage = "coverage";
}

public static class MigrationCostPerformanceFixtureSizes
{
    public const string Small = "small";

    public const string Medium = "medium";

    public const string Large = "large";
}
