// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

// Layer 1 of the test service cannot be read although its table and columns are as published; layer 0 can.
public sealed class UnreadableLayerHost : IAsyncLifetime
{
    internal const string UnreadableLayerQuery = "/rest/services/test/FeatureServer/1/query?where=1%3D1&outFields=*&f=json";
    internal const string ReadableLayerQuery = "/rest/services/test/FeatureServer/0/query?where=1%3D1&outFields=*&f=json";

    internal WebAppFixture App { get; }

    internal LogEventCapture Logs { get; } = new();

    public UnreadableLayerHost()
        => App = new WebAppFixture().ConfigureServices(services => services.AddSingleton<ILoggerProvider>(Logs));

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();
        await using var connection = await App.Postgres.GetConnectionAsync(App.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO features (layer_id, geometry, attributes)
            SELECT layer, ST_SetSRID(ST_MakePoint(-157.8, 21.3), 4326), jsonb_build_object('name', 'row')
            FROM generate_series(0, 1) AS layer;
            ALTER TABLE features RENAME TO features_stored;
            CREATE FUNCTION is_readable(layer int) RETURNS boolean LANGUAGE plpgsql AS $body$
            BEGIN
                IF layer = 1 THEN RAISE EXCEPTION 'stored rows unreadable' USING ERRCODE = 'XX001'; END IF;
                RETURN true;
            END $body$;
            CREATE VIEW features AS SELECT * FROM features_stored WHERE is_readable(layer_id);
            """;
        await command.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => App.DisposeAsync();

    internal async Task<int?> QueryErrorCodeAsync(string path)
    {
        using var response = await App.Client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.TryGetProperty("error", out var error) ? error.GetProperty("code").GetInt32() : null;
    }
}
