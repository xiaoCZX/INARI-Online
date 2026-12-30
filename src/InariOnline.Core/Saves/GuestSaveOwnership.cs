namespace InariOnline.Core.Saves
{
    /// <summary>Ownership of the single temporary slot on the game thread, including while it is being retired.</summary>
    public sealed class GuestSaveOwnership
    {
        public const int Slot = 99;

        private long _lastGeneration;
        public long Generation { get; private set; }
        public bool CleanupRequested { get; private set; }

        public bool TryAcquire(out long generation)
        {
            generation = 0;
            if (Generation != 0) return false;
            Generation = generation = ++_lastGeneration;
            return true;
        }

        public bool CanWrite(long generation, int? activeSlot)
            => OwnsSlot(generation) && !CleanupRequested && activeSlot == Slot;

        public bool RequestCleanup(long generation)
        {
            if (!OwnsSlot(generation) || CleanupRequested) return false;
            CleanupRequested = true;
            return true;
        }

        public bool CanClean(long generation, bool slotInUse, bool writesIdle)
            => OwnsSlot(generation) && CleanupRequested && !slotInUse && writesIdle;

        public void CompleteCleanup(long generation)
        {
            if (!OwnsSlot(generation) || !CleanupRequested) return;
            Generation = 0;
            CleanupRequested = false;
        }

        private bool OwnsSlot(long generation) => generation != 0 && generation == Generation;
    }
}
