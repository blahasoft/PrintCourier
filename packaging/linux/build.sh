#!/bin/bash
# Builds dist/printcourier-<version>-linux-<x64|arm64>.tar.gz and dist/printcourier_<version>_<amd64|arm64>.deb: build.sh [x64|arm64]
set -euo pipefail
cd "$(dirname "$0")/../.."
arch=${1:-x64}; [ "$arch" = x64 ] && deb=amd64 || deb=$arch
version=$(sed -n 's|.*<Version>\(.*\)</Version>.*|\1|p' Directory.Build.props)
work=$(mktemp -d); trap 'rm -rf "$work"' EXIT
mkdir -p dist

dotnet publish src/PrintCourier.Desktop -c Release -r "linux-$arch" --self-contained -p:PublishSingleFile=true -p:DebugType=none \
  -o "$work/program" -nologo -v q
rm -f "$work"/program/*.pdb "$work"/program/*.xml

name=printcourier-$version-linux-$arch; tar=$work/$name
mkdir -p "$tar"; cp -r "$work/program" "$tar/program"
cp LICENSE.md THIRD-PARTY-NOTICES.md packaging/linux/{install.sh,printcourier.desktop,printcourier.service} "$tar/"
cp src/PrintCourier.Desktop/Assets/icon.png "$tar/printcourier.png"
chmod 755 "$tar/install.sh" "$tar/program/printcourier"
tar -C "$work" --owner=0 --group=0 -czf "dist/$name.tar.gz" "$name"

root=$work/deb
install -d "$root"/{DEBIAN,usr/lib/printcourier,usr/bin,usr/share/applications,usr/share/icons/hicolor/256x256/apps,usr/lib/systemd/user,usr/share/doc/printcourier}
cp "$work"/program/* "$root/usr/lib/printcourier/"
chmod 644 "$root"/usr/lib/printcourier/*; chmod 755 "$root/usr/lib/printcourier/printcourier"
ln -s ../lib/printcourier/printcourier "$root/usr/bin/printcourier"
install -m 644 packaging/linux/printcourier.desktop "$root/usr/share/applications/"
sed 's|^ExecStart=|ExecStart=/usr/bin/|' packaging/linux/printcourier.service > "$root/usr/lib/systemd/user/printcourier.service"
install -m 644 src/PrintCourier.Desktop/Assets/icon.png "$root/usr/share/icons/hicolor/256x256/apps/printcourier.png"
install -m 644 LICENSE.md "$root/usr/share/doc/printcourier/copyright"
install -m 644 THIRD-PARTY-NOTICES.md "$root/usr/share/doc/printcourier/"
cat > "$root/DEBIAN/control" <<CONTROL
Package: printcourier
Version: $version
Architecture: $deb
Maintainer: Jan Bláha <https://github.com/blahasoft/PrintCourier>
Installed-Size: $(du -sk "$root/usr" | cut -f1)
Depends: libc6, libstdc++6, zlib1g, libssl3t64 | libssl3 | libssl1.1, ca-certificates, libfontconfig1, libx11-6, libice6, libsm6
Recommends: cups, xdg-utils, libnotify-bin
Section: utils
Priority: optional
Homepage: https://github.com/blahasoft/PrintCourier
Description: Print agent for web pages and servers
 Prints labels (ZPL) and PDF files on the printers of this computer without
 a print dialog, for web pages in the browser and for a server it is paired
 with, and reports the status of the printers.
CONTROL
chmod -R u+w,go-w "$root"; find "$root" -type d -exec chmod 755 {} +
dpkg-deb --root-owner-group -Zxz --build "$root" "dist/printcourier_${version}_$deb.deb" > /dev/null
ls -la dist
