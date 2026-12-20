// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server;

public static partial class EndpointRegistry
{
    private static IReadOnlyList<EndpointDefinition> AssetEndpoints =>
    [
        new("GET", "/api/v1/assets/profiles"),
        new("POST", "/api/v1/assets/profiles"),
        new("GET", "/api/v1/assets/profiles/{profileId}"),
        new("PUT", "/api/v1/assets/profiles/{profileId}"),
        new("POST", "/api/v1/admin/work-programmes/preview"),
        new("GET", "/api/v1/tasks"),
        new("POST", "/api/v1/tasks"),
        new("GET", "/api/v1/tasks/{taskId}"),
        new("POST", "/api/v1/tasks/{taskId}/transitions"),
        new("POST", "/api/v1/tasks/{taskId}/completion"),
        new("GET", "/api/v1/tasks/{taskId}/history"),
        new("POST", "/api/v1/tasks/{taskId}/attachments"),
        new("GET", "/api/v1/tasks/{taskId}/attachments/{attachmentId}"),
        new("PUT", "/api/v1/tasks/{taskId}/request-photos/{photoId}"),
        new("GET", "/api/v1/tasks/{taskId}/request-photos"),
        new("GET", "/api/v1/tasks/{taskId}/request-photos/{photoId}"),
        new("GET", "/api/v1/tasks/{taskId}/request-photos/{photoId}/content"),
    ];
}
