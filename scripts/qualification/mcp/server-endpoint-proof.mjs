// Calls the running server's own /mcp with a published MCP client.
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { StreamableHTTPClientTransport } from '@modelcontextprotocol/sdk/client/streamableHttp.js';

import { discoverInstalledTools, ownedClientEndpoint } from './installed-client.mjs';
import { proveServerEndpoint } from './server-endpoint-contract.mjs';

const { HONUA_BASE_URL, HONUA_API_KEY, HONUA_MCP_SERVICE_ID, HONUA_MCP_LAYER_ID } = process.env;
const endpoint = ownedClientEndpoint(HONUA_BASE_URL, HONUA_API_KEY);

async function refusedKeyStatus() {
  const response = await fetch(endpoint, {
    method: 'POST',
    headers: { 'X-API-Key': 'unknown-key', 'Content-Type': 'application/json', Accept: 'application/json, text/event-stream' },
    body: JSON.stringify({ jsonrpc: '2.0', id: 1, method: 'tools/list', params: {} }),
  });
  await response.body?.cancel();
  return response.status;
}

const client = new Client({ name: 'server-endpoint-proof', version: '1' });
await client.connect(new StreamableHTTPClientTransport(endpoint, { requestInit: { headers: { 'X-API-Key': HONUA_API_KEY } } }));
try {
  const proof = await proveServerEndpoint({ client, listTools: discoverInstalledTools, refusedKeyStatus,
    serviceId: HONUA_MCP_SERVICE_ID, layerId: Number(HONUA_MCP_LAYER_ID) });
  console.log(`The server's /mcp listed ${proof.tools} tools, returned ${proof.features} seeded features and refused an unknown key.`);
} finally {
  await client.close();
}
