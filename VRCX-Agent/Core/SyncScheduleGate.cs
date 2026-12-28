using System;

namespace VRCX.Agent.Core;

/// <summary>
/// Strict schedule gate enforcing the authoritative Web-configured sync interval.
/// Local data stays buffered on disk while outside the scheduled window and is only pushed
/// when `nowUtc >= NextSyncAtUtc`.
/// </summary>
public sealed class SyncScheduleGate
{
    private readonly object _lock = new();
    private int _intervalSeconds;
    private bool _unlimitedMode;
    private DateTimeOffset _nextSyncAtUtc;
    private long _nextSyncAtMonoMs;
    private bool _hasSyncedWithWeb;

    public SyncScheduleGate(int initialIntervalSeconds = AgentConfig.DefaultSyncIntervalSeconds, bool initialUnlimitedMode = false)
    {
        _unlimitedMode = initialUnlimitedMode;
        _intervalSeconds = ClampInterval(initialIntervalSeconds, initialUnlimitedMode);
        // Allow initial handshake sync on startup so the Agent immediately detects server mode / Web interval.
        _nextSyncAtUtc = DateTimeOffset.MinValue;
        _nextSyncAtMonoMs = 0;
    }

    public int IntervalSeconds
    {
        get { lock (_lock) return _intervalSeconds; }
    }

    /// <summary>
    /// True when the connected backend is standalone VRCXD-Server (no Cloudflare Workers sync interval restrictions).
    /// </summary>
    public bool IsUnlimitedMode
    {
        get { lock (_lock) return _unlimitedMode; }
    }

    public DateTimeOffset NextSyncAtUtc
    {
        get { lock (_lock) return _nextSyncAtUtc; }
    }

    public bool HasSyncedWithWeb
    {
        get { lock (_lock) return _hasSyncedWithWeb; }
    }

    public static int ClampInterval(int seconds)
    {
        return Math.Clamp(
            seconds <= 0 ? AgentConfig.DefaultSyncIntervalSeconds : seconds,
            AgentConfig.MinSyncIntervalSeconds,
            AgentConfig.MaxSyncIntervalSeconds);
    }

    public static int ClampInterval(int seconds, bool unlimitedMode)
    {
        return unlimitedMode ? 0 : ClampInterval(seconds);
    }

    /// <summary>
    /// Returns true when the scheduled Web sync timestamp has arrived, before first handshake,
    /// or immediately when running against standalone VRCXD-Server (unless in transient error backoff).
    /// </summary>
    public bool IsDue(DateTimeOffset nowUtc)
    {
        lock (_lock)
        {
            return nowUtc >= _nextSyncAtUtc;
        }
    }

    /// <summary>
    /// Monotonic-clock due check immune to NTP/manual system wall-clock rollbacks.
    /// </summary>
    public bool IsDueNow() => IsDueMonotonic(Environment.TickCount64);

    internal bool IsDueMonotonic(long nowMonoMs)
    {
        lock (_lock)
        {
            return _nextSyncAtMonoMs <= 0 || nowMonoMs >= _nextSyncAtMonoMs;
        }
    }

    /// <summary>
    /// Applies the authoritative backend mode and interval returned by the server:
    /// - Standalone VRCXD-Server: disables sync interval clamping (returns 0, immediately due).
    /// - Cloudflare Workers: preserves strict [30, 3600]s schedule window.
    /// </summary>
    public int ApplyServerSchedule(AgentSyncResponse response, DateTimeOffset nowUtc)
        => ApplyServerSchedule(response, nowUtc, Environment.TickCount64);

    internal int ApplyServerSchedule(AgentSyncResponse response, DateTimeOffset nowUtc, long nowMonoMs)
    {
        bool unlimited = response.IsStandaloneServer;
        int nextInterval = ClampInterval(response.SyncIntervalSeconds, unlimited);
        lock (_lock)
        {
            _unlimitedMode = unlimited;
            _intervalSeconds = nextInterval;
            _hasSyncedWithWeb = true;
            _nextSyncAtUtc = unlimited ? nowUtc : nowUtc.AddSeconds(nextInterval);
            _nextSyncAtMonoMs = unlimited ? nowMonoMs : nowMonoMs + nextInterval * 1000L;
            return _intervalSeconds;
        }
    }

    /// <summary>
    /// Schedules the next retry after a transient failure without ever accelerating faster than the Web interval.
    /// </summary>
    public void ApplyFailureBackoff(int consecutiveFailures, DateTimeOffset nowUtc)
        => ApplyFailureBackoff(consecutiveFailures, nowUtc, Environment.TickCount64);

    internal void ApplyFailureBackoff(int consecutiveFailures, DateTimeOffset nowUtc, long nowMonoMs)
    {
        lock (_lock)
        {
            int maxBackoff = _unlimitedMode ? 60 : 300;
            int backoffSec = Math.Min(maxBackoff, (int)Math.Pow(2, Math.Clamp(consecutiveFailures, 1, 6)) * 5);
            int delaySec = _unlimitedMode ? backoffSec : Math.Max(_intervalSeconds, backoffSec);
            _nextSyncAtUtc = nowUtc.AddSeconds(delaySec);
            _nextSyncAtMonoMs = nowMonoMs + delaySec * 1000L;
        }
    }

    public void ResetForImmediateHandshake()
    {
        lock (_lock)
        {
            _nextSyncAtUtc = DateTimeOffset.MinValue;
            _nextSyncAtMonoMs = 0;
        }
    }
}
