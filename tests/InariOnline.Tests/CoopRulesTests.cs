using System.Linq;
using InariOnline.Core.Rules;
using Xunit;

namespace InariOnline.Tests
{
    public class RespawnRuleEngineTests
    {
        private static readonly PlayerId A = new PlayerId(0);
        private static readonly PlayerId B = new PlayerId(1);
        private static readonly PlayerId C = new PlayerId(2);

        private static RespawnRuleEngine Create(DeathMode mode, DeathPenaltyOptions penalty = null) =>
            new RespawnRuleEngine(mode, penalty ?? new DeathPenaltyOptions(), new[] { A, B, C });

        [Fact]
        public void Mode1_DeadPlayer_Spectates_UntilNewRespawnPointActivated()
        {
            var e = Create(DeathMode.SpectateUntilNextRespawnPoint);
            var r = e.OnPlayerDied(B, 100f);
            Assert.Equal(float.PositiveInfinity, r.WaitSeconds);
            Assert.True(e.GetState(B).IsDead);
            Assert.True(e.GetState(B).IsSpectating);
            Assert.True(float.IsPositiveInfinity(e.GetState(B).RespawnReadyAtSeconds));

            // 时间流逝不会自动复活
            Assert.Empty(e.Tick(1000f));
            Assert.False(e.TryRespawn(B, 1000f));
            Assert.True(e.GetState(B).IsDead);

            // 新重生点激活：B 立即复活
            var outcome = e.OnRespawnPointActivated(1, 1001f);
            Assert.True(outcome.IsNewRespawnPoint);
            Assert.Equal(new[] { B }, outcome.Revived.ToArray());
            Assert.False(e.GetState(B).IsDead);
            Assert.Equal(1, e.GetState(B).RespawnPointIndex);
        }

        [Fact]
        public void RevisitingOldRespawnPoint_DoesNothing()
        {
            var e = Create(DeathMode.SpectateUntilNextRespawnPoint);
            e.OnRespawnPointActivated(2, 10f);
            e.OnPlayerDied(A, 20f);
            var old = e.OnRespawnPointActivated(1, 30f);
            Assert.False(old.IsNewRespawnPoint);
            Assert.Empty(old.Revived);
            Assert.True(e.GetState(A).IsDead);

            var same = e.OnRespawnPointActivated(2, 31f);
            Assert.False(same.IsNewRespawnPoint);
            Assert.True(e.GetState(A).IsDead);
        }

        [Fact]
        public void Mode2_DefaultPenalty_IncreasesWithDeaths_AndCaps()
        {
            var options = new DeathPenaltyOptions { Enabled = true, BaseDelaySeconds = 3f, IncrementPerDeathSeconds = 2f, MaxDelaySeconds = 8f };
            var e = Create(DeathMode.RespawnAtLastRespawnPoint, options);

            // 第 1 次死：3 秒
            var d1 = e.OnPlayerDied(A, 0f);
            Assert.Equal(3f, d1.WaitSeconds);
            Assert.Equal(3f, e.GetState(A).RespawnReadyAtSeconds);
            Assert.Empty(e.Tick(2.99f));
            Assert.False(e.TryRespawn(A, 2.99f));
            Assert.Equal(new[] { A }, e.Tick(3f));
            Assert.True(e.TryRespawn(A, 3f));
            Assert.False(e.GetState(A).IsDead);

            // 第 2 次死：5 秒（累计死亡次数 2，未激活新重生点）
            var d2 = e.OnPlayerDied(A, 10f);
            Assert.Equal(5f, d2.WaitSeconds);
            Assert.Equal(15f, e.GetState(A).RespawnReadyAtSeconds);
            Assert.Equal(new[] { A }, e.Tick(15f));
            Assert.True(e.TryRespawn(A, 15f));

            // 第 3 次死：7 秒
            var d3 = e.OnPlayerDied(A, 20f);
            Assert.Equal(7f, d3.WaitSeconds);

            // 第 4 次死：3 + 2*3 = 9 → 被上限 8 截断
            // 先推进并复活
            e.Tick(27f); Assert.True(e.TryRespawn(A, 27f));
            var d4 = e.OnPlayerDied(A, 30f);
            Assert.Equal(8f, d4.WaitSeconds);
            Assert.Equal(4, e.GetState(A).DeathCountSinceRespawnPoint);
        }

