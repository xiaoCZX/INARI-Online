using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using Xunit;

namespace InariOnline.Tests
{
    public class GatherRuleTests
    {
        private static readonly PlayerId Host = new PlayerId(0);
        private static readonly PlayerId P1 = new PlayerId(1);
        private static readonly PlayerId P2 = new PlayerId(2);
        private static readonly PlayerId P3 = new PlayerId(3);

        [Fact]
        public void Only_One_Gather_At_A_Time_And_It_Expires_After_15_Seconds()
        {
            var e = new GatherRuleEngine();
            var first = e.TryStartGather(P1, 100f, eligible: true);
            Assert.True(first.Success);
            Assert.Equal(P1, first.TargetPlayer);
            Assert.Equal(15f, e.ActiveInvite.Remaining(100f));
            Assert.True(e.RecordDelivery(Host, false, 100f));
            Assert.True(e.RecordDelivery(P2, false, 100f));
            Assert.True(e.TryRespond(Host, first.InviteId, accept: false, 101f, playerInBossFight: false).Success);

            // 同一时间只能有一个召集
            var second = e.TryStartGather(Host, 101f, eligible: true);
            Assert.False(second.Success);
            Assert.Equal(GatherError.AlreadyActive, second.Error);

            // 未到 15 秒仍有效
            Assert.False(e.Tick(114.99f, out _));
            Assert.NotNull(e.ActiveInvite);
            // 满 15 秒过期
            Assert.True(e.Tick(115f, out var expired));
            Assert.Equal(first.InviteId, expired.InviteId);
            Assert.True(expired.TryGetRecipient(P2, out var pendingState));
            Assert.Equal(GatherRecipientState.Expired, pendingState);
            Assert.True(expired.TryGetRecipient(Host, out var answeredState));
            Assert.Equal(GatherRecipientState.Declined, answeredState);
            Assert.Null(e.ActiveInvite);

            // 过期后可以再次召集
            var third = e.TryStartGather(Host, 116f, eligible: true);
            Assert.True(third.Success);
            Assert.NotEqual(first.InviteId, third.InviteId);
        }

        [Fact]
        public void NotEligible_Summoner_Cannot_Start_Gather()
        {
            var e = new GatherRuleEngine();
            var r = e.TryStartGather(P2, 0f, eligible: false);
            Assert.False(r.Success);
            Assert.Equal(GatherError.NotEligible, r.Error);
            Assert.Null(e.ActiveInvite);
        }

        [Fact]
        public void Invite_Recipients_Exclude_Summoner_And_Players_Already_In_BossFight()
        {
            var e = new GatherRuleEngine();
            e.TryStartGather(P1, 0f, eligible: true);
            Assert.False(e.CanDeliver(P1, playerInBossFight: false, 1f));
            Assert.False(e.CanDeliver(P2, playerInBossFight: true, 1f));
            Assert.True(e.CanDeliver(Host, playerInBossFight: false, 1f));
            Assert.True(e.CanDeliver(P3, playerInBossFight: false, 1f));
            Assert.False(e.CanDeliver(Host, playerInBossFight: false, 15f));
        }

        [Fact]
        public void Respond_Accept_Teleports_To_Summoner_Decline_Does_Not()
        {
            var e = new GatherRuleEngine();
            var invite = e.TryStartGather(P1, 0f, eligible: true);
            Assert.True(e.RecordDelivery(Host, false, 0f));
            Assert.True(e.RecordDelivery(P2, false, 0f));
            Assert.True(e.RecordDelivery(P3, false, 0f));
            var accept = e.TryRespond(Host, invite.InviteId, accept: true, 2f, playerInBossFight: false);
            Assert.True(accept.Success);
            Assert.Equal(P1, accept.TargetPlayer);

            var decline = e.TryRespond(P2, invite.InviteId, accept: false, 3f, playerInBossFight: false);
            Assert.True(decline.Success);
            // 拒绝不消耗召集，其他人仍可接受
            var later = e.TryRespond(P3, invite.InviteId, accept: true, 4f, playerInBossFight: false);
            Assert.True(later.Success);
            Assert.Equal(P1, later.TargetPlayer);
        }

