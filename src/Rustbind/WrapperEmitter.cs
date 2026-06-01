using System.Text;

namespace Rustbind;

/// <summary>
/// Emits the Stage-2 ergonomic wrapper layer as one C# file of <c>partial sealed class</c>
/// extensions — one partial per wrappable widget group — that compose with the consumer's
/// hand-authored widget classes. Each generated member mirrors the hand idiom exactly:
/// <c>EnsureNotDisposed(); Interop.Native.&lt;Method&gt;(DangerousHandle, …); return this;</c>
/// — fluent, allocation-free, marshalling through the Stage-1 interop layer. The output is a
/// single deterministic file (members in manifest order, grouped by widget) so the same
/// manifest yields byte-identical source.
///
/// Why one file and partials (not extension methods or a base class): a fluent setter must
/// return the concrete widget type AND read its private handle/guard, which only a partial of
/// the same type can do. The hand class declares <c>partial</c>; this file supplies the rest.
/// </summary>
internal sealed class WrapperEmitter
{
    private readonly Manifest _m;
    private readonly BindConfig _cfg;
    private readonly StringBuilder _sb = new();
    private int _indent;

    internal WrapperEmitter(Manifest m, BindConfig cfg)
    {
        _m = m;
        _cfg = cfg;
    }

    internal string Emit(WrapperPlanner.Plan plan)
    {
        Banner();
        Line("using System;");
        Blank();
        Line("namespace Ratatui;");
        Blank();

        // Group wrappers by widget, preserving manifest order within each group.
        var byWidget = plan.Wrappers
            .GroupBy(w => w.Widget.ClassName)
            .OrderBy(g => g.Key, StringComparer.Ordinal);

        bool first = true;
        foreach (var group in byWidget)
        {
            if (!first) Blank();
            first = false;
            Line($"public sealed partial class {group.Key}");
            OpenBrace();
            bool firstMember = true;
            foreach (var w in group)
            {
                if (!firstMember) Blank();
                firstMember = false;
                EmitMember(w);
            }
            CloseBrace();
        }

        return _sb.ToString();
    }

    private void Banner()
    {
        var upstream = string.Join(' ', _m.UpstreamVersions.Select(u => $"{u.Dep}={u.Version}"));
        Line("// GENERATED from bindings.json by tools/Codegen — DO NOT EDIT. Regenerate with `just gen`."
             + $" ffi={_m.FfiVersion}{(upstream.Length > 0 ? $" {upstream}" : "")}");
    }

    private void EmitMember(WrapperPlanner.PlannedWrapper w)
    {
        switch (w.Kind)
        {
            case WrapperPlanner.WrapperKind.BlockTitle:
                EmitBlockTitle(w);
                break;
            case WrapperPlanner.WrapperKind.ScalarSetter:
                EmitScalarSetter(w);
                break;
            default:
                throw new InvalidOperationException($"unhandled WrapperKind {w.Kind}");
        }
    }

    // _set_block_title(handle, string?, bool) → fluent Title(string? title, bool border = true)
    // identical in shape to every hand-written widget Title() (Paragraph.Title, List.Title …).
    private void EmitBlockTitle(WrapperPlanner.PlannedWrapper w)
    {
        var cls = w.Widget.ClassName;
        Line($"/// <summary>Set the block title (with optional border). Generated from <c>{w.Fn.Name}</c>.</summary>");
        Line($"public {cls} Title(string? title, bool border = true)");
        OpenBrace();
        Line("EnsureNotDisposed();");
        Line($"Interop.Native.{w.InteropName}(DangerousHandle, title, border);");
        Line("return this;");
        CloseBrace();
    }

    // _set_<prop>(handle, prim…/FfiStyle…) → fluent <Prop>(…) returning the widget.
    // Style params are exposed as the ergonomic Style struct and lowered via .ToFfi();
    // scalar params pass through as their interop C# type. Mirrors List.Selected / Sparkline.Max.
    private void EmitScalarSetter(WrapperPlanner.PlannedWrapper w)
    {
        var cls = w.Widget.ClassName;
        var method = WrapperPlanner.ScalarMethodName(w.Fn);

        var sigParts = new List<string>();
        var callParts = new List<string> { "DangerousHandle" };
        for (int i = 1; i < w.Fn.Params.Count; i++)
        {
            var p = w.Fn.Params[i];
            var argName = ParamName(p.Name, i);
            if (IsFfiStyle(p.Type))
            {
                sigParts.Add($"Style {argName}");
                callParts.Add($"{argName}.ToFfi()");
            }
            else
            {
                var cs = TypeMap.Map(p.Type);
                sigParts.Add($"{cs} {argName}");
                callParts.Add(argName);
            }
        }

        Line($"/// <summary>Generated fluent setter from <c>{w.Fn.Name}</c>.</summary>");
        Line($"public {cls} {method}({string.Join(", ", sigParts)})");
        OpenBrace();
        Line("EnsureNotDisposed();");
        Line($"Interop.Native.{w.InteropName}({string.Join(", ", callParts)});");
        Line("return this;");
        CloseBrace();
    }

    private static bool IsFfiStyle(IrType t) => t is { Kind: "struct", Opaque: false, Name: "FfiStyle" };

    // snake → camelCase param identifier; an empty/keyword-ish name falls back to a positional arg.
    private static string ParamName(string snake, int index)
    {
        var parts = snake.Split('_', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return $"arg{index}";
        var sb = new StringBuilder(parts[0]);
        for (int i = 1; i < parts.Length; i++)
            sb.Append(char.ToUpperInvariant(parts[i][0])).Append(parts[i][1..]);
        var name = sb.ToString();
        return Keywords.Contains(name) ? "@" + name : name;
    }

    // Genuine C# reserved words that can appear as FFI param names (e.g. `default`, `params`).
    // Non-keywords like `style`/`value` are valid identifiers and pass through unescaped.
    private static readonly HashSet<string> Keywords =
        ["params", "default", "ref", "out", "int", "string", "object", "in", "this", "base"];

    private void Line(string s) => _sb.Append(new string(' ', _indent * 4)).Append(s).Append('\n');
    private void Blank() => _sb.Append('\n');
    private void OpenBrace() { Line("{"); _indent++; }
    private void CloseBrace() { _indent--; Line("}"); }
}
