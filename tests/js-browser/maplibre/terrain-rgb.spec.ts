// Terrain-RGB TileJSON and raster-dem compatibility for MapLibre GL JS.
// Seed data: tests/seed/browser-compat.yaml (layer 2000, constant 180 m raster).

import { test, expect, type Page } from '@playwright/test';
import { createMap } from './support/map-harness.js';
import { getStyleUrl } from './support/style-discovery.js';
import { BASE_URL, POINT_CENTER, POINT_LAYER_ID } from './support/constants.js';

const SEED_ELEVATION_METERS = 180;
const ELEVATION_ZOOM = 12;
const PNG_MAGIC = [137, 80, 78, 71, 13, 10, 26, 10];

interface TerrainTileJson {
  tilejson: string;
  format: string;
  tiles: string[];
  encoding: { type: string; tileSize: number };
}

interface DecodedPixel {
  r: number;
  g: number;
  b: number;
  a: number;
}

function tileCoordForLngLat(lng: number, lat: number, zoom: number): { x: number; y: number } {
  const n = 2 ** zoom;
  const latRad = (lat * Math.PI) / 180;
  const x = Math.floor(((lng + 180) / 360) * n);
  const y = Math.floor(((1 - Math.asinh(Math.tan(latRad)) / Math.PI) / 2) * n);
  return { x, y };
}

function decodeTerrainRgbMeters(pixel: DecodedPixel): number {
  return -10000 + (pixel.r * 65536 + pixel.g * 256 + pixel.b) * 0.1;
}

async function readCenterPixel(page: Page, pngBytes: Buffer): Promise<DecodedPixel> {
  const base64 = pngBytes.toString('base64');
  return page.evaluate(async (encoded) => {
    const binary = atob(encoded);
    const bytes = new Uint8Array(binary.length);
    for (let i = 0; i < binary.length; i++) {
      bytes[i] = binary.charCodeAt(i);
    }
    const bitmap = await createImageBitmap(new Blob([bytes], { type: 'image/png' }));
    const canvas = document.createElement('canvas');
    canvas.width = bitmap.width;
    canvas.height = bitmap.height;
    const ctx = canvas.getContext('2d');
    if (!ctx) {
      throw new Error('2D canvas context unavailable');
    }
    ctx.drawImage(bitmap, 0, 0);
    const [r, g, b, a] = ctx.getImageData(
      Math.floor(bitmap.width / 2),
      Math.floor(bitmap.height / 2),
      1,
      1,
    ).data;
    return { r, g, b, a };
  }, base64);
}

async function mountTerrainDemSource(page: Page, tileUrlTemplate: string): Promise<boolean> {
  return page.evaluate(
    (tiles) =>
      new Promise<boolean>((resolve, reject) => {
        const maplibreMap = (window as any).__map;
        if (!maplibreMap) {
          reject(new Error('MapLibre map not initialized'));
          return;
        }
        const timeoutId = setTimeout(() => reject(new Error('Terrain-RGB source idle timeout')), 15_000);
        maplibreMap.once('idle', () => {
          clearTimeout(timeoutId);
          resolve(Boolean(maplibreMap.isSourceLoaded('terrain-rgb')));
        });
        maplibreMap.addSource('terrain-rgb', {
          type: 'raster-dem',
          tiles: [tiles],
          tileSize: 256,
          encoding: 'mapbox',
        });
        maplibreMap.addLayer({ id: 'terrain-hillshade', type: 'hillshade', source: 'terrain-rgb' });
      }),
    tileUrlTemplate,
  );
}

async function verifyTileJson(request: import('@playwright/test').APIRequestContext): Promise<void> {
  const response = await request.get(`${BASE_URL}/terrain/${POINT_LAYER_ID}/tile.json`);
  expect(response.status()).toBe(200);
  expect(response.headers()['content-type'] ?? '').toContain('application/json');

  const metadata = (await response.json()) as TerrainTileJson;
  expect(metadata.tilejson.startsWith('3.')).toBe(true);
  expect(metadata.format).toBe('terrain-rgb');
  expect(metadata.encoding.type).toBe('mapbox-terrain-rgb');
  expect(metadata.encoding.tileSize).toBe(256);
  expect(metadata.tiles.length).toBeGreaterThan(0);
}

async function verifyPngElevation(
  page: Page,
  request: import('@playwright/test').APIRequestContext,
): Promise<void> {
  const { x, y } = tileCoordForLngLat(POINT_CENTER[0], POINT_CENTER[1], ELEVATION_ZOOM);
  const response = await request.get(`${BASE_URL}/terrain/${POINT_LAYER_ID}/${ELEVATION_ZOOM}/${x}/${y}.png`);
  expect(response.status()).toBe(200);
  expect(response.headers()['content-type'] ?? '').toContain('image/png');

  const body = await response.body();
  expect([...body.subarray(0, 8)]).toEqual(PNG_MAGIC);

  const pixel = await readCenterPixel(page, body);
  expect(pixel.a).toBe(255);
  expect(Math.abs(decodeTerrainRgbMeters(pixel) - SEED_ELEVATION_METERS)).toBeLessThanOrEqual(0.2);
}

async function verifyRasterDemMount(
  page: Page,
  request: import('@playwright/test').APIRequestContext,
): Promise<void> {
  const tileRequests: { status: number; contentType: string }[] = [];
  await page.route(
    (url) => url.pathname.startsWith(`/terrain/${POINT_LAYER_ID}/`) && url.pathname.endsWith('.png'),
    async (route) => {
      const response = await route.fetch();
      tileRequests.push({
        status: response.status(),
        contentType: response.headers()['content-type'] ?? '',
      });
      await route.fulfill({ response });
    },
  );

  await createMap(page, {
    styleUrl: await getStyleUrl(request, POINT_LAYER_ID),
    center: POINT_CENTER,
    zoom: ELEVATION_ZOOM,
  });

  const loaded = await mountTerrainDemSource(page, `${BASE_URL}/terrain/${POINT_LAYER_ID}/{z}/{x}/{y}.png`);
  expect(loaded).toBe(true);

  const okPngTiles = tileRequests.filter((r) => r.status === 200 && r.contentType.includes('image/png'));
  expect(okPngTiles.length).toBeGreaterThan(0);
}

test.describe('Terrain-RGB Source', () => {
  test('[CERT-DISC-01] Terrain-RGB TileJSON declares terrain-rgb encoding', async ({ request }) => {
    await verifyTileJson(request);
  });

  test('[CERT-CONN-01] Terrain-RGB tile returns PNG encoding the seeded elevation', async ({ page, request }) => {
    await verifyPngElevation(page, request);
  });

  test('[CERT-RNDR-01] MapLibre loads Terrain-RGB as a raster-dem source', async ({ page, request }) => {
    await verifyRasterDemMount(page, request);
  });
});
