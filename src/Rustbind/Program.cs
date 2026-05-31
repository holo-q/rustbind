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
    var residue = Parity.Residue(manifest, srcDir, outPath, naming);
    string residuePath = Path.Combine(configDir, "residue.txt");
    File.WriteAllText(residuePath,
        $"# Residue — FFI functions with NO ergonomic wrapper under {cfg.SrcDir} ({residue.Count} of {manifest.Functions.Count})\n" +
        "# These appear only in generated Native.cs. Manual-work worklist for the ergonomic layer.\n\n" +
        string.Join('\n', residue) + "\n");
    Console.WriteLine($"[rustbind] residue = {residue.Count} fns lacking ergonomic wrappers -> {residuePath}");
}

return 0;

static string? Arg(string flag)
{
    var a = Environment.GetCommandLineArgs();
    for (int i = 1; i < a.Length - 1; i++)
        if (a[i] == flag) return a[i + 1];
    return null;
}
