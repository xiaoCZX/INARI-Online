using System;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    /// <summary>
    /// 客人端用房主快照驱动同场队友的显示镜像。每个槽位独立插值，镜像只保留渲染和动画。
    /// </summary>
    public sealed class CoopRemotePlayerView
    {
        private static readonly CoopRemotePlayerView[] Views = new CoopRemotePlayerView[ProtocolConstants.MaxPlayers];
        private readonly byte _playerId;
        private readonly RemoteAvatarSmoother _smoother = new RemoteAvatarSmoother();
        private GameObject _root;
        private SpriteRenderer _sprite;
        private CustomAnimator _customAnimator;
        private int _lastState = -1;
        private int _lastClimbMode = -1;
        private int _lastActionSeq = -1;
        private uint _sceneHash;
        private PlayerSnapshot _latest;

        private CoopRemotePlayerView(byte playerId) => _playerId = playerId;

        private bool Visible => _root != null && _root.activeInHierarchy;

        public static Transform GetVisibleTransform(byte playerId)
        {
            if (!ProtocolValidation.IsPlayerId(playerId)) return null;
            var view = Views[playerId];
            return view?.Visible == true ? view._root.transform : null;
        }

        internal static void UpdateFromSnapshot(Snapshot snapshot, byte localPlayerId)
        {
            if (snapshot == null)
            {
                ClearPose();
                return;
            }
            int visiblePlayers = 0;
            if (snapshot.SceneHash != 0)
            {
                foreach (var player in snapshot.Players ?? Array.Empty<PlayerSnapshot>())
                {
                    byte id = player.PlayerId;
                    if (id == localPlayerId || !ProtocolValidation.IsPlayerId(id) || (player.Flags & AvatarStateUtil.FlagVisible) == 0) continue;
                    var view = Views[id] ??= new CoopRemotePlayerView(id);
                    view.UpdatePose(snapshot.SceneHash, player);
                    visiblePlayers |= 1 << id;
                }
            }
            for (int id = 0; id < Views.Length; id++)
                if ((visiblePlayers & (1 << id)) == 0) Views[id]?.Clear();
        }

        private void UpdatePose(uint sceneHash, in PlayerSnapshot player)
        {
            if (_sceneHash != sceneHash) Hide();
            _sceneHash = sceneHash;
            _latest = player;
            if (Visible) _smoother.Push(Time.unscaledTime, new Vector2(player.PosX, player.PosY), 2f);
        }

        internal static void ClearPose()
        {
            foreach (var view in Views) view?.Clear();
        }

        private void Clear()
        {
            _sceneHash = 0;
            _latest = default;
            _smoother.Clear();
            Hide();
        }

        private void Hide()
        {
            if (_root != null && _root.activeSelf) _root.SetActive(false);
        }

        /// <summary>每帧检查关卡与镜像可见性，并更新插值位置。</summary>
        public static void Tick()
        {
            if (CoopRuntime.Role != CoopNetRole.Guest) return;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                uint sceneHash = CoopRuntime.InSession ? AvatarStateUtil.GetVisibleSceneHash(gm) : 0u;
                foreach (var view in Views) view?.Tick(gm, sceneHash);
            }
            catch (Exception) { ClearPose(); }
        }

        private void Tick(GameManager gm, uint localSceneHash)
        {
            try
            {
                if (!CoopEntityBalancePolicy.SameScene(localSceneHash, _sceneHash))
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

        private void Create(GameManager gm, in PlayerSnapshot player)
        {
            string logTag = _playerId == 0 ? "[HostView]" : "[PlayerView]";
            GameObject root = null;
            try
            {
                var src = gm.PlayerStateMachine;
                if (src == null || src.gameObject == null) return;
                var pos = new Vector3(player.PosX, player.PosY, src.transform.position.z);
                root = UnityEngine.Object.Instantiate(src.gameObject, pos, src.transform.rotation);
                root.name = $"InariOnline_View_P{_playerId}";

                _customAnimator = AvatarProxyUtil.Prepare(root, out _sprite);
                root.SetActive(false);
                _root = root;
                CoopLog.I($"{logTag} 客人端已创建 P{_playerId} 的显示镜像");
            }
            catch (Exception ex)
            {
                if (root != null)
                {
                    root.SetActive(false);
                    UnityEngine.Object.Destroy(root);
                }
                CoopLog.W($"{logTag} 创建 P{_playerId} 的显示镜像失败：{ex.GetType().Name}: {ex.Message}");
                _root = null;
            }
        }

        public static void Destroy()
        {
            ClearPose();
            foreach (var view in Views)
                try { if (view?._root != null) UnityEngine.Object.Destroy(view._root); } catch (Exception) { }
            Array.Clear(Views, 0, Views.Length);
        }
    }
}
