const assert = require("node:assert/strict");
const fs = require("node:fs");
const vm = require("node:vm");

const source = fs.readFileSync(`${__dirname}/content.js`, "utf8");
const secretInput = "synthetic-private-input-value";
const sent = [];

function element({ tagName, value = "", aria = "", placeholder = "", title = "", name = "", id = "", innerText = "", editable = false, type = "", autocomplete = "" }) {
  const attributes = { "aria-label": aria, placeholder, title, name, id, type, autocomplete };
  return {
    tagName,
    value,
    innerText,
    textContent: innerText,
    isContentEditable: editable,
    labels: [],
    disabled: false,
    getAttribute(key) { return attributes[key] || ""; },
    getBoundingClientRect() { return { left: 10, top: 20, right: 180, bottom: 52, width: 170, height: 32 }; }
  };
}

const controls = [
  element({ tagName: "INPUT", value: secretInput, aria: "Account name", type: "text" }),
  element({ tagName: "INPUT", value: "synthetic-password-value", aria: "Password", type: "password" }),
  element({ tagName: "INPUT", value: "synthetic-otp-value", name: "verification_code", autocomplete: "one-time-code", type: "text" }),
  element({ tagName: "INPUT", value: "synthetic-payment-value", name: "cc-number", autocomplete: "cc-number", type: "text" }),
  element({ tagName: "INPUT", value: "synthetic-api-secret", aria: "API key", type: "text" }),
  element({ tagName: "DIV", value: secretInput, aria: "Notes field", innerText: secretInput, editable: true }),
  element({ tagName: "BUTTON", innerText: "Continue" })
];
const document = {
  visibilityState: "visible",
  title: "Synthetic test page",
  activeElement: controls[0],
  documentElement: {},
  querySelectorAll() { return controls; }
};
const window = {
  innerHeight: 800,
  innerWidth: 1200,
  outerHeight: 840,
  outerWidth: 1200,
  screenX: 0,
  screenY: 0,
  addEventListener() {}
};
class MutationObserver { observe() {} }
const chrome = {
  runtime: {
    lastError: null,
    sendMessage(message, callback) { sent.push(message); if (callback) callback(); }
  }
};
const context = {
  document, window, chrome, MutationObserver,
  location: { href: "https://example.test/" },
  setTimeout(callback) { callback(); return 1; },
  clearTimeout() {},
  setInterval() { return 2; }
};

vm.runInNewContext(source, context, { timeout: 1000 });
assert.equal(sent.length, 1, "content script should emit one synthetic snapshot");
const payload = JSON.stringify(sent[0].payload);
assert.equal(payload.includes(secretInput), false, "snapshot must omit typed field and editable text");
assert.equal(payload.includes("synthetic-password-value"), false);
assert.equal(payload.includes("synthetic-otp-value"), false);
assert.equal(payload.includes("synthetic-payment-value"), false);
assert.equal(payload.includes("synthetic-api-secret"), false);
assert.equal(JSON.stringify(Array.from(sent[0].payload.elements, (item) => item.name)),
  JSON.stringify(["Account name", "Notes field", "Continue"]));
console.log("PASS: DOM snapshot omits field values and sensitive credential/payment/OTP controls");
