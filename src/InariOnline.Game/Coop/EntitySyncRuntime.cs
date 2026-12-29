using System;
using System.Collections.Generic;
using InariOnline.Core.Protocol;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace InariOnline.Game.Coop
{
    /// <summary>
    /// M6 世界实体同步第一阶段：实体原型编号、房主采集敌人/BOSS 快照、客人接收并登记远端实体状态。
    /// 本阶段只做“主机权威状态采集 + 客人端登记”，不改动客人本地世界的敌人 AI/战斗（傀儡接管与伤害同步在下一阶段接入）。
    /// </summary>
    public static class EntitySyncRuntime
    {
        public const ushort ArchetypeEnemy = 10;
        public const ushort ArchetypeBoss = 20;

        public static int HostEnemyCount { get; private set; }
        public static int HostBossCount { get; private set; }
        public static int HostLastCollected { get; private set; }
        public static int GuestEntityCount => _guestEntities.Count;
        public static long GuestSnapshotsApplied { get; private set; }
        public static Action<string> Log;
        public static Action<EntitySpawnMsg> OnHostEntitySpawned;
        public static Action<uint, byte> OnHostEntityDespawned;
        public static Action<EntitySpawnMsg> OnGuestEntitySpawned;
        public static Action<uint, byte> OnGuestEntityDespawned;
        private static readonly Dictionary<uint, EntitySnapshot> _hostEntities = new Dictionary<uint, EntitySnapshot>();
        private static readonly HashSet<uint> _hostSeenThisTick = new HashSet<uint>();
        private static int _lastLoggedHost = -1;
        private static int _lastLoggedGuest = -1;
        private static readonly Dictionary<uint, EntitySnapshot> _guestEntities = new Dictionary<uint, EntitySnapshot>();
        private static readonly Dictionary<uint, ReplicatedEntityInfo> _guestInfo = new Dictionary<uint, ReplicatedEntityInfo>();
        private static readonly Dictionary<uint, bool> _guestDead = new Dictionary<uint, bool>();
        // 客人端傀儡绑定：远端 EntityId -> 本地同类敌人/BOSS（按最近距离匹配，禁用其本地 AI 与碰撞，由房主快照驱动位置/血量/显隐）
        private static readonly Dictionary<uint, WeaktableCharacterInGameEntity> _puppets = new Dictionary<uint, WeaktableCharacterInGameEntity>();
        private static readonly HashSet<WeaktableCharacterInGameEntity> _puppetBound = new HashSet<WeaktableCharacterInGameEntity>();
        public static int GuestPuppetCount => _puppets.Count;

        public static void CollectHostEntities(List<EntitySnapshot> dst, int maxEntities)
        {
            if (dst == null) return;
            try
            {
                int before = dst.Count;
                int enemies = 0, bosses = 0;
                _hostSeenThisTick.Clear();
                var enemyList = UnityEngine.Object.FindObjectsByType<EnemyInGameEntity>(FindObjectsSortMode.None);
                for (int i = 0; i < enemyList.Length && dst.Count < maxEntities; i++)
                {
                    var e = enemyList[i];
                    if (e == null || !e.gameObject.activeInHierarchy) continue;
                    var snapE = MakeEntity(e, e.transform.position, ArchetypeEnemy, e.Health, e.GetMaxHealth(), c: 0);
                    dst.Add(snapE); TrackHostEntity(snapE);
                    enemies++;
                }
                var bossList = UnityEngine.Object.FindObjectsByType<BossInGameEntity>(FindObjectsSortMode.None);
                for (int i = 0; i < bossList.Length && dst.Count < maxEntities; i++)
                {
                    var b = bossList[i];
                    if (b == null || !b.gameObject.activeInHierarchy) continue;
                    var snapB = MakeEntity(b, b.transform.position, ArchetypeBoss, b.Health, b.GetMaxHealth(), c: 1);
                    dst.Add(snapB); TrackHostEntity(snapB);
                    bosses++;
                }
                // 与上一轮采集对比：新出现/消失的实体触发 spawn/despawn 事件（由 OnlineRuntime 广播）
                if (_hostEntities.Count > 0)
                {
                    List<uint> gone = null;
                    foreach (var kv in _hostEntities) if (!_hostSeenThisTick.Contains(kv.Key)) { if (gone == null) gone = new List<uint>(); gone.Add(kv.Key); }
                    if (gone != null) foreach (var id in gone) { _hostEntities.Remove(id); try { OnHostEntityDespawned?.Invoke(id, 1); } catch (Exception) { } }
                }
                HostEnemyCount = enemies; HostBossCount = bosses; HostLastCollected = dst.Count - before;
                if (HostLastCollected != _lastLoggedHost)
                {
                    _lastLoggedHost = HostLastCollected;
                    Log?.Invoke($"[EntitySync] 房主采集世界实体快照：敌人 {enemies} 个，BOSS {bosses} 个（共 {HostLastCollected} 个）");
                }
            }
            catch (Exception ex) { CoopLog.W("[EntitySync] 采集异常：" + ex.Message); }
        }

        private static void TrackHostEntity(EntitySnapshot snap)
        {
            _hostSeenThisTick.Add(snap.EntityId);
            if (_hostEntities.ContainsKey(snap.EntityId)) { _hostEntities[snap.EntityId] = snap; return; }
            _hostEntities[snap.EntityId] = snap;
            var spawn = new EntitySpawnMsg
            {
                EntityId = snap.EntityId, Archetype = snap.Archetype,
                PrefabKey = snap.Archetype == ArchetypeBoss ? "enemy_boss" : "enemy",
                OwnerPlayerId = 0, SceneId = string.Empty, SpawnTick = 0, InitialState = snap.Extra ?? Array.Empty<byte>()
            };
            try { OnHostEntitySpawned?.Invoke(spawn); } catch (Exception) { }
        }

        public static void OnGuestSpawn(EntitySpawnMsg msg)
        {
            if (msg == null) return;
            CoopLog.I($"[EntitySync] 客人收到实体生成：#{msg.EntityId} 原型={msg.Archetype} key={msg.PrefabKey}");
            try { OnGuestEntitySpawned?.Invoke(msg); } catch (Exception) { }
        }

        public static void OnGuestDespawn(EntityDespawnMsg msg)
        {
            if (msg == null) return;
            _guestEntities.Remove(msg.EntityId);
            if (_puppets.TryGetValue(msg.EntityId, out var p))
            {
                if (p != null) p.gameObject.SetActive(false);
                _puppets.Remove(msg.EntityId);
            }
            CoopLog.I($"[EntitySync] 客人收到实体销毁：#{msg.EntityId} 原因={msg.Reason}");
            try { OnGuestEntityDespawned?.Invoke(msg.EntityId, msg.Reason); } catch (Exception) { }
        }

        private static EntitySnapshot MakeEntity(InGameEntity entity, Vector3 pos, ushort archetype, float hp, float maxHp, byte c)
        {
            // Extra 布局：byte kind(0=enemy,1=boss) + float hp + float maxHp（共 9 字节）
            var extra = new byte[9];
            extra[0] = c;
            BitConverter.GetBytes(hp).CopyTo(extra, 1);
            BitConverter.GetBytes(maxHp).CopyTo(extra, 5);
            return new EntitySnapshot
            {
                EntityId = CoopRuntime.EntityIds.GetId(entity),
                Archetype = archetype,
                Flags = 1, // 存活/可见
                Hp = (byte)Mathf.Clamp(Mathf.RoundToInt(hp > 255f ? 255f : hp), 0, 255),
                PosX = pos.x, PosY = pos.y, VelX = 0f, VelY = 0f,
                Extra = extra
            };
        }

        public struct ReplicatedEntityInfo
        {
            public uint Id; public ushort Archetype; public byte Kind; public float Hp; public float MaxHp; public bool IsBoss; public bool IsDead;
        }

        public static bool TryGetGuestEntityInfo(uint id, out ReplicatedEntityInfo info) => _guestInfo.TryGetValue(id, out info);

        private static ReplicatedEntityInfo ParseInfo(EntitySnapshot e)
        {
            var info = new ReplicatedEntityInfo { Id = e.EntityId, Archetype = e.Archetype, IsBoss = e.Archetype == ArchetypeBoss, Hp = e.Hp };
            if (e.Extra != null && e.Extra.Length >= 9)
            {
                info.Kind = e.Extra[0];
                info.Hp = BitConverter.ToSingle(e.Extra, 1);
                info.MaxHp = BitConverter.ToSingle(e.Extra, 5);
            }
            info.IsDead = info.Hp <= 0f;
            return info;
        }

        public static void ApplyGuestSnapshot(Snapshot snap)
        {
            if (snap == null) return;
            try
            {
                var list = snap.Entities ?? Array.Empty<EntitySnapshot>();
                for (int i = 0; i < list.Length; i++)
                {
                    var e = list[i];
                    _guestEntities[e.EntityId] = e;
                    var info = ParseInfo(e);
                    bool wasDead = _guestDead.TryGetValue(e.EntityId, out var wd) && wd;
                    _guestInfo[e.EntityId] = info;
                    _guestDead[e.EntityId] = info.IsDead;
                    if (info.IsDead != wasDead)
                        Log?.Invoke($"[EntitySync] 远端实体 #{e.EntityId}（{(info.IsBoss ? "BOSS" : "敌人")}）{(info.IsDead ? "死亡" : "复活/刷新")} 血量={info.Hp:0.#}/{info.MaxHp:0.#}");
                    ApplyGuestPuppet(e.EntityId, e, info);
                }
                GuestSnapshotsApplied++;
                if (list.Length != _lastLoggedGuest)
                {
                    _lastLoggedGuest = list.Length;
                    Log?.Invoke($"[EntitySync] 客人收到远端世界实体快照：{list.Length} 个（已登记 {_guestEntities.Count} 个）");
                }
            }
            catch (Exception ex) { CoopLog.W("[EntitySync] 客人快照登记异常：" + ex.Message); }
        }

        public static bool TryGetGuestEntity(uint id, out EntitySnapshot snap) => _guestEntities.TryGetValue(id, out snap);

        private static void ApplyGuestPuppet(uint id, EntitySnapshot e, ReplicatedEntityInfo info)
        {
            try
            {
                if (!_puppets.TryGetValue(id, out var puppet) || puppet == null)
                {
                    puppet = FindNearestUnboundPuppet(info.IsBoss, e.PosX, e.PosY);
                    if (puppet == null) return;
                    _puppets[id] = puppet;
                    _puppetBound.Add(puppet);
                    DisableLocalAi(puppet, info.IsBoss);
                    Log?.Invoke($"[EntitySync] 客人绑定远端实体 #{id}（{(info.IsBoss ? "BOSS" : "敌人")}）到本地傀儡 {puppet.name}（已禁用本地 AI/碰撞，由房主快照驱动）");
                }
                if (puppet == null) return;
                var go = puppet.gameObject;
                if (go.activeSelf != !info.IsDead) go.SetActive(!info.IsDead);
                if (info.IsDead) return;
                var t = puppet.transform;
                t.position = new Vector3(e.PosX, e.PosY, t.position.z);
                try { puppet.Health = info.Hp; } catch (Exception) { }
            }
            catch (Exception ex) { CoopLog.W("[EntitySync] 客人傀儡更新异常：" + ex.Message); }
        }

        private static WeaktableCharacterInGameEntity FindNearestUnboundPuppet(bool isBoss, float x, float y)
        {
            WeaktableCharacterInGameEntity best = null; float bestD = 64f * 64f; // 最大匹配半径 64 单位
            if (isBoss)
            {
                var list = UnityEngine.Object.FindObjectsByType<BossInGameEntity>(FindObjectsSortMode.None);
                for (int i = 0; i < list.Length; i++)
                {
                    var b = list[i]; if (b == null || _puppetBound.Contains(b)) continue;
                    float dx = b.transform.position.x - x, dy = b.transform.position.y - y; float d = dx * dx + dy * dy;
                    if (d < bestD) { bestD = d; best = b; }
                }
            }
            else
            {
                var list = UnityEngine.Object.FindObjectsByType<EnemyInGameEntity>(FindObjectsSortMode.None);
                for (int i = 0; i < list.Length; i++)
                {
                    var en = list[i]; if (en == null || _puppetBound.Contains(en)) continue;
                    float dx = en.transform.position.x - x, dy = en.transform.position.y - y; float d = dx * dx + dy * dy;
                    if (d < bestD) { bestD = d; best = en; }
                }
            }
            return best;
        }

        private static void DisableLocalAi(WeaktableCharacterInGameEntity puppet, bool isBoss)
        {
            try
            {
                if (isBoss && puppet is BossInGameEntity boss && boss.Blackboard != null) boss.Blackboard.enabled = false;
                if (!isBoss && puppet is EnemyInGameEntity enemy && enemy.EnemyStateMachine != null) enemy.EnemyStateMachine.enabled = false;
                foreach (var col in puppet.GetComponentsInChildren<Collider2D>(true)) col.enabled = false;
                foreach (var rb in puppet.GetComponentsInChildren<Rigidbody2D>(true)) { try { rb.simulated = false; } catch (Exception) { } }
            }
            catch (Exception) { }
        }

        public static void Clear()
        {
            _guestEntities.Clear();
            _guestInfo.Clear();
            _puppets.Clear();
            _puppetBound.Clear();
            _guestDead.Clear();
            _hostEntities.Clear();
            _hostSeenThisTick.Clear();
            HostEnemyCount = HostBossCount = HostLastCollected = 0;
            _lastLoggedHost = _lastLoggedGuest = -1;
        }
    }
}
