using System;
using InariOnline.Core.Protocol;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    /// <summary>其他玩家投掷苦无与苦无闪现（ShurikenTeleport）特效同步：本地触发→上报/广播；远端收到后以纯视觉方式复现，不结算伤害。</summary>
    public static class ShurikenFxRuntime
    {
        public static Action<ShurikenFxMsg> OnLocalFx;
        public static int LocalThrowsSent { get; private set; }
        public static int LocalDashesSent { get; private set; }
        public static int RemoteApplied { get; private set; }

        public static void OnLocalThrow(float x, float y, float angle, float speed, float range)
        {
            try
            {
                if (!CoopRuntime.InSession) return;
                LocalThrowsSent++;
                OnLocalFx?.Invoke(new ShurikenFxMsg { Kind = 0, X = x, Y = y, Angle = angle, Speed = speed > 0.1f ? speed : 20f, Range = range > 0.1f ? range : 20f });
            }
            catch (Exception) { }
        }

        public static void OnLocalDash(Vector2 start, Vector2 end)
        {
            try
            {
                if (!CoopRuntime.InSession) return;
                LocalDashesSent++;
                OnLocalFx?.Invoke(new ShurikenFxMsg { Kind = 1, X = start.x, Y = start.y, EndX = end.x, EndY = end.y });
            }
            catch (Exception) { }
        }

        public static void ApplyRemoteFx(ShurikenFxMsg msg)
        {
            if (msg == null) return;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null) return;
                RemoteApplied++;
                if (msg.Kind == 1)
                {
                    Vector3 a = new Vector3(msg.X, msg.Y, 0f);
                    Vector3 b = new Vector3(msg.EndX, msg.EndY, 0f);
                    try { gm.ObjectPoolingManager.PlayerRunTimeEffectManager.CreateRange(a, b, unscaledTime: true); } catch (Exception) { }
                    try { gm.BackgroundDecalManager.SpreadShurikenTrail(new Vector2(msg.X, msg.Y), new Vector2(msg.EndX, msg.EndY)); } catch (Exception) { }
                    return;
                }
                SpawnRemoteShuriken(gm, msg);
            }
            catch (Exception ex) { CoopLog.W("[ShurikenFx] 应用远端苦无特效异常：" + ex.Message); }
        }

        private static void SpawnRemoteShuriken(GameManager gm, ShurikenFxMsg msg)
        {
            var psm = gm.PlayerStateMachine;
            if (psm == null || psm.Entity == null) return;
            ShurikenObject s = null;
            try { s = gm.ObjectPoolingManager.ProjectilePoolingManager.Pop("Shuriken") as ShurikenObject; } catch (Exception) { }
            if (s == null) return;
            try
            {
                foreach (var col in s.GetComponentsInChildren<Collider2D>(true)) col.enabled = false; // 纯视觉：不触发任何碰撞/伤害
                var t = s.transform;
                t.position = new Vector3(msg.X, msg.Y, t.position.z);
                t.eulerAngles = new Vector3(0f, 0f, msg.Angle);
                try { if (s.rigid != null) s.rigid.linearVelocity = Vector2.zero; } catch (Exception) { }
                s.Shoot(0, msg.Speed, psm.Entity);
                s.AdditiveDistance = 100000f; // 防止因“本地玩家位置”与发射者位置不同被提前回收
                float life = Mathf.Clamp(msg.Range / Mathf.Max(1f, msg.Speed), 0.2f, 5f) + 0.1f;
                var vis = s.GetComponent<RemoteShurikenVisual>();
                if (vis == null) vis = s.gameObject.AddComponent<RemoteShurikenVisual>();
                vis.Track(s, life);
            }
            catch (Exception ex)
            {
                CoopLog.W("[ShurikenFx] 生成远端苦无视觉物异常：" + ex.Message);
                try { s.gameObject.SetActive(false); } catch (Exception) { }
            }
        }
    }

    /// <summary>远端苦无视觉物生命周期管理（到期安静回收，不触发本地玩家技能缓冲/连击逻辑）。</summary>
    public sealed class RemoteShurikenVisual : MonoBehaviour
    {
        private ShurikenObject _shuriken;
        private float _dieAt;

        public void Track(ShurikenObject shuriken, float life)
        {
            _shuriken = shuriken;
            _dieAt = Time.time + Mathf.Max(0.15f, life);
        }

        private void Update()
        {
            if (_shuriken == null) { Destroy(this); return; }
            if (Time.time < _dieAt) return;
            var s = _shuriken;
            _shuriken = null;
            try { s.TryDestroyShuriken(ShurikenObject.ShurikenDisappearType.Quiet); }
            catch (Exception) { try { if (s != null) s.gameObject.SetActive(false); } catch (Exception) { } }
            Destroy(this);
        }
    }
}
