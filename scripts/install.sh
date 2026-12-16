#!/bin/bash
set -e

# SideHub Agent Installer for macOS/Linux
# Requires: Node.js (for PTY terminal support), installed by the script when missing or too old (see install_nodejs)
#
# Usage: curl -fsSL https://api.sidehub.io/agent/install.sh | SIDEHUB_SETUP_TOKEN=<token> bash -s -- [version]
#   SIDEHUB_SETUP_TOKEN (or --token <token>, visible in ps)  run from the project folder: after installing,
#   configure this folder for the agent and start it
#   --allow-root  configure and start it even as root, without asking (the backend then controls the machine)
#                 As root without it, the script asks in the terminal: a dedicated user (SIDEHUB_AGENT_USER, default
#                 sidehub, Linux) or root. No terminal to ask in (cloud-init, CI): refused, as the agent does.
#   Where: /usr/local when this account can write there (root, Homebrew's /usr/local), otherwise ~/.local, without
#   sudo: the agent runs as this account and replaces its own install when it updates from SideHub, which it cannot do
#   in a folder that belongs to root. An earlier install there, made through sudo, is moved to ~/.local (its services
#   point to the new one, the agents restart on it, the old folder is removed through sudo).
#   --user        install in ~/.local, even when /usr/local is writable
#   --system      install in /usr/local, through sudo when it isn't writable (the agent then updates from its machine)
#   --restart     restart this machine's agents on the installed version at the end (`sidehub-agent restart --all -d`)
#   --no-node     never install Node.js: stop with the instructions when it is missing or too old
#                 (also SIDEHUB_INSTALL_NODE=0)
#
#   SIDEHUB_INSTALL_DIR  install folder (default /usr/local/lib/sidehub-agent or ~/.local/lib/sidehub-agent, see above);
#   an existing folder is only replaced if it holds a previous agent install
#   SIDEHUB_BIN_DIR      where the sidehub-agent and sidehub-cli links go (default /usr/local/bin or ~/.local/bin)
#
# The archive is checked against the release's checksums.sha256, downloaded from GitHub Releases
# (SIDEHUB_GITHUB_REPO, default vincentaugerot/side_hub_agent); a missing or mismatching checksum aborts the install.
# checksums.sha256 itself must carry a valid signature (checksums.sha256.sig) from the release key below:
# write access to the GitHub release alone is not enough to ship a tampered archive.

# Downloads live under /agent at the API host root (REST routes are under /api): accept either form
SIDEHUB_API="${SIDEHUB_API:-https://api.sidehub.io}"
SIDEHUB_API="${SIDEHUB_API%/}"
SIDEHUB_API="${SIDEHUB_API%/api}"
# Checksums come straight from GitHub Releases, not through the SideHub API that hands out the archive (a redirect
# to the release asset):
# a compromised API cannot hand out both a tampered archive and a matching checksum.
GITHUB_REPO="${SIDEHUB_GITHUB_REPO:-vincentaugerot/side_hub_agent}"
# Resolved by resolve_install_target: system-wide, or in the user's home
SYSTEM_LIB_DIR="/usr/local/lib/sidehub-agent"
SYSTEM_BIN_DIR="/usr/local/bin"
INSTALL_DIR=""
BIN_DIR=""
BIN_LINK=""
CLI_BIN_LINK=""
SUDO=""
# An earlier install in SYSTEM_LIB_DIR this account cannot replace, moved to ~/.local (see find_root_owned_install)
OLD_INSTALL_DIR=""
# Written in every install folder: proves a folder is ours before it is wiped on reinstall
INSTALL_MARKER=".sidehub-agent-install"
PROJECT_DIR="$(pwd)"
# The user the agent runs as when the script, run as root, is told to give it one (Linux)
AGENT_USER="${SIDEHUB_AGENT_USER:-sidehub}"
USER_PATH="$PATH"
# pty-helper's node-pty needs it (the onboarding asks for it too)
MIN_NODE_MAJOR=18
# Installed when Node.js is missing or older than MIN_NODE_MAJOR: the latest release of this LTS line, official
# archive from nodejs.org (the line the release CI builds pty-helper with), checked against its SHASUMS256.txt
NODE_LTS_MAJOR=22
NODE_DIST="https://nodejs.org/dist"
# Set by detect_nodejs: the version found when it is too old, empty when Node.js is missing
NODE_FOUND_VERSION=""

# Release signing key (RSA, PKCS#1 v1.5 / SHA-256 over checksums.sha256), the private half is the
# RELEASE_SIGNING_KEY secret of the release workflow. Keep in sync with install.ps1 (ReleaseSigningKeyTests).
RELEASE_SIGNING_PUBKEY='-----BEGIN PUBLIC KEY-----
MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEAt9EUPG9pOyOv9va4UK8v
I4mJA4nPN7GUiE+Cj7aek6OI3WSl1ma5Bdp7rPYj/aYX+XiM4FMGbzqpLwiYauZz
Cr4Xlf4Nka/3AKzvl7PorFXCnj1Y5aSw5A5t7loAPEwC6SIQoCvSFmMnDUcbOKje
t/jhe2aHFk8AoKIhtD1OPP1fYunv9+pmFNYV3RaoTW4KqIvKviJlPOYiJF+eFu1k
2yXQt9js+hzOBztXIlm3FKR9Te/mzEEbdrZo0SCh4r51yxR/n2Gn4SDlHBqSGxrH
NqGSMmXNdqsyQuzb6Pu6fYIweRD7gW4gd7bLRDe7bFXHEI2VGlT+5hUEaAfl8Fbo
oLPHu2P7i+UkiPrDzcehNCQ0LQyyyNEZIxEL63zHWCEsmiXBoRXpaJg94i1Y1Zzm
nh4Q2DlpTCeVzgUGqgLGUaR4CiJdJRnFQlB+9Rm9UsRIJV5RihAW4R/fEGvBX2Nv
0WKMxs9stdwcYmYrk19LJGLlFfpL9c5t9TF0KDB2SiIVAgMBAAE=
-----END PUBLIC KEY-----'
# Releases published before signing: installed on the checksum alone (with a warning). Any later release
# without a signature is refused, so deleting checksums.sha256.sig does not downgrade the check.
LAST_UNSIGNED_VERSION="1.0.61"
# First release whose archive bundles pty-helper's node_modules (npm ci from the lockfile, in the CI).
# Older ones need `npm install` from the registry at install time, running package scripts: refused.
MIN_VERSION="1.0.59"
# From this release `sidehub-agent setup` reports its own failure, with the error it printed
SETUP_REPORTS_VERSION="1.0.95"

