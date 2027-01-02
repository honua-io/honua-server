import { resolve } from 'node:path';
import { bootstrapHonuaServer } from '../shared/js-bootstrap.js';
import { clearMergeCertFiles } from './openlayers/shared/evidence.js';

const projectRoot = resolve(__dirname, '..', '..');

export default async function () {
  clearMergeCertFiles();
  const { teardown } = await bootstrapHonuaServer({
    defaultPort: '5555',
    label: 'JS tests',
    projectRoot,
  });
  return teardown;
}
