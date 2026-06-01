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
        (_widgets, _handMethods) = ScanWidgets(srcDir, cfg, generatedWrappersPath);
    }

    /// <summary>A wrappable consumer widget class: its C# name, its FFI group token, the file it lives in.</summary>
    internal sealed record Widget(string ClassName, string GroupToken, string PrimaryFile);

    /// <summary>The verb shape a manifest fn falls into — drives whether/how it is wrapped.</summary>
    internal enum WrapperKind
    {
        ScalarSetter,   // _set_<prop>(handle, prim…/FfiStyle…)  → fluent method returning the widget
        BlockTitle,     // _set_block_title(handle, string?, bool) → Title(string?, bool border = true)
    }

    /// <summary>One planned generated member, bound to its widget group.</summary>
    internal sealed record PlannedWrapper(
        Widget Widget, IrFunction Fn, WrapperKind Kind, string Method, string InteropName);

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

            var method = kind.Value == WrapperKind.ScalarSetter ? ScalarMethodName(f) : MethodName(verb, kind.Value);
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

    // A scalar fluent setter: leading verb is `set`, every param after the handle (index 0)
    // is a primitive scalar or an FfiStyle value-struct. These are the wrappers a human writes
    // identically every time (cf. List.Selected, BarChart Values) — exactly the regular pattern.
    private WrapperKind? Classify(IrFunction f, string verb)
    {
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

    // ---- method naming --------------------------------------------------------

    // set_<prop> → PascalCase(prop), with the org-idiom collapse `block_title` → `Title`
    // so generated names are indistinguishable from the hand layer (Title, TitleAlignment).
    private static string MethodName(string verb, WrapperKind kind)
    {
        _ = verb;
        return kind switch
        {
            WrapperKind.BlockTitle => "Title",
            _ => throw new InvalidOperationException("MethodName(verb, kind) for ScalarSetter must use the prop overload"),
        };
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
            return new Excluded(name, "headless render — lives in Testing.Headless, hand-curated", false);
        if (name.Contains("_layout_split"))
            return new Excluded(name, "layout solver — out-buffer geometry, lives in Layout (hand idiom)", false);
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

    private static (Dictionary<string, Widget>, Dictionary<string, HashSet<string>>) ScanWidgets(
        string srcDir, BindConfig cfg, string? excludePath)
    {
        var widgets = new Dictionary<string, Widget>();
        var handMethods = new Dictionary<string, HashSet<string>>();
        if (string.IsNullOrEmpty(srcDir) || !Directory.Exists(srcDir))
            return (widgets, handMethods);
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

        return (widgets, handMethods);
    }
}
