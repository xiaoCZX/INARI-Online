using System;
using System.Collections.Generic;

namespace InariOnline.Core.Rules
{
    public enum ChallengeDeathAction : byte
    {
        WaitForTeam,
        WaitForPenalty,
        RecoverDuringEntry,
        RecoverAfterResult
    }

    /// <summary>One accepted host challenge transition, bound to the source scene instance and round.</summary>
    public sealed class ChallengeRequestContext
    {
        public object SourceScene { get; private set; }
        public uint SourceRound { get; private set; }
        public bool Active { get; private set; }

        public bool TryBegin(object sourceScene, uint sourceRound, bool requestAccepted)
        {
            if (!requestAccepted || Active) return false;
            SourceScene = sourceScene;
            SourceRound = sourceRound;
            Active = true;
            return true;
        }

        public bool Matches(object sourceScene, uint sourceRound) => Active &&
            ReferenceEquals(SourceScene, sourceScene) && SourceRound == sourceRound;

        public void Clear()
        {
            SourceScene = null;
            SourceRound = 0;
            Active = false;
        }
    }

    public sealed class ChallengeWipeRetryState
    {
        private float _retryAt;
        private float _deadline;
        public bool Active { get; private set; }

        public void Begin(float now, float timeoutSeconds)
        {
            if (Active) return;
            Active = true;
            _retryAt = now;
            _deadline = now + Math.Max(0f, timeoutSeconds);
        }

        public bool CanRetry(float now) => Active && now >= _retryAt && now < _deadline;
        public bool ShouldRecover(float now) => Active && now >= _deadline;
        public void Rejected(float now, float retryInterval) { if (Active) _retryAt = now + Math.Max(0.05f, retryInterval); }
        public void Complete()
        {
            Active = false;
            _retryAt = _deadline = 0f;
        }
    }

    public static class BossChallengeDeathPolicy
    {
        public static ChallengeDeathAction Resolve(bool challengeActive, bool entryWaiting, bool resultActive, DeathMode mode)
        {
            if (challengeActive && entryWaiting) return ChallengeDeathAction.RecoverDuringEntry;
            if (challengeActive && resultActive) return ChallengeDeathAction.RecoverAfterResult;
            return mode == DeathMode.SpectateUntilNextRespawnPoint
                ? ChallengeDeathAction.WaitForTeam
                : ChallengeDeathAction.WaitForPenalty;
        }
    }

    /// <summary>在挑战场景本地加载与会话开局交接期间，保护尚未存活的本地主角。</summary>
    public sealed class ChallengeEntryProtection
    {
        private uint _roundId;
        private bool _active;

        public bool IsActive(uint roundId) => _active && roundId != 0 && roundId == _roundId;
        public bool NeedsRecovery(uint roundId, bool alive) => IsActive(roundId) && !alive;
        public bool CanCompleteLoad(uint roundId, bool alive) => roundId != 0 && roundId == _roundId && alive;

        public void Begin(uint roundId)
        {
            _roundId = roundId;
            _active = roundId != 0;
        }

        public bool MarkAlive(uint roundId)
        {
            if (!IsActive(roundId)) return false;
            _active = false;
            return true;
        }

        public void Reset()
        {
            _roundId = 0;
            _active = false;
        }
    }

    public enum TeamPlayerObservation : byte
    {
        Absent,
        Alive,
        DeathAnimation,
        WaitingRespawn,
        PenaltyWaiting,
        Unknown
    }

    public sealed class TeamWipeTracker
    {
        private sealed class Guest
        {
            public bool? Present;
            public uint DeathId;
            public uint RevivedDeathId;
            public TeamPlayerObservation State = TeamPlayerObservation.Unknown;
            public float PoseAt = float.NegativeInfinity;
        }

        private readonly Dictionary<byte, Guest> _guests = new Dictionary<byte, Guest>();
        private uint _lastHostDeath;

        public void Add(byte player) => _guests[player] = new Guest();
        public void Remove(byte player) => _guests.Remove(player);
        public void Reset()
        {
            _guests.Clear();
            _lastHostDeath = 0;
        }

        public void SetPresence(byte player, bool present)
        {
            if (_guests.TryGetValue(player, out var guest) && guest.Present != present)
                _guests[player] = new Guest { Present = present };
        }

        public bool IsPresent(byte player) => _guests.TryGetValue(player, out var guest) && guest.Present == true;

        public void ObservePose(byte player, float now)
        {
            if (IsPresent(player)) _guests[player].PoseAt = now;
        }

        public void ObserveLife(byte player, uint deathId, TeamPlayerObservation state)
        {
            if (!IsPresent(player)) return;
            var guest = _guests[player];
            if (deathId < guest.DeathId || (state == TeamPlayerObservation.WaitingRespawn && deathId <= guest.RevivedDeathId)) return;
            if (deathId != 0 && deathId == guest.DeathId && guest.State == TeamPlayerObservation.Alive &&
                state != TeamPlayerObservation.Alive) return;
            guest.DeathId = deathId;
            guest.State = state;
        }

