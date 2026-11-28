#!/usr/bin/env bash
# Home RMS Linux agent installer: installs /opt/homerms-agent + the homerms-agent systemd service,
# opens the firewall (ufw / firewalld) and sets up pairing (2FA by default).
#
#   From an extracted HomeRmsAgent-linux-<arch>.tar.gz:   sudo ./install-linux-agent.sh
#   Standalone (downloads + verifies the latest release): sudo bash install-linux-agent.sh
#
# Options:
#   --no-2fa          do not enable 2FA pairing (pair via on-screen Allow, or --pin)
#   --pin <sha256>    pre-pin your controller's certificate fingerprint
#   --port <n>        gRPC port (default 7443)
#   --auto-consent    grant screen/control sessions of the PAIRED controller without a prompt
#   --uninstall       remove the service and /opt/homerms-agent (pins / 2FA kept; add --purge to delete them)
set -euo pipefail

REPO="dor2500/home-rms"
PREFIX="/opt/homerms-agent"
UNIT="homerms-agent.service"
UNIT_PATH="/etc/systemd/system/$UNIT"
DEFAULTS="/etc/default/homerms-agent"
PORT=7443
DISCOVERY_PORT=7443
TWOFA=1
PIN=""
AUTO_CONSENT=0
UNINSTALL=0
PURGE=0
ORIG_ARGS=("$@")

while [[ $# -gt 0 ]]; do
  case "$1" in
    --no-2fa) TWOFA=0 ;;
    --pin) PIN="${2:-}"; shift ;;
    --port) PORT="${2:-}"; shift ;;
    --auto-consent) AUTO_CONSENT=1 ;;
    --uninstall) UNINSTALL=1 ;;
    --purge) PURGE=1 ;;
    -h|--help) sed -n '2,15p' "$0"; exit 0 ;;
    *) echo "Unknown option: $1" >&2; exit 2 ;;
  esac
  shift
done

if ! [[ "$PORT" =~ ^[0-9]{1,5}$ ]] || (( 10#$PORT < 1 || 10#$PORT > 65535 )); then
  echo "Invalid --port '$PORT'." >&2; exit 2
fi
PORT=$((10#$PORT))

if [[ $EUID -ne 0 ]]; then
  if [[ -n "${BASH_SOURCE[0]:-}" && -f "${BASH_SOURCE[0]}" ]] && command -v sudo >/dev/null 2>&1; then exec sudo -H bash "${BASH_SOURCE[0]}" "${ORIG_ARGS[@]}"; fi
  echo "Please run as root (sudo)." >&2; exit 1
fi

say() { printf '\033[1;36m==>\033[0m %s\n' "$*"; }

# ---------------- uninstall ----------------
if [[ $UNINSTALL -eq 1 ]]; then
  say "Removing Home RMS agent"
  systemctl disable --now "$UNIT" 2>/dev/null || true
  rm -f "$UNIT_PATH"
  systemctl daemon-reload
  rm -rf "$PREFIX"
  if [[ $PURGE -eq 1 ]]; then
    rm -f "$DEFAULTS"
    rm -rf /root/.local/share/HomeRMS /root/.config/HomeRMS
    say "Pins, 2FA secret and certificates deleted."
  else
    say "Kept pins / 2FA secret in /root/.local/share/HomeRMS (use --purge to delete)."
  fi
  exit 0
fi

# ---------------- locate (or download + verify) the package ----------------
SRC=""
# Piped (curl ... | sudo bash): no script file, so never look for a package in the current directory.
if [[ -n "${BASH_SOURCE[0]:-}" && -f "${BASH_SOURCE[0]}" ]]; then
  SRC="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
fi
TMP=""
cleanup() { if [[ -n "$TMP" ]]; then rm -rf "$TMP"; fi; }
trap cleanup EXIT

if [[ -z "$SRC" || ! -f "$SRC/HomeRmsAgent" ]]; then
  case "$(uname -m)" in
    x86_64|amd64) ARCH="x64" ;;
    aarch64|arm64) ARCH="arm64" ;;
    armv7l|armv7*) ARCH="arm" ;;
    *) echo "Unsupported CPU architecture: $(uname -m)" >&2; exit 1 ;;
  esac
  ASSET="HomeRmsAgent-linux-$ARCH.tar.gz"
  TMP="$(mktemp -d)"
  say "Downloading $ASSET and checksums.sha256 from the latest $REPO release"
  BASE="https://github.com/$REPO/releases/latest/download"
  curl -fsSL "$BASE/$ASSET" -o "$TMP/$ASSET"
  curl -fsSL "$BASE/checksums.sha256" -o "$TMP/checksums.sha256"
  say "Verifying SHA-256"
  ( cd "$TMP" && grep -E "^[0-9a-fA-F]{64}  $ASSET\$" checksums.sha256 > want.sha256 && sha256sum -c --strict want.sha256 ) \
    || { echo "Checksum verification FAILED for $ASSET; nothing was installed." >&2; exit 1; }
  mkdir "$TMP/pkg"
  tar -xzf "$TMP/$ASSET" -C "$TMP/pkg"
  SRC="$TMP/pkg"
  [[ -f "$SRC/HomeRmsAgent" ]] || { echo "Package does not contain HomeRmsAgent." >&2; exit 1; }
