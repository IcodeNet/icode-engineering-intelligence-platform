using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace ReviewHost.Core;

/// <summary>Raised by the policy loaders for a YAML file whose anchors and aliases expand past <see cref="PolicyYamlBudget"/>.</summary>
public sealed class PolicyYamlTooComplexException : InvalidOperationException
{
    public PolicyYamlTooComplexException() : base($"Policy YAML {PolicyYamlBudget.Reason}.") { }
}

/// <summary>
/// Bounds the work a policy file can cause through YAML anchors and aliases. The deserializer does not copy an aliased node: every
/// alias points at the same object, so a few nested anchors of aliases (a "billion laughs" file) stay small in memory, but the
/// validator and the loaders walk the tree and visit that shared node once per alias. This check reads only the parser events, never
/// builds the tree, and counts the nodes of the expanded tree, aliases included, together with its depth. A file over
/// <see cref="MaxNodes"/> nodes or <see cref="MaxDepth"/> levels, or one that has an alias inside its own anchor, is too complex.
/// The check runs in time linear in the file size, whatever the aliases expand to. A file that is not well-formed YAML passes this
/// check; the deserializer reports it as it does for any run.
/// </summary>
public static class PolicyYamlBudget
{
    /// <summary>Most nodes of the expanded tree, counting every alias re-visit.</summary>
    public const int MaxNodes = 50_000;

    /// <summary>Deepest nesting of the expanded tree, aliases included.</summary>
    public const int MaxDepth = 64;

    /// <summary>The limits as a phrase for a message.</summary>
    public static string Reason => $"anchors and aliases expand to more than {MaxNodes} nodes, nest deeper than {MaxDepth} levels or refer to themselves";

    /// <summary>Returns true when the expanded tree of <paramref name="yaml"/> is over budget.</summary>
    public static bool IsTooComplex(string yaml)
    {
        try
        {
            using var reader = new StringReader(yaml);
            var parser = new Parser(reader);
            var walker = new Walker();
            while (parser.MoveNext())
                if (walker.Feed(parser.Current))
                    return true;
            return false;
        }
        catch (YamlException)
        {
            return false;
        }
    }

    /// <summary>Throws <see cref="PolicyYamlTooComplexException"/> when <paramref name="yaml"/> is over budget.</summary>
    public static void ThrowIfTooComplex(string yaml)
    {
        if (IsTooComplex(yaml))
            throw new PolicyYamlTooComplexException();
    }

    private readonly record struct Shape(long Nodes, int Height);

    private sealed class Frame
    {
        public Frame(string? anchor, long totalBefore)
        {
            Anchor = anchor;
            TotalBefore = totalBefore;
        }

        public string? Anchor { get; }
        public long TotalBefore { get; }
        public int ChildHeight { get; set; }
    }

    /// <summary>Tracks the size and height of every completed anchor, so an alias adds them without being walked.</summary>
    private sealed class Walker
    {
        private readonly Dictionary<string, Shape> _anchors = new(StringComparer.Ordinal);
        private readonly Stack<Frame> _open = new();
        private long _total;

        /// <summary>Returns true as soon as the event takes the document over budget.</summary>
        public bool Feed(ParsingEvent? parsingEvent)
        {
            switch (parsingEvent)
            {
                case DocumentStart:
                    _anchors.Clear();
                    _open.Clear();
                    _total = 0;
                    return false;
                case Scalar scalar:
                    return Leaf(scalar.Anchor);
                case AnchorAlias alias:
                    return Alias(alias.Value);
                case MappingStart mapping:
                    return Open(mapping.Anchor);
                case SequenceStart sequence:
                    return Open(sequence.Anchor);
                case MappingEnd:
                case SequenceEnd:
                    Close();
                    return false;
                default:
                    return false;
            }
        }

        private bool Leaf(AnchorName anchor)
        {
            if (++_total > MaxNodes || _open.Count + 1 > MaxDepth)
                return true;
            Complete(anchor, new Shape(1, 1));
            return false;
        }

        private bool Open(AnchorName anchor)
        {
            if (++_total > MaxNodes || _open.Count + 1 > MaxDepth)
                return true;
            _open.Push(new Frame(anchor.IsEmpty ? null : anchor.Value, _total - 1));
            return false;
        }

        private void Close()
        {
            if (!_open.TryPop(out var frame))
                return;
            Complete(frame.Anchor, new Shape(_total - frame.TotalBefore, 1 + frame.ChildHeight));
        }

        private bool Alias(AnchorName name)
        {
            if (name.IsEmpty)
                return false;
            if (!_anchors.TryGetValue(name.Value, out var shape))
            {
                // An alias to an anchor that is still open refers to itself. An unknown anchor is left to the deserializer, which reports it.
                if (_open.Any(f => string.Equals(f.Anchor, name.Value, StringComparison.Ordinal)))
                    return true;
                shape = new Shape(1, 1);
            }
            _total += shape.Nodes;
            if (_total > MaxNodes || _open.Count + shape.Height > MaxDepth)
                return true;
            Bubble(shape.Height);
            return false;
        }

        private void Complete(AnchorName anchor, Shape shape)
        {
            if (!anchor.IsEmpty)
                _anchors[anchor.Value] = shape;
            Bubble(shape.Height);
        }

        private void Complete(string? anchor, Shape shape)
        {
            if (anchor != null)
                _anchors[anchor] = shape;
            Bubble(shape.Height);
        }

        private void Bubble(int height)
        {
            if (_open.Count > 0 && height > _open.Peek().ChildHeight)
                _open.Peek().ChildHeight = height;
        }
    }
}
