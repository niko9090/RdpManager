#!/usr/bin/env bash
# Costruisce .deb, .rpm e AppImage (linux-x64) dalla pubblicazione self-contained di RdpManager.Linux.
# Uso: build-packages.sh <cartella-pubblicazione> <versione> <cartella-uscita> <cartella-strumenti>
# Richiede: dpkg-deb, rpmbuild, mksquashfs (squashfs-tools), curl. Su Windows lo lancia scripts/build-linux.ps1 dentro WSL.
set -euo pipefail

PUBLISH=$(readlink -f "$1")
VERSION=$2
DIST=$(readlink -f "$3")
TOOLS=$(readlink -f "$4")
HERE=$(cd "$(dirname "$0")" && pwd)
BIN=RdpManager.Linux

[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "Versione non valida: $VERSION" >&2; exit 1; }
[[ -f "$PUBLISH/$BIN" ]] || { echo "Manca $PUBLISH/$BIN" >&2; exit 1; }
for t in dpkg-deb rpmbuild mksquashfs curl; do
  command -v "$t" > /dev/null || { echo "Manca il comando $t" >&2; exit 1; }
done
mkdir -p "$DIST" "$TOOLS"

# Lavoro su un filesystem Linux (non /mnt/c): servono permessi e collegamenti simbolici veri.
WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
# I pacchetti nascono in una cartella Linux e finiscono in dist\ (di solito su /mnt/c) solo alla fine, con nuovi tentativi:
# su /mnt/c cancellare o sovrascrivere un file aperto da un altro processo (Windows, o un'app avviata da lì) fallisce con
# «Device or resource busy» e, sotto «set -e», faceva morire tutta la costruzione senza dire quale file.
OUT="$WORK/out"
mkdir -p "$OUT"

# Albero di installazione comune: /opt/rdpmanager, /usr/bin/rdpmanager, .desktop, icona.
ROOT="$WORK/root"
mkdir -p "$ROOT/opt/rdpmanager" "$ROOT/usr/bin" "$ROOT/usr/share/applications" "$ROOT/usr/share/mime/packages" "$ROOT/usr/share/icons/hicolor/256x256/apps"
cp -a "$PUBLISH/." "$ROOT/opt/rdpmanager/"
find "$ROOT/opt/rdpmanager" -name '*.pdb' -delete
ln -s "/opt/rdpmanager/$BIN" "$ROOT/usr/bin/rdpmanager"
install -m 644 "$HERE/rdpmanager.desktop" "$ROOT/usr/share/applications/rdpmanager.desktop"
install -m 644 "$HERE/rdpmanager-rdpmconfig.xml" "$ROOT/usr/share/mime/packages/rdpmanager-rdpmconfig.xml"
install -m 644 "$HERE/rdpmanager.png" "$ROOT/usr/share/icons/hicolor/256x256/apps/rdpmanager.png"
find "$ROOT" -type d -exec chmod 755 {} +
find "$ROOT/opt/rdpmanager" -type f -exec chmod 644 {} +
chmod 755 "$ROOT/opt/rdpmanager/$BIN"
# Le librerie native .so si caricano anche senza bit di esecuzione, ma per ordine le teniamo eseguibili.
find "$ROOT/opt/rdpmanager" -type f -name '*.so*' -exec chmod 755 {} +
SIZE_KB=$(du -sk "$ROOT" | cut -f1)

# ---------- .deb ----------
DEB="$OUT/rdpmanager_${VERSION}_amd64.deb"
DEBROOT="$WORK/deb"
mkdir -p "$DEBROOT"
cp -a "$ROOT/." "$DEBROOT/"
mkdir -p "$DEBROOT/DEBIAN"
chmod 755 "$DEBROOT/DEBIAN"
# Documentazione richiesta da Debian Policy (senza copyright e changelog lintian dà errore e i gestori grafici
# mostrano il pacchetto come non conforme): copyright, changelog compresso, override lintian per /opt.
DEBDOC="$DEBROOT/usr/share/doc/rdpmanager"
mkdir -p "$DEBDOC" "$DEBROOT/usr/share/lintian/overrides" "$DEBROOT/usr/share/metainfo"
chmod 755 "$DEBROOT/usr/share/doc" "$DEBDOC" "$DEBROOT/usr/share/lintian" "$DEBROOT/usr/share/lintian/overrides" "$DEBROOT/usr/share/metainfo"
cat > "$DEBDOC/copyright" <<EOF
Format: https://www.debian.org/doc/packaging-manuals/copyright-format/1.0/
Upstream-Name: RdpManager
Source: https://github.com/niko9090/RdpManager