fi

# ---------------- install files ----------------
if systemctl is-active --quiet "$UNIT" 2>/dev/null; then
  say "Stopping the running agent"
  systemctl stop "$UNIT"
fi

say "Installing to $PREFIX"
install -d -m 0755 "$PREFIX"
for f in "$SRC"/*; do
  name="$(basename "$f")"
  case "$name" in
    *.pdb|install-linux-agent.sh|homerms-agent.service) continue ;;
  esac
  if [[ -d "$f" ]]; then cp -a "$f" "$PREFIX/"; else install -m 0644 "$f" "$PREFIX/$name"; fi
done
install -m 0755 "$SRC/HomeRmsAgent" "$PREFIX/HomeRmsAgent"
[[ -f "$SRC/run-agent.sh" ]] && chmod 0755 "$PREFIX/run-agent.sh"
if [[ -n "${BASH_SOURCE[0]:-}" && -f "${BASH_SOURCE[0]}" ]]; then install -m 0755 "${BASH_SOURCE[0]}" "$PREFIX/install-linux-agent.sh" 2>/dev/null || true; fi
ln -sf "$PREFIX/HomeRmsAgent" /usr/local/bin/HomeRmsAgent

if [[ -f "$SRC/homerms-agent.service" ]]; then
  install -m 0644 "$SRC/homerms-agent.service" "$UNIT_PATH"
else
  echo "homerms-agent.service missing from the package." >&2; exit 1
fi

# ---------------- /etc/default/homerms-agent ----------------
if [[ ! -f "$DEFAULTS" ]]; then
  ARGS="--port $PORT"
  [[ $AUTO_CONSENT -eq 1 ]] && ARGS="$ARGS --auto-consent"
  {
    echo "# Home RMS agent settings (read by $UNIT; restart the service after editing)."
    echo "HOMERMS_ARGS=\"$ARGS\""
  } > "$DEFAULTS"

  # A logged-in X11 desktop: let consent prompts, notices and screen capture reach it.
  DESK_USER="" DESK_DISPLAY=""
  for s in $(loginctl list-sessions --no-legend 2>/dev/null | awk '{print $1}'); do
    if [[ "$(loginctl show-session "$s" -p Type --value 2>/dev/null)" == "x11" &&
          "$(loginctl show-session "$s" -p Class --value 2>/dev/null)" == "user" ]]; then
      DESK_USER="$(loginctl show-session "$s" -p Name --value 2>/dev/null || true)"
      DESK_DISPLAY="$(loginctl show-session "$s" -p Display --value 2>/dev/null || true)"
      break
    fi
  done
  if [[ -n "$DESK_USER" && -n "$DESK_DISPLAY" ]]; then
    XAUTH=""
    for p in $(pgrep -u "$DESK_USER" 2>/dev/null); do
      XAUTH="$(tr '\0' '\n' < "/proc/$p/environ" 2>/dev/null | sed -n 's/^XAUTHORITY=//p' | head -n1 || true)"
      [[ -n "$XAUTH" ]] && break
    done
    [[ -z "$XAUTH" ]] && XAUTH="$(getent passwd "$DESK_USER" | cut -d: -f6)/.Xauthority"
    {
      echo "# Desktop session detected at install time ($DESK_USER on $DESK_DISPLAY)."
      echo "DISPLAY=$DESK_DISPLAY"
      echo "XAUTHORITY=$XAUTH"
      echo "HOMERMS_DESKTOP_USER=$DESK_USER"
    } >> "$DEFAULTS"
    say "Desktop session found: $DESK_USER on $DESK_DISPLAY (prompts / screen viewing enabled)"
    # Remote mouse / keyboard control needs xdotool (X11)
    if ! command -v xdotool >/dev/null 2>&1; then
      say "Installing xdotool (remote mouse / keyboard control)"
      if command -v apt-get >/dev/null 2>&1; then DEBIAN_FRONTEND=noninteractive apt-get install -y xdotool >/dev/null 2>&1 || true
      elif command -v dnf >/dev/null 2>&1; then dnf install -y xdotool >/dev/null 2>&1 || true
      elif command -v pacman >/dev/null 2>&1; then pacman -S --noconfirm xdotool >/dev/null 2>&1 || true
      elif command -v zypper >/dev/null 2>&1; then zypper -n install xdotool >/dev/null 2>&1 || true
      fi
      command -v xdotool >/dev/null 2>&1 || say "WARNING: xdotool missing: screen viewing works but remote control will not. Install it manually."
    fi
    # "Match my display" (full-screen viewer) resizes the screen with xrandr (+ cvt / gtf for new modes)
    if ! command -v xrandr >/dev/null 2>&1 || { ! command -v cvt >/dev/null 2>&1 && ! command -v gtf >/dev/null 2>&1; }; then
      say "Installing x11-xserver-utils (xrandr: remote resolution matching)"
      if command -v apt-get >/dev/null 2>&1; then DEBIAN_FRONTEND=noninteractive apt-get install -y x11-xserver-utils >/dev/null 2>&1 || true
      elif command -v dnf >/dev/null 2>&1; then dnf install -y xrandr >/dev/null 2>&1 || true
      elif command -v pacman >/dev/null 2>&1; then pacman -S --noconfirm xorg-xrandr >/dev/null 2>&1 || true
      elif command -v zypper >/dev/null 2>&1; then zypper -n install xrandr >/dev/null 2>&1 || true
      fi
      command -v xrandr >/dev/null 2>&1 || say "NOTE: xrandr missing: the viewer will scale the picture instead of matching the resolution."
    fi
  else
    {
      echo "# Headless: no X11 desktop was logged in at install time. For a desktop, add e.g.:"
      echo "# DISPLAY=:0"
      echo "# XAUTHORITY=/home/<user>/.Xauthority"
      echo "# HOMERMS_DESKTOP_USER=<user>"
    } >> "$DEFAULTS"
  fi
  chmod 0644 "$DEFAULTS"
else
  say "Keeping existing $DEFAULTS"
fi

# ---------------- firewall ----------------
if command -v ufw >/dev/null 2>&1 && ufw status 2>/dev/null | grep -q "^Status: active"; then
  say "Opening ufw: $PORT/tcp (agent) and $DISCOVERY_PORT/udp (LAN discovery)"
  ufw allow "$PORT/tcp" comment 'Home RMS agent' >/dev/null
  ufw allow "$DISCOVERY_PORT/udp" comment 'Home RMS discovery' >/dev/null
elif command -v firewall-cmd >/dev/null 2>&1 && firewall-cmd --state >/dev/null 2>&1; then
  say "Opening firewalld: $PORT/tcp and $DISCOVERY_PORT/udp"
  firewall-cmd --permanent --add-port="$PORT/tcp" >/dev/null
  firewall-cmd --permanent --add-port="$DISCOVERY_PORT/udp" >/dev/null
  firewall-cmd --reload >/dev/null
else
  say "No active ufw / firewalld: nothing to open"
fi

# ---------------- pairing ----------------
AGENT="$PREFIX/HomeRmsAgent"
if [[ -n "$PIN" ]]; then
  "$AGENT" --pin "$PIN" --label "pinned by installer"
fi
if [[ $TWOFA -eq 1 ]]; then
  say "Enabling 2FA pairing"
  "$AGENT" --enable-2fa
fi

# ---------------- start ----------------
systemctl daemon-reload
systemctl enable "$UNIT" >/dev/null 2>&1
systemctl restart "$UNIT"
sleep 2
if systemctl is-active --quiet "$UNIT"; then
  say "homerms-agent is running"
else
  echo "The service did not start. Check: journalctl -u $UNIT -n 50" >&2
  exit 1
fi

IPS="$(hostname -I 2>/dev/null | tr ' ' '\n' | grep -E '^[0-9]+\.' | sed "s/\$/:$PORT/" | paste -sd ' ' - || true)"
[[ -n "$IPS" ]] || IPS="<this computer's IP>:$PORT"
cat <<EOF

Home RMS agent installed.
  Address(es) : $IPS
  Logs        : journalctl -u $UNIT -f
  Pins / 2FA  : sudo HomeRmsAgent --show-pins

Pair your controller:
  1. In the Home RMS controller add the address above (or use LAN discovery) and click Connect.
  2. When it asks for the 2FA code, enter the 6-digit code from your authenticator app
     (or run 'sudo HomeRmsAgent --pair-code' here and type that code).
  3. That controller is now pinned; no other controller can connect.

Manage: sudo HomeRmsAgent --revoke-sessions | --reset-pins | --help
EOF
