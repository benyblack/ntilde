#!/bin/sh
# Install Ntilde on macOS or Linux.
#
#   curl -fsSL https://raw.githubusercontent.com/benyblack/ntilde/main/install.sh | sh
#
# macOS (Apple silicon): installs the signed .pkg into ~/Applications, or into
#   /Applications if Ntilde is already there or NTILDE_SYSTEM=1 (asks for sudo).
# Linux (x64, arm64, glibc 2.35+): installs the self-updating AppImage as
#   ~/Applications/Ntilde.AppImage, links ~/.local/bin/ntilde to it and adds an
#   app-menu entry.
#
# Environment:
#   NTILDE_VERSION   release tag to install, e.g. v0.15.2 (default: latest)
#   NTILDE_REPO      GitHub repository to download from (default: benyblack/ntilde)
#   NTILDE_SYSTEM=1  macOS: install into /Applications for all users
#   NTILDE_DRY_RUN=1 download and verify, then print the install steps instead
#                    of running them
#
# Pass them through the pipe like this:
#   curl -fsSL .../install.sh | NTILDE_VERSION=v0.15.2 sh

set -eu

REPO="${NTILDE_REPO:-benyblack/ntilde}"
DRY_RUN="${NTILDE_DRY_RUN:-0}"
TMP_DIR=""

say() { printf '>>> %s\n' "$*"; }
warn() { printf 'WARNING: %s\n' "$*" >&2; }
die() {
    printf 'ERROR: %s\n' "$*" >&2
    exit 1
}

cleanup() {
    if [ -n "$TMP_DIR" ]; then
        rm -rf "$TMP_DIR"
    fi
}

has() {
    has_cmd=$1
    command -v "$has_cmd" >/dev/null 2>&1
}

# curl that refuses any protocol but HTTPS, on the first request and on every
# redirect it follows.
fetch() {
    curl --proto '=https' --proto-redir '=https' "$@"
}

# Print a command in dry-run mode, run it otherwise.
run() {
    if [ "$DRY_RUN" = "1" ]; then
        printf '    [dry run] %s\n' "$*"
    else
        "$@"
    fi
}

# The tag of the latest release, from the redirect GitHub sends for
# /releases/latest. The redirect has no API rate limit.
latest_tag() {
    url=$(fetch -fsSLI -o /dev/null -w '%{url_effective}' "https://github.com/$REPO/releases/latest") ||
        die "could not reach github.com to find the latest release"
    tag=${url##*/}
    case "$tag" in
        v[0-9]*) printf '%s\n' "$tag" ;;
        *) die "could not find the latest release of $REPO (got '$url')" ;;
    esac
}

resolve_tag() {
    if [ -n "${NTILDE_VERSION:-}" ]; then
        case "$NTILDE_VERSION" in
            v*) printf '%s\n' "$NTILDE_VERSION" ;;
            *) printf 'v%s\n' "$NTILDE_VERSION" ;;
        esac
    else
        latest_tag
    fi
}

# The SHA-256 GitHub recorded for a release asset, read from the "digest" field
# of the releases API. Prints nothing if the API is unreachable, rate limited,
# or has no digest for the asset.
asset_sha256() {
    sum_tag=$1
    sum_asset=$2
    json=$(fetch -fsSL -H 'Accept: application/vnd.github+json' \
        "https://api.github.com/repos/$REPO/releases/tags/$sum_tag" 2>/dev/null) || return 0
    # One JSON member per line. Each asset object starts with its API "url";
    # pair its "digest" with its "browser_download_url" whatever their order.
    # shellcheck disable=SC2020
    printf '%s\n' "$json" | tr ',{}' '\n\n\n' | awk -v name="$sum_asset" '
        function flush() {
            if (u != "" && index(u, "/" name "\"") > 0) { print d; found = 1; exit }
            u = ""; d = ""
        }
        /"url": *"https:\/\/api\.github\.com\/repos\/.*\/releases\/assets\/[0-9]+"/ { flush() }
        /"digest":/ { d = $0 }
        /"browser_download_url":/ { u = $0 }
        END { if (!found) flush() }
    ' | sed -n 's/.*"sha256:\([0-9a-f]\{64\}\)".*/\1/p'
}

file_sha256() {
    sum_file=$1
    if has sha256sum; then
        sha256sum "$sum_file" | awk '{print $1}'
    elif has shasum; then
        shasum -a 256 "$sum_file" | awk '{print $1}'
    else
        return 1
    fi
}

