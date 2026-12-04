"""Validate the private RDS test fixture without emitting credentials or AWS responses."""
import json
import os
import socket
import subprocess


def check(condition, message):
    if not condition:
        raise RuntimeError(message)


def aws(service, operation, *args, endpoint=None):
    command = ["aws", "--no-cli-pager", "--region", os.environ["AWS_REGION"], "--output", "json"]
    if endpoint:
        command.extend(["--endpoint-url", "https://" + endpoint])
    result = subprocess.run(command + [service, operation, *args], capture_output=True, timeout=45)
    check(result.returncode == 0, f"Fixture check failed at {service} {operation}")
    return json.loads(result.stdout)


def denies_other_endpoints(policy, endpoint_id, secret):
    for statement in policy.get("Statement", []):
        def values(key):
            raw = statement.get(key, [])
            return raw if isinstance(raw, list) else [raw]

        if (statement.get("Effect") == "Deny" and statement.get("Principal") in ("*", {"AWS": "*"})
                and any(a.lower() in ("*", "secretsmanager:*", "secretsmanager:getsecretvalue") for a in values("Action"))
                and any(r in ("*", secret) for r in values("Resource"))
                and statement.get("Condition") == {"StringNotEquals": {"aws:SourceVpce": endpoint_id}}):
            return True
    return False


def instance():
    records = aws("rds", "describe-db-instances", "--db-instance-identifier",
                  os.environ["HONUA_RDS_INSTANCE"])["DBInstances"]
    check(len(records) == 1, "Expected one RDS instance")
    db = records[0]
    check(db["Engine"].startswith("sqlserver-") and db["DBInstanceStatus"] == "available"
          and not db["PubliclyAccessible"], "Expected an available private RDS SQL Server instance")
    return db


def select_regional_endpoint_dns(dns_entries, endpoint_id, region):
    suffix = f".secretsmanager.{region}.vpce.amazonaws.com"
    return next((e["DnsName"] for e in dns_entries if e["DnsName"].startswith(endpoint_id + "-")
                 and e["DnsName"].endswith(suffix) and e["DnsName"].count(".") == 5), None)


def private_endpoint():
    db = instance()
    region = os.environ["AWS_REGION"]
    endpoint_id = os.environ["HONUA_RDS_VPCE"]
    ep, = aws("ec2", "describe-vpc-endpoints", "--vpc-endpoint-ids", endpoint_id)["VpcEndpoints"]
    check(ep["State"] == "available" and ep["VpcEndpointType"] == "Interface"
          and ep["ServiceName"] == f"com.amazonaws.{region}.secretsmanager"
          and ep["VpcId"] == db["DBSubnetGroup"]["VpcId"], "Expected Secrets Manager endpoint in the RDS VPC")
    host = select_regional_endpoint_dns(ep["DnsEntries"], endpoint_id, region)
    check(host, "Private endpoint DNS entry missing")
    interfaces = aws("ec2", "describe-network-interfaces", "--network-interface-ids",
                     *ep["NetworkInterfaceIds"])["NetworkInterfaces"]
    addresses = {a["PrivateIpAddress"] for i in interfaces for a in i["PrivateIpAddresses"]}
    addresses.update(a["Ipv6Address"] for i in interfaces for a in i.get("Ipv6Addresses", []))
    resolved = {a[4][0] for a in socket.getaddrinfo(host, 443)}
    check(resolved and resolved <= addresses, "Endpoint DNS did not resolve to the interface addresses")
    app, observer_arn = (os.environ[k] for k in ("HONUA_RDS_APP_SECRET_ARN", "HONUA_RDS_OBSERVER_SECRET_ARN"))
    check(app != observer_arn, "Observer must use its own secret")
    for arn in (app, observer_arn):
        policy = aws("secretsmanager", "get-resource-policy", "--secret-id", arn, endpoint=host)
        check(denies_other_endpoints(json.loads(policy.get("ResourcePolicy", "{}")), endpoint_id, arn),
              "Secret policy must deny reads from outside the fixture endpoint")
    return host


def observer():
    import pyodbc
    rds = instance()["Endpoint"]
    host = os.environ["HONUA_AWS_SECRETS_VPCE_DNS"]
    secret = json.loads(aws("secretsmanager", "get-secret-value", "--secret-id",
                            os.environ["HONUA_RDS_OBSERVER_SECRET_ARN"], endpoint=host)["SecretString"])

    def field(key):
        return "{" + secret[key].replace("}", "}}") + "}"

    dsn = (f"Driver={{ODBC Driver 18 for SQL Server}};Server=tcp:{rds['Address']},{int(rds['Port'])};"
           f"Database={field('dbname')};UID={field('username')};PWD={field('password')};"
           "Encrypt=yes;TrustServerCertificate=no")
    try:
        return pyodbc.connect(dsn, timeout=15, autocommit=True)
    except pyodbc.Error:
        raise RuntimeError("TLS connection to the RDS observer database failed") from None


if __name__ == "__main__":
    print(private_endpoint())
