using System;
using System.Collections.Generic;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using UnityEngine;

namespace InariOnline.Game.Coop
{
    /// <summary>房主侧世界查询：BOSS 战状态（是否开战 + 哪些玩家在战斗场地内）与玩家传送。</summary>
    public static class CoopWorldQuery
    {
        private static readonly List<BossBlackboard> _bosses = new List<BossBlackboard>(8);

        public static bool GetPlayerPosition(PlayerId id, out Vector3 position)
        {
            position = default;
            try
            {
                if (id.Value == 0)
                {
                    var gm = Singleton<GameManager>.Instance;
                    if (gm == null || gm.PlayerStateMachine == null) return false;
                    position = gm.PlayerStateMachine.transform.position;
                    return true;
                }
                var h = PlayerCloneService.Find(id.Value);
                if (h == null) return false;
                if (h.IsProxy && h.LastAvatar != null)
                {
                    // 客人显示代理：使用最新权威姿态坐标（即使因场景不同/暂未显示，根节点位置可能未更新）
                    float z = h.Root != null ? h.Root.transform.position.z : 0f;
                    position = new Vector3(h.LastAvatar.PosX, h.LastAvatar.PosY, z);
                    return true;
                }
                position = h.Root != null ? h.Root.transform.position : h.Machine.transform.position;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// 扫描本机世界已开战 BOSS：返回是否有 BOSS 已开战，以及本机主角是否处于某个已开战 BOSS 的 Arena 内。
        /// 房主用于判定自己；客人用于判定自己的本地世界（客人本地世界与房主世界各自独立模拟 BOSS）。
        /// </summary>
        public static bool GetLocalPlayerBossFightState(out bool anyBossStarted)
        {
            anyBossStarted = false;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null || gm.PlayerStateMachine == null) return false;
                gm.GetBossesNonAlloc(_bosses);
                if (_bosses.Count == 0) return false;
                Vector3 pp = gm.PlayerStateMachine.transform.position;
                var p2 = new Vector2(pp.x, pp.y);
                bool inside = false;
                for (int b = 0; b < _bosses.Count; b++)
                {
                    var boss = _bosses[b];
                    if (boss == null || !boss.IsBossStarted) continue;
                    anyBossStarted = true;
                    BossArena arena;
                    try { arena = boss.Arena; } catch (Exception) { arena = null; }
                    if (arena != null && arena.Contains(p2)) inside = true;
                }
                return inside;
            }
            catch (Exception ex)
            {
                CoopLog.W("[BossQuery] 查询本机 BOSS 战状态异常：" + ex.Message);
                return false;
            }
        }

        /// <summary>扫描当前所有已开战 BOSS 的 Arena，判断每个玩家（房主 0、克隆客人 1..3）是否处于 BOSS 战中。</summary>
        public static bool GetBossFightState(List<PlayerId> playersInBossFight)
        {
            playersInBossFight.Clear();
            bool anyBossStarted = false;
            try
            {
                var gm = Singleton<GameManager>.Instance;
                if (gm == null) return false;
                gm.GetBossesNonAlloc(_bosses);
                if (_bosses.Count == 0) return false;

                bool[] inside = new bool[4];
                for (int b = 0; b < _bosses.Count; b++)
                {
                    var boss = _bosses[b];
                    if (boss == null || !boss.IsBossStarted) continue;
                    anyBossStarted = true;
                    BossArena arena;
                    try { arena = boss.Arena; } catch (Exception) { arena = null; }
                    if (arena == null) continue;
                    for (byte id = 0; id < 4; id++)
                    {
                        Vector3 p;
                        if (!GetPlayerPosition(new PlayerId(id), out p)) continue;
                        if (arena.Contains(new Vector2(p.x, p.y))) inside[id] = true;
                    }
                }
                if (!anyBossStarted) return false;
                for (byte id = 0; id < 4; id++)
                    if (inside[id]) playersInBossFight.Add(new PlayerId(id));
                return true;
            }
            catch (Exception ex)
            {
                CoopLog.W("[BossQuery] 查询 BOSS 战状态异常：" + ex.Message);
                return false;
            }
        }

        private static float _nextCutsceneScan;
        private static bool _cutsceneScanActive;

