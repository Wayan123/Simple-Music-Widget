#!/usr/bin/python3
"""Music Widget for Linux. Start a second time to summon the running window."""
import json
import os
import re
import sys
import tempfile
import time
from pathlib import Path

import gi

gi.require_version('Gtk', '3.0')
gi.require_version('Gdk', '3.0')
gi.require_version('PangoCairo', '1.0')
from gi.repository import Gdk, Gio, GLib, Gtk, Pango, PangoCairo
from players import Mpris, Search, Session, Track

HERE = Path(__file__).resolve().parent
ICON = HERE / 'icon.png'
if not ICON.exists():
    ICON = HERE.parent / 'docs/icon.png'
VIDEO = re.compile(r'[A-Za-z0-9_-]{11}')


class Store:
    def __init__(self):
        self.path = Path(os.environ.get('XDG_CONFIG_HOME') or Path.home() / '.config') / 'music-widget/state.json'
        try:
            data = json.loads(self.path.read_text())
        except (OSError, ValueError):
            data = {}
        if not isinstance(data, dict):
            data = {}
        self.lang = 'id' if data.get('lang') == 'id' else 'en'
        self.history = []
        rows = data.get('played')
        for row in rows[:50] if isinstance(rows, list) else []:
            if (isinstance(row, dict) and isinstance(row.get('title'), str) and row['title'].strip()
                    and isinstance(row.get('video'), str) and VIDEO.fullmatch(row['video'])):
                self.history.append(Track(row['title'], video=row['video']))
        queries = data.get('queries')
        self.queries = [q for q in queries[:50] if isinstance(q, str) and q.strip()] if isinstance(queries, list) else []

    def save(self):
        state = {'lang': self.lang, 'queries': self.queries,
                 'played': [{'title': t.title, 'video': t.video} for t in self.history]}
        self.path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
        with tempfile.NamedTemporaryFile('w', dir=self.path.parent, delete=False) as f:
            json.dump(state, f, ensure_ascii=False)
        os.replace(f.name, self.path)


class Marquee(Gtk.DrawingArea):
    def __init__(self, primary):
        super().__init__()
        self.set_size_request(10, 24 if primary else 20)
        self.text = ''
        self.offset = 0
        self.primary = primary
        self.tick = None
        self.connect('draw', self.draw_text)
        self.connect('unmap', lambda *_: self.stop())

    def stop(self):
        if self.tick is not None:
            self.remove_tick_callback(self.tick)
            self.tick = None
        self.offset = 0

    def set(self, value):
        value = ' '.join(value.split())
        if value == self.text:
            return
        self.stop()
        self.text = value
        self.set_tooltip_text(value or None)
        self.get_accessible().set_name(value)
        self.layout = self.create_pango_layout(value)
        self.layout.set_font_description(Pango.FontDescription('Sans Bold 11' if self.primary else 'Sans 10'))
        self.queue_draw()

    def advance(self, *_):
        self.offset = max(0, time.monotonic() - self.start) * (26 if self.primary else 22) % self.cycle
        self.queue_draw()
        return True

    def draw_text(self, _, cr):
        if not self.text:
            return
        width, height = self.layout.get_pixel_size()
        self.cycle = width + 32
        if width > self.get_allocated_width() and self.get_settings().get_property('gtk-enable-animations'):
            if self.tick is None:
                self.start = time.monotonic() + .7
                self.tick = self.add_tick_callback(self.advance)
        else:
            self.stop()
        cr.set_source_rgb(*((.97, .97, .97) if self.primary else (.74, .76, .75)))
        for x in (0, self.cycle) if self.tick else (0,):
            cr.move_to(x - self.offset, (self.get_allocated_height() - height) / 2)
            PangoCairo.show_layout(cr, self.layout)


def box(vertical=False, gap=0):
    return Gtk.Box(orientation=Gtk.Orientation.VERTICAL if vertical else Gtk.Orientation.HORIZONTAL, spacing=gap)


