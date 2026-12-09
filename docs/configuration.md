# Configuration reference

Most settings are made on the **Settings** page and stored in `data/settings.json`. `config.json` holds startup
defaults and a few advanced options; it is read when CamWall starts.

## Where the files are

| Install | config.json and data/ |
|---|---|
| Windows installer | `C:\ProgramData\CamWall` |
| Windows portable | the CamWall folder |
| Linux | `/var/lib/camwall` |
| macOS | `/Library/Application Support/CamWall` |
| Docker | the `/var/lib/camwall` volume |

Override with `--home <folder>` or the `CAMWALL_HOME` environment variable.

`data/` contains: `settings.json` (accounts, camera logins, network options), `cameras.json` (cameras),
`snap/` (last picture of each camera), `camwall.log`, `secret.key` (encrypts camera passwords) and
`session.key` (signs logins). Back up the whole folder; `secret.key` only works for the account that created it.

## config.json options

| Key | Default | Meaning |
|---|---|---|
| `port` | `8088` | Web port before network options are saved in Settings |
| `meshEnabled` | `true` | AREDN mesh discovery (also in Settings) |
| `nodeUrls` | `["http://localnode.local.mesh"]` | AREDN node(s) to read the host list from |
| `user`, `passwords` | `"admin"`, `[]` | Camera logins to start with (first run only; then Settings > Camera logins) |
| `gridIntervalMs` | `3000` | Wall picture interval for Mesh-friendly cameras |
| `focusIntervalMs` | `1000` | Full-screen picture interval for Mesh-friendly cameras |
| `discoveryIntervalSec` | `60` | How often the mesh host list is read |
| `reprobeSec` | `300` | How long before a host that isn't a camera is checked again |
| `noPtzPattern` | `""` | Regex: hosts whose names match are treated as fixed cameras |
| `excludeHostPattern` | `""` | Regex: mesh hosts whose names match are ignored |
| `extraHosts` | `[]` | Extra hosts to probe like mesh hosts: `[{"name": "Gate", "ip": "192.168.1.20"}]` |
| `video` | `true` | Live video via ffmpeg (false: pictures only) |
| `ffmpeg` | auto | Path to ffmpeg if it isn't found automatically |
| `maxHardwareEncodes` | `8` | Simultaneous encodes per GPU family (NVENC, Quick Sync, AMF...); CamWall spreads encodes over the families |
| `liveCodec` | `"auto"` | Live video codec: `auto` (best available), `av1`, `hevc`, `h264`, or `original` (the camera's stream, not re-encoded). Also in Settings > Network > Video encoding, with a per-camera override in the camera editor |
| `av1ExtraLatencyLimitMs` | `500` | Under `auto`, CamWall doesn't use AV1 if the AV1 encoder adds more than this many ms of delay over H.264 (measured at startup) |
| `meshViewerRanges` | `["10.0.0.0/8"]` | Viewer addresses that get the small mesh tier (640x360, 300-600 kbit/s) unless they are on one of this computer's own networks |
| `introduceAcrossRoutedLinks` | `false` | Introduce [add-ons](addons.md) to each other even when one is reached across a routed link (normally LAN only) |
| `maxSoftwareEncodes` | `2` | Simultaneous software encodes |
| `vaapiDevice` | `/dev/dri/renderD128` | Linux VA-API render device |
| `mdns` | `true` | Announce `camwall.local` on the LAN |
| `mdnsName` | `"camwall"` | Name to announce (`<name>.local`); change it if you run two CamWalls on one LAN |
| `clockAutoSync` | `true` | Keep camera clocks right (also in Settings > Time; see [time](time.md)). Sets a camera only while this computer's time is known good right now |
| `timeServer` | `false` | Answer time requests from cameras on UDP 123 (Settings > Time) |
| `internetTimeCheck` | `false` | Check this computer's clock against internet time (Settings > Time); off so CamWall contacts nothing on the internet unless you choose |

The three time switches above are also in Settings > Time. After the first start, the saved choice in Settings
wins, but an **edit** of one of them in `config.json` is applied at the next start (and logged). If `config.json`
and the saved setting disagree when an older install is upgraded, CamWall uses **off** for that switch and logs it.
| `timeCheckServers` | `["pool.ntp.org", "time.cloudflare.com"]` | Internet time servers for that check |
| `openAccessWithoutAccounts` | `false` | `true` lets any device use CamWall (including Settings) while no account exists. Not recommended. |

## Command line

```
CamWall [--home <folder>] [--open-browser]
CamWall --reset-admin <name>      create or reset an admin account (asks for the password twice)
CamWall --version
```

Exit code 3 means "restart me" (used by Settings > Restart CamWall); service managers restart CamWall then.
