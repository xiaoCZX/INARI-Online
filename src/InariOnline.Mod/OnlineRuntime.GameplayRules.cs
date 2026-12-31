using System;
using System.Collections.Generic;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using InariOnline.Game;
using InariOnline.Game.Coop;
using InariOnline.Steam;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace InariOnline.Mod
{
    public static partial class OnlineRuntime
    {
        private const float CheckpointRadius = 24f;
        private const float LandingRadius = 72f; // 原版安全传送会向下探测最多 64 单位。
        private const float PoseMaxAge = 1.5f;
        private const float GuestCatchUpTimeout = 42f;
        private const float PresenceResendInterval = 1f;
        private const float GuestCheckpointReportTimeout = 8f;
        private const float GuestCheckpointReportRetryInterval = 0.5f;

        private readonly struct RulePose
        {
            public readonly AvatarStateMsg Avatar;
            public readonly float At;
            public RulePose(AvatarStateMsg avatar, float at) { Avatar = avatar; At = at; }
            public bool IsNear(CheckpointLocation target, float radius) => Avatar.Hp != 0 && Avatar.SceneHash != 0 &&
                target.IsNear(Avatar.SceneName, Avatar.PosX, Avatar.PosY, radius);
        }

        private sealed class PendingCheckpoint
        {
            public CheckpointLocation Point;
            public ushort PoseSequence;
            public float Deadline;
            public float NextSendAt;
        }

        private sealed class GuestCatchUp
        {
            public ulong Id;
            public CheckpointLocation Target;
            public float Deadline;
            public ushort? ArrivalSequence;
        }

        private sealed class HostCutsceneGate
        {
            public CutsceneBarrier Barrier;
            public uint SyncId;
            public float SendUntil;
            public float SendAt;
            public bool Queued;
        }

        private static readonly TeamWipeTracker _team = new TeamWipeTracker();
        private static readonly Dictionary<byte, uint> _wipeGuests = new Dictionary<byte, uint>();
        private static readonly Dictionary<byte, TeamRespawnMsg> _wipeNotices = new Dictionary<byte, TeamRespawnMsg>();
        private static readonly Dictionary<byte, RespawnActivatedMsg> _checkpointNotices = new Dictionary<byte, RespawnActivatedMsg>();
        private static readonly Dictionary<byte, List<RulePose>> _recentRulePoses = new Dictionary<byte, List<RulePose>>();
        private static readonly Dictionary<byte, ushort> _checkpointPoseUsed = new Dictionary<byte, ushort>();
        private static readonly Dictionary<(byte Player, string Scene, string Id), PendingCheckpoint> _checkpointReports =
            new Dictionary<(byte, string, string), PendingCheckpoint>();
        private static readonly RespawnCheckpointObjects _knownCheckpoints = new RespawnCheckpointObjects();
        private static readonly CheckpointLedger _receivedCheckpoints = new CheckpointLedger();
        private static readonly List<PendingCheckpoint> _localCheckpointReports = new List<PendingCheckpoint>();
        private static readonly Dictionary<byte, GuestCatchUp> _guestCatchUps = new Dictionary<byte, GuestCatchUp>();
        private static readonly Dictionary<string, HostCutsceneGate> _cutsceneGates = new Dictionary<string, HostCutsceneGate>();
        private static readonly Dictionary<string, uint> _guestCutsceneCommands = new Dictionary<string, uint>();
        private static readonly Dictionary<string, uint> _finishedGuestCutscenes = new Dictionary<string, uint>();
        private static uint _nextCutsceneSyncId;
        private static DeathStateMsg _lastGuestLife;
        private static bool? _guestAvatarPresence;
        private static CatchUpArrivalMsg _guestArrival;
        private static ulong _lastCatchUpCommand;
        private static float _nextCheckpointScan;
        private static float _nextCheckpointNotice;
        private static float _nextWipeSend;
        private static float _nextPresenceSend;

        private static bool CanGateCutscenes() => Role == LobbyRole.Host
            ? _hostSession?.State == SessionState.InGame && _hostSession.JoinedPlayerCount > 0
            : _clientSession?.State == SessionState.InGame && _clientGame?.HasActiveTempSave == true;

        private static void AttachGameplayRules()
        {
            CutsceneSync.CanGate = CanGateCutscenes;
            CutsceneSync.ReportLocalTrigger = ReportCutscene;
            CutsceneSync.PlaybackConfirmed += ConfirmCutscenePlayback;
            CutsceneSync.PlaybackReleased += FinishGuestCutscene;
            RespawnRuleRuntime.IsActiveSession = () => Role == LobbyRole.Host
                ? _hostSession != null && _hostSession.State != SessionState.Closed
                : _clientSession?.State == SessionState.InGame;
            RespawnRuleRuntime.LocalCheckpointActivated = OnLocalCheckpoint;
            SceneManager.sceneUnloaded += OnRuleSceneUnloaded;
        }

        private static void OnRuleSceneUnloaded(Scene scene)
        {
            CutsceneSync.SceneUnloaded(scene);
            _knownCheckpoints.SceneUnloaded(scene);
        }

        private static void DetachGameplayRules(bool resumeDeath = false)
        {
            CutsceneSync.CanGate = null;
            CutsceneSync.ReportLocalTrigger = null;
            CutsceneSync.PlaybackConfirmed -= ConfirmCutscenePlayback;
            CutsceneSync.PlaybackReleased -= FinishGuestCutscene;
            RespawnRuleRuntime.IsActiveSession = null;
            RespawnRuleRuntime.LocalCheckpointActivated = null;
            SceneManager.sceneUnloaded -= OnRuleSceneUnloaded;
            ResetGameplayRound(resumeDeath: resumeDeath);
        }

        private static void ResetGameplayRound(bool resumeDeath = false)
        {
            bool hadCatchUp = _pendingHostTp.Active && _pendingHostTp.IsCatchUp || _pendingGuestTp.Active && _pendingGuestTp.IsCatchUp ||
                CatchUpCanUse || CatchUpForceActive;
            if (resumeDeath) RespawnRuleRuntime.RestartNow();
            RespawnRuleRuntime.ResetForSession();
            CutsceneSync.ResetSession(resumeLocalTriggers: resumeDeath);
            _cutsceneGates.Clear();
            _guestCutsceneCommands.Clear();
            _finishedGuestCutscenes.Clear();
            _nextCutsceneSyncId = 0;
            _team.Reset();
            _wipeGuests.Clear();
            _wipeNotices.Clear();
            _checkpointNotices.Clear();
            _recentRulePoses.Clear();
            _checkpointPoseUsed.Clear();
            _checkpointReports.Clear();
            _knownCheckpoints.Reset();
            _receivedCheckpoints.Reset();
            _localCheckpointReports.Clear();
            _guestCatchUps.Clear();
            _pendingHostTp.CatchUpReservationId = 0;
            _pendingGuestTp.CatchUpReservationId = 0;
            if (_pendingHostTp.IsCatchUp) _pendingHostTp.Active = false;
            if (_pendingGuestTp.IsCatchUp) _pendingGuestTp.Active = false;
            _catchUpEngine = null;
            _lastCatchUpCommand = 0;
            _guestPresenceInGame = null;
            _guestAvatarPresence = null;
            _lastGuestLife = null;
            _guestArrival = null;
            _nextCheckpointScan = _nextCheckpointNotice = _nextCatchUpPoll = _nextAvatarSendAt = _nextWipeSend = _nextPresenceSend = 0f;
            _lastCatchUpStateSent.Clear();
            _lastCatchUpStateSentAt.Clear();
            ClearCatchUpUi();
            if (hadCatchUp) { _gatherNotice = null; _gatherNoticeUntil = 0f; }
        }

        private static void BeginHostNetworkRound()
        {
            _hostSession.GetJoinedPlayerIds(_joinedScratch);
            foreach (byte pid in _joinedScratch) _team.Add(pid);
        }

        private static void ApplyGameplayRules(SessionRules rules)
        {
            if (CoopRuntime.Rules?.DeathMode != rules.DeathMode)
            {
                _wipeNotices.Clear();
                _lastGuestLife = null;
            }
            CoopRuntime.Rules = rules;
            if (!rules.CoopCutsceneAllPlayers)
            {
                _cutsceneGates.Clear();
                CutsceneSync.Tick(Time.unscaledTime);
            }
            if (!rules.CatchUpEnabled)
            {
                CancelPendingCatchUp(_pendingGuestTp, false);
                ClearCatchUpUi();
            }
        }

        private static void RemoveGuestRuleState(byte pid, bool disconnected)
        {
            _recentRulePoses.Remove(pid);
            _checkpointPoseUsed.Remove(pid);
            _wipeNotices.Remove(pid);
            _checkpointNotices.Remove(pid);
            FinishGuestCatchUp(pid, false, Time.unscaledTime);
            foreach (var key in new List<(byte Player, string Scene, string Id)>(_checkpointReports.Keys))
                if (key.Player == pid) _checkpointReports.Remove(key);
            _lastCatchUpStateSent.Remove(pid);
            _lastCatchUpStateSentAt.Remove(pid);
            if (disconnected)
            {
                _team.Remove(pid);
                _catchUpEngine?.RemovePlayer(new PlayerId(pid));
                foreach (var gate in _cutsceneGates.Values) gate.Barrier.Remove(pid);
            }
            else _catchUpEngine?.ClearPlayerCheckpointProgress(new PlayerId(pid));
        }

        private static void HostObservePresence(byte pid, bool present)
        {
            bool wasPresent = _team.IsPresent(pid);
            _team.SetPresence(pid, present);
            if (wasPresent != present)
                InariOnlinePlugin.Log.LogInfo($"[CatchUp] presence P{pid}: {(present ? "present" : "absent")}");
            if (!present) RemoveGuestRuleState(pid, disconnected: false);
        }

        private static void HostObserveGuestPose(byte pid, AvatarStateMsg avatar)
        {
            if (_hostSession.State != SessionState.InGame || avatar.RoundId != _hostSession.RoundId || !_team.IsPresent(pid)) return;
            if (!_recentRulePoses.TryGetValue(pid, out var recent))
                _recentRulePoses[pid] = recent = new List<RulePose>(48);
            if (recent.Count > 0)
            {
                var last = recent[recent.Count - 1].Avatar;
                if (!Sequence.IsNewer(avatar.Seq, last.Seq)) return;
                if (last.SceneName != avatar.SceneName || avatar.SceneHash == 0) recent.Clear();
            }
            if (recent.Count == 48) recent.RemoveAt(0);
            float now = Time.unscaledTime;
            recent.Add(new RulePose(avatar, now));
            if (avatar.SceneHash != 0) _team.ObservePose(pid, now);
        }

        private static void HostReceiveLife(byte pid, DeathStateMsg msg)
        {
            _team.ObserveLife(pid, msg.DeathId, msg.State);
            if (_wipeNotices.TryGetValue(pid, out var notice) &&
                (msg.State == TeamPlayerObservation.Alive || msg.DeathId > notice.DeathId)) _wipeNotices.Remove(pid);
            if (msg.State != TeamPlayerObservation.Alive && _guestCatchUps.TryGetValue(pid, out var pending) &&
                !pending.ArrivalSequence.HasValue && _team.GetObservation(pid, Time.unscaledTime) != TeamPlayerObservation.Alive)
                FinishGuestCatchUp(pid, false, Time.unscaledTime);
        }

        private static void HostPollTeamWipe(float now)
        {
            if (_hostSession == null || _hostSession.State == SessionState.Closed ||
                CoopRuntime.Rules?.DeathMode != DeathMode.SpectateUntilNextRespawnPoint) return;

            var gm = Singleton<GameManager>.Instance;
            bool hostWaiting = RespawnRuleRuntime.Spectating && RespawnRuleRuntime.WaitingRespawn &&
                gm?.PlayMode != PlayMode.PauseMode && RespawnCheckpointObjects.TryGetActiveScene(gm, out _);
            if (_team.TryCollectWipe(RespawnRuleRuntime.DeathId, hostWaiting, now, _wipeGuests))
            {
                uint generation = _hostSession.NextTeamRespawnGeneration();
                foreach (var guest in _wipeGuests)
                    _wipeNotices[guest.Key] = new TeamRespawnMsg { RoundId = _hostSession.RoundId, Generation = generation, DeathId = guest.Value };
                _nextWipeSend = now;
                InariOnlinePlugin.Log.LogInfo($"[Rules] 全队已进入复活等待，执行第 {generation} 次全灭复活");
                RespawnRuleRuntime.OnTeamWipeRespawn();
            }
            if (_wipeNotices.Count == 0 || now < _nextWipeSend) return;
            _nextWipeSend = now + 0.5f;
            foreach (byte pid in new List<byte>(_wipeNotices.Keys))
                if (_wipeNotices.TryGetValue(pid, out var notice)) TrySendHostRule(pid, notice.Encode());
        }

        private static void OnLocalCheckpoint(byte _)
        {
            if (!CheckpointLocation.TryCreate(RespawnRuleRuntime.LastCheckpointScene, RespawnRuleRuntime.LastCheckpointX,
                RespawnRuleRuntime.LastCheckpointY, out var point) || point.Id != RespawnRuleRuntime.LastCheckpointId) return;
            if (Role == LobbyRole.Host && _hostSession != null)
            {
                EnsureCatchUpEngine();
                HostRecordCheckpoint(0, point, Time.unscaledTime);
            }
            else if (_clientSession?.State == SessionState.InGame && _clientGame?.HasActiveTempSave == true)
            {
                float now = Time.unscaledTime;
                PendingCheckpoint queued = QueueLocalCheckpointReport(point, now);
                if (_guestPresenceInGame == true)
                {
                    var pose = SendGuestRulePose();
                    if (pose != null && new RulePose(pose, now).IsNear(point, CheckpointRadius))
                    {
                        queued.PoseSequence = pose.Seq;
                        if (SendCheckpointReport(point, pose.Seq)) queued.NextSendAt = now + GuestCheckpointReportRetryInterval;
                    }
                }
            }
        }

        private static PendingCheckpoint QueueLocalCheckpointReport(CheckpointLocation point, float now)
        {
            foreach (var report in _localCheckpointReports)
                if (report.Point.Scene == point.Scene && report.Point.Id == point.Id)
                {
                    report.Deadline = Math.Max(report.Deadline, now + GuestCheckpointReportTimeout);
                    return report;
                }
            if (_localCheckpointReports.Count >= 8) _localCheckpointReports.RemoveAt(0);
            var pending = new PendingCheckpoint
            {
                Point = point,
                Deadline = now + GuestCheckpointReportTimeout,
                NextSendAt = now
            };
            _localCheckpointReports.Add(pending);
            return pending;
        }

        private static void HostReceiveCheckpoint(byte pid, RespawnActivatedMsg report)
        {
            if (!_team.IsPresent(pid) || (_checkpointPoseUsed.TryGetValue(pid, out var used) && !Sequence.IsNewer(report.PoseSequence, used)) ||
                !CheckpointLocation.TryCreate(report.SceneName, report.X, report.Y, out var point) ||
                point.Id != report.CheckpointId) return;
            var key = (pid, point.Scene, point.Id);
            if (_checkpointReports.Count >= 16 || _checkpointReports.ContainsKey(key)) return;
            _checkpointReports.Add(key, new PendingCheckpoint
            {
                Point = point, PoseSequence = report.PoseSequence, Deadline = Time.unscaledTime + PoseMaxAge
            });
        }

        private static void HostPollCheckpoints(float now)
        {
            if (_checkpointNotices.Count > 0 && now >= _nextCheckpointNotice)
            {
                _nextCheckpointNotice = now + 1f;
                foreach (byte guest in new List<byte>(_checkpointNotices.Keys))
                    if (_checkpointNotices.TryGetValue(guest, out var notice) && TrySendHostRule(guest, notice.Encode()))
                        _checkpointNotices.Remove(guest);
            }
            if (now >= _nextCheckpointScan)
            {
                _nextCheckpointScan = now + 1f;
                _knownCheckpoints.ObserveLoadedScenes();
            }
            if (_checkpointReports.Count == 0) return;
            foreach (var key in new List<(byte Player, string Scene, string Id)>(_checkpointReports.Keys))
            {
                if (!_checkpointReports.TryGetValue(key, out var report)) continue;
                if (now >= report.Deadline || !_team.IsPresent(key.Player))
                {
                    _checkpointReports.Remove(key);
                    continue;
                }
                if (!TryGetRulePose(key.Player, now, out var pose) || !HasReachedSequence(pose, report.PoseSequence)) continue;
                if (pose.Avatar.SceneHash == 0 || !string.Equals(pose.Avatar.SceneName, report.Point.Scene, StringComparison.Ordinal))
                {
                    _checkpointReports.Remove(key);
                    continue;
                }
                // The host and guest can be in different scenes. A checkpoint object may therefore
                // not be loaded on the host yet. Keep the wire, scene, pose and proximity checks
                // above, and use the reported canonical coordinates until the host loads the object.
                var canonical = report.Point;
                if (_knownCheckpoints.TryResolve(report.Point, out var loadedCanonical)) canonical = loadedCanonical;
                else if (!AvatarStateUtil.CanLoadGameplayScene(report.Point.Scene))
                {
                    _checkpointReports.Remove(key);
                    continue;
                }
                if (!HasNearbyRulePose(key.Player, report.PoseSequence, canonical, CheckpointRadius, now)) continue;
                _checkpointReports.Remove(key);
                if ((_checkpointPoseUsed.TryGetValue(key.Player, out var used) && !Sequence.IsNewer(report.PoseSequence, used)) ||
                    _team.GetObservation(key.Player, now) == TeamPlayerObservation.WaitingRespawn) continue;
                _checkpointPoseUsed[key.Player] = report.PoseSequence;
                HostRecordCheckpoint(key.Player, canonical, now);
            }
        }

        private static void HostRecordCheckpoint(byte pid, CheckpointLocation point, float now)
        {
            if (!IsValidTeleportTarget(point.Scene, point.X, point.Y)) return;
            if (!_catchUpEngine.RecordCheckpoint(new PlayerId(pid), point, now)) return;
            var active = _catchUpEngine.ActiveCheckpoint;
            InariOnlinePlugin.Log.LogInfo($"[Rules] P{pid} 激活重生点 #{active.Index} {point.Scene}/{point.Id}");
            if (_hostSession.State == SessionState.InGame)
            {
                var notice = new RespawnActivatedMsg
                {
                    RoundId = _hostSession.RoundId, Index = (ushort)active.Index, PlayerId = pid,
                    CheckpointId = point.Id, SceneName = point.Scene, X = point.X, Y = point.Y
                };
                var bytes = notice.Encode();
                _hostSession.GetJoinedPlayerIds(_joinedScratch);
                foreach (byte guest in _joinedScratch)
                {
                    if (!_team.IsPresent(guest)) continue;
                    _team.InvalidateWaitingReceipt(guest);
                    _wipeNotices.Remove(guest);
                    if (TrySendHostRule(guest, bytes)) _checkpointNotices.Remove(guest);
                    else _checkpointNotices[guest] = notice;
                }
            }
            if (pid != 0) RespawnRuleRuntime.OnRemoteCheckpointActivated(pid);
        }

        private static void GuestReceiveCheckpoint(RespawnActivatedMsg msg)
        {
            if (_clientGame?.HasActiveTempSave != true || _guestPresenceInGame != true || !IsValidTeleportTarget(msg.SceneName, msg.X, msg.Y) ||
                !CheckpointLocation.TryCreate(msg.SceneName, msg.X, msg.Y, out var point) || point.Id != msg.CheckpointId) return;

            if (_clientSession != null && msg.PlayerId == _clientSession.LocalPlayerId)
            {
                for (int i = _localCheckpointReports.Count - 1; i >= 0; i--)
                    if (_localCheckpointReports[i].Point.Scene == point.Scene && _localCheckpointReports[i].Point.Id == point.Id)
                        _localCheckpointReports.RemoveAt(i);
                return;
            }

            if (_receivedCheckpoints.TryConfirm(msg.Index, point))
                RespawnRuleRuntime.OnRemoteCheckpointActivated(msg.PlayerId);
        }

        private static bool ReportCutscene(string key)
        {
            if (Role == LobbyRole.Host && _hostSession?.State == SessionState.InGame)
            {
                HostReceiveCutscene(0, new CutsceneTriggerMsg { Key = key });
                return true;
            }
            return Role == LobbyRole.Guest && TrySendGuestRule(new CutsceneTriggerMsg
                { Key = key, RoundId = _clientSession?.RoundId ?? 0 }.Encode());
        }

        private static void HostReceiveCutscene(byte pid, CutsceneTriggerMsg msg)
        {
            if (!RoomCoopCutscene || string.IsNullOrWhiteSpace(msg.Key)) return;
            if (_cutsceneGates.TryGetValue(msg.Key, out var gate))
            {
                if (msg.PlaybackConfirmed && gate.SendUntil > 0f && msg.SyncId == gate.SyncId) gate.Barrier.Confirm(pid);
                if (!msg.PlaybackConfirmed) gate.Barrier.Trigger(pid);
                return;
            }
            if (msg.PlaybackConfirmed) return;
            if (CutsceneSync.HasConfirmed(msg.Key))
            {
                if (pid != 0) SendCutscene(pid, msg.Key, CutsceneSyncMsg.Play, ++_nextCutsceneSyncId);
                return;
            }
            if (_cutsceneGates.Count >= 32) return;
            _hostSession.GetJoinedPlayerIds(_joinedScratch);
            var barrier = new CutsceneBarrier(_joinedScratch, Time.unscaledTime + CutscenePlaybackQueue<object>.TriggerTimeout);
            barrier.Trigger(pid);
            _cutsceneGates.Add(msg.Key, new HostCutsceneGate { Barrier = barrier, SyncId = ++_nextCutsceneSyncId });
        }

        private static void ConfirmCutscenePlayback(string key)
        {
            if (Role == LobbyRole.Host && _cutsceneGates.TryGetValue(key, out var gate) && gate.Queued)
            {
                gate.Barrier.Confirm(0);
                gate.SendUntil = Time.unscaledTime + CutscenePlaybackQueue<object>.PlaybackTimeout;
            }
            else if (Role == LobbyRole.Guest && _guestCutsceneCommands.TryGetValue(key, out uint syncId))
            {
                FinishGuestCutscene(key);
                SendCutsceneConfirmation(key, syncId);
            }
        }

        private static void SendCutsceneConfirmation(string key, uint syncId) =>
            TrySendGuestRule(new CutsceneTriggerMsg
            {
                Key = key, RoundId = _clientSession?.RoundId ?? 0, PlaybackConfirmed = true, SyncId = syncId
            }.Encode());

        private static void FinishGuestCutscene(string key)
        {
            if (!_guestCutsceneCommands.TryGetValue(key, out uint syncId)) return;
            _guestCutsceneCommands.Remove(key);
            _finishedGuestCutscenes[key] = syncId;
        }

        private static void GuestReceiveCutscene(CutsceneSyncMsg msg)
        {
            if (!RoomCoopCutscene || _migrationWaiting || _clientGame?.HasActiveTempSave != true) return;
            if (_finishedGuestCutscenes.TryGetValue(msg.Key, out uint finished) && msg.SyncId <= finished)
            {
                if (msg.Action == CutsceneSyncMsg.Play && msg.SyncId == finished && CutsceneSync.HasConfirmed(msg.Key))
                    SendCutsceneConfirmation(msg.Key, msg.SyncId);
                return;
            }
            if (msg.Action == CutsceneSyncMsg.Release)
            {
                CutsceneSync.Release(msg.Key);
                _finishedGuestCutscenes[msg.Key] = msg.SyncId;
            }
            else if (msg.Action == CutsceneSyncMsg.Play)
            {
                if (CutsceneSync.HasConfirmed(msg.Key))
                {
                    _finishedGuestCutscenes[msg.Key] = msg.SyncId;
                    SendCutsceneConfirmation(msg.Key, msg.SyncId);
                }
                else if (CutsceneSync.QueuePlayback(msg.Key)) _guestCutsceneCommands[msg.Key] = msg.SyncId;
            }
        }

        private static void HostPollCutsceneGates(float now)
        {
            if (_cutsceneGates.Count == 0) return;
            if (!RoomCoopCutscene || _hostSession?.State != SessionState.InGame)
            {
                _cutsceneGates.Clear();
                return;
            }
            foreach (string key in new List<string>(_cutsceneGates.Keys))
            {
                var gate = _cutsceneGates[key];
                if (gate.SendUntil > 0f)
                {
                    if (gate.Barrier.IsComplete) _cutsceneGates.Remove(key);
                    else if (now >= gate.SendUntil || !CutsceneSync.HasConfirmed(key))
                    {
                        _cutsceneGates.Remove(key);
                        foreach (var peer in gate.Barrier.Players)
                            if (!gate.Barrier.HasConfirmed(peer)) SendCutscene(peer, key, CutsceneSyncMsg.Release, gate.SyncId);
                    }
                    else if (now >= gate.SendAt)
                    {
                        gate.SendAt = now + 1f;
                        foreach (var peer in gate.Barrier.Players)
                            if (!gate.Barrier.HasConfirmed(peer)) SendCutscene(peer, key, CutsceneSyncMsg.Play, gate.SyncId);
                    }
                }
                else if (now >= gate.Barrier.Deadline)
                {
                    _cutsceneGates.Remove(key);
                    CutsceneSync.Release(key);
                    foreach (var peer in gate.Barrier.Players)
                        if (peer != 0) SendCutscene(peer, key, CutsceneSyncMsg.Release, gate.SyncId);
                }
                else if (!gate.Queued && gate.Barrier.IsReady(now))
                {
                    gate.Queued = CutsceneSync.QueuePlayback(key);
                }
            }
        }

        private static void SendCutscene(byte pid, string key, byte action, uint syncId) =>
            TrySendHostRule(pid, new CutsceneSyncMsg { RoundId = _hostSession.RoundId, Action = action, Key = key, SyncId = syncId }.Encode());

        private static bool TrySendHostRule(byte pid, byte[] data)
        {
            if (_hostSession?.State != SessionState.InGame || !_hostSession.TryGetPeer(pid, out var peer) || !peer.Joined || !peer.Connected)
                return false;
            try { _hostSession.SendControl(pid, data); return true; }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[Rules] 房主控制消息发送失败 " + ex.Message); return false; }
        }

        private static bool TrySendGuestRule(byte[] data, bool warn = true)
        {
            if (_clientSession?.State != SessionState.InGame || _clientAdapter?.IsConnected != true) return false;
            try { _clientSession.SendControl(data); return true; }
            catch (Exception ex)
            {
                if (warn) InariOnlinePlugin.Log.LogWarning("[Rules] 客人控制消息发送失败 " + ex.Message);
                return false;
            }
        }

        private static bool HasReachedSequence(RulePose pose, ushort seq) => pose.Avatar.Seq == seq || Sequence.IsNewer(pose.Avatar.Seq, seq);

        private static bool TryGetRulePose(byte player, float now, out RulePose pose)
        {
            pose = default;
            if (!_recentRulePoses.TryGetValue(player, out var recent) || recent.Count == 0) return false;
            pose = recent[recent.Count - 1];
            return now - pose.At <= PoseMaxAge;
        }

        private static bool HasNearbyRulePose(byte player, ushort seq, CheckpointLocation target, float radius, float now)
        {
            if (!_recentRulePoses.TryGetValue(player, out var recent)) return false;
            foreach (var pose in recent)
                if (HasReachedSequence(pose, seq) && now - pose.At <= PoseMaxAge && pose.IsNear(target, radius)) return true;
            return false;
        }

        private static void PollGuestGameplayRules(float now, bool hasTempSave)
        {
            if (_clientSession?.State != SessionState.InGame) return;
            var gm = Singleton<GameManager>.Instance;
            // Loading, cutscenes and pause keep an existing player present. Only leaving the owned save removes them.
            bool present = hasTempSave && (_guestPresenceInGame == true || RespawnCheckpointObjects.TryGetActiveScene(gm, out _));
            bool showAvatar = present && IsLocalInGameMode();
            bool presenceChanged = present != _guestPresenceInGame || showAvatar != _guestAvatarPresence;
            if (presenceChanged || now >= _nextPresenceSend)
            {
                if (_guestPresenceInGame == true && !present)
                {
                    CutsceneSync.ResetSession();
                    RespawnRuleRuntime.ResetLocalProgress();
                    _localCheckpointReports.Clear();
                    _lastGuestLife = null;
                    ClearCatchUpUi();
                }
                var presence = new PlayerPresenceMsg { RoundId = _clientSession.RoundId, InSave = present, InGame = showAvatar };
                if (TrySendGuestRule(presence.Encode(), warn: false))
                {
                    if (!showAvatar) _clientSession.SetCombatScene(0);
                    if (present != _guestPresenceInGame) _lastGuestLife = null;
                    _guestPresenceInGame = present;
                    _guestAvatarPresence = showAvatar;
                    _nextPresenceSend = now + PresenceResendInterval;
                    if (presenceChanged)
                        InariOnlinePlugin.Log.LogInfo($"[CatchUp] guest presence report: save={present} inGame={showAvatar} round={_clientSession.RoundId}");
                }
                else _nextPresenceSend = now + 0.25f;
            }

            if (!hasTempSave)
            {
                CancelPendingCatchUp(_pendingGuestTp, false);
                _pendingGuestTp.Active = false;
            }
            if (_guestArrival != null && TrySendGuestRule(_guestArrival.Encode())) _guestArrival = null;
            if (_guestPresenceInGame != true || !present) return;

            var life = RespawnRuleRuntime.ObserveLife(gm?.PlayerStateMachine);
            uint deathId = RespawnRuleRuntime.DeathId;
            if (life != TeamPlayerObservation.Unknown && (!RespawnRuleRuntime.WaitingRespawn || deathId != 0) &&
                (_lastGuestLife == null || _lastGuestLife.State != life || _lastGuestLife.DeathId != deathId))
            {
                var msg = new DeathStateMsg { RoundId = _clientSession.RoundId, DeathId = deathId, State = life };
                if (TrySendGuestRule(msg.Encode(), warn: false)) _lastGuestLife = msg;
            }
            if (life != TeamPlayerObservation.Alive) CancelPendingCatchUp(_pendingGuestTp, false);
            TickPendingGuestTeleport(now);
            if (now < _nextAvatarSendAt) return;
            _nextAvatarSendAt = now + 1f / 30f;
            var avatar = SendGuestRulePose();
            if (_localCheckpointReports.Count == 0) return;
            for (int i = 0; i < _localCheckpointReports.Count;)
            {
                var report = _localCheckpointReports[i];
                if (now >= report.Deadline) _localCheckpointReports.RemoveAt(i);
                else if (now >= report.NextSendAt && avatar != null && new RulePose(avatar, now).IsNear(report.Point, CheckpointRadius))
                {
                    report.PoseSequence = avatar.Seq;
                    if (SendCheckpointReport(report.Point, avatar.Seq))
                        report.NextSendAt = now + GuestCheckpointReportRetryInterval;
                    else report.NextSendAt = now + 0.1f;
                    i++;
                }
                else i++;
            }
        }

        private static AvatarStateMsg SendGuestRulePose()
        {
            try
            {
                var avatar = _clientGame.BuildAvatarState(unchecked(++_avatarSeq));
                _clientSession.SendCombatAvatar(avatar);
                return avatar;
            }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[Avatar] 上报姿态异常 " + ex.Message); return null; }
        }

        private static bool SendCheckpointReport(CheckpointLocation point, ushort seq) =>
            TrySendGuestRule(new RespawnActivatedMsg
            {
                RoundId = _clientSession.RoundId, PlayerId = _clientSession.LocalPlayerId, PoseSequence = seq,
                CheckpointId = point.Id, SceneName = point.Scene, X = point.X, Y = point.Y
            }.Encode());

        private static void EnsureCatchUpEngine()
        {
            if (_catchUpEngine == null && _hostSession != null) RebuildCatchUpEngine(_hostSession.Rules);
        }

        private static void RebuildCatchUpEngine(SessionRules rules)
        {
            _lastCatchUpStateSent.Clear();
            var players = new List<PlayerId> { PlayerId.Host };
            _hostSession.GetJoinedPlayerIds(_joinedScratch);
            foreach (byte pid in _joinedScratch) players.Add(new PlayerId(pid));
            var engine = new RespawnRuleEngine(rules.DeathMode, rules.ToPenalty(), players, rules.ToCatchUp());
            engine.CopyProgressFrom(_catchUpEngine, copyReservations: true);
            _catchUpEngine = engine;
        }

        private static bool CanStartCatchUp(byte pid, float now)
        {
            if (pid == 0)
            {
                var gm = Singleton<GameManager>.Instance;
                return !_pendingHostTp.Active && gm?.PlayMode == PlayMode.GameMode && gm.PlayerStateMachine != null &&
                    RespawnRuleRuntime.ObserveLife(gm.PlayerStateMachine) == TeamPlayerObservation.Alive &&
                    RespawnCheckpointObjects.TryGetActiveScene(gm, out _);
            }
            return _team.IsPresent(pid) && _team.GetObservation(pid, now) == TeamPlayerObservation.Alive &&
                TryGetRulePose(pid, now, out var pose) && pose.Avatar.Hp != 0 && pose.Avatar.SceneHash != 0;
        }

        private static void HostStartCatchUp(byte pid, bool forced, float now)
        {
            if (_catchUpEngine == null || !CanStartCatchUp(pid, now)) return;
            var target = _catchUpEngine.ActiveCheckpoint.Location;
            if (!IsValidTeleportTarget(target.Scene, target.X, target.Y)) return;
            var player = new PlayerId(pid);
            var reservation = _catchUpEngine.ReserveCatchUpTeleport(player, now, forced);
            if (!reservation.Success)
            {
                if (pid == 0) SetGatherNotice(Localized("notice.catch_up_unavailable"), 5f);
                return;
            }

            if (pid == 0)
            {
                ScheduleHostTeleport(target.Scene, target.X, target.Y, isInvite: false, inviteId: 0,
                    goToBoss: false, isCatchUp: true, forced: forced, catchUpReservationId: reservation.ReservationId);
                return;
            }
            var command = new CatchUpTeleportMsg
            {
                RoundId = _hostSession.RoundId, ReservationId = reservation.ReservationId, CheckpointId = target.Id,
                SceneName = target.Scene, X = target.X, Y = target.Y, Forced = forced ? (byte)1 : (byte)0
            };
            _guestCatchUps.Add(pid, new GuestCatchUp { Id = reservation.ReservationId, Target = target, Deadline = now + GuestCatchUpTimeout });
            if (!TrySendHostRule(pid, command.Encode())) FinishGuestCatchUp(pid, false, now);
        }

        private static void HostHandleCatchUpRequest(byte pid)
        {
            if (_hostSession?.State == SessionState.InGame) HostStartCatchUp(pid, false, Time.unscaledTime);
        }

        public static void RequestCatchUpFromUi()
        {
            if (Role == LobbyRole.Host) HostHandleCatchUpRequest(0);
            else if (TrySendGuestRule(SimpleExtraMessages.CatchUpRequest(_clientSession?.RoundId ?? 0)))
                SetGatherNotice(Localized("notice.catch_up_requesting"), 3f);
        }

        private static void GuestReceiveCatchUp(CatchUpTeleportMsg msg)
        {
            if (msg.ReservationId <= _lastCatchUpCommand) return;
            if (!IsValidTeleportTarget(msg.SceneName, msg.X, msg.Y) ||
                !CheckpointLocation.TryCreate(msg.SceneName, msg.X, msg.Y, out var target) || target.Id != msg.CheckpointId) return;
            _lastCatchUpCommand = msg.ReservationId;
            if (_pendingGuestTp.Active || _clientGame?.HasActiveTempSave != true || _guestPresenceInGame != true ||
                CoopRuntime.Rules?.CatchUpEnabled != true)
            {
                SendGuestCatchUpArrival(msg.ReservationId, false);
                return;
            }
            ScheduleGuestTeleport(target.Scene, target.X, target.Y, goToBoss: false, isCatchUp: true,
                forced: msg.Forced != 0, catchUpReservationId: msg.ReservationId);
        }

        private static void SendGuestCatchUpArrival(ulong id, bool landed)
        {
            if (_clientSession?.State != SessionState.InGame) return;
            if (landed) SendGuestRulePose();
            var msg = new CatchUpArrivalMsg
            {
                RoundId = _clientSession.RoundId, ReservationId = id, Landed = landed, AvatarSequence = landed ? _avatarSeq : (ushort)0
            };
            _guestArrival = TrySendGuestRule(msg.Encode()) ? null : msg;
        }

        private static void HostReceiveCatchUpArrival(byte pid, CatchUpArrivalMsg result)
        {
            if (!_guestCatchUps.TryGetValue(pid, out var pending) || pending.Id != result.ReservationId) return;
            if (pending.ArrivalSequence.HasValue) return;
            float now = Time.unscaledTime;
            if (now >= pending.Deadline || !result.Landed) FinishGuestCatchUp(pid, false, now);
            else pending.ArrivalSequence = result.AvatarSequence;
        }

        private static void FinishGuestCatchUp(byte pid, bool landed, float now)
        {
            if (!_guestCatchUps.TryGetValue(pid, out var transfer)) return;
            _guestCatchUps.Remove(pid);
            _catchUpEngine?.CommitCatchUpTeleport(new PlayerId(pid), transfer.Id, landed, now);
            _lastCatchUpStateSent.Remove(pid);
        }

        private static void CompletePendingCatchUp(PendingLocalTeleport p, bool isHost, bool landed)
        {
            ulong id = p.CatchUpReservationId;
            if (id == 0) return;
            p.CatchUpReservationId = 0;
            if (isHost) _catchUpEngine?.CommitCatchUpTeleport(PlayerId.Host, id, landed, Time.unscaledTime);
            else SendGuestCatchUpArrival(id, landed);
        }

        private static void CancelPendingCatchUp(PendingLocalTeleport p, bool isHost)
        {
            if (!p.Active || !p.IsCatchUp) return;
            p.Active = false;
            CompletePendingCatchUp(p, isHost, false);
        }

        private static bool ConfirmLocalLanding(PendingLocalTeleport p)
        {
            var gm = Singleton<GameManager>.Instance;
            var machine = gm?.PlayerStateMachine;
            if (machine?.Collision2D == null || !IsLocalPlayerOnGround() ||
                !RespawnCheckpointObjects.TryGetActiveScene(gm, out var root) || root.SceneName != p.Scene) return false;
            var position = machine.transform.position;
            float dx = position.x - p.X, dy = position.y - p.Y;
            return dx * dx + dy * dy <= LandingRadius * LandingRadius;
        }

        private static void HostPollCatchUp(float now)
        {
            if (_hostSession?.State != SessionState.InGame) return;
            EnsureCatchUpEngine();
            if (_guestCatchUps.Count > 0)
                foreach (byte pid in new List<byte>(_guestCatchUps.Keys))
                {
                    var pending = _guestCatchUps[pid];
                    if (now >= pending.Deadline) FinishGuestCatchUp(pid, false, now);
                    else if (pending.ArrivalSequence.HasValue &&
                        HasNearbyRulePose(pid, pending.ArrivalSequence.Value, pending.Target, LandingRadius, now))
                        FinishGuestCatchUp(pid, true, now);
                }
            if (now < _nextCatchUpPoll) return;
            _nextCatchUpPoll = now + 0.25f;
            _catchUpEngine.RefreshForceCountdowns(now);
            foreach (var player in _catchUpEngine.Update(now, deferForcedTeleports: true).ForcedTeleports)
                HostStartCatchUp(player.Value, true, now);
            ApplyCatchUpUiState(BuildCatchUpState(PlayerId.Host, now));
            _hostSession.GetJoinedPlayerIds(_joinedScratch);
            foreach (byte pid in _joinedScratch)
            {
                var state = BuildCatchUpState(new PlayerId(pid), now);
                bool changed = !_lastCatchUpStateSent.TryGetValue(pid, out var last) || !SameCatchUpState(last, state);
                bool periodic = !_lastCatchUpStateSentAt.TryGetValue(pid, out var sentAt) ||
                    now - sentAt >= CatchUpStatePolicy.ResendIntervalSeconds;
                if (!changed && !periodic) continue;
                if (TrySendHostRule(pid, state.Encode()))
                {
                    _lastCatchUpStateSent[pid] = state;
                    _lastCatchUpStateSentAt[pid] = now;
                    if (changed)
                        InariOnlinePlugin.Log.LogInfo($"[CatchUp] state -> P{pid}: self={state.SelfIndex} active={state.ActiveIndex} gap={state.Gap} remaining={state.RemainingUses} canUse={(state.Flags & 1) != 0} forceMs={state.ForceRemainingMs}");
                }
            }
        }
    }
}
