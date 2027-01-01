using System;
using System.Collections.Generic;

namespace Multiplayer.Utils;

public class IdPool<T> where T : struct
{
    private T currentId;
    private readonly Queue<T> releasedIds;

    public IdPool()
    {
        currentId = default;
        releasedIds = new Queue<T>();
    }

    public T NextId {
        get {
            if (releasedIds.Count > 0)
                return releasedIds.Dequeue();

            dynamic incrementedId = currentId;
            incrementedId++;

            if (incrementedId.CompareTo(default(T)) == 0)
                throw new OverflowException("IdPool has reached the maximum possible id.");

            currentId = incrementedId;
            return currentId;
        }
    }

    public void ReleaseId(T id)
    {
        // The default value is never issued by NextId; accepting it back would later hand
        // id 0 ("no id") to a real object, which could then never be referenced over the network.
        // (Fix originally identified in AMacro/dv-multiplayer#164.)
        if (EqualityComparer<T>.Default.Equals(id, default))
            return;

        releasedIds.Enqueue(id);
    }

    public void Reset()
    {
        currentId = default;
        releasedIds.Clear();
    }
}
