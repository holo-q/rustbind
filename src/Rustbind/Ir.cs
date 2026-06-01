using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rustbind;

// Typed model for bindings.json (schema 1). This is the language-neutral IR the
// whole codegen pipeline shares; the C# emitter (Emitter.cs) walks it. Field order
// in IrValueStruct is the C memory layout and is preserved verbatim.
//
// Crate-agnostic: the only schema knob that varies per-crate is the OPTIONAL upstream
// version pin, which the manifest emits under a dynamic `<dep>_version` key (e.g.
// `ratatui_version`). We capture those via [JsonExtensionData] (Extras) and surface
// them as labelled `<dep>=<ver>` strings to the banner — no hardcoded "ratatui".

/// <summary>Top-level manifest document. Deserialized straight from bindings.json.</summary>
internal sealed class Manifest
{
    [JsonPropertyName("schema")] public int Schema { get; init; }
    [JsonPropertyName("ffi_version")] public string FfiVersion { get; init; } = "";
    [JsonPropertyName("functions")] public List<IrFunction> Functions { get; init; } = [];
    [JsonPropertyName("value_structs")] public List<IrValueStruct> ValueStructs { get; init; } = [];
    [JsonPropertyName("opaque_structs")] public List<string> OpaqueStructs { get; init; } = [];
    [JsonPropertyName("enums")] public List<IrEnum> Enums { get; init; } = [];
    [JsonPropertyName("bitflags")] public List<IrEnum> Bitflags { get; init; } = [];

    /// <summary>
    /// Any keys not in the fixed schema — in practice the optional upstream-dep version
    /// pin(s) keyed `<dep>_version` (e.g. `ratatui_version`). Captured generically so the
    /// IR model carries no crate-specific field. <see cref="UpstreamVersions"/> projects
    /// these into the banner-friendly `<dep>=<ver>` form.
    /// </summary>
    [JsonExtensionData] public Dictionary<string, JsonElement> Extras { get; init; } = [];

    /// <summary>
    /// The upstream-dep version pins as ordered <c>(dep, version)</c> pairs, derived from
    /// every `*_version` extra key by stripping the `_version` suffix. For ratatui this
    /// yields <c>("ratatui", "0.30")</c> → banner segment "ratatui=0.30".
    /// </summary>
    internal IEnumerable<(string Dep, string Version)> UpstreamVersions =>
        Extras.Where(kv => kv.Key.EndsWith("_version", StringComparison.Ordinal)
                           && kv.Value.ValueKind == JsonValueKind.String)
              .Select(kv => (kv.Key[..^"_version".Length], kv.Value.GetString() ?? ""));

    private static readonly JsonSerializerOptions OPTS = new()
    {
        PropertyNameCaseInsensitive = false,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    internal static Manifest Load(string path)
    {
        using var fs = File.OpenRead(path);
        return JsonSerializer.Deserialize<Manifest>(fs, OPTS)
            ?? throw new InvalidOperationException($"manifest at {path} deserialized to null");
    }
}

internal sealed class IrFunction
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("params")] public List<IrParam> Params { get; init; } = [];
    [JsonPropertyName("ret")] public IrType Ret { get; init; } = new();
    [JsonPropertyName("cfg_feature")] public string? CfgFeature { get; init; }
    [JsonPropertyName("doc")] public string? Doc { get; init; }
}

internal sealed class IrParam
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("type")] public IrType Type { get; init; } = new();
}

internal sealed class IrValueStruct
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("fields")] public List<IrField> Fields { get; init; } = [];
}

internal sealed class IrField
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("type")] public IrType Type { get; init; } = new();
}

internal sealed class IrEnum
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("repr")] public string Repr { get; init; } = "u32";
    [JsonPropertyName("variants")] public List<IrVariant> Variants { get; init; } = [];
}

internal sealed class IrVariant
{
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("value")] public long Value { get; init; }
}

/// <summary>
/// Tagged union on <see cref="Kind"/>: prim | char | void | ptr | struct | fn_ptr.
/// Mirrors the IrType encoding documented in CODEGEN.md.
/// </summary>
internal sealed class IrType
{
    [JsonPropertyName("kind")] public string Kind { get; init; } = "void";
    [JsonPropertyName("name")] public string? Name { get; init; }       // prim name OR struct name
    [JsonPropertyName("mutable")] public bool Mutable { get; init; }    // ptr
    [JsonPropertyName("opaque")] public bool Opaque { get; init; }      // struct
    [JsonPropertyName("elem")] public IrType? Elem { get; init; }       // ptr pointee
    [JsonPropertyName("params")] public List<IrType>? Params { get; init; } // fn_ptr arg types (positional)
    [JsonPropertyName("ret")] public IrType? Ret { get; init; }         // fn_ptr return type
}
