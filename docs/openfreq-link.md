# OpenFreq Link Connector (protocol v1)

> This connector can be used universally by any other program that needs to control OpenFreq. 
> Since OpenSpot is the first one to do so, this file is written for OpenSpot - however the connection can be used universally as long as it's over localhost.


OpenSpot's radios talk through [OpenFreq](https://github.com/UOAF/OpenFreq). OpenSpot owns the radio state, the
push-to-talk, the observer's position and which OpenFreq server to be on, as BMS does in OpenFreq's BMS mode.
OpenFreq owns the microphone, playback, RF physics and the connection itself. The two programs run on the same machine and talk over a WebSocket on the loopback interface.
BMS shared memory is not involved: the link itself is platform independent (Windows, Linux, macOS), and
OpenFreq's Link mode runs wherever the client runs, Linux included.

OpenSpot side: crate `os-openfreqconnector` (engine-free) plus the Bevy adapter `app/openspot/src/openfreq.rs`.
OpenFreq side: client mode **OpenFreq Link** (`OpenFreqLinkService`, namespace `OpenFreq.Client.Models.OpenFreqLink`; code and UI say OpenFreq Link and name OpenSpot only as an example).

## Roles and transport

- **OpenSpot is the server.** While Settings → OpenFreq → Enable OpenFreq is on (see below) it listens on `127.0.0.1:<port>` (default
  **10000**) at path `/openfreq/v1`. Only the loopback address is bound.
- **OpenFreq is the client.** In OpenFreq Link mode it connects to `ws://127.0.0.1:<port>/openfreq/v1` and retries every
  2 seconds while it is not connected. Either program can start first.
- **One client at a time.** While a client is connected, every other handshake is refused with HTTP 409; the
  connected client keeps its link. A second OpenFreq therefore keeps retrying until the first one closes. A
  connection that has not sent `hello` within 5 seconds gives its place up to the next one.
- **Browser guard.** Any web page can open a WebSocket to localhost. The server therefore rejects every handshake
  that carries an `Origin` header (HTTP 403); native clients such as .NET's `ClientWebSocket` send none. A wrong path
  gets HTTP 404.
- **Liveness.** A closed socket ends the session; on the loopback interface a crashed process closes its sockets.
  Either side may send WebSocket pings; both answer them.

## Messages

Text frames, one JSON object each, in OpenFreq's signaling style:

```json
{"type": "ptt", "payload": {"slot": "prc117f", "down": true}}
```

`type` is `snake_case`. Receivers ignore unknown `type`s and unknown fields, so fields can be added without a new
protocol version. Removing or changing the meaning of a field needs protocol v2 (new path `/openfreq/v2`).

### Handshake

1. Client → `hello` `{protocol: 1, client: "OpenFreq", version: "1.4.0"}`
2. Server → `welcome` `{protocol: 1, app: "OpenSpot", version: "0.1.0", pid: 4242}`, then the full state at once:
   `session`, `server`, `world`, `radios`, a `ptt` press for each slot keyed right now and, while in the world, `pose`.

The server sends nothing before `hello`. If `protocol` is not 1, the server sends
`error` `{code: "protocol", message}` and closes with code `4001`.

### OpenSpot → OpenFreq

| type | payload | when |
| --- | --- | --- |
| `welcome` | `protocol`, `app`, `version`, `pid` (optional): process ID, for game sound | answer to `hello` |
| `session` | `callsign`: string or null; `theater`: null or `{name, new_terrain_dir, object_dir}` (absolute paths) | after `welcome`, on change |
| `server` | `connect`: bool; `address`: `host:port` or null; `password`: string | after `welcome`, on change |
| `world` | `in_world`: bool | after `welcome`, on change |
| `radios` | `slots`: array of slots (below), always the complete list | after `welcome`, on change |
| `ptt` | `slot`: id; `down`: bool | each press and release, in order; after the state for slots keyed at connect |
| `pose` | `x_ft`, `y_ft`, `z_ft`, `vx_fps`, `vy_fps`, `vz_fps` | ≤ 10 Hz while `in_world` |
| `error` | `code`, `message` | before a close caused by the client |

A **slot** is one radio set:

