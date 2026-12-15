import { describe, expect, it } from 'vitest';
import configSource from '../vite.config.ts?raw';

// Vite's build preload helper resolves a lazy chunk's shared CSS as
// "/" + dep when the base is absolute, which 404s behind a UrlBase proxy
// prefix. This guard fails when the base is removed or made absolute.
describe('vite build base', () => {
  it('stays relative so built chunks resolve preloads against their own URL', () => {
    const match = configSource.match(/^\s*base:\s*['"]([^'"]*)['"]/m);
    expect(match, 'vite.config.ts must set an explicit base').not.toBeNull();

    const base = match![1];
    expect(base.startsWith('/'), `base "${base}" must not be absolute`).toBe(false);
  });
});