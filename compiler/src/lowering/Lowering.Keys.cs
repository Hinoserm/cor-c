using Corsac.Lang.Ir;

namespace Corsac.Lang.Lower;

using Block = Corsac.Lang.Ir.Block;
using Type = Corsac.Lang.Type;

/// <summary>
/// What makes two keys the same key.
///
/// .NET asks the key: a table calls its Equals and its GetHashCode, and a
/// type that overrides them -- a tuple, a string, a type that is made of
/// other types -- is found again by a key that is EQUAL to the one it went in
/// under, not only by that very object. Every class here already answers
/// Equals at a slot all of them share; GetHashCode has the one beside it, and
/// these are the routines that reach both from a value known only to be a
/// word.
/// </summary>
public sealed partial class Lowering
{
    private bool _hasKeyEquals, _hasEquals, _hasKeyHash, _hasObjectHash;

    /// <summary>object.GetHashCode: which object it is. Shared by every class that declares none.</summary>
    private string ObjectHashStub()
    {
        const string name = ObjectHashName;

        if (!_hasObjectHash)
        {
            _hasObjectHash = true;
            Function f = new(name, IrType.I32) { Coalescible = true };
            VReg self = f.NewReg(IrTypes.Word, "this");

            f.Params.Add(self);
            Builder e = new(f, f.NewBlock("entry"));

            // Objects are eight apart at the least, so the low three bits say
            // nothing and would fill one slot in eight of a table.
            VReg word = IrTypes.Word == IrType.I64 ? e.Unary(Opcode.Trunc64, self) : self;

            e.Ret(RegOperand.Of(e.Binary(Opcode.ShrU, word, 3)));
            _m.Functions.Add(f);
        }
        return name;
    }

    // ---- the key questions, by the type they are asked of ---------------------------
    //
    // ONE ROUTINE FOR EVERY KEY OF EVERY TYPE named object's Equals, and so
    // every Equals in the program, at every table: a Dictionary<Symbol, X>
    // asked whether two Symbols are equal reached, for all the escape graphs
    // and the link could tell, a Token's Equals and a Tuple's and all eleven
    // hundred others -- which call KeyEquals on their own fields, and so the
    // compiler's call graph was one cycle of thirteen thousand functions.
    //
    // The key's static type says what can answer: a T is a T or something
    // derived from it, and its Equals is one of theirs. So each question has
    // a routine per type, `__key_equals$T`, whose call through the slot names
    // T's descriptor (DispatchType) rather than object's; a string's and an
    // array's need no call at all; a sealed class's is a direct call. What is
    // only known to be an object -- a generic's shared copy, a boxed value --
    // goes through the shared one (`__key_equals`), as before.
    //
    // Not narrowed, because the static type does not bound what answers:
    // - an interface a boxed number could be held as (PrimitiveMayImplement):
    //   a boxed int's descriptor lists no interfaces, so IComparable's
    //   implementers never include the box that answers;
    // - a shared copy's class: what canonical code makes is stamped with the
    //   canonical copy's descriptor, not this one's (SharedCopy);
    // - object, and the classes a boxed value, a string or an array is held
    //   as -- ValueType, Enum, Array, String, Delegate.

    /// <summary>The type a key question may be narrowed to: a class or an interface the static type bounds what answers by; null for the shared routine.</summary>
    private static TypeSymbol? NarrowKey(Type? t)
        => t is { IsArray: false, IsPointer: false, ParamName: null, IsNullableValue: false, IsError: false, Symbol: TypeSymbol s }
           && t.Prim is not (Prim.Any or Prim.String or Prim.NullLiteral) ? NarrowSymbol(s) : null;

    /// <summary><see cref="NarrowKey"/> for a type symbol: the class or interface itself, or null when what holds one may be something it does not bound.</summary>
    private static TypeSymbol? NarrowSymbol(TypeSymbol? s)
    {
        if (s is null || s.Kind is not (TypeKind.Class or TypeKind.Interface) || s.Decl is null || s.Decl.IsDelegate || SharedCopy(s))
        {
            return null;
        }
        if (s.Name is "object" or "Object" or "ValueType" or "Enum" or "Array" or "String" or "Delegate" or "MulticastDelegate")
        {
            return null;
        }
        return s.Kind == TypeKind.Interface && PrimitiveMayImplement(s) ? null : s;
    }

    /// <summary>
    /// Whether a boxed number, enum or bool could be held as this interface:
    /// any the system library declares -- IComparable, IEquatable,
    /// IFormattable, IConvertible and the rest are .NET's numbers' own, and a
    /// box's descriptor lists none of them -- and any of their names wherever
    /// declared. Decided by where the interface is written, never by what
    /// this compile was given as a library: a routine's name says the answer
    /// (KeyCompareStub), and a unit compiled with --lib, whose own interfaces
    /// were "library" there and the program's in the unit that uses them,
    /// certified one copy of a comparer calling another routine (test 1020).
    /// </summary>
    private static bool PrimitiveMayImplement(TypeSymbol s)
    {
        if (SystemType(s) || SystemCode(s) || s.Decl is not TypeDecl d
            || d.Namespace == "System" || d.Namespace.StartsWith("System.", StringComparison.Ordinal))
        {
            return true;
        }
        string bare = d.Template ?? s.Name;
        bare = bare[(bare.LastIndexOf('.') + 1)..];
        int cut = bare.IndexOfAny(new[] { '$', '<', '`' });
        if (cut >= 0) bare = bare[..cut];
        return bare is "IComparable" or "IEquatable" or "IFormattable" or "ISpanFormattable" or "IUtf8SpanFormattable" or "IConvertible";
    }

    /// <summary>
    /// A narrowed routine's function: exported and shared between units like
    /// any other key routine, except for a type only its own unit has --
    /// another unit may have one of the same name.
    /// </summary>
    private static Function KeyFunction(string name, TypeSymbol? of)
    {
        bool local = of?.Decl?.LocalOnly == true;
        return new Function(name, IrType.I32) { Coalescible = !local, Exported = !local };
    }

    private const string ObjectHashName = "__object_gethashcode", ObjectCompareName = "__object_compareto";
    private const string ObjectEqualsName = "__object_equals", ObjectToStringName = "__object_tostring";

    /// <summary>What fills slot `slot` of a class's vtable when `filled` is the method its chain puts there (ClassDescriptor).</summary>
    private string? SlotTarget(TypeSymbol t, int slot, MethodSymbol? filled)
    {
        // IEquatable's slot holds the typed Equals behind its guard
        // (EqualsGuard): a table asks there with any object at all.
        if (slot == EquatableSlot && t.Kind == TypeKind.Class && EqualsGuard(t) is string guarded)
        {
            return guarded;
        }
        // An attribute class's fields compared and hashed, where it leaves
        // Attribute's own in the slot (Lowering.Attributes).
        if (t.Kind == TypeKind.Class && AttributeSlot(t, filled) is string fields)
        {
            return fields;
        }
        // object's own members are symbols with no body (the binder's
        // Rooted): a slot that still holds one -- `new object()`, or a
        // class that overrides none of them -- gets the stub below, as a
        // slot nobody filled does.
        // Each compiled only once the slot is read (SlotNamed).
        if (OwnSlotMethod(filled) is MethodSymbol m)
        {
            return SlotNamed(slot, CallLabel(m), () => Require(m));
        }
        if (t.Kind != TypeKind.Class)
        {
            return null;
        }
        // A closure's are its delegate's: the same method on the same target
        // is equal, whichever closure class made it (DelegateEqualsStub).
        if (slot == _b.EqualsSlot) return (DelegateClosure(t) ? DelegateEqualsStub(t) : null) ?? SlotNamed(slot, ObjectEqualsName, () => ObjectEqualsStub());
        if (slot == _b.HashSlot) return (DelegateClosure(t) ? DelegateHashStub(t) : null) ?? SlotNamed(slot, ObjectHashName, () => ObjectHashStub());
        if (slot == _b.CompareSlot) return OwnCompare(t) ?? SlotNamed(slot, ObjectCompareName, () => ObjectCompareStub());
        if (slot == _b.ToStringSlot) return SlotNamed(slot, ObjectToStringName, () => ObjectToStringStub());
        return null;      // abstract: calling it is a null call, which traps
    }

    /// <summary>A method a vtable slot holds, unless it is one of object's own (which has no body: the slot gets a stub).</summary>
    private static MethodSymbol? OwnSlotMethod(MethodSymbol? filled)
        => filled is { } m && !(m.Decl is null && m.Owner?.Name == "object" && m.Owner.Kind == TypeKind.Class) ? m : null;

    /// <summary>
    /// <summary>
    /// What a key stub's call through `narrow`'s slot names as its dispatch:
    /// the type's descriptor, or object's for a copy of a generic class -- a
    /// library set no code here makes, a tuple's field that is only ever null
    /// here (`(HashSet&lt;int&gt;?, bool)` handed back). A copy's descriptor is
    /// made of members made from its bodies, which binding can no longer
    /// answer during lowering (Binder.CheckLate), so a unit that never bound
    /// one cannot name it; and a unit that had would name it where the other
    /// named object's, and the routine both define is then two (the link
    /// refuses them). So no unit names a copy's. Object's dispatch is every
    /// target, which is sound. A class declared once has its members
    /// declared on demand in any unit, alike in every one.
    /// </summary>
    private string KeyDispatch(TypeSymbol? narrow) => narrow is null || GenericCopy(narrow) ? ObjectDispatch : DescriptorOf(narrow);

    /// <summary>Whether `t` or any class it derives from is a copy made of a generic declaration.</summary>
    private static bool GenericCopy(TypeSymbol t)
    {
        for (TypeSymbol? s = t; s is not null; s = s.Base)
            if (s.Decl is { } d && (d.Template is not null || d.Specialised || d.TypeParams.Count > 0)) return true;
        return false;
    }

    /// <summary>
    /// A SEALED CLASS'S SLOT IS KNOWN, and called directly: the method it or
    /// its nearest ancestor puts there, or object's own hash or text. Only
    /// what every unit decides alike from the declarations alone -- a routine
    /// made in two units is one routine only when the two made it the same
    /// (DefinitionSemantics), and another unit's class comes without its
    /// bodies, which the stubs for Equals and CompareTo look at (EqualsGuard,
    /// OwnCompare): those, a copy of a generic class (KeyDispatch), and any
    /// other type, are asked through the slot.
    /// </summary>
    private string? SealedTarget(TypeSymbol? t, int slot)
    {
        if (t is not { Kind: TypeKind.Class, Decl: TypeDecl d } || GenericCopy(t) || !d.Mods.HasFlag(Mods.Sealed) || t.Structural || SharedCopy(t))
        {
            return null;
        }
        MethodSymbol? filled = null;
        bool found = false;
        for (TypeSymbol? s = t; s is not null && !found; s = s.Base)
        {
            if (s.Methods.FirstOrDefault(x => x.VtableSlot == slot) is MethodSymbol own)
            {
                (filled, found) = (own, true);
            }
            else if (s.InterfaceImplementations.TryGetValue(slot, out MethodSymbol? implementation))
            {
                (filled, found) = (implementation, true);
            }
        }
        if (filled is { Abstract: true })
        {
            return null;
        }
        if (OwnSlotMethod(filled) is MethodSymbol m)
        {
            Require(m);
            return CallLabel(m);
        }
        if (DelegateClosure(t) && (slot == _b.HashSlot || slot == _b.EqualsSlot)) return null;
        return slot == _b.HashSlot ? ObjectHashStub() : slot == _b.ToStringSlot ? ObjectToStringStub() : null;
    }

    /// <summary>
    /// Asks the object `a` through slot `slot` -- directly when the class is
    /// sealed, through the slot naming the type it is narrowed to otherwise,
    /// and object's when it is not narrowed.
    /// </summary>
    private VReg AskSlot(Builder e, VReg a, VReg vt, int slot, TypeSymbol? narrow, IrType returns, params Operand[] args)
    {
        if (SealedTarget(narrow, slot) is string direct)
        {
            return e.Call(direct, returns, args)!;
        }
        SlotCalled((int)slot);
        VReg fn = ReadSlot(e, vt, slot);
        VReg answered = e.CallIndirect(R(fn), returns, args)!;
        e.Block.Instrs[^1].DispatchType = KeyDispatch(narrow);
        return answered;
    }

    /// <summary>
    /// object.Equals(a, b), as .NET defines it: the same reference, or neither
    /// of them null and a's own Equals says so. A string and an array have no
    /// slots to ask through: two strings compare as text, and anything else
    /// without slots is only ever itself. `of` is a's static type, when it is
    /// known: the routine for it (see the section's head).
    ///
    /// TWO QUESTIONS, as .NET has two. A TABLE's (`table`: what
    /// EqualityComparer&lt;T&gt;.Default answers, and so Dictionary, HashSet,
    /// List.IndexOf and a record's members) asks an IEquatable class its
    /// typed Equals; object.Equals asks Equals(object), which such a class
    /// left as object's own -- reference equality, its typed Equals being an
    /// overload like any other. The typed one is IEquatable's slot, behind
    /// its guard (EqualsGuard), and a class's descriptor says it is there
    /// (TypeFlagEquatable).
    /// </summary>
    private string KeyEqualsStub(Type? of = null, bool table = true)
    {
        // A TABLE OVER OBJECT ITSELF asks Equals(object), as .NET's
        // EqualityComparer<object>.Default does: an IEquatable<Point> is no
        // IEquatable<object>, and a Point's typed Equals is not its answer.
        // Only a type argument the code cannot name -- a shared copy's T,
        // spelt object -- is asked of the descriptor at run time.
        if (table && of is { Prim: Prim.Any, IsArray: false, IsPointer: false, CanonParam: -1, ParamName: null }) table = false;
        if (of is { Prim: Prim.String, IsArray: false, IsPointer: false })
        {
            return StringKeyEquals();
        }
        if (of is { IsArray: true, IsPointer: false })
        {
            return ArrayKeyEquals();
        }
        TypeSymbol? narrow = NarrowKey(of);
        string kind = table ? "__key_equals" : "__equals";
        string name = narrow is null ? kind : kind + "$" + TypeKey(narrow);

        if (narrow is null ? (table ? _hasKeyEquals : _hasEquals) : !_structHelpers.Add(name))
        {
            return name;
        }
        if (narrow is null && table) _hasKeyEquals = true;
        if (narrow is null && !table) _hasEquals = true;

        Function f = KeyFunction(name, narrow);
        VReg a = f.NewReg(IrTypes.Word, "a");
        VReg b = f.NewReg(IrTypes.Word, "b");

        f.Params.Add(a);
        f.Params.Add(b);
        Builder e = new(f, f.NewBlock("entry"));
        Block yes = f.NewBlock("keyes");
        Block differ = f.NewBlock("kediffer");
        Block first = f.NewBlock("kefirst");
        Block both = f.NewBlock("keboth");
        Block ask = f.NewBlock("keask");
        Block no = f.NewBlock("keno");

        e.Branch(e.Binary(Opcode.Eq, a, b), yes, differ);
        e.SetBlock(differ);
        e.Branch(a, first, no);
        e.SetBlock(first);
        e.Branch(b, both, no);
        e.SetBlock(both);

        VReg vt = e.Load(IrTypes.Word, a, 0);

        // A class is never a string, an array or a box: nothing to tell apart
        // before asking. What an interface holds may be any of them.
        if (narrow is { Kind: TypeKind.Class })
        {
            e.Jump(ask);
        }
        else
        {
            Block flat = f.NewBlock("keflat");
            Block text = f.NewBlock("ketext");
            Block texts = f.NewBlock("ketexts");
            VReg flags = Numbered(e, e.Load(IrType.I32, vt, AtAnchor(DescFlags)));

            e.Branch(e.Binary(Opcode.And, flags, 1), flat, ask);
            e.SetBlock(flat);
            e.Branch(e.Binary(Opcode.And, flags, 2), text, no);
            e.SetBlock(text);
            TextsEqual(e, a, b, texts, no);
        }

        e.SetBlock(ask);
        // A CLASS OR AN INTERFACE THE CODE NAMES is IEquatable of itself or is
        // asked Equals(object), as EqualityComparer<T>.Default chooses for
        // that T: a class whose subclass is IEquatable of the subclass, or an
        // interface a Point implements beside IEquatable<Point>, is no
        // IEquatable<T>. A generic copy's -- what it is over may be -- asks
        // the descriptor, as an unknown T does.
        bool named = narrow is not null && !GenericCopy(narrow);
        if (table && EquatableSlot is int typedSlot && !(named && TypedEquals(narrow!) is null))
        {
            // AN IEQUATABLE CLASS BY ITS TYPED Equals: known of a class whose
            // chain declares it, asked of the descriptor otherwise.
            Block typed = f.NewBlock("ketyped");
            if (narrow is { Kind: TypeKind.Class } && !GenericCopy(narrow) && TypedEquals(narrow) is not null)
            {
                e.Jump(typed);
            }
            else
            {
                Block plain = f.NewBlock("keplain");
                VReg classFlags = Numbered(e, e.Load(IrType.I32, vt, AtAnchor(DescFlags)));
                e.Branch(e.Binary(Opcode.And, classFlags, TypeFlagEquatable), typed, plain);
                e.SetBlock(plain);
                e.Ret(RegOperand.Of(AskSlot(e, a, vt, _b.EqualsSlot, narrow, IrType.I32, R(a), R(b))));
            }
            e.SetBlock(typed);
            SlotCalled((int)typedSlot);
            VReg fn = ReadSlot(e, vt, typedSlot);
            VReg answered = e.CallIndirect(R(fn), IrType.I32, new Operand[] { R(a), R(b) })!;
            e.Block.Instrs[^1].DispatchType = KeyDispatch(narrow);
            e.Ret(RegOperand.Of(answered));
        }
        else
        {
            e.Ret(RegOperand.Of(AskSlot(e, a, vt, _b.EqualsSlot, narrow, IrType.I32, R(a), R(b))));
        }
        e.SetBlock(yes);
        e.Ret(new ImmOperand(1, IrType.I32));
        e.SetBlock(no);
        e.Ret(new ImmOperand(0, IrType.I32));
        _m.Functions.Add(f);
        return name;
    }

    /// <summary>Whether a class is sealed, so nothing derived from it can answer otherwise.</summary>
    private static bool Sealed(TypeSymbol t) => t.Decl is TypeDecl d && d.Mods.HasFlag(Mods.Sealed) && !t.Structural;

    /// <summary>IEquatable's one slot, shared by every IEquatable&lt;X&gt; (FaceSlot); null where the library declares none.</summary>
    private int? EquatableSlot
    {
        get
        {
            if (!_equatableSlotKnown)
            {
                _equatableSlot = FaceSlot("IEquatable", 1);
                _equatableSlotKnown = true;
            }
            return _equatableSlot;
        }
    }

    private int? _equatableSlot;
    private bool _equatableSlotKnown;

    /// <summary>
    /// From a block where `a` is known to be a string and `b` an object: the
    /// answer, 1 when `b` is a string of the same text.
    /// </summary>
    private void TextsEqual(Builder e, VReg a, VReg b, Block texts, Block no)
    {
        VReg other = e.Load(IrTypes.Word, b, 0);
        VReg otherFlags = Numbered(e, e.Load(IrType.I32, other, AtAnchor(DescFlags)));

        e.Branch(e.Binary(Opcode.And, otherFlags, 2), texts, no);
        e.SetBlock(texts);

        MethodSymbol? equals = StringEqualsRoutine();
        MethodSymbol? compare = equals is null ? StringRoutine(Prelude.CompareMethod, 2) : null;

        if (equals is not null)
        {
            e.Ret(RegOperand.Of(e.Call(CallLabel(equals), IrTypes.Of(equals.Returns), R(a), R(b))!));
        }
        else if (compare is not null)
        {
            VReg order = e.Call(CallLabel(compare), IrTypes.Of(compare.Returns), R(a), R(b))!;

            e.Ret(RegOperand.Of(e.Binary(Opcode.Eq, R(order), new ImmOperand(0, order.Type), IrType.I32)));
        }
        else
        {
            e.Ret(new ImmOperand(0, IrType.I32));
        }
    }

    /// <summary>
    /// `__key_equals$$string`: a string asked, as the shared routine asks one --
    /// the same reference, or neither null and the other a string of the
    /// same text (object.Equals(s, o) may hand anything as the other).
    /// </summary>
    private string StringKeyEquals()
    {
        const string name = "__key_equals$$string";

        if (!_structHelpers.Add(name))
        {
            return name;
        }
        Function f = KeyFunction(name, null);
        VReg a = f.NewReg(IrTypes.Word, "a");
        VReg b = f.NewReg(IrTypes.Word, "b");

        f.Params.Add(a);
        f.Params.Add(b);
        Builder e = new(f, f.NewBlock("entry"));
        Block yes = f.NewBlock("skyes");
        Block differ = f.NewBlock("skdiffer");
        Block first = f.NewBlock("skfirst");
        Block both = f.NewBlock("skboth");
        Block texts = f.NewBlock("sktexts");
        Block no = f.NewBlock("skno");

        e.Branch(e.Binary(Opcode.Eq, a, b), yes, differ);
        e.SetBlock(differ);
        e.Branch(a, first, no);
        e.SetBlock(first);
        e.Branch(b, both, no);
        e.SetBlock(both);
        TextsEqual(e, a, b, texts, no);
        e.SetBlock(yes);
        e.Ret(new ImmOperand(1, IrType.I32));
        e.SetBlock(no);
        e.Ret(new ImmOperand(0, IrType.I32));
        _m.Functions.Add(f);
        return name;
    }

    /// <summary>`__key_equals$$array`: an array is only ever itself, as the shared routine finds.</summary>
    private string ArrayKeyEquals()
    {
        const string name = "__key_equals$$array";

        if (_structHelpers.Add(name))
        {
            Function f = KeyFunction(name, null);
            VReg a = f.NewReg(IrTypes.Word, "a");
            VReg b = f.NewReg(IrTypes.Word, "b");

            f.Params.Add(a);
            f.Params.Add(b);
            Builder e = new(f, f.NewBlock("entry"));
            e.Ret(RegOperand.Of(e.Binary(Opcode.Eq, a, b)));
            _m.Functions.Add(f);
        }
        return name;
    }

    /// <summary>
    /// The hash that goes with <see cref="KeyEqualsStub"/>: nothing for null,
    /// the text's for a string, the object's own GetHashCode through its slot,
    /// and for anything without slots the word it is. `of` as KeyEqualsStub's.
    /// </summary>
    private string KeyHashStub(Type? of = null)
    {
        bool text = of is { Prim: Prim.String, IsArray: false, IsPointer: false };
        bool array = of is { IsArray: true, IsPointer: false };
        TypeSymbol? narrow = text || array ? null : NarrowKey(of);
        string name = text ? "__key_hash$$string" : array ? "__key_hash$$array" : narrow is null ? "__key_hash" : "__key_hash$" + TypeKey(narrow);

        if (text || array || narrow is not null ? !_structHelpers.Add(name) : _hasKeyHash)
        {
            return name;
        }
        _hasKeyHash |= !text && !array && narrow is null;

        Function f = KeyFunction(name, narrow);
        VReg a = f.NewReg(IrTypes.Word, "a");

        f.Params.Add(a);
        Builder e = new(f, f.NewBlock("entry"));
        Block some = f.NewBlock("khsome");
        Block word = f.NewBlock("khword");
        Block none = f.NewBlock("khnone");

        e.Branch(a, some, none);
        e.SetBlock(some);

        if (text)
        {
            TextHash(e, a, word);
        }
        else if (array)
        {
            e.Jump(word);
        }
        else
        {
            Block ask = f.NewBlock("khask");
            VReg vt = e.Load(IrTypes.Word, a, 0);

            // A class is never a string, an array or a box (KeyEqualsStub).
            if (narrow is { Kind: TypeKind.Class })
            {
                e.Jump(ask);
            }
            else
            {
                Block flat = f.NewBlock("khflat");
                Block texts = f.NewBlock("khtext");
                VReg flags = Numbered(e, e.Load(IrType.I32, vt, AtAnchor(DescFlags)));

                e.Branch(e.Binary(Opcode.And, flags, 1), flat, ask);
                e.SetBlock(flat);
                e.Branch(e.Binary(Opcode.And, flags, 2), texts, word);
                e.SetBlock(texts);
                TextHash(e, a, word);
            }

            e.SetBlock(ask);
            if (SealedTarget(narrow, _b.HashSlot) is not null)
            {
                e.Ret(RegOperand.Of(AskSlot(e, a, vt, _b.HashSlot, narrow, IrType.I32, R(a))));
            }
            else
            {
                // OBJECT'S OWN HASH WITHOUT A CALL. A class that declares no
                // GetHashCode has object's in its slot (ObjectHashStub), and
                // that answers the word below -- so a slot holding it is
                // answered here, by the same shift, and only a hash of the
                // class's own is called. Every key of a table keyed by a
                // plain class went through the slot to three instructions.
                // Where the slot holds another copy of the stub (a library of
                // its own), the call answers as it did.
                SlotCalled((int)_b.HashSlot);
                VReg fn = ReadSlot(e, vt, _b.HashSlot);
                Block call = f.NewBlock("khcall");
                e.Branch(e.Binary(Opcode.Eq, R(fn), R(e.Address(ObjectHashStub())), IrType.I32), word, call);
                e.SetBlock(call);
                VReg answered = e.CallIndirect(R(fn), IrType.I32, new Operand[] { R(a) })!;
                e.Block.Instrs[^1].DispatchType = KeyDispatch(narrow);
                e.Ret(RegOperand.Of(answered));
            }
        }

        // IDENTITY, AS object.GetHashCode ANSWERS IT (ObjectHashStub): the
        // address without its low three bits. The address itself was what
        // this answered, which disagreed with an array's own GetHashCode --
        // and, handed back, made every key a comparer hashed look like an
        // argument returned to the caller, which the lifetime rules take for
        // an escape. A shifted address is a number.
        e.SetBlock(word);
        e.Ret(RegOperand.Of(e.Binary(Opcode.ShrU, IrTypes.Word == IrType.I64 ? e.Unary(Opcode.Trunc64, a) : a, 3)));
        e.SetBlock(none);
        e.Ret(new ImmOperand(0, IrType.I32));
        _m.Functions.Add(f);
        return name;
    }

    /// <summary>A string's hash, from a block where `a` is known to be one; the word's (`word`) where the library has none.</summary>
    private void TextHash(Builder e, VReg a, Block word)
    {
        MethodSymbol? hash = StringRoutine("KeyHash", 1);

        if (hash is not null)
        {
            e.Ret(RegOperand.Of(e.Call(CallLabel(hash), IrTypes.Of(hash.Returns), R(a))!));
        }
        else
        {
            e.Jump(word);
        }
    }

    /// <summary>A static routine of the library's String, if the library compiled has it.</summary>
    private MethodSymbol? StringRoutine(string method, int argCount)
    {
        if (!_b.Types.TryGetValue(Prelude.StringType, out TypeSymbol? type))
        {
            return null;
        }

        MethodSymbol? found = type.Methods
            .FirstOrDefault(m => m.Name == method && m.Static && m.Params.Count == argCount);

        if (found is not null)
        {
            Require(found);
        }
        return found;
    }

    // ---- a struct as a key -------------------------------------------------------------

    /// <summary>
    /// `__struct_equals$T(a, b)`: whether two T values are equal, as .NET's
    /// EqualityComparer&lt;T&gt;.Default has it -- T's own Equals(T); else its
    /// Equals(object), handed b boxed; else field by field (ValueType.Equals):
    /// numbers by their bits, strings and objects as the key stub compares
    /// them, a struct inside by its own. A struct is a block reached by
    /// pointer, and comparing the pointers made two equal values unequal
    /// after any copy: a Dictionary&lt;Guid, X&gt; never found a key again.
    /// </summary>
    private string StructEquals(TypeSymbol sym)
    {
        string name = "__struct_equals$" + TypeKey(sym);
        if (!_structHelpers.Add(name))
        {
            return name;
        }
        Function f = new(name, IrType.I32) { Coalescible = true };
        VReg a = f.NewReg(IrTypes.Word, "a"), b = f.NewReg(IrTypes.Word, "b");
        f.Params.Add(a);
        f.Params.Add(b);
        Function savedFn = _f; Builder savedB = _e; Dictionary<int, Block>? savedFail = _boundsFail; HelperContext context = EnterHelper();
        _f = f; _e = new Builder(f, f.NewBlock("entry")); _boundsFail = null;
        Node at = new MethodDecl { Name = name, Line = 0, Col = 0 };

        // A tuple's own Equals is written from this (EmitTupleMethod): its
        // items are compared here, never by asking it.
        bool tuple = IsTupleShape(sym);
        MethodSymbol? typed = tuple ? null : sym.Methods.FirstOrDefault(m => m.Name == "Equals" && !m.Static && m.Params.Count == 1
                                                            && !m.Params[0].ByRef && m.Params[0].Type.Symbol == sym);
        MethodSymbol? untyped = tuple ? null : sym.Methods.FirstOrDefault(m => m.Name == "Equals" && !m.Static && m.Params.Count == 1
                                                              && m.Params[0].Type.Prim == Prim.Any);
        if (typed is not null || untyped is not null)
        {
            MethodSymbol eq = typed ?? untyped!;
            Require(eq);
            VReg other = typed is not null ? b : Box(at, b, Type.Plain(sym, Prim.Void));
            VReg said = CallDirect(eq, IrTypes.Of(eq.Returns), new List<Operand> { R(a), R(other) })!;
            _e.Ret(R(_e.Binary(Opcode.Ne, R(said), Imm(0, said.Type), IrType.I32)));
        }
        else
        {
            Block differ = _f.NewBlock("sdiffer");
            foreach (FieldSymbol field in sym.Fields)
            {
                if (field.Static || field.Boxed)
                {
                    continue;
                }
                VReg same = SameField(at, a, b, field);
                Block next = _f.NewBlock("snext");
                _e.Branch(same, next, differ);
                _e.SetBlock(next);
            }
            _e.Ret(Imm(1, IrType.I32));
            _e.SetBlock(differ);
            _e.Ret(Imm(0, IrType.I32));
        }

        _m.Functions.Add(f);
        _f = savedFn; _e = savedB; _boundsFail = savedFail; LeaveHelper(context);
        return name;
    }

    /// <summary>
    /// A struct field of the block at `a`, as the block its fields are read
    /// from: where it is, for one held in line; the pointer stored there,
    /// for one that is a block of its own.
    /// </summary>
    private VReg FieldStruct(VReg a, FieldSymbol field)
        => field.Inline ? (field.Offset == 0 ? a : _e.Binary(Opcode.Add, a, field.Offset)) : _e.Load(IrTypes.Word, a, field.Offset);

    /// <summary>One field of two structs compared: 1 when they are the same.</summary>
    private VReg SameField(Node at, VReg a, VReg b, FieldSymbol field)
    {
        if (IsStructValue(field.Type))
        {
            VReg x = FieldStruct(a, field), y = FieldStruct(b, field);
            return _e.Call(StructEquals(StructOf(field.Type)), IrType.I32, R(x), R(y))!;
        }
        if (CouldBeObject(field.Type) || field.Type.IsNullableValue)
        {
            VReg x = _e.Load(IrTypes.Word, a, field.Offset), y = _e.Load(IrTypes.Word, b, field.Offset);
            return _e.Call(KeyEqualsStub(field.Type, table: false), IrType.I32, R(x), R(y))!;
        }
        // A FLOAT AS ITS OWN Equals: every NaN equal to every other, and
        // each zero to the other -- what EqualityComparer<double>.Default,
        // which ValueTuple and ValueType.Equals ask, answers.
        if (field.Type.Prim is Prim.F32 or Prim.F64)
        {
            VReg x = LoadPlace(new MemPlace(R(a), field.Offset, field.Type)), y = LoadPlace(new MemPlace(R(b), field.Offset, field.Type));
            VReg equal = _e.Binary(Opcode.FEq, R(x), R(y), IrType.I32);
            VReg bothNan = _e.Binary(Opcode.And, _e.Binary(Opcode.FNe, R(x), R(x), IrType.I32), _e.Binary(Opcode.FNe, R(y), R(y), IrType.I32));
            return _e.Binary(Opcode.Or, equal, bothNan);
        }
        // Any other number by its bits, read at its own width.
        VReg p = LoadPlace(new MemPlace(R(a), field.Offset, field.Type)), q = LoadPlace(new MemPlace(R(b), field.Offset, field.Type));
        return _e.Binary(Opcode.Eq, R(p), R(q), IrType.I32);
    }

    /// <summary>
    /// `__struct_hash$T(a)`: T's own GetHashCode(), or its fields' hashes
    /// combined -- the same fields StructEquals compares, so equal values
    /// hash the same.
    /// </summary>
    private string StructHash(TypeSymbol sym)
    {
        string name = "__struct_hash$" + TypeKey(sym);
        if (!_structHelpers.Add(name))
        {
            return name;
        }
        Function f = new(name, IrType.I32) { Coalescible = true };
        VReg a = f.NewReg(IrTypes.Word, "a");
        f.Params.Add(a);
        Function savedFn = _f; Builder savedB = _e; Dictionary<int, Block>? savedFail = _boundsFail; HelperContext context = EnterHelper();
        _f = f; _e = new Builder(f, f.NewBlock("entry")); _boundsFail = null;

        MethodSymbol? own = IsTupleShape(sym) ? null : sym.Methods.FirstOrDefault(m => m.Name == "GetHashCode" && !m.Static && m.Params.Count == 0);
        if (own is not null)
        {
            Require(own);
            VReg said = CallDirect(own, IrTypes.Of(own.Returns), new List<Operand> { R(a) })!;
            _e.Ret(R(said.Type == IrType.I32 ? said : _e.Unary(Opcode.Trunc64, R(said), IrType.I32)));
        }
        else
        {
            VReg h = _f.NewReg(IrType.I32, "h");
            _e.CopyTo(h, Imm(17, IrType.I32));
            foreach (FieldSymbol field in sym.Fields)
            {
                if (field.Static || field.Boxed)
                {
                    continue;
                }
                VReg v = FieldHashOf(a, field);
                _e.CopyTo(h, R(_e.Binary(Opcode.Add, R(_e.Binary(Opcode.Mul, R(h), Imm(31, IrType.I32), IrType.I32)), R(v), IrType.I32)));
            }
            _e.Ret(R(h));
        }

        _m.Functions.Add(f);
        _f = savedFn; _e = savedB; _boundsFail = savedFail; LeaveHelper(context);
        return name;
    }

    /// <summary>One field's hash, as its Equals sees it (SameField): the field of the block or object at `a`.</summary>
    private VReg FieldHashOf(VReg a, FieldSymbol field)
    {
        if (IsStructValue(field.Type))
        {
            return _e.Call(StructHash(StructOf(field.Type)), IrType.I32, R(FieldStruct(a, field)))!;
        }
        if (CouldBeObject(field.Type) || field.Type.IsNullableValue)
        {
            return _e.Call(KeyHashStub(field.Type), IrType.I32, R(_e.Load(IrTypes.Word, a, field.Offset)))!;
        }
        if (field.Type.Prim is Prim.F32 or Prim.F64)
        {
            bool wide = field.Type.Prim == Prim.F64;
            return FloatHash(_f, _e, Numbered(_e, _e.Load(wide ? IrType.I64 : IrType.I32, a, field.Offset, wide ? 8 : 4, false)), wide);
        }
        VReg w = LoadPlace(new MemPlace(R(a), field.Offset, field.Type));
        if (w.Type == IrType.I64)
        {
            VReg high = _e.Unary(Opcode.Trunc64, R(_e.Binary(Opcode.ShrU, R(w), Imm(32, IrType.I32), IrType.I64)), IrType.I32);
            return _e.Binary(Opcode.Xor, R(_e.Unary(Opcode.Trunc64, R(w), IrType.I32)), R(high), IrType.I32);
        }
        return w.Type == IrType.I32 ? w : _e.Unary(Opcode.Trunc64, R(w), IrType.I32);
    }

    /// <summary>
    /// A float's hash from its bits, as its Equals sees it: both zeros hash
    /// as one, and every NaN as one, so that equal values hash alike.
    /// </summary>
    private static VReg FloatHash(Function f, Builder e, VReg bits, bool wide)
    {
        IrType bitsType = wide ? IrType.I64 : IrType.I32;
        VReg result = f.NewReg(IrType.I32, "fhash");
        VReg magnitude = e.Binary(Opcode.And, R(bits), new ImmOperand(wide ? long.MaxValue : int.MaxValue, bitsType), bitsType);
        Block zero = f.NewBlock("fhzero"), nonzero = f.NewBlock("fhnonzero"), nan = f.NewBlock("fhnan"), finite = f.NewBlock("fhbits"), done = f.NewBlock("fhdone");
        e.Branch(e.Binary(Opcode.Eq, R(magnitude), new ImmOperand(0, bitsType), IrType.I32), zero, nonzero);
        e.SetBlock(zero);
        e.CopyTo(result, new ImmOperand(0, IrType.I32));
        e.Jump(done);
        e.SetBlock(nonzero);
        e.Branch(e.Binary(Opcode.GtU, R(magnitude), new ImmOperand(wide ? 0x7ff0000000000000L : 0x7f800000L, bitsType), IrType.I32), nan, finite);
        e.SetBlock(nan);
        e.CopyTo(result, new ImmOperand(wide ? 0x7ff00000 : 0x7f800000, IrType.I32));
        e.Jump(done);
        e.SetBlock(finite);
        e.CopyTo(result, R(wide
            ? e.Unary(Opcode.Trunc64, e.Binary(Opcode.Xor, bits, e.Binary(Opcode.ShrU, R(bits), new ImmOperand(32, IrType.I32), IrType.I64)))
            : bits));
        e.Jump(done);
        e.SetBlock(done);
        return result;
    }

    /// <summary>
    /// A struct's order for the default comparer: its own CompareTo(T), else
    /// its CompareTo(object) handed b boxed; null when it has neither -- an
    /// unordered struct sorts as all equal.
    /// </summary>
    private MethodSymbol? StructCompareTo(TypeSymbol sym, out bool boxed)
    {
        // A struct that cannot have one is not declared to say so (TypeSymbol.MayHave).
        if (!sym.MayHave("CompareTo"))
        {
            boxed = true;
            return null;
        }
        MethodSymbol? typed = sym.Methods.FirstOrDefault(m => m.Name == "CompareTo" && !m.Static && m.Params.Count == 1
                                                            && !m.Params[0].ByRef && m.Params[0].Type.Symbol == sym);
        boxed = typed is null;
        return typed ?? sym.Methods.FirstOrDefault(m => m.Name == "CompareTo" && !m.Static && m.Params.Count == 1
                                                     && m.Params[0].Type.Prim == Prim.Any);
    }

    /// <summary>Whether a class, or one it derives from, is IEquatable&lt;of&gt;, by its interfaces and theirs.</summary>
    private static bool Equatable(TypeSymbol t, TypeSymbol of)
    {
        Stack<TypeSymbol> faces = new();
        for (TypeSymbol? at = t; at is not null; at = at.Base)
            foreach (TypeSymbol face in at.Interfaces) faces.Push(face);
        HashSet<TypeSymbol> seen = new(ReferenceEqualityComparer.Instance);
        while (faces.TryPop(out TypeSymbol? face))
        {
            if (!seen.Add(face)) continue;
            if (face.Decl is { Template: "IEquatable", TemplateArgs: [TypeRef arg] } && arg.Name == of.Name) return true;
            foreach (TypeSymbol inner in face.Interfaces) faces.Push(inner);
        }
        return false;
    }

    /// <summary>Whether a value of this type could be an object with slots to ask.</summary>
    private static bool CouldBeObject(Type t)
        => t.Prim is Prim.String or Prim.Any or Prim.NullLiteral || t.ParamName is not null
        || t.Symbol is { Kind: TypeKind.Class or TypeKind.Interface } || t.IsArray;

    /// <summary>
    /// The typed Equals a class is IEquatable&lt;X&gt; by, X a class: the
    /// `Equals(X)` nearest it in its chain, for an X it or an ancestor is
    /// IEquatable of. Asked of the declarations alone, so every unit answers
    /// alike for a class whose bodies are another's.
    /// </summary>
    private static MethodSymbol? TypedEquals(TypeSymbol t)
    {
        for (TypeSymbol? at = t; at is not null; at = at.Base)
        {
            MethodSymbol? typed = at.Methods.FirstOrDefault(
                m => m.Name == "Equals" && !m.Static && !m.Abstract && m.Params.Count == 1
                  && m.Returns.Prim == Prim.Bool && m.Params[0].Type.Symbol is { Kind: TypeKind.Class } of
                  && Equatable(t, of));
            if (typed is not null) return typed;
        }
        return null;
    }

    /// <summary>
    /// What IEquatable's slot holds for a class that is IEquatable&lt;X&gt; by
    /// an `Equals(X)` (TypedEquals): that method, asked first whether what
    /// it was handed IS an X. An interface call hands it an X or null, which
    /// pass straight through; a table's question (KeyEqualsStub) hands it
    /// anything at all, and a LocalSym compared with a FieldSym is not equal
    /// to it rather than read as though it were one. object's Equals slot is
    /// not this: object.Equals of a class that wrote no Equals(object) is
    /// reference equality, as .NET's is.
    /// </summary>
    private string? EqualsGuard(TypeSymbol t)
    {
        if (TypedEquals(t) is not MethodSymbol typed)
        {
            return null;
        }

        string label = "__equals_as_" + Safe(t.Name);

        if (_m.Functions.Any(had => had.Name == label))
        {
            return label;
        }

        Require(typed);

        Function f = new(label, IrType.I32) { Coalescible = true };
        VReg self = f.NewReg(IrTypes.Word, "this");
        VReg other = f.NewReg(IrTypes.Word, "other");

        f.Params.Add(self);
        f.Params.Add(other);

        Function savedF = _f;
        Builder savedE = _e;
        // Built as nobody's (EnterHelper): no failure block, rule or `checked` of the asker's.
        Dictionary<int, Block>? savedFail = _boundsFail; _boundsFail = null; HelperContext context = EnterHelper();

        _f = f;
        _e = new Builder(f, f.NewBlock("entry"));

        Block test = f.NewBlock("egtest");
        Block ask = f.NewBlock("egask");
        Block no = f.NewBlock("egno");

        _e.Branch(other, test, ask);
        _e.SetBlock(test);
        _e.Branch(TypeTest(other, typed.Params[0].Type.Symbol!), ask, no);
        _e.SetBlock(ask);
        _e.Ret(RegOperand.Of(_e.Call(CallLabel(typed), IrType.I32, R(self), R(other))!));
        _e.SetBlock(no);
        _e.Ret(new ImmOperand(0, IrType.I32));

        _f = savedF;
        _e = savedE;
        _boundsFail = savedFail; LeaveHelper(context);
        _m.Functions.Add(f);
        return label;
    }

    // ---- delegates ----------------------------------------------------------------
    //
    // A DELEGATE IS EQUAL TO ANOTHER OF THE SAME METHOD ON THE SAME TARGET,
    // which is .NET's Delegate.Equals and what `-=` finds the delegate to take
    // out by. A closure the checker writes for a lambda or a method group is a
    // class with fields and an Invoke and nothing else, so what its Equals and
    // GetHashCode slots hold is written here: the runtime's comparison
    // (Runtime.DelegateEquals, Runtime.GroupEquals, Runtime.DelegateHash).

    /// <summary>A closure the checker made of a lambda or a method group, as a delegate.</summary>
    private static bool DelegateClosure(TypeSymbol t)
        => t.Decl?.LocalOnly == true && t.Name.StartsWith("Lambda$", StringComparison.Ordinal)
        && t.Interfaces.Any(face => face.Decl?.IsDelegate == true);

