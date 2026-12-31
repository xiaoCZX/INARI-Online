using System;
using System.IO;
using BepInEx.Configuration;
using InariOnline.Game.Coop;
using InariOnline.Mod;
using Xunit;

namespace InariOnline.Tests
{
    public sealed class AlphaDefaultsTests : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("inari-config-tests-");
        private string ConfigPath => Path.Combine(_folder.FullName, "io.inari.online.cfg");

        [Fact]
        public void NewConfigAndGuestUseTheAlphaDefaults()
        {
            var config = new OnlineConfig(new ConfigFile(ConfigPath, saveOnInit: false));
            Assert.False(config.SyncStoryWithHost.Value);
            Assert.False(new CoopClientGame().SyncStoryEnabled);
            Assert.Equal(4, config.MaxPlayers.Value);

            config.MaxPlayers.Value = 1;
            Assert.Equal(2, config.MaxPlayers.Value);
            config.MaxPlayers.Value = 5;
            Assert.Equal(4, config.MaxPlayers.Value);
        }

        [Fact]
        public void SavedRoomCapacityAndStoryPreferenceAreHonored()
        {
            File.WriteAllText(ConfigPath, "[Network]\nMaxPlayers = 2\n\n[Story]\nSyncStoryWithHost = true\n");
            var config = new OnlineConfig(new ConfigFile(ConfigPath, saveOnInit: false));
            Assert.Equal(2, config.MaxPlayers.Value);
            Assert.True(config.SyncStoryWithHost.Value);
        }

        public void Dispose() => _folder.Delete(recursive: true);
    }
}
