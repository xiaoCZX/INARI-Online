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
        private static bool _holdChallengeBoss;
        private static float _challengeEntryDeadline;
        private static float _nextChallengeStateAt;
        private static BossChallengeState _lastChallengeState;

        private static bool HostChallengeReserved => _pendingChallengeScene != null || _hostChallengeScene != null;
        private static bool ChallengeEntryClosed() => HostChallengeReserved || HasLocalChallengeScene();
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
            BossChallengeRuntime.HostRoundActive = () => _hostSession?.IsBossChallenge == true || _pendingChallengeScene != null;
            BossChallengeRuntime.HostCombatActive = () => _hostSession?.IsBossChallenge == true && _hostSession.State == SessionState.InGame;
        }

        private static void RequestHostChallenge(string scene, bool advancing)
        {
            if (!CanSelectBossChallenge()) return;
            var gm = Singleton<GameManager>.Instance;
            var scenes = gm?.SceneTranslationManager;
            if (scenes == null || scenes.IsTransitionInProgress || scenes.IsLoadingScene ||
                !BossChallengeRound.IsScene(scene) || !AvatarStateUtil.CanLoadGameplayScene(scene)) return;

            var root = scenes.CurrentSceneRoot;
            if (advancing && (!BossChallengeRound.CanAdvance(root?.SceneName, scene) ||
                !BossChallengeRuntime.TryGetStage(root, out var stage, out _) || !stage.IsRecorded)) return;
            if (_hostSession.State is not (SessionState.Lobby or SessionState.Loading or SessionState.InGame)) return;
            if (_hostSession.State != SessionState.Lobby && !_hostSession.IsBossChallenge) return;

            _pendingChallengeScene = scene;
            _previousChallengeRoot = root;
            _challengeEntryIssued = false;
            _challengeEntryDeadline = Time.unscaledTime + _hostSession.Options.LoadTimeoutSeconds;
            _nextChallengeStateAt = 0f;
            _lastChallengeState = default;
            _holdChallengeBoss = _hostSession.JoinedPlayerCount > 0;
            _hostBeginLoadPending = false;
            _hostRoundScene.Reset();
            BossChallengeRuntime.ForgetHostBoss();
            _hostSession.HostSceneReady = false;
            _hostSession.SuspendSessionToLobby("boss challenge loading", RoundEndReason.ChallengeReload);
            _status = Localized("session.boss_challenge_reloading");
            SyncHostLobbyState(_hostSession.State);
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
                    }
                    return false;
                }
            }
            return true;
        }

        private static void FailHostChallengeEntry(RoundEndReason reason)
        {
            _pendingChallengeScene = null;
            _hostChallengeScene = null;
            _previousChallengeRoot = null;
            _holdChallengeBoss = false;
            _status = Localized(LoadRecoveryKey(reason));
            BossChallengeRuntime.ReleaseHostBoss();
        }

        private static void ClearHostChallenge()
        {
            _pendingChallengeScene = _hostChallengeScene = null;
            _previousChallengeRoot = null;
            _holdChallengeBoss = false;
            _lastChallengeState = default;
            BossChallengeRuntime.ReleaseHostBoss();
            BossChallengeRuntime.ForgetHostBoss();
            BossChallengeRuntime.RequestHostScene = null;
            BossChallengeRuntime.HoldHostBoss = null;
            BossChallengeRuntime.HostRoundActive = null;
            BossChallengeRuntime.HostCombatActive = null;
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
                    gm.PlayerStateMachine?.TryReviveFromBossKill();
                }
                if (!state.SamePresentation(in _lastChallengeState))
                {
                    _hostSession.BroadcastBossChallengeState(state);
                    _lastChallengeState = state;
                }
            }
        }

        private static void RetryWipedChallenge(GameManager gm)
        {
            var root = gm?.SceneTranslationManager?.CurrentSceneRoot;
            if (root != null) RequestHostChallenge(root.SceneName, false);
        }
    }
}
