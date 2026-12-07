namespace Reglet;

/// <summary>
/// reports unsupported features according to <see cref="UnsupportedContentBehavior"/>:
/// either collected as a warning or raised as an error. Silent data loss is
/// thereby excluded.
/// </summary>
internal sealed class UnsupportedFeatureHandler
{
    private readonly List<WriteWarning> _warnings;

    public UnsupportedFeatureHandler(UnsupportedContentBehavior behavior, List<WriteWarning> warnings)
    {
        ArgumentNullException.ThrowIfNull(warnings);
        Behavior = behavior;
        _warnings = warnings;
    }

    public UnsupportedContentBehavior Behavior { get; }

    public void Report(string message)
    {
        if (Behavior == UnsupportedContentBehavior.Fail)
        {
            throw new UnsupportedFeatureException(message);
        }

        _warnings.Add(new WriteWarning(message));
    }

    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);

    /// <summary>A handler that reports as this one would, into its own list; <see cref="Adopt"/> takes its reports over.</summary>
    public UnsupportedFeatureHandler Fork()
    {
        var fork = new UnsupportedFeatureHandler(Behavior, []);
        fork._reported.UnionWith(_reported);
        return fork;
    }

    /// <summary>Takes over the reports of a <see cref="Fork"/>, as if they had been made here.</summary>
    public void Adopt(UnsupportedFeatureHandler fork)
    {
        _warnings.AddRange(fork._warnings);
        _reported.UnionWith(fork._reported);
    }

    /// <summary>Reports a message once, however often the writer meets the same thing (one per run, cell, …).</summary>
    public void ReportOnce(string message)
    {
        if (_reported.Add(message))
        {
            Report(message);
        }
    }
}