        [Fact]
        public void Mode2_RespawnAtLastPoint_WithoutPenalty_IsImmediate()
        {
            var e = Create(DeathMode.RespawnAtLastRespawnPoint, new DeathPenaltyOptions { Enabled = false });
            var d = e.OnPlayerDied(B, 50f);
            Assert.Equal(0f, d.WaitSeconds);
            Assert.True(e.GetState(B).IsRespawnReady); // 无惩罚：死亡即满足复活条件
            Assert.True(e.TryRespawn(B, 50f));
            Assert.False(e.GetState(B).IsDead);
        }

        [Fact]
        public void Mode2_NewRespawnPoint_ResetsDeathCounts_AndRevivesDeadPlayersThere()
        {
            var options = new DeathPenaltyOptions { Enabled = true, BaseDelaySeconds = 3f, IncrementPerDeathSeconds = 2f, MaxDelaySeconds = 30f };
            var e = Create(DeathMode.RespawnAtLastRespawnPoint, options);
            e.OnRespawnPointActivated(1, 0f);

            // A 在点 1 死了两次，B 死了一次且在倒计时中
            e.OnPlayerDied(A, 1f); e.Tick(4f); e.TryRespawn(A, 4f); // A 等待 3s 复活
            e.OnPlayerDied(A, 10f); // 等待 5s，到 15s
            var bOutcome = e.OnPlayerDied(B, 10f); // 等待 3s，到 13s
            Assert.Equal(5f, e.GetState(A).RespawnReadyAtSeconds - 10f);
            Assert.Equal(3f, bOutcome.WaitSeconds);

            // 队友到达新重生点 2：A、B 在新点立即复活，惩罚计数清零
            var outcome = e.OnRespawnPointActivated(2, 11f);
            Assert.True(outcome.IsNewRespawnPoint);
            Assert.Equal(new[] { A, B }, outcome.Revived.OrderBy(p => p.Value).ToArray());
            Assert.False(e.GetState(A).IsDead);
            Assert.False(e.GetState(B).IsDead);
            Assert.All(e.States, s => Assert.Equal(0, s.DeathCountSinceRespawnPoint));
            Assert.Equal(2, e.GetState(A).RespawnPointIndex);
            Assert.Equal(2, e.GetState(B).RespawnPointIndex);
            Assert.Equal(0, e.GetState(C).RespawnPointIndex); // 存活且未到达新点的玩家仍在原点

            // 下一个周期（点 2）再次死亡：重新从第一次的 3 秒开始
            var d = e.OnPlayerDied(A, 20f);
            Assert.Equal(3f, d.WaitSeconds);
            Assert.Equal(1, e.GetState(A).DeathCountSinceRespawnPoint);

            // 重访旧点 1 不重置
            e.OnRespawnPointActivated(1, 21f);
            Assert.Equal(1, e.GetState(A).DeathCountSinceRespawnPoint);
            Assert.Equal(23f, e.GetState(A).RespawnReadyAtSeconds);
        }

        [Fact]
        public void DuplicateDeathNotification_IsIdempotent()
        {
            var e = Create(DeathMode.RespawnAtLastRespawnPoint);
            var first = e.OnPlayerDied(C, 0f);
            var second = e.OnPlayerDied(C, 1f);
            Assert.Equal(1, first.DeathCount);
            Assert.Equal(1, second.DeathCount);
            Assert.Equal(3f, e.GetState(C).RespawnReadyAtSeconds);
        }

        [Fact]
        public void TeamWipe_RevivesEveryone_AndResetsDeathCounts()
        {
            var e = Create(DeathMode.RespawnAtLastRespawnPoint);
            e.OnPlayerDied(A, 0f);
            e.OnPlayerDied(B, 1f);
            e.OnPlayerDied(C, 2f);
            var revived = e.OnTeamWipeRestart(2.5f);
            Assert.Equal(new[] { A, B, C }, revived.OrderBy(p => p.Value).ToArray());
            Assert.All(e.States, s => Assert.False(s.IsDead));
            Assert.All(e.States, s => Assert.Equal(0, s.DeathCountSinceRespawnPoint));
            Assert.Equal(3f, e.OnPlayerDied(A, 3f).WaitSeconds);
        }

