using System;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using InariOnline.Game.Coop;
using InariOnline.Steam;
using UnityEngine;

namespace InariOnline.Mod
{
    public static partial class OnlineRuntime
    {
        private static string _pendingChallengeScene;
        private static string _hostChallengeScene;
        private static SceneRoot _previousChallengeRoot;
        private static bool _challengeEntryIssued;
        private static bool _challengeFailedOpenEntry;
        private static uint _challengeRequestSourceRound;
        private static bool _holdChallengeBoss;
        private static float _challengeEntryDeadline;
        private static float _nextChallengeStateAt;
        private static BossChallengeState _lastChallengeState;

        private static bool HostChallengeReserved => _pendingChallengeScene != null || _hostChallengeScene != null;
        private static bool ChallengeEntryClosed() => !_challengeFailedOpenEntry && (HostChallengeReserved || HasLocalChallengeScene());
        private static bool InBossChallenge => HostChallengeReserved || _clientSession?.IsBossChallenge == true;
        internal static bool ShowChallengeEntryNotice => _gatherNotice?.Key is
            "session.boss_challenge_host_only" or "session.boss_challenge_update" or "session.boss_challenge_return_first";

        private static bool HasLocalChallengeScene()
        {
            var gm = Singleton<GameManager>.Instance;
            return gm != null && gm.PlayMode != PlayMode.MenuMode &&
                BossChallengeRound.IsScene(gm.SceneTranslationManager?.CurrentSceneRoot?.SceneName);
        }

        private static bool CanSelectBossChallenge()
        {
            if (Role == LobbyRole.None) return true;
            if (Role == LobbyRole.Guest) return ShowChallengeNotice("session.boss_challenge_host_only");
            if (_hostSession == null || !_hostSession.CanBeginBossChallenge())
                return ShowChallengeNotice("session.boss_challenge_update");
            return _pendingChallengeScene == null && _outgoingHandoff == null && _hostAwaitingOldLeave == null;
        }

        private static bool ShowChallengeNotice(string key)
        {
            _status = Localized(key);
            SetGatherNotice(_status);
            return false;
        }

        private static void AttachHostChallenge()
        {
            BossChallengeRuntime.CanSelect = CanSelectBossChallenge;
            BossChallengeRuntime.RequestHostScene = RequestHostChallenge;
            BossChallengeRuntime.HoldHostBoss = () => _holdChallengeBoss;
            BossChallengeRuntime.HostRoundActive = () => _hostSession?.IsBossChallenge == true || _pendingChallengeScene != null || _hostChallengeScene != null;
            BossChallengeRuntime.HostCombatActive = () => _hostSession?.IsBossChallenge == true && _hostSession.State == SessionState.InGame;
            BossChallengeRuntime.HostRoundId = () => _hostSession?.IsBossChallenge == true ? _hostSession.RoundId : 0;
        }

        private static bool RequestHostChallenge(string scene, bool advancing)
        {
            if (!CanSelectBossChallenge()) return false;
            var gm = Singleton<GameManager>.Instance;
            var scenes = gm?.SceneTranslationManager;
            if (scenes == null || scenes.IsTransitionInProgress || scenes.IsLoadingScene ||
                !BossChallengeRound.IsScene(scene) || !AvatarStateUtil.CanLoadGameplayScene(scene)) return false;

            var root = scenes.CurrentSceneRoot;
            if (advancing && (!BossChallengeRound.CanAdvance(root?.SceneName, scene) ||
                !BossChallengeRuntime.TryGetStage(root, out var stage, out _) || !stage.IsRecorded)) return false;
            if (_hostSession.State is not (SessionState.Lobby or SessionState.Loading or SessionState.InGame)) return false;
            if (_hostSession.State != SessionState.Lobby && !_hostSession.IsBossChallenge) return false;

            uint sourceRound = _hostSession.RoundId;
            if (_hostSession.State != SessionState.Lobby &&
                !_hostSession.SuspendSessionToLobby("boss challenge loading", RoundEndReason.ChallengeReload)) return false;

            _pendingChallengeScene = scene;
            _previousChallengeRoot = root;
            _challengeRequestSourceRound = sourceRound;
            _challengeFailedOpenEntry = false;
            BossChallengeRuntime.SetChallengeRequestContext(root, sourceRound);
            _challengeEntryIssued = false;
            _challengeEntryDeadline = Time.unscaledTime + _hostSession.Options.LoadTimeoutSeconds;
            _nextChallengeStateAt = 0f;
            _lastChallengeState = default;
            _holdChallengeBoss = _hostSession.JoinedPlayerCount > 0;
            _hostBeginLoadPending = false;
            _hostRoundScene.Reset();
            BossChallengeRuntime.ForgetHostBoss();
            _hostSession.HostSceneReady = false;
            BossChallengeRuntime.StopEntryMusic();
            _status = Localized("session.boss_challenge_reloading");
            SyncHostLobbyState(_hostSession.State);
            return true;
        }

