// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.TestKit;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Scene;

public sealed class GeoVolumesSceneHosts : IAsyncLifetime
{
    public const string Tower = "gv-a-tower";
    public const string PointCloud = "gv-b-point-cloud";
    public const string Restricted = "gv-c-restricted";
    public const string WithoutHeights = "gv-d-without-heights";
    public const string Copc = "gv-e-copc";
    public const string ProOnly = "gv-f-pro-only";
    public const string Pacific = "gv-g-pacific";
    public const string Inactive = "gv-h-inactive";
    public const string ReaderRole = "geovolume-reader";

    private static readonly string[] EnabledCapabilities =
        ["serve.3d-geovolumes", "serve.3d-tiles-scene", "serve.i3s-scene"];

    private static readonly SceneExtent TowerExtent = new(10, 50, 11, 51, ZMin: 5, ZMax: 95.5);

    private readonly WebAppFixture _community = BuildFixture(HonuaEdition.Community);
    private readonly WebAppFixture _enterprise = BuildFixture(HonuaEdition.Enterprise);

    public HttpClient Community { get; private set; } = null!;

    public HttpClient Enterprise { get; private set; } = null!;

    public HttpClient Reader { get; private set; } = null!;

    public HttpClient OtherUser { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _community.InitializeAsync();
        await _enterprise.InitializeAsync();
        await RegisterScenesAsync(_community.GetService<ISceneRegistrationService>());

        Community = _community.CreateClient();
        Enterprise = _enterprise.CreateClient();
        OtherUser = CreateUserClient("other-user");
        Reader = CreateUserClient("reader", ReaderRole);
    }

    public async Task DisposeAsync()
    {
        foreach (var client in new[] { Community, Enterprise, Reader, OtherUser })
        {
            client?.Dispose();
        }

        await _community.DisposeAsync();
        await _enterprise.DisposeAsync();
    }

    private HttpClient CreateUserClient(string userName, params string[] roles)
        => _community.CreateClient(client =>
        {
            client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, userName);
            if (roles.Length > 0)
            {
                client.DefaultRequestHeaders.Add(TestAuthHandler.RolesHeader, string.Join(',', roles));
            }
        });

    private static WebAppFixture BuildFixture(HonuaEdition edition)
        => new WebAppFixture().ConfigureWebHost(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            foreach (var capability in EnabledCapabilities)
            {
                builder.UseSetting($"Capabilities:Experimental:{capability}:Enabled", "true");
            }

            builder.ConfigureTestServices(services =>
            {
                var license = new TestLicenseEntitlementService(edition);
                services.AddSingleton<ILicenseEntitlementService>(license);
                services.AddSingleton<ILicenseStatusProvider>(license);
                services.AddAuthentication()
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
                services.PostConfigureAll<AuthenticationOptions>(options =>
                {
                    options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                    options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                    options.DefaultScheme = TestAuthHandler.SchemeName;
                });
            });
        });

    private static async Task RegisterScenesAsync(ISceneRegistrationService registration)
    {
        SceneDatasetRecord[] scenes =
        [
            BuildScene(Tower),
            BuildScene(PointCloud) with { ContentKind = SceneContentKind.PointCloud },
            BuildScene(Restricted) with { IsPublic = false, RequiresAuth = true, AllowedRoles = [ReaderRole] },
            BuildScene(WithoutHeights) with { Extent = TowerExtent with { ZMin = null, ZMax = null } },
            BuildScene(Copc) with { DatasetType = SceneDatasetType.PointCloud, ServingFormat = SceneServingFormat.Copc },
            BuildScene(ProOnly) with { EditionGate = "pro" },
            BuildScene(Pacific) with { Extent = new SceneExtent(-179, -30, -178, -29, ZMin: 0, ZMax: 10) },
            BuildScene(Inactive) with { Status = SceneDatasetStatus.Inactive },
        ];
        foreach (var scene in scenes)
        {
            await registration.RegisterAsync(scene);
        }
    }

    private static SceneDatasetRecord BuildScene(string id) => new()
    {
        DatasetId = Guid.NewGuid(),
        Id = id,
        Name = $"GeoVolume {id}",
        AssetRoot = SceneFixtureRoots.Resolve("i3s-production"),
        ServingFormat = SceneServingFormat.ThreeDTiles,
        ContentKind = SceneContentKind.Buildings,
        Extent = TowerExtent,
        Crs = "EPSG:4979",
        CreatedBy = "test",
    };
}