# download TAG ASSET DEST: fetch a release asset and check it against the
# digest GitHub recorded for it.
download() {
    dl_tag=$1
    dl_asset=$2
    dl_dest=$3
    url="https://github.com/$REPO/releases/download/$dl_tag/$dl_asset"
    say "Downloading $url"
    fetch -fL --retry 3 --progress-bar -o "$dl_dest" "$url" ||
        die "download failed: $url (is $dl_tag a release of $REPO, and does it ship $dl_asset?)"

    expected=$(asset_sha256 "$dl_tag" "$dl_asset")
    if [ -z "$expected" ]; then
        warn "GitHub gave no checksum for $dl_asset (API rate limit?); skipping verification"
        return 0
    fi
    actual=$(file_sha256 "$dl_dest") || {
        warn "no sha256sum or shasum found; skipping verification"
        return 0
    }
    if [ "$actual" != "$expected" ]; then
        die "checksum mismatch for $dl_asset: expected $expected, got $actual"
    fi
    say "Checksum OK (sha256 $actual)"
}

install_macos() {
    tag=$1
    arch=$(uname -m)
    # A shell under Rosetta reports x86_64 on Apple silicon.
    if [ "$arch" != "arm64" ] && [ "$(sysctl -n hw.optional.arm64 2>/dev/null || echo 0)" != "1" ]; then
        die "Ntilde for macOS ships for Apple silicon only; this Mac is $arch"
    fi

    asset="ntilde-Setup-osx-arm64-$tag.pkg"
    pkg="$TMP_DIR/$asset"
    download "$tag" "$asset" "$pkg"

    # Upgrade an existing system-wide install in place; otherwise install per
    # user, which needs no password now or for later self-updates.
    if [ "${NTILDE_SYSTEM:-0}" = "1" ] || [ -d /Applications/Ntilde.app ]; then
        app_dir=/Applications
        say "Installing Ntilde $tag into /Applications (needs your password)"
        if [ "$(id -u)" = "0" ]; then
            run installer -pkg "$pkg" -target /
        else
            run sudo installer -pkg "$pkg" -target /
        fi
    else
        app_dir="$HOME/Applications"
        say "Installing Ntilde $tag into ~/Applications"
        run installer -pkg "$pkg" -target CurrentUserHomeDirectory
    fi

    if [ "$DRY_RUN" = "1" ]; then
        return 0
    fi
    [ -d "$app_dir/Ntilde.app" ] || die "the installer finished but $app_dir/Ntilde.app is missing"
    say "Ntilde $tag is installed in $app_dir/Ntilde.app and opens itself the first time"
    say "Later, open it from Launchpad or Spotlight, or run: open \"$app_dir/Ntilde.app\""
}

# Exit unless glibc is 2.35 or newer; the Linux builds link against it.
check_glibc() {
    ver=$(getconf GNU_LIBC_VERSION 2>/dev/null | awk '{print $2}') || ver=""
    if [ -z "$ver" ]; then
        if ldd --version 2>&1 | grep -qi musl; then
            die "Ntilde needs glibc 2.35 or newer; this system uses musl"
        fi
        warn "could not detect the glibc version; Ntilde needs 2.35 or newer"
        return 0
    fi
    major=${ver%%.*}
    minor=${ver#*.}
    minor=${minor%%.*}
    if [ "$major" -lt 2 ] || { [ "$major" -eq 2 ] && [ "$minor" -lt 35 ]; }; then
        die "Ntilde needs glibc 2.35 or newer (Ubuntu 22.04+, Debian 12+, Fedora 36+); this system has $ver"
    fi
}

install_linux() {
    tag=$1
    case "$(uname -m)" in
        x86_64 | amd64) arch=x64 ;;
        aarch64 | arm64) arch=arm64 ;;
        *) die "Ntilde for Linux ships for x86_64 and aarch64 only; this machine is $(uname -m)" ;;
    esac
    check_glibc

    asset="ntilde-linux-$arch-$tag.AppImage"
    download "$tag" "$asset" "$TMP_DIR/$asset"

    # The app updates itself by rewriting this file, so it must stay in a
    # folder the user can write, under a name that does not carry a version.
    app_dir="$HOME/Applications"
    app="$app_dir/Ntilde.AppImage"
    bin_dir="$HOME/.local/bin"
    share_dir="${XDG_DATA_HOME:-$HOME/.local/share}"
    desktop_dir="$share_dir/applications"
    icon_dir="$share_dir/icons"

    say "Installing Ntilde $tag to $app"
    run mkdir -p "$app_dir" "$bin_dir"
    run chmod +x "$TMP_DIR/$asset"
    run mv -f "$TMP_DIR/$asset" "$app"
    run ln -sf "$app" "$bin_dir/ntilde"

    if [ "$DRY_RUN" = "1" ]; then
        printf '    [dry run] write %s/ntilde.desktop and %s/ntilde.png\n' "$desktop_dir" "$icon_dir"
        return 0
    fi
    install_linux_menu_entry "$app" "$desktop_dir" "$icon_dir"

    say "Ntilde $tag is installed. Run it with: ntilde"
    case ":$PATH:" in
        *":$bin_dir:"*) ;;
        *) warn "$bin_dir is not on your PATH; add it, or run $app directly" ;;
    esac
    check_fuse "$app"
}