| field | type | meaning |
| --- | --- | --- |
| `id` | string | stable id, e.g. `prc117f`; the key of `ptt` and `rx` |
| `label` | string | display name, e.g. `AN/PRC-117F` |
| `on` | bool | on the air: switched on, self-test done, tuned. Off → not joined, `frequency_hz` may be 0 |
| `frequency_hz` | integer | receive and transmit frequency |
| `volume` | number 0–1 | receive volume knob position (not a gain) |
| `squelch` | bool | squelch enabled (closes on noise) |
| `power_w` | number | transmit power, watts |
| `preset` | string | OpenFreq station preset name for antenna, sensitivity and ambient noise, e.g. `JTAC` |

**Coordinates.** `pose` uses BMS simulation axes and units: `x` north, `y` east, `z` down, in feet and feet per
second. It is the position of the radio's antenna, not the eye; OpenFreq adds no antenna height on top. The
theater's terrain (from `session.theater`) is what OpenFreq's RF physics samples, so it must be the theater that
OpenSpot shows.

**World.** `in_world` is true while the observer is in the 3D world (gameplay, not menus or the connect screen).
It is OpenFreq's *game mode* (`Is3dMode`): 3D audio with physics. Outside the world OpenFreq is in its lobby mode.

### OpenFreq → OpenSpot

| type | payload | when |
| --- | --- | --- |
| `hello` | `protocol`, `client`, `version` | first message |
| `status` | `server`: `disconnected`, `connecting`, `connected` or `authenticated`; `error`: string or null; `display_name`: string or null | after `welcome`, on change |
| `rx` | `slot`; `signal`: 0–1; `talker`: string or null | on change, ≤ 10 Hz per slot |

`rx.signal` is OpenFreq's received signal strength for the slot's frequency (0 when nothing is received, a few
percent of noise while the squelch is open). `talker` is the display name of the peer being heard, or null. OpenSpot
shows `signal` on the radio's meter.

## Behaviour

- **Frequencies.** OpenFreq frequencies are whole kHz: `round(frequency_hz / 1000)`. The PRC-117F tunes in 5 and
  6.25 kHz steps, so a frequency such as 30.00625 MHz is heard on 30.006 MHz.
- **Join rule.** OpenFreq joins a slot's frequency when the slot is `on`; when it goes off or retunes it leaves the
  old frequency. Each slot is one OpenFreq channel card; the slot, not the frequency, is the identity, so two slots
  on one frequency are fine.
- **PTT.** OpenFreq transmits on a slot while `ptt.down` and the slot is `on`. If the link closes, OpenFreq ends
  every transmission it started for the link, so a lost connection cannot leave the microphone keyed. OpenSpot
  releases its PTT when its window loses focus. OpenFreq's own PTT hotkeys stay available in this mode.
- **Display name.** OpenSpot sends the player's name as `session.callsign`: `[openfreq].callsign` if set, else the
  tactical callsign from the connect screen (battalion callsign + 3, e.g. `STEEL 3`; updated on Join). OpenFreq
  connects under that name and renames itself on the server when it changes. Its own display name is used only
  while `callsign` is null.
- **Game sound.** With `pid`, OpenFreq captures what that process plays and mixes it into radio transmissions as the
  handset would pick it up: 300–3500 Hz, with a noise-cancelling microphone's response and quiet sounds faded out, so
  mostly nearby gunfire, cracks and big explosions remain. It is lowered under the voice. It captures while linked, in
  the world and with a slot `on`; the sound leaves the computer only while transmitting. The receiver applies the
  station preset's sound to voice and game alike. If capture doesn't work, or without `pid`, the voice is sent alone.
  OpenSpot mutes its own radio speech while the PTT is down, or it would be transmitted again. Users can turn game
  sound off or change its level in OpenFreq. Windows uses WASAPI process loopback (documented for build 20348 and
  later). Linux needs `pactl` and `parec` (pulseaudio-utils) with PulseAudio or pipewire-pulse.
- **Volume and squelch** apply to the slot's channel, as the BMS knobs do in BMS mode.
- **Server connection.** OpenSpot decides, as BMS does in BMS mode. OpenFreq connects to `server.address` with
  `server.password` while `server.connect` is true, moves when the address or password changes, and disconnects when
  `connect` turns false or the link closes. OpenFreq has no manual server entry or connect button in this mode.
  OpenSpot sets `connect` while it is on a BMS host and the connect screen's OpenFreq Server field is not empty; the
  address is that field, on port 9987 when it names none. `status` tells OpenSpot the result; a failed attempt is
  not retried until `server` changes.
