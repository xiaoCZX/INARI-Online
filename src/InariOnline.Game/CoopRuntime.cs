using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using UnityEngine;

namespace InariOnline.Game
{
    public enum CoopNetRole
    {
        Offline = 0,
        Host = 1,
        Guest = 2
    }

    /// <summary>游戏侧联机运行时状态。角色为 Offline 时所有补丁必须原样放行，保证单机行为不变。</summary>
    public static class CoopRuntime
    {
        public static CoopNetRole Role = CoopNetRole.Offline;
        public static readonly MarkOwnershipTracker Marks = new MarkOwnershipTracker();
        public static readonly KunaiRegistry Kunai = new KunaiRegistry();
        public static readonly PlayerRegistry Players = new PlayerRegistry();
        public static readonly EntityIdMap EntityIds = new EntityIdMap();
        public static SessionRules Rules;
        /// <summary>当前参与联机的玩家数（含房主；房主端在玩家加入/离开时更新，用于联机平衡按实际人数计算增幅）。</summary>
        public static int PlayerCount = 1;

        /// <summary>房主会话中才执行“记号归属/引爆资格”等权威判定；客人不本地结算。</summary>
        public static bool AuthoritativeMarkRules => Role == CoopNetRole.Host;

        public static bool InSession => Role == CoopNetRole.Host || (Role == CoopNetRole.Guest && Coop.CoopGuestSave.HasActiveSave);

        public static void ResetSession()
        {
            try { Coop.EntitySyncRuntime.Clear(); } catch (Exception) { }
            try { Coop.CoopBalanceRuntime.RestoreAll(); } catch (Exception) { }
            Marks.Clear();
            Kunai.Clear();
            Players.Clear();
            EntityIds.Clear();
            Role = CoopNetRole.Offline;
            PlayerCount = 1;
        }
    }

    /// <summary>稳定的运行时实体编号（uint，从 1 开始）。只在本进程内有效，联机时由房主 registry 统一分配。</summary>
    public sealed class EntityIdMap
    {
        private sealed class Box { public uint Id; }
        private readonly ConditionalWeakTable<object, Box> _ids = new ConditionalWeakTable<object, Box>();
        private readonly object _gate = new object();
        private uint _next = 1;

        public uint GetId(object target)
        {
            if (target == null) return 0;
            lock (_gate)
            {
                return _ids.GetValue(target, _ => new Box { Id = _next++ }).Id;
            }
        }

        public bool TryGetId(object target, out uint id)
        {
            id = 0;
            if (target == null) return false;
            if (_ids.TryGetValue(target, out var box)) { id = box.Id; return true; }
            return false;
        }

        public void Clear()
        {
            lock (_gate)
            {
                _ids.Clear();
                _next = 1;
            }
        }
    }

    /// <summary>玩家实体 → 房间玩家编号（0=房主，1=客人1…）。克隆出来的客人角色在创建时登记。</summary>
    public sealed class PlayerRegistry
    {
        private sealed class Box { public MarkOwner Owner; }
        private readonly ConditionalWeakTable<PlayerInGameEntity, Box> _map = new ConditionalWeakTable<PlayerInGameEntity, Box>();
        private readonly Dictionary<PlayerId, uint> _connections = new Dictionary<PlayerId, uint>();
        private readonly object _gate = new object();
        public PlayerInGameEntity HostEntity { get; private set; }

        public void RegisterHost(PlayerInGameEntity entity)
        {
            if (entity == null) return;
            HostEntity = entity;
            Register(entity, PlayerId.Host);
        }

        public void Register(PlayerInGameEntity entity, PlayerId id)
        {
            if (entity == null) return;
            lock (_gate)
            {
                _map.Remove(entity);
                _connections.TryGetValue(id, out var connection);
                _map.Add(entity, new Box { Owner = new MarkOwner(id, connection) });
            }
        }

        public void BindConnection(PlayerId id, uint connection) => _connections[id] = connection;

        public void UnbindConnection(PlayerId id) => _connections.Remove(id);

        public bool IsCurrent(MarkOwner owner) => owner.Player.IsHost ||
            (_connections.TryGetValue(owner.Player, out uint current) && current == owner.Connection);

        public bool TryResolveOwner(PlayerInGameEntity entity, out MarkOwner owner)
        {
            owner = default;
            if (entity == null) return false;
            if (entity == HostEntity)
            {
                owner = new MarkOwner(PlayerId.Host, 0);
                return true;
            }
            if (!_map.TryGetValue(entity, out var box) || box.Owner.Player.IsHost || !IsCurrent(box.Owner)) return false;
            owner = box.Owner;
            return true;
        }

        public bool TryResolve(PlayerInGameEntity entity, out PlayerId id)
        {
            if (entity != null && _map.TryGetValue(entity, out var box)) { id = box.Owner.Player; return true; }
            id = default;
            return false;
        }

        public void Clear()
        {
            lock (_gate) _map.Clear();
            _connections.Clear();
            HostEntity = null;
        }
    }

    /// <summary>日志出口：由 Mod 层注入 BepInEx 日志，Game 层不直接引用 Mod。</summary>
    public static class CoopLog
    {
        public static Action<string> Info;
        public static Action<string> Warning;
        public static Action<string> Error;
        public static void I(string msg) => Info?.Invoke(msg);
        public static void W(string msg) => Warning?.Invoke(msg);
        public static void E(string msg) => Error?.Invoke(msg);
    }
}
