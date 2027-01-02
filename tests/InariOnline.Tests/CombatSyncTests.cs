using System.Collections.Generic;
using System.Linq;
using InariOnline.Core.Net;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using Xunit;

namespace InariOnline.Tests
{
    public class CombatSyncTests
    {
        private const uint Scene = 42;

        internal static void ReportPose(SessionHarness h, SessionHarness.ClientNode c, uint scene, ushort seq = 1,
            byte flags = 1, byte hp = 100, float x = 1f, float y = 2f)
        {
            c.Session.SendControl(new PlayerPresenceMsg { RoundId = c.Session.RoundId, InSave = true, InGame = true }.Encode());
            c.Session.SetCombatScene(scene);
            h.Network.DeliverAll();
            c.Session.SendCombatAvatar(new AvatarStateMsg { SceneHash = scene, Seq = seq, Flags = flags, Hp = hp, PosX = x, PosY = y });
            h.Network.DeliverAll();
        }

        private static CombatAttackMsg Attack(uint frame = 1) => new CombatAttackMsg
        {
            Frame = frame, X = 1f, Y = 2f, Damage = 9f, Facing = 1, AttackType = (byte)GuestAttackType.CommonAttack
        };

        private static PlayerHurtMsg Hurt() => new PlayerHurtMsg { AttackType = 11, Damage = 9f };

        [Fact]
        public void GuestAttackDeliveryRetriesOnlyFailedSendsAndStopsAfterSuccessOrAttemptLimit()
        {
            var delivery = new GuestAttackDelivery();
            int sendCount = 0;
            Assert.True(delivery.CanAttempt);
            Assert.False(delivery.TrySend(() => { sendCount++; return false; }));
            Assert.Equal(1, delivery.Attempts);
            Assert.True(delivery.CanAttempt);
            Assert.True(delivery.TrySend(() => { sendCount++; return true; }));
            Assert.True(delivery.AttackSent);
            Assert.False(delivery.CanAttempt);
            Assert.False(delivery.TrySend(() => { sendCount++; return true; }));
            Assert.Equal(2, delivery.Attempts);
            Assert.Equal(2, sendCount);

            delivery.Reset();
            for (int i = 0; i < GuestAttackDelivery.MaxAttempts + 2; i++)
                delivery.TrySend(() => { sendCount++; return false; });
            Assert.Equal(GuestAttackDelivery.MaxAttempts, delivery.Attempts);
            Assert.False(delivery.AttackSent);
            Assert.False(delivery.CanAttempt);
        }

        [Fact]
        public void ReflectedAxeKeepsPerPlayerHitLedgerUntilTheNextLaunch()
        {
            var ledger = new LaunchHitLedger();
            uint firstLaunch = ledger.BeginLaunch();
            Assert.True(ledger.TryRecordHit(1));
            Assert.False(ledger.TryRecordHit(1));
            Assert.False(ledger.HasHit(2));

            uint secondLaunch = ledger.BeginLaunch();
            Assert.NotEqual(firstLaunch, secondLaunch);
            Assert.False(ledger.HasHit(1));
            Assert.True(ledger.TryRecordHit(1));
            Assert.True(ledger.TryRecordHit(2));
        }

        private static CombatStamp WithSequence(CombatStamp stamp, uint seq) =>
            new CombatStamp(stamp.Round, stamp.Connection, stamp.SceneHash, stamp.Visit, seq, stamp.TimeMs);

