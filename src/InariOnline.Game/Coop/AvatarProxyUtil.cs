using System;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    /// <summary>
    /// 把 Instantiate 出来的主角副本改造成“纯显示代理”：关闭玩法逻辑/输入/碰撞/物理/相机/音频监听，
    /// 只保留 SpriteRenderer 与 CustomAnimator 用于播放姿态动画。客人端房主镜像与房主端客人代理共用。
    /// </summary>
    public static class AvatarProxyUtil
    {
        public static CustomAnimator Prepare(GameObject root, out SpriteRenderer sprite)
        {
            if (root == null) throw new ArgumentNullException(nameof(root));
            foreach (var mb in root.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null) continue;
                if (mb is CustomAnimator) continue; // 动画本身需要保持启用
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

            sprite = root.GetComponentInChildren<SpriteRenderer>();
            var machine = root.GetComponent<PlayerStateMachine>();
            var anim = machine != null ? machine.CustomAnimator : null;
            if (anim != null && !anim.IsInitialized)
            {
                try { anim.Initialize(machine.Collision2D); } catch (Exception) { }
            }
            return anim;
        }
    }
}
