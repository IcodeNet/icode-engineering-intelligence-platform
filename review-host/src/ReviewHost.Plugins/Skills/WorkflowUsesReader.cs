// Reads every `uses` key of a workflow or composite action file from the YAML parser's events, so the key is found however it is written.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using ReviewHost.Core;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace ReviewHost.Skills;

/// <summary>
/// Finds every mapping pair whose key, as YAML reads it, is the text <c>uses</c>, where GitHub reads it as a reference: directly in a job
/// (<c>jobs.&lt;id&gt;.uses</c>, a reusable workflow call), in a step of a job (<c>jobs.&lt;id&gt;.steps[*].uses</c>) and in a step of a
/// composite action (<c>runs.steps[*].uses</c>). A <c>uses</c> key anywhere else, such as an <c>env:</c> variable or a <c>with:</c> input
/// named <c>uses</c>, is not a reference and is left out. The key is read after YAML has resolved it,
/// so a tag on the key (<c>!!str uses:</c>), escapes in a double-quoted key (<c>"u\x73es":</c>), an explicit key (<c>? uses</c>) and an alias
/// as the key (<c>*k :</c>) are all found. It works on the parser's events rather than on the node tree, because the events keep the line of
/// each alias where it is written, and the node tree gives an aliased node the line of its anchor. A value is readable only when it is a plain
/// or quoted scalar that starts and ends on the key's line and holds reference characters only; a block scalar, a value on a later line, a
/// quoted value that runs on to another line, an alias, a map or a list, and any other text are unreadable. An alias whose anchor holds a
/// <c>uses</c> key (a whole step reused with <c>*step</c> or <c>&lt;&lt;: *step</c>) is unreadable at the alias's line too, when the alias
/// sits where its content could be a job or a step, so a reference cannot be brought into an added line from an unchanged one.
/// </summary>
internal static class WorkflowUsesReader
{
    /// <summary>
    /// A <c>uses</c> pair: the first and last lines of its key, the first and last lines of its value, and what the value holds. The check
    /// looks at a pair when any added line falls in either span, so a change to the second line of a multi-line value is not missed.
    /// </summary>
    internal readonly record struct UsesPair(int KeyLine, int KeyEndLine, int ValueLine, int ValueEndLine, ActionPinningSkill.UsesValue Uses)
    {
        /// <summary>True when <paramref name="line"/> is in the key's lines or the value's lines.</summary>
        public bool Covers(int line) => (line >= KeyLine && line <= KeyEndLine) || (line >= ValueLine && line <= ValueEndLine);
    }

