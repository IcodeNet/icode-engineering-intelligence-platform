namespace ReviewHost.Core;

public static partial class CodeownersOwnership
{
    /// <summary>
    /// The owners of the files of a change, or no owner at all when a changed name does not show its real folders with certainty. That is so for a name that
    /// is not valid UTF-8 (<see cref="GitQuotedPath.IsLossy"/>), and for any name with a backslash: git allows <c>\</c> in a file name, so <c>x\docs\y</c> is one
    /// file in the root and not the file <c>y</c> in a folder <c>docs</c>, but <see cref="OwnersOf"/> reads a backslash as a folder separator. Either reading could
    /// grant the wrong owner, and this is a permission, so it fails closed.
    /// </summary>
    public static CodeownersOwners OwnersOfChange(string? text, IReadOnlyList<string> changedFiles) =>
        changedFiles.Any(f => f.Contains('\\') || GitQuotedPath.IsLossy(f))
            ? CodeownersOwners.None
            : OwnersOf(text, changedFiles);
}