# Failure reports: with a token, a failed install tells SideHub why (POST /api/agent/diagnostics), so a stuck
# account shows the cause in SideHub. Only the first 16 characters of the token, the stage that failed and a short
# detail without user paths, the version being installed and the platform are sent (see README "Failure reports").
FAIL_REASON="install-failed"
FAIL_DETAIL=""
TOKEN=""
TAG=""
TMP_DIR=""

# The stage being run: what is reported if the script exits with an error from here on
stage() { FAIL_REASON="$1"; FAIL_DETAIL="$2"; }

json_escape() { printf '%s' "$1" | tr -d '\000-\037' | sed 's/\\/\\\\/g; s/"/\\"/g'; }

report_failure() {
    [ -n "$FAIL_REASON" ] && [ "${#TOKEN}" -ge 16 ] || return 0
    command -v curl > /dev/null 2>&1 || return 0
    local body
    body=$(printf '{"tokenPrefix":"%s","reason":"%s","detail":"%s","agentVersion":"%s","os":"%s"}' \
        "$(json_escape "${TOKEN:0:16}")" "$(json_escape "$FAIL_REASON")" "$(json_escape "$FAIL_DETAIL")" \
        "$(json_escape "install.sh${TAG:+ $TAG}")" "$(json_escape "$(uname -s | tr '[:upper:]' '[:lower:]')-$(uname -m)")")
    # Best-effort and bounded: never hold the user's terminal, never fail the script a second time
    curl -fsS -m 5 -X POST -H 'Content-Type: application/json' --data "$body" \
        "${SIDEHUB_API}/api/agent/diagnostics" > /dev/null 2>&1 || true
}

# The install started (same token prefix and platform as a failure report, nothing else): an account whose agent never
# connects either never ran the command or failed on the way. In the background and bounded: never holds the install.
report_started() {
    [ "${#TOKEN}" -ge 16 ] && command -v curl > /dev/null 2>&1 || return 0
    local body
    body=$(printf '{"tokenPrefix":"%s","os":"%s"}' "$(json_escape "${TOKEN:0:16}")" \
        "$(json_escape "$(uname -s | tr '[:upper:]' '[:lower:]')-$(uname -m)")")
    curl -fsS -m 5 -X POST -H 'Content-Type: application/json' --data "$body" \
        "${SIDEHUB_API}/api/agent/install-started" < /dev/null > /dev/null 2>&1 &
}

on_exit() {
    local code=$?
    [ -n "$TMP_DIR" ] && rm -rf "$TMP_DIR"
    [ "$code" -ne 0 ] && report_failure
    exit "$code"
}
trap on_exit EXIT

