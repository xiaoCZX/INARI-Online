using System;
using InariOnline.Core.Protocol;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    /// <summary>
    /// 客人端显示房主角色的“影子视图”：克隆本地主角对象后关闭所有逻辑/物理/输入/相机组件，只保留渲染；
    /// 位置/朝向由房主快照（PlayerId=0）驱动。这样客人也能看到房主操控的角色（名牌/信号/气泡也挂在这个角色上）。
    /// </summary>
    public static class CoopRemotePlayerView
    {
        public static Transform HostTransform { get; private set; }
        public static bool Exists => HostTransform != null;
        private static GameObject _root;
        private static SpriteRenderer _sprite;

        public static void UpdateFromSnapshot(GameManager gm, in PlayerSnapshot host)
        {
            if (gm == null) return;
            if (_root == null) Create(gm, host);
            if (_root == null) return;
            try
            {
                Vector3 target = new Vector3(host.PosX, host.PosY, _root.transform.position.z);
                _root.transform.position = Vector3.Lerp(_root.transform.position, target, 0.55f);
                if (_sprite != null) _sprite.flipX = host.Facing == 0;
            }
            catch (Exception) { }
        }

        private static void Create(GameManager gm, in PlayerSnapshot host)
        {
            try
            {
                var src = gm.PlayerStateMachine;
                if (src == null || src.gameObject == null) return;
                var pos = new Vector3(host.PosX, host.PosY, src.transform.position.z);
                var root = UnityEngine.Object.Instantiate(src.gameObject, pos, src.transform.rotation);
                root.name = "InariOnline_HostView";

                // 关闭全部玩法逻辑/输入/碰撞/物理/相机组件，只保留外观（Animator/SpriteRenderer 等）
                foreach (var mb in root.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (mb == null) continue;
                    if (mb is PlayerStateMachine || mb is PlayerInputController || mb is PlayerCollision2D)
                    {
                        mb.enabled = false;
                        continue;
                    }
                    string n = mb.GetType().Name;
                    if (n.IndexOf("Cinemachine", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("Camera", StringComparison.OrdinalIgnoreCase) >= 0)
                        mb.enabled = false;
                }
                foreach (var rb in root.GetComponentsInChildren<Rigidbody2D>(true))
                {
                    try { rb.simulated = false; rb.bodyType = RigidbodyType2D.Static; } catch (Exception) { }
                }
                foreach (var col in root.GetComponentsInChildren<Collider2D>(true)) col.enabled = false;
                foreach (var cam in root.GetComponentsInChildren<Camera>(true)) cam.enabled = false;
                foreach (var al in root.GetComponentsInChildren<AudioListener>(true)) al.enabled = false;

                _sprite = root.GetComponentInChildren<SpriteRenderer>();
                _root = root;
                HostTransform = root.transform;
                CoopLog.I("[HostView] 客人端已创建房主角色的显示镜像（只跟随快照移动，不参与本地逻辑）");
            }
            catch (Exception ex)
            {
                CoopLog.W("[HostView] 创建房主角色镜像失败：" + ex.GetType().Name + ": " + ex.Message);
                _root = null;
                HostTransform = null;
            }
        }

        public static void Destroy()
        {
            try { if (_root != null) UnityEngine.Object.Destroy(_root); } catch (Exception) { }
            _root = null;
            HostTransform = null;
            _sprite = null;
        }
    }
}