Files: *
Copyright: 2024-2026 niko9090
License: Proprietary
 Programma distribuito in forma binaria. Include componenti di terze parti
 (runtime .NET, Avalonia e altre librerie) con le rispettive licenze.
EOF
{
  echo "rdpmanager ($VERSION) stable; urgency=medium"
  echo
  echo "  * Versione $VERSION."
  echo "    Novità e correzioni: https://github.com/niko9090/RdpManager/releases"
  echo
  echo " -- niko9090 <noreply@github.com>  $(date -R)"
} | gzip -9n > "$DEBDOC/changelog.gz"
cat > "$DEBROOT/usr/share/lintian/overrides/rdpmanager" <<'EOF'
# Programma autonomo (.NET self-contained) con le sue librerie: sta in /opt/rdpmanager, come da FHS per software di terzi.
rdpmanager: dir-or-file-in-opt
rdpmanager: no-manual-page
# SkiaSharp include freetype, libpng, libjpeg ed expat compilate dentro la libreria: è la distribuzione ufficiale di SkiaSharp.
rdpmanager: embedded-library
EOF
# Nel .deb le librerie .so non devono essere eseguibili (lintian: shared-library-is-executable); si caricano lo stesso.
find "$DEBROOT/opt/rdpmanager" -type f -name '*.so*' -exec chmod 644 {} +
cat > "$DEBROOT/usr/share/metainfo/rdpmanager.metainfo.xml" <<'EOF'
<?xml version="1.0" encoding="UTF-8"?>
<component type="desktop-application">
  <id>rdpmanager.desktop</id>
  <name>RdpManager</name>
  <summary>Gestore di connessioni Desktop remoto (RDP) in schede</summary>
  <metadata_license>CC0-1.0</metadata_license>
  <project_license>LicenseRef-proprietary</project_license>
  <description>
    <p>RdpManager organizza le connessioni RDP in cartelle e le apre in schede, usando FreeRDP.</p>
  </description>
  <url type="homepage">https://github.com/niko9090/RdpManager</url>
  <launchable type="desktop-id">rdpmanager.desktop</launchable>
  <provides><binary>rdpmanager</binary></provides>
</component>
EOF
chmod 644 "$DEBDOC/copyright" "$DEBDOC/changelog.gz" "$DEBROOT/usr/share/lintian/overrides/rdpmanager" "$DEBROOT/usr/share/metainfo/rdpmanager.metainfo.xml"
SIZE_KB=$(du -sk --exclude=DEBIAN "$DEBROOT" | cut -f1)
# md5sums di tutti i file regolari (dpkg --verify e i gestori grafici li usano per controllare l'installazione).
( cd "$DEBROOT" && find . -path ./DEBIAN -prune -o -type f -print | sed 's|^\./||' | LC_ALL=C sort | xargs -d '\n' md5sum > DEBIAN/md5sums )
chmod 644 "$DEBROOT/DEBIAN/md5sums"
cat > "$DEBROOT/DEBIAN/control" <<EOF
Package: rdpmanager
Version: $VERSION
Architecture: amd64
Maintainer: niko9090 <noreply@github.com>
Installed-Size: $SIZE_KB
Section: net
Priority: optional
Homepage: https://github.com/niko9090/RdpManager
Depends: libc6, freerdp3-x11 | freerdp2-x11, libsecret-1-0, libx11-6, libfontconfig1, libice6, libsm6, libssl3t64 | libssl3, libicu78 | libicu76 | libicu74 | libicu72 | libicu70 | libicu67 | libicu66
Recommends: wireguard-tools
Description: Gestore di connessioni Desktop remoto (RDP) in schede
 RdpManager organizza le connessioni RDP in cartelle e le apre in schede,
 usando FreeRDP. Programma autonomo: non richiede .NET installato.
EOF
rm -f "$DEB"
dpkg-deb --root-owner-group -Zxz -b "$DEBROOT" "$DEB" > /dev/null

# ---------- .rpm ----------
RPMTOP="$WORK/rpm"
mkdir -p "$RPMTOP"/{BUILD,RPMS,SPECS,SRPMS,SOURCES}
cat > "$RPMTOP/SPECS/rdpmanager.spec" <<EOF
Name:           rdpmanager
Version:        $VERSION
Release:        1
Summary:        Gestore di connessioni Desktop remoto (RDP) in schede
License:        Proprietary
URL:            https://github.com/niko9090/RdpManager
BuildArch:      x86_64
AutoReqProv:    no
Requires:       freerdp
Requires:       libsecret
Requires:       libicu
Requires:       krb5-libs
Requires:       (openssl-libs < 1:4 or openssl3-libs)
Requires:       libX11
Requires:       libICE
Requires:       libSM
Requires:       fontconfig
Recommends:     wireguard-tools

