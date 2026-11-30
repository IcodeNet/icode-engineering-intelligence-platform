namespace ReviewHost.Contracts;

/// <summary>
/// Finding severity; ordered for threshold comparison (Info &lt; Minor &lt; Major &lt; Blocker).
/// </summary>
public enum Severity
{
    Info = 0,
    Minor = 1,
    Major = 2,
    Blocker = 3
}