# Succeeds if version $1 > version $2 (dotted numbers, e.g. 1.0.61)
version_gt() {
    local IFS=.
    local -a a=($1) b=($2)
    local i x y
    for i in 0 1 2 3; do
        x=$((10#${a[i]:-0})); y=$((10#${b[i]:-0}))
        [ "$x" -gt "$y" ] && return 0
        [ "$x" -lt "$y" ] && return 1
    done
    return 1
}

# Check Node.js, and its version: pty-helper does not start on an older one.
# Returns 0 when a recent enough one is on the PATH, 1 when it is missing, 2 when it is too old (NODE_FOUND_VERSION).
detect_nodejs() {
    NODE_FOUND_VERSION=""
    command -v node &> /dev/null || return 1
    local version major
    version=$(node --version 2>/dev/null || true)
    major="${version#v}"
    major="${major%%.*}"
    if ! [[ "$major" =~ ^[0-9]+$ ]] || [ "$major" -lt "$MIN_NODE_MAJOR" ]; then
        NODE_FOUND_VERSION="${version:-(unknown version)}"
        return 2
    fi
    echo "✓ Node.js $version found"
}

# Stop on a missing or too old Node.js that the script does not install (--no-node, or install_nodejs gave up).
# $1: the detail reported to SideHub, by default what was found.
nodejs_required() {
    FAIL_REASON="install-node-missing"
    if [ -z "$NODE_FOUND_VERSION" ]; then
        FAIL_DETAIL="${1:-node not found in PATH}"
        echo "❌ Node.js is required but not installed."
        echo "   Install Node.js ${MIN_NODE_MAJOR} or later from https://nodejs.org or via your package manager."
    else
        FAIL_DETAIL="${1:-node $NODE_FOUND_VERSION found, ${MIN_NODE_MAJOR} or later required}"
        echo "❌ Node.js $NODE_FOUND_VERSION is too old: SideHub Agent needs Node.js ${MIN_NODE_MAJOR} or later."
        echo "   Update it from https://nodejs.org, via your package manager or nvm (nvm install --lts)."
    fi
    exit 1
}

# Install Node.js ${NODE_LTS_MAJOR} (latest release of the line) from nodejs.org, next to the agent:
# <lib>/nodejs/node-v<version>-<platform> (/usr/local/lib/nodejs, ~/.local/lib/nodejs with --user), with node, npm
# and npx linked into BIN_DIR. A fresh machine (a new VPS) has no Node.js, and the distribution's package can be too
# old (Ubuntu 22.04 ships Node.js 12). Never replaces a node, npm or npx of BIN_DIR that it did not link itself.
install_nodejs() {
    local platform="$1"
    local node_platform="${platform/#osx/darwin}"
    local node_root
    node_root="$(dirname "$INSTALL_DIR")/nodejs"

    # The official archives are built against glibc: they don't run on Alpine (musl)
    if [ -f /etc/alpine-release ] || { command -v ldd &> /dev/null && ldd --version 2>&1 | grep -qi musl; }; then
        echo "ℹ️  This script can't install Node.js on a musl system (Alpine): apk add nodejs"
        nodejs_required "node missing or too old, not installed on musl"
    fi

    local tool target
    for tool in node npm npx; do
        [ -e "$BIN_DIR/$tool" ] || [ -L "$BIN_DIR/$tool" ] || continue
        target=$(readlink "$BIN_DIR/$tool" 2> /dev/null || true)
        case "$target" in
            "$node_root"/*) ;;
            *)
                echo "ℹ️  $BIN_DIR/$tool was not installed by this script: it is left as it is."
                nodejs_required "node missing or too old, $BIN_DIR/$tool belongs to another install"
                ;;
        esac
    done

    if [ -z "$NODE_FOUND_VERSION" ]; then
        echo "📦 Node.js is missing: installing Node.js ${NODE_LTS_MAJOR} (LTS) from nodejs.org..."
    else
        echo "📦 Node.js $NODE_FOUND_VERSION is too old: installing Node.js ${NODE_LTS_MAJOR} (LTS) from nodejs.org..."
    fi

    local base="${NODE_DIST}/latest-v${NODE_LTS_MAJOR}.x"
    local sums="$TMP_DIR/node-SHASUMS256.txt"
    if ! curl -fsSL "$base/SHASUMS256.txt" -o "$sums"; then
        echo "❌ Unable to download $base/SHASUMS256.txt"
        nodejs_required "Node.js ${NODE_LTS_MAJOR} download from nodejs.org failed"
    fi
    # "<hash>  node-v22.x.y-linux-arm64.tar.gz": the line of this platform's archive
    local expected="" name=""
    read -r expected name < <(awk -v suffix="-${node_platform}.tar.gz" \
        'substr($2, length($2) - length(suffix) + 1) == suffix && $2 ~ /^node-v[0-9]+\.[0-9]+\.[0-9]+-/ { print tolower($1), $2; exit }' \
        "$sums") || true
    local version="${name#node-}"
    version="${version%-"${node_platform}".tar.gz}"
    if [ -z "$name" ] || ! [[ "$version" =~ ^v${NODE_LTS_MAJOR}\.[0-9]+\.[0-9]+$ ]] || ! [[ "$expected" =~ ^[0-9a-f]{64}$ ]]; then
        echo "❌ No Node.js ${NODE_LTS_MAJOR} archive for ${node_platform} in $base/SHASUMS256.txt"
        nodejs_required "no Node.js ${NODE_LTS_MAJOR} archive for ${node_platform} on nodejs.org"
    fi

    local archive="$TMP_DIR/$name"
    if ! curl -fsSL "$base/$name" -o "$archive"; then
        echo "❌ Unable to download $base/$name"
        nodejs_required "Node.js $version download from nodejs.org failed"
    fi
    local actual=""
    if ! actual=$(sha256_of "$archive") || [ "$actual" != "$expected" ]; then
        echo "❌ Checksum mismatch for $name: expected $expected, got ${actual:-nothing (sha256sum or shasum missing)}"
        nodejs_required "Node.js $version archive checksum invalid"
    fi
    echo "✓ SHA256 checksum verified ($name)"

    local dir_name="node-${version}-${node_platform}"
    local extract_dir="$TMP_DIR/node"
    mkdir -p "$extract_dir"
    if ! tar -xzf "$archive" -C "$extract_dir"; then
        nodejs_required "Node.js $version extraction failed"
    fi
    # Before anything is copied: a system with too old libraries (glibc) can't run it
    if ! "$extract_dir/$dir_name/bin/node" --version > /dev/null 2>&1; then
        echo "❌ Node.js $version doesn't run on this machine (system libraries too old?)."
        nodejs_required "Node.js $version doesn't run on this machine"
    fi

    stage install-permission-denied "couldn't write Node.js to $node_root or its links to $BIN_DIR"
    $SUDO mkdir -p "$node_root" "$BIN_DIR"
    $SUDO rm -rf "${node_root:?}/${dir_name:?}"
    $SUDO cp -R "$extract_dir/$dir_name" "$node_root/"
    for tool in node npm npx; do
        $SUDO rm -f "${BIN_DIR:?}/${tool:?}"
        $SUDO ln -s "$node_root/$dir_name/bin/$tool" "$BIN_DIR/$tool"
    done
    # `npm i -g <a coding CLI>` (what setup suggests next) links it in BIN_DIR, next to npm: by default npm uses its own
    # versioned folder, which is on nobody's PATH. This is npm's built-in configuration: a ~/.npmrc still wins.
    # Its update notice is off: `npm i -g npm` would refuse to replace the link made above.
    case "$BIN_DIR" in
        */bin)
            printf 'prefix=%s\nupdate-notifier=false\n' "${BIN_DIR%/bin}" \
                | $SUDO tee "$node_root/$dir_name/lib/node_modules/npm/npmrc" > /dev/null ;;
    esac
    echo "✓ Node.js $version installed in $node_root/$dir_name (node, npm and npx linked in $BIN_DIR)"

    # This shell, and the agent that setup starts from it, find it even when BIN_DIR is not on the PATH yet
    case ":$PATH:" in
        *":$BIN_DIR:"*) ;;
        *) export PATH="$BIN_DIR:$PATH" ;;
    esac
    hash -r
    local resolved
    resolved=$(command -v node || true)
    if [ "$resolved" != "$BIN_DIR/node" ]; then
        FAIL_REASON="install-node-missing"
        FAIL_DETAIL="Node.js $version installed in $BIN_DIR, but an older node comes first in PATH"
        echo "❌ Node.js $version is installed, but $resolved comes first in your PATH and is too old."
        echo "   Remove or update it (or put $BIN_DIR first in your PATH), then run the command again."
        exit 1
    fi
}

# Detect platform. Prints "<os>-<arch>"; errors go to stderr, since stdout is captured by the caller.
detect_platform() {
    local os arch
    os=$(uname -s | tr '[:upper:]' '[:lower:]')
    arch=$(uname -m)

    case "$os" in
        darwin) os="osx" ;;
        linux) os="linux" ;;
        *) echo "❌ Unsupported OS: $os (SideHub Agent runs on Linux, macOS and Windows)" >&2; return 1 ;;
    esac

    case "$arch" in
        x86_64|amd64) arch="x64" ;;
        arm64|aarch64) arch="arm64" ;;
        *) echo "❌ Unsupported architecture: $arch (x64 and arm64 only)" >&2; return 1 ;;
    esac

    echo "${os}-${arch}"
}

# Whether the current user can create $1: the nearest existing folder on its path is writable
can_create() {
    local dir="$1"
    while [ ! -e "$dir" ]; do dir=$(dirname "$dir"); done
    [ -w "$dir" ]
}

# Whether sudo can be used: asks for the password now (through the terminal, even under `curl | bash`), before the
# download, rather than failing at the copy. Fails for an account not allowed to use sudo (a standard account on a
# managed Mac), a wrong password, or no terminal to ask it in.
sudo_usable() {
    sudo -n true 2> /dev/null && return 0
    echo "🔐 $INSTALL_DIR isn't writable: sudo asks for your password."
    sudo -v
}

