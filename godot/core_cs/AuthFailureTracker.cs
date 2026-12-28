using System;
using System.Collections.Generic;

namespace Lwsmf.Core;

/// <summary>
/// Thread-safe consecutive authentication failure tracker using per-client exponential backoff
/// and a high-threshold global sliding-window throttle that never hard-locks innocent clients.
/// </summary>
public sealed class AuthFailureTracker
{
    public const int MaxTrackedClients = 1024;
    public const int MaxBackoffMultiplier = 8;
    public const long TableFullBackoffMs = 5_000;
    public const long GlobalThrottleMs = 2_000;

    private sealed class ClientState
    {
        public int ConsecutiveFailures;
        public int LockoutTier;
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
            PruneGlobalFailuresLocked(now);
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
                state.HasLock = false;
                state.LockedUntilMs = 0;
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
            PruneGlobalFailuresLocked(now);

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
                if (_clients.Count >= MaxTrackedClients && !TryEvictExpiredOrUnlockedClientLocked(now))
                {
                    _globalFailureTimestamps.Enqueue(now);
                    _globalFailures = _globalFailureTimestamps.Count;
                    long fullRetryMs = Math.Min(_lockoutMs, TableFullBackoffMs);
                    return new AuthFailureResult(true, fullRetryMs, 1, _globalFailures);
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
            long retryAfterMs = 0;
            if (state.ConsecutiveFailures >= _perClientThreshold)
            {
                int mult = 1 << Math.Min(state.LockoutTier, 3);
                long duration = _lockoutMs * Math.Min(mult, MaxBackoffMultiplier);
                state.LockoutTier = Math.Min(state.LockoutTier + 1, 3);
                state.HasLock = true;
                state.LockedUntilMs = now + duration;
                locked = true;
                retryAfterMs = duration;
            }
            else if (_globalFailures >= _globalThreshold)
            {
                // Apply a short transient throttle only to failing requests instead of hard-locking all clients.
                locked = true;
                retryAfterMs = Math.Min(_lockoutMs, GlobalThrottleMs);
            }
            return new AuthFailureResult(locked, retryAfterMs, state.ConsecutiveFailures, _globalFailures);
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

    private bool TryEvictExpiredOrUnlockedClientLocked(long now)
    {
        List<string>? expiredKeys = null;
        string? oldestUnlockedKey = null;
        long oldestUnlockedTime = long.MaxValue;
        long oldestUnlockedSeq = long.MaxValue;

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

            if (!entry.HasLock
                && (entry.LastSeenMs < oldestUnlockedTime
                    || (entry.LastSeenMs == oldestUnlockedTime && entry.Sequence < oldestUnlockedSeq)))
            {
                oldestUnlockedKey = kv.Key;
                oldestUnlockedTime = entry.LastSeenMs;
                oldestUnlockedSeq = entry.Sequence;
            }
        }

        if (expiredKeys != null)
        {
            foreach (string expired in expiredKeys)
            {
                _clients.Remove(expired);
            }
        }

        if (_clients.Count < MaxTrackedClients)
            return true;

        if (oldestUnlockedKey != null)
        {
            _clients.Remove(oldestUnlockedKey);
            return true;
        }

        // Preserve every active locked client entry when the table is full of active lockouts.
        return false;
    }

    public void Reset(string clientKey)
    {
        lock (_gate)
        {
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
        }
    }

    public int GlobalFailureCount
    {
        get
        {
            long now = _nowMs();
            lock (_gate)
            {
                PruneGlobalFailuresLocked(now);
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
