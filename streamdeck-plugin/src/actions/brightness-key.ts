import { action, type Action, type KeyDownEvent } from "@elgato/streamdeck";
import { app } from "../app-client.js";
import { averageBrightness, MonitorAction, type BaseSettings } from "./monitor-action.js";

type KeySettings = BaseSettings & {
  /** "up"/"down" change by value, "set" sets value absolutely. */
  mode?: "up" | "down" | "set";
  value?: number;
  /** Show the current brightness as key title. */
  showValue?: boolean;
};

/** Key: brightness up/down/set for one monitor or all. */
@action({ UUID: "dev.monitorcontrol.ddc.brightness-key" })
export class BrightnessKey extends MonitorAction<KeySettings> {
  protected override defaults(): Partial<KeySettings> {
    return { monitor: "all", mode: "up", value: 10, showValue: true };
  }

  override async onKeyDown(ev: KeyDownEvent<KeySettings>): Promise<void> {
    const settings = this.settingsOf(ev.action);
    const monitor = settings.monitor || "all";
    const value = Math.max(0, Number(settings.value) || 0);
    try {
      if (settings.mode === "set") {
        await app.send({ type: "setBrightness", monitor, value: Math.min(100, value) });
      } else {
        await app.send({ type: "adjustBrightness", monitor, delta: settings.mode === "down" ? -value : value });
      }
    } catch {
      await ev.action.showAlert();
    }
  }

  protected override async render(action: Action<KeySettings>, settings: KeySettings): Promise<void> {
    if (!action.isKey()) return;
    if (settings.showValue === false) {
      await action.setTitle(undefined);
      return;
    }
    const brightness = averageBrightness(this.targets(settings));
    await action.setTitle(!app.connected ? "App aus" : brightness === undefined ? "–" : `${brightness} %`);
  }
}
