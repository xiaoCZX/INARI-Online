using System;
using System.Collections.Generic;

namespace InariOnline.Core.Rules
{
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
