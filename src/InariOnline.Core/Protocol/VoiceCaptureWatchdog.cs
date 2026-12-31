namespace InariOnline.Core.Protocol
{
    /// <summary>Limits a continuous run of empty observations during active microphone capture.</summary>
    public sealed class VoiceCaptureWatchdog
    {
        public const double NoDataTimeoutSeconds = 5.0;
        private double? _noDataSince;

        public bool ObserveNoData(double nowSeconds)
        {
            if (!_noDataSince.HasValue) _noDataSince = nowSeconds;
            return nowSeconds - _noDataSince.Value >= NoDataTimeoutSeconds;
        }

        public void Reset() => _noDataSince = null;
    }
}
