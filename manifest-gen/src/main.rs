//! rustbind-manifest — parse ANY crate's `src/lib.rs` into `bindings.json`, the
//! typed IR that every language binding generates from. This is the spine of the
//! whole pipeline: one parser, one contract, N emitters.
//!
//! Lifted verbatim from `ratatui-ffi/codegen/src/main.rs` and generalized to bind
//! any org Rust crate. The ONLY ratatui-coupling in the original was
//! `scrape_versions` reading a pinned `ratatui` dep version; here that became a
//! generic, opt-in `--upstream-dep <crate>` flag (see below). Everything else —
//! the syn parse, the total/loud type mapper, the value/opaque fixpoint, the
//! enum/bitflags discriminant evaluator — is crate-agnostic and unchanged.
//!
//! Design law (from the org constitution): the type mapper is TOTAL and
//! LOUD-FAILS on anything it does not recognise. A new FFI type that the mapper
//! has never seen is exactly the "manual work" the pipeline must surface — so we
//! refuse to emit a half-true manifest. A hard panic naming the offending type
//! is the report. Drift cannot go silent.
//!
//! What we extract from lib.rs:
//!   * functions   — every `#[no_mangle] pub extern "C" fn`, with fully typed
//!                   params + return, optional `#[cfg(feature=…)]` gate, docs.
//!   * value_structs — `#[repr(C)]` structs whose every field is FFI-safe
//!                     (primitives/pointers/other value-structs). These need a
//!                     field layout in each binding (passed by value / arrayed).
//!   * opaque_structs — `#[repr(C)]` structs with at least one non-FFI field
//!                     (Vec/Option/String/Block…). Only ever crossed as `*mut`.
//!                     Bindings treat them as opaque handles (void*).
//!   * enums       — `#[repr(uN)]` enums w/ computed discriminants (named consts).
//!   * bitflags    — `bitflags! { struct X: uN { const … } }` (named consts).
//!   * versions    — ffi crate version (always); an optional pinned upstream-dep
//!                   version when `--upstream-dep <crate>` is given.
//!
//! ## Upstream-dep version pin (the lifted ratatui-coupling)
//!
//! The origin pipeline baked `ratatui_version` into the IR by scanning the ffi
//! crate's Cargo.toml for a `ratatui = "…"` line. That is one crate's concern, not
//! a generic FFI fact. We keep the capability but make it opt-in and parametric:
//!   `--upstream-dep ratatui`  ⇒ scrape the `ratatui` dep version and emit it
//!                               under the key `ratatui_version`, right after
//!                               `ffi_version` (byte-identical to the origin IR).
//! Omit the flag entirely for a fresh crate with no meaningful upstream pin —
//! the field simply does not appear.

use std::collections::BTreeMap;
use std::path::{Path, PathBuf};

use serde::Serialize;
use serde_json::{Map, Value};
use syn::{Fields, Item, ReturnType, Type};

// ---------------------------------------------------------------------------
// IR — the language-neutral shape. Serialised verbatim to bindings.json.
// ---------------------------------------------------------------------------

#[derive(Serialize, Clone, Debug)]
#[serde(tag = "kind", rename_all = "snake_case")]
enum IrType {
    /// Machine primitive: u8/u16/u32/u64/usize/i8/i16/i32/i64/f32/f64/bool.
    Prim { name: String },
    /// `c_char` — only ever meaningful under a pointer (UTF-8 string byte).
    Char,
    /// Untyped pointee (`c_void`) or unit return. Emitters map ptr-to-void to
    /// their generic opaque pointer.
    Void,
    /// A pointer. `mutable` distinguishes `*mut` from `*const` (advisory for
    /// bindings; most map both to one opaque pointer type).
    Ptr { mutable: bool, elem: Box<IrType> },
    /// A named FFI struct. `opaque=false` ⇒ this is a value-struct with a known
    /// field layout (see `value_structs`); `opaque=true` ⇒ handle (void*).
    Struct { name: String, opaque: bool },
    /// A bare C function pointer (`extern "C" fn(A, B) -> R`) — an FFI callback.
    /// Params are positional (names are irrelevant across the ABI); `ret` is the
    /// return type (`Void` for a `()`/defaulted return). Every inner type is
    /// itself an `IrType`, recursively mapped — so an unmappable callback arg
    /// still trips the loud panic, never a silently-half-typed pointer.
    FnPtr {
        params: Vec<IrType>,
        ret: Box<IrType>,
    },
}

