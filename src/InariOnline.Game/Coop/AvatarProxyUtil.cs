using System;
using System.Reflection;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    /// <summary>
    /// 把 Instantiate 出来的主角副本改造成“纯显示代理”：关闭玩法逻辑/输入/碰撞/物理/相机/音频监听，
    /// 只保留 SpriteRenderer 与 CustomAnimator 用于播放姿态动画。客人端房主镜像与房主端客人代理共用。
    /// </summary>
    public static class AvatarProxyUtil
    {
        private const BindingFlags PrivateFields = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly FieldInfo[] ShurikenAimFields =
        {
            ShurikenAimField("shurikenObjAim"), ShurikenAimField("shurikenAimHolder"), ShurikenAimField("gamePadAimIconRoot"),
            ShurikenAimField("gamePadAimPointer"), ShurikenAimField("gamePadAimOutline"),
            ShurikenAimField("gamePadAimLineRenderer"), ShurikenAimField("shurikenAimPointer")
        };
        private static readonly FieldInfo Cursor = typeof(ShurikenCursorController).GetField("cursor", PrivateFields);
        private static readonly FieldInfo CursorImage = typeof(ShurikenCursorController).GetField("cursorImg", PrivateFields);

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

            var machine = root.GetComponent<PlayerStateMachine>();
            var anim = machine != null ? machine.CustomAnimator : null;
            HideShurikenAim(root, machine != null ? machine.ShurikenModule : null);
            sprite = anim != null && anim.SpriteRenderer != null ? anim.SpriteRenderer : root.GetComponentInChildren<SpriteRenderer>();
            if (anim != null && !anim.IsInitialized)
            {
                try { anim.Initialize(machine.Collision2D); } catch (Exception) { }
            }
            return anim;
        }

        private static FieldInfo ShurikenAimField(string name)
        {
            var field = typeof(PlayerShurikenModule).GetField(name, PrivateFields);
            if (field == null) CoopLog.W($"[Avatar] 无法定位苦无指示字段 {name}");
            return field;
        }

        private static void HideShurikenAim(GameObject root, PlayerShurikenModule module)
        {
            var animators = root.GetComponentsInChildren<CustomAnimator>(true);
            if (module != null)
            {
                foreach (var field in ShurikenAimFields)
                    HideIndicator(root, field?.GetValue(module), animators);
            }
            foreach (var controller in root.GetComponentsInChildren<ShurikenCursorController>(true))
            {
                controller.enabled = false;
                HideIndicator(root, Cursor?.GetValue(controller), animators);
                HideIndicator(root, CursorImage?.GetValue(controller), animators);
            }
        }

        private static void HideIndicator(GameObject root, object value, CustomAnimator[] animators)
        {
            var target = value as GameObject;
            if (value is Component component && component != null) target = component.gameObject;
            if (target == null) return;
            if (!target.transform.IsChildOf(root.transform))
            {
                CoopLog.W($"[Avatar] {root.name} 的苦无指示 {target.name} 指向副本外部");
                return;
            }

            if (value is Behaviour behaviour) { behaviour.enabled = false; return; }
            if (value is Renderer renderer)
            {
                foreach (var anim in animators)
                    if (anim.SpriteRenderer == renderer) return;
                renderer.enabled = false;
                return;
            }

            if (target == root) return;
            foreach (var anim in animators)
                if (anim.SpriteRenderer != null && anim.SpriteRenderer.transform.IsChildOf(target.transform)) return;
            foreach (var childRenderer in target.GetComponentsInChildren<Renderer>(true)) childRenderer.enabled = false;
            target.SetActive(false);
        }
    }
}
