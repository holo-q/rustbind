using Rustbind;
using Tomatonl;

// rustbind — crate-agnostic Rust→C# FFI binding generator (C# emit side).
//
// Verbs:
//   gen-cs --config <bindconfig.toml>
//       bindings.json (typed IR) + BindConfig → Native.cs (+ parity + residue).
//       All I/O paths inside the config resolve relative to the config file's dir.
//
// The Rust manifest side (lib.rs → bindings.json) is a separate standalone cargo
// crate (manifest-gen/); this tool consumes the IR it produces.
//
// Build/run via rk (dotnet is hook-blocked): `rk run rustbind -- gen-cs --config <path>`.

string? verb = args.Length > 0 ? args[0] : null;
if (verb != "gen-cs")
{
    Console.Error.WriteLine("usage: rustbind gen-cs --config <bindconfig.toml>");
    return 2;
}

string? configPath = Arg("--config");
if (configPath is null)
{
    Console.Error.WriteLine("gen-cs: --config <bindconfig.toml> is required");
    return 2;
}
configPath = Path.GetFullPath(configPath);
string configDir = Path.GetDirectoryName(configPath)!;

// Paths in the config are relative to the config file's directory. This lets a config
// live beside its consumer repo and use repo-relative paths regardless of cwd.
string Resolve(string p) => Path.IsPathRooted(p) ? p : Path.GetFullPath(Path.Combine(configDir, p));

var cfg = TomlSerializer.Deserialize<BindConfig>(File.ReadAllBytes(configPath));

string manifestPath = Resolve(cfg.ManifestPath);
string outPath = Resolve(cfg.OutPath);
string srcDir = string.IsNullOrEmpty(cfg.SrcDir) ? "" : Resolve(cfg.SrcDir);
string overridesPath = string.IsNullOrEmpty(cfg.OverridesPath) ? "" : Resolve(cfg.OverridesPath);

Console.WriteLine($"[rustbind] config   = {configPath}");
Console.WriteLine($"[rustbind] manifest = {manifestPath}");
var manifest = Manifest.Load(manifestPath);
string upstream = string.Join(", ", manifest.UpstreamVersions.Select(u => $"{u.Dep}={u.Version}"));
Console.WriteLine($"[rustbind] loaded schema={manifest.Schema} ffi={manifest.FfiVersion}{(upstream.Length > 0 ? $" {upstream}" : "")}");
Console.WriteLine($"[rustbind] functions={manifest.Functions.Count} value_structs={manifest.ValueStructs.Count} " +
                  $"opaque={manifest.OpaqueStructs.Count} enums={manifest.Enums.Count} bitflags={manifest.Bitflags.Count}");

// Parity audit baseline: the pre-overwrite Native.cs (the drift comparison target).
string? oldForParity = File.Exists(outPath) ? outPath : null;
var oldSigs = Parity.ParseOld(oldForParity);
Console.WriteLine($"[rustbind] parity baseline = {(oldForParity ?? "<none>")} ({oldSigs.Count} old DllImports)");

var overrides = OverridesFile.Load(string.IsNullOrEmpty(overridesPath) ? null : overridesPath);
var naming = new Naming(cfg);

// Emit.
var code = new Emitter(manifest, cfg, overrides, naming).Emit();
Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
File.WriteAllText(outPath, code);
Console.WriteLine($"[rustbind] wrote {outPath} ({code.Split('\n').Length} lines)");

// Parity report (computed against the pre-overwrite baseline) — written beside the config.
var report = Parity.Compute(manifest, oldSigs);
var rendered = Parity.Render(report, manifest);
string reportPath = Path.Combine(configDir, "parity-report.txt");
File.WriteAllText(reportPath, rendered);
Console.WriteLine();
Console.Write(rendered);
Console.WriteLine($"[rustbind] parity-report -> {reportPath}");

