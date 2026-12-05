using System;
using System.Collections.Concurrent;

namespace Lwsmf.Core;

/// <summary>
/// Thread-safe consecutive authentication failure tracker with per-client and global lockout windows.
/// </summary>
public sealed class AuthFailureTracker
{
    private sealed class ClientState
    {
        public int ConsecutiveFailures;
        public long LockedUntilUtcMs;
    }

    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, ClientState> _clients = new(StringComparer.Ordinal);
    private readonly Func<long> _nowMs;
    private readonly int _perClientThreshold;
    private readonly int _globalThreshold;
    private readonly long _lockoutMs;
    private int _globalFailures;
    private long _globalLockedUntilUtcMs;

    public AuthFailureTracker(
        int perClientThreshold = 10,
        int globalThreshold = 30,
        long lockoutMs = 60_000,
        Func<long>? nowMs = null)
    {
        _perClientThreshold = Math.Max(1, perClientThreshold);
        _globalThreshold = Math.Max(1, globalThreshold);
        _lockoutMs = Math.Max(1, lockoutMs);
        _nowMs = nowMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public bool IsLocked(string clientKey) => RemainingLockoutMs(clientKey) > 0;

    public long RemainingLockoutMs(string clientKey)
    {
        long now = _nowMs();
        lock (_gate)
        {
            if (_globalLockedUntilUtcMs > now)
            {
                return _globalLockedUntilUtcMs - now;
            }
            if (_globalLockedUntilUtcMs != 0)
            {
                _globalLockedUntilUtcMs = 0;
                _globalFailures = 0;
            }

            if (!_clients.TryGetValue(clientKey ?? "", out ClientState? state))
            {
                return 0;
            }
            if (state.LockedUntilUtcMs > now)
            {
                return state.LockedUntilUtcMs - now;
            }
            if (state.LockedUntilUtcMs != 0)
            {
                state.LockedUntilUtcMs = 0;
                state.ConsecutiveFailures = 0;
            }
            return 0;
        }
    }

    public AuthFailureResult RegisterFailure(string clientKey)
    {
        long now = _nowMs();
        string key = clientKey ?? "";
        lock (_gate)
        {
            if (_globalLockedUntilUtcMs > now)
            {
                return new AuthFailureResult(true, _globalLockedUntilUtcMs - now, 0, _globalFailures);
            }

            ClientState state = _clients.GetOrAdd(key, static _ => new ClientState());
            if (state.LockedUntilUtcMs > now)
            {
                return new AuthFailureResult(true, state.LockedUntilUtcMs - now, state.ConsecutiveFailures, _globalFailures);
            }
            if (state.LockedUntilUtcMs != 0)
            {
                state.LockedUntilUtcMs = 0;
                state.ConsecutiveFailures = 0;
            }

            state.ConsecutiveFailures++;
            _globalFailures++;
            if (state.ConsecutiveFailures >= _perClientThreshold)
            {
                state.LockedUntilUtcMs = now + _lockoutMs;
                return new AuthFailureResult(true, _lockoutMs, state.ConsecutiveFailures, _globalFailures);
            }
            if (_globalFailures >= _globalThreshold)
            {
                _globalLockedUntilUtcMs = now + _lockoutMs;
                return new AuthFailureResult(true, _lockoutMs, state.ConsecutiveFailures, _globalFailures);
            }
            return new AuthFailureResult(false, _lockoutMs, state.ConsecutiveFailures, _globalFailures);
        }
    }

    public void Reset(string clientKey)
    {
        lock (_gate)
        {
            _clients.TryRemove(clientKey ?? "", out _);
            _globalFailures = 0;
            _globalLockedUntilUtcMs = 0;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _clients.Clear();
            _globalFailures = 0;
            _globalLockedUntilUtcMs = 0;
        }
    }

    public int GlobalFailureCount
    {
        get
        {
            lock (_gate)
            {
                return _globalFailures;
            }
        }
    }
}

public readonly record struct AuthFailureResult(
    bool Locked,
    long RetryAfterMs,
    int ClientFailures,
    int GlobalFailures);
