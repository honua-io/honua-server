// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Security;

namespace Honua.ControlPlane;

internal sealed class RestoreCredentialCommands(string schema)
{
    private readonly string _schema = SqlIdentifier.QuoteIdentifier(schema);
    // The revocation marker denies refresh grants. Every other security token conveys authority.
    private const string RestorableBearer = "kind <> '" + nameof(SecurityTokenKind.PortalPrincipalRevocation) + "'";

    public string DeleteSql => $"""
        DELETE FROM {_schema}.operation_secrets;
        DELETE FROM {_schema}.security_tokens WHERE {RestorableBearer};
        """;

    public string CountSql => $"""
        SELECT (SELECT count(*) FROM {_schema}.operation_secrets)
             + (SELECT count(*) FROM {_schema}.security_tokens WHERE {RestorableBearer})
        """;
}