    /// <summary>
    /// A LAMBDA THAT HOLDS A COPY OF A PARAMETER is a delegate of one call's
    /// worth of that parameter. .NET hoists a captured parameter into a
    /// display object made when the method is entered, and the delegate's
    /// target is that object: a lambda made in two calls of the method is
    /// two targets, and the two are not equal whatever the values. A captured
    /// local is a cell here, one per scope entered, and its address says the
    /// same of it; a parameter nothing writes is copied into the closure
    /// instead (Binder.SettleCapturedCells), and the copy says nothing of
    /// which call made it -- so such a closure is equal only to itself, and
    /// hashes as itself.
    /// </summary>
    private static bool CapturesByValue(TypeSymbol t)
        => t.DelegateGroup is null
        && t.Fields.Any(f => !f.Static && !f.Boxed && f.Name != "$this" && f.Name != "$target");

    /// <summary>
    /// What a delegate closure's Equals slot holds. A lambda's: equal to a
    /// closure of the same class holding the same words (the same lambda over
    /// the same captures), Runtime.DelegateEquals. A method group's: one
    /// routine for each METHOD, `__group_equals$` and its identity, shared by
    /// every closure of that method whichever class converted it -- one class
    /// per converting type, and per unit -- so that the routine's address in
    /// the slot is the method's identity, which Runtime.GroupEquals compares
    /// along with the target. Null without the runtime's routines.
    /// </summary>
    private string? DelegateEqualsStub(TypeSymbol t)
    {
        if (CapturesByValue(t))
        {
            return null;
        }
        bool group = t.DelegateGroup is not null;
        MethodSymbol? same = group ? RuntimeMethod("GroupEquals", 3) : RuntimeMethod("DelegateEquals", 2);
        if (same is null)
        {
            return null;
        }
        string label = group ? "__group_equals$" + t.DelegateGroup : "__delegate_equals";
        if (!_structHelpers.Add(label))
        {
            return label;
        }
        Require(same);
        Function f = new(label, IrType.I32) { Coalescible = true };
        VReg self = f.NewReg(IrTypes.Word, "this");
        VReg other = f.NewReg(IrTypes.Word, "other");
        f.Params.Add(self);
        f.Params.Add(other);
        Builder e = new(f, f.NewBlock("entry"));
        // The routine reads the Equals slot it is handed.
        if (group) SlotCalled(_b.EqualsSlot);
        VReg said = group
            ? e.Call(CallLabel(same), IrType.I32, R(self), R(other), new ImmOperand(SlotFromAnchor(_b.EqualsSlot), IrType.I32))!
            : e.Call(CallLabel(same), IrType.I32, R(self), R(other))!;
        e.Ret(RegOperand.Of(said));
        _m.Functions.Add(f);
        return label;
    }

    /// <summary>
    /// What a delegate closure's GetHashCode slot holds: Runtime.DelegateHash
    /// of it, told -- for a method group's -- the address of its method's
    /// Equals routine (DelegateEqualsStub), so that equal delegates of two
    /// classes hash alike. Null without the runtime's routine.
    /// </summary>
    private string? DelegateHashStub(TypeSymbol t)
    {
        if (CapturesByValue(t))
        {
            return null;
        }
        MethodSymbol? hash = RuntimeMethod("DelegateHash", 2);
        string? identity = t.DelegateGroup is null ? null : DelegateEqualsStub(t);
        if (hash is null || (t.DelegateGroup is not null && identity is null))
        {
            return null;
        }
        string label = identity is null ? "__delegate_hash" : "__group_hash$" + t.DelegateGroup;
        if (!_structHelpers.Add(label))
        {
            return label;
        }
        Require(hash);
        Function f = new(label, IrType.I32) { Coalescible = true };
        VReg self = f.NewReg(IrTypes.Word, "this");
        f.Params.Add(self);
        Builder e = new(f, f.NewBlock("entry"));
        Operand which = identity is null ? (Operand)new ImmOperand(0, IrTypes.Word) : R(WordAddress(e, identity));
        e.Ret(RegOperand.Of(e.Call(CallLabel(hash), IrType.I32, R(self), which)!));
        _m.Functions.Add(f);
        return label;
    }

    // ---- tuples -----------------------------------------------------------------
    //
    // A TUPLE IS EQUAL TO A TUPLE OF EQUAL THINGS, which is the whole reason to
    // key a table by one: `_shortReg[(vreg, instr)]` is looked up with a tuple
    // made for the question, never the one that went in. The class the checker
    // writes for a shape has fields and nothing else, so its two routines are
    // written here, field by field.

    private static bool IsTupleShape(TypeSymbol t)
        => t.Name.StartsWith(TypeRef.Tuple + "$", StringComparison.Ordinal);

    /// <summary>
    /// A tuple's text, as ValueTuple writes it: `(1, two, 3.5)`, each item as
    /// `"" + item` would show it -- a null one as nothing at all.
    /// </summary>
    private string TupleToString(TypeSymbol shape)
    {
        string label = "__tuple_tostring_" + Safe(shape.Name);

        if (_m.Functions.Any(had => had.Name == label))
        {
            return label;
        }

        // A SHAPE NO VALUE IS EVER BUILT OF -- an element that is a pointer, a
        // function pointer, a type that failed to resolve, or a bare type
        // parameter (a template's `ValueTuple$T$U`; shared code holds __canon
        // instead) -- says its type's name, as any object does.
        if (shape.Fields.Any(fd => !fd.Static && (fd.Type.IsError || fd.Type.IsPointer || fd.Type.Function is not null
                                                  || fd.Type.Prim == Prim.Void && fd.Type.Symbol is null && !fd.Type.IsArray)))
        {
            return ObjectToStringStub();
        }

        Function f = new(label, IrTypes.Word) { Coalescible = true };
        VReg self = f.NewReg(IrTypes.Word, "this");
        f.Params.Add(self);
        Builder e = new(f, f.NewBlock("entry"));

        Function savedF = _f;
        Builder savedE = _e;
        // Built as nobody's (EnterHelper): no failure block, rule or `checked` of the asker's.
        Dictionary<int, Block>? savedFail = _boundsFail; _boundsFail = null; HelperContext context = EnterHelper();
        _f = f;
        _e = e;

        // `this` is the tuple's bytes: a ValueTuple is a struct.
        LiteralExpr at = new() { Kind = Lit.Int, Text = "0", Line = 0, Col = 0 };
        VReg text = e.Address(InternString("("));
        List<FieldSymbol> items = shape.Fields.Where(fd => !fd.Static).ToList();
        for (int i = 0; i < items.Count; i++)
        {
            if (i > 0)
            {
                text = StringBinary(at, BinOp.Add, text, e.Address(InternString(", ")));
            }
            VReg item = LoadPlace(PlaceOfField(items[i], self, at));
            if (CouldBeObject(items[i].Type))
            {
                // A null item is no text, as ValueTuple's `Item?.ToString()`.
                VReg said = f.NewReg(IrTypes.Word, "titem");
                Block some = f.NewBlock("tisome"), none = f.NewBlock("tinone"), joined = f.NewBlock("tijoin");
                e.Branch(item, some, none);
                e.SetBlock(some);
                e.CopyTo(said, R(Stringify(at, item, items[i].Type)));
                e.Jump(joined);
                e.SetBlock(none);
                e.CopyTo(said, R(e.Address(InternString(""))));
                e.Jump(joined);
                e.SetBlock(joined);
                text = StringBinary(at, BinOp.Add, text, said);
                continue;
            }
            text = StringBinary(at, BinOp.Add, text, Stringify(at, item, items[i].Type));
        }
        text = StringBinary(at, BinOp.Add, text, e.Address(InternString(")")));
        e.Ret(RegOperand.Of(text));

        _f = savedF;
        _e = savedE;
        _boundsFail = savedFail; LeaveHelper(context);
        _m.Functions.Add(f);
        return label;
    }

    // ---- order ------------------------------------------------------------------

    private bool _hasKeyCompare, _hasObjectCompare;

    /// <summary>
    /// The CompareTo a class wrote, reached at the shared slot as well as at
    /// whatever interface it was written for. The one that takes its own type
    /// when there are two.
    /// </summary>
    private string? OwnCompare(TypeSymbol t)
    {
        for (TypeSymbol? at = t; at is not null; at = at.Base)
        {
            List<MethodSymbol> found = at.Methods
                .Where(m => m.Name == "CompareTo" && !m.Static && m.Params.Count == 1
                         && m.Decl?.Body is not null && m.Returns.Prim == Prim.I32
                         && CouldBeObject(m.Params[0].Type)).ToList();

            if (found.Count > 0)
            {
                MethodSymbol chosen = found.FirstOrDefault(m => m.Params[0].Type.Symbol == at) ?? found[0];

                Require(chosen);
                return CallLabel(chosen);
            }
        }
        return null;
    }

    /// <summary>What .NET's default comparer says of two objects neither of which has an order.</summary>
    private const string NotComparable = "At least one object must implement IComparable.";

