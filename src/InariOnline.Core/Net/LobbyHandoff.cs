using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using InariOnline.Core.GameBuild;
using InariOnline.Core.Protocol;

namespace InariOnline.Core.Net
{
    public interface ILobbyMigrationStore
    {
        ulong Owner { get; }
        int MemberLimit { get; }
        bool Contains(ulong steamId);
        string Read(string key);
        bool Write(string key, string value);
        bool SetJoinable(bool joinable);
        bool SetOwner(ulong steamId);
    }

    public static class LobbyPublication
    {
        public const string HostKey = "io_host";
        public const string NonceKey = "io_nonce";
        public const string EpochKey = "io_epoch";
        public const string JoinKey = "io_join";
        public const string StateKey = "io_state";
        public const string MaxKey = "io_max";
        public const string PasswordKey = "io_pw";
        public const string PasswordSaltKey = "io_pw_salt";

        public static int NormalizeCapacity(int requested) => Math.Clamp(requested, ProtocolConstants.MinPlayers, ProtocolConstants.MaxPlayers);
        public static bool IsCapacity(int players) => players >= ProtocolConstants.MinPlayers && players <= ProtocolConstants.MaxPlayers;

        public static bool TryReadCapacity(ILobbyMigrationStore lobby, out int capacity)
        {
            int limit = lobby.MemberLimit;
            string advertised = lobby.Read(MaxKey);
            if (string.IsNullOrEmpty(advertised))
            {
                capacity = limit;
                return IsCapacity(capacity);
            }
            return int.TryParse(advertised, NumberStyles.None, CultureInfo.InvariantCulture, out capacity) &&
                IsCapacity(capacity) && (limit == 0 || capacity == limit);
        }

        public static string Epoch(ulong host, ulong nonce) => Id(host) + "/" + Nonce(nonce);
        public static string Nonce(ulong value) => value.ToString("x16", CultureInfo.InvariantCulture);
        public static string Id(ulong value) => value.ToString(CultureInfo.InvariantCulture);

        public static bool WriteChecked(ILobbyMigrationStore lobby, string key, string value) =>
            ReadMatches(lobby, key, value) || (lobby.Write(key, value) && ReadMatches(lobby, key, value));

        public static bool SetEntry(ILobbyMigrationStore lobby, bool joinable)
        {
            if (joinable)
            {
                if (lobby.SetJoinable(true) && WriteChecked(lobby, JoinKey, "1")) return true;
                lobby.SetJoinable(false);
                WriteChecked(lobby, JoinKey, "0");
                return false;
            }
            bool closed = lobby.SetJoinable(false);
            return WriteChecked(lobby, JoinKey, "0") && closed;
        }

        public static string StateName(SessionState state) => state switch
        {
            SessionState.Lobby => "lobby",
            SessionState.Loading => "loading",
            SessionState.InGame => "playing",
            _ => "closed"
        };

        public static bool CanOpenEntry(SessionState state, bool allowLateJoin) =>
            state == SessionState.Lobby || (state == SessionState.InGame && allowLateJoin);

        public static bool IsEntryOpen(ILobbyMigrationStore lobby)
        {
            var state = lobby.Read(StateKey);
            return (state == "lobby" || state == "playing") && lobby.Read(JoinKey) == "1";
        }

        public static bool RepairState(ILobbyMigrationStore lobby, ulong host, string state, bool joinable, bool published) =>
            lobby.Owner == host && ((published && lobby.Read(StateKey) == state && lobby.Read(JoinKey) == (joinable ? "1" : "0")) ||
                SetState(lobby, host, state, joinable));

        public static bool SetState(ILobbyMigrationStore lobby, ulong host, string state, bool joinable)
        {
            if (host == 0 || lobby.Owner != host) return false;
            if (joinable && WriteChecked(lobby, StateKey, state)) return SetEntry(lobby, true);
            bool closed = SetEntry(lobby, false);
            return !joinable && WriteChecked(lobby, StateKey, state) && closed;
        }

        // Accept a locally held or freshly computed proof. The advertised value is only a verifier.
        public static bool TryMatchPassword(string advertised, byte[] candidate, out byte[] proof)
        {
            proof = Array.Empty<byte>();
            if (string.IsNullOrEmpty(advertised)) return true;
            if (candidate?.Length != RoomPassword.ProofBytes ||
                !string.Equals(advertised, RoomPassword.ToHex(candidate), StringComparison.OrdinalIgnoreCase)) return false;
            proof = candidate;
            return true;
        }

