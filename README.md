# rustbind

**One Rust FFI crate is the ABI truth; bindings are generated, never hand-maintained.**

`rustbind` is a reusable Rust→C# (and, later, Py/TS) FFI binding generator,
extracted from the Ratatui.cs codegen pipeline and generalized to bind *any* org
Rust crate. Point it at a crate's `extern "C"` surface and it emits the interop
layer — hand-drift becomes structurally impossible.

```
<any rust ffi crate>/src/lib.rs ──manifest (syn)──► bindings.json (typed IR)
                                                          │
                                          rustbind gen-cs --config <BindConfig>
                                                          │
                                                          ▼
                                              <Consumer>/Interop/Native.cs
```

## Origin

Lifted from `repo-com/ratatui` where the pipeline was proven: one syn-parsed IR
(`ratatui-ffi/bindings.json`) drove the C#/Py/TS bindings, killing ~220
hand-maintained interop decls per language that drifted independently. The
generator turned out to be ~90% generic — the only ratatui-specific surface was
*config* (output namespace, native lib name, env-var names, version-probe fn,
search paths) plus a per-binding ergonomic-overrides data table. `rustbind`
lifts that config into a `BindConfig` and keeps the engine generic.

## Components

| Component | From | Role |
|---|---|---|
| `manifest-gen/` (Rust, syn) | `ratatui-ffi/codegen/src/main.rs` | parse a crate's `lib.rs` `extern "C"` surface → `bindings.json` (typed IR). Crate-agnostic: input lib.rs path is an arg; drop the ratatui-version scrape (keep `ffi_version` from Cargo.toml). |
| `Rustbind.Codegen/` (C#) | `Ratatui.cs/tools/Codegen/` | `bindings.json` + `BindConfig` → `Native.cs` DllImports. `Emitter`/`Ir`/`Naming`/`TypeMap`/`Parity` are already generic; `Overrides` becomes a per-binding table referenced by the config. |
| `BindConfig` | the 13 hardcoded ratatui strings in `Emitter.cs` | `{ namespace, libName, ffiDirEnvVar, ffiPathEnvVar, versionProbeFn, nativeSearchPaths, overridesPath, outPath }`. |

## The BindConfig surface (the entire ratatui-coupling, lifted)

```
namespace        → was "Ratatui.Interop"            (output ns of Native.cs)
libName          → was "ratatui_ffi"                (DllImport LibraryName)
ffiDirEnvVar     → was "RATATUI_FFI_DIR"            (runtime lib-dir override)
ffiPathEnvVar    → was "RATATUI_FFI_PATH"           (runtime lib-path override)
versionProbeFn   → was "RatatuiFfiVersion"          (load-time version self-check; optional)
nativeSearchPaths→ was native/ratatui_ffi/target/{debug,release}
overrides        → was Overrides.Table (ABI-preserving ergonomic marshal sugar; empty for fresh crates)
```

## Verbs

Two separate binaries — the Rust manifest extractor (syn, standalone cargo crate)
and the C# emitter (rk-registered so `rk run rustbind` resolves).

```sh
# 1) lib.rs → bindings.json  (Rust; run via cargo, syn stays out of any cdylib)
cargo run --manifest-path manifest-gen/Cargo.toml -- \
    --ffi-crate <crate-dir> [--upstream-dep <dep>] [--out <bindings.json>]

# 2) bindings.json + BindConfig → Native.cs (+ parity-report.txt + residue.txt)
#    dotnet is hook-blocked → always via rk:
rk run rustbind -- gen-cs --config <bindconfig.toml>
```

`--upstream-dep <dep>` (manifest) is the parametric pin that emits a `<dep>_version`
key into the IR (e.g. `--upstream-dep ratatui` → `"ratatui_version": "0.30"`). It is the
*entire* lift of the origin's hardcoded ratatui-version scrape — omit it for a crate
with no meaningful upstream pin and the field simply doesn't appear.

All I/O paths inside the BindConfig (`manifest_path`, `out_path`, `src_dir`,
`overrides_path`) resolve **relative to the config file's directory**, so a config
lives beside its consumer repo and uses repo-relative paths regardless of cwd.

### What lifted to config vs stayed generic

| Lifted to `BindConfig` (per-crate) | Stayed generic (the engine) |
|---|---|
| `namespace`, `lib_name`, `banner` | the syn parse + total/loud type mapper (`manifest-gen`) |
| `ffi_dir_env_var`, `ffi_path_env_var` | value/opaque struct fixpoint, enum/bitflag discriminant eval |
| `version_probe_fn` (optional), `native_search_subdir` | `TypeMap` (IrType → C#), `Naming` algorithm, `Parity`/`Residue` |
| `compound_words`, `name_aliases`, `compound_members` | the whole `Emitter` emit shape (resolver, structs, DllImports) |
| `overrides_path` → ergonomic marshal sugar (string/array/out) | the override *application* (ABI-preserving by construction) |

A fresh crate supplies empty naming lexicons + no overrides and gets naive
PascalCasing with a neutral default banner.

## Consumers (dogfood + roll-out)

1. **Ratatui.cs** — refactored to consume rustbind (proves generality on the origin crate; its `just gen` calls rustbind with a ratatui `BindConfig`). Regenerated `Native.cs` must be byte-identical to today's.
2. **orgmap** — `orgmap-ffi` (C-ABI over `identity_for_path`/`color_text_to_ansi256`/`WorkgroupIdentity`) → `Orgmap.cs`. Replaces three hand-rolled orgmap slices in babel (hud/world/project-metrics).
3. **future** — any org Rust crate that wants a C# face.

## Build

`rustbind` is rk-registered for the C# side; `manifest-gen` is a standalone cargo
crate (syn stays out of any published cdylib). Verification is build-only
(generate → `rk build` / `cargo build`), never run.
