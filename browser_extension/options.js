(() => {
  const form = document.getElementById("pair-form");
  const codeInput = document.getElementById("pair-code");
  const button = document.getElementById("pair-button");
  const status = document.getElementById("status");

  form.addEventListener("submit", async (event) => {
    event.preventDefault();
    const code = String(codeInput.value || "").trim();
    if (!/^[A-Za-z0-9_-]{20,64}$/.test(code)) {
      status.textContent = "Enter the complete pairing code shown in AeroPilot.";
      return;
    }
    button.disabled = true;
    status.textContent = "Pairing with AeroPilot…";
    try {
      const response = await fetch("http://127.0.0.1:47615/pair", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ code }),
        cache: "no-store"
      });
      if (!response.ok) throw new Error("Pairing was rejected or expired.");
      codeInput.value = "";
      status.textContent = "Paired. You can close this tab and return to AeroPilot.";
    } catch (error) {
      status.textContent = error instanceof Error ? error.message : "Could not reach AeroPilot.";
    } finally {
      button.disabled = false;
    }
  });
})();