        public static bool Publish(ILobbyMigrationStore lobby, string gameTag, ulong host, ulong nonce, int maxPlayers,
            string state, bool isPublic, ulong passwordSalt, byte[] passwordProof)
        {
            if (lobby.Owner != host || lobby.MemberLimit != maxPlayers || !IsCapacity(maxPlayers)) return false;
            foreach (var pair in Values(gameTag, host, nonce, maxPlayers, state, isPublic, passwordSalt, passwordProof))
                if (!WriteChecked(lobby, pair.Key, pair.Value)) return false;
            // Write the generation marker last. Readers can observe the individual Steam keys in different updates.
            return lobby.Owner == host && WriteChecked(lobby, EpochKey, Epoch(host, nonce));
        }

        public static bool Matches(ILobbyMigrationStore lobby, string gameTag, ulong host, ulong nonce, int maxPlayers,
            bool isPublic, ulong passwordSalt, byte[] passwordProof)
        {
            if (lobby.Owner != host || lobby.MemberLimit != maxPlayers || !ReadMatches(lobby, EpochKey, Epoch(host, nonce))) return false;
            foreach (var pair in Values(gameTag, host, nonce, maxPlayers, null, isPublic, passwordSalt, passwordProof))
                if (!ReadMatches(lobby, pair.Key, pair.Value)) return false;
            return lobby.Owner == host && ReadMatches(lobby, EpochKey, Epoch(host, nonce));
        }

        public static bool HostDepartureConfirmed(ILobbyMigrationStore lobby, ulong local, ulong host, ulong nonce)
        {
            ulong owner = lobby.Owner;
            return (owner != 0 && owner != host) ||
                (lobby.Read(StateKey) == "closed" && lobby.Read(EpochKey) == Epoch(host, nonce)) ||
                (owner == 0 && lobby.Contains(local) && !lobby.Contains(host));
        }

        public static bool OwnerChanged(ILobbyMigrationStore lobby, ulong host)
        {
            ulong owner = lobby.Owner;
            return owner != 0 && owner != host;
        }

        public static bool TryCloseAbandoned(ILobbyMigrationStore lobby, ulong local, ulong oldHost, ulong oldNonce) =>
            local != 0 && local != oldHost && lobby.Owner == local && lobby.Contains(local) && !lobby.Contains(oldHost) &&
            lobby.Read(EpochKey) == Epoch(oldHost, oldNonce) && SetState(lobby, local, "closed", false) &&
            WriteChecked(lobby, LobbyHandoff.Key, string.Empty);

        private static bool ReadMatches(ILobbyMigrationStore lobby, string key, string value) => (lobby.Read(key) ?? "") == value;

        private static IEnumerable<KeyValuePair<string, string>> Values(string gameTag, ulong host, ulong nonce, int maxPlayers,
            string state, bool isPublic, ulong passwordSalt, byte[] proof)
        {
            yield return new KeyValuePair<string, string>(MaxKey, Id((ulong)maxPlayers));
            yield return new KeyValuePair<string, string>(HostKey, Id(host));
            yield return new KeyValuePair<string, string>(NonceKey, Nonce(nonce));
            yield return new KeyValuePair<string, string>(PasswordKey, RoomPassword.ToHex(proof));
            yield return new KeyValuePair<string, string>(PasswordSaltKey, Nonce(passwordSalt));
            yield return new KeyValuePair<string, string>("io_vis", isPublic ? "public" : "private");
            yield return new KeyValuePair<string, string>("io_proto", Id(GameBuildCatalog.ProtocolVersion));
            yield return new KeyValuePair<string, string>("io_mod", GameBuildCatalog.WireCompatibleVersion);
            yield return new KeyValuePair<string, string>("io_game", gameTag);
            yield return new KeyValuePair<string, string>("io_mode", "coop");
            if (state != null) yield return new KeyValuePair<string, string>(StateKey, state);
        }
    }

    public enum LobbyHandoffRecovery { Waiting, Restored, Failed }

    /// <summary>Old-owner-authored handoff. The successor may commit only after Steam reports it as owner.</summary>
    public sealed class LobbyHandoff
    {
        public const string Key = "io_handoff";
        public const int PrepareSeconds = 8;
        public const int CommitSeconds = 12;
        public const int RecoverySeconds = 6;
        public const int OldHostLeaveGraceSeconds = 5;
        public const int GuestWaitSeconds = PrepareSeconds + CommitSeconds + RecoverySeconds + OldHostLeaveGraceSeconds;
        private const int MaxEncodedLength = 8192;

