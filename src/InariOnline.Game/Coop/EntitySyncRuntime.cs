using System;
using System.Collections.Generic;
using System.Text;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace InariOnline.Game.Coop
{
    /// <summary>房主采集实体权威状态，客人只在自己的联机临时存档和相同场景内接管本地对象。</summary>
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
        private static readonly Dictionary<uint, WeaktableCharacterInGameEntity> _hostKunaiAnchors = new Dictionary<uint, WeaktableCharacterInGameEntity>();
        private static readonly HashSet<uint> _hostSeenThisTick = new HashSet<uint>();
        private static int _lastLoggedHost = -1;
        private static int _lastLoggedGuest = -1;
        private static readonly Dictionary<uint, EntitySnapshot> _guestEntities = new Dictionary<uint, EntitySnapshot>();
        private static readonly Dictionary<uint, ReplicatedEntityInfo> _guestInfo = new Dictionary<uint, ReplicatedEntityInfo>();
        private static readonly Dictionary<uint, bool> _guestDead = new Dictionary<uint, bool>();
        private static readonly Dictionary<uint, PuppetBinding> _puppets = new Dictionary<uint, PuppetBinding>();
        private static readonly Dictionary<uint, PuppetBinding> _releasedPuppets = new Dictionary<uint, PuppetBinding>();
        private static readonly HashSet<WeaktableCharacterInGameEntity> _puppetBound = new HashSet<WeaktableCharacterInGameEntity>();
        private static uint _guestSceneHash;

        public static int GuestPuppetCount => _puppets.Count;

        internal static uint GetKunaiAnchorId(InGameEntity target, uint scene)
        {
            if (!(target is WeaktableCharacterInGameEntity entity) ||
                !(entity is EnemyInGameEntity || entity is BossInGameEntity) || !IsCandidateInScene(entity, scene)) return 0;
            if (CoopRuntime.Role == CoopNetRole.Host) return CoopRuntime.EntityIds.GetId(entity);
            if (CoopRuntime.Role != CoopNetRole.Guest || _guestSceneHash != scene) return 0;

            foreach (var kv in _puppets)
                if (kv.Value.Puppet == entity && kv.Value.SceneHash == scene) return kv.Key;
            return 0;
        }

        internal static WeaktableCharacterInGameEntity ResolveKunaiAnchor(uint id, uint scene, out bool gone)
        {
            WeaktableCharacterInGameEntity entity = null;
            gone = false;
            if (CoopRuntime.Role == CoopNetRole.Host) _hostKunaiAnchors.TryGetValue(id, out entity);
            else if (CoopRuntime.Role == CoopNetRole.Guest && _guestSceneHash == scene)
            {
                gone = (_guestDead.TryGetValue(id, out bool dead) && dead) || _releasedPuppets.ContainsKey(id);
                if (_puppets.TryGetValue(id, out var binding)) entity = binding.Puppet;
            }
            if (entity == null) return null;
            gone |= entity.IsDead || !entity.gameObject.activeInHierarchy || !IsCandidateInScene(entity, scene);
            return gone ? null : entity;
        }

        private sealed class PuppetBinding
        {
            public WeaktableCharacterInGameEntity Puppet;
            public uint SceneHash;
            public ushort Archetype;
            public uint PrototypeId;
            public PuppetOriginalState Original;
        }

        private sealed class PuppetOriginalState
        {
            public bool ActiveSelf;
            public Vector3 Position;
            public float Health;
            public bool IsDead;
            public Behaviour Ai;
            public bool AiEnabled;
            public Collider2D[] Colliders = Array.Empty<Collider2D>();
            public bool[] ColliderEnabled = Array.Empty<bool>();
            public Rigidbody2D[] Bodies = Array.Empty<Rigidbody2D>();
            public bool[] BodySimulated = Array.Empty<bool>();
            public RigidbodyType2D[] BodyTypes = Array.Empty<RigidbodyType2D>();
        }

        public static void CollectHostEntities(List<EntitySnapshot> dst, int maxEntities)
        {
            if (dst == null) return;
            try
            {
                int before = dst.Count;
                _hostSeenThisTick.Clear();
                _hostKunaiAnchors.Clear();
                var candidates = new List<EntitySnapshot>(128);
                var candidateIds = new HashSet<uint>();

                var enemies = UnityEngine.Object.FindObjectsByType<EnemyInGameEntity>(FindObjectsSortMode.None);
                for (int i = 0; i < enemies.Length; i++)
                {
                    var enemy = enemies[i];
                    if (enemy == null || !enemy.gameObject.activeInHierarchy) continue;
                    var snap = MakeEntity(enemy, enemy.transform.position, ArchetypeEnemy, enemy.Health, enemy.GetMaxHealth(), 0);
                    if (!candidateIds.Add(snap.EntityId)) continue;
                    candidates.Add(snap);
                    _hostSeenThisTick.Add(snap.EntityId);
                    _hostKunaiAnchors[snap.EntityId] = enemy;
                }

                var bosses = UnityEngine.Object.FindObjectsByType<BossInGameEntity>(FindObjectsSortMode.None);
                for (int i = 0; i < bosses.Length; i++)
                {
                    var boss = bosses[i];
                    if (boss == null || !boss.gameObject.activeInHierarchy) continue;
                    var snap = MakeEntity(boss, boss.transform.position, ArchetypeBoss, boss.Health, boss.GetMaxHealth(), 1);
                    if (!candidateIds.Add(snap.EntityId)) continue;
                    candidates.Add(snap);
                    _hostSeenThisTick.Add(snap.EntityId);
                    _hostKunaiAnchors[snap.EntityId] = boss;
                }

                var policyCandidates = new List<EntitySelectionCandidate>(candidates.Count);
                for (int i = 0; i < candidates.Count; i++)
                {
                    var candidate = candidates[i];
                    policyCandidates.Add(new EntitySelectionCandidate(
                        candidate.EntityId, candidate.Archetype, Snapshot.EstimateEntityBytes(candidate), candidate.Archetype == ArchetypeBoss));
                }
                int countBudget = Math.Max(0, maxEntities);
                var selected = CoopEntityBalancePolicy.SelectEntityIndices(policyCandidates, countBudget, int.MaxValue);
                int enemyCount = 0;
                int bossCount = 0;
                for (int i = 0; i < selected.Length; i++)
                {
                    var snap = candidates[selected[i]];
                    dst.Add(snap);
                    TrackHostEntity(snap);
                    if (snap.Archetype == ArchetypeBoss) bossCount++;
                    else enemyCount++;
                }

                if (_hostEntities.Count > 0)
                {
                    List<uint> gone = null;
                    foreach (var kv in _hostEntities)
                    {
                        if (!CoopEntityBalancePolicy.ShouldDespawn(true, _hostSeenThisTick.Contains(kv.Key)))
                            continue;
                        if (gone == null) gone = new List<uint>();
                        gone.Add(kv.Key);
                    }
                    if (gone != null)
                    {
                        for (int i = 0; i < gone.Count; i++)
                        {
                            uint id = gone[i];
                            _hostEntities.Remove(id);
                            ShurikenFxRuntime.RemoveRemoteEntity(id);
                            try { OnHostEntityDespawned?.Invoke(id, 1); } catch (Exception) { }
                        }
                    }
                }

                HostEnemyCount = enemyCount;
                HostBossCount = bossCount;
                HostLastCollected = dst.Count - before;
                if (HostLastCollected != _lastLoggedHost)
                {
                    _lastLoggedHost = HostLastCollected;
                    Log?.Invoke($"[EntitySync] 房主采集实体快照：敌人 {enemyCount} 个，BOSS {bossCount} 个（本轮 {HostLastCollected} 个）");
                }
            }
            catch (Exception ex)
            {
                CoopLog.W("[EntitySync] 采集异常：" + ex.Message);
            }
        }

        private static void TrackHostEntity(EntitySnapshot snap)
        {
            if (_hostEntities.ContainsKey(snap.EntityId))
            {
                _hostEntities[snap.EntityId] = snap;
                return;
            }

            _hostEntities[snap.EntityId] = snap;
            var spawn = new EntitySpawnMsg
            {
                EntityId = snap.EntityId,
                Archetype = snap.Archetype,
                PrefabKey = snap.Archetype == ArchetypeBoss ? "enemy_boss" : "enemy",
                OwnerPlayerId = 0,
                SceneId = CurrentSceneName(),
                SpawnTick = 0,
                InitialState = snap.Extra ?? Array.Empty<byte>()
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
            _guestInfo.Remove(msg.EntityId);
            _guestDead.Remove(msg.EntityId);
            ShurikenFxRuntime.RemoveRemoteEntity(msg.EntityId);
            DespawnPuppet(msg.EntityId);
            CoopLog.I($"[EntitySync] 客人收到实体销毁：#{msg.EntityId} 原因={msg.Reason}");
            try { OnGuestEntityDespawned?.Invoke(msg.EntityId, msg.Reason); } catch (Exception) { }
        }

        private static EntitySnapshot MakeEntity(InGameEntity entity, Vector3 pos, ushort archetype, float hp, float maxHp, byte kind)
        {
            // kind + hp + maxHp + prototype id
            var extra = new byte[13];
            extra[0] = kind;
            BitConverter.GetBytes(hp).CopyTo(extra, 1);
            BitConverter.GetBytes(maxHp).CopyTo(extra, 5);
            BitConverter.GetBytes(GetPrototypeId(entity)).CopyTo(extra, 9);
            return new EntitySnapshot
            {
                EntityId = CoopRuntime.EntityIds.GetId(entity),
                Archetype = archetype,
                Flags = 1,
                Hp = (byte)Mathf.Clamp(Mathf.RoundToInt(hp > 255f ? 255f : hp), 0, 255),
                PosX = pos.x,
                PosY = pos.y,
                VelX = 0f,
                VelY = 0f,
                Extra = extra
            };
        }

        public struct ReplicatedEntityInfo
        {
            public uint Id;
            public ushort Archetype;
            public byte Kind;
            public float Hp;
            public float MaxHp;
            public uint PrototypeId;
            public bool IsBoss;
            public bool IsDead;
        }

        public static bool TryGetGuestEntityInfo(uint id, out ReplicatedEntityInfo info)
        {
            return _guestInfo.TryGetValue(id, out info);
        }

        private static ReplicatedEntityInfo ParseInfo(EntitySnapshot entity)
        {
            var info = new ReplicatedEntityInfo
            {
                Id = entity.EntityId,
                Archetype = entity.Archetype,
                IsBoss = entity.Archetype == ArchetypeBoss,
                Hp = entity.Hp,
                MaxHp = entity.Hp
            };
            if (entity.Extra != null && entity.Extra.Length >= 9)
            {
                info.Kind = entity.Extra[0];
                info.Hp = BitConverter.ToSingle(entity.Extra, 1);
                info.MaxHp = BitConverter.ToSingle(entity.Extra, 5);
            }
            if (entity.Extra != null && entity.Extra.Length >= 13) info.PrototypeId = BitConverter.ToUInt32(entity.Extra, 9);
            info.IsDead = info.Hp <= 0f;
            return info;
        }

        public static void ApplyGuestSnapshot(Snapshot snap)
        {
            ApplyGuestSnapshot(snap, CurrentSceneHash());
        }

        public static void ApplyGuestSnapshot(Snapshot snap, uint localSceneHash)
        {
            if (snap == null) return;
            if (CoopRuntime.Role != CoopNetRole.Guest || !CoopRuntime.InSession ||
                !CoopEntityBalancePolicy.SameScene(localSceneHash, snap.SceneHash))
            {
                ClearGuestState();
                return;
            }

            try
            {
                if (_guestSceneHash != 0u && _guestSceneHash != snap.SceneHash) ClearGuestState();
                _guestSceneHash = snap.SceneHash;
                var list = snap.Entities ?? Array.Empty<EntitySnapshot>();
                for (int i = 0; i < list.Length; i++)
                {
                    var entity = list[i];
                    var info = ParseInfo(entity);
                    bool wasDead = _guestDead.TryGetValue(entity.EntityId, out var previousDead) && previousDead;
                    _guestEntities[entity.EntityId] = entity;
                    _guestInfo[entity.EntityId] = info;
                    _guestDead[entity.EntityId] = info.IsDead;
                    if (info.IsDead != wasDead)
                        Log?.Invoke($"[EntitySync] 远端实体 #{entity.EntityId}（{(info.IsBoss ? "BOSS" : "敌人")}）{(info.IsDead ? "死亡" : "恢复活动")} 血量={info.Hp:0.#}/{info.MaxHp:0.#}");
                    ApplyGuestPuppet(entity.EntityId, entity, info);
                }
                GuestSnapshotsApplied++;
                if (list.Length != _lastLoggedGuest)
                {
                    _lastLoggedGuest = list.Length;
                    Log?.Invoke($"[EntitySync] 客人收到远端实体快照：{list.Length} 个（已登记 {_guestEntities.Count} 个）");
                }
            }
            catch (Exception ex)
            {
                CoopLog.W("[EntitySync] 客人快照登记异常：" + ex.Message);
            }
        }

        public static bool TryGetGuestEntity(uint id, out EntitySnapshot snap)
        {
            return _guestEntities.TryGetValue(id, out snap);
        }

        private static void ApplyGuestPuppet(uint id, EntitySnapshot entity, ReplicatedEntityInfo info)
        {
            try
            {
                if (!_puppets.TryGetValue(id, out var binding) || !IsBindingValid(binding, entity, info))
                {
                    if (binding != null) ReleasePuppet(id);
                    if (_releasedPuppets.TryGetValue(id, out var released) && IsBindingValid(released, entity, info))
                    {
                        _releasedPuppets.Remove(id);
                        binding = released;
                    }
                    else
                    {
                        if (released != null)
                        {
                            RestoreBinding(released);
                            _releasedPuppets.Remove(id);
                        }
                        var puppet = FindMatchingPuppet(info, entity.PosX, entity.PosY);
                        if (puppet == null) return;
                        binding = CaptureAndDisable(puppet, _guestSceneHash, entity.Archetype, info.PrototypeId);
                    }
                    _puppets[id] = binding;
                    _puppetBound.Add(binding.Puppet);
                    Log?.Invoke($"[EntitySync] 客人绑定远端实体 #{id} 到本地对象 {binding.Puppet.name}（场景与原型已校验）");
                }

                var go = binding.Puppet.gameObject;
                if (info.IsDead)
                {
                    if (go.activeSelf) go.SetActive(false);
                    try { binding.Puppet.Health = 0f; binding.Puppet.IsDead = true; } catch (Exception) { }
                    return;
                }

                if (!go.activeSelf) go.SetActive(true);
                var position = binding.Puppet.transform.position;
                binding.Puppet.transform.position = new Vector3(entity.PosX, entity.PosY, position.z);
                try
                {
                    binding.Puppet.Health = Mathf.Max(0f, info.Hp);
                    binding.Puppet.IsDead = false;
                }
                catch (Exception) { }
            }
            catch (Exception ex)
            {
                CoopLog.W("[EntitySync] 客人傀儡更新异常：" + ex.Message);
            }
        }

        private static bool IsBindingValid(PuppetBinding binding, EntitySnapshot entity, ReplicatedEntityInfo info)
        {
            if (binding == null || binding.Puppet == null || binding.Puppet.gameObject == null) return false;
            if (binding.SceneHash != _guestSceneHash) return false;
            if (!CoopEntityBalancePolicy.MatchesEntityIdentity(binding.Archetype, entity.Archetype,
                info.PrototypeId, binding.PrototypeId, 0f, 0f)) return false;
            return IsCandidateInScene(binding.Puppet, _guestSceneHash) && IsCandidateType(binding.Puppet, info.IsBoss);
        }

        private static WeaktableCharacterInGameEntity FindMatchingPuppet(ReplicatedEntityInfo info, float x, float y)
        {
            WeaktableCharacterInGameEntity best = null;
            float bestDistance = 16f * 16f;
            if (info.IsBoss)
            {
                var bosses = UnityEngine.Object.FindObjectsByType<BossInGameEntity>(FindObjectsSortMode.None);
                for (int i = 0; i < bosses.Length; i++) ConsiderCandidate(bosses[i], info, x, y, ref best, ref bestDistance);
            }
            else
            {
                var enemies = UnityEngine.Object.FindObjectsByType<EnemyInGameEntity>(FindObjectsSortMode.None);
                for (int i = 0; i < enemies.Length; i++)
                {
                    var enemy = enemies[i];
                    ConsiderCandidate(enemy, info, x, y, ref best, ref bestDistance);
                }
            }
            return best;
        }

        private static void ConsiderCandidate(WeaktableCharacterInGameEntity candidate, ReplicatedEntityInfo info, float x, float y,
            ref WeaktableCharacterInGameEntity best, ref float bestDistance)
        {
            if (candidate == null || _puppetBound.Contains(candidate) || !candidate.gameObject.activeInHierarchy) return;
            if (!IsCandidateInScene(candidate, _guestSceneHash) || !IsCandidateType(candidate, info.IsBoss)) return;
            float dx = candidate.transform.position.x - x;
            float dy = candidate.transform.position.y - y;
            float distance = dx * dx + dy * dy;
            if (!CoopEntityBalancePolicy.MatchesEntityIdentity(info.Archetype, info.IsBoss ? ArchetypeBoss : ArchetypeEnemy,
                info.PrototypeId, GetPrototypeId(candidate), distance, bestDistance)) return;
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = candidate;
            }
        }

        private static bool IsCandidateType(WeaktableCharacterInGameEntity candidate, bool isBoss)
        {
            return isBoss ? candidate is BossInGameEntity : candidate is EnemyInGameEntity;
        }

        private static bool IsCandidateInScene(WeaktableCharacterInGameEntity candidate, uint sceneHash)
        {
            if (candidate == null || candidate.gameObject == null || sceneHash == 0u) return false;
            string name = candidate.gameObject.scene.IsValid() ? candidate.gameObject.scene.name : string.Empty;
            uint candidateHash = AvatarStateUtil.HashScene(name);
            if (candidateHash == 0u || string.Equals(name, AvatarStateUtil.PersistableSceneName, StringComparison.Ordinal))
                candidateHash = CurrentSceneHash();
            return candidateHash == sceneHash;
        }

        private static PuppetBinding CaptureAndDisable(WeaktableCharacterInGameEntity puppet, uint sceneHash, ushort archetype, uint prototypeId)
        {
            var original = new PuppetOriginalState
            {
                ActiveSelf = puppet.gameObject.activeSelf,
                Position = puppet.transform.position,
                Health = puppet.Health,
                IsDead = puppet.IsDead,
                Ai = GetAiBehaviour(puppet, archetype == ArchetypeBoss)
            };
            original.AiEnabled = original.Ai != null && original.Ai.enabled;
            original.Colliders = puppet.GetComponentsInChildren<Collider2D>(true);
            original.ColliderEnabled = new bool[original.Colliders.Length];
            for (int i = 0; i < original.Colliders.Length; i++)
            {
                original.ColliderEnabled[i] = original.Colliders[i] != null && original.Colliders[i].enabled;
                if (original.Colliders[i] != null) original.Colliders[i].enabled = false;
            }
            original.Bodies = puppet.GetComponentsInChildren<Rigidbody2D>(true);
            original.BodySimulated = new bool[original.Bodies.Length];
            original.BodyTypes = new RigidbodyType2D[original.Bodies.Length];
            for (int i = 0; i < original.Bodies.Length; i++)
            {
                if (original.Bodies[i] == null) continue;
                original.BodySimulated[i] = original.Bodies[i].simulated;
                original.BodyTypes[i] = original.Bodies[i].bodyType;
                original.Bodies[i].simulated = false;
            }
            if (original.Ai != null) original.Ai.enabled = false;
            return new PuppetBinding
            {
                Puppet = puppet,
                SceneHash = sceneHash,
                Archetype = archetype,
                PrototypeId = prototypeId,
                Original = original
            };
        }

        private static Behaviour GetAiBehaviour(WeaktableCharacterInGameEntity puppet, bool isBoss)
        {
            if (isBoss && puppet is BossInGameEntity boss && boss.Blackboard != null) return boss.Blackboard;
            if (!isBoss && puppet is EnemyInGameEntity enemy && enemy.EnemyStateMachine != null) return enemy.EnemyStateMachine;
            return null;
        }

        private static void ReleasePuppet(uint id)
        {
            if (!_puppets.TryGetValue(id, out var binding)) return;
            RestoreBinding(binding);
            if (binding.Puppet != null) _puppetBound.Remove(binding.Puppet);
            _puppets.Remove(id);
        }

        private static void DespawnPuppet(uint id)
        {
            if (!_puppets.TryGetValue(id, out var binding)) return;
            try
            {
                if (binding.Puppet != null && binding.Puppet.gameObject != null) binding.Puppet.gameObject.SetActive(false);
            }
            catch (Exception) { }
            if (binding.Puppet != null) _puppetBound.Remove(binding.Puppet);
            _puppets.Remove(id);
            _releasedPuppets[id] = binding;
        }

        private static void RestoreBinding(PuppetBinding binding)
        {
            if (binding == null || binding.Puppet == null || binding.Original == null) return;
            try
            {
                var puppet = binding.Puppet;
                puppet.transform.position = binding.Original.Position;
                puppet.Health = binding.Original.Health;
                puppet.IsDead = binding.Original.IsDead;
                if (binding.Original.Ai != null) binding.Original.Ai.enabled = binding.Original.AiEnabled;
                for (int i = 0; i < binding.Original.Colliders.Length; i++)
                {
                    var collider = binding.Original.Colliders[i];
                    if (collider != null) collider.enabled = binding.Original.ColliderEnabled[i];
                }
                for (int i = 0; i < binding.Original.Bodies.Length; i++)
                {
                    var body = binding.Original.Bodies[i];
                    if (body == null) continue;
                    body.bodyType = binding.Original.BodyTypes[i];
                    body.simulated = binding.Original.BodySimulated[i];
                }
                if (puppet.gameObject != null && puppet.gameObject.activeSelf != binding.Original.ActiveSelf)
                    puppet.gameObject.SetActive(binding.Original.ActiveSelf);
            }
            catch (Exception ex)
            {
                CoopLog.W("[EntitySync] 恢复本地傀儡状态异常：" + ex.Message);
            }
        }

        public static void ClearGuestState()
        {
            var ids = new List<uint>(_puppets.Keys);
            for (int i = 0; i < ids.Count; i++) ReleasePuppet(ids[i]);
            var released = new List<uint>(_releasedPuppets.Keys);
            for (int i = 0; i < released.Count; i++)
            {
                if (_releasedPuppets.TryGetValue(released[i], out var binding)) RestoreBinding(binding);
                _releasedPuppets.Remove(released[i]);
            }
            _guestEntities.Clear();
            _guestInfo.Clear();
            _guestDead.Clear();
            _guestSceneHash = 0u;
            _lastLoggedGuest = -1;
        }

        public static void Clear()
        {
            ClearGuestState();
            _puppetBound.Clear();
            _hostEntities.Clear();
            _hostKunaiAnchors.Clear();
            _hostSeenThisTick.Clear();
            HostEnemyCount = 0;
            HostBossCount = 0;
            HostLastCollected = 0;
            GuestSnapshotsApplied = 0;
            _lastLoggedHost = -1;
        }

        public static uint GetPrototypeId(InGameEntity entity)
        {
            if (entity == null || entity.gameObject == null) return 0u;
            string name = entity.gameObject.name ?? string.Empty;
            int clone = name.IndexOf("(Clone)", StringComparison.Ordinal);
            if (clone >= 0) name = name.Substring(0, clone);
            string key = (entity.GetType().FullName ?? entity.GetType().Name) + "|" + name.Trim();
            return StableHash(key);
        }

        private static uint StableHash(string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            uint hash = 2166136261u;
            for (int i = 0; i < bytes.Length; i++)
            {
                hash ^= bytes[i];
                hash *= 16777619u;
            }
            return hash == 0u ? 1u : hash;
        }

        private static string CurrentSceneName()
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                string name = AvatarStateUtil.GetCurrentSceneName(gm);
                if (!string.IsNullOrEmpty(name)) return name;
            }
            catch (Exception) { }
            try { return SceneManager.GetActiveScene().name ?? string.Empty; } catch (Exception) { return string.Empty; }
        }

        private static uint CurrentSceneHash()
        {
            return AvatarStateUtil.HashScene(CurrentSceneName());
        }
    }
}