# <where>: empty (the default), user or system. The default is /usr/local when this account can write there, otherwise
# ~/.local: never through sudo, since the agent runs as this account and could not replace an install that belongs to
# root when it updates from SideHub. sudo only with --system, or for a folder set by SIDEHUB_INSTALL_DIR / _BIN_DIR.
resolve_install_target() {
    local where="$1"
    local default_lib="$SYSTEM_LIB_DIR" default_bin="$SYSTEM_BIN_DIR"
    if [ "$where" = "user" ]; then
        default_lib="$HOME/.local/lib/sidehub-agent"
        default_bin="$HOME/.local/bin"
    fi
    INSTALL_DIR="${SIDEHUB_INSTALL_DIR:-$default_lib}"
    BIN_DIR="${SIDEHUB_BIN_DIR:-$default_bin}"

    SUDO=""
    if ! can_create "$INSTALL_DIR" || ! can_create "$BIN_DIR"; then
        if [ -z "$where" ] && [ -z "${SIDEHUB_INSTALL_DIR:-}" ] && [ -z "${SIDEHUB_BIN_DIR:-}" ]; then
            resolve_install_target user
            return
        fi
        if command -v sudo &> /dev/null && sudo_usable; then
            SUDO="sudo"
        else
            echo "❌ Can't write to $INSTALL_DIR or $BIN_DIR, and sudo isn't available to this account."
            echo "   Install in your home folder instead: leave out --system, SIDEHUB_INSTALL_DIR and SIDEHUB_BIN_DIR."
            return 1
        fi
    fi
    BIN_LINK="$BIN_DIR/sidehub-agent"
    CLI_BIN_LINK="$BIN_DIR/sidehub-cli"
}

# An earlier install in /usr/local that this account cannot replace (made through sudo, when that was the default),
# while this one goes to ~/.local: it is moved there (move_from_old_install). Its links in /usr/local/bin would also
# come first in the PATH of many shells.
find_root_owned_install() {
    [ "$INSTALL_DIR" = "$HOME/.local/lib/sidehub-agent" ] || return 0
    [ -d "$SYSTEM_LIB_DIR" ] && [ ! -L "$SYSTEM_LIB_DIR" ] && [ ! -w "$SYSTEM_LIB_DIR" ] || return 0
    if [ -f "$SYSTEM_LIB_DIR/$INSTALL_MARKER" ] || { [ -f "$SYSTEM_LIB_DIR/sidehub-agent" ] && [ -d "$SYSTEM_LIB_DIR/pty-helper" ]; }; then
        OLD_INSTALL_DIR="$SYSTEM_LIB_DIR"
    fi
}

# Once this install is in place: the services and the boot entry start the former executable, point them to this one
# (their agents restart on it); then every agent restarts on it, since the old folder goes away.
move_from_old_install() {
    echo ""
    echo "🔁 Moving the agent out of $OLD_INSTALL_DIR (it belongs to root, so the agent couldn't update itself from SideHub)..."
    if ! "$BIN_LINK" service refresh; then
        echo "⚠️  A service still starts the former executable: run sidehub-agent service install again in its folder."
    fi
    "$BIN_LINK" restart --all -d || echo "⚠️  Not every agent restarted: see above (sidehub-agent status --all)."
}

# The old folder and its links in /usr/local/bin, through sudo, once no agent runs from it any more (another account's
# agent may still use it: then it stays).
remove_old_install() {
    local links=() link
    for link in "$SYSTEM_BIN_DIR/sidehub-agent" "$SYSTEM_BIN_DIR/sidehub-cli"; do
        if [ -L "$link" ]; then
            case "$(readlink "$link")" in "$OLD_INSTALL_DIR"/*) links+=("$link") ;; esac
        fi
    done
    local command="sudo rm -rf $OLD_INSTALL_DIR${links[*]:+ ${links[*]}}" i
    # The agents just restarted: give the old processes a few seconds to exit
    for i in 1 2 3 4 5 6 7 8 9 10; do
        pgrep -f "^$OLD_INSTALL_DIR/" > /dev/null 2>&1 || break
        sleep 1
    done
    if pgrep -f "^$OLD_INSTALL_DIR/" > /dev/null 2>&1; then
        echo "⚠️  An agent still runs from $OLD_INSTALL_DIR (another account?): left in place. Once it is moved too:"
        echo "     $command"
        return
    fi
    # A service still starting the old executable (service refresh failed or didn't run) runs no agent either, so
    # pgrep sees nothing: removing the folder would leave it failing every 5 s, and the agent offline
    local still_named
    still_named=$(grep -l -F "$OLD_INSTALL_DIR/" \
        "${XDG_CONFIG_HOME:-$HOME/.config}"/systemd/user/sidehub-agent-*.service \
        "$HOME"/Library/LaunchAgents/io.sidehub.agent.*.plist 2> /dev/null || true)
    if [ -n "$still_named" ]; then
        echo "⚠️  These services still start the agent from $OLD_INSTALL_DIR, so it stays in place:"
        printf '     %s\n' $still_named
        echo "   Point them to the new install with: $BIN_LINK service refresh"
        echo "   then remove the old one: $command"
        return
    fi
    if command -v sudo &> /dev/null && { sudo -n true 2> /dev/null || { can_ask && echo "🔐 Removing the old install: sudo asks for your password." && sudo -v; }; } \
        && sudo rm -rf "$OLD_INSTALL_DIR" && { [ ${#links[@]} -eq 0 ] || sudo rm -f "${links[@]}"; }; then
        echo "✓ Old install removed from $OLD_INSTALL_DIR"
    else
        echo "⚠️  The old install stays in $OLD_INSTALL_DIR: remove it, its links come first in some PATHs:"
        echo "     $command"
    fi
}

# The last line of the install: the terminal it ran in keeps its old PATH, so the commands it just showed
# (sidehub-agent, and npm when this script installed it) would answer "command not found" there.
this_terminal_hint() {
    case ":$USER_PATH:" in *":$BIN_DIR:"*) return ;; esac
    echo ""
    echo "👉 To use these commands in this terminal, run first (a new terminal doesn't need it):"
    echo "     export PATH=\"$BIN_DIR:\$PATH\""
}

# ~/.local/bin is not on every PATH (macOS, zsh): add it to the shell's startup file, once
add_bin_dir_to_path() {
    case ":$USER_PATH:" in *":$BIN_DIR:"*) return ;; esac
    local rc="" read_at_start=()
    case "$(basename "${SHELL:-}")" in
        zsh) rc="$HOME/.zshrc"; read_at_start=("$HOME/.zshrc" "$HOME/.zprofile") ;;
        bash)
            if [ "$(uname -s)" = "Darwin" ]; then rc="$HOME/.bash_profile"; else rc="$HOME/.bashrc"; fi
            read_at_start=("$HOME/.bashrc" "$HOME/.bash_profile" "$HOME/.profile") ;;
    esac
    if [ "$BIN_DIR" = "$HOME/.local/bin" ] && [ -n "$rc" ]; then
        # Already there: Debian and Ubuntu's ~/.profile add it at login once it exists, Fedora's ~/.bashrc always
        if grep -qs '\.local/bin' "${read_at_start[@]}"; then
            echo "ℹ️  $BIN_DIR is on the PATH of new terminals: open one to use sidehub-agent."
            echo ""
            return
        fi
        if printf '\n# SideHub agent\nexport PATH="$HOME/.local/bin:$PATH"\n' >> "$rc" 2> /dev/null; then
            echo "✓ $BIN_DIR added to the PATH in $rc: open a new terminal to use sidehub-agent."
            echo ""
            return
        fi
    fi
    echo "⚠️  $BIN_DIR is not in your PATH: add it to use sidehub-agent from any folder, e.g."
    echo "     echo 'export PATH=\"$BIN_DIR:\$PATH\"' >> ~/.bashrc   (or ~/.zshrc), then open a new terminal"
    echo ""
}

# Resolve the latest release tag from GitHub (redirect of /releases/latest to /releases/tag/<tag>)
resolve_latest_tag() {
    local effective
    effective=$(curl -fsSL -o /dev/null -w '%{url_effective}' "https://github.com/${GITHUB_REPO}/releases/latest") || return 1
    local tag="${effective##*/}"
    case "$tag" in
        v[0-9]*) echo "$tag" ;;
        *) return 1 ;;
    esac
}