        public ulong OldHost { get; private set; }
        public ulong OldNonce { get; private set; }
        public ulong Successor { get; private set; }
        public ulong NewNonce { get; private set; }
        public bool WasJoinable { get; private set; }
        public string OldState { get; private set; }
        public bool IsPublic { get; private set; }
        public ulong PasswordSalt { get; private set; }
        public byte[] PasswordProof { get; private set; }
        public ulong[] Kicked { get; private set; }
        public SessionRules Rules { get; private set; }
        public int Capacity => Rules.MaxPlayers;
        public string Encoded { get; private set; }
        public string PlanDigest { get; private set; }
        public string ReadyValue => LobbyPublication.Nonce(NewNonce);

        private LobbyHandoff() { }

        public static bool TryCreate(ulong oldHost, ulong oldNonce, ulong successor, ulong newNonce, bool wasJoinable, string oldState,
            bool isPublic, ulong passwordSalt, byte[] proof, ulong[] kicked, SessionRules rules, out LobbyHandoff handoff)
        {
            handoff = null;
            if (kicked.Length > MaxEncodedLength / sizeof(ulong)) return false;
            var writer = new PacketWriter();
            writer.WriteULong(oldHost);
            writer.WriteULong(oldNonce);
            writer.WriteULong(successor);
            writer.WriteULong(newNonce);
            writer.WriteBool(wasJoinable);
            writer.WriteString(oldState);
            writer.WriteBool(isPublic);
            writer.WriteULong(passwordSalt);
            writer.WriteBytes(proof);
            writer.WriteUShort((ushort)kicked.Length);
            foreach (ulong steamId in kicked) writer.WriteULong(steamId);
            rules.Write(writer);
            return TryDecode(Convert.ToBase64String(writer.ToArray()), out handoff);
        }

        public static bool TryDecode(string value, out LobbyHandoff handoff)
        {
            handoff = null;
            if (string.IsNullOrEmpty(value) || value.Length >= MaxEncodedLength) return false;
            byte[] bytes;
            try { bytes = Convert.FromBase64String(value); } catch (FormatException) { return false; }
            var reader = new PacketReader(bytes);
            if (!reader.TryReadULong(out var oldHost) || !reader.TryReadULong(out var oldNonce) || !reader.TryReadULong(out var successor) ||
                !reader.TryReadULong(out var newNonce) || oldHost == 0 || successor == 0 || oldHost == successor || oldNonce == 0 || newNonce == 0 || oldNonce == newNonce ||
                !reader.TryReadBool(out var joinable) || !reader.TryReadString(64, out var oldState) || !reader.TryReadBool(out var isPublic) ||
                !reader.TryReadULong(out var salt) || salt == 0 || !reader.TryReadBytesPrefixed(RoomPassword.ProofBytes, out var proof) ||
                (proof.Length != 0 && proof.Length != RoomPassword.ProofBytes) || !reader.TryReadUShort(out var count) || count > reader.Remaining / sizeof(ulong)) return false;

            var kicked = new ulong[count];
            for (int i = 0; i < kicked.Length; i++)
                if (!reader.TryReadULong(out kicked[i]) || kicked[i] == 0 || kicked[i] == successor) return false;
            if (!SessionRules.TryRead(ref reader, out var rules) || !reader.IsAtEnd || !LobbyPublication.IsCapacity(rules.MaxPlayers)) return false;

            handoff = new LobbyHandoff
            {
                OldHost = oldHost, OldNonce = oldNonce, Successor = successor, NewNonce = newNonce,
                WasJoinable = joinable, OldState = oldState, IsPublic = isPublic, PasswordSalt = salt,
                PasswordProof = proof, Kicked = kicked, Rules = rules, Encoded = value
            };
            using (var sha = SHA256.Create()) handoff.PlanDigest = Convert.ToBase64String(sha.ComputeHash(bytes));
            return true;
        }

        public bool MatchesNotice(HostMigratingMsg notice) => notice?.NextHostSteamId == Successor && notice.Reason == PlanDigest;

        public bool TryPrepare(ILobbyMigrationStore lobby, string gameTag) =>
            LobbyPublication.Matches(lobby, gameTag, OldHost, OldNonce, Capacity, IsPublic, PasswordSalt, PasswordProof) &&
            lobby.Contains(Successor) && LobbyPublication.SetEntry(lobby, false) && LobbyPublication.WriteChecked(lobby, Key, Encoded);

        public bool IsPreparedByOldOwner(ILobbyMigrationStore lobby, string gameTag) => lobby.Read(Key) == Encoded &&
            lobby.Read(LobbyPublication.JoinKey) == "0" &&
            LobbyPublication.Matches(lobby, gameTag, OldHost, OldNonce, Capacity, IsPublic, PasswordSalt, PasswordProof);

