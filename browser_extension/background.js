function trustedActiveTab(sender, callback) {
  if (!sender || sender.id !== chrome.runtime.id || sender.frameId !== 0 ||
      !sender.tab || sender.tab.active !== true || !Number.isInteger(sender.tab.id) ||
      !Number.isInteger(sender.tab.windowId)) {
    callback(false);
    return;
  }
  chrome.tabs.query({ active: true, lastFocusedWindow: true }, (tabs) => {
    const tab = Array.isArray(tabs) ? tabs[0] : null;
    callback(Boolean(tab && tab.id === sender.tab.id && tab.windowId === sender.tab.windowId));
  });
}

function cleanPageUrl(value) {
  try {
    const url = new URL(String(value || ""));
    if (url.protocol !== "http:" && url.protocol !== "https:") return "";
    url.search = "";
    url.hash = "";
    return url.toString().slice(0, 300);
  } catch (_error) {
    return "";
  }
}

chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  if (!message || message.type !== "AEROPILOT_DOM_SNAPSHOT") return;
  if (!sender || sender.id !== chrome.runtime.id || sender.frameId !== 0 ||
      !sender.tab || sender.tab.active !== true || !Number.isInteger(sender.tab.id) ||
      !Number.isInteger(sender.tab.windowId)) return;
  const payload = message.payload;
  if (!payload || !Array.isArray(payload.elements)) return;
  trustedActiveTab(sender, (active) => {
    if (!active) {
      sendResponse({ ok: false });
      return;
    }
    const source = {
      extension_id: chrome.runtime.id,
      tab_id: sender.tab.id,
      window_id: sender.tab.windowId,
      frame_id: 0,
      active: true
    };
    const url = cleanPageUrl(sender.url || sender.tab.url || payload.url);
    if (!url) {
      sendResponse({ ok: false });
      return;
    }
    fetch("http://127.0.0.1:47615/challenge", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ tab_id: source.tab_id, frame_id: source.frame_id }),
      cache: "no-store"
    }).then((response) => {
      if (!response.ok) throw new Error("challenge rejected");
      return response.json();
    }).then((challenge) => {
      if (!challenge || typeof challenge.nonce !== "string") throw new Error("challenge missing");
      return new Promise((resolve) => trustedActiveTab(sender, (stillActive) => resolve(stillActive)))
        .then((stillActive) => {
          if (!stillActive) return { ok: false };
          return fetch("http://127.0.0.1:47615/dom", {
            method: "POST",
            headers: { "Content-Type": "application/json", "X-AeroPilot-Nonce": challenge.nonce },
            body: JSON.stringify({
              url,
              title: String(payload.title || "").slice(0, 160),
              source,
              elements: payload.elements
            }),
            cache: "no-store"
          }).then((response) => ({ ok: response.ok }));
        });
    }).then(sendResponse).catch(() => sendResponse({ ok: false }));
  });
  return true;
});
