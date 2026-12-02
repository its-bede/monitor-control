// Minimal property inspector runtime (no external dependencies).
//
// Binding conventions:
//   <input|select data-setting="name" [data-type="number|bool"]>  → action settings
//   <input data-global="name" [data-type="number"]>               → plugin global settings
//   <select data-monitors [data-allow-all]>                       → filled with monitors from the app
//   <select data-inputs>                                          → filled with inputs of the selected monitor
//   <div data-show-when="setting=value1|value2">                  → visible only for those values

let socket;
let uuid;
let actionUUID;
let settings = {};
let globalSettings = {};
let monitors = [];
let connected = false;

// Called by Stream Deck.
window.connectElgatoStreamDeckSocket = (port, piUUID, registerEvent, info, actionInfo) => {
  uuid = piUUID;
  const action = JSON.parse(actionInfo);
  actionUUID = action.action;
  settings = action.payload.settings || {};

  socket = new WebSocket(`ws://127.0.0.1:${port}`);
  socket.onopen = () => {
    send({ event: registerEvent, uuid });
    send({ event: "getGlobalSettings", context: uuid });
    sendToPlugin({ event: "getMonitors" });
  };
  socket.onmessage = (e) => {
    const msg = JSON.parse(e.data);
    switch (msg.event) {
      case "didReceiveSettings":
        settings = msg.payload.settings || {};
        applyToForm();
        break;
      case "didReceiveGlobalSettings":
        globalSettings = msg.payload.settings || {};
        applyToForm();
        break;
      case "sendToPropertyInspector":
        if (msg.payload?.event === "monitors") {
          monitors = msg.payload.monitors || [];
          connected = !!msg.payload.connected;
          renderMonitors();
        }
        break;
    }
  };
  applyToForm();
  bindForm();
};

function send(obj) {
  if (socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify(obj));
}

function sendToPlugin(payload) {
  send({ event: "sendToPlugin", action: actionUUID, context: uuid, payload });
}

function saveSettings() {
  send({ event: "setSettings", context: uuid, payload: settings });
  updateVisibility();
}

function saveGlobalSettings() {
  send({ event: "setGlobalSettings", context: uuid, payload: globalSettings });
}

function readValue(el) {
  if (el.dataset.type === "bool") return el.checked;
  if (el.dataset.type === "number") return el.value === "" ? undefined : Number(el.value);
  return el.value;
}

function writeValue(el, value, fallback) {
  const v = value ?? fallback;
  if (el.dataset.type === "bool") el.checked = v === true || v === "true";
  else if (v !== undefined) el.value = String(v);
}

function bindForm() {
  for (const el of document.querySelectorAll("[data-setting]")) {
    const event = el.tagName === "SELECT" || el.type === "checkbox" || el.type === "color" ? "change" : "input";
    el.addEventListener(event, () => {
      settings[el.dataset.setting] = readValue(el);
      if (el.hasAttribute("data-monitors")) renderInputs();
      saveSettings();
    });
  }
  for (const el of document.querySelectorAll("[data-global]")) {
    el.addEventListener("change", () => {
      globalSettings[el.dataset.global] = readValue(el);
      saveGlobalSettings();
    });
  }
  document.querySelector("[data-refresh]")?.addEventListener("click", () => sendToPlugin({ event: "refresh" }));
  document.querySelector("[data-reset-color]")?.addEventListener("click", () => {
    delete settings.frameColor;
    saveSettings();
    applyToForm();
  });
}

function applyToForm() {
  for (const el of document.querySelectorAll("[data-setting]")) {
    if (el.hasAttribute("data-monitors") || el.hasAttribute("data-inputs")) continue;
    writeValue(el, settings[el.dataset.setting], el.dataset.default);
  }
  for (const el of document.querySelectorAll("[data-global]")) {
    writeValue(el, globalSettings[el.dataset.global], el.dataset.default);
  }
  renderMonitors();
  updateVisibility();
}

function renderMonitors() {
  const status = document.getElementById("status");
  if (status) {
    status.textContent = connected
      ? `${monitors.filter((m) => m.available).length} Monitor(e) verbunden`
      : "Monitor Control App nicht erreichbar";
    status.className = connected ? "status ok" : "status error";
  }

  // Not connected: open the connection section and explain what to check.
  const connection = document.querySelector("details");
  const hint = document.getElementById("connection-hint");
  if (connection && !connected) connection.open = true;
  if (hint) hint.style.display = connected ? "none" : "";

  for (const select of document.querySelectorAll("[data-monitors]")) {
    const key = select.dataset.setting;
    const allowAll = select.hasAttribute("data-allow-all");
    let current = settings[key] ?? (allowAll ? "all" : undefined);

    select.innerHTML = "";
    if (allowAll) select.add(new Option("Alle Monitore", "all"));
    for (const m of monitors) {
      select.add(new Option(m.available ? m.name : `${m.name} (nicht verfügbar)`, m.id));
    }
    // Keep a configured monitor visible even if the app doesn't know it right now.
    if (current && current !== "all" && !monitors.some((m) => m.id === current)) {
      select.add(new Option(`${current} (offline)`, current));
    }
    // A monitor is mandatory without "all": pick the first one and persist it.
    if (!current && monitors.length > 0) {
      current = monitors[0].id;
      settings[key] = current;
      saveSettings();
    }
    if (current) select.value = current;
  }
  renderInputs();
}

function renderInputs() {
  for (const select of document.querySelectorAll("[data-inputs]")) {
    const key = select.dataset.setting;
    const monitor = monitors.find((m) => m.id === settings.monitor);
    const inputs = monitor?.inputs ?? [];
    let current = settings[key];

    select.innerHTML = "";
    for (const i of inputs) {
      const active = monitor.input === i.code ? " (aktiv)" : "";
      select.add(new Option(`${i.name}${active}`, String(i.code)));
    }
    if (current !== undefined && !inputs.some((i) => i.code === current)) {
      select.add(new Option(`0x${Number(current).toString(16).toUpperCase()}`, String(current)));
    }
    if (current === undefined && inputs.length > 0) {
      current = inputs[0].code;
      settings[key] = current;
      saveSettings();
    }
    if (current !== undefined) select.value = String(current);
  }
}

function updateVisibility() {
  for (const el of document.querySelectorAll("[data-show-when]")) {
    const [key, values] = el.dataset.showWhen.split("=");
    const field = document.querySelector(`[data-setting="${key}"]`);
    const value = String(settings[key] ?? field?.dataset.default ?? "");
    el.style.display = values.split("|").includes(value) ? "" : "none";
  }
}