        public TeamPlayerObservation GetObservation(byte player, float now)
        {
            if (!_guests.TryGetValue(player, out var guest) || guest.Present == false) return TeamPlayerObservation.Absent;
            // A reliable waiting receipt survives a lost pose stream. All other stale observations are unknown.
            if (guest.State == TeamPlayerObservation.WaitingRespawn && guest.DeathId > guest.RevivedDeathId)
                return TeamPlayerObservation.WaitingRespawn;
            return now - guest.PoseAt > 2f ? TeamPlayerObservation.Unknown : guest.State;
        }

        public bool TryCollectWipe(uint hostDeathId, bool hostWaiting, float now, Dictionary<byte, uint> waitingGuests)
        {
            if (!TryObserveWipe(hostDeathId, hostWaiting, now, waitingGuests)) return false;
            return CommitWipe(hostDeathId, waitingGuests);
        }

        public bool TryObserveWipe(uint hostDeathId, bool hostWaiting, float now, Dictionary<byte, uint> waitingGuests)
        {
            waitingGuests.Clear();
            if (!hostWaiting || hostDeathId <= _lastHostDeath) return false;
            foreach (var entry in _guests)
            {
                var state = GetObservation(entry.Key, now);
                if (state == TeamPlayerObservation.Absent) continue;
                if (state != TeamPlayerObservation.WaitingRespawn)
                {
                    waitingGuests.Clear();
                    return false;
                }
                waitingGuests.Add(entry.Key, entry.Value.DeathId);
            }
            return true;
        }

        public bool CommitWipe(uint hostDeathId, IReadOnlyDictionary<byte, uint> waitingGuests)
        {
            if (hostDeathId == 0 || hostDeathId <= _lastHostDeath || waitingGuests == null) return false;
            foreach (var entry in waitingGuests)
            {
                if (!_guests.TryGetValue(entry.Key, out var guest) || guest.Present == false ||
                    guest.State != TeamPlayerObservation.WaitingRespawn || guest.DeathId != entry.Value ||
                    guest.DeathId <= guest.RevivedDeathId) return false;
            }
            _lastHostDeath = hostDeathId;
            foreach (byte player in waitingGuests.Keys) InvalidateWaitingReceipt(player);
            return true;
        }

        public void InvalidateWaitingReceipt(byte player)
        {
            if (!_guests.TryGetValue(player, out var guest) ||
                (guest.State != TeamPlayerObservation.WaitingRespawn && guest.State != TeamPlayerObservation.DeathAnimation)) return;
            guest.RevivedDeathId = guest.DeathId;
            guest.State = TeamPlayerObservation.Unknown;
        }
    }

    /// <summary>本地死亡回调的生命周期，以及检查点和全灭通知对当前死亡的唤醒。</summary>
    public sealed class TeamRespawnDelivery
    {
        private uint _round;
        private uint _deathSequence;
        private uint _lastGeneration;
        private uint _pendingGeneration;
        private bool _localRestartRequested;
        public uint DeathId { get; private set; }
        public uint LastDeathId => _deathSequence;
        public int Epoch { get; private set; }
        public Action ReleaseOverride { private get; set; }

        public void Reset(uint round)
        {
            _round = round;
            _deathSequence = 0;
            _lastGeneration = 0;
            EndDeath();
        }

        public void InterruptHostRound(DeathMode mode)
        {
            _round = 0;
            _pendingGeneration = 0;
            if (mode == DeathMode.SpectateUntilNextRespawnPoint) RequestLocalRestart();
        }

        public uint BeginDeath()
        {
            EndDeath();
            return DeathId = ++_deathSequence;
        }

        public void EndDeath()
        {
            var release = ReleaseOverride;
            ReleaseOverride = null;
            DeathId = 0;
            _pendingGeneration = 0;
            _localRestartRequested = false;
            Epoch++;
            release?.Invoke();
        }

        public void RequestLocalRestart()
        {
            if (DeathId != 0) _localRestartRequested = true;
        }

        public void Receive(uint round, uint generation, uint deathId)
        {
            if (round != 0 && round == _round && deathId != 0 && deathId == DeathId && generation > _lastGeneration && generation > _pendingGeneration)
                _pendingGeneration = generation;
        }

        public bool TryConsume(bool waitingRespawn, bool allowTeamNotice = true, bool paused = false)
        {
            if (!waitingRespawn || paused || (!_localRestartRequested && (!allowTeamNotice || _pendingGeneration == 0))) return false;
            if (_pendingGeneration != 0) _lastGeneration = _pendingGeneration;
            EndDeath();
            return true;
        }
    }
}
