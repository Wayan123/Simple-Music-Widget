"""Frame the isolated recorder output without re-encoding social footage."""
import json
import shutil
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

project = Path(__file__).resolve().parents[1]
root = project.parents[1]
source = root / 'artifacts/readme-frames'
docs = root / 'docs'
proof = json.loads((source / 'provenance.json').read_text())
assert proof['real_youtube_stream'] and proof['frames'] == 420 and proof['playback_end'] > proof['playback_start'] + 5
for name in ('compact-widget', 'search', 'history', 'volume-preview', 'players'):
    shutil.copyfile(source / (name + '.png'), docs / (name + '.png'))

# A fixed stage and palette keep unchanged pixels compressible between frames.
stage = Image.new('RGB', (920, 600), '#101b18')
ink = ImageDraw.Draw(stage)
accent = '#65e59d'
white = '#f4faf7'
muted = '#b4c9bf'

def font(size, weight='Regular'):
    return ImageFont.truetype(str(project / f'assets/DemoSans-{weight}.ttf'), size)

icon = Image.open(docs / 'icon.png').convert('RGBA').resize((44, 44), Image.Resampling.LANCZOS)
stage.paste(icon, (34, 22), icon)
ink.text((92, 43), 'Music Widget', white, font(25, 'Bold'), anchor='lm')
ink.text((884, 43), f"Windows   /   {proof['version']}", accent, font(20), anchor='rm')
ink.line((36, 83, 884, 83), '#355044', 1)
ink.text((884, 560), 'Network waits shortened', muted, font(15), anchor='rm')
steps = [
    ('Search YouTube', range(14, 105, 2)),
    ('Choose a track', [125] * 14),
    ('Play and pause', range(165, 210, 2)),
    ('Adjust the volume', range(213, 254, 2)),
    ('Resume playback', range(266, 300, 2)),
    ('Switch to compact view', ['compact-widget'] * 12),
    ('Find a track in history', ['history'] * 14),
    ('Open files in VLC or mpv', ['players'] * 18),
]
shots = []
for i, (label, frames) in enumerate(steps):
    scene = stage.copy()
    draw = ImageDraw.Draw(scene)
    draw.text((36, 558), f'{i+1:02}', accent, font(22, 'Bold'), anchor='lm')
    draw.text((86, 558), label, white, font(22, 'Bold'), anchor='lm')
    for j in range(len(steps)):
        draw.line((36 + j*107, 519, 135 + j*107, 519), accent if j <= i else '#355044', 3)
    for frame in frames:
        shot = scene.copy()
        path = f'{frame:05}.png' if isinstance(frame, int) else frame + '.png'
        image = Image.open(source / path).convert('RGBA')
        if isinstance(frame, int):
            image = image.crop(image.getbbox())
        assert image.getbbox(), path
        image.thumbnail((550 if i < 2 else 780, 400), Image.Resampling.LANCZOS)
        shot.paste(image, ((920-image.width)//2, 301-image.height//2), image)
        shots.append(shot)

sample = Image.new('RGB', (460, 300*len(steps)))
for j, k in enumerate((12, 50, 65, 94, 110, 125, 140, -1)):
    sample.paste(shots[k].resize((460, 300)), (0, j*300))
palette = sample.quantize(colors=192)
frames = [s.quantize(palette=palette, dither=Image.Dither.NONE) for s in shots]
output = docs / 'music-widget-youtube-demo.gif'
frames[0].save(output, save_all=True, append_images=frames[1:], duration=120, loop=0, disposal=1, optimize=True)
with Image.open(output) as gif:
    assert gif.info['loop'] == 0 and gif.n_frames > 30
    duration = 0
    for i in range(gif.n_frames):
        gif.seek(i)
        gif.load()
        duration += gif.info['duration']
    print(output.name, gif.size, gif.n_frames, duration/1000, 'seconds,', output.stat().st_size, 'bytes')