        [Fact]
        public void PenaltyDelay_IsZero_WhenDisabled_AndClampedAtBase()
        {
            var off = new DeathPenaltyOptions { Enabled = false, BaseDelaySeconds = 5f };
            Assert.Equal(0f, off.ComputeDelay(1));
            var on = new DeathPenaltyOptions { Enabled = true, BaseDelaySeconds = 10f, IncrementPerDeathSeconds = 2f, MaxDelaySeconds = 5f };
            Assert.Equal(5f, on.ComputeDelay(1));
        }
    }

    public class CatchUpTeleportTests
    {
        private static readonly PlayerId A = new PlayerId(0);
        private static readonly PlayerId B = new PlayerId(1);
        private static readonly PlayerId C = new PlayerId(2);

        private static RespawnRuleEngine Default2P() => RespawnRuleEngine.CreateDefault(new[] { A, B });

        [Fact]
        public void Defaults_Are_Mode2_WithPenalty_CatchUpOn_ThreePerHour_NoForce()
        {
            var e = Default2P();
            Assert.Equal(DeathMode.RespawnAtLastRespawnPoint, e.Mode);
            Assert.True(e.Penalty.Enabled);
            Assert.True(e.CatchUp.Enabled);
            Assert.Equal(2, e.CatchUp.GapThreshold);
            Assert.Equal(CatchUpLimitMode.PerHour, e.CatchUp.LimitMode);
            Assert.Equal(3, e.CatchUp.PerHourLimit);
            Assert.False(e.CatchUp.ForceTeleportEnabled);

            // 默认死亡惩罚：第 1 次 3 秒，第 2 次 5 秒
            Assert.Equal(3f, e.OnPlayerDied(B, 0f).WaitSeconds);
            e.Update(3f);
            Assert.True(e.TryRespawn(B, 3f));
            Assert.Equal(5f, e.OnPlayerDied(B, 10f).WaitSeconds);
        }

        [Fact]
        public void GapOfTwoOrMore_AllowsVoluntaryTeleport_ToLatestRespawnPoint()
        {
            var e = Default2P();
            // A 到达重生点 1：B 落后 1 个点，不满足“相差两个以上”
            e.OnRespawnPointActivated(1, 10f, A);
            Assert.Equal(1, e.GetState(A).RespawnPointIndex);
            Assert.Equal(0, e.GetState(B).RespawnPointIndex);
            Assert.Equal(1, e.GetRespawnPointGap(B));
            var tooSmall = e.TryCatchUpTeleport(B, 11f);
            Assert.False(tooSmall.Success);
            Assert.Equal(CatchUpReason.GapTooSmall, tooSmall.Reason);

            // A 到达重生点 2：B 落后 2 个点 → 可传送到最新重生点 2
            e.OnRespawnPointActivated(2, 20f, A);
            Assert.Equal(2, e.GetRespawnPointGap(B));
            var check = e.CheckCatchUpTeleport(B, 21f);
            Assert.True(check.Success);
            Assert.Equal(CatchUpReason.Ok, check.Reason);
            Assert.Equal(2, check.ToRespawnPointIndex);
            Assert.Equal(3, check.RemainingUses);

            var tp = e.TryCatchUpTeleport(B, 21f);
            Assert.True(tp.Success);
            Assert.Equal(0, tp.FromRespawnPointIndex);
            Assert.Equal(2, tp.ToRespawnPointIndex);
            Assert.Equal(2, tp.RemainingUses);
            Assert.Equal(2, e.GetState(B).RespawnPointIndex);
            Assert.Equal(0, e.GetRespawnPointGap(B));
            Assert.False(e.TryCatchUpTeleport(B, 22f).Success); // 已在最新点

            // 领先者自己（不落后）不能“追赶”
            Assert.Equal(CatchUpReason.GapTooSmall, e.TryCatchUpTeleport(A, 22f).Reason);
        }