// Residue report — only when the consumer's ergonomic src dir is configured.
if (!string.IsNullOrEmpty(srcDir) && Directory.Exists(srcDir))
{
    // The residue must be computed BEFORE the wrapper file exists (or after subtracting it),
    // else the just-generated wrappers would self-cancel the worklist they were meant to close.
    string? wrappersOutPath = string.IsNullOrEmpty(cfg.WrappersOutPath) ? null : Resolve(cfg.WrappersOutPath);
    var residue = Parity.Residue(manifest, srcDir, outPath, naming, alsoExclude: wrappersOutPath);
    string residuePath = Path.Combine(configDir, "residue.txt");

    if (wrappersOutPath is null)
    {
        // Stage 1 only: flat residue worklist (no wrapper generation configured).
        File.WriteAllText(residuePath,
            $"# Residue — FFI functions with NO ergonomic wrapper under {cfg.SrcDir} ({residue.Count} of {manifest.Functions.Count})\n" +
            "# These appear only in generated Native.cs. Manual-work worklist for the ergonomic layer.\n\n" +
            string.Join('\n', residue) + "\n");
        Console.WriteLine($"[rustbind] residue = {residue.Count} fns lacking ergonomic wrappers -> {residuePath}");
    }
    else
    {
        // Stage 2: plan + emit ergonomic wrappers, then write the TRIAGED residue.
        var overridesTable = overrides;
        var planner = new WrapperPlanner(manifest, srcDir, naming, cfg, overridesTable, wrappersOutPath);
        planner.SetResidue(residue);
        var plan = planner.Build();

        var wrapperCode = new WrapperEmitter(manifest, cfg).Emit(plan);
        Directory.CreateDirectory(Path.GetDirectoryName(wrappersOutPath)!);
        File.WriteAllText(wrappersOutPath, wrapperCode);
        Console.WriteLine($"[rustbind] wrote {wrappersOutPath} ({wrapperCode.Split('\n').Length} lines, {plan.Wrappers.Count} wrappers)");

        WriteTriagedResidue(residuePath, cfg, manifest, residue, plan);
        var wrappedNow = plan.Wrappers.Count;
        var deliberate = plan.Excluded.Count(e => e.DeliberatelyRaw);
        var stillUnwrapped = plan.Excluded.Count(e => !e.DeliberatelyRaw);
        Console.WriteLine($"[rustbind] residue triage: wrapped-now={wrappedNow} deliberately-raw={deliberate} still-unwrapped={stillUnwrapped} -> {residuePath}");
    }
}

return 0;

// Writes the three-bucket residue report (wrapped-now / deliberately-raw / still-unwrapped).
// Buckets are derived from the wrapper plan, in manifest order within each bucket.
static void WriteTriagedResidue(
    string path, BindConfig cfg, Manifest manifest,
    IReadOnlyList<string> residue, WrapperPlanner.Plan plan)
{
    var sb = new System.Text.StringBuilder();
    var wrappedNow = plan.Wrappers.Select(w => w.Fn.Name).ToHashSet();
    var deliberate = plan.Excluded.Where(e => e.DeliberatelyRaw).ToList();
    var still = plan.Excluded.Where(e => !e.DeliberatelyRaw).ToList();

    sb.AppendLine($"# Residue triage — Stage 2 ergonomic-wrapper coverage over {cfg.SrcDir}");
    sb.AppendLine($"# {residue.Count} fns lacked a wrapper before this run (of {manifest.Functions.Count} total).");
    sb.AppendLine($"# wrapped-now={wrappedNow.Count}  deliberately-raw={deliberate.Count}  still-unwrapped={still.Count}");
    sb.AppendLine();

    sb.AppendLine($"## wrapped-now ({wrappedNow.Count}) — newly generated by the wrapper emitter");
    foreach (var w in plan.Wrappers)
    {
        var target = w.Kind == WrapperPlanner.WrapperKind.HeadlessRender ? "Testing.Headless" : w.Widget.ClassName;
        sb.AppendLine($"  + {w.Fn.Name}  ->  {target}.{w.Method}()");
    }
    sb.AppendLine();

    sb.AppendLine($"## deliberately-raw ({deliberate.Count}) — intentionally not wrapped (reason each)");
    foreach (var e in deliberate)
        sb.AppendLine($"  = {e.Fn}  —  {e.Reason}");
    sb.AppendLine();

    sb.AppendLine($"## still-unwrapped ({still.Count}) — genuine remaining worklist (needs the hand idiom)");
    foreach (var e in still)
        sb.AppendLine($"  ! {e.Fn}  —  {e.Reason}");

    File.WriteAllText(path, sb.ToString());
}

static string? Arg(string flag)
{
    var a = Environment.GetCommandLineArgs();
    for (int i = 1; i < a.Length - 1; i++)
        if (a[i] == flag) return a[i + 1];
    return null;
}