    /// <summary>
    /// A CLASS WITH NO ORDER OF ITS OWN -- an array, a struct's box without
    /// one -- as .NET's Comparer.Default has it: itself equal to itself and
    /// after null; past that the other one is asked and its answer turned
    /// round, a string as String.CompareTo(object) refusing it, and where
    /// the other has no order either, both are refused. By where each lived
    /// it was an order .NET never gives, and sorting such objects sorted.
    /// </summary>
    private string ObjectCompareStub()
    {
        const string name = ObjectCompareName;

        if (!_hasObjectCompare)
        {
            _hasObjectCompare = true;
            Function f = new(name, IrType.I32) { Coalescible = true };
            VReg a = f.NewReg(IrTypes.Word, "this");
            VReg b = f.NewReg(IrTypes.Word, "other");

            f.Params.Add(a);
            f.Params.Add(b);
            Builder e = new(f, f.NewBlock("entry"));
            Block same = f.NewBlock("ocsame"), differ = f.NewBlock("ocdiffer"), after = f.NewBlock("ocafter");
            Block some = f.NewBlock("ocsome"), slotted = f.NewBlock("ocslot"), flat = f.NewBlock("ocflat");
            Block text = f.NewBlock("octext"), ask = f.NewBlock("ocask"), none = f.NewBlock("ocnone");

            e.Branch(e.Binary(Opcode.Eq, a, b), same, differ);
            e.SetBlock(same);
            e.Ret(new ImmOperand(0, IrType.I32));
            e.SetBlock(differ);
            e.Branch(b, some, after);
            e.SetBlock(after);
            e.Ret(new ImmOperand(1, IrType.I32));

            // A string or an array has no slots to ask (KeyCompareStub).
            e.SetBlock(some);
            VReg vt = e.Load(IrTypes.Word, b, 0);
            VReg flags = Numbered(e, e.Load(IrType.I32, vt, AtAnchor(DescFlags)));
            e.Branch(e.Binary(Opcode.And, flags, 1), flat, slotted);
            e.SetBlock(flat);
            e.Branch(e.Binary(Opcode.And, flags, 2), text, none);
            e.SetBlock(text);
            Refuse(e, "Object must be of type String.");

            e.SetBlock(slotted);
            SlotCalled((int)_b.CompareSlot);
            VReg fn = ReadSlot(e, vt, _b.CompareSlot);
            e.Branch(e.Binary(Opcode.Eq, fn, e.Address(name)), none, ask);
            e.SetBlock(ask);
            VReg answered = e.CallIndirect(R(fn), IrType.I32, new Operand[] { R(b), R(a) })!;
            e.Block.Instrs[^1].DispatchType = KeyDispatch(null);
            e.Ret(RegOperand.Of(e.Binary(Opcode.Sub, Imm(0, IrType.I32), R(answered), IrType.I32)));

            e.SetBlock(none);
            Refuse(e, NotComparable);
            _m.Functions.Add(f);
        }
        return name;
    }

    /// <summary>A struct with no order of its own compared by the default order: refused, as .NET refuses it.</summary>
    private void RefuseUnordered()
    {
        Refuse(_e, NotComparable);
        _e.SetBlock(_f.NewBlock("afterrefused"));
    }

    /// <summary>Returns -1, 0 or 1 for two registers of one width.</summary>
    private static void EmitOrder(Function f, Builder e, VReg a, VReg b, bool unsigned)
    {
        Block less = f.NewBlock("orless");
        Block rest = f.NewBlock("orrest");
        Block more = f.NewBlock("ormore");
        Block same = f.NewBlock("orsame");

        e.Branch(e.Binary(unsigned ? Opcode.LtU : Opcode.LtS, RegOperand.Of(a), RegOperand.Of(b), IrType.I32), less, rest);
        e.SetBlock(less);
        e.Ret(new ImmOperand(-1, IrType.I32));
        e.SetBlock(rest);
        e.Branch(e.Binary(Opcode.Eq, RegOperand.Of(a), RegOperand.Of(b), IrType.I32), same, more);
        e.SetBlock(same);
        e.Ret(new ImmOperand(0, IrType.I32));
        e.SetBlock(more);
        e.Ret(new ImmOperand(1, IrType.I32));
    }

    /// <summary>
    /// The default order of two keys, as .NET's default comparer has it: null
    /// before anything, strings as text (anything else beside one refused),
    /// an array as an object with no order (ObjectCompareStub), and otherwise
    /// the first one's own CompareTo through the shared slot. `of` as
    /// KeyEqualsStub's.
    /// </summary>
    private string KeyCompareStub(Type? of = null)
    {
        bool text = of is { Prim: Prim.String, IsArray: false, IsPointer: false };
        bool array = of is { IsArray: true, IsPointer: false };
        TypeSymbol? narrow = text || array ? null : NarrowKey(of);
        string name = text ? "__key_compare$$string" : array ? "__key_compare$$array" : narrow is null ? "__key_compare" : "__key_compare$" + TypeKey(narrow);

        if (text || array || narrow is not null ? !_structHelpers.Add(name) : _hasKeyCompare)
        {
            return name;
        }
        _hasKeyCompare |= !text && !array && narrow is null;

        Function f = KeyFunction(name, narrow);
        VReg a = f.NewReg(IrTypes.Word, "a");
        VReg b = f.NewReg(IrTypes.Word, "b");

        f.Params.Add(a);
        f.Params.Add(b);
        Builder e = new(f, f.NewBlock("entry"));
        Block same = f.NewBlock("kcsame");
        Block differ = f.NewBlock("kcdiffer");
        Block first = f.NewBlock("kcfirst");
        Block both = f.NewBlock("kcboth");
        Block word = f.NewBlock("kcword");
        Block less = f.NewBlock("kcless");
        Block more = f.NewBlock("kcmore");

        e.Branch(e.Binary(Opcode.Eq, a, b), same, differ);
        e.SetBlock(differ);
        e.Branch(a, first, less);
        e.SetBlock(first);
        e.Branch(b, both, more);
        e.SetBlock(both);

        if (text)
        {
            TextOrder(e, a, b, word);
        }
        else if (array)
        {
            // An array has no order (ObjectCompareStub).
            e.Ret(RegOperand.Of(e.Call(ObjectCompareStub(), IrType.I32, R(a), R(b))!));
        }
        else
        {
            Block ask = f.NewBlock("kcask");
            VReg vt = e.Load(IrTypes.Word, a, 0);

            // A class is never a string, an array or a box (KeyEqualsStub).
            if (narrow is { Kind: TypeKind.Class })
            {
                e.Jump(ask);
            }
            else
            {
                Block flat = f.NewBlock("kcflat");
                Block texts = f.NewBlock("kctext");
                Block arrays = f.NewBlock("kcarray");
                Block bothText = f.NewBlock("kctexts");
                Block notText = f.NewBlock("kcnottext");
                Block slotted = f.NewBlock("kcslotted");
                VReg flags = Numbered(e, e.Load(IrType.I32, vt, AtAnchor(DescFlags)));

                e.Branch(e.Binary(Opcode.And, flags, 1), flat, ask);
                e.SetBlock(flat);
                e.Branch(e.Binary(Opcode.And, flags, 2), texts, arrays);
                // A STRING ORDERS ONLY STRINGS: anything else is refused as
                // String.CompareTo(object) refuses it. Read as text, an
                // object's fields were characters and its order theirs.
                e.SetBlock(texts);
                VReg theirs = Numbered(e, e.Load(IrType.I32, e.Load(IrTypes.Word, b, 0), AtAnchor(DescFlags)));
                e.Branch(e.Binary(Opcode.And, theirs, 1), slotted, notText);
                e.SetBlock(slotted);
                e.Branch(e.Binary(Opcode.And, theirs, 2), bothText, notText);
                e.SetBlock(bothText);
                TextOrder(e, a, b, word);
                e.SetBlock(notText);
                Refuse(e, "Object must be of type String.");
                e.SetBlock(arrays);
                e.Ret(RegOperand.Of(e.Call(ObjectCompareStub(), IrType.I32, R(a), R(b))!));
            }

            e.SetBlock(ask);
            e.Ret(RegOperand.Of(AskSlot(e, a, vt, _b.CompareSlot, narrow, IrType.I32, R(a), R(b))));
        }

        e.SetBlock(word);
        EmitOrder(f, e, a, b, unsigned: true);
        e.SetBlock(same);
        e.Ret(new ImmOperand(0, IrType.I32));
        e.SetBlock(less);
        e.Ret(new ImmOperand(-1, IrType.I32));
        e.SetBlock(more);
        e.Ret(new ImmOperand(1, IrType.I32));
        _m.Functions.Add(f);
        return name;
    }

    /// <summary>Two strings' order, from a block where `a` is known to be one; by their words (`word`) where the library has no Compare.</summary>
    private void TextOrder(Builder e, VReg a, VReg b, Block word)
    {
        MethodSymbol? compare = StringRoutine(Prelude.CompareMethod, 2);

        if (compare is not null)
        {
            e.Ret(RegOperand.Of(e.Call(CallLabel(compare), IrTypes.Of(compare.Returns), R(a), R(b))!));
        }
        else
        {
            e.Jump(word);
        }
    }

