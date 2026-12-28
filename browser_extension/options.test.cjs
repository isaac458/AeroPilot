const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");

const source = fs.readFileSync(`${__dirname}/options.js`, "utf8");
const elements = {
  "pair-form": { addEventListener(_name, callback) { this.submit = callback; } },
  "pair-code": { value: "sample_secure_pairing_code_123456" },
  "pair-button": { disabled: false },
  status: { textContent: "" }
};
const requests = [];
const context = {
  document: { getElementById(id) { return elements[id]; } },
  fetch: async (url, options) => {
    requests.push({ url, options });
    return { ok: true };
  }
};
vm.runInNewContext(source, context, { timeout: 1000 });

(async () => {
  await elements["pair-form"].submit({ preventDefault() {} });
  assert.equal(requests.length, 1);
  assert.equal(requests[0].url, "http://127.0.0.1:47615/pair");
  assert.deepEqual(JSON.parse(requests[0].options.body), { code: "sample_secure_pairing_code_123456" });
  assert.equal(elements["pair-code"].value, "");
  assert.match(elements.status.textContent, /Paired/);
  console.log("PASS: extension options sends the one-time pairing code and clears it");
})().catch((error) => {
  console.error(error);
  process.exitCode = 1;
});
