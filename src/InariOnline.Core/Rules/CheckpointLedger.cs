using System;
using System.Collections.Generic;
using System.Globalization;
using InariOnline.Core.Protocol;

namespace InariOnline.Core.Rules
{
    public readonly struct CheckpointLocation
    {
        public string Scene { get; }
        public string Id { get; }
        public float X { get; }
        public float Y { get; }

        private CheckpointLocation(string scene, string id, float x, float y)
        {
            Scene = scene;
            Id = id;
            X = x;
            Y = y;
        }

        public static bool TryCreate(string scene, float x, float y, out CheckpointLocation location)
        {
            location = default;
            if (string.IsNullOrWhiteSpace(scene) || !ProtocolValidation.IsCheckpointPosition(x, y)) return false;
            // Matches the native save-point coordinate precision. Scene names scope the ID.
            string id = string.Format(CultureInfo.InvariantCulture, "{0}:{1}", (int)Math.Round(x * 100f), (int)Math.Round(y * 100f));
            location = new CheckpointLocation(scene, id, x, y);
            return true;
        }

        public bool IsNear(string scene, float x, float y, float radius)
        {
            float dx = x - X, dy = y - Y;
            return Scene != null && string.Equals(Scene, scene, StringComparison.Ordinal) && dx * dx + dy * dy <= radius * radius;
        }
    }

    public readonly struct CheckpointRecord
    {
        public int Index { get; }
        public CheckpointLocation Location { get; }

        public CheckpointRecord(int index, CheckpointLocation location)
        {
            Index = index;
            Location = location;
        }
    }

    /// <summary>First verified activation assigns a room ordinal. Repeated IDs retain their original destination.</summary>
    public sealed class CheckpointLedger
    {
        private readonly Dictionary<(string Scene, string Id), CheckpointRecord> _points =
            new Dictionary<(string, string), CheckpointRecord>();

        public CheckpointRecord Latest { get; private set; }

        public bool TryGet(CheckpointLocation location, out CheckpointRecord checkpoint) =>
            _points.TryGetValue((location.Scene, location.Id), out checkpoint);

        public bool TryConfirm(int index, CheckpointLocation location)
        {
            if (index <= Latest.Index || index > ushort.MaxValue || location.Id == null || TryGet(location, out _)) return false;
            Latest = new CheckpointRecord(index, location);
            _points.Add((location.Scene, location.Id), Latest);
            return true;
        }

        public void Reset()
        {
            _points.Clear();
            Latest = default;
        }

        internal void CopyFrom(CheckpointLedger other)
        {
            if (ReferenceEquals(this, other) || other.Latest.Index <= Latest.Index) return;
            foreach (var point in other._points) _points[point.Key] = point.Value;
            Latest = other.Latest;
        }
    }
}
