using System;
using System.Buffers.Binary;
using System.Linq;
using InariOnline.Core.Protocol;
using Xunit;

namespace InariOnline.Tests
{
    public class StorySyncCodecTests
    {
        [Fact]
        public void StorySync_RoundTrips_With_Unlocks_And_Rejects_Truncation()
        {
            var msg = new StorySyncMsg
            {
                RoundId = 7,
                SpawnX = 230.5f, SpawnY = -611.25f, SpawnZ = 0f,
                Scene = "Scene_Kanae_Lv001_Dev",
                PlayedKeys = new[] { "TL_A_IsPlayed", "TL_B_IsPlayed" },
                SkillMask = (ushort)((1 << 1) | (1 << 7) | (1 << 8)),
                EquippedSkills = new byte[] { 1, 7 },
                Difficulty = 2,
                UnlockedShopItems = new[] { "shop_item_01", "shop_item_02" },
                CollectedItems = new[] { "item_kunai", "item_charm" },
                CollectedHidden = new[] { "hidden_01" },
                SeenTutorialSteps = new[] { "tutorial_throw" },
                UnlockedHubs = new[] { "hub_01", "hub_02" },
                EnteredZones = new[] { "zone_01" }
            };
            var bytes = msg.Encode();
            Assert.True(StorySyncMsg.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out var d));
            Assert.Equal(msg.Scene, d.Scene);
            Assert.Equal(msg.SpawnX, d.SpawnX);
            Assert.Equal(msg.PlayedKeys, d.PlayedKeys);
            Assert.Equal(msg.SkillMask, d.SkillMask);
            Assert.True((d.SkillMask & (1 << 1)) != 0);
            Assert.True((d.SkillMask & (1 << 7)) != 0);
            Assert.False((d.SkillMask & (1 << 2)) != 0);
            Assert.Equal(msg.EquippedSkills, d.EquippedSkills);
            Assert.Equal((byte)2, d.Difficulty);
            Assert.Equal(msg.UnlockedShopItems, d.UnlockedShopItems);
            Assert.Equal(msg.CollectedItems, d.CollectedItems);
            Assert.Equal(msg.CollectedHidden, d.CollectedHidden);
            Assert.Equal(msg.SeenTutorialSteps, d.SeenTutorialSteps);
            Assert.Equal(msg.UnlockedHubs, d.UnlockedHubs);
            Assert.Equal(msg.EnteredZones, d.EnteredZones);

            // 截断的包必须拒绝
            for (int len = 0; len < bytes.Length - 1; len += 7)
                Assert.False(StorySyncMsg.TryDecode(new PacketReader(bytes, 1, len), out _));
        }

        [Fact]
        public void StoryBudgetAcceptsTheMaximumFrameAndRejectsOverflowWithoutTruncation()
        {
            var story = new StorySyncMsg { RoundId = 1, Scene = "Forest_01" };
            int available = StorySyncMsg.MaxPacketBytes - story.Encode().Length;
            int keyBytes = StorySyncMsg.MaxKeyBytes + sizeof(ushort);
            var fullKeys = Enumerable.Repeat(new string('a', StorySyncMsg.MaxKeyBytes), available / keyBytes);
            string lastKey = new string('b', available % keyBytes - sizeof(ushort));
            story.UnlockedShopItems = fullKeys.Append(lastKey).ToArray();
            byte[] packet = story.Encode();
            Assert.Equal(StorySyncMsg.MaxPacketBytes, packet.Length);
            Assert.True(StorySyncMsg.TryDecode(new PacketReader(packet, 1, packet.Length - 1), out var decoded));
            Assert.Equal(story.UnlockedShopItems, decoded.UnlockedShopItems);
            byte[] tooBig = packet.Concat(new byte[] { 0 }).ToArray();
            Assert.False(StorySyncMsg.TryDecode(new PacketReader(tooBig, 1, tooBig.Length - 1), out _));

            story.UnlockedShopItems[^1] += "c";
            Assert.Contains("packet exceeds", Assert.Throws<InvalidOperationException>(() => story.Encode()).Message);
            story.UnlockedShopItems = new string[StorySyncMsg.MaxSetItems + 1];
            Assert.Throws<InvalidOperationException>(() => story.Encode());
            story.UnlockedShopItems = new[] { new string('界', 54) };
            Assert.Throws<InvalidOperationException>(() => story.Encode());
        }

        [Fact]
        public void StoryValidationRejectsBadSceneSpawnSkillsAndDifficultyOnBothSides()
        {
            var story = new StorySyncMsg { RoundId = 1, Scene = "Forest", EquippedSkills = new byte[] { 1 } };
            byte[] valid = story.Encode();
            void RejectMutation(int offset, byte value)
            {
                var bytes = (byte[])valid.Clone();
                bytes[offset] = value;
                Assert.False(StorySyncMsg.TryDecode(new PacketReader(bytes, 1, bytes.Length - 1), out _));
            }

            RejectMutation(19, (byte)'/');
            int skillMask = 19 + story.Scene.Length + sizeof(ushort);
            RejectMutation(skillMask + 1, 0x80);
            RejectMutation(skillMask + 3, byte.MaxValue);
            RejectMutation(skillMask + 4, 3);
            BinaryPrimitives.WriteInt32LittleEndian(valid.AsSpan(5, 4), BitConverter.SingleToInt32Bits(float.NaN));
            Assert.False(StorySyncMsg.TryDecode(new PacketReader(valid, 1, valid.Length - 1), out _));

            story.SpawnZ = float.PositiveInfinity;
            Assert.Throws<InvalidOperationException>(() => story.Encode());
            story.SpawnZ = ProtocolValidation.MaxCoord + 1;
            Assert.Throws<InvalidOperationException>(() => story.Encode());
            story.SpawnZ = 0;
            story.Scene = "../Forest";
            Assert.Throws<InvalidOperationException>(() => story.Encode());
        }
    }
}
