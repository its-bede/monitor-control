import { action, type Action, type KeyDownEvent } from "@elgato/streamdeck";
import { app } from "../app-client.js";
import { MonitorAction, type BaseSettings } from "./monitor-action.js";

type InputSettings = BaseSettings & {
  /** VCP 0x60 code, e.g. 15 = DisplayPort, 17 = HDMI 1. */
  input?: number;
  /** Show the input name as key title. */
  showLabel?: boolean;
};

/**
 * Key: switch a monitor to a configured input. State 1 (highlighted) while the
 * monitor is currently on that input.
 */
@action({ UUID: "dev.monitorcontrol.ddc.input-switch" })
export class InputSwitch extends MonitorAction<InputSettings> {
  protected override defaults(): Partial<InputSettings> {
    return { showLabel: true };
  }

  override async onKeyDown(ev: KeyDownEvent<InputSettings>): Promise<void> {
    const settings = this.settingsOf(ev.action);
    if (!settings.monitor || settings.input === undefined) {
      await ev.action.showAlert();
      return;
    }
    try {
      await app.send({ type: "setInput", monitor: settings.monitor, input: Number(settings.input) });
      await ev.action.showOk();
    } catch {
      await ev.action.showAlert();
    }
  }

  protected override async render(action: Action<InputSettings>, settings: InputSettings): Promise<void> {
    if (!action.isKey()) return;
    const monitors = this.targets(settings);
    const code = Number(settings.input);
    const active = monitors.length > 0 && monitors.every((m) => m.input?.code === code);
    await action.setState(active ? 1 : 0);

    if (settings.showLabel === false) {
      await action.setTitle(undefined);
      return;
    }
    const name = monitors[0]?.inputs.find((i) => i.code === code)?.name ?? (settings.input !== undefined ? `0x${code.toString(16)}` : "?");
    await action.setTitle(app.connected ? name : "App aus");
  }
}