        [Fact]
        public void CombatAttackMsg_Codec_RoundTrip_With_AttackType_And_Truncation_Fails()
        {
            var msg = new CombatAttackMsg
            {
                Shape = 1, X = 12.5f, Y = -3.25f, Damage = 17.5f, Facing = 0, AttackType = 1,
                Stamp = new CombatStamp(2, 3, Scene, 5, 6, 1000), Frame = 42, HostVisit = 7,
                P1 = 0.5f, P2 = -0.25f, P3 = 2.5f, P4 = 1.75f, P5 = 15f, P6 = 0.1f, P7 = 0.2f, P8 = 6f
            };
            var bytes = msg.Encode();
            Assert.Equal((byte)MsgId.CombatAttack, bytes[0]);
            Assert.True(CombatAttackMsg.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out var d));
            Assert.Equal(msg.Stamp, d.Stamp);
            Assert.Equal(msg.Frame, d.Frame);
            Assert.Equal(msg.HostVisit, d.HostVisit);
            Assert.Equal((byte)1, d.Shape);
            Assert.Equal(12.5f, d.X);
            Assert.Equal(-3.25f, d.Y);
            Assert.Equal(17.5f, d.Damage);
            Assert.Equal((byte)0, d.Facing);
            Assert.Equal(1, d.AttackType);
            Assert.Equal(0.5f, d.P1);
            Assert.Equal(-0.25f, d.P2);
            Assert.Equal(2.5f, d.P3);
            Assert.Equal(1.75f, d.P4);
            Assert.Equal(15f, d.P5);
            Assert.Equal(0.1f, d.P6);
            Assert.Equal(0.2f, d.P7);
            Assert.Equal(6f, d.P8);
            for (int cut = 0; cut < bytes.Length - 1; cut++)
            {
                var slice = bytes.Take(cut + 1).ToArray();
                Assert.False(CombatAttackMsg.TryDecode(new PacketReader(slice, 1, slice.Length - 1), out _), $"truncated {cut} must fail");
            }
        }

