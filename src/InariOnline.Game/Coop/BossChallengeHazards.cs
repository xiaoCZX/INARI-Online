using System;
using System.Collections.Generic;
using Inari.Hit;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace InariOnline.Game.Coop
{
    internal static class BossChallengeHazards
    {
        private const int MaxVisuals = 48;
        private const float VisualTimeout = 0.22f;

        private sealed class Shot
        {
            public Component Source;
            public SpriteRenderer Renderer;
            public uint Id;
            public uint WarningId;
            public Vector2 PreviousCenter;
        }

        private readonly struct Pulse
        {
            public Pulse(EntitySnapshot snapshot, float until) { Snapshot = snapshot; Until = until; }
            public EntitySnapshot Snapshot { get; }
            public float Until { get; }
        }

        private readonly struct Petal
        {
            public Petal(uint id, Vector2 position, float size, float angle)
            { Id = id; Position = position; Size = size; Angle = angle; }
            public uint Id { get; }
            public Vector2 Position { get; }
            public float Size { get; }
            public float Angle { get; }
        }

        private sealed class Ghost
        {
            public SpriteRenderer Renderer;
            public float Until;
        }

        private static readonly Dictionary<Transform, Shot> _shots = new Dictionary<Transform, Shot>();
        private static readonly List<Transform> _gone = new List<Transform>();
        private static readonly List<Pulse> _pulses = new List<Pulse>();
        private static readonly List<Petal> _petals = new List<Petal>(16);
        private static readonly Dictionary<uint, Ghost> _ghosts = new Dictionary<uint, Ghost>();
        private static readonly Stack<Ghost> _freeGhosts = new Stack<Ghost>();
        private static readonly List<uint> _expired = new List<uint>();
        private static readonly Dictionary<Sprite, uint> _spriteKeys = new Dictionary<Sprite, uint>();
        private static readonly Dictionary<uint, Sprite> _sprites = new Dictionary<uint, Sprite>();
        private static bool _loadedSprites;
        private static Sprite _circle, _box;
        private static uint _sceneHash;
        private static int _petalFrame = -1;

        private static class Native
        {
            internal static readonly Func<KanaeBomb, GameObject> Telegraph = BossChallengeBindings.Read<KanaeBomb, GameObject>("_telegraphGo");
            internal static readonly Func<KanaeBomb, Collider2D> Body = BossChallengeBindings.Read<KanaeBomb, Collider2D>("bodyCollider");
            internal static readonly Func<KanaeBomb, bool> InFlight = BossChallengeBindings.Read<KanaeBomb, bool>("_inFlight");
            internal static readonly Action<KanaeBomb, bool> SetInFlight = BossChallengeBindings.Write<KanaeBomb, bool>("_inFlight");
            internal static readonly Func<KanaeBomb, bool> Contact = BossChallengeBindings.Read<KanaeBomb, bool>("_explodeOnPlayerContact");
            internal static readonly Func<KanaeBomb, bool> Exploded = BossChallengeBindings.Read<KanaeBomb, bool>("_exploded");
            internal static readonly Func<KanaeBomb, float> Radius = BossChallengeBindings.Read<KanaeBomb, float>("explosionRadius");
            internal static readonly Func<KanaeBomb, float> FloorWidth = BossChallengeBindings.Read<KanaeBomb, float>("floorExplosionWidth");
            internal static readonly Func<KanaeBomb, float> FloorHeight = BossChallengeBindings.Read<KanaeBomb, float>("floorExplosionHeight");
            internal static readonly Func<KanaeBomb, KanaeBomb.ExplosionShape> Shape = BossChallengeBindings.Read<KanaeBomb, KanaeBomb.ExplosionShape>("explosionShape");
            internal static readonly Action<KanaeBomb> Explode = BossChallengeBindings.Bind<Action<KanaeBomb>>(typeof(KanaeBomb), "Explode", false);
            internal static readonly Func<KanaeBomb, bool> IsStuck = BossChallengeBindings.Bind<Func<KanaeBomb, bool>>(typeof(KanaeBomb), "get_IsShurikenStuck", false);
        }

        internal static bool CheckNativeBindings() => Native.Body != null;

        internal static void Track(Component source)
        {
            if (!BossChallengeRuntime.IsHostBattle || source == null) return;
            if (_sceneHash == 0)
            {
                var root = Singleton<GameManager>.Instance?.SceneTranslationManager?.CurrentSceneRoot;
                if (root == null) return;
                _sceneHash = AvatarStateUtil.HashScene(root.SceneName);
            }
            var shot = new Shot { Source = source, Renderer = source.GetComponentInChildren<SpriteRenderer>(true) };
            var body = source is KanaeBomb bomb ? Native.Body(bomb) : (source as KeeperAxe)?.Collider2D;
            shot.PreviousCenter = body != null ? body.bounds.center : source.transform.position;
            shot.Id = CoopRuntime.EntityIds.GetId(shot);
            _shots[source.transform] = shot;
        }

        internal static bool TryGetAxeSweep(HitInstance hit, out Vector2 from, out Vector2 to, out Vector2 extent)
        {
            from = to = extent = default;
            if (hit.OriginTransform == null || !_shots.TryGetValue(hit.OriginTransform, out var shot) ||
                !(shot.Source is KeeperAxe axe) || axe == null || !axe.isActiveAndEnabled ||
                axe.Collider2D == null || !axe.Collider2D.enabled) return false;
            var bounds = axe.Collider2D.bounds;
            from = shot.PreviousCenter;
            to = shot.PreviousCenter = bounds.center;
            extent = bounds.extents;
            return extent.x > 0f && extent.y > 0f;
        }

        internal static bool SweepOverlaps(Vector2 from, Vector2 to, Vector2 extent, Vector2 min, Vector2 max)
        {
            min -= extent;
            max += extent;
            if (to.x >= min.x && to.x <= max.x && to.y >= min.y && to.y <= max.y) return true;
            Vector2 delta = to - from;
            float length = delta.magnitude;
            return length > 0.001f && HitShapeMath.SegmentIntersectsAabb(from, delta / length, length, min, max, out _);
        }

        internal static void TickBombContact(KanaeBomb bomb)
        {
            if (!BossChallengeRuntime.IsHostBattle || _sceneHash == 0 || !_shots.TryGetValue(bomb.transform, out var shot)) return;
            var gm = Singleton<GameManager>.Instance;
            if (!AvatarStateUtil.TryGetActiveGameplayScene(gm, out var root) ||
                !EntitySyncRuntime.IsInScene(bomb, root.gameObject.scene)) return;
            var body = Native.Body(bomb);
            if (body == null || !body.enabled) return;
            var bounds = body.bounds;
            Vector2 from = shot.PreviousCenter;
            shot.PreviousCenter = bounds.center;
            if (!Native.Contact(bomb) || !Native.InFlight(bomb) || Native.Exploded(bomb) || Native.IsStuck(bomb)) return;

            var clones = PlayerCloneService.Clones;
            for (int i = 0; i < clones.Count; i++)
            {
                var pose = CombatSyncRuntime.GetHostCombatPose?.Invoke(clones[i].PlayerId, _sceneHash);
                if (pose == null) continue;
                CombatSyncRuntime.GetAvatarBounds(pose, out var min, out var max);
                if (!SweepOverlaps(from, bounds.center, bounds.extents, min, max)) continue;
                Native.SetInFlight(bomb, false);
                Native.Explode(bomb);
                return;
            }
        }

        internal static void CollectBombs(Scene scene, List<KanaeBomb> dst)
        {
            dst.Clear();
            foreach (var shot in _shots.Values)
                if (shot.Source is KanaeBomb bomb && bomb != null && bomb.isActiveAndEnabled &&
                    !bomb.IsDead && EntitySyncRuntime.IsInScene(bomb, scene)) dst.Add(bomb);
        }

        internal static void RecordImpact(HitInstance hit)
        {
            if (!hit.IsRanged || !(hit.Lifetime is OneShotLifetime)) return;
            var origin = hit.GetOriginPosition();
            if (hit.Lifetime.Detector is CircleOverlapDetector circle)
            {
                origin += new Vector2(circle.LocalOffset.x * hit.FaceDirection, circle.LocalOffset.y);
                AddPulse(BossChallengeHazard.Impact, origin, Vector2.one * (circle.Radius * 2f), 0f, 0, 0.24f);
            }
            else if (hit.Lifetime.Detector is BoxOverlapDetector box)
            {
                origin += new Vector2(box.LocalOffset.x * hit.FaceDirection, box.LocalOffset.y);
                AddPulse(BossChallengeHazard.Impact, origin, box.Size, box.Angle, BossChallengeHazard.Rectangle, 0.24f);
            }
        }

        internal static void RecordOrb(Vector2 center, float radius, float duration)
        {
            if (BossChallengeRuntime.IsHostBattle && duration > 0f)
                AddPulse(BossChallengeHazard.Warning, center, Vector2.one * (radius * 2f), 0f, 0, Mathf.Min(duration, 8f));
        }

        internal static void SampleArmedPetal(Vector2 position, float rotation, float size, float charge, float phase)
        {
            if (charge <= 0f || !BossChallengeRuntime.IsHostBattle) return;
            int frame = Time.frameCount;
            if (_petalFrame != frame)
            {
                _petalFrame = frame;
                _petals.Clear();
            }
            // The native petal phase is assigned at spawn and stays constant as the petal moves.
            // Reserve the high bit to keep these visual IDs apart from the entity registry.
            if (_petals.Count < 16)
                _petals.Add(new Petal(unchecked((uint)BitConverter.SingleToInt32Bits(phase)) | 0x80000000u,
                    position, size, rotation * Mathf.Rad2Deg));
        }

        private static void AddPulse(ushort archetype, Vector2 position, Vector2 size, float angle, byte flags, float ttl)
        {
            if (_pulses.Count >= MaxVisuals) _pulses.RemoveAt(0);
            uint id = CoopRuntime.EntityIds.GetId(new object());
            _pulses.Add(new Pulse(CreateVisual(id, archetype, position, size, angle, flags), Time.unscaledTime + ttl));
        }

        internal static void CollectHost(List<EntitySnapshot> dst, int maxEntities)
        {
            if (!BossChallengeRuntime.IsHostBattle) return;
            float now = Time.unscaledTime;
            for (int i = _pulses.Count - 1; i >= 0; i--)
            {
                var pulse = _pulses[i];
                if (now >= pulse.Until) _pulses.RemoveAt(i);
                else if (dst.Count < maxEntities) dst.Add(pulse.Snapshot);
            }
            _gone.Clear();
            foreach (var pair in _shots)
            {
                var shot = pair.Value;
                if (shot.Source == null || !shot.Source.gameObject.activeInHierarchy)
                {
                    _gone.Add(pair.Key);
                    continue;
                }
                if (dst.Count >= maxEntities) continue;
                if (shot.Source is KanaeBomb bomb && Native.Telegraph(bomb) is GameObject marker && marker != null && marker.activeInHierarchy)
                {
                    if (shot.WarningId == 0) shot.WarningId = CoopRuntime.EntityIds.GetId(new object());
                    bool box = Native.Shape(bomb) == KanaeBomb.ExplosionShape.FloorWide;
                    Vector2 size = box ? new Vector2(Native.FloorWidth(bomb), Native.FloorHeight(bomb)) : Vector2.one * (Native.Radius(bomb) * 2f);
                    Vector2 offset = box ? Vector2.up * (size.y * 0.5f) : Vector2.zero;
                    dst.Add(CreateVisual(shot.WarningId, BossChallengeHazard.Warning, (Vector2)marker.transform.position + offset,
                        size, 0f, box ? BossChallengeHazard.Rectangle : (byte)0));
                }
                if (dst.Count < maxEntities) dst.Add(CaptureProjectile(shot));
            }
            foreach (var key in _gone) _shots.Remove(key);
            if (Time.frameCount - _petalFrame <= 2)
                for (int i = 0; i < _petals.Count && dst.Count < maxEntities; i++)
                {
                    var petal = _petals[i];
                    dst.Add(CreateVisual(petal.Id, BossChallengeHazard.Warning, petal.Position,
                        new Vector2(petal.Size * 0.65f, petal.Size), petal.Angle, 0));
                }
        }

        private static EntitySnapshot CaptureProjectile(Shot shot)
        {
            var renderer = shot.Renderer;
            var sprite = renderer != null && renderer.enabled ? renderer.sprite : null;
            if (sprite == null || sprite.texture == null)
                return CreateVisual(shot.Id, BossChallengeHazard.Projectile, shot.Source.transform.position, Vector2.one, 0f, 0);
            var scale = renderer.transform.lossyScale;
            var bounds = sprite.bounds;
            Vector2 size = new Vector2(Mathf.Abs(scale.x) * bounds.size.x, Mathf.Abs(scale.y) * bounds.size.y);
            byte flags = 0;
            if (renderer.flipX ^ (scale.x < 0f)) flags |= BossChallengeHazard.FlipX;
            if (renderer.flipY ^ (scale.y < 0f)) flags |= BossChallengeHazard.FlipY;
            if (!_spriteKeys.TryGetValue(sprite, out uint spriteKey)) _spriteKeys[sprite] = spriteKey = SpriteKey(sprite);
            return CreateVisual(shot.Id, BossChallengeHazard.Projectile, renderer.bounds.center, size,
                renderer.transform.eulerAngles.z, flags, spriteKey);
        }

        private static EntitySnapshot CreateVisual(uint id, ushort archetype, Vector2 position, Vector2 size, float angle, byte flags, uint spriteKey = 0) =>
            new EntitySnapshot
            {
                EntityId = id, Archetype = archetype, PosX = position.x, PosY = position.y, Flags = flags,
                Extra = BossChallengeHazard.EncodeVisual(spriteKey, Mathf.Clamp(size.x, 0.05f, 128f), Mathf.Clamp(size.y, 0.05f, 128f),
                    Mathf.Repeat(angle, 360f))
            };

        private static uint SpriteKey(Sprite sprite) => Crc32.ComputeUtf8(sprite.name + "/" + sprite.texture.name);

        internal static void ApplyGuest(in EntitySnapshot entity, Scene scene)
        {
            if (!BossChallengeHazard.TryRead(in entity, out uint spriteKey, out float width, out float height, out float angle)) return;
            if (!_ghosts.TryGetValue(entity.EntityId, out var ghost))
            {
                if (_ghosts.Count >= MaxVisuals) return;
                while (_freeGhosts.Count > 0 && ghost?.Renderer == null) ghost = _freeGhosts.Pop();
                if (ghost?.Renderer == null)
                {
                    var go = new GameObject("INARI Online Challenge Effect");
                    SceneManager.MoveGameObjectToScene(go, scene);
                    ghost = new Ghost { Renderer = go.AddComponent<SpriteRenderer>() };
                    ghost.Renderer.sortingOrder = 15;
                }
                _ghosts[entity.EntityId] = ghost;
            }
            if (ghost.Renderer == null) return;
            ghost.Until = Time.unscaledTime + VisualTimeout;
            var sprite = ResolveSprite(spriteKey, (entity.Flags & BossChallengeHazard.Rectangle) != 0, out bool actualSprite);
            var renderer = ghost.Renderer;
            renderer.sprite = sprite;
            renderer.flipX = (entity.Flags & BossChallengeHazard.FlipX) != 0;
            renderer.flipY = (entity.Flags & BossChallengeHazard.FlipY) != 0;
            renderer.color = actualSprite ? Color.white : entity.Archetype switch
            {
                BossChallengeHazard.Warning => new Color(1f, 0.82f, 0.34f, 0.7f),
                BossChallengeHazard.Impact => new Color(1f, 0.44f, 0.2f, 0.85f),
                _ => new Color(1f, 0.7f, 0.54f)
            };
            float z = Singleton<GameManager>.Instance?.PlayerStateMachine?.transform.position.z ?? 0f;
            var transform = renderer.transform;
            transform.localScale = new Vector3(width / sprite.bounds.size.x, height / sprite.bounds.size.y, 1f);
            transform.SetPositionAndRotation(new Vector3(entity.PosX, entity.PosY, z), Quaternion.Euler(0f, 0f, angle));
            if (actualSprite) transform.position -= transform.TransformVector(sprite.bounds.center);
            if (!renderer.gameObject.activeSelf) renderer.gameObject.SetActive(true);
        }

        private static Sprite ResolveSprite(uint key, bool rectangle, out bool actualSprite)
        {
            actualSprite = false;
            if (key != 0)
            {
                if (!_loadedSprites)
                {
                    _loadedSprites = true;
                    foreach (var sprite in UnityEngine.Resources.FindObjectsOfTypeAll<Sprite>())
                        if (sprite != null && sprite.texture != null) _sprites.TryAdd(SpriteKey(sprite), sprite);
                }
                if (_sprites.TryGetValue(key, out var native) && native != null)
                {
                    actualSprite = true;
                    return native;
                }
            }
            return rectangle ? _box ??= MakeOutline(true) : _circle ??= MakeOutline(false);
        }

        private static Sprite MakeOutline(bool rectangle)
        {
            const int size = 32;
            var pixels = new Color32[size * size];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float dx = (x + 0.5f) / size - 0.5f;
                    float dy = (y + 0.5f) / size - 0.5f;
                    float edge = rectangle ? Mathf.Max(Mathf.Abs(dx), Mathf.Abs(dy)) : Mathf.Sqrt(dx * dx + dy * dy);
                    pixels[y * size + x] = new Color32(255, 255, 255, edge >= 0.5f ? (byte)0 : edge > 0.42f ? (byte)255 : (byte)37);
                }
            var texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
            texture.SetPixels32(pixels);
            texture.Apply(false, true);
            return Sprite.Create(texture, new Rect(0f, 0f, size, size), new Vector2(0.5f, 0.5f), size);
        }

        internal static void ExpireGuest()
        {
            if (_ghosts.Count == 0) return;
            float now = Time.unscaledTime;
            _expired.Clear();
            foreach (var pair in _ghosts)
            {
                var ghost = pair.Value;
                if (ghost.Renderer != null && now < ghost.Until) continue;
                if (ghost.Renderer != null)
                {
                    ghost.Renderer.gameObject.SetActive(false);
                    _freeGhosts.Push(ghost);
                }
                _expired.Add(pair.Key);
            }
            foreach (uint id in _expired) _ghosts.Remove(id);
        }

        internal static void Reset()
        {
            foreach (var ghost in _ghosts.Values)
                if (ghost.Renderer != null) UnityEngine.Object.Destroy(ghost.Renderer.gameObject);
            foreach (var ghost in _freeGhosts)
                if (ghost.Renderer != null) UnityEngine.Object.Destroy(ghost.Renderer.gameObject);
            _ghosts.Clear();
            _freeGhosts.Clear();
            _expired.Clear();
            _shots.Clear();
            _gone.Clear();
            _pulses.Clear();
            _petals.Clear();
            _petalFrame = -1;
            _spriteKeys.Clear();
            _sprites.Clear();
            _loadedSprites = false;
            _sceneHash = 0;
        }
    }
}
