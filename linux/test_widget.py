"""Run in a disposable session: dbus-run-session -- xvfb-run -a /usr/bin/python3 linux/test_widget.py"""
import array
import json
import socket
import os
import re
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from unittest.mock import patch

from widget import Gdk, Gtk, Widget, Track, Store, install_style


def wait(check, message, timeout=9):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        while Gtk.events_pending():
            Gtk.main_iteration_do(False)
        if check():
            return
        time.sleep(.02)
    raise AssertionError(message)


def pause_for(seconds):
    until = time.monotonic() + seconds
    wait(lambda: time.monotonic() > until, 'timer stalled')


def capture(win, filename=None):
    pause_for(.25)
    width, height = win.get_size()
    # Capture the displayed Xvfb region without marking GTK's painted surface dirty.
    x, y = win.get_window().get_root_coords(0, 0)
    pixels = Gdk.pixbuf_get_from_window(win.get_screen().get_root_window(), x, y, width, height)
    target = Path('docs/linux-widget.png') if '--capture' in sys.argv else Path('artifacts/linux-widget.png')
    if filename:
        target = Path('artifacts') / filename
    target.parent.mkdir(exist_ok=True)
    pixels.savev(str(target), 'png', [], [])


def mpv_property(session, name):
    with socket.socket(socket.AF_UNIX) as ipc:
        ipc.settimeout(2)
        ipc.connect(session.socket_path)
        ipc.sendall(json.dumps({'command': ['get_property', name], 'request_id': 1}).encode() + b'\n')
        with ipc.makefile('rb') as reader:
            for line in reader:
                response = json.loads(line)
                if response.get('request_id') == 1:
                    return response['data']
    raise AssertionError(f'mpv did not report {name}')


def live_gain(folder):
    from players import Session
    tone = folder / 'probe.wav'
    peaks = folder / 'peaks'
    subprocess.run(['ffmpeg', '-loglevel', 'error', '-f', 'lavfi', '-i',
                    'sine=frequency=440:duration=3.5', str(tone)], check=True)
    # Measure the real filter output against mpv's null clock, independent of PulseAudio latency.
    launch = subprocess.Popen
    def instrument(args, **kwargs):
        index = args.index('--')
        args[index:index] = ['--ao=null', '--audio-buffer=0.05',
                             '--af-add=@probe:lavfi=[astats=metadata=1:reset=1,'
                             f'ametadata=print:key=lavfi.astats.Overall.Peak_level:file={peaks}]']
        return launch(args, **kwargs)

    def on_snapshot(session, snapshot, error):
        nonlocal ready
        ready = snapshot is not None and snapshot.position > .1

    ready = False
    with patch.object(subprocess, 'Popen', instrument):
        session = Session('internal', [str(tone)], 100, False, on_snapshot)
    try:
        wait(lambda: ready, 'probe did not play')
        start = mpv_property(session, 'time-pos')
        clock = time.monotonic()
        for level in (105, 155, 200, 160, 125, 100):
            session.send('volume', level)
            pause_for(.4)
        drift = time.monotonic() - clock - (mpv_property(session, 'time-pos') - start)
        assert abs(drift) < .12, f'Boost stalled playback by {drift:.3f}s'
        assert session.process.wait(timeout=4) == 0
        db = [float(value) for value in re.findall(r'Overall.Peak_level=(\S+)', peaks.read_text())]
        assert min(db[1:-1]) > -18.2, 'audio dropped out during gain change'
        assert -12.2 < max(db) < -11.9 and -18.2 < db[-2] < -17.9, 'gain did not rise and return'
        print(f'PASS mpv live gain up/down, peak {max(db):.2f} dBFS, drift {drift:.3f}s')
    finally:
        session.close()


