namespace Rustbind;

/// <summary>
/// Total IrType -> C# P/Invoke type mapper, implementing the C# column of the
/// CODEGEN.md mapping table. The pointer policy is uniform: every pointer crosses
/// the boundary as <c>IntPtr</c>; value-structs pass by value as the generated
/// struct type; opaque structs only ever appear under a pointer.
///
/// Fully crate-agnostic. The (formerly co-located) ABI-preserving ergonomic-override
/// table is NOT here anymore — it is per-consumer data loaded from the BindConfig's
/// overrides file (<see cref="Overrides"/>) and threaded into <see cref="Emitter"/>.
/// This mapper is pure, static, and total over the IR type set.
/// </summary>
internal static class TypeMap
{
    /// <summary>Maps a primitive IR name to its C# keyword. Total over the prim set in CODEGEN.md.</summary>
    internal static string Prim(string name) => name switch
    {
        "u8" => "byte",
        "u16" => "ushort",
        "u32" => "uint",
        "u64" => "ulong",
        "usize" => "UIntPtr",
        "i8" => "sbyte",
        "i16" => "short",
        "i32" => "int",
        "i64" => "long",
        "f32" => "float",
        "f64" => "double",
        "bool" => "bool",
        _ => throw new InvalidOperationException($"TypeMap.Prim: unknown primitive '{name}'"),
    };

    /// <summary>
    /// Default mapping of any IrType to its C# interop type, per the CODEGEN.md table.
    /// THROWS on any kind outside {prim, char, void, ptr, struct} — the mapper is total
    /// and refuses to guess, per the contract.
    /// </summary>
    internal static string Map(IrType t) => t.Kind switch
    {
        "prim" => Prim(t.Name ?? throw new InvalidOperationException("prim IrType missing name")),
        // c_char only ever appears as a pointee; as a bare scalar it is a UTF-8 byte.
        "char" => "byte",
        "void" => "void",
        // Uniform pointer policy: every pointer is IntPtr regardless of pointee.
        "ptr" => "IntPtr",
        // Value-struct by value -> the generated struct type; opaque -> only via ptr (IntPtr).
        "struct" => t.Opaque ? "IntPtr" : (t.Name ?? throw new InvalidOperationException("struct IrType missing name")),
        // FFI callback -> NativeAOT-clean unmanaged function pointer. C#'s
        // delegate*<…> spelling puts the RETURN type last, so we append Ret after
        // every param. `void` return is spelled `void`. This is what the org's
        // NativeAOT + in-proc Rust-plugin stack wants: no delegate marshalling, no
        // GC pin — a raw cdecl code pointer that passes straight to the native side.
        "fn_ptr" => FnPtr(t),
        _ => throw new InvalidOperationException($"TypeMap.Map: unhandled IrType kind '{t.Kind}'"),
    };

    /// <summary>
    /// Emits an unmanaged cdecl function-pointer type
    /// <c>delegate* unmanaged[Cdecl]&lt;TArg1, …, TRet&gt;</c> — the C# convention
    /// is return-type-last, so the IR <c>ret</c> is appended after every <c>param</c>.
    /// Recurses through <see cref="Map"/> for each component, so a fn pointer can
    /// itself carry struct/pointer/nested-fn-pointer args.
    /// </summary>
    private static string FnPtr(IrType t)
    {
        var args = (t.Params ?? []).Select(Map);
        var ret = Map(t.Ret ?? throw new InvalidOperationException("fn_ptr IrType missing ret"));
        return $"delegate* unmanaged[Cdecl]<{string.Join(", ", args.Append(ret))}>";
    }

    /// <summary>True iff the IR return/scalar is a <c>bool</c> needing <c>[MarshalAs(I1)]</c>.</summary>
    internal static bool IsBool(IrType t) => t.Kind == "prim" && t.Name == "bool";
}
