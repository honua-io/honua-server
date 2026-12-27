// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Databricks.Features.Security;
using Honua.Db.MySql.Features.Security;
using Honua.Db.Oracle.Features.Security;
using Honua.Db.Postgres.Features.Security;
using Honua.Db.Snowflake.Features.Security;
using Honua.Db.SqlServer.Features.Security;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Infrastructure.Security;

public sealed class ResolvedConnectionTamperAndSslTests
{
    public sealed class ProviderTamperCase
    {
        public required string Provider { get; init; }

        public required string DeclaredHost { get; init; }

        public required int DeclaredPort { get; init; }

        public required string MatchingConnectionString { get; init; }

        public required string WrongHostConnectionString { get; init; }

        public required string WrongPortConnectionString { get; init; }

        public override string ToString() => Provider;
    }

    public sealed class EndpointTamperCase
    {
        public required string Label { get; init; }

        public required string Provider { get; init; }

        public required string DeclaredHost { get; init; }

        public required int DeclaredPort { get; init; }

        public required string ConnectionString { get; init; }

        public override string ToString() => Label;
    }

    private sealed class ResolverSpec
    {
        public required string Provider { get; init; }

        public required string DeclaredHost { get; init; }

        public required int DeclaredPort { get; init; }

        public required string ConnectionString { get; init; }

        public required bool UseSecretReference { get; init; }

        public SslMode SslMode { get; init; } = SslMode.Require;
    }

    public static IEnumerable<object[]> ProviderTamperCases =>
    [
        [new ProviderTamperCase
        {
            Provider = "mysql",
            DeclaredHost = "db.example.com",
            DeclaredPort = 3306,
            MatchingConnectionString = "Server=db.example.com;Port=3306;User ID=app;Password=secret;SSL Mode=Required",
            WrongHostConnectionString = "Server=attacker.example.net;Port=3306;User ID=app;Password=secret;SSL Mode=Required",
            WrongPortConnectionString = "Server=db.example.com;Port=3307;User ID=app;Password=secret;SSL Mode=Required",
        }],
        [new ProviderTamperCase
        {
            Provider = "sqlserver",
            DeclaredHost = "db.example.com",
            DeclaredPort = 1433,
            MatchingConnectionString = "Data Source=tcp:db.example.com,1433;User ID=app;Password=secret;Encrypt=true",
            WrongHostConnectionString = "Data Source=tcp:attacker.example.net,1433;User ID=app;Password=secret;Encrypt=true",
            WrongPortConnectionString = "Data Source=tcp:db.example.com,2433;User ID=app;Password=secret;Encrypt=true",
        }],
        [new ProviderTamperCase
        {
            Provider = "oracle",
            DeclaredHost = "db.example.com",
            DeclaredPort = 1521,
            MatchingConnectionString = "Data Source=(DESCRIPTION=(ADDRESS=(PROTOCOL=TCPS)(HOST=db.example.com)(PORT=1521))(CONNECT_DATA=(SERVICE_NAME=ORCL))(SECURITY=(SSL_SERVER_DN_MATCH=YES)));User ID=app;Password=secret",
            WrongHostConnectionString = "Data Source=(DESCRIPTION=(ADDRESS=(PROTOCOL=TCPS)(HOST=attacker.example.net)(PORT=1521))(CONNECT_DATA=(SERVICE_NAME=ORCL))(SECURITY=(SSL_SERVER_DN_MATCH=YES)));User ID=app;Password=secret",
            WrongPortConnectionString = "Data Source=(DESCRIPTION=(ADDRESS=(PROTOCOL=TCPS)(HOST=db.example.com)(PORT=1522))(CONNECT_DATA=(SERVICE_NAME=ORCL))(SECURITY=(SSL_SERVER_DN_MATCH=YES)));User ID=app;Password=secret",
        }],
        [new ProviderTamperCase
        {
            Provider = "snowflake",
            DeclaredHost = "org_account.us-east-1",
            DeclaredPort = 443,
            MatchingConnectionString = "account=org_account.us-east-1;user=app;password=secret;scheme=https",
            WrongHostConnectionString = "account=attacker_acct;user=app;password=secret;scheme=https",
            WrongPortConnectionString = "account=org_account.us-east-1;port=8443;user=app;password=secret;scheme=https",
        }],
        [new ProviderTamperCase
        {
            Provider = "databricks",
            DeclaredHost = "https://dbc-abc123.cloud.databricks.com",
            DeclaredPort = 443,
            MatchingConnectionString = "Host=dbc-abc123.cloud.databricks.com;WarehouseId=wh-1;Token=dapi-secret",
            WrongHostConnectionString = "Host=attacker.cloud.databricks.com;WarehouseId=wh-1;Token=dapi-secret",
            WrongPortConnectionString = "Host=dbc-abc123.cloud.databricks.com;Port=8443;WarehouseId=wh-1;Token=dapi-secret",
        }],
    ];

