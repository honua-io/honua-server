// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Authorization;

[Collection("Database")]
public sealed class ConsoleAccessVocabularyMigrationTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task Migration_ExistingOwnershipAndCanonicalCollision_AddsEnvironmentGrantAndKeepsExistingGrants()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(ConsoleAccessVocabularyMigrationTests));
        try
        {
            await RbacMigrationTestHelper.ExecuteAsync(fixture, schema, Seed);
            var identity = await RbacMigrationTestHelper.ScalarAsync(fixture, schema, RbacMigrationTestHelper.IdentityFingerprintSql);
            await RbacMigrationTestHelper.ApplyMigrationAsync(fixture, schema, "*_AddConsoleAccessEnvironmentOwnership.sql");
            await RbacMigrationTestHelper.ApplyMigrationAsync(fixture, schema, "*_AddConsoleAccessEnvironmentOwnership.sql");
            (await RbacMigrationTestHelper.ScalarAsync(fixture, schema, RbacMigrationTestHelper.IdentityFingerprintSql)).Should().Be(identity);
            (await RbacMigrationTestHelper.ScalarAsync(fixture, schema, """
                SELECT string_agg(service || ':' || layer || ':' || operation, ',' ORDER BY service COLLATE "C", layer COLLATE "C", operation COLLATE "C")
                FROM "{schema}".rbac_role_permissions
                """)).Should().Be("Console-Access:beta:environment-membership,Console-Access:beta:workspace-membership,console-access:alpha:environment-membership,console-access:alpha:query,console-access:alpha:workspace-membership,other:alpha:workspace-membership");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    private const string Seed = """
        CREATE TABLE "{schema}".rbac_roles (role_id uuid PRIMARY KEY, name text NOT NULL);
        CREATE TABLE "{schema}".rbac_role_memberships (
            role_id uuid REFERENCES "{schema}".rbac_roles, user_id text, PRIMARY KEY (role_id, user_id));
        CREATE TABLE "{schema}".rbac_role_permissions (
            role_id uuid REFERENCES "{schema}".rbac_roles, service text, layer text, operation text,
            UNIQUE (role_id, service, layer, operation));
        INSERT INTO "{schema}".rbac_roles VALUES ('00000000-0000-0000-0000-000000000004', 'planners');
        INSERT INTO "{schema}".rbac_role_memberships VALUES ('00000000-0000-0000-0000-000000000004', 'member');
        INSERT INTO "{schema}".rbac_role_permissions VALUES
            ('00000000-0000-0000-0000-000000000004', 'console-access', 'alpha', 'workspace-membership'),
            ('00000000-0000-0000-0000-000000000004', 'console-access', 'alpha', 'environment-membership'),
            ('00000000-0000-0000-0000-000000000004', 'Console-Access', 'beta', 'workspace-membership'),
            ('00000000-0000-0000-0000-000000000004', 'console-access', 'alpha', 'query'),
            ('00000000-0000-0000-0000-000000000004', 'other', 'alpha', 'workspace-membership');
        """;
}
