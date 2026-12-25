// Run with node --test tests/Luma.Core.Tests/LanHotkeys.test.cjs. No browser or network is used.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const { test } = require("node:test");
const vm = require("node:vm");

function form() {
  const source = fs.readFileSync(path.join(__dirname, "../../src/Luma.Core/Lan/Web/app.js"), "utf8");
  const boot = source.lastIndexOf("\nboot().catch(");
  assert(boot > 0);
  const fields = {};
  const getElementById = id => fields[id] ??= { id, checked: false, value: "" };
  const requests = [];
  const errors = [];
  const initial = { hotkeys: { start: "Ctrl+F1", stop: "Ctrl+F2", enabled: true } };
  let settings = initial;
  const context = vm.createContext({
    initial,
    document: { getElementById },
    async fetch(url, options) {
      assert.equal(url, "/api/v1/settings");
      const body = JSON.parse(options.body);
      requests.push(body);
      if (body.hotkeys?.start === settings.hotkeys.stop || body.hotkeys?.enabled === false)
        return { status: 400, json: async () => ({ ok: false, error: "rejected" }) };
      settings = { ...settings, hotkeys: { ...settings.hotkeys, ...body.hotkeys } };
      return { status: 200, json: async () => ({ ok: true, data: settings }) };
    }
  });
  vm.runInContext(source.slice(0, boot), context);
  vm.runInContext("state.settings = initial", context);
  context.applyTheme = context.applyChromeI18n = () => {};
  context.toast = error => errors.push(error);
  const input = getElementById("sHkStart");
  input.value = initial.hotkeys.start;
  context.bindHotkey(input, "start");
  const press = (key, extra = {}) => input.onkeydown({ key, ctrlKey: true, preventDefault() {}, ...extra });
  return { input, press, context, requests, errors };
}

test("modifiers and repeat events send nothing, and a rejected shortcut cannot block another setting", async () => {
  const { input, press, context, requests, errors } = form();
  await press("Control");
  await press("Alt", { altKey: true });
  await press("Shift", { shiftKey: true });
  await press("F2", { repeat: true });
  assert.equal(requests.length, 0);
  await press("F2");
  assert.deepEqual(requests, [{ hotkeys: { start: "Ctrl+F2" } }]);
  assert.equal(input.value, "Ctrl+F1");
  assert.deepEqual(errors, ["rejected"]);
  await context.saveSettingsFromForm();
  assert.equal(requests.length, 2);
  assert(!("hotkeys" in requests[1]));
});

test("rapid edits roll back to the most recent accepted shortcut, including the enable switch", async () => {
  const { input, press, context, errors } = form();
  await Promise.all([press("F9"), press("F2")]);
  assert.equal(input.value, "Ctrl+F9");
  const toggle = { checked: false };
  await context.saveHotkey(toggle, "enabled", false);
  assert.equal(toggle.checked, true);
  assert.deepEqual(errors, ["rejected", "rejected"]);
});
