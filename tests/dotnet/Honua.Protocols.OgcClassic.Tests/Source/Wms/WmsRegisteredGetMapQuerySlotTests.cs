// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

[Collection("Database")]
[Protocol(TestProtocols.Wms13)]
[Operation(Operations.Wms)]
public sealed class WmsRegisteredGetMapQuerySlotTests : WmsRegisteredGetMapTestBase
{
    private static readonly TimeSpan AdmissionTimeout = TimeSpan.FromSeconds(3);

    protected override void ConfigureAdditionalServices(IServiceCollection services)
    {
        services.Replace(ServiceDescriptor.Singleton(_ => new QueryConcurrencyGate(new ConnectionLimits
        {
            MaxConcurrentQueries = 1,
            ConnectionAcquisitionTimeoutSeconds = (int)AdmissionTimeout.TotalSeconds
        })));
        services.Replace(ServiceDescriptor.Scoped<IDatabaseConnectionProvider>(Gated));
        services.Replace(ServiceDescriptor.Scoped<IAdoNetDatabaseConnectionProvider>(Gated));
        services.Replace(ServiceDescriptor.Scoped<IPrimaryDatabaseConnectionProvider>(Gated));

        static CachingDatabaseConnectionProvider Gated(IServiceProvider provider)
            => provider.GetRequiredService<CachingDatabaseConnectionProvider>();
    }

    [IntegrationTest]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_QuerySlotRefusedDuringEarlyStyleRead_Returns503WithoutHoldingRenderSlot()
    {
        using var client = Fixture.CreateClient();
        using var baseline = await client.GetAsync(ParcelsUrl);
        (await ReadCentrePixelAsync(baseline)).Should().Be(ParcelsColor);

        var gate = Fixture.Services.GetRequiredService<HeavyWorkAdmissionGate>();
        await using var scope = Fixture.Services.CreateAsyncScope();
        await using (await OpenConnectionAsync(scope, CancellationToken.None))
        {
            using var listener = CaptureRoundTrips();
            using var refused = await client.GetAsync(ParcelsUrl);

            refused.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            refused.Headers.RetryAfter!.Delta.Should().Be(AdmissionTimeout);
            (await refused.Content.ReadAsStringAsync()).Should().Contain("NoApplicableCode").And.NotContain("query slot");
            TripsReading(RowPolicyTable).Should().BeEmpty();
            gate.ActiveOperations.Should().Be(0);
            gate.WaitingOperations.Should().Be(0);
        }

        using var recovered = await client.GetAsync(ParcelsUrl);
        (await ReadCentrePixelAsync(recovered)).Should().Be(ParcelsColor);
    }

    private static Task<System.Data.Common.DbConnection> OpenConnectionAsync(
        AsyncServiceScope scope, CancellationToken cancellationToken)
        => scope.ServiceProvider.GetRequiredService<IAdoNetDatabaseConnectionProvider>()
            .OpenConnectionAsync(cancellationToken);
}
