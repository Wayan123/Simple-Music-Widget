using System;
using NAudio.Wave;

namespace MusicWidget;

internal sealed class LiveGain(ISampleProvider source, float initial) : ISampleProvider
{
    private volatile float _target = initial;
    private float _gain = initial;
    private float _attenuation = 1;
    private readonly int _rampFrames = Math.Max(1, source.WaveFormat.SampleRate / 200);
    private readonly float _release = 1f - MathF.Exp(-1f / (.06f * source.WaveFormat.SampleRate));

    public WaveFormat WaveFormat => source.WaveFormat;
    internal float Target { set => _target = value; }

    public int Read(float[] buffer, int offset, int count)
    {
        var read = source.Read(buffer, offset, count);
        var target = _target;
        if (read == 0 || (target == 1 && _gain == 1 && _attenuation == 1)) return read;
        var channels = WaveFormat.Channels;
        var ramp = Math.Min(_rampFrames, read / channels);
        var step = (target - _gain) / ramp;
        for (var i = offset; i < offset + read; i += channels)
        {
            if (ramp > 0) _gain = --ramp == 0 ? target : _gain + step;
            // One envelope for all channels keeps peaks from shifting the stereo image.
            if (_gain > 1)
            {
                float peak = 0;
                for (var c = 0; c < channels; c++) peak = Math.Max(peak, Math.Abs(buffer[i + c]));
                var ceiling = peak * _gain > .95f ? .95f / (peak * _gain) : 1f;
                _attenuation = Math.Min(ceiling, _attenuation + (1 - _attenuation) * _release);
            }
            else if (_attenuation < 1)
            {
                _attenuation += (1 - _attenuation) * _release;
                if (_attenuation > .9999f) _attenuation = 1;
            }
            var level = _gain * _attenuation;
            for (var c = 0; c < channels; c++) buffer[i + c] *= level;
        }
        return read;
    }
}
