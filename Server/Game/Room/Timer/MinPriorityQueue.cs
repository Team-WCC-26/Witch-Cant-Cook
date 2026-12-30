#if !NET6_0_OR_GREATER

namespace Server;

// netstandard2.1 대상에서 PriorityQueue<TElement, TPriority>를 대체하는 최소 힙 구현
internal sealed class MinPriorityQueue<TElement, TPriority>
    where TPriority : IComparable<TPriority>
{
    private readonly List<(TElement Element, TPriority Priority)> _nodes = new();

    public int Count => _nodes.Count;

    public void Enqueue(TElement element, TPriority priority)
    {
        _nodes.Add((element, priority));
        SiftUp(_nodes.Count - 1);
    }

    public bool TryPeek(out TElement element, out TPriority priority)
    {
        if (_nodes.Count == 0)
        {
            element = default!;
            priority = default!;
            return false;
        }

        var root = _nodes[0];
        element = root.Element;
        priority = root.Priority;

        return true;
    }

    public TElement Dequeue()
    {
        if (_nodes.Count == 0)
        {
            throw new InvalidOperationException("우선순위 큐가 비어 있습니다.");
        }

        TElement root = _nodes[0].Element;
        int lastIndex = _nodes.Count - 1;

        if (lastIndex == 0)
        {
            _nodes.RemoveAt(0);
            return root;
        }

        _nodes[0] = _nodes[lastIndex];
        _nodes.RemoveAt(lastIndex);
        SiftDown(0);

        return root;
    }

    public void Clear()
    {
        _nodes.Clear();
    }

    private void SiftUp(int index)
    {
        while (index > 0)
        {
            int parent = (index - 1) >> 1;

            if (_nodes[index].Priority.CompareTo(_nodes[parent].Priority) >= 0) break;

            (_nodes[index], _nodes[parent]) = (_nodes[parent], _nodes[index]);
            index = parent;
        }
    }

    private void SiftDown(int index)
    {
        int count = _nodes.Count;

        while (true)
        {
            int left = (index << 1) + 1;

            if (left >= count) break;

            int smallest = left;
            int right = left + 1;

            if (right < count && _nodes[right].Priority.CompareTo(_nodes[left].Priority) < 0)
            {
                smallest = right;
            }

            if (_nodes[index].Priority.CompareTo(_nodes[smallest].Priority) <= 0) break;

            (_nodes[index], _nodes[smallest]) = (_nodes[smallest], _nodes[index]);
            index = smallest;
        }
    }
}

#endif
