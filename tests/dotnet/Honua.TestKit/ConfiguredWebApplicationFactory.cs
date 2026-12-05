// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Honua.TestKit;

internal static class ConfiguredWebApplicationFactory
{
    private static readonly object _testEnvironmentGate = new();

    public static WebApplicationFactory<Program> Create(
        Action<IWebHostBuilder> configure,
        string environmentName = "Test",
        IReadOnlyDictionary<string, string?>? bootstrapSettings = null)
    {
        ArgumentNullException.ThrowIfNull(configure);
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentName);
        return new DirectlyConfiguredFactory(configure, environmentName, bootstrapSettings);
    }

    internal static IHost StartInTestEnvironment(Func<IHost> startHost)
        => StartInEnvironment(startHost, "Test", enableTestSchemaHeaders: true);

    internal static IHost StartInEnvironment(
        Func<IHost> startHost,
        string environmentName,
        bool enableTestSchemaHeaders)
    {
        ArgumentNullException.ThrowIfNull(startHost);
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentName);

        lock (_testEnvironmentGate)
        {
            var dotnetEnvironment = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT");
            var aspnetCoreEnvironment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
            var schemaHeaders = Environment.GetEnvironmentVariable("HONUA_TEST_SCHEMA_HEADERS");
            try
            {
                Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", environmentName);
                Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", environmentName);
                if (enableTestSchemaHeaders)
                {
                    Environment.SetEnvironmentVariable("HONUA_TEST_SCHEMA_HEADERS", "true");
                }
                else
                {
                    Environment.SetEnvironmentVariable("HONUA_TEST_SCHEMA_HEADERS", null);
                }
                return startHost();
            }
            finally
            {
                Environment.SetEnvironmentVariable("DOTNET_ENVIRONMENT", dotnetEnvironment);
                Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", aspnetCoreEnvironment);
                Environment.SetEnvironmentVariable("HONUA_TEST_SCHEMA_HEADERS", schemaHeaders);
            }
        }
    }

    private sealed class DirectlyConfiguredFactory(
        Action<IWebHostBuilder> configure,
        string environmentName,
        IReadOnlyDictionary<string, string?>? bootstrapSettings) : WebApplicationFactory<Program>
    {
        private readonly Action<IWebHostBuilder> _configure = configure;
        private readonly string _environmentName = environmentName;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // Pin the requested environment on the builder instead of leaving it to the
            // process. WebApplicationFactory builds this web host builder before CreateHost
            // takes _testEnvironmentGate, and the builder snapshots every ASPNETCORE_* variable
            // when it is constructed, layered over WebApplicationFactory's own Development
            // default. Unpinned, the host's environment was whatever ASPNETCORE_ENVIRONMENT
            // another host held at that instant: usually unset (Development), but "Test" while
            // a concurrent host was inside StartInEnvironment — and a Test host skips the
            // infrastructure composition root unless it opts in. Callers may still
            // override this in their own configure delegate.
            builder.UseEnvironment(_environmentName);
            Infrastructure.TestHostHttpClientLifetime.Apply(builder);
            _configure(builder);
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            if (bootstrapSettings is not null)
            {
                builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(bootstrapSettings));
            }

            return StartInEnvironment(
                () => base.CreateHost(builder),
                _environmentName,
                enableTestSchemaHeaders: string.Equals(_environmentName, "Test", StringComparison.OrdinalIgnoreCase));
        }
    }
}
