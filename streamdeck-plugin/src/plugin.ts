import streamDeck from "@elgato/streamdeck";
import { app } from "./app-client.js";
import { BrightnessDial } from "./actions/brightness-dial.js";
import { BrightnessKey } from "./actions/brightness-key.js";
import { InputSwitch } from "./actions/input-switch.js";
import { sendMonitorsToInspector } from "./actions/monitor-action.js";

type GlobalSettings = { port?: number; token?: string };

streamDeck.logger.setLevel("info");

streamDeck.actions.registerAction(new BrightnessDial());
streamDeck.actions.registerAction(new BrightnessKey());
streamDeck.actions.registerAction(new InputSwitch());

// Keep an open property inspector in sync with the app.
app.on("monitors", () => void sendMonitorsToInspector());

function applyGlobalSettings(settings: GlobalSettings): void {
  const port = Number(settings.port) || 48620;
  app.configure(port, settings.token || undefined);
}

streamDeck.settings.onDidReceiveGlobalSettings<GlobalSettings>((ev) => applyGlobalSettings(ev.settings));

await streamDeck.connect();
applyGlobalSettings(await streamDeck.settings.getGlobalSettings<GlobalSettings>());