        [Fact]
        public void FourPlayersKeepIndependentCatchUpReservationsAndRespawnState()
        {
            var thirdGuest = new PlayerId(3);
            var engine = RespawnRuleEngine.CreateDefault(new[] { A, B, C, thirdGuest });
            engine.OnRespawnPointActivated(1, 5f, thirdGuest);
            engine.OnRespawnPointActivated(2, 10f, thirdGuest);
            engine.OnPlayerDied(C, 11f);
            Assert.Equal(CatchUpReason.PlayerDead, engine.CheckCatchUpTeleport(C, 11f).Reason);
            Assert.Equal(CatchUpReason.GapTooSmall, engine.CheckCatchUpTeleport(thirdGuest, 11f).Reason);

            var host = engine.ReserveCatchUpTeleport(A, 12f);
            var guest = engine.ReserveCatchUpTeleport(B, 12f);
            Assert.True(host.Success);
            Assert.True(guest.Success);
            Assert.True(engine.CommitCatchUpTeleport(A, host.ReservationId, landed: true, 13f));
            Assert.False(engine.CommitCatchUpTeleport(B, guest.ReservationId, landed: false, 13f));
            engine.Update(14f);
            Assert.True(engine.TryRespawn(C, 14f));
            Assert.Equal(2, engine.GetState(A).RespawnPointIndex);
            Assert.Equal(0, engine.GetState(B).RespawnPointIndex);
            Assert.Equal(2, engine.GetState(C).RespawnPointIndex);
            Assert.Equal(2, engine.GetRemainingTeleports(A, 14f));
            Assert.Equal(3, engine.GetRemainingTeleports(B, 14f));
            Assert.Equal(3, engine.GetRemainingTeleports(C, 14f));
        }

        [Fact]
        public void PerHourLimit_ThreeUses_ThenBlocked_UntilWindowSlides()
        {
            var e = Default2P();
            // t=0：A 连续激活点 1、2 → B 落后 2，用第 1 次
            e.OnRespawnPointActivated(1, 0f, A);
            e.OnRespawnPointActivated(2, 0f, A);
            Assert.True(e.TryCatchUpTeleport(B, 10f).Success);
            Assert.Equal(2, e.GetRemainingTeleports(B, 10f));

            // 再落后 2 个点（3、4）：第 2 次
            e.OnRespawnPointActivated(3, 100f, A);
            e.OnRespawnPointActivated(4, 100f, A);
            var second = e.TryCatchUpTeleport(B, 110f);
            Assert.True(second.Success);
            Assert.Equal(1, second.RemainingUses);

            // 再落后 2 个点（5、6）：第 3 次
            e.OnRespawnPointActivated(5, 200f, A);
            e.OnRespawnPointActivated(6, 200f, A);
            var third = e.TryCatchUpTeleport(B, 210f);
            Assert.True(third.Success);
            Assert.Equal(0, third.RemainingUses);

            // 再落后 2 个点（7、8）：第 4 次被拒绝（同一小时窗口内已满 3 次）
            e.OnRespawnPointActivated(7, 300f, A);
            e.OnRespawnPointActivated(8, 300f, A);
            var fourth = e.TryCatchUpTeleport(B, 310f);
            Assert.False(fourth.Success);
            Assert.Equal(CatchUpReason.NoRemainingUses, fourth.Reason);
            Assert.Equal(0, fourth.RemainingUses);
            Assert.Equal(6, e.GetState(B).RespawnPointIndex); // 未移动（第 3 次传送后在点 6）
            Assert.Equal(CatchUpReason.NoRemainingUses, e.CheckCatchUpTeleport(B, 310f).Reason);

            // 滚动窗口 3600 秒：到 3609 时 t=10 的那次仍在窗口内；到 3610（满 3600 秒）滑出窗口，恢复 1 次
            Assert.Equal(0, e.GetRemainingTeleports(B, 3609f));
            Assert.Equal(1, e.GetRemainingTeleports(B, 3610f));
            var fifth = e.TryCatchUpTeleport(B, 3611f);
            Assert.True(fifth.Success);
            Assert.Equal(8, e.GetState(B).RespawnPointIndex);
            Assert.Equal(0, fifth.RemainingUses);
        }

        [Fact]
        public void PerSaveLimit_BlocksAfterLimit_AndResetsOnNewSave()
        {
            var options = new DeathPenaltyOptions();
            var catchUp = new CatchUpTeleportOptions { Enabled = true, GapThreshold = 2, LimitMode = CatchUpLimitMode.PerSave, PerSaveLimit = 2 };
            var e = new RespawnRuleEngine(DeathMode.RespawnAtLastRespawnPoint, options, new[] { A, B }, catchUp);

            e.OnRespawnPointActivated(1, 0f, A);
            e.OnRespawnPointActivated(2, 0f, A);
            Assert.True(e.TryCatchUpTeleport(B, 1f).Success);
            e.OnRespawnPointActivated(3, 2f, A);
            e.OnRespawnPointActivated(4, 2f, A);
            var second = e.TryCatchUpTeleport(B, 3f);
            Assert.True(second.Success);
            Assert.Equal(0, second.RemainingUses);

            e.OnRespawnPointActivated(5, 4f, A);
            e.OnRespawnPointActivated(6, 4f, A);
            var blocked = e.TryCatchUpTeleport(B, 5f);
            Assert.False(blocked.Success);
            Assert.Equal(CatchUpReason.NoRemainingUses, blocked.Reason);

            // 新存档/新一轮流程：额度重置
            e.ResetPerSaveUses();
            Assert.Equal(2, e.GetRemainingTeleports(B, 5f));
            Assert.True(e.TryCatchUpTeleport(B, 6f).Success);
            Assert.Equal(6, e.GetState(B).RespawnPointIndex);
        }

