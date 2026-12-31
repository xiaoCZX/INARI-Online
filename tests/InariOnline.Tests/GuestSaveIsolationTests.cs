using System;
using System.IO;
using InariOnline.Core.Saves;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class GuestSaveIsolationTests
    {
        [Theory]
        [InlineData(null)]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(10)]
        [InlineData(99)]
        public void StoryWritesRequireTheActiveTempSlotAndItsCurrentOwner(int? activeSlot)
        {
            var ownership = new GuestSaveOwnership();
            Assert.False(ownership.CanWrite(0, activeSlot));
            Assert.True(ownership.TryAcquire(out long owner));
            Assert.Equal(activeSlot == GuestSaveOwnership.Slot, ownership.CanWrite(owner, activeSlot));
            Assert.False(ownership.CanWrite(owner + 1, activeSlot));
        }

        [Fact]
        public void SwitchingBetweenPersonalAndTemporarySavesRechecksTheActiveSlot()
        {
            var ownership = new GuestSaveOwnership();
            Assert.True(ownership.TryAcquire(out long owner));
            Assert.False(ownership.CanWrite(owner, 2));
            Assert.True(ownership.CanWrite(owner, 99));
            Assert.False(ownership.CanWrite(owner, 3));
            Assert.True(ownership.RequestCleanup(owner));
            Assert.False(ownership.CanWrite(owner, 99));
        }

        [Fact]
        public void RetirementWaitsForTheSlotAndTheNativeWriter()
        {
            var ownership = new GuestSaveOwnership();
            Assert.True(ownership.TryAcquire(out long owner));
            Assert.True(ownership.RequestCleanup(owner));
            Assert.False(ownership.CanClean(owner, slotInUse: true, writesIdle: true));
            Assert.False(ownership.CanClean(owner, slotInUse: false, writesIdle: false));
            Assert.False(ownership.TryAcquire(out _));
            Assert.True(ownership.CanClean(owner, slotInUse: false, writesIdle: true));
        }

        [Fact]
        public void StaleCleanupCannotTouchLaterRounds()
        {
            var ownership = new GuestSaveOwnership();
            Assert.True(ownership.TryAcquire(out long first));
            Assert.True(ownership.RequestCleanup(first));
            Assert.True(ownership.CanClean(first, slotInUse: false, writesIdle: true));
            ownership.CompleteCleanup(first);
            Assert.True(ownership.TryAcquire(out long second));
            Assert.NotEqual(first, second);
            Assert.False(ownership.RequestCleanup(first));
            Assert.False(ownership.CanClean(first, slotInUse: false, writesIdle: true));
            Assert.False(ownership.CanWrite(first, 99));
            Assert.True(ownership.CanWrite(second, 99));

            Assert.True(ownership.RequestCleanup(second));
            ownership.CompleteCleanup(first);
            Assert.True(ownership.CanClean(second, slotInUse: false, writesIdle: true));
        }
    }

    public sealed class GuestSaveFilesTests : IDisposable
    {
        private readonly string _folder = Directory.CreateTempSubdirectory("inari-save-tests-").FullName;

        [Fact]
        public void SelectsTheNewestCompatibleMainFileAmongRegularSlots()
        {
            var start = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            WriteFile("GameSaveData0", "older", start);
            WriteFile("GameSaveData1", "newest compatible", start.AddHours(1));
            WriteFile("GameSaveData2", "incompatible", start.AddHours(2));
            WriteFile("GameSaveData0_Zone_Test", "snapshot", start.AddHours(3));
            WriteFile("GameSaveData99", "old temporary save", start.AddHours(4));

            Assert.Equal(1, GuestSaveFiles.FindLatestSlot(_folder, slot => slot != 2));
            Assert.Null(GuestSaveFiles.FindLatestSlot(_folder, _ => false));
        }

        [Fact]
        public void NoLocalMainSaveLeavesTheTemporarySlotAvailableForFreshEntry()
        {
            WriteFile("GameSaveData2_Zone_Test", "orphaned snapshot");

            Assert.Null(GuestSaveFiles.FindLatestSlot(_folder, _ => true));
            Assert.False(File.Exists(PathFor("GameSaveData99")));
        }

        [Fact]
        public void PublishesMainAndZoneFilesTogetherAndSkipsRecoveryLeftovers()
        {
            WriteFile("GameSaveData2", "main");
            WriteFile("GameSaveData2_Zone_First", "first");
            WriteFile("GameSaveData2_Zone_Second", "second");
            WriteFile("GameSaveData2_Zone_Second.tmp.bak", "recovery leftover");
            WriteFile("GameSaveData1_Zone_First", "different slot");

            GuestSaveFiles.CopyToTempSlot(_folder, 2, (path, isZone) =>
            {
                Assert.Empty(Directory.GetFiles(_folder, "GameSaveData99*"));
                File.AppendAllText(path, isZone ? " zone #99" : " main #99");
            });

            Assert.Equal("main main #99", File.ReadAllText(PathFor("GameSaveData99")));
            Assert.Equal("first zone #99", File.ReadAllText(PathFor("GameSaveData99_Zone_First")));
            Assert.Equal("second zone #99", File.ReadAllText(PathFor("GameSaveData99_Zone_Second")));
            Assert.Equal(3, Directory.GetFiles(_folder, "GameSaveData99*").Length);
            Assert.Equal("main", File.ReadAllText(PathFor("GameSaveData2")));
            Assert.Equal("first", File.ReadAllText(PathFor("GameSaveData2_Zone_First")));
            Assert.Empty(Directory.GetDirectories(_folder));
        }

        [Fact]
        public void ZoneCopyFailureLeavesTheTemporarySlotEmptyForAFreshSave()
        {
            WriteFile("GameSaveData3", "main");
            WriteFile("GameSaveData3_Zone_First", "first");
            WriteFile("GameSaveData3_Zone_Second", "second");
            int preparedZones = 0;

            Assert.Throws<IOException>(() => GuestSaveFiles.CopyToTempSlot(_folder, 3, (_, isZone) =>
            {
                if (isZone && ++preparedZones == 2) throw new IOException("snapshot copy failed");
            }));

            Assert.Empty(Directory.GetFiles(_folder, "GameSaveData99*"));
            Assert.Empty(Directory.GetDirectories(_folder));
            Assert.Equal("main", File.ReadAllText(PathFor("GameSaveData3")));
            Assert.Equal("second", File.ReadAllText(PathFor("GameSaveData3_Zone_Second")));
        }

        [Fact]
        public void MainFilePublishFailureRollsBackAlreadyPublishedZones()
        {
            WriteFile("GameSaveData0", "source main");
            WriteFile("GameSaveData0_Zone_Test", "source zone");
            WriteFile("GameSaveData99", "occupied destination");

            Assert.Throws<IOException>(() => GuestSaveFiles.CopyToTempSlot(_folder, 0, (_, _) => { }));

            Assert.Equal("occupied destination", File.ReadAllText(PathFor("GameSaveData99")));
            Assert.False(File.Exists(PathFor("GameSaveData99_Zone_Test")));
            Assert.Equal("source main", File.ReadAllText(PathFor("GameSaveData0")));
            Assert.Empty(Directory.GetDirectories(_folder));
        }

        private void WriteFile(string name, string content, DateTime? lastWrite = null)
        {
            string path = PathFor(name);
            File.WriteAllText(path, content);
            if (lastWrite.HasValue) File.SetLastWriteTimeUtc(path, lastWrite.Value);
        }

        private string PathFor(string name) => Path.Combine(_folder, name);

        public void Dispose() => Directory.Delete(_folder, recursive: true);
    }
}
