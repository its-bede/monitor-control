# Monitor Control

Tray-App für Windows, die Helligkeit und Eingangsquelle von Monitoren per **DDC/CI** steuert
(getestet mit 2× GIGABYTE GO27Q24A) und die Steuerung über einen lokalen **WebSocket-Server**
bereitstellt – z. B. für ein Stream Deck Plugin.

## Bauen & Starten

Voraussetzung: .NET 10 SDK.

```powershell
dotnet build src/MonitorControl -c Release
```

```powershell
dotnet publish src/MonitorControl -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o release
```

Danach `release/MonitorControl.exe` starten (benötigt die .NET 10 Desktop- und ASP.NET-Core-Runtime). Es läuft immer nur eine Instanz.

**Zum Weitergeben** baut `build-release.ps1` alles in einem Schritt: eine self-contained EXE
(läuft ohne installiertes .NET), das gepackte Stream Deck Plugin und die Anleitung
[`docs/ANLEITUNG.txt`](docs/ANLEITUNG.txt), gezippt nach `release/MonitorControl-<Version>-win-x64.zip`.

```powershell
.\build-release.ps1
```

- **Linksklick** aufs Tray-Icon: Flyout mit Helligkeitsregler, Eingangswahl und „Anzeigen“ pro Monitor
- **Rechtsklick**: Monitore anzeigen (farbiger Rahmen), neu suchen, Einstellungen, Autostart, Beenden
- **Doppelklick** (oder Start mit `--settings`): Einstellungsfenster

## Einstellungen

Alles ist über das Einstellungsfenster einstellbar (Reiter Monitore, Eingänge, Darstellung, Verbindung,
Allgemein). Änderungen wirken sofort ohne Neustart: Ein neuer Port startet den WebSocket-Server neu,
ein neuer Token trennt verbundene Clients (das Stream Deck Plugin verbindet sich danach selbst neu,
sobald Port/Token dort unter „Verbindung zur App“ übereinstimmen).

Gespeichert wird in `%APPDATA%\MonitorControl\settings.json`. Die Datei kann auch von Hand bearbeitet
werden (dann App neu starten); `allowedOrigins` gibt es nur dort:

| Feld | Bedeutung | Default |
|---|---|---|
| `port` | WebSocket-Port (nur `127.0.0.1`) | `48620` |
| `token` | Optionales Secret, Clients verbinden dann mit `?token=…` | `null` |
| `allowedOrigins` | Erlaubte Browser-Origins (Clients ohne `Origin`-Header sind immer erlaubt) | `[]` |
| `monitorNames` | Eigene Namen, z. B. `{ "GBT2751-UID184579": "Links" }` | `{}` |
| `inputNames` | Anzeigenamen der Eingangscodes (`"0x11": "HDMI 1"`) | DP/HDMI-Defaults |
| `frameColor` / `frameThickness` | Farbe/Stärke des Identifizierungs-Rahmens | `#00A0FF` / `10` |
| `pollIntervalSeconds` | Werte regelmäßig neu lesen (falls per OSD geändert) | `30` |
| `defaultStep` | Schrittweite für Mausrad und `adjustBrightness` ohne `delta` | `5` |

Log: `%APPDATA%\MonitorControl\log.txt`

## WebSocket-Protokoll

Endpoint: `ws://127.0.0.1:48620/` – JSON-Text-Nachrichten. Ein normaler `GET` auf dieselbe URL
liefert die Monitorliste als JSON (praktisch zum Testen).

Jede Client-Nachricht kann eine beliebige `requestId` enthalten; sie wird in der Antwort zurückgegeben.
`monitor` ist eine Monitor-`id` oder `"all"` (Default).

### Client → Server

| `type` | Felder | Wirkung |
|---|---|---|
| `getMonitors` | – | Antwortet mit `monitors` |
| `setBrightness` | `monitor`, `value` (0–100) | Helligkeit setzen |
| `adjustBrightness` | `monitor`, `delta` (z. B. `-5`) | Relativ ändern – ideal für Dials |
| `setInput` | `monitor`, `input` | Eingang wechseln; `input` als Code (`17`, `"0x11"`) oder Name (`"HDMI 1"`) |
| `identify` | `monitor`, `color` (`"#FF3030"`, optional), `durationMs` (Default 1500, `0` = bis `hideIdentify`) | Farbigen Rahmen mit Namen auf dem Monitor zeigen |
| `hideIdentify` | `monitor` (optional, sonst alle) | Rahmen ausblenden |
| `refresh` | – | Monitore neu erkennen |