    public static IEnumerable<object[]> SubtleTamperCases =>
    [
        [new EndpointTamperCase { Label = "mysql-multi-host", Provider = "mysql", DeclaredHost = "db.example.com", DeclaredPort = 3306, ConnectionString = "Server=db.example.com,attacker.example.net;Port=3306;User ID=app;Password=secret;SSL Mode=Required" }],
        [new EndpointTamperCase { Label = "snowflake-host-override", Provider = "snowflake", DeclaredHost = "acme", DeclaredPort = 443, ConnectionString = "account=acme;host=attacker.example.net;user=app;password=secret;scheme=https" }],
        [new EndpointTamperCase { Label = "sqlserver-named-instance-missing-port", Provider = "sqlserver", DeclaredHost = "db.example.com", DeclaredPort = 1433, ConnectionString = @"Data Source=db.example.com\rogue;User ID=app;Password=secret;Encrypt=true" }],
        [new EndpointTamperCase { Label = "mysql-implicit-default-port", Provider = "mysql", DeclaredHost = "db.example.com", DeclaredPort = 3307, ConnectionString = "Server=db.example.com;User ID=app;Password=secret;SSL Mode=Required" }],
        [new EndpointTamperCase { Label = "sqlserver-implicit-default-port", Provider = "sqlserver", DeclaredHost = "db.example.com", DeclaredPort = 2433, ConnectionString = "Data Source=db.example.com;User ID=app;Password=secret;Encrypt=true" }],
        [new EndpointTamperCase { Label = "snowflake-implicit-default-port", Provider = "snowflake", DeclaredHost = "acme", DeclaredPort = 8443, ConnectionString = "account=acme;user=app;password=secret;scheme=https" }],
        [new EndpointTamperCase { Label = "databricks-implicit-default-port", Provider = "databricks", DeclaredHost = "dbc-abc123.cloud.databricks.com", DeclaredPort = 8443, ConnectionString = "Host=dbc-abc123.cloud.databricks.com;WarehouseId=wh-1;Token=dapi-secret" }],
    ];

    public static IEnumerable<object[]> VerifiedTlsCases =>
    [
        [new EndpointTamperCase { Label = "sqlserver-verifyfull", Provider = "sqlserver", DeclaredHost = "db.example.com", DeclaredPort = 1433, ConnectionString = "Data Source=tcp:db.example.com,1433;User ID=app;Password=secret;Encrypt=true" }],
        [new EndpointTamperCase { Label = "oracle-verifyfull", Provider = "oracle", DeclaredHost = "db.example.com", DeclaredPort = 1521, ConnectionString = "Data Source=(DESCRIPTION=(ADDRESS=(PROTOCOL=TCPS)(HOST=db.example.com)(PORT=1521))(CONNECT_DATA=(SERVICE_NAME=ORCL))(SECURITY=(SSL_SERVER_DN_MATCH=YES)));User ID=app;Password=secret" }],
        [new EndpointTamperCase { Label = "snowflake-verifyfull", Provider = "snowflake", DeclaredHost = "acme", DeclaredPort = 443, ConnectionString = "account=acme;user=app;password=secret;scheme=https" }],
        [new EndpointTamperCase { Label = "databricks-verifyfull", Provider = "databricks", DeclaredHost = "dbc-abc123.cloud.databricks.com", DeclaredPort = 443, ConnectionString = "Host=dbc-abc123.cloud.databricks.com;WarehouseId=wh-1;Token=dapi-secret" }],
    ];

