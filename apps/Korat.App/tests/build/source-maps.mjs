// Builds the console against a made-up Sentry service on this computer. Nothing is published.
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { mkdtemp, readFile, readdir, rm } from 'node:fs/promises';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const app = fileURLToPath(new URL('../..', import.meta.url));
const work = await mkdtemp(path.join(tmpdir(), 'korat-source-maps-'));

let answersUploads = true;
let requests = [];
let uploads = [];
const service = createServer((request, response) => {
  const parts = [];
  request.on('data', (part) => parts.push(part));
  request.on('end', () => {
    const body = Buffer.concat(parts);
    const { pathname } = new URL(request.url, 'http://service');
    requests.push({ pathname, token: request.headers.authorization, body });
    const answer = (status, value) => {
      response.writeHead(status, { 'content-type': 'application/json' });
      response.end(JSON.stringify(value));
    };
    if (!answersUploads) return answer(403, { detail: 'made-up refusal' });
    if (pathname.endsWith('/chunk-upload/')) {
      if (request.method === 'POST') uploads.push(body);
      return answer(200, {
        url: `${url}/api/0/organizations/made-up-org/chunk-upload/`,
        chunkSize: 8 << 20, chunksPerRequest: 64, maxFileSize: 1 << 30, maxRequestSize: 32 << 20,
        concurrency: 1, hashAlgorithm: 'sha1', compression: [],
        accept: ['release_files', 'sources', 'artifact_bundles', 'artifact_bundles_v2'],
      });
    }
    if (pathname.endsWith('/assemble/')) {
      const { chunks } = JSON.parse(body);
      return answer(200, uploads.length ? { state: 'ok', missingChunks: [] } : { state: 'not_found', missingChunks: chunks });
    }
    if (pathname.includes('/repos/')) return answer(200, []);
    const project = { id: '1', slug: 'made-up-project', name: 'made-up-project' };
    return answer(200, { id: '1', slug: 'made-up-org', name: 'made-up-org', version: 'made-up-release', projects: [project] });
  });
});
await new Promise((resolve) => service.listen(0, '127.0.0.1', resolve));
const url = `http://127.0.0.1:${service.address().port}`;
const settings = {
  SENTRY_AUTH_TOKEN: 'made-up-token',
  SENTRY_ORG: 'made-up-org',
  SENTRY_PROJECT: 'made-up-project',
  SENTRY_URL: url,
};

/** Builds once and returns the output, its files, and every other computer the build looked for. */
async function build(name, values) {
  requests = [];
  uploads = [];
  const outDir = path.join(work, name);
  const hosts = path.join(work, `${name}.hosts`);
  const env = Object.fromEntries(Object.entries(process.env).filter(([key]) => !/^SENTRY_|_proxy$/i.test(key)));
  const child = spawn(process.execPath, ['node_modules/vite/bin/vite.js', 'build', '--outDir', outDir, '--emptyOutDir'], {
    cwd: app,
    env: {
      ...env, ...values, TMPDIR: work, TEMP: work, HOSTS_FILE: hosts, VITE_COMMIT_SHA: 'made-up-release',
      NODE_OPTIONS: `--require ${JSON.stringify(path.join(app, 'tests/build/note-hosts.cjs'))}`,
    },
  });
  let output = '';
  child.stdout.on('data', (text) => (output += text));
  child.stderr.on('data', (text) => (output += text));
  const code = await new Promise((resolve) => child.on('close', resolve));
  assert.equal(code, 0, `${name}: the build failed\n${output}`);
  const files = await readdir(outDir, { recursive: true });
  assert.ok(files.includes('index.html'), `${name}: no application`);
  assert.deepEqual(files.filter((file) => file.endsWith('.map')), [], `${name}: source maps in the application`);
  const others = (await readFile(hosts, 'utf8').catch(() => '')).split('\n').filter(Boolean);
  assert.deepEqual([...new Set(others)], [], `${name}: the build looked for another computer`);
  const script = files.find((file) => /^assets[\\/]index-.*\.js$/.test(file));
  return { output, script: await readFile(path.join(outDir, script), 'utf8') };
}

try {
  await build('no-settings', {});
  assert.equal(requests.length, 0);

  for (const missing of Object.keys(settings)) {
    await build(`without-${missing}`, { ...settings, [missing]: '' });
    assert.equal(requests.length, 0, `a build without ${missing} asked the service`);
  }

  const { script } = await build('all-settings', settings);
  assert.ok(requests.every(({ token }) => token === 'Bearer made-up-token'));
  const assembled = requests.filter(({ pathname }) => pathname.endsWith('/assemble/')).map(({ body }) => JSON.parse(body));
  assert.ok(assembled.length > 0, 'no source maps arrived');
  assert.ok(assembled.every(({ version, projects }) => version === 'made-up-release' && projects.join() === 'made-up-project'));
  const map = /([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})-\d+\.js\.map/.exec(Buffer.concat(uploads).toString('latin1'));
  assert.ok(map, 'the upload has no source map');
  assert.ok(script.includes(map[1]), 'the uploaded map belongs to another application');

  answersUploads = false;
  const refused = await build('refused', settings);
  assert.ok(requests.length > 0);
  assert.match(refused.output, /non-fatal: source-map upload failed/);
  console.log('Source maps: uploaded only with all settings, never part of the application.');
} finally {
  service.close();
  service.closeAllConnections();
  await rm(work, { recursive: true, force: true });
}
