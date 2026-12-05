#nullable enable
namespace Corsac.Lang;

/// <summary>
/// A function pointer's signature: its parameters, its result, managed or
/// C's (Unmanaged), and for C's whether its calls skip the native handshake
/// (`unmanaged[…, SuppressGCTransition]`, NoTransition), as a [DllImport,
/// SuppressGCTransition] does.
/// </summary>
public sealed record FunctionPointer(IReadOnlyList<Type> Params, Type Returns, bool Unmanaged, bool NoTransition = false);

/// <summary>
/// A bound type.
///
/// NULLABILITY IS PART OF THE TYPE AND ALWAYS EXPLICIT. A reference type is
/// non-nullable unless written with '?', and the checker refuses to assign null
/// into one or to dereference a nullable without a check. There is no
/// suppression operator and no "unknown" state: a language that lets you shrug
/// at null has the same bugs as one without the feature, plus the annotations.
/// </summary>
public sealed class Type : IEquatable<Type>
{
    // THE FIELDS, IN THE ORDER THEY ARE LAID OUT: every word first, then the
    // bytes, so nothing is padded between them. What only pointers, tuples,
    // function pointers, shared copies, `dynamic` and `where T : struct`
    // parameters carry is in TypeRare, made only when one is set. A unit
    // holds over a hundred thousand of these while it binds, and this is
    // 35 bytes of instance on 32-bit -- a 48-byte block with the collector's
    // header -- where it was 65 and an 80-byte one.
    private readonly TypeSymbol? _symbol;
    private readonly Type? _element;
    private readonly IReadOnlyList<Type> _args = NoArgs;
    private readonly IReadOnlyList<Type>? _useArgs;
    private readonly string? _paramName;
    private TypeRare? _rare;
    private readonly Prim _prim;
    private readonly bool _nullable;
    private readonly byte _arrayRank;

    /// <summary>The side object, made by the first init that sets one of its fields.</summary>
    private TypeRare Rare => _rare ??= new();

    public Prim Prim { get => _prim; init => _prim = value; }
    /// <summary>Set for classes, interfaces, structs and enums.</summary>
    public TypeSymbol? Symbol { get => _symbol; init => _symbol = value; }
    public bool Nullable { get => _nullable; init => _nullable = value; }
    /// <summary>Element type when this is an array.</summary>
    public Type? Element { get => _element; init => _element = value; }
    // A BYTE, because an array type is built one rank at a time (ArrayOf) and
    // so is never more than one; refused above a byte's range rather than
    // truncated, so a larger one could not pass silently.
    public int ArrayRank
    {
        get => _arrayRank;
        init => _arrayRank = value is >= 0 and <= byte.MaxValue
            ? (byte)value : throw new ArgumentOutOfRangeException(nameof(ArrayRank));
    }
    /// <summary>Type arguments of a constructed generic.</summary>
    // ONE EMPTY LIST FOR EVERY TYPE WITHOUT ARGUMENTS: an array read as
    // IReadOnlyList is wrapped in a view where it is converted, so the
    // default spelt here made a view for every Type -- 120 thousand of them
    // live in a unit -- all around the same empty array.
    public IReadOnlyList<Type> Args { get => _args; init => _args = value; }
    internal static readonly IReadOnlyList<Type> NoArgs = Array.Empty<Type>();
    // NOT RARE: every specialisation the monomorphiser spells (List$int for
    // List<int>) is resolved carrying the arguments it was made from.
    public IReadOnlyList<Type>? UseArgs { get => _useArgs; init => _useArgs = value; }
    /// <summary>Set when this is a type parameter rather than a concrete type.</summary>
    public string? ParamName { get => _paramName; init => _paramName = value; }

    /// <summary>
    /// A type parameter declared `where T : struct` (TypeParam.Struct). Over
    /// one, `T?` is Nullable&lt;T&gt; once T is bound -- Binder.Substitute
    /// keeps the '?' -- where over any other T it is an annotation and the
    /// bound type is taken as it is. Not part of equality: it says what the
    /// parameter allows, and the name already says which parameter it is.
    /// </summary>
    public bool StructParam { get => _rare?.StructParam ?? false; init { if (value) Rare.StructParam = true; } }