sha256_of() {
    if command -v sha256sum &> /dev/null; then
        sha256sum "$1" | awk '{print $1}'
    elif command -v shasum &> /dev/null; then
        shasum -a 256 "$1" | awk '{print $1}'
    else
        return 1
    fi
}

# Verify checksums.sha256 against its detached signature with the embedded release key
verify_signature() {
    local checksums_file="$1" tag="$2" tmp_dir="$3"
    local sig_file="$tmp_dir/checksums.sha256.sig" pubkey_file="$tmp_dir/release-signing-key.pem"
    local sig_url="https://github.com/${GITHUB_REPO}/releases/download/${tag}/checksums.sha256.sig"

    local status
    status=$(curl -sSL -o "$sig_file" -w '%{http_code}' "$sig_url") || status="000"
    if [ "$status" = "404" ] && ! version_gt "${tag#v}" "$LAST_UNSIGNED_VERSION"; then
        echo "⚠️  $tag predates signed releases: only the SHA256 checksum is verified."
        return 0
    fi
    if [ "$status" != "200" ]; then
        echo "❌ Checksums signature not found ($sig_url, HTTP $status)"
        return 1
    fi

    if ! command -v openssl &> /dev/null; then
        echo "❌ openssl is required to verify the release signature"
        return 1
    fi
    printf '%s\n' "$RELEASE_SIGNING_PUBKEY" > "$pubkey_file"
    if ! openssl dgst -sha256 -verify "$pubkey_file" -signature "$sig_file" "$checksums_file" > /dev/null 2>&1; then
        echo "❌ Invalid signature for checksums.sha256 ($tag): release not published by SideHub"
        return 1
    fi
    echo "✓ Release signature verified ($tag)"
}

# Refuse to wipe a folder that is not a previous agent install (a mistyped SIDEHUB_INSTALL_DIR, /usr/local/lib…)
check_install_dir() {
    case "$INSTALL_DIR" in
        /*) ;;
        *) echo "❌ The install folder must be an absolute path: $INSTALL_DIR"; return 1 ;;
    esac
    case "$INSTALL_DIR" in
        */../*|*/..|*/./*|*/.) echo "❌ The install folder must not contain . or ..: $INSTALL_DIR"; return 1 ;;
    esac
    [ -e "$INSTALL_DIR" ] || return 0
    if [ -L "$INSTALL_DIR" ] || [ ! -d "$INSTALL_DIR" ]; then
        echo "❌ $INSTALL_DIR exists and is not a folder"
        return 1
    fi
    # Empty, ours (marker), or an install from before the marker (agent binary + pty-helper)
    if [ -z "$(ls -A "$INSTALL_DIR")" ] || [ -f "$INSTALL_DIR/$INSTALL_MARKER" ] \
        || { [ -f "$INSTALL_DIR/sidehub-agent" ] && [ -d "$INSTALL_DIR/pty-helper" ]; }; then
        return 0
    fi
    echo "❌ $INSTALL_DIR is not empty and holds no SideHub Agent install: aborting."
    echo "   Pick another folder (SIDEHUB_INSTALL_DIR) or empty it yourself."
    return 1
}

# Verify the archive against the release's checksums.sha256; any failure aborts the install
verify_checksum() {
    local archive_file="$1" asset_name="$2" tag="$3" tmp_dir="$4"
    local checksums_file="$tmp_dir/checksums.sha256"
    local checksums_url="https://github.com/${GITHUB_REPO}/releases/download/${tag}/checksums.sha256"

    stage install-download-failed "checksums.sha256 download from GitHub failed ($tag)"
    if ! curl -fsSL "$checksums_url" -o "$checksums_file"; then
        echo "❌ Unable to download the checksums from $checksums_url"
        return 1
    fi

    stage install-verification-failed "release signature or archive checksum invalid ($tag)"
    verify_signature "$checksums_file" "$tag" "$tmp_dir" || return 1

    # sha256sum format: "<hash>  <name>" (or "<hash> *<name>" in binary mode)
    local expected
    expected=$(awk -v name="$asset_name" '{ f = $2; sub(/^\*/, "", f); if (f == name) { print tolower($1); exit } }' "$checksums_file")
    if [ -z "$expected" ]; then
        echo "❌ No checksum for $asset_name in checksums.sha256 ($tag)"
        return 1
    fi

    local actual
    if ! actual=$(sha256_of "$archive_file"); then
        echo "❌ sha256sum or shasum is required to verify the archive"
        return 1
    fi

    if [ "$actual" != "$expected" ]; then
        echo "❌ Checksum mismatch for $asset_name: expected $expected, got $actual"
        return 1
    fi

    echo "✓ SHA256 checksum verified ($asset_name, $tag)"
}

