using System;
using System.Collections.Generic;
using System.IO;

namespace InariOnline.Core.Saves
{
    public static class GuestSaveFiles
    {
        private const int RegularSlots = 4;
        private const string ZoneSuffix = "_Zone_";

        public static int? FindLatestSlot(string folder, Func<int, bool> isCompatible)
        {
            int? latest = null;
            DateTime latestWrite = DateTime.MinValue;
            for (int slot = 0; slot < RegularSlots; slot++)
            {
                var file = new FileInfo(Path.Combine(folder, SlotName(slot)));
                if (!file.Exists || !isCompatible(slot)) continue;
                if (latest.HasValue && file.LastWriteTimeUtc <= latestWrite) continue;
                latest = slot;
                latestWrite = file.LastWriteTimeUtc;
            }
            return latest;
        }

        /// <summary>Stage and prepare the full copy, then publish the main file after its zone snapshots.</summary>
        public static void CopyToTempSlot(string folder, int sourceSlot, Action<string, bool> prepareCopy)
        {
            if (sourceSlot < 0 || sourceSlot >= RegularSlots) throw new ArgumentOutOfRangeException(nameof(sourceSlot));
            string sourceName = SlotName(sourceSlot);
            string tempName = SlotName(GuestSaveOwnership.Slot);
            string staging = Path.Combine(folder, ".inari-online-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            var stagedNames = new List<string>();
            var published = new List<string>();
            try
            {
                try
                {
                    foreach (string source in Directory.EnumerateFiles(folder, sourceName + ZoneSuffix + "*"))
                    {
                        string name = Path.GetFileName(source);
                        if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                            name.EndsWith(".tmp.bak", StringComparison.OrdinalIgnoreCase) ||
                            name.EndsWith(".corrupt", StringComparison.OrdinalIgnoreCase)) continue;

                        string copyName = tempName + name.Substring(sourceName.Length);
                        string staged = Path.Combine(staging, copyName);
                        File.Copy(source, staged);
                        prepareCopy(staged, true);
                        stagedNames.Add(copyName);
                    }

                    string main = Path.Combine(staging, tempName);
                    File.Copy(Path.Combine(folder, sourceName), main);
                    prepareCopy(main, false);
                    stagedNames.Add(tempName);

                    foreach (string name in stagedNames)
                    {
                        string destination = Path.Combine(folder, name);
                        File.Move(Path.Combine(staging, name), destination);
                        published.Add(destination);
                    }
                }
                finally
                {
                    Directory.Delete(staging, recursive: true);
                }
            }
            catch
            {
                foreach (string file in published) File.Delete(file);
                throw;
            }
        }

        private static string SlotName(int slot) => $"GameSaveData{slot}";
    }
}
