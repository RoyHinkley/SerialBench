namespace SerialBench.Application;

/// <summary>Bounded manual command history; replay advances through the original sequence.</summary>
public sealed class CommandHistory
{
    private readonly List<string> entries = [];
    private int cursor;
    private int capacity = 100;
    private string draft = string.Empty;
    public int Capacity
    {
        get => capacity;
        set { capacity = Math.Max(0, value); Trim(); }
    }
    public int Count => entries.Count;
    public bool Replaying => cursor < entries.Count;

    public string? Recall(int direction, string current)
    {
        if (entries.Count == 0) return null;
        if (!Replaying && direction < 0) draft = current;
        var next = Math.Clamp(cursor + direction, 0, entries.Count);
        if (next == cursor) return null;
        cursor = next;
        return Replaying ? entries[cursor] : draft;
    }

    // Null means present an empty editor at the next-message position.
    public string? Record(string expression)
    {
        var replay = Replaying;
        var next = cursor + 1;
        var originalCount = entries.Count;
        entries.Add(expression);
        // Do not replay newly appended commands when reaching the old end.
        var hasNext = replay && next < originalCount;
        cursor = hasNext ? next : entries.Count;
        Trim();
        if (hasNext && Replaying) return entries[cursor];
        draft = string.Empty;
        return null;
    }

    public void ResetCursor()
    {
        cursor = entries.Count;
        draft = string.Empty;
    }

    public void Clear()
    {
        entries.Clear();
        cursor = 0;
        draft = string.Empty;
    }

    private void Trim()
    {
        var excess = Math.Max(0, entries.Count - capacity);
        if (excess == 0) return;
        entries.RemoveRange(0, excess);
        cursor = Math.Max(0, cursor - excess);
    }
}