    /// <summary>
    /// `__tuple_compare_T(a, b)`: ValueTuple's CompareTo over two tuples'
    /// bytes -- each item in turn by Comparer&lt;T&gt;.Default (ItemOrder), the
    /// first that differs deciding.
    /// </summary>
    private string TupleCompare(TypeSymbol shape)
    {
        string label = "__tuple_compare_" + Safe(shape.Name);
        if (!_structHelpers.Add(label))
        {
            return label;
        }

        Function f = new(label, IrType.I32) { Coalescible = true };
        VReg self = f.NewReg(IrTypes.Word, "this");
        VReg other = f.NewReg(IrTypes.Word, "other");
        f.Params.Add(self);
        f.Params.Add(other);
        Function savedFn = _f; Builder savedB = _e; Dictionary<int, Block>? savedFail = _boundsFail; HelperContext context = EnterHelper();
        _f = f; _e = new Builder(f, f.NewBlock("entry")); _boundsFail = null;
        Node at = new MethodDecl { Name = label, Line = 0, Col = 0 };

        foreach (FieldSymbol field in shape.Fields.Where(fd => !fd.Static))
        {
            VReg order = ItemOrder(at, LoadPlace(PlaceOfField(field, self, at)), LoadPlace(PlaceOfField(field, other, at)), field.Type);
            Block answer = f.NewBlock("tcanswer"), next = f.NewBlock("tcnext");
            _e.Branch(order, answer, next);
            _e.SetBlock(answer);
            _e.Ret(R(order));
            _e.SetBlock(next);
        }
        _e.Ret(new ImmOperand(0, IrType.I32));
        _m.Functions.Add(f);
        _f = savedFn; _e = savedB; _boundsFail = savedFail; LeaveHelper(context);
        return label;
    }

    /// <summary>
    /// Two values in Comparer&lt;T&gt;.Default's order, as -1, 0 or 1: an object
    /// by its CompareTo (null first), a nullable value with no value first
    /// and then by its value, a struct by its own CompareTo (none: refused), a
    /// float with NaN before everything and equal to itself, an integer by
    /// its value, signed or not.
    /// </summary>
    private VReg ItemOrder(Node at, VReg x, VReg y, Type of)
    {
        VReg order = _f.NewReg(IrType.I32, "order");
        Block done = _f.NewBlock("orddone");
        if (CouldBeObject(of))
        {
            _e.CopyTo(order, R(_e.Call(KeyCompareStub(of), IrType.I32, R(x), R(y))!));
        }
        else if (of.IsNullableValue)
        {
            VReg hasX = HasValue(x), hasY = HasValue(y);
            Block both = _f.NewBlock("ordboth");
            _e.CopyTo(order, R(_e.Binary(Opcode.Sub, R(hasX), R(hasY), IrType.I32)));
            _e.Branch(_e.Binary(Opcode.And, R(hasX), R(hasY), IrType.I32), both, done);
            _e.SetBlock(both);
            _e.CopyTo(order, R(ItemOrder(at, NullableRead(x, of), NullableRead(y, of), of.Underlying)));
        }
        else if (IsStructValue(of))
        {
            _e.CopyTo(order, Imm(0, IrType.I32));
            if (StructCompareTo(StructOf(of), out bool boxed) is MethodSymbol own)
            {
                Require(own);
                VReg them = boxed ? BoxValue(at, y, of) : y;
                VReg said = CallDirect(own, IrType.I32, new List<Operand> { R(x), R(them) })!;
                _e.CopyTo(order, R(said.Type == IrType.I32 ? said : _e.Unary(Opcode.Trunc64, R(said), IrType.I32)));
            }
            else
            {
                RefuseUnordered();
            }
        }
        else if (of.Prim is Prim.F32 or Prim.F64)
        {
            Block notLess = _f.NewBlock("ordfnl"), notMore = _f.NewBlock("ordfnm"), unordered = _f.NewBlock("ordfnan");
            _e.CopyTo(order, Imm(-1, IrType.I32));
            _e.Branch(_e.Binary(Opcode.FLt, R(x), R(y), IrType.I32), done, notLess);
            _e.SetBlock(notLess);
            _e.CopyTo(order, Imm(1, IrType.I32));
            _e.Branch(_e.Binary(Opcode.FGt, R(x), R(y), IrType.I32), done, notMore);
            _e.SetBlock(notMore);
            _e.CopyTo(order, Imm(0, IrType.I32));
            _e.Branch(_e.Binary(Opcode.FEq, R(x), R(y), IrType.I32), done, unordered);
            // One or both NaN: NaN first, and equal to NaN.
            _e.SetBlock(unordered);
            VReg nanX = _e.Binary(Opcode.FNe, R(x), R(x), IrType.I32), nanY = _e.Binary(Opcode.FNe, R(y), R(y), IrType.I32);
            _e.CopyTo(order, R(_e.Binary(Opcode.Sub, R(nanY), R(nanX), IrType.I32)));
        }
        else
        {
            bool unsigned = of.IsUnsigned || of.Prim is Prim.Bool or Prim.Char;
            VReg less = _e.Binary(unsigned ? Opcode.LtU : Opcode.LtS, R(x), R(y), IrType.I32);
            VReg more = _e.Binary(unsigned ? Opcode.GtU : Opcode.GtS, R(x), R(y), IrType.I32);
            _e.CopyTo(order, R(_e.Binary(Opcode.Sub, R(more), R(less), IrType.I32)));
        }
        _e.Jump(done);
        _e.SetBlock(done);
        return order;
    }

    /// <summary>A boxed value's hash: the value, so that equal boxes hash alike.</summary>
    private string BoxHash(Type of, string name)
    {
        // An instantiation of shared code hashes as its canonical copy does (BoxEquals).
        if (BoxedBlock(of) && of.Symbol is { } sharing && SharedStructCanon(sharing) is { } canonHash)
            return BoxHash(Type.Plain(canonHash, Prim.Void), BoxKey(Type.Plain(canonHash, Prim.Void)));
        string label = "__box_hash_" + Safe(name);
        if (!_structHelpers.Add(label)) return label;
        Function f = new(label, IrType.I32) { Coalescible = true };
        VReg self = f.NewReg(IrTypes.Word, "this");

        f.Params.Add(self);
        Builder e = new(f, f.NewBlock("entry"));

        if (BoxSlot(of).IsFloat())
        {
            // Equality canonicalizes signed zero and every NaN payload;
            // hashing must do the same. Hash values are implementation
            // details, but equal boxed values must always share one.
            bool wide = BoxSlot(of) == IrType.F64;
            IrType bitsType = wide ? IrType.I64 : IrType.I32;
            VReg bits = Numbered(e, e.Load(bitsType, self, _t.ObjectHeaderBytes, wide ? 8 : 4, false));
            VReg magnitude = e.Binary(Opcode.And, R(bits),
                new ImmOperand(wide ? long.MaxValue : int.MaxValue, bitsType), bitsType);
            Block zero = f.NewBlock("hashzero"), nonzero = f.NewBlock("hashnonzero");
            e.Branch(e.Binary(Opcode.Eq, R(magnitude), new ImmOperand(0, bitsType), IrType.I32), zero, nonzero);
            e.SetBlock(zero);
            e.Ret(new ImmOperand(0, IrType.I32));
            e.SetBlock(nonzero);
            Block nan = f.NewBlock("hashnan"), finite = f.NewBlock("hashbits");
            e.Branch(e.Binary(Opcode.GtU, R(magnitude),
                new ImmOperand(wide ? 0x7ff0000000000000L : 0x7f800000L, bitsType), IrType.I32), nan, finite);
            e.SetBlock(nan);
            e.Ret(new ImmOperand(wide ? 0x7ff00000 : 0x7f800000, IrType.I32));
            e.SetBlock(finite);
            if (wide)
            {
                VReg high = e.Binary(Opcode.ShrU, R(bits), new ImmOperand(32, IrType.I32), IrType.I64);
                e.Ret(R(e.Unary(Opcode.Trunc64, e.Binary(Opcode.Xor, bits, high))));
            }
            else e.Ret(R(bits));
            _m.Functions.Add(f);
            return label;
        }

        if (BoxedBlock(of))
        {
            // A struct by its fields, as its Equals is (StructHash).
            e.Ret(RegOperand.Of(e.Call(StructHash(of.Symbol!), IrType.I32, R(e.Binary(Opcode.Add, self, _t.ObjectHeaderBytes)))!));
            _m.Functions.Add(f);
            return label;
        }
        e.Ret(RegOperand.Of(Numbered(e, e.Load(IrType.I32, self, _t.ObjectHeaderBytes, Math.Min(4, Math.Max(1, of.Size)), false), NeverAddress(of))));
        _m.Functions.Add(f);
        return label;
    }
}