%global debug_package %{nil}
%global __os_install_post %{nil}
%global _binary_payload w9.xzdio
%global _build_id_links none

%description
RdpManager organizza le connessioni RDP in cartelle e le apre in schede,
usando FreeRDP. Programma autonomo: non richiede .NET installato.

%install
mkdir -p %{buildroot}
cp -a $ROOT/. %{buildroot}/

%post
update-desktop-database -q /usr/share/applications >/dev/null 2>&1 || :
update-mime-database /usr/share/mime >/dev/null 2>&1 || :
gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor >/dev/null 2>&1 || :

%postun
update-desktop-database -q /usr/share/applications >/dev/null 2>&1 || :
update-mime-database /usr/share/mime >/dev/null 2>&1 || :
gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor >/dev/null 2>&1 || :

%files
%defattr(-,root,root,-)
/opt/rdpmanager
/usr/bin/rdpmanager
/usr/share/applications/rdpmanager.desktop
/usr/share/mime/packages/rdpmanager-rdpmconfig.xml
/usr/share/icons/hicolor/256x256/apps/rdpmanager.png
EOF
rpmbuild -bb --quiet --define "_topdir $RPMTOP" --define "_rpmdir $RPMTOP/RPMS" "$RPMTOP/SPECS/rdpmanager.spec"
RPM_BUILT=$(find "$RPMTOP/RPMS" -name '*.rpm' | head -n 1)
[[ -n "$RPM_BUILT" ]] || { echo "rpmbuild non ha prodotto il pacchetto" >&2; exit 1; }
RPM="$OUT/rdpmanager-${VERSION}-1.x86_64.rpm"
cp -f "$RPM_BUILT" "$RPM"

# ---------- AppImage ----------
APPDIR="$WORK/RdpManager.AppDir"
mkdir -p "$APPDIR/opt"
cp -a "$ROOT/opt/rdpmanager" "$APPDIR/opt/rdpmanager"
install -m 644 "$HERE/rdpmanager.desktop" "$APPDIR/rdpmanager.desktop"
sed -i 's|^Exec=.*|Exec=AppRun %F|' "$APPDIR/rdpmanager.desktop"
mkdir -p "$APPDIR/usr/share/mime/packages"
install -m 644 "$HERE/rdpmanager-rdpmconfig.xml" "$APPDIR/usr/share/mime/packages/rdpmanager-rdpmconfig.xml"
install -m 644 "$HERE/rdpmanager.png" "$APPDIR/rdpmanager.png"
ln -s rdpmanager.png "$APPDIR/.DirIcon"
# Avalonia carica libICE.so.6 e libSM.so.6, che su un Ubuntu minimale (22.04/24.04) mancano: le porto nell'AppImage
# accanto al binario (.NET cerca lì per prime). Le prendo dal sistema di costruzione, altrimenti scarico i pacchetti.
LIBDIR_SYS=/usr/lib/x86_64-linux-gnu
for lib in libICE.so.6 libSM.so.6; do
  if [[ ! -e "$LIBDIR_SYS/$lib" ]]; then
    ( cd "$WORK" && apt-get download libice6 libsm6 > /dev/null 2>&1 && for d in libice6_*.deb libsm6_*.deb; do dpkg-deb -x "$d" "$WORK/libs"; done ) || true
    [[ -e "$WORK/libs$LIBDIR_SYS/$lib" ]] && LIBDIR_SYS="$WORK/libs$LIBDIR_SYS"
  fi
  [[ -e "$LIBDIR_SYS/$lib" ]] || { echo "Manca $lib per l'AppImage (apt-get install libice6 libsm6)" >&2; exit 1; }
  cp -L "$LIBDIR_SYS/$lib" "$APPDIR/opt/rdpmanager/$lib"
  chmod 755 "$APPDIR/opt/rdpmanager/$lib"
