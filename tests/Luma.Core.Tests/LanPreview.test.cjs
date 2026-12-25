const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const { test } = require("node:test");
const vm = require("node:vm");

function panel() {
  const source = fs.readFileSync(path.join(__dirname, "../../src/Luma.Core/Lan/Web/app.js"), "utf8");
  const fields = {};
  const pending = [], timers = new Set(), revoked = [];
  const lookup = id => fields[id] ??= {
    hidden: true,
    setAttribute(key, value) { this[key] = value; },
    removeAttribute(key) { delete this[key]; }
  };
  let reloads = 0;
  const context = vm.createContext({
    AbortController,
    document: { getElementById: lookup },
    URL: { createObjectURL: () => "blob:sample", revokeObjectURL: url => revoked.push(url) },
    location: { reload() { ++reloads; } },
    fetch: (url, options) => new Promise(done => pending.push({ url, options, done })),
    setTimeout: callback => { timers.add(callback); return callback; },
    clearTimeout: callback => timers.delete(callback)
  });
  vm.runInContext(source.slice(0, source.lastIndexOf("\nboot().catch(")), context);
  return { context, pending, timers, revoked, image: lookup("screenFrame"), reloads: () => reloads };
}

const tick = () => new Promise(done => setImmediate(done));
const ok = { status: 200, ok: true, blob: async () => ({}) };

test("preview requires permission and discards any late response after stopping", async () => {
  const { context, pending, timers, image } = panel();
  context.toggleScreen();
  assert.equal(pending.length, 0);
  vm.runInContext('screenEnabled = true; state.access = "Manage"', context);
  context.toggleScreen();
  assert.equal(pending[0].url, "/api/v1/preview");
  assert.equal(pending[0].options.cache, "no-store");
  context.stopScreen();
  assert(pending[0].options.signal.aborted);
  pending[0].done(ok);
  await tick();
  assert(image.hidden);
  assert.equal(image.src, undefined);
  assert.equal(timers.size, 0);
});

test("revocation hides the last image, releases its URL and refreshes access", async () => {
  const { context, pending, timers, revoked, image, reloads } = panel();
  vm.runInContext('screenEnabled = true; state.access = "Manage"', context);
  context.toggleScreen();
  pending[0].done(ok);
  await tick();
  assert(!image.hidden);
  assert.equal(timers.size, 1);
  const [next] = timers;
  timers.delete(next);
  next();
  pending[1].done({ status: 403 });
  await tick();
  assert(image.hidden);
  assert.deepEqual(revoked, ["blob:sample"]);
  assert.equal(reloads(), 1);
  assert.equal(timers.size, 0);
});
