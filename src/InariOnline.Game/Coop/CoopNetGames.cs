using System;
using System.Collections.Generic;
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
    public sealed class CoopHostGame : IHostGame
    {
        private readonly HashSet<byte> _joined = new HashSet<byte>();
        private readonly HashSet<byte> _spawned = new HashSet<byte>();
        private readonly Dictionary<byte, Vector3> _lastPos = new Dictionary<byte, Vector3>();
        private readonly Dictionary<byte, Vector3> _lastVel = new Dictionary<byte, Vector3>();
        private float _lastCollectTime = -1f;
        private string _sceneName = string.Empty;
        public SessionRules Rules { get; private set; } = new SessionRules();
        public long InputsApplied { get; private set; }
        public int SpawnedClones => _spawned.Count;

        public void OnPlayerJoined(byte playerId)
        {
            _joined.Add(playerId);
            CoopLog.I($"[NetGame] 客人 P{playerId} 通过会话校验加入房间");
        }

        public void OnPlayerLeft(byte playerId, DisconnectReasonCode reason)
        {
            _joined.Remove(playerId);
            if (_spawned.Remove(playerId))
            {
                _lastPos.Remove(playerId);
                _lastVel.Remove(playerId);
                PlayerCloneService.Despawn(playerId);
                CoopLog.I($"[NetGame] 客人 P{playerId} 离开（{reason}），已移除克隆角色");
            }
        }

        public void ApplyInput(byte playerId, in InputSample sample)
        {
            if (!_spawned.Contains(playerId)) return;
            PlayerCloneService.ApplyInput(playerId, in sample);
            InputsApplied++;
        }

        public void Tick(float dt)
        {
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
                    if (_spawned.Contains(h.PlayerId) && h.Machine != null) dst.Add(MakePlayer(h.PlayerId, h.Machine, dt));
                }
            }
            catch (Exception ex)
            {
                CoopLog.W("[NetGame] CollectPlayers 异常：" + ex.Message);
            }
        }

        private PlayerSnapshot MakePlayer(byte playerId, PlayerStateMachine machine, float dt)
        {
            Vector3 pos = machine.transform.position;
            if (!_lastPos.TryGetValue(playerId, out var prev)) prev = pos;
            Vector3 vel = dt > 0f ? (pos - prev) / dt : Vector3.zero;
            _lastPos[playerId] = pos;
            _lastVel[playerId] = vel;
            int facing = 1;
            try { facing = machine.GetFaceDirection(); } catch (Exception) { }
            byte state = 0;
            try { state = (byte)(int)machine.CurrentStateType; } catch (Exception) { }
            return new PlayerSnapshot
            {
                PlayerId = playerId,
                Flags = 1,
                PosX = pos.x,
                PosY = pos.y,
                VelX = vel.x,
                VelY = vel.y,
                Facing = (byte)(facing < 0 ? 0 : 1),
                State = state,
                Hp = 100,
                Stamina = 100
            };
        }

        public void CollectEntities(List<EntitySnapshot> dst, int maxEntities)
        {
            // M6：敌人/Boss/投射物/机关同步在此接入
        }

        public byte[] BuildBaseline()
        {
            try { _sceneName = SceneManager.GetActiveScene().name; } catch (Exception) { _sceneName = string.Empty; }
            return Encoding.UTF8.GetBytes(_sceneName ?? string.Empty);
        }

        public void OnSessionStarted(SessionRules rules)
        {
            Rules = rules ?? new SessionRules();
            CoopRuntime.Rules = Rules;
            _lastCollectTime = -1f;
            foreach (var p in _joined)
            {
                if (_spawned.Contains(p)) continue;
                var offset = new Vector3(1.5f * p, 0f, 0f);
                var h = PlayerCloneService.Spawn(p, offset, out var error);
                if (h != null) _spawned.Add(p);
                else CoopLog.W($"[NetGame] 为客人 P{p} 生成克隆角色失败：{error}");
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
        public Snapshot LastSnapshot { get; private set; }
        public byte[] LastBaseline { get; private set; }
        public long SnapshotsReceived { get; private set; }
        public long EventsReceived { get; private set; }
        public bool AutoEnterAttempted { get; private set; }
        public string LastAutoEnterInfo { get; private set; } = string.Empty;
        public Action<string> OnBeginLoadCallback;
        public Action<string> OnSessionEndedCallback;

        public void OnSessionStarted(byte localPlayerId, SessionRules rules)
        {
            CoopRuntime.Rules = rules;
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
            SnapshotsReceived++;
        }

        public void ApplyBaseline(byte[] baseline)
        {
            LastBaseline = baseline;
        }

        public void OnEvent(GameEventMsg ev)
        {
            EventsReceived++;
        }

        public void OnEntitySpawn(EntitySpawnMsg msg) { }
        public void OnEntityDespawn(EntityDespawnMsg msg) { }
        public void OnLoadingState(string sceneId, byte progress) { }

        public void OnBeginLoad(BeginLoadMsg msg)
        {
            OnBeginLoadCallback?.Invoke(msg != null ? msg.SceneId : string.Empty);
            AutoEnterGame(msg != null ? msg.SceneId : string.Empty);
        }

        /// <summary>房主开始游戏后，客人自动进入游戏：优先续玩本地已有存档；没有存档则开始新游戏（创建 0 号存档）。</summary>
        public void AutoEnterGame(string hostSceneId)
        {
            AutoEnterAttempted = true;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null) { LastAutoEnterInfo = "GameManager 未就绪"; return; }
                if (gm.PlayMode == PlayMode.GameMode) { LastAutoEnterInfo = "已在游戏中"; CoopLog.I("[NetGame] 客人已在游戏中，忽略自动进入"); return; }

                int slot = -1;
                for (int i = 0; i < 4; i++)
                {
                    if (gm.DataManager != null && gm.DataManager.HasSaveDataFile(i)) { slot = i; break; }
                }
                if (slot >= 0)
                {
                    LastAutoEnterInfo = $"续玩本地存档 {slot}";
                    CoopLog.I($"[NetGame] 房主已开始游戏（场景 {hostSceneId}），客人自动续玩本地存档 #{slot}");
                    gm.MainMenu2MoveScene(slot);
                }
                else
                {
                    LastAutoEnterInfo = "开始新游戏（0 号存档）";
                    CoopLog.I($"[NetGame] 房主已开始游戏（场景 {hostSceneId}），客人无本地存档，自动开始新游戏");
                    EventBus.Publish(new DHUtil.Scenario.GameStartScenarioEvent(0, DifficultyLevel.Normal));
                }
            }
            catch (Exception ex)
            {
                LastAutoEnterInfo = "自动进入异常：" + ex.GetType().Name + ": " + ex.Message;
                CoopLog.E("[NetGame] 客人自动进入游戏失败：" + ex);
            }
        }

        public void OnSessionEnded(DisconnectReasonCode reason, string message)
        {
            OnSessionEndedCallback?.Invoke(message);
        }

        public void Dispose()
        {
            _sampler?.Dispose();
            _sampler = null;
            _samplerOwner = null;
        }
    }
}
