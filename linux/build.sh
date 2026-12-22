#!/bin/sh
set -eu
cd "$(dirname "$0")/.."
version=$(sed -n 's:.*<Version>\([0-9.]*\)</Version>.*:\1:p' MusicWidget.csproj)
[ -n "$version" ]
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
name=music-widget-$version
out=$PWD/dist
mkdir -p "$out" "$work/$name"
app=$work/$name
install -m644 linux/players.py linux/widget.css docs/icon.png LICENSE "$app/"
mkdir "$app/backgrounds"
install -m644 linux/backgrounds/*.jpg "$app/backgrounds/"
install -m755 linux/widget.py "$app/widget.py"
printf '%s\n' "$version" > "$app/VERSION"
install -m644 README.md "$app/"
tar -C "$work" -czf "$out/$name-linux.tar.gz" "$name"
pkg=$work/deb
mkdir -p "$pkg/DEBIAN" "$pkg/usr/bin" "$pkg/usr/share/music-widget"
install -m644 "$app/players.py" "$app/widget.css" "$app/icon.png" "$app/VERSION" "$pkg/usr/share/music-widget/"
install -m755 "$app/widget.py" "$pkg/usr/share/music-widget/"
cp -r "$app/backgrounds" "$pkg/usr/share/music-widget/"
install -Dm644 LICENSE "$pkg/usr/share/doc/music-widget/copyright"
install -Dm644 linux/music-widget.desktop "$pkg/usr/share/applications/io.github.Wayan123.MusicWidget.desktop"
install -Dm644 docs/icon.png "$pkg/usr/share/pixmaps/music-widget.png"
ln -s ../share/music-widget/widget.py "$pkg/usr/bin/music-widget"
cat > "$pkg/DEBIAN/control" <<EOF
Package: music-widget
Version: $version
Architecture: all
Maintainer: Wayan123 <Wayan123@users.noreply.github.com>
Section: sound
Priority: optional
Depends: python3 (>= 3.10), python3-gi, python3-gi-cairo, gir1.2-gtk-3.0, mpv, default-dbus-session-bus | dbus-session-bus
Recommends: yt-dlp, vlc
Homepage: https://github.com/Wayan123/Simple-Music-Widget
Description: Compact desktop player and MPRIS controller
 Play local music and YouTube audio or control compatible desktop apps.
EOF
dpkg-deb --build --root-owner-group "$pkg" "$out/music-widget_${version}_all.deb"
cd "$out"
sha256sum "music-widget_${version}_all.deb" "$name-linux.tar.gz" > "$name-linux-SHA256SUMS.txt"
sha256sum -c "$name-linux-SHA256SUMS.txt"
