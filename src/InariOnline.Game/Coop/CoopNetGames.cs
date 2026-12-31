using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using DHUtil;
using InariOnline.Core.Localization;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using InariOnline.Core.Saves;
using InariOnline.Game.Input;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace InariOnline.Game.Coop
{
    /// <summary>
    /// 房主侧 IHostGame 实现：
    /// - 客人加入（JoinRequest 通过）时记录玩家；会话正式开始时在房主主角旁生成客人克隆并登记为 PlayerId；
    /// - 把 HostSession 消费到的网络输入注入克隆体（RemoteInputApplier）；
    /// - 玩家快照只同步角色位置/朝向/状态（敌人/投射物等世界实体同步在 M6 接入）。
    /// </summary>
    public sealed class CoopHostGame : IHostGame, IHostSceneHash
    {
        private readonly HashSet<byte> _joined = new HashSet<byte>();
        private readonly HashSet<byte> _spawned = new HashSet<byte>();
        private readonly HashSet<byte> _present = new HashSet<byte>();
        private bool _inGame;
        private readonly Dictionary<byte, Vector3> _lastPos = new Dictionary<byte, Vector3>();
        private readonly Dictionary<byte, Vector3> _lastVel = new Dictionary<byte, Vector3>();
        private readonly Dictionary<ulong, (Vector3 Position, string Scene)> _lastKnownPos = new Dictionary<ulong, (Vector3, string)>();
        private readonly Func<byte, ulong> _steamIdForSlot;
        private readonly Dictionary<byte, float> _nextSpawnTry = new Dictionary<byte, float>();
        private float _lastCollectTime = -1f;
        public SessionRules Rules { get; private set; } = new SessionRules();
        public long InputsApplied { get; private set; }
        public int SpawnedClones => _spawned.Count;

        public CoopHostGame(Func<byte, ulong> steamIdForSlot) => _steamIdForSlot = steamIdForSlot;

        public void ForgetReconnectPosition(ulong steamId) => _lastKnownPos.Remove(steamId);

        public void OnPlayerJoined(byte playerId)
        {
            _joined.Add(playerId);
            // Presence is reported by the client after it has entered the temporary save.
            CoopLog.I($"[NetGame] 客人 P{playerId} 通过会话校验加入房间");
            UpdateAuthoritativePlayerCount();
        }

        public void OnPlayerLeft(byte playerId, DisconnectReasonCode reason)
        {
            _joined.Remove(playerId);
            _present.Remove(playerId);
            UpdateAuthoritativePlayerCount();
            ulong steamId = _steamIdForSlot(playerId);
            bool transient = steamId != 0 && (reason == DisconnectReasonCode.Timeout || reason == DisconnectReasonCode.TransportClosed);
            var clone = PlayerCloneService.Find(playerId);
            if (transient && clone != null)
            {
                string scene = SceneManager.GetActiveScene().name;
                if (clone.LastAvatar != null) _lastKnownPos[steamId] = (new Vector3(clone.LastAvatar.PosX, clone.LastAvatar.PosY, 0f), clone.LastAvatar.SceneName);
                else if (clone.Machine != null) _lastKnownPos[steamId] = (clone.Machine.transform.position, scene);
            }
            else if (!transient) ForgetReconnectPosition(steamId);
            PlayerCloneService.ForgetAvatarState(playerId);
            _nextSpawnTry.Remove(playerId);
            _lastPos.Remove(playerId);
            _lastVel.Remove(playerId);
            if (_spawned.Remove(playerId))
            {
                PlayerCloneService.Despawn(playerId);
                CoopLog.I($"[NetGame] 客人 P{playerId} 离开（{reason}），已移除克隆角色{(transient ? "（保留位置，等待自动重连）" : string.Empty)}");
            }
        }

        public void ApplyInput(byte playerId, in InputSample sample)
        {
            if (!_spawned.Contains(playerId)) return;
            var h = PlayerCloneService.Find(playerId);
            if (h == null || h.IsProxy) return; // 网络客人使用权威姿态复制（AvatarStateMsg），不再注入原生输入
            PlayerCloneService.ApplyInput(playerId, in sample);
            InputsApplied++;
        }

        public void Tick(float dt)
        {
            PlayerCloneService.TickProxies(dt);
            if (!_inGame) return;
            // 确保每个在游戏中/在房间内的客人都有显示代理；房主切场景销毁旧场景对象后自动重建（每 1 秒最多重试一次）
            var gm = Singleton<GameManager>.Instance;
            if (gm == null || gm.PlayMode != PlayMode.GameMode || gm.PlayerStateMachine == null || gm.PlayerStateMachine.gameObject == null) return;
            foreach (var p in _joined)
            {
                if (!_present.Contains(p)) continue;
                var h = PlayerCloneService.Find(p);
                if (h != null)
                {
                    if (!_spawned.Contains(p)) _spawned.Add(p);
                    continue;
                }
                if (_spawned.Contains(p)) _spawned.Remove(p);
                if (!_nextSpawnTry.TryGetValue(p, out var next) || Time.unscaledTime >= next)
                {
                    _nextSpawnTry[p] = Time.unscaledTime + 1f;
                    SpawnClone(p);
                    if (_spawned.Contains(p)) CoopLog.I($"[NetGame] 客人 P{p} 的显示代理已创建/随场景切换重建");
                }
            }
        }

        public uint GetSceneHash()
        {
            return AvatarStateUtil.GetLocalSceneHash(Singleton<GameManager>.Instance);
        }

        public void CollectPlayers(List<PlayerSnapshot> dst)
        {
            float now = Time.unscaledTime;
            float dt = _lastCollectTime < 0f ? 0.05f : Mathf.Max(0.001f, now - _lastCollectTime);
            _lastCollectTime = now;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                var host = gm != null ? gm.PlayerStateMachine : null;
                if (host != null) dst.Add(MakePlayer(0, host, dt));
                foreach (var h in PlayerCloneService.Clones)
                {
                    if (!_spawned.Contains(h.PlayerId) || h.Machine == null) continue;
                    if (h.IsProxy)
                    {
                        var av = h.LastAvatar;
                        dst.Add(new PlayerSnapshot
                        {
                            PlayerId = h.PlayerId,
                            Flags = av != null ? av.Flags : (byte)0,
                            PosX = av != null ? av.PosX : h.Machine.transform.position.x,
                            PosY = av != null ? av.PosY : h.Machine.transform.position.y,
                            VelX = av != null ? av.VelX : 0f,
                            VelY = av != null ? av.VelY : 0f,
                            Facing = av != null ? av.Facing : (byte)1,
                            State = av != null ? av.State : (byte)0,
                            ClimbMode = av != null ? av.ClimbMode : (byte)0,
                            Hp = av != null ? av.Hp : (byte)100,
                            Stamina = av != null ? av.Stamina : (byte)100
                        });
                    }
                    else dst.Add(MakePlayer(h.PlayerId, h.Machine, dt));
                }
                CoopRuntime.PlayerCount = CoopEntityBalancePolicy.AuthoritativePlayerCount(Math.Max(0, dst.Count - 1));
            }
            catch (Exception ex)
            {
                CoopLog.W("[NetGame] CollectPlayers 异常：" + ex.Message);
            }
        }

        private PlayerSnapshot MakePlayer(byte playerId, PlayerStateMachine machine, float dt)
        {
            AvatarStateUtil.CapturePose(machine, out var px, out var py, out var vx, out var vy,
                out var facing, out var state, out var climbMode);
            return new PlayerSnapshot
            {
                PlayerId = playerId,
                Flags = 1,
                PosX = px,
                PosY = py,
                VelX = vx,
                VelY = vy,
                Facing = facing,
                State = state,
                ClimbMode = climbMode,
                ActionSeq = AvatarActionUtil.CaptureAttackIndex(machine),
                Hp = 100,
                Stamina = 100
            };
        }

        public void CollectEntities(List<EntitySnapshot> dst, int maxEntities)
        {
            // M6 第一阶段：采集房主世界敌人/BOSS 状态并随快照下发（客人端先登记，傀儡接管后续接入）
            EntitySyncRuntime.CollectHostEntities(dst, maxEntities);
        }

        public byte[] BuildBaseline()
        {
            string scene = AvatarStateUtil.GetCurrentSceneName(Singleton<GameManager>.Instance);
            if (!AvatarStateUtil.CanLoadGameplayScene(scene)) throw new InvalidOperationException("host baseline scene unavailable");
            return Encoding.UTF8.GetBytes(scene);
        }

        /// <summary>
        /// 剧情同步数据（仅客人加入房间/开局时由房主发送一次）：房主当前场景 + 重生点坐标（非零可让游戏原生跳过入场自动剧情）
        /// + 房主 InGameData 中所有已播放时间线记录（*_IsPlayed=true）。
        /// </summary>
        public StorySyncMsg BuildStorySync()
        {
            var gm = Singleton<GameManager>.Instance;
            var dm = gm?.DataManager;
            var save = dm?.OutGameData ?? throw new InvalidOperationException("host save unavailable");
            string scene = AvatarStateUtil.GetCurrentSceneName(gm);
            if (!AvatarStateUtil.CanLoadGameplayScene(scene)) throw new InvalidOperationException("host story scene unavailable");
            Vector3 spawn = save.SpawnPoint;
            if (!ProtocolValidation.IsCheckpointPosition(spawn.x, spawn.y) || !ProtocolValidation.IsCheckpointPosition(spawn.z, 0f))
                throw new InvalidOperationException("invalid host save spawn position");
            if (!string.Equals(scene, save.CurrentSceneName, StringComparison.Ordinal)) spawn = Vector3.zero;

            var field = typeof(DataManager).GetField("_currentInGameSaveData", BindingFlags.Instance | BindingFlags.NonPublic);
            var dict = field?.GetValue(dm) as IDictionary ?? throw new InvalidOperationException("host in-game save unavailable");
            var keys = new List<string>();
            foreach (DictionaryEntry kv in dict)
            {
                if (!(kv.Key is string key) || !key.EndsWith("_IsPlayed", StringComparison.Ordinal) || !(kv.Value is bool played) || !played) continue;
                if (keys.Count == StorySyncMsg.MaxPlayedKeys) throw new InvalidOperationException("too many host story records");
                keys.Add(key);
            }

            ushort mask = 0;
            if (save.PlayerSkills != null)
            {
                foreach (var kv in save.PlayerSkills)
                {
                    int skill = (int)kv.Key;
                    if ((uint)skill > StorySyncMsg.MaxSkill) throw new InvalidOperationException("invalid host skill");
                    if (kv.Value) mask |= (ushort)(1 << skill);
                }
            }
            var skills = save.EquippedSkills ?? Array.Empty<PlayerSkillType>();
            if (skills.Length > StorySyncMsg.MaxEquippedSkills) throw new InvalidOperationException("too many host equipped skills");
            var equipped = new byte[skills.Length];
            for (int i = 0; i < skills.Length; i++)
            {
                int skill = (int)skills[i];
                if ((uint)skill > StorySyncMsg.MaxSkill) throw new InvalidOperationException("invalid host equipped skill");
                equipped[i] = (byte)skill;
            }
            if ((uint)save.Difficulty > StorySyncMsg.MaxDifficulty) throw new InvalidOperationException("invalid host difficulty");
            return new StorySyncMsg
            {
                Scene = scene, SpawnX = spawn.x, SpawnY = spawn.y, SpawnZ = spawn.z, PlayedKeys = keys.ToArray(),
                SkillMask = mask, EquippedSkills = equipped, Difficulty = (byte)save.Difficulty,
                UnlockedShopItems = ToArray(save.UnlockedShopItemIds), CollectedItems = ToArray(save.CollectedItemIds),
                CollectedHidden = ToArray(save.CollectedHiddenIds), SeenTutorialSteps = ToArray(save.SeenTutorialStepIds),
                UnlockedHubs = ToArray(save.UnlockedHubIDs), EnteredZones = save.EnteredZones?.ToArray() ?? Array.Empty<string>()
            };
        }

        /// <summary>客人在场状态：客人退出存档回到标题时隐藏/移除克隆角色（仍留在房间）；重新进入游戏时再生成。</summary>
        public void SetPlayerPresent(byte playerId, bool present)
        {
            if (!_joined.Contains(playerId)) return;
            if (present)
            {
                _present.Add(playerId);
                if (_inGame && !_spawned.Contains(playerId))
                {
                    SpawnClone(playerId);
                    CoopLog.I($"[NetGame] 客人 P{playerId} 回到游戏，重新生成克隆角色");
                }
            }
            else
            {
                _present.Remove(playerId);
                ForgetReconnectPosition(_steamIdForSlot(playerId));
                PlayerCloneService.ForgetAvatarState(playerId);
                if (_spawned.Remove(playerId))
                {
                    _lastPos.Remove(playerId);
                    _lastVel.Remove(playerId);
                    PlayerCloneService.Despawn(playerId);
                    CoopLog.I($"[NetGame] 客人 P{playerId} 退出存档回到标题，已移除其克隆角色（仍在房间内）");
                }
            }
            UpdateAuthoritativePlayerCount();
        }

        private void UpdateAuthoritativePlayerCount()
        {
            CoopRuntime.PlayerCount = CoopEntityBalancePolicy.AuthoritativePlayerCount(_present.Count);
            try { CoopBalanceRuntime.RefreshAllInScene(); } catch (Exception) { }
        }

        private void SpawnClone(byte p)
        {
            var offset = new Vector3(1.5f * p, 0f, 0f);
            CloneHandle h;
            string error;
            ulong steamId = _steamIdForSlot(p);
            if (_lastKnownPos.Remove(steamId, out var restored) && restored.Scene == SceneManager.GetActiveScene().name)
            {
                h = PlayerCloneService.SpawnProxyAt(p, restored.Position, out error);
                if (h != null) CoopLog.I($"[NetGame] 客人 P{p} 断线重连：按断线前位置 ({restored.Position.x:0.0},{restored.Position.y:0.0}) 恢复显示代理");
            }
            else h = PlayerCloneService.SpawnProxy(p, offset, out error);
            if (h != null) _spawned.Add(p);
            else CoopLog.W($"[NetGame] 为客人 P{p} 生成显示代理失败：{error}");
        }

        private static string[] ToArray(HashSet<string> set)
        {
            if (set == null || set.Count == 0) return new string[0];
            var arr = new string[set.Count];
            set.CopyTo(arr);
            return arr;
        }

        /// <summary>一轮游戏结束回到房间（房间不关闭）：移除本轮为客人生成的克隆角色，保留已加入玩家列表，下一轮重新生成。</summary>
        public void ResetRound()
        {
            _inGame = false;
            _present.Clear();
            CoopBalanceRuntime.RestoreAll();
            EntitySyncRuntime.Clear();
            UpdateAuthoritativePlayerCount();
            foreach (var p in new List<byte>(_spawned))
            {
                _lastPos.Remove(p);
                _lastVel.Remove(p);
                PlayerCloneService.Despawn(p);
                PlayerCloneService.ForgetAvatarState(p);
            }
            _spawned.Clear();
            _lastKnownPos.Clear();
            _nextSpawnTry.Clear();
            PlayerCloneService.ForgetAllAvatarStates();
            _lastCollectTime = -1f;
            CoopLog.I("[NetGame] 本轮结束：已清理客人克隆角色，房间与已加入玩家保留");
        }

        public void OnSessionStarted(SessionRules rules)
        {
            Rules = rules ?? new SessionRules();
            CoopRuntime.Rules = Rules;
            UpdateAuthoritativePlayerCount();
            _lastCollectTime = -1f;
            _inGame = true;
            try { CoopBalanceRuntime.RefreshAllInScene(); } catch (Exception) { }
            foreach (var p in _joined)
            {
                if (_spawned.Contains(p)) continue;
                if (!_present.Contains(p))
                {
                    CoopLog.I($"[NetGame] 客人 P{p} 当前不在游戏中（在标题页），暂不生成克隆角色");
                    continue;
                }
                SpawnClone(p);
            }
            CoopLog.I($"[NetGame] 会话开始：规则 死亡模式={Rules.DeathMode} 惩罚={Rules.DeathPenaltyEnabled} 追赶={Rules.CatchUpEnabled} 平衡={Rules.BalanceEnabled}，已生成克隆 {_spawned.Count} 个");
        }
    }

    /// <summary>
    /// 客人侧 IClientGame 实现：
    /// - 从标题页使用本轮持有的联机临时存档进入房主场景；
    /// - 采样本地玩家输入发给房主（房主用它驱动客人克隆体）；
    /// - 快照/基线目前只记录统计，客人端世界表现（傀儡/权威门）在 M5 后半接入。
    /// </summary>
    public sealed class CoopClientGame : IClientGame
    {
        private InputSampler _sampler;
        private PlayerInputController _samplerOwner;
        private InputSample _lastSample;
        private byte _localPlayerId;
        private string _hostSceneName = string.Empty;
        private float _nextSceneSyncTry;
        private float _nextTeleportAllowed;
        private bool _sceneSynced;
        private int _sceneSyncMoveCount;
        private int _teleportCount;
        private string _lastRequestedHostScene = string.Empty;
        private string _lastLoggedHostScene = string.Empty;
        private bool _storySyncApplied;
        private bool _syncStoryForSave;
        private bool _joinSyncCompleted;      // 首次加入同步（跳过房主已过剧情 + 传送到房主位置）是否已完成
        private long _guestSaveGeneration;
        private uint _roundId;
        private string _beginLoadScene;
        private bool _beginLoadIncludesStory;
        private bool _entryRequested;
        private string _preparedEntryScene;
        private bool _entrySavePrepared;
        private string _enteredScene;
        private float _sceneEntryDeadline;
        private bool _entryTransitionObserved;
        private bool _roundEntryReady;
        private ClientLoadState _entryFailure;
        private int _lastAuthoritativePlayerCount = 1;
        public StorySyncMsg PendingStorySync => _storySyncApplied ? null : LastStorySync;
        public StorySyncMsg LastStorySync { get; private set; }
        public bool SyncStoryEnabled { get; set; } = true;
        /// <summary>断线自动重连后的“回到会话”模式：不重复剧情同步、不切场景/不把领先的客人拉回房主场景，只恢复快照驱动。</summary>
        public bool IsRejoin { get; set; }
        private uint _hostSceneHash;
        public uint HostSceneHash => _hostSceneHash;
        public string HostSceneName => _hostSceneName;
        public string SceneSyncInfo => $"hostScene={_hostSceneName} synced={_sceneSynced} moveCount={_sceneSyncMoveCount} teleports={_teleportCount}";
        public Snapshot LastSnapshot { get; private set; }
        public byte[] LastBaseline { get; private set; }
        public long SnapshotsReceived { get; private set; }
        public long EventsReceived { get; private set; }
        public bool AutoEnterAttempted { get; private set; }
        public LocalizedText LastAutoEnterInfo { get; private set; }
        public Action<string> OnBeginLoadCallback;
        public Action<DisconnectReasonCode, string> OnSessionEndedCallback;
        public const int GuestTempSaveSlot = GuestSaveOwnership.Slot;

        public bool HasActiveTempSave => CoopGuestSave.IsActive(Singleton<GameManager>.Instance, _guestSaveGeneration);
        public bool CanEnterFromTitle => CoopGuestSave.IsAtTitle(Singleton<GameManager>.Instance);
        public bool HasPersonalSaveInUse
        {
            get
            {
                var gm = Singleton<GameManager>.Instance;
                return gm != null && gm.PlayMode != PlayMode.MenuMode &&
                    gm.DataManager?.OutGameData?.SaveDataIndex is int slot && slot != GuestTempSaveSlot;
            }
        }

        public void OnSessionStarted(byte localPlayerId, StartSessionMsg msg)
        {
            if (_roundId != 0 && _roundId != msg.RoundId) OnRoundEnded();
            _roundId = msg.RoundId;
            _beginLoadScene = null;
            if (_roundEntryReady) _enteredScene = null;
            _localPlayerId = localPlayerId;
            CoopRuntime.Rules = msg.Rules;
            CoopRuntime.PlayerCount = Math.Max(1, CoopRuntime.PlayerCount);
            _lastAuthoritativePlayerCount = CoopRuntime.PlayerCount;
            if (HasActiveTempSave) CoopBalanceRuntime.RefreshAllInScene();
            CoopLog.I($"[NetGame] 客人会话开始：本地 P{localPlayerId}，规则 死亡模式={msg.Rules.DeathMode}");
        }

        public InputSample SampleInput(ushort seq, ushort clientTick)
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (!CoopGuestSave.IsActive(gm, _guestSaveGeneration)) return new InputSample { Seq = seq };
                var controller = gm != null && gm.PlayerStateMachine != null ? gm.PlayerStateMachine.InputController : null;
                if (controller == null) return new InputSample { Seq = seq };
                if (!ReferenceEquals(controller, _samplerOwner))
                {
                    _sampler?.Dispose();
                    _sampler = new InputSampler(controller);
                    _samplerOwner = controller;
                }
                _lastSample = _sampler.Sample(seq, clientTick);
                return _lastSample;
            }
            catch (Exception ex)
            {
                CoopLog.W("[NetGame] 采样本地输入异常：" + ex.Message);
                return new InputSample { Seq = seq };
            }
        }

        public void ApplySnapshot(Snapshot snap)
        {
            if (snap == null) return;
            LastSnapshot = snap;
            SnapshotsReceived++;
            _hostSceneHash = snap.SceneHash;
            var gm = Singleton<GameManager>.Instance;
            if (!CoopGuestSave.IsActive(gm, _guestSaveGeneration))
            {
                EntitySyncRuntime.ClearGuestState();
                return;
            }
            UpdateAuthoritativePlayerCount(snap);
            if (gm.PlayMode == PlayMode.GameMode) TryApplyStorySyncToCurrentSave(gm, _hostSceneName);
            uint localSceneHash = AvatarStateUtil.GetLocalSceneHash(gm);
            if (CoopEntityBalancePolicy.SameScene(localSceneHash, snap.SceneHash))
                EntitySyncRuntime.ApplyGuestSnapshot(snap, localSceneHash);
            else
                EntitySyncRuntime.ClearGuestState();
            SyncLocalPlayerFromSnapshot(snap);
            SyncHostViewFromSnapshot(snap);
        }

        private void UpdateAuthoritativePlayerCount(Snapshot snap)
        {
            int count = snap != null && snap.Players != null && snap.Players.Length > 0 ? snap.Players.Length : 1;
            count = Math.Max(1, count);
            if (count == _lastAuthoritativePlayerCount) return;
            _lastAuthoritativePlayerCount = count;
            CoopRuntime.PlayerCount = count;
            if (HasActiveTempSave) CoopBalanceRuntime.RefreshAllInScene();
        }

        /// <summary>采集客人本地角色的权威姿态/动画状态，用于 30Hz 上报给房主显示代理。</summary>
        public AvatarStateMsg BuildAvatarState(ushort seq)
        {
            var msg = new AvatarStateMsg { PlayerId = _localPlayerId, Seq = seq, Hp = 100, Stamina = 100 };
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (!CoopGuestSave.IsActive(gm, _guestSaveGeneration) || gm.PlayerStateMachine == null) return msg;
                if (!RespawnCheckpointObjects.TryGetActiveScene(gm, out var root)) return msg;
                AvatarStateUtil.CapturePose(gm.PlayerStateMachine, out var px, out var py, out var vx, out var vy,
                    out var facing, out var state, out var climbMode);
                var machine = gm.PlayerStateMachine;
                // 剧情保存点也需要位置证据，过场或暂停期间仍隐藏代理。
                if (gm.PlayMode == PlayMode.GameMode && gm.SceneTranslationManager?.IsTransitionInProgress == false)
                    msg.Flags = AvatarStateUtil.FlagVisible;
                try
                {
                    if ((msg.Flags & AvatarStateUtil.FlagVisible) != 0 && CoopWorldQuery.GetLocalPlayerBossFightState(out _))
                        msg.Flags |= AvatarStateUtil.FlagInBossFight;
                }
                catch (Exception) { }
                try
                {
                    if (machine.CurrentStateType == PlayerStateType.Dead || RespawnRuleRuntime.WaitingRespawn)
                        msg.Flags |= AvatarStateUtil.FlagDead;
                }
                catch (Exception) { }
                msg.SceneName = root.SceneName;
                msg.SceneHash = AvatarStateUtil.HashScene(msg.SceneName);
                msg.PosX = px; msg.PosY = py; msg.VelX = vx; msg.VelY = vy;
                msg.Facing = facing; msg.State = state; msg.ClimbMode = climbMode;
                try { msg.ActionSeq = AvatarActionUtil.CaptureAttackIndex(machine); } catch (Exception) { msg.ActionSeq = 0; }
                try
                {
                    // 真实上报本地血量（房主据此跳过已死亡/不可受击的客人，避免对尸体重复下发受击）
                    bool dead = machine.Entity.IsDead || machine.CurrentStateType == PlayerStateType.Dead;
                    msg.Hp = dead ? (byte)0 : (byte)Mathf.Clamp(gm.PlayerStateMachine.PlayerRunTimeData.Hp, 1, 255);
                }
                catch (Exception) { msg.Hp = 100; }
            }
            catch (Exception) { msg.Flags = 0; msg.SceneHash = 0; }
            return msg;
        }

        /// <summary>客人端显示房主操控的角色：用快照里的 PlayerId=0 状态驱动一个只做显示的克隆镜像。</summary>
        private void SyncHostViewFromSnapshot(Snapshot snap)
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null || gm.PlayMode != PlayMode.GameMode) return;
                // 过场/开篇动画播放期间隐藏房主显示镜像，避免与过场自身模型重叠产生错位
                if (CoopWorldQuery.IsLocalCutsceneActive()) { CoopRemotePlayerView.SetVisible(false); return; }
                // 只在与房主同一场景时显示房主镜像；场景不同（任一方领先/切换场景）时隐藏，避免在错误场景里出现幽灵模型
                bool sameScene = _hostSceneHash != 0 && _hostSceneHash == AvatarStateUtil.GetLocalSceneHash(gm);
                if (!sameScene)
                {
                    CoopRemotePlayerView.SetVisible(false);
                    return;
                }
                for (int i = 0; i < snap.Players.Length; i++)
                {
                    if (snap.Players[i].PlayerId == 0)
                    {
                        CoopRemotePlayerView.UpdateFromSnapshot(gm, snap.Players[i]);
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                CoopLog.W("[HostView] 更新房主角色镜像异常：" + ex.Message);
            }
        }

        /// <summary>在回合边界释放临时档，并丢弃上一轮的入场数据。</summary>
        public void OnRoundEnded()
        {
            ExitSaveToMainMenu();
            _joinSyncCompleted = false;
            _storySyncApplied = false;
            _sceneSynced = false;
            _lastRequestedHostScene = string.Empty;
            _lastLoggedHostScene = string.Empty;
            _sceneSyncMoveCount = 0;
            IsRejoin = false;
            _hostSceneHash = 0;
            _hostSceneName = string.Empty;
            _nextSceneSyncTry = 0f;
            _nextTeleportAllowed = 0f;
            AutoEnterAttempted = false;
            LastStorySync = null;
            _roundId = 0;
            _beginLoadScene = null;
            _beginLoadIncludesStory = false;
            _roundEntryReady = false;
            _entryFailure = ClientLoadState.Pending;
            LastBaseline = null;
            LastSnapshot = null;
        }

        /// <summary>房主已经开始游戏而客人还在标题页时，点击“进入游戏”按钮后调用。</summary>
        public void EnterGameFromPanel()
        {
            if (!CanEnterFromTitle) return;
            RequestEntry();
            TickSaveEntry();
        }

        /// <summary>取消入场请求并退出本次持有的临时存档。清理在退出场景和写盘完成后执行。</summary>
        public void ExitSaveToMainMenu()
        {
            _entryRequested = false;
            ReleaseSave();
        }

        private void ReleaseSave()
        {
            EntitySyncRuntime.ClearGuestState();
            CoopBalanceRuntime.RestoreAll();
            CoopRuntime.PlayerCount = 1;
            _lastAuthoritativePlayerCount = 1;
            _preparedEntryScene = _enteredScene = null;
            _entrySavePrepared = false;
            _entryTransitionObserved = false;
            if (_guestSaveGeneration == 0) return;
            CoopGuestSave.Retire(_guestSaveGeneration);
            _guestSaveGeneration = 0;
            RespawnRuleRuntime.ClearPending();
            CoopRemotePlayerView.Destroy();
        }

        public static void PollGuestSaveCleanup() => CoopGuestSave.PollCleanup();

        public bool ApplyBaseline(byte[] baseline)
        {
            if (baseline == null || baseline.Length > ProtocolConstants.MaxStringBytes) return false;
            string scene = Encoding.UTF8.GetString(baseline);
            if (!AvatarStateUtil.CanLoadGameplayScene(scene)) return false;
            LastBaseline = baseline;
            if (IsRejoin || _joinSyncCompleted)
            {
                _joinSyncCompleted = true;
                _hostSceneName = scene;
                if (scene != _lastLoggedHostScene)
                {
                    _lastLoggedHostScene = scene;
                    CoopLog.I($"[SceneSync] 已过首次加入同步，忽略房主后续场景变化（房主现在 {scene}，客人保持本地进度）");
                }
                return true;
            }
            if (scene != _hostSceneName)
            {
                _lastRequestedHostScene = string.Empty;
                _sceneSyncMoveCount = 0;
                _hostSceneName = scene;
                _sceneSynced = false;
                if (HasActiveTempSave) TrySyncScene();
            }
            return true;
        }

        /// <summary>收到房主发来的剧情同步数据（只在客人加入房间/开局时到达一次）。</summary>
        public bool AcceptStorySync(StorySyncMsg msg)
        {
            if (msg == null || msg.RoundId != _roundId || !msg.TryGetEncodedSize(out _, out _) ||
                !AvatarStateUtil.CanLoadGameplayScene(msg.Scene)) return false;
            if (LastStorySync != null) return true;
            LastStorySync = msg;
            if (HasPersonalSaveInUse)
                CoopLog.I($"[GuestSave] 保留待同步剧情（{msg.Scene}），等待客人退出当前存档到标题页");
            if (IsRejoin || !SyncStoryEnabled) return true;

            var gm = Singleton<GameManager>.Instance;
            if (!AutoEnterAttempted && CoopGuestSave.IsAtTitle(gm)) RequestEntry();
            if (CoopGuestSave.IsActive(gm, _guestSaveGeneration) && gm.PlayMode == PlayMode.GameMode)
                TryApplyStorySyncToCurrentSave(gm, _hostSceneName);
            return true;
        }

        private bool TryApplyStorySyncToCurrentSave(GameManager gm, string targetScene)
        {
            var story = PendingStorySync;
            if (story == null || IsRejoin || !_syncStoryForSave || !SyncStoryEnabled ||
                CoopGuestSave.GetWritableSave(gm, _guestSaveGeneration) == null)
                return false;
            try
            {
                if (!CoopGuestSave.NativeWritesIdle(gm.DataManager)) return false;
                _storySyncApplied = ApplyStoryDataToLocalSave(gm, story, targetScene);
                if (_storySyncApplied) RehydrateRuntimeSkills(gm);
                return _storySyncApplied;
            }
            catch (Exception ex)
            {
                CoopLog.W("[StorySync] 写入临时存档异常：" + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// 用内存中的 OutGameData 立即把技能/装备恢复到运行时（不读盘，避免 SaveOutGameData 异步写盘尚未完成时 LoadSlot 读到旧数据）。
        /// ResetForSlotChange 清空旧绑定 → RehydrateSkillsFromSave 按 PlayerSkills/EquippedSkills 重新绑定（投掷苦无/特殊苦无等）。
        /// </summary>
        private void RehydrateRuntimeSkills(GameManager gm)
        {
            if (CoopGuestSave.GetWritableSave(gm, _guestSaveGeneration) == null) return;
            var machine = gm.PlayerStateMachine;
            if (machine == null) return;
            machine.ResetForSlotChange();
            machine.RehydrateSkillsFromSave();
            CoopLog.I("[StorySync] 已按同步后的解锁数据重新绑定技能（投掷苦无/特殊苦无等）到运行时");
        }

        private bool ApplyStoryDataToLocalSave(GameManager gm, StorySyncMsg msg, string targetScene)
        {
            var og = CoopGuestSave.GetWritableSave(gm, _guestSaveGeneration);
            if (og == null || msg == null || msg.RoundId != _roundId || !msg.TryGetEncodedSize(out _, out _) ||
                !AvatarStateUtil.CanLoadGameplayScene(msg.Scene) || !AvatarStateUtil.CanLoadGameplayScene(targetScene)) return false;
            var dm = gm.DataManager;
            var hostKeys = new HashSet<string>(msg.PlayedKeys ?? Array.Empty<string>());
            var dict = new Dictionary<string, object>();
            // 以房主进度为准：已有但房主未播放的剧情记录全部置为 false（切到房主新存档时清掉客人旧存档残留记录）
            var field = typeof(DataManager).GetField("_currentInGameSaveData", BindingFlags.Instance | BindingFlags.NonPublic);
            var saveDict = field?.GetValue(dm) as IDictionary ?? throw new InvalidOperationException("guest in-game save unavailable");
            foreach (DictionaryEntry kv in saveDict)
            {
                if (kv.Key is string key && key.EndsWith("_IsPlayed", StringComparison.Ordinal)) dict[key] = hostKeys.Contains(key);
            }
            foreach (var k in hostKeys) dict[k] = true;
            int unlockedSkills = 0;
            og.CurrentSceneName = targetScene;
            og.SpawnPoint = targetScene == msg.Scene ? new Vector3(msg.SpawnX, msg.SpawnY, msg.SpawnZ) : Vector3.zero;

            // 同步能力解锁：技能（投掷苦无/特殊苦无等）与技能槽装备
            if (og.PlayerSkills == null) og.PlayerSkills = new Dictionary<PlayerSkillType, bool>();
            foreach (PlayerSkillType type in Enum.GetValues(typeof(PlayerSkillType)))
            {
                int idx = (int)type;
                bool unlocked = idx >= 0 && idx < 16 && ((msg.SkillMask >> idx) & 1) != 0;
                og.PlayerSkills[type] = unlocked;
                if (unlocked && type != PlayerSkillType.Default && type != PlayerSkillType.test3 && type != PlayerSkillType.test4) unlockedSkills++;
            }
            if (msg.EquippedSkills != null && msg.EquippedSkills.Length > 0)
            {
                var oldEquip = og.EquippedSkills;
                var newEquip = new PlayerSkillType[Math.Max(msg.EquippedSkills.Length, oldEquip != null ? oldEquip.Length : 1)];
                for (int i = 0; i < msg.EquippedSkills.Length; i++) newEquip[i] = (PlayerSkillType)msg.EquippedSkills[i];
                og.EquippedSkills = newEquip;
            }
            og.Difficulty = (DifficultyLevel)msg.Difficulty;
            og.UnlockedShopItemIds = new HashSet<string>(msg.UnlockedShopItems ?? Array.Empty<string>());
            og.CollectedItemIds = new HashSet<string>(msg.CollectedItems ?? Array.Empty<string>());
            og.CollectedHiddenIds = new HashSet<string>(msg.CollectedHidden ?? Array.Empty<string>());
            og.SeenTutorialStepIds = new HashSet<string>(msg.SeenTutorialSteps ?? Array.Empty<string>());
            og.UnlockedHubIDs = new HashSet<string>(msg.UnlockedHubs ?? Array.Empty<string>());
            og.EnteredZones = new List<string>(msg.EnteredZones ?? Array.Empty<string>());
            if (dict.Count > 0) dm.SaveInGameDataPartial(dict);
            dm.SaveOutGameData();
            // 通知 PlayerStaminaUI 等 HUD 更新技能显示。
            try { og.OnEvent(ModelEventType.SkillChanged); } catch (Exception ex) { CoopLog.W("[StorySync] 触发 SkillChanged 事件异常：" + ex.Message); }
            CoopLog.I($"[StorySync] 已写入临时存档 #{GuestTempSaveSlot}（第 {_guestSaveGeneration} 代）：场景={og.CurrentSceneName}，剧情 {dict.Count} 条，解锁技能 {unlockedSkills} 个");
            return true;
        }

        /// <summary>客人端场景同步：本地场景与房主不一致时，调用游戏原生 MoveScene 切到房主的关卡场景。</summary>
        public void TrySyncScene()
        {
            if (_joinSyncCompleted) return;
            if (!AvatarStateUtil.CanLoadGameplayScene(_hostSceneName)) return;
            if (_hostSceneHash != AvatarStateUtil.HashScene(_hostSceneName)) return;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (!CoopGuestSave.IsActive(gm, _guestSaveGeneration) || gm.PlayMode != PlayMode.GameMode) return;
                if (gm.SceneTranslationManager != null && gm.SceneTranslationManager.IsTransitionInProgress) return;
                if (string.IsNullOrEmpty(gm.PlayerStateMachine != null ? gm.PlayerStateMachine.gameObject.name : null)) return;
                if (Time.unscaledTime < _nextSceneSyncTry) return;

                if (IsGuestInHostScene(gm))
                {
                    _sceneSyncMoveCount = 0;
                    if (_lastRequestedHostScene != _hostSceneName)
                    {
                        _lastRequestedHostScene = _hostSceneName;
                        CoopLog.I($"[SceneSync] 客人本地已处于房主场景 {_hostSceneName}");
                    }
                    if (!_sceneSynced)
                    {
                        _sceneSynced = true;
                        CoopLog.I($"[SceneSync] 首次加入同步的场景部分完成（{_hostSceneName}），之后不再跟随房主切换场景");
                    }
                    return;
                }

                // 同一个房主场景只主动切换一次：旧实现用 OutGameData.CurrentSceneName 比较，客人该字段为空导致每 5 秒重复 MoveScene，
                // 每切一次就会重播一次进入场景的剧情动画。这里改为“每个房主场景只发一次 MoveScene，等场景加载完成”。
                if (string.Equals(_lastRequestedHostScene, _hostSceneName, StringComparison.Ordinal))
                {
                    return; // 已请求切换，等待场景加载完成
                }

                // 切到房主场景之前，如果还有未应用的剧情同步数据，先写入本地存档（设置非零重生点 + 已播放时间线），让入场剧情被原生跳过
                TryApplyStorySyncToCurrentSave(gm, _hostSceneName);
                if (!CoopGuestSave.NativeWritesIdle(gm.DataManager)) return;
                _lastRequestedHostScene = _hostSceneName;
                _sceneSyncMoveCount++;
                _nextSceneSyncTry = Time.unscaledTime + 5f;
                CoopLog.I($"[SceneSync] 客人本地场景与房主 {_hostSceneName} 不一致，切换场景（仅切换一次，等待加载）");
                gm.MoveScene(_hostSceneName, skipTransition: false, isLoad: true);
            }
            catch (Exception ex)
            {
                CoopLog.W("[SceneSync] 切换场景异常：" + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private bool IsGuestInHostScene(GameManager gm) => gm.SceneTranslationManager?.IsTransitionInProgress == false &&
            RespawnCheckpointObjects.TryGetActiveScene(gm, out var root) && root.SceneName == _hostSceneName;

        /// <summary>
        /// 首次加入同步：等客人已进入房主场景后，把客人本地角色对齐到房主角色（快照 PlayerId=0）身边一次。
        /// 之后**完全不再**用网络位置拉回客人本地角色——客人本地完整模拟自己的角色（输入/技能/瞬移零延迟），
        /// 房主侧按客人上报的 AvatarStateMsg 显示代理；双方模型位置在各自视图里保持一致且不会出现“原地瞬移/被拖回”。
        /// </summary>
        private void SyncLocalPlayerFromSnapshot(Snapshot snap)
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (!CoopGuestSave.IsActive(gm, _guestSaveGeneration) || gm.PlayMode != PlayMode.GameMode || gm.PlayerStateMachine == null) return;
                if (gm.SceneTranslationManager != null && gm.SceneTranslationManager.IsLoadingScene) return;
                if (_joinSyncCompleted || IsRejoin) return;
                if (string.IsNullOrEmpty(_hostSceneName) || snap.SceneHash != AvatarStateUtil.HashScene(_hostSceneName)) return;
                if (!IsGuestInHostScene(gm))
                {
                    TrySyncScene(); // 首次加入场景还没对齐：先切场景，不传送
                    return;
                }
                _sceneSynced = true;

                // 以房主角色（P0）当前位置为目标
                bool found = false;
                float x = 0f, y = 0f;
                for (int i = 0; i < snap.Players.Length; i++)
                {
                    if (snap.Players[i].PlayerId == 0) { x = snap.Players[i].PosX; y = snap.Players[i].PosY; found = true; break; }
                }
                if (!found || !ProtocolValidation.IsCheckpointPosition(x, y)) return;
                if (Time.unscaledTime < _nextTeleportAllowed) return;

                var machine = gm.PlayerStateMachine;
                Vector3 cur = machine.transform.position;
                if (!ProtocolValidation.IsCheckpointPosition(cur.z, 0f)) return;
                Vector2 delta = new Vector2(cur.x - x, cur.y - y);
                float dist = delta.magnitude;
                _joinSyncCompleted = true;
                _teleportCount++;
                _nextTeleportAllowed = Time.unscaledTime + 1.5f;
                CoopLog.I($"[SceneSync] 首次加入同步：客人角色对齐到房主位置 ({x:0.0},{y:0.0})（原位置 {cur.x:0.0},{cur.y:0.0}，偏差 {dist:0.00}）；之后由客人本地自主模拟并上报权威姿态");
                if (dist > 0.25f) machine.OnTeleport(new Vector3(x, y, cur.z), false);
            }
            catch (Exception ex)
            {
                CoopLog.W("[SceneSync] 对齐本地玩家位置异常：" + ex.Message);
            }
        }

        public void OnEvent(GameEventMsg ev)
        {
            EventsReceived++;
        }

        public void OnEntitySpawn(EntitySpawnMsg msg)
        {
            if (HasActiveTempSave && AvatarStateUtil.GetCurrentSceneName(Singleton<GameManager>.Instance) == msg.SceneId)
                EntitySyncRuntime.OnGuestSpawn(msg);
        }
        public void OnEntityDespawn(EntityDespawnMsg msg) { if (HasActiveTempSave) EntitySyncRuntime.OnGuestDespawn(msg); }

        public void OnBeginLoad(BeginLoadMsg msg)
        {
            OnRoundEnded();
            _roundId = msg.RoundId;
            _beginLoadScene = msg.SceneId;
            _beginLoadIncludesStory = msg.IncludesStory;
            RequestEntry();
            OnBeginLoadCallback?.Invoke(_beginLoadScene);
        }

        public ClientLoadState PollLoad()
        {
            var gm = Singleton<GameManager>.Instance;
            if (gm == null) return ClientLoadState.Pending;
            if (!AvatarStateUtil.CanLoadGameplayScene(_beginLoadScene)) return ClientLoadState.InvalidScene;
            TickSaveEntry();
            if (_entryFailure != ClientLoadState.Pending) return _entryFailure;
            if (_enteredScene == null || CoopGuestSave.EntryStartedThisFrame) return ClientLoadState.Pending;
            var scenes = gm.SceneTranslationManager;
            if (scenes == null || scenes.IsLoadingScene || scenes.IsTransitionInProgress ||
                gm.PlayMode == PlayMode.LoadingMode || gm.PlayMode == PlayMode.ReStartMode)
                return _roundEntryReady ? ClientLoadState.Cancelled : ClientLoadState.Pending;

            if (CoopGuestSave.IsAtTitle(gm)) return _entryTransitionObserved ? ClientLoadState.Cancelled : ClientLoadState.Pending;
            if (!CoopGuestSave.IsActive(gm, _guestSaveGeneration)) return ClientLoadState.Cancelled;
            if (!RespawnCheckpointObjects.TryGetActiveScene(gm, out var root)) return ClientLoadState.Pending;
            if (root.SceneName != _beginLoadScene) return _roundEntryReady ? ClientLoadState.Cancelled : ClientLoadState.EntryFailed;
            if (!HasUsablePlayer(gm)) return ClientLoadState.Pending;
            if (!_roundEntryReady) RecordSceneReady(root.SceneName);
            _roundEntryReady = true;
            return ClientLoadState.Ready;
        }

        private static bool HasUsablePlayer(GameManager gm)
        {
            var player = gm.PlayerStateMachine;
            return player != null && player.Entity != null && player.isActiveAndEnabled && player.InputController != null;
        }

        private void RecordSceneReady(string scene)
        {
            LastAutoEnterInfo = new LocalizedText("game.guest_save.entered", GuestTempSaveSlot, scene);
            CoopLog.I($"[GuestSave] 临时存档 #{GuestTempSaveSlot}（第 {_guestSaveGeneration} 代）场景及角色就绪：{scene}");
        }

        private void RequestEntry()
        {
            if (_entryRequested || _preparedEntryScene != null) return;
            LastAutoEnterInfo = null;
            _entryRequested = true;
            _entryFailure = ClientLoadState.Pending;
        }

        public void TickSaveEntry()
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null) return;
                bool atTitle = CoopGuestSave.IsAtTitle(gm);
                // Unity can defer a nested scene coroutine. The title still being visible just
                // after MoveScene only means entry was requested until a transition is observed.
                if (_enteredScene != null && !atTitle) _entryTransitionObserved = true;
                if (_guestSaveGeneration != 0 && (CoopGuestSave.GetWritableSave(gm, _guestSaveGeneration) == null ||
                    (atTitle && _preparedEntryScene == null && (_enteredScene == null || _entryTransitionObserved) && !CoopGuestSave.EntryStartedThisFrame)))
                {
                    if (_beginLoadScene != null) _entryFailure = ClientLoadState.Cancelled;
                    ReleaseSave();
                }
                if (_beginLoadScene == null && _enteredScene != null)
                {
                    if (HasUsablePlayer(gm) && gm.SceneTranslationManager?.IsTransitionInProgress == false &&
                        RespawnCheckpointObjects.TryGetActiveScene(gm, out var root) && root.SceneName == _enteredScene)
                    {
                        RecordSceneReady(root.SceneName);
                        _enteredScene = null;
                    }
                    else if (Time.unscaledTime >= _sceneEntryDeadline)
                        throw new TimeoutException("temporary save scene load timed out");
                }
                if (!atTitle) return;

                if (_preparedEntryScene != null)
                {
                    // MoveScene(..., isLoad: true) reads native save data during scene loading.
                    if (!CoopGuestSave.NativeWritesIdle(gm.DataManager)) return;
                    string scene = _preparedEntryScene;
                    if (!AvatarStateUtil.CanLoadGameplayScene(scene)) throw new InvalidOperationException("entry scene unavailable");
                    if (!_entrySavePrepared)
                    {
                        PrepareEntrySave(gm, scene);
                        _entrySavePrepared = true;
                        return;
                    }
                    _preparedEntryScene = null;
                    _enteredScene = scene;
                    _entryTransitionObserved = false;
                    _sceneEntryDeadline = Time.unscaledTime + 60f;
                    CoopGuestSave.MarkSceneEntry();
                    try { Singleton<BGMManager>.Instance.BeginLoadRestore(gm.DataManager.OutGameData); } catch (Exception) { }
                    gm.MoveScene(scene, skipTransition: false, isLoad: true);
                    LastAutoEnterInfo = new LocalizedText("game.guest_save.loading", GuestTempSaveSlot, scene);
                    CoopLog.I($"[GuestSave] 临时存档 #{GuestTempSaveSlot}（第 {_guestSaveGeneration} 代）开始加载 {scene}");
                    return;
                }

                if (!_entryRequested) return;
                bool syncStory = SyncStoryEnabled && (_beginLoadScene == null || _beginLoadIncludesStory);
                if (syncStory && LastStorySync == null) return;
                string target = _beginLoadScene ?? (string.IsNullOrEmpty(_hostSceneName) ? LastStorySync?.Scene : _hostSceneName);
                if (!AvatarStateUtil.CanLoadGameplayScene(target)) return;
                if (!CoopGuestSave.TryOpen(gm, !syncStory, out long generation)) return;

                _guestSaveGeneration = generation;
                _entryRequested = false;
                AutoEnterAttempted = true;
                IsRejoin = false;
                _joinSyncCompleted = false;
                _sceneSynced = false;
                _sceneSyncMoveCount = 0;
                _nextSceneSyncTry = 0f;
                _nextTeleportAllowed = 0f;
                _storySyncApplied = false;
                _syncStoryForSave = syncStory;
                _lastRequestedHostScene = target;
                _hostSceneName = target;
                _preparedEntryScene = target;
                _entrySavePrepared = false;
            }
            catch (Exception ex)
            {
                ExitSaveToMainMenu();
                _entryFailure = ClientLoadState.EntryFailed;
                LastAutoEnterInfo = ex is TimeoutException ? new LocalizedText("game.guest_save.entry_timeout")
                    : new LocalizedText("game.guest_save.entry_failed");
                CoopLog.E("[GuestSave] 客人进档失败：" + ex);
            }
        }

        private void PrepareEntrySave(GameManager gm, string target)
        {
            if (_syncStoryForSave)
            {
                if (!ApplyStoryDataToLocalSave(gm, LastStorySync, target)) throw new InvalidOperationException("story rejected before entry");
                _storySyncApplied = true;
            }
            else
            {
                var save = CoopGuestSave.GetWritableSave(gm, _guestSaveGeneration);
                if (save == null) throw new InvalidOperationException("temporary save ownership lost before entry");
                Vector3 spawn = save.SpawnPoint;
                if (!ProtocolValidation.IsCheckpointPosition(spawn.x, spawn.y) || !ProtocolValidation.IsCheckpointPosition(spawn.z, 0f))
                    throw new InvalidOperationException("invalid temporary save spawn position");
                if (save.CurrentSceneName != target) save.SpawnPoint = Vector3.zero;
                save.CurrentSceneName = target;
                gm.DataManager.SaveOutGameData();
            }
            RehydrateRuntimeSkills(gm);
        }

        /// <summary>召集/前往 BOSS 战：把客人本地角色传送到房主世界里的同一位置。</summary>
        public bool TeleportLocalPlayerTo(float x, float y, bool requireGround = false)
        {
            if (!ProtocolValidation.IsCheckpointPosition(x, y)) return false;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (!CoopGuestSave.IsActive(gm, _guestSaveGeneration) || gm.PlayerStateMachine == null) return false;
                var cur = gm.PlayerStateMachine.transform.position;
                if (!CoopWorldQuery.TeleportLocalPlayerSafe(gm.PlayerStateMachine, new Vector3(x, y, cur.z), out var why, requireGround))
                {
                    CoopLog.W("[Gather] 客人本地角色传送失败：" + why);
                    return false;
                }
                _nextTeleportAllowed = Time.unscaledTime + 1.5f; // 避免随后的快照对齐立刻再次传送
                _teleportCount++;
                CoopLog.I($"[Gather] 客人本地角色传送到 ({x:0.0},{y:0.0})");
                return true;
            }
            catch (Exception ex)
            {
                CoopLog.W("[Gather] 客人本地角色传送异常：" + ex.Message);
                return false;
            }
        }

        public void OnSessionEnded(DisconnectReasonCode reason, string message)
        {
            if (_entryRequested || _preparedEntryScene != null || _enteredScene != null) ExitSaveToMainMenu();
            LastBaseline = null;
            LastSnapshot = null;
            _hostSceneHash = 0;
            EntitySyncRuntime.ClearGuestState();
            CoopBalanceRuntime.RestoreAll();
            OnSessionEndedCallback?.Invoke(reason, message ?? string.Empty);
        }

        public void Dispose()
        {
            ExitSaveToMainMenu();
            EntitySyncRuntime.ClearGuestState();
            CoopBalanceRuntime.RestoreAll();
            _sampler?.Dispose();
            _sampler = null;
            _samplerOwner = null;
            CoopRemotePlayerView.Destroy();
        }
    }
}
