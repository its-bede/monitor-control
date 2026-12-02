import {
  action,
  type Action,
  type DialDownEvent,
  type DialRotateEvent,
  type TouchTapEvent,
} from "@elgato/streamdeck";
import { app } from "../app-client.js";
import { averageBrightness, MonitorAction, targetLabel, type BaseSettings } from "./monitor-action.js";

type DialSettings = BaseSettings & {
  /** Brightness change per dial tick. */
  step?: number;
  /** What pressing the dial does. */
  pressAction?: "identify" | "preset" | "none";
  /** Brightness used by pressAction "preset". */
  preset?: number;
  /** Flash the frame on the monitor while rotating. */
  frameOnRotate?: boolean;
};

/** Stream Deck + dial: rotate = brightness, press/touch = identify or preset. */
@action({ UUID: "dev.monitorcontrol.ddc.brightness-dial" })
export class BrightnessDial extends MonitorAction<DialSettings> {
  /** Optimistic value per action while the user is rotating. */
  #estimate = new Map<string, { value: number; at: number }>();
  #lastFrame = new Map<string, number>();

  protected override defaults(): Partial<DialSettings> {
    return { monitor: "all", step: 2, pressAction: "identify", preset: 50, frameOnRotate: true };
  }

  override async onDialRotate(ev: DialRotateEvent<DialSettings>): Promise<void> {
    const settings = this.settingsOf(ev.action);
    const monitors = this.targets(settings);
    if (!app.connected || monitors.length === 0) {
      await ev.action.showAlert();
      return;
    }

    const step = Math.max(1, Number(settings.step) || 2);
    const delta = ev.payload.ticks * step;
    const base = this.#estimate.get(ev.action.id)?.value ?? averageBrightness(monitors) ?? 50;
    const value = Math.min(100, Math.max(0, base + delta));
    this.#estimate.set(ev.action.id, { value, at: Date.now() });

    app.post({ type: "adjustBrightness", monitor: settings.monitor || "all", delta });
    await this.render(ev.action, settings);

    if (settings.frameOnRotate !== false) {
      const last = this.#lastFrame.get(ev.action.id) ?? 0;
      if (Date.now() - last > 400) {
        this.#lastFrame.set(ev.action.id, Date.now());
        this.identify(settings, 1200);
      }
    }
  }

  override async onDialDown(ev: DialDownEvent<DialSettings>): Promise<void> {
    const settings = this.settingsOf(ev.action);
    switch (settings.pressAction) {
      case "preset": {
        const value = Math.min(100, Math.max(0, Number(settings.preset) || 50));
        this.#estimate.set(ev.action.id, { value, at: Date.now() });
        await this.render(ev.action, settings);
        await app.send({ type: "setBrightness", monitor: settings.monitor || "all", value })
          .catch(() => ev.action.showAlert());
        break;
      }
      case "none":
        break;
      default:
        this.identify(settings, 1500);
    }
  }

  override onTouchTap(ev: TouchTapEvent<DialSettings>): void {
    this.identify(this.settingsOf(ev.action), 1500);
  }

  protected override async render(action: Action<DialSettings>, settings: DialSettings): Promise<void> {
    if (!action.isDial()) return;
    const monitors = this.targets(settings);

    const estimate = this.#estimate.get(action.id);
    if (estimate && Date.now() - estimate.at > 800) this.#estimate.delete(action.id);
    const value = this.#estimate.get(action.id)?.value ?? averageBrightness(monitors);

    const title = targetLabel(settings, monitors);
    if (!app.connected) {
      await action.setFeedback({ title, value: "App aus", indicator: { value: 0, opacity: 0.3 } });
    } else if (monitors.length === 0 || value === undefined) {
      await action.setFeedback({ title, value: "–", indicator: { value: 0, opacity: 0.3 } });
    } else {
      await action.setFeedback({ title, value: `${value} %`, indicator: { value, opacity: 1 } });
    }

    await action.setTriggerDescription({
      rotate: "Helligkeit",
      push: settings.pressAction === "preset" ? `Auf ${settings.preset ?? 50} %` :
            settings.pressAction === "none" ? undefined : "Monitor zeigen",
      touch: "Monitor zeigen",
    });
  }
}
