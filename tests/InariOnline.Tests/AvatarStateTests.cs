using System.Collections.Generic;
using System.Linq;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using Xunit;

namespace InariOnline.Tests
{
    public class AvatarStateTests
    {
        [Fact]
        public void AvatarState_Codec_RoundTrip_And_Truncation_Fails()
        {
            var msg = new AvatarStateMsg
            {
                PlayerId = 2, Seq = 1234, Flags = 1, SceneHash = 0xDEADBEEF, SceneName = "Scene_Kanae_Lv001_Dev",
                PosX = 123.5f, PosY = -45.25f, VelX = 3.5f, VelY = -1.25f,
                Facing = 0, State = 9, ClimbMode = 6, Hp = 87, Stamina = 42, ActionSeq = 77, RoundId = 42,
                CombatRound = 43, CombatConnection = 44, CombatVisit = 45, CombatTimeMs = 46
            };
            var bytes = msg.Encode();
            Assert.Equal((byte)MsgId.AvatarState, bytes[0]);
            Assert.True(bytes.Length <= AvatarStateMsg.EncodedBytes);
            Assert.True(AvatarStateMsg.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out var d));
            Assert.Equal(2, d.PlayerId);
            Assert.Equal(1234, d.Seq);
            Assert.Equal((byte)1, d.Flags);
            Assert.Equal(0xDEADBEEFu, d.SceneHash);
            Assert.Equal("Scene_Kanae_Lv001_Dev", d.SceneName);
            Assert.Equal(123.5f, d.PosX);
            Assert.Equal(-45.25f, d.PosY);
            Assert.Equal(3.5f, d.VelX);
            Assert.Equal(-1.25f, d.VelY);
            Assert.Equal((byte)0, d.Facing);
            Assert.Equal((byte)9, d.State);
            Assert.Equal((byte)6, d.ClimbMode);
            Assert.Equal((byte)87, d.Hp);
            Assert.Equal((byte)42, d.Stamina);
            Assert.Equal((ushort)77, d.ActionSeq);
            Assert.Equal(42u, d.RoundId);
            Assert.Equal(43u, d.CombatRound);
            Assert.Equal(44u, d.CombatConnection);
            Assert.Equal(45u, d.CombatVisit);
            Assert.Equal(46u, d.CombatTimeMs);
            Assert.Equal(new byte[] { 42, 0, 0, 0, 43, 0, 0, 0, 44, 0, 0, 0, 45, 0, 0, 0, 46, 0, 0, 0 }, bytes[^20..]);

            for (int cut = 0; cut < bytes.Length - 1; cut++)
            {
                var slice = bytes.Take(cut + 1).ToArray();
                Assert.False(AvatarStateMsg.TryDecode(new PacketReader(slice, 1, slice.Length - 1), out _), $"truncated {cut} must fail");
            }
        }