    /// <summary>
    /// What each element of a TUPLE type was called, and null for every other
    /// type.
    ///
    /// DELIBERATELY NOT PART OF EQUALITY. `(int a, int b)` and `(int x, int y)`
    /// are one type in C# and assigning one to the other is not a conversion --
    /// the names are there so `f.At` can mean something at the place it is
    /// written, and they travel with the type only so far as that.
    /// </summary>
    public IReadOnlyList<string>? Names { get => _rare?.Names; init { if (value is not null) Rare.Names = value; } }

    /// <summary>
    /// How many stars: <c>byte*</c> is one, <c>byte**</c> is two.
    ///
    /// A POINTER IS AN ADDRESS AND NOTHING ELSE -- no length, no header, no
    /// check. That is the whole point of it and the whole danger, which is why
    /// C# will only let one be used inside `unsafe`.
    ///
    /// It exists here because this machine's library has to touch raw memory to
    /// be written at all, and until now it did that through Sys.Peek and
    /// Sys.Poke -- a spelling of our own for something C# already has a way of
    /// doing. Pointers are that way.
    /// </summary>
    public int PointerDepth { get => _rare?.PointerDepth ?? 0; init { if (value != 0) Rare.PointerDepth = value; } }

    /// <summary>What this points at, one star fewer.</summary>
    public Type? Pointee { get => _rare?.Pointee; init { if (value is not null) Rare.Pointee = value; } }

    /// <summary>
    /// A FUNCTION POINTER, C# 9's `delegate* unmanaged<int, int, int>`: an
    /// address, held and converted exactly as an nint is (Prim is NInt), and
    /// callable through its signature. Not part of equality, as tuple element
    /// names are not: two function pointers are the same machine word.
    /// </summary>
    public FunctionPointer? Function { get => _rare?.Function; init { if (value is not null) Rare.Function = value; } }

    /// <summary>
    /// WHERE A SHARED COPY'S MACHINE WORD COMES FROM (TypeRef.CanonIndex):
    /// -1 for an ordinary object; k for a shared class copy's type parameter
    /// k, which its `this`'s type context answers at run time; -2 - k for a
    /// shared method copy's type parameter k, which its hidden arguments
    /// answer (Lowering.HiddenTypeArguments). Still object in every other
    /// respect, and NOT PART OF EQUALITY: it says where the type argument can
    /// be found, not what type this is. Inference and closing carry it as
    /// they carry the instance, which is what lets a generic method called
    /// from shared code be handed its type argument.
    /// </summary>
    public int CanonParam { get => _rare?.CanonParam ?? -1; init { if (value != -1) Rare.CanonParam = value; } }

    /// <summary>
    /// WHOSE PARAMETER A SHARED CLASS COPY'S WORD IS (CanonParam k, k >= 0):
    /// the key of the canonical copy it was resolved in. List's T read through
    /// a Pair's `List<V> Items` is List's parameter 0, not Pair's; read as the
    /// code's own it named Pair's K. Null where nothing says. Not part of
    /// equality, as CanonParam is not.
    /// </summary>
    public string? CanonOwner { get => _rare?.CanonOwner; init { if (value is not null) Rare.CanonOwner = value; } }

    /// <summary>object, as the shared type argument at `index` (CanonParam) of `owner`'s: one instance per pair.</summary>
    public static Type CanonAny(int index, string? owner = null)
    {
        if (index == -1) return Any;
        lock (CanonAnys)
        {
            if (!CanonAnys.TryGetValue((index, owner), out Type? made))
            {
                made = new Type { Prim = Prim.Any, CanonParam = index, CanonOwner = owner };
                CanonAnys[(index, owner)] = made;
            }
            return made;
        }
    }

    private static readonly Dictionary<(int, string?), Type> CanonAnys = new();


    /// <summary>
    /// C#'s `dynamic`: an object at run time -- Prim.Any -- whose members,
    /// operators and conversions are bound when the program runs
    /// (System.DynamicRuntime), not here. NOT PART OF EQUALITY, as C#'s
    /// identity conversion between object and dynamic says: the two are one
    /// type to every conversion and every generic; the flag only tells the
    /// binder that an expression's operations are to be bound late.
    /// </summary>
    public bool Dynamic { get => _rare?.Dynamic ?? false; init { if (value) Rare.Dynamic = true; } }

