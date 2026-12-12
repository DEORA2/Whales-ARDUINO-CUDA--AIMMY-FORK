# Build server

A tiny Node script (`server.js`, ~160 lines, zero npm deps) that exposes
`arduino-cli compile` over HTTP so the Mouse Bridge uploader page can
generate a sketch, compile it, and flash the resulting `.hex` from the
browser in one click.

## One-time setup

1. **Install `arduino-cli`** — see https://arduino.github.io/arduino-cli/latest/installation/.
   On Windows:

   ```powershell
   winget install ArduinoSA.CLI
   ```

   On macOS: `brew install arduino-cli`. On Linux follow the script on the page above.

2. **Install Node 18 or newer** — any LTS is fine. `node --version` should print ≥ 18.

That's it. The server itself installs the Arduino AVR core and the two
libraries (`USB Host Shield Library 2.0`, `HID-Project`) on first run.

## Start it

```powershell
cd build-server
node server.js
```

```
[build-server] arduino-cli: 1.0.4
[build-server] listening on http://localhost:8787
```

Leave it running while you use the uploader. The page's **Build & Flash**
button talks to `http://localhost:8787/compile`.

To use a different port: `PORT=9000 node server.js`.
To target a different board: `FQBN=arduino:avr:micro node server.js`.

## What it does on every compile

1. Writes the sketch to a temp folder (`%TEMP%/mbbuild-XXXX/`).
2. Runs `arduino-cli compile --fqbn arduino:avr:leonardo <sketch>`.
3. Reads the resulting `mouse_bridge.ino.hex`, returns it as JSON.
4. Deletes the temp folder.

That's all. It never touches your Arduino, never saves the sketch,
never writes outside its temp directory. The actual flashing is done by
the uploader page itself, over Web Serial, using the same 1200-baud
touch + AVR109 sequence that the Arduino IDE uses.

## Endpoints

- `GET /health` → `{ ok, cliVersion, core }`
- `POST /compile` body `{ source, fqbn?, filename? }` →
  `{ hex: "<intel-hex text>", elapsedMs }` on success, `{ error, stderr }` on failure.

## Troubleshooting

- **`arduino-cli is not on PATH`** — restart the terminal after installing,
  or set `ARDUINO_CLI=C:\path\to\arduino-cli.exe`.
- **First compile is slow** — core + library install can take a minute or two.
  Subsequent compiles are a few seconds each.
- **`fatal error: HID-Project.h: No such file or directory`** — the lib
  install step failed silently. Run `arduino-cli lib install "HID-Project"`
  and `arduino-cli lib install "USB Host Shield Library 2.0"` by hand.
- **CORS errors in the browser console** — the server already sends
  `Access-Control-Allow-Origin: *`; if a corporate proxy is stripping it,
  open the uploader in its own tab (not an iframe) and try again.
