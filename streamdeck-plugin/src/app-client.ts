import { EventEmitter } from "node:events";
import streamDeck from "@elgato/streamdeck";
import WebSocket from "ws";

/** Monitor as reported by the Monitor Control tray app. */
export type Monitor = {
  id: string;
  name: string;
  model: string;
  index: number;
  available: boolean;
  ddcSupported: boolean;
  brightness: number | null;
  maxBrightness: number;
  input: { code: number; name: string } | null;
  inputs: { code: number; name: string }[];
  bounds: { x: number; y: number; width: number; height: number };
};

type Pending = { resolve: () => void; reject: (err: Error) => void; timer: NodeJS.Timeout };

/**
 * Connection to the Monitor Control tray app (ws://127.0.0.1:48620).
 * Reconnects automatically; emits "monitors" whenever the list changes and
 * "connection" when the connection state flips.
 */
class AppClient extends EventEmitter {
  #socket: WebSocket | undefined;
  #url = "ws://127.0.0.1:48620/";
  #monitors: Monitor[] = [];
  #connected = false;
  #nextId = 1;
  #pending = new Map<number, Pending>();
  #retryTimer: NodeJS.Timeout | undefined;

  get connected(): boolean {
    return this.#connected;
  }

  get monitors(): Monitor[] {
    return this.#monitors;
  }

  /** Available monitors matching an id, or all available monitors for "all"/empty. */
  resolve(target: string | undefined): Monitor[] {
    const available = this.#monitors.filter((m) => m.available);
    if (!target || target === "all") return available;
    return available.filter((m) => m.id === target);
  }

  find(id: string | undefined): Monitor | undefined {
    return this.#monitors.find((m) => m.id === id);
  }

  configure(port: number, token?: string): void {
    const url = `ws://127.0.0.1:${port}/${token ? `?token=${encodeURIComponent(token)}` : ""}`;
    if (url === this.#url && this.#socket) return;
    this.#url = url;
    this.#socket?.terminate();
    this.#socket = undefined;
    this.connect();
  }

  connect(): void {
    if (this.#socket) return;
    clearTimeout(this.#retryTimer);

    const socket = new WebSocket(this.#url);
    this.#socket = socket;

    socket.on("open", () => {
      streamDeck.logger.info(`Connected to Monitor Control at ${this.#url}`);
      this.#setConnected(true);
    });

    socket.on("message", (data) => this.#onMessage(data.toString()));

    socket.on("error", (err) => {
      streamDeck.logger.debug(`Monitor Control connection error: ${err.message}`);
    });

    socket.on("close", () => {
      if (this.#socket === socket) this.#socket = undefined;
      for (const [, p] of this.#pending) {
        clearTimeout(p.timer);
        p.reject(new Error("Connection closed"));
      }
      this.#pending.clear();
      this.#setConnected(false);
      this.#retryTimer = setTimeout(() => this.connect(), 2000);
    });
  }

  /** Send a command; resolves on {type:"result"}, rejects on {type:"error"} or timeout. */
  send(command: Record<string, unknown>): Promise<void> {
    const socket = this.#socket;
    if (!socket || socket.readyState !== WebSocket.OPEN) {
      return Promise.reject(new Error("Monitor Control app is not running"));
    }
    const requestId = this.#nextId++;
    return new Promise<void>((resolve, reject) => {
      const timer = setTimeout(() => {
        this.#pending.delete(requestId);
        reject(new Error("Timeout"));
      }, 5000);
      this.#pending.set(requestId, { resolve, reject, timer });
      socket.send(JSON.stringify({ ...command, requestId }));
    });
  }

  /** Fire-and-forget variant for high-frequency commands (dial rotation, identify). */
  post(command: Record<string, unknown>): void {
    if (this.#socket?.readyState === WebSocket.OPEN) this.#socket.send(JSON.stringify(command));
  }

  #onMessage(text: string): void {
    let msg: any;
    try {
      msg = JSON.parse(text);
    } catch {
      return;
    }

    switch (msg.type) {
      case "monitors":
        this.#monitors = msg.monitors as Monitor[];
        this.emit("monitors", this.#monitors);
        break;
      case "result":
      case "error": {
        const pending = this.#pending.get(msg.requestId);
        if (!pending) {
          if (msg.type === "error") streamDeck.logger.warn(`Monitor Control error: ${msg.message}`);
          return;
        }
        this.#pending.delete(msg.requestId);
        clearTimeout(pending.timer);
        if (msg.type === "result") pending.resolve();
        else pending.reject(new Error(msg.message));
        break;
      }
    }
  }

  #setConnected(value: boolean): void {
    if (this.#connected === value) return;
    this.#connected = value;
    if (!value) this.#monitors = [];
    this.emit("connection", value);
    this.emit("monitors", this.#monitors);
  }
}

export const app = new AppClient();
