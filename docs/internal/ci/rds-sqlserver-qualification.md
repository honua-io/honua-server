---
type: runbook
title: "RDS SQL Server edit qualification"
description: "Protected ARM64 Native AOT qualification contract for opt-in transactional edits on external AWS RDS SQL Server publications."
---
# RDS SQL Server edit qualification

Qualify an exact release candidate in the **RDS SQL Server ARM64 qualification**
workflow before enabling `SqlServer:EnableTransactionalEditing` in a deployment.
The setting defaults to false. Build the serving image with
`HONUA_STORE_PROFILE=postgis` and `HONUA_INCLUDE_SQLSERVER=true`. The
corresponding MSBuild property is `HonuaIncludeSqlServer=true`. PostGIS
continues to own metadata and migrations. The optional image includes ICU
and the pinned RDS CA bundle. Rotate the pinned digest when updating the bundle.

## Protected runner and fixture

Use a dedicated, ephemeral ARM64 Linux runner in the RDS VPC with the label
`honua-private-rds-sqlserver`, Docker Buildx, AWS CLI v2, Python 3, pyodbc and
Microsoft ODBC Driver 18. Install the AWS RDS CA bundle in the runner trust
store for the independent observer. Protect the GitHub environment
`rds-sqlserver-qualification` with required reviewers. Review the exact
candidate before granting the runner and its instance role access to it.
The workflow runs for same-repository PRs labeled `qualify/rds-sqlserver`
and for manual qualification of trunk.

Use an isolated, private SQL Server RDS instance and a Secrets Manager
interface endpoint in the same VPC. Give the instance role permission to
describe the database, endpoint and network interfaces, read the two secret
resource policies, and retrieve the fixture secrets. Limit secret access to
the fixture VPC endpoint with an explicit deny for all principals on
`secretsmanager:GetSecretValue` when `StringNotEquals` on `aws:SourceVpce`
matches the outside-endpoint case.

Create this table in the disposable SQL Server database:

```sql
CREATE TABLE dbo.honua_rds_edits (
    objectid bigint IDENTITY PRIMARY KEY,
    scope nvarchar(30) NOT NULL,
    name nvarchar(80) NOT NULL
);
```

Publish the table through the test PostGIS catalog as an external SQL Server
resource with an identity object ID, writable text fields `scope` and `name`,
and the permanent filter `scope = 'visible'`. Enable the GeoServices, OGC API
Features and WFS transaction capabilities. The application credential is a
complete SqlClient connection string in an AWS secret, bound as
`aws:secretsmanager:<full ARN>`. Use a second SQL login and secret containing
JSON fields `username`, `password` and `dbname` for the observer. Grant both
logins only the fixture table permissions they need.

Set these variables and secrets on the protected environment:

| Name | Value |
| --- | --- |
| `AWS_REGION`, `HONUA_RDS_INSTANCE`, `HONUA_RDS_VPCE` | AWS region, RDS identifier and Secrets Manager interface endpoint ID |
| `HONUA_RDS_APP_SECRET_ARN`, `HONUA_RDS_OBSERVER_SECRET_ARN` | Distinct full secret ARNs |
| `HONUA_RDS_SERVICE`, `HONUA_RDS_LAYER` | GeoServices service name and numeric layer ID |
| `HONUA_RDS_COLLECTION`, `HONUA_RDS_WFS_TYPE` | OGC collection ID and WFS local feature type |
| `HONUA_RDS_SERVER_ENV` (secret) | Docker env-file contents for the test PostGIS catalog, application authentication and GeoServices editing entitlement |
| `HONUA_RDS_API_TOKEN` (secret) | Bearer token for the test editor when required |

The job checks the endpoint DNS against its network interfaces, validates the
secret policies, boots the Native AOT image, and uses each protocol to create,
update and delete visible rows. A separate TLS-verified database session
checks the state after hidden-row edits, attempts to move a row outside the
filter, constraint violations and failed batches. A unique parameter value
must stay out of diagnostics. Keep the workflow URL and commit SHA as release
evidence. Missing fixture settings or a skipped job do not qualify a release.