    public static readonly Type Void   = new() { Prim = Prim.Void };
    public static readonly Type Bool   = new() { Prim = Prim.Bool };
    public static readonly Type I8     = new() { Prim = Prim.I8 };
    public static readonly Type I16    = new() { Prim = Prim.I16 };
    public static readonly Type I32    = new() { Prim = Prim.I32 };
    public static readonly Type I64    = new() { Prim = Prim.I64 };
    public static readonly Type U8     = new() { Prim = Prim.U8 };
    public static readonly Type U16    = new() { Prim = Prim.U16 };
    public static readonly Type U32    = new() { Prim = Prim.U32 };
    public static readonly Type U64    = new() { Prim = Prim.U64 };
    public static readonly Type NInt   = new() { Prim = Prim.NInt };
    public static readonly Type NUInt  = new() { Prim = Prim.NUInt };
    public static readonly Type F32    = new() { Prim = Prim.F32 };
    public static readonly Type F64    = new() { Prim = Prim.F64 };
    public static readonly Type Char   = new() { Prim = Prim.Char };
    public static readonly Type String = new() { Prim = Prim.String };
    public static readonly Type Null   = new() { Prim = Prim.NullLiteral, Nullable = true };
    public static readonly Type Any    = new() { Prim = Prim.Any };
    public static readonly Type DynamicAny = new() { Prim = Prim.Any, Dynamic = true };
    public static readonly Type Error  = new() { Prim = Prim.Error };

    /// <summary>A type, as a value. See Prim.Type.</summary>
    public static readonly Type TypeHandle = new() { Prim = Prim.Type };

    public bool IsArray => ArrayRank > 0;
    public bool IsError => Prim == Prim.Error;
    public bool IsPointer => PointerDepth > 0;

    /// <summary>
    /// A pointer to this type.
    ///
    /// The primitive is kept so that `byte*` still knows it points at bytes and
    /// a load through it is one byte wide rather than a word. Getting that
    /// wrong reads seven neighbours along with the one that was asked for.
    /// </summary>
    public Type PointerTo() => new()
    {
        Prim = Prim, Symbol = Symbol, Element = Element, ArrayRank = ArrayRank,
        Args = Args, ParamName = ParamName,
        PointerDepth = PointerDepth + 1, Pointee = this,
    };

    /// <summary>
    /// Nothing at all, as opposed to an object.
    ///
    /// A class, interface, struct or enum is carried as Prim.Void WITH a symbol,
    /// because the primitive is not what describes it. So the primitive alone
    /// does not answer "does this method return anything" -- and code that asked
    /// it that way said no for every method that returned an object, which made
    /// returning one impossible to write. Nothing hit it while the only things
    /// with methods were the compiler's own prelude and a heap that hands back
    /// addresses.
    /// </summary>
    /// <summary>
    /// Whether this is <c>void</c> -- nothing at all, not merely something
    /// unknown.
    ///
    /// A TYPE PARAMETER IS NOT VOID. `T` is carried as Prim.Void with a name in
    /// ParamName, because until it is substituted there is no primitive to put
    /// there -- so leaving ParamName out of this made every generic method that
    /// returns its own T report "this method returns void, so 'return' cannot
    /// have a value".
    /// </summary>
    public bool IsVoid => Prim == Prim.Void && Symbol is null && !IsArray && ParamName is null && PointerDepth == 0;
    public bool IsNumeric => IsInteger || IsFloat;

    public bool IsInteger => Prim is Prim.I8 or Prim.I16 or Prim.I32 or Prim.I64 or Prim.Char
                                  or Prim.U8 or Prim.U16 or Prim.U32 or Prim.U64
                                  or Prim.NInt or Prim.NUInt;

    /// <summary>Whether this is nint or nuint: an integer exactly one machine word wide.</summary>
    public bool IsNative => Prim is Prim.NInt or Prim.NUInt;

