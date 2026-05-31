using Tomatonl;

namespace Rustbind;

/// <summary>
/// ABI-preserving ergonomic-marshalling overrides, loaded from the per-binding
/// overrides TOML file referenced by <see cref="BindConfig.OverridesPath"/>. This is
/// the lifted, externalised form of the origin pipeline's hardcoded
/// <c>Overrides.Table</c>.
///
/// Each entry maps a manifest function + zero-based parameter index to the exact C#
/// type the consumer's hand-written ergonomic layer passes. EVERY form here is
/// pointer-width-equivalent to the default <c>IntPtr</c> (string == char*, T[] == T*,
/// out X == X*) — the overrides never change the machine signature, only the
/// marshalling sugar, so the generated interop compiles against the ergonomic layer
/// unchanged. Genuine ABI drift (wrong arity/width) is NOT overridable; the manifest
/// wins and the parity report flags it.
///
/// TOML shape (one table per function):
/// <code>
/// [[override]]
/// function = "ratatui_paragraph_new"
/// params = [ { index = 0, type = "string" } ]
///
/// [[override]]
/// function = "ratatui_terminal_size"
/// params = [ { index = 0, type = "out ushort" }, { index = 1, type = "out ushort" } ]
/// </code>
///
/// Empty / absent file ⇒ no overrides — the correct state for a fresh crate.
/// </summary>
[TomlObject]
public sealed partial class OverridesFile
{
    public List<OverrideEntry> Override { get; set; } = [];

    /// <summary>
    /// Flatten the TOML array-of-tables into the lookup the emitter wants:
    /// function name → (param index → C# type). Built once at load.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<int, string>> ToTable()
    {
        var table = new Dictionary<string, IReadOnlyDictionary<int, string>>();
        foreach (var e in Override)
        {
            var byIndex = new Dictionary<int, string>();
            foreach (var p in e.Params)
                byIndex[p.Index] = p.Type;
            table[e.Function] = byIndex;
        }
        return table;
    }

    /// <summary>Load + flatten from a TOML file, or the empty table if path is null/missing.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyDictionary<int, string>> Load(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return new Dictionary<string, IReadOnlyDictionary<int, string>>();
        var utf8 = File.ReadAllBytes(path);
        var doc = TomlSerializer.Deserialize<OverridesFile>(utf8);
        return doc.ToTable();
    }
}

[TomlObject]
public sealed partial class OverrideEntry
{
    public string Function { get; set; } = "";
    public List<OverrideParam> Params { get; set; } = [];
}

[TomlObject]
public sealed partial class OverrideParam
{
    public int Index { get; set; }
    public string Type { get; set; } = "";
}
