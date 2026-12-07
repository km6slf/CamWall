# Troubleshooting

Start with the log: Settings shows most problems, and `data/camwall.log` (see [configuration](configuration.md)
for its location) has the details.

**"CamWall isn't set up yet" on another device.** No admin account exists. Create one on the CamWall computer
(http://localhost:8088/settings#users) or with `camwall --reset-admin <name>`.

**"CamWall isn't available from your network."** The device's address isn't in Settings > Network > Network
access > allowed networks. Add its network there (from the CamWall computer if needed).

**Other devices can't connect at all** (browser times out).
- Windows: is the network marked Private (Settings > Network & internet)? Does Settings > Network show the
  firewall rule? Press "Apply to Windows".
- Linux: `sudo /usr/lib/camwall/network-helper status`; `sudo ufw status`.
- Check that CamWall listens on all addresses (Settings > Network, "answering at <all addresses>").

**No cameras found on the mesh.** Settings > Network > AREDN mesh setup: is the node reachable and linked? Are
the cameras' logins under Settings > Camera logins? The log lists each host CamWall tried and why it wasn't used
("rejected all saved camera logins", "not a usable camera"...).

**A camera shows OFFLINE.** The tile shows the error. "connection failed" / "timed out": the camera or the mesh
path to it is down. "HTTP 401": the camera's password changed; update it under Camera logins or the camera's Edit.

**Low frame rate.** Mesh-friendly cameras deliberately show a picture every few seconds. Set the camera's speed
to Fast or Live (Settings > Cameras > Edit). For Live, "Re-check streams" finds its MJPEG/RTSP streams.

**Live camera shows pictures, not video.** The header's Video menu shows what this browser can decode. Settings >
Network > Video encoding shows whether ffmpeg and an encoder were found. The camera needs an RTSP or MJPEG stream
(Re-check streams).

**Snapshots have no name/time stamp.** ffmpeg isn't installed or wasn't found (Settings > Network > Video
encoding).

**`camwall.local` doesn't resolve.** mDNS works only on the same LAN segment (not across routers or the mesh), and
some networks block multicast. Use the IP address, or the mesh name on AREDN.

**Forgot the admin password.** `camwall --reset-admin <name>` on the CamWall computer (see the install guide for
your system), then restart CamWall.

**Camera clocks aren't being set.** Settings > Time must show a confirmed time (internet time, the operating
system's sync, or an admin's confirmation): with no internet, click "Yes, it's correct" or "Use this device's
time". Also check that "Keep camera clocks right" is on and the camera's own "Keep this camera's clock right" box
is ticked. Hover over a camera's Clock value for the last reading and any error.

**Clock says "can't read".** The camera answered neither ONVIF `GetSystemDateAndTime` nor the Hikvision/Dahua time
APIs. Turn on ONVIF in the camera's settings, or enter what its overlay shows (Edit > Camera clock). See
[time](time.md).

**Time server: "Windows Time holds UDP 123".** On Windows, Windows Time provides the time server. The installed
version's network helper turns it on when you save Settings > Time; the portable copy can't (it needs
administrator rights).