        // A same-name retry must have a different Unity scene instance before its BeginLoad goes out.
        private static bool PollHostChallengeEntry()
        {
            if (_pendingChallengeScene == null) return false;
            if (Time.unscaledTime >= _challengeEntryDeadline)
            {
                FailHostChallengeEntry(RoundEndReason.LoadTimedOut);
                return false;
            }
            var gm = Singleton<GameManager>.Instance;
            var scenes = gm?.SceneTranslationManager;
            if (!_challengeEntryIssued && (!ReferenceEquals(scenes?.CurrentSceneRoot, _previousChallengeRoot) ||
                !BossChallengeRuntime.IsChallengeRequestContext(_previousChallengeRoot, _challengeRequestSourceRound)))
            {
                FailHostChallengeEntry(RoundEndReason.LoadFailed);
                return false;
            }
            if (scenes != null && !scenes.IsLoadingScene && !scenes.IsTransitionInProgress)
            {
                if (!_challengeEntryIssued && BossChallengeRuntime.NativeWritesIdle(gm))
                {
                    try
                    {
                        _challengeEntryIssued = true;
                        BossChallengeRuntime.EnterHostScene(gm, _pendingChallengeScene);
                        return true;
                    }
                    catch (Exception ex)
                    {
                        InariOnlinePlugin.Log.LogWarning("[BossChallenge] Native host entry failed: " + ex.GetType().Name);
                        FailHostChallengeEntry(RoundEndReason.LoadFailed);
                        return false;
                    }
                }
                if (_challengeEntryIssued && IsHostInGameScene(out string loaded) && loaded == _pendingChallengeScene &&
                    RespawnCheckpointObjects.TryGetActiveScene(gm, out var root) && !ReferenceEquals(root, _previousChallengeRoot))
                {
                    if (!BossChallengeRuntime.TryGetStage(root, out _, out _))
                        FailHostChallengeEntry(RoundEndReason.LoadFailed);
                    else
                    {
                        _hostChallengeScene = loaded;
                        _pendingChallengeScene = null;
                        _previousChallengeRoot = null;
                        _challengeRequestSourceRound = 0;
                        BossChallengeRuntime.ClearChallengeRequestContext();
                    }
                    return false;
                }
            }
            return true;
        }

        private static void FailHostChallengeEntry(RoundEndReason reason)
        {
            var source = BossChallengeRuntime.ChallengeRequestRoot;
            var current = Singleton<GameManager>.Instance?.SceneTranslationManager?.CurrentSceneRoot;
            bool canRetryInPlace = source != null && ReferenceEquals(source, current) && BossChallengeRound.IsScene(source.SceneName);
            _pendingChallengeScene = null;
            _hostChallengeScene = canRetryInPlace ? source.SceneName : null;
            _previousChallengeRoot = null;
            _challengeRequestSourceRound = 0;
            _challengeFailedOpenEntry = canRetryInPlace;
            _holdChallengeBoss = canRetryInPlace;
            if (canRetryInPlace && _hostSession != null) _hostSession.HostSceneReady = true;
            BossChallengeRuntime.RestoreChallengeInteraction(BossChallengeRuntime.ChallengeRequestRoot);
            BossChallengeRuntime.ClearChallengeRequestContext();
            try
            {
                var gm = Singleton<GameManager>.Instance;
                var music = Singleton<BGMManager>.Instance;
                if (gm?.DataManager?.OutGameData != null) music?.BeginLoadRestore(gm.DataManager.OutGameData);
            }
            catch (Exception ex) { InariOnlinePlugin.Log.LogWarning("[BossChallenge] Entry music restore failed: " + ex.GetType().Name); }
            _status = Localized(LoadRecoveryKey(reason));
            BossChallengeRuntime.ReleaseHostBoss();
        }

        private static void ClearHostChallenge()
        {
            _pendingChallengeScene = _hostChallengeScene = null;
            _challengeFailedOpenEntry = false;
            _previousChallengeRoot = null;
            _challengeRequestSourceRound = 0;
            _holdChallengeBoss = false;
            _lastChallengeState = default;
            BossChallengeRuntime.ClearChallengeRequestContext();
            BossChallengeRuntime.ReleaseHostBoss();
            BossChallengeRuntime.ForgetHostBoss();
            BossChallengeRuntime.RequestHostScene = null;
            BossChallengeRuntime.HoldHostBoss = null;
            BossChallengeRuntime.HostRoundActive = null;
            BossChallengeRuntime.HostCombatActive = null;
            BossChallengeRuntime.HostRoundId = null;
        }

        private static void PollHostChallenge(float now)
        {
            BossChallengeRuntime.ReleaseHostBoss();
            if (_hostSession?.IsBossChallenge != true || _hostSession.State != SessionState.InGame || now < _nextChallengeStateAt) return;
            _nextChallengeStateAt = now + 0.1f;
            var gm = Singleton<GameManager>.Instance;
            if (BossChallengeRuntime.TryCaptureState(gm, _hostSession.RoundId, out var state))
            {
                if (state.Has(BossChallengeFlags.Defeated) && RespawnRuleRuntime.WaitingRespawn)
                {
                    RespawnRuleRuntime.ClearPending();
                    BossChallengeRuntime.RespawnLocalPlayer();
                }
                if (!state.SamePresentation(in _lastChallengeState))
                {
                    _hostSession.BroadcastBossChallengeState(state);
                    _lastChallengeState = state;
                }
            }
        }

        private static bool RetryWipedChallenge(GameManager gm)
        {
            var root = gm?.SceneTranslationManager?.CurrentSceneRoot;
            return root != null && RequestHostChallenge(root.SceneName, false);
        }
    }
}