    /// <summary>
    /// Whether this loads zero-extended, divides unsigned and shifts right
    /// logically. char is unsigned in C# too, and always was here.
    /// </summary>
    /// <summary>
    /// AN ENUM'S SIGN IS ITS UNDERLYING TYPE'S, read from its symbol as its
    /// size is (Size). A Type of the enum made without the underlying in its
    /// Prim -- most are -- was signed whatever the enum said: a unit loading
    /// a `: byte` enum's field sign-extended it where another unit, holding a
    /// Type that carried the U8, zero-extended it, and the hash of a
    /// (long, Prim) that every unit shares was two functions the link refused.
    /// </summary>
    public bool IsUnsigned => (IsEnumValue && Symbol is { } counted ? counted.EnumUnderlying : Prim)
        is Prim.U8 or Prim.U16 or Prim.U32 or Prim.U64 or Prim.Char or Prim.NUInt;
    public bool IsFloat => Prim is Prim.F32 or Prim.F64;

    /// <summary>
    /// Whether a value of this type is a pointer to something on the heap.
    ///
    /// Note that this is NOT the same question as "can it be null" any more --
    /// see <see cref="IsNullableValue"/>, which is null-capable without being
    /// a reference in the source.
    /// </summary>
    // System.Type is a class, as .NET has it: `o?.GetType().Name` is a
    // string, not a member asked of a nullable value type.
    public bool IsReference => Prim is Prim.String or Prim.NullLiteral or Prim.Type || Symbol is { Kind: TypeKind.Class or TypeKind.Interface } || IsArray;

    /// <summary>
    /// Whether this is <c>Nullable&lt;T&gt;</c> -- `int?`, `BinOp?` and the rest.
    ///
    /// A value type carrying "or nothing" on top of its ordinary range, which
    /// it cannot do in its own bits: `long?` needs every one of its 64 for the
    /// value. So it is HELD AS A CELL ON THE HEAP, and null is the null
    /// pointer. That costs an allocation and buys a representation that works
    /// for every value type without a reserved value in any of them.
    ///
    /// Nothing observes the sharing, because Nullable&lt;T&gt; has no mutable
    /// member -- there is no way to reach through one and change it -- so two
    /// variables holding the same cell behave exactly like two copies.
    ///
    /// The one place the cell CANNOT be taken for a plain reference is equality:
    /// two separately made cells holding 5 are equal and are not the same
    /// pointer, so `==` on these is lifted rather than compared as addresses.
    /// See Codegen.EmitNullableEquality.
    /// </summary>
    /// A MACHINE WORD IS NOT ONE, even though it is not a reference either.
    ///
    /// `object?` and a type parameter's `T?` hold null in the word itself --
    /// zero is not an address -- so there is nothing for a cell to add. Boxing
    /// them was silently wrong rather than merely wasteful: List&lt;T&gt;'s
    /// FirstOrDefault is compiled once over the canonical word, so its `T?`
    /// return was boxed on the way out and read as an object on the way in,
    /// and the caller got a cell where it expected the element.
    public bool IsNullableValue
        => Nullable && !IsReference && !IsError
        && Prim != Prim.NullLiteral && Prim != Prim.Any && ParamName is null;

    /// <summary>
    /// An enum carried as its underlying integer: not an `E?` (a cell), an
    /// `E*` (an address) or an `E[]` (an array), which keep the enum's symbol
    /// but are each a word. Sizing a `byte`-backed `E?` field as one byte read
    /// the low byte of the cell's address and then used it as the address.
    /// </summary>
    public bool IsEnumValue => Symbol is { Kind: TypeKind.Enum } && !IsNullableValue && !IsPointer && !IsArray;

    /// <summary>This type with the '?' taken off, for the value inside the cell.</summary>
    public Type Underlying => AsNonNullable();

    public Type AsNullable() => Nullable ? this : With(nullable: true);
    public Type AsNonNullable() => !Nullable ? this : With(nullable: false);

    /// <summary>
    /// This type made again from parts: `nullable` its own mark, `element`
    /// an array's element, `args` its type arguments, and without the marks
    /// its use wrote on its arguments (UseArgs) -- a tuple's items as its
    /// shape stores them. Everything else as it is.
    /// </summary>
    public Type Rebuilt(bool nullable, Type? element, IReadOnlyList<Type> args) => new()
    {
        Prim = Prim, Symbol = Symbol, Nullable = nullable, Element = element,
        ArrayRank = ArrayRank, Args = args, ParamName = ParamName, StructParam = StructParam,
        Names = Names, PointerDepth = PointerDepth, Pointee = Pointee, Function = Function,
        CanonParam = CanonParam, CanonOwner = CanonOwner,
        Dynamic = Dynamic,
    };