        [Fact]
        public void LimitModeNone_AllowsUnlimited()
        {
            var catchUp = new CatchUpTeleportOptions { Enabled = true, GapThreshold = 2, LimitMode = CatchUpLimitMode.None };
            var e = new RespawnRuleEngine(DeathMode.RespawnAtLastRespawnPoint, new DeathPenaltyOptions(), new[] { A, B }, catchUp);
            int point = 0;
            for (int i = 0; i < 6; i++)
            {
                e.OnRespawnPointActivated(++point, i, A);
                e.OnRespawnPointActivated(++point, i, A);
                var r = e.TryCatchUpTeleport(B, i + 0.5f);
                Assert.True(r.Success, $"use {i + 1} failed: {r.Reason}");
                Assert.Equal(int.MaxValue, r.RemainingUses);
            }
        }

        [Fact]
        public void FeatureDisabled_BlocksCatchUp()
        {
            var catchUp = new CatchUpTeleportOptions { Enabled = false };
            var e = new RespawnRuleEngine(DeathMode.RespawnAtLastRespawnPoint, new DeathPenaltyOptions(), new[] { A, B }, catchUp);
            e.OnRespawnPointActivated(1, 0f, A);
            e.OnRespawnPointActivated(2, 0f, A);
            var r = e.TryCatchUpTeleport(B, 1f);
            Assert.False(r.Success);
            Assert.Equal(CatchUpReason.FeatureDisabled, r.Reason);
            Assert.Equal(0, e.GetState(B).RespawnPointIndex);
        }

        [Fact]
        public void DeadPlayer_CannotVoluntaryTeleport_AndRespawnsAtLatestPoint()
        {
            var e = Default2P();
            e.OnRespawnPointActivated(1, 0f, A);
            e.OnRespawnPointActivated(2, 0f, A);
            e.OnRespawnPointActivated(3, 0f, A);
            e.OnPlayerDied(B, 10f); // 等待 3 秒
            var dead = e.TryCatchUpTeleport(B, 11f);
            Assert.False(dead.Success);
            Assert.Equal(CatchUpReason.PlayerDead, dead.Reason);

            e.Update(13f);
            Assert.True(e.TryRespawn(B, 13f)); // 模式 2：在最新激活的重生点 3 复活
            Assert.Equal(3, e.GetState(B).RespawnPointIndex);
            Assert.Equal(0, e.GetRespawnPointGap(B));
            Assert.Equal(3, e.GetRemainingTeleports(B, 13f)); // 死亡复活不消耗追赶次数
        }

        [Fact]
        public void ForceTeleport_DisabledByDefault_NeverForces()
        {
            var e = Default2P();
            for (int p = 1; p <= 6; p++) e.OnRespawnPointActivated(p, p, A); // B 落后 6 个点
            var tick = e.Update(1000f);
            Assert.Empty(tick.ForcedTeleports);
            Assert.Null(e.GetForceTeleportRemaining(B, 1000f));
            Assert.Equal(0, e.GetState(B).RespawnPointIndex);
        }

