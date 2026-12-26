using System.Collections.ObjectModel;

namespace HaishinKit.Mixer.Screens.Scene;

public sealed partial class SceneFile
{
    // Build the final ordinal map while validating. Only the map survives scene construction.
    internal sealed class ResourceCollector
    {
        private SortedDictionary<string, byte[]>? pending = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> canonicalNames = new(StringComparer.Ordinal);
        private readonly HashSet<string> caseKeys = new(StringComparer.Ordinal);
        private int byteCount;

        private SortedDictionary<string, byte[]> Items => pending ??
            throw new InvalidOperationException("Scene resource collection has finished.");
        internal IReadOnlyDictionary<string, string> CanonicalNames => canonicalNames;

        internal ResourceCollector(IReadOnlyDictionary<string, byte[]>? resources = null) =>
            AddRange(resources, allowIdentical: false);

        internal void AddRange(IReadOnlyDictionary<string, byte[]>? resources, bool allowIdentical)
        {
            if (resources is null)
                return;
            if (!allowIdentical)
                CheckCount(resources.Count);
            foreach (var (name, data) in resources)
                Add(name, data, allowIdentical);
        }

        internal static void CheckCount(int count)
        {
            if (count > MaximumResourceCount)
                throw new InvalidDataException("The scene has too many resources.");
        }

        internal void Add(string name, byte[] data, bool allowIdentical = false)
        {
            if (name is null || data is null)
                throw new InvalidDataException("The scene contains a missing resource name or data.");
            if (allowIdentical && Items.TryGetValue(name, out var existing))
            {
                if (!existing.AsSpan().SequenceEqual(data))
                    throw new InvalidDataException("Scene capture contains conflicting bytes for a resource.");
                return;
            }
            ReserveName(name);
            AddBytes(name, data);
        }

        internal void AddEntry(SceneZip.Entry entry, ReadOnlyMemory<byte> archive)
        {
            string name = entry.Name[MediaPrefix.Length..];
            // Reject invalid or excess entries before allocating or inflating their contents.
            ReserveName(name);
            AddBytes(name, entry.Extract(archive, MaximumResourceBytes - byteCount));
        }

        private void ReserveName(string name)
        {
            CheckCount(Items.Count + 1);
            if (!IsResourceName(name) || !caseKeys.Add(ResourceCaseKey(name)))
                throw new InvalidDataException("The scene has an invalid or colliding resource name.");
            canonicalNames.Add(name.Normalize(), name);
        }

        private void AddBytes(string name, byte[] data)
        {
            if (data.Length > MaximumResourceBytes - byteCount)
                throw new InvalidDataException("The scene resources exceed the size limit.");
            byteCount += data.Length;
            Items.Add(name, data);
        }

        internal IReadOnlyDictionary<string, byte[]> Finish()
        {
            var result = new ReadOnlyDictionary<string, byte[]>(Items);
            pending = null;
            return result;
        }
    }
}