        [Fact]
        public void PlayerHurtMsg_Codec_RoundTrip_And_Truncation_Fails()
        {
            var msg = new PlayerHurtMsg
            {
                Damage = 25f, KnockbackPower = 4.5f, KnockbackDuration = 0.35f,
                Stamp = new CombatStamp(2, 3, Scene, 5, 6, 1000), Target = 1, HostVisit = 7,
                DirectionX = -1f, AttackType = 11, SourceX = 100.5f, SourceY = -20.25f
            };
            var bytes = msg.Encode();
            Assert.Equal((byte)MsgId.PlayerHurt, bytes[0]);
            Assert.True(PlayerHurtMsg.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out var d));
            Assert.Equal(msg.Stamp, d.Stamp);
            Assert.Equal(msg.Target, d.Target);
            Assert.Equal(msg.HostVisit, d.HostVisit);
            Assert.Equal(25f, d.Damage);
            Assert.Equal(4.5f, d.KnockbackPower);
            Assert.Equal(0.35f, d.KnockbackDuration);
            Assert.Equal(-1f, d.DirectionX);
            Assert.Equal(11, d.AttackType);
            Assert.Equal(100.5f, d.SourceX);
            Assert.Equal(-20.25f, d.SourceY);
            for (int cut = 0; cut < bytes.Length - 1; cut++)
            {
                var slice = bytes.Take(cut + 1).ToArray();
                Assert.False(PlayerHurtMsg.TryDecode(new PacketReader(slice, 1, slice.Length - 1), out _), $"truncated {cut} must fail");
            }
        }

        [Fact]
        public void Sessions_Route_CombatAttack_To_Host_And_PlayerHurt_To_Guest()
        {
            using var h = new SessionHarness(maxPlayers: 2);
            var c = h.AddClient(1);
            c.Session.SetReady(true);
            h.Network.DeliverAll();
            Assert.True(h.Host.BeginLoad("SceneX"));
            h.Network.DeliverAll();
            Assert.Equal(SessionState.InGame, c.Session.State);
            h.Host.SetCombatScene(Scene);
            AvatarStateMsg receivedPose = null;
            h.Host.AvatarStateReceived += (_, pose) => receivedPose = pose;
            ReportPose(h, c, Scene);
            Assert.True(h.Host.TryGetCombatPose(1, Scene, out var combatPose));
            Assert.Same(receivedPose, combatPose);
            Assert.Equal(h.Host.RoundId, combatPose.RoundId);

            CombatAttackMsg hostGot = null; byte hostPid = 255;
            h.Host.CombatAttackReceived += (pid, m) => { hostPid = pid; hostGot = m; };
            Assert.True(c.Session.SendCombatAttack(Scene, Attack()));
            h.Network.DeliverAll();
            Assert.NotNull(hostGot);
            Assert.Equal((byte)1, hostPid);
            Assert.Equal(2, hostGot.AttackType);

            PlayerHurtMsg clientGot = null;
            c.Session.PlayerHurtReceived += m => clientGot = m;
            Assert.True(h.Host.SendPlayerHurt(1, Scene, new PlayerHurtMsg
            {
                Damage = 3f, KnockbackPower = 2f, KnockbackDuration = 0.2f, DirectionX = 1f,
                AttackType = 11, SourceX = 5f, SourceY = 6f
            }));
            h.Network.DeliverAll();
            Assert.NotNull(clientGot);
            Assert.Equal(3f, clientGot.Damage);
            Assert.Equal(11, clientGot.AttackType);

            // 客人不得伪造房主→客人的受击消息：房主端忽略并计为未知包
            long before = h.Host.UnknownPackets;
            c.Session.SendControl(new PlayerHurtMsg { Damage = 999f }.Encode());
            h.Network.DeliverAll();
            Assert.True(h.Host.UnknownPackets > before);
            Assert.Equal(3f, clientGot.Damage);
        }

        [Fact]
        public void Attack_Requires_Joined_Current_Visit_And_Fresh_Live_Pose()
        {
            using var h = new SessionHarness(3);
            var c = h.AddClient(1);
            int accepted = 0;
            h.Host.CombatAttackReceived += (_, _) => accepted++;
            Assert.False(c.Session.SendCombatAttack(Scene, Attack()));
            h.StartGame();
            h.Host.SetCombatScene(Scene);
            c.Session.SetCombatScene(Scene);
            h.Network.DeliverAll();

            Assert.True(c.Session.SendCombatAttack(Scene, Attack()));
            h.Network.DeliverAll();
            Assert.Equal(0, accepted); // A scene announcement alone grants no authority.
            ReportPose(h, c, Scene, flags: 5, hp: 1);
            Assert.True(c.Session.SendCombatAttack(Scene, Attack()));
            h.Network.DeliverAll();
            Assert.Equal(0, accepted);
            ReportPose(h, c, Scene, seq: 2);
            var first = Attack();
            Assert.True(c.Session.SendCombatAttack(Scene, first));
            h.Network.DeliverAll();
            Assert.Equal(1, accepted);

            var forged = Attack(2);
            forged.Stamp = WithSequence(first.Stamp, 50);
            forged.HostVisit = first.HostVisit;
            h.Network.Host.RaisePacket(2, PacketChannel.Control, forged.Encode());
            h.Network.Host.RaisePacket(1, PacketChannel.Control, first.Encode());
            Assert.Equal(1, accepted);

            h.Host.SetCombatScene(99);
            h.Host.SetCombatScene(Scene);
            h.Network.DeliverAll();
            h.Network.Host.RaisePacket(1, PacketChannel.Control, forged.Encode());
            Assert.Equal(1, accepted); // Same scene hash, previous host visit.

            c.Session.SetCombatScene(0);
            ReportPose(h, c, Scene, seq: 3);
            var current = Attack(2);
            Assert.True(c.Session.SendCombatAttack(Scene, current));
            h.Network.DeliverAll();
            Assert.Equal(2, accepted);
            forged.HostVisit = current.HostVisit;
            h.Network.Host.RaisePacket(1, PacketChannel.Control, forged.Encode());
            Assert.Equal(2, accepted); // Same scene hash, previous guest visit.

            c.Session.SendControl(new PlayerPresenceMsg { RoundId = c.Session.RoundId, InSave = true, InGame = false }.Encode());
            var away = Attack(3);
            Assert.True(c.Session.SendCombatAttack(Scene, away));
            h.Network.DeliverAll();
            Assert.Equal(2, accepted);
            c.Session.SetCombatScene(0);
            ReportPose(h, c, Scene, seq: 4);
            h.TickAll(0.37f, 1);
            Assert.True(c.Session.SendCombatAttack(Scene, Attack(4)));
            h.Network.DeliverAll();
            Assert.Equal(2, accepted); // The latest pose has expired.

            var oldAttack = Attack(5);
            Assert.True(c.Session.SendCombatAttack(Scene, oldAttack));
            h.TickAll(0.5f, 1);
            ReportPose(h, c, Scene, seq: 5);
            h.Network.Host.RaisePacket(1, PacketChannel.Control, oldAttack.Encode());
            Assert.Equal(2, accepted); // A fresh pose cannot revive an expired attack.
        }

        [Fact]
        public void Attack_Drops_Duplicates_And_Allows_Independent_Combo_Windows()
        {
            using var h = new SessionHarness();
            var c = h.AddClient(1);
            h.StartGame();
            h.Host.SetCombatScene(Scene);
            ReportPose(h, c, Scene);
            var accepted = new List<CombatAttackMsg>();
            h.Host.CombatAttackReceived += (_, msg) => accepted.Add(msg);

            var first = Attack(10);
            Assert.True(c.Session.SendCombatAttack(Scene, first));
            c.Session.SendControl(first.Encode());
            for (int i = 0; i < 4; i++) Assert.True(c.Session.SendCombatAttack(Scene, Attack(10)));
            for (int i = 0; i < 5; i++) Assert.True(c.Session.SendCombatAttack(Scene, Attack((uint)(11 + i))));
            h.Network.DeliverAll();

            Assert.Equal(8, accepted.Count);
            Assert.Equal(4, accepted.Count(attack => attack.Frame == 10));
            Assert.Equal(8, accepted.Select(attack => attack.Stamp.Sequence).Distinct().Count());
            h.TickAll(0.12f, 1);
            Assert.True(c.Session.SendCombatAttack(Scene, Attack(16)));
            h.Network.DeliverAll();
            Assert.Equal(9, accepted.Count);
        }

        [Fact]
        public void Attack_Bounds_Use_Host_Power_And_Reject_Invalid_Origin_And_Types()
        {
            var pose = new AvatarStateMsg { SceneHash = Scene, Flags = 1, Hp = 100, PosX = 1f, PosY = 2f };
            var msg = Attack();
            msg.Shape = 1;
            msg.P1 = 9000f; msg.P2 = -9000f; msg.P3 = 9000f; msg.P4 = 9000f;
            msg.Damage = 1e9f;
            Assert.True(CombatPolicy.AuthorizeAttack(msg, pose, Scene, 12f));
            Assert.Equal(36f, msg.Damage);
            Assert.Equal(2.5f, msg.P1);
            Assert.Equal(-2.5f, msg.P2);
            Assert.Equal(7f, msg.P3);
            Assert.Equal(7f, msg.P4);
            msg.X = 42f;
            Assert.False(CombatPolicy.AuthorizeAttack(msg, pose, Scene, 12f));
            msg.X = 1f;
            msg.AttackType = 11; // EnemyAttack
            Assert.False(CombatPolicy.AuthorizeAttack(msg, pose, Scene, 12f));
            msg.AttackType = (byte)GuestAttackType.ShurikenDashAttack;
            msg.Shape = 4;
            msg.P6 = 1f; msg.P8 = 9f;
            Assert.True(CombatPolicy.AuthorizeAttack(msg, pose, Scene, 12f));
            Assert.Equal(9f, msg.P8);
            msg.P6 = 0f;
            Assert.False(CombatPolicy.AuthorizeAttack(msg, pose, Scene, 12f));
        }

        [Fact]
        public void Hurt_Drops_Duplicates_Old_Rounds_Old_Visits_Wrong_Targets_And_Delayed_Hits()
        {
            using var h = new SessionHarness(3);
            var c = h.AddClient(1);
            var other = h.AddClient(2);
            h.StartGame();
            h.Host.SetCombatScene(Scene);
            ReportPose(h, c, Scene);
            ReportPose(h, other, Scene);
            int hits = 0;
            c.Session.PlayerHurtReceived += _ => hits++;

            var live = Hurt();
            Assert.True(h.Host.SendPlayerHurt(1, Scene, live));
            var livePacket = live.Encode();
            h.Network.DeliverAll();
            Assert.Equal(1, hits);
            c.Endpoint.InjectFromHost(PacketChannel.Control, livePacket);
            var wrongTarget = Hurt();
            Assert.True(h.Host.SendPlayerHurt(2, Scene, wrongTarget));
            c.Endpoint.InjectFromHost(PacketChannel.Control, wrongTarget.Encode());
            wrongTarget.Target = 1;
            c.Endpoint.InjectFromHost(PacketChannel.Control, wrongTarget.Encode()); // Connection differs despite edited target.
            Assert.Equal(1, hits);

            var delayed = Hurt();
            Assert.True(h.Host.SendPlayerHurt(1, Scene, delayed));
            h.Host.Tick(0.42f);
            c.Session.Tick(0.42f);
            h.Network.DeliverAll();
            Assert.Equal(1, hits);
            Assert.False(h.Host.SendPlayerHurt(1, Scene, Hurt()));
            ReportPose(h, c, Scene, seq: 2);

            Assert.True(h.Host.SendPlayerHurt(1, Scene, Hurt()));
            c.Session.SetCombatScene(0);
            ReportPose(h, c, Scene, seq: 3);
            Assert.Equal(1, hits);

            Assert.True(h.Host.SendPlayerHurt(1, Scene, Hurt()));
            c.Session.SetCombatScene(99);
            h.Network.DeliverAll();
            Assert.Equal(1, hits);

            ReportPose(h, c, Scene, seq: 4);
            var previousRound = Hurt();
            Assert.True(h.Host.SendPlayerHurt(1, Scene, previousRound));
            h.Network.DeliverAll();
            Assert.Equal(2, hits);
            Assert.True(h.Host.SuspendSessionToLobby("next"));
            h.Network.DeliverAll();
            h.StartGame();
            h.Host.SetCombatScene(Scene);
            ReportPose(h, c, Scene, seq: 5);
            c.Endpoint.InjectFromHost(PacketChannel.Control, previousRound.Encode());
            Assert.Equal(2, hits);
            Assert.True(h.Host.SendPlayerHurt(1, Scene, Hurt()));
            h.Network.DeliverAll();
            Assert.Equal(3, hits);

            var previousHostVisit = Hurt();
            Assert.True(h.Host.SendPlayerHurt(1, Scene, previousHostVisit));
            h.Network.DeliverAll();
            Assert.Equal(4, hits);
            h.Host.SetCombatScene(0);
            h.Host.SetCombatScene(Scene);
            h.Network.DeliverAll();
            previousHostVisit.Stamp = WithSequence(previousHostVisit.Stamp, previousHostVisit.Stamp.Sequence + 100);
            c.Endpoint.InjectFromHost(PacketChannel.Control, previousHostVisit.Encode());
            Assert.Equal(4, hits);
        }

        [Fact]
        public void Reused_Slot_Does_Not_Accept_Previous_Connection_Attacks()
        {
            using var h = new SessionHarness();
            var c = h.AddClient(1);
            h.StartGame();
            h.Host.SetCombatScene(Scene);
            ReportPose(h, c, Scene);
            var old = Attack();
            Assert.True(c.Session.SendCombatAttack(Scene, old));
            h.Network.DeliverAll();

            h.Network.DisconnectClient(1, DisconnectReasonCode.TransportClosed);
            h.Network.DeliverAll();
            c.Session.Dispose();
            var next = h.AddClient(1);
            ReportPose(h, next, Scene);
            var received = new List<CombatAttackMsg>();
            h.Host.CombatAttackReceived += (_, attack) => received.Add(attack);
            old.Stamp = WithSequence(old.Stamp, 200);
            h.Network.Host.RaisePacket(1, PacketChannel.Control, old.Encode());
            Assert.Empty(received);
            Assert.True(next.Session.SendCombatAttack(Scene, Attack()));
            h.Network.DeliverAll();
            Assert.NotEqual(old.Stamp.Connection, Assert.Single(received).Stamp.Connection);
        }

        [Fact]
        public void Kunai_Mark_Attack_Must_Match_A_Recent_Throw_And_Uses_It_Once()
        {
            using var h = new SessionHarness();
            var c = h.AddClient(1);
            h.StartGame();
            h.Host.SetCombatScene(Scene);
            ReportPose(h, c, Scene);
            var received = new List<CombatAttackMsg>();
            h.Host.CombatAttackReceived += (_, attack) => received.Add(attack);

            CombatAttackMsg Teleport(float x, float y) => new CombatAttackMsg
            {
                Shape = CombatAttackMsg.KunaiTeleportShape, AttackType = (byte)GuestAttackType.ShurikenDash,
                Frame = 1, X = 1f, Y = 2f, Facing = 1, Damage = 10f, P1 = x, P2 = y, P3 = x, P4 = y
            };

            Assert.True(c.Session.SendCombatAttack(Scene, Teleport(12f, 2f)));
            c.Session.SendShurikenFx(Scene, new ShurikenFxMsg { VisualId = 1, X = 1f, Y = 2f, Speed = 95f, Range = 15f });
            Assert.True(c.Session.SendCombatAttack(Scene, Teleport(12f, 12f)));
            h.Network.DeliverAll();
            Assert.Empty(received);
            c.Session.SendShurikenFx(Scene, new ShurikenFxMsg { Kind = ShurikenFxMsg.Remove, VisualId = 1 });
            Assert.True(c.Session.SendCombatAttack(Scene, Teleport(12f, 2f)));
            Assert.True(c.Session.SendCombatAttack(Scene, Teleport(12f, 2f)));
            h.Network.DeliverAll();
            Assert.Single(received);
        }

        [Fact]
        public void Shared_Mark_Consumption_Requires_An_Owner_And_A_Successful_Native_Reset()
        {
            var tracker = new MarkOwnershipTracker();
            var host = new MarkOwner(PlayerId.Host, 0);
            var oldGuest = new MarkOwner(new PlayerId(1), 7);
            var newGuest = new MarkOwner(new PlayerId(1), 8);
            const uint target = 42;
            Assert.True(tracker.TryAddMark(target, oldGuest));
            Assert.True(tracker.TryAddMark(target, host));
            Assert.True(tracker.TryAddMark(target, null));
            Assert.False(tracker.TryAddMark(target, host));
            Assert.True(tracker.TryPrepareDetonation(target, oldGuest, out var failed));
            Assert.Equal(3, tracker.Count(target));
            Assert.False(tracker.CommitDetonation(failed, nativeSucceeded: false).Success);
            Assert.True(tracker.HasOwnMark(target, host));

            tracker.InvalidateOwner(oldGuest);
            Assert.False(tracker.TryPrepareDetonation(target, oldGuest, out _));
            Assert.False(tracker.TryPrepareDetonation(target, newGuest, out _));
            Assert.False(tracker.CommitDetonation(failed, nativeSucceeded: true).Success);
            Assert.Equal(3, tracker.Count(target));
            Assert.True(tracker.TryPrepareDetonation(target, host, out var pending));
            Assert.True(tracker.CommitDetonation(pending, nativeSucceeded: true).Success);
            Assert.Equal(0, tracker.Count(target));

            Assert.True(tracker.TryAddMark(target, newGuest));
            Assert.True(tracker.TryPrepareDetonation(target, newGuest, out var obsolete));
            tracker.Reset(target);
            Assert.True(tracker.TryAddMark(target, newGuest));
            Assert.False(tracker.CommitDetonation(obsolete, nativeSucceeded: true).Success);
            Assert.True(tracker.TryPrepareDetonation(target, newGuest, out var successful));
            Assert.True(tracker.CommitDetonation(successful, nativeSucceeded: true).Success);
            Assert.False(tracker.CommitDetonation(successful, nativeSucceeded: true).Success);
        }

        [Fact]
        public void Combat_Time_Window_Handles_Wrap_And_Rejects_Future_And_Expired_Packets()
        {
            Assert.True(CombatPolicy.IsFresh(10, uint.MaxValue - 9, 400));
            Assert.True(CombatPolicy.IsFresh(1000, 1100, 400));
            Assert.False(CombatPolicy.IsFresh(1000, 1300, 400));
            Assert.False(CombatPolicy.IsFresh(1000, 599, 400));
        }
    }
}