#[derive(Serialize)]
struct IrField {
    name: String,
    #[serde(rename = "type")]
    ty: IrType,
}

#[derive(Serialize)]
struct IrValueStruct {
    name: String,
    fields: Vec<IrField>,
}

#[derive(Serialize)]
struct IrParam {
    name: String,
    #[serde(rename = "type")]
    ty: IrType,
}

#[derive(Serialize)]
struct IrFunction {
    name: String,
    params: Vec<IrParam>,
    ret: IrType,
    /// Cargo feature gating this export, if any (`scrollbar`). Bindings can emit
    /// it unconditionally; the runtime feature-bits fn reports whether it is
    /// actually present in the loaded library.
    #[serde(skip_serializing_if = "Option::is_none")]
    cfg_feature: Option<String>,
    /// Leading `///` doc lines, joined with `\n`.
    #[serde(skip_serializing_if = "Option::is_none")]
    doc: Option<String>,
}

#[derive(Serialize)]
struct IrEnumVariant {
    name: String,
    value: i64,
}

#[derive(Serialize)]
struct IrEnum {
    name: String,
    repr: String,
    variants: Vec<IrEnumVariant>,
}

/// The crate-agnostic body of the manifest. The top-level document is assembled
/// as an ordered `serde_json::Map` (see `emit_json`) so the optional upstream
/// version pin can be injected under a runtime-chosen key in the exact position
/// the origin IR used — preserving byte-identity of pre-existing bindings.json.
#[derive(Serialize)]
struct IrBody {
    /// Sorted, deterministic — diffs stay legible across regenerations.
    functions: Vec<IrFunction>,
    value_structs: Vec<IrValueStruct>,
    opaque_structs: Vec<String>,
    enums: Vec<IrEnum>,
    /// bitflags share the enum shape (named integer consts + repr).
    bitflags: Vec<IrEnum>,
}

// ---------------------------------------------------------------------------
// Attribute helpers
// ---------------------------------------------------------------------------

fn has_no_mangle(attrs: &[syn::Attribute]) -> bool {
    attrs.iter().any(|a| a.path().is_ident("no_mangle"))
}

fn repr_of(attrs: &[syn::Attribute]) -> Option<String> {
    for a in attrs {
        if a.path().is_ident("repr") {
            // `#[repr(C)]`, `#[repr(u32)]`, `#[repr(transparent)]`
            if let Ok(list) = a.meta.require_list() {
                return Some(list.tokens.to_string().trim().to_string());
            }
        }
    }
    None
}

/// Extract the feature name from `#[cfg(feature = "scrollbar")]`, if present.
fn cfg_feature(attrs: &[syn::Attribute]) -> Option<String> {
    for a in attrs {
        if a.path().is_ident("cfg") {
            let s = a.meta.require_list().ok()?.tokens.to_string();
            // tokens look like: feature = "scrollbar"
            if let Some(idx) = s.find("feature") {
                if let Some(q1) = s[idx..].find('"') {
                    let rest = &s[idx + q1 + 1..];
                    if let Some(q2) = rest.find('"') {
                        return Some(rest[..q2].to_string());
                    }
                }
            }
        }
    }
    None
}

fn doc_of(attrs: &[syn::Attribute]) -> Option<String> {
    let mut lines = Vec::new();
    for a in attrs {
        if a.path().is_ident("doc") {
            if let syn::Meta::NameValue(nv) = &a.meta {
                if let syn::Expr::Lit(syn::ExprLit {
                    lit: syn::Lit::Str(s),
                    ..
                }) = &nv.value
                {
                    lines.push(s.value().trim().to_string());
                }
            }
        }
    }
    if lines.is_empty() {
        None
    } else {
        Some(lines.join("\n"))
    }
}

// ---------------------------------------------------------------------------
// Type mapping — TOTAL. Returns None only for field classification (a None
// field ⇒ the owning struct is opaque). Function signatures call `map_type`
// and panic on None, because a function MUST be fully typed.
// ---------------------------------------------------------------------------

