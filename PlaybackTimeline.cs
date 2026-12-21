using System;

namespace MusicWidget;

// SMTC may publish a status or rate change without updating the position timestamp.
internal sealed class PlaybackTimeline
{
    private DateTimeOffset _updated;
    private double _reported;
    private double _duration;
    private double _anchorPosition;
    private double _anchorTime;
    private double _speed;

    public double Position(double reported, double duration, bool playing, double rate,
        DateTimeOffset updated, DateTimeOffset utcNow, double monotonicSeconds)
    {
        if (duration <= 0)
        {
            _duration = 0;
            return 0;
        }

        var speed = playing && double.IsFinite(rate) ? rate : 0;
        var position = _anchorPosition + (monotonicSeconds - _anchorTime) * _speed;
        if (_duration != duration || updated != _updated || reported != _reported)
        {
            // Account for delivery latency once, never reapply a stale timestamp after a seek.
            var age = (_duration == 0 || updated > _updated) && updated > DateTimeOffset.UnixEpoch && updated < utcNow
                ? (utcNow - updated).TotalSeconds : 0;
            position = reported + age * speed;
            _reported = reported;
            _duration = duration;
            _updated = updated;
        }
        else if (_speed == speed) return Math.Clamp(position, 0, duration);

        _anchorTime = monotonicSeconds;
        _anchorPosition = Math.Clamp(position, 0, duration);
        _speed = speed;
        return _anchorPosition;
    }
}
