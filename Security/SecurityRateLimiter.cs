using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace VibeDesk.Security
{
    public enum PasswordAttemptOutcome
    {
        Success,
        InvalidPassword,
        LockedOut,
        PasswordLoginTemporarilyDisabled
    }

    public sealed class PasswordAttemptResult
    {
        public PasswordAttemptOutcome Outcome { get; init; }
        public TimeSpan RequiredDelay { get; init; }
        public DateTime? LockedUntilUtc { get; init; }
        public bool DistributedBruteforceTriggered { get; init; }
    }

    /// <summary>
    /// Host-side rate limiting for MQTT signaling, concurrent UDP punch caps, and password lockout protection.
    /// </summary>
    public sealed class SecurityRateLimiter
    {
        public const int MaxGlobalSignalingPerMinute = 5;
        public const int MaxPerClientSignalingPerMinute = 2;
        public const int MaxConcurrentPunches = 2;
        public const int MaxPasswordFailuresPerSource = 5;
        public const int DistributedFailureThreshold = 10;

        private static readonly TimeSpan SignalingWindow = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan SourceLockoutDuration = TimeSpan.FromMinutes(15);
        private static readonly TimeSpan DistributedWindow = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan DistributedDisableDuration = TimeSpan.FromMinutes(30);

        private readonly object _lock = new();
        private readonly Func<DateTime> _utcNow;

        private readonly Queue<DateTime> _globalSignalingTimestamps = new();
        private readonly Dictionary<string, Queue<DateTime>> _perClientSignaling = new();
        private int _activePunchCount;

        private sealed class FailureRecord
        {
            public int ConsecutiveFailures;
            public DateTime? LockedUntilUtc;
        }

        private readonly Dictionary<string, FailureRecord> _failureBySource = new();
        private readonly Queue<(DateTime TimeUtc, string SourceKey)> _recentGlobalFailures = new();
        private DateTime? _passwordDisabledUntilUtc;

        public SecurityRateLimiter(Func<DateTime>? utcNow = null)
        {
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        /// <summary>
        /// Enforces max 5 MQTT signaling requests/minute globally and max 2 requests/minute per ClientId.
        /// </summary>
        public bool TryAllowSignalingRequest(string? clientId)
        {
            string key = string.IsNullOrWhiteSpace(clientId) ? "anonymous" : clientId.Trim();
            DateTime now = _utcNow();
            DateTime cutoff = now - SignalingWindow;

            lock (_lock)
            {
                while (_globalSignalingTimestamps.Count > 0 && _globalSignalingTimestamps.Peek() <= cutoff)
                    _globalSignalingTimestamps.Dequeue();

                if (!_perClientSignaling.TryGetValue(key, out var clientQueue))
                {
                    clientQueue = new Queue<DateTime>();
                    _perClientSignaling[key] = clientQueue;
                }

                while (clientQueue.Count > 0 && clientQueue.Peek() <= cutoff)
                    clientQueue.Dequeue();

                if (_globalSignalingTimestamps.Count >= MaxGlobalSignalingPerMinute)
                    return false;

                if (clientQueue.Count >= MaxPerClientSignalingPerMinute)
                    return false;

                _globalSignalingTimestamps.Enqueue(now);
                clientQueue.Enqueue(now);
                return true;
            }
        }

        public bool TryAcquirePunchSlot()
        {
            lock (_lock)
            {
                if (_activePunchCount >= MaxConcurrentPunches) return false;
                _activePunchCount++;
                return true;
            }
        }

        public void ReleasePunchSlot()
        {
            lock (_lock)
            {
                if (_activePunchCount > 0) _activePunchCount--;
            }
        }

        public int ActivePunchCount
        {
            get { lock (_lock) return _activePunchCount; }
        }

        public bool IsPasswordLoginTemporarilyDisabled
        {
            get
            {
                lock (_lock)
                {
                    if (_passwordDisabledUntilUtc == null) return false;
                    if (_utcNow() >= _passwordDisabledUntilUtc.Value)
                    {
                        _passwordDisabledUntilUtc = null;
                        return false;
                    }
                    return true;
                }
            }
        }

        public PasswordAttemptResult RecordPasswordAttempt(string ipAddress, string clientKeyId, bool passwordMatches)
        {
            string sourceKey = $"{ipAddress}|{clientKeyId}";
            DateTime now = _utcNow();

            lock (_lock)
            {
                if (_passwordDisabledUntilUtc != null)
                {
                    if (now < _passwordDisabledUntilUtc.Value)
                    {
                        return new PasswordAttemptResult
                        {
                            Outcome = PasswordAttemptOutcome.PasswordLoginTemporarilyDisabled,
                            LockedUntilUtc = _passwordDisabledUntilUtc
                        };
                    }
                    _passwordDisabledUntilUtc = null;
                }

                if (!_failureBySource.TryGetValue(sourceKey, out var rec))
                {
                    rec = new FailureRecord();
                    _failureBySource[sourceKey] = rec;
                }

                if (rec.LockedUntilUtc != null)
                {
                    if (now < rec.LockedUntilUtc.Value)
                    {
                        return new PasswordAttemptResult
                        {
                            Outcome = PasswordAttemptOutcome.LockedOut,
                            LockedUntilUtc = rec.LockedUntilUtc
                        };
                    }
                    rec.LockedUntilUtc = null;
                    rec.ConsecutiveFailures = 0;
                }

                if (passwordMatches)
                {
                    rec.ConsecutiveFailures = 0;
                    rec.LockedUntilUtc = null;
                    return new PasswordAttemptResult { Outcome = PasswordAttemptOutcome.Success };
                }

                rec.ConsecutiveFailures++;
                TimeSpan delay = rec.ConsecutiveFailures switch
                {
                    <= 3 => TimeSpan.FromSeconds(1),
                    4 => TimeSpan.FromSeconds(5),
                    _ => TimeSpan.Zero
                };

                // Track distributed failures across distinct sources
                DateTime distCutoff = now - DistributedWindow;
                while (_recentGlobalFailures.Count > 0 && _recentGlobalFailures.Peek().TimeUtc <= distCutoff)
                    _recentGlobalFailures.Dequeue();

                _recentGlobalFailures.Enqueue((now, sourceKey));

                bool distributedTriggered = false;
                if (_recentGlobalFailures.Count >= DistributedFailureThreshold)
                {
                    var distinctSources = new HashSet<string>();
                    foreach (var item in _recentGlobalFailures)
                    {
                        distinctSources.Add(item.SourceKey);
                    }
                    if (distinctSources.Count >= 2 || _recentGlobalFailures.Count >= DistributedFailureThreshold)
                    {
                        _passwordDisabledUntilUtc = now + DistributedDisableDuration;
                        distributedTriggered = true;
                    }
                }

                if (rec.ConsecutiveFailures >= MaxPasswordFailuresPerSource)
                {
                    rec.LockedUntilUtc = now + SourceLockoutDuration;
                    return new PasswordAttemptResult
                    {
                        Outcome = distributedTriggered
                            ? PasswordAttemptOutcome.PasswordLoginTemporarilyDisabled
                            : PasswordAttemptOutcome.LockedOut,
                        LockedUntilUtc = distributedTriggered ? _passwordDisabledUntilUtc : rec.LockedUntilUtc,
                        DistributedBruteforceTriggered = distributedTriggered
                    };
                }

                return new PasswordAttemptResult
                {
                    Outcome = distributedTriggered
                        ? PasswordAttemptOutcome.PasswordLoginTemporarilyDisabled
                        : PasswordAttemptOutcome.InvalidPassword,
                    RequiredDelay = delay,
                    LockedUntilUtc = distributedTriggered ? _passwordDisabledUntilUtc : null,
                    DistributedBruteforceTriggered = distributedTriggered
                };
            }
        }
    }
}
