using System;
using System.Collections.Generic;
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

        internal static void OnLocalThrow(ShurikenObject shuriken, PlayerStateMachine machine, uint scene)
        {
            Vector3 position = shuriken.transform.position;
            float angle = shuriken.transform.eulerAngles.z;
            var msg = new ShurikenFxMsg
            {
                Kind = 0, X = position.x, Y = position.y, Angle = angle,
                Speed = Mathf.Clamp(machine.CombatProfile.ShurikenSpeed, 1f, CombatPolicy.FxMaxSpeed),
                Range = Mathf.Clamp(shuriken.Range + shuriken.AdditiveDistance, 1f, CombatPolicy.FxMaxRange)
            };
            if (OnLocalFx != null && scene == CombatSyncRuntime.GetLocalScene() && ProtocolValidation.ValidateShurikenFx(msg))
            {
                OnLocalFx(scene, msg);
                LocalThrowsSent++;
            }
            CombatSyncRuntime.SendGuestThrow(machine, position, angle);
        }

        internal static void OnLocalDash(Vector2 start, Vector2 end, uint scene)
        {
            var msg = new ShurikenFxMsg { Kind = 1, X = start.x, Y = start.y, EndX = end.x, EndY = end.y };
            if (OnLocalFx == null || scene != CombatSyncRuntime.GetLocalScene() || !ProtocolValidation.ValidateShurikenFx(msg)) return;
            OnLocalFx(scene, msg);
            LocalDashesSent++;
        }

        public static void ApplyRemoteFx(ShurikenFxMsg msg)
        {
            if (!ProtocolValidation.ValidateShurikenFx(msg) || msg.Stamp.SceneHash == 0 || msg.Stamp.SceneHash != CombatSyncRuntime.GetLocalScene()) return;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (msg.Kind == 1)
                {
                    var start = new Vector2(msg.X, msg.Y);
                    var end = new Vector2(msg.EndX, msg.EndY);
                    gm.ObjectPoolingManager.PlayerRunTimeEffectManager.CreateRange(start, end, unscaledTime: true);
                    gm.BackgroundDecalManager.SpreadShurikenTrail(start, end);
                }
                else if (!Spawn(gm, msg)) return;
                RemoteApplied++;
            }
            catch (Exception ex) { CoopLog.W("[ShurikenFx] 应用远端特效失败：" + ex.Message); }
        }

        private struct Flight
        {
            public SpriteRenderer Renderer;
            public Vector2 Direction;
            public float Speed, Remaining;
            public uint Scene;
        }

        private const int PoolCapacity = 32;
        private static readonly List<Flight> Active = new List<Flight>(PoolCapacity);
        private static readonly Stack<SpriteRenderer> Available = new Stack<SpriteRenderer>(PoolCapacity);

        private static bool Spawn(GameManager gm, ShurikenFxMsg msg)
        {
            if (Active.Count >= PoolCapacity || gm == null ||
                !gm.ObjectPoolingManager.ProjectilePoolingManager.TryGetPrefab("Shuriken", out var prefab) || prefab == null) return false;
            var template = prefab.GetComponentInChildren<SpriteRenderer>(true);
            if (template == null || template.sprite == null) return false;

            SpriteRenderer renderer = null;
            while (renderer == null && Available.Count > 0) renderer = Available.Pop();
            if (renderer == null) renderer = new GameObject("InariOnline Remote Kunai").AddComponent<SpriteRenderer>();
            try
            {
                renderer.sprite = template.sprite;
                renderer.color = template.color;
                renderer.sharedMaterial = template.sharedMaterial;
                renderer.sortingLayerID = template.sortingLayerID;
                renderer.sortingOrder = template.sortingOrder;
                renderer.flipX = template.flipX;
                renderer.flipY = template.flipY;
                renderer.transform.localScale = template.transform.lossyScale;
                renderer.transform.SetPositionAndRotation(new Vector3(msg.X, msg.Y, prefab.transform.position.z), Quaternion.Euler(0f, 0f, msg.Angle));
                renderer.gameObject.SetActive(true);
                float radians = msg.Angle * Mathf.Deg2Rad;
                Active.Add(new Flight
                {
                    Renderer = renderer, Direction = new Vector2(Mathf.Cos(radians), Mathf.Sin(radians)),
                    Speed = msg.Speed, Remaining = Mathf.Min(msg.Range, msg.Speed * 3f), Scene = msg.Stamp.SceneHash
                });
                return true;
            }
            catch
            {
                if (renderer != null) UnityEngine.Object.Destroy(renderer.gameObject);
                throw;
            }
        }

        public static void Tick(uint scene)
        {
            for (int i = Active.Count - 1; i >= 0; i--)
            {
                var flight = Active[i];
                if (flight.Renderer != null && flight.Scene == scene && flight.Remaining > 0f)
                {
                    float step = Mathf.Min(flight.Speed * Time.unscaledDeltaTime, flight.Remaining);
                    flight.Renderer.transform.position += (Vector3)(flight.Direction * step);
                    flight.Remaining -= step;
                    Active[i] = flight;
                    continue;
                }
                if (flight.Renderer != null)
                {
                    flight.Renderer.gameObject.SetActive(false);
                    Available.Push(flight.Renderer);
                }
                Active.RemoveAt(i);
            }
        }

        public static void Clear()
        {
            foreach (var flight in Active)
                if (flight.Renderer != null) UnityEngine.Object.Destroy(flight.Renderer.gameObject);
            foreach (var renderer in Available)
                if (renderer != null) UnityEngine.Object.Destroy(renderer.gameObject);
            Active.Clear();
            Available.Clear();
        }
    }
}