# Quote a path as one Exec argument of a desktop entry: backslash-escape the
# characters the quoting rules reserve, double every backslash for the string
# escape rules, which apply first, and write % as %% so it is not read as a
# field code.
desktop_exec_arg() {
    exec_path=$1
    printf '"%s"\n' "$(printf '%s' "$exec_path" |
        sed -e 's/[\\"`$]/\\&/g' -e 's/\\/\\\\/g' -e 's/%/%%/g')"
}

# Escape a desktop entry string value: only the backslash matters in a path.
desktop_string() {
    value=$1
    printf '%s\n' "$value" | sed -e 's/\\/\\\\/g'
}

# Add an app-menu entry and its icon. The icon comes out of the AppImage, which
# can unpack itself without FUSE.
install_linux_menu_entry() {
    app=$1
    desktop_dir=$2
    icon_dir=$3
    mkdir -p "$desktop_dir" "$icon_dir"

    icon=utilities-terminal
    if (cd "$TMP_DIR" && "$app" --appimage-extract '*.png' >/dev/null 2>&1); then
        png=$(find "$TMP_DIR/squashfs-root" -maxdepth 1 -name '*.png' -type f 2>/dev/null | head -n 1)
        if [ -n "$png" ]; then
            # The icon is 1024x1024, larger than any hicolor size, so the
            # entry names it by path.
            cp "$png" "$icon_dir/ntilde.png"
            icon="$icon_dir/ntilde.png"
        fi
        rm -rf "$TMP_DIR/squashfs-root"
    fi

    cat >"$desktop_dir/ntilde.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=Ntilde
GenericName=Terminal Emulator
Comment=A modern terminal emulator
Exec=$(desktop_exec_arg "$app")
Icon=$(desktop_string "$icon")
Terminal=false
Categories=System;TerminalEmulator;
Keywords=shell;prompt;command;commandline;terminal;
StartupNotify=true
StartupWMClass=Ntilde
EOF
    if has update-desktop-database; then
        update-desktop-database "$desktop_dir" >/dev/null 2>&1 || true
    fi
}

# AppImages mount themselves with FUSE 2. Point at the fix when it is missing.
check_fuse() {
    fuse_app=$1
    if has fusermount && { [ -e /usr/lib/x86_64-linux-gnu/libfuse.so.2 ] ||
        [ -e /usr/lib/aarch64-linux-gnu/libfuse.so.2 ] ||
        ldconfig -p 2>/dev/null | grep -q 'libfuse\.so\.2'; }; then
        return 0
    fi
    warn "FUSE 2 was not found, which AppImages need to start."
    warn "Install it (Debian/Ubuntu: sudo apt install fuse; Fedora: sudo dnf install fuse fuse-libs),"
    warn "or start Ntilde with: $fuse_app --appimage-extract-and-run"
}

main() {
    has curl || die "curl is required"
    TMP_DIR=$(mktemp -d 2>/dev/null || mktemp -d -t ntilde)
    trap cleanup EXIT
    trap 'exit 130' INT TERM

    tag=$(resolve_tag)
    os=$(uname -s)
    say "Installing Ntilde $tag from github.com/$REPO"
    case "$os" in
        Darwin) install_macos "$tag" ;;
        Linux) install_linux "$tag" ;;
        *) die "this script supports macOS and Linux; on Windows run: irm https://raw.githubusercontent.com/$REPO/main/install.ps1 | iex" ;;
    esac
}

# Called last, so a download cut short runs nothing.
main "$@"
