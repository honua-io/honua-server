// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Multidimensional.Abstractions;
using Honua.Core.Features.Share.Abstractions;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Db.Postgres.Features.Authorization;
using Honua.Db.Postgres.Features.Geoprocessing;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.Observability;
using Honua.Db.Postgres.Features.Raster;
using Honua.Db.Postgres.Features.Share;
using Honua.Db.Postgres.Features.Styling;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Db.Postgres.Tests;

[Trait("Tier", "Fast")]
public sealed class ServiceCollectionExtensionsResidentSchemaTests
{
    private const string CustomSchema = "custom_meta";

    [Fact]
    public void AddPostgreSqlServices_UnderCustomDatabaseSchema_PinsHonuaResidentRbacAndPolicyStores()
    {
        using var provider = BuildProvider(CustomSchema, currentSchema: null);
        using var scope = provider.CreateScope();

        var roles = (PostgresRoleStore)scope.ServiceProvider.GetRequiredService<IRoleStore>();
        var rls = (PostgresRlsPolicyStore)scope.ServiceProvider.GetRequiredService<IRlsPolicyStore>();
        var masks = (PostgresFieldMaskPolicyStore)scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>();

        ReadField(roles, "_rolesTable").Should().Be("\"honua\".rbac_roles");
        ReadField(roles, "_permissionsTable").Should().Be("\"honua\".rbac_role_permissions");
        ReadField(roles, "_managedUserRolesTable").Should().Be($"\"{CustomSchema}\".managed_user_roles");
        ReadField(rls, "_table").Should().Be("\"honua\".rbac_rls_policies");
        ReadField(masks, "_table").Should().Be("\"honua\".rbac_field_mask_policies");
        ReadField(masks, "_rlsTable").Should().Be("\"honua\".rbac_rls_policies");
        rls.CanResolveWith(masks).Should().BeTrue();
    }

    [Fact]
    public void AddPostgreSqlServices_UnderCustomDatabaseSchema_PinsHonuaResidentStyleAndCatalogStores()
    {
        using var provider = BuildProvider(CustomSchema, currentSchema: null);
        using var scope = provider.CreateScope();

        var layerStyles = (PostgresLayerStyleCatalog)scope.ServiceProvider.GetRequiredService<ILayerStyleCatalog>();
        var styles = (PostgresStyleCatalog)scope.ServiceProvider.GetRequiredService<IStyleCatalog>();
        var cogs = (PostgresCogStore)scope.ServiceProvider.GetRequiredService<ICogStore>();
        var multidim = (PostgresMultidimensionalCoverageStore)scope.ServiceProvider.GetRequiredService<IMultidimensionalCoverageStore>();
        var evidence = (PostgresGeoServicesMigrationEvidenceStore)scope.ServiceProvider.GetRequiredService<IGeoServicesMigrationEvidenceStore>();

        ReadField(layerStyles, "_rlsTable").Should().Be("\"honua\".rbac_rls_policies");
        ReadField(layerStyles, "_stylesTable").Should().Be("\"honua\".styles");
        ReadField(layerStyles, "_refsTable").Should().Be("\"honua\".layer_style_refs");
        ReadField(layerStyles, "_layersTable").Should().Be($"\"{CustomSchema}\".layers");
        ReadField(styles, "_stylesTable").Should().Be("\"honua\".styles");
        ReadField(styles, "_refsTable").Should().Be("\"honua\".layer_style_refs");
        ReadField(styles, "_layersTable").Should().Be($"\"{CustomSchema}\".layers");
        ReadField(cogs, "_tableName").Should().Be("\"honua\".cloud_raster_catalog");
        ReadField(multidim, "_tableName").Should().Be("\"honua\".multidim_coverage_catalog");
        ReadField(evidence, "_table").Should().StartWith("\"honua\".");
    }

    [Fact]
    public void AddPostgreSqlServices_UnderCustomDatabaseSchema_PinsHonuaResidentOpsAndShareStoresWhileConfiguredStoresFollowSchema()
    {
        using var provider = BuildProvider(CustomSchema, currentSchema: null);
        using var scope = provider.CreateScope();

        var rollup = (PostgresOpsHealthRollupStore)scope.ServiceProvider.GetRequiredService<IOpsHealthRollupStore>();
        var autonomy = (PostgresOpsAutonomyPolicyStore)scope.ServiceProvider.GetRequiredService<IOpsAutonomyPolicyStore>();
        var shareExport = (PostgresShareExportStore)scope.ServiceProvider.GetRequiredService<IShareExportStore>();
        var shareTraffic = (PostgresShareTrafficStore)scope.ServiceProvider.GetRequiredService<IShareTrafficStore>();
        var workspace = (PostgresWorkspaceStore)scope.ServiceProvider.GetRequiredService<IWorkspaceStore>();
        var usage = (PostgresLayerUsageStore)scope.ServiceProvider.GetRequiredService<ILayerUsageStore>();
        var episodes = (PostgresOpsIncidentEpisodeStore)scope.ServiceProvider.GetRequiredService<IOpsIncidentEpisodeStore>();

        ReadField(rollup, "_latencyTable").Should().Be("\"honua\".ops_health_rollup_latency");
        ReadField(rollup, "_vitalsTable").Should().Be("\"honua\".ops_health_rollup_vitals");
        ReadField(autonomy, "_policyTable").Should().Be("\"honua\".ops_autonomy_policies");
        ReadField(shareExport, "_definitionsTable").Should().Be("\"honua\".share_export_definitions");
        ReadField(shareTraffic, "_trafficTable").Should().Be("\"honua\".share_traffic_buckets");
        ReadField(workspace, "_workspaces").Should().Be($"\"{CustomSchema}\".gp_workspaces");
        ReadField(usage, "_table").Should().Be($"\"{CustomSchema}\".layer_usage_samples");
        ReadField(episodes, "_episodes").Should().Be($"\"{CustomSchema}\".ops_incident_episodes");
    }

    [Fact]
    public void AddPostgreSqlServices_WhenTenantSchemaContextIsSet_KeepsPolicyStoresOnHonua()
    {
        using var provider = BuildProvider(CustomSchema, currentSchema: "tenant_alpha");
        using var scope = provider.CreateScope();

        var rls = (PostgresRlsPolicyStore)scope.ServiceProvider.GetRequiredService<IRlsPolicyStore>();
        var masks = (PostgresFieldMaskPolicyStore)scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>();

        ReadField(rls, "_table").Should().Be("\"honua\".rbac_rls_policies");
        ReadField(masks, "_table").Should().Be("\"honua\".rbac_field_mask_policies");
    }

    private static string ReadField(object target, string fieldName)
    {
        var field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        field.Should().NotBeNull($"expected private field {fieldName} on {target.GetType().Name}");
        return (string)field!.GetValue(target)!;
    }

    private static ServiceProvider BuildProvider(string databaseSchema, string? currentSchema)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] =
                    "Host=127.0.0.1;Port=1;Database=honua_test;Username=honua;Timeout=1",
                ["Database:Schema"] = databaseSchema,
                ["Security:ConnectionEncryption:MasterKey"] =
                    "unit-test-master-key-32-characters"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        if (currentSchema is not null)
        {
            var schemaContext = Substitute.For<ISchemaContext>();
            schemaContext.CurrentSchema.Returns(currentSchema);
            services.AddScoped(_ => schemaContext);
        }

        services.AddPostgreSqlServices(configuration, TestCoreSchemaMigrations.Manifest);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }
}
