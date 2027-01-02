// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ServiceDefaults;

namespace Honua.Infrastructure.Middleware;

internal static partial class RequestTelemetryClassifier
{
    private const string VersionManagementServerSegment = "/VersionManagementServer";
    private const string SceneServerSegment = "/SceneServer";
    private const string GeocodeServerSegment = "/GeocodeServer";
    private const string OgcStylesPathPrefix = "/ogc/styles";

    private static readonly string[] _versionManagementOperations =
    [
        "versions", "versionInfos", "create", "delete", "alter", "startReading", "stopReading",
        "startEditing", "stopEditing", "reconcile", "inspectConflicts", "resolveConflicts", "post",
        "differences", "restoreRows", "purgeLock",
    ];

    private static string? ResolveServiceTypeProtocol(string path)
    {
        if (ContainsPathSegment(path, GeocodeServerSegment))
        {
            return HonuaTelemetry.Protocols.GeocodeServer;
        }

        if (ContainsPathSegment(path, VersionManagementServerSegment))
        {
            return HonuaTelemetry.Protocols.VersionManagementServer;
        }

        return ContainsPathSegment(path, SceneServerSegment)
            ? HonuaTelemetry.Protocols.SceneServer
            : null;
    }

    private static string? ResolveServiceTypeOperation(string path)
    {
        if (ContainsPathSegment(path, GeocodeServerSegment))
        {
            return ResolveGeocodeServerOperation(path);
        }

        if (ContainsPathSegment(path, VersionManagementServerSegment))
        {
            return ResolveVersionManagementOperation(path);
        }

        return ContainsPathSegment(path, SceneServerSegment)
            ? ResolveSceneServerOperation(path)
            : null;
    }

    private static string ResolveVersionManagementOperation(string path)
    {
        var trimmed = path.TrimEnd('/');
        var lastSegment = trimmed[(trimmed.LastIndexOf('/') + 1)..];
        var operation = Array.Find(
            _versionManagementOperations,
            candidate => string.Equals(candidate, lastSegment, StringComparison.OrdinalIgnoreCase));
        if (operation is not null)
        {
            return $"version.{operation}";
        }

        if (trimmed.Contains("/jobs/", StringComparison.OrdinalIgnoreCase))
        {
            return "version.jobStatus";
        }

        return trimmed.Contains("/versions/", StringComparison.OrdinalIgnoreCase)
            ? "version.info"
            : "metadata";
    }

    private static string ResolveSceneServerOperation(string path)
    {
        if (path.Contains("/nodepages/", StringComparison.OrdinalIgnoreCase))
        {
            return "scene.nodepage";
        }

        if (path.Contains("/geometries/", StringComparison.OrdinalIgnoreCase))
        {
            return "scene.geometry";
        }

        if (path.Contains("/textures/", StringComparison.OrdinalIgnoreCase))
        {
            return "scene.texture";
        }

        return path.Contains("/attributes/", StringComparison.OrdinalIgnoreCase)
            ? "scene.attribute"
            : "metadata";
    }

    private static string ResolveOgcStylesOperation(string path, string method)
    {
        var trimmed = path.TrimEnd('/');
        if (string.Equals(trimmed, $"{OgcStylesPathPrefix}/conformance", StringComparison.OrdinalIgnoreCase))
        {
            return "conformance";
        }

        if (string.Equals(trimmed, $"{OgcStylesPathPrefix}/openapi.json", StringComparison.OrdinalIgnoreCase))
        {
            return "api";
        }

        if (trimmed.EndsWith("/impact", StringComparison.OrdinalIgnoreCase))
        {
            return "style.impact";
        }

        if (trimmed.EndsWith("/metadata", StringComparison.OrdinalIgnoreCase))
        {
            return "style.metadata";
        }

        var readOperation = string.Equals(trimmed, OgcStylesPathPrefix, StringComparison.OrdinalIgnoreCase)
            ? "list"
            : "get";
        return $"style.{ResolveFeatureMethodOperation(method, readOperation)}";
    }
}
