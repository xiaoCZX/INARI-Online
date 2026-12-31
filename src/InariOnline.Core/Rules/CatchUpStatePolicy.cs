using InariOnline.Core.Protocol;

namespace InariOnline.Core.Rules
{
    /// <summary>决定追赶状态是否需要再次发送。状态变化立即发送，稳定状态定期兜底。</summary>
    public static class CatchUpStatePolicy
    {
        public const float ResendIntervalSeconds = 2f;

        public static bool ShouldSend(CatchUpStateMsg previous, CatchUpStateMsg current, float lastSentAt, float nowSeconds)
        {
            if (current == null || previous == null || !Same(previous, current)) return true;
            return nowSeconds < lastSentAt || nowSeconds - lastSentAt >= ResendIntervalSeconds;
        }

        public static bool Same(CatchUpStateMsg a, CatchUpStateMsg b)
        {
            return a != null && b != null && a.RoundId == b.RoundId && a.SelfIndex == b.SelfIndex &&
                a.ActiveIndex == b.ActiveIndex && a.Gap == b.Gap && a.RemainingUses == b.RemainingUses &&
                a.ForceRemainingMs == b.ForceRemainingMs && a.Flags == b.Flags;
        }
    }
}
