// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Scene.Domain;

public static class SceneGenerationErrorCodes
{
    public const string LayerNotFound = "SCENE_LAYER_NOT_FOUND";

    public const string LayerCrsUnknown = "SCENE_LAYER_CRS_UNKNOWN";

    public const string SourceLayerRestricted = "SCENE_SOURCE_LAYER_RESTRICTED";

    public const string SourceTableUnreadable = "SCENE_SOURCE_TABLE_UNREADABLE";

    public const string UnsupportedGeometryType = "SCENE_UNSUPPORTED_GEOMETRY_TYPE";

    public const string FeatureLimitExceeded = "SCENE_FEATURE_LIMIT_EXCEEDED";

    public const string ModelAssetInvalid = "SCENE_MODEL_ASSET_INVALID";

    public const string AttributeTypeUnsupported = "SCENE_ATTRIBUTE_TYPE_UNSUPPORTED";

    public const string SceneRegistrationConflict = "SCENE_REGISTRATION_CONFLICT";

    public const string OutputUnwritable = "SCENE_OUTPUT_UNWRITABLE";

    public const string AssetStoreUnwritable = "SCENE_ASSET_STORE_UNWRITABLE";

    public const string SourceTooLarge = "SCENE_SOURCE_TOO_LARGE";

    public const string OutputLimitExceeded = "SCENE_OUTPUT_LIMIT_EXCEEDED";

    public const string PointLimitExceeded = "SCENE_POINT_LIMIT_EXCEEDED";

    public const string DurationLimitExceeded = "SCENE_DURATION_LIMIT_EXCEEDED";

    public const string CapacityExhausted = "SCENE_CAPACITY_EXHAUSTED";

    public const string StorageExhausted = "SCENE_STORAGE_EXHAUSTED";

    public const string OptionsInvalid = "SCENE_OPTIONS_INVALID";
}
