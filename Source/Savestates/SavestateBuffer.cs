using System.Collections.Generic;
using System.Threading.Tasks;

namespace PreciseSavestates.Savestates;

// The last few savestates in memory, newest first, with a cursor to step through them
public class SavestateBuffer(int capacity) {
    public record Entry(string Name, Task<string> Json);

    private readonly List<Entry> entries = [];

    // the last loaded entry, -1 until the first step back
    public int Cursor { get; private set; } = -1;

    public int Count => entries.Count;

    // a snapshot is a detached copy, so it serializes in the background
    public void Push(string name, Savestate savestate) {
        entries.Insert(0, new Entry(name, Task.Run(savestate.Serialize)));
        if (entries.Count > capacity) {
            entries.RemoveAt(capacity);
        }

        Cursor = -1;
    }

    public Entry? Older() => Cursor + 1 < entries.Count ? entries[++Cursor] : null;

    public Entry? Current() => Cursor >= 0 ? entries[Cursor] : null;

    public Entry? Newer() => Cursor > 0 ? entries[--Cursor] : null;
}