        public bool IsAuthorized(ILobbyMigrationStore lobby, string gameTag, LobbyHandoff observed, HostMigratingMsg notice, string oldHostDigest) =>
            observed?.Encoded == Encoded || MatchesNotice(notice) ||
            (lobby.Contains(OldHost) && oldHostDigest == PlanDigest) || IsPreparedByOldOwner(lobby, gameTag);

        public bool TryTransfer(ILobbyMigrationStore lobby) => lobby.Owner == OldHost && lobby.Contains(Successor) &&
            lobby.Read(Key) == Encoded && lobby.Read(LobbyPublication.JoinKey) == "0" && lobby.SetOwner(Successor);

        public bool TryCommit(ILobbyMigrationStore lobby, string gameTag)
        {
            if (lobby.Owner != Successor || !lobby.Contains(OldHost) || !lobby.Contains(Successor) || lobby.Read(Key) != Encoded ||
                lobby.Read(LobbyPublication.EpochKey) != LobbyPublication.Epoch(OldHost, OldNonce)) return false;
            return LobbyPublication.SetEntry(lobby, false) &&
                LobbyPublication.Publish(lobby, gameTag, Successor, NewNonce, Capacity, "lobby", IsPublic, PasswordSalt, PasswordProof);
        }

        public bool IsCommitted(ILobbyMigrationStore lobby, string gameTag) => lobby.Read(Key) == Encoded &&
            LobbyPublication.Matches(lobby, gameTag, Successor, NewNonce, Capacity, IsPublic, PasswordSalt, PasswordProof);

        public bool IsCommittedOwner(ILobbyMigrationStore lobby) => lobby.Owner == Successor && lobby.Contains(Successor) &&
            lobby.Read(LobbyPublication.EpochKey) == LobbyPublication.Epoch(Successor, NewNonce);

        public bool CanFollow(ILobbyMigrationStore lobby, string gameTag, ulong local, ulong host, ulong nonce) =>
            local != OldHost && local != Successor && host == OldHost && nonce == OldNonce && lobby.Contains(local) && IsCommitted(lobby, gameTag);

        public bool IsRestored(ILobbyMigrationStore lobby, string gameTag) => !lobby.Contains(Successor) &&
            lobby.Read(LobbyPublication.StateKey) != "closed" && string.IsNullOrEmpty(lobby.Read(Key)) &&
            LobbyPublication.Matches(lobby, gameTag, OldHost, OldNonce, Capacity, IsPublic, PasswordSalt, PasswordProof);

        public bool SuccessorUnavailable(ILobbyMigrationStore lobby)
        {
            ulong owner = lobby.Owner;
            return owner != 0 && (!lobby.Contains(Successor) || (owner != OldHost && owner != Successor));
        }

        public bool TryReturnOwnership(ILobbyMigrationStore lobby, ulong local) => local != OldHost && lobby.Owner == local &&
            lobby.Contains(local) && lobby.Contains(OldHost) && (local == Successor || !lobby.Contains(Successor)) &&
            lobby.Read(Key) == Encoded && CanRestoreEpoch(lobby) && lobby.SetOwner(OldHost);

        public LobbyHandoffRecovery Recover(ILobbyMigrationStore lobby, string gameTag, string state, bool joinable, bool expired)
        {
            if (TryRestore(lobby, gameTag, state, joinable)) return LobbyHandoffRecovery.Restored;
            return expired ? LobbyHandoffRecovery.Failed : LobbyHandoffRecovery.Waiting;
        }

        public bool CanOpenAfterHandoff(ILobbyMigrationStore lobby, bool departureGraceElapsed) =>
            IsCommittedOwner(lobby) && (departureGraceElapsed || !lobby.Contains(OldHost));

        public bool TryRestore(ILobbyMigrationStore lobby, string gameTag, string state, bool joinable) =>
            lobby.Owner == OldHost && CanRestoreEpoch(lobby) &&
            LobbyPublication.SetEntry(lobby, false) &&
            LobbyPublication.Publish(lobby, gameTag, OldHost, OldNonce, Capacity, state, IsPublic, PasswordSalt, PasswordProof) &&
            LobbyPublication.WriteChecked(lobby, Key, string.Empty) && LobbyPublication.SetEntry(lobby, joinable);

        private bool CanRestoreEpoch(ILobbyMigrationStore lobby)
        {
            var epoch = lobby.Read(LobbyPublication.EpochKey);
            return epoch == LobbyPublication.Epoch(OldHost, OldNonce) ||
                (epoch == LobbyPublication.Epoch(Successor, NewNonce) && !lobby.Contains(Successor));
        }
    }
}
