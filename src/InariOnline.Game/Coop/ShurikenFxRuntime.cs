using System;
using System.Collections.Generic;
using System.Reflection;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    public static class ShurikenFxRuntime
    {
        public static Action<uint, ShurikenFxMsg> OnLocalFx;
        public static int LocalThrowsSent { get; private set; }
        public static int LocalDashesSent { get; private set; }
        public static int RemoteApplied { get; private set; }

        private static readonly FieldInfo KunaiRenderer = typeof(ShurikenObject).GetField("spriteRenderer", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo StickSprite = typeof(ShurikenObject).GetField("stickShurikenSprite", BindingFlags.Instance | BindingFlags.NonPublic);

        private sealed class LocalKunai
        {
            public ulong Id;
            public bool Stuck, StuckToEntity;
            public InGameEntity Entity;
            public Transform Parent;
        }

        private sealed class RemoteKunai
        {
            public SpriteRenderer Renderer;
            public Vector2 Direction;
            public float Speed, Remaining;
            public ShurikenFxMsg Stick;
            public bool FollowedEntity;
        }

        private static uint _scene;
        private static readonly Dictionary<ShurikenObject, LocalKunai> Local = new Dictionary<ShurikenObject, LocalKunai>();
        private static readonly List<ShurikenObject> RemovedLocal = new List<ShurikenObject>();
        private static readonly Dictionary<(byte Owner, ulong VisualId), RemoteKunai> Remote =
            new Dictionary<(byte, ulong), RemoteKunai>();
        private static readonly List<(byte Owner, ulong VisualId)> RemovedRemote = new List<(byte, ulong)>();
        private static readonly Stack<SpriteRenderer> Available = new Stack<SpriteRenderer>();

        internal static void OnLocalThrow(ShurikenObject shuriken, PlayerStateMachine machine, uint scene, ulong id)
        {
            Vector3 position = shuriken.transform.position;
            float angle = shuriken.transform.eulerAngles.z;
            var msg = new ShurikenFxMsg
            {
                Kind = ShurikenFxMsg.Throw, VisualId = id, X = position.x, Y = position.y, Angle = angle,
                Speed = Mathf.Clamp(machine.CombatProfile.ShurikenSpeed, 1f, CombatPolicy.FxMaxSpeed),
                Range = Mathf.Clamp(shuriken.Range + shuriken.AdditiveDistance, 1f, CombatPolicy.FxMaxRange)
            };
            if (OnLocalFx != null && scene == CombatSyncRuntime.GetLocalScene() && ProtocolValidation.ValidateShurikenFx(msg))
            {
                SetScene(scene);
                Local[shuriken] = new LocalKunai { Id = id };
                OnLocalFx(scene, msg);
                LocalThrowsSent++;
            }
            CombatSyncRuntime.SendGuestThrow(machine, position, angle);
        }

        internal static void OnLocalDash(Vector2 start, Vector2 end, uint scene)
        {
            var msg = new ShurikenFxMsg { Kind = ShurikenFxMsg.Dash, X = start.x, Y = start.y, EndX = end.x, EndY = end.y };
            if (OnLocalFx == null || scene != CombatSyncRuntime.GetLocalScene() || !ProtocolValidation.ValidateShurikenFx(msg)) return;
            OnLocalFx(scene, msg);
            LocalDashesSent++;
        }

        internal static void OnLocalStick(ShurikenObject shuriken, GameObject hit)
        {
            if (!Local.TryGetValue(shuriken, out var local) || local.Stuck || OnLocalFx == null ||
                _scene != CombatSyncRuntime.GetLocalScene() || !shuriken.IsHit || !shuriken.isActiveAndEnabled) return;

            var entity = shuriken.StuckInGameEntity;
            var parent = shuriken.transform.parent;
            if (entity != null)
            {
                if (entity.IsDead || entity.GetEntityComponent<ShurikenComponent>()?.ShurikenObject != shuriken) return;
            }
            else if (hit == null || parent != hit.transform || shuriken.Collider2D == null || shuriken.Collider2D.enabled) return;

            var sprite = KunaiRenderer?.GetValue(shuriken) as SpriteRenderer;
            var pose = sprite != null ? sprite.transform : shuriken.transform;
            Vector3 position = pose.position;
            Vector3 direction = pose.TransformVector(Vector3.right);
            var msg = new ShurikenFxMsg
            {
                Kind = ShurikenFxMsg.Stick, VisualId = local.Id,
                X = position.x, Y = position.y, Z = position.z, Angle = Angle(direction)
            };
            uint id = EntitySyncRuntime.GetKunaiAnchorId(entity, _scene);
            if (id != 0 && entity is WeaktableCharacterInGameEntity target)
            {
                var anchor = AnchorTransform(target);
                Vector3 offset = anchor.InverseTransformPoint(position);
                if (ProtocolValidation.AllFinite(offset.x, offset.y) &&
                    ((Vector2)offset).sqrMagnitude <= CombatPolicy.FxMaxAnchorOffset * CombatPolicy.FxMaxAnchorOffset)
                {
                    msg.EntityId = id;
                    msg.AnchorX = offset.x;
                    msg.AnchorY = offset.y;
                    msg.AnchorAngle = Angle(anchor.InverseTransformVector(direction));
                }
            }
            if (!ProtocolValidation.ValidateShurikenFx(msg)) return;
            local.Stuck = true;
            local.StuckToEntity = entity != null;
            local.Entity = entity;
            local.Parent = parent;
            OnLocalFx(_scene, msg);
        }

        internal static void OnLocalRemove(ShurikenObject shuriken)
        {
            if (!Local.TryGetValue(shuriken, out var local)) return;
            Local.Remove(shuriken);
            if (OnLocalFx != null && _scene == CombatSyncRuntime.GetLocalScene())
                OnLocalFx(_scene, new ShurikenFxMsg { Kind = ShurikenFxMsg.Remove, VisualId = local.Id });
        }

        public static void ApplyRemoteFx(ShurikenFxMsg msg)
        {
            if (!ProtocolValidation.ValidateShurikenFx(msg) || !ProtocolValidation.IsPlayerId(msg.Owner) ||
                msg.Stamp.SceneHash == 0 || msg.Stamp.SceneHash != CombatSyncRuntime.GetLocalScene()) return;
            try
            {
                SetScene(msg.Stamp.SceneHash);
                var key = (msg.Owner, msg.VisualId);
                var gm = Singleton<GameManager>.Instance;
                if (msg.Kind == ShurikenFxMsg.Remove)
                {
                    if (!RemoveRemote(key)) return;
                }
                else if (msg.Kind == ShurikenFxMsg.Dash)
                {
                    var start = new Vector2(msg.X, msg.Y);
                    var end = new Vector2(msg.EndX, msg.EndY);
                    gm.ObjectPoolingManager.PlayerRunTimeEffectManager.CreateRange(start, end, unscaledTime: true);
                    gm.BackgroundDecalManager.SpreadShurikenTrail(start, end);
                }
                else
                {
                    if (Remote.TryGetValue(key, out var current))
                    {
                        if (msg.Kind == ShurikenFxMsg.Throw || current.Stick != null) return;
                        RemoveRemote(key);
                    }
                    int count = 0;
                    foreach (var active in Remote.Keys)
                        if (active.Owner == msg.Owner) count++;
                    if (count >= CombatPolicy.MaxKunaiVisualsPerPlayer || !Spawn(gm, msg, key)) return;
                }
                RemoteApplied++;
            }
            catch (Exception ex) { CoopLog.W("[ShurikenFx] 应用远端特效失败：" + ex.Message); }
        }

        private static bool Spawn(GameManager gm, ShurikenFxMsg msg, (byte, ulong) key)
        {
            if (gm == null || !gm.ObjectPoolingManager.ProjectilePoolingManager.TryGetPrefab("Shuriken", out var prefab) || prefab == null) return false;
            var template = (KunaiRenderer?.GetValue(prefab) as SpriteRenderer) ?? prefab.GetComponentInChildren<SpriteRenderer>(true);
            if (template == null || template.sprite == null) return false;
            bool stuck = msg.Kind == ShurikenFxMsg.Stick;

            SpriteRenderer renderer = null;
            while (renderer == null && Available.Count > 0) renderer = Available.Pop();
            if (renderer == null) renderer = new GameObject("InariOnline Remote Kunai").AddComponent<SpriteRenderer>();
            try
            {
                var stickSprite = stuck ? StickSprite?.GetValue(prefab) as Sprite : null;
                renderer.sprite = stickSprite != null ? stickSprite : template.sprite;
                renderer.color = template.color;
                renderer.sharedMaterial = template.sharedMaterial;
                renderer.sortingLayerID = template.sortingLayerID;
                renderer.sortingOrder = template.sortingOrder;
                renderer.flipX = template.flipX;
                renderer.flipY = template.flipY;
                renderer.transform.localScale = template.transform.lossyScale;
                renderer.transform.SetPositionAndRotation(new Vector3(msg.X, msg.Y, stuck ? msg.Z : prefab.transform.position.z),
                    Quaternion.Euler(0f, 0f, msg.Angle));
                var visual = new RemoteKunai
                {
                    Renderer = renderer, Direction = Direction(msg.Angle), Speed = msg.Speed,
                    Remaining = Mathf.Min(msg.Range, msg.Speed * 3f), Stick = stuck ? msg : null
                };
                if (stuck && !UpdateAnchor(visual))
                {
                    Available.Push(renderer);
                    return false;
                }
                renderer.gameObject.SetActive(true);
                Remote.Add(key, visual);
                return true;
            }
            catch
            {
                if (renderer != null) UnityEngine.Object.Destroy(renderer.gameObject);
                throw;
            }
        }

        private static Transform AnchorTransform(WeaktableCharacterInGameEntity entity)
        {
            var gfx = entity is EnemyInGameEntity enemy ? enemy.EnemyStateMachine?.GFXObject : (entity as BossInGameEntity)?.Blackboard?.GFXObject;
            return gfx != null ? gfx.transform : entity.transform;
        }

        private static float Angle(Vector3 direction) => Mathf.Atan2(direction.y, direction.x) * Mathf.Rad2Deg;

        private static Vector2 Direction(float angle)
        {
            float radians = angle * Mathf.Deg2Rad;
            return new Vector2(Mathf.Cos(radians), Mathf.Sin(radians));
        }

        private static bool UpdateAnchor(RemoteKunai visual)
        {
            var msg = visual.Stick;
            if (msg.EntityId == 0) return true;
            var entity = EntitySyncRuntime.ResolveKunaiAnchor(msg.EntityId, _scene, out bool gone);
            if (entity == null) return !gone && !visual.FollowedEntity;

            var anchor = AnchorTransform(entity);
            Vector3 position = anchor.TransformPoint(new Vector3(msg.AnchorX, msg.AnchorY));
            // Before binding, check that the resolved entity is near the reported world-space hit.
            if (!visual.FollowedEntity && ((Vector2)position - new Vector2(msg.X, msg.Y)).sqrMagnitude > 64f) return true;
            visual.FollowedEntity = true;
            position.z = msg.Z;
            float angle = Angle(anchor.TransformVector(Direction(msg.AnchorAngle)));
            visual.Renderer.transform.SetPositionAndRotation(position, Quaternion.Euler(0f, 0f, angle));
            return true;
        }

        private static bool RemoveRemote((byte, ulong) key)
        {
            if (!Remote.TryGetValue(key, out var visual)) return false;
            Remote.Remove(key);
            if (visual.Renderer != null)
            {
                visual.Renderer.gameObject.SetActive(false);
                Available.Push(visual.Renderer);
            }
            return true;
        }

        internal static void RemoveRemoteEntity(uint entityId)
        {
            foreach (var kv in Remote)
                if (kv.Value.Stick?.EntityId == entityId) RemovedRemote.Add(kv.Key);
            foreach (var key in RemovedRemote) RemoveRemote(key);
            RemovedRemote.Clear();
        }

        private static void SetScene(uint scene)
        {
            if (_scene == scene) return;
            Clear();
            _scene = scene;
        }

        public static void Tick(uint scene)
        {
            SetScene(scene);
            foreach (var kv in Local)
            {
                var shuriken = kv.Key;
                var local = kv.Value;
                if (shuriken == null || !shuriken.isActiveAndEnabled ||
                    (local.Stuck && (!shuriken.IsHit || shuriken.transform.parent != local.Parent)) ||
                    (local.StuckToEntity && (local.Entity == null || local.Entity.IsDead ||
                        local.Entity.GetEntityComponent<ShurikenComponent>()?.ShurikenObject != shuriken))) RemovedLocal.Add(shuriken);
            }
            foreach (var shuriken in RemovedLocal) OnLocalRemove(shuriken);
            RemovedLocal.Clear();

            foreach (var kv in Remote)
            {
                var visual = kv.Value;
                if (visual.Renderer == null || (visual.Stick == null && visual.Remaining <= 0f))
                {
                    RemovedRemote.Add(kv.Key);
                    continue;
                }
                if (visual.Stick != null)
                {
                    if (!UpdateAnchor(visual)) RemovedRemote.Add(kv.Key);
                    continue;
                }
                float step = Mathf.Min(visual.Speed * Time.unscaledDeltaTime, visual.Remaining);
                visual.Renderer.transform.position += (Vector3)(visual.Direction * step);
                visual.Remaining -= step;
            }
            foreach (var key in RemovedRemote) RemoveRemote(key);
            RemovedRemote.Clear();
        }

        public static void Clear()
        {
            foreach (var visual in Remote.Values)
            {
                if (visual.Renderer == null) continue;
                visual.Renderer.gameObject.SetActive(false);
                UnityEngine.Object.Destroy(visual.Renderer.gameObject);
            }
            foreach (var renderer in Available)
                if (renderer != null) UnityEngine.Object.Destroy(renderer.gameObject);
            Remote.Clear();
            Available.Clear();
            Local.Clear();
            _scene = 0;
        }
    }
}
