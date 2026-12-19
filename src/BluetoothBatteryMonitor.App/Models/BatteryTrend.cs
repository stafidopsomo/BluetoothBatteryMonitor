namespace BluetoothBatteryMonitor.App.Models;

/// <summary>For devices that only send level changes. Never a confirmed charge flag.</summary>
public sealed class BatteryTrend
{
    private int? _previous;
    private DateTime _sample;
    private DateTime _lastRise;
    private int _rises;

    public bool Observe(int? level, DateTime sample, DateTime now)
    {
        if (sample > _sample)
        {
            if (level is null or < 0 or >= 100 || !_previous.HasValue || level < _previous ||
                level - _previous > 5 || sample - _sample > TimeSpan.FromMinutes(5))
                _rises = 0;
            else if (level > _previous)
            {
                _rises = sample - _lastRise <= TimeSpan.FromMinutes(5) ? _rises + 1 : 1;
                _lastRise = sample;
            }
            _previous = level;
            _sample = sample;
        }
        return _rises >= 2 && now - _lastRise <= TimeSpan.FromMinutes(4);
    }
}
