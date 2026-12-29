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
        public RemoteInputApplier Applier;
    }

    /// <summary>
    /// 房主侧“客人角色克隆”实验/实现（E1/E2）：
    /// 克隆房主的 PlayerStateMachine 对象 → 关闭克隆体上的相机/音频监听/Cinemachine 等全局组件 →
    /// 断开克隆体输入控制器与全局 InputManager 的订阅 → 用 RemoteInputApplier 注入网络输入。
    /// 注意：游戏内大量代码硬编码 Singleton&lt;GameManager&gt;.Instance.PlayerStateMachine（苦无组件、弱点上限等），
    /// 这些访问点还需要逐个改为“按角色解析”；本服务先提供可运行的克隆与输入注入，供实机验证与后续适配。
    /// 仅在会话（Host）或显式调试命令下调用；默认单机不创建任何克隆。
    /// </summary>
    public static class PlayerCloneService
    {
        private static readonly List<CloneHandle> _clones = new List<CloneHandle>();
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

        /// <summary>在指定世界坐标生成客人克隆（断线重连恢复时尽量回到客人断线前的位置）。</summary>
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

                // 1) 断开克隆体的输入控制器与全局 InputManager 的事件订阅（之后由 RemoteInputApplier 注入）
                var input = root.GetComponent<PlayerInputController>();
                if (input == null)
                {
                    UnityEngine.Object.Destroy(root);
                    error = "克隆体缺少 PlayerInputController";
                    return null;
                }
                RemoteInputApplier.DisconnectFromGlobalInput(input);

                // 2) 关闭克隆体上的相机、音频监听与 Cinemachine 等“全局唯一”组件，避免抢主机焦点
                foreach (var cam in root.GetComponentsInChildren<Camera>(true))
                {
                    cam.enabled = false;
                }
                foreach (var listener in root.GetComponentsInChildren<AudioListener>(true))
                {
                    listener.enabled = false;
                }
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
                handle.Applier.Apply(default(InputSample)); // 归零移动/按键状态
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
            if (h == null) return;
            try { h.Applier.Apply(in sample); }
            catch (Exception ex)
            {
                CoopLog.W($"[Clone] 注入 P{playerId} 输入异常：{ex.GetType().Name}: {ex.Message}");
            }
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
        }
    }
}