    private Type With(bool nullable) => IsPlain ? Plain(Symbol, Prim, nullable) : new()
    {
        Prim = Prim, Symbol = Symbol, Nullable = nullable, Element = Element,
        ArrayRank = ArrayRank, Args = Args, ParamName = ParamName, StructParam = StructParam,
        Names = Names, PointerDepth = PointerDepth, Pointee = Pointee, UseArgs = UseArgs, Function = Function,
        CanonParam = CanonParam, CanonOwner = CanonOwner,
        Dynamic = Dynamic,
    };

    /// <summary>
    /// This type as a shared method copy's hidden type argument (CanonParam):
    /// a type made over a caller's words -- List&lt;U&gt; handed as TResult --
    /// which the copy is handed the descriptor of, and hands on.
    /// </summary>
    public Type WithCanonParam(int index) => new()
    {
        Prim = Prim, Symbol = Symbol, Nullable = Nullable, Element = Element,
        ArrayRank = ArrayRank, Args = Args, ParamName = ParamName, StructParam = StructParam,
        Names = Names, PointerDepth = PointerDepth, Pointee = Pointee, UseArgs = UseArgs, Function = Function,
        CanonParam = index, CanonOwner = CanonOwner,
        Dynamic = Dynamic,
    };

    public Type WithNames(IReadOnlyList<string>? names) => new()
    {
        Prim = Prim, Symbol = Symbol, Nullable = Nullable, Element = Element,
        ArrayRank = ArrayRank, Args = Args, ParamName = ParamName, StructParam = StructParam,
        Names = names, PointerDepth = PointerDepth, Pointee = Pointee, UseArgs = UseArgs, Function = Function,
        CanonParam = CanonParam, CanonOwner = CanonOwner,
        Dynamic = Dynamic,
    };

    /// <summary>
    /// An array of something -- and, for more than one pair of brackets, an
    /// array of arrays.
    ///
    /// THE RANK USED TO BE A NUMBER ON ONE TYPE, so `string[][]` was a single
    /// array carrying "two" and an element of string. Nothing downstream read
    /// that number -- code generation has never mentioned it -- so the type
    /// behaved as a flat array of string in every way that mattered: indexing it
    /// once gave a string, and `string[] row = words[0]` was an error in a
    /// program that reads correctly. It also made two spellings of the same type
    /// unequal, which produced the memorable "cannot convert 'string[][]' to
    /// 'string[][]'" -- the two differing in a field the name does not show.
    ///
    /// C# has both shapes and spells them differently: `T[,]` is rectangular and
    /// is one object with two indices, `T[][]` is jagged and is an array whose
    /// elements are arrays. This machine has only ever had the second, and the
    /// parser only ever counted `[]` pairs, so nesting is what the count meant
    /// all along.
    /// </summary>
    public static Type ArrayOf(Type element, int rank = 1)
    {
        if (rank < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(rank), "an array has at least one dimension");
        }

        Type made = PlainArrayOf(element);

