// @vitest-environment node
import { readdirSync, readFileSync } from 'node:fs';
import { dirname, join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';

const webRoot = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const srcRoot = join(webRoot, 'src');

function sourceFiles(directory: string): string[] {
  return readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    const path = join(directory, entry.name);
    if (entry.isDirectory()) {
      return sourceFiles(path);
    }

    return /\.(ts|tsx)$/.test(entry.name) ? [path] : [];
  });
}

// Built from parts so this test file does not hold the words it looks for.
const FORBIDDEN: [string, RegExp][] = [
  ['dangerously' + 'SetInnerHTML', /dangerouslySetInnerHTML/],
  ['inner' + 'HTML', /innerHTML/],
  ['outer' + 'HTML', /outerHTML/],
  ['local' + 'Storage', /localStorage/],
  ['session' + 'Storage', /sessionStorage/],
  ['document.' + 'cookie', /document\s*\.\s*cookie/],
  ['eval', /\beval\s*\(/],
  ['new Function', /new\s+Function\s*\(/],
  ['import.meta.' + 'env', /import\s*\.\s*meta\s*\.\s*env/],
  ['an API key (sp_...)', /sp_[A-Za-z0-9_-]{20,}/],
];

describe('source scan of web/src', () => {
  const files = sourceFiles(srcRoot);

  it('finds the source files', () => {
    expect(files.length).toBeGreaterThan(5);
    expect(files.map((file) => relative(srcRoot, file).replaceAll('\\', '/'))).toContain('api/gatewayClient.ts');
  });

  it.each(FORBIDDEN)('no source file uses %s', (_name, pattern) => {
    const offenders = files.filter((file) => pattern.test(readFileSync(file, 'utf8')));

    expect(offenders.map((file) => relative(webRoot, file))).toEqual([]);
  });

  it('only the gateway client calls fetch', () => {
    const callers = files
      .filter((file) => /\bfetch\s*\(/.test(readFileSync(file, 'utf8')))
      .map((file) => relative(srcRoot, file).replaceAll('\\', '/'));

    expect(callers).toEqual(['api/gatewayClient.ts']);
  });

  it('the patterns catch what they should', () => {
    const samples = [
      '<div dangerouslySetInnerHTML={{ __html: x }} />',
      'el.innerHTML = x',
      'el.outerHTML = x',
      'window.localStorage.setItem("k", v)',
      'sessionStorage.setItem("k", v)',
      'document.cookie = "k=v"',
      'eval("1")',
      'new Function("return 1")',
      'import.meta.env.VITE_KEY',
      'const key = "sp_' + 'abcdefghijklmnopqrstuvwxyz012345"',
    ];

    FORBIDDEN.forEach(([name, pattern], index) => {
      expect(pattern.test(samples[index] ?? ''), name).toBe(true);
    });
  });
});
