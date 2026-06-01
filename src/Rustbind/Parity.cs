using System.Text;
using System.Text.RegularExpressions;

namespace Rustbind;

/// <summary>
/// Parity + residue analysis against the PRIOR interop file and the consumer's
/// hand-authored ergonomic layer. Two reports:
///   - <b>parity</b>: added/removed/changed function sets vs the old Native.cs (the drift audit).
///   - <b>residue</b>: FFI functions present only in the generated Native.cs with no
///     ergonomic wrapper anywhere else under src/ — the manual-work worklist.
/// Parsing the old file is done with tolerant regexes (it is being replaced, so we only
/// need its entrypoint set and rough param shapes for the change audit). Fully crate-
/// agnostic; the only per-crate input is the <see cref="Naming"/> map for residue lookup.
/// </summary>
internal static partial class Parity
{
    [GeneratedRegex(
        @"\[DllImport\(LibraryName, EntryPoint = ""(?<ep>\w+)"".*?\)\]\s*(?<i1>\[return: MarshalAs\(UnmanagedType\.I1\)\]\s*)?internal static extern\s+(?<ret>[^\s]+\??)\s+(?<name>\w+)\s*\((?<params>[^;]*?)\);",
        RegexOptions.Compiled | RegexOptions.Singleline)]
    private static partial Regex DllImportRx();

    internal sealed record OldSig(string Ep, string Ret, bool RetI1, int ParamCount);

    internal sealed record Report(
        IReadOnlyList<string> Added,
        IReadOnlyList<string> Removed,
        IReadOnlyList<ChangedFn> Changed);

    internal sealed record ChangedFn(string Ep, string Detail);

    /// <summary>Parses the prior Native.cs into entrypoint signatures. Empty list if file absent.</summary>
    internal static IReadOnlyList<OldSig> ParseOld(string? oldPath)
    {
        if (oldPath is null || !File.Exists(oldPath)) return [];
        var src = File.ReadAllText(oldPath);
        var sigs = new List<OldSig>();
        foreach (Match m in DllImportRx().Matches(src))
        {
            var pars = m.Groups["params"].Value.Trim();
            var count = pars.Length == 0 ? 0 : pars.Split(',').Length;
            sigs.Add(new OldSig(
                m.Groups["ep"].Value,
                m.Groups["ret"].Value.Trim(),
                m.Groups["i1"].Success,
                count));
        }
        return sigs;
    }

    /// <summary>
    /// Computes added/removed/changed vs the manifest. "changed" = same entrypoint, but the
    /// manifest's true ABI (arity/return) disagrees with the old file — i.e. the drift the
    /// pipeline corrects. We compare arity and bool-return because those are the structural
    /// ABI facts visible without re-deriving the old marshalling.
    /// </summary>
    internal static Report Compute(Manifest m, IReadOnlyList<OldSig> old)
    {
        var oldByEp = old.GroupBy(o => o.Ep).ToDictionary(g => g.Key, g => g.First());
        var manByEp = m.Functions.ToDictionary(f => f.Name, f => f);

        var added = manByEp.Keys.Where(k => !oldByEp.ContainsKey(k)).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var removed = oldByEp.Keys.Where(k => !manByEp.ContainsKey(k)).OrderBy(x => x, StringComparer.Ordinal).ToList();

        var changed = new List<ChangedFn>();
        foreach (var ep in manByEp.Keys.Where(oldByEp.ContainsKey).OrderBy(x => x, StringComparer.Ordinal))
        {
            var f = manByEp[ep];
            var o = oldByEp[ep];
            var manArity = f.Params.Count;
            var manRetBool = TypeMap.IsBool(f.Ret);
            var details = new List<string>();
            if (manArity != o.ParamCount)
                details.Add($"arity manifest={manArity} old={o.ParamCount}");
            // Return-shape disagreement worth flagging: manifest bool vs old non-bool, or vice-versa.
            var oldRetBool = o.RetI1 || o.Ret == "bool";
            if (manRetBool != oldRetBool)
                details.Add($"return manifest={(manRetBool ? "bool" : TypeMap.Map(f.Ret))} old={o.Ret}");
            if (details.Count > 0)
                changed.Add(new ChangedFn(ep, string.Join("; ", details)));
        }

        return new Report(added, removed, changed);
    }

    internal static string Render(Report r, Manifest m)
    {
        var sb = new StringBuilder();
        string upstream = string.Join(", ", m.UpstreamVersions.Select(u => $"{u.Dep}={u.Version}"));
        sb.AppendLine($"# Parity report — generated Native.cs vs prior interop file");
        sb.AppendLine($"# manifest ffi={m.FfiVersion}{(upstream.Length > 0 ? $" {upstream}" : "")}, functions={m.Functions.Count}");
        sb.AppendLine();
        sb.AppendLine($"## added ({r.Added.Count})  — manifest fns the old file lacked (drift gap closed)");
        foreach (var a in r.Added) sb.AppendLine($"  + {a}");
        sb.AppendLine();
        sb.AppendLine($"## removed ({r.Removed.Count})  — old fns absent from manifest (stale / foreign helpers)");
        foreach (var x in r.Removed) sb.AppendLine($"  - {x}");
        sb.AppendLine();
        sb.AppendLine($"## changed ({r.Changed.Count})  — same entrypoint, ABI disagreement (manifest is FFI truth)");
        foreach (var c in r.Changed) sb.AppendLine($"  ~ {c.Ep}: {c.Detail}");
        return sb.ToString();
    }

    /// <summary>
    /// Residue = every manifest function whose generated C# method name is referenced
    /// NOWHERE under <paramref name="srcDir"/> except the generated Native.cs itself.
    /// These FFI exports have no ergonomic wrapper yet — the manual-work worklist.
    /// </summary>
    internal static IReadOnlyList<string> Residue(
        Manifest m, string srcDir, string generatedNativePath, Naming naming, string? alsoExclude = null)
    {
        // Collect all C# source under src/ except the generated interop file — and, when a
        // wrapper file is being (re)generated this run, also exclude it, so the just-emitted
        // wrappers do not self-cancel the worklist they exist to close (the triage report
        // attributes them via the wrapper plan, not via this text scan).
        var excludeFulls = new HashSet<string> { Path.GetFullPath(generatedNativePath) };
        if (!string.IsNullOrEmpty(alsoExclude))
            excludeFulls.Add(Path.GetFullPath(alsoExclude));
        var corpus = new StringBuilder();
        foreach (var path in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories))
        {
            if (excludeFulls.Contains(Path.GetFullPath(path))) continue;
            corpus.Append(File.ReadAllText(path)).Append('\n');
        }
        var text = corpus.ToString();
        var residue = new List<string>();
        foreach (var f in m.Functions)
        {
            var method = naming.MethodName(f.Name);
            // word-boundary match on the C# method name in any non-generated source file
            if (!Regex.IsMatch(text, $@"\b{Regex.Escape(method)}\b"))
                residue.Add(f.Name);
        }
        return residue;
    }
}
