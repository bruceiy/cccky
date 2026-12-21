#!/usr/bin/env node
/**
 * Guard against shipping a dashboard whose inline JavaScript does not parse.
 *
 * A syntax error in the page's <script> block fails silently in the browser:
 * the markup still renders, so the page looks like an empty skeleton rather
 * than an obvious error. This was a real regression once, so it is checked.
 *
 * Usage: node tools/check-pages.mjs [port] | --html-dir <directory> [--port <port]
 */
import { execFileSync } from 'node:child_process';
import { readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { get } from 'node:http';

const args = process.argv.slice(2);
const dirIndex = args.indexOf('--html-dir');
const htmlDir = dirIndex >= 0 ? resolve(args[dirIndex + 1]) : null;
const portIndex = args.indexOf('--port');
const legacyPort = args.find((arg) => /^\d+$/.test(arg));
const port = Number(portIndex >= 0 ? args[portIndex + 1] : (legacyPort ?? 8724));

function fetchPage(path) {
  return new Promise((resolve, reject) => {
    const req = get({ host: '127.0.0.1', port, path }, (res) => {
      let body = '';
      res.setEncoding('utf8');
      res.on('data', (c) => { body += c; });
      res.on('end', () => resolve(body));
    });
    req.on('error', reject);
    req.setTimeout(5000, () => { req.destroy(new Error('timeout')); });
  });
}

let failures = 0;
for (const [name, path] of [['dashboard', '/'], ['compact', '/?compact=1']]) {
  let html;
  try {
    html = htmlDir
      ? readFileSync(join(htmlDir, name === 'dashboard' ? 'dashboard.html' : 'compact.html'), 'utf8')
      : await fetchPage(path);
  } catch (err) {
    console.log(`FAIL  ${name}: cannot fetch ${path} (${err.message})`);
    failures += 1;
    continue;
  }

  const opens = (html.match(/<script>/g) ?? []).length;
  const closes = (html.match(/<\/script>/g) ?? []).length;
  if (opens !== closes || opens === 0) {
    console.log(`FAIL  ${name}: unbalanced <script> tags (${opens} open / ${closes} close)`);
    failures += 1;
    continue;
  }

  const scripts = Array.from(html.matchAll(/<script>([\s\S]*?)<\/script>/g), m => m[1]).join('\n;\n');
  const file = join(tmpdir(), `check-pages-${name}.js`);
  writeFileSync(file, scripts);
  try {
    execFileSync(process.execPath, ['--check', file], { stdio: 'pipe' });
  } catch (err) {
    console.log(`FAIL  ${name}: inline JS does not parse`);
    console.log(String(err.stderr ?? err.stdout ?? err.message).trim());
    failures += 1;
    continue;
  }

  // The page is useless if the renderer never gets wired up.
  if (!/EventSource\('\/api\/stream'\)/.test(scripts) || !/function render\(/.test(scripts)) {
    console.log(`FAIL  ${name}: script is missing the stream wiring or render()`);
    failures += 1;
    continue;
  }

  console.log(`ok    ${name} (${html.length} bytes, JS ${scripts.length} bytes parses)`);
}

if (failures > 0) {
  console.log(`\n${failures} page check(s) failed`);
  process.exit(1);
}
console.log('\nall page checks passed');
