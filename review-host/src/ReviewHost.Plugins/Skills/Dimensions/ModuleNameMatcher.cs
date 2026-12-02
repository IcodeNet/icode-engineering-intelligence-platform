namespace ReviewHost.Skills.Dimensions;

/// <summary>
/// Finds out in one pass over a text whether any of many names occurs in it (Aho-Corasick automaton, case-insensitive).
/// The cost of a lookup is the length of the text, however many names there are, where an alternation regex of every name
/// costs the text length times the number of names in the worst case.
/// </summary>
internal sealed class ModuleNameMatcher
{
    private readonly List<Dictionary<char, int>> _next = new() { new Dictionary<char, int>() };
    private readonly List<int> _fail = new() { 0 };
    private readonly List<bool> _terminal = new() { false };

    public ModuleNameMatcher(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            if (string.IsNullOrEmpty(name))
                continue;
            var state = 0;
            foreach (var raw in name)
            {
                var c = char.ToLowerInvariant(raw);
                if (!_next[state].TryGetValue(c, out var child))
                {
                    child = _next.Count;
                    _next.Add(new Dictionary<char, int>());
                    _fail.Add(0);
                    _terminal.Add(false);
                    _next[state][c] = child;
                }
                state = child;
            }
            _terminal[state] = true;
        }

        // Failure links, breadth first. A state is terminal when a name ends there or at a state its failure chain reaches.
        var queue = new Queue<int>();
        foreach (var child in _next[0].Values)
            queue.Enqueue(child);
        while (queue.Count > 0)
        {
            var state = queue.Dequeue();
            foreach (var (c, child) in _next[state])
            {
                var fallback = _fail[state];
                while (fallback != 0 && !_next[fallback].ContainsKey(c))
                    fallback = _fail[fallback];
                _fail[child] = _next[fallback].TryGetValue(c, out var target) ? target : 0;
                if (_terminal[_fail[child]])
                    _terminal[child] = true;
                queue.Enqueue(child);
            }
        }
    }

    /// <summary>True when any name occurs in <paramref name="text"/>, ignoring case.</summary>
    public bool ContainsAny(ReadOnlySpan<char> text)
    {
        var state = 0;
        foreach (var raw in text)
        {
            var c = char.ToLowerInvariant(raw);
            while (state != 0 && !_next[state].ContainsKey(c))
                state = _fail[state];
            if (_next[state].TryGetValue(c, out var target))
                state = target;
            if (_terminal[state])
                return true;
        }
        return false;
    }
}
