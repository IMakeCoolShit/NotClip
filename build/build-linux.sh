#!/usr/bin/env bash
#
# Builds NotClip for Linux.
#
# Always produces:
#   artifacts/linux-x64/NotClip                       a self-contained single-file binary
#   artifacts/notclip-<version>-linux-x64.tar.gz     binary + .desktop + icon + install.sh
#
# Produces when dpkg-deb is available:
#   artifacts/notclip_<version>_amd64.deb
#
# A missing dpkg-deb is NOT a build failure. The cross-RID publish works from any host, but
# assembling a .deb needs Debian's own tooling, and the .tar.gz is a fallback that installs
# everywhere. Faking a .deb would be worse than not shipping one.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
ARTIFACTS="${REPO_ROOT}/artifacts"
PUBLISH_DIR="${ARTIFACTS}/linux-x64"
ASSETS_DIR="${REPO_ROOT}/src/NotClip/Assets"
LINUX_DIR="${SCRIPT_DIR}/linux"

SKIP_TESTS=0
VERSION=""

while [ $# -gt 0 ]; do
    case "$1" in
        --skip-tests) SKIP_TESTS=1; shift ;;
        --version) VERSION="${2:-}"; shift 2 ;;
        -h|--help)
            echo "Usage: $0 [--version X.Y.Z] [--skip-tests]"
            exit 0
            ;;
        *)
            echo "Unknown argument: $1" >&2
            exit 1
            ;;
    esac
done

step() {
    echo ""
    echo "==> $1"
}

if [ -z "${VERSION}" ]; then
    VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "${REPO_ROOT}/Directory.Build.props" | head -n 1)"
fi

if [ -z "${VERSION}" ]; then
    echo "Could not determine the version. Pass --version X.Y.Z." >&2
    exit 1
fi

echo "NotClip ${VERSION} - Linux build"
echo "Repository: ${REPO_ROOT}"

cd "${REPO_ROOT}"

step "Generating icons"
dotnet run --project tools/IconGen -c Release -- "${ASSETS_DIR}"

for required in notclip.ico notclip.png; do
    if [ ! -f "${ASSETS_DIR}/${required}" ]; then
        echo "IconGen did not produce ${required}." >&2
        exit 1
    fi
done

step "Building the solution"
dotnet build NotClip.sln -c Release

if [ "${SKIP_TESTS}" -eq 1 ]; then
    echo "Skipping tests (--skip-tests)."
else
    step "Running tests"
    dotnet test tests/NotClip.Tests -c Release --no-build
fi

step "Publishing linux-x64 (self-contained, single file)"
rm -rf "${PUBLISH_DIR}"
dotnet publish src/NotClip -c Release -r linux-x64 --self-contained true -p:Version="${VERSION}" -o "${PUBLISH_DIR}"

BINARY="${PUBLISH_DIR}/NotClip"
if [ ! -f "${BINARY}" ]; then
    echo "The publish did not produce ${BINARY}." >&2
    exit 1
fi

# Required. A publish produced on Windows carries no executable bit, and a package built from it
# would install a binary nobody can run.
chmod 755 "${BINARY}"

BINARY_MB="$(( $(stat -c %s "${BINARY}" 2>/dev/null || stat -f %z "${BINARY}") / 1048576 ))"
echo "Published ${BINARY} (${BINARY_MB} MB)"

step "Building the tar.gz"
STAGE="$(mktemp -d)"
trap 'rm -rf "${STAGE}"' EXIT

TAR_ROOT="${STAGE}/notclip-${VERSION}"
mkdir -p "${TAR_ROOT}"

cp "${BINARY}" "${TAR_ROOT}/NotClip"
chmod 755 "${TAR_ROOT}/NotClip"
cp "${LINUX_DIR}/notclip.desktop" "${TAR_ROOT}/notclip.desktop"
cp "${ASSETS_DIR}/notclip.png" "${TAR_ROOT}/notclip.png"
cp "${SCRIPT_DIR}/installer/LICENSE.txt" "${TAR_ROOT}/LICENSE.txt"

