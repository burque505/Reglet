using System.Diagnostics;

namespace Reglet;

// shortcut: the column widths of a table and a single paragraph are measured in one piece (about 20 ms for 4,000 rows
// on a desktop), with no pause inside; add pause points there if a browser stalls on them.
/// <summary>
/// Gives control back to the host while a long document is laid out, so a browser can draw and react between pages:
/// WebAssembly runs .NET on the page's only thread. Elsewhere a write stays synchronous, as documented.
/// </summary>
internal sealed class LayoutPause(CancellationToken cancellationToken)
{
    private static readonly TimeSpan Slice = TimeSpan.FromMilliseconds(50);

    private long _since = Stopwatch.GetTimestamp();

    /// <summary>Whether the writers pause: in the browser, or when a check turns it on.</summary>
    internal static bool Enabled => OperatingSystem.IsBrowser() || ForChecks;

    /// <summary>Turns pausing on outside the browser, for the checks.</summary>
    internal static bool ForChecks { get; set; }

    /// <summary>A pause for this write, or null where writes do not pause.</summary>
    public static LayoutPause? Create(CancellationToken cancellationToken) => Enabled ? new LayoutPause(cancellationToken) : null;

    /// <summary>Pauses when the current slice is used up.</summary>
    public ValueTask PauseIfDueAsync()
        => Stopwatch.GetElapsedTime(_since) < Slice ? ValueTask.CompletedTask : PauseAsync();

    private async ValueTask PauseAsync()
    {
        // Task.Yield can continue before the browser draws; a timer always goes through its event loop.
        await Task.Delay(1, cancellationToken).ConfigureAwait(false);
        _since = Stopwatch.GetTimestamp();
    }
}