        /// <summary>本地当前是否有 TimelineModulePlayer 正在播放过场（用于过场期间隐藏远端玩家镜像/代理，避免多余错位模型）。</summary>
        public static bool IsLocalCutsceneActive()
        {
            try
            {
                float now = Time.unscaledTime;
                if (now < _nextCutsceneScan) return _cutsceneScanActive;
                _nextCutsceneScan = now + 0.15f;
                var all = UnityEngine.Resources.FindObjectsOfTypeAll<TimelineModulePlayer>();
                bool active = false;
                for (int i = 0; i < all.Length; i++)
                {
                    var t = all[i];
                    if (t != null && t.gameObject != null && t.gameObject.activeInHierarchy && t.IsPlaybackActive) { active = true; break; }
                }
                _cutsceneScanActive = active;
                return active;
            }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// 安全传送本地主角到目标坐标：OnTeleport → 吸附到脚下地面/墙面；若目标位置在本地世界里是虚空
        /// （例如对方所在 BOSS 房/区域在本地尚未加载）找不到任何可站立地面，则回滚到原位置并返回 false，避免掉入虚空。
        /// </summary>
        public static bool TeleportLocalPlayerSafe(PlayerStateMachine machine, Vector3 targetPosition, out string reason)
        {
            reason = null;
            if (machine == null) { reason = "玩家不存在"; return false; }
            Vector3 prev = machine.transform.position;
            if (!ProtocolValidation.IsCheckpointPosition(targetPosition.x, targetPosition.y) || !ProtocolValidation.IsCheckpointPosition(prev.z, 0f))
            {
                reason = "invalid teleport coordinates";
                return false;
            }
            try
            {
                targetPosition.z = prev.z;
                machine.OnTeleport(targetPosition, false);
                var col = machine.Collision2D;
                if (col == null) return true;
                try
                {
                    if (col.IsClimb()) col.StickToGround(10f);
                    else col.PlaceOnFloorBelow(64f);
                }
                catch (Exception) { }
                bool safe = false;
                try
                {
                    var ci = col.CollisionInfo;
                    safe = ci.below || ci.climbingWall || ci.climbingCeil || col.IsClimb();
                }
                catch (Exception) { safe = true; }
                if (!safe)
                {
                    try
                    {
                        machine.OnTeleport(prev, false);
                        if (col.IsClimb()) col.StickToGround(10f); else col.PlaceOnFloorBelow(64f);
                    }
                    catch (Exception) { }
                    reason = "目的地没有可站立的地面（对方所在区域可能尚未在本地加载）";
                    CoopLog.W($"[Gather] 安全传送回滚：({targetPosition.x:0.0},{targetPosition.y:0.0}) 无地面，保持在 ({prev.x:0.0},{prev.y:0.0})");
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                try { machine.OnTeleport(prev, false); } catch (Exception) { }
                CoopLog.W("[Gather] 安全传送异常：" + ex.Message);
                return false;
            }
        }

        /// <summary>把房主世界中的某个玩家（0=房主本人，1..3=客人克隆体/显示代理）传送到指定位置。</summary>
        public static bool TeleportPlayer(PlayerId id, Vector3 targetPosition)
        {
            if (!ProtocolValidation.IsCheckpointPosition(targetPosition.x, targetPosition.y)) return false;
            try
            {
                if (id.Value == 0)
                {
                    var gm = Singleton<GameManager>.Instance;
                    if (gm == null || gm.PlayerStateMachine == null) return false;
                    if (!TeleportLocalPlayerSafe(gm.PlayerStateMachine, targetPosition, out var why))
                    {
                        CoopLog.W("[Gather] 房主角色传送失败：" + why);
                        return false;
                    }
                    CoopLog.I($"[Gather] 房主角色传送到 ({targetPosition.x:0.0},{targetPosition.y:0.0})");
                    return true;
                }
                var h = PlayerCloneService.Find(id.Value);
                if (h == null || h.Machine == null) return false;
                if (h.IsProxy)
                {
                    targetPosition.z = h.Root.transform.position.z;
                    if (!ProtocolValidation.IsCheckpointPosition(targetPosition.z, 0f)) return false;
                    PlayerCloneService.TeleportProxy(id.Value, targetPosition);
                    CoopLog.I($"[Gather] 客人显示代理 P{id.Value} 传送到 ({targetPosition.x:0.0},{targetPosition.y:0.0})");
                    return true;
                }
                var cloneCur = h.Machine.transform.position;
                targetPosition.z = cloneCur.z;
                h.Machine.OnTeleport(targetPosition, false);
                CoopLog.I($"[Gather] 客人克隆 P{id.Value} 传送到 ({targetPosition.x:0.0},{targetPosition.y:0.0})");
                return true;
            }
            catch (Exception ex)
            {
                CoopLog.W($"[Gather] 传送 P{id.Value} 异常：{ex.Message}");
                return false;
            }
        }
    }
}
