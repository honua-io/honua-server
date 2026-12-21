// CesiumJS follows an OGC API - 3D GeoVolumes collection to its 3D Tiles tileset.
// The surface is experimental, so this spec carries no certification ids and
// adds nothing to the certification evidence.

import { expect, test } from '@playwright/test';
import { createViewer } from './support/cesium-harness.js';

// Published by docker/client-compat/seed/publish-scene.py from the seeded polygon layer.
const SCENE_ID = 'cert-browser-polygons';
const GEOVOLUMES_ACCESS_RELATION = 'https://www.opengis.net/def/rel/ogc/1.0/3d-geovolumes';
const TILESET_LOAD_TIMEOUT_MS = 30_000;

test.describe('Cesium OGC API - 3D GeoVolumes', () => {
  test('Cesium3DTileset loads and renders the tileset linked from a 3D GeoVolumes collection', async ({ page }) => {
    const viewer = await createViewer(page);
    const loaded = await page.evaluate(async ({ proxyOrigin, sceneId, accessRelation, timeoutMs }) => {
      const Cesium = (window as any).Cesium;
      const collection = await Cesium.Resource.fetchJson({
        url: `${proxyOrigin}/ogc/geovolumes/collections/${encodeURIComponent(sceneId)}`,
        queryParameters: { f: 'json' },
      });
      const threeDTiles = collection.links.find(
        (link: { rel: string; type?: string }) => link.rel === accessRelation && link.type === 'application/json',
      );
      if (!threeDTiles) {
        return { bbox: collection.extent.spatial.bbox[0], tilesetUrl: null, allLoaded: false, tileFailures: [], tilesWithContent: 0 };
      }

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
      cesiumViewer.scene.backgroundColor = Cesium.Color.BLACK;
      if (cesiumViewer.scene.skyBox) cesiumViewer.scene.skyBox.show = false;
      if (cesiumViewer.scene.skyAtmosphere) cesiumViewer.scene.skyAtmosphere.show = false;
      if (cesiumViewer.scene.sun) cesiumViewer.scene.sun.show = false;
      if (cesiumViewer.scene.moon) cesiumViewer.scene.moon.show = false;
      cesiumViewer.scene.globe.show = false;
      (window as any).__cesiumViewer = cesiumViewer;

      const tileset = await Cesium.Cesium3DTileset.fromUrl(threeDTiles.href);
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
        bbox: collection.extent.spatial.bbox[0],
        tilesetUrl: threeDTiles.href,
        allLoaded: await allLoaded,
        tileFailures,
        tilesWithContent: tileset.statistics.numberOfTilesWithContentReady as number,
      };
    }, {
      proxyOrigin: viewer.proxyOrigin,
      sceneId: SCENE_ID,
      accessRelation: GEOVOLUMES_ACCESS_RELATION,
      timeoutMs: TILESET_LOAD_TIMEOUT_MS,
    });

    expect(loaded.bbox, 'a GeoVolume extent is three-dimensional').toHaveLength(6);
    expect(loaded.tilesetUrl, '3D Tiles access link').toContain(`/scenes/${SCENE_ID}/tileset.json`);
    expect(loaded.allLoaded, 'every visible tile of the linked tileset loaded').toBe(true);
    expect(loaded.tileFailures, 'no tile failed to load').toEqual([]);
    expect(loaded.tilesWithContent, 'at least one tile with content is ready').toBeGreaterThan(0);
    expect(await viewer.countNonBackgroundPixels({ r: 0, g: 0, b: 0 }), 'the tileset drew pixels').toBeGreaterThan(0);
  });
});
