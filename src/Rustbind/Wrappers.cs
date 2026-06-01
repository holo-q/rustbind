using System.Text;
using System.Text.RegularExpressions;

namespace Rustbind;

/// <summary>
/// Stage 2 of the binding pipeline: generate idiomatic ergonomic wrappers for the
/// REGULAR FFI patterns, folding manual OO work into codegen down to the limit
/// ("would a human have written this wrapper this way?"). The interop layer
/// (<see cref="Emitter"/>) is the marshalling substrate; these wrappers attach to the
/// consumer's hand-authored widget classes as C# <c>partial</c> members so generated +
/// hand-written compose into one type without colliding.
///
/// Algorithm (fully deterministic — manifest order in, byte-identical out):
///   1. Detect the consumer's widget classes under src/ — a <c>sealed class W : IDisposable</c>
///      exposing <c>DangerousHandle</c> and <c>EnsureNotDisposed()</c> is a wrappable target.
///      Its FFI group token is the snake_case form of the class name (BarChart → barchart).
///   2. Classify every manifest fn by verb shape (see <see cref="WrapperKind"/>). Only the
///      regular, unambiguous shapes (scalar/style fluent setters, block-title setters) are
///      generated; spans/adv/headless/draw/reserve/free/new are left to the hand layer and
///      reported with a reason — a smaller honest residue beats a padded one.
///   3. Skip any wrapper whose method name already exists hand-written on that widget
///      (collision → the hand version wins) and record the skip.
///
/// The result feeds two outputs: the generated <c>*.Generated.cs</c> partials and the
/// triaged residue report (wrapped-now / deliberately-raw / still-unwrapped).
/// </summary>
internal sealed class WrapperPlanner
{
    private readonly Manifest _m;
    private readonly Naming _naming;
    private readonly IReadOnlyDictionary<string, IReadOnlyDictionary<int, string>> _overrides;

    // group-token (snake, lower) -> widget class info detected under src/.
    private readonly Dictionary<string, Widget> _widgets;
    // every public method name already present per widget class (collision set).
    private readonly Dictionary<string, HashSet<string>> _handMethods;
    // hand-written method names on the curated headless surface (Testing.Headless) — collision set.
    private readonly HashSet<string> _headlessMethods;

    internal WrapperPlanner(
        Manifest m,
        string srcDir,
        Naming naming,
        BindConfig cfg,
        IReadOnlyDictionary<string, IReadOnlyDictionary<int, string>> overrides,
        string? generatedWrappersPath)
    {
        _m = m;
        _naming = naming;
        _overrides = overrides;
        // Exclude the generated wrappers file itself from the hand-method collision scan:
        // its own emitted members must not register as hand-written "collisions" on a regen
        // (which would silently zero the wrapper set on the second run).
        (_widgets, _handMethods, _headlessMethods) = ScanWidgets(srcDir, cfg, generatedWrappersPath);
    }

    /// <summary>A wrappable consumer widget class: its C# name, its FFI group token, the file it lives in.</summary>
    internal sealed record Widget(string ClassName, string GroupToken, string PrimaryFile);

    /// <summary>The verb shape a manifest fn falls into — drives whether/how it is wrapped.</summary>
    internal enum WrapperKind
    {
        ScalarSetter,        // _set_<prop>(handle, prim…/FfiStyle…)  → fluent method returning the widget
        BlockTitle,          // _set_block_title(handle, string?, bool) → Title(string?, bool border = true)
        BlockTitleSpans,     // _set_block_title_spans(handle, *FfiSpan, len, bool) → BlockTitleSpans(spans, border)
        BlockAdv,            // _set_block_adv(handle, u8, u32, u16×4, *FfiSpan, len) → BlockAdv(border/pad…, titleSpans)
        AppendLinesSpans,    // _append_lines_spans(handle, *FfiLineSpans, len) → AppendLinesSpans(lines)
        AppendRowCellsLines, // _append_row_cells_lines(handle, *FfiCellLines, len) → AppendRowCellsLines(rows)
        HeadlessRender,      // headless_render_<w>(w,h[,handle][,extra], out text) → static Testing.Headless helper
    }

