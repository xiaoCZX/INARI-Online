using System;
using InariOnline.Core.Protocol;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    /// <summary>
    /// 客人端显示房主角色的显示镜像：克隆本地主角对象后关闭所有逻辑/物理/输入/相机组件，只保留渲染；
    /// 位置/朝向/动画由房主快照（PlayerId=0，权威姿态）驱动：位置经 RemoteAvatarSmoother 插值平滑，
    /// 位移突变（苦无瞬移/传送）直接吸附。名牌/信号/气泡也挂在这个角色上。
    /// </summary>
    public static class CoopRemotePlayerView
    {
        public static Transform HostTransform { get; private set; }
        public static bool Exists => HostTransform != null;
        public static bool Visible => _visible && HostTransform != null;
        private static GameObject _root;
        private static SpriteRenderer _sprite;
        private static CustomAnimator _customAnimator;
        private static int _lastState = -1;
        private static int _lastClimbMode = -1;
        private static int _lastActionSeq = -1;
        private static bool _visible = true;
        private static readonly RemoteAvatarSmoother _smoother = new RemoteAvatarSmoother();

        public static void SetVisible(bool visible)
        {
            _visible = visible;
            try
            {
                if (_root != null && _root.activeSelf != visible) _root.SetActive(visible);
                if (visible && _root != null) ApplyCurrentPosition();
            }
            catch (Exception) { }
        }

        public static void UpdateFromSnapshot(GameManager gm, in PlayerSnapshot host)
        {
            if (gm == null) return;
            if (_root == null) Create(gm, host);
            if (_root == null) return;
            try
            {
                if (!_root.activeSelf) { _root.SetActive(true); ApplyCurrentPosition(); }
                _visible = true;
                _smoother.Push(Time.unscaledTime, new Vector2(host.PosX, host.PosY), 2.0f);
                if (_sprite != null) _sprite.flipX = host.Facing == 0;
                PlayerAvatarAnimator.Apply(_customAnimator, host.State, host.ClimbMode, host.VelY, host.ActionSeq, ref _lastState, ref _lastClimbMode, ref _lastActionSeq);
            }
            catch (Exception) { }
        }

        /// <summary>每帧调用：按插值缓冲平滑更新镜像位置（与快照到达帧率解耦）。</summary>
        public static void Tick()
        {
            if (_root == null || !_visible) return;
            try { ApplyCurrentPosition(); }
            catch (Exception) { }
        }

        private static void ApplyCurrentPosition()
        {
            if (_root == null) return;
            Vector2 p = _smoother.Sample(Time.unscaledTime, 0.08f);
            var t = _root.transform;
            t.position = new Vector3(p.x, p.y, t.position.z);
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

                _customAnimator = AvatarProxyUtil.Prepare(root, out _sprite);
                _lastState = -1;
                _lastClimbMode = -1;
                _lastActionSeq = -1;
                _visible = true;
                _root = root;
                HostTransform = root.transform;
                _smoother.Reset(Time.unscaledTime, new Vector2(host.PosX, host.PosY));
                CoopLog.I("[HostView] 客人端已创建房主角色的显示镜像（快照权威姿态 + 平滑插值，不参与本地逻辑）");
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
            _customAnimator = null;
            _lastState = -1;
            _lastClimbMode = -1;
            _lastActionSeq = -1;
            _visible = true;
            _smoother.Clear();
        }
    }
}