done
cat > "$APPDIR/AppRun" <<'EOF'
#!/bin/sh
HERE="$(dirname "$(readlink -f "$0")")"
PATH="$PATH:/sbin:/usr/sbin"
# Senza ICU .NET termina subito («Couldn't find a valid ICU package»): in quel caso modalità invariante.
if [ -z "${DOTNET_SYSTEM_GLOBALIZATION_INVARIANT:-}" ] && ! ldconfig -p 2>/dev/null | grep -q 'libicuuc\.so'; then
  export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1
fi
exec "$HERE/opt/rdpmanager/RdpManager.Linux" "$@"
EOF
chmod 755 "$APPDIR/AppRun"

TOOL="$TOOLS/appimagetool-x86_64.AppImage"
if [[ ! -x "$TOOL" ]]; then
  # Nome temporaneo unico: due costruzioni in parallelo non scrivono lo stesso .part.
  curl -fsSL --retry 3 -o "$TOOL.$$.part" "https://github.com/AppImage/appimagetool/releases/download/continuous/appimagetool-x86_64.AppImage"
  chmod 755 "$TOOL.$$.part"
  mv -f "$TOOL.$$.part" "$TOOL"
fi
# Runtime dell'AppImage: appimagetool lo scaricherebbe da GitHub a ogni costruzione (e un errore di rete fa fallire
# il rilascio). Lo scarico una volta, con piu' tentativi, e lo tengo accanto ad appimagetool.
RUNTIME="$TOOLS/runtime-x86_64"
if [[ ! -s "$RUNTIME" ]]; then
  curl -fsSL --retry 5 --retry-all-errors --retry-delay 3 -o "$RUNTIME.$$.part" "https://github.com/AppImage/type2-runtime/releases/download/continuous/runtime-x86_64"
  mv -f "$RUNTIME.$$.part" "$RUNTIME"
fi
APPIMAGE="$OUT/RdpManager-${VERSION}-x86_64.AppImage"
rm -f "$APPIMAGE"
# Con l'opzione extract-and-run l'estrazione va sempre in /tmp/appimage_extracted_<hash> (hash fisso del file):
# un'altra costruzione o un processo rimasto appeso la' dentro fa fallire exec con «Text file busy».
# Estraggo quindi appimagetool una volta in una cartella propria di questa esecuzione ($WORK, ripulita dal trap).
mkdir -p "$WORK/tool"
cp -f "$TOOL" "$WORK/tool/appimagetool.AppImage"
chmod 755 "$WORK/tool/appimagetool.AppImage"
(cd "$WORK/tool" && ./appimagetool.AppImage --appimage-extract > "$WORK/extract.log" 2>&1) \
  || { cat "$WORK/extract.log" >&2; exit 1; }
built=0
for i in 1 2 3 4 5; do
  if ARCH=x86_64 "$WORK/tool/squashfs-root/AppRun" --no-appstream --runtime-file "$RUNTIME" "$APPDIR" "$APPIMAGE" > "$WORK/appimagetool.log" 2>&1; then built=1; break; fi
  grep -q 'Text file busy' "$WORK/appimagetool.log" || break
  echo "appimagetool: Text file busy (tentativo $i/5), riprovo" >&2
  sleep 2
done
[[ $built == 1 ]] || { cat "$WORK/appimagetool.log" >&2; exit 1; }
chmod 755 "$APPIMAGE"

# ---------- consegna in dist ----------
deliver() {
  # Copia in un nome temporaneo unico dentro dist e poi rinomina (atomico sullo stesso filesystem): chi legge in
  # parallelo vede il pacchetto vecchio intero o quello nuovo intero, mai assente o a metà.
  local src=$1 dst="$DIST/$(basename "$1")" i tmp="$DIST/.$(basename "$1").$$.part"
  for i in 1 2 3 4 5 6; do
    if cp -f "$src" "$tmp" 2> "$WORK/deliver.err" && mv -f "$tmp" "$dst" 2>> "$WORK/deliver.err"; then return 0; fi
    rm -f "$tmp" 2> /dev/null || true
    echo "Consegna di $(basename "$dst") non riuscita (tentativo $i/6): $(tr '\n' ' ' < "$WORK/deliver.err")" >&2
    sleep 2
  done
  echo "ERRORE: impossibile scrivere $dst (file aperto da un altro processo?)" >&2
  ls -l "$dst" >&2 || true
  { command -v fuser > /dev/null && fuser -v "$dst" >&2; } || true
  return 1
}
for f in "$DEB" "$RPM" "$APPIMAGE"; do deliver "$f"; done
ls -l "$DIST/$(basename "$DEB")" "$DIST/$(basename "$RPM")" "$DIST/$(basename "$APPIMAGE")"
