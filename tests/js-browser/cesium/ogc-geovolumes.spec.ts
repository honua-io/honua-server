// CesiumJS follows an OGC API - 3D GeoVolumes collection to its 3D Tiles tileset.
// The surface is experimental, so this spec carries no certification ids and
// adds nothing to the certification evidence.

import { expect, test, type Page } from '@playwright/test';
import { createViewer } from './support/cesium-harness.js';

// Published by docker/client-compat/seed/publish-scene.py from the seeded polygon layer.
const SCENE_ID = 'cert-browser-polygons';
const GEOVOLUMES_ACCESS_RELATION = 'https://www.opengis.net/def/rel/ogc/1.0/3d-geovolumes';
const TILESET_LOAD_TIMEOUT_MS = 30_000;

interface TilesetLink {
  bbox: number[];
  tilesetUrl: string | null;
}

interface TilesetLoad {
  allLoaded: boolean;
  tileFailures: string[];
  tilesWithContent: number;
}

// Reads the collection the way a client does and returns the 3D Tiles link it advertises.
function findTilesetLink(page: Page, proxyOrigin: string): Promise<TilesetLink> {
  return page.evaluate(async ({ proxyOrigin, sceneId, accessRelation }) => {
    const Cesium = (window as any).Cesium;
    const collection = await Cesium.Resource.fetchJson({
      url: `${proxyOrigin}/ogc/geovolumes/collections/${encodeURIComponent(sceneId)}`,
      queryParameters: { f: 'json' },
    });
    const threeDTiles = collection.links.find(
      (link: { rel: string; type?: string }) => link.rel === accessRelation && link.type === 'application/json',
    );
    return { bbox: collection.extent.spatial.bbox[0], tilesetUrl: threeDTiles?.href ?? null };
  }, { proxyOrigin, sceneId: SCENE_ID, accessRelation: GEOVOLUMES_ACCESS_RELATION });
}

// A viewer that draws only the tileset over a black background, so any non-black pixel is tileset content.
function createBlankViewer(page: Page): Promise<void> {
  return page.evaluate(() => {
    const Cesium = (window as any).Cesium;
    const cesiumViewer = new Cesium.Viewer('cesiumContainer', {
      baseLayer: false,
      baseLayerPicker: false,
      timeline: false,
      animation: false,
      geocoder: false,
      homeButton: false,
      sceneModePicker: false,
      navigationHelpButton: false,
      fullscreenButton: false,
      infoBox: false,
      selectionIndicator: false,
      contextOptions: { webgl: { preserveDrawingBuffer: true } },
    });
    const scene = cesiumViewer.scene;
    scene.backgroundColor = Cesium.Color.BLACK;
    for (const decoration of [scene.skyBox, scene.skyAtmosphere, scene.sun, scene.moon]) {
      if (decoration) decoration.show = false;
    }
    scene.globe.show = false;
    (window as any).__cesiumViewer = cesiumViewer;
  });
}

function loadTileset(page: Page, tilesetUrl: string): Promise<TilesetLoad> {
  return page.evaluate(async ({ tilesetUrl, timeoutMs }) => {
    const Cesium = (window as any).Cesium;
    const cesiumViewer = (window as any).__cesiumViewer;
    const tileset = await Cesium.Cesium3DTileset.fromUrl(tilesetUrl);
    const tileFailures: string[] = [];
    tileset.tileFailed.addEventListener((error: { url?: string; message?: string }) => {
      tileFailures.push(`${error.url ?? 'unknown tile'}: ${error.message ?? 'load failed'}`);
    });
    const allLoaded = new Promise<boolean>((resolve) => {
      const timeout = setTimeout(() => resolve(false), timeoutMs);
      tileset.allTilesLoaded.addEventListener(() => {
        clearTimeout(timeout);
        resolve(true);
      });
    });
    cesiumViewer.scene.primitives.add(tileset);
    await cesiumViewer.zoomTo(tileset);
    return {
      allLoaded: await allLoaded,
      tileFailures,
      tilesWithContent: tileset.statistics.numberOfTilesWithContentReady as number,
    };
  }, { tilesetUrl, timeoutMs: TILESET_LOAD_TIMEOUT_MS });
}

test.describe('Cesium OGC API - 3D GeoVolumes', () => {
  test('Cesium3DTileset loads and renders the tileset linked from a 3D GeoVolumes collection', async ({ page }) => {
    const viewer = await createViewer(page);
    const link = await findTilesetLink(page, viewer.proxyOrigin);
    expect(link.bbox, 'a GeoVolume extent is three-dimensional').toHaveLength(6);
    expect(link.tilesetUrl, '3D Tiles access link').toContain(`/scenes/${SCENE_ID}/tileset.json`);

    await createBlankViewer(page);
    const loaded = await loadTileset(page, link.tilesetUrl!);
    expect(loaded.allLoaded, 'every visible tile of the linked tileset loaded').toBe(true);
    expect(loaded.tileFailures, 'no tile failed to load').toEqual([]);
    expect(loaded.tilesWithContent, 'at least one tile with content is ready').toBeGreaterThan(0);
    expect(await viewer.countNonBackgroundPixels({ r: 0, g: 0, b: 0 }), 'the tileset drew pixels').toBeGreaterThan(0);
  });
});