    /// <summary>
    /// One planned generated member. <see cref="Widget"/> is the bound widget class for the
    /// widget-attached kinds; for <see cref="WrapperKind.HeadlessRender"/> it carries the
    /// headless-helper descriptor instead (the member is emitted as a static into Testing.Headless).
    /// </summary>
    internal sealed record PlannedWrapper(
        Widget Widget, IrFunction Fn, WrapperKind Kind, string Method, string InteropName,
        HeadlessShape? Headless = null);

    /// <summary>
    /// Shape of a headless-render helper: the optional widget operand (canvas/linegauge take a
    /// handle; logo/mascot are standalone), any extra scalar args (size, eye), and the static
    /// method name (RenderCanvas, RenderLogo, …). The out-text param is always the last param.
    /// </summary>
    internal sealed record HeadlessShape(
        string MethodName, string? WidgetParamClass, IReadOnlyList<IrParam> ExtraScalars);

    /// <summary>One fn excluded from generation, with the one-line reason for the residue report.</summary>
    internal sealed record Excluded(string Fn, string Reason, bool DeliberatelyRaw);

    internal sealed record Plan(
        IReadOnlyList<PlannedWrapper> Wrappers,
        IReadOnlyList<Excluded> Excluded);

    internal Plan Build()
    {
        var wrappers = new List<PlannedWrapper>();
        var excluded = new List<Excluded>();

        foreach (var f in _m.Functions)
        {
            // Only the genuine residue is in scope — fns the hand layer already wraps stay untouched.
            if (HasWrapper(f)) continue;

            // Headless renders are a non-widget group ("headless") but DO map to a curated static
            // surface (Testing.Headless). Plan them as static helpers, mirroring the hand class.
            if (TryPlanHeadless(f, out var headlessPlan))
            {
                wrappers.Add(headlessPlan!);
                continue;
            }

            var (group, verb) = SplitGroupVerb(f.Name);

            // Not bound to a detected widget class → utility / non-widget surface.
            if (group is null || !_widgets.TryGetValue(group, out var widget))
            {
                excluded.Add(NonWidgetExclusion(f));
                continue;
            }

            var kind = Classify(f, verb);
            if (kind is null)
            {
                excluded.Add(WidgetVerbExclusion(f, verb));
                continue;
            }

            var method = MethodNameFor(f, kind.Value);
            if (_handMethods.TryGetValue(widget.ClassName, out var hand) && hand.Contains(method))
            {
                excluded.Add(new Excluded(f.Name,
                    $"collision — {widget.ClassName}.{method} is hand-written (hand wins)", DeliberatelyRaw: true));
                continue;
            }

            wrappers.Add(new PlannedWrapper(widget, f, kind.Value, method, _naming.MethodName(f.Name)));
        }

        return new Plan(wrappers, excluded);
    }

    // Split a `<prefix>_<group>_<verb>_…` entrypoint into (group, verb). The prefix is the
    // crate sigil (e.g. `ratatui`); group is the next single token (barchart, linegauge are
    // single tokens in the FFI surface); verb is the token after that. Returns (null, "") when
    // the name is too short to carry a group+verb.
    private static (string? group, string verb) SplitGroupVerb(string entrypoint)
    {
        var segs = entrypoint.Split('_', StringSplitOptions.RemoveEmptyEntries);
        // segs[0] = crate prefix; segs[1] = group; segs[2] = verb.
        if (segs.Length < 3) return (null, "");
        return (segs[1], segs[2]);
    }

    // ---- verb classification --------------------------------------------------