# Whether questions can be asked: a terminal to read the answer from, even under `curl | bash` (stdin is the script)
can_ask() {
    { : < /dev/tty; } 2> /dev/null
}

# ask <question> <default>: the answer typed in the terminal, the default on Enter
ask() {
    local answer=""
    printf '%s' "$1" > /dev/tty
    IFS= read -r answer < /dev/tty || answer=""
    printf '%s' "${answer:-$2}"
}

# Whether this machine can give the agent a user of its own: Linux with useradd (macOS: by hand)
can_create_agent_user() {
    [ "$(uname -s)" = "Linux" ] && command -v useradd > /dev/null 2>&1 && command -v su > /dev/null 2>&1
}

# As root with a token: how should the agent run? Sets ROOT_CHOICE to user, root or cancel.
ROOT_CHOICE=""
choose_how_to_run_as_root() {
    echo ""
    echo "⚠️  You are root. SideHub drives the agent's terminals: as root, it controls this whole machine."
    echo "   How should the agent run?"
    if can_create_agent_user; then
        echo "     1) As the user \"$AGENT_USER\" (recommended): created if needed, with its own copy of this project"
        echo "     2) As root: I accept that SideHub controls this machine"
        echo "     3) Cancel"
        case "$(ask "   Your choice [1]: " 1)" in
            1) ROOT_CHOICE="user" ;;
            2) ROOT_CHOICE="root" ;;
            *) ROOT_CHOICE="cancel" ;;
        esac
    else
        echo "     1) As root: I accept that SideHub controls this machine"
        echo "     2) Cancel, to run it as another user"
        case "$(ask "   Your choice [2]: " 2)" in
            1) ROOT_CHOICE="root" ;;
            *) ROOT_CHOICE="cancel" ;;
        esac
    fi
}

# Runs a command as AGENT_USER, in a login shell (its PATH and HOME), with its systemd user session reachable
as_agent_user() {
    local uid
    uid=$(id -u "$AGENT_USER")
    su - "$AGENT_USER" -c "export XDG_RUNTIME_DIR=/run/user/$uid; $1"
}

# Gives the agent a user of its own: AGENT_USER (created when missing), started at boot without a login, with its own
# copy of the agent (so it can update itself) and of the project. Sets AGENT_HOME, AGENT_DIR, AGENT_BIN.
AGENT_HOME=""
AGENT_DIR=""
AGENT_BIN=""
prepare_agent_user() {
    case "$PROJECT_DIR" in
        /|"$HOME"|/home|/root)
            echo "❌ Run the command from the project folder: $PROJECT_DIR would be copied whole for $AGENT_USER."
            exit 1 ;;
    esac

    stage root-user-failed "couldn't create the user $AGENT_USER"
    if id "$AGENT_USER" > /dev/null 2>&1; then
        echo "✓ The user $AGENT_USER exists: the agent runs as it"
    else
        useradd -m -s /bin/bash "$AGENT_USER"
        # `npm i -g` without root: in its own ~/.local (npm's default prefix belongs to root)
        local home
        home=$(getent passwd "$AGENT_USER" | cut -d: -f6)
        if [ -d "$home" ] && [ ! -e "$home/.npmrc" ]; then
            printf 'prefix=%s/.local\n' "$home" > "$home/.npmrc"
            chown "$AGENT_USER:" "$home/.npmrc"
        fi
        echo "✓ User $AGENT_USER created"
    fi
    AGENT_HOME=$(getent passwd "$AGENT_USER" | cut -d: -f6)
    if [ -z "$AGENT_HOME" ] || [ ! -d "$AGENT_HOME" ]; then
        echo "❌ $AGENT_USER has no home folder: give it one (usermod -m -d /home/$AGENT_USER $AGENT_USER), then run the command again."
        exit 1
    fi
    if command -v loginctl > /dev/null 2>&1 && loginctl enable-linger "$AGENT_USER" 2> /dev/null; then
        echo "✓ Its services start at boot, without a login"
    fi

    # Its own copy of the agent: a system-wide install belongs to root, the agent could not update itself
    stage root-user-failed "couldn't copy the agent for $AGENT_USER"
    local lib="$AGENT_HOME/.local/lib/sidehub-agent" bin="$AGENT_HOME/.local/bin"
    rm -rf "$lib"
    mkdir -p "$lib" "$bin"
    cp -R "$INSTALL_DIR/." "$lib/"
    ln -sf "$lib/sidehub-agent" "$bin/sidehub-agent"
    [ -f "$lib/sidehub-cli" ] && ln -sf "$lib/sidehub-cli" "$bin/sidehub-cli"
    chown -R "$AGENT_USER:" "$AGENT_HOME/.local"
    AGENT_BIN="$bin/sidehub-agent"

    stage root-user-failed "couldn't copy the project for $AGENT_USER"
    AGENT_DIR="$AGENT_HOME/$(basename "$PROJECT_DIR")"
    if [ -e "$AGENT_DIR" ]; then
        if [ "$(stat -c %U "$AGENT_DIR")" != "$AGENT_USER" ]; then
            echo "❌ $AGENT_DIR exists and doesn't belong to $AGENT_USER: move it away, then run the command again."
            exit 1
        fi
        echo "✓ $AGENT_DIR exists: the agent works there, as it is"
    else
        echo "📁 Copying the project to $AGENT_DIR..."
        cp -a "$PROJECT_DIR" "$AGENT_DIR"
        # The configurations of root's agents (their tokens) stay with root
        rm -rf "$AGENT_DIR/.sidehub"
        chown -R "$AGENT_USER:" "$AGENT_DIR"
        echo "✓ Project copied to $AGENT_DIR (owned by $AGENT_USER)"
    fi
}