cat > "${TAR_ROOT}/install.sh" <<'INSTALLER'
#!/usr/bin/env bash
# Installs NotClip from this archive.
#
# Run as root for a system-wide install under /opt, or as a normal user for a per-user install
# under ~/.local. Uninstalling never touches your bookmarks: they live in ~/.config/NotClip.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

if [ "$(id -u)" -eq 0 ]; then
    BIN_DIR="/opt/notclip"
    LINK_DIR="/usr/local/bin"
    DESKTOP_DIR="/usr/share/applications"
    ICON_DIR="/usr/share/icons/hicolor/256x256/apps"
else
    BIN_DIR="${HOME}/.local/share/notclip-app"
    LINK_DIR="${HOME}/.local/bin"
    DESKTOP_DIR="${HOME}/.local/share/applications"
    ICON_DIR="${HOME}/.local/share/icons/hicolor/256x256/apps"
fi

mkdir -p "${BIN_DIR}" "${LINK_DIR}" "${DESKTOP_DIR}" "${ICON_DIR}"

install -m 755 "${HERE}/NotClip" "${BIN_DIR}/NotClip"
install -m 644 "${HERE}/notclip.png" "${ICON_DIR}/notclip.png"

# The shipped .desktop points at /opt; rewrite it for a per-user install.
sed "s|Exec=/opt/notclip/NotClip|Exec=${BIN_DIR}/NotClip|" \
    "${HERE}/notclip.desktop" > "${DESKTOP_DIR}/notclip.desktop"
chmod 644 "${DESKTOP_DIR}/notclip.desktop"

ln -sf "${BIN_DIR}/NotClip" "${LINK_DIR}/notclip"

# Ctrl+V only behaves the NotClip way while NotClip is running, so it starts at login (XDG autostart).
# Delete ~/.config/autostart/notclip.desktop (or /etc/xdg/autostart/notclip.desktop) to stop that.
if [ "$(id -u)" -eq 0 ]; then AUTOSTART_DIR="/etc/xdg/autostart"; else AUTOSTART_DIR="${XDG_CONFIG_HOME:-${HOME}/.config}/autostart"; fi
mkdir -p "${AUTOSTART_DIR}"
cp "${DESKTOP_DIR}/notclip.desktop" "${AUTOSTART_DIR}/notclip.desktop"

command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database -q "${DESKTOP_DIR}" || true
command -v gtk-update-icon-cache >/dev/null 2>&1 && gtk-update-icon-cache -q -t -f "$(dirname "$(dirname "${ICON_DIR}")")" || true

echo "Installed to ${BIN_DIR}."
echo "Run it with: ${LINK_DIR}/notclip"
echo "Settings and bookmarks are stored in ~/.config/NotClip."

INSTALLER

chmod 755 "${TAR_ROOT}/install.sh"

cat > "${TAR_ROOT}/uninstall.sh" <<'UNINSTALLER'
#!/usr/bin/env bash
# Removes what install.sh put in place: run it the same way (as root, or as the same user).
# Your settings and bookmarks in ~/.config/NotClip are left alone; delete that folder yourself if you want them gone.
set -euo pipefail

if [ "$(id -u)" -eq 0 ]; then
    BIN_DIR="/opt/notclip"
    LINK_DIR="/usr/local/bin"
    DESKTOP_DIR="/usr/share/applications"
    ICON_DIR="/usr/share/icons/hicolor/256x256/apps"
    AUTOSTART_DIR="/etc/xdg/autostart"
else
    BIN_DIR="${HOME}/.local/share/notclip-app"
    LINK_DIR="${HOME}/.local/bin"
    DESKTOP_DIR="${HOME}/.local/share/applications"
    ICON_DIR="${HOME}/.local/share/icons/hicolor/256x256/apps"
    AUTOSTART_DIR="${XDG_CONFIG_HOME:-${HOME}/.config}/autostart"
fi

rm -f "${LINK_DIR}/notclip" "${DESKTOP_DIR}/notclip.desktop" "${ICON_DIR}/notclip.png" "${AUTOSTART_DIR}/notclip.desktop"
rm -rf "${BIN_DIR}"

command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database -q "${DESKTOP_DIR}" || true

echo "NotClip removed. Your settings and bookmarks are still in ~/.config/NotClip."
UNINSTALLER