        [Fact]
        public void Player_Already_In_BossFight_Cannot_Accept_And_Expired_Invite_Rejected()
        {
            var e = new GatherRuleEngine();
            var invite = e.TryStartGather(P1, 0f, eligible: true);
            Assert.True(e.RecordDelivery(P2, false, 0f));
            Assert.True(e.RecordDelivery(Host, false, 0f));
            var rejected = e.TryRespond(P2, invite.InviteId, accept: true, 1f, playerInBossFight: true);
            Assert.False(rejected.Success);
            Assert.Equal(GatherError.InBossFight, rejected.Error);
            Assert.True(e.ActiveInvite.TryGetRecipient(P2, out var state));
            Assert.Equal(GatherRecipientState.Unavailable, state);

            var expired = e.TryRespond(Host, invite.InviteId, accept: true, 15f, playerInBossFight: false);
            Assert.False(expired.Success);
            Assert.Equal(GatherError.InviteExpired, expired.Error);

            var wrongId = e.TryRespond(Host, invite.InviteId + 1, accept: true, 1f, playerInBossFight: false);
            Assert.Equal(GatherError.InviteNotFound, wrongId.Error);
        }

        [Fact]
        public void ThreePlayerInviteStaysOpenAfterOneDeclineAndClosesAfterBothAnswer()
        {
            var engine = new GatherRuleEngine();
            uint id = engine.TryStartGather(Host, 0f, eligible: true).InviteId;
            Assert.True(engine.RecordDelivery(P1, false, 0f));
            Assert.True(engine.RecordDelivery(P2, false, 0f));
            var invite = engine.ActiveInvite;
            Assert.Equal(GatherError.NotEligible, engine.TryRespond(P3, id, true, 1f, false).Error);

            Assert.True(engine.TryRespond(P1, id, false, 1f, false).Success);
            Assert.Equal(GatherError.AlreadyAnswered, engine.TryRespond(P1, id, true, 1.1f, false).Error);
            Assert.Same(invite, engine.ActiveInvite);
            Assert.True(invite.TryGetRecipient(P2, out var stillPending));
            Assert.Equal(GatherRecipientState.Pending, stillPending);
            var decline = new GatherResolvedMsg { InviteId = id, Responder = P1.Value, Reason = GatherResolveReason.Declined };
            Assert.True(decline.ClosesPrompt(id, P1.Value));
            Assert.False(decline.ClosesPrompt(id, P2.Value));

            var accepted = engine.TryRespond(P2, id, true, 2f, false);
            Assert.True(accepted.Success);
            Assert.Equal(Host, accepted.TargetPlayer);
            Assert.Null(engine.ActiveInvite);
            Assert.True(invite.TryGetRecipient(P1, out var declined));
            Assert.Equal(GatherRecipientState.Declined, declined);
            Assert.True(invite.TryGetRecipient(P2, out var answered));
            Assert.Equal(GatherRecipientState.Accepted, answered);
            var completed = new GatherResolvedMsg { InviteId = id, Responder = byte.MaxValue, Reason = GatherResolveReason.Completed };
            Assert.True(completed.ClosesPrompt(id, P2.Value));
            Assert.False(completed.ClosesPrompt(id + 1, P2.Value));
            Assert.True(engine.TryStartGather(P1, 3f, eligible: true).Success);
        }

