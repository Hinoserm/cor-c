#nullable enable
using Corsac.Lang.Ir;

namespace Corsac.Lang.Lower;

using Type = Corsac.Lang.Type;

/// <summary>
/// WHAT AN ENUM VALUE IS CALLED.
///
/// .NET answers `Colour.Green.ToString()` out of the type's metadata, and
/// there is no metadata here: an enum is a four-byte number with a symbol
/// beside it, and by the time a program runs the names have gone. So the code
/// generator writes them down -- one table per enum a program ever renders,
/// the names in one table and their values in another, both read-only
/// metadata (DescriptorLayout) the runtime reads in place.
///
/// TWO TABLES RATHER THAN ONE BLOB: `Runtime.EnumName` walks them by index
/// (Runtime.EnumNameAt, EnumValueAt), and `Enum.GetNames` and `GetValues`
/// copy one into a fresh array. The names are the same interned literals the
/// program's own strings are, each a relative reference, so a table costs four
/// bytes per member and nothing at all for the text -- and no loader writes
/// it, in an image that moves.
///
/// ON DEMAND: a table exists only for an enum something actually asks the name
/// of. The shipped libraries declare twenty-seven enums between them and a
/// program that prints none of them carries none of the tables.
///
/// IN VALUE ORDER, which is the order .NET reports an enum's members in, and
/// what lets a `[Flags]` value be taken apart largest member first.
/// </summary>
public sealed partial class Lowering
{
    private readonly Dictionary<string, string> _enumNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _enumValues = new(StringComparer.Ordinal);

    /// <summary>
    /// An enum's members in value order, which is the order .NET reports them
    /// in. A STABLE sort, so that two members which alias one value -- C#
    /// allows it -- stay in the order they were written and the name the
    /// table answers with does not depend on how the sort happened to run.
    /// AN UNSIGNED ENUM'S ORDER IS ITS NUMBERS' (.NET sorts by the unsigned
    /// value): a `: ulong` enum's 0xF000000000000000, a negative long, came
    /// before its 1.
    /// </summary>
    private static List<KeyValuePair<string, long>> EnumMembers(TypeSymbol e)
        => e.EnumUnderlying is Prim.U8 or Prim.U16 or Prim.U32 or Prim.U64
            ? e.EnumValues.OrderBy(m => unchecked((ulong)m.Value)).ToList()
            : e.EnumValues.OrderBy(m => m.Value).ToList();

    /// <summary>The table of an enum's member names, in value order.</summary>
    private string EnumNamesTable(TypeSymbol e)
    {
        string key = TypeKey(e);

        if (_enumNames.TryGetValue(key, out string? sym))
        {
            return sym;
        }

        // A TABLE, NOT AN ARRAY (DescriptorLayout): its count, then each
        // member's name, a reference to its string literal (a same field) --
        // read by the runtime's Enum routines through its address; nothing
        // hands it to a program (Enum.GetNames copies: Runtime.EnumNamesArray).
        List<KeyValuePair<string, long>> members = EnumMembers(e);
        const int u = DescriptorLayout.WordBytes;
        byte[] block = new byte[u + members.Count * u];
        Put32(block, 0, members.Count);

        // Named and registered BEFORE a string is interned, for the reason
        // InternString itself gives: interning asks for a descriptor, whose
        // own name is a string, and the way back in must find this already
        // written down.
        sym = "en_" + key;
        _enumNames[key] = sym;

        DataItem item = TableItem(sym, block);
        _m.Data.Add(item);

        for (int i = 0; i < members.Count; i++)
        {
            item.Relocs.Add(new DataReloc(u + i * u, InternString(members[i].Key), 0, DataField.Same));
        }
        return sym;
    }

    /// <summary>The table beside it: what each of those names is worth.</summary>
    private string EnumValuesTable(TypeSymbol e)
    {
        string key = TypeKey(e);

        if (_enumValues.TryGetValue(key, out string? sym))
        {
            return sym;
        }

        // EIGHT BYTES A MEMBER, a long each, whatever the enum is made of: a
        // `long` enum's Huge = 0xF000000000000000 kept four was 0, and (Wide)0
        // printed as Huge. The runtime reads them as longs (Runtime.EnumValueAt).
        // A TABLE (DescriptorLayout): its count, then from +8 the values,
        // eight-aligned.
        List<KeyValuePair<string, long>> members = EnumMembers(e);
        byte[] block = new byte[EnumValuesAt + members.Count * 8];
        Put32(block, 0, members.Count);

        for (int i = 0; i < members.Count; i++)
        {
            int at = EnumValuesAt + i * 8;
            long value = members[i].Value;

            for (int b = 0; b < 8; b++)
            {
                block[at + b] = (byte)(value >> (8 * b));
            }
        }

        sym = "ev_" + key;
        _enumValues[key] = sym;

        DataItem item = new(sym, block) { ReadOnly = true, Metadata = true, Align = 8, Exported = false };
        _m.Data.Add(item);
        return sym;
    }