        for (int i = 1; i < rank; i++)
        {
            made = new() { Prim = Prim.Void, Element = made, ArrayRank = 1 };
        }
        return made;
    }

    /// <summary>
    /// A type that is a class, struct, enum, interface or primitive and
    /// nothing more: no element, arguments, parameter name, pointer, tuple
    /// names or any other of TypeRare's fields. What Equals compares of one is
    /// its Prim, Symbol and Nullable alone.
    /// </summary>
    private bool IsPlain => _element is null && _args.Count == 0 && _useArgs is null && _paramName is null && _rare is null;

    /// <summary>
    /// THE ONE INSTANCE of a plain type: `symbol` (or, with no symbol, the
    /// primitive) with `prim`, and the '?' if `nullable`.
    ///
    /// SHARED BECAUSE A TYPE IS NEVER CHANGED once made -- every property is
    /// init-only -- so two uses of `Foo` or `int?` cannot tell one object
    /// from two, and the binder built one at every place a name was resolved,
    /// a `this` was typed or a '?' was added: most of the hundred thousand
    /// live while a unit binds. Only plain types are shared, and the
    /// primitives without '?' are the static instances above.
    ///
    /// An enum's symbol is read with its underlying primitive in one place and
    /// Prim.Void in another, so the cached one is kept only while its Prim is
    /// the one asked for; a mismatch makes a new one and keeps that instead.
    /// Two threads racing here each get a correct type, and one is kept.
    /// </summary>
    public static Type Plain(TypeSymbol? symbol, Prim prim, bool nullable = false)
    {
        if (symbol is null)
        {
            int slot = (int)prim * 2 + (nullable ? 1 : 0);
            return PlainPrims[slot] ??= new Type { Prim = prim, Nullable = nullable };
        }

        SharedTypes shared = symbol.Shared ??= new SharedTypes();
        Type? made = nullable ? shared.Nullable : shared.Plain;
        if (made is null || made._prim != prim)
        {
            made = new Type { Prim = prim, Symbol = symbol, Nullable = nullable };
            if (nullable) shared.Nullable = made;
            else shared.Plain = made;
        }
        return made;
    }

    /// <summary>
    /// `element[]`, shared where the element is plain and has no '?' --
    /// `string[]`, `Foo[]` -- and made anew for every other element.
    /// </summary>
    private static Type PlainArrayOf(Type element)
    {
        if (!element.IsPlain || element._nullable)
        {
            return new Type { Prim = Prim.Void, Element = element, ArrayRank = 1 };
        }

        // KEYED BY THE ELEMENT'S EQUALITY, which for a plain type is its
        // Prim and Symbol (Nullable being false): the cached array's element
        // may be another instance equal to this one, which nothing can tell.
        if (element._symbol is not { } symbol)
        {
            return PlainPrimArrays[(int)element._prim] ??= new Type { Prim = Prim.Void, Element = element, ArrayRank = 1 };
        }

        SharedTypes shared = symbol.Shared ??= new SharedTypes();
        Type? made = shared.Array;
        if (made is null || made._element!._prim != element._prim)
        {
            made = new Type { Prim = Prim.Void, Element = element, ArrayRank = 1 };
            shared.Array = made;
        }
        return made;
    }

    // Indexed by Prim, twice over for the '?' (Plain); the primitives' own
    // statics are their entries, so `int` stays Type.I32 however it is made.
    private static readonly Type?[] PlainPrims = MakePlainPrims();
    private static readonly Type?[] PlainPrimArrays = new Type?[256];

    private static Type?[] MakePlainPrims()
    {
        Type?[] made = new Type?[512];
        foreach (Type t in new[] { Void, Bool, I8, I16, I32, I64, U8, U16, U32, U64, NInt, NUInt, F32, F64, Char, String, Null, Any, Error, TypeHandle })
        {
            made[(int)t._prim * 2 + (t._nullable ? 1 : 0)] = t;
        }
        return made;
    }

    /// <summary>Width in bytes, for object layout and for choosing an operand size.</summary>
    // A POINTER IS A WORD whatever it points at, so the pointee's width must not
    // decide these. Asking a byte* how wide it is has to answer eight, or every
    // pointer would be stored one byte at a time and lose its top fifty-six bits.
    // A Nullable<T> value is represented by a pointer to its cell, not by T's
    // own width. Treating int? as four bytes truncated the cell address on a
    // load; it only appeared to work while image layout happened to leave the
    // allocation below 4 GiB.
    public int Size => IsEnumValue && Symbol is { } counted
        ? Target.Current.SizeOf(counted.EnumUnderlying)
        : IsPointer || IsNullableValue || IsReference || IsArray || Symbol is not null
        ? Target.Current.WordSize
        : Target.Current.SizeOf(Prim);

    public bool Equals(Type? other)
    {
        if (other is null)
        {
            return false;
        }

        return Prim == other.Prim
            && ReferenceEquals(Symbol, other.Symbol)
            && Nullable == other.Nullable
            && ArrayRank == other.ArrayRank
            && PointerDepth == other.PointerDepth
            && ParamName == other.ParamName
            && Equals(Element, other.Element)
            // A POINTER'S POINTEE, whose '?' only it carries (PointerTo):
            // `int?*` is no `int*`, its stride 8 where that one's is 4.
            && (PointerDepth == 0 || Equals(Pointee, other.Pointee))
            && SameArgs(other);
    }

    // A loop, not LINQ: this is asked for every conversion the binder tries,
    // and an iterator and a closure each time were 1.6% of what the compiler
    // allocated.
    private bool SameArgs(Type other)
    {
        if (Args.Count != other.Args.Count) return false;
        for (int i = 0; i < Args.Count; i++)
        {
            if (!Args[i].Equals(other.Args[i])) return false;
        }
        return true;
    }

    public override bool Equals(object? o) => Equals(o as Type);
    public override int GetHashCode() => HashCode.Combine((int)Prim, Symbol, Nullable, ArrayRank, ParamName);

    public override string ToString() => Text(true);

    /// <summary>
    /// The type as its storage has it: ToString without a reference type's
    /// '?' at any depth, which is an annotation and no part of any layout --
    /// `(Reg?, Reg?)` and `(Reg, Reg)` are one tuple. Nullable&lt;T&gt; of a value
    /// type keeps its '?', which is a cell.
    /// </summary>
    public string LayoutText() => Text(false);

    /// <summary>
    /// THE TYPE AS THE SOURCE WRITES IT, for a diagnostic: a specialisation
    /// by its template and the arguments it was made from -- `List<int>?`,
    /// not the name the monomorphiser gave its copy, `List$int?`, which is
    /// what ToString says and what the compiler's own tables key on.
    /// </summary>
    public string Shown() => Text(true, shown: true);

    private string Text(bool annotations, bool shown = false)
    {
        // A POINTER AS ITS POINTEE WRITES IT, then the star: the pointee's '?'
        // is only there (PointerTo) -- `int?*`, not `int*`.
        if (PointerDepth > 0 && Pointee is { } pointee)
        {
            return pointee.Text(annotations, shown) + "*" + (Nullable ? "?" : "");
        }
        if (shown && !IsArray && Symbol is { Decl.Template: string template } made
            && (UseArgs ?? (IReadOnlyList<Type>)made.TemplateArgTypes) is { Count: > 0 } madeFrom)
        {
            int dot = template.LastIndexOf('.');
            string written = (dot < 0 ? template : template[(dot + 1)..]) + "<" + string.Join(", ", madeFrom.Select(a => a.Text(annotations, shown))) + ">"
                + new string('*', PointerDepth);
            return Nullable && (annotations || !IsReference) ? written + "?" : written;
        }
        string s = IsArray
            ? Element!.Text(annotations, shown) + string.Concat(Enumerable.Repeat("[]", ArrayRank))
            : Symbol?.Name ?? ParamName ?? Prim switch
            {
                Prim.Void => "void", Prim.Bool => "bool",
                Prim.I8 => "sbyte", Prim.I16 => "short", Prim.I32 => "int", Prim.I64 => "long",
                Prim.U8 => "byte", Prim.U16 => "ushort", Prim.U32 => "uint", Prim.U64 => "ulong",
                Prim.NInt => "nint", Prim.NUInt => "nuint",
                Prim.F32 => "float", Prim.F64 => "double",
                Prim.Char => "char", Prim.String => "string",
                Prim.NullLiteral => "null", Prim.Any => Dynamic ? "dynamic" : "object", Prim.Type => "Type", _ => "?",
            };

        if (Args.Count > 0)
        {
            s += "<" + string.Join(", ", Args.Select(a => a.Text(annotations, shown))) + ">";
        }

        s += new string('*', PointerDepth);
        return Nullable && (annotations || !IsReference) ? s + "?" : s;
    }
}

/// <summary>What few types carry (Type._rare): every field at its default until set.</summary>
internal sealed class TypeRare
{
    public IReadOnlyList<string>? Names;
    public Type? Pointee;
    public FunctionPointer? Function;
    public int PointerDepth;
    public int CanonParam = -1;
    public string? CanonOwner;
    public bool StructParam;
    public bool Dynamic;
}

/// <summary>
/// The plain types of one type symbol, made once each (Type.Plain): itself,
/// itself with '?', and an array of itself.
/// </summary>
internal sealed class SharedTypes
{
    public Type? Plain;
    public Type? Nullable;
    public Type? Array;
}