def measured_boost():
    from players import audio_filter
    graph = audio_filter((0, 0, 0), 200).split('lavfi=[', 1)[1].removesuffix(']')
    def peak(level):
        samples = subprocess.check_output(['ffmpeg', '-loglevel', 'error', '-f', 'lavfi', '-i',
                                           f'sine=duration=0.2,volume={level}', '-af', graph,
                                           '-f', 'f32le', '-'])
        return max(array.array('f', samples))
    quiet, loud = peak(1), peak(7)
    assert .24 < quiet < .26 and .94 < loud < .96, (quiet, loud)
    print(f'PASS 200% gain: 0.125 -> {quiet:.3f}, limited peak {loud:.3f}')


def run(folder):
    app = Gtk.Application(application_id='io.github.Wayan123.MusicWidget.Test')
    app.register()
    install_style()
    win = Widget(app)
    # Xvfb starts the pointer over the centered widget, obscuring captures with tooltips.
    win.get_display().get_default_seat().get_pointer().warp(win.get_screen(), 0, 0)
    win.show_all()
    def fraction():
        return win.progress.get_value() / win.duration if win.duration else 0
    measured_boost()
    live_gain(folder)
    from xml.etree import ElementTree
    expected = ElementTree.parse('MusicWidget.csproj').findtext('.//Version')
    wait(lambda: win.get_mapped(), 'widget did not appear')
    assert win.version.get_mapped() and win.version.get_text() == 'v' + expected, 'wrong build version'
    files = [folder / 'First track.wav', folder / 'Second song.flac']
    title = 'Hiraeth — Perjalanan Melintasi Langit dan Lautan'
    for index, path in enumerate(files):
        args = ['-metadata', 'title=' + title, '-metadata', 'artist=Uji Musik'] if index else []
        subprocess.run(['ffmpeg', '-loglevel', 'error', '-f', 'lavfi', '-i', 'anullsrc=r=44100', '-t', '16', *args, str(path)], check=True)
    tracks = [Track.local(p) for p in files]
    try:
        win.volume.set_value(0)
        win.settings_button.clicked()
        assert win.settings.get_visible() and not win.panel.get_visible()
        assert win.scene_image is None and win.scene_timer is None
        for name in ('mountains', 'sunset', 'aurora'):
            win.scenes[name].clicked()
            assert win.scene_image and win.scene_name == name and win.scene_timer is None
            win.settings_button.clicked()
            capture(win, 'gtk-' + name + '.png')
            win.settings_button.clicked()
        win.themes[1].clicked()
        capture(win, 'gtk-light.png')
        win.scenes['auto'].clicked()
        first = win.scene_name
        assert win.scene_timer is not None
        win.rotate_scene()
        assert win.scene_name != first and win.store.scene == 'auto'
        win.hide()
        assert win.scene_timer is None
        win.show()
        assert win.scene_timer is not None
        win.themes[2].clicked()
        win.glass.set_active(True)
        win.pin.set_active(False)
        win.scrolling.set_active(False)
        win.presets[1].clicked()
        win.language.clicked()
        capture(win, 'gtk-ocean.png')
        win.settings_button.clicked()
        saved = Store()
        assert saved.scene == 'auto'
        assert saved.theme == 'ocean' and saved.glass and not saved.pin and not saved.scroll and saved.eq[0] > 0
        win.play(tracks, 0)
        wait(lambda: win.playing and fraction() > 0, 'EQ did not play')
        child = win.session.process
        win.settings_button.clicked()
        win.reset.clicked()
        assert win.scene_image is None and win.scene_timer is None
        assert win.session.process is child and child.poll() is None
        win.language.clicked()
        win.settings_button.clicked()
        assert Store().eq == [0, 0, 0] and Store().scroll and Store().pin and not Store().glass
        win.stop()
        print('PASS settings, themes, saved EQ and reset without interruption')
        for kind in ('internal', 'mpv', 'vlc'):
            started = time.monotonic()
            win.play(tracks, 0, kind)
            opening = win.artist.text
            assert opening and win.title.text == 'First track'
            wait(lambda: win.title.text == 'First track' and fraction() > 0, kind + ': no clock')
            print(f'{kind} WAV: selection to first positive position {(time.monotonic()-started)*1000:.0f} ms')
            assert win.artist.text != opening
            wait(lambda: fraction() > .02, kind + ': clock stalled')
            child = win.session.process
            win.toggle.clicked()
            wait(lambda: not win.playing, kind + ': pause failed')
            paused = fraction()
            pause_for(.6)
            assert abs(fraction() - paused) < .015
            for seconds in (12.5, 4.5):
                win.progress.set_value(seconds)
                wait(lambda: not win.playing and abs(win.position - seconds) < .25, kind + ': paused seek failed')
            if kind == 'internal':
                win.volume_button.clicked()
                assert not win.boost.get_active() and win.volume.get_adjustment().get_upper() == 100
                win.boost.set_active(True)
                assert win.volume.get_value() == 0
                filters = mpv_property(win.session, 'af')
                win.volume.set_value(175)
                capture(win, 'gtk-boost.png')
                assert filters and filters == mpv_property(win.session, 'af'), 'Boost replaced the live audio chain'
                win.boost.set_active(False)
                assert win.volume.get_value() == 100 and win.session.process is child
                win.volume.set_value(0)
                win.volume_button.clicked()
            win.toggle.clicked()
            wait(lambda: win.playing and win.position > 4.8, kind + ': resume failed')
            if kind == 'internal':
                win.boost.set_active(True)
                position = mpv_property(win.session, 'time-pos')
                for level in (105, 155, 200, 160, 125, 75, 100, 0):
                    win.volume.set_value(level)
                    pause_for(.16)
                    assert win.playing and win.session.process is child
                    current = mpv_property(win.session, 'time-pos')
                    assert current > position, f'playback stopped at {level}%'
                    position = current
                assert filters == mpv_property(win.session, 'af')
                assert mpv_property(win.session, 'volume') == 0
                win.boost.set_active(False)
                print('PASS slider up/down and mute without replacing mpv filters')
            win.next.clicked()
            wait(lambda: win.title.text == title and win.artist.text == 'Uji Musik', kind + ': tags missing')
            wait(lambda: win.title.offset > 1, 'long title did not scroll')
            if kind == 'internal' and '--youtube' not in sys.argv:
                win.volume_button.clicked()
                capture(win)
                win.volume_button.clicked()
            win.previous.clicked()
            wait(lambda: win.title.text == 'First track' and win.title.offset == 0 and win.playing, 'previous did not reset marquee')
            win.stop()
            wait(lambda: child.poll() is not None, 'owned player survived stop')
            print('PASS', kind, 'playback, metadata, controls and cleanup')
        short = folder / 'Short.wav'
        subprocess.run(['ffmpeg', '-loglevel', 'error', '-i', str(files[0]), '-t', '1.3', str(short)], check=True)
        win.loop.clicked()
        win.play([Track.local(short), tracks[0]], 0)
        wait(lambda: fraction() > .5, 'short file did not play')
        wait(lambda: win.title.text == 'Short' and 0 < fraction() < .4, 'loop failed')
        win.loop.clicked()
        wait(lambda: win.title.text == 'First track' and win.playing, 'queue did not advance')
        win.stop()
        win.repeat.clicked()
        wait(lambda: win.title.text == 'First track' and win.playing, 'repeat failed')
        win.stop()
        print('PASS loop, queue and repeat')
        win.language.clicked()
        assert Store().lang == 'id'
        win.language.clicked()
        assert Store().lang == 'en'
        win.search_button.clicked()
        win.query.set_text('Scott Buckley Hiraeth')
        win.query.emit('activate')
        win.query.set_text('different')
        assert not win.search_job and not win.results
        print('PASS language persistence and search cancellation')
        # VLC's FLAC demuxer can report EOF on seek in a file made entirely of silent frames.
        external_track = folder / 'External.flac'
        subprocess.run(['ffmpeg', '-loglevel', 'error', '-f', 'lavfi', '-i', 'sine=frequency=440',
                        '-t', '16', '-metadata', 'title=' + title, '-metadata', 'artist=Uji Musik',
                        str(external_track)], check=True)
        with subprocess.Popen(['vlc', '--ignore-config', '--no-one-instance', '-I', 'dummy', '--aout=dummy', '--extraintf=dbus', '--play-and-exit', str(external_track)], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) as external:
            try:
                wait(lambda: win.title.text == title and win.playing and fraction() > .01, 'MPRIS not detected')
                win.toggle.clicked()
                wait(lambda: not win.playing and win.title.text == title, 'MPRIS pause')
                assert win.progress.get_sensitive(), 'VLC position control is disabled'
                win.progress.set_value(10)
                wait(lambda: abs(win.position - 10) < 1 and not win.playing, 'MPRIS seek')
                win.toggle.clicked()
                wait(lambda: win.playing and win.position > 10.3, 'MPRIS resume')
                print('PASS external VLC MPRIS paused seek and resume')
                win.play(tracks, 0)
                wait(lambda: win.title.text == 'First track' and win.playing, 'owned priority')
                win.stop()
                wait(lambda: win.title.text == title and win.playing, 'MPRIS handoff')
                assert external.poll() is None
                print('PASS external VLC via MPRIS and session handoff')
            finally:
                external.terminate()
        if '--youtube' in sys.argv:
            win.query.set_text('Scott Buckley Hiraeth')
            win.query.emit('activate')
            wait(lambda: not win.search_job, 'YouTube search timed out', 55)
            assert win.results, 'No YouTube results: ' + str(win.search_error)
            selected = next(i for i, track in enumerate(win.results) if track.video == 'XPZL2yFOeA8')
            started = time.monotonic()
            win.rows.get_children()[selected].get_children()[0].clicked()
            opening = win.artist.text
            win.language.clicked()
            assert win.artist.text != opening and win.title.text == win.results[selected].title
            win.language.clicked()
            assert win.artist.text == opening
            wait(lambda: not win.queue or (win.playing and fraction() > 0),
                 'YouTube playback did not advance', 70)
            print(f'YouTube: selection to first positive position {(time.monotonic()-started)*1000:.0f} ms')
            assert win.playing and win.title.text == win.results[selected].title, 'YouTube playback failed'
            assert win.artist.text != opening
            wait(lambda: fraction() > .003, 'stream clock stalled')
            assert Store().history[0].video == 'XPZL2yFOeA8'
            win.toggle.clicked()
            wait(lambda: not win.playing, 'YouTube pause')
            for seconds in (220, 30):
                win.progress.set_value(seconds)
                wait(lambda: abs(win.position - seconds) < 1 and not win.playing, 'YouTube paused seek', 15)
            win.toggle.clicked()
            wait(lambda: win.playing and win.position > 30.5, 'YouTube resume')
            print('PASS YouTube search, muted playback, history, pause and resume:', win.elapsed.get_text())
            win.summon()
            win.expand()
            wait(lambda: win.get_size().width > 500, 'expand failed')
            win.search_button.clicked()
            win.toggle.grab_focus()
            capture(win)
            win.remove(win.results[selected])
            assert not Store().history
            win.play(win.results, selected)
            stream = win.session.download
            win.play(tracks, 0)
            wait(lambda: stream.poll() is not None and win.title.text == 'First track' and win.playing,
                 'switching to a local file did not cancel the stream')
            assert not Store().history
            print('PASS cancelled stream cleanup and history removal')
    except AssertionError:
        print('Window:', win.source.get_text(), win.title.text, win.artist.text, win.elapsed.get_text(),
              'index', win.index, 'player exit', win.session.process.poll() if win.session else None)
        raise
    finally:
        win.destroy()


if __name__ == '__main__':
    if not os.environ.get('MW_PRIVATE_TEST_BUS'):
        raise SystemExit('Run via linux/test.sh to isolate the desktop and session bus.')
    with tempfile.TemporaryDirectory() as path:
        os.environ['XDG_CONFIG_HOME'] = path
        os.environ['XDG_DATA_HOME'] = path
        os.environ['XDG_CACHE_HOME'] = path
        run(Path(path))
