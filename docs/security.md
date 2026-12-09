# Security

CamWall is meant for private networks (home LAN, AREDN mesh, VPN). Please don't expose it directly to the
internet; use a VPN (e.g. Tailscale or WireGuard) for remote access.

## What protects what

- **Accounts**: until the first admin account exists, only the CamWall computer itself can open CamWall. Admins
  can do everything; viewers can watch (and optionally move PTZ cameras). Passwords are stored as PBKDF2 hashes
  (100,000 rounds). Five wrong passwords lock that address out for two minutes. Logins last 30 days and end when
  the password changes.
- **Who may connect**: Settings > Network limits connections to chosen address ranges (default for new installs:
  private ranges only). The operating system firewall rule uses the same ranges where CamWall manages it
  (Windows Firewall, ufw, firewalld). On Windows the three installers make the same kind of rules: tied to the
  program (`CamWall.exe`, `CamWallNVR.exe`, `CamWallAI.exe`), on **Private and Domain** networks (never Public
  unless an admin ticks it in CamWall's Settings > Network), TCP from private address ranges, and mDNS (UDP 5353)
  from the local subnet only. CamWall's two rules follow its Settings > Network (no rules while it answers this
  computer only).
- **Camera passwords** are encrypted (AES-256-GCM) with a key in `data/secret.key`, which is protected with
  Windows DPAPI for the service account, or readable only by the service account on Linux/macOS. They are never
  sent to browsers.
- **Settings changes** must come as JSON from CamWall's own pages (a cross-site form can't send them), and the
  login cookie is `SameSite=Strict` and `HttpOnly`. Pages can't be framed by other sites.
- **Least privilege**: the service runs as a dedicated unprivileged account. The only privileged part is the
  network helper, which can only change CamWall's own firewall rules, validates every value, and (on Windows) is
  installed where normal users can't modify it. Details: [requirements](requirements.md#permissions-and-system-changes).
- **Camera logins never appear on a command line.** ffmpeg and ffprobe, which any local user can see in the
  process list with their arguments, get a one-use loopback address (`rtsp://127.0.0.1:<port>/<random token>/...`)
  instead of `rtsp://user:password@camera/...`; CamWall, the NVR and CamWall AI connect to the camera themselves
  and answer its Digest or Basic login. A token works for one connection, within a minute.
- **Camera clocks** are set automatically only from a time source that is known good right now: recent internet
  or operating-system time sync, GPS, or an admin's confirmation within 4 hours ([time](time.md#automatic-sync)). The optional time server (UDP 123) answers only the allowed networks, and answers
  "not synchronized" while CamWall's time is unconfirmed, so cameras won't take a wrong time from it. On Windows
  the network helper can turn on Windows Time's server and its one firewall rule, and turns them off again.
  See [time](time.md).
- **Add-ons** ([CamWall NVR and CamWall AI](addons.md)) pair with a one-time 8-character code that never
  crosses the network. The two sides agree on a secret with ECDH and confirm it with the code. Every later call is
  signed with HMAC-SHA256 and carries a timestamp, and CamWall refuses old or replayed calls. Pairing secrets are
  encrypted like camera passwords. Sign-on tokens for the add-ons last 5 minutes and carry the user's add-on
  permissions. The account copy (salted PBKDF2 hashes, not passwords) and introductions go only to add-ons on this
  computer or its LAN. Camera logins and camera relays also stay on the LAN unless an admin allows them for one
  add-on. Relay URLs carry a signed 5-minute token, never a camera login.
- **Logs** record logins, failed logins, settings changes, snapshot downloads (who, which camera, from where) and
  refused connections. Camera passwords are masked in ffmpeg messages.

## Known limitations

- **Plain HTTP.** On AREDN, amateur radio rules forbid encrypting traffic sent over RF links (see the
  [AREDN guide](aredn.md#encryption-and-amateur-radio-rules)), so passwords travel unencrypted on the mesh. Use
  CamWall-only passwords. For encrypted remote access, use a VPN.
- Cameras with self-signed HTTPS certificates are accepted without verification (there is usually no other way).
- CamWall trusts the AREDN node and the cameras on the network it is given.
- Add-on traffic is signed but not encrypted, for the same reason. Camera lists, events and clock readings
  crossing RF can be read by anyone listening. Account hashes and camera logins are kept off routed links (see
  above).
- SNTP (the time server) has no authentication, like most camera time sources. Anyone on an allowed network
  could pretend to be the time server; limit allowed networks to your own.

## Reporting a problem

Please report security issues privately to the repository maintainers (GitHub: Security > Report a
vulnerability) rather than in a public issue.