    [UnitTheory]
    [MemberData(nameof(ProviderTamperCases))]
    public async Task ResolveConnectionString_WithoutAllowlist_EnforcesDeclaredHostAndPortForEveryNonPostgresProvider(
        ProviderTamperCase testCase)
    {
        foreach (var useSecret in new[] { false, true })
        {
            var matching = CreateResolverWithoutAllowlist(new ResolverSpec
            {
                Provider = testCase.Provider,
                DeclaredHost = testCase.DeclaredHost,
                DeclaredPort = testCase.DeclaredPort,
                ConnectionString = testCase.MatchingConnectionString,
                UseSecretReference = useSecret,
            });
            Assert.Equal(testCase.MatchingConnectionString, await matching.ResolveConnectionStringAsync("tamper-test"));

            await AssertTamperRejectedAsync(
                new ResolverSpec
                {
                    Provider = testCase.Provider,
                    DeclaredHost = testCase.DeclaredHost,
                    DeclaredPort = testCase.DeclaredPort,
                    ConnectionString = testCase.WrongHostConnectionString,
                    UseSecretReference = useSecret,
                },
                "resolved host does not match configured host");
            await AssertTamperRejectedAsync(
                new ResolverSpec
                {
                    Provider = testCase.Provider,
                    DeclaredHost = testCase.DeclaredHost,
                    DeclaredPort = testCase.DeclaredPort,
                    ConnectionString = testCase.WrongPortConnectionString,
                    UseSecretReference = useSecret,
                },
                "resolved port does not match configured port");
        }
    }

    [UnitTheory]
    [MemberData(nameof(SubtleTamperCases))]
    public async Task ResolveConnectionString_WithoutAllowlist_RejectsMultiHostAndImplicitDefaultPortTamper(
        EndpointTamperCase testCase)
    {
        var resolver = CreateResolverWithoutAllowlist(new ResolverSpec
        {
            Provider = testCase.Provider,
            DeclaredHost = testCase.DeclaredHost,
            DeclaredPort = testCase.DeclaredPort,
            ConnectionString = testCase.ConnectionString,
            UseSecretReference = true,
        });

        var failure = await Assert.ThrowsAsync<DataConnectionUnusableException>(() =>
            resolver.ResolveConnectionStringAsync("tamper-test"));

        Assert.Equal(ConnectionFailureReason.SecurityPolicy, failure.Reason);
    }