    /// <summary>Where an enum's values table (ev_) has its first value: past its count, eight-aligned. Runtime.EnumValuesAt agrees.</summary>
    internal const int EnumValuesAt = 8;

    /// <summary>An enum's values as what they are made of: its underlying number type.</summary>
    private static Type EnumNumber(TypeSymbol e) => new() { Prim = e.EnumUnderlying };

    /// <summary>How many bytes an enum's values take.</summary>
    private static int EnumBytes(TypeSymbol e) => e.EnumUnderlying switch
    {
        Prim.I8 or Prim.U8 => 1,
        Prim.I16 or Prim.U16 or Prim.Char => 2,
        Prim.I64 or Prim.U64 => 8,
        _ => 4,
    };

    /// <summary>
    /// An enum value as text: the member's name, the members a `[Flags]`
    /// value is made of, and otherwise the number -- which is exactly what
    /// .NET prints. Null when the runtime that reads the table is not linked,
    /// so the caller can fall back to the number.
    /// </summary>
    private VReg? EnumText(Expr at, VReg value, TypeSymbol e)
    {
        MethodSymbol? render = RuntimeMethod("EnumName", 4);

        if (render is null)
        {
            return null;
        }

        Require(render);

        VReg names = _e.Address(EnumNamesTable(e));
        VReg values = _e.Address(EnumValuesTable(e));
        // As the long the table holds, from the number the enum is made of:
        // a long enum's whole value, an unsigned one's widened unsigned.
        VReg number = Convert(at, value, EnumNumber(e), render.Params[3].Type);

        return _e.Call(CallLabel(render), IrTypes.Word,
                       R(names), R(values), Imm(e.IsFlags ? 1 : 0, IrType.I32), R(number));
    }

    /// <summary>
    /// One of System.Enum's statics, over the table this enum's names are in.
    ///
    /// The binder settled which enum and which member (BindResult.EnumStatics)
    /// and turned the two that are simply a list into that list; what is left
    /// is the four that read the table, each of them one call.
    /// </summary>
    private VReg EmitEnumStatic(CallExpr call, TypeSymbol e, string name)
    {
        // The older spelling names the enum with a leading `typeof`, which
        // said everything it had to say at compile time.
        int skip = call.Args.Count > 0 && call.Args[0] is TypeOfExpr ? 1 : 0;
        List<Expr> rest = call.Args.Skip(skip).ToList();

        string wanted = name switch
        {
            "GetName"   => "EnumLabel",
            "IsDefined" => "EnumDefined",
            "Parse"     => "EnumParse",
            _           => "EnumTryParse",
        };

        int arity = name switch
        {
            "GetName"   => 3,
            "IsDefined" => 2,
            "Parse"     => 4,
            _           => 5,
        };

        MethodSymbol? run = RuntimeMethod(wanted, arity);

        if (run is null)
        {
            return Fail(call, $"'Enum.{name}' needs {RuntimeType}.{wanted}, which no compiled source provides; compile with the runtime library");
        }

        Require(run);

        VReg names = _e.Address(EnumNamesTable(e));
        VReg values = _e.Address(EnumValuesTable(e));

        Type number = EnumNumber(e);

        if (name == "IsDefined")
        {
            VReg one = Convert(call, EvalAs(rest[0], number), number, run.Params[1].Type);
            return _e.Call(CallLabel(run), IrType.I32, R(values), R(one))!;
        }

        if (name == "GetName")
        {
            VReg one = Convert(call, EvalAs(rest[0], number), number, run.Params[2].Type);
            return _e.Call(CallLabel(run), IrTypes.Word, R(names), R(values), R(one))!;
        }

        // Parse and TryParse: the text, then whether case matters, then --
        // for TryParse -- where to write the answer.
        bool tries = name == "TryParse";
        int folded = tries ? rest.Count - 2 : rest.Count - 1;
        VReg text = EvalAs(rest[0], Type.String);
        VReg fold = folded > 0 ? EvalAs(rest[1], Type.Bool) : _e.Const(0, IrType.I32);

        if (!tries)
        {
            VReg parsed = _e.Call(CallLabel(run), IrType.I64, R(names), R(values), R(text), R(fold))!;
            return Convert(call, parsed, Type.I64, number);
        }

        // THE LONG THE RUNTIME WRITES, into a long of the frame's, and from
        // there the enum's own width into the variable: written straight
        // through, four bytes of an int enum's variable were one long's.
        VReg into = EvalAs(rest[^1], Type.Plain(e, e.EnumUnderlying), byRef: true);
        FrameSlot wide = _f.NewSlot(8, _t.Align64, "parsed");
        VReg ok = _e.Call(CallLabel(run), IrType.I32, R(names), R(values), R(text), R(fold), R(_e.SlotAddress(wide)))!;
        VReg got = Convert(call, _e.Load(IrType.I64, _e.SlotAddress(wide)), Type.I64, number);
        _e.Store(into, got, 0, EnumBytes(e));
        return ok;
    }
}
