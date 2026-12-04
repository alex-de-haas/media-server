import test from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { imageReceipt } from './artifacts.mjs';
import { MetadataStore } from './metadata.mjs';
import { publishApps } from './publish.mjs';

const repository = 'example/media-server';
const platforms = ['linux/amd64', 'linux/arm64'];
const app = { id: 'example.media-server', manifest: 'manifest.json', profiles: ['docker'] };
const prefix = `apps/${app.id}`;
const sha256 = c => 'sha256:' + c.repeat(64);
const digestByBuild = [['a', 'b'], ['a', 'c']];
const images = ['api', 'web'].map(id => ({
  id, repository: `example/media-server-${id}`, appId: app.id, services: [id], platforms, reusable: false
}));
const manifest = {
  id: app.id, version: '1.0.0', runtimeProfiles: [{ key: 'docker', type: 'docker' }],
  services: images.map(({ id, repository }) => ({ key: id, runtimes: { docker: { type: 'docker', image: { repository } } } }))
};
const apiPath = `artifacts/images/api/${'d'.repeat(64)}/${'a'.repeat(64)}.json`;

async function fixture(t) {
  const temp = mkdtempSync(join(tmpdir(), 'hosty-repeat-build-'));
  t.after(() => rmSync(temp, { recursive: true, force: true }));
  const root = join(temp, 'source'), remote = join(temp, 'remote.git');
  const git = (...args) => execFileSync('git', args, { cwd: root, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();
  execFileSync('git', ['init', '--bare', remote], { stdio: 'ignore' });
  execFileSync('git', ['clone', remote, root], { stdio: 'ignore' });
  git('config', 'user.name', 'Test');
  git('config', 'user.email', 'test@example.test');
  git('commit', '--allow-empty', '-m', 'first source');
  const first = git('rev-parse', 'HEAD');
  git('commit', '--allow-empty', '-m', 'second source');
  const second = git('rev-parse', 'HEAD');
  const store = new MetadataStore(root, 'app-releases');
  const request = async url => {
    const [, , head, ...path] = new URL(url).pathname.slice(1).split('/');
    const bytes = store.read(head, path.join('/'));
    return { ok: bytes !== null, url, headers: new Headers(), body: bytes === null ? [] : [Buffer.from(bytes)] };
  };
  const publish = async (build, { prove = async () => {}, alter = receipt => receipt } = {}) => {
    const sourceCommit = [first, second][build];
    const plan = {
      repository, sourceCommit, validationRunId: String(100 + build),
      config: { metadataBranch: 'app-releases', feeds: [{ id: 'daily', policy: 'validated-source', default: true }], images },
      images: images.map((recipe, i) => ({ recipe, decision: 'build', inputFingerprint: (i ? ['e', 'f'][build] : 'd').repeat(64) })),
      apps: [{ app, manifest, inputFingerprint: ['1', '2'][build].repeat(64), sourceFingerprint: '3'.repeat(64),
        selected: true, previous: store.json(store.refresh(), `${prefix}/candidate.json`) }]
    };
    for (const [i, image] of plan.images.entries()) {
      const { receipt } = imageReceipt(plan, image.recipe.id, sha256(digestByBuild[build][i]));
      writeFileSync(join(temp, `${image.recipe.id}.json`), JSON.stringify(alter(receipt)));
    }
    await publishApps({ root, plan, artifacts: temp, store, request, prove,
      verify: async () => {}, validate: async () => {}, aliases: async () => {} });
  };
  await publish(0);
  return { store, first, second, publish };
}

test('rebuilding an identical API plus a changed web image retains original API evidence and advances daily', async t => {
  const { store, first, second, publish } = await fixture(t);
  const old = store.refresh(), original = store.read(old, apiPath);
  const proofs = [];
  await publish(1, { prove: async (_ref, receipt) => { proofs.push([receipt.artifactId, receipt.buildSourceCommit]); } });
  const head = store.refresh();
  assert.equal(store.read(head, apiPath), original);
  assert.deepEqual(store.json(head, 'artifacts/images/api/current.json'), JSON.parse(original));
  const candidate = store.json(head, `${prefix}/candidate.json`);
  assert.equal(candidate.sourceCommit, second);
  assert.equal(store.json(head, `${prefix}/feed-state.json`).feeds.daily.releaseId, candidate.releaseId);
  const release = store.json(head, `${prefix}/releases/${candidate.releaseId}/release.json`);
  assert.equal(release.artifacts.find(a => a.service === 'api').buildSourceCommit, first);
  assert.equal(release.artifacts.find(a => a.service === 'web').buildSourceCommit, second);
  assert.notEqual(candidate.releaseId, store.json(old, `${prefix}/candidate.json`).releaseId);
  assert.ok(proofs.some(([id, source]) => id === 'api' && source === first));
  assert.ok(proofs.some(([id, source]) => id === 'api' && source === second));
  const feed = store.read(head, `${prefix}/feeds.json`);
  await publish(1);
  const retryHead = store.refresh();
  assert.equal(store.json(retryHead, `${prefix}/candidate.json`).releaseId, candidate.releaseId);
  assert.equal(store.read(retryHead, `${prefix}/feeds.json`), feed);
  assert.equal(store.read(retryHead, apiPath), original);
});

test('missing original API provenance stops the new publication without changing daily', async t => {
  const { store, first, publish } = await fixture(t);
  const before = store.refresh();
  await assert.rejects(publish(1, { prove: async (_ref, receipt) => {
    if (receipt.artifactId === 'api' && receipt.buildSourceCommit === first) throw new Error('Original attestation not found');
  } }), /Original attestation not found/);
  assert.equal(store.refresh(), before);
});

test('conflicting retained image identity fails even if the build proof is valid', async t => {
  const { store, publish } = await fixture(t);
  const original = store.json(store.refresh(), apiPath);
  // Return a conflicting historical value without overwriting the immutable fixture.
  const read = store.json.bind(store);
  store.json = (head, path) => path === apiPath ? { ...original, artifactId: 'other-api' } : read(head, path);
  const before = store.refresh();
  await assert.rejects(publish(1), /Immutable release collision/);
  assert.equal(store.refresh(), before);
});

test('retained API proof cannot substitute for an unverified new build', async t => {
  const { store, second, publish } = await fixture(t);
  const before = store.refresh();
  await assert.rejects(publish(1, { prove: async (_ref, receipt) => {
    if (receipt.artifactId === 'api' && receipt.buildSourceCommit === second) throw new Error('New attestation not found');
  } }), /New attestation not found/);
  assert.equal(store.refresh(), before);
});