        [Fact]
        public void GuestSummonerCountsTheHostAsTheOnlyRecipient()
        {
            var engine = new GatherRuleEngine();
            uint id = engine.TryStartGather(P1, 0f, eligible: true).InviteId;
            Assert.True(engine.RecordDelivery(Host, false, 0f));
            Assert.False(engine.RecordDelivery(Host, false, 0f));
            engine.FinishDelivery();
            Assert.Equal(1, engine.ActiveInvite.RecipientCount);
            Assert.Equal(P1, engine.TryRespond(Host, id, true, 1f, false).TargetPlayer);
            Assert.Null(engine.ActiveInvite);

            engine.TryStartGather(P1, 2f, eligible: true);
            engine.FinishDelivery();
            Assert.Null(engine.ActiveInvite);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SummonerCancellationOrDepartureClosesRemainingPrompts(bool disconnect)
        {
            var engine = new GatherRuleEngine();
            uint id = engine.TryStartGather(P1, 0f, eligible: true).InviteId;
            Assert.True(engine.RecordDelivery(Host, false, 0f));
            Assert.True(engine.RecordDelivery(P2, false, 0f));
            var invite = engine.ActiveInvite;
            engine.RemovePlayer(P2);
            Assert.Same(invite, engine.ActiveInvite);
            Assert.Equal(GatherError.AlreadyAnswered, engine.TryRespond(P2, id, true, 1f, false).Error);
            Assert.False(engine.TryCancel(P2, id));
            Assert.False(engine.TryCancel(P1, id + 1));
            if (disconnect) engine.RemovePlayer(P1);
            else Assert.True(engine.TryCancel(P1, id));
            Assert.Null(engine.ActiveInvite);
            Assert.True(invite.TryGetRecipient(Host, out var state));
            Assert.Equal(GatherRecipientState.Unavailable, state);
            Assert.Equal(GatherError.InviteNotFound, engine.TryRespond(Host, id, true, 2f, false).Error);
        }

        [Fact]
        public void BossTargetRequiresLatestVisibleLivingInSavePoseAndMatchingScene()
        {
            var bossPose = new AvatarStateMsg
            {
                Flags = AvatarStateMsg.FlagVisible | AvatarStateMsg.FlagInBossFight,
                SceneName = "Scene_B", SceneHash = Crc32.ComputeUtf8("Scene_B"), Hp = 5, PosX = 7f, PosY = 8f
            };
            Assert.True(GatherRuleEngine.IsEligibleBossPose(true, true, bossPose, GatherRuleEngine.PoseMaxAgeSeconds));
            Assert.False(GatherRuleEngine.IsEligibleBossPose(false, true, bossPose, 0f));
            Assert.False(GatherRuleEngine.IsEligibleBossPose(true, false, bossPose, 0f));
            Assert.False(GatherRuleEngine.IsEligibleBossPose(true, true, bossPose, 1.51f));
            bossPose.Flags |= AvatarStateMsg.FlagDead;
            Assert.False(GatherRuleEngine.IsEligibleBossPose(true, true, bossPose, 0f));
            bossPose.Flags = AvatarStateMsg.FlagInBossFight;
            Assert.False(GatherRuleEngine.IsEligibleBossPose(true, true, bossPose, 0f));
            bossPose.Flags = AvatarStateMsg.FlagVisible;
            Assert.False(GatherRuleEngine.IsEligibleBossPose(true, true, bossPose, 0f));
            bossPose.Flags |= AvatarStateMsg.FlagInBossFight;
            bossPose.SceneName = "Scene_Old";
            Assert.False(GatherRuleEngine.IsEligibleBossPose(true, true, bossPose, 0f));
            bossPose.SceneName = "Scene_B";
            bossPose.Hp = 0;
            Assert.False(GatherRuleEngine.IsEligibleBossPose(true, true, bossPose, 0f));
            bossPose.Hp = 5;
            bossPose.PosX = 1e9f;
            Assert.True(ProtocolValidation.ValidateAndClampAvatar(ref bossPose));
            Assert.False(GatherRuleEngine.IsEligibleBossPose(true, true, bossPose, 0f));
        }

        [Fact]
        public void PickBossTarget_Follows_RoomOrder_Host_Then_Guest1_Then_2_Then_3()
        {
            Assert.Equal(Host, GatherRuleEngine.PickBossTarget(new[] { P3, P2, Host }));
            Assert.Equal(P1, GatherRuleEngine.PickBossTarget(new[] { P3, P1 }));
            Assert.Equal(P2, GatherRuleEngine.PickBossTarget(new[] { P3, P2 }));
            Assert.Equal(P3, GatherRuleEngine.PickBossTarget(new[] { P3 }));
            Assert.Null(GatherRuleEngine.PickBossTarget(new PlayerId[0]));
            Assert.Null(GatherRuleEngine.PickBossTarget(null));
        }

        [Fact]
        public void GoToBoss_Validates_And_Targets_First_BossFight_Player()
        {
            var e = new GatherRuleEngine();
            var inFight = new[] { P2, P1 };
            // 没有 BOSS 战
            var noBoss = e.TryGoToBoss(Host, false, false, new PlayerId[0]);
            Assert.False(noBoss.Success);
            Assert.Equal(GatherError.NoBossFight, noBoss.Error);
            // 已经在 BOSS 战中：无需前往、不发召集
            var already = e.TryGoToBoss(P1, true, true, inFight);
            Assert.False(already.Success);
            Assert.Equal(GatherError.InBossFight, already.Error);
            // 房主不在战斗中，目标按序号选 P1（1 号客人优先于 2 号）
            var go = e.TryGoToBoss(Host, false, true, inFight);
            Assert.True(go.Success);
            Assert.Equal(P1, go.TargetPlayer);
            // 只有 P2 在战斗中 → 目标 P2
            var go2 = e.TryGoToBoss(P3, false, true, new[] { P2 });
            Assert.Equal(P2, go2.TargetPlayer);
            // BOSS 战开启但没有任何人在里面 → 无目标
            var none = e.TryGoToBoss(P3, false, true, new PlayerId[0]);
            Assert.Equal(GatherError.NoTarget, none.Error);
        }
    }

