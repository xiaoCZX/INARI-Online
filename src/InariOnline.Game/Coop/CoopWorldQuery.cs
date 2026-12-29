using System;
using System.Collections.Generic;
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

        /// <summary>把房主世界中的某个玩家（0=房主本人，1..3=客人克隆体）传送到指定位置。</summary>
        public static bool TeleportPlayer(PlayerId id, Vector3 targetPosition)
        {
            try
            {
                if (id.Value == 0)
                {
                    var gm = Singleton<GameManager>.Instance;
                    if (gm == null || gm.PlayerStateMachine == null) return false;
                    var cur = gm.PlayerStateMachine.transform.position;
                    targetPosition.z = cur.z;
                    gm.PlayerStateMachine.OnTeleport(targetPosition, false);
                    CoopLog.I($"[Gather] 房主角色传送到 ({targetPosition.x:0.0},{targetPosition.y:0.0})");
                    return true;
                }
                var h = PlayerCloneService.Find(id.Value);
                if (h == null || h.Machine == null) return false;
                if (h.IsProxy)
                {
                    targetPosition.z = h.Root.transform.position.z;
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
