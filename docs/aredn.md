# Using CamWall on an AREDN mesh

CamWall was designed for [AREDN](https://www.arednmesh.org/) mesh networks used by amateur-radio emergency
communications groups: cameras spread across sites, linked by 5.8/3.4/2.4 GHz radio links with limited, shared
bandwidth.

## How it fits together

```
 site A (cameras)                      radio links                     EOC / viewers
 ┌──────────────┐                 ┌───────────────┐                ┌───────────────┐
 │ IP cameras   │── node LAN ──── │  AREDN mesh   │ ──── node LAN ─│ browsers      │
 │ CamWall host?│                 │  (10.x)       │                │ CamWall host? │
 └──────────────┘                 └───────────────┘                └───────────────┘
```

CamWall pulls each camera **once** and serves every viewer itself, so adding viewers doesn't add load on the
cameras or on the radio link to them.

## Where to put the CamWall computer

**Best: on the camera side of the radio link** (e.g. a mini PC on the camera site's node LAN). The cameras' full
streams then stay on that site's LAN, and only CamWall's compact AV1/H.265/H.264 video (or small pictures) crosses
the mesh to viewers. That carries roughly 2-3 times more HD cameras over the same link than pulling raw camera
video across it.

If CamWall has to sit elsewhere (e.g. at the EOC with the viewers), keep remote cameras on **Mesh-friendly**
speed or on their **Sub** stream; CamWall then fetches a small picture every few seconds, and the full stream only
while someone has that camera open full screen.

A small always-on computer is ideal: an Intel N100/N150 mini PC (hardware H.264/H.265 encoding) or similar with
Linux, or a Raspberry Pi 5 (no hardware video encoder: fine for snapshots/MJPEG and a few software-encoded
streams). Laptops sleep, move and change networks.

## How many cameras will a link carry?

Planning figures (measured with CamWall where noted; your cameras and links will differ):

| Traffic crossing the mesh | Per stream |
|---|---|
| Camera's own 1080p H.264 stream | 2-4 Mbit/s |
| CamWall's 1080p AV1 video to one full-screen viewer (measured) | about 1.3-1.5 Mbit/s |
| CamWall's AV1 wall tile (640 wide, 10 fps; measured) | about 0.1 Mbit/s |
| Mesh-friendly snapshots (small picture every 3 s) | about 0.1 Mbit/s |

A **20 MHz, 5.8 GHz** link with 2×2 radios typically delivers 30-60 Mbit/s when strong and 10-25 Mbit/s when
marginal (see the node's neighbor list for the estimated rate). Leave about half for other mesh traffic, and
remember that **each extra hop on the same channel roughly halves** what's available. On a strong link that is
roughly 5-8 HD camera streams, or 13-15 full-screen AV1 views, or 100+ wall tiles; on a marginal link 2-3 HD
streams or about 5 full-screen AV1 views.

Viewers on slow links can tick **Save bandwidth** in the wall's header (fewer pictures, smaller video).

## Setting it up

1. **Connect the CamWall computer to a node's LAN port** (or the switch behind it).
2. **Mesh discovery**: Settings > Network > AREDN mesh discovery: on, node address `http://localnode.local.mesh`
   (default). CamWall reads the node's host list every minute and adds each camera it can log into (save the
   cameras' user name and password under Settings > Camera logins first). Older nodes serve the list at
   `/cgi-bin/sysinfo.json`, newer firmware at `/a/sysinfo`; CamWall tries both.
3. **Let mesh users connect**: Settings > Network > Network access: "This computer and other devices", with the
   AREDN mesh range (10.0.0.0/8) allowed (the default for new installs), then Apply.
4. **AREDN mesh setup** (same page) checks the rest and shows what's missing:
   - **Node linked to the mesh**: the node must see other hosts.
   - **LAN mode**: in AREDN's default *direct* mode, devices on the node's LAN get mesh-routable 10.x addresses
     and need no port forwarding. In *NAT* mode, add a port forward on the node for CamWall's TCP port.
   - **DHCP reservation**: reserve the CamWall computer's address on the node so its address and name stay fixed
     and it appears in the mesh host list as `<name>.local.mesh`.
   - **Advertised service**: add one on the node so CamWall appears in every node's service list. The assistant
     lists the values (name, protocol http, port, path). You can also advertise individual cameras: each has a
     direct link `/?cam=<camera-id>` that opens it full screen (shown in Settings > Cameras > Edit).

CamWall never changes the node itself; these steps need the node's admin login.

Port 80 makes mesh links tidier (no `:8088`). It works on Windows, macOS, and on Linux through the service's
`CAP_NET_BIND_SERVICE`, as long as nothing else on the computer uses port 80.

## Encryption and amateur radio rules

In the US, FCC Part 97 (§97.113(a)(4)) prohibits messages encoded to obscure their meaning on amateur
frequencies, and AREDN traffic over RF links is amateur radio traffic. CamWall therefore serves **plain HTTP**.
Video compression (AV1, H.265, H.264, JPEG) is a published, standard encoding and does not obscure meaning.
Login passwords are sent in plain text over the mesh: use CamWall passwords that you don't use anywhere else.
Other countries have similar rules; check yours.

If you also give access over the internet or a VPN (e.g. Tailscale, which encrypts its own traffic), that path
isn't amateur radio, and normal encryption rules don't apply to it.

## Cameras on the mesh

- Cameras need a DHCP reservation on their node too, so their mesh names stay fixed. CamWall follows a camera
  whose address changes, as long as its mesh name stays the same.
- Name patterns: Settings > Network lets you skip hosts (e.g. radios whose names contain "nanostation") and mark
  fixed cameras that report PTZ they don't have.
- A camera removed in Settings stays hidden from discovery until restored (Settings > Network > Hidden mesh hosts).
