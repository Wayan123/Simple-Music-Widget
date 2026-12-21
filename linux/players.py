"""Playback transports. Only owned subprocesses are stopped by the widget."""
import base64
import http.client
import json
import os
import queue
import secrets
import shutil
import signal
import socket
import subprocess
import tempfile
import threading
import time
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass
from pathlib import Path
from urllib.parse import unquote

from gi.repository import Gio, GLib

MPV_PROPERTIES = ('filename', 'metadata', 'pause', 'duration', 'time-pos', 'seekable')
MPV_QUERY = b''.join(json.dumps({'command': ['get_property', prop], 'request_id': i}).encode() + b'\n'
                     for i, prop in enumerate(MPV_PROPERTIES, 1))


@dataclass(frozen=True)
class Track:
    title: str
    path: str = ''
    video: str = ''

    @classmethod
    def local(cls, path):
        return cls(Path(path).stem, str(Path(path).absolute()))


@dataclass(frozen=True)
class Snapshot:
    title: str
    artist: str
    source: str
    playing: bool
    position: float
    duration: float
    seekable: bool = True
    track_id: str = ''


def terminate(process):
    if process.poll() is None:
        process.terminate()
        try:
            process.wait(timeout=1)
        except subprocess.TimeoutExpired:
            process.kill()
            process.wait()


def youtube_args():
    args = ['yt-dlp', '--ignore-config', '--no-warnings', '--encoding', 'utf-8']
    if shutil.which('node'):
        args += ['--js-runtimes', 'node']
    return args