    public class ExtraMessageCodecTests
    {
        [Fact]
        public void Gather_And_Cutscene_Messages_RoundTrip()
        {
            const uint inviteId = 0x01020304;
            var invite = new GatherInviteMsg { RoundId = 9, InviteId = inviteId, Summoner = 1, RemainingMs = 15000 }.Encode();
            Assert.Equal(new byte[] { 0x61, 9, 0, 0, 0, 4, 3, 2, 1, 1, 0x98, 0x3A }, invite);
            Assert.True(GatherInviteMsg.TryDecode(new PacketReader(invite, 1, invite.Length - 1), out var gi));
            Assert.Equal(inviteId, gi.InviteId);
            Assert.Equal((byte)1, gi.Summoner);
            Assert.Equal((ushort)15000, gi.RemainingMs);

            var resp = new GatherResponseMsg { RoundId = 9, InviteId = inviteId, Accept = true }.Encode();
            Assert.Equal(new byte[] { 0x62, 9, 0, 0, 0, 4, 3, 2, 1, 1 }, resp);
            Assert.True(GatherResponseMsg.TryDecode(new PacketReader(resp, 1, resp.Length - 1), out var gr));
            Assert.True(gr.Accept);
            Assert.Equal(inviteId, gr.InviteId);

            var resolved = new GatherResolvedMsg { RoundId = 9, InviteId = inviteId, Responder = 0, Accepted = true, Teleported = true, X = 12.5f, Y = -3.25f, Reason = GatherResolveReason.Accepted, SceneName = "Scene_Kanae_Lv002_Dev" }.Encode();
            Assert.True(GatherResolvedMsg.TryDecode(new PacketReader(resolved, 1, resolved.Length - 1), out var gd));
            Assert.Equal(inviteId, gd.InviteId);
            Assert.Equal("Scene_Kanae_Lv002_Dev", gd.SceneName);
            Assert.Equal(12.5f, gd.X);
            Assert.Equal(-3.25f, gd.Y);
            Assert.True(gd.Teleported);
            for (int len = 0; len < resolved.Length - 1; len++)
                Assert.False(GatherResolvedMsg.TryDecode(new PacketReader(resolved, 1, len), out _));

            var state = new GatherStateMsg { RoundId = 9, SelfInBossFight = true, BossActive = true, GoTarget = 255 }.Encode();
            Assert.True(GatherStateMsg.TryDecode(new PacketReader(state, 1, state.Length - 1), out var gs));
            Assert.True(gs.SelfInBossFight);
            Assert.Equal((byte)255, gs.GoTarget);

            var cut = new CutsceneSyncMsg { Action = CutsceneSyncMsg.Release, SyncId = 1, Key = "Scene_A|id:boss_intro_01" }.Encode();
            Assert.True(CutsceneSyncMsg.TryDecode(new PacketReader(cut, 1, cut.Length - 1), out var cs));
            Assert.Equal("Scene_A|id:boss_intro_01", cs.Key);
        }

        [Fact]
        public void SessionRules_Coop_Cutscene_Flag_Defaults_Off_And_RoundTrips()
        {
            var defaultRules = SessionRules.FromOptions(2, DeathMode.RespawnAtLastRespawnPoint, CoopRuleDefaults.CreatePenalty(), CoopRuleDefaults.CreateCatchUp(), new CoopBalanceOptions());
            Assert.False(defaultRules.CoopCutsceneAllPlayers);
            var bytes = new JoinAcceptedMsg { PlayerId = 1, Slot = 1, Rules = defaultRules }.Encode();
            Assert.True(JoinAcceptedMsg.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out var decoded));
            Assert.False(decoded.Rules.CoopCutsceneAllPlayers);

