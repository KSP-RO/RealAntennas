using System;

namespace RealAntennas.Network
{
    // Binary min-heap on cost for Dijkstra searches.
    // There is no decrease-key: push an item again when its cost improves and skip stale entries when popped.
    internal class PathHeap<T>
    {
        internal struct Entry
        {
            public double cost;
            public T item;
        }

        private Entry[] entries = new Entry[64];

        public int Count { get; private set; }

        public void Push(T item, double cost)
        {
            if (Count == entries.Length)
                Array.Resize(ref entries, entries.Length * 2);
            int i = Count++;
            while (i > 0)
            {
                int parent = (i - 1) >> 1;
                if (entries[parent].cost <= cost) break;
                entries[i] = entries[parent];
                i = parent;
            }
            entries[i].cost = cost;
            entries[i].item = item;
        }

        public Entry Pop()
        {
            Entry top = entries[0];
            Entry last = entries[--Count];
            entries[Count] = default;
            int i = 0;
            while (true)
            {
                int child = 2 * i + 1;
                if (child >= Count) break;
                if (child + 1 < Count && entries[child + 1].cost < entries[child].cost)
                    child++;
                if (last.cost <= entries[child].cost) break;
                entries[i] = entries[child];
                i = child;
            }
            if (Count > 0)
                entries[i] = last;
            return top;
        }

        public void Clear()
        {
            Array.Clear(entries, 0, Count);
            Count = 0;
        }
    }
}
