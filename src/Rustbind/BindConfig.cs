using Tomatonl;

namespace Rustbind;

/// <summary>
/// The entire crate-coupling of the C# emitter, lifted out of the (formerly
/// ratatui-specific) <c>Emitter.cs</c> into one TOML-bound record. Everything the
/// generator needs to target a *specific* consumer crate lives here; the emit
/// engine (<see cref="Emitter"/>, <see cref="TypeMap"/>, <see cref="Naming"/>,
/// <see cref="Parity"/>) stays 100% generic.
///
/// Loaded from a <c>bindconfig.toml</c> via Tomatonl (the org's AOT TOML lib) with
/// <c>rustbind gen-cs --config &lt;path&gt;</c>. The schema mirrors the README's
/// "BindConfig surface" table exactly — these were the 13 hardcoded ratatui
/// strings in the origin emitter:
///
/// <code>
/// namespace        → was "Ratatui.Interop"   (output ns of Native.cs)
/// libName          → was "ratatui_ffi"       (DllImport LibraryName)
/// ffiDirEnvVar     → was "RATATUI_FFI_DIR"    (runtime lib-dir override)
/// ffiPathEnvVar    → was "RATATUI_FFI_PATH"   (runtime lib-path override)
/// versionProbeFn   → was "RatatuiFfiVersion"  (load-time version self-check; optional)
/// nativeSearchSubdir → was native/ratatui_ffi (dev-build search path segment)
/// overrides        → was Overrides.Table      (ABI-preserving ergonomic marshal sugar)
/// </code>
///
/// Paths inside the config (<see cref="ManifestPath"/>, <see cref="OutPath"/>,
/// <see cref="SrcDir"/>, <see cref="OverridesPath"/>) are resolved RELATIVE TO THE
/// CONFIG FILE'S DIRECTORY, so a config can live beside the consumer repo and use
/// repo-relative paths regardless of the generator's cwd.
/// </summary>
[TomlObject]
public sealed partial class BindConfig
{
    // ── identity of the emitted interop layer ──────────────────────────────

    /// <summary>Output namespace of the generated Native.cs (was "Ratatui.Interop").</summary>
    public string Namespace { get; set; } = "";

    /// <summary>The <c>DllImport(LibraryName)</c> — the native lib base name (was "ratatui_ffi").</summary>
    public string LibName { get; set; } = "";

    /// <summary>
    /// Banner comment emitted as the first line of Native.cs. A template with two
    /// placeholders: <c>{ffi}</c> (the ffi crate version) and <c>{upstream}</c> (the
    /// space-joined <c>&lt;dep&gt;=&lt;ver&gt;</c> pins from the manifest, e.g. "ratatui=0.30").
    /// The origin pipeline's exact banner is reproduced via the ratatui config — this
    /// is what keeps a regenerated Native.cs byte-identical to a committed one. When
    /// empty a neutral default banner is used.
    /// </summary>
    public string Banner { get; set; } = "";

    // ── runtime library resolution knobs ───────────────────────────────────

    /// <summary>Env var overriding the directory the lib is loaded from (was "RATATUI_FFI_DIR").</summary>
    public string FfiDirEnvVar { get; set; } = "";

    /// <summary>Env var overriding the exact lib file path (was "RATATUI_FFI_PATH").</summary>
    public string FfiPathEnvVar { get; set; } = "";

    /// <summary>
    /// Optional load-time version self-check entrypoint (was "RatatuiFfiVersion", an
    /// FFI fn with signature <c>(out uint maj, out uint min, out uint pat) -&gt; bool</c>).
    /// When non-empty the resolver calls it once on first load and throws if it fails.
    /// Leave empty for crates with no such probe — the resolver then skips the check.
    /// </summary>
    public string VersionProbeFn { get; set; } = "";

    /// <summary>
    /// Dev-build search-path segment under which the native lib's <c>target/{debug,release}</c>
    /// dirs live, relative to the running assembly walking up 3..6 levels (was
    /// "native/ratatui_ffi"). The resolver appends <c>/target/debug</c> and <c>/target/release</c>.
    /// </summary>
    public string NativeSearchSubdir { get; set; } = "";

    // ── pipeline I/O paths (relative to this config file's directory) ───────

    /// <summary>Path to the input bindings.json (the typed IR from manifest-gen).</summary>
    public string ManifestPath { get; set; } = "";

    /// <summary>Path to write the generated Native.cs.</summary>
    public string OutPath { get; set; } = "";

    /// <summary>
    /// Consumer's ergonomic-layer source root, walked for the residue report
    /// (FFI fns with no hand-authored wrapper). Optional — empty disables residue.
    /// </summary>
    public string SrcDir { get; set; } = "";

    /// <summary>
    /// Path to the per-binding ergonomic-overrides file (the lifted
    /// <c>Overrides.Table</c>: ABI-preserving string/array/out marshal sugar). Optional —
    /// empty means no overrides (the correct state for a fresh crate). Format documented
    /// on <see cref="OverrideEntries"/>.
    /// </summary>
    public string OverridesPath { get; set; } = "";

    /// <summary>
    /// Stage 2 output: path to write the generated ergonomic-wrapper file (one C# file of
    /// <c>partial sealed class</c> widget extensions). Optional — empty disables wrapper
    /// generation (Stage 1 interop only). When set, the residue report is automatically
    /// triaged into wrapped-now / deliberately-raw / still-unwrapped.
    /// </summary>
    public string WrappersOutPath { get; set; } = "";

    // ── naming deviations (consumer-specific casing lexicon) ────────────────

    /// <summary>
    /// Compound-word lexicon: single snake_case segments that carry an internal capital
    /// in the C# surface (was hardcoded: barchart→BarChart, linegauge→LineGauge). Each
    /// entry is <c>{ from = "barchart", to = "BarChart" }</c>. Empty for crates whose
    /// naive segment-capitalisation already matches the ergonomic layer.
    /// </summary>
    public List<CompoundWord> CompoundWords { get; set; } = [];

    /// <summary>
    /// Whole-entrypoint method-name aliases: the ergonomic layer calls some FFI symbols
    /// by a shorter C# name than naive PascalCasing yields (was the ratatuilogo collapse).
    /// Each entry is <c>{ entrypoint = "ratatui_…", method = "RatatuiLogo…" }</c>.
    /// </summary>
    public List<NameAlias> NameAliases { get; set; } = [];

    /// <summary>
    /// Member-name compound lexicon for enum/bitflag variants and value-struct fields
    /// (was hardcoded: RAPIDBLINK→RapidBlink, xy→XY, utf8→Utf8). Same shape as
    /// <see cref="CompoundWords"/> but applied at the member-identifier layer.
    /// </summary>
    public List<CompoundWord> CompoundMembers { get; set; } = [];
}

/// <summary>One snake/compound segment → its forced C# spelling.</summary>
[TomlObject]
public sealed partial class CompoundWord
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
}

/// <summary>One whole-entrypoint FFI symbol → its C# method alias.</summary>
[TomlObject]
public sealed partial class NameAlias
{
    public string Entrypoint { get; set; } = "";
    public string Method { get; set; } = "";
}