    // Classify a widget-bound fn into a generatable shape, or null to leave it raw.
    // The styled-span families (block_title_spans, block_adv, append_lines_spans,
    // append_row_cells_lines) all marshal through the consumer's Batching.* primitives, so the
    // generated body is a thin, deterministic call into WithFfiSpans / WithFfiLineSpans /
    // WithFfiRowsCellsLines — the exact idiom the hand layer already uses (Paragraph.AppendSpans).
    private WrapperKind? Classify(IrFunction f, string verb)
    {
        // Span families first — these are `set`/`append` verbs with FFI span/line/cell pointers.
        if (f.Name.EndsWith("_set_block_title_spans", StringComparison.Ordinal) && IsBlockTitleSpans(f))
            return WrapperKind.BlockTitleSpans;
        if (f.Name.EndsWith("_set_block_adv", StringComparison.Ordinal) && IsBlockAdv(f))
            return WrapperKind.BlockAdv;
        if (f.Name.EndsWith("_append_lines_spans", StringComparison.Ordinal) && IsLineSpansAppend(f))
            return WrapperKind.AppendLinesSpans;
        if (f.Name.EndsWith("_append_row_cells_lines", StringComparison.Ordinal) && IsRowCellsLinesAppend(f))
            return WrapperKind.AppendRowCellsLines;

        if (verb is not "set") return null;
        if (f.Params.Count < 2) return null; // handle + at least one value

        // _set_block_title(handle, *const char, bool) — the universal block-title idiom.
        // Wrappable iff the title param marshals as a managed string (override-driven), so the
        // generated body can pass the string straight through (matching every hand Title()).
        if (IsBlockTitle(f))
            return WrapperKind.BlockTitle;

        // Otherwise every value param must be a plain scalar or an FfiStyle (by value).
        for (int i = 1; i < f.Params.Count; i++)
            if (!IsScalar(f.Params[i].Type) && !IsFfiStyle(f.Params[i].Type))
                return null;
        return WrapperKind.ScalarSetter;
    }

    // _set_block_title_spans(handle, *const FfiSpan, usize len, bool show_border)
    private static bool IsBlockTitleSpans(IrFunction f) =>
        f.Params.Count == 4 && IsPtrToStruct(f.Params[1].Type, "FfiSpan")
        && IsUsize(f.Params[2].Type) && IsBool(f.Params[3].Type);

    // _set_block_adv(handle, u8 borders, u32 border_type, u16 pad_l/t/r/b, *const FfiSpan, usize len)
    private static bool IsBlockAdv(IrFunction f) =>
        f.Params.Count == 9
        && IsPrim(f.Params[1].Type, "u8") && IsPrim(f.Params[2].Type, "u32")
        && IsPrim(f.Params[3].Type, "u16") && IsPrim(f.Params[4].Type, "u16")
        && IsPrim(f.Params[5].Type, "u16") && IsPrim(f.Params[6].Type, "u16")
        && IsPtrToStruct(f.Params[7].Type, "FfiSpan") && IsUsize(f.Params[8].Type);

    // _append_lines_spans(handle, *const FfiLineSpans, usize len)
    private static bool IsLineSpansAppend(IrFunction f) =>
        f.Params.Count == 3 && IsPtrToStruct(f.Params[1].Type, "FfiLineSpans") && IsUsize(f.Params[2].Type);

    // _append_row_cells_lines(handle, *const FfiCellLines, usize cell_count)
    private static bool IsRowCellsLinesAppend(IrFunction f) =>
        f.Params.Count == 3 && IsPtrToStruct(f.Params[1].Type, "FfiCellLines") && IsUsize(f.Params[2].Type);

    private bool IsBlockTitle(IrFunction f)
    {
        // name shape: <group>_set_block_title  (NOT _spans / _alignment — those are distinct verbs)
        if (!f.Name.EndsWith("_set_block_title", StringComparison.Ordinal)) return false;
        // exactly (handle, title, show_border) with title overridden to a managed string.
        if (f.Params.Count != 3) return false;
        return ParamIsManagedString(f.Name, 1) && IsBool(f.Params[2].Type);
    }

    private bool ParamIsManagedString(string fn, int index) =>
        _overrides.TryGetValue(fn, out var ov) && ov.TryGetValue(index, out var t) && t is "string" or "string?";

