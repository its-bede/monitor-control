# AGENTS.md

Hinweise für KI-Agenten, die an diesem Projekt arbeiten. Vollständige nutzerorientierte Doku:
[`README.md`](README.md) und [`docs/ANLEITUNG.txt`](docs/ANLEITUNG.txt).

## Projektüberblick

**Monitor Control** – Windows-Tray-App (C#, WinForms, .NET 10) zur Steuerung von Monitor-Helligkeit
und Eingang via DDC/CI, plus lokaler WebSocket-Server und Stream-Deck-Plugin.

- `src/MonitorControl/` – Tray-App (WinForms, .NET 10, `net10.0-windows`, Win-x64)
- `streamdeck-plugin/` – Stream-Deck-Plugin (TypeScript, `@elgato/streamdeck` v3, Node.js 24)
- `build-release.ps1` – baut self-contained EXE + Plugin + Anleitung als ZIP nach `release/`
- `docs/` – weiterleitungsartige Anwenderdokumentation (deutsch)

## Bauen & Prüfen

```powershell
dotnet build src/MonitorControl -c Debug      # schneller Build/Kompiliercheck
dotnet publish src/MonitorControl -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o release
```

Plugin: `cd streamdeck-plugin; npm install; npm run build` (Entwicklung: `npm run watch`, Paket: `npm run pack`).

## Konventionen im Code

- **UI-Sprache ist Deutsch** (Button-Texte, Meldungen, Doku). Neue Strings auf Deutsch halten.
- **Einstellungen**: `AppSettings` ist ein reines Datenmodell; `SettingsStore` speichert/lädt
  `%APPDATA%\MonitorControl\settings.json`. Änderungen werden über den `SettingsApplier`-Delegate
  validiert und live angewendet (`TrayContext.ApplySettingsAsync`), nie direkt in der UI schreiben.
- **Einstellungsfenster ist modeless** (`TrayContext.ShowSettings` nutzt `.Show()`): Buttons dürfen
  nicht nur `DialogResult` setzen – Fenster dann explizit per `Close()` schließen.
- Ein Fenster wird pro Instance angelegt und über `FormClosed` verworfen; Events
  (`_manager.Changed`, `_server.ClientsChanged`) immer im `FormClosed`-Handler wieder abmelden.
- DDC/CI-Zugriffe sind langsam (~50 ms) und werden gecoelesct (`MonitorManager`); Helligkeits-Events
  nicht seriell einzeln durchreichen.
- Logging über `Log` (`%APPDATA%\MonitorControl\log.txt`), nicht `Console`/`Debug`.
- WebSocket-Protokoll (`ControlServer.cs`) ist von `README.md` und dem Plugin abhängig:
  Nachrichtenformate/`type`-Namen nicht ohne Abstimmung mit `streamdeck-plugin/` ändern.

## Hinweise

- Zielgerät sind 2× GIGABYTE GO27Q24A; Monitor-IDs sind `<Hardware-ID>-<UID>` (steht am Grafikkarten-Port).
- App erlaubt nur eine Instanz; Server lauscht ausschließlich auf `127.0.0.1`.
- Vor dem Freigeben immer `dotnet build` (App) bzw. `npm run build` (Plugin) laufen lassen.