// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Configuration;

namespace Honua.Core.Configuration;

public enum ServerSurfacePlane
{
    All = 0,
    Public = 1,
    Admin = 2
}

public sealed class ServerSurfacePlaneOptions
{
    public const string SectionName = "Server";
    public const string ConfigurationKey = "Server:SurfacePlane";
    public const string EnvironmentVariable = "HONUA_SURFACE_PLANE";

    public ServerSurfacePlane SurfacePlane { get; set; } = ServerSurfacePlane.All;
}

public readonly record struct ServerSurfacePlaneResolution
{
    public required ServerSurfacePlaneSelection Selection { get; init; }

    public string? Error { get; init; }

    public bool IsValid => Error is null;
}

public sealed class ServerSurfacePlaneSelection
{
    public static ServerSurfacePlaneSelection All { get; } = new(ServerSurfacePlane.All);
    public static ServerSurfacePlaneSelection Public { get; } = new(ServerSurfacePlane.Public);
    public static ServerSurfacePlaneSelection Admin { get; } = new(ServerSurfacePlane.Admin);

    private ServerSurfacePlaneSelection(ServerSurfacePlane plane)
    {
        Plane = plane;
    }

    public ServerSurfacePlane Plane { get; }

    public bool IncludesPublic => Plane is ServerSurfacePlane.All or ServerSurfacePlane.Public;

    public bool IncludesAdmin => Plane is ServerSurfacePlane.All or ServerSurfacePlane.Admin;

    public bool IsPublicOnly => Plane == ServerSurfacePlane.Public;

    public bool IsAdminOnly => Plane == ServerSurfacePlane.Admin;

    public string WireName => Plane switch
    {
        ServerSurfacePlane.Public => "public",
        ServerSurfacePlane.Admin => "admin",
        _ => "all"
    };

    public static ServerSurfacePlaneSelection For(ServerSurfacePlane plane) => plane switch
    {
        ServerSurfacePlane.All => All,
        ServerSurfacePlane.Public => Public,
        ServerSurfacePlane.Admin => Admin,
        _ => throw new ArgumentOutOfRangeException(nameof(plane), plane, "Unsupported server surface plane.")
    };

    public static ServerSurfacePlaneSelection Resolve(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var result = ResolveResult(configuration);
        if (!result.IsValid)
        {
            throw new InvalidOperationException(result.Error);
        }

        return result.Selection;
    }

    public static ServerSurfacePlaneResolution ResolveResult(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var rawValue = configuration[ServerSurfacePlaneOptions.ConfigurationKey];
        var sourceKey = ServerSurfacePlaneOptions.ConfigurationKey;
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            rawValue = configuration[ServerSurfacePlaneOptions.EnvironmentVariable];
            sourceKey = ServerSurfacePlaneOptions.EnvironmentVariable;
        }

        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return new ServerSurfacePlaneResolution { Selection = All };
        }

        if (Parse(rawValue) is { } plane)
        {
            return new ServerSurfacePlaneResolution { Selection = For(plane) };
        }

        return new ServerSurfacePlaneResolution
        {
            Selection = All,
            Error = $"{sourceKey} value '{rawValue.Trim()}' is invalid. Allowed values: All, Public, Admin."
        };
    }

    public static ServerSurfacePlane? Parse(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return null;
        }

        var trimmed = rawValue.Trim();
        if (string.Equals(trimmed, "All", StringComparison.OrdinalIgnoreCase))
        {
            return ServerSurfacePlane.All;
        }

        if (string.Equals(trimmed, "Public", StringComparison.OrdinalIgnoreCase))
        {
            return ServerSurfacePlane.Public;
        }

        if (string.Equals(trimmed, "Admin", StringComparison.OrdinalIgnoreCase))
        {
            return ServerSurfacePlane.Admin;
        }

        return null;
    }
}
