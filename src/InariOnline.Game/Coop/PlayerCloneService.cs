using System;
using System.Collections.Generic;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using InariOnline.Game.Input;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    public sealed class CloneHandle
    {
        public byte PlayerId;
        public GameObject Root;
        public PlayerStateMachine Machine;
        public PlayerInputController Input;
        public RemoteInputApplier Applier;          // 仅本地克隆实验（原生模拟）使用；网络客人代理为 null
        public bool IsProxy => Applier == null && Smoother != null;
        public SpriteRenderer Sprite;
        public CustomAnimator Animator;
        public RemoteAvatarSmoother Smoother;
        public int LastState = -1;
        public int LastClimbMode = -1;
        public int LastActionSeq = -1;
        public AvatarStateMsg LastAvatar;
        public uint SceneHash;
        public byte AvatarFlags;
        public bool HasAvatarState;
        public bool Visible;
        public long AvatarStatesApplied;
    }

    /// <summary>
    /// 房主侧“客人角色”管理：
    /// 1) SpawnProxy/SpawnProxyAt：网络客人使用的纯显示代理（玩家本地完整模拟自己的角色，房主按客人上报的权威
    ///    AvatarStateMsg 平滑插值位置并驱动动画；与客人端房主镜像同一套 AvatarProxyUtil + PlayerAvatarAnimator）；
    /// 2) Spawn/SpawnAt/ApplyInput：本地调试用原生输入克隆实验（RemoteInputApplier 注入）。
    /// </summary>
    public static class PlayerCloneService
    {
        private static readonly List<CloneHandle> _clones = new List<CloneHandle>();
        private static readonly Dictionary<byte, AvatarStateMsg> _pendingAvatar = new Dictionary<byte, AvatarStateMsg>();
        public static IReadOnlyList<CloneHandle> Clones => _clones;

        public static CloneHandle Find(byte playerId)
        {
            for (int i = 0; i < _clones.Count; i++) if (_clones[i].PlayerId == playerId) return _clones[i];
            return null;
        }

        public static bool EnsureHostRegistered()
        {
            if (CoopRuntime.Players.HostEntity != null) return true;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                var entity = gm != null && gm.PlayerStateMachine != null ? gm.PlayerStateMachine.Entity : null;
                if (entity == null) return false;
                CoopRuntime.Players.RegisterHost(entity);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // ------------------------------------------------------------------ 原生输入克隆（本地实验）

        /// <summary>在房主当前主角附近生成一个可被网络输入驱动的客人角色克隆。playerId 取 1..3。</summary>
        public static CloneHandle Spawn(byte playerId, Vector3 offset, out string error)
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                var host = gm != null ? gm.PlayerStateMachine : null;
                if (host == null || host.gameObject == null) { error = "房主玩家尚未就绪（不在游戏场景中）"; return null; }
                return SpawnCore(playerId, host.transform.position + offset, out error);
            }
            catch (Exception ex) { error = ex.Message; return null; }
        }

        public static CloneHandle SpawnAt(byte playerId, Vector3 worldPos, out string error)
        {
            return SpawnCore(playerId, worldPos, out error);
        }

        private static CloneHandle SpawnCore(byte playerId, Vector3 worldPos, out string error)
        {
            error = null;
            if (playerId == 0 || playerId > 3) { error = "playerId must be 1..3"; return null; }
            if (Find(playerId) != null) { error = $"clone for P{playerId} already exists"; return null; }
            try
            {
                var gm = Singleton<GameManager>.Instance;
                var host = gm != null ? gm.PlayerStateMachine : null;
                if (host == null || host.gameObject == null) { error = "房主玩家尚未就绪（不在游戏场景中）"; return null; }
                EnsureHostRegistered();

                var root = UnityEngine.Object.Instantiate(host.gameObject, worldPos, host.transform.rotation);
                root.name = $"InariOnline_Clone_P{playerId}";
                root.SetActive(true);

                var input = root.GetComponent<PlayerInputController>();
                if (input == null)
                {
                    UnityEngine.Object.Destroy(root);
                    error = "克隆体缺少 PlayerInputController";
                    return null;
                }
                RemoteInputApplier.DisconnectFromGlobalInput(input);

                foreach (var cam in root.GetComponentsInChildren<Camera>(true)) cam.enabled = false;
                foreach (var listener in root.GetComponentsInChildren<AudioListener>(true)) listener.enabled = false;
                foreach (var mb in root.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (mb == null) continue;
                    var full = mb.GetType().FullName ?? mb.GetType().Name;
                    if (full.IndexOf("Cinemachine", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        full.IndexOf("CameraFollow", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        full.IndexOf("CameraShake", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        mb.enabled = false;
                    }
                }

                var machine = root.GetComponent<PlayerStateMachine>();
                if (machine == null)
                {
                    UnityEngine.Object.Destroy(root);
                    error = "克隆体缺少 PlayerStateMachine";
                    return null;
                }

                var handle = new CloneHandle
                {
                    PlayerId = playerId,
                    Root = root,
                    Machine = machine,
                    Input = input,
                    Applier = new RemoteInputApplier(input)
                };
                handle.Applier.Apply(default(InputSample));
                _clones.Add(handle);
                CoopRuntime.Players.Register(machine.Entity, new PlayerId(playerId));
                CoopLog.I($"[Clone] 已生成客人克隆 P{playerId}：pos={root.transform.position} entityId={CoopRuntime.EntityIds.GetId(machine.Entity)}");
                return handle;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                CoopLog.E("[Clone] 生成失败：" + ex);
                return null;
            }
        }

        public static void ApplyInput(byte playerId, in InputSample sample)
        {
            var h = Find(playerId);
            if (h == null || h.Applier == null) return;
            try { h.Applier.Apply(in sample); }
            catch (Exception ex)
            {
                CoopLog.W($"[Clone] 注入 P{playerId} 输入异常：{ex.GetType().Name}: {ex.Message}");
            }
        }

        // ------------------------------------------------------------------ 网络客人显示代理（权威姿态复制）

        public static CloneHandle SpawnProxy(byte playerId, Vector3 offset, out string error)
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                var host = gm != null ? gm.PlayerStateMachine : null;
                if (host == null || host.gameObject == null) { error = "房主玩家尚未就绪（不在游戏场景中）"; return null; }
                return SpawnProxyCore(playerId, host.transform.position + offset, out error);
            }
            catch (Exception ex) { error = ex.Message; return null; }
        }

        public static CloneHandle SpawnProxyAt(byte playerId, Vector3 worldPos, out string error)
        {
            return SpawnProxyCore(playerId, worldPos, out error);
        }

        private static CloneHandle SpawnProxyCore(byte playerId, Vector3 worldPos, out string error)
        {
            error = null;
            if (playerId == 0 || playerId > 3) { error = "playerId must be 1..3"; return null; }
            if (Find(playerId) != null) { error = $"clone for P{playerId} already exists"; return null; }
            try
            {
                var gm = Singleton<GameManager>.Instance;
                var host = gm != null ? gm.PlayerStateMachine : null;
                if (host == null || host.gameObject == null) { error = "房主玩家尚未就绪（不在游戏场景中）"; return null; }
                EnsureHostRegistered();

                var root = UnityEngine.Object.Instantiate(host.gameObject, worldPos, host.transform.rotation);
                root.name = $"InariOnline_Clone_P{playerId}";
                root.SetActive(true);

                // 关闭所有玩法逻辑/输入/碰撞/物理/相机，仅保留外观与动画
                var anim = AvatarProxyUtil.Prepare(root, out var sprite);
                var machine = root.GetComponent<PlayerStateMachine>();
                if (machine == null)
                {
                    UnityEngine.Object.Destroy(root);
                    error = "克隆体缺少 PlayerStateMachine";
                    return null;
                }

                var handle = new CloneHandle
                {
                    PlayerId = playerId,
                    Root = root,
                    Machine = machine,
                    Input = root.GetComponent<PlayerInputController>(),
                    Applier = null,
                    Sprite = sprite,
                    Animator = anim,
                    Smoother = new RemoteAvatarSmoother()
                };
                handle.Smoother.Reset(Time.unscaledTime, new Vector2(worldPos.x, worldPos.y));
                _clones.Add(handle);
                CoopRuntime.Players.Register(machine.Entity, new PlayerId(playerId));
                if (_pendingAvatar.TryGetValue(playerId, out var pending)) ApplyAvatarToHandle(handle, pending);
                else SetProxyVisible(handle, false);
                CoopLog.I($"[Clone] 已生成客人显示代理 P{playerId}：pos=({worldPos.x:0.0},{worldPos.y:0.0}) entityId={CoopRuntime.EntityIds.GetId(machine.Entity)}");
                return handle;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                CoopLog.E("[Clone] 生成代理失败：" + ex);
                return null;
            }
        }

        /// <summary>房主收到客人上报的权威姿态/动画状态：更新显示代理的位置插值缓冲与动画。</summary>
        public static void ApplyAvatarState(byte playerId, AvatarStateMsg msg)
        {
            if (msg == null) return;
            if (playerId == 0 || playerId > 3) return;
            _pendingAvatar[playerId] = msg;
            var h = Find(playerId);
            if (h == null || !h.IsProxy) return;
            if (h.AvatarStatesApplied == 0)
                CoopLog.I($"[Avatar] 收到客人 P{playerId} 的首个权威姿态：pos=({msg.PosX:0.0},{msg.PosY:0.0}) state={msg.State} sceneHash=0x{msg.SceneHash:x8}");
            ApplyAvatarToHandle(h, msg);
        }

        private static void ApplyAvatarToHandle(CloneHandle h, AvatarStateMsg msg)
        {
            try
            {
                h.LastAvatar = msg;
                h.SceneHash = msg.SceneHash;
                h.AvatarFlags = msg.Flags;
                h.HasAvatarState = true;
                h.AvatarStatesApplied++;
                h.Smoother.Push(Time.unscaledTime, new Vector2(msg.PosX, msg.PosY), 2.0f);
                if (h.Sprite != null) h.Sprite.flipX = msg.Facing == 0;
                int lastState = h.LastState;
                int lastClimb = h.LastClimbMode;
                int lastAction = h.LastActionSeq;
                PlayerAvatarAnimator.Apply(h.Animator, msg.State, msg.ClimbMode, msg.VelY, msg.ActionSeq, ref lastState, ref lastClimb, ref lastAction);
                h.LastState = lastState;
                h.LastClimbMode = lastClimb;
                h.LastActionSeq = lastAction;
                bool vis = (msg.Flags & AvatarStateUtil.FlagVisible) != 0 && msg.SceneHash != 0 &&
                           msg.SceneHash == AvatarStateUtil.GetLocalSceneHash(Singleton<GameManager>.Instance);
                SetProxyVisible(h, vis);
                if (vis && h.Root != null)
                {
                    Vector2 p = h.Smoother.Sample(Time.unscaledTime, 0.06f);
                    var t = h.Root.transform;
                    t.position = new Vector3(p.x, p.y, t.position.z);
                }
            }
            catch (Exception ex)
            {
                CoopLog.W($"[Clone] 应用 P{h.PlayerId} 姿态异常：{ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>每帧调用（房主 CoopHostGame.Tick）：更新所有显示代理的平滑位置与场景可见性。</summary>
        public static void TickProxies(float dt)
        {
            if (_clones.Count == 0) return;
            try
            {
                float now = Time.unscaledTime;
                uint hostHash = AvatarStateUtil.GetLocalSceneHash(Singleton<GameManager>.Instance);
                for (int i = _clones.Count - 1; i >= 0; i--)
                {
                    var h = _clones[i];
                    if (!h.IsProxy) continue;
                    if (h.Root == null)
                    {
                        // 场景卸载时克隆对象被销毁：移除失效句柄（客人再次上报时可重新生成）
                        _clones.RemoveAt(i);
                        continue;
                    }
                    bool vis = h.HasAvatarState && (h.AvatarFlags & AvatarStateUtil.FlagVisible) != 0 &&
                               hostHash != 0 && h.SceneHash == hostHash;
                    if (vis && CoopWorldQuery.IsLocalCutsceneActive()) vis = false; // 过场期间隐藏客人代理，避免多余错位模型
                    SetProxyVisible(h, vis);
                    if (vis)
                    {
                        Vector2 p = h.Smoother.Sample(now, 0.06f);
                        var t = h.Root.transform;
                        t.position = new Vector3(p.x, p.y, t.position.z);
                    }
                }
            }
            catch (Exception ex)
            {
                CoopLog.W("[Clone] TickProxies 异常：" + ex.Message);
            }
        }

        private static void SetProxyVisible(CloneHandle h, bool visible)
        {
            h.Visible = visible;
            try
            {
                if (h.Root != null && h.Root.activeSelf != visible) h.Root.SetActive(visible);
            }
            catch (Exception) { }
        }

        /// <summary>按回执设置实际落点。新的姿态将决定代理在哪个场景显示。</summary>
        public static void ApplyGatherLanding(byte playerId, Vector2 position)
        {
            ForgetAvatarState(playerId);
            var h = Find(playerId);
            if (h == null || !h.IsProxy || h.Root == null) return;
            h.LastAvatar = null;
            h.HasAvatarState = false;
            SetProxyVisible(h, false);
            h.Smoother.Reset(Time.unscaledTime, position);
            var t = h.Root.transform;
            t.position = new Vector3(position.x, position.y, t.position.z);
        }

        public static void ForgetAvatarState(byte playerId)
        {
            _pendingAvatar.Remove(playerId);
        }

        public static void ForgetAllAvatarStates()
        {
            _pendingAvatar.Clear();
        }

        public static void Despawn(byte playerId)
        {
            for (int i = _clones.Count - 1; i >= 0; i--)
            {
                if (_clones[i].PlayerId != playerId) continue;
                var h = _clones[i];
                _clones.RemoveAt(i);
                try { if (h.Root != null) UnityEngine.Object.Destroy(h.Root); } catch (Exception) { }
                CoopLog.I($"[Clone] 已移除客人克隆 P{playerId}");
            }
        }

        public static void DespawnAll()
        {
            for (int i = _clones.Count - 1; i >= 0; i--)
            {
                var h = _clones[i];
                try
                {
                    if (h.Root != null) UnityEngine.Object.Destroy(h.Root);
                }
                catch (Exception ex)
                {
                    CoopLog.W("[Clone] 销毁克隆体异常：" + ex.Message);
                }
            }
            _clones.Clear();
            _pendingAvatar.Clear();
        }
    }
}
