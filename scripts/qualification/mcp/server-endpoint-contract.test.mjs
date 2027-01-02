import assert from 'node:assert/strict';
import test from 'node:test';

import { proveServerEndpoint } from './server-endpoint-contract.mjs';

const names = [1, 2, 3, 4, 5].map(number => `MCP Polygon 0${number}`);

function server(changes = {}) {
  const answer = { name: 'honua.operator.mcp', tools: ['honua_query_features'], features: names, status: 401, isError: false, ...changes };
  return {
    client: {
      getServerVersion: () => ({ name: answer.name }),
      callTool: async call => {
        assert.deepEqual([call.arguments.serviceId, call.arguments.serviceLayerIndex], ['seeded', 10]);
        return { isError: answer.isError, structuredContent: { features: answer.features.map(name => ({ attributes: { name } })) } };
      },
    },
    listTools: async () => answer.tools.map(name => ({ name })),
    refusedKeyStatus: async () => answer.status,
    serviceId: 'seeded',
    layerId: 10,
  };
}

test('a server that answers for itself is accepted', async () => {
  assert.deepEqual(await proveServerEndpoint(server()), { tools: 1, features: 5 });
});

for (const [fault, changes, message] of [
  ['the in-memory server of an SDK', { name: 'honua-mcp' }, /answered by 'honua-mcp'/],
  ['an empty tool list', { tools: [] }, /lists 0 tools/],
  ['a missing feature', { features: names.slice(1) }, /did not return MCP Polygon 01/],
  ['a failed call', { isError: true }, /did not return/],
  ['an accepted unknown key', { status: 200 }, /answered 200, not 401/],
]) {
  test(`${fault} is refused`, async () => {
    await assert.rejects(proveServerEndpoint(server(changes)), message);
  });
}
