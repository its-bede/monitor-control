import streamDeck, {
  SingletonAction,
  type Action,
  type DidReceiveSettingsEvent,
  type PropertyInspectorDidAppearEvent,
  type PropertyInspectorDidDisappearEvent,
  type SendToPluginEvent,
  type WillAppearEvent,
  type WillDisappearEvent,
} from "@elgato/streamdeck";
import type { JsonObject, JsonValue } from "@elgato/utils";
import { app, type Monitor } from "../app-client.js";

/** Settings shared by all actions. */
export type BaseSettings = {
  /** Monitor id, or "all". */
  monitor?: string;
  /** Color of the identify frame, e.g. "#FF8800". Empty = app default. */
  frameColor?: string;
};

/**
 * Base class: keeps a settings cache per action instance, re-renders on monitor
 * updates, and shows a persistent frame on the configured monitor while the
 * property inspector of the action is open.
 */
export abstract class MonitorAction<T extends BaseSettings & JsonObject> extends SingletonAction<T> {
  protected readonly settings = new Map<string, T>();
  #inspected: string | undefined;

  constructor() {
    super();
    app.on("monitors", () => this.renderAll());
  }

  /** Update the key/dial display for one action instance. */
  protected abstract render(action: Action<T>, settings: T): Promise<void> | void;

  /** Defaults applied to new instances (merged into stored settings). */
  protected defaults(): Partial<T> {
    return {};
  }

  protected settingsOf(action: { id: string }): T {
    return this.settings.get(action.id) ?? ({ ...this.defaults() } as T);
  }

  protected targets(settings: T): Monitor[] {
    return app.resolve(settings.monitor);
  }

  protected identify(settings: T, durationMs: number): void {
    app.post({
      type: "identify",
      monitor: settings.monitor || "all",
      durationMs,
      ...(settings.frameColor ? { color: settings.frameColor } : {}),
    });
  }

  protected renderAll(): void {
    for (const action of this.actions) {
      void this.render(action, this.settingsOf(action));
    }
  }

  override async onWillAppear(ev: WillAppearEvent<T>): Promise<void> {
    const merged = { ...this.defaults(), ...ev.payload.settings } as T;
    this.settings.set(ev.action.id, merged);
    await this.render(ev.action, merged);
  }

  override onWillDisappear(ev: WillDisappearEvent<T>): void {
    this.settings.delete(ev.action.id);
  }

  override async onDidReceiveSettings(ev: DidReceiveSettingsEvent<T>): Promise<void> {
    const merged = { ...this.defaults(), ...ev.payload.settings } as T;
    const previous = this.settings.get(ev.action.id);
    this.settings.set(ev.action.id, merged);

    // While the property inspector is open, the frame follows the selected monitor.
    if (this.#inspected === ev.action.id &&
        (previous?.monitor !== merged.monitor || previous?.frameColor !== merged.frameColor)) {
      app.post({ type: "hideIdentify" });
      this.identify(merged, 0);
    }
    await this.render(ev.action, merged);
  }

  override onPropertyInspectorDidAppear(ev: PropertyInspectorDidAppearEvent<T>): void {
    this.#inspected = ev.action.id;
    void sendMonitorsToInspector();
    this.identify(this.settingsOf(ev.action), 0);
  }

  override onPropertyInspectorDidDisappear(ev: PropertyInspectorDidDisappearEvent<T>): void {
    if (this.#inspected === ev.action.id) this.#inspected = undefined;
    app.post({ type: "hideIdentify" });
  }

  override async onSendToPlugin(ev: SendToPluginEvent<JsonValue, T>): Promise<void> {
    const payload = ev.payload as { event?: string; monitor?: string };
    if (payload?.event === "getMonitors") {
      await sendMonitorsToInspector();
    } else if (payload?.event === "refresh") {
      await app.send({ type: "refresh" }).catch(() => undefined);
    }
  }
}

/** Push the current monitor list to whichever property inspector is open. */
export async function sendMonitorsToInspector(): Promise<void> {
  if (!streamDeck.ui.action) return;
  await streamDeck.ui.sendToPropertyInspector({
    event: "monitors",
    connected: app.connected,
    monitors: app.monitors.map((m) => ({
      id: m.id,
      name: m.name,
      available: m.available,
      brightness: m.brightness,
      input: m.input?.code ?? null,
      inputs: m.inputs,
    })),
  });
}

/** Average brightness of the given monitors (or undefined if unknown). */
export function averageBrightness(monitors: Monitor[]): number | undefined {
  const values = monitors.map((m) => m.brightness).filter((b): b is number => b !== null);
  if (values.length === 0) return undefined;
  return Math.round(values.reduce((a, b) => a + b, 0) / values.length);
}

export function targetLabel(settings: BaseSettings, monitors: Monitor[]): string {
  if (!settings.monitor || settings.monitor === "all") return "Alle";
  return app.find(settings.monitor)?.name ?? monitors[0]?.name ?? "?";
}
