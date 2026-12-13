// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server.Startup;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Infrastructure;

[Protocol(ProtocolNames.Infrastructure)]
[Operation(Operations.TestInfrastructure)]
public sealed class TemplateMigrationManifestTests
{
    [UnitTest]
    public void TemplateManifest_MatchesTheServerManifest_ExceptForItsAssembly()
    {
        TemplateMigrationManifest.Manifest.Should().BeEquivalentTo(
            ServerCoreSchemaMigrations.Manifest,
            options => options.Excluding(manifest => manifest.ApplicationMigrationAssemblyName));
        TemplateMigrationManifest.Manifest.ApplicationMigrationAssemblyName
            .Should().Be(typeof(PostgresFixture).Assembly.GetName().Name);
    }
}
