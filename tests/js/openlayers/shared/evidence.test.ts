/**
 * Unit tests for EvidenceCollector pending-attempt tracking.
 *
 * Validates that the attempt/record pairing correctly detects unmatched
 * attempts when multiple tests target the same CERT or extension ID.
 */
import { mkdtempSync, writeFileSync, existsSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { describe, it, expect, vi, afterEach } from 'vitest';
import { EvidenceCollector, clearMergeCertFiles } from './evidence';

function createIsolatedCollector(protocol: string): EvidenceCollector {
  return new EvidenceCollector(protocol, { mergeExisting: false });
}

describe('EvidenceCollector', () => {
  afterEach(() => vi.unstubAllEnvs());

  it('unfiltered WFS retrieval extension cannot supply core query filtering credit', () => {
    const collector = createIsolatedCollector('wfs');
    collector.attemptExtension('JS-EXT-OL-WFS-GETFEATURE-01');
    collector.recordExtension('JS-EXT-OL-WFS-GETFEATURE-01', 'pass', { notes: 'Unfiltered GetFeature parsed' });
    const envelope = collector.build();
    expect(envelope.extensions.find(row => row.test_case_id === 'JS-EXT-OL-WFS-GETFEATURE-01')?.status).toBe('pass');
    expect(envelope.results.find(row => row.test_case_id === 'CERT-QFLT-01')?.status).toBe('skip');
  });

  it('binds Docker observations to the supplied server source rather than the harness checkout', () => {
    const source = '1234567890abcdef1234567890abcdef12345678';
    vi.stubEnv('GITHUB_SHA', source);
    expect(createIsolatedCollector('ogc-features').build().server_version).toBe(source);
  });

  // -----------------------------------------------------------------------
  // Core CERT: pending-attempt guard
  // -----------------------------------------------------------------------

  describe('core attempt guard with duplicate IDs', () => {
    it('emits fail when second attempt for same ID is not recorded', () => {
      const c = createIsolatedCollector('ogc-features');

      // Test A: attempt + record pass → matched
      c.attempt('CERT-CONN-01');
      c.record('CERT-CONN-01', 'pass', { notes: 'test A' });

      // Test B: attempt but throw before record → pending = 1
      c.attempt('CERT-CONN-01');
      // (test throws — no record call)

      const envelope = c.build();
      const result = envelope.results.find(r => r.test_case_id === 'CERT-CONN-01');
      expect(result).toBeDefined();
      expect(result!.status).toBe('fail');
      expect(result!.notes).toContain('assertion failed before evidence was recorded');
    });

    it('preserves pass when all attempts are matched by records', () => {
      const c = createIsolatedCollector('ogc-features');

      c.attempt('CERT-CONN-01');
      c.record('CERT-CONN-01', 'pass', { notes: 'test A' });

      c.attempt('CERT-CONN-01');
      c.record('CERT-CONN-01', 'pass', { notes: 'test B' });

      const envelope = c.build();
      const result = envelope.results.find(r => r.test_case_id === 'CERT-CONN-01');
      expect(result).toBeDefined();
      expect(result!.status).toBe('pass');
    });

    it('single unmatched attempt without any record emits fail', () => {
      const c = createIsolatedCollector('ogc-features');

      c.attempt('CERT-DISC-01');
      // (test throws)

      const envelope = c.build();
      const result = envelope.results.find(r => r.test_case_id === 'CERT-DISC-01');
      expect(result).toBeDefined();
      expect(result!.status).toBe('fail');
    });

    it('unattempted applicable ID emits skip', () => {
      const c = createIsolatedCollector('ogc-features');

      const envelope = c.build();
      const result = envelope.results.find(r => r.test_case_id === 'CERT-DISC-01');
      expect(result).toBeDefined();
      expect(result!.status).toBe('skip');
    });
  });

  // -----------------------------------------------------------------------
  // Extension: pending-attempt guard
  // -----------------------------------------------------------------------

  describe('extension attempt guard with duplicate IDs', () => {
    it('emits fail when second extension attempt is not recorded', () => {
      const c = createIsolatedCollector('mvt');

      // Test A: attempt + record pass → matched
      c.attemptExtension('JS-EXT-01');
      c.recordExtension('JS-EXT-01', 'pass', { notes: 'test A' });

      // Test B: attempt but throw before record → pending = 1
      c.attemptExtension('JS-EXT-01');
      // (test throws)

      const envelope = c.build();
      const ext = envelope.extensions.find(e => e.test_case_id === 'JS-EXT-01');
      expect(ext).toBeDefined();
      expect(ext!.status).toBe('fail');
      expect(ext!.notes).toContain('assertion failed before evidence was recorded');
    });

    it('preserves pass when all extension attempts are matched', () => {
      const c = createIsolatedCollector('mvt');

      c.attemptExtension('JS-EXT-01');
      c.recordExtension('JS-EXT-01', 'pass', { notes: 'test A' });

      c.attemptExtension('JS-EXT-01');
      c.recordExtension('JS-EXT-01', 'pass', { notes: 'test B' });

      const envelope = c.build();
      const ext = envelope.extensions.find(e => e.test_case_id === 'JS-EXT-01');
      expect(ext).toBeDefined();
      expect(ext!.status).toBe('pass');
    });

    it('fail-wins: record(fail) followed by unmatched attempt still fails', () => {
      const c = createIsolatedCollector('mvt');

      c.attemptExtension('JS-EXT-01');
      c.recordExtension('JS-EXT-01', 'fail', { notes: 'test A failed' });

      // Second attempt that throws
      c.attemptExtension('JS-EXT-01');

      const envelope = c.build();
      const ext = envelope.extensions.find(e => e.test_case_id === 'JS-EXT-01');
      expect(ext).toBeDefined();
      expect(ext!.status).toBe('fail');
    });
  });

  // -----------------------------------------------------------------------
  // Fail-wins precedence (pre-existing, regression guard)
  // -----------------------------------------------------------------------

  describe('fail-wins precedence', () => {
    it('core: fail is not overwritten by later pass', () => {
      const c = createIsolatedCollector('ogc-features');

      c.attempt('CERT-CONN-01');
      c.record('CERT-CONN-01', 'fail', { notes: 'first: fail' });

      c.attempt('CERT-CONN-01');
      c.record('CERT-CONN-01', 'pass', { notes: 'second: pass' });

      const envelope = c.build();
      const result = envelope.results.find(r => r.test_case_id === 'CERT-CONN-01');
      expect(result!.status).toBe('fail');
      expect(result!.notes).toBe('first: fail');
    });

    it('extension: fail is not overwritten by later pass', () => {
      const c = createIsolatedCollector('mvt');

      c.attemptExtension('JS-EXT-01');
      c.recordExtension('JS-EXT-01', 'fail', { notes: 'first: fail' });

      c.attemptExtension('JS-EXT-01');
      c.recordExtension('JS-EXT-01', 'pass', { notes: 'second: pass' });

      const envelope = c.build();
      const ext = envelope.extensions.find(e => e.test_case_id === 'JS-EXT-01');
      expect(ext!.status).toBe('fail');
      expect(ext!.notes).toBe('first: fail');
    });
  });
});

describe('EvidenceCollector run-scoped merge', () => {
  afterEach(() => vi.unstubAllEnvs());

  it('merges prior results and extensions when run_id matches', () => {
    const dir = mkdtempSync(join(tmpdir(), 'honua-cert-merge-same-'));
    try {
      vi.stubEnv('CERT_RUN_ID', 'run-123');

      const first = new EvidenceCollector('mvt', { outDir: dir });
      first.attempt('CERT-CONN-01');
      first.record('CERT-CONN-01', 'pass', { notes: 'from vitest' });
      first.attemptExtension('JS-EXT-01');
      first.recordExtension('JS-EXT-01', 'pass', { notes: 'from vitest' });
      first.write();

      const second = new EvidenceCollector('mvt', { outDir: dir });
      second.attempt('CERT-RNDR-01');
      second.record('CERT-RNDR-01', 'pass', { notes: 'from playwright' });
      const envelope = second.build();

      expect(envelope.results.find(r => r.test_case_id === 'CERT-CONN-01')?.status).toBe('pass');
      expect(envelope.results.find(r => r.test_case_id === 'CERT-RNDR-01')?.status).toBe('pass');
      expect(envelope.extensions.find(e => e.test_case_id === 'JS-EXT-01')?.status).toBe('pass');
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });

  it('ignores prior results and extensions when run_id differs', () => {
    const dir = mkdtempSync(join(tmpdir(), 'honua-cert-merge-diff-'));
    try {
      vi.stubEnv('CERT_RUN_ID', 'run-old');
      const oldRun = new EvidenceCollector('mvt', { outDir: dir });
      oldRun.attempt('CERT-CONN-01');
      oldRun.record('CERT-CONN-01', 'fail', { notes: 'stale failure' });
      oldRun.attemptExtension('JS-EXT-01');
      oldRun.recordExtension('JS-EXT-01', 'pass', { notes: 'stale extension pass' });
      oldRun.write();

      vi.stubEnv('CERT_RUN_ID', 'run-new');
      const newRun = new EvidenceCollector('mvt', { outDir: dir });
      newRun.attempt('CERT-RNDR-01');
      newRun.record('CERT-RNDR-01', 'pass', { notes: 'fresh render pass' });
      const envelope = newRun.build();

      expect(envelope.results.find(r => r.test_case_id === 'CERT-CONN-01')?.status).toBe('skip');
      expect(envelope.results.find(r => r.test_case_id === 'CERT-RNDR-01')?.status).toBe('pass');
      expect(envelope.extensions).toHaveLength(0);
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });
});

describe('clearMergeCertFiles', () => {
  it('removes stale merge cert files and run sentinel while preserving spec and unrelated files', () => {
    const dir = mkdtempSync(join(tmpdir(), 'honua-cert-clean-'));
    try {
      writeFileSync(join(dir, 'js-ogc-features.cert.json'), '{}');
      writeFileSync(join(dir, 'js-mvt.cert.json'), '{}');
      writeFileSync(join(dir, '.cert-run-id'), 'old-run\n');
      writeFileSync(join(dir, '20261201T000000Z-js-mvt.cert.json'), '{}');
      writeFileSync(join(dir, 'unrelated.json'), '{}');

      clearMergeCertFiles(dir);

      expect(existsSync(join(dir, 'js-ogc-features.cert.json'))).toBe(false);
      expect(existsSync(join(dir, 'js-mvt.cert.json'))).toBe(false);
      expect(existsSync(join(dir, '.cert-run-id'))).toBe(false);
      expect(existsSync(join(dir, '20261201T000000Z-js-mvt.cert.json'))).toBe(true);
      expect(existsSync(join(dir, 'unrelated.json'))).toBe(true);
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });

  it('preserves merge files matching preserveRunId and removes older or corrupt ones', () => {
    const dir = mkdtempSync(join(tmpdir(), 'honua-cert-preserve-'));
    try {
      writeFileSync(join(dir, 'js-mvt.cert.json'), JSON.stringify({ run_id: 'run-current' }));
      writeFileSync(join(dir, 'js-wms.cert.json'), JSON.stringify({ run_id: 'run-old' }));
      writeFileSync(join(dir, 'js-wfs.cert.json'), 'not-json');

      clearMergeCertFiles(dir, 'run-current');

      expect(existsSync(join(dir, 'js-mvt.cert.json'))).toBe(true);
      expect(existsSync(join(dir, 'js-wms.cert.json'))).toBe(false);
      expect(existsSync(join(dir, 'js-wfs.cert.json'))).toBe(false);
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });
});
