using System;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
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
        public static bool Visible => _root != null && _root.activeInHierarchy;
        private static GameObject _root;
        private static SpriteRenderer _sprite;
        private static CustomAnimator _customAnimator;
        private static int _lastState = -1;
        private static int _lastClimbMode = -1;
        private static int _lastActionSeq = -1;
        private static uint _sceneHash;
        private static PlayerSnapshot _latest;
        private static readonly RemoteAvatarSmoother _smoother = new RemoteAvatarSmoother();

        public static void UpdateFromSnapshot(uint sceneHash, in PlayerSnapshot host)
        {
            if (sceneHash == 0 || (host.Flags & AvatarStateUtil.FlagVisible) == 0)
            {
                ClearPose();
                return;
            }
            if (_sceneHash != sceneHash) Hide();
            _sceneHash = sceneHash;
            _latest = host;
            if (Visible) _smoother.Push(Time.unscaledTime, new Vector2(host.PosX, host.PosY), 2f);
        }

        internal static void ClearPose()
        {
            _sceneHash = 0;
            _latest = default;
            _smoother.Clear();
            Hide();
        }

        private static void Hide()
        {
            if (_root != null && _root.activeSelf) _root.SetActive(false);
        }

        /// <summary>每帧检查关卡与镜像可见性，并更新插值位置。</summary>
        public static void Tick()
        {
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (_sceneHash == 0 || CoopRuntime.Role != CoopNetRole.Guest || !CoopRuntime.InSession ||
                    !CoopEntityBalancePolicy.SameScene(AvatarStateUtil.GetVisibleSceneHash(gm), _sceneHash))
                {
                    Hide();
                    return;
                }

                if (_root == null) Create(gm, _latest);
                if (_root == null) return;
                float now = Time.unscaledTime;
                if (!_root.activeSelf)
                {
                    _smoother.Reset(now, new Vector2(_latest.PosX, _latest.PosY));
                    PlayerAvatarAnimator.Reset(ref _lastState, ref _lastClimbMode, ref _lastActionSeq);
                }
                Vector2 p = _smoother.Sample(now, 0.08f);
                var t = _root.transform;
                t.position = new Vector3(p.x, p.y, t.position.z);
                if (!_root.activeSelf) _root.SetActive(true);
                if (_sprite != null) _sprite.flipX = _latest.Facing == 0;
                PlayerAvatarAnimator.Apply(_customAnimator, _latest.State, _latest.ClimbMode, _latest.VelY, _latest.ActionSeq,
                    ref _lastState, ref _lastClimbMode, ref _lastActionSeq);
            }
            catch (Exception) { Hide(); }
        }

        private static void Create(GameManager gm, in PlayerSnapshot host)
        {
            GameObject root = null;
            try
            {
                var src = gm.PlayerStateMachine;
                if (src == null || src.gameObject == null) return;
                var pos = new Vector3(host.PosX, host.PosY, src.transform.position.z);
                root = UnityEngine.Object.Instantiate(src.gameObject, pos, src.transform.rotation);
                root.name = "InariOnline_HostView";

                _customAnimator = AvatarProxyUtil.Prepare(root, out _sprite);
                root.SetActive(false);
                _root = root;
                HostTransform = root.transform;
                CoopLog.I("[HostView] 客人端已创建房主角色的显示镜像（快照权威姿态 + 平滑插值，不参与本地逻辑）");
            }
            catch (Exception ex)
            {
                if (root != null)
                {
                    root.SetActive(false);
                    UnityEngine.Object.Destroy(root);
                }
                CoopLog.W("[HostView] 创建房主角色镜像失败：" + ex.GetType().Name + ": " + ex.Message);
                _root = null;
                HostTransform = null;
            }
        }

        public static void Destroy()
        {
            ClearPose();
            try { if (_root != null) UnityEngine.Object.Destroy(_root); } catch (Exception) { }
            _root = null;
            HostTransform = null;
            _sprite = null;
            _customAnimator = null;
            PlayerAvatarAnimator.Reset(ref _lastState, ref _lastClimbMode, ref _lastActionSeq);
        }
    }
}