### Server → Client

- `{"type":"monitors","monitors":[…]}` – direkt nach dem Verbinden, auf `getMonitors` und **bei jeder Änderung** (Broadcast an alle Clients)
- `{"type":"result","requestId":…,"ok":true}` – Befehl angenommen
- `{"type":"error","requestId":…,"message":"…"}`

Monitor-Objekt:

```json
{
  "id": "GBT2751-UID184579",
  "name": "GO27Q24A (1)",
  "model": "GO27Q24A",
  "index": 0,
  "available": true,
  "ddcSupported": true,
  "brightness": 70,
  "maxBrightness": 100,
  "input": { "code": 15, "name": "DisplayPort" },
  "inputs": [
    { "code": 15, "name": "DisplayPort" },
    { "code": 16, "name": "DisplayPort 2 / USB-C" },
    { "code": 17, "name": "HDMI 1" },
    { "code": 18, "name": "HDMI 2" }
  ],
  "bounds": { "x": -2560, "y": 0, "width": 2560, "height": 1440 }
}
```

### Beispiel für ein Stream Deck+ Dial

```jsonc
// Dial gedreht (ticks = ±n)
{ "type": "adjustBrightness", "monitor": "GBT2751-UID184579", "delta": 2 }   // delta = ticks * Schrittweite
// Dial berührt / Aktion ausgewählt → Monitor markieren
{ "type": "identify", "monitor": "GBT2751-UID184579", "color": "#FF8800", "durationMs": 1200 }
// Taste: Eingang wechseln
{ "type": "setInput", "monitor": "GBT2751-UID184581", "input": "HDMI 1" }
```

## Stream Deck Plugin

Liegt in [`streamdeck-plugin/`](streamdeck-plugin/) (TypeScript, `@elgato/streamdeck` v3, Stream Deck ≥ 7.1,
Node.js 24 Runtime von Stream Deck). Es verbindet sich als WebSocket-Client mit der Tray-App und
verbindet sich automatisch neu, wenn die App später startet.

| Aktion | Gerät | Funktion |
|---|---|---|
| **Helligkeit (Dial)** | Stream Deck + | Drehen = Helligkeit (Schritt pro Raste einstellbar), Drücken = Monitor zeigen *oder* fester Wert, Antippen = Monitor zeigen. Touch-Display zeigt Name, Wert und Balken. |
| **Helligkeit (Taste)** | Tasten | Heller / Dunkler / Auf Wert setzen; Titel zeigt die aktuelle Helligkeit |
| **Eingang wechseln** | Tasten | Schaltet einen Monitor auf DP / HDMI 1 / HDMI 2 …; die Taste leuchtet blau, solange der Monitor auf diesem Eingang steht |

Solange die Einstellungen einer Aktion geöffnet sind, wird der gewählte Monitor farbig umrandet (Farbe pro
Aktion einstellbar). Wechselt man den Monitor im Dropdown, springt der Rahmen mit.

```powershell
cd streamdeck-plugin; npm install; npm run build
```

```powershell
npx streamdeck link dev.monitorcontrol.ddc.sdPlugin
```

Während der Entwicklung baut `npm run watch` bei jeder Änderung neu und startet das Plugin neu.
Mit `npm run pack` entsteht eine installierbare `.streamDeckPlugin`-Datei in `release/`.
Plugin-Logs: `streamdeck-plugin/dev.monitorcontrol.ddc.sdPlugin/logs/`.

## Hinweise

- **IDs**: `<Hardware-ID>-<UID>` aus dem Windows-Gerätepfad. Die UID hängt am Anschluss der Grafikkarte –
  die ID bleibt stabil, solange das Kabel im selben Port steckt. Die EDID-Seriennummer der GO27Q24A ist
  nicht eindeutig (`16843009` bei beiden) und daher unbrauchbar.
- **Coalescing**: DDC-Befehle dauern ~50 ms. Schnelle Dial-Events werden zusammengefasst; es wird immer
  nur der zuletzt gewünschte Wert geschrieben.
- **Eingang wechseln**: Schaltet der Monitor auf einen Eingang ohne Signal von diesem PC, meldet Windows
  ihn ggf. ab. Er bleibt dann mit `"available": false` in der Liste, ist aber nicht mehr steuerbar, bis
  er wieder an diesem PC angezeigt wird (oder der andere PC zurückschaltet).
- **OLED/HDR**: In manchen Bildmodi sperrt der Monitor die Helligkeit; der Befehl schlägt dann fehl.