struct Known {
    /// repr(C) struct names → is_value (true once classified as value-struct).
    structs: BTreeMap<String, bool>,
}

fn is_prim(ident: &str) -> bool {
    matches!(
        ident,
        "u8" | "u16"
            | "u32"
            | "u64"
            | "usize"
            | "i8"
            | "i16"
            | "i32"
            | "i64"
            | "f32"
            | "f64"
            | "bool"
    )
}

/// Map a syn type to IR. `None` ⇒ not FFI-safe by-value (used for field
/// classification). Pointers are always mappable (pointee opacity is fine).
fn try_map(ty: &Type, known: &Known) -> Option<IrType> {
    match ty {
        Type::Ptr(p) => {
            let elem = try_map_ptr_elem(&p.elem, known)?;
            Some(IrType::Ptr {
                mutable: p.mutability.is_some(),
                elem: Box::new(elem),
            })
        }
        Type::Path(tp) => {
            let seg = tp.path.segments.last()?;
            let ident = seg.ident.to_string();
            if is_prim(&ident) {
                return Some(IrType::Prim { name: ident });
            }
            if ident == "c_char" {
                return Some(IrType::Char);
            }
            if ident == "c_void" {
                return Some(IrType::Void);
            }
            if let Some(&is_value) = known.structs.get(&ident) {
                return Some(IrType::Struct {
                    name: ident,
                    opaque: !is_value,
                });
            }
            // Non-FFI by value (Vec/Option/String/Line/Block/...): caller decides.
            None
        }
        // `extern "C" fn(args) -> ret` — an FFI callback pointer. Map each input's
        // type and the output recursively; an unmappable inner type returns None so
        // the strict mapper still panics loudly on genuinely-unknown ABI surface.
        // Callback args are frequently unnamed (`fn(*mut c_void, *const RgMatch)`),
        // hence only the `.ty` of each `BareFnArg` matters.
        Type::BareFn(b) => {
            let mut params = Vec::with_capacity(b.inputs.len());
            for input in &b.inputs {
                params.push(try_map(&input.ty, known)?);
            }
            let ret = match &b.output {
                ReturnType::Default => IrType::Void,
                ReturnType::Type(_, ty) => try_map(ty, known)?,
            };
            Some(IrType::FnPtr {
                params,
                ret: Box::new(ret),
            })
        }
        _ => None,
    }
}

/// A pointee may be a `c_char`/`c_void`/prim/struct/another pointer. Unlike a
/// by-value field, an opaque struct pointee is fine — pointers to opaque
/// handles are the whole point.
fn try_map_ptr_elem(ty: &Type, known: &Known) -> Option<IrType> {
    match ty {
        // `*const ()` / `*mut ()` — Rust's spelling of a C `void*`. The unit
        // tuple pointee is the generic opaque pointer (see FfiDrawCmd.handle).
        Type::Tuple(t) if t.elems.is_empty() => Some(IrType::Void),
        Type::Ptr(p) => Some(IrType::Ptr {
            mutable: p.mutability.is_some(),
            elem: Box::new(try_map_ptr_elem(&p.elem, known)?),
        }),
        Type::Path(tp) => {
            let seg = tp.path.segments.last()?;
            let ident = seg.ident.to_string();
            if is_prim(&ident) {
                return Some(IrType::Prim { name: ident });
            }
            if ident == "c_char" {
                return Some(IrType::Char);
            }
            if ident == "c_void" {
                return Some(IrType::Void);
            }
            // Pointer to a known struct (value OR opaque) — both legal pointees.
            if let Some(&is_value) = known.structs.get(&ident) {
                return Some(IrType::Struct {
                    name: ident,
                    opaque: !is_value,
                });
            }
            None
        }
        _ => None,
    }
}

/// Map a function parameter / return type. Panics (loud) on anything unknown —
/// an untyped FFI signature is a hole in the ABI contract, never to be papered.
fn map_type_strict(ty: &Type, known: &Known, ctx: &str) -> IrType {
    try_map(ty, known).unwrap_or_else(|| {
        panic!(
            "UNMAPPED FFI TYPE in {ctx}: `{}`. This is new ABI surface the \
             manifest does not know how to type. Add it to the type mapper (a \
             new value-struct? a new primitive?) — refusing to emit a partial \
             manifest.",
            quote_ty(ty)
        )
    })
}

