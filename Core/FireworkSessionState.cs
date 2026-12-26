using System;
using System.Collections.Generic;

namespace SailwindNewYearFireworks.Core
{
    /// <summary>
    /// Buffers incoming live and baseline fireworks (both single rockets and mortar shows) until
    /// local world, floating origin, and post-join teleports settle so distant horizon checks do not
    /// prematurely cull active New Year celebrations. Pure C#.
    /// </summary>
    public sealed class FireworkPendingQueue
    {
        public const int MaxPending = 48;
        public const double SettledBaselineCullGraceSeconds = 2.5;

        private sealed class Entry
        {
            public bool IsShow;
            public uint Uid;
            public FireworkLaunchData Launch;
            public FireworkShowData Show;
            public bool IsBaseline;
            public EffectRunStamp Stamp;
            public double ReceivedRealtimeSec;
            public double FirstSettledOutOfRangeRealtimeSec;
        }

        private readonly List<Entry> _entries = new List<Entry>();

        public int Count => _entries.Count;

        public bool EnqueueRocket(in FireworkLaunchData launch, bool isBaseline, double nowRealtimeSec, FireworkDeduplicator dedup, EffectRunStamp stamp = default)
        {
            if (isBaseline && !stamp.IsValid) return false;
            if (launch.RocketUid == 0u)
                return false;
            if (dedup != null && dedup.Contains(launch.RocketUid))
                return false;

            for (int i = 0; i < _entries.Count; i++)
            {
                if (!_entries[i].IsShow && _entries[i].Uid == launch.RocketUid)
                {
                    if (!isBaseline && _entries[i].IsBaseline)
                    {
                        // A live packet wins over an unverified/stale baseline with the same UID.
                        _entries.RemoveAt(i);
                        break;
                    }
                    return false;
                }
            }

            if (_entries.Count >= MaxPending)
                _entries.RemoveAt(0);

            _entries.Add(new Entry
            {
                IsShow = false,
                Uid = launch.RocketUid,
                Launch = launch,
                IsBaseline = isBaseline,
                Stamp = stamp,
                ReceivedRealtimeSec = nowRealtimeSec,
                FirstSettledOutOfRangeRealtimeSec = -1.0,
            });
            return true;
        }