    private static readonly Regex Reference = new(@"^[A-Za-z0-9_.\-/@:+]{1,200}$", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private static readonly ActionPinningSkill.UsesValue Unreadable = new(ActionPinningSkill.UsesKind.Unreadable, "");

    /// <summary>
    /// The <c>uses</c> pairs of <paramref name="yaml"/>, in file order, or null when the text is not well-formed YAML or its anchors and aliases
    /// are over <see cref="PolicyYamlBudget"/>; the caller then reads the lines as text.
    /// </summary>
    internal static List<UsesPair>? Read(string yaml)
    {
        try
        {
            if (PolicyYamlBudget.IsTooComplex(yaml))
                return null;
            var walker = new Walker();
            using var reader = new StringReader(yaml);
            var parser = new Parser(reader);
            while (parser.MoveNext())
                walker.Feed(parser.Current!);
            return walker.Pairs;
        }
        catch (Exception ex) when (ex is YamlException or RegexMatchTimeoutException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// What a scalar value holds: a reference when it is a plain or quoted scalar that starts and ends on the key's line and holds reference
    /// characters only. A double-quoted value can run on to the next line (an escaped line break joins the two lines), so a value that ends
    /// on a later line is unreadable, even when the joined text looks like a reference.
    /// </summary>
    private static ActionPinningSkill.UsesValue Classify(Scalar scalar, int keyLine)
    {
        var value = TextNormaliser.StripInvisibleCharacters(scalar.Value);
        var inline = scalar.Style is ScalarStyle.Plain or ScalarStyle.SingleQuoted or ScalarStyle.DoubleQuoted;
        return inline && LineOf(scalar) == keyLine && EndLineOf(scalar) == keyLine && Reference.IsMatch(value)
            ? new ActionPinningSkill.UsesValue(ActionPinningSkill.UsesKind.Readable, value)
            : Unreadable;
    }

    private static int LineOf(ParsingEvent e) => (int)e.Start.Line;

    // The last line an event's text is on. The parser ends a block scalar at the start (column 1) of the line after its last line, so that
    // line is not counted.
    private static int EndLineOf(ParsingEvent e) =>
        e.End.Column <= 1 && e.End.Line > e.Start.Line ? (int)e.End.Line - 1 : (int)e.End.Line;

    private static bool IsKey(string? key, string name) => key != null && TextNormaliser.StripInvisibleCharacters(key) == name;

    private static bool IsUses(string? key) => IsKey(key, "uses");

    /// <summary>Where a node sits in its parent.</summary>
    private enum Role
    {
        /// <summary>A list item, the value of a key other than <c>uses</c>, or the document's root.</summary>
        Other,
        /// <summary>The key of a mapping pair.</summary>
        Key,
        /// <summary>The value of a <c>uses</c> key.</summary>
        UsesValue,
    }

    /// <summary>Where a collection sits in a workflow or composite action file, as far as <c>uses</c> references go.</summary>
    private enum Place
    {
        /// <summary>Anywhere a <c>uses</c> key is not a reference, such as <c>env:</c> or <c>with:</c>.</summary>
        Other,
        /// <summary>The map at the root of a document.</summary>
        Root,
        /// <summary>The map under the root's <c>jobs</c> key.</summary>
        Jobs,
        /// <summary>A job: a map under <c>jobs</c>. Its <c>uses</c> key calls a reusable workflow.</summary>
        Job,
        /// <summary>The map under the root's <c>runs</c> key (a composite action).</summary>
        Runs,
        /// <summary>The list under a job's or <c>runs</c>'s <c>steps</c> key.</summary>
        Steps,
        /// <summary>A step: a map in a <c>steps</c> list. Its <c>uses</c> key names an action.</summary>
        Step,
        /// <summary>A list of maps merged into a job (<c>&lt;&lt;: [*a, *b]</c>).</summary>
        JobMergeList,
        /// <summary>A list of maps merged into a step.</summary>
        StepMergeList,
    }

    /// <summary>
    /// Where a collection under <paramref name="parent"/> (null at the root) sits, given the key it is the value of (null for a list item).
    /// A merge key (<c>&lt;&lt;</c>) in a job or a step brings its keys into that job or step, so its map counts as the job or step.
    /// </summary>
    private static Place ChildPlace(Frame? parent, string? key, bool isMapping)
    {
        if (parent == null)
            return isMapping ? Place.Root : Place.Other;
        return (parent.Place, isMapping) switch
        {
            (Place.Root, true) when IsKey(key, "jobs") => Place.Jobs,
            (Place.Root, true) when IsKey(key, "runs") => Place.Runs,
            (Place.Jobs, true) => Place.Job,
            (Place.Job or Place.Runs, false) when IsKey(key, "steps") => Place.Steps,
            (Place.Steps, true) => Place.Step,
            (Place.Job, true) when IsKey(key, "<<") => Place.Job,
            (Place.Step, true) when IsKey(key, "<<") => Place.Step,
            (Place.Job, false) when IsKey(key, "<<") => Place.JobMergeList,
            (Place.Step, false) when IsKey(key, "<<") => Place.StepMergeList,
            (Place.JobMergeList, true) => Place.Job,
            (Place.StepMergeList, true) => Place.Step,
            _ => Place.Other,
        };
    }

    /// <summary>An anchored node: its text when it is a scalar, and whether it holds a <c>uses</c> key.</summary>
    private readonly record struct Anchored(string? Text, bool HoldsUses);

    private sealed class Frame(bool isMapping, bool isFlow, string? anchor, Place place, int pairIndex)
    {
        public bool IsMapping { get; } = isMapping;
        public bool IsFlow { get; } = isFlow;
        public string? Anchor { get; } = anchor;
        public Place Place { get; } = place;
        /// <summary>The index in <see cref="Walker.Pairs"/> of the pair whose value is this collection, or -1.</summary>
        public int PairIndex { get; } = pairIndex;
        public bool ExpectKey { get; set; } = true;
        public string? PendingKey { get; set; }
        public int KeyLine { get; set; }
        public int KeyEndLine { get; set; }
        public bool HoldsUses { get; set; }
        /// <summary>True when a <c>uses</c> key in this map is a reference (the map is a job or a step).</summary>
        public bool UsesIsReference => Place is Place.Job or Place.Step;
    }

    private sealed class Walker
    {
        private readonly Stack<Frame> _frames = new();
        private readonly Dictionary<string, Anchored> _anchors = new(StringComparer.Ordinal);

        // The last line of the last scalar, alias or flow collection read, which is where a block collection's text ends.
        private int _lastLine;

        public List<UsesPair> Pairs { get; } = [];

        public void Feed(ParsingEvent e)
        {
            switch (e)
            {
                case Scalar scalar:
                    OnScalar(scalar);
                    _lastLine = EndLineOf(scalar);
                    break;
                case AnchorAlias alias:
                    OnAlias(alias);
                    _lastLine = EndLineOf(alias);
                    break;
                case MappingStart or SequenceStart:
                    OnCollectionStart((NodeEvent)e);
                    break;
                case MappingEnd or SequenceEnd:
                    OnCollectionEnd(e);
                    break;
            }
        }

        // Moves the parent mapping on from key to value or back, says which the new node is, and gives the key a value belongs to.
        private Role PlaceNode(out string? key)
        {
            key = null;
            if (!_frames.TryPeek(out var parent) || !parent.IsMapping)
                return Role.Other;
            if (parent.ExpectKey)
            {
                parent.ExpectKey = false;
                return Role.Key;
            }
            parent.ExpectKey = true;
            key = parent.PendingKey;
            parent.PendingKey = null;
            return IsUses(key) && parent.UsesIsReference ? Role.UsesValue : Role.Other;
        }

        private void SetKey(string? key, ParsingEvent e)
        {
            var parent = _frames.Peek();
            parent.PendingKey = key;
            parent.KeyLine = LineOf(e);
            parent.KeyEndLine = EndLineOf(e);
            // Any `uses` key, a reference or not, marks the map: an alias can bring this map into a step, where the key is a reference.
            if (IsUses(key))
                parent.HoldsUses = true;
        }

        private int AddPair(ParsingEvent value, ActionPinningSkill.UsesValue uses)
        {
            var parent = _frames.Peek();
            parent.HoldsUses = true;
            Pairs.Add(new UsesPair(parent.KeyLine, parent.KeyEndLine, LineOf(value), EndLineOf(value), uses));
            return Pairs.Count - 1;
        }

        private void OnScalar(Scalar scalar)
        {
            if (!scalar.Anchor.IsEmpty)
                _anchors[scalar.Anchor.Value] = new Anchored(scalar.Value, false);
            switch (PlaceNode(out _))
            {
                case Role.Key:
                    SetKey(scalar.Value, scalar);
                    break;
                case Role.UsesValue:
                    AddPair(scalar, Classify(scalar, _frames.Peek().KeyLine));
                    break;
            }
        }

        private void OnAlias(AnchorAlias alias)
        {
            var found = _anchors.TryGetValue(alias.Value.Value, out var anchored);
            var parent = _frames.Count > 0 ? _frames.Peek() : null;
            switch (PlaceNode(out var key))
            {
                case Role.Key:
                    SetKey(anchored.Text, alias);
                    break;
                case Role.UsesValue:
                    AddPair(alias, Unreadable);
                    break;
                default:
                    if (!found || !anchored.HoldsUses || parent == null)
                        break;
                    // Mark the parent even where no step can go, so that a wrapper anchor built from this alias
                    // (for example `l: &l [*s]` under strategy.matrix) is still known to hold a `uses` key when it is
                    // aliased into `steps` later. The mark passes up the same way it does in OnCollectionEnd.
                    parent.HoldsUses = true;
                    if (CouldHoldReferences(parent, key))
                        AddReusedUses(alias);
                    break;
            }
        }

        // True when a map or list put here would be, or would hold, a job or a step.
        private static bool CouldHoldReferences(Frame parent, string? key) =>
            ChildPlace(parent, key, isMapping: true) != Place.Other || ChildPlace(parent, key, isMapping: false) != Place.Other;

        // An alias of a node that holds a `uses` key brings that reference here, where the check cannot see it, so it is unreadable at this line.
        private void AddReusedUses(AnchorAlias alias)
        {
            var parent = _frames.Peek();
            parent.HoldsUses = true;
            var line = LineOf(alias);
            Pairs.Add(new UsesPair(line, line, line, EndLineOf(alias), Unreadable));
        }

        private void OnCollectionStart(NodeEvent e)
        {
            var parent = _frames.Count > 0 ? _frames.Peek() : null;
            var pairIndex = -1;
            var role = PlaceNode(out var key);
            switch (role)
            {
                case Role.Key:
                    SetKey(null, e);
                    break;
                case Role.UsesValue:
                    pairIndex = AddPair(e, Unreadable);
                    break;
            }
            var isMapping = e is MappingStart;
            var isFlow = e is MappingStart { Style: MappingStyle.Flow } or SequenceStart { Style: SequenceStyle.Flow };
            // A map or list used as a key is never a job or a step.
            var place = role == Role.Key ? Place.Other : ChildPlace(parent, key, isMapping);
            _frames.Push(new Frame(isMapping, isFlow, e.Anchor.IsEmpty ? null : e.Anchor.Value, place, pairIndex));
        }

        private void OnCollectionEnd(ParsingEvent e)
        {
            if (!_frames.TryPop(out var frame))
                return;
            // A flow collection ends at its closing bracket; a block one ends with the last text in it.
            if (frame.IsFlow)
                _lastLine = EndLineOf(e);
            if (frame.PairIndex >= 0)
                Pairs[frame.PairIndex] = Pairs[frame.PairIndex] with { ValueEndLine = Math.Max(Pairs[frame.PairIndex].ValueLine, _lastLine) };
            if (frame.Anchor != null)
                _anchors[frame.Anchor] = new Anchored(null, frame.HoldsUses);
            if (frame.HoldsUses && _frames.TryPeek(out var parent))
                parent.HoldsUses = true;
        }
    }
}