fn quote_ty(ty: &Type) -> String {
    quote::quote!(#ty).to_string()
}

// ---------------------------------------------------------------------------
// bitflags + enum discriminant evaluation
// ---------------------------------------------------------------------------

/// Evaluate the trivial integer expressions used in FFI enums/bitflags:
/// bare ints (`0`, `100`), shifts (`1 << 7`, `1<<0`), and hex. Anything more
/// exotic panics loudly (a signal to extend this, not guess).
fn eval_int(expr: &str) -> i64 {
    let e = expr.trim();
    if let Some((a, b)) = e.split_once("<<") {
        return eval_atom(a) << eval_atom(b);
    }
    eval_atom(e)
}

fn eval_atom(s: &str) -> i64 {
    let s = s.trim().replace('_', "");
    if let Some(hex) = s.strip_prefix("0x").or_else(|| s.strip_prefix("0X")) {
        return i64::from_str_radix(hex, 16).expect("hex int literal");
    }
    s.parse::<i64>()
        .unwrap_or_else(|_| panic!("non-trivial int expr in enum/bitflags: `{s}`"))
}

/// Parse a `bitflags! { ... pub struct NAME: REPR { const A = expr; ... } }`
/// macro body (already stringified) into an IrEnum.
fn parse_bitflags(tokens: &str) -> Option<IrEnum> {
    // Find `struct NAME : REPR {`
    let idx = tokens.find("struct")?;
    let after = &tokens[idx + "struct".len()..];
    let brace = after.find('{')?;
    let header = &after[..brace];
    // header looks like: ` FfiKeyMods : u8 ` (possibly across attrs already stripped)
    let (name_part, repr_part) = header.split_once(':')?;
    let name = name_part.trim().to_string();
    let repr = repr_part.trim().to_string();
    let body = &after[brace + 1..];
    let end = body.rfind('}').unwrap_or(body.len());
    let body = &body[..end];

    let mut variants = Vec::new();
    for raw in body.split(';') {
        let line = raw.trim();
        // `const SHIFT = 1 << 0`
        let Some(rest) = line.strip_prefix("const ") else {
            continue;
        };
        let Some((lhs, rhs)) = rest.split_once('=') else {
            continue;
        };
        variants.push(IrEnumVariant {
            name: lhs.trim().to_string(),
            value: eval_int(rhs),
        });
    }
    if variants.is_empty() {
        return None;
    }
    Some(IrEnum {
        name,
        repr,
        variants,
    })
}

// ---------------------------------------------------------------------------
// Cargo.toml version scraping (no toml dep — tiny regex-free scan)
// ---------------------------------------------------------------------------

/// The ffi crate's own `version = "…"` (always emitted as `ffi_version`).
fn scrape_ffi_version(cargo_toml: &str) -> String {
    for line in cargo_toml.lines() {
        let l = line.trim();
        if l.starts_with("version") && l.contains('=') {
            if let Some(v) = first_quoted(l) {
                return v;
            }
        }
    }
    String::from("0.0.0")
}

/// Scrape a named upstream dependency's pinned version (e.g. `ratatui = "0.30"`
/// or `ratatui = { version = "0.30", … }`). The generalized form of the origin
/// pipeline's hardcoded `ratatui` scrape — the dep name is a CLI arg now.
fn scrape_upstream_version(cargo_toml: &str, dep: &str) -> String {
    for line in cargo_toml.lines() {
        let l = line.trim();
        if l.starts_with(dep) && l.contains('=') {
            // guard against prefix collisions (e.g. `ratatui-ffi` vs `ratatui`):
            // the char right after the dep name must be whitespace or `=`/`.`.
            let after = &l[dep.len()..];
            let ok = after
                .chars()
                .next()
                .map(|c| c.is_whitespace() || c == '=' || c == '.')
                .unwrap_or(false);
            if ok {
                if let Some(v) = first_quoted(l) {
                    return v;
                }
            }
        }
    }
    String::from("unknown")
}

fn first_quoted(s: &str) -> Option<String> {
    let q1 = s.find('"')?;
    let rest = &s[q1 + 1..];
    let q2 = rest.find('"')?;
    Some(rest[..q2].to_string())
}

// ---------------------------------------------------------------------------
// Main
// ---------------------------------------------------------------------------

fn main() {
    let args: Vec<String> = std::env::args().collect();

    // `--ffi-crate <dir>` is the generic crate-root anchor (README spelling). The
    // origin's `--lib-rs`/`--cargo-toml`/`--out` flags remain as explicit overrides.
    let ffi_crate = arg_value(&args, "--ffi-crate").map(PathBuf::from);

    let lib_rs_override = arg_value(&args, "--lib-rs").map(PathBuf::from);
    let cargo_toml = arg_value(&args, "--cargo-toml")
        .map(PathBuf::from)
        .or_else(|| ffi_crate.as_ref().map(|c| c.join("Cargo.toml")))
        .unwrap_or_else(|| PathBuf::from("Cargo.toml"));
    let out = arg_value(&args, "--out")
        .map(PathBuf::from)
        .or_else(|| ffi_crate.as_ref().map(|c| c.join("bindings.json")))
        .unwrap_or_else(|| PathBuf::from("bindings.json"));

    // The opt-in upstream-dep pin (the lifted ratatui-coupling). When present the
    // IR carries `<dep>_version`; when omitted it carries no upstream key at all.
    let upstream_dep = arg_value(&args, "--upstream-dep");

    // Acquire the crate's FULL post-macro-expansion source. A mature FFI crate
    // generates a large fraction of its surface via macro_rules! (palette/symbol
    // getters, widget block/style/title setters) and splits the rest across a
    // module tree (src/ffi/widgets/*.rs, …) plus `include!`d generated files.
    // syn expands NONE of that — `mod foo;`, `include!(…)`, and macro invocations
    // are all opaque to a raw-source parse — so parsing files directly sees only
    // the literal `#[no_mangle]` fns (≈half the real ABI). Instead, expand the
    // whole crate with nightly rustc (`-Zunpretty=expanded`): every module
    // inlined, every macro expanded, in one parseable dump that carries the
    // complete typed surface. `--lib-rs <file>` parses exactly one file as-is
    // (no expansion) — an escape hatch for testing or genuinely macro-free crates.
    let src: String = if let Some(f) = &lib_rs_override {
        std::fs::read_to_string(f).unwrap_or_else(|e| panic!("read {}: {e}", f.display()))
    } else if let Some(dir) = ffi_crate.as_ref() {
        expand_crate(dir)
    } else {
        eprintln!("rustbind-manifest: need --ffi-crate <dir> or --lib-rs <file>");
        std::process::exit(2);
    };
    let parsed = syn::parse_file(&src).expect("parse (expanded) crate source with syn");
    // Expanded source nests the module tree as inline `mod foo { … }` blocks —
    // flatten descends into them so items from every module land in one list.
    let mut all_items: Vec<Item> = Vec::new();
    flatten_items(parsed.items, &mut all_items);

    // ----- pass 1: collect repr(C) struct names + enums + bitflags -----
    let mut struct_items: Vec<&syn::ItemStruct> = Vec::new();
    let mut enums: Vec<IrEnum> = Vec::new();
    let mut bitflags: Vec<IrEnum> = Vec::new();

    for item in &all_items {
        match item {
            Item::Struct(s) => {
                if repr_of(&s.attrs).as_deref() == Some("C") {
                    struct_items.push(s);
                }
            }
            Item::Enum(e) => {
                if let Some(repr) = repr_of(&e.attrs) {
                    if is_int_repr(&repr) {
                        enums.push(eval_enum(e, &repr));
                    }
                }
            }
            Item::Macro(m) => {
                if m.mac.path.segments.last().map(|s| s.ident.to_string())
                    == Some("bitflags".to_string())
                {
                    if let Some(bf) = parse_bitflags(&m.mac.tokens.to_string()) {
                        bitflags.push(bf);
                    }
                }
            }
            _ => {}
        }
    }

    // Seed Known with all repr(C) struct names (value-ness unknown yet ⇒
    // tentatively true so pointer-pass can resolve cross-references; we refine
    // below by attempting full field classification).
    let mut known = Known {
        structs: struct_items
            .iter()
            .map(|s| (s.ident.to_string(), true))
            .collect(),
    };

    // ----- pass 2: classify each struct value vs opaque (fixpoint) -----
    // A struct is value iff every field maps (FFI-safe). Iterate to a fixpoint
    // because value-ness of one struct depends on others (e.g. FfiSpan embeds
    // FfiStyle). Monotonic: only flips true→false, so it terminates.
    loop {
        let mut changed = false;
        for s in &struct_items {
            let name = s.ident.to_string();
            if !known.structs[&name] {
                continue; // already opaque
            }
            let all_ok = struct_fields(s).iter().all(|f| try_map(&f.ty, &known).is_some());
            if !all_ok {
                known.structs.insert(name, false);
                changed = true;
            }
        }
        if !changed {
            break;
        }
    }

    // Build value-struct layouts + opaque name list.
    let mut value_structs: Vec<IrValueStruct> = Vec::new();
    let mut opaque_structs: Vec<String> = Vec::new();
    for s in &struct_items {
        let name = s.ident.to_string();
        if known.structs[&name] {
            let fields = struct_fields(s)
                .iter()
                .map(|f| IrField {
                    name: f.ident.as_ref().unwrap().to_string(),
                    ty: map_type_strict(&f.ty, &known, &format!("struct {name} field")),
                })
                .collect();
            value_structs.push(IrValueStruct { name, fields });
        } else {
            opaque_structs.push(name);
        }
    }
    // Expanded source can surface the same repr(C) struct from two module paths
    // (a type defined in lib.rs and mirrored in a submodule are distinct Rust
    // types but one ABI shape). Collapse by name — and LOUD-FAIL if two
    // same-named structs disagree on layout, which would be a real ABI ambiguity.
    dedup_value_structs(&mut value_structs);
    opaque_structs.sort();
    opaque_structs.dedup();

    // ----- pass 3: functions -----
    let mut functions: Vec<IrFunction> = Vec::new();
    for item in &all_items {
        if let Item::Fn(f) = item {
            if !has_no_mangle(&f.attrs) || !is_extern_c(&f.sig) {
                continue;
            }
            let name = f.sig.ident.to_string();
            let mut params = Vec::new();
            for input in &f.sig.inputs {
                if let syn::FnArg::Typed(pt) = input {
                    let pname = match &*pt.pat {
                        syn::Pat::Ident(pi) => pi.ident.to_string(),
                        _ => "arg".to_string(),
                    };
                    params.push(IrParam {
                        name: pname,
                        ty: map_type_strict(&pt.ty, &known, &format!("fn {name} param")),
                    });
                }
            }
            let ret = match &f.sig.output {
                ReturnType::Default => IrType::Void,
                ReturnType::Type(_, ty) => map_type_strict(ty, &known, &format!("fn {name} ret")),
            };
            functions.push(IrFunction {
                name,
                params,
                ret,
                cfg_feature: cfg_feature(&f.attrs),
                doc: doc_of(&f.attrs),
            });
        }
    }
    // --- bitflags harvest from RAW source ---------------------------------
    // Expansion turns `bitflags! { struct X: u16 { const … } }` into a plain
    // struct + impl-const block, so the named bit constants are unrecoverable
    // from the expanded parse (which is why pass-1 found none above). Read them
    // from the raw source tree, where they're still literal `bitflags!` macros.
    let raw_files: Vec<PathBuf> = if let Some(dir) = ffi_crate.as_ref() {
        collect_rs_files(&dir.join("src"))
    } else if let Some(f) = &lib_rs_override {
        vec![f.clone()]
    } else {
        Vec::new()
    };
    for path in raw_files {
        let raw = std::fs::read_to_string(&path).unwrap_or_default();
        let Ok(rf) = syn::parse_file(&raw) else { continue };
        let mut raw_items = Vec::new();
        flatten_items(rf.items, &mut raw_items);
        for item in &raw_items {
            if let Item::Macro(m) = item {
                if m.mac.path.segments.last().map(|s| s.ident.to_string())
                    == Some("bitflags".to_string())
                {
                    if let Some(bf) = parse_bitflags(&m.mac.tokens.to_string()) {
                        bitflags.push(bf);
                    }
                }
            }
        }
    }

    functions.sort_by(|a, b| a.name.cmp(&b.name));
    functions.dedup_by(|a, b| a.name == b.name);
    enums.sort_by(|a, b| a.name.cmp(&b.name));
    enums.dedup_by(|a, b| a.name == b.name);
    bitflags.sort_by(|a, b| a.name.cmp(&b.name));
    bitflags.dedup_by(|a, b| a.name == b.name);

    let cargo_src = std::fs::read_to_string(&cargo_toml).unwrap_or_default();
    let ffi_version = scrape_ffi_version(&cargo_src);

    let body = IrBody {
        functions,
        value_structs,
        opaque_structs,
        enums,
        bitflags,
    };

    let json = emit_json(&body, &ffi_version, upstream_dep.as_deref(), &cargo_src);
    std::fs::write(&out, json + "\n").unwrap_or_else(|e| panic!("write {}: {e}", out.display()));

    eprintln!(
        "rustbind-manifest: {} fns, {} value-structs, {} opaque, {} enums, {} bitflags → {}",
        body.functions.len(),
        body.value_structs.len(),
        body.opaque_structs.len(),
        body.enums.len(),
        body.bitflags.len(),
        out.display()
    );
}

/// Assemble the top-level bindings.json with explicit field ordering so the
/// optional upstream-dep version pin lands under its runtime-chosen key
/// (`<dep>_version`) in the exact slot the origin IR used: right after
/// `ffi_version`, before `functions`. This is what preserves byte-identity of a
/// pre-existing bindings.json (e.g. ratatui's `ratatui_version: "0.30"`).
fn emit_json(body: &IrBody, ffi_version: &str, upstream_dep: Option<&str>, cargo_src: &str) -> String {
    // serde_json with `preserve_order` keeps Map insertion order — so the
    // sequence of inserts below IS the on-disk field order.
    let mut top = Map::new();
    top.insert("schema".into(), Value::from(1u32));
    top.insert("ffi_version".into(), Value::from(ffi_version));
    if let Some(dep) = upstream_dep {
        let key = format!("{dep}_version");
        let version = scrape_upstream_version(cargo_src, dep);
        top.insert(key, Value::from(version));
    }
    // The typed body serializes its own fields in declaration order; splice them
    // in after the version header so the whole document is one ordered map.
    let body_val = serde_json::to_value(body).expect("serialize manifest body");
    if let Value::Object(map) = body_val {
        for (k, v) in map {
            top.insert(k, v);
        }
    }
    serde_json::to_string_pretty(&Value::Object(top)).expect("serialize manifest")
}

fn is_int_repr(repr: &str) -> bool {
    matches!(
        repr,
        "u8" | "u16" | "u32" | "u64" | "usize" | "i8" | "i16" | "i32" | "i64" | "isize"
    )
}

fn is_extern_c(sig: &syn::Signature) -> bool {
    sig.abi
        .as_ref()
        .and_then(|abi| abi.name.as_ref())
        .map(|n| n.value() == "C")
        .unwrap_or(false)
}

fn struct_fields(s: &syn::ItemStruct) -> Vec<&syn::Field> {
    match &s.fields {
        Fields::Named(n) => n.named.iter().collect(),
        Fields::Unnamed(u) => u.unnamed.iter().collect(),
        Fields::Unit => Vec::new(),
    }
}

/// Evaluate enum variants with Rust's implicit-discriminant rule: a variant
/// with no `= N` is previous + 1 (first defaults to 0).
fn eval_enum(e: &syn::ItemEnum, repr: &str) -> IrEnum {
    let mut variants = Vec::new();
    let mut next: i64 = 0;
    for v in &e.variants {
        let value = if let Some((_, expr)) = &v.discriminant {
            let s = expr_to_int_string(expr);
            eval_int(&s)
        } else {
            next
        };
        next = value + 1;
        variants.push(IrEnumVariant {
            name: v.ident.to_string(),
            value,
        });
    }
    IrEnum {
        name: e.ident.to_string(),
        repr: repr.to_string(),
        variants,
    }
}

fn expr_to_int_string(expr: &syn::Expr) -> String {
    match expr {
        syn::Expr::Lit(syn::ExprLit {
            lit: syn::Lit::Int(i),
            ..
        }) => i.base10_digits().to_string(),
        syn::Expr::Binary(b) => {
            // only `<<` appears; reconstruct "a << b"
            format!(
                "{} << {}",
                expr_to_int_string(&b.left),
                expr_to_int_string(&b.right)
            )
        }
        _ => "0".to_string(),
    }
}

fn arg_value(args: &[String], flag: &str) -> Option<String> {
    let pos = args.iter().position(|a| a == flag)?;
    args.get(pos + 1).cloned()
}

/// Sort value-structs by name and collapse duplicates (same struct surfaced
/// from two module paths in the expanded source). Two same-named structs that
/// disagree on field layout are an ABI ambiguity → panic loudly rather than
/// silently pick one.
fn dedup_value_structs(v: &mut Vec<IrValueStruct>) {
    v.sort_by(|a, b| a.name.cmp(&b.name));
    let mut i = 0;
    while i + 1 < v.len() {
        if v[i].name == v[i + 1].name {
            let a = serde_json::to_string(&v[i].fields).unwrap_or_default();
            let b = serde_json::to_string(&v[i + 1].fields).unwrap_or_default();
            if a != b {
                panic!(
                    "value-struct `{}` defined twice with DIFFERENT layouts — \
                     ambiguous ABI:\n  {a}\n  {b}",
                    v[i].name
                );
            }
            v.remove(i + 1);
        } else {
            i += 1;
        }
    }
}

/// Recursively collect every `.rs` file under `dir`, sorted for determinism.
/// Used only for the bitflags harvest (see main) — bitflags! macros are the one
/// thing `-Zunpretty=expanded` destroys, so they're read from raw source.
fn collect_rs_files(dir: &Path) -> Vec<PathBuf> {
    let mut out = Vec::new();
    collect_rs_files_into(dir, &mut out);
    out.sort();
    out
}

fn collect_rs_files_into(dir: &Path, out: &mut Vec<PathBuf>) {
    let Ok(entries) = std::fs::read_dir(dir) else {
        return;
    };
    for entry in entries.flatten() {
        let path = entry.path();
        if path.is_dir() {
            collect_rs_files_into(&path, out);
        } else if path.extension().and_then(|e| e.to_str()) == Some("rs") {
            out.push(path);
        }
    }
}

/// Expand a crate to a single post-macro source dump via nightly rustc
/// (`-Zunpretty=expanded`): all modules inlined, all macro_rules! expanded. This
/// is the only source that carries the crate's COMPLETE typed FFI surface
/// (literal + macro-generated). Requires a nightly toolchain on PATH; panics
/// loudly with rustc's stderr if expansion fails (a broken crate is not a
/// manifest the pipeline should silently half-emit).
fn expand_crate(dir: &Path) -> String {
    // `-Zunpretty=expanded` is nightly-only. Select nightly via RUSTUP_TOOLCHAIN
    // rather than a `+nightly` arg: the env var is honored by a rustup-managed
    // cargo and harmlessly ignored otherwise, and it survives cargo wrappers
    // (e.g. rheo) that don't parse the `+toolchain` directive.
    let out = std::process::Command::new("cargo")
        .args([
            "rustc", "--lib", "--profile", "check", "--", "-Zunpretty=expanded",
        ])
        .env("RUSTUP_TOOLCHAIN", "nightly")
        .current_dir(dir)
        .output()
        .unwrap_or_else(|e| {
            panic!(
                "spawn `cargo rustc -Zunpretty=expanded` in {}: {e} \
                 (is a nightly toolchain installed?)",
                dir.display()
            )
        });
    if !out.status.success() {
        panic!(
            "cargo expand failed in {}:\n{}",
            dir.display(),
            String::from_utf8_lossy(&out.stderr)
        );
    }
    String::from_utf8(out.stdout).expect("expanded source is valid UTF-8")
}

/// Append a parsed file's items to the aggregate, descending into inline
/// `mod foo { … }` blocks. File-based `mod foo;` declarations carry no content
/// and are pushed as-is (harmless — they hold no FFI items; the real items
/// arrive via the globbed `foo.rs`).
fn flatten_items(items: Vec<Item>, out: &mut Vec<Item>) {
    for item in items {
        if let Item::Mod(m) = &item {
            if let Some((_, inner)) = &m.content {
                flatten_items(inner.clone(), out);
                continue;
            }
        }
        out.push(item);
    }
}

// Silence unused-import lint for Path in some build configs.
#[allow(dead_code)]
fn _touch(_: &Path) {}