        public bool EnqueueShow(in FireworkShowData show, bool isBaseline, double nowRealtimeSec, FireworkDeduplicator dedup, EffectRunStamp stamp = default)
        {
            if (isBaseline && !stamp.IsValid) return false;
            if (show.ShowUid == 0u)
                return false;
            if (dedup != null && dedup.Contains(show.ShowUid))
                return false;

            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].IsShow && _entries[i].Uid == show.ShowUid)
                {
                    if (!isBaseline && _entries[i].IsBaseline)
                    {
                        // A live packet wins over an unverified/stale baseline with the same UID.
                        _entries.RemoveAt(i);
                        break;
                    }
                    return false;
                }
            }

            if (_entries.Count >= MaxPending)
                _entries.RemoveAt(0);

            _entries.Add(new Entry
            {
                IsShow = true,
                Uid = show.ShowUid,
                Show = show,
                IsBaseline = isBaseline,
                Stamp = stamp,
                ReceivedRealtimeSec = nowRealtimeSec,
                FirstSettledOutOfRangeRealtimeSec = -1.0,
            });
            return true;
        }

        public void DrainReady(
            bool worldReady,
            EffectRunStamp clock,
            double nowRealtimeSec,
            in FireworkVec3 observerRealPos,
            float horizonMeters,
            FireworkDeduplicator rocketDedup,
            FireworkDeduplicator showDedup,
            Func<FireworkLaunchData, float, bool, bool> spawnRocketAction,
            Func<FireworkShowData, float, bool, bool> spawnShowAction)
        {
            if (_entries.Count == 0)
                return;

            double maxDistSq = (double)horizonMeters * horizonMeters;

            for (int i = 0; i < _entries.Count; i++)
            {
                Entry entry = _entries[i];
                FireworkDeduplicator activeDedup = entry.IsShow ? showDedup : rocketDedup;
                if (activeDedup != null && activeDedup.Contains(entry.Uid))
                {
                    _entries.RemoveAt(i--);
                    continue;
                }

                float totalDuration = entry.IsShow
                    ? FireworkShowChoreographer.ComputeTotalShowDuration(entry.Show)
                    : FireworkPalette.TotalDurationSeconds(entry.Launch.Style);

                float ageSeconds;
                if (entry.IsBaseline)
                {
                    // Baselines can precede the first sample. Never guess their UTC age or replay
                    // them after a restart. Missing-clock entries age out even on older runtimes.
                    if (!clock.IsValid && nowRealtimeSec - entry.ReceivedRealtimeSec < totalDuration) continue;
                    if (!entry.Stamp.TryAge(clock, out double age) || age >= totalDuration - 0.35)
                    {
                        _entries.RemoveAt(i--);
                        continue;
                    }
                    ageSeconds = (float)age;
                }
                else
                {
                    double liveAge = nowRealtimeSec - entry.ReceivedRealtimeSec;
                    if (liveAge < -0.1 || liveAge >= totalDuration - 0.35)
                    {
                        _entries.RemoveAt(i--);
                        continue;
                    }
                    ageSeconds = (float)(liveAge < 0.0 ? 0.0 : liveAge);
                }

                if (!worldReady)
                {
                    entry.FirstSettledOutOfRangeRealtimeSec = -1.0;
                    continue;
                }

                FireworkVec3 checkPos = entry.IsShow
                    ? entry.Show.OriginReal
                    : (ageSeconds < FireworkPalette.AscentDurationSeconds(entry.Launch.Style)
                        ? FireworkBallistics.EvaluateAscent(entry.Launch, ageSeconds).RealPosition
                        : FireworkBallistics.EvaluateApex(entry.Launch));

                if (!entry.IsShow && ageSeconds < FireworkPalette.AscentDurationSeconds(entry.Launch.Style))
                {
                    FireworkAscentSample ascentSample = FireworkBallistics.EvaluateAscent(entry.Launch, ageSeconds);
                    if (ascentSample.Quenched)
                    {
                        if (activeDedup != null) activeDedup.TryMarkSeen(entry.Uid);
                        _entries.RemoveAt(i--);
                        continue;
                    }
                }

                double dx = (double)checkPos.X - observerRealPos.X;
                double dy = (double)checkPos.Y - observerRealPos.Y;
                double dz = (double)checkPos.Z - observerRealPos.Z;
                double distSq = dx * dx + dy * dy + dz * dz;

                if (distSq <= maxDistSq)
                {
                    bool spawned = entry.IsShow
                        ? (spawnShowAction == null || spawnShowAction(entry.Show, ageSeconds, !entry.IsBaseline))
                        : (spawnRocketAction == null || spawnRocketAction(entry.Launch, ageSeconds, !entry.IsBaseline));

                    if (spawned)
                    {
                        if (activeDedup != null) activeDedup.TryMarkSeen(entry.Uid);
                        _entries.RemoveAt(i--);
                        continue;
                    }
                }

                if (entry.IsBaseline)
                {
                    if (entry.FirstSettledOutOfRangeRealtimeSec < 0.0)
                        entry.FirstSettledOutOfRangeRealtimeSec = nowRealtimeSec;
                    else if (nowRealtimeSec - entry.FirstSettledOutOfRangeRealtimeSec >= SettledBaselineCullGraceSeconds)
                    {
                        if (activeDedup != null) activeDedup.TryMarkSeen(entry.Uid);
                        _entries.RemoveAt(i--);
                    }
                }
            }
        }

        public void Clear()
        {
            _entries.Clear();
        }
    }

    /// <summary>
    /// Coordinates client shell selection preferences (handling pre-SessionStarted joins, late P2P baselines,
    /// self-echo races, and external config changes), debounced flushes, and dynamic TTL cleanup for
    /// ephemeral ScopePlayer active events. Pure C#.
    /// </summary>
    public sealed class FireworkSessionState
    {
        public const float NetworkStyleDebounceSeconds = 0.45f;
        public const float ConfigStyleDebounceSeconds = 1.25f;
        public const float EventTtlPaddingSeconds = 1.25f;

        private float _flushNetworkAt;
        private float _flushConfigAt;
        private float _clearPublishedAt;
        private uint _activeRevision, _dueCleanupRevision;
        private byte[] _awaitingActivePublication;

        private void ResetCleanup()
        {
            _activeRevision = _dueCleanupRevision = 0;
            _awaitingActivePublication = null;
        }

        // Match a local publication only to its own committed state echo, never to whatever value
        // happens to occupy the player's active-effect key at expiration.
        public void ObserveActivePublication(Guid playerId, uint revision, byte[] payload)
        {
            if (playerId == Guid.Empty || playerId != LocalPlayerId || revision == 0 ||
                _awaitingActivePublication == null || payload == null ||
                payload.Length != _awaitingActivePublication.Length) return;
            for (int i = 0; i < payload.Length; ++i)
                if (payload[i] != _awaitingActivePublication[i]) return;
            _activeRevision = revision;
            _awaitingActivePublication = null;
        }

        public uint TakeCleanupRevision()
        {
            uint revision = _dueCleanupRevision;
            _dueCleanupRevision = 0;
            return revision;
        }

        private void ExpireCleanup()
        {
            _dueCleanupRevision = _activeRevision;
            _activeRevision = 0;
            _awaitingActivePublication = null;
        }
        private float _activeShowEndsAt;
        private bool _preSessionNetworkStylePending;
        private bool _needsDeleteStalePublishedEvent;
        private byte[] _deferredActiveEventPayload;
        private float _deferredActiveEventDurationSeconds;
        private bool _deferredActiveEventIsShow;
        private float _deferredActiveEventAt;

        public FireworkSelection SelectedStyle { get; private set; }
        public Guid LocalPlayerId { get; private set; }
        public bool PreferredStyleNetworkDirty { get; private set; }
        public bool ConfigDirty { get; private set; }
        public bool HasPublishedActiveEvent { get; private set; }

        public FireworkSessionState(FireworkSelection initialStyle)
        {
            SelectedStyle = FireworkPalette.SanitizeSelection(initialStyle);
        }

        public void BeginSession(Guid localPlayerId, bool hasServerStyle, FireworkSelection serverStyle)
        {
            ResetCleanup();
            LocalPlayerId = localPlayerId;
            HasPublishedActiveEvent = false;
            _needsDeleteStalePublishedEvent = false;
            bool hasDeferredShow = _deferredActiveEventPayload != null && _deferredActiveEventIsShow;
            if (!hasDeferredShow)
                _activeShowEndsAt = 0f;

            if (localPlayerId == Guid.Empty)
                return;

            if (_preSessionNetworkStylePending)
            {
                _preSessionNetworkStylePending = false;
                PreferredStyleNetworkDirty = true;
                _flushNetworkAt = 0f;
                return;
            }

            PreferredStyleNetworkDirty = false;

            if (hasServerStyle)
            {
                FireworkSelection sanitized = FireworkPalette.SanitizeSelection(serverStyle);
                if (SelectedStyle != sanitized)
                {
                    SelectedStyle = sanitized;
                    ConfigDirty = true;
                    _flushConfigAt = 0f;
                }
            }
        }

        public void EndSession()
        {
            ResetCleanup();
            LocalPlayerId = Guid.Empty;
            PreferredStyleNetworkDirty = false;
            _preSessionNetworkStylePending = false;
            HasPublishedActiveEvent = false;
            _needsDeleteStalePublishedEvent = false;
            _deferredActiveEventPayload = null;
            _deferredActiveEventDurationSeconds = 0f;
            _deferredActiveEventIsShow = false;
            _activeShowEndsAt = 0f;
        }

        public bool OnRemotePreferredStyle(Guid playerId, FireworkSelection serverStyle, bool isBaseline, bool fromServerPlugin)
        {
            if (LocalPlayerId == Guid.Empty || playerId != LocalPlayerId)
                return false;
            if (!isBaseline && !fromServerPlugin)
                return false;
            if (PreferredStyleNetworkDirty || _preSessionNetworkStylePending)
                return false;

            FireworkSelection sanitized = FireworkPalette.SanitizeSelection(serverStyle);
            if (SelectedStyle != sanitized)
            {
                SelectedStyle = sanitized;
                ConfigDirty = true;
                _flushConfigAt = 0f;
                return true;
            }
            return false;
        }

        public FireworkSelection CycleStyle(float nowUnscaled, bool inSession)
        {
            SelectedStyle = FireworkPalette.CycleNextSelection(SelectedStyle);
            ConfigDirty = true;
            _flushConfigAt = nowUnscaled + ConfigStyleDebounceSeconds;

            if (inSession)
            {
                if (LocalPlayerId != Guid.Empty)
                {
                    PreferredStyleNetworkDirty = true;
                    _preSessionNetworkStylePending = false;
                    _flushNetworkAt = nowUnscaled + NetworkStyleDebounceSeconds;
                }
                else
                {
                    _preSessionNetworkStylePending = true;
                }
            }
            return SelectedStyle;
        }

        public void OnExternalConfigStyleChanged(FireworkSelection newStyle, float nowUnscaled, bool inSession)
        {
            FireworkSelection sanitized = FireworkPalette.SanitizeSelection(newStyle);
            bool changed = SelectedStyle != sanitized;
            SelectedStyle = sanitized;
            ConfigDirty = false;

            if (changed && inSession)
            {
                if (LocalPlayerId != Guid.Empty)
                {
                    PreferredStyleNetworkDirty = true;
                    _preSessionNetworkStylePending = false;
                    _flushNetworkAt = nowUnscaled + NetworkStyleDebounceSeconds;
                }
                else
                {
                    _preSessionNetworkStylePending = true;
                }
            }
        }

        public bool ShouldPublishActiveEvent(bool isShow, float nowUnscaled)
        {
            return isShow || nowUnscaled >= _activeShowEndsAt;
        }

        public void RecordPublishedActiveEvent(float durationSeconds, bool isShow, float nowUnscaled, byte[] payload = null)
        {
            ResetCleanup();
            _awaitingActivePublication = payload;
            float clampedDur = durationSeconds < 0.5f ? 0.5f : durationSeconds;
            float clearAt = nowUnscaled + clampedDur + EventTtlPaddingSeconds;
            if (!HasPublishedActiveEvent || clearAt > _clearPublishedAt)
                _clearPublishedAt = clearAt;

            if (isShow)
            {
                float showEnd = nowUnscaled + clampedDur;
                if (showEnd > _activeShowEndsAt)
                    _activeShowEndsAt = showEnd;
            }

            HasPublishedActiveEvent = true;
            _needsDeleteStalePublishedEvent = false;
            _deferredActiveEventPayload = null;
            _deferredActiveEventIsShow = false;
        }

        public void DeferActiveEventPublish(byte[] payload, float durationSeconds, bool isShow, float nowUnscaled)
        {
            if (!ShouldPublishActiveEvent(isShow, nowUnscaled))
                return;

            _deferredActiveEventPayload = payload;
            _deferredActiveEventDurationSeconds = durationSeconds;
            _deferredActiveEventIsShow = isShow;
            _deferredActiveEventAt = nowUnscaled;
            if (isShow)
            {
                float clampedDur = durationSeconds < 0.5f ? 0.5f : durationSeconds;
                float showEnd = nowUnscaled + clampedDur;
                if (showEnd > _activeShowEndsAt)
                    _activeShowEndsAt = showEnd;
            }
            _needsDeleteStalePublishedEvent = false;
        }

        public void OnLocalBaselineActiveEvent(double ageSeconds, float totalDurationSeconds, bool isShow, float nowUnscaled, uint revision = 0)
        {
            if (_deferredActiveEventPayload != null || _awaitingActivePublication != null ||
                (HasPublishedActiveEvent && (revision == 0 || revision <= _activeRevision)))
                return;
            _activeRevision = revision;
            _needsDeleteStalePublishedEvent = false;
            HasPublishedActiveEvent = false;
            _activeShowEndsAt = 0f;

            if (ageSeconds < 0 || ageSeconds >= totalDurationSeconds)
            {
                _needsDeleteStalePublishedEvent = true;
            }
            else
            {
                double remBody = Math.Max(0.5, totalDurationSeconds - Math.Max(0.0, ageSeconds));
                double rem = (totalDurationSeconds + EventTtlPaddingSeconds) - Math.Max(0.0, ageSeconds);
                HasPublishedActiveEvent = true;
                _clearPublishedAt = nowUnscaled + (float)Math.Max(0.5, rem);
                if (isShow)
                {
                    float showEnd = nowUnscaled + (float)remBody;
                    if (showEnd > _activeShowEndsAt)
                        _activeShowEndsAt = showEnd;
                }
            }
        }

        public void PollMaintenance(
            float nowUnscaled,
            bool inSession,
            bool forceFlushStyle,
            out bool flushNetworkStyle,
            out bool flushConfigSave,
            out bool clearPublishedActiveEvent,
            out byte[] publishDeferredActiveEvent)
        {
            flushNetworkStyle = false;
            flushConfigSave = false;
            clearPublishedActiveEvent = false;
            publishDeferredActiveEvent = null;

            if (!inSession)
            {
                _preSessionNetworkStylePending = false;
                _deferredActiveEventPayload = null;
                _deferredActiveEventIsShow = false;
                _activeShowEndsAt = 0f;
            }

            if (inSession && LocalPlayerId != Guid.Empty && PreferredStyleNetworkDirty &&
                (forceFlushStyle || nowUnscaled >= _flushNetworkAt))
            {
                PreferredStyleNetworkDirty = false;
                flushNetworkStyle = true;
            }

            if (ConfigDirty && (forceFlushStyle || nowUnscaled >= _flushConfigAt))
            {
                ConfigDirty = false;
                flushConfigSave = true;
            }

            if (inSession && LocalPlayerId != Guid.Empty && _deferredActiveEventPayload != null)
            {
                byte[] payload = _deferredActiveEventPayload;
                float dur = _deferredActiveEventDurationSeconds;
                bool isShow = _deferredActiveEventIsShow;
                float firedAt = _deferredActiveEventAt;
                _deferredActiveEventPayload = null;
                _deferredActiveEventIsShow = false;

                if (nowUnscaled - firedAt < dur - 0.35f)
                {
                    publishDeferredActiveEvent = payload;
                    RecordPublishedActiveEvent(dur, isShow, firedAt, payload);
                }
            }

            if (inSession && LocalPlayerId != Guid.Empty &&
                (_needsDeleteStalePublishedEvent || (HasPublishedActiveEvent && nowUnscaled >= _clearPublishedAt)))
            {
                _needsDeleteStalePublishedEvent = false;
                HasPublishedActiveEvent = false;
                _activeShowEndsAt = 0f;
                ExpireCleanup();
                clearPublishedActiveEvent = true;
            }
        }
    }

    /// <summary>
    /// Per-sender token bucket limiter protecting clients on busy public servers from inbound
    /// rocket or mortar-show packet floods. Pure C#.
    /// </summary>
    public sealed class FireworkInboundRateLimiter
    {
        public const float MaxRocketBurst = 6f;
        public const float RocketRefillPerSec = 2.0f;
        public const float MaxShowBurst = 2f;
        public const float ShowRefillPerSec = 1f / 3.0f;
        public const int MaxTrackedSenders = 128;

        private sealed class Bucket
        {
            public float RocketTokens;
            public float ShowTokens;
            public double LastRocketAt;
            public double LastShowAt;
        }

        private readonly Dictionary<uint, Bucket> _buckets = new Dictionary<uint, Bucket>();

        public int TrackedSenderCount => _buckets.Count;

        public bool AllowRocket(uint senderNetId, double nowRealtimeSec)
        {
            return ConsumeToken(senderNetId, nowRealtimeSec, isShow: false);
        }

        public bool AllowShow(uint senderNetId, double nowRealtimeSec)
        {
            return ConsumeToken(senderNetId, nowRealtimeSec, isShow: true);
        }

        public void Clear()
        {
            _buckets.Clear();
        }

        private bool ConsumeToken(uint senderNetId, double nowRealtimeSec, bool isShow)
        {
            if (!_buckets.TryGetValue(senderNetId, out Bucket bucket))
            {
                if (_buckets.Count >= MaxTrackedSenders)
                    EvictOldestSender();

                bucket = new Bucket
                {
                    RocketTokens = MaxRocketBurst,
                    ShowTokens = MaxShowBurst,
                    LastRocketAt = nowRealtimeSec,
                    LastShowAt = nowRealtimeSec,
                };
                _buckets[senderNetId] = bucket;
            }

            if (isShow)
            {
                double elapsed = nowRealtimeSec > bucket.LastShowAt ? (nowRealtimeSec - bucket.LastShowAt) : 0.0;
                bucket.LastShowAt = nowRealtimeSec;
                bucket.ShowTokens = (float)Math.Min(MaxShowBurst, bucket.ShowTokens + elapsed * ShowRefillPerSec);
                if (bucket.ShowTokens >= 1.0f)
                {
                    bucket.ShowTokens -= 1.0f;
                    return true;
                }
                return false;
            }

            double rElapsed = nowRealtimeSec > bucket.LastRocketAt ? (nowRealtimeSec - bucket.LastRocketAt) : 0.0;
            bucket.LastRocketAt = nowRealtimeSec;
            bucket.RocketTokens = (float)Math.Min(MaxRocketBurst, bucket.RocketTokens + rElapsed * RocketRefillPerSec);
            if (bucket.RocketTokens >= 1.0f)
            {
                bucket.RocketTokens -= 1.0f;
                return true;
            }
            return false;
        }

        private void EvictOldestSender()
        {
            uint oldestKey = 0u;
            double oldestTime = double.MaxValue;
            bool found = false;

            foreach (KeyValuePair<uint, Bucket> kv in _buckets)
            {
                double t = kv.Value.LastRocketAt >= kv.Value.LastShowAt ? kv.Value.LastRocketAt : kv.Value.LastShowAt;
                if (!found || t < oldestTime)
                {
                    oldestTime = t;
                    oldestKey = kv.Key;
                    found = true;
                }
            }

            if (found)
                _buckets.Remove(oldestKey);
        }
    }
}