# The CLIs the agent drives, seen as AGENT_USER: offers to log in to the ones installed but logged out
check_agent_user_clis() {
    local found=""
    if as_agent_user "command -v claude" > /dev/null 2>&1; then
        found="yes"
        if as_agent_user "claude auth status" > /dev/null 2>&1; then
            echo "✓ Claude Code is logged in for $AGENT_USER"
        else
            case "$(ask "   Claude Code isn't logged in for $AGENT_USER. Log in now? [Y/n]: " y)" in
                [nN]*) echo "   Later: su - $AGENT_USER, then claude auth login" ;;
                *) as_agent_user "claude auth login" < /dev/tty > /dev/tty 2>&1 || true ;;
            esac
        fi
    fi
    if as_agent_user "command -v codex" > /dev/null 2>&1; then
        found="yes"
        if as_agent_user "codex login status" > /dev/null 2>&1; then
            echo "✓ Codex is logged in for $AGENT_USER"
        else
            case "$(ask "   Codex isn't logged in for $AGENT_USER. Log in now? [Y/n]: " y)" in
                [nN]*) echo "   Later: su - $AGENT_USER, then codex login --device-auth" ;;
                *) as_agent_user "codex login --device-auth" < /dev/tty > /dev/tty 2>&1 || true ;;
            esac
        fi
    fi
    if ! as_agent_user "command -v node" > /dev/null 2>&1; then
        echo "⚠️  Node.js isn't on $AGENT_USER's PATH (only on root's): the agent's terminals need it."
        echo "   Install Node.js ${MIN_NODE_MAJOR} or later for every user (in /usr/local/bin, or from your distribution)."
    fi
    if [ -z "$found" ]; then
        echo "⚠️  Neither Claude Code nor Codex is on $AGENT_USER's PATH: install one as $AGENT_USER (su - $AGENT_USER)."
        echo "   SideHub shows which CLIs the agent finds once it is connected."
    fi
    if as_agent_user "git -C $(printf %q "$AGENT_DIR") remote" 2> /dev/null | grep -q .; then
        echo "ℹ️  Pushing from the agent uses $AGENT_USER's git credentials (SSH key or credential helper), to set up as $AGENT_USER."
    fi
}

# 1 when offer_boot_service will ask about the reboot: setup then leaves that out of its report
boot_asked() { can_ask && printf 1 || printf 0; }

# offer_boot_service <folder> <agent binary> <user, empty for this one>: asks whether the agent should start again
# after a reboot (and after a crash), and installs the folder's service if so. No terminal: the command to run.
offer_boot_service() {
    local dir="$1" bin="$2" user="$3"
    echo ""
    if ! can_ask; then
        echo "To start it again after a reboot, in ${dir}: sidehub-agent service install"
        return
    fi
    case "$(ask "Start the agent again after a reboot? [Y/n]: " y)" in
        [nN]*) echo "Later, in ${dir}: sidehub-agent service install"; return ;;
    esac
    local code=0
    if [ -n "$user" ]; then
        # The user's systemd session comes up with lingering: give it a few seconds
        local uid i
        uid=$(id -u "$user")
        for i in 1 2 3 4 5 6 7 8 9 10; do [ -S "/run/user/$uid/bus" ] && break; sleep 1; done
        as_agent_user "cd $(printf %q "$dir") && $(printf %q "$bin") service install" || code=$?
    else
        (cd "$dir" && "$bin" service install) || code=$?
    fi
    [ "$code" -eq 0 ] || echo "⚠️  The agent runs, but won't start again after a reboot: see the message above."
}

