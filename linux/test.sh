#!/bin/sh
set -eu
cd "$(dirname "$0")/.."
export GDK_BACKEND=x11 QT_QPA_PLATFORM=xcb MUSIC_WIDGET_MPV_VO=x11 NO_AT_BRIDGE=1 MW_PRIVATE_TEST_BUS=1
unset WAYLAND_DISPLAY
XDG_RUNTIME_DIR=$(mktemp -d)
export XDG_RUNTIME_DIR
trap 'rm -rf -- "$XDG_RUNTIME_DIR"' EXIT
xvfb-run -a dbus-run-session -- /usr/bin/python3 -B linux/test_widget.py "$@"