        [Fact]
        public void ForceTeleport_WhenGapExceedsThreshold_CountsDown_ThenTeleportsWithoutConsumingQuota()
        {
            var catchUp = new CatchUpTeleportOptions
            {
                Enabled = true, GapThreshold = 2, LimitMode = CatchUpLimitMode.PerHour, PerHourLimit = 3,
                ForceTeleportEnabled = true, ForceGapThreshold = 2, ForceCountdownSeconds = 5f
            };
            var e = new RespawnRuleEngine(DeathMode.RespawnAtLastRespawnPoint, new DeathPenaltyOptions(), new[] { A, B }, catchUp);

            e.OnRespawnPointActivated(1, 0f, A);
            e.OnRespawnPointActivated(2, 10f, A); // gap=2，未“超过”2：不强制
            Assert.Null(e.GetForceTeleportRemaining(B, 10f));
            Assert.Empty(e.Update(20f).ForcedTeleports);

            e.OnRespawnPointActivated(3, 30f, A); // gap=3 > 2：开始 5 秒倒计时（到 35s）
            Assert.Equal(5f, e.GetForceTeleportRemaining(B, 30f));
            Assert.Equal(2f, e.GetForceTeleportRemaining(B, 33f));
            Assert.Empty(e.Update(34.9f).ForcedTeleports);
            Assert.Equal(0, e.GetState(B).RespawnPointIndex); // 尚未传送

            var forced = e.Update(35f);
            Assert.Equal(new[] { B }, forced.ForcedTeleports.ToArray());
            Assert.Equal(3, e.GetState(B).RespawnPointIndex);
            Assert.Null(e.GetForceTeleportRemaining(B, 35f));
            Assert.Equal(3, e.GetRemainingTeleports(B, 35f)); // 强制传送不消耗主动额度
            Assert.Empty(e.Update(40f).ForcedTeleports);
        }

        [Fact]
        public void ForceCountdown_Cancels_WhenPlayerDies_OrCatchesUp()
        {
            var catchUp = new CatchUpTeleportOptions
            {
                Enabled = true, GapThreshold = 2, LimitMode = CatchUpLimitMode.PerHour, PerHourLimit = 3,
                ForceTeleportEnabled = true, ForceGapThreshold = 2, ForceCountdownSeconds = 5f
            };
            var e = new RespawnRuleEngine(DeathMode.RespawnAtLastRespawnPoint, new DeathPenaltyOptions(), new[] { A, B }, catchUp);
            e.OnRespawnPointActivated(1, 0f, A);
            e.OnRespawnPointActivated(2, 0f, A);
            e.OnRespawnPointActivated(3, 0f, A); // B 倒计时到 5s
            Assert.True(e.GetState(B).IsForceTeleportCountingDown);

            // 主动传送 → 取消倒计时，不再强制；消耗 1 次额度
            var tp = e.TryCatchUpTeleport(B, 2f);
            Assert.True(tp.Success);
            Assert.False(e.GetState(B).IsForceTeleportCountingDown);
            Assert.Empty(e.Update(10f).ForcedTeleports);
            Assert.Equal(2, e.GetRemainingTeleports(B, 10f));

            // 再次落后并出现倒计时，然后死亡 → 倒计时取消；复活后 gap 归零
            e.OnRespawnPointActivated(4, 11f, A);
            e.OnRespawnPointActivated(5, 11f, A); // B 在 3，gap 2（不强制）
            e.OnRespawnPointActivated(6, 11f, A); // gap 3 → 倒计时
            Assert.True(e.GetState(B).IsForceTeleportCountingDown);
            e.OnPlayerDied(B, 12f);
            Assert.False(e.GetState(B).IsForceTeleportCountingDown);
            Assert.Empty(e.Update(100f).ForcedTeleports); // 死亡期间不强制
            Assert.True(e.TryRespawn(B, 100f));
            Assert.Equal(6, e.GetState(B).RespawnPointIndex);
            Assert.Empty(e.Update(101f).ForcedTeleports);
        }
    }

    public class CoopBalanceTests
    {
        [Fact]
        public void Defaults_AreDisabled_AndDoNotChangeStats()
        {
            var b = new CoopBalanceOptions();
            Assert.False(b.Enabled);
            Assert.Equal(100f, b.ApplyHealth(100f, 2));
            Assert.Equal(50f, b.ApplyPoise(50f, 4));
            Assert.Equal("关闭", b.Describe(2));
            Assert.Equal(0f, b.ComputeBonus(2).HealthBonus);
        }

