#!/bin/sh
# Run the released updater against the candidate ZIP without touching the desktop installation.
set -eu
cd "$(dirname "$0")/.."
version=$(sed -n 's:.*<Version>\([0-9.]*\)</Version>.*:\1:p' MusicWidget.csproj)
package="dist/MusicWidget-portable-$version-win-x64.zip"
[ -f "$package" ] || { echo 'Build the self-contained portable ZIP first.' >&2; exit 1; }
previous=dist/MusicWidget-portable-1.7.0-win-x64.zip
printf '%s  %s\n' b980ed8740201f2e211b532a07714517a70c43412e09448ade87e443456e24c2 "$previous" | sha256sum -c -
mkdir -p artifacts
work=$(mktemp -d artifacts/update-check.XXXXXXXX)
keys=$(mktemp -d)
trap 'rm -rf -- "$work" "$keys"' EXIT
ssh-keygen -q -t ed25519 -N '' -f "$keys/test"
cp "$keys/test.pub" "$work/key.pub"
cp "$package" "$work/release.zip"
python3 - "$work" "$previous" <<'PY'
import sys
from pathlib import Path
from zipfile import ZipFile
root = Path(sys.argv[1])
with ZipFile(sys.argv[2]) as old:
    for name in ('MusicWidget.dll', 'NAudio.Core.dll', 'NAudio.Wasapi.dll'):
        old.extract(name, root / 'baseline')
with ZipFile(root / 'release.zip') as release:
    for name in ('unsafe', 'broken'):
        directory = root / name
        directory.mkdir()
        with ZipFile(directory / 'release.zip', 'w') as bad:
            if name == 'unsafe':
                bad.writestr('../escaped.txt', 'must not escape')
            bad.writestr('MusicWidget.dll', release.read('MusicWidget.dll'))
            bad.writestr('MusicWidget.exe', b'not an executable')
PY
for fixture in "$work" "$work/unsafe" "$work/broken"; do
    python3 scripts/sign-windows-update.py FixtureReleaseDriveFile_170 --key "$keys/test" --package "$fixture/release.zip"
done
fixture=$(wslpath -w "$(realpath "$work")")
dotnet.exe build tests/MusicWidget.Regression.csproj -c Release \
    --artifacts-path "$fixture\\build" -o "$fixture\\client" -p:UpdateBaseline="$fixture\\baseline"
cmp "$work/baseline/MusicWidget.dll" "$work/client/MusicWidget.dll"
"$work/client/MusicWidget.Regression.exe" --suite Updates --fixture "$fixture" \
    --baseline "$(wslpath -w "$(realpath "$previous")")" --candidate "$version" \
    --snapshots "artifacts\\qa-$version" "$@"
