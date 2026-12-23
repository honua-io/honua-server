// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Authorization;

[Collection("Database")]
public sealed class OperatorRolePermissionsMigrationTests(PostgresFixture fixture)
{
    [IntegrationTest]
    public async Task Migration_LegacyBareOperatorGrants_AddsPrefixedSiblingsAndKeepsExistingGrants()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(OperatorRolePermissionsMigrationTests));
        try
        {
            await RbacMigrationTestHelper.ExecuteAsync(fixture, schema, Seed);
            var identity = await RbacMigrationTestHelper.ScalarAsync(fixture, schema, RbacMigrationTestHelper.IdentityFingerprintSql);
            await RbacMigrationTestHelper.ApplyMigrationAsync(fixture, schema, "*_PrefixLegacyOperatorRolePermissions.sql");
            await RbacMigrationTestHelper.ApplyMigrationAsync(fixture, schema, "*_PrefixLegacyOperatorRolePermissions.sql");
            (await RbacMigrationTestHelper.ScalarAsync(fixture, schema, RbacMigrationTestHelper.IdentityFingerprintSql)).Should().Be(identity);
            (await RbacMigrationTestHelper.ScalarAsync(fixture, schema, """
                SELECT string_agg(service || ':' || layer || ':' || operation, ',' ORDER BY service COLLATE "C", layer COLLATE "C", operation COLLATE "C")
                FROM "{schema}".rbac_role_permissions
                WHERE role_id = '00000000-0000-0000-0000-000000000007'
                """)).Should().Be(
                "DEPLOYMENT:*:rollback,"
                + "Process:*:Read,"
                + "catalog:roads:query,"
                + "deployment:*:Rollback,"
                + "job:*:Execute,"
                + "operator:Process:*:Read,"
                + "operator:deployment:*:rollback,"
                + "operator:job:*:Execute,"
                + "operator:workspace:ws-1:Discover,"
                + "operator:workspace:ws-1:read,"
                + "other:*:Read,"
                + "workspace:ws-1:Discover,"
                + "workspace:ws-1:read");
        }
        finally
        {
            await fixture.DropSchemaAsync(schema);
        }
    }

    [IntegrationTest]
    public async Task Migration_AmbiguousBareGrants_DoesNotEscalateDataServicesOrStandaloneGrants()
    {
        var schema = await fixture.CreateIsolatedSchemaAsync(nameof(OperatorRolePermissionsMigrationTests) + "_Ambiguous");
        try
        {
            await RbacMigrationTestHelper.ExecuteAsync(fixture, schema, SeedAmbiguous);
            await RbacMigrationTestHelper.ApplyMigrationAsync(fixture, schema, "*_PrefixLegacyOperatorRolePermissions.sql");
            (await RbacMigrationTestHelper.ScalarAsync(fixture, schema, """
                SELECT COALESCE(
                    string_agg(service || ':' || layer || ':' || operation, ',' ORDER BY service COLLATE "C", layer COLLATE "C", operation COLLATE "C"),
                    '')
                FROM "{schema}".rbac_role_permissions
                WHERE service LIKE 'operator:%'
                """)).Should().Be(
                "operator:job:*:Execute,"
                + "operator:package:*:Publish,"
                + "operator:process:*:Execute");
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
        INSERT INTO "{schema}".rbac_roles VALUES ('00000000-0000-0000-0000-000000000007', 'operators');
        INSERT INTO "{schema}".rbac_role_memberships VALUES ('00000000-0000-0000-0000-000000000007', 'operator-user');
        INSERT INTO "{schema}".rbac_role_permissions VALUES
            ('00000000-0000-0000-0000-000000000007', 'Process', '*', 'Read'),
            ('00000000-0000-0000-0000-000000000007', 'operator:Process', '*', 'Read'),
            ('00000000-0000-0000-0000-000000000007', 'DEPLOYMENT', '*', 'rollback'),
            ('00000000-0000-0000-0000-000000000007', 'deployment', '*', 'Rollback'),
            ('00000000-0000-0000-0000-000000000007', 'job', '*', 'Execute'),
            ('00000000-0000-0000-0000-000000000007', 'workspace', 'ws-1', 'Discover'),
            ('00000000-0000-0000-0000-000000000007', 'workspace', 'ws-1', 'read'),
            ('00000000-0000-0000-0000-000000000007', 'catalog', 'roads', 'query'),
            ('00000000-0000-0000-0000-000000000007', 'other', '*', 'Read');
        """;

    private const string SeedAmbiguous = """
        CREATE TABLE "{schema}".services (service_name text PRIMARY KEY);
        INSERT INTO "{schema}".services VALUES ('process');
        CREATE TABLE "{schema}".metadata_v2_services_idx (name text NOT NULL);
        INSERT INTO "{schema}".metadata_v2_services_idx VALUES ('package');
        CREATE TABLE "{schema}".rbac_roles (role_id uuid PRIMARY KEY, name text NOT NULL);
        CREATE TABLE "{schema}".rbac_role_memberships (
            role_id uuid REFERENCES "{schema}".rbac_roles, user_id text, PRIMARY KEY (role_id, user_id));
        CREATE TABLE "{schema}".rbac_role_permissions (
            role_id uuid REFERENCES "{schema}".rbac_roles, service text, layer text, operation text,
            UNIQUE (role_id, service, layer, operation));
        INSERT INTO "{schema}".rbac_roles VALUES
            ('00000000-0000-0000-0000-000000000010', 'data-process'),
            ('00000000-0000-0000-0000-000000000011', 'standalone-delete'),
            ('00000000-0000-0000-0000-000000000012', 'mixed-job'),
            ('00000000-0000-0000-0000-000000000013', 'v2-package');
        INSERT INTO "{schema}".rbac_role_permissions VALUES
            ('00000000-0000-0000-0000-000000000010', 'process', '*', 'Execute'),
            ('00000000-0000-0000-0000-000000000010', 'process', '*', 'delete'),
            ('00000000-0000-0000-0000-000000000011', 'catalog', '*', '*'),
            ('00000000-0000-0000-0000-000000000011', 'catalog', '*', 'delete'),
            ('00000000-0000-0000-0000-000000000012', 'job', '*', 'Execute'),
            ('00000000-0000-0000-0000-000000000012', 'job', '*', 'update'),
            ('00000000-0000-0000-0000-000000000012', 'job', '*', 'query'),
            ('00000000-0000-0000-0000-000000000013', 'package', '*', 'Publish'),
            ('00000000-0000-0000-0000-000000000013', 'package', '*', 'update');
        """;
}