    private static bool IsScalar(IrType t) => t.Kind is "prim" or "char";
    private static bool IsBool(IrType t) => t.Kind == "prim" && t.Name == "bool";
    private static bool IsFfiStyle(IrType t) => t is { Kind: "struct", Opaque: false, Name: "FfiStyle" };
    private static bool IsPrim(IrType t, string name) => t.Kind == "prim" && t.Name == name;
    private static bool IsUsize(IrType t) => t.Kind == "prim" && t.Name == "usize";
    private static bool IsPtrToStruct(IrType t, string structName) =>
        t.Kind == "ptr" && t.Elem is { Kind: "struct", Name: var n } && n == structName;
    private static bool IsOpaquePtr(IrType t) => t.Kind == "ptr" && t.Elem is { Kind: "struct", Opaque: true };
    // *mut *mut c_char — the out-string the headless renders write (freed with ratatui_string_free).
    private static bool IsOutString(IrType t) =>
        t.Kind == "ptr" && t.Elem is { Kind: "ptr", Elem.Kind: "char" };

    // ---- method naming --------------------------------------------------------

    // The generated method name for a widget-attached wrapper, by kind. Names are chosen to be
    // indistinguishable from the hand layer (Title, BlockTitleSpans, BlockAdv, AppendLinesSpans).
    internal static string MethodNameFor(IrFunction f, WrapperKind kind) => kind switch
    {
        WrapperKind.ScalarSetter => ScalarMethodName(f),
        WrapperKind.BlockTitle => "Title",
        WrapperKind.BlockTitleSpans => "BlockTitleSpans",
        WrapperKind.BlockAdv => "BlockAdv",
        WrapperKind.AppendLinesSpans => "AppendLinesSpans",
        WrapperKind.AppendRowCellsLines => "AppendRowCellsLines",
        _ => throw new InvalidOperationException($"MethodNameFor: unhandled widget kind {kind}"),
    };

    // ---- headless render planning ---------------------------------------------

