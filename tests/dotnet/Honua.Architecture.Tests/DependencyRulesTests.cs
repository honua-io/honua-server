// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using FluentAssertions;
using Honua.Db.Postgres;
using Honua.Server;
using Microsoft.AspNetCore.Mvc;
using NetArchTest.Rules;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class DependencyRulesTests
{
    [ArchitectureTest]
    public void Core_ShouldNotDependOn_ServerOrPostgres()
    {
        var coreAssembly = typeof(Honua.Core.Features.Metadata.Domain.V2.MetadataV2Object).Assembly;
        var coreTypes = Types.InAssembly(coreAssembly);
        coreTypes.GetTypes().Should().NotBeEmpty("Honua.Core must yield types to validate");

        var result = coreTypes
            .ShouldNot()
            .HaveDependencyOnAny("Honua.Server", "Honua.Postgres", "Honua.Db.Postgres")
            .GetResult();

        result.IsSuccessful.Should().BeTrue("Core must not depend on Server or Postgres provider namespaces");
    }

    [ArchitectureTest]
    public void Postgres_ShouldNotDependOn_Server()
    {
        var postgresAssembly = typeof(ServiceCollectionExtensions).Assembly;
        var postgresTypes = Types.InAssembly(postgresAssembly);
        postgresTypes.GetTypes().Should().NotBeEmpty("Honua.Postgres must yield types to validate");

        var result = postgresTypes
            .ShouldNot()
            .HaveDependencyOnAny("Honua.Server")
            .GetResult();

        result.IsSuccessful.Should().BeTrue("Postgres must not depend on Server");

        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var migrationSourceRoot = ArchitectureTestHelpers.CombinePath(
            repositoryRoot,
            "src",
            "Honua.Db",
            "Postgres",
            "Features",
            "Infrastructure",
            "Migrations");
        var migrationSources = string.Join(
            '\n',
            Directory.EnumerateFiles(migrationSourceRoot, "*.cs", SearchOption.AllDirectories)
                .Select(File.ReadAllText));
        migrationSources.Should().NotContain(
            "Honua.Server.Migrations.",
            "application migration identities belong in the Server composition root");
        migrationSources.Should().NotContain(
            "string.Concat(\"Honua\", \".\", \"Server\"",
            "constructing the forbidden namespace dynamically is dependency-scanner evasion");
    }

    [ArchitectureTest]
    public void Server_ShouldNotUseControllers()
    {
        var serverAssembly = ArchitectureTestHelpers.ServerAssembly;
        var serverTypes = serverAssembly.GetTypes();
        serverTypes.Should().NotBeEmpty("Honua.Server must yield types to validate");

        var controllerTypes = serverTypes
            .Where(type => typeof(ControllerBase).IsAssignableFrom(type) && type != typeof(ControllerBase))
            .Select(type => type.FullName)
            .OrderBy(name => name)
            .ToArray();

        controllerTypes.Should().BeEmpty("minimal APIs are required; controllers are forbidden");

        var apiControllerTypes = serverTypes
            .Where(type => type.GetCustomAttributes(typeof(ApiControllerAttribute), inherit: true).Length > 0)
            .Select(type => type.FullName)
            .OrderBy(name => name)
            .ToArray();

        apiControllerTypes.Should().BeEmpty("ApiController attributes are not allowed in the server layer");
    }

    [ArchitectureTest]
    public void Core_ShouldNotOwnPortableGrpcTransportSurface()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var forbiddenDirectories = new[]
        {
            ArchitectureTestHelpers.CombinePath(repositoryRoot, "src", "Honua.Core", "Core", "Transport", "Clients"),
            ArchitectureTestHelpers.CombinePath(repositoryRoot, "src", "Honua.Core", "Core", "Transport", "Converters"),
            ArchitectureTestHelpers.CombinePath(repositoryRoot, "src", "Honua.Core", "Core", "Transport", "Proto")
        };

        forbiddenDirectories
            .Where(Directory.Exists)
            .SelectMany(directory => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            .Should()
            .BeEmpty("portable gRPC clients/converters belong in Honua.Sdk.* and canonical proto definitions stay in geospatial-grpc");

        var coreProject = File.ReadAllText(ArchitectureTestHelpers.CombinePath(repositoryRoot, "src", "Honua.Core", "Core", "Honua.Core.csproj"));
        coreProject.Should().NotContain("Geospatial.Grpc", "Honua.Core should not own generated gRPC bindings");
        coreProject.Should().NotContain("Grpc.Net.Client", "gRPC client behavior belongs in Honua.Sdk.Grpc");
        coreProject.Should().NotContain("Grpc.Core.Api", "server gRPC protocol adapters should depend on gRPC directly");
        coreProject.Should().NotContain("Google.Protobuf", "protobuf mapping should stay in protocol adapters or SDK packages");
    }

    [ArchitectureTest]
    public void ClassicOgcProtocols_ShouldNotDependOn_GeoServicesProtocols()
    {
        var ogcClassicAssembly = Assembly.Load("Honua.Protocols.OgcClassic");
        var ogcClassicTypes = Types.InAssembly(ogcClassicAssembly)
            .That()
            .ResideInNamespace("Honua.Protocols.Ogc.Classic");

        ogcClassicTypes.GetTypes().Should().NotBeEmpty(
            "the classic OGC isolation rule must discover Honua.Protocols.Ogc.Classic types in Honua.Protocols.OgcClassic; "
            + "an empty set would make the check vacuous");

        var result = ogcClassicTypes
            .ShouldNot()
            .HaveDependencyOn("Honua.Protocols.GeoServices")
            .GetResult();

        result.IsSuccessful.Should().BeTrue(
            "classic OGC protocol adapters must consume shared rendering/query capabilities, not GeoServices adapters");
    }

    [ArchitectureTest]
    public void Postgres_ShouldNotExposeNonStaticPublicTypes()
    {
        var postgresAssembly = typeof(ServiceCollectionExtensions).Assembly;
        var exportedTypes = postgresAssembly.GetExportedTypes();
        exportedTypes.Should().NotBeEmpty("Honua.Postgres must expose at least one public type to validate");

        var invalidPublicTypes = exportedTypes
            .Where(type => !IsStatic(type))
            .Select(type => type.FullName)
            .OrderBy(name => name)
            .ToArray();

        invalidPublicTypes.Should().BeEmpty("Postgres infrastructure types must remain internal");
    }

    private static bool IsStatic(Type type) => type.IsAbstract && type.IsSealed;
}
