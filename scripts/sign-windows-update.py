"""Create a signed GitHub release asset for a Windows x64 ZIP stored on Drive."""
import argparse
import base64
import hashlib
import json
from pathlib import Path
import re
import subprocess
import xml.etree.ElementTree as ET


def main():
    root = Path(__file__).resolve().parents[1]
    version = ET.parse(root / 'MusicWidget.csproj').findtext('.//Version')
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('file_id', help='Google Drive file ID of the portable ZIP, not the EXE')
    parser.add_argument('--key', required=True, type=Path, help='OpenSSH signing key or public key loaded in ssh-agent')
    parser.add_argument('--package', type=Path, default=root / 'dist' / f'MusicWidget-portable-{version}-win-x64.zip')
    args = parser.parse_args()
    if not re.fullmatch(r'[A-Za-z0-9_-]{10,128}', args.file_id):
        parser.error('Expected a Drive ID, not a URL')
    size = args.package.stat().st_size
    if not 0 < size <= 256 * 1024 * 1024:
        parser.error('ZIP must be between 1 byte and 256 MiB')
    sha = hashlib.sha256()
    with args.package.open('rb') as stream:
        while block := stream.read(1024 * 1024):
            sha.update(block)
    payload = json.dumps(dict(Version=version, FileId=args.file_id, Size=size, Sha256=sha.hexdigest()),
                         separators=(',', ':')).encode('ascii')
    signature = subprocess.run(['ssh-keygen', '-Y', 'sign', '-f', str(args.key), '-n', 'music-widget-win-x64'],
                               input=payload, stdout=subprocess.PIPE, check=True).stdout
    if not signature.startswith(b'-----BEGIN SSH SIGNATURE-----'):
        raise ValueError('No SSH signature returned')
    envelope = {'Payload': base64.b64encode(payload).decode('ascii'), 'Signature': base64.b64encode(signature).decode('ascii')}
    output = args.package.with_name('MusicWidget-win-x64.update.json')
    output.write_text(json.dumps(envelope) + '\n', encoding='ascii')
    print(f'{output}: v{version}, {size} bytes, SHA-256 {sha.hexdigest()}')


if __name__ == '__main__':
    main()