    // headless_render_<widget>(width:u16, height:u16, [handle], [extra scalars…], out_text:**char) -> bool.
    // These map to the curated Testing.Headless static surface (RenderCanvas, RenderLogo, …). The
    // shape is rigid: first two params are width/height, the last is the out-string, the middle is
    // either an opaque widget handle (→ a `W widget` operand) and/or extra scalar args (size, eye).
    private bool TryPlanHeadless(IrFunction f, out PlannedWrapper? plan)
    {
        plan = null;
        const string prefix = "ratatui_headless_render_";
        if (!f.Name.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var ps = f.Params;
        // Minimum shape: (width, height, out_text). Frame/cells variants take arrays — those are
        // already hand-curated (RenderFrame*), and their array params fail the scalar/handle test.
        if (ps.Count < 3) return false;
        if (!IsPrim(ps[0].Type, "u16") || !IsPrim(ps[1].Type, "u16")) return false;
        if (!IsOutString(ps[^1].Type)) return false;

        string? widgetClass = null;
        var extras = new List<IrParam>();
        for (int i = 2; i < ps.Count - 1; i++)
        {
            var t = ps[i].Type;
            if (IsOpaquePtr(t))
            {
                if (widgetClass is not null) return false; // only one handle operand supported
                // Resolve the opaque struct (FfiCanvas → Canvas) to a detected widget class.
                var structName = t.Elem!.Name!;          // e.g. FfiCanvas
                var token = structName.StartsWith("Ffi", StringComparison.Ordinal)
                    ? structName[3..].ToLowerInvariant() : structName.ToLowerInvariant();
                if (!_widgets.TryGetValue(token, out var w)) return false;
                widgetClass = w.ClassName;
            }
            else if (IsScalar(t))
            {
                extras.Add(ps[i]);
            }
            else
            {
                return false; // anything else (arrays etc.) → hand-curated, not generated here
            }
        }

        // Static helper name: Render<Suffix>. Suffix is the post-`headless_render_` segment(s),
        // run through the configured method-name casing so ratatuilogo → Logo etc. matches the
        // hand surface (RenderParagraph, RenderLogo). We reuse the entrypoint alias machinery by
        // deriving from the interop method name (RatatuiHeadlessRenderLogo → Logo).
        var interop = _naming.MethodName(f.Name);     // e.g. RatatuiHeadlessRenderLogo
        const string marker = "HeadlessRender";
        int at = interop.IndexOf(marker, StringComparison.Ordinal);
        var suffix = at >= 0 ? interop[(at + marker.Length)..] : interop;
        var method = "Render" + suffix;

        // Collision: a hand-written Testing.Headless method of the same name wins.
        if (_headlessMethods.Contains(method)) return false;

        plan = new PlannedWrapper(
            new Widget(widgetClass ?? "", "", ""), f, WrapperKind.HeadlessRender, method, interop,
            new HeadlessShape(method, widgetClass, extras));
        return true;
    }

    internal static string ScalarMethodName(IrFunction f)
    {
        // strip the leading `<group>_set_` and PascalCase, collapsing block_title → Title.
        var name = f.Name;
        int setAt = name.IndexOf("_set_", StringComparison.Ordinal);
        var prop = name[(setAt + "_set_".Length)..];
        prop = prop.Replace("block_title", "title");
        var sb = new StringBuilder();
        foreach (var seg in prop.Split('_', StringSplitOptions.RemoveEmptyEntries))
        {
            sb.Append(char.ToUpperInvariant(seg[0]));
            sb.Append(seg[1..]);
        }
        return sb.ToString();
    }

    // ---- exclusion reasons (the residue worklist's annotations) ---------------

    // Verb tokens whose work is owned elsewhere or is a deliberate non-wrap (taxonomy in CODEGEN.md).
    private Excluded WidgetVerbExclusion(IrFunction f, string verb)
    {
        var name = f.Name;
        if (verb is "new" || name.Contains("_new"))
            return new Excluded(name, "constructor — owned by the hand-written ctor", true);
        if (verb is "free")
            return new Excluded(name, "disposal — owned by SafeHandle.Dispose()", true);
        if (verb is "reserve" || name.Contains("_reserve_"))
            return new Excluded(name, "capacity hint — low-level perf, leave raw", true);
        if (name.Contains("_draw_in") || name.Contains("_draw_sized_in"))
            return new Excluded(name, "drawing — orchestrated by Terminal/Frame, defer to draw machinery", true);
        if (name.Contains("title_spans") || name.EndsWith("_spans", StringComparison.Ordinal) || name.Contains("_spans_"))
            return new Excluded(name, "styled-spans — needs Batching.SpanRun marshalling (hand idiom)", false);
        if (name.Contains("_block_adv"))
            return new Excluded(name, "advanced block — multi-arg border/pad + spans (hand idiom)", false);
        if (name.Contains("_cells_lines") || name.Contains("_lines_spans"))
            return new Excluded(name, "row/line spans — needs FfiCellLines/FfiLineSpans marshalling (hand idiom)", false);
        return new Excluded(name, $"verb '{verb}' not in the regular-pattern set", false);
    }

    private Excluded NonWidgetExclusion(IrFunction f)
    {
        var name = f.Name;
        if (name.Contains("headless_render"))
            // Reached only when a headless fn fails TryPlanHeadless's strict shape (e.g. array params
            // on the frame/cells variants) — those are the hand-curated RenderFrame* helpers.
            return new Excluded(name, "headless render — frame/cells variant, hand-curated in Testing.Headless", true);
        if (name.Contains("_layout_split"))
            // The ergonomic split surface (Layout.Split*) is a hand-written pure-C# constraint solver;
            // these FFI out-buffer split exports are redundant to it, so deliberately left raw.
            return new Excluded(name, "covered by Layout.Split* (out-rect geometry, hand pure-C# solver)", true);
        if (name is "ratatui_ffi_version" or "ratatui_ffi_feature_bits")
            return new Excluded(name, "library metadata — version/feature probe, not widget-bound", true);
        if (name.Contains("_clear_in"))
            return new Excluded(name, "terminal clear — Terminal-bound, defer to draw machinery", true);
        // Logo/mascot draw helpers have no widget class (they render straight into a Terminal rect);
        // drawing is orchestrated by Terminal/Frame, so they are a deliberate non-wrap.
        if (name.Contains("_draw_in") || name.Contains("_draw_sized_in"))
            return new Excluded(name, "drawing — Terminal-bound logo/mascot helper, defer to draw machinery", true);
        return new Excluded(name, "no detected widget group for this entrypoint", false);
    }

    // ---- residue parity: does the hand layer already wrap this fn? ------------

    // A fn HAS a wrapper iff it is NOT in the residue set (the hand layer already references
    // its interop method). The residue is computed once in Program (Parity.Residue) and handed
    // in via SetResidue — single source of truth, no second text scan here.
    private bool HasWrapper(IrFunction f) => !_residue.Contains(f.Name);

    private HashSet<string> _residue = [];

    internal void SetResidue(IReadOnlyList<string> residue) => _residue = [.. residue];

    // ---- widget detection -----------------------------------------------------

    private static (Dictionary<string, Widget>, Dictionary<string, HashSet<string>>, HashSet<string>) ScanWidgets(
        string srcDir, BindConfig cfg, string? excludePath)
    {
        var widgets = new Dictionary<string, Widget>();
        var handMethods = new Dictionary<string, HashSet<string>>();
        var headlessMethods = new HashSet<string>();
        if (string.IsNullOrEmpty(srcDir) || !Directory.Exists(srcDir))
            return (widgets, handMethods, headlessMethods);
        var excludeFull = string.IsNullOrEmpty(excludePath) ? null : Path.GetFullPath(excludePath);

        // class name → snake group token, honouring the compound-word lexicon in reverse
        // (BarChart → barchart, LineGauge → linegauge) so detection matches FFI entrypoints.
        var compoundReverse = cfg.CompoundWords.ToDictionary(c => c.To, c => c.From);

        var classRx = new Regex(@"public sealed (?:partial )?class (?<name>\w+)\s*:\s*IDisposable", RegexOptions.Compiled);
        var handleRx = new Regex(@"\bDangerousHandle\b", RegexOptions.Compiled);
        var methodRx = new Regex(@"public (?:unsafe )?\w[\w<>,\.\?\s\[\]]*?\s(?<m>\w+)\s*\(", RegexOptions.Compiled);

        foreach (var path in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories))
        {
            if (excludeFull is not null && Path.GetFullPath(path) == excludeFull) continue;
            var src = File.ReadAllText(path);
            foreach (Match cm in classRx.Matches(src))
            {
                var className = cm.Groups["name"].Value;
                // Require a handle (a wrappable widget owns an FFI pointer).
                if (!handleRx.IsMatch(src)) continue;
                var token = compoundReverse.TryGetValue(className, out var snake)
                    ? snake
                    : className.ToLowerInvariant();
                widgets.TryAdd(token, new Widget(className, token, path));
            }
        }

        // Collect every public method name per detected class across ALL src files (partials).
        foreach (var w in widgets.Values)
            handMethods[w.ClassName] = [];
        foreach (var path in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories))
        {
            if (excludeFull is not null && Path.GetFullPath(path) == excludeFull) continue;
            var src = File.ReadAllText(path);
            foreach (var w in widgets.Values)
            {
                // Only harvest methods from files that actually define/extend the class.
                if (!src.Contains($"class {w.ClassName}", StringComparison.Ordinal)) continue;
                foreach (Match mm in methodRx.Matches(src))
                    handMethods[w.ClassName].Add(mm.Groups["m"].Value);
            }
        }

        // Harvest the curated headless surface's method names (the static `Headless` class under
        // Testing/) so generated headless helpers never overwrite a hand-written one.
        foreach (var path in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories))
        {
            if (excludeFull is not null && Path.GetFullPath(path) == excludeFull) continue;
            var src = File.ReadAllText(path);
            if (!src.Contains("class Headless", StringComparison.Ordinal)) continue;
            foreach (Match mm in methodRx.Matches(src))
                headlessMethods.Add(mm.Groups["m"].Value);
        }

        return (widgets, handMethods, headlessMethods);
    }
}