        [Fact]
        public void PerAdditionalPlayer_Percent_ScalesWithExtraPlayers()
        {
            var b = new CoopBalanceOptions
            {
                Enabled = true, Mode = CoopBalanceMode.PerAdditionalPlayer, HealthUnit = CoopBonusUnit.Percent, PoiseUnit = CoopBonusUnit.Percent,
                HealthBonusPerAdditionalPlayer = 50f, PoiseBonusPerAdditionalPlayer = 25f
            };
            // 1 人（只有房主）：没有额外玩家，不增幅
            Assert.Equal(100f, b.ApplyHealth(100f, 1));
            Assert.Equal(40f, b.ApplyPoise(40f, 1));
            // 2 人：血量 ×1.5，韧性 ×1.25
            Assert.Equal(150f, b.ApplyHealth(100f, 2));
            Assert.Equal(50f, b.ApplyPoise(40f, 2));
            // 3 人：血量 ×2.0，韧性 ×1.5
            Assert.Equal(200f, b.ApplyHealth(100f, 3));
            Assert.Equal(60f, b.ApplyPoise(40f, 3));
            Assert.Contains("+100%", b.Describe(3).Replace(" ", string.Empty));
        }

        [Fact]
        public void Fixed_AppliesSameBonusRegardlessOfPlayerCount()
        {
            var b = new CoopBalanceOptions
            {
                Enabled = true, Mode = CoopBalanceMode.Fixed, HealthUnit = CoopBonusUnit.Percent, PoiseUnit = CoopBonusUnit.Flat,
                FixedHealthBonus = 80f, FixedPoiseBonus = 30f, HealthBonusPerAdditionalPlayer = 999f
            };
            Assert.Equal(180f, b.ApplyHealth(100f, 2));
            Assert.Equal(180f, b.ApplyHealth(100f, 4));
            Assert.Equal(70f, b.ApplyPoise(40f, 2));
            Assert.Equal(70f, b.ApplyPoise(40f, 4));
        }

        [Fact]
        public void PerAdditionalPlayer_Flat_AndMixedUnits_Work()
        {
            var b = new CoopBalanceOptions
            {
                Enabled = true, Mode = CoopBalanceMode.PerAdditionalPlayer, HealthUnit = CoopBonusUnit.Flat, PoiseUnit = CoopBonusUnit.Percent,
                HealthBonusPerAdditionalPlayer = 25f, PoiseBonusPerAdditionalPlayer = 10f
            };
            Assert.Equal(125f, b.ApplyHealth(100f, 2));
            Assert.Equal(150f, b.ApplyHealth(100f, 3));
            Assert.Equal(44f, b.ApplyPoise(40f, 2));
            Assert.Equal(48f, b.ApplyPoise(40f, 3));
        }
    }

    public class MarkOwnershipTests
    {
        private static readonly PlayerId A = new PlayerId(0);
        private static readonly PlayerId B = new PlayerId(1);
        private static readonly PlayerId C = new PlayerId(2);
        private const uint Enemy = 101;

        [Fact]
        public void SpecExample_A2_B1_Cannot_ABCanDetonateAllThree()
        {
            var tracker = new MarkOwnershipTracker();
            Assert.True(tracker.TryAddMark(Enemy, A));
            Assert.True(tracker.TryAddMark(Enemy, A));
            Assert.True(tracker.TryAddMark(Enemy, B));
            Assert.Equal(3, tracker.Count(Enemy));
            Assert.False(tracker.TryAddMark(Enemy, C)); // 上限 3，第 4 个被拒绝
            Assert.Equal(3, tracker.Count(Enemy));

            // C 没有自己的记号：不能引爆，且不会消耗任何记号
            Assert.False(tracker.CanDetonate(Enemy, C));
            var rejected = tracker.TryDetonate(Enemy, C);
            Assert.False(rejected.Success);
            Assert.True(rejected.WasRejectedBecauseNoOwnMark);
            Assert.Equal(3, tracker.Count(Enemy));

            // A 可以引爆全部 3 个
            Assert.True(tracker.CanDetonate(Enemy, A));
            var byA = tracker.TryDetonate(Enemy, A);
            Assert.True(byA.Success);
            Assert.Equal(new[] { A, A, B }, byA.MarkOwners.ToArray());
            Assert.Equal(0, tracker.Count(Enemy));
            Assert.False(tracker.CanDetonate(Enemy, A));
        }

        [Fact]
        public void B_Alone_CanDetonate_AllThree()
        {
            var tracker = new MarkOwnershipTracker();
            tracker.TryAddMark(Enemy, A);
            tracker.TryAddMark(Enemy, A);
            tracker.TryAddMark(Enemy, B);
            Assert.True(tracker.CanDetonate(Enemy, B));
            var result = tracker.TryDetonate(Enemy, B);
            Assert.True(result.Success);
            Assert.Equal(0, tracker.Count(Enemy));
            Assert.False(tracker.CanDetonate(Enemy, B));
        }

