using System;
using System.Collections.Generic;

namespace Lwsmf.Core;

/// <summary>
/// Thread-safe consecutive authentication failure tracker with per-client and global lockout windows.
/// </summary>
public sealed class AuthFailureTracker
{
    public const int MaxTrackedClients = 1024;

    private sealed class ClientState
    {
        public int ConsecutiveFailures;
        public long LockedUntilUtcMs;
        public long LastSeenUtcMs;
        public long Sequence;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, ClientState> _clients = new(StringComparer.Ordinal);
    private readonly Func<long> _nowMs;
    private readonly int _perClientThreshold;
    private readonly int _globalThreshold;
    private readonly long _lockoutMs;
    private int _globalFailures;
    private long _globalLockedUntilUtcMs;
    private long _nextSequence;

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

    internal int TrackedClientCount
    {
        get
        {
            lock (_gate)
            {
                return _clients.Count;
            }
        }
    }

    public bool IsLocked(string clientKey) => RemainingLockoutMs(clientKey) > 0;

    public long RemainingLockoutMs(string clientKey)
    {
        long now = _nowMs();
        string key = clientKey ?? "";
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

            if (!_clients.TryGetValue(key, out ClientState? state))
            {
                return 0;
            }
            if (state.LockedUntilUtcMs > now)
            {
                return state.LockedUntilUtcMs - now;
            }
            if (state.LockedUntilUtcMs != 0)
            {
                _clients.Remove(key);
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
            if (_globalLockedUntilUtcMs != 0)
            {
                _globalLockedUntilUtcMs = 0;
                _globalFailures = 0;
            }

            if (_clients.TryGetValue(key, out ClientState? state))
            {
                if (state.LockedUntilUtcMs > now)
                {
                    state.LastSeenUtcMs = now;
                    state.Sequence = ++_nextSequence;
                    return new AuthFailureResult(true, state.LockedUntilUtcMs - now, state.ConsecutiveFailures, _globalFailures);
                }
                if (state.LockedUntilUtcMs != 0)
                {
                    state.LockedUntilUtcMs = 0;
                    state.ConsecutiveFailures = 0;
                }
            }
            else
            {
                if (_clients.Count >= MaxTrackedClients)
                {
                    EvictExpiredOrOldestClientLocked(now);
                }
                state = new ClientState();
                _clients[key] = state;
            }

            state.LastSeenUtcMs = now;
            state.Sequence = ++_nextSequence;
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
            return new AuthFailureResult(false, 0, state.ConsecutiveFailures, _globalFailures);
        }
    }

    private void EvictExpiredOrOldestClientLocked(long now)
    {
        List<string>? expiredKeys = null;
        string? oldestUnlockedKey = null;
        long oldestUnlockedTime = long.MaxValue;
        long oldestUnlockedSeq = long.MaxValue;
        string? oldestOverallKey = null;
        long oldestOverallTime = long.MaxValue;
        long oldestOverallSeq = long.MaxValue;

        foreach (KeyValuePair<string, ClientState> kv in _clients)
        {
            ClientState entry = kv.Value;
            bool isExpiredLock = entry.LockedUntilUtcMs != 0 && entry.LockedUntilUtcMs <= now;
            bool isZeroed = entry.LockedUntilUtcMs == 0 && entry.ConsecutiveFailures <= 0;
            if (isExpiredLock || isZeroed)
            {
                expiredKeys ??= new List<string>();
                expiredKeys.Add(kv.Key);
                continue;
            }

            if (entry.LockedUntilUtcMs <= now
                && (entry.LastSeenUtcMs < oldestUnlockedTime
                    || (entry.LastSeenUtcMs == oldestUnlockedTime && entry.Sequence < oldestUnlockedSeq)))
            {
                oldestUnlockedKey = kv.Key;
                oldestUnlockedTime = entry.LastSeenUtcMs;
                oldestUnlockedSeq = entry.Sequence;
            }

            if (entry.LastSeenUtcMs < oldestOverallTime
                || (entry.LastSeenUtcMs == oldestOverallTime && entry.Sequence < oldestOverallSeq))
            {
                oldestOverallKey = kv.Key;
                oldestOverallTime = entry.LastSeenUtcMs;
                oldestOverallSeq = entry.Sequence;
            }
        }

        if (expiredKeys != null)
        {
            foreach (string expired in expiredKeys)
            {
                _clients.Remove(expired);
            }
        }

        if (_clients.Count >= MaxTrackedClients)
        {
            string? evictKey = oldestUnlockedKey ?? oldestOverallKey;
            if (evictKey != null)
            {
                _clients.Remove(evictKey);
            }
        }
    }

    public void Reset(string clientKey)
    {
        lock (_gate)
        {
            _clients.Remove(clientKey ?? "");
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
