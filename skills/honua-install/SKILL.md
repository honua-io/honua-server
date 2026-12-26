---
{
  "name": "honua-install",
  "description": "Use when installing or checking the Honua Compose quickstart with private secret files and separate serving and management endpoints."
}
---

# Install the Honua quickstart

Work in the extracted quickstart package. Read its `AGENTS.md` before operating it.
Use Docker Compose v2, Python 3 and OpenSSL on a dedicated Docker host.

## Before the first command

A new package has no managed keys, and `quickstart.py` stops until they are set. Ask the person for two
different keys, one for the key ring and one for saved connection credentials, in AWS KMS or Vault Transit,
and for the workload identity that may encrypt and decrypt with both (on EC2, the instance role). Do not create keys, roles or
credentials yourself.

For AWS KMS, put the full key ARNs in `.env` in the package directory. Create the file if it does not exist.

```dotenv
Operations__SecretChannel__KeyRingProvider=AwsKms
Operations__SecretChannel__AwsKmsKeyArn=<ARN of the key ring key>
Operations__SecretChannel__AwsKmsConnectionKeyArn=<ARN of the saved connections key>
```

For Vault Transit, or for a web identity token, use the settings in
[Set the managed keys](https://honua.gitbook.io/honuaio/start-here/quickstart#set-the-managed-keys).

## Install

1. Inspect `images.json` for the release version and immutable image references.
2. From the package directory, initialize the install and then start it:

   ```bash
   python3 quickstart.py --init-only --profile console
   python3 quickstart.py --profile console
   ```

   Console is where a person approves what an agent proposes, so leave it out only when the person
   asks for that. If the package has no Console bundle the command says so; report it.
3. Credentials are created in individual files under `secrets/`. Never display those files, `.env` or
   container environments. Never run `docker compose config --environment`. For a service inventory use
   `docker compose config --services`. An older install can still have credentials in `.env` until
   `quickstart.py` moves them.
4. Check `docker compose ps` and the serving readiness endpoint at
   `http://localhost:18080/healthz/ready`. Use the image's own health command when
   checking from inside a container; see [readiness](references/readiness.md).
5. Connect the MCP client to the serving endpoint `http://localhost:18080/mcp`
   and list tools. Management operations use `http://localhost:18082/mcp`.
   Configure credentials by environment reference in the client, never by pasting
   keys into chat or a checked-in configuration.
6. Report the release pins, service health, successful MCP tool discovery, both Console addresses and
   what the person must keep. Startup alone does not prove readiness. If startup fails, report a bounded,
   redacted diagnostic; do not dump configuration or secret files.

## Keep for a restore

Tell the person to back up all of these. A restore on another host needs every one, with the package
extracted at the same absolute path as before; `quickstart.py` stops when the install directory moved:

- `.env`: the settings, with the references to the managed keys.
- `managed-keys.json`: the record of the keys this install was created with.
- `secrets/`: the generated credentials.
- Both PostgreSQL databases, serving and management.
- Both file storage volumes, `storage` (serving: uploads, attachments and job output) and
  `compose-manager-storage` (management). Copy them together with the databases, which refer to these files.
- The two managed keys and their older versions. They stay in the provider, not in the package.
  Without them the restored databases cannot be read.

## Approvals

A person approves in Console with a live browser session (password or OIDC):

- `https://localhost:18083/console/` for proposals of the serving endpoint: imports, publishing, access.
- `https://127.0.0.1:18084/console/` for proposals of the management endpoint: upgrade and rollback.

Both use a certificate that the install created, so the browser asks to trust it once for each address.
Do not give the management admin password to an agent. The requester may approve their
own proposal. API keys and agent tokens cannot approve. Configure an identity provider
when operators approve with their own OIDC accounts. Installing this skill
does not grant credentials or authorize a mutation.