def cancel_download(process):
    if process.poll() is None:
        try:
            # Stop the extractor and its JavaScript runtime together.
            os.killpg(process.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
        process.wait()


class Search:
    def __init__(self, value, callback):
        self.cancelled = False
        args = [*youtube_args(), '--flat-playlist', '--print', '%(id)s|%(title)s', '--', 'ytsearch6:' + value]
        self.process = subprocess.Popen(args, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                                        stdin=subprocess.DEVNULL, encoding='utf-8', errors='replace',
                                        start_new_session=True)
        threading.Thread(target=self._read, args=(callback,), daemon=True).start()

    def _read(self, callback):
        try:
            output, _ = self.process.communicate(timeout=50)
        except subprocess.TimeoutExpired:
            cancel_download(self.process)
            output = ''
        if not self.cancelled:
            GLib.idle_add(callback, self, output.splitlines() if not self.process.returncode else [])

    def close(self):
        self.cancelled = True
        cancel_download(self.process)


def audio_filter(eq, volume):
    chain = []
    if any(eq):
        bass, mid, treble = eq
        chain.extend(['aresample=44100', f'bass=f=120:g={bass}', f'equalizer=f=1000:t=q:w=1:g={mid}',
                      f'treble=f=6000:g={treble}'])
    chain.extend([f'volume={max(100, volume)/100:g}', 'alimiter=limit=0.95:level=0'])
    return '@boost:lavfi=[' + ','.join(chain) + ']'


class Session:
    def __init__(self, kind, paths, volume, loop, callback, video='', eq=(0, 0, 0)):
        self.kind = kind
        self.volume = volume
        self.download = None
        self.commands = queue.Queue()
        self.closed = threading.Event()
        self.callback = callback
        self.directory = tempfile.TemporaryDirectory(prefix='music-widget-')
        self.socket_path = self.directory.name + '/ipc'
        if kind == 'vlc':
            self.vlc_duration = 0
            with socket.socket() as reservation:
                reservation.bind(('127.0.0.1', 0))
                self.port = reservation.getsockname()[1]
            password = secrets.token_hex(24)
            self.auth = 'Basic ' + base64.b64encode((':' + password).encode()).decode()
            args = ['vlc', '--ignore-config', '--no-one-instance', '--no-media-library', '--no-qt-recentplay',
                    '--no-qt-privacy-ask', '--play-and-exit', '--extraintf=http', '--http-host=127.0.0.1',
                    '--http-port=' + str(self.port), '--http-password=' + password]
        else:
            args = ['mpv', '--no-config', '--no-terminal', '--no-resume-playback', '--no-ytdl',
                    '--input-ipc-server=' + self.socket_path]
            if kind == 'internal':
                args += ['--no-video', '--audio-display=no', f'--volume={min(volume, 100)}',
                         '--loop-file=' + ('inf' if loop and not video else 'no')]
                args.append('--af=' + audio_filter(eq, volume))
            else:
                args.append('--force-window=yes')
                if os.environ.get('MUSIC_WIDGET_MPV_VO') == 'x11':
                    args.append('--vo=x11')
        try:
            if video:
                # A media pipe cannot seek beyond its buffer. Pass the URL through stdin, not argv.
                stream = [*youtube_args(), '--quiet', '--no-progress', '--no-playlist', '--check-formats',
                          '-f', 'bestaudio[ext=m4a]/bestaudio', '--print', 'urls', '--',
                          'https://www.youtube.com/watch?v=' + video]
                self.download = subprocess.Popen(stream, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                                 stderr=subprocess.DEVNULL, start_new_session=True)
                args.append('--playlist=-')
            else:
                args += ['--', *paths]
            self.process = subprocess.Popen(args, stdin=self.download.stdout if video else subprocess.DEVNULL,
                                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        except OSError:
            if self.download:
                cancel_download(self.download)
            self.directory.cleanup()
            raise
        finally:
            if self.download:
                self.download.stdout.close()
        self.worker = threading.Thread(target=self._run, daemon=True)
        self.worker.start()

    def send(self, command, value=None):
        self.commands.put((command, value))

    def close(self):
        self.closed.set()
        self.commands.put((None, None))
        if self.download:
            cancel_download(self.download)
        terminate(self.process)
        self.directory.cleanup()

    def _run(self):
        connected = False
        start = time.monotonic()
        command = (None, None)
        error = False
        connection = reader = None
        try:
            while not self.closed.is_set() and self.process.poll() is None:
                if not connected and time.monotonic() - start > (50 if self.download else 20):
                    raise TimeoutError()
                try:
                    if self.kind == 'vlc':
                        snapshot = self._vlc(*command)
                    else:
                        if reader is None:
                            if connection is None:
                                connection = socket.socket(socket.AF_UNIX)
                                connection.settimeout(3)
                            connection.connect(self.socket_path)
                            reader = connection.makefile('rb')
                        snapshot = self._mpv(connection, reader, *command)
                except (FileNotFoundError, ConnectionRefusedError):
                    if connected:
                        raise
                    self.closed.wait(.1)
                    continue
                if snapshot:
                    connected = True
                    GLib.idle_add(self.callback, self, snapshot, False)
                elif not connected:
                    self.closed.wait(.1)
                    continue
                try:
                    command = self.commands.get(timeout=.25)
                except queue.Empty:
                    command = (None, None)
        except (OSError, ValueError, KeyError, http.client.HTTPException):
            try:
                # mpv closes its IPC socket before the audio device drains the last buffer.
                self.process.wait(timeout=3)
            except subprocess.TimeoutExpired:
                error = True
        finally:
            if reader:
                reader.close()
            if connection:
                connection.close()
            if not self.closed.is_set():
                download_failed = self.download is not None and self.download.poll() not in (None, 0)
                GLib.idle_add(self.callback, self, None, error or download_failed or not connected or self.process.returncode != 0)

    def _vlc(self, command, value):
        action = {'toggle': 'pl_pause', 'previous': 'pl_previous', 'next': 'pl_next'}.get(command)
        if command == 'seek' and self.vlc_duration:
            # VLC accepts fractional percentages, not fractional seconds.
            action = f'seek&val={100 * value / self.vlc_duration:.4f}%25'
        endpoint = '/requests/status.json' + ('?command=' + action if action else '')
        client = http.client.HTTPConnection('127.0.0.1', self.port, timeout=3)
        try:
            client.request('GET', endpoint, headers={'Authorization': self.auth})
            response = client.getresponse()
            if response.status != 200:
                raise OSError('VLC status unavailable')
            data = json.loads(response.read(1024 * 1024))
        finally:
            client.close()
        if data.get('state') not in ('playing', 'paused'):
            return None
        tags = data.get('information', {}).get('category', {}).get('meta', {})
        name = unquote(tags.get('filename', ''))
        title = tags.get('title')
        self.vlc_duration = length = data.get('length', 0)
        return Snapshot(title if title and title != name else Path(name).stem, tags.get('artist', ''),
                        'VLC', data['state'] == 'playing', length * data.get('position', 0), length)

    def _mpv(self, connection, reader, command, value):
        def send(args):
            connection.sendall(json.dumps({'command': args}).encode() + b'\n')

        if command == 'volume':
            # Adjust the existing lavfi volume stage. Replacing "af" drains the output buffer.
            if value < 100:
                send(['set_property', 'volume', value])
            if max(value, self.volume) > 100:
                send(['af-command', 'boost', 'volume', f'{max(100, value)/100:g}'])
            if value >= 100 and self.volume < 100:
                send(['set_property', 'volume', 100])
            self.volume = value
        elif command:
            actions = {'toggle': ['cycle', 'pause'], 'previous': ['playlist-prev', 'weak'],
                       'next': ['playlist-next', 'force'], 'seek': ['seek', value, 'absolute+exact'],
                       'loop': ['set_property', 'loop-file', 'inf' if value else 'no']}
            send(actions[command])
        connection.sendall(MPV_QUERY)
        values = {}
        while len(values) < len(MPV_PROPERTIES):
            line = reader.readline(1024 * 1024)
            if not line:
                raise ConnectionResetError()
            reply = json.loads(line)
            idx = reply.get('request_id', 0)
            if idx:
                values[MPV_PROPERTIES[idx-1]] = reply.get('data')
        if values['time-pos'] is None:
            return None
        tags = {k.lower(): v for k, v in (values['metadata'] or {}).items()}
        name = tags.get('title') or Path(values['filename'] or '').stem
        return Snapshot(name, tags.get('artist', ''), 'mpv', not values['pause'], values['time-pos'],
                        values['duration'] or 0, bool(values['seekable']))


class Mpris:
    """Read the authoritative clock off the GTK thread; never send global media keys."""
    interface = 'org.mpris.MediaPlayer2.Player'
    path = '/org/mpris/MediaPlayer2'

    def __init__(self, render):
        self.render = render
        self.target = None
        self.bus = None
        self.busy = False
        self.generation = 0
        self.worker = ThreadPoolExecutor(max_workers=1, thread_name_prefix='mpris')

    def clear(self):
        self.target = None
        self.generation += 1

    def poll(self):
        if self.busy:
            return
        self.busy = True
        self.worker.submit(self._read, self.generation)

    def close(self):
        self.clear()
        self.worker.shutdown(wait=False, cancel_futures=True)

    def _read(self, generation):
        selected = None
        current = None
        try:
            if not self.bus:
                self.bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
            names, = self.bus.call_sync('org.freedesktop.DBus', '/org/freedesktop/DBus', 'org.freedesktop.DBus',
                                        'ListNames', None, None, Gio.DBusCallFlags.NONE, 1000, None).unpack()
            for name in names:
                if not name.startswith('org.mpris.MediaPlayer2.'):
                    continue
                try:
                    props, = self.bus.call_sync(name, self.path, 'org.freedesktop.DBus.Properties', 'GetAll',
                                                GLib.Variant('(s)', (self.interface,)), None,
                                                Gio.DBusCallFlags.NO_AUTO_START, 600, None).unpack()
                except GLib.Error:
                    continue
                status = props.get('PlaybackStatus')
                if status not in ('Playing', 'Paused'):
                    continue
                meta = props.get('Metadata', {})
                source = name.split('.')[3]
                title = meta.get('xesam:title') or Path(unquote(meta.get('xesam:url', ''))).stem or source
                selected = name
                track_id = meta.get('mpris:trackid', '')
                current = Snapshot(title, ', '.join(meta.get('xesam:artist', [])), source,
                                   status == 'Playing', props.get('Position', 0)/1e6, meta.get('mpris:length', 0)/1e6,
                                   bool(props.get('CanSeek') and props.get('CanControl') and track_id), track_id)
                if current.playing:
                    break
        except GLib.Error:
            self.bus = None
        finally:
            GLib.idle_add(self._deliver, generation, selected, current)

    def _deliver(self, generation, selected, current):
        self.busy = False
        if generation == self.generation:
            self.target = selected
            self.render(current)

    def send(self, command, seconds=0, track_id=''):
        if self.target and self.bus:
            args = None
            if command == 'seek':
                method = 'SetPosition'
                args = GLib.Variant('(ox)', (track_id, round(seconds * 1e6)))
            else:
                method = {'toggle': 'PlayPause', 'next': 'Next', 'previous': 'Previous'}[command]
            self.bus.call(self.target, self.path, self.interface, method, args, None,
                          Gio.DBusCallFlags.NO_AUTO_START, 1000, None, None)
