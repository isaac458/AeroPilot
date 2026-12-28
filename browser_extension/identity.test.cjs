const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");

const source = fs.readFileSync(`${__dirname}/background.js`, "utf8");
const extensionId = "a".repeat(32);
let listener;
const requests = [];
let lastFocusedTabs = [{ id: 4, windowId: 2 }];
let querySequence = null;
const chrome = {
  runtime: {
    id: extensionId,
    lastError: null,
    onMessage: { addListener(callback) { listener = callback; } }
  },
  tabs: {
    query(options, callback) {
      assert.deepEqual(JSON.parse(JSON.stringify(options)), { active: true, lastFocusedWindow: true });
      const tabs = querySequence ? querySequence.shift() : lastFocusedTabs;
      callback(tabs);
    }
  }
};
const context = {
  chrome, URL,
  fetch(url, options) {
    requests.push({ url, options });
    if (url.endsWith("/challenge")) {
      return Promise.resolve({ ok: true, json: () => Promise.resolve({ nonce: "n".repeat(48) }) });
    }
    return Promise.resolve({ ok: true });
  }
};
vm.runInNewContext(source, context, { timeout: 1000 });

function dispatch(sender, payload = {}) {
  let response;
  const result = listener({ type: "AEROPILOT_DOM_SNAPSHOT", payload }, sender,
    (value) => { response = value; });
  return { result, get response() { return response; } };
}

(async () => {
  const message = { title: "Synthetic", url: "https://spoofed.example/", elements: [] };
  assert.equal(dispatch({ id: "b".repeat(32), frameId: 0,
    tab: { id: 4, windowId: 2, active: true, url: "https://example.test/" } }, message).result, undefined);
  assert.equal(dispatch({ id: extensionId, frameId: 3,
    tab: { id: 4, windowId: 2, active: true, url: "https://example.test/" } }, message).result, undefined);
  assert.equal(dispatch({ id: extensionId, frameId: 0,
    tab: { id: 4, windowId: 2, active: false, url: "https://example.test/" } }, message).result, undefined);
  assert.equal(requests.length, 0, "untrusted sender, subframe and inactive tab must not post");

  const result = dispatch({ id: extensionId, frameId: 0,
    url: "https://example.test/real-page?synthetic-secret=must-not-send#private-fragment",
    tab: { id: 4, windowId: 2, active: true } }, message);
  assert.equal(result.result, true);
  await new Promise((resolve) => setImmediate(resolve));
  assert.equal(requests.length, 2);
  assert.equal(requests[0].url, "http://127.0.0.1:47615/challenge");
  assert.equal(requests[0].options.method, "POST");
  assert.deepEqual(JSON.parse(requests[0].options.body), { tab_id: 4, frame_id: 0 });
  assert.equal(requests[1].options.headers["X-AeroPilot-Nonce"], "n".repeat(48));
  const posted = JSON.parse(requests[1].options.body);
  assert.equal(posted.url, "https://example.test/real-page");
  assert.deepEqual(JSON.parse(JSON.stringify(posted.source)), {
    extension_id: extensionId, tab_id: 4, window_id: 2, frame_id: 0, active: true
  });
  assert.equal(posted.title, "Synthetic");

  // A tab may be active in its own window without being the active tab in the
  // last-focused Chrome window. Such a sender must never replace the snapshot.
  lastFocusedTabs = [{ id: 5, windowId: 3 }];
  const beforeOtherWindow = requests.length;
  const otherWindow = dispatch({ id: extensionId, frameId: 0, url: "https://example.test/real-page",
    tab: { id: 4, windowId: 2, active: true } }, message);
  await new Promise((resolve) => setImmediate(resolve));
  assert.equal(otherWindow.response.ok, false);
  assert.equal(requests.length, beforeOtherWindow);

  // A tab switch while nonce issuance is in flight must be caught by the
  // second focus check before any DOM payload is posted.
  querySequence = [[{ id: 4, windowId: 2 }], [{ id: 5, windowId: 3 }]];
  const beforeRace = requests.length;
  const switchedDuringChallenge = dispatch({ id: extensionId, frameId: 0,
    url: "https://example.test/real-page",
    tab: { id: 4, windowId: 2, active: true } }, message);
  await new Promise((resolve) => setImmediate(resolve));
  assert.equal(switchedDuringChallenge.response.ok, false);
  assert.equal(requests.length, beforeRace + 1, "only the challenge, never stale DOM, may be requested");
  console.log("PASS: extension sender and active top-frame identity");
})().catch((error) => {
  console.error(error);
  process.exitCode = 1;
});
