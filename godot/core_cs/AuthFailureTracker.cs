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
        public bool HasLock;
        public long LockedUntilMs;
        public long LastSeenMs;
        public long Sequence;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, ClientState> _clients = new(StringComparer.Ordinal);
    private readonly Func<long> _nowMs;
    private readonly int _perClientThreshold;
    private readonly int _globalThreshold;
    private readonly long _lockoutMs;
    private readonly long _globalWindowMs;
    private readonly Queue<long> _globalFailureTimestamps = new();
    private int _globalFailures;
    private bool _hasGlobalLock;
    private long _globalLockedUntilMs;
    private long _nextSequence;

    public AuthFailureTracker(
        int perClientThreshold = 10,
        int globalThreshold = 30,
        long lockoutMs = 60_000,
        Func<long>? nowMs = null,
        long globalWindowMs = 0)
    {
        _perClientThreshold = Math.Max(1, perClientThreshold);
        _globalThreshold = Math.Max(1, globalThreshold);
        _lockoutMs = Math.Max(1, lockoutMs);
        _globalWindowMs = globalWindowMs > 0 ? globalWindowMs : _lockoutMs;
        _nowMs = nowMs ?? (() => Environment.TickCount64);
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
            if (_hasGlobalLock)
            {
                if (_globalLockedUntilMs > now)
                {
                    return _globalLockedUntilMs - now;
                }
                _hasGlobalLock = false;
                _globalLockedUntilMs = 0;
                _globalFailureTimestamps.Clear();
                _globalFailures = 0;
            }
            else
            {
                PruneGlobalFailuresLocked(now);
            }

            if (!_clients.TryGetValue(key, out ClientState? state))
            {
                return 0;
            }
            if (state.HasLock)
            {
                if (state.LockedUntilMs > now)
                {
                    return state.LockedUntilMs - now;
                }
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
            if (_hasGlobalLock)
            {
                if (_globalLockedUntilMs > now)
                {
                    return new AuthFailureResult(true, _globalLockedUntilMs - now, 0, _globalFailures);
                }
                _hasGlobalLock = false;
                _globalLockedUntilMs = 0;
                _globalFailureTimestamps.Clear();
                _globalFailures = 0;
            }
            else
            {
                PruneGlobalFailuresLocked(now);
            }

            if (_clients.TryGetValue(key, out ClientState? state))
            {
                if (state.HasLock)
                {
                    if (state.LockedUntilMs > now)
                    {
                        state.LastSeenMs = now;
                        state.Sequence = ++_nextSequence;
                        return new AuthFailureResult(true, state.LockedUntilMs - now, state.ConsecutiveFailures, _globalFailures);
                    }
                    state.HasLock = false;
                    state.LockedUntilMs = 0;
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

            state.LastSeenMs = now;
            state.Sequence = ++_nextSequence;
            state.ConsecutiveFailures++;
            _globalFailureTimestamps.Enqueue(now);
            _globalFailures = _globalFailureTimestamps.Count;
            bool locked = false;
            if (state.ConsecutiveFailures >= _perClientThreshold)
            {
                state.HasLock = true;
                state.LockedUntilMs = now + _lockoutMs;
                locked = true;
            }
            if (_globalFailures >= _globalThreshold)
            {
                _hasGlobalLock = true;
                _globalLockedUntilMs = now + _lockoutMs;
                locked = true;
            }
            return new AuthFailureResult(
                locked,
                locked ? _lockoutMs : 0,
                state.ConsecutiveFailures,
                _globalFailures);
        }
    }

    private void PruneGlobalFailuresLocked(long now)
    {
        while (_globalFailureTimestamps.Count > 0 && now - _globalFailureTimestamps.Peek() >= _globalWindowMs)
        {
            _globalFailureTimestamps.Dequeue();
        }
        _globalFailures = _globalFailureTimestamps.Count;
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
            bool isExpiredLock = entry.HasLock && entry.LockedUntilMs <= now;
            bool isZeroed = !entry.HasLock && entry.ConsecutiveFailures <= 0;
            if (isExpiredLock || isZeroed)
            {
                expiredKeys ??= new List<string>();
                expiredKeys.Add(kv.Key);
                continue;
            }

            if ((!entry.HasLock || entry.LockedUntilMs <= now)
                && (entry.LastSeenMs < oldestUnlockedTime
                    || (entry.LastSeenMs == oldestUnlockedTime && entry.Sequence < oldestUnlockedSeq)))
            {
                oldestUnlockedKey = kv.Key;
                oldestUnlockedTime = entry.LastSeenMs;
                oldestUnlockedSeq = entry.Sequence;
            }

            if (entry.LastSeenMs < oldestOverallTime
                || (entry.LastSeenMs == oldestOverallTime && entry.Sequence < oldestOverallSeq))
            {
                oldestOverallKey = kv.Key;
                oldestOverallTime = entry.LastSeenMs;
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
            // Only clear the authenticating client's counter; never lift a global brute-force lock.
            _clients.Remove(clientKey ?? "");
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _clients.Clear();
            _globalFailureTimestamps.Clear();
            _globalFailures = 0;
            _hasGlobalLock = false;
            _globalLockedUntilMs = 0;
        }
    }

    public int GlobalFailureCount
    {
        get
        {
            long now = _nowMs();
            lock (_gate)
            {
                if (_hasGlobalLock && _globalLockedUntilMs <= now)
                {
                    _hasGlobalLock = false;
                    _globalLockedUntilMs = 0;
                    _globalFailureTimestamps.Clear();
                    _globalFailures = 0;
                }
                else if (!_hasGlobalLock)
                {
                    PruneGlobalFailuresLocked(now);
                }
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
