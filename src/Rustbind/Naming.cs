namespace Rustbind;

/// <summary>
/// Converts a snake_case FFI entrypoint (e.g. <c>ratatui_barchart_set_bar_gap</c>) into
/// the PascalCase C# method name the ergonomic layer references (e.g.
/// <c>RatatuiBarChartSetBarGap</c>). Two deviations from naive segment-capitalisation,
/// BOTH now driven by the <see cref="BindConfig"/> (formerly hardcoded ratatui tables):
///   1. <c>CompoundWords</c> — single snake segments that are actually compound words and
///      must keep internal capitals (barchart → BarChart, linegauge → LineGauge).
///   2. <c>NameAliases</c> — whole-entrypoint renames where the C# surface uses a shorter
///      alias than the FFI symbol (ratatui_ratatuilogo_* → RatatuiLogo*).
/// Deterministic and total; identical input yields identical output. A crate with no
/// casing quirks supplies empty lists and gets naive PascalCasing.
/// </summary>
internal sealed class Naming
{
    private readonly IReadOnlyDictionary<string, string> _compoundWords;
    private readonly IReadOnlyDictionary<string, string> _nameAliases;

    internal Naming(BindConfig cfg)
    {
        _compoundWords = cfg.CompoundWords.ToDictionary(c => c.From, c => c.To);
        _nameAliases = cfg.NameAliases.ToDictionary(a => a.Entrypoint, a => a.Method);
    }

    internal string MethodName(string entrypoint)
    {
        if (_nameAliases.TryGetValue(entrypoint, out var alias))
            return alias;

        var sb = new System.Text.StringBuilder(entrypoint.Length);
        foreach (var seg in entrypoint.Split('_', StringSplitOptions.RemoveEmptyEntries))
            sb.Append(_compoundWords.TryGetValue(seg, out var compound) ? compound : Capitalize(seg));
        return sb.ToString();
    }

    private static string Capitalize(string seg) =>
        seg.Length == 0 ? seg : char.ToUpperInvariant(seg[0]) + seg[1..];
}
