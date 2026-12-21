"""Run in a disposable session: dbus-run-session -- xvfb-run -a /usr/bin/python3 linux/test_widget.py"""
import os
import subprocess
import sys
import tempfile
import time
from pathlib import Path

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
    pixels = Gdk.pixbuf_get_from_window(win.get_window(), 0, 0, width, height)
    target = Path('docs/linux-widget.png') if '--capture' in sys.argv else Path('artifacts/linux-widget.png')
    if filename:
        target = Path('artifacts') / filename
    target.parent.mkdir(exist_ok=True)
    pixels.savev(str(target), 'png', [], [])


def run(folder):
    app = Gtk.Application(application_id='io.github.Wayan123.MusicWidget.Test')
    app.register()
    install_style()
    win = Widget(app)
    win.show_all()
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
        win.themes[1].clicked()
        capture(win, 'gtk-light.png')
        win.themes[2].clicked()
        win.glass.set_active(True)
        win.pin.set_active(False)
        win.scrolling.set_active(False)
        win.presets[1].clicked()
        win.language.clicked()
        capture(win, 'gtk-ocean.png')
        win.settings_button.clicked()
        saved = Store()
        assert saved.theme == 'ocean' and saved.glass and not saved.pin and not saved.scroll and saved.eq[0] > 0
        win.play(tracks, 0)
        wait(lambda: win.playing and win.progress.get_fraction() > 0, 'EQ did not play')
        child = win.session.process
        win.settings_button.clicked()
        win.reset.clicked()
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
            wait(lambda: win.title.text == 'First track' and win.progress.get_fraction() > 0, kind + ': no clock')
            print(f'{kind} WAV: selection to first positive position {(time.monotonic()-started)*1000:.0f} ms')
            assert win.artist.text != opening
            wait(lambda: win.progress.get_fraction() > .02, kind + ': clock stalled')
            child = win.session.process
            win.toggle.clicked()
            wait(lambda: not win.playing, kind + ': pause failed')
            paused = win.progress.get_fraction()
            pause_for(.6)
            assert abs(win.progress.get_fraction() - paused) < .015
            win.toggle.clicked()
            wait(lambda: win.playing and win.progress.get_fraction() > paused + .01, kind + ': resume failed')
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
        wait(lambda: win.progress.get_fraction() > .5, 'short file did not play')
        wait(lambda: win.title.text == 'Short' and 0 < win.progress.get_fraction() < .4, 'loop failed')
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
        with subprocess.Popen(['vlc', '--ignore-config', '--no-one-instance', '-I', 'dummy', '--aout=dummy', '--extraintf=dbus', '--play-and-exit', str(files[1])], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) as external:
            try:
                wait(lambda: win.title.text == title and win.playing and win.progress.get_fraction() > .01, 'MPRIS not detected')
                win.toggle.clicked()
                wait(lambda: not win.playing and win.title.text == title, 'MPRIS pause')
                win.toggle.clicked()
                wait(lambda: win.playing, 'MPRIS resume')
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
            wait(lambda: not win.queue or (win.playing and win.progress.get_fraction() > 0),
                 'YouTube playback did not advance', 70)
            print(f'YouTube: selection to first positive position {(time.monotonic()-started)*1000:.0f} ms')
            assert win.playing and win.title.text == win.results[selected].title, 'YouTube playback failed'
            assert win.artist.text != opening
            wait(lambda: win.progress.get_fraction() > .003, 'stream clock stalled')
            assert Store().history[0].video == 'XPZL2yFOeA8'
            win.toggle.clicked()
            wait(lambda: not win.playing, 'YouTube pause')
            paused = win.progress.get_fraction()
            win.toggle.clicked()
            wait(lambda: win.playing and win.progress.get_fraction() > paused, 'YouTube resume')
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
