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
/// Finds every mapping pair whose key, as YAML reads it, is the text <c>uses</c>, at any depth. The key is read after YAML has resolved it,
/// so a tag on the key (<c>!!str uses:</c>), escapes in a double-quoted key (<c>"u\x73es":</c>), an explicit key (<c>? uses</c>) and an alias
/// as the key (<c>*k :</c>) are all found. It works on the parser's events rather than on the node tree, because the events keep the line of
/// each alias where it is written, and the node tree gives an aliased node the line of its anchor. A value is readable only when it is a plain
/// or quoted scalar on the key's line and holds reference characters only; a block scalar, a value on a later line, an alias, a map or a list,
/// and any other text are unreadable. An alias whose anchor holds a <c>uses</c> key (a whole step reused with <c>*step</c> or <c>&lt;&lt;: *step</c>)
/// is unreadable at the alias's line too, so a reference cannot be brought into an added line from an unchanged one.
/// </summary>
internal static class WorkflowUsesReader
{
    /// <summary>A <c>uses</c> pair: the line of its key, the line where its value starts, and what the value holds.</summary>
    internal readonly record struct UsesPair(int KeyLine, int ValueLine, ActionPinningSkill.UsesValue Uses);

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

    /// <summary>What a scalar value holds: a reference when it is a plain or quoted scalar on the key's line of reference characters only.</summary>
    private static ActionPinningSkill.UsesValue Classify(Scalar scalar, int keyLine)
    {
        var value = TextNormaliser.StripInvisibleCharacters(scalar.Value);
        var inline = scalar.Style is ScalarStyle.Plain or ScalarStyle.SingleQuoted or ScalarStyle.DoubleQuoted;
        return inline && LineOf(scalar) == keyLine && Reference.IsMatch(value)
            ? new ActionPinningSkill.UsesValue(ActionPinningSkill.UsesKind.Readable, value)
            : Unreadable;
    }

    private static int LineOf(ParsingEvent e) => (int)e.Start.Line;

    private static bool IsUses(string? key) => key != null && TextNormaliser.StripInvisibleCharacters(key) == "uses";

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

    /// <summary>An anchored node: its text when it is a scalar, and whether it holds a <c>uses</c> key.</summary>
    private readonly record struct Anchored(string? Text, bool HoldsUses);

    private sealed class Frame(bool isMapping, string? anchor)
    {
        public bool IsMapping { get; } = isMapping;
        public string? Anchor { get; } = anchor;
        public bool ExpectKey { get; set; } = true;
        public string? PendingKey { get; set; }
        public int KeyLine { get; set; }
        public bool HoldsUses { get; set; }
    }

    private sealed class Walker
    {
        private readonly Stack<Frame> _frames = new();
        private readonly Dictionary<string, Anchored> _anchors = new(StringComparer.Ordinal);

        public List<UsesPair> Pairs { get; } = [];

        public void Feed(ParsingEvent e)
        {
            switch (e)
            {
                case Scalar scalar:
                    OnScalar(scalar);
                    break;
                case AnchorAlias alias:
                    OnAlias(alias);
                    break;
                case MappingStart or SequenceStart:
                    OnCollectionStart((NodeEvent)e);
                    break;
                case MappingEnd or SequenceEnd:
                    OnCollectionEnd();
                    break;
            }
        }

        // Moves the parent mapping on from key to value or back, and says which the new node is.
        private Role Place()
        {
            if (!_frames.TryPeek(out var parent) || !parent.IsMapping)
                return Role.Other;
            if (parent.ExpectKey)
            {
                parent.ExpectKey = false;
                return Role.Key;
            }
            parent.ExpectKey = true;
            var role = IsUses(parent.PendingKey) ? Role.UsesValue : Role.Other;
            parent.PendingKey = null;
            return role;
        }

        private void SetKey(string? key, ParsingEvent e)
        {
            var parent = _frames.Peek();
            parent.PendingKey = key;
            parent.KeyLine = LineOf(e);
        }

        private void AddPair(ParsingEvent value, ActionPinningSkill.UsesValue uses)
        {
            var parent = _frames.Peek();
            parent.HoldsUses = true;
            Pairs.Add(new UsesPair(parent.KeyLine, LineOf(value), uses));
        }

        private void OnScalar(Scalar scalar)
        {
            if (!scalar.Anchor.IsEmpty)
                _anchors[scalar.Anchor.Value] = new Anchored(scalar.Value, false);
            switch (Place())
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
            switch (Place())
            {
                case Role.Key:
                    SetKey(anchored.Text, alias);
                    break;
                case Role.UsesValue:
                    AddPair(alias, Unreadable);
                    break;
                default:
                    if (found && anchored.HoldsUses && _frames.Count > 0)
                        AddReusedUses(alias);
                    break;
            }
        }

        // An alias of a node that holds a `uses` key brings that reference here, where the check cannot see it, so it is unreadable at this line.
        private void AddReusedUses(AnchorAlias alias)
        {
            var parent = _frames.Peek();
            parent.HoldsUses = true;
            Pairs.Add(new UsesPair(LineOf(alias), LineOf(alias), Unreadable));
        }

        private void OnCollectionStart(NodeEvent e)
        {
            switch (Place())
            {
                case Role.Key:
                    SetKey(null, e);
                    break;
                case Role.UsesValue:
                    AddPair(e, Unreadable);
                    break;
            }
            _frames.Push(new Frame(e is MappingStart, e.Anchor.IsEmpty ? null : e.Anchor.Value));
        }

        private void OnCollectionEnd()
        {
            if (!_frames.TryPop(out var frame))
                return;
            if (frame.Anchor != null)
                _anchors[frame.Anchor] = new Anchored(null, frame.HoldsUses);
            if (frame.HoldsUses && _frames.TryPeek(out var parent))
                parent.HoldsUses = true;
        }
    }
}