    [UnitTheory]
    [InlineData(SslMode.VerifyCa, "Required")]
    [InlineData(SslMode.VerifyFull, "Required")]
    [InlineData(SslMode.VerifyFull, "VerifyCA")]
    public async Task ResolveConnectionString_MySqlWeakerTlsCertificateMode_RefusesDowngrade(
        SslMode configuredMode,
        string resolvedMySqlSslMode)
    {
        var connectionString = $"Server=db.example.com;Port=3306;User ID=app;Password=secret;SSL Mode={resolvedMySqlSslMode}";
        foreach (var useSecret in new[] { false, true })
        {
            var resolver = CreateResolverWithoutAllowlist(new ResolverSpec
            {
                Provider = "mysql",
                DeclaredHost = "db.example.com",
                DeclaredPort = 3306,
                ConnectionString = connectionString,
                UseSecretReference = useSecret,
                SslMode = configuredMode,
            });

            var failure = await Assert.ThrowsAsync<DataConnectionUnusableException>(() =>
                resolver.ResolveConnectionStringAsync("tamper-test"));

            Assert.Equal(ConnectionFailureReason.SecurityPolicy, failure.Reason);
            Assert.Contains("requires SSL mode", failure.InnerException!.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [UnitTheory]
    [InlineData(SslMode.VerifyCa, "VerifyCA")]
    [InlineData(SslMode.VerifyCa, "VerifyFull")]
    [InlineData(SslMode.VerifyFull, "VerifyFull")]
    public async Task ResolveConnectionString_MySqlEqualOrStricterTlsCertificateMode_Resolves(
        SslMode configuredMode,
        string resolvedMySqlSslMode)
    {
        var connectionString = $"Server=db.example.com;Port=3306;User ID=app;Password=secret;SSL Mode={resolvedMySqlSslMode}";
        var resolver = CreateResolverWithoutAllowlist(new ResolverSpec
        {
            Provider = "mysql",
            DeclaredHost = "db.example.com",
            DeclaredPort = 3306,
            ConnectionString = connectionString,
            UseSecretReference = true,
            SslMode = configuredMode,
        });

        Assert.Equal(connectionString, await resolver.ResolveConnectionStringAsync("tamper-test"));
    }

    [UnitTheory]
    [MemberData(nameof(VerifiedTlsCases))]
    public async Task ResolveConnectionString_VerifiedTlsProviders_SatisfyVerifyFull(EndpointTamperCase testCase)
    {
        var resolver = CreateResolverWithoutAllowlist(new ResolverSpec
        {
            Provider = testCase.Provider,
            DeclaredHost = testCase.DeclaredHost,
            DeclaredPort = testCase.DeclaredPort,
            ConnectionString = testCase.ConnectionString,
            UseSecretReference = true,
            SslMode = SslMode.VerifyFull,
        });

        Assert.Equal(testCase.ConnectionString, await resolver.ResolveConnectionStringAsync("tamper-test"));
    }

    private static async Task AssertTamperRejectedAsync(
        ResolverSpec spec,
        string expectedReasonSubstring)
    {
        var resolver = CreateResolverWithoutAllowlist(spec);
        var failure = await Assert.ThrowsAsync<DataConnectionUnusableException>(() =>
            resolver.ResolveConnectionStringAsync("tamper-test"));
        Assert.Equal(ConnectionFailureReason.SecurityPolicy, failure.Reason);
        if (spec.Provider != "sqlserver")
        {
            Assert.Contains(expectedReasonSubstring, failure.InnerException!.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static SecureConnectionResolver CreateResolverWithoutAllowlist(ResolverSpec spec)
    {
        var connection = spec.UseSecretReference
            ? DataConnection.CreateWithSecretReference(
                "tamper-test", spec.DeclaredHost, spec.DeclaredPort, "analytics", "app",
                "env:POLICY_CONNECTION", "EnvironmentVariable", "test", sslRequired: true, sslMode: spec.SslMode)
            : DataConnection.CreateWithEncryptedCredentials(
                "tamper-test", spec.DeclaredHost, spec.DeclaredPort, "analytics", "app",
                [1], 1, "test", sslRequired: true, sslMode: spec.SslMode);
        connection.Provider = spec.Provider;

        var registry = Substitute.For<ISecureConnectionRegistry>();
        registry.GetConnectionByNameAsync("tamper-test", Arg.Any<CancellationToken>()).Returns(connection);
        var encryption = Substitute.For<IConnectionEncryptionService>();
        encryption.DecryptConnectionStringAsync(Arg.Any<Guid>(), Arg.Any<byte[]>(), Arg.Any<int>()).Returns(spec.ConnectionString);
        var secrets = Substitute.For<IRequestSecretReferenceResolver>();
        secrets.ResolveDataConnectionSecretAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(spec.ConnectionString);

        IConnectionDriver[] drivers =
        [
            new MySqlConnectionDriver(NullLogger<MySqlConnectionDriver>.Instance),
            new SqlServerConnectionDriver(NullLogger<SqlServerConnectionDriver>.Instance),
            new OracleConnectionDriver(NullLogger<OracleConnectionDriver>.Instance),
            new SnowflakeConnectionDriver(NullLogger<SnowflakeConnectionDriver>.Instance),
            new DatabricksConnectionDriver(NullLogger<DatabricksConnectionDriver>.Instance)
        ];

        return new SecureConnectionResolver(
            registry,
            encryption,
            secrets,
            NullLogger<SecureConnectionResolver>.Instance,
            new ConnectionDriverRegistry(drivers),
            hostAllowlist: null);
    }
}
