namespace HaishinKit.Playback;

/// <summary>Bounded, non-blocking adaptation of the Kotlin BufferController.</summary>
/// <remarks>Call from one consumer or protect compound operations with the playback session lock.</remarks>
internal sealed class PlaybackBuffer<T>(int capacity)
{
    internal readonly record struct Entry(TimeSpan Start, TimeSpan End, T Value);

    private readonly Queue<Entry> entries = new();
    public TimeSpan? LastStart { get; private set; }
    public Entry? First => entries.TryPeek(out Entry item) ? item : null;
    public TimeSpan End { get; private set; }
    public TimeSpan Duration { get; private set; }
    public int Count => entries.Count;
    public bool IsFull => entries.Count == capacity;

    public Queue<Entry>.Enumerator GetEnumerator() => entries.GetEnumerator();

    public bool Enqueue(TimeSpan start, TimeSpan duration, T value)
    {
        if (duration <= TimeSpan.Zero || (LastStart is { } last && start <= last))
            return false;
        if (entries.Count == capacity)
            RemoveFirst();
        End = start + duration;
        LastStart = start;
        entries.Enqueue(new(start, End, value));
        Duration += duration;
        return true;
    }

    public void RemoveFirst()
    {
        Entry removed = entries.Dequeue();
        Duration -= removed.End - removed.Start;
    }

    public void Clear()
    {
        entries.Clear();
        LastStart = null;
        End = TimeSpan.Zero;
        Duration = TimeSpan.Zero;
    }
}