class Widget(Gtk.ApplicationWindow):
    def __init__(self, app):
        super().__init__(application=app, title='Music Widget')
        self.set_icon_from_file(str(ICON))
        self.set_name('widget')
        self.set_keep_above(True)
        self.set_decorated(False)
        self.set_default_size(399, -1)
        self.set_border_width(12)
        self.set_position(Gtk.WindowPosition.CENTER)
        self.store = Store()
        self.session = self.search_job = None
        self.results = []
        self.queue = []
        self.index = -1
        self.last = None
        self.playing = self.confirmed = self.looping = False
        self.tab = 'history'
        self.search_error = False
        self.localizable = []
        self.external = Mpris(self.external_changed)
        self.root = box(True, 6)
        self.add(self.root)
        header = Gtk.EventBox()
        self.root.pack_start(header, False, False, 0)
        header.connect('button-press-event', self.drag)
        top = box()
        header.add(top)
        self.source = Gtk.Label(label='Music Widget', xalign=0, ellipsize=Pango.EllipsizeMode.END)
        self.source.set_name('source')
        top.pack_start(self.source, True, True, 2)
        self.language = self.button(top, None, 'Switch language', 'Ganti bahasa', self.change_language)
        self.search_button = self.button(top, 'edit-find', 'YouTube search', 'Cari YouTube', self.show_search)
        self.button(top, 'document-open', 'Open files', 'Buka berkas', self.menu)
        self.button(top, 'view-fullscreen', 'Change width', 'Ubah lebar', self.expand)
        self.button(top, 'window-minimize', 'Minimize', 'Minimalkan', self.minimize)
        self.button(top, 'window-close', 'Quit', 'Keluar', self.destroy)
        body = box(gap=12)
        self.root.pack_start(body, False, False, 0)
        art = Gtk.Label(label='♫', width_request=74, height_request=74, valign=Gtk.Align.START)
        art.set_name('art')
        body.pack_start(art, False, False, 0)
        detail = box(True, 2)
        body.pack_start(detail, True, True, 0)
        self.title = Marquee(True)
        self.artist = Marquee(False)
        detail.add(self.title)
        detail.add(self.artist)
        clock = box(gap=7)
        detail.add(clock)
        self.progress = Gtk.ProgressBar(valign=Gtk.Align.CENTER)
        self.elapsed = Gtk.Label(label='0:00', xalign=1)
        self.elapsed.set_name('elapsed')
        clock.pack_start(self.progress, True, True, 0)
        clock.add(self.elapsed)
        buttons = box(gap=5)
        buttons.set_halign(Gtk.Align.CENTER)
        detail.add(buttons)
        self.previous = self.button(buttons, 'media-skip-backward', 'Previous', 'Sebelumnya', lambda: self.command('previous'))
        self.toggle = self.button(buttons, 'media-playback-start', 'Play or pause', 'Putar atau jeda', lambda: self.command('toggle'))
        self.next = self.button(buttons, 'media-skip-forward', 'Next', 'Berikutnya', lambda: self.command('next'))
        self.repeat = self.button(buttons, 'view-refresh', 'Replay last track', 'Putar ulang', self.replay)
        self.loop = self.button(buttons, 'media-playlist-repeat', 'Loop track', 'Ulangi terus', self.loop_track)
        self.volume_button = self.button(buttons, 'audio-volume-high', 'Volume', 'Volume', self.show_volume)
        self.volume = Gtk.Scale.new_with_range(Gtk.Orientation.HORIZONTAL, 0, 100, 1)
        self.volume.set_value(75)
        self.volume.set_value_pos(Gtk.PositionType.RIGHT)
        self.volume.set_digits(0)
        self.volume.set_no_show_all(True)
        self.volume.connect('value-changed', self.set_volume)
        detail.add(self.volume)
        self.panel = box(True, 5)
        self.root.pack_start(self.panel, False, False, 0)
        self.query = Gtk.SearchEntry()
        self.query.connect('activate', lambda *_: self.search())
        self.query.connect('changed', self.edit_query)
        self.panel.add(self.query)
        tabs = box(gap=4)
        self.panel.add(tabs)
        self.button(tabs, None, 'Results', 'Hasil', lambda: self.list_tab('results'))
        self.button(tabs, None, 'History', 'Riwayat', lambda: self.list_tab('history'))
        self.button(tabs, None, 'Play all', 'Putar semua', self.play_all)
        self.button(tabs, 'go-next', 'Search', 'Cari', self.search)
        scroller = Gtk.ScrolledWindow(min_content_height=164)
        scroller.set_policy(Gtk.PolicyType.NEVER, Gtk.PolicyType.AUTOMATIC)
        self.rows = box(True, 2)
        scroller.add(self.rows)
        self.panel.add(scroller)
        self.panel.show_all()
        self.panel.hide()
        self.panel.set_no_show_all(True)
        self.tray = Gtk.StatusIcon.new_from_file(str(ICON))
        self.tray.set_tooltip_text('Music Widget')
        self.tray.connect('activate', lambda *_: self.summon())
        self.tray.set_visible(True)
        self.connect('destroy', self.shutdown)
        self.connect('key-press-event', self.keys)
        self.set_events(self.get_events() | Gdk.EventMask.BUTTON_PRESS_MASK)
        self.connect('button-press-event', self.resize_edge)
        self.apply_language()
        self.idle()
        self.timer = GLib.timeout_add(400, self.poll)

    def tr(self, en, idn):
        return idn if self.store.lang == 'id' else en

    def button(self, parent, icon, en, idn, action):
        button = Gtk.Button()
        if icon:
            button.set_image(Gtk.Image.new_from_icon_name(icon + '-symbolic', Gtk.IconSize.BUTTON))
        self.localizable.append((button, icon, en, idn))
        button.connect('clicked', lambda _: action())
        parent.pack_start(button, False, False, 0)
        return button

    def apply_language(self):
        for button, icon, en, idn in self.localizable:
            label = self.tr(en, idn)
            button.set_tooltip_text(label)
            button.get_accessible().set_name(label)
            if not icon:
                button.set_label(label)
        self.language.set_label(self.tr('ID', 'EN'))
        self.query.set_placeholder_text(self.tr('Search YouTube', 'Cari YouTube'))
        self.list_tab(self.tab)

    def change_language(self):
        self.store.lang = self.tr('id', 'en')
        self.save()
        self.apply_language()
        if not self.session and not self.external.target:
            self.idle()

    def save(self):
        try:
            self.store.save()
        except OSError:
            self.artist.set(self.tr('Cannot save preferences', 'Pengaturan tidak dapat disimpan'))

    def drag(self, _, event):
        if event.button == 1:
            self.begin_move_drag(1, int(event.x_root), int(event.y_root), event.time)
            return True

    def resize_edge(self, _, event):
        if event.button == 1 and (event.x < 10 or event.x > self.get_allocated_width()-10):
            edge = Gdk.WindowEdge.WEST if event.x < 10 else Gdk.WindowEdge.EAST
            self.begin_resize_drag(edge, 1, int(event.x_root), int(event.y_root), event.time)
            return True

    def keys(self, _, event):
        if event.keyval == Gdk.KEY_Escape and self.panel.get_visible():
            self.show_search()
            return True
        if event.keyval == Gdk.KEY_q and event.state & Gdk.ModifierType.CONTROL_MASK:
            self.destroy()
            return True

    def minimize(self):
        if self.tray.is_embedded():
            self.hide()
        else:
            self.iconify()

    def summon(self):
        self.show_all()
        self.deiconify()
        self.present()

    def expand(self):
        self.resize(399 if self.get_size().width > 460 else 580, 1)

    def show_volume(self):
        self.volume.set_visible(not self.volume.get_visible())
        self.resize(self.get_size().width, 1)

    def set_volume(self, slider):
        if self.session and self.session.kind == 'internal':
            self.session.send('volume', int(slider.get_value()))

    def loop_track(self):
        self.looping = not self.looping
        style = self.loop.get_style_context()
        (style.add_class if self.looping else style.remove_class)('active')
        if self.session and self.session.kind == 'internal' and not self.session.download:
            self.session.send('loop', self.looping)

    def menu(self):
        menu = Gtk.Menu()
        for kind, label in [('internal', self.tr('Built-in player', 'Pemutar bawaan')), ('vlc', 'VLC'), ('mpv', 'mpv')]:
            item = Gtk.MenuItem(label=label + '…')
            item.connect('activate', lambda _, k=kind: self.choose(k))
            menu.append(item)
        if self.session:
            item = Gtk.MenuItem(label=self.tr('Stop playback', 'Hentikan pemutaran'))
            item.connect('activate', lambda _: self.stop())
            menu.append(item)
        menu.attach_to_widget(self, None)
        menu.connect('selection-done', lambda m: m.destroy())
        menu.show_all()
        menu.popup_at_pointer(Gtk.get_current_event())

    def choose(self, kind):
        dialog = Gtk.FileChooserDialog(title=self.tr('Open media', 'Buka media'), transient_for=self,
                                       action=Gtk.FileChooserAction.OPEN, select_multiple=True)
        dialog.add_buttons(self.tr('Cancel', 'Batal'), Gtk.ResponseType.CANCEL, self.tr('Open', 'Buka'), Gtk.ResponseType.OK)
        media = Gtk.FileFilter()
        media.set_name(self.tr('Audio and video', 'Audio dan video'))
        for mime in ('audio/*', 'video/*'):
            media.add_mime_type(mime)
        dialog.add_filter(media)
        try:
            if dialog.run() == Gtk.ResponseType.OK:
                selected = [Track.local(p) for p in dialog.get_filenames()]
                if selected:
                    self.play(selected, 0, kind)
        finally:
            dialog.destroy()

    def show_search(self):
        self.panel.set_visible(not self.panel.get_visible())
        if self.panel.get_visible():
            self.query.grab_focus()
            self.list_tab(self.tab)
        self.resize(self.get_size().width, 1)

    def edit_query(self, entry):
        if self.search_job:
            self.search_job.close()
            self.search_job = None
        self.list_tab('suggestions' if entry.get_text().strip() else 'history')

    def search(self):
        text = self.query.get_text().strip()
        if not text or self.search_job:
            return
        self.store.queries = [text] + [q for q in self.store.queries if q.casefold() != text.casefold()][:49]
        self.save()
        self.results = []
        self.search_error = False
        try:
            self.search_job = Search(text, self.searched)
        except OSError:
            self.search_error = True
        self.list_tab('results')

    def searched(self, job, lines):
        if self.search_job != job:
            return
        self.search_job = None
        self.search_error = job.process.returncode != 0
        for line in lines:
            video, _, title = line.partition('|')
            if VIDEO.fullmatch(video) and title.strip():
                self.results.append(Track(title.strip(), video=video))
        if self.tab == 'results':
            self.list_tab('results')

    def visible_tracks(self):
        if self.tab == 'results':
            return self.results
        if self.tab == 'history':
            return self.store.history
        return []

    def play_all(self):
        if tracks := self.visible_tracks():
            self.play(tracks, 0)

    def list_tab(self, tab):
        self.tab = tab
        for row in self.rows.get_children():
            row.destroy()
        items = self.visible_tracks()
        if tab == 'suggestions':
            prefix = self.query.get_text().strip().casefold()
            items = [q for q in self.store.queries if q.casefold().startswith(prefix)]
        if not items:
            message = self.tr('No tracks yet', 'Belum ada lagu')
            if tab == 'results' and self.search_job:
                message = self.tr('Searching…', 'Mencari…')
            elif tab == 'results' and self.search_error:
                message = self.tr('Search failed. Check yt-dlp and your connection.', 'Periksa yt-dlp dan koneksi Anda.')
            elif tab == 'suggestions':
                message = self.tr('Press Enter to search', 'Tekan Enter untuk mencari')
            self.rows.add(Gtk.Label(label=message, wrap=True, margin=10))
        for index, item in enumerate(items):
            row = box()
            text = item if isinstance(item, str) else item.title
            button = Gtk.Button(tooltip_text=text)
            button.add(Gtk.Label(label=text, ellipsize=Pango.EllipsizeMode.END, xalign=0, max_width_chars=1))
            button.connect('clicked', lambda _, i=index: self.pick(items, i))
            row.pack_start(button, True, True, 0)
            if tab != 'results':
                delete = Gtk.Button.new_from_icon_name('edit-delete-symbolic', Gtk.IconSize.BUTTON)
                delete.set_tooltip_text(self.tr('Delete', 'Hapus'))
                delete.connect('clicked', lambda _, value=item: self.remove(value))
                row.add(delete)
            self.rows.pack_start(row, False, False, 0)
        self.rows.show_all()

    def pick(self, items, index):
        if isinstance(items[index], str):
            self.query.set_text(items[index])
            self.search()
        else:
            self.play(items, index)

    def remove(self, item):
        (self.store.queries if isinstance(item, str) else self.store.history).remove(item)
        self.save()
        self.list_tab(self.tab)

    def play(self, tracks, index, kind='internal'):
        self.stop()
        self.queue = list(tracks)
        self.index = index
        track = self.queue[index]
        self.external.clear()
        self.panel.hide()
        self.resize(self.get_size().width, 1)
        self.title.set(track.title)
        self.artist.set(self.tr('Opening…', 'Membuka…'))
        self.source.set_text('YouTube' if track.video else self.source_name(kind))
        paths = [track.path] if kind == 'internal' else [t.path for t in tracks]
        try:
            self.session = Session(kind, paths, int(self.volume.get_value()), self.looping, self.changed, track.video)
        except OSError as exc:
            self.failed(exc.filename or self.source_name(kind))
            return
        if kind != 'internal':
            self.volume.hide()
            for button in (self.loop, self.repeat, self.volume_button):
                button.set_sensitive(False)

    def source_name(self, kind):
        return {'vlc': 'VLC', 'mpv': 'mpv', 'internal': self.tr('Local file', 'Berkas lokal')}[kind]

    def failed(self, source):
        self.stop()
        self.title.set(self.tr('Could not play this track', 'Lagu tidak dapat diputar'))
        self.artist.set(self.tr('Check ', 'Periksa ') + source)

    def changed(self, session, state, error):
        if session != self.session:
            return
        if state is None:
            if error:
                self.failed('YouTube / yt-dlp / mpv' if session.download else self.source_name(session.kind))
            elif self.looping and session.download:
                self.play(self.queue, self.index)
            elif session.kind == 'internal':
                self.command('next')
            else:
                self.stop()
            return
        track = self.queue[self.index]
        if not self.confirmed and session.kind == 'internal' and state.playing:
            self.confirmed = True
            self.last = track
            if track.video:
                self.store.history = [track] + [t for t in self.store.history if t.video != track.video][:49]
                self.save()
                if self.tab == 'history':
                    self.list_tab(self.tab)
        self.display(state, track.title if track.video else state.title or track.title,
                     'YouTube' if track.video else self.source_name(session.kind))

    def display(self, state, title, source):
        self.source.set_text(source)
        self.title.set(title)
        self.artist.set(state.artist or source)
        self.set_playing(state.playing)
        fraction = state.position / state.duration if state.duration > 0 else 0
        self.progress.set_fraction(max(0, min(1, fraction)))
        def clock(seconds):
            m, s = divmod(int(max(0, seconds)), 60)
            return f'{m}:{s:02}'
        self.elapsed.set_text(clock(state.position) + (' / ' + clock(state.duration) if state.duration else ''))

    def set_playing(self, playing):
        if self.playing != playing:
            self.playing = playing
            icon = 'media-playback-pause' if playing else 'media-playback-start'
            self.toggle.set_image(Gtk.Image.new_from_icon_name(icon + '-symbolic', Gtk.IconSize.BUTTON))

    def replay(self):
        if self.last:
            self.play([self.last], 0)

    def command(self, action):
        if self.session and (self.session.kind != 'internal' or action == 'toggle'):
            self.session.send(action)
        elif self.queue:
            if action == 'toggle':
                return
            index = self.index + (1 if action == 'next' else -1)
            if index >= len(self.queue):
                self.stop()
            else:
                self.play(self.queue, max(0, index))
        else:
            self.external.send(action)

    def idle(self):
        self.set_playing(False)
        self.title.set(self.tr('No media playing', 'Tidak ada yang diputar'))
        self.artist.set(self.tr('Open a file or search YouTube', 'Buka berkas atau cari di YouTube'))
        self.source.set_text('Music Widget')
        self.progress.set_fraction(0)
        self.elapsed.set_text('0:00')

    def stop(self):
        if self.session:
            self.session.close()
            self.session = None
        self.queue = []
        self.index = -1
        self.confirmed = False
        for button in (self.loop, self.repeat, self.volume_button):
            button.set_sensitive(True)
        self.idle()

    def external_changed(self, state):
        if self.queue:
            return
        if state:
            self.display(state, state.title, state.source)
        elif self.playing or self.source.get_text() != 'Music Widget':
            self.idle()

    def poll(self):
        if not self.queue:
            self.external.poll()
        return True

    def shutdown(self, *_):
        GLib.source_remove(self.timer)
        self.external.close()
        self.tray.set_visible(False)
        if self.search_job:
            self.search_job.close()
            self.search_job = None
        self.stop()


def activate(app):
    for window in app.get_windows():
        if isinstance(window, Widget):
            window.summon()
            return
    install_style()
    Widget(app).summon()


def install_style():
    provider = Gtk.CssProvider()
    provider.load_from_path(str(HERE / 'widget.css'))
    Gtk.StyleContext.add_provider_for_screen(Gdk.Screen.get_default(), provider, Gtk.STYLE_PROVIDER_PRIORITY_APPLICATION)


if __name__ == '__main__':
    app = Gtk.Application(application_id='io.github.Wayan123.MusicWidget', flags=Gio.ApplicationFlags.FLAGS_NONE)
    app.connect('activate', activate)
    sys.exit(app.run(sys.argv))
