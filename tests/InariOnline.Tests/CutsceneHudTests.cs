using System;
using InariOnline.Core.Protocol;
using InariOnline.Core.Rules;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class CutsceneHudTests
    {
        [Fact]
        public void HudModelUsesTheEarliestDeadlineAndPreservesProgress()
        {
            var model = new CutsceneHudStateModel();
            model.Upsert("Scene_A|id:later", 2, 1, 2, 20f, CutsceneHudPhase.Waiting);
            model.Upsert("Scene_A|id:early", 1, 2, 3, 10f, CutsceneHudPhase.Waiting);

            var snapshot = model.Snapshot(7.5f, "Scene_A");
            Assert.True(snapshot.HasActiveGate);
            Assert.Equal(CutsceneHudPhase.Waiting, snapshot.Phase);
            Assert.Equal(2, snapshot.TriggeredCount);
            Assert.Equal(3, snapshot.ExpectedCount);
            Assert.Equal(2.5f, snapshot.RemainingSeconds, 3);
            Assert.Equal("Scene_A|id:early", snapshot.Key);

            model.Upsert("Scene_A|id:early", 1, 8, 3, 10f, CutsceneHudPhase.Ready);
            snapshot = model.Snapshot(9.5f, "Scene_A");
            Assert.Equal(CutsceneHudPhase.Ready, snapshot.Phase);
            Assert.Equal(3, snapshot.TriggeredCount);
        }

        [Fact]
        public void HudModelTracksLocalUnknownProgressThenTimeoutAndClear()
        {
            var model = new CutsceneHudStateModel();
            model.Upsert("Scene_A|id:local", 1, 0, 0, 15f, CutsceneHudPhase.Waiting);
            var waiting = model.Snapshot(4f, "Scene_A");
            Assert.Equal(0, waiting.ExpectedCount);
            Assert.Equal(11f, waiting.RemainingSeconds, 3);

            model.Remove("Scene_A|id:local", 1);
            model.ShowNotice("Scene_A|id:local", CutsceneHudNotice.TimedOut, 15f);
            var timeout = model.Snapshot(16f, "Scene_A");
            Assert.False(timeout.HasActiveGate);
            Assert.Equal(CutsceneHudNotice.TimedOut, timeout.Notice);

            model.Clear();
            Assert.False(model.Snapshot(16f, "Scene_A").HasNotice);
        }

        [Fact]
        public void CutsceneSyncProgressCodecValidatesAndRoundTrips()
        {
            var source = new CutsceneSyncMsg
            {
                Action = CutsceneSyncMsg.Waiting,
                RoundId = 9,
                SyncId = 12,
                TriggeredCount = 2,
                ExpectedCount = 3,
                RemainingMs = 14999,
                Key = "Scene_A|id:intro"
            };
            var bytes = source.Encode();
            Assert.Equal((byte)MsgId.CutsceneSync, bytes[0]);
            Assert.True(CutsceneSyncMsg.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out var decoded));
            Assert.Equal(source.RoundId, decoded.RoundId);
            Assert.Equal(source.SyncId, decoded.SyncId);
            Assert.Equal(source.TriggeredCount, decoded.TriggeredCount);
            Assert.Equal(source.ExpectedCount, decoded.ExpectedCount);
            Assert.Equal(source.RemainingMs, decoded.RemainingMs);
            Assert.Equal(source.Key, decoded.Key);

            var invalid = (byte[])bytes.Clone();
            invalid[1] = 0xFF;
            Assert.False(CutsceneSyncMsg.TryDecode(new PacketReader(invalid, 1, invalid.Length - 1), out _));
            Assert.Throws<ArgumentException>(() => new CutsceneSyncMsg
            {
                Action = CutsceneSyncMsg.Waiting, SyncId = 1, TriggeredCount = 0, ExpectedCount = 0,
                RemainingMs = 1000, Key = "Scene_A|id:intro"
            }.Encode());
        }

        [Fact]
        public void BarrierProgressCountsExpectedPlayersAfterDeparture()
        {
            var barrier = new CutsceneBarrier(new byte[] { 1, 2 }, 15f);
            barrier.Trigger(0);
            barrier.Trigger(1);
            Assert.Equal(3, barrier.ExpectedCount);
            Assert.Equal(2, barrier.TriggeredCount);
            barrier.Remove(2);
            Assert.Equal(2, barrier.ExpectedCount);
            Assert.True(barrier.IsReady(14f));
        }
    }
}
