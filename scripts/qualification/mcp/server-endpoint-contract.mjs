// The five polygons of layer 10 in tests/seed/mcp.yaml.
const SEEDED_NAMES = [1, 2, 3, 4, 5].map(number => `MCP Polygon 0${number}`);
const SERVER_NAME = 'honua.operator.mcp';
const QUERY_TOOL = 'honua_query_features';

function requireProof(condition, message) {
  if (!condition) throw new Error(message);
}

export async function proveServerEndpoint({ client, listTools, refusedKeyStatus, serviceId, layerId }) {
  const answered = client.getServerVersion()?.name;
  requireProof(answered === SERVER_NAME, `/mcp was answered by '${answered}', not by ${SERVER_NAME}`);

  const tools = await listTools(client);
  requireProof(tools.some(tool => tool.name === QUERY_TOOL), `/mcp lists ${tools.length} tools and no ${QUERY_TOOL}`);

  const result = await client.callTool({ name: QUERY_TOOL,
    arguments: { serviceId, serviceLayerIndex: layerId, outFields: ['name'], returnGeometry: false } });
  const answer = JSON.stringify(result.structuredContent ?? result.content ?? null);
  const missing = SEEDED_NAMES.filter(name => !answer.includes(name));
  requireProof(!result.isError && missing.length === 0, `${QUERY_TOOL} did not return ${missing.join(', ')}: ${answer.slice(0, 500)}`);

  const status = await refusedKeyStatus();
  requireProof(status === 401, `/mcp answered ${status}, not 401, to an unknown API key`);
  return { tools: tools.length, features: SEEDED_NAMES.length };
}
