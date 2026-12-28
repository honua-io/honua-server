// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Sockets;
using Honua.Core.Exceptions;
using Npgsql;

namespace Honua.Server.Tests.Features.Infrastructure.Errors;

internal sealed record DatabaseOutageScenario(string Name, Func<Exception> CreateException);

internal sealed record ProtocolQueryPath(string Protocol, string Path);

internal static class DatabaseOutageTestScenarios
{
    public static readonly string[] SecretMarkers =
    [
        "10.23.45.67",
        ":5432",
        "honua_secret_pw",
        "Npgsql",
        "SocketException",
        "57P01",
        "57P03",
    ];

    public static readonly IReadOnlyList<DatabaseOutageScenario> Outages =
    [
        new(
            "connection_refused",
            static () => new NpgsqlException(
                "Failed to connect to 10.23.45.67:5432 with password=honua_secret_pw",
                new SocketException((int)SocketError.ConnectionRefused))),
        new(
            "connection_reset",
            static () => new NpgsqlException(
                "Connection reset by 10.23.45.67:5432",
                new SocketException((int)SocketError.ConnectionReset))),
        new(
            "network_unreachable",
            static () => new NpgsqlException(
                "Network unreachable to 10.23.45.67:5432",
                new SocketException((int)SocketError.NetworkUnreachable))),
        new(
            "postgres_admin_shutdown",
            static () => new PostgresException(
                messageText: "terminating connection due to administrator command at 10.23.45.67:5432 password=honua_secret_pw",
                severity: "FATAL",
                invariantSeverity: "FATAL",
                sqlState: "57P01")),
        new(
            "postgres_cannot_connect_now",
            static () => new PostgresException(
                messageText: "the database system is starting up at 10.23.45.67:5432 password=honua_secret_pw",
                severity: "FATAL",
                invariantSeverity: "FATAL",
                sqlState: "57P03")),
        new(
            "service_unavailable_timeout",
            static () => new ServiceUnavailableException("Database pool unavailable at 10.23.45.67:5432")),
    ];

    public static readonly IReadOnlyList<ProtocolQueryPath> ProtocolPaths =
    [
        new("FeatureServer", "/rest/services/svc/FeatureServer/0/query"),
        new("MapServer", "/rest/services/svc/MapServer/export"),
        new("OGC API Features", "/ogc/features/collections/c1/items"),
        new("OGC API Tiles", "/ogc/tiles/collections/c1/tiles/WebMercatorQuad/0/0/0"),
        new("STAC", "/stac/collections/c1/items"),
        new("WFS", "/wfs"),
        new("WMS", "/wms"),
        new("Admin", "/api/v1/admin/services/svc/layers/0/export"),
    ];

    public static TheoryData<string, string> MatrixData()
    {
        var data = new TheoryData<string, string>();
        foreach (var protocol in ProtocolPaths)
        {
            foreach (var outage in Outages)
            {
                data.Add(protocol.Path, outage.Name);
            }
        }

        return data;
    }

    public static TheoryData<string> OutageNames()
    {
        var data = new TheoryData<string>();
        foreach (var outage in Outages)
        {
            data.Add(outage.Name);
        }

        return data;
    }

    public static Exception CreateOutage(string name)
        => Outages.Single(o => string.Equals(o.Name, name, StringComparison.Ordinal)).CreateException();
}
