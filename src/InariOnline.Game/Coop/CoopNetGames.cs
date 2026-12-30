using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using DHUtil;
using DHUtil.Scenario;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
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
        private readonly Dictionary<byte, Vector3> _lastKnownPos = new Dictionary<byte, Vector3>(); // 客人断线瞬间的位置（重连后在其附近恢复克隆）
        private readonly Dictionary<byte, float> _nextSpawnTry = new Dictionary<byte, float>();
        private float _lastCollectTime = -1f;
        private string _sceneName = string.Empty;
        public SessionRules Rules { get; private set; } = new SessionRules();
        public long InputsApplied { get; private set; }
        public int SpawnedClones => _spawned.Count;

        public void OnPlayerJoined(byte playerId)
        {
            _joined.Add(playerId);
            _present.Add(playerId);
            CoopLog.I($"[NetGame] 客人 P{playerId} 通过会话校验加入房间");
            CoopRuntime.PlayerCount = Math.Max(1, _joined.Count + 1);
            try { CoopBalanceRuntime.RefreshAllInScene(); } catch (Exception) { }
        }

        public void OnPlayerLeft(byte playerId, DisconnectReasonCode reason)
        {
            _joined.Remove(playerId);
            _present.Remove(playerId);
            CoopRuntime.PlayerCount = Math.Max(1, _joined.Count + 1);
            try { CoopBalanceRuntime.RefreshAllInScene(); } catch (Exception) { }
            bool transient = reason == DisconnectReasonCode.Timeout || reason == DisconnectReasonCode.TransportClosed;
            var clone = PlayerCloneService.Find(playerId);
            if (clone != null)
            {
                if (transient)
                {
                    if (clone.LastAvatar != null) _lastKnownPos[playerId] = new Vector3(clone.LastAvatar.PosX, clone.LastAvatar.PosY, 0f);
                    else if (clone.Machine != null) _lastKnownPos[playerId] = clone.Machine.transform.position;
                }
                else
                {
                    _lastKnownPos.Remove(playerId);
                    PlayerCloneService.ForgetAvatarState(playerId);
                }
            }
            if (_spawned.Remove(playerId))
            {
                _lastPos.Remove(playerId);
                _lastVel.Remove(playerId);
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
            // 场景同步：优先使用游戏自己的当前关卡场景名（MoveSceneImmediate 写入 OutGameData.CurrentSceneName，可直接传给 SceneTranslationManager.SwitchScene）
            try
            {
                var gm = Singleton<GameManager>.Instance;
                _sceneName = gm != null ? AvatarStateUtil.GetCurrentSceneName(gm) : string.Empty;
                if (string.IsNullOrEmpty(_sceneName) && gm != null && gm.DataManager != null && gm.DataManager.OutGameData != null)
                    _sceneName = gm.DataManager.OutGameData.CurrentSceneName;
                if (string.IsNullOrEmpty(_sceneName)) _sceneName = SceneManager.GetActiveScene().name;
                if (string.Equals(_sceneName, AvatarStateUtil.PersistableSceneName, StringComparison.Ordinal)) _sceneName = string.Empty;
            }
            catch (Exception) { _sceneName = string.Empty; }
            return Encoding.UTF8.GetBytes(_sceneName ?? string.Empty);
        }

        /// <summary>
        /// 剧情同步数据（仅客人加入房间/开局时由房主发送一次）：房主当前场景 + 重生点坐标（非零可让游戏原生跳过入场自动剧情）
        /// + 房主 InGameData 中所有已播放时间线记录（*_IsPlayed=true）。
        /// </summary>
        public StorySyncMsg BuildStorySync()
        {
            var msg = new StorySyncMsg();
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null || gm.DataManager == null) return msg;
                var og = gm.DataManager.OutGameData;
                if (og != null)
                {
                    // 只同步房主真实保存的重生点；新存档尚未保存重生点时保持 (0,0,0)，避免客人因 SpawnPoint 非零被原游戏的
                    // SkipsAutoPlayForSavedSpawn 规则跳过开场 InGameCutSceneMode 剧情（客人会原地落体、看不到开篇 CG）。
                    Vector3 spawn = og.SpawnPoint;
                    msg.SpawnX = spawn.x; msg.SpawnY = spawn.y; msg.SpawnZ = spawn.z;
                    msg.Scene = AvatarStateUtil.GetCurrentSceneName(gm);
                    if (string.IsNullOrEmpty(msg.Scene)) msg.Scene = og.CurrentSceneName ?? string.Empty;
                }
                if (string.IsNullOrEmpty(msg.Scene))
                {
                    try { string active = SceneManager.GetActiveScene().name; if (AvatarStateUtil.IsValidGameplaySceneName(active)) msg.Scene = active; } catch (Exception) { }
                }
                if (!AvatarStateUtil.IsValidGameplaySceneName(msg.Scene)) msg.Scene = string.Empty;

                var keys = new List<string>();
                try
                {
                    var field = typeof(DataManager).GetField("_currentInGameSaveData", BindingFlags.Instance | BindingFlags.NonPublic);
                    var dict = field != null ? field.GetValue(gm.DataManager) as IDictionary : null;
                    if (dict != null)
                    {
                        foreach (DictionaryEntry kv in dict)
                        {
                            string key = kv.Key as string;
                            if (key == null || !key.EndsWith("_IsPlayed", StringComparison.Ordinal)) continue;
                            if (kv.Value is bool b && b) keys.Add(key);
                            if (keys.Count >= StorySyncMsg.MaxPlayedKeys) break;
                        }
                    }
                }
                catch (Exception ex) { CoopLog.W("[StorySync] 读取房主已播放剧情记录失败：" + ex.Message); }
                msg.PlayedKeys = keys.ToArray();

                // 游戏功能（解锁）同步：技能（投掷苦无/特殊苦无等）、装备、商店物品、收集/隐藏要素、教程步骤、已解锁重生点、已进入区域、难度
                var og2 = gm.DataManager.OutGameData;
                if (og2 != null)
                {
                    ushort mask = 0;
                    if (og2.PlayerSkills != null)
                    {
                        foreach (var kv in og2.PlayerSkills)
                        {
                            int idx = (int)kv.Key;
                            if (kv.Value && idx >= 0 && idx < 16) mask |= (ushort)(1 << idx);
                        }
                    }
                    msg.SkillMask = mask;
                    if (og2.EquippedSkills != null)
                    {
                        var eq = new byte[og2.EquippedSkills.Length];
                        for (int i = 0; i < eq.Length; i++) eq[i] = (byte)og2.EquippedSkills[i];
                        msg.EquippedSkills = eq;
                    }
                    msg.Difficulty = (byte)og2.Difficulty;
                    msg.UnlockedShopItems = ToArray(og2.UnlockedShopItemIds);
                    msg.CollectedItems = ToArray(og2.CollectedItemIds);
                    msg.CollectedHidden = ToArray(og2.CollectedHiddenIds);
                    msg.SeenTutorialSteps = ToArray(og2.SeenTutorialStepIds);
                    msg.UnlockedHubs = ToArray(og2.UnlockedHubIDs);
                    msg.EnteredZones = og2.EnteredZones != null ? og2.EnteredZones.ToArray() : new string[0];
                    CoopLog.I($"[StorySync] 房主功能解锁状态：技能掩码=0x{mask:X4}（{(IsSkillUnlocked(mask, PlayerSkillType.NormalShuriken) ? "已解锁投掷苦无" : "未解锁投掷苦无")}） 装备槽={msg.EquippedSkills.Length} 商店物品={msg.UnlockedShopItems.Length} 隐藏={msg.CollectedHidden.Length} 教程步骤={msg.SeenTutorialSteps.Length} 重生点={msg.UnlockedHubs.Length}");
                }
            }
            catch (Exception ex)
            {
                CoopLog.W("[StorySync] 构建剧情同步数据异常：" + ex.Message);
            }
            return msg;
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
                _lastKnownPos.Remove(playerId);
                PlayerCloneService.ForgetAvatarState(playerId);
                if (_spawned.Remove(playerId))
                {
                    _lastPos.Remove(playerId);
                    _lastVel.Remove(playerId);
                    PlayerCloneService.Despawn(playerId);
                    CoopLog.I($"[NetGame] 客人 P{playerId} 退出存档回到标题，已移除其克隆角色（仍在房间内）");
                }
            }
        }

        private void SpawnClone(byte p)
        {
            var offset = new Vector3(1.5f * p, 0f, 0f);
            CloneHandle h;
            string error;
            if (_lastKnownPos.TryGetValue(p, out var restored))
            {
                _lastKnownPos.Remove(p);
                h = PlayerCloneService.SpawnProxyAt(p, restored, out error);
                if (h != null) CoopLog.I($"[NetGame] 客人 P{p} 断线重连：按断线前位置 ({restored.x:0.0},{restored.y:0.0}) 恢复显示代理");
            }
            else h = PlayerCloneService.SpawnProxy(p, offset, out error);
            if (h != null) _spawned.Add(p);
            else CoopLog.W($"[NetGame] 为客人 P{p} 生成显示代理失败：{error}");
        }

        private static bool IsSkillUnlocked(ushort mask, PlayerSkillType type)
        {
            int idx = (int)type;
            return idx >= 0 && idx < 16 && ((mask >> idx) & 1) != 0;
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
            CoopRuntime.PlayerCount = Math.Max(1, _joined.Count + 1);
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
            CoopRuntime.PlayerCount = Math.Max(1, _joined.Count + 1);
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
    /// - 收到 BeginLoad 时自动进入游戏（有本地存档则继续最近存档，没有则开始新游戏）；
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
        private bool _storySyncReceivedThisRound; // 本轮是否已收到/执行过剧情同步（同一轮重复数据必须忽略，不能覆盖客人本地重生点/场景/进度）
        private bool _joinSyncCompleted;      // 首次加入同步（跳过房主已过剧情 + 传送到房主位置）是否已完成
        private string _pendingNewRoundScene;  // 收到房主 BeginLoad 后，等待本轮 StorySync 到达并让客人回到标题页后再进入游戏
        private float _pendingNewRoundDeadline;
        public StorySyncMsg PendingStorySync { get; private set; }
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
        public string LastAutoEnterInfo { get; private set; } = string.Empty;
        public Action<string> OnBeginLoadCallback;
        public Action<DisconnectReasonCode, string> OnSessionEndedCallback;

        public void OnSessionStarted(byte localPlayerId, SessionRules rules)
        {
            _localPlayerId = localPlayerId;
            CoopRuntime.Rules = rules;
            CoopRuntime.PlayerCount = Math.Max(2, CoopRuntime.PlayerCount);
            try { CoopBalanceRuntime.RefreshAllInScene(); } catch (Exception) { }
            CoopLog.I($"[NetGame] 客人会话开始：本地 P{localPlayerId}，规则 死亡模式={(rules != null ? rules.DeathMode.ToString() : "?")}");
        }

        public InputSample SampleInput(ushort seq, ushort clientTick)
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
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
            LastSnapshot = snap;
            if (!string.IsNullOrEmpty(_pendingNewRoundScene)) TryEnterPendingNewRound();
            SnapshotsReceived++;
            _hostSceneHash = snap.SceneHash;
            EntitySyncRuntime.ApplyGuestSnapshot(snap);
            SyncLocalPlayerFromSnapshot(snap);
            SyncHostViewFromSnapshot(snap);
        }

        /// <summary>采集客人本地角色的权威姿态/动画状态，用于 30Hz 上报给房主显示代理。</summary>
        public AvatarStateMsg BuildAvatarState(ushort seq)
        {
            var msg = new AvatarStateMsg { PlayerId = _localPlayerId, Seq = seq, Hp = 100, Stamina = 100 };
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null || gm.PlayerStateMachine == null) return msg;
                uint sceneHash = AvatarStateUtil.GetLocalSceneHash(gm);
                if (sceneHash == 0) return msg; // 标题/加载中：不上报可见姿态（房主隐藏代理）
                AvatarStateUtil.CapturePose(gm.PlayerStateMachine, out var px, out var py, out var vx, out var vy,
                    out var facing, out var state, out var climbMode);
                var machine = gm.PlayerStateMachine;
                msg.Flags = AvatarStateUtil.FlagVisible;
                try
                {
                    if (CoopWorldQuery.GetLocalPlayerBossFightState(out _)) msg.Flags |= AvatarStateUtil.FlagInBossFight;
                }
                catch (Exception) { }
                try
                {
                    if (machine.CurrentStateType == PlayerStateType.Dead ||
                        (RespawnRuleRuntime.WaitingRespawn && RespawnRuleRuntime.Spectating))
                        msg.Flags |= AvatarStateUtil.FlagDead;
                }
                catch (Exception) { }
                msg.SceneHash = sceneHash;
                msg.SceneName = AvatarStateUtil.GetCurrentSceneName(gm) ?? string.Empty;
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

        /// <summary>一轮结束回到房间后，重置“首次加入同步”状态，下一轮/重新进入游戏时再次执行剧情+场景+传送同步。</summary>
        public void ResetForNextRound()
        {
            _joinSyncCompleted = false;
            _storySyncApplied = false;
            _storySyncReceivedThisRound = false;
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
            // 新一轮必须等待房主重新下发本轮的剧情同步数据：绝不能复用上一轮旧存档/旧进度数据，
            // 否则房主开新存档时客人会把旧存档进度写回本地并切到旧场景，导致两个存档进度互相串改。
            PendingStorySync = null;
            LastStorySync = null;
            _pendingNewRoundScene = null;
            _pendingNewRoundDeadline = 0f;
            CoopRemotePlayerView.Destroy();
            CoopLog.I("[Session] 客人已回到房间，等待房主再次开始游戏（进入游戏时会重新同步）");
        }

        /// <summary>房主已经开始游戏而客人还在标题页时，点击“进入游戏”按钮后调用。</summary>
        public void EnterGameFromPanel()
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null) return;
                if (gm.PlayMode == PlayMode.GameMode) return;
                ResetForNextRound();
                string scene = string.Empty;
                if (LastStorySync != null && !string.IsNullOrEmpty(LastStorySync.Scene)) scene = LastStorySync.Scene;
                else if (!string.IsNullOrEmpty(_hostSceneName)) scene = _hostSceneName;
                CoopLog.I($"[Session] 客人点击“进入游戏”，目标场景 {scene}（存档/剧情同步随后执行）");
                AutoEnterGame(scene);
            }
            catch (Exception ex)
            {
                CoopLog.W("[Session] 进入游戏异常：" + ex.GetType().Name + ": " + ex.Message);
            }
        }

        /// <summary>会话结束（房主退出存档/关闭房间/掉线）时，客人自动退出当前存档回到主菜单。</summary>
        public bool ExitSaveToMainMenu()
        {
            try
            {
                CoopRemotePlayerView.Destroy();
                var gm = Singleton<GameManager>.Instance;
                if (gm == null) return false;
                if (gm.PlayMode == PlayMode.MenuMode || gm.PlayMode == PlayMode.LoadingMode || gm.PlayMode == PlayMode.ReStartMode)
                {
                    return false; // 已经在主菜单/加载中，无需退出存档
                }
                CoopLog.I("[Session] 房主已退出或会话结束，客人自动退出存档回到主菜单");
                EventBus.Publish(new DHUtil.Scenario.GameInGame2MainMenuScenarioEvent());
                return true;
            }
            catch (Exception ex)
            {
                CoopLog.W("[Session] 客人自动退出存档异常：" + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        public void ApplyBaseline(byte[] baseline)
        {
            LastBaseline = baseline;
            try
            {
                string scene = baseline != null ? Encoding.UTF8.GetString(baseline) : string.Empty;
                if (string.IsNullOrEmpty(scene)) return;
                if (IsRejoin || _joinSyncCompleted)
                {
                    // 首次加入同步完成后（或断线重连恢复时），房主后续切换场景不再同步给客人，避免把进度领先的客人拉回房主场景；
                    // 仅更新房主场景名供位置对齐/镜像显示判断是否与客人本地同场景。
                    _joinSyncCompleted = true;
                            if (scene != _hostSceneName)
                    {
                        if (IsRejoin) CoopLog.I($"[SceneSync] 重连恢复：客人保持本地场景与进度（房主当前场景 {scene}）");
                        _hostSceneName = scene;
                    }
                    if (scene != _lastLoggedHostScene)
                    {
                        _lastLoggedHostScene = scene;
                        CoopLog.I($"[SceneSync] 已过首次加入同步，忽略房主后续场景变化（房主现在 {scene}，客人保持本地进度）");
                    }
                    return;
                }
                if (scene != _hostSceneName)
                {
                    if (_hostSceneName != scene) { _lastRequestedHostScene = string.Empty; _sceneSyncMoveCount = 0; }
                    _hostSceneName = AvatarStateUtil.IsValidGameplaySceneName(scene) ? scene : string.Empty;
                    if (string.IsNullOrEmpty(_hostSceneName)) return;
                    _sceneSynced = false;
                    CoopLog.I($"[SceneSync] 收到房主当前场景（仅首次加入同步使用）：{_hostSceneName}");
                    TrySyncScene();
                }
            }
            catch (Exception ex)
            {
                CoopLog.W("[SceneSync] 解析基线场景名失败：" + ex.Message);
            }
        }

        private static bool TryGetCurrentSceneName(GameManager gm, out string sceneName)
        {
            sceneName = string.Empty;
            try
            {
                if (gm != null && gm.DataManager != null && gm.DataManager.OutGameData != null) sceneName = gm.DataManager.OutGameData.CurrentSceneName ?? string.Empty;
            }
            catch (Exception) { }
            return !string.IsNullOrEmpty(sceneName);
        }

        private bool IsHostSceneLoaded()
        {
            try
            {
                var sc = SceneManager.GetSceneByName(_hostSceneName);
                return sc.IsValid() && sc.isLoaded;
            }
            catch (Exception) { return false; }
        }

        /// <summary>收到房主发来的剧情同步数据（只在客人加入房间/开局时到达一次）。</summary>
        public void ApplyStorySync(StorySyncMsg msg)
        {
            if (msg == null) return;
            LastStorySync = msg;
            if (IsRejoin)
            {
                PendingStorySync = null;
                _storySyncApplied = true;
                _storySyncReceivedThisRound = true;
                CoopLog.I("[StorySync] 断线重连恢复：跳过重复剧情/能力同步（仅在加入房间时执行一次）");
                return;
            }
            if (!SyncStoryEnabled)
            {
                PendingStorySync = null;
                CoopLog.I("[StorySync] 客人关闭了“剧情与房主同步”，忽略房主剧情数据（仍会进行场景/位置同步）");
                return;
            }
            if (_storySyncReceivedThisRound)
            {
                // 房主重发基线（如客人死亡重开/加载卡顿触发 StateSyncRequest）时也可能重发剧情同步；
                // 同一轮内绝不能再次写入，否则会把客人刚激活的重生点/已推进的场景/收集进度覆盖成房主加入时的旧数据。
                // 若首次同步尚未写入（PendingStorySync 还在），保持它不变，等进入游戏模式后再写入一次。
                CoopLog.I("[StorySync] 本轮已执行/已接收过剧情/能力同步，忽略重复数据（保留客人本地重生点/场景/进度）");
                return;
            }
            _storySyncReceivedThisRound = true;
            PendingStorySync = msg;
            _storySyncApplied = false;
            CoopLog.I($"[StorySync] 收到房主剧情同步：场景={msg.Scene} 重生点=({msg.SpawnX:0.0},{msg.SpawnY:0.0}) 已过剧情记录={msg.PlayedKeys.Length} 条");
            // 新一轮（或迟到加入）尚未进入游戏：先记下目标场景，等客人回到标题页后再用这份新数据直接进入（避免先加载旧存档场景）
            if (!AutoEnterAttempted && string.IsNullOrEmpty(_pendingNewRoundScene))
            {
                _pendingNewRoundScene = !string.IsNullOrEmpty(msg.Scene) ? msg.Scene : (_hostSceneName ?? string.Empty);
                _pendingNewRoundDeadline = Time.unscaledTime + 12f;
            }
            TryEnterPendingNewRound();
            // 若客人已经在游戏模式且尚未应用，立即尝试写入（场景切换由 TrySyncScene 处理）
            TryApplyStorySyncToCurrentSave();
        }

        private void TryApplyStorySyncToCurrentSave()
        {
            if (PendingStorySync == null || _storySyncApplied || !SyncStoryEnabled) return;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null || gm.PlayMode != PlayMode.GameMode || gm.DataManager == null) return;
                ApplyStoryDataToLocalSave(gm, PendingStorySync);
                _storySyncApplied = true;
                // 重新载入当前槽位，让新同步的技能/装备/收集状态在运行时生效（RestoreSlotSession → RehydrateSkillsFromSave）
                RehydrateRuntimeSkills(gm);
            }
            catch (Exception ex)
            {
                CoopLog.W("[StorySync] 写入本地存档异常：" + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static void UnionInto(HashSet<string> set, string[] items)
        {
            if (items == null) return;
            for (int i = 0; i < items.Length; i++)
                if (!string.IsNullOrEmpty(items[i])) set.Add(items[i]);
        }

        /// <summary>
        /// 用内存中的 OutGameData 立即把技能/装备恢复到运行时（不读盘，避免 SaveOutGameData 异步写盘尚未完成时 LoadSlot 读到旧数据）。
        /// ResetForSlotChange 清空旧绑定 → RehydrateSkillsFromSave 按 PlayerSkills/EquippedSkills 重新绑定（投掷苦无/特殊苦无等）。
        /// </summary>
        private static void RehydrateRuntimeSkills(GameManager gm)
        {
            try
            {
                var machine = gm != null ? gm.PlayerStateMachine : null;
                if (machine == null) return;
                machine.ResetForSlotChange();
                machine.RehydrateSkillsFromSave();
                CoopLog.I("[StorySync] 已按同步后的解锁数据重新绑定技能（投掷苦无/特殊苦无等）到运行时");
            }
            catch (Exception ex)
            {
                CoopLog.W("[StorySync] 重新绑定运行时技能异常：" + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private void ApplyStoryDataToLocalSave(GameManager gm, StorySyncMsg msg)
        {
            var dm = gm.DataManager;
            var hostKeys = new HashSet<string>();
            if (msg.PlayedKeys != null)
            {
                for (int i = 0; i < msg.PlayedKeys.Length; i++)
                {
                    string key = msg.PlayedKeys[i];
                    if (string.IsNullOrEmpty(key) || !key.EndsWith("_IsPlayed", StringComparison.Ordinal)) continue;
                    hostKeys.Add(key);
                }
            }
            var dict = new Dictionary<string, object>();
            // 以房主进度为准：已有但房主未播放的剧情记录全部置为 false（切到房主新存档时清掉客人旧存档残留记录）
            try
            {
                var field = typeof(DataManager).GetField("_currentInGameSaveData", BindingFlags.Instance | BindingFlags.NonPublic);
                var saveDict = field != null ? field.GetValue(dm) as IDictionary : null;
                if (saveDict != null)
                {
                    var existing = new List<string>();
                    foreach (DictionaryEntry kv in saveDict)
                    {
                        string k = kv.Key as string;
                        if (k != null && k.EndsWith("_IsPlayed", StringComparison.Ordinal)) existing.Add(k);
                    }
                    for (int i = 0; i < existing.Count; i++) dict[existing[i]] = hostKeys.Contains(existing[i]);
                }
            }
            catch (Exception) { }
            foreach (var k in hostKeys) dict[k] = true;
            if (dict.Count > 0) dm.SaveInGameDataPartial(dict);
            var og = dm.OutGameData;
            int unlockedSkills = 0;
            if (og != null)
            {
                og.SpawnPoint = new Vector3(msg.SpawnX, msg.SpawnY, msg.SpawnZ);
                // 只写入真正可加载的关卡场景名；绝不能把持久化引导场景 PersistableGameScene 当关卡场景保存/加载
                og.CurrentSceneName = AvatarStateUtil.IsValidGameplaySceneName(msg.Scene) ? msg.Scene : string.Empty;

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
                // 以房主当前存档进度为准整体替换（不再做并集），避免客人旧存档的收集/商店/重生点/区域残留串到房主新存档进度里
                og.UnlockedShopItemIds = new HashSet<string>(msg.UnlockedShopItems ?? Array.Empty<string>());
                og.CollectedItemIds = new HashSet<string>(msg.CollectedItems ?? Array.Empty<string>());
                og.CollectedHiddenIds = new HashSet<string>(msg.CollectedHidden ?? Array.Empty<string>());
                og.SeenTutorialStepIds = new HashSet<string>(msg.SeenTutorialSteps ?? Array.Empty<string>());
                og.UnlockedHubIDs = new HashSet<string>(msg.UnlockedHubs ?? Array.Empty<string>());
                og.EnteredZones = new List<string>(msg.EnteredZones ?? Array.Empty<string>());
                dm.SaveOutGameData();
                // 通知 UI/模型技能已变化：PlayerStaminaUI 等 HUD 会在收到 OutGameData 的 SkillChanged 事件后显示（否则客人端体力条不出现）
                try { og.OnEvent(ModelEventType.SkillChanged); } catch (Exception ex) { CoopLog.W("[StorySync] 触发 SkillChanged 事件异常：" + ex.Message); }
            }
            string throwState = ((msg.SkillMask & (1 << (int)PlayerSkillType.NormalShuriken)) != 0) ? "含投掷苦无" : "不含投掷苦无";
            CoopLog.I($"[StorySync] 已将房主已过的剧情记录写入客人本地存档：{dict.Count} 条；重生点设为 ({msg.SpawnX:0.0},{msg.SpawnY:0.0})；同步能力：已解锁技能 {unlockedSkills} 个（技能掩码 0x{msg.SkillMask:X4}，{throwState}），装备槽 {msg.EquippedSkills.Length}");
        }

        /// <summary>客人端场景同步：本地场景与房主不一致时，调用游戏原生 MoveScene 切到房主的关卡场景。</summary>
        public void TrySyncScene()
        {
            if (_joinSyncCompleted) return;
            if (!AvatarStateUtil.IsValidGameplaySceneName(_hostSceneName)) return;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null || gm.PlayMode != PlayMode.GameMode) return; // 等客人进入游戏模式后再切场景
                if (string.IsNullOrEmpty(gm.PlayerStateMachine != null ? gm.PlayerStateMachine.gameObject.name : null)) return;
                if (Time.unscaledTime < _nextSceneSyncTry) return;

                if (IsHostSceneLoaded())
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
                if (PendingStorySync != null && SyncStoryEnabled && !_storySyncApplied)
                {
                    try
                    {
                        ApplyStoryDataToLocalSave(gm, PendingStorySync);
                        _storySyncApplied = true;
                        RehydrateRuntimeSkills(gm); // 按内存中的同步数据立即重绑技能
                    }
                    catch (Exception ex) { CoopLog.W("[StorySync] 切场景前写入剧情数据异常：" + ex.Message); }
                }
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

        private bool IsGuestInHostScene(GameManager gm)
        {
            try
            {
                if (IsHostSceneLoaded()) return true;
                if (TryGetCurrentSceneName(gm, out var local) && string.Equals(local, _hostSceneName, StringComparison.Ordinal)) return true;
                var active = SceneManager.GetActiveScene();
                if (active.IsValid() && string.Equals(active.name, _hostSceneName, StringComparison.Ordinal)) return true;
            }
            catch (Exception) { }
            return false;
        }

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
                if (gm == null || gm.PlayMode != PlayMode.GameMode || gm.PlayerStateMachine == null) return;
                if (_joinSyncCompleted || IsRejoin) return;
                if (string.IsNullOrEmpty(_hostSceneName)) return;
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
                if (!found) return;
                if (Time.unscaledTime < _nextTeleportAllowed) return;

                var machine = gm.PlayerStateMachine;
                Vector3 cur = machine.transform.position;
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

        public void OnEntitySpawn(EntitySpawnMsg msg) { EntitySyncRuntime.OnGuestSpawn(msg); }
        public void OnEntityDespawn(EntityDespawnMsg msg) { EntitySyncRuntime.OnGuestDespawn(msg); }
        public void OnLoadingState(string sceneId, byte progress) { }

        public void OnBeginLoad(BeginLoadMsg msg)
        {
            string sceneId = msg != null ? msg.SceneId : string.Empty;
            OnBeginLoadCallback?.Invoke(sceneId);
            if (SyncStoryEnabled && !IsRejoin)
            {
                // 先等房主本轮的 StorySync（含新存档进度/场景）到达后再进入，不能先加载客人旧存档/复用上一轮数据
                _pendingNewRoundScene = sceneId ?? string.Empty;
                _pendingNewRoundDeadline = Time.unscaledTime + 12f;
                CoopLog.I($"[StorySync] 收到 BeginLoad（场景 {sceneId}），等待房主剧情/存档同步后再进入游戏");
                TryEnterPendingNewRound();
                return;
            }
            AutoEnterGame(sceneId);
        }

        /// <summary>反射读取公开/私有字段或属性（兼容 Unity 序列化字段与 Eflatun SceneReference.Name 属性）。</summary>
        private static object GetMemberValue(object obj, string name)
        {
            if (obj == null) return null;
            try
            {
                var t = obj.GetType();
                var f = t.GetField(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                if (f != null) return f.GetValue(obj);
                var p = t.GetProperty(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                return p != null ? p.GetValue(obj) : null;
            }
            catch (Exception) { return null; }
        }

        private static string ResolveConfiguredSceneName(GameManager gm, string fieldName)
        {
            try
            {
                var gsm = gm != null ? gm.GameSettingManager : null;
                if (gsm == null) return string.Empty;
                object data = GetMemberValue(gsm, fieldName);
                if (data == null) return string.Empty;
                object sceneRef = GetMemberValue(data, "SceneReference");
                if (sceneRef == null) return string.Empty;
                string name = GetMemberValue(sceneRef, "Name") as string;
                return AvatarStateUtil.IsValidGameplaySceneName(name) ? name : string.Empty;
            }
            catch (Exception) { return string.Empty; }
        }

        private static bool IsAtMainMenu(GameManager gm)
        {
            if (gm == null) return false;
            if (gm.PlayMode == PlayMode.MenuMode) return true;
            try
            {
                var gsm = gm.GameSettingManager;
                object menuObj = GetMemberValue(gsm, "MainMenuScene");
                object sceneRef = GetMemberValue(menuObj, "SceneReference");
                string menuScene = GetMemberValue(sceneRef, "Name") as string;
                if (!string.IsNullOrEmpty(menuScene))
                {
                    var sc = SceneManager.GetSceneByName(menuScene);
                    if (sc.IsValid() && sc.isLoaded) return true;
                }
            }
            catch (Exception) { }
            // 标题页玩家对象通常不存在或未激活：也视为已在主菜单（避免反射字段差异导致永远进不去）
            try
            {
                if (gm.PlayerStateMachine == null) return true;
            }
            catch (Exception) { }
            return false;
        }

        private void TryEnterPendingNewRound()
        {
            if (string.IsNullOrEmpty(_pendingNewRoundScene)) return;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null) return;
                bool atMenu = IsAtMainMenu(gm);
                bool expired = Time.unscaledTime >= _pendingNewRoundDeadline;
                // 剧情同步开启时必须等本轮 StorySync 到达后再进入（不能提前加载客人旧存档）；仅超时兜底
                if (SyncStoryEnabled && PendingStorySync == null && !expired) return;
                if (!atMenu && !(expired && gm.PlayMode != PlayMode.GameMode)) return;
                string target = _pendingNewRoundScene;
                _pendingNewRoundScene = null;
                _pendingNewRoundDeadline = 0f;
                if (gm.PlayMode == PlayMode.GameMode) return; // 仍停留在旧存档游戏中：等自动退出标题后重试
                CoopLog.I($"[Session] 客人已回到标题页，按房主本轮同步直接进入游戏（场景 {target}）");
                AutoEnterGame(target);
            }
            catch (Exception ex) { CoopLog.W("[Session] 进入新一轮游戏异常：" + ex.Message); }
        }

        /// <summary>客人联机专用临时存档槽位（隐藏槽位，不占用菜单 0–3 号存档，也不会覆盖客人本地已有存档）。</summary>
        public const int GuestTempSaveSlot = 99;

        /// <summary>删除客人联机临时存档（退出存档/离开房间/被踢/房主关闭时调用）。</summary>
        public static void DeleteGuestTempSave()
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null || gm.DataManager == null) return;
                bool existed = false;
                try { existed = gm.DataManager.HasSaveDataFile(GuestTempSaveSlot); } catch (Exception) { }
                gm.DataManager.DeleteSaveDataFile(GuestTempSaveSlot);
                if (existed) CoopLog.I($"[Session] 已删除客人联机临时存档 #{GuestTempSaveSlot}");
            }
            catch (Exception ex) { CoopLog.W("[Session] 删除客人临时存档异常：" + ex.Message); }
        }

        /// <summary>
        /// 房主开始游戏后，客人自动进入游戏：每次都用全新临时存档槽位 #99，由房主 StorySync 写入进度/解锁数据后直接进入房主场景；
        /// 客人自己的 0–3 号本地存档不会被读取或覆盖，退出时删除临时存档。
        /// </summary>
        private static bool CopyUserSaveToTempSlot(GameManager gm, int sourceSlot)
        {
            try
            {
                if (gm == null || gm.DataManager == null) return false;
                gm.DataManager.DeleteSaveDataFile(GuestTempSaveSlot);
                string root = Application.persistentDataPath;
                string src = Path.Combine(root, SavePaths.SlotFile(sourceSlot));
                string dst = Path.Combine(root, SavePaths.SlotFile(GuestTempSaveSlot));
                if (!File.Exists(src)) return false;
                string dir = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.Copy(src, dst, true);
                try
                {
                    string folder = SavePaths.AbsoluteSaveFolder;
                    if (Directory.Exists(folder))
                    {
                        string prefix = "GameSaveData" + sourceSlot;
                        foreach (var f in Directory.GetFiles(folder, prefix + "_Zone_*"))
                        {
                            string name = Path.GetFileName(f);
                            string newName = "GameSaveData" + GuestTempSaveSlot + name.Substring(prefix.Length);
                            File.Copy(f, Path.Combine(folder, newName), true);
                        }
                    }
                }
                catch (Exception) { }
                return true;
            }
            catch (Exception ex)
            {
                CoopLog.W("[StorySync] 复制客人本地存档到临时存档失败：" + ex.Message);
                return false;
            }
        }

        public void AutoEnterGame(string hostSceneId)
        {
            AutoEnterAttempted = true;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null) { LastAutoEnterInfo = "GameManager 未就绪"; return; }
                if (gm.PlayMode == PlayMode.GameMode) { LastAutoEnterInfo = "已在游戏中"; CoopLog.I("[NetGame] 客人已在游戏中，忽略自动进入"); return; }

                string targetScene = PendingStorySync != null && AvatarStateUtil.IsValidGameplaySceneName(PendingStorySync.Scene) ? PendingStorySync.Scene
                    : (AvatarStateUtil.IsValidGameplaySceneName(_hostSceneName) ? _hostSceneName
                    : (AvatarStateUtil.IsValidGameplaySceneName(hostSceneId) ? hostSceneId : string.Empty));
                if (string.IsNullOrEmpty(targetScene)) targetScene = ResolveConfiguredSceneName(gm, "FirstGameScene");
                if (string.IsNullOrEmpty(targetScene))
                {
                    LastAutoEnterInfo = "自动进入异常：无法解析房主关卡场景名";
                    CoopLog.W("[StorySync] 无法解析房主场景名且 FirstGameScene 为空，取消进入");
                    return;
                }

                // 每次加入/开局都重建临时存档：先删除上一次残留的临时存档
                bool storyApplied = false;
                if (PendingStorySync != null && SyncStoryEnabled)
                {
                    try { gm.DataManager.DeleteSaveDataFile(GuestTempSaveSlot); } catch (Exception) { }
                    gm.LoadSlot(GuestTempSaveSlot);
                    ApplyStoryDataToLocalSave(gm, PendingStorySync);
                    _storySyncApplied = true;
                    storyApplied = true;
                }
                else
                {
                    // 关闭“剧情与房主同步”：不写入房主进度，复制客人自己最新的本地存档到临时槽位（保留自己的进度/能力），仍不修改原存档
                    int ownSlot = -1;
                    for (int i = 0; i < 4; i++) { if (gm.DataManager != null && gm.DataManager.HasSaveDataFile(i)) { ownSlot = i; break; } }
                    bool copied = ownSlot >= 0 && CopyUserSaveToTempSlot(gm, ownSlot);
                    if (!copied) { try { gm.DataManager.DeleteSaveDataFile(GuestTempSaveSlot); } catch (Exception) { } }
                    gm.LoadSlot(GuestTempSaveSlot);
                    CoopLog.I($"[StorySync] 关闭剧情同步：{(copied ? $"已复制客人本地存档 #{ownSlot} 到临时存档 #{GuestTempSaveSlot}（保留自己进度，不写入房主数据）" : "未找到客人本地存档，使用全新临时存档")}");
                }
                var og = gm.DataManager != null ? gm.DataManager.OutGameData : null;
                if (og != null && (!storyApplied || !AvatarStateUtil.IsValidGameplaySceneName(og.CurrentSceneName)))
                {
                    og.CurrentSceneName = targetScene;
                    try { gm.DataManager.SaveOutGameData(); } catch (Exception) { }
                }
                // 立即用内存里已同步的解锁数据重绑技能（不要立刻 LoadSlot：SaveOutGameData 是异步写盘，立刻读盘会读回旧数据）
                RehydrateRuntimeSkills(gm);
                _lastRequestedHostScene = targetScene;
                _hostSceneName = targetScene;
                try { Singleton<BGMManager>.Instance.BeginLoadRestore(gm.DataManager.OutGameData); } catch (Exception) { }
                LastAutoEnterInfo = $"临时存档 #{GuestTempSaveSlot} 进入房主场景 {targetScene}";
                CoopLog.I($"[StorySync] 客人使用临时存档 #{GuestTempSaveSlot}（每次加入重建，退出时删除，不覆盖本地存档）：进入房主场景 {targetScene}（剧情同步={(storyApplied ? "已应用" : "关闭/无数据")}）");
                gm.MoveScene(targetScene, skipTransition: false, isLoad: true);
            }
            catch (Exception ex)
            {
                LastAutoEnterInfo = "自动进入异常：" + ex.GetType().Name + ": " + ex.Message;
                CoopLog.E("[NetGame] 客人自动进入游戏失败：" + ex);
            }
        }

        /// <summary>召集/前往 BOSS 战：把客人本地角色传送到房主世界里的同一位置。</summary>
        public bool TeleportLocalPlayerTo(float x, float y)
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null || gm.PlayerStateMachine == null) return false;
                var cur = gm.PlayerStateMachine.transform.position;
                if (!CoopWorldQuery.TeleportLocalPlayerSafe(gm.PlayerStateMachine, new Vector3(x, y, cur.z), out var why))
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
            OnSessionEndedCallback?.Invoke(reason, message ?? string.Empty);
        }

        public void Dispose()
        {
            _sampler?.Dispose();
            _sampler = null;
            _samplerOwner = null;
            CoopRemotePlayerView.Destroy();
        }
    }
}
