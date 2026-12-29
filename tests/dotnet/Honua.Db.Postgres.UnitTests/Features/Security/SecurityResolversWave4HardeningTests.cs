// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Security;
using Honua.Db.Postgres.Features.Security.ConnectionSecretResolvers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;
using Xunit;

namespace Honua.Db.Postgres.Tests.Features.Security;

[Trait("Tier", "Fast")]
public sealed class SecurityResolversWave4HardeningTests
{
    [Theory]
    [InlineData("sqlserver", "sql.example.com", "Data Source=sql.example.com,1433;Initial Catalog=gis;User ID=app")]
    [InlineData("mysql", "mysql.example.com", "Server=mysql.example.com;Port=3306;Database=gis")]
    [InlineData("oracle", "ora.example.com", "Data Source=ora.example.com:1521/gis;User Id=app;Password=pw")]
    public void SecretValueExtractor_NonPostgresEngine_EmitsNativeKeywords(
        string engine,
        string host,
        string expectedTokens)
    {
        var secret = $$"""{"username":"app","password":"pw","host":"{{host}}","dbname":"gis","engine":"{{engine}}"}""";

        var extracted = SecretValueExtractor.ExtractValue(secret);

        foreach (var token in expectedTokens.Split(';'))
        {
            extracted.Should().Contain(token);
        }

        extracted.Should().NotContain("Host=");
    }

    [Theory]
    [InlineData("""{"username":"app","password":"pw","host":"db.example.com","port":0,"engine":"postgres"}""")]
    [InlineData("""{"username":"app","password":"pw","host":"db.example.com","port":-1,"engine":"postgres"}""")]
    [InlineData("""{"username":"app","password":"pw","host":"db.example.com","port":65536,"engine":"postgres"}""")]
    [InlineData("""{"username":"app","password":"pw","host":"db.example.com","port":"70000","engine":"postgres"}""")]
    [InlineData("""{"username":"app","password":"pw","host":"db.example.com","port":5432,"engine":"unknown-db"}""")]
    public void SecretValueExtractor_OutOfRangePortOrUnknownEngine_ReturnsRawSecret(string secret)
    {
        SecretValueExtractor.ExtractValue(secret).Should().Be(secret);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task CompositeSecretResolver_ResolveSecretFreshAsync_EmptyValue_Throws(string? returned)
    {
        var inner = Substitute.For<IConnectionSecretResolver>();
        inner.ProviderName.Returns("vault");
        inner.ResolveSecretFreshAsync("vault:db", Arg.Any<CancellationToken>()).Returns(returned);
        var resolver = new CompositeSecretResolver([inner], NullLogger<CompositeSecretResolver>.Instance);

        var act = () => resolver.ResolveSecretFreshAsync("vault:db");

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData("a;Max Pool Size=999", "Host=db;Password='a;Max Pool Size=999'")]
    [InlineData("a'b;c", "Host=db;Password=\"a'b;c\"")]
    [InlineData("a'b\"c;d", "Host=db;Password=\"a'b\"\"c;d\"")]
    public async Task TemplateExpander_QuotesValuesWithDelimitersOrQuotes(string secretValue, string expected)
    {
        var result = await ConnectionStringSecretTemplateExpander.ExpandAsync(
            new SecretTemplateExpansionRequest
            {
                ConnectionStringTemplate = "Host=db;Password=${test:pw}",
                DirectPrefix = "test:",
                CanResolve = static key => key.StartsWith("test:", StringComparison.Ordinal),
                ResolveSecretAsync = (_, _) => Task.FromResult<string?>(secretValue)
            },
            CancellationToken.None);

        result.Should().Be(expected);
    }

    [Fact]
    public async Task EnvironmentSecretResolver_EnforcesTokenBoundaryHandlesBracesAndQuotes()
    {
        const string name = "HONUA_TEST_ENV_BOUNDARY_VALUE";
        var previous = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, "sec;ret");
        try
        {
            var resolver = new EnvironmentSecretResolver();

            var braced = await resolver.ResolveConnectionStringAsync($"Host=db;Password=${{env:{name}}};Application Name=prod_env:api");
            var bare = await resolver.ResolveConnectionStringAsync($"Host=db;Password=env:{name};Application Name=prod_env:api");

            braced.Should().Be("Host=db;Password='sec;ret';Application Name=prod_env:api");
            bare.Should().Be("Host=db;Password='sec;ret';Application Name=prod_env:api");
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, previous);
        }
    }

    [Fact]
    public async Task NullSecretResolver_ResolveConnectionStringAsync_RedactsTemplate()
    {
        var resolver = new NullSecretResolver();
        const string template = "Host=db;Username=app;Password=super-secret-value";

        var act = () => resolver.ResolveConnectionStringAsync(template);

        var ex = await act.Should().ThrowAsync<NotSupportedException>();
        ex.Which.Message.Should().NotContain("super-secret-value");
        ex.Which.Message.Should().NotContain(template);
    }

    [Fact]
    public async Task SecureConnectionDataSourceCache_RotationAndRelease_DisposesRetiredPoolCleanly()
    {
        using var cache = new SecureConnectionDataSourceCache(
            new ConfigurationBuilder().Build(),
            createDataSource: static cs => NpgsqlDataSource.Create(cs));

        using var oldLease = cache.Acquire("src", "Host=localhost;Database=a;Username=u;Password=p");
        using var newLease = cache.Acquire("src", "Host=localhost;Database=b;Username=u;Password=p");
        oldLease.DataSource.Should().NotBeSameAs(newLease.DataSource);
        oldLease.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => oldLease.DataSource.OpenConnectionAsync().AsTask());
    }

    [Fact]
    public void PrimaryDatabaseConnectionProviderAdapter_DisposesWrappedProvider()
    {
        var services = new ServiceCollection();
        var inner = new DisposableConnectionProvider();
        services.AddSingleton<IAdoNetDatabaseConnectionProvider>(inner);
        services.UseSecureConnectionProvider(new ConfigurationBuilder().Build());

        using (var sp = services.BuildServiceProvider())
        {
            var resolved = sp.GetRequiredService<IPrimaryDatabaseConnectionProvider>();
            resolved.Should().BeAssignableTo<IDisposable>();
        }

        inner.Disposed.Should().BeTrue();
    }

    private sealed class DisposableConnectionProvider : IAdoNetDatabaseConnectionProvider, IDisposable
    {
        public bool Disposed { get; private set; }
        public string GetConnectionString() => "Host=localhost;Database=test;";
        public Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default) => operation();
        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default) => operation();
        public void Dispose() => Disposed = true;
    }
}
