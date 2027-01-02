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
            public float PlaybackDeadline;
            public float NextSendAt;
        }

        private static readonly TeamWipeTracker _team = new TeamWipeTracker();
        private static readonly Dictionary<byte, uint> _wipeGuests = new Dictionary<byte, uint>();
        private static readonly Dictionary<byte, TeamRespawnMsg> _wipeNotices = new Dictionary<byte, TeamRespawnMsg>();
        private static readonly Dictionary<byte, RespawnActivatedMsg> _checkpointNotices = new Dictionary<byte, RespawnActivatedMsg>();
        private static readonly ChallengeWipeRetryState _challengeWipeRetry = new ChallengeWipeRetryState();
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
        private static readonly CutsceneHudStateModel _cutsceneHud = new CutsceneHudStateModel();
        private static uint _nextCutsceneSyncId;
        private const float CutsceneHudStateInterval = 0.5f;
        private const float CutsceneDeliveryGrace = 1f;
        private static DeathStateMsg _lastGuestLife;
        private static bool? _guestAvatarPresence;
        private static CatchUpArrivalMsg _guestArrival;
        private static ulong _lastCatchUpCommand;
        private static float _nextCheckpointScan;
        private static float _nextCheckpointNotice;
        private static float _nextWipeSend;
        private static float _nextPresenceSend;

        private static bool CanGateCutscenes() => !InBossChallenge && (Role == LobbyRole.Host
            ? _hostSession?.State == SessionState.InGame && _hostSession.JoinedPlayerCount > 0
            : Role == LobbyRole.Guest && !_migrationWaiting && _clientSession?.State == SessionState.InGame &&
                _clientGame?.HasActiveTempSave == true);

        private static void AttachGameplayRules()
        {
            CutsceneSync.CanGate = CanGateCutscenes;
            CutsceneSync.ReportLocalTrigger = ReportCutscene;
            CutsceneSync.LocalWaitingStarted += OnLocalCutsceneWaiting;
            CutsceneSync.LocalTriggerTimedOut += OnLocalCutsceneTriggerTimedOut;
            CutsceneSync.PlaybackConfirmed += ConfirmCutscenePlayback;
            CutsceneSync.PlaybackReleased += OnCutsceneReleased;
            RespawnRuleRuntime.IsActiveSession = () => Role == LobbyRole.Host
                ? _hostSession != null && _hostSession.State != SessionState.Closed &&
                    (!HostChallengeReserved || _hostSession.IsBossChallenge || _pendingChallengeScene != null) &&
                    (!HasLocalChallengeScene() || HostChallengeReserved)
                : _clientSession?.State == SessionState.InGame ||
                    (_clientSession?.State == SessionState.Loading && _clientSession.IsBossChallenge);
            RespawnRuleRuntime.LocalCheckpointActivated = OnLocalCheckpoint;
            SceneManager.sceneUnloaded += OnRuleSceneUnloaded;
        }

        private static void OnRuleSceneUnloaded(Scene scene)
        {
            CutsceneSync.SceneUnloaded(scene);
            _cutsceneHud.RemoveScene(scene.name);
            if (Role == LobbyRole.Host) ClearHostCutsceneGates(scene.name);
            _knownCheckpoints.SceneUnloaded(scene);
        }

        private static void DetachGameplayRules(bool resumeDeath = false)
        {
            CutsceneSync.CanGate = null;
            CutsceneSync.ReportLocalTrigger = null;
            CutsceneSync.LocalWaitingStarted -= OnLocalCutsceneWaiting;
            CutsceneSync.LocalTriggerTimedOut -= OnLocalCutsceneTriggerTimedOut;
            CutsceneSync.PlaybackConfirmed -= ConfirmCutscenePlayback;
            CutsceneSync.PlaybackReleased -= OnCutsceneReleased;
            RespawnRuleRuntime.IsActiveSession = null;
            RespawnRuleRuntime.LocalCheckpointActivated = null;
            SceneManager.sceneUnloaded -= OnRuleSceneUnloaded;
            ResetGameplayRound(resumeDeath: resumeDeath);
        }

        private static void ResetGameplayRound(bool resumeDeath = false, bool keepHostSave = false)
        {
            if (resumeDeath) RespawnRuleRuntime.RestartNow();
            if (keepHostSave) RespawnRuleRuntime.InterruptHostRound();
            else RespawnRuleRuntime.ResetForSession();
            CutsceneSync.ResetSession(resumeLocalTriggers: resumeDeath);
            _cutsceneGates.Clear();
            _cutsceneHud.Clear();
            _guestCutsceneCommands.Clear();
            _finishedGuestCutscenes.Clear();
            _nextCutsceneSyncId = 0;
            _team.Reset();
            _wipeGuests.Clear();
            _wipeNotices.Clear();
            _challengeWipeRetry.Complete();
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
            ResetGatherState();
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
                if (Role == LobbyRole.Host) ClearHostCutsceneGates();
                CutsceneSync.Tick(Time.unscaledTime);
                _cutsceneHud.Clear();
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
            }
            else _catchUpEngine?.ClearPlayerCheckpointProgress(new PlayerId(pid));
            HostRemoveGatherPlayer(pid);
            foreach (var gate in _cutsceneGates.Values)
                if (gate.Barrier.Remove(pid)) LogCutsceneProgress(gate);
        }

        private static void HostObservePresence(byte pid, bool present)
        {
            bool wasPresent = _team.IsPresent(pid);
            _team.SetPresence(pid, present);
            if (wasPresent != present)
                InariOnlinePlugin.Log.LogInfo($"[CatchUp] presence P{pid}: {(present ? "present" : "absent")}");
            if (!present) RemoveGuestRuleState(pid, disconnected: false);
        }

        private static bool HostObserveGuestPose(byte pid, AvatarStateMsg avatar)
        {
            if (_hostSession.State != SessionState.InGame || avatar.RoundId != _hostSession.RoundId || !_team.IsPresent(pid)) return false;
            if (!_recentRulePoses.TryGetValue(pid, out var recent))
                _recentRulePoses[pid] = recent = new List<RulePose>(48);
            if (recent.Count > 0)
            {
                var last = recent[recent.Count - 1].Avatar;
                if (!Sequence.IsNewer(avatar.Seq, last.Seq)) return false;
                if (last.SceneName != avatar.SceneName || avatar.SceneHash == 0) recent.Clear();
            }
            if (recent.Count == 48) recent.RemoveAt(0);
            float now = Time.unscaledTime;
            recent.Add(new RulePose(avatar, now));
            if (avatar.SceneHash != 0) _team.ObservePose(pid, now);
            return true;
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

        private static void HostPollTeamWipe(float now, bool hostInGame)
        {
            if (_hostSession == null || _hostSession.State == SessionState.Closed ||
                CoopRuntime.Rules?.DeathMode != DeathMode.SpectateUntilNextRespawnPoint) return;

            var gm = Singleton<GameManager>.Instance;
            bool hostWaiting = hostInGame && RespawnRuleRuntime.Spectating && RespawnRuleRuntime.WaitingRespawn &&
                gm?.PlayMode != PlayMode.PauseMode && RespawnCheckpointObjects.TryGetActiveScene(gm, out _);
            if (BossChallengeRuntime.IsResultActive) return;
            if (_team.TryObserveWipe(RespawnRuleRuntime.DeathId, hostWaiting, now, _wipeGuests))
            {
                if (_hostSession.IsBossChallenge)
                {
                    _challengeWipeRetry.Begin(now, 15f);
                    if (_challengeWipeRetry.CanRetry(now))
                    {
                        if (RetryWipedChallenge(gm))
                        {
                            _team.CommitWipe(RespawnRuleRuntime.DeathId, _wipeGuests);
                            _challengeWipeRetry.Complete();
                            return;
                        }
                        _challengeWipeRetry.Rejected(now, 0.5f);
                    }
                    if (!_challengeWipeRetry.ShouldRecover(now))
                    {
                        return;
                    }
                    if (!_team.CommitWipe(RespawnRuleRuntime.DeathId, _wipeGuests)) return;
                    uint recoveryGeneration = _hostSession.NextTeamRespawnGeneration();
                    foreach (var guest in _wipeGuests)
                        _wipeNotices[guest.Key] = new TeamRespawnMsg
                        {
                            RoundId = _hostSession.RoundId, Generation = recoveryGeneration, DeathId = guest.Value
                        };
                    _nextWipeSend = now;
                    _challengeWipeRetry.Complete();
                    RespawnRuleRuntime.OnTeamWipeRespawn();
                }
                else
                {
                    if (!_team.CommitWipe(RespawnRuleRuntime.DeathId, _wipeGuests)) return;
                    if (HostChallengeReserved) return;
                    uint generation = _hostSession.NextTeamRespawnGeneration();
                    foreach (var guest in _wipeGuests)
                        _wipeNotices[guest.Key] = new TeamRespawnMsg { RoundId = _hostSession.RoundId, Generation = generation, DeathId = guest.Value };
                    _nextWipeSend = now;
                    InariOnlinePlugin.Log.LogInfo($"[Rules] 全队已进入复活等待，执行第 {generation} 次全灭复活");
                    RespawnRuleRuntime.OnTeamWipeRespawn();
                }
            }
            if (_wipeNotices.Count == 0 || now < _nextWipeSend) return;
            _nextWipeSend = now + 0.5f;
            foreach (byte pid in new List<byte>(_wipeNotices.Keys))
                if (_wipeNotices.TryGetValue(pid, out var notice)) TrySendHostRule(pid, notice.Encode());
        }

        private static void OnLocalCheckpoint(byte _)
        {
            if (InBossChallenge) return;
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
            if (InBossChallenge || !_team.IsPresent(pid) || (_checkpointPoseUsed.TryGetValue(pid, out var used) && !Sequence.IsNewer(report.PoseSequence, used)) ||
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
            if (InBossChallenge || _clientGame?.HasActiveTempSave != true || _guestPresenceInGame != true || !IsValidTeleportTarget(msg.SceneName, msg.X, msg.Y) ||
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

        internal static CutsceneHudSnapshot CutsceneHud
        {
            get
            {
                if (!RoomCoopCutscene || !CanGateCutscenes()) return default;
                string scene = CutsceneSync.ActiveSceneName;
                return scene == null ? default : _cutsceneHud.Snapshot(Time.unscaledTime, scene);
            }
        }

        private static void OnLocalCutsceneWaiting(string key)
        {
            if (Role != LobbyRole.Guest || _guestCutsceneCommands.ContainsKey(key)) return;
            float now = Time.unscaledTime;
            _cutsceneHud.Expire(now);
            if (_cutsceneHud.TryGetDeadline(key, now, out float deadline, out bool ready))
                CutsceneSync.UpdateTriggerDeadline(key, deadline + CutsceneDeliveryGrace, ready);
            else
                _cutsceneHud.Upsert(key, 0, 0, 0, now + CutscenePlaybackQueue<object>.TriggerTimeout, CutsceneHudPhase.Waiting);
        }

        private static void OnLocalCutsceneTriggerTimedOut(string key)
        {
            if (Role == LobbyRole.Guest)
            {
                _cutsceneHud.ShowNotice(key, CutsceneHudNotice.TimedOut, Time.unscaledTime);
                InariOnlinePlugin.Log.LogInfo("[Cutscene] 本地等待共同剧情超时，已放行 " + key);
            }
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

        private static uint NextCutsceneSyncId()
        {
            if (++_nextCutsceneSyncId == 0) ++_nextCutsceneSyncId;
            return _nextCutsceneSyncId;
        }

        private static void HostReceiveCutscene(byte pid, CutsceneTriggerMsg msg)
        {
            if (!RoomCoopCutscene || _hostSession?.State != SessionState.InGame) return;
            string key = msg.Key;
            float now = Time.unscaledTime;
            if (_cutsceneGates.TryGetValue(key, out var gate))
            {
                if (msg.PlaybackConfirmed)
                {
                    if (msg.SyncId == gate.SyncId && gate.Barrier.HasConfirmed(0) && gate.Barrier.Confirm(pid))
                        InariOnlinePlugin.Log.LogInfo($"[Cutscene] P{pid} 已确认共同剧情播放 #{gate.SyncId}");
                    return;
                }
                if (!gate.Barrier.Expects(pid))
                {
                    SendCutscene(pid, key, CutsceneSyncMsg.Release, gate.SyncId);
                    return;
                }
                if (gate.PlaybackDeadline == 0f && now < gate.Barrier.Deadline)
                {
                    if (gate.Barrier.Trigger(pid)) LogCutsceneProgress(gate);
                    if (pid == 0) CutsceneSync.UpdateTriggerDeadline(key, gate.Barrier.Deadline);
                }
                return;
            }
            if (msg.PlaybackConfirmed) return;
            if (pid != 0 && CutsceneSync.HasConfirmed(key) && !CutsceneSync.WasReleased(key))
            {
                SendCutscene(pid, key, CutsceneSyncMsg.Play, NextCutsceneSyncId());
                return;
            }

            _hostSession.GetJoinedPlayerIds(_joinedScratch);
            if (CutsceneSync.WasReleased(key) || _joinedScratch.Count == 0 ||
                _cutsceneGates.Count >= CutscenePlaybackQueue<object>.MaxPending)
            {
                if (pid == 0) CutsceneSync.Release(key);
                else SendCutscene(pid, key, CutsceneSyncMsg.Release, NextCutsceneSyncId());
                return;
            }

            var barrier = new CutsceneBarrier(_joinedScratch, now + CutscenePlaybackQueue<object>.TriggerTimeout);
            barrier.Trigger(pid);
            gate = new HostCutsceneGate { Barrier = barrier, SyncId = NextCutsceneSyncId() };
            _cutsceneGates.Add(key, gate);
            if (pid == 0) CutsceneSync.UpdateTriggerDeadline(key, barrier.Deadline);
            InariOnlinePlugin.Log.LogInfo($"[Cutscene] 开始等待共同剧情 #{gate.SyncId} {key}");
            LogCutsceneProgress(gate);
        }

        private static void LogCutsceneProgress(HostCutsceneGate gate) =>
            InariOnlinePlugin.Log.LogInfo($"[Cutscene] 剧情 #{gate.SyncId} 已触发 {gate.Barrier.TriggeredCount}/{gate.Barrier.ExpectedCount}");

        private static void ConfirmCutscenePlayback(string key)
        {
            float now = Time.unscaledTime;
            if (Role == LobbyRole.Host && _cutsceneGates.TryGetValue(key, out var gate) &&
                gate.PlaybackDeadline > 0f && gate.Barrier.Confirm(0))
            {
                InariOnlinePlugin.Log.LogInfo($"[Cutscene] 房主已确认共同剧情播放 #{gate.SyncId}");
                gate.PlaybackDeadline = now + CutscenePlaybackQueue<object>.PlaybackTimeout;
                gate.NextSendAt = now + 1f;
                _cutsceneHud.Remove(key, gate.SyncId);
                _cutsceneHud.ShowNotice(key, CutsceneHudNotice.Playing, now);
                SendCutsceneToGate(gate, CreateCutsceneCommand(key, CutsceneSyncMsg.Play, gate.SyncId), pendingOnly: true);
            }
            else if (Role == LobbyRole.Guest && _guestCutsceneCommands.TryGetValue(key, out uint syncId))
            {
                FinishGuestCutscene(key, syncId);
                _cutsceneHud.ShowNotice(key, CutsceneHudNotice.Playing, now);
                SendCutsceneConfirmation(key, syncId);
            }
        }

        private static void SendCutsceneConfirmation(string key, uint syncId) =>
            TrySendGuestRule(new CutsceneTriggerMsg
            {
                Key = key, RoundId = _clientSession?.RoundId ?? 0, PlaybackConfirmed = true, SyncId = syncId
            }.Encode());

        private static void FinishGuestCutscene(string key, uint syncId)
        {
            _guestCutsceneCommands.Remove(key);
            _finishedGuestCutscenes[key] = syncId;
            _cutsceneHud.Remove(key, syncId);
        }

        private static void OnCutsceneReleased(string key)
        {
            _cutsceneHud.Remove(key);
            if (_guestCutsceneCommands.TryGetValue(key, out uint syncId)) FinishGuestCutscene(key, syncId);
        }

        private static void GuestReceiveCutscene(CutsceneSyncMsg msg)
        {
            if (!RoomCoopCutscene || _migrationWaiting || _clientGame?.HasActiveTempSave != true) return;
            string key = msg.Key;
            float now = Time.unscaledTime;
            if (_finishedGuestCutscenes.TryGetValue(key, out uint finished) && !Sequence.IsNewer(msg.SyncId, finished))
            {
                if (msg.Action == CutsceneSyncMsg.Play && msg.SyncId == finished && CutsceneSync.HasConfirmed(key))
                    SendCutsceneConfirmation(key, msg.SyncId);
                return;
            }

            switch (msg.Action)
            {
                case CutsceneSyncMsg.Waiting:
                case CutsceneSyncMsg.Ready:
                    bool ready = msg.Action == CutsceneSyncMsg.Ready;
                    float remaining = msg.RemainingMs / 1000f;
                    // Allow the host's terminal command to arrive before falling back to local playback.
                    float deliverySeconds = Mathf.Clamp(_clientSession.RttMs / 2000f, 0f, 0.5f);
                    float deadline = now + Mathf.Max(0f, remaining - deliverySeconds);
                    _cutsceneHud.Upsert(key, msg.SyncId, msg.TriggeredCount, msg.ExpectedCount, deadline,
                        ready ? CutsceneHudPhase.Ready : CutsceneHudPhase.Waiting);
                    CutsceneSync.UpdateTriggerDeadline(key, deadline + CutsceneDeliveryGrace, ready);
                    break;
                case CutsceneSyncMsg.Play:
                    _cutsceneHud.Remove(key, msg.SyncId);
                    if (CutsceneSync.HasConfirmed(key))
                    {
                        FinishGuestCutscene(key, msg.SyncId);
                        SendCutsceneConfirmation(key, msg.SyncId);
                    }
                    else if (CutsceneSync.QueuePlayback(key)) _guestCutsceneCommands[key] = msg.SyncId;
                    break;
                case CutsceneSyncMsg.Release:
                case CutsceneSyncMsg.TriggerTimedOut:
                    bool timedOut = msg.Action == CutsceneSyncMsg.TriggerTimedOut;
                    FinishGuestCutscene(key, msg.SyncId);
                    CutsceneSync.Release(key);
                    if (timedOut)
                    {
                        _cutsceneHud.ShowNotice(key, CutsceneHudNotice.TimedOut, now);
                        InariOnlinePlugin.Log.LogInfo($"[Cutscene] 收到剧情 #{msg.SyncId} 等待超时放行");
                    }
                    break;
            }
        }

        private static void HostPollCutsceneGates(float now)
        {
            if (_cutsceneGates.Count == 0) return;
            if (!RoomCoopCutscene || !CanGateCutscenes())
            {
                ClearHostCutsceneGates();
                return;
            }

            foreach (string key in new List<string>(_cutsceneGates.Keys))
            {
                var gate = _cutsceneGates[key];
                var barrier = gate.Barrier;
                if (gate.PlaybackDeadline > 0f)
                {
                    if (barrier.IsComplete) _cutsceneGates.Remove(key);
                    else if (now >= gate.PlaybackDeadline)
                    {
                        EndHostCutscene(key, gate, CutsceneSyncMsg.Release);
                        InariOnlinePlugin.Log.LogInfo($"[Cutscene] 剧情 #{gate.SyncId} 播放等待结束，已放行");
                    }
                    else if (barrier.HasConfirmed(0))
                    {
                        if (now >= gate.NextSendAt)
                        {
                            gate.NextSendAt = now + 1f;
                            SendCutsceneToGate(gate, CreateCutsceneCommand(key, CutsceneSyncMsg.Play, gate.SyncId), pendingOnly: true);
                        }
                    }
                    else UpdateHostCutsceneProgress(key, gate, now);
                    continue;
                }

                if (barrier.TriggeredCount == 0)
                {
                    EndHostCutscene(key, gate, CutsceneSyncMsg.Release);
                    continue;
                }
                if (now >= barrier.Deadline)
                {
                    EndHostCutscene(key, gate, CutsceneSyncMsg.TriggerTimedOut);
                    continue;
                }
                if (barrier.IsReady(now) && CutsceneSync.QueuePlayback(key))
                {
                    gate.PlaybackDeadline = now + CutscenePlaybackQueue<object>.PlaybackTimeout;
                    gate.NextSendAt = now;
                    InariOnlinePlugin.Log.LogInfo($"[Cutscene] 剧情 #{gate.SyncId} 全员已触发，准备共同播放");
                }
                UpdateHostCutsceneProgress(key, gate, now);
            }
        }

        private static void UpdateHostCutsceneProgress(string key, HostCutsceneGate gate, float now)
        {
            bool ready = gate.PlaybackDeadline > 0f;
            float deadline = ready ? gate.PlaybackDeadline : gate.Barrier.Deadline;
            _cutsceneHud.Upsert(key, gate.SyncId, gate.Barrier.TriggeredCount, gate.Barrier.ExpectedCount, deadline,
                ready ? CutsceneHudPhase.Ready : CutsceneHudPhase.Waiting);
            if (now < gate.NextSendAt) return;
            gate.NextSendAt = now + CutsceneHudStateInterval;
            float remaining = ready ? deadline - now : gate.Barrier.Remaining(now);
            int maxMs = (int)(1000 * (ready ? CutscenePlaybackQueue<object>.PlaybackTimeout : CutscenePlaybackQueue<object>.TriggerTimeout));
            SendCutsceneToGate(gate, new CutsceneSyncMsg
            {
                RoundId = _hostSession.RoundId, Key = key, SyncId = gate.SyncId,
                Action = ready ? CutsceneSyncMsg.Ready : CutsceneSyncMsg.Waiting,
                TriggeredCount = (byte)gate.Barrier.TriggeredCount, ExpectedCount = (byte)gate.Barrier.ExpectedCount,
                RemainingMs = (ushort)Mathf.Clamp(Mathf.CeilToInt(remaining * 1000f), 1, maxMs)
            }.Encode());
        }

        private static void EndHostCutscene(string key, HostCutsceneGate gate, byte action)
        {
            _cutsceneGates.Remove(key);
            _cutsceneHud.Remove(key, gate.SyncId);
            bool timedOut = action == CutsceneSyncMsg.TriggerTimedOut;
            CutsceneSync.Release(key);
            if (_hostSession?.State == SessionState.InGame)
                SendCutsceneToGate(gate, CreateCutsceneCommand(key, action, gate.SyncId), pendingOnly: true);
            if (timedOut)
            {
                _cutsceneHud.ShowNotice(key, CutsceneHudNotice.TimedOut, Time.unscaledTime);
                InariOnlinePlugin.Log.LogInfo($"[Cutscene] 剧情 #{gate.SyncId} 等待触发超时，已放行");
            }
        }

        private static void ClearHostCutsceneGates(string scene = null)
        {
            foreach (string key in new List<string>(_cutsceneGates.Keys))
            {
                var gate = _cutsceneGates[key];
                if (scene == null || (ProtocolValidation.IsCutsceneInScene(key, scene) && !gate.Barrier.HasConfirmed(0)))
                    EndHostCutscene(key, gate, CutsceneSyncMsg.Release);
            }
        }

        private static byte[] CreateCutsceneCommand(string key, byte action, uint syncId) =>
            new CutsceneSyncMsg { RoundId = _hostSession.RoundId, Action = action, Key = key, SyncId = syncId }.Encode();

        private static void SendCutscene(byte pid, string key, byte action, uint syncId) =>
            TrySendHostRule(pid, CreateCutsceneCommand(key, action, syncId));

        private static void SendCutsceneToGate(HostCutsceneGate gate, byte[] bytes, bool pendingOnly = false)
        {
            foreach (byte peer in gate.Barrier.Players)
                if (peer != 0 && (!pendingOnly || !gate.Barrier.HasConfirmed(peer))) TrySendHostRule(peer, bytes);
        }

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
            _cutsceneHud.Expire(now);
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
                    _cutsceneHud.Clear();
                    _guestCutsceneCommands.Clear();
                    RespawnRuleRuntime.ResetLocalProgress();
                    _localCheckpointReports.Clear();
                    _lastGuestLife = null;
                    ClearCatchUpUi();
                    ClearGatherPrompt();
                    _guestStartedGather = 0;
                    _guestStartedGatherDeadline = 0f;
                    CanGoToBoss = SelfInBossFight = BossFightActive = false;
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
                TickPendingGuestTeleport(now);
            }
            if (_guestArrival != null && TrySendGuestRule(_guestArrival.Encode())) _guestArrival = null;
            if (_guestGatherArrival != null && TrySendGuestRule(_guestGatherArrival.Encode(), warn: false)) _guestGatherArrival = null;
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
            return !_gatherTransfers.IsPending(pid) && _team.IsPresent(pid) && _team.GetObservation(pid, now) == TeamPlayerObservation.Alive &&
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
                ScheduleLocalTeleport(_pendingHostTp, target.Scene, target.X, target.Y,
                    catchUpReservationId: reservation.ReservationId, forced: forced);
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
            if (!InBossChallenge && _hostSession?.State == SessionState.InGame) HostStartCatchUp(pid, false, Time.unscaledTime);
        }

        public static void RequestCatchUpFromUi()
        {
            if (InBossChallenge) return;
            if (Role == LobbyRole.Host) HostHandleCatchUpRequest(0);
            else if (TrySendGuestRule(SimpleExtraMessages.CatchUpRequest(_clientSession?.RoundId ?? 0)))
                SetGatherNotice(Localized("notice.catch_up_requesting"), 3f);
        }

        private static void GuestReceiveCatchUp(CatchUpTeleportMsg msg)
        {
            if (InBossChallenge) return;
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
            ScheduleLocalTeleport(_pendingGuestTp, target.Scene, target.X, target.Y,
                catchUpReservationId: msg.ReservationId, forced: msg.Forced != 0);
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