# Download and install
install() {
    local version="latest"
    local token="${SIDEHUB_SETUP_TOKEN:-}"
    local allow_root="" where="" install_node="yes" restart=""
    case "${SIDEHUB_ALLOW_ROOT:-}" in 1|true|TRUE|True) allow_root="--allow-root" ;; esac
    case "${SIDEHUB_INSTALL_NODE:-}" in 0|false|FALSE|False|no) install_node="" ;; esac
    while [ $# -gt 0 ]; do
        case "$1" in
            --allow-root) allow_root="--allow-root"; shift ;;
            --user) where="user"; shift ;;
            --system) where="system"; shift ;;
            --restart) restart="yes"; shift ;;
            --no-node) install_node=""; shift ;;
            --token) token="$2"; shift 2 ;;
            --token=*) token="${1#--token=}"; shift ;;
            *) version="$1"; shift ;;
        esac
    done
    TOKEN="$token"
    report_started

    # Checked first, installed once the install folders are known (below)
    local node_status=0
    detect_nodejs || node_status=$?
    if [ "$node_status" -ne 0 ] && [ -z "$install_node" ]; then
        nodejs_required
    fi

    stage install-failed "unsupported platform: $(uname -s)-$(uname -m)"
    local platform
    platform=$(detect_platform) || exit 1

    # Pin "latest" to a tag so the archive and its checksum come from the same release
    local tag
    stage install-download-failed "couldn't resolve the latest release from GitHub"
    if [ "$version" = "latest" ]; then
        if ! tag=$(resolve_latest_tag); then
            echo "❌ Unable to resolve the latest version from https://github.com/${GITHUB_REPO}/releases"
            exit 1
        fi
    else
        tag="v${version#v}"
    fi
    # The tag goes into URLs and messages: a plain version only
    stage install-failed "invalid or too old version requested"
    if ! [[ "$tag" =~ ^v[0-9]+(\.[0-9]+){1,3}$ ]]; then
        echo "❌ Invalid version: $version (expected 1.0.61 or v1.0.61)"
        exit 1
    fi
    if version_gt "$MIN_VERSION" "${tag#v}"; then
        echo "❌ $tag can no longer be installed: releases before v${MIN_VERSION} install their Node.js"
        echo "   dependencies from the npm registry at install time. Install v${MIN_VERSION} or later."
        exit 1
    fi

    TAG="$tag"

    stage install-permission-denied "install folder not writable, and sudo missing or refused"
    resolve_install_target "$where" || exit 1
    find_root_owned_install

    stage install-failed "install folder exists and holds something else than an agent install"
    check_install_dir || exit 1

    # Global (not local) so the EXIT trap still sees it once install() has returned
    TMP_DIR=$(mktemp -d)

    if [ "$node_status" -ne 0 ]; then
        install_nodejs "$platform"
    fi

    local asset_name="sidehub-agent-${platform}.tar.gz"
    local url="${SIDEHUB_API}/agent/download/${platform}/${tag}"

    if [ "$version" = "latest" ]; then
        echo "📦 Downloading SideHub Agent ${tag} (latest, ${platform})..."
    else
        echo "📦 Downloading SideHub Agent ${tag} (${platform})..."
    fi

    local archive_file="$TMP_DIR/agent.tar.gz"
    local extract_dir="$TMP_DIR/package"

    stage install-download-failed "archive download failed (${SIDEHUB_API}/agent/download/${platform}/${tag})"
    if ! curl -fsSL "$url" -o "$archive_file"; then
        echo "❌ Unable to download from $url"
        exit 1
    fi

    if ! verify_checksum "$archive_file" "$asset_name" "$tag" "$TMP_DIR"; then
        echo "   Installation aborted: the archive was not extracted."
        exit 1
    fi

    stage install-failed "archive extraction failed, or pty-helper dependencies missing from it"
    echo "📁 Extracting..."
    mkdir -p "$extract_dir"
    tar -xzf "$archive_file" -C "$extract_dir"

    # node_modules ships prebuilt in the verified archive (npm ci from the lockfile, in the release CI):
    # the install never runs npm.
    if [ ! -d "$extract_dir/pty-helper/node_modules/node-pty" ]; then
        echo "❌ The $tag archive does not bundle pty-helper's Node.js dependencies: aborting."
        exit 1
    fi
    echo "✓ Node.js dependencies bundled in the archive"
    touch "$extract_dir/$INSTALL_MARKER"

    stage install-permission-denied "couldn't write the install folder or the links in the bin folder ($([ -n "$SUDO" ] && echo with || echo without) sudo)"
    echo "🔧 Installing to ${INSTALL_DIR}${SUDO:+ (with sudo)}..."
    # $SUDO is empty when both folders are writable: the commands then run as is
    $SUDO rm -rf "$INSTALL_DIR"
    $SUDO mkdir -p "$INSTALL_DIR"
    $SUDO cp -R "$extract_dir/." "$INSTALL_DIR/"
    # /usr/local/bin can be missing on a fresh Apple Silicon Mac (Homebrew lives in /opt/homebrew)
    $SUDO mkdir -p "$BIN_DIR"
    $SUDO rm -f "$BIN_LINK"
    $SUDO ln -s "$INSTALL_DIR/sidehub-agent" "$BIN_LINK"
    if [ -f "$INSTALL_DIR/sidehub-cli" ]; then
        $SUDO rm -f "$CLI_BIN_LINK"
        $SUDO ln -s "$INSTALL_DIR/sidehub-cli" "$CLI_BIN_LINK"
    fi

    echo ""
    echo "✅ SideHub Agent ${tag} installed successfully!"
    echo ""
    # The PATH of the user's shell, not the one install_nodejs extended for this script
    add_bin_dir_to_path
    # The agents started from here (setup, restart) and the services written from here find sidehub-cli first
    case ":$PATH:" in
        *":$BIN_DIR:"*) ;;
        *) export PATH="$BIN_DIR:$PATH" ;;
    esac
    hash -r

    if [ -n "$OLD_INSTALL_DIR" ]; then
        move_from_old_install
        remove_old_install
    elif [ -n "$restart" ]; then
        echo "🔄 Restarting this machine's agents on ${TAG}..."
        "$BIN_LINK" restart --all -d || echo "⚠️  Not every agent restarted: see above (sidehub-agent status --all)."
    fi

    if [ -n "$token" ] && [ "$(id -u)" -eq 0 ] && [ -z "$allow_root" ]; then
        # `curl … | sudo bash` with a token: installing system-wide needs root, running the agent should not.
        # The terminal is asked how the agent should run; without one, refused (the agent would refuse it anyway).
        stage root-refused "install.sh run as root without --allow-root: agent installed, not configured"
        if can_ask; then
            choose_how_to_run_as_root
        else
            ROOT_CHOICE="cancel"
            echo "⛔ Agent installed but not configured: this script runs as root, with no terminal to ask how the agent"
            echo "   should run (SideHub drives its terminals: as root, it would control the whole machine)."
        fi
        case "$ROOT_CHOICE" in
            root) allow_root="--allow-root" ;;
            user) ;;
            *)
                echo ""
                echo "   To run it as another user: su - <user>, go to the project, then run the same command."
                echo "   To keep root anyway (SideHub then controls this machine): run the same command again"
                echo "   with SIDEHUB_ALLOW_ROOT=1 after the token."
                exit 1 ;;
        esac
    fi

    if [ "$ROOT_CHOICE" = "user" ]; then
        prepare_agent_user
        check_agent_user_clis
        echo "🔗 Configuring the agent in ${AGENT_DIR}, as ${AGENT_USER}..."
        stage install-setup-failed "sidehub-agent setup failed for the user $AGENT_USER"
        # The token through stdin, never in a command line (visible in ps)
        printf '%s\n' "$token" | as_agent_user "cd $(printf %q "$AGENT_DIR") && SIDEHUB_INSTALL_ASKS_BOOT=$(boot_asked) SIDEHUB_API=$(printf %q "$SIDEHUB_API") $(printf %q "$AGENT_BIN") setup --token-stdin"
        offer_boot_service "$AGENT_DIR" "$AGENT_BIN" "$AGENT_USER"
        echo "Useful commands, as $AGENT_USER (su - $AGENT_USER): sidehub-agent status · doctor · logs · stop"
        return
    fi

    if [ -n "$token" ]; then
        # Configure the folder the command was run from (the project), then start the agent in the background.
        cd "$PROJECT_DIR"
        echo "🔗 Configuring the agent in ${PROJECT_DIR}..."
        # Token through the environment, not argv: argv is visible to every user in ps.
        stage install-setup-failed "sidehub-agent setup failed after the install"
        local code=0
        SIDEHUB_INSTALL_ASKS_BOOT="$(boot_asked)" SIDEHUB_API="$SIDEHUB_API" SIDEHUB_SETUP_TOKEN="$token" "$BIN_LINK" setup $allow_root || code=$?
        if [ "$code" -ne 0 ]; then
            # Exit code 1: setup ran and reported why, this generic report would replace its detail in SideHub
            if [ "$code" -eq 1 ] && ! version_gt "$SETUP_REPORTS_VERSION" "${TAG#v}"; then FAIL_REASON=""; fi
            exit "$code"
        fi
        offer_boot_service "$PROJECT_DIR" "$BIN_LINK" ""
        echo "Useful commands: sidehub-agent status · sidehub-agent doctor · sidehub-agent logs · sidehub-agent stop"
        this_terminal_hint
    else
        echo "To get started, from your project folder:"
        echo "  sidehub-agent setup --token-stdin   (then paste the token copied from SideHub)"
        echo "  (as an unprivileged user: the agent refuses to run as root)"
        echo "  sidehub-agent service install       (start it again after a reboot)"
        this_terminal_hint
        echo ""
    fi
}

install "$@"