        [Fact]
        public void Snapshot_Codec_RoundTrip_Preserves_SceneHash_And_ClimbMode()
        {
            var snap = new Snapshot
            {
                Tick = 10, Seq = 3, SceneHash = 0x1234ABCD,
                Players = new[]
                {
                    new PlayerSnapshot { PlayerId = 0, PosX = 5f, PosY = 6f, Facing = 1, State = 9, ClimbMode = 6, Hp = 100, Stamina = 90 }
                }
            };
            var bytes = snap.Encode();
            Assert.True(Snapshot.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out var d));
            Assert.Equal(0x1234ABCDu, d.SceneHash);
            Assert.Single(d.Players);
            Assert.Equal((byte)6, d.Players[0].ClimbMode);
            Assert.Equal((byte)9, d.Players[0].State);
        }

        [Fact]
        public void Client_AvatarState_Is_Sent_Only_In_Game_And_Host_Overrides_Spoofed_PlayerId()
        {
            using var h = new SessionHarness(maxPlayers: 2);
            var got = new List<(byte Peer, AvatarStateMsg Msg)>();
            h.Host.AvatarStateReceived += (peer, msg) => got.Add((peer, msg));
            var c = h.AddClient(1);
            Assert.Equal(SessionState.Lobby, c.Session.State);

            // 尚未 InGame：SendAvatarState 被会话层忽略
            c.Session.SendAvatarState(new AvatarStateMsg { PlayerId = 1, Seq = 1, Flags = 1, SceneHash = 7, PosX = 3f }.Encode());
            h.Network.DeliverAll();
            Assert.Empty(got);
            Assert.Equal(0, c.Session.AvatarStatesSent);

            c.Session.SetReady(true);
            h.Network.DeliverAll();
            Assert.True(h.Host.BeginLoad("SceneX"));
            h.Network.DeliverAll();
            Assert.Equal(SessionState.InGame, c.Session.State);

            // 伪造 PlayerId=3，房主按隧道分配的 P1 覆盖
            c.Session.SendAvatarState(new AvatarStateMsg
            {
                PlayerId = 3, Seq = 10, Flags = 1, SceneHash = 0xAABBCCDD,
                PosX = 7.5f, PosY = -2.25f, VelX = 1f, VelY = 2f, Facing = 1, State = 9, ClimbMode = 5,
                RoundId = c.Session.RoundId
            }.Encode());
            h.Network.DeliverAll();
            Assert.Single(got);
            Assert.Equal((byte)1, got[0].Peer);
            Assert.Equal((byte)1, got[0].Msg.PlayerId);
            Assert.Equal(0xAABBCCDDu, got[0].Msg.SceneHash);
            Assert.Equal(7.5f, got[0].Msg.PosX);
            Assert.Equal((byte)5, got[0].Msg.ClimbMode);
            Assert.Equal(1, c.Session.AvatarStatesSent);
        }
        [Fact]
        public void RespawnActivatedMsg_Codec_And_Session_Routing()
        {
            var msg = new RespawnActivatedMsg { PlayerId = 2, Index = 3, X = 12.5f, Y = -4.25f, SceneName = "Scene_Kanae_Lv001_Dev", CheckpointId = "1250:-425", RoundId = 7, PoseSequence = 11 };
            var bytes = msg.Encode();
            Assert.Equal((byte)MsgId.RespawnPointActivated, bytes[0]);
            Assert.True(RespawnActivatedMsg.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out var d));
            Assert.Equal((byte)2, d.PlayerId);
            Assert.Equal((ushort)3, d.Index);
            Assert.Equal(12.5f, d.X);
            Assert.Equal(-4.25f, d.Y);
            Assert.Equal("Scene_Kanae_Lv001_Dev", d.SceneName);
            Assert.Equal("1250:-425", d.CheckpointId);
            Assert.Equal(7u, d.RoundId);
            Assert.Equal((ushort)11, d.PoseSequence);
            Assert.False(RespawnActivatedMsg.TryDecode(new PacketReader(new byte[] { 1 }, 1, 0), out _));

            using var h = new SessionHarness(maxPlayers: 2);
            RespawnActivatedMsg hostGot = null;
            h.Host.RespawnPointActivatedReceived += (_, m) => hostGot = m;
            var c = h.AddClient(1);
            c.Session.SetReady(true);
            h.Network.DeliverAll();
            Assert.True(h.Host.BeginLoad("SceneX"));
            h.Network.DeliverAll();

            var report = new RespawnActivatedMsg { PlayerId = 5, Index = 2, X = 1f, Y = 2f, SceneName = "S", CheckpointId = "100:200", RoundId = h.Host.RoundId };
            c.Session.SendControl(report.Encode());
            h.Network.DeliverAll();
            Assert.Null(hostGot); // 全局序号仅由房主分配
            report.Index = 0;
            c.Session.SendControl(report.Encode());
            h.Network.DeliverAll();
            Assert.NotNull(hostGot);
            Assert.Equal((byte)1, hostGot.PlayerId); // 身份以隧道分配的 peerId 为准
            Assert.Equal((ushort)0, hostGot.Index);

            byte clientGot = 255;
            c.Session.RespawnPointActivatedReceived += pid => clientGot = pid;
            h.Host.SendControl(1, new RespawnActivatedMsg { PlayerId = 0, Index = 2, X = 1f, Y = 2f, SceneName = "S", CheckpointId = "100:200", RoundId = h.Host.RoundId }.Encode());
            h.Network.DeliverAll();
            Assert.Equal((byte)0, clientGot);

            // 追赶传送消息编解码
            var cu = new CatchUpStateMsg { SelfIndex = 1, ActiveIndex = 3, Gap = 2, RemainingUses = 3, ForceRemainingMs = 5000, Flags = 3 };
            var cub = cu.Encode();
            Assert.True(CatchUpStateMsg.TryDecode(new PacketReader(cub, 1, cub.Length - 1), out var cud));
            Assert.Equal(2, cud.Gap); Assert.Equal(3, cud.RemainingUses); Assert.Equal((ushort)5000, cud.ForceRemainingMs); Assert.Equal((byte)3, cud.Flags);
            var ct = new CatchUpTeleportMsg { RoundId = 7, ReservationId = 1, X = 5f, Y = 6f, Forced = 1, SceneName = "S2" };
            var ctb = ct.Encode();
            Assert.True(CatchUpTeleportMsg.TryDecode(new PacketReader(ctb, 1, ctb.Length - 1), out var ctd));
            Assert.Equal(5f, ctd.X); Assert.Equal((byte)1, ctd.Forced); Assert.Equal("S2", ctd.SceneName);
        }
        [Fact]
        public void RulesUpdateMsg_Codec_And_Client_Rules_Updated()
        {
            using var h = new SessionHarness(maxPlayers: 2);
            var c = h.AddClient(1);
            c.Session.SetReady(true);
            h.Network.DeliverAll();
            Assert.True(h.Host.BeginLoad("SceneX"));
            h.Network.DeliverAll();
            SessionRules got = null;
            c.Session.RulesUpdated += r => got = r;
            var rules = new SessionRules { DeathMode = DeathMode.SpectateUntilNextRespawnPoint, BalanceEnabled = true, BalanceHealthPerAdditionalPlayer = 75f, CatchUpGapThreshold = 3, CoopCutsceneAllPlayers = true };
            h.Host.BroadcastRulesUpdate(rules);
            h.Network.DeliverAll();
            Assert.NotNull(got);
            Assert.Equal(DeathMode.SpectateUntilNextRespawnPoint, got.DeathMode);
            Assert.True(got.BalanceEnabled);
            Assert.Equal(75f, got.BalanceHealthPerAdditionalPlayer);
            Assert.Equal(3, got.CatchUpGapThreshold);
            Assert.True(got.CoopCutsceneAllPlayers);
            Assert.Equal(rules.DeathMode, c.Session.Rules.DeathMode);
        }

    }
}
