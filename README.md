<p align="center">
  <img src="docs/logo.svg" width="108" height="108" alt="Home RMS Logo" />
</p>

<h1 align="center">Home RMS — Consent-Based LAN Remote Management System (.NET 11)</h1>

<p align="center">
  A modern, self-hosted <b>Remote Management System (RMS)</b> built in <b>.NET 11 / C#</b> for administering computers on your home LAN with <b>Mutual TLS (Zero-Prompt PKI)</b> authentication, <b>explicit on-device user consent</b>, and <b>full audit logging</b>.
</p>

![Architecture](docs/architecture.svg)

---

## Visual Tour & Screenshots

All screenshots show the 3.0 "Aurora Glass" design with demo data. More (light theme, every page, Hebrew) are in
[`docs/screenshots/aurora`](docs/screenshots/aurora).

### 1. Controller — Home: connect to a computer
Type a saved name, computer name, IP or Controller ID and press **Connect** (Enter = full control,
Shift+Enter = view only); recent sessions and the address book sit underneath.

<img src="docs/screenshots/aurora/en/controller-home.png" width="900" alt="Controller — Home">

### 2. Remote session with the floating toolbar
Live remote desktop with input control, curtain (privacy) mode, monitor selection, quality presets, keys,
clipboard / file transfer, shell and full screen (F11).

<img src="docs/screenshots/aurora/en/controller-session.png" width="900" alt="Controller — remote session toolbar">

### 3. Manage — fleet overview
Every endpoint with status, OS, telemetry and bulk actions (inventory, services, scripts, deploy, updates).

<img src="docs/screenshots/aurora/en/controller-fleet.png" width="900" alt="Controller — Manage / fleet">

### 4. Agent — "This device" window, connection prompts and the red banner
The agent runs in the signed-in user's session with a tray icon. Nothing is shown or controlled until the person at
the computer clicks **Allow**; the first connection of a new Controller is a pairing request; during a session a red
banner with **Stop** stays on top of the screen.

<p>
  <img src="docs/screenshots/aurora/agent-main-en.png" width="420" alt="Agent — This device window">
  <img src="docs/screenshots/aurora/agent-consent-en.png" width="330" alt="Agent — connection request (Allow / Deny)">
</p>
<p>
  <img src="docs/screenshots/aurora/agent-pairing-en.png" width="330" alt="Agent — pairing request from a new Controller">
  <img src="docs/screenshots/aurora/agent-banner-en.png" width="420" alt="Agent — red session banner with Stop">
</p>

### 5. Web console (Central Hub, any browser) — desktop and phone
The Controller serves a web console on port `7480` (sign-in with access key + 2FA): fleet, telemetry, shell,
files, services, deploy and a view-only remote screen.

<p>
  <img src="docs/screenshots/aurora/web/desktop-home-en.png" width="640" alt="Web console — home (desktop)">
  <img src="docs/screenshots/aurora/web/phone-home-en.png" width="200" alt="Web console — home (phone)">
</p>

### 6. macOS / Linux Controller (Avalonia)

<img src="docs/screenshots/aurora/mac-home-en.png" width="760" alt="macOS / Linux Controller — Home">

### 7. Hebrew (right to left)
Every app follows the Windows / device language (English or Hebrew) and can be switched in-app.

<img src="docs/screenshots/aurora/he/controller-home.png" width="900" alt="Controller — Home in Hebrew (RTL)">

### 8. Smart TVs (LG, Android TV / Google TV, Samsung, Roku, Sony, Vizio)
TVs are a device kind of their own: tiles on Home, an **Add TV** drawer (network scan, IP address, brand or auto-detect)
and a TV session tab with a glass remote. An LG webOS TV also shows its picture, and the mouse can drive its pointer.
Screenshots use sample TVs and a generated TV picture.

<img src="docs/screenshots/aurora/tv/tv-home-en.png" width="900" alt="Home with Smart TV tiles">

<img src="docs/screenshots/aurora/tv/tv-lg-session-en.png" width="900" alt="LG webOS session: live picture, apps, inputs, typing and the glass remote">

<img src="docs/screenshots/aurora/tv/tv-android-remote-en.png" width="440" alt="Android TV / Google TV: remote only"> <img src="docs/screenshots/aurora/tv/tv-add-en.png" width="440" alt="Add TV drawer with scan results">

### 9. Smart home & network devices (routers, NAS, cameras, printers, Home Assistant)
Devices with a web admin page get tiles on Home, an **Add device** drawer (read-only network scan, or a typed address)
and a device tab with the device's own page in a built-in browser. Self-signed certificates stop at a
trust-on-first-use card; Home Assistant also gets a native dashboard. Screenshots use sample devices and a local
sample page (no real device).

<img src="docs/screenshots/aurora/devices/devices-home-en.png" width="900" alt="Home with Smart home &amp; devices tiles">

<img src="docs/screenshots/aurora/devices/devices-session-en.png" width="900" alt="Device tab: a router's web admin page in the built-in browser">

<img src="docs/screenshots/aurora/devices/devices-add-en.png" width="440" alt="Add device drawer with scan results"> <img src="docs/screenshots/aurora/devices/devices-certificate-en.png" width="440" alt="Self-signed certificate: trust on first use">

<img src="docs/screenshots/aurora/devices/devices-ha-dashboard-en.png" width="900" alt="Home Assistant: native dashboard">

### 10. Printers & quick commands
A printer's tab shows its state in plain words, ink / toner gauges in their real colours, paper trays, the page count
and the print queue, and prints PDFs, pictures, text and a colour test page over IPP. Every device gets a **Quick
actions** menu (status, restart, pause Pi-hole, toggle a Shelly / Tasmota / ESPHome relay, ping, your own HTTP or SSH
commands) with the answer in a result panel. Screenshots use sample printers and devices (no real device).

<img src="docs/screenshots/aurora/printers/printers-inkjet-en.png" width="900" alt="Printer tab: colour inkjet with ink gauges, paper and the print queue">

<img src="docs/screenshots/aurora/printers/printers-laser-en.png" width="440" alt="Mono laser read over SNMP: toner low, out of paper"> <img src="docs/screenshots/aurora/printers/printers-print-dialog-en.png" width="440" alt="Print a file: copies, colour, two-sided">

<img src="docs/screenshots/aurora/printers/printers-quick-menu-en.png" width="440" alt="Quick actions menu of a Pi-hole"> <img src="docs/screenshots/aurora/printers/printers-result-en.png" width="440" alt="Quick action result panel">

<img src="docs/screenshots/aurora/printers/printers-editor-http-en.png" width="900" alt="Custom quick command editor: HTTP request with a secret header">

---

## Supported platforms

