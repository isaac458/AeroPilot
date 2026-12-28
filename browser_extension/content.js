(() => {
  const PRIORITY_SELECTOR = [
    ".ytp-skip-ad-button",
    ".ytp-ad-skip-button-modern",
    "#movie_player button",
    "#subscribe-button button",
    "input:not([type='hidden'])",
    "textarea",
    "[contenteditable='true']",
    "[role='slider']",
    "button",
    "[role='button']"
  ].join(",");

  const SELECTOR = [
    PRIORITY_SELECTOR,
    "a[href]",
    "select",
    "[role='link']",
    "[role='tab']",
    "[role='menuitem']"
  ].join(",");
  const SENSITIVE = /(?:password|passcode|one[ -]?time|verification|\botp\b|auth(?:entication)?|api[ -]?key|access[ -]?token|secret|credit|debit|card[ -]?(?:number|no)|\bcvv\b|\bcvc\b|iban|bank[ -]?(?:account|routing)|security[ -]?code|e[ -]?mail)/i;
  let timer = null;

  function roleFor(el) {
    const tag = (el.tagName || "").toLowerCase();
    const role = (el.getAttribute("role") || "").toLowerCase();
    if (tag === "input" || tag === "textarea" || el.isContentEditable) return "Edit";
    if (tag === "select") return "ComboBox";
    if (role === "slider") return "Slider";
    if (tag === "a" || role === "link") return "Hyperlink";
    if (role === "tab") return "TabItem";
    if (role === "menuitem") return "MenuItem";
    return "Button";
  }

  function isSensitive(el, label) {
    const tag = (el.tagName || "").toLowerCase();
    const type = String(el.getAttribute("type") || "").toLowerCase();
    const details = [label, type, el.getAttribute("name"), el.getAttribute("id"),
      el.getAttribute("autocomplete")].join(" ");
    return Boolean(type === "password" || type === "file" || SENSITIVE.test(details));
  }

  function labelFor(el) {
    const tag = (el.tagName || "").toLowerCase();
    const explicit = el.getAttribute("aria-label") || el.getAttribute("placeholder") ||
      el.getAttribute("title") || (Array.from(el.labels || []).map((item) => item.innerText || "").join(" "));
    // Never use INPUT/TEXTAREA value as a label: it is user-entered content.
    const visibleControlText = el.isContentEditable || tag === "input" || tag === "textarea" || tag === "select" ? "" :
      (el.innerText || el.textContent || "");
    return String(explicit || visibleControlText || "").replace(/\s+/g, " ").trim().slice(0, 96);
  }

  function collectSnapshot() {
    if (document.visibilityState !== "visible") return;
    const chromeHeight = Math.max(0, (window.outerHeight || window.innerHeight) - window.innerHeight);
    const chromeLeft = Math.max(0, Math.round(((window.outerWidth || window.innerWidth) - window.innerWidth) / 2));
    const offsetX = (window.screenX || 0) + chromeLeft;
    const offsetY = (window.screenY || 0) + chromeHeight;
    const seenNodes = new Set();
    const ordered = [];
    for (const groupSelector of [PRIORITY_SELECTOR, SELECTOR]) {
      for (const el of document.querySelectorAll(groupSelector)) {
        if (!seenNodes.has(el)) {
          seenNodes.add(el);
          ordered.push(el);
        }
      }
    }
    const elements = [];
    for (const el of ordered) {
      const rect = el.getBoundingClientRect();
      if (rect.width < 6 || rect.height < 6) continue;
      if (rect.bottom < 0 || rect.top > window.innerHeight || rect.right < 0 || rect.left > window.innerWidth) continue;
      const name = labelFor(el);
      if (!name || isSensitive(el, name)) continue;
      const left = Math.round(offsetX + rect.left);
      const top = Math.round(offsetY + rect.top);
      const right = Math.round(offsetX + rect.right);
      const bottom = Math.round(offsetY + rect.bottom);
      elements.push({
        name,
        type: roleFor(el),
        x: Math.round((left + right) / 2),
        y: Math.round((top + bottom) / 2),
        rect: [left, top, right, bottom],
        focused: document.activeElement === el,
        enabled: !el.disabled
      });
      if (elements.length >= 115) break;
    }
    chrome.runtime.sendMessage({
      type: "AEROPILOT_DOM_SNAPSHOT",
      payload: { url: location.href, title: document.title, elements }
    }, () => void chrome.runtime.lastError);
  }

  function schedule() {
    clearTimeout(timer);
    timer = setTimeout(collectSnapshot, 220);
  }

  const observer = new MutationObserver(schedule);
  observer.observe(document.documentElement, { childList: true, subtree: true, attributes: true });
  window.addEventListener("scroll", schedule, { passive: true });
  window.addEventListener("resize", schedule, { passive: true });
  window.addEventListener("focus", schedule, { passive: true });
  setInterval(collectSnapshot, 900);
  schedule();
})();
