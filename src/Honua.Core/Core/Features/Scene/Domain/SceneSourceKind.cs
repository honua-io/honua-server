// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Scene.Domain;

public enum SceneSourceKind
{
    FeatureLayer,
    Archive,
    Model,
    CityGml,
    PointCloud,
    Copc,
}

public static class SceneSourceKindExtensions
{
    public static string ToWireValue(this SceneSourceKind kind) => kind switch
    {
        SceneSourceKind.FeatureLayer => "feature_layer",
        SceneSourceKind.Archive => "archive",
        SceneSourceKind.Model => "model",
        SceneSourceKind.CityGml => "citygml",
        SceneSourceKind.PointCloud => "pointcloud",
        SceneSourceKind.Copc => "copc",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown scene source kind."),
    };
}