Home RMS targets **.NET 11** (`net11.0`, `net11.0-windows`, `net11.0-windows10.0.19041.0`, `net11.0-android`) and
ships self-contained builds, so no .NET runtime has to be installed. OS versions below are the intersection of the
[.NET 11 supported-OS list](https://github.com/dotnet/core/blob/main/release-notes/11.0/supported-os.md) and what the
code requires. **Tested** = exercised end to end for this release; everything else **builds, untested**.

| Component | OS | Versions | Architectures | Notes |
|---|---|---|---|---|
| **Controller** (WPF, `HomeRmsController-Setup-<ver>.exe`) | Windows | Windows 11 24H2 or later; Windows 10 21H2 LTSC / IoT; Windows Server 2022 / 2025 (the app targets Windows 10 build 19041+) | x64 | **Tested** on Windows 11 x64. Runs as administrator. On Windows 11 Arm64 the x64 build runs under emulation (builds, untested). |
| **Agent** (WinForms, `HomeRmsAgent-Setup-<ver>.exe`) | Windows | Windows 11 24H2 or later; Windows 10 LTSC / IoT 1607, 1809, 21H2; Windows Server 2016 – 2025 | x64 | **Tested** on Windows 11 x64. Full feature set: view / control, curtain (privacy) mode, Windows Update, services, registry, deploy. Runs as administrator. |
| **Agent** (Linux, systemd service) | Linux with **systemd** and glibc ≥ 2.27 (arm32: ≥ 2.35) — e.g. Ubuntu 22.04 / 24.04 / 26.04, Debian 13, Fedora 44 / 45, RHEL 8 – 10, openSUSE Leap 16, SLES 15.7 / 16 | see .NET 11 list | x64, arm64, arm32 (`linux-arm`); musl builds (`linux-musl-x64`, `linux-musl-arm64`) exist but the installer does not use them and needs systemd | Builds, untested. `install-linux-agent.sh` installs helper tools with **apt, dnf, pacman or zypper** and opens **ufw / firewalld**. Screen view + control need an **X11** session (`ffmpeg` x11grab or `scrot` / `import`, `xdotool` for input, `xrandr` for resolution matching). **Wayland: view only** (snapshots via `grim`, wlroots compositors), no remote input or resolution change. Prompts via `zenity` / `kdialog`, notices via `notify-send`; headless servers pair with 2FA. No curtain mode. |
| **Controller** (Avalonia) | macOS | macOS 15 or later | arm64 (Apple Silicon), x64 (Intel) | Builds, untested. `.app` bundle via `tools/Package-MacController.ps1` / `install-mac.sh`. |
| **Controller** (Avalonia) | Linux | same distributions as the Linux agent, desktop with X11 (or XWayland) | x64, arm64 | Builds, untested. |
| **Android app** (WebView shell for the web console) | Android | Android 7.0 (API 24) or later; targets API 37 (.NET 11 supports Android 14 – 17) | arm64, arm32, x64 | Builds, untested on devices. Same features as the web console. |
| **Smart TVs** (controlled from the Windows Controller) | LG webOS, Android TV / Google TV, Samsung Tizen, Roku, Sony BRAVIA, Vizio SmartCast | see [Smart TVs](#smart-tvs) | — | **Not yet tested on a real TV from this app.** Drivers are checked against local fake TVs (webOS, Android TV, Roku) and message-format tests. Same LAN as the Controller. |
| **Network devices with a web admin page** (Windows Controller) | Routers / gateways, access points and mesh, NAS, cameras / NVRs, printers, smart-home hubs, Pi-hole / AdGuard, Proxmox, UPS, anything with a web page | see [Smart home & network devices](#smart-home--network-devices) | — | **Discovery and classification tested read-only on a real home LAN** (router, Home Assistant, Pi-hole, a TP-Link access point). The built-in browser, certificate pinning and the Home Assistant dashboard are checked against local fakes and sample data only: not yet used to sign in to or control a real device. Needs the Microsoft Edge WebView2 runtime (included in Windows 11); without it the device opens in the default browser. |
| **Network printers** (Windows Controller) | Any printer that speaks **IPP / IPPS** (IPP Everywhere, AirPrint, Mopria: most printers since ~2013); older ones with **SNMP** v1 / v2c (status only) | see [Printers & quick commands](#printers--quick-commands) | — | **Not yet tested against a real printer** (none was found on the test LAN). The IPP and SNMP codecs, Get-Printer-Attributes / Print-Job / Get-Jobs / Cancel-Job and the Printer-MIB walk are checked against a local fake printer and a fake SNMP agent. Printing PDFs to non-PDF printers and pictures uses the Windows PDF renderer (Windows 10 / 11). |
| **Quick commands** (Windows Controller) | Home Assistant, Pi-hole v5 / v6, Proxmox VE, Shelly Gen 1 / Gen 2+, Tasmota, ESPHome (web_server), any device with an HTTP API or SSH | see [Printers & quick commands](#printers--quick-commands) | — | Request building and answers checked against local fakes. **No quick action has been sent to a real device yet** (not even a read-only status). |
| **Web console** (served by the Windows Controller on port 7480) | Any OS | Current Chrome / Edge / Firefox / Safari, desktop and mobile | — | Builds, untested across browsers. Fleet, telemetry, shell, files, services, deploy; **remote screen is view only** (snapshots, no input). |

---

## Smart TVs

The Windows Controller is also a remote for Smart TVs on the same network. Choose **Home › Smart TVs › Add TV**, scan
the network (SSDP and mDNS, read-only) or type the TV's IP address, pick the brand or let Home RMS detect it, then
**Add & connect**. Double-click a TV tile to open its remote in a session tab.

| Brand | Protocol and ports | Pairing | What works |
|---|---|---|---|
| **LG webOS** | SSAP over WebSocket, `wss 3001` (falls back to `ws 3000`) | Accept the prompt on the TV, or type the PIN it shows ("Pair with a PIN") | Full remote, apps with icons, inputs, typing and delete, volume and mute, screen off / on, power off, **live picture** (screenshots in a loop) and **pointer mode** (the mouse drives the TV's pointer; Esc releases it) |
| **Android TV / Google TV** | Android TV Remote v2: TLS with a client certificate, `6467` (pairing) and `6466` (remote) | Type the 6-character code the TV shows | Full remote, common apps (the protocol cannot list installed apps), HDMI inputs, typing and delete, power |
| **Samsung Tizen** (2016+) | `ms.remote.control` over WebSocket, `wss 8002` (falls back to `ws 8001`) | Choose **Allow** on the TV | Remote keys, installed apps, typing, power |
| **Roku** (players and Roku TVs) | External Control Protocol (ECP), HTTP `8060` | None. Turn on *Settings › System › Advanced system settings › Control by mobile apps* | Remote keys, apps with icons, typing and delete; inputs and power on Roku TVs |
| **Sony BRAVIA** | JSON-RPC and IRCC over HTTP `80`, header `X-Auth-PSK` | A pre-shared key set on the TV (*Network › Home network › IP control*) | Remote keys, apps, inputs, typing, volume and mute, screen off, power |
| **Vizio SmartCast** | HTTPS `7345` (older models `9000`) | Type the PIN the TV shows | Remote keys, inputs, volume, power |

- Keyboard shortcuts in a TV session: arrows, Enter (OK), Backspace or Esc (Back), + and − (volume), M (mute), H (Home),
  Page Up / Page Down (channel), digits. In Hebrew the D-pad and arrow keys keep their physical directions.
- Controls a TV does not support are hidden. Wake-on-LAN works once the TV has reported its MAC address (or you typed it).
- TV keys, tokens, certificates and pre-shared keys are stored in `%AppData%\HomeRMS\tvs.json`, **encrypted with DPAPI**
  for your Windows account (never as plain text).
- **Testing status:** nothing has been tested on a real TV from this app yet. The drivers are ports of a working
  reference remote and pass checks against local fake TVs (LG webOS WebSocket, Android TV TLS pairing and remote, Roku
  HTTP) plus message-format tests for Samsung, Sony and Vizio (`dotnet run --project tests/HomeRms.ControllerChecks -c Release -- --tv`).
  Smart TVs are not available in the Avalonia (macOS / Linux) Controller yet.

---

## Smart home & network devices

Routers, access points, NAS boxes, cameras, printers and smart-home hubs all have a web admin page. The Windows
Controller keeps them next to your computers: **Home › Smart home & devices › Add device**.

- **Find them.** *Scan network* looks at every IPv4 subnet of your adapters (the default gateway first, marked
  *Gateway*; virtual adapters skipped; at most a /22) for the usual web ports (80, 443, 8080, 8443, 8000, 8123, 5000,
  5001, 8006, 9000, 81, 8081, 8008, 8888, 9443) with short time-outs, plus SSDP / UPnP and mDNS (`_http`, `_https`,
  `_hap`, `_home-assistant`, `_printer` / `_ipp`, `_smb`, `_afpovertcp`, `_googlecast`). It is **read-only**: TCP
  connects, multicast queries, the ARP table and one HTTP GET of each landing page (title, `Server` header, auth realm).
  Nothing is logged in to and no default password is tried. You can also type an IP address, `host:port` or a full
  URL and press **Identify**.
- **Know what they are.** Each device is classified (router / gateway, access point / mesh, switch, NAS, camera / NVR,
  printer, smart-home hub, DNS filter, server / hypervisor, UPS, media) with its maker and model where the page,
  UPnP description, mDNS TXT records or the MAC vendor (a built-in subset of the IEEE OUI list) tell. The suggested
  URL follows the product (Home Assistant `:8123`, Proxmox `:8006`, Synology DSM `:5001`, Pi-hole `/admin/`).
- **Tiles.** Category icon and colour, name, maker / model, address, and an online dot (a TCP connect to the web port
  every minute while Home is open). Right-click: **Open**, **Open in external browser**, **Copy URL**, **Wake-on-LAN**
  (when the MAC is known), **Edit device**, **Forget this device**. Typing a saved device's name or address in the Home
  address bar opens it; an `http(s)://` address you have not saved opens the Add device drawer.
- **Device tab.** The device's page in Microsoft Edge WebView2 with its own profile in `%LocalAppData%\HomeRMS\WebView`:
  back / forward / reload / home, the address with its security state, zoom, open in the default browser, full screen
  (F11, Esc leaves) and close. Pop-ups of the device stay in the tab; links to other sites open in your browser.
  If WebView2 is missing, the tab offers the default browser instead.
- **Certificates (trust on first use).** Most devices use a self-signed certificate. The first time, the tab shows its
  subject, issuer, expiry and **SHA-256 fingerprint**; **Trust** pins exactly that certificate for that device. Later
  visits with it open silently, a *different* certificate shows a red "certificate has changed" warning, revoked or
  broken certificates are refused, and every other site keeps the browser's normal checks. TLS checking is never
  switched off globally.
- **Passwords.** You sign in on the device's own page; the built-in browser may offer to remember it in its own profile,
  like any browser. The only secrets Home RMS keeps are the ones you type for its own features (a Home Assistant or
  Proxmox API token, a Pi-hole app password, a quick command's secret header or SSH password), each **encrypted with
  DPAPI** for your Windows account.
- **Home Assistant.** Its tab has **Dashboard** and **Web UI**. The dashboard uses the REST API with a long-lived access
  token (profile › Security › Long-lived access tokens): rooms (areas) as chips, lights (on / off, brightness),
  switches and plugs, fans, covers (open / stop / close), climate (target temperature and mode), scenes and scripts,
  media players (play / pause, volume), locks, and read-only sensors. It refreshes every 5 seconds while visible.
- **Storage.** `%AppData%\HomeRMS\devices.json`: devices, pinned certificate fingerprints, custom quick commands, the
  printer's IPP address and its last alert state; tokens and passwords **encrypted with DPAPI** for your Windows account
  (never as plain text).
- An appliance endpoint's **Web UI** page also has **Open in a device tab**, which saves it as a device and opens its own
  page in the built-in browser.
- **Testing status:** discovery and classification were run read-only against a real home network (a router, Home
  Assistant, a Pi-hole and a TP-Link access point were found and classified correctly); the scanner and the Home
  Assistant client are covered by checks against local fakes (`dotnet run --project tests/HomeRms.ControllerChecks -c Release -- --devices`).
  The built-in browser, certificate pinning and the dashboard have **not** yet been used to sign in to or control a
  real device. Not done yet: Philips Hue, live updates over the Home Assistant WebSocket (it polls), favicon
  fingerprinting, more than one device tab at a time, and the Avalonia (macOS / Linux) Controller.

---

## Printers & quick commands

### Printers

A device in the **Printer** category opens on a native **Printer** page (the printer's own web page stays one click
away under **Web UI**). Home RMS talks to the printer itself, driverless:

- **IPP / IPPS first.** Port 631 is tried with the usual paths (`/ipp/print`, `/ipp/printer`, `/ipp`, `/printer`, `/`),
  `ipp://` then `ipps://` (a self-signed printer certificate is accepted only after you trusted it in the Web UI). The
  address that answers is remembered. One read-only **Get-Printer-Attributes** gives the state and its reasons, the
  ink / toner markers (`marker-names`, `-levels`, `-colors`, `-types`, `-low-levels`), paper trays
  (`printer-input-tray`, else `media-col-ready`), loaded paper, `queued-job-count`, the page counter, `uri-supported`
  and `document-format-supported`.
- **SNMP fallback.** Printers without IPP are read with SNMP v2c then v1, community `public`, **GET / GETNEXT only**
  (never SET): `hrDeviceStatus`, `hrPrinterStatus`, `hrPrinterDetectedErrorState`, the Printer-MIB supplies and
  colorant tables, input trays, `prtMarkerLifeCount` and `prtAlertDescription`. Printing and the queue need IPP.
- **The page.** A big state (*Ready*, *Printing*, *Needs attention*…) with each reason in plain words (out of paper,
  paper jam, toner low, door open…), ink / toner **gauges in the cartridge's real colour** (levels `-3` = "some left",
  `-2` = unknown, waste boxes never count as "low"), trays with their paper, pages printed, and the **queue** (everyone's
  jobs; **Cancel** on your own, **Cancel all my jobs**). It refreshes every 10 seconds while visible.
- **Print.** Pick a file; Home RMS sends what the printer accepts: **PDF** as is; **text** as a generated PDF (Latin
  text) or raster (Hebrew and other scripts); **JPEG** as is; other pictures and PDFs for printers without PDF support
  are rendered to **PWG raster** or **Apple raster (URF)** (JPEG for a single page). PostScript only to printers that
  take it; Office files get a plain "save it as PDF first". **Copies**, **colour / black & white** and **one-sided /
  two-sided** are offered only when the printer supports them.
- **Test page.** A one-page colour test (CMYK + RGB bars, a grey ramp, the printer's name and the time).
- **Alerts.** Every 5 minutes the saved printers are read (read-only) and the alert center (Alerts › *Printers*) gets
  one alert when something **changes**: a supply at **15 % or below** (low) or **0 %** (empty), out of paper, a jam, a
  door open, an offline printer… The same condition is not repeated, also not after a restart; when it clears and comes
  back it is reported again.
- **Windows printers of your PCs.** The Script Library has **Printers & queues** (lists printers and every waiting job,
  read-only) and **Print a Windows test page**, which run on Windows agents like any snippet (no agent change needed).

### Quick commands

Every device tab has a **Quick actions** button (and every device tile a *Quick actions* submenu). The result appears
in a panel under the toolbar: the HTTP status, a one-line summary, and the trimmed answer (copyable). Every run is
written to the activity log (secrets hidden).

| Device | Built-in actions |
|---|---|
| Home Assistant | Status (`/api/` + `/api/config`), **Reload automations**, **Restart Home Assistant** (long-lived access token) |
| Pi-hole | Status and today's numbers; **Pause blocking for 5 minutes**, **Disable blocking**, Enable blocking (v6 `/api/…` with an app password, v5 `/admin/api.php` with the API token) |
| Printer | Printer status, Print a test page, **Cancel all my print jobs** |
| Proxmox VE | Node status (`/api2/json/nodes`, API token `user@realm!id=secret`) |
| Shelly (Gen 1 and Gen 2+) | Status, **Toggle the relay**, **Reboot** |
| Tasmota | Status, **Toggle the relay**, **Restart** |
| ESPHome (web_server) | Switch state, **Toggle the switch**, **Restart** (switch id in Edit device, default `relay`) |
| Every device | Ping, Check web port, Wake-on-LAN (MAC known), Open web UI |
| Smart TVs (TV tile) | Status, **Screen off**, **Power off** (with the stored pairing; a TV that wants to pair again is left alone) |

Actions in **bold** change something: they always ask first in a themed dialog. **Custom commands** (*New HTTP
command…*, *New SSH command…*): an HTTP request to the device's own address only (method, path, headers, body; tick
**Secret** for an auth header and it is stored encrypted and never shown again), or an SSH command through the existing
SSH stack (user, port, key file or password; the host key is pinned on first use). Tick **Ask before running** for
anything that restarts or changes something. A **router reboot** is deliberately not built in: add it as an SSH command,
or an HTTP command following your router's documented API.

The token or password for the built-in actions goes in **Edit device › API token or password**.

**Testing status:** 135 checks (`dotnet run --project tests/HomeRms.ControllerChecks -c Release -- --printers`): IPP
encoding round trip and marker / tray / job parsing, the SNMP BER codec and Printer-MIB parsing, a **fake IPP printer**
over HTTP (Get-Printer-Attributes, Print-Job with the exact bytes, Get-Jobs, Cancel-Job, "cancel my jobs" leaving other
users' jobs alone), a **fake SNMP agent** over UDP, the test page PDF and PWG / URF raster round trips, the print
planner, printer alerts, quick request building for every preset, confirmation flags on destructive presets, secret
storage, and Pi-hole / Home Assistant / Shelly / Tasmota / custom HTTP against a local fake. **Not tested on a real
printer** (none on the test network), and no restart / toggle / disable / print was sent to a real device. Not done yet:
IPP sign-in (printers that require a user name and password for jobs), scanning, the printer's own supply part numbers,
Windows agents' printers in the printer page (only as Script Library snippets), and the macOS / Linux Controller.

---

## Key Features & Architecture

```text
HomeRms.sln
├── src/HomeRms.Shared          # gRPC Protobuf contract (rms.proto) + Mutual-TLS PKI generator & loader + SystemCatalog
├── src/HomeRms.Agent           # Windows WinForms tray & endpoint monitor hosting Kestrel gRPC server over mTLS
├── src/HomeRms.Agent.Linux     # Linux endpoint agent (systemd/apt/bash/X11/Wayland) hosting Kestrel gRPC over mTLS
├── src/HomeRms.Controller      # Windows dark-themed WPF console with multi-device sidebar & 5 modules
├── src/HomeRms.Controller.Mac  # Cross-platform macOS & Linux Controller app (Avalonia UI, arm64 & x64)
├── src/HomeRms.Controller.Setup # HomeRmsController-Setup.exe (WPF setup wizard, embeds HomeRmsController.exe)
├── src/HomeRms.Agent.Setup     # HomeRmsAgent-Setup.exe (WPF setup wizard, runs the embedded agent's --install)
├── src/HomeRms.Setup.Common    # Aurora styles, dialog and helpers shared by both setups (linked files)
├── src/HomeRms.Mobile.Android  # Android app (WebView shell for the Central Hub web console)
├── tools/Build-Installers.ps1  # Publishes both Windows exes + both setups into dist/installers
├── tools/New-DevCerts.ps1      # One-time deployment PKI certificate generator (CA + Agent + Controller)
├── tools/Package-MacController.ps1 # Packages HomeRmsController.app bundles (.icns + Info.plist) for macOS
├── tools/Package-Linux.ps1     # Packages self-contained Linux Agent (+ systemd installer) & Linux Controller (.tar.gz) for x64 & arm64
└── tests/HomeRms.LoopbackTest  # Automated end-to-end integration test suite
```

### 1. Zero-Prompt Mutual-TLS (mTLS) Authentication & EKU Hardening
Instead of typing passwords or hardcoding a plain pre-shared key into the binary, each deployment uses a dedicated 3-certificate PKI embedded inside the build and synced automatically on first run (`%ProgramData%\HomeRMS\certs` on Windows, `~/Library/Application Support/HomeRMS/certs` on macOS):

| Certificate | File | Role & EKU |
|---|---|---|
| **Root CA** | `homerms-ca.pfx` | Self-signed deployment Certificate Authority trusted by both sides |
| **Agent Server Cert** | `homerms-agent.pfx` | Server certificate (`serverAuth` OID `1.3.6.1.5.5.7.3.1` + LAN SANs) |
| **Controller Client Cert** | `homerms-controller.pfx` | Client certificate (`clientAuth` OID `1.3.6.1.5.5.7.3.2`) presented automatically by the Controller |

Both Kestrel (on the Agent) and `SocketsHttpHandler` (on the Controller) enforce **TLS 1.2 / TLS 1.3**, validate certificates against your deployment's custom `homerms-ca` root thumbprint, and strictly verify the **Extended Key Usage (EKU)** OID (`clientAuth` vs `serverAuth`) so an Agent certificate can never impersonate a Controller client certificate.

### 2. Consent-First Security Model
Unlike covert surveillance tools, **Home RMS** is designed around transparency and user consent:
- **Interactive User Session:** Runs as a visible application in the signed-in user's desktop session with a system tray icon.
- **Explicit On-Screen Prompt:** Starting a Remote Desktop stream triggers a modal **Allow / Deny** dialog on the remote computer showing the operator's certificate identity (`homerms-controller`).
- **Persistent Red Viewing Banner:** Whenever a screen stream is active, an always-on-top red banner is displayed at the top of the remote screen with a one-click **Stop** button.
- **Time-Boxed Grants & Instant Revocation:** Consent grants expire automatically after 1 hour and can be revoked at any moment from the banner, the Agent window, or the system tray menu.
- **Full Audit Log:** Every connection, inventory query, PowerShell command, and screen session is recorded with timestamps in the Agent's `LIVE AUDIT & ACTIVITY LOG`.

### 3. Core Modules
- **System Inventory & Process Control (`InventoryCollector.cs` & `KillProcess`):**
  - Reads `HKLM` (64-bit and `WOW6432Node`) and `HKCU` uninstall registry hives, deduplicating and sorting installed applications.
  - Enumerates all running processes and their working-set RAM consumption, with one-click **✕ End Process** termination directly from the Controller.
  - Queries WMI (`Win32_Processor`, `Win32_ComputerSystem`, `Win32_VideoController`) and `DriveInfo` for CPU model, logical cores, physical RAM, GPU adapter, and fixed disk capacity/free space.
- **Remote Desktop, Full Screen Mode, Bidirectional Copy-Paste & Input (`ScreenCapturer.cs` & `InputInjector.cs`):**
  - Captures the primary display at physical DPI resolution using Win32 GDI `BitBlt` (`SRCCOPY | CAPTUREBLT`), overlays the live cursor position via `GetCursorInfo` + `DrawIcon`, and encodes frames as JPEG.
  - **Full Screen Mode (`⛶ Full Screen` / `F11` / `Esc`):** Expands the remote desktop stream edge-to-edge across your monitor with a floating HUD bar.
  - **Bidirectional Copy & Paste (`GetClipboard` / `SetClipboard`):** Includes **📋 Paste to Remote** and **📥 Copy from Remote** buttons, plus automatic clipboard synchronization whenever you press `Ctrl+V` / `Cmd+V` or `Ctrl+C` / `Cmd+C` inside the Remote Desktop view.
  - Maps mouse movement, clicks (`Left`, `Right`, `Middle`), scroll wheel deltas, and keyboard virtual-key codes from the Controller's letterboxed viewport to normalized `0..65535` absolute coordinates injected via Win32 `SendInput`.
- **Silent Software Deployment (`RemoteManagementService.DeployPackage`):**
  - Streams any local `.exe`, `.msi`, `.msp`, or `.ps1` installer package in 256 KB chunks over Mutual TLS to the remote computer (supports Drag & Drop or File Picker).
  - **Smart Silent Flag Auto-Detection (`AUTO`):** Inspects `.exe` binaries to automatically apply silent installation flags for **Inno Setup** (`/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-`), **NSIS** (`/S`), **WiX Burn** (`/quiet /norestart`), **InstallShield** (`/s /v"/qn /norestart"`), and **Windows Installer `.msi`** (`msiexec /i ... /qn /norestart`).
  - Includes **One-Click Winget Silent Install** shortcuts for popular packages (`7-Zip`, `Google Chrome`, `Mozilla Firefox`, `VLC`, `Notepad++`, `VS Code`).
- **System Control (`SystemOps.cs`, `SystemOp` RPC):**
  - **Windows Update:** status, check pending, install all / install a specific KB, history, pause (1-35 days) / resume, disable / enable automatic updates (policy), restart update service, reset components.
  - **Services:** list all, start / stop / restart, set startup type (Automatic, Delayed, Manual, Disabled).
  - **Power:** restart / shut down (with delay), cancel, sign out, lock, sleep, list / set power plan.
  - **Startup apps, Scheduled tasks, Registry (HKLM / HKCU), Firewall, System settings** (info, hotfixes, local users, Defender status / update / scan, RDP on/off, rename computer, time zone).
  - **Security model:** every action maps to a *fixed, allowlisted* PowerShell script; user values are strictly validated (regex / ranges) and passed via environment variables, never concatenated into script text. SAM/SECURITY hives are blocked. Every call is written to the agent's audit log. The agent runs **un-elevated by default**; start it with `HomeRmsAgent.exe --elevate` (UAC prompt) to enable system-level changes.
- **Remote PowerShell (`RemoteManagementService.Shell`):**
  - Spawns an isolated, hidden `powershell.exe` process connected to a gRPC bidirectional stream (`AsyncDuplexStreamingCall`), streaming `stdout` and `stderr` in real time.

---

## Installation

### Windows: setup programs (recommended)
Download from [Releases](https://github.com/dor2500/home-rms/releases/latest), run, and delete the setup file
afterwards — the installed apps never need it again.

| Download | Installs | Where | Silent install | Uninstall |
|---|---|---|---|---|
| `HomeRmsController-Setup-<version>.exe` | `HomeRmsController.exe`, `Uninstall.exe`, Desktop + Start Menu shortcuts, Apps & features entry (per user, no admin needed to install) | `%LocalAppData%\Programs\HomeRMS\Controller` (or the folder you pick) | `--silent [--dir <folder>] [--no-desktop-shortcut] [--no-start-menu] [--launch]` | Apps & features, or `Uninstall.exe --uninstall [--silent]` |
| `HomeRmsAgent-Setup-<version>.exe` | `HomeRmsAgent.exe`, start with Windows (elevated logon task), firewall rules for TCP 7443 / UDP discovery, Apps & features entry. Runs as administrator, like the agent itself | `%ProgramFiles%\HomeRMS\Agent` (or the folder you pick) | `--silent [--dir <folder>] [--no-autostart] [--no-launch]` (starts the agent unless `--no-launch`) | Apps & features, or `HomeRmsAgent.exe --uninstall [--silent]` |

- Both setups have a Hebrew / English wizard (`--lang he|en` to force one) and log unattended runs to
  `%TEMP%\HomeRmsController-Setup.log` / `%TEMP%\HomeRmsAgent-Setup.log`; exit code 0 = success.
- Re-running a setup updates in place (same folder); if the app is running it asks to close it first.
- The Agent setup does not have its own install logic: it runs the embedded agent's `HomeRmsAgent.exe --install`
  (same folder rules, tasks and firewall rules as a manual install).
- Uninstalling removes the program files, shortcuts, startup entries and the Apps & features entry. Settings,
  pinned Controllers and certificates (`%AppData%\HomeRMS`, `%LocalAppData%\HomeRMS`, `%ProgramData%\HomeRMS`) are
  kept for a reinstall; delete those folders by hand for a full clean-up.

### Pairing: first connection
1. Install the **Agent** on the computer you want to reach and the **Controller** on yours (same LAN or VPN).
2. In the Controller, type the computer's name or IP (or pick it from *Scan LAN*) and click **Connect**.
3. On the remote computer a **pairing request** shows the Controller's name and certificate fingerprint: click
   **Allow within 60 seconds** (it is denied automatically after that). The Controller is now pinned; later
   sessions only ask for consent to view / control the screen, and a red banner with **Stop** is always visible
   while a session runs.
4. Headless Linux servers (no one to click Allow): pair with a 2FA code instead — see [Step 2](#step-2-run-the-agent-on-target-pcs-windows-or-linux).

### One-line installers
```powershell
# Windows Controller: downloads the latest setup, verifies checksums.sha256, starts the wizard
irm https://raw.githubusercontent.com/dor2500/home-rms/master/tools/install-controller.ps1 | iex
# Windows Agent: downloads HomeRmsAgent.exe, verifies it, runs HomeRmsAgent.exe --install --silent
irm https://raw.githubusercontent.com/dor2500/home-rms/master/tools/install-agent.ps1 | iex
```

### Linux Endpoint Agent (systemd service, x64 / arm64 / arm)
```bash
curl -fsSL https://raw.githubusercontent.com/dor2500/home-rms/master/tools/linux/install-linux-agent.sh -o install-linux-agent.sh
sudo bash install-linux-agent.sh
```
*(Downloads the latest `HomeRmsAgent-linux-<arch>.tar.gz`, verifies it against `checksums.sha256`, installs `/opt/homerms-agent` + `homerms-agent.service`, opens port `7443` in ufw/firewalld and enables 2FA pairing — see [Step 2](#step-2-run-the-agent-on-target-pcs-windows-or-linux).)*

### macOS Controller (Installs to `/Applications`)
```bash
curl -fsSL https://raw.githubusercontent.com/dor2500/home-rms/master/tools/install-mac.sh | bash
```
*(Automatically detects Apple Silicon `arm64` or Intel `x64`, verifies the download against the release `checksums.sha256`, installs `HomeRmsController.app` into `/Applications`, clears Gatekeeper quarantine, and launches it.)*

---

## Building from Source

Requires the **.NET 11 SDK** on Windows 10/11.

```powershell
# Compile the entire solution in Release mode
dotnet build HomeRms.sln -c Release

# Both Windows setup programs (publishes the exes into ./dist first, then the setups that embed them):
#   dist/installers/HomeRmsController-Setup-<version>.exe, dist/installers/HomeRmsAgent-Setup-<version>.exe
./tools/Build-Installers.ps1

# Or publish the standalone self-contained single-file Windows executables only (includes the .NET runtime) into ./dist
dotnet publish src/HomeRms.Agent/HomeRms.Agent.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist
dotnet publish src/HomeRms.Controller/HomeRms.Controller.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist

# Package self-contained macOS Controller .app bundles (Apple Silicon arm64 & Intel x64) into ./dist
./tools/Package-MacController.ps1

# Package self-contained Linux Agent & Linux Controller (x64 & arm64) into ./dist
./tools/Package-Linux.ps1
```

The solution also contains the Android app (`src/HomeRms.Mobile.Android`, `net11.0-android`), so a full
`dotnet build HomeRms.sln` needs the .NET 11 SDK with the `android` workload (`dotnet workload install android`),
an Android SDK (found through `ANDROID_HOME`) and JDK 17. Without them, build the desktop projects one by one.

### Android app (Home RMS for Android)

<p>
  <img src="docs/screenshots/android-first-run-en.png" width="240" alt="Android first-run screen in English">
  <img src="docs/screenshots/android-first-run-he.png" width="240" alt="Android first-run screen in Hebrew (RTL)">
  <img src="docs/screenshots/android-discovery-en.png" width="240" alt="Android LAN discovery finding a console">
</p>

A native "Obsidian & Lime" shell around the Controller's **Central Hub web console** (`http://<pc>:7480`):

- **Connect screen**: scans the phone's Wi-Fi subnet for consoles (`GET /api/auth/status`, port 7480), with
  progress and a list of what it finds; manual address entry; saved consoles you can switch between or forget.
- **Console screen**: pull-to-refresh, reload, back navigation inside the console, and a proper offline /
  unreachable / bad-certificate screen with *Try again* instead of the WebView's raw error page.
- **English and Hebrew** with full RTL, following the device language; override it in the app (globe button) or,
  on Android 13+, in system *App languages*. The chosen language is passed to the console as `?lang=en|he`,
  an `hrms_lang` cookie and `Accept-Language`.
- **Critical alert notifications** while the app is open: it polls `/api/alerts` every 15 s with the WebView's
  own session and notifies new unacknowledged `CRITICAL` alerts (no background service).
- **Security**: you sign in on the console page itself, so the app never handles the access key or 2FA code.
  Android's network security config cannot limit cleartext to IP ranges, so `LanPolicy.cs` enforces it: plain
  http is refused unless the host is (or resolves only to) a private, loopback, link-local or CGNAT address.
  The WebView stays on the console's origin (other links open in the browser; `file:`/`content:`/`intent:`
  are refused), has no JavaScript bridge, no file or content access, no mixed content, and refuses untrusted
  certificates. Backups are disabled. Android 17's `ACCESS_LOCAL_NETWORK` permission is requested when needed.

Build a signed release APK into `dist/android/HomeRms-<version>.apk` (versionName = `<Version>` from
`Directory.Build.props`):

```powershell
./tools/Build-Android.ps1                  # uses %USERPROFILE%\.android\homerms-release.jks + .pass
./tools/Build-Android.ps1 -CreateKeystore  # first time on a new machine: creates both (back them up!)
```

The keystore and its password file live outside the repository and are never committed (`*.jks`, `*.pass`
are git-ignored). The script checks the APK with `apksigner verify` and `aapt dump badging`.

---

## Deployment & Usage Guide

### Step 1: Generate Deployment Certificates (Once per Home Network)
Run the included PowerShell script to generate `homerms-ca.pfx`, `homerms-agent.pfx`, and `homerms-controller.pfx` in `%ProgramData%\HomeRMS\certs`:

```powershell
./tools/New-DevCerts.ps1 -Password 'choose-a-strong-pass'
```

Copy `%ProgramData%\HomeRMS\certs` to each target PC on your home network and set `HOMERMS_CERT_PASSWORD` to match. *(For local single-machine testing, both the Agent and Controller automatically generate dev certificates on first launch if none exist.)*

### Step 2: Run the Agent on Target PCs (Windows or Linux)
**On Windows:** run `HomeRmsAgent-Setup-<version>.exe` (see [Installation](#installation)), or start the portable exe directly:
```powershell
./dist/HomeRmsAgent.exe --port 7443
```
*(Use `--elevate` if you need Administrator permissions for Services / Windows Update / HKLM Registry changes.)*

**On Linux (`x64` or `arm64`) — systemd service:**
```bash
mkdir homerms-agent && tar -xzf HomeRmsAgent-linux-x64.tar.gz -C homerms-agent && cd homerms-agent
sudo ./install-linux-agent.sh          # installs /opt/homerms-agent + homerms-agent.service, opens ufw/firewalld 7443, enables 2FA pairing
```
*(Without the archive, `install-linux-agent.sh` downloads the latest release and verifies it against `checksums.sha256`. Options: `--no-2fa`, `--pin <sha256>`, `--port <n>`, `--auto-consent`, `--uninstall [--purge]`.)*

The service runs as **root** (it installs packages, manages units and serves a root shell to the paired controller). Security comes from mutual TLS + **one pinned controller certificate**, not from a sandbox; the unit only uses hardening options that do not break those features (see the comments in `tools/linux/homerms-agent.service`).

**Pairing a headless server (no screen to click "Allow"):** the installer turns on 2FA pairing and prints a secret / QR code for an authenticator app. In the controller, connect to `<server-ip>:7443` and enter the 6-digit code (or run `sudo HomeRmsAgent --pair-code` on the server and type that code). The first controller that presents a valid code is pinned; nothing else can connect afterwards.

| Command (run with `sudo`) | Effect |
|---|---|
| `HomeRmsAgent --enable-2fa` / `--show-2fa` / `--disable-2fa` | 2FA pairing on (prints secret + QR) / show again / off |
| `HomeRmsAgent --pair-code` | current 6-digit pairing code |
| `HomeRmsAgent --pin <sha256> [--label name]` | pre-pin a controller fingerprint (the controller shows its SHA-256 when an agent refuses it) |
| `HomeRmsAgent --show-pins` | pinned controllers, 2FA state and file locations |
| `HomeRmsAgent --reset-pins` | unpin everything and end live sessions |
| `HomeRmsAgent --revoke-sessions` | end all screen / control / shell sessions now (`systemctl kill -s USR1 homerms-agent`) |

State lives in root's home: pins in `/root/.local/share/HomeRMS/trusted-controllers.json`, 2FA secret in `/root/.local/share/HomeRMS/Security/` (directory `0700`, files `0600`), certificates in `/root/.config/HomeRMS/certs`. Logs: `journalctl -u homerms-agent -f`. Settings: `/etc/default/homerms-agent` (`HOMERMS_ARGS`, and `DISPLAY` / `XAUTHORITY` / `HOMERMS_DESKTOP_USER` so consent prompts, "screen is being viewed" notices and screen capture reach a logged-in X11 desktop).

`--auto-consent` only skips the on-screen prompt for screen/control sessions of the **already paired** controller; it never pairs a new one.

### Step 3: Launch the Controller Console (Windows, macOS, or Linux)
**On Windows:** run `HomeRmsController-Setup-<version>.exe` (see [Installation](#installation)), or start the portable exe directly:
```powershell
./dist/HomeRmsController.exe
```

**On macOS (Apple Silicon `arm64` or Intel `x64`):**
1. Extract `HomeRmsController-macOS-osx-arm64.zip` (or `osx-x64.zip`).
2. Double-click `Launch-HomeRMS-Mac.command` (or run `chmod +x HomeRmsController.app/Contents/MacOS/HomeRmsController && xattr -cr HomeRmsController.app && open HomeRmsController.app`).

**On Linux (`x64` or `arm64`):**
```bash
mkdir homerms-controller && tar -xzf HomeRmsController-linux-x64.tar.gz -C homerms-controller && cd homerms-controller
./launch-controller.sh
```

---

## Automated Loopback Test Suite

`tests/HomeRms.LoopbackTest` boots the Agent's Kestrel + gRPC server in-process on port `7444` and executes an automated 5-stage verification over Mutual TLS:

1. **`GetAgentInfo`** — verifies mTLS handshake, machine name, user identity, and physical display dimensions.
2. **`GetInventory`** — verifies registry application enumeration, process list, CPU, RAM, GPU, and disk volumes.
3. **`Shell`** — opens a bidirectional PowerShell stream and verifies command execution round-trip.
4. **Consent Gate (Negative Test)** — verifies `StreamScreen` is rejected with `StatusCode.PermissionDenied` when no consent grant exists.
5. **Live Screen Stream (Positive Test)** — attaches an approved consent handler and verifies live JPEG frame delivery.

Run the test suite with:

```powershell
dotnet run --project tests/HomeRms.LoopbackTest -c Release
```

Example output:
```text
[test] host started on 7444

[test] GetAgentInfo OK -> DOR-WORKSTATION / Dorp / 3840x2160
[test] GetInventory OK -> 126 apps, 306 processes, CPU='Intel(R) Core(TM) i7-14700KF', RAM=63GB, disks=3
[test] Shell OK -> received marker
[test] Consent gate OK -> screen denied without a grant
[test] StreamScreen OK -> frame #1 (3840x2160, 235475 bytes JPEG)

==== LOOPBACK TEST PASSED ====
```

---

## מדריך מלא ומפורט למשתמש (בעברית)

### 1. סקירה כללית — מה זה Home RMS?
**Home RMS** היא מערכת שליטה וניהול מרחוק לרשת הביתית/משרדית (`LAN`), המורכבת משני חלקים:
- **`HomeRmsAgent.exe` (מערכת הפעלה Windows בלבד):** רץ על מחשבי הקצה שברצונך לנהל. הוא פועל בשקט באזור השעון (System Tray), מאזין בפורט `7443` מעל **Mutual TLS (mTLS)** מוצפן, ומבטיח שקיפות מלאה: צפייה במסך דורשת אישור מפורש (`Allow / Deny`) של המשתמש או מציגה באנר אדום קבוע בראש המסך עם כפתור עצירה מיידי (**Stop**).
- **`HomeRmsController` (זמין ל-Windows וגם ל-macOS):** קונסולת הניהול שממנה אתה מתחבר לכל המחשבים ברשת.

---

<img src="docs/screenshots/aurora/he/controller-home.png" width="900" alt="מסך הבית של ה-Controller בעברית">

#### פלטפורמות נתמכות
כל הרכיבים בנויים על **.NET 11** ונארזים עם סביבת ההרצה (אין צורך להתקין .NET). "נבדק" = נבדק מקצה לקצה בגרסה הזו; כל השאר **נבנה, לא נבדק**.

| רכיב | מערכת הפעלה | גרסאות | ארכיטקטורות | הערות |
|---|---|---|---|---|
| **Controller** (WPF) | Windows | Windows 11 24H2 ומעלה; Windows 10 21H2 LTSC / IoT; Windows Server 2022 / 2025 | x64 | **נבדק** ב-Windows 11 x64. רץ כמנהל. ב-Windows 11 Arm64 רץ באמולציה (לא נבדק). |
| **Agent** (Windows) | Windows | Windows 11 24H2 ומעלה; Windows 10 LTSC / IoT 1607, 1809, 21H2; Windows Server 2016 – 2025 | x64 | **נבדק** ב-Windows 11 x64. כל היכולות, כולל מצב וילון (פרטיות). רץ כמנהל. |
| **Agent** (Linux, שירות systemd) | Linux עם systemd ו-glibc 2.27 ומעלה (arm32: 2.35) — למשל Ubuntu 22.04 / 24.04 / 26.04, Debian 13, Fedora 44 / 45, RHEL 8 – 10, openSUSE Leap 16, SLES 15.7 / 16 | לפי רשימת .NET 11 | x64, arm64, arm32; גרסאות musl קיימות אך המתקין לא משתמש בהן | נבנה, לא נבדק. המתקין משתמש ב-apt / dnf / pacman / zypper ופותח ufw / firewalld. צפייה ושליטה דורשות **X11** (ffmpeg / scrot / import, xdotool, xrandr). ב-**Wayland: צפייה בלבד** (grim, מנהלי חלונות wlroots), בלי שליטה. אין מצב וילון. |
| **Controller** (Avalonia) | macOS | macOS 15 ומעלה | arm64, x64 | נבנה, לא נבדק. |
| **Controller** (Avalonia) | Linux | כמו ה-Agent ל-Linux, שולחן עבודה X11 (או XWayland) | x64, arm64 | נבנה, לא נבדק. |
| **אפליקציית Android** | Android | Android 7.0 (API 24) ומעלה; מטרה API 37 | arm64, arm32, x64 | נבנה, לא נבדק במכשירים. |
| **טלוויזיות חכמות** (שליטה מה-Controller ל-Windows) | LG webOS, Android TV / Google TV, Samsung Tizen, Roku, Sony BRAVIA, Vizio SmartCast | ראו "טלוויזיות חכמות" למטה | — | **עדיין לא נבדק מול טלוויזיה אמיתית מהאפליקציה.** הדרייברים נבדקו מול טלוויזיות מדומות מקומיות ובבדיקות פורמט הודעות. באותה רשת של ה-Controller. |
| **התקני רשת עם ממשק ניהול אינטרנטי** (Controller ל-Windows) | נתבים, נקודות גישה ו-Mesh, NAS, מצלמות / NVR, מדפסות, רכזות בית חכם, Pi-hole / AdGuard, Proxmox, אל-פסק | ראו "בית חכם והתקני רשת" למטה | — | **הגילוי והסיווג נבדקו בקריאה בלבד ברשת ביתית אמיתית** (נתב, Home Assistant, Pi-hole, נקודת גישה של TP-Link). הדפדפן המובנה, הצמדת האישורים ולוח הבקרה של Home Assistant נבדקו רק מול שרתים מדומים ונתוני דוגמה, עדיין לא בהתחברות או בשליטה בהתקן אמיתי. דורש את רכיב Microsoft Edge WebView2 (כלול ב-Windows 11); בלעדיו ההתקן נפתח בדפדפן ברירת המחדל. |
| **מדפסות רשת** (Controller ל-Windows) | כל מדפסת שתומכת ב-**IPP / IPPS** ‏(IPP Everywhere, ‏AirPrint, ‏Mopria — רוב המדפסות מאז 2013 בערך); מדפסות ישנות דרך **SNMP** ‏v1 / v2c (מצב בלבד) | ראו "מדפסות ופקודות מהירות" למטה | — | **עדיין לא נבדק מול מדפסת אמיתית** (לא נמצאה מדפסת ברשת הבדיקה). קידוד IPP ו-SNMP והפעולות Get-Printer-Attributes / Print-Job / Get-Jobs / Cancel-Job נבדקו מול מדפסת מדומה מקומית וסוכן SNMP מדומה. |
| **פקודות מהירות** (Controller ל-Windows) | Home Assistant, ‏Pi-hole v5 / v6, ‏Proxmox VE, ‏Shelly, ‏Tasmota, ‏ESPHome, וכל התקן עם HTTP API או SSH | ראו "מדפסות ופקודות מהירות" למטה | — | בניית הבקשות והתשובות נבדקו מול שרתים מדומים. **אף פעולה מהירה עדיין לא נשלחה להתקן אמיתי** (גם לא בדיקת מצב). |
| **קונסולת Web** (פורט 7480 ב-Controller) | כל מערכת | Chrome / Edge / Firefox / Safari עדכניים, מחשב ונייד | — | נבנה, לא נבדק בכל הדפדפנים. **מסך מרוחק לצפייה בלבד** (תמונות, בלי שליטה). |

---

### 2. שלב א' — התקנת ה-Agent במחשבי הקצה (Windows)
1. הורד מה-[Releases](https://github.com/dor2500/home-rms/releases/latest) את **`HomeRmsAgent-Setup-<גרסה>.exe`** והפעל אותו במחשב הקצה (הוא מבקש הרשאות מנהל). האשף מסביר מה הסוכן עושה, מאפשר לבחור תיקייה (ברירת מחדל `%ProgramFiles%\HomeRMS\Agent`) ו"הפעל עם Windows", ובסוף "הפעל את הסוכן עכשיו". אחרי ההתקנה אפשר למחוק את קובץ ההתקנה.
   - התקנה שקטה: `HomeRmsAgent-Setup-<גרסה>.exe --silent [--dir <תיקייה>] [--no-autostart] [--no-launch]`.
   - הסרה: "אפליקציות מותקנות" ב-Windows, או `HomeRmsAgent.exe --uninstall [--silent]`.
2. **הגדרה אוטומטית בהפעלה ראשונה (Zero-Setup):**
   - ברגע ההפעלה הראשונה, ה-Agent מחלץ אוטומטית את תעודות ה-PKI המשותפות לתיקייה `C:\ProgramData\HomeRMS\certs`.
   - הוא מוסיף אוטומטית חוקים בחומת האש של Windows (Windows Firewall) לפורט `7443` (TCP לתקשורת gRPC ו-UDP לגילוי אוטומטי ברשת).
   - מופיע אייקון ירוק/כחול ב-System Tray (ליד השעון). לחיצה כפולה עליו פותחת את חלון **Endpoint Monitor** שמציג את כל הפעולות ביומן חי (`LIVE AUDIT & ACTIVITY LOG`).

---

### 3. שלב ב' — הפעלת תוכנת הניהול (Controller) ב-Windows או ב-Mac
- **במחשב Windows:** הורד והפעל את **`HomeRmsController-Setup-<גרסה>.exe`** (ללא הרשאות מנהל; מתקין ל-`%LocalAppData%\Programs\HomeRMS\Controller` עם קיצורי דרך ורישום ב"אפליקציות מותקנות"). התקנה שקטה: `--silent [--dir <תיקייה>]`; הסרה: "אפליקציות מותקנות" או `Uninstall.exe --uninstall [--silent]`. אחרי ההתקנה אפשר למחוק את קובץ ההתקנה.
- **צימוד (חיבור ראשון):** ב-Controller הקלד את שם המחשב או כתובת ה-IP ולחץ **Connect**. במחשב המרוחק תופיע בקשת צימוד עם שם ה-Controller וטביעת האצבע של התעודה — לחץ **אפשר (Allow) תוך 60 שניות** (אחרת הבקשה נדחית אוטומטית). מעתה ה-Controller מוצמד, וכל חיבור למסך עדיין מבקש אישור ומציג פס אדום עם כפתור עצירה.
- **במחשב Mac:**
  1. הורד את **`HomeRmsController-macOS-osx-arm64.zip`** (למעבדי Apple Silicon M1/M2/M3/M4) או **`HomeRmsController-macOS-osx-x64.zip`** (למעבדי Intel).
  2. חלץ את קובץ ה-ZIP ולחץ לחיצה כפולה על **`Launch-HomeRMS-Mac.command`** (שמסיר אוטומטית את חסימת ה-Gatekeeper ופותח את האפליקציה `HomeRmsController.app`).

---

### 4. שלב ג' — חיבור למחשבים ושימוש ב-4 המודולים

#### חיבור וגילוי אוטומטי של מחשבים ברשת (סרגל צד שמאלי)
- לחץ על **↻ Check Status** בראש רשימת המחשבים: ה-Controller ישלח שידור UDP ברשת המקומית, **יגלה אוטומטית** כל מחשב שמריץ את `HomeRmsAgent.exe`, יוסיף אותו לרשימה ויציג סטטוס **Online** ירוק יחד עם שם המשתמש ורזולוציית המסך שלו.
- ניתן גם להוסיף מחשב ידנית בכרטיס **ADD / EDIT ENDPOINT** בתחתית סרגל הצד (שם תצוגה, כתובת IP או שם מחשב, ופורט `7443`) וללחוץ **Save Endpoint**.
- להתחברות: לחץ לחיצה כפולה על המחשב ברשימה או בחר אותו ולחץ על כפתור **Connect** הכחול בראש המסך.

---

#### לשונית 1: 📊 System Inventory (מפרט חומרה, תוכנות מותקנות ותהליכים)
- מציגה 4 כרטיסי חומרה בזמן אמת: **מעבד (CPU)** ומספר ליבות, **זיכרון (RAM)**, **כרטיס מסך ורזולוציה (GPU)**, ו**כונני אחסון (Storage Volumes)** כולל שטח פנוי.
- **חיפוש מהיר:** תיבת החיפוש מסננת בזמן אמת הן את רשימת התוכנות המותקנות והן את התהליכים הפעילים.
- **סגירת תהליך מרחוק (✕ End Process):** בחר כל תהליך בטבלת **RUNNING PROCESSES** ולחץ על **✕ End Process** כדי לסיים אותו מרחוק מיד.

---

#### לשונית 2: 🖥️ Remote Desktop (שליטה מרחוק, מסך מלא והעתק-הדבק)
1. לחץ על **▶ Start Viewing**: במחשב המרוחק יקפוץ חלון אישור (**Allow / Deny**). לאחר אישור, שידור המסך החי יופיע מולך.
2. **שליטה בעכבר ובמקלדת + העתק-הדבק אוטומטי:**
   - סמן את התיבה **Control + Auto Copy/Paste**.
   - כעת כל תזוזת עכבר, קליק (שמאלי/ימני/אמצעי), גלילה והקלדה מועברים בזמן אמת למחשב המרוחק.
3. **העתק-הדבק (Clipboard Sync) בין שני הצדדים:**
   - **אוטומטי תוך כדי שליטה:** העתק טקסט במחשב שלך, לחץ בתוך מסך השליטה מרחוק והקש **`Ctrl+V`** (או **`Cmd+V`** במק) — הטקסט יסונכרן אוטומטית ללוח של המחשב המרוחק ויושתל מיד! באותו אופן, סימון טקסט במחשב המרוחק והקשה על **`Ctrl+C`** (או **`Cmd+C`**) יעתיקו את הטקסט ישירות ללוח של המחשב שלך.
   - **כפתורים ייעודיים בסרגל:**
     - **📋 Paste to Remote:** שולח את הטקסט שבלוח שלך אל המחשב המרוחק ומדביק אותו.
     - **📥 Copy from Remote:** מושך את הטקסט שנמצא כרגע בלוח של המחשב המרוחק אל הלוח המקומי שלך.
4. **מצב מסך מלא (Full Screen):**
   - לחץ על הכפתור **⛶ Full Screen (F11)** (או הקש **`F11`** במקלדת) כדי להרחיב את השליטה מרחוק על פני 100% מהמסך שלך.
   - במצב מסך מלא מופיע בפינה הימנית-עליונה סרגל צף עם כפתורי **📋 Paste**, **📥 Copy**, **⛶ Exit Full Screen (Esc)** ו-**⏹ Stop Stream** (או לחץ **`Esc`** ליציאה ממסך מלא).

---

#### לשונית 3: ⌨️ Remote PowerShell (טרמינל אינטראקטיבי מרחוק)
- קונסולת PowerShell דו-כיוונית מלאה מול המחשב המרוחק.
- **כפתורי פקודות מהירות (Quick Commands):** בלחיצה אחת ניתן להריץ `whoami & hostname`, `IP Configuration`, `Top CPU Processes`, `Disk Volumes` ו-`Uptime`.
- תומך בהיסטוריית פקודות באמצעות מקשי החצים `Up` / `Down`.

---

#### לשונית 4: 📦 Silent Software Deploy (התקנת תוכנות שקטה מרחוק)
מאפשר לך להעלות קובץ התקנה מהמחשב שלך ולהתקין אותו אצל הלקוח **בשקט מוחלט (Silent Mode)** ללא חלונות קופצים:
1. **העלאת קובץ התקנה (`.exe` / `.msi` / `.msp` / `.ps1`):**
   - לחץ על **📂 Browse File…** ובחר קובץ התקנה מהמחשב שלך (או **גרור והשלך** קובץ ישירות לתוך החלון).
   - בשדה **Silent Flags**, השאר **`AUTO`** כדי שה-Agent יזהה אוטומטית את סוג המתקין (Inno Setup, NSIS, WiX/Burn, InstallShield או MSI) ויוסיף את הדגלים השקטים המתאימים, או בחר אחד מכפתורי ה-Preset (`/S`, `/VERYSILENT`, `/qn /norestart`).
   - לחץ על **🚀 Upload & Install Silently**: תראה את אחוזי ההעלאה בזמן אמת, ולאחר מכן את פלט ההתקנה וקוד הסיום (`Exit Code 0`). בסיום ההתקנה, רשימת התוכנות של המחשב המרוחק מתרעננת אוטומטית.
2. **התקנת תוכנות פופולריות בלחיצה אחת (One-Click Winget Silent Install):**
   - לחץ על אחד הכפתורים (**7-Zip**, **Google Chrome**, **Mozilla Firefox**, **VLC Media Player**, **Notepad++**, **VS Code**) כדי להתקין אותם באופן שקט לחלוטין על המחשב המרוחק דרך `winget`.

---

#### לשונית 5: ⚙️ System Control (עדכוני Windows, שירותים והגדרות מחשב)
**חשוב – הרשאות מנהל:** כברירת מחדל ה-Agent רץ ללא הרשאות מנהל (עיקרון ההרשאה המינימלית) ולכן פעולות קריאה (רשימת שירותים, סטטוס עדכונים) עובדות, אבל שינויים ברמת המערכת דורשים הרשאות מנהל. כדי לאפשר אותם, הפעל את ה-Agent כך:
`HomeRmsAgent.exe --elevate` (תופיע בקשת UAC פעם אחת במחשב הקצה), או לחיצה ימנית → *Run as administrator*. אם ה-Agent לא מורם, התוצאה תציג `[agent not elevated]`.

בחר **תחום** (כפתורים עליונים), אחר כך **פעולה**. פעולות מסוכנות מסומנות באדום ודורשות אישור (ב-Windows חלון אישור; ב-Mac לחיצה שנייה תוך 5 שניות). בחירת שורה בטבלה ממלאת אוטומטית את שדה ה-**Target**; תיבת **Filter** מסננת את הטבלה.

| תחום | פעולות |
|---|---|
| **Windows Update** | Status · Check pending · Install ALL · Install KB (ב-Target: `KB5030211`) · History · Pause (ב-Extra: מספר ימים 1-35) · Resume · Disable/Enable auto-update · Restart update service · Reset components |
| **Services** | List all · Start · Stop · Restart · Set startup type (ב-Extra: `Automatic` / `AutomaticDelayed` / `Manual` / `Disabled`) |
| **Power** | Restart / Shut down (ב-Extra: עיכוב בשניות, ברירת מחדל 30) · Cancel pending · Sign out · Lock · Sleep · Power plans / Set power plan |
| **Startup apps** | List · Remove (מפתחות Run) |
| **Scheduled tasks** | List · Run now · Enable · Disable (ב-Target: נתיב מלא כמו `\Microsoft\Windows\...\TaskName`) |
| **Registry** | List sub-keys · Read · Write (ב-Extra: `name\|type\|value`, למשל `Test\|DWord\|1`) · Delete — רק `HKLM:\` ו-`HKCU:\` |
| **Firewall** | Profiles status · Enable all · Disable all |
| **System settings** | System info · Hotfixes · Local users · Defender (status / update / quick scan) · Enable/Disable RDP · Rename computer · Set time zone |

**אבטחה:** כל פעולה היא סקריפט קבוע מראש (Allowlist) – ערכים שאתה מזין עוברים אימות קפדני ומועברים כמשתני סביבה ולא משורשרים לקוד, כך שאי אפשר להזריק פקודות. גישה ל-SAM/SECURITY חסומה, וכל פעולה נרשמת ביומן הפעילות הגלוי של ה-Agent.

---

### 5. טלוויזיות חכמות (שלט רחוק)
ה-Controller ל-Windows משמש גם כשלט לטלוויזיות חכמות באותה רשת: **בית › טלוויזיות חכמות › הוסף טלוויזיה**. אפשר לסרוק
את הרשת (SSDP ו-mDNS, קריאה בלבד) או להקליד את כתובת ה-IP, לבחור יצרן או "זיהוי אוטומטי", וללחוץ **הוסף והתחבר**. לחיצה
כפולה על אריח טלוויזיה פותחת את השלט בלשונית משלה.

<img src="docs/screenshots/aurora/tv/tv-lg-session-he.png" width="900" alt="שלט לטלוויזיית LG בעברית">

| יצרן | צימוד | יכולות |
|---|---|---|
| **LG webOS** | אישור בטלוויזיה, או קוד PIN | שלט מלא, אפליקציות, כניסות, הקלדה, עוצמה והשתקה, כיבוי מסך, כיבוי, **תמונה חיה** ו**מצב סמן** (העכבר מזיז את הסמן; Esc משחרר) |
| **Android TV / Google TV** | קוד בן 6 תווים שמוצג בטלוויזיה | שלט מלא, אפליקציות נפוצות, כניסות HDMI, הקלדה, כיבוי |
| **Samsung Tizen** | "אפשר" בטלוויזיה | מקשי שלט, אפליקציות, הקלדה, כיבוי |
| **Roku** | ללא צימוד (יש להפעיל "שליטה באמצעות אפליקציות לנייד") | מקשי שלט, אפליקציות, הקלדה; כניסות וכיבוי ב-Roku TV |
| **Sony BRAVIA** | מפתח משותף (Pre-Shared Key) שמוגדר בבקרת IP בטלוויזיה | מקשי שלט, אפליקציות, כניסות, הקלדה, עוצמה, כיבוי מסך, כיבוי |
| **Vizio SmartCast** | קוד PIN שמוצג בטלוויזיה | מקשי שלט, כניסות, עוצמה, כיבוי |

- קיצורי מקלדת: חצים, Enter (אישור), Backspace או Esc (חזרה), + ו-− (עוצמה), M (השתקה), H (בית). כיווני החצים נשארים פיזיים גם בעברית.
- מפתחות הצימוד נשמרים ב-`%AppData%\HomeRMS\tvs.json` **מוצפנים ב-DPAPI** עבור חשבון ה-Windows שלך, אף פעם לא כטקסט גלוי.
- **מצב בדיקות:** עדיין לא נבדק מול טלוויזיה אמיתית מהאפליקציה; הדרייברים עוברים בדיקות מול טלוויזיות מדומות מקומיות.

### 6. בית חכם והתקני רשת (נתבים, NAS, מצלמות, מדפסות, Home Assistant)
לנתבים, נקודות גישה, NAS, מצלמות, מדפסות ורכזות בית חכם יש דף ניהול אינטרנטי. ה-Controller ל-Windows מציג אותם לצד
המחשבים: **בית › בית חכם והתקנים › הוסף התקן**.

<img src="docs/screenshots/aurora/devices/devices-home-he.png" width="900" alt="בית עם אריחי בית חכם והתקנים">

<img src="docs/screenshots/aurora/devices/devices-certificate-he.png" width="440" alt="אישור בחתימה עצמית: אמון בשימוש ראשון"> <img src="docs/screenshots/aurora/devices/devices-ha-dashboard-he.png" width="440" alt="לוח הבקרה של Home Assistant">

- **סריקה (קריאה בלבד):** "סרוק רשת" בודק את רשתות ה-IPv4 של המתאמים (השער קודם, מסומן "שער") בפורטי האינטרנט הנפוצים,
  וגם SSDP / UPnP ו-mDNS, טבלת ה-ARP ובקשת GET אחת לדף הפתיחה של כל התקן. לא מתחברים לשום התקן ולא מנסים סיסמאות ברירת מחדל.
  אפשר גם להקליד כתובת IP, ‏`host:port` או כתובת מלאה וללחוץ **זהה**.
- **סיווג:** נתב / שער, נקודת גישה / Mesh, מתג, NAS, מצלמה / NVR, מדפסת, רכזת בית חכם, מסנן DNS, שרת / וירטואליזציה,
  אל-פסק ומדיה, כולל יצרן ודגם כשהדף, תיאור ה-UPnP, רשומות mDNS או יצרן כתובת ה-MAC מגלים אותם.
- **אריחים:** סמל וצבע לפי קטגוריה, שם, יצרן / דגם, כתובת ונקודת "מקוון". לחיצה ימנית: פתח, פתח בדפדפן חיצוני, העתק כתובת,
  Wake-on-LAN (כשה-MAC ידוע), עריכת התקן, שכח את ההתקן.
- **לשונית התקן:** דף ההתקן בדפדפן מובנה (Microsoft Edge WebView2, פרופיל נפרד ב-`%LocalAppData%\HomeRMS\WebView`):
  אחורה / קדימה / רענון / דף הבית, הכתובת ומצב האבטחה, זום, פתיחה בדפדפן ברירת המחדל, מסך מלא (F11, ‏Esc ליציאה) וסגירה.
  בלי WebView2 ההתקן נפתח בדפדפן ברירת המחדל.
- **אישורים (אמון בשימוש ראשון):** בפעם הראשונה מוצגים פרטי האישור וטביעת האצבע SHA-256; **סמוך** מצמיד בדיוק את האישור
  הזה להתקן הזה. אישור אחר בהמשך מציג אזהרה אדומה, אישור שבוטל נחסם, וכל אתר אחר נשאר עם הבדיקות הרגילות של הדפדפן.
- **סיסמאות:** ההתחברות נעשית בדף ההתקן עצמו. Home RMS שומר רק סודות שהקלדת עבור היכולות שלו (אסימון Home Assistant
  או Proxmox, סיסמת אפליקציה של Pi-hole, כותרת סודית או סיסמת SSH של פקודה מותאמת), כולם **מוצפנים ב-DPAPI**.
- **Home Assistant:** בלשונית יש **לוח בקרה** ו-**ממשק אינטרנט**. לוח הבקרה עובד עם אסימון גישה ארוך-טווח: חדרים, תאורה
  (הדלקה / כיבוי, בהירות), מתגים ושקעים, תריסים, מיזוג (טמפרטורת יעד ומצב), סצנות וסקריפטים, נגני מדיה וחיישנים לקריאה בלבד.
- **אחסון:** `%AppData%\HomeRMS\devices.json`, כשאסימון ה-Home Assistant **מוצפן ב-DPAPI** עבור חשבון ה-Windows שלך.
- **מצב בדיקות:** הגילוי והסיווג הורצו בקריאה בלבד ברשת ביתית אמיתית; הדפדפן המובנה, הצמדת האישורים ולוח הבקרה עדיין לא
  שימשו להתחברות או לשליטה בהתקן אמיתי. עדיין לא קיים: Philips Hue, עדכונים חיים דרך WebSocket (יש רענון כל 5 שניות),
  יותר מלשונית התקן אחת, וה-Controller ל-macOS / Linux.

### 7. מדפסות ופקודות מהירות

<img src="docs/screenshots/aurora/printers/printers-inkjet-he.png" width="900" alt="לשונית מדפסת: מדפסת הזרקת דיו עם מדי דיו, נייר ותור הדפסה">

<img src="docs/screenshots/aurora/printers/printers-quick-menu-he.png" width="440" alt="תפריט פעולות מהירות"> <img src="docs/screenshots/aurora/printers/printers-editor-ssh-he.png" width="440" alt="עורך פקודה מותאמת: פקודת SSH">

**מדפסות.** התקן בקטגוריה "מדפסת" נפתח בדף **מדפסת** מובנה (ממשק האינטרנט של המדפסת זמין בלחיצה על **ממשק אינטרנט**):
- **IPP / IPPS קודם:** פורט 631 בנתיבים הנפוצים, ‏`ipp://` ואז `ipps://`. בקשת Get-Printer-Attributes אחת (קריאה בלבד)
  מחזירה מצב וסיבות, רמות דיו / טונר עם הצבעים האמיתיים, מגשי נייר, מונה דפים, תור ופורמטים נתמכים.
- **SNMP כגיבוי:** ‏v2c ואז v1, ‏community ‏`public`, **GET / GETNEXT בלבד** (אף פעם לא SET). הדפסה ותור דורשים IPP.
- **הדף:** מצב גדול במילים פשוטות (אין נייר, חסימת נייר, טונר עומד להיגמר, דלת פתוחה…), מדי דיו / טונר בצבע המחסנית,
  מגשים, דפים שהודפסו ו**תור הדפסה** — ביטול עבודה שלך, או **בטל את כל העבודות שלי**.
- **הדפסה:** ‏PDF נשלח כמו שהוא; טקסט הופך ל-PDF (לטיני) או לתמונת raster (עברית ושפות אחרות); ‏JPEG כמו שהוא; תמונות אחרות
  ו-PDF למדפסות בלי תמיכה ב-PDF מומרים ל-PWG raster או Apple raster. עותקים, צבע / שחור-לבן ודו-צדדי — רק כשהמדפסת תומכת.
  קובצי Office: הודעה ברורה לשמור קודם כ-PDF. **דף ניסיון** עם פסי צבע.
- **התראות:** כל 5 דקות המדפסות השמורות נקראות (קריאה בלבד) ומרכז ההתראות (קטגוריה *מדפסות*) מקבל התראה אחת כשמשהו
  **משתנה**: חומר מתכלה ב-**15% ומטה** (נמוך) או **0%** (נגמר), אין נייר, חסימה, דלת פתוחה… אותו מצב לא חוזר, גם לא אחרי הפעלה מחדש.
- **מדפסות Windows של המחשבים:** בספריית הסקריפטים יש **Printers & queues** ו-**Print a Windows test page** שרצים בסוכני Windows.

**פקודות מהירות.** בכל לשונית התקן יש כפתור **פעולות מהירות** (ובכל אריח — תת-תפריט). התוצאה מוצגת בפאנל מתחת לסרגל
(קוד HTTP, שורת סיכום והתשובה המקוצרת) ונרשמת ביומן הפעילות (בלי סודות):
- **Home Assistant:** מצב, טעינה מחדש של אוטומציות, הפעלה מחדש. **Pi-hole:** מצב ונתוני היום, השהיית חסימה ל-5 דקות,
  כיבוי והפעלה של החסימה (v6 עם סיסמת אפליקציה, v5 עם אסימון API). **מדפסת:** מצב, דף ניסיון, ביטול כל העבודות שלי.
  **Proxmox:** מצב הצמתים (אסימון API). **Shelly / Tasmota / ESPHome:** מצב, החלפת ממסר, אתחול.
  **כל התקן:** פינג, בדיקת פורט אינטרנט, Wake-on-LAN, פתיחת ממשק האינטרנט. **טלוויזיה (אריח):** מצב, כיבוי מסך, כיבוי.
- כל פעולה שמשנה משהו **מבקשת אישור** בחלון של האפליקציה.
- **פקודות מותאמות:** בקשת HTTP לכתובת של ההתקן בלבד (שיטה, נתיב, כותרות, גוף; כותרת שסומנה **סודי** נשמרת מוצפנת ולא מוצגת שוב),
  או פקודת SSH (משתמש, פורט, קובץ מפתח או סיסמה; מפתח המארח מוצמד בחיבור הראשון). **אתחול נתב** לא מובנה בכוונה: הוסף אותו
  כפקודת SSH או כפקודת HTTP לפי ה-API המתועד של הנתב.
- האסימון או הסיסמה לפעולות המובנות נכנסים ב-**עריכת התקן › אסימון API או סיסמה**.
- **מצב בדיקות:** 135 בדיקות מול מדפסת IPP מדומה, סוכן SNMP מדומה ושרתי Pi-hole / Home Assistant / Shelly / Tasmota מדומים.
  **לא נבדק מול מדפסת אמיתית**, ולא נשלחו הדפסה, הפעלה מחדש, החלפת ממסר או כיבוי חסימה להתקן אמיתי. עדיין לא קיים:
  התחברות IPP עם שם משתמש וסיסמה, סריקה, ומדפסות של סוכני Windows בדף המדפסת (רק כסקריפטים).

---

## License

For personal/home administration on machines you own or administer with explicit user consent.