        [Fact]
        public void MarksArePerTarget_AndResetClearsOwnership()
        {
            var tracker = new MarkOwnershipTracker();
            tracker.TryAddMark(1, A);
            tracker.TryAddMark(2, C);
            Assert.True(tracker.CanDetonate(1, A));
            Assert.False(tracker.CanDetonate(1, C));
            Assert.True(tracker.CanDetonate(2, C));
            Assert.False(tracker.CanDetonate(2, A));

            tracker.Reset(1); // 记号超时/游戏重置
            Assert.Equal(0, tracker.Count(1));
            Assert.True(tracker.CanDetonate(2, C));

            tracker.RemoveTarget(2);
            Assert.Equal(0, tracker.Count(2));
            Assert.Empty(tracker.GetAllOwners());
        }

        [Fact]
        public void FullTarget_RejectsNewOwner_AndKeepsExistingOwners()
        {
            var tracker = new MarkOwnershipTracker();
            tracker.TryAddMark(Enemy, A);
            tracker.TryAddMark(Enemy, B);
            tracker.TryAddMark(Enemy, B);
            Assert.False(tracker.TryAddMark(Enemy, C));
            Assert.False(tracker.HasOwnMark(Enemy, C));
            Assert.Equal(new[] { A, B, B }, tracker.GetOwners(Enemy).ToArray());
        }
    }

    public class KunaiOwnershipTests
    {
        private static readonly PlayerId A = new PlayerId(0);
        private static readonly PlayerId B = new PlayerId(1);
        private const uint Enemy = 55;

        [Fact]
        public void OnlyThrower_CanTeleportToOwnKunai()
        {
            var kunai = new KunaiRegistry();
            kunai.Register(1, A);
            Assert.True(kunai.CanTeleport(A, 1));
            Assert.False(kunai.CanTeleport(B, 1));
            Assert.Single(kunai.GetOwned(A));
            Assert.Empty(kunai.GetOwned(B));
        }

        [Fact]
        public void TeleportToKunaiEmbeddedInEnemy_AddsOwnMark_OnlyForOwner()
        {
            var kunai = new KunaiRegistry();
            var marks = new MarkOwnershipTracker();
            kunai.Register(7, A);
            kunai.SetStuckTarget(7, Enemy);

            // B 不能对 A 的苦无做任何事
            Assert.False(kunai.TryMarkOnTeleport(B, 7, marks));
            Assert.Equal(0, marks.Count(Enemy));

            // A 瞬移到扎在怪身上的己方苦无 → 给怪打上归属 A 的记号
            Assert.True(kunai.TryMarkOnTeleport(A, 7, marks));
            Assert.Equal(1, marks.Count(Enemy));
            Assert.True(marks.HasOwnMark(Enemy, A));
            Assert.False(marks.HasOwnMark(Enemy, B));
        }

        [Fact]
        public void TeleportToKunaiStuckInWall_DoesNotAddMark()
        {
            var kunai = new KunaiRegistry();
            var marks = new MarkOwnershipTracker();
            kunai.Register(9, A); // StuckTargetId = 0，扎在场景上
            Assert.False(kunai.TryMarkOnTeleport(A, 9, marks));
            Assert.Equal(0, marks.Count(Enemy));
        }

        [Fact]
        public void MixedTeamMarks_DetonationEligibility_MatchesSpec()
        {
            var kunai = new KunaiRegistry();
            var marks = new MarkOwnershipTracker();
            kunai.Register(1, A); kunai.SetStuckTarget(1, Enemy);
            kunai.Register(2, A); kunai.SetStuckTarget(2, Enemy);
            kunai.Register(3, B); kunai.SetStuckTarget(3, Enemy);
            kunai.Register(4, new PlayerId(2));

            Assert.True(kunai.TryMarkOnTeleport(A, 1, marks));
            Assert.True(kunai.TryMarkOnTeleport(A, 2, marks));
            Assert.True(kunai.TryMarkOnTeleport(B, 3, marks));
            Assert.Equal(3, marks.Count(Enemy));

            Assert.False(marks.CanDetonate(Enemy, new PlayerId(2)));
            Assert.True(marks.CanDetonate(Enemy, A));
            Assert.True(marks.CanDetonate(Enemy, B));
        }
    }
}