chmod 755 "${TAR_ROOT}/uninstall.sh"

mkdir -p "${ARTIFACTS}"
TARBALL="${ARTIFACTS}/notclip-${VERSION}-linux-x64.tar.gz"
rm -f "${TARBALL}"

TAR_ARGS=(--owner=0 --group=0)

if [ ! -x "${TAR_ROOT}/NotClip" ]; then
    # A Windows host cannot store a POSIX execute bit on an ELF file: chmod succeeds and changes
    # nothing, and the archive would then ship a binary that answers "Permission denied". Forcing
    # the mode for every member is blunt — the licence and the icon become executable too — but a
    # tidy archive nobody can run is the worse of the two outcomes.
    echo "note: this host cannot store a POSIX execute bit; forcing it for the archive members"
    TAR_ARGS+=(--mode='u+rwx,go+rx')
fi

tar -czf "${TARBALL}" "${TAR_ARGS[@]}" -C "${STAGE}" "notclip-${VERSION}"
echo "Wrote ${TARBALL}"

step "Building the .deb"
if ! command -v dpkg-deb >/dev/null 2>&1; then
    echo "dpkg-deb not found; skipping .deb (the .tar.gz was still produced)"
    echo ""
    echo "Done."
    echo "  Binary:  ${BINARY}"
    echo "  Tarball: ${TARBALL}"
    exit 0
fi

PKGROOT="${STAGE}/pkgroot"
mkdir -p "${PKGROOT}/DEBIAN"
mkdir -p "${PKGROOT}/opt/notclip"
mkdir -p "${PKGROOT}/usr/bin"
mkdir -p "${PKGROOT}/usr/share/applications"
mkdir -p "${PKGROOT}/usr/share/icons/hicolor/256x256/apps"
mkdir -p "${PKGROOT}/etc/xdg/autostart"
mkdir -p "${PKGROOT}/usr/share/doc/notclip"

install -m 755 "${BINARY}" "${PKGROOT}/opt/notclip/NotClip"
ln -sf /opt/notclip/NotClip "${PKGROOT}/usr/bin/notclip"
install -m 644 "${LINUX_DIR}/notclip.desktop" "${PKGROOT}/usr/share/applications/notclip.desktop"
install -m 644 "${ASSETS_DIR}/notclip.png" "${PKGROOT}/usr/share/icons/hicolor/256x256/apps/notclip.png"
install -m 644 "${LINUX_DIR}/notclip.desktop" "${PKGROOT}/etc/xdg/autostart/notclip.desktop"
install -m 644 "${SCRIPT_DIR}/installer/LICENSE.txt" "${PKGROOT}/usr/share/doc/notclip/copyright"

install -m 755 "${LINUX_DIR}/postinst" "${PKGROOT}/DEBIAN/postinst"
install -m 755 "${LINUX_DIR}/prerm" "${PKGROOT}/DEBIAN/prerm"

# A conffile: an admin who deletes or edits the autostart entry keeps that choice across upgrades.
echo "/etc/xdg/autostart/notclip.desktop" > "${PKGROOT}/DEBIAN/conffiles"
chmod 644 "${PKGROOT}/DEBIAN/conffiles"

SIZE_KB="$(du -ks "${PKGROOT}" | cut -f1)"
# Debian sorts "1.2.0-rc.1" above "1.2.0" (everything after the hyphen is a revision), so a pre-release
# would never upgrade to the final one. "~" sorts below the release instead: 1.2.0~rc.1 < 1.2.0.
DEB_VERSION="${VERSION//-/\~}"
sed -e "s/__VERSION__/${DEB_VERSION}/" -e "s/__SIZE_KB__/${SIZE_KB}/" \
    "${LINUX_DIR}/control.template" > "${PKGROOT}/DEBIAN/control"
chmod 644 "${PKGROOT}/DEBIAN/control"

DEB="${ARTIFACTS}/notclip_${DEB_VERSION}_amd64.deb"
rm -f "${DEB}"
dpkg-deb --build --root-owner-group "${PKGROOT}" "${DEB}"

echo ""
echo "Done."
echo "  Binary:  ${BINARY}"
echo "  Tarball: ${TARBALL}"
echo "  Package: ${DEB}"
