// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Monitoring;

// Marks an endpoint whose pattern comes from configuration or a plugin. Error reports name it by one of these templates.
internal sealed class FixedRouteTemplateMetadata
{
    public static FixedRouteTemplateMetadata Plugin { get; } = new("/plugins/{custom}");

    public static FixedRouteTemplateMetadata MetricsPath { get; } = new("configured-metrics-path");

    public static FixedRouteTemplateMetadata EventPath { get; } = new("configured-event-path");

    private FixedRouteTemplateMetadata(string template) => Template = template;

    public string Template { get; }
}
