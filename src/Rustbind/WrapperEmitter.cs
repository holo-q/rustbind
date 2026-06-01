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
        Line("using System.Runtime.InteropServices;");
        Blank();

        // Two namespaces in one file ⇒ block-scoped (file-scoped can't be followed by another).
        // Widget-attached wrappers live in `Ratatui`; headless statics in `Ratatui.Testing`.
        var widgetWrappers = plan.Wrappers
            .Where(w => w.Kind != WrapperPlanner.WrapperKind.HeadlessRender)
            .ToList();
        var headless = plan.Wrappers
            .Where(w => w.Kind == WrapperPlanner.WrapperKind.HeadlessRender)
            .ToList();

        Line("namespace Ratatui");
        OpenBrace();
        var byWidget = widgetWrappers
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
        CloseBrace();

        if (headless.Count > 0)
        {
            Blank();
            Line("namespace Ratatui.Testing");
            OpenBrace();
            Line("public static partial class Headless");
            OpenBrace();
            bool firstH = true;
            foreach (var w in headless)
            {
                if (!firstH) Blank();
                firstH = false;
                EmitHeadless(w);
            }
            CloseBrace();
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
            case WrapperPlanner.WrapperKind.BlockTitleSpans:
                EmitBlockTitleSpans(w);
                break;
            case WrapperPlanner.WrapperKind.BlockAdv:
                EmitBlockAdv(w);
                break;
            case WrapperPlanner.WrapperKind.AppendLinesSpans:
                EmitAppendLinesSpans(w);
                break;
            case WrapperPlanner.WrapperKind.AppendRowCellsLines:
                EmitAppendRowCellsLines(w);
                break;
            default:
                throw new InvalidOperationException($"unhandled WrapperKind {w.Kind}");
        }
    }

    // _set_block_title_spans(handle, *FfiSpan, len, bool) → fluent BlockTitleSpans(spans, border).
    // Marshals the styled runs via Batching.WithFfiSpans — the same primitive the hand layer uses
    // for AppendSpans/AppendLineSpans — and forwards the (ptr, len) pair the extern expects.
    private void EmitBlockTitleSpans(WrapperPlanner.PlannedWrapper w)
    {
        var cls = w.Widget.ClassName;
        Line($"/// <summary>Set the block title from styled spans (with optional border). Generated from <c>{w.Fn.Name}</c>.</summary>");
        Line($"public {cls} BlockTitleSpans(ReadOnlySpan<Batching.SpanRun> spans, bool border = true)");
        OpenBrace();
        Line("EnsureNotDisposed();");
        Line("Batching.WithFfiSpans(spans, (p, len) =>");
        Line($"    Interop.Native.{w.InteropName}(DangerousHandle, p, len, border));");
        Line("return this;");
        CloseBrace();
    }

    // _set_block_adv(handle, u8 borders, u32 borderType, u16 pad×4, *FfiSpan titleSpans, len)
    // → fluent BlockAdv(border/pad scalars…, ReadOnlySpan<Batching.SpanRun> titleSpans). The title
    // spans marshal via WithFfiSpans; the richer span-carrying counterpart to the hand WithBlock().
    private void EmitBlockAdv(WrapperPlanner.PlannedWrapper w)
    {
        var cls = w.Widget.ClassName;
        // Scalar params are indices 1..6 (borders_bits, border_type, pad_l, pad_t, pad_r, pad_b);
        // index 7 is the FfiSpan ptr, index 8 the len.
        var scalarSig = new List<string>();
        var scalarCall = new List<string>();
        for (int i = 1; i <= 6; i++)
        {
            var p = w.Fn.Params[i];
            var arg = ParamName(p.Name, i);
            scalarSig.Add($"{TypeMap.Map(p.Type)} {arg}");
            scalarCall.Add(arg);
        }
        Line($"/// <summary>Set the advanced block (borders, padding, styled title spans). Generated from <c>{w.Fn.Name}</c>.</summary>");
        Line($"public {cls} BlockAdv({string.Join(", ", scalarSig)}, ReadOnlySpan<Batching.SpanRun> titleSpans)");
        OpenBrace();
        Line("EnsureNotDisposed();");
        Line("Batching.WithFfiSpans(titleSpans, (p, len) =>");
        Line($"    Interop.Native.{w.InteropName}(DangerousHandle, {string.Join(", ", scalarCall)}, p, len));");
        Line("return this;");
        CloseBrace();
    }

    // _append_lines_spans(handle, *FfiLineSpans, len) → AppendLinesSpans(lines) via WithFfiLineSpans.
    private void EmitAppendLinesSpans(WrapperPlanner.PlannedWrapper w)
    {
        var cls = w.Widget.ClassName;
        Line($"/// <summary>Append multiple lines of styled spans. Generated from <c>{w.Fn.Name}</c>.</summary>");
        Line($"public {cls} AppendLinesSpans(ReadOnlySpan<ReadOnlyMemory<Batching.SpanRun>> lines)");
        OpenBrace();
        Line("EnsureNotDisposed();");
        Line("Batching.WithFfiLineSpans(lines, (p, len) =>");
        Line($"    Interop.Native.{w.InteropName}(DangerousHandle, p, len));");
        Line("return this;");
        CloseBrace();
    }

    // _append_row_cells_lines(handle, *FfiCellLines, count) → AppendRowCellsLines(rows)
    // via WithFfiRowsCellsLines (the rows→cells→lines→spans marshaller).
    private void EmitAppendRowCellsLines(WrapperPlanner.PlannedWrapper w)
    {
        var cls = w.Widget.ClassName;
        Line($"/// <summary>Append table rows as cells of lines of styled spans. Generated from <c>{w.Fn.Name}</c>.</summary>");
        Line($"public {cls} AppendRowCellsLines(ReadOnlySpan<Batching.Row> rows)");
        OpenBrace();
        Line("EnsureNotDisposed();");
        Line("Batching.WithFfiRowsCellsLines(rows, (p, len) =>");
        Line($"    Interop.Native.{w.InteropName}(DangerousHandle, p, len));");
        Line("return this;");
        CloseBrace();
    }

    // headless_render_<w>(width, height, [handle], [extra scalars], out text) → static string helper
    // on Testing.Headless, mirroring the hand RenderParagraph/RenderList idiom (marshal out-string,
    // free with ratatui_string_free). Widget operands are passed as the ergonomic widget type.
    private void EmitHeadless(WrapperPlanner.PlannedWrapper w)
    {
        var shape = w.Headless ?? throw new InvalidOperationException("HeadlessRender wrapper missing shape");

        var sig = new List<string> { "int width", "int height" };
        var call = new List<string> { "(ushort)width", "(ushort)height" };
        if (shape.WidgetParamClass is { Length: > 0 } wc)
        {
            var argName = char.ToLowerInvariant(wc[0]) + wc[1..];
            sig.Add($"{wc} {argName}");
            call.Add($"{argName}.DangerousHandle");
        }
        foreach (var ex in shape.ExtraScalars)
        {
            var arg = ParamName(ex.Name, sig.Count);
            sig.Add($"{TypeMap.Map(ex.Type)} {arg}");
            call.Add(arg);
        }

        Line($"/// <summary>Headless render to a text snapshot. Generated from <c>{w.Fn.Name}</c>.</summary>");
        Line($"public static string {shape.MethodName}({string.Join(", ", sig)})");
        OpenBrace();
        if (shape.WidgetParamClass is { Length: > 0 } wc2)
        {
            var argName = char.ToLowerInvariant(wc2[0]) + wc2[1..];
            Line($"if ({argName} is null) throw new ArgumentNullException(nameof({argName}));");
        }
        Line($"var ok = Interop.Native.{w.InteropName}({string.Join(", ", call)}, out var ptr);");
        Line($"if (!ok || ptr == IntPtr.Zero) throw new InvalidOperationException(\"Headless {shape.MethodName} render failed\");");
        Line("try { return Marshal.PtrToStringUTF8(ptr) ?? string.Empty; }");
        Line("finally { Interop.Native.RatatuiStringFree(ptr); }");
        CloseBrace();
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
