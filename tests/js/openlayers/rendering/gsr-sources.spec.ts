/** OpenLayers' GSR tile and image sources drawing Honua MapServer exports, graded by canvas pixels. */
import { test, expect, type Page } from '@playwright/test';
import { EvidenceCollector } from '../shared/evidence.js';

const PAGE_URL = `http://localhost:${process.env.OL_TEST_PAGE_PORT ?? '9876'}`;
// The browser_compat service from tests/seed/browser-compat.yaml, which every OpenLayers render run seeds.
const SERVICE_ID = 'browser_compat';
const SERVICE_PATH = `/rest/services/${SERVICE_ID}/MapServer`;
const EVIDENCE_REF = 'openlayers/rendering/gsr-sources.spec.ts';

// Polygon layer 2002 in tests/seed/browser-compat.yaml: poly-alpha spans
// -122.4250..-122.4150 by 37.7700..37.7800, and poly-beta starts at 37.7720.
const POLYGON_LAYER = 'show:2002';
const VIEW_CENTER = [-122.42, 37.775];
const VIEW_ZOOM = 15;
const INSIDE_POLY_ALPHA_ONLY = [-122.4225, 37.771];
const OUTSIDE_EVERY_FEATURE = [-122.405, 37.765];
const MIN_PAINTED_PIXELS = 500;

interface CanvasProbe {
  painted: number;
  insideAlpha: number;
  outsideAlpha: number;
}

const SOURCES = [
  { kind: 'tile', extension: 'JS-EXT-OL-GSR-01', label: 'TileArcGISRest' },
  { kind: 'image', extension: 'JS-EXT-OL-GSR-02', label: 'ImageArcGISRest' },
] as const;

async function probeCanvas(page: Page): Promise<CanvasProbe> {
  return page.evaluate(({ inside, outside }) => {
    const map = (window as any).__MAP;
    const ol = (window as any).ol;
    const canvas = document.querySelector('#map canvas') as HTMLCanvasElement;
    const context = canvas.getContext('2d')!;
    const ratio = canvas.width / map.getSize()[0];
    const alphaAt = (lonLat: number[]) => {
      const [x, y] = map.getPixelFromCoordinate(ol.proj.fromLonLat(lonLat));
      return context.getImageData(Math.round(x * ratio), Math.round(y * ratio), 1, 1).data[3];
    };
    const data = context.getImageData(0, 0, canvas.width, canvas.height).data;
    let painted = 0;
    for (let i = 3; i < data.length; i += 4) {
      if (data[i] > 0) painted++;
    }
    return { painted, insideAlpha: alphaAt(inside), outsideAlpha: alphaAt(outside) };
  }, { inside: INSIDE_POLY_ALPHA_ONLY, outside: OUTSIDE_EVERY_FEATURE });
}

for (const source of SOURCES) {
  test(`OpenLayers ${source.label} draws Honua MapServer polygons where the fixture puts them`, async ({ page }) => {
    const evidence = new EvidenceCollector('mapserver');
    for (const id of ['CERT-CONN-01', 'CERT-RNDR-01']) evidence.attempt(id);
    evidence.attemptExtension(source.extension);
    const exportRequests: string[] = [];
    page.on('request', request => {
      if (request.url().includes(`${SERVICE_PATH}/export`)) exportRequests.push(request.url());
    });
    try {
      const query = new URLSearchParams({
        serviceUrl: `${PAGE_URL}${SERVICE_PATH}`,
        source: source.kind,
        layers: POLYGON_LAYER,
        center: VIEW_CENTER.join(','),
        zoom: String(VIEW_ZOOM),
      });
      await page.goto(`${PAGE_URL}/gsr-test-page.html?${query}`);
      await page.waitForFunction(() => (window as any).__RENDER_COMPLETE === true, null, { timeout: 30_000 });
      expect(await page.evaluate(() => (window as any).__ERROR)).toBeNull();
      expect(await page.evaluate(() => (window as any).__LOAD_ERRORS)).toBe(0);
      expect(exportRequests.length).toBeGreaterThan(0);
      evidence.record('CERT-CONN-01', 'pass', {
        measuredCount: exportRequests.length,
        notes: `${source.label} issued ${exportRequests.length} export request(s) to ${SERVICE_PATH}`,
        evidenceRef: EVIDENCE_REF,
      });

      const probe = await probeCanvas(page);
      expect(probe.painted).toBeGreaterThanOrEqual(MIN_PAINTED_PIXELS);
      expect(probe.insideAlpha).toBeGreaterThan(0);
      expect(probe.outsideAlpha).toBe(0);
      const notes = `${source.label}: ${probe.painted} painted pixels; poly-alpha interior alpha ${probe.insideAlpha}, `
        + `empty ground alpha ${probe.outsideAlpha}`;
      evidence.record('CERT-RNDR-01', 'pass', { measuredCount: probe.painted, notes, evidenceRef: EVIDENCE_REF });
      evidence.recordExtension(source.extension, 'pass', { measuredCount: probe.painted, notes });
    } catch (error) {
      for (const id of ['CERT-CONN-01', 'CERT-RNDR-01']) {
        evidence.record(id, 'fail', { notes: String(error), evidenceRef: EVIDENCE_REF });
      }
      evidence.recordExtension(source.extension, 'fail', { notes: String(error) });
      throw error;
    } finally {
      evidence.write();
    }
  });
}