            var on = SessionRules.FromOptions(2, DeathMode.RespawnAtLastRespawnPoint, CoopRuleDefaults.CreatePenalty(), CoopRuleDefaults.CreateCatchUp(), new CoopBalanceOptions(), coopCutsceneAllPlayers: true);
            var bytes2 = new StartSessionMsg { StartHostTick = 5, RoundId = 9, CombatRound = 11, CombatConnection = 17, Rules = on }.Encode();
            Assert.Equal(new byte[] { (byte)MsgId.StartSession, 5, 0, 0, 0, 9, 0, 0, 0, 11, 0, 0, 0, 17, 0, 0, 0 }, bytes2[..17]);
            Assert.True(StartSessionMsg.TryDecode(new PacketReader(bytes2, 1, bytes2.Length - 1), out var decoded2));
            Assert.Equal(5u, decoded2.StartHostTick);
            Assert.Equal(9u, decoded2.RoundId);
            Assert.Equal(11u, decoded2.CombatRound);
            Assert.Equal(17u, decoded2.CombatConnection);
            Assert.True(decoded2.Rules.CoopCutsceneAllPlayers);
        }
    }
}

namespace InariOnline.Tests
{
    public class ChatLogTests
    {
        [Fact]
        public void Messages_Expire_After_60_Seconds_And_Keep_Latest_20()
        {
            var log = new InariOnline.Core.Rules.ChatLog();
            log.AddSystem("系统消息", 0f);
            log.AddPlayer(new InariOnline.Core.Rules.PlayerId(1), "好友A", "你好", 10f);
            Assert.Equal(2, log.GetVisible(10f).Count);
            Assert.Equal(2, log.GetVisible(60f).Count);     // 恰好 60s 时两条都还在
            Assert.Empty(log.GetVisible(70.001f));          // 超过 60s 的消息被清理

            for (int i = 1; i <= 30; i++) log.AddPlayer(new InariOnline.Core.Rules.PlayerId(2), "好友B", "msg" + i, 100f + i * 0.1f);
            var visible = log.GetVisible(104f);
            Assert.Equal(20, visible.Count);
            Assert.Equal("msg11", visible[0].Text);        // 只保留最新 20 条
            Assert.Equal("msg30", visible[19].Text);
        }

        [Fact]
        public void PlayerMarkupIsEscapedForDisplayWithoutChangingStoredChatText()
        {
            const string submitted = "<color=#FF0000>hello</color>";
            var entry = new InariOnline.Core.Rules.ChatLog().AddPlayer(
                new InariOnline.Core.Rules.PlayerId(1), "<color=#00FF00>name</color>", submitted, 0f);

            Assert.Equal(submitted, entry.Text);
            Assert.Equal("<​color=#00FF00>name<​/color>",
                InariOnline.Core.Rules.ChatLog.EscapeRichText(entry.SenderName));
            Assert.Equal("<​color=#FF0000>hello<​/color>",
                InariOnline.Core.Rules.ChatLog.EscapeRichText(entry.Text));
        }

        [Fact]
        public void Chat_Messages_RoundTrip_And_Reject_Overlong_Or_Truncated()
        {
            var send = new InariOnline.Core.Protocol.ChatSendMsg { Text = "大家好，这是留言" }.Encode();
            Assert.True(InariOnline.Core.Protocol.ChatSendMsg.TryDecode(new InariOnline.Core.Protocol.PacketReader(send, 1, send.Length - 1), out var s));
            Assert.Equal("大家好，这是留言", s.Text);
            var b = new InariOnline.Core.Protocol.ChatBroadcastMsg { Sender = 1, Text = "大家好，这是留言" }.Encode();
            Assert.True(InariOnline.Core.Protocol.ChatBroadcastMsg.TryDecode(new InariOnline.Core.Protocol.PacketReader(b, 1, b.Length - 1), out var bc));
            Assert.Equal((byte)1, bc.Sender);
            Assert.Equal("大家好，这是留言", bc.Text);
            for (int len = 0; len < b.Length - 1; len++)
                Assert.False(InariOnline.Core.Protocol.ChatBroadcastMsg.TryDecode(new InariOnline.Core.Protocol.PacketReader(b, 1, len), out _));
            b[1] = byte.MaxValue;
            Assert.False(InariOnline.Core.Protocol.ChatBroadcastMsg.TryDecode(new InariOnline.Core.Protocol.PacketReader(b, 1, b.Length - 1), out _));
            // 超长（>180 字节）编码被拒绝
            Assert.Throws<System.ArgumentException>(() => new InariOnline.Core.Protocol.ChatSendMsg { Text = new string('字', 100) }.Encode());
        }
    }
}
