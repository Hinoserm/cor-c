#nullable enable
using Corsac.Lang.Ir;

namespace Corsac.Lang.Lower;

using Block = Corsac.Lang.Ir.Block;
using AstBlock = Corsac.Lang.Block;

public sealed partial class Lowering
{
    /// <summary>Expressions whose rewrite is being emitted right now, so a rewrite containing itself terminates.</summary>
    private readonly HashSet<Expr> _rewriting = new(ReferenceEqualityComparer.Instance);

    private static RegOperand R(VReg v) => RegOperand.Of(v);
    private static ImmOperand Imm(long v, IrType t) => new(v, t);

    /// <summary>
    /// Evaluates an expression to a register holding its canonical value:
    /// narrow integers extended to 32 bits per their signedness, bools 0 or
    /// 1, references as words, and anything the binder marked boxed or viewed
    /// already wrapped.
    /// </summary>
    private VReg Eval(Expr e)
    {
        VReg v;
        if (_b.Rewrites.TryGetValue(e, out Expr? instead) && _rewriting.Add(e))
        {
            // THROUGH Eval AND NOT EvalCore, so that whatever the checker
            // recorded about the expression it wrote -- a box, a view -- is
            // applied to it. A conversion that both rewrites a node and wraps
            // the result has nowhere else to put the wrapping: hanging it on
            // the ORIGINAL node would wrap it again inside its own replacement,
            // where the original is still evaluated for what it is.
            v = Eval(instead);
            _rewriting.Remove(e);
        }
        else
        {
            v = EvalCore(e);
        }

        if (_b.Boxes.Contains(e))
        {
            // Into the Nullable it is wanted as, converted first: an int
            // argument for a ulong? is a ulong in a ulong?'s shape.
            Type had = _b.TypeOf(e);
            if (_b.BoxedAs.TryGetValue(e, out Type? into) && into.IsNullableValue && !into.Underlying.Equals(had.AsNonNullable()))
            {
                v = Box(e, Convert(e, v, had, into.Underlying), into);
            }
            else
            {
                v = Box(e, v, had);
            }
        }

        return v;
    }

    /// <summary>Evaluates and converts to the type a slot, parameter or return wants.</summary>
    /// <summary>An argument evaluated for the parameter it fills in.</summary>
    /// <summary>The class a non-nullable tuple type is made as, or null.</summary>
    private static TypeSymbol? TupleShapeOf(Type t)
        => t is { Nullable: false, IsPointer: false, IsArray: false, Symbol: { Kind: TypeKind.Struct } shape } && IsTupleShape(shape) ? shape : null;

    private VReg EvalAs(Expr e, ParamSymbol p) => p.Cell ? CellOf(e) : EvalAs(e, p.Type, p.ByRef, p.ReadOnly);

    /// <summary>
    /// THE CELL A CAPTURED VARIABLE LIVES IN, handed to a generic local
    /// function that captured it (ParamSymbol.Cell): a boxed local's or
    /// parameter's, a closure's field over one, or the cell the function was
    /// itself handed. Every such variable is a cell (Binder.PassCaptures).
    /// </summary>
    private VReg CellOf(Expr e)
    {
        Expr target = e is RefArgExpr reference ? reference.Target : e;
        if (target is NameExpr n && _b.Resolved.TryGetValue(n, out Sym? sym))
        {
            if (sym is ParamSym { Cell: true } handed)
            {
                return _params[handed.Index];
            }
            if (PlaceOfSym(sym, n) is MemPlace { Address: RegOperand cell, Offset: 0, Inline: false })
            {
                return cell.Reg;
            }
        }
        return Fail(e, "a variable a generic local function captured is not in a cell");
    }

    private VReg EvalAs(Expr e, Type target, bool byRef = false, bool readOnly = false)
    {
        // `default` WANTED AS A TUPLE is one: typed by the checker as the null
        // literal it looks like, it was converted to the tuple's class as null.
        if (!byRef && e is DefaultExpr && TupleShapeOf(target) is TypeSymbol tupleShape)
        {
            return NewStruct(e, tupleShape, frame: true);
        }

        if (byRef)
        {
            // `out var v` DECLARES v here: a new variable each time it runs.
            if (e is RefArgExpr { Name: not null } declaring) FreshCell(declaring, declaring.Target);

            // `in` TAKES A VALUE WHERE `ref` TAKES A VARIABLE. C# passes the
            // address either way, so an argument with no address of its own --
            // a literal, the result of a call -- is copied into a temporary of
            // this frame and the temporary's address is what the callee gets.
            // `ref` and `out` have no such rule: what they point at is the
            // caller's, and a value has nowhere for the callee to write.
            // A STRUCT BY REFERENCE IS THE ADDRESS OF ITS BYTES: the block a
            // local, an element or a field of its own points at, or where one
            // held in line in its object is (FieldSymbol.Inline). The callee
            // reads and writes through it (PlaceOfSym's by-reference struct is
            // an inline place), so every one of those is passed the same way,
            // and `in` with a value passes a copy of it.
            if (IsStructValue(target))
            {
                if (readOnly && !HasAddress(e)) return EvalAs(e, target);
                return StructReference(e is RefArgExpr sra ? sra.Target : e, target, fresh: e is RefArgExpr { Name: not null });
            }

            if (readOnly && !HasAddress(e))
            {
                VReg value = EvalAs(e, target);
                int size = Math.Max(4, target.Size);
                FrameSlot temp = _f.NewSlot(size, Math.Min(size, _t.Align64), "in");

                _e.Store(new SlotOperand(temp), RegOperand.Of(value), 0, LoadSize(target));
                return RegOf(new SlotOperand(temp));
            }

            // `out x` and `ref x` wrap the variable; the address wanted is the
            // variable's. A bare expression against a by-reference parameter
            // (the binder allows an implicit ref) is asked for directly.
            return e is RefArgExpr ra ? AddressOf(ra, ra.Target) : AddressOf(e, e);
        }

        VReg v = Eval(e);

        if (_b.Boxes.Contains(e))
        {
            return v;
        }

        // A STRUCT IS A VALUE: assigning it, passing it or returning it makes
        // a copy, as C# promises. The representation is still a pointer to a
        // block, so a copy is a fresh block with the bytes moved over -- unless
        // the expression already produced a block nobody else holds.
        // Only a struct already: anything else is made one by the conversion
        // below -- a number or a null into a Nullable<T> -- and is new.
        if (IsStructValue(target) && IsStructValue(_b.TypeOf(e)) && !IsFreshStruct(e)
            && ReferenceEquals(StructOf(_b.TypeOf(e)), StructOf(target)))
        {
            v = CopyStruct(e, v, StructOf(target), frame: true);
        }

        // A USER-DEFINED CONVERSION already produced the operator's result;
        // what is left to convert is from that, not from what was written.
        // So did a TUPLE REBUILT in another shape (Binder.CheckAssignable):
        // the value is already the wider tuple, and converting it again from
        // the arm's own narrower shape read its fields at the wrong widths.
        // Not inside its own rewrite, though: a late conversion's call takes
        // the very node it replaces as its argument (Binder.LateConversion),
        // and there it is still the value that was written.
        return Convert(e, v, Evaluated(e), target);
    }

    /// <summary>
    /// The type of what Eval makes of an expression: its own, or for one a
    /// user-defined conversion or a tuple rebuilt has replaced, that
    /// replacement's -- but not inside the replacement, where the expression
    /// is still the value that was written.
    /// </summary>
    private Type Evaluated(Expr e)
        => _b.Rewrites.TryGetValue(e, out Expr? made) && !_rewriting.Contains(e)
           && (_b.UserConversions.Contains(made) || made is PatternExpr { Test: TupleExpr })
         ? _b.TypeOf(made) : _b.TypeOf(e);

    /// <summary>
    /// `ref x` where a reference is held rather than passed: the address of
    /// the variable, made as a by-reference argument's is -- a struct's the
    /// address of its bytes (StructReference).
    /// </summary>
    private VReg Reference(RefArgExpr referred, Type type) => EvalAs(referred, type, byRef: true);

    /// <summary>
    /// Whether an expression denotes STORAGE rather than a value -- a variable,
    /// a field, an array element, what is at a pointer. C# calls it a variable,
    /// and it is exactly what AddressOf below can answer for.
    /// </summary>
    private bool HasAddress(Expr e)
        => e switch
        {
            RefArgExpr => true,
            // An indexer or a property that returns a variable, as the binder
            // made it a call of its getter (Binder.RefIndexerCall).
            IndexExpr or MemberExpr when RefGetterCall(e) is not null => true,
            IndexExpr ix => ix.Args.Count == 1 && !_b.Indexers.ContainsKey(ix),
            MemberExpr me => _b.Resolved.TryGetValue(me, out Sym? s) && s is FieldSym,
            UnaryExpr { Op: UnOp.Deref } => true,
            NameExpr n => _b.Resolved.ContainsKey(n),
            CallExpr call => RefCallee(call) is not null,
            _ => false,
        };

    /// <summary>
    /// A struct held by value: copied at every boundary. Not a pointer to one.
    /// A nullable value is one too -- Nullable&lt;T&gt;, whose struct is its
    /// shape (StructOf).
    /// </summary>
    private static bool IsStructValue(Type t)
        => !t.IsPointer && !t.IsArray && (t.IsNullableValue || t.Symbol is { Kind: TypeKind.Struct } && !t.Nullable);

    /// <summary>
    /// AN ARRAY'S STRUCT ELEMENTS HELD IN LINE (TypeSymbol.HeldInline): each
    /// element is its bytes, at the stride ElementStride says, as .NET lays a
    /// struct array out -- not a word pointing at a block of its own, which
    /// cost an allocation for every element made, stored or copied.
    /// </summary>
    private bool InlineElement(Type element) => IsStructValue(element) && StructOf(element).HeldInline;

    /// <summary>
    /// C#'S sizeof(T): a pointer's or a reference's word, and anything else
    /// the bytes from one element of an array of it to the next -- a struct's
    /// whole layout, which a pointer to one steps over too (PointeeStride).
    /// Answered as a word for every struct, `sizeof(Triple)` of three ints
    /// was 8, and every `p + i` of a Triple* stepped 8 bytes.
    /// </summary>
    private int SizeOf(Type? t)
        => t is null || t.IsPointer || t.IsReference || t.Symbol is { Kind: TypeKind.Class or TypeKind.Interface } ? _t.WordSize : ElementStride(t);

    /// <summary>The bytes from one element a pointer of this type points at to the next: its pointee's sizeof.</summary>
    private int PointeeStride(Type pointer) => pointer.Pointee is { } pointee ? SizeOf(pointee) : 1;

    /// <summary>The bytes from one element of an array to the next.</summary>
    private int ElementStride(Type element)
    {
        if (!InlineElement(element)) return Math.Max(1, element.Size);
        TypeSymbol held = StructOf(element);
        int align = Math.Max(1, held.InlineAlign);
        return (Math.Max(1, held.InstanceSize) + align - 1) / align * align;
    }

    /// <summary>Whether a struct held in line has a reference anywhere in its bytes.</summary>
    private bool InlineHasReferences(TypeSymbol held) => TracedFields(held, 0).Any(f => MayHoldReference(f.Type));

    /// <summary>
    /// An element stored into an array just made: a struct held in line is
    /// copied in, its references' cards marked; anything else is StoreNew's.
    /// </summary>
    private void StoreNewElement(VReg array, long offset, Type element, VReg value)
    {
        if (!InlineElement(element))
        {
            StoreNew(array, value, offset, element);
            return;
        }
        TypeSymbol held = StructOf(element);
        VReg into = _e.Binary(Opcode.Add, array, offset);
        _e.Emit(Opcode.MemCopy, null, R(into), R(value), Imm(Math.Max(1, held.InstanceSize), IrTypes.Word));
        foreach ((int at, Type type) in TracedFields(held, 0))
        {
            if (MayHoldReference(type)) CardMarkAt(R(into), at);
        }
    }

    /// <summary>
    /// THE ONE BLOCK A CONDITIONAL OR SWITCH EXPRESSION OF A STRUCT TYPE
    /// MAKES ITS VALUE IN, made before the arms, or null where the type is no
    /// plain struct (one with a struct held by pointer is copied by its type's
    /// copier, arm by arm). Each arm's value was a block of its own -- a copy,
    /// for an arm that was a static or an array's element -- and the register
    /// they merged in held one of two allocations, which escape analysis did
    /// not put in the frame (a register written by several blocks'
    /// allocations has no one `new` to promote): every `c ? a : b` of structs
    /// made a heap block, and in a kernel before it has a heap that is a hang. With one block,
    /// each arm copies its bytes in (SetArmResult), and it is a `new` like any
    /// other, which a frame can hold.
    /// </summary>
    private VReg? StructResultBlock(Node at, Type resultType)
        => IsStructValue(resultType) && !resultType.IsNullableValue && !HasStructFields(StructOf(resultType))
            ? NewStruct(at, StructOf(resultType), frame: true) : null;

    /// <summary>
    /// An arm's value as the expression's: its bytes copied into
    /// <paramref name="block"/> (StructResultBlock), with the barriers and cards
    /// a stored reference has; or, where there is no block, the register
    /// <paramref name="result"/> given what EvalAs answers. A throw and
    /// `default` copy nothing, and a conditional arm of the same type writes
    /// its own arms into the block.
    /// </summary>
    private void SetArmResult(VReg result, VReg? block, Expr value, Type resultType)
    {
        if (block is null)
        {
            _e.CopyTo(result, R(EvalAs(value, resultType)));
            return;
        }
        // A throw is evaluated for what it does, and no value is written.
        if (value is ThrowExpr)
        {
            EvalAs(value, resultType);
            return;
        }
        // `default` is the zero the block is already.
        if (value is DefaultExpr) return;
        // A conditional of the same type as an arm writes its arms into the
        // same block: `a ? x : b ? y : z` is one block, not one for each `?:`.
        if (value is ConditionalExpr { RefArms: false } nested && !_b.Rewrites.ContainsKey(nested) && _b.TypeOf(nested).Equals(resultType))
        {
            Block innerThen = _f.NewBlock("qthen");
            Block innerElse = _f.NewBlock("qelse");
            Block innerEnd = _f.NewBlock("qend");
            BranchOn(nested.Cond, innerThen, innerElse);
            _e.SetBlock(innerThen);
            SetArmResult(result, block, nested.Then, resultType);
            _e.Jump(innerEnd);
            _e.SetBlock(innerElse);
            SetArmResult(result, block, nested.Else, resultType);
            _e.Jump(innerEnd);
            _e.SetBlock(innerEnd);
            return;
        }
        MemPlace into = new(R(block), 0, resultType, Inline: true);
        StorePlace(into, InlineValue(into, value, resultType));
    }

    /// <summary>
    /// Whether an expression's struct result is a block nobody else can
    /// reach, so copying it again would only cost. A constructor, a call
    /// (its return already copied), a default, a `with`, a tuple.
    /// </summary>
    private bool IsFreshStruct(Expr e)
    {
        if (_b.Rewrites.TryGetValue(e, out Expr? instead))
        {
            e = instead;
        }
        // Not a call that returns by reference: what it answers is a variable
        // somewhere else, and taking its value is a copy like any other's.
        if (e is CallExpr call && RefCallee(call) is not null) return false;
        // Nor a ref conditional: the variable it chooses, copied like any other.
        if (e is ConditionalExpr { RefArms: true }) return false;
        return e is NewExpr or CallExpr or DefaultExpr or WithExpr or TupleExpr or ConditionalExpr or SwitchExpr;
    }

    /// <summary>
    /// A new block holding the same value: the copy a value type's assignment
    /// means. In the frame (`frame`, where it holds values): a slot, or for
    /// a struct holding another by pointer a tree of slots copied into in
    /// place (FrameTree, CopyIntoTree). On the heap: a plain struct's bytes,
    /// or through its type's copier (StructCopier), which copies the inner
    /// blocks too rather than sharing them -- `b = a; b.Inner.X = 1;` must
    /// leave `a.Inner` alone.
    /// </summary>
    private VReg CopyStruct(Node at, VReg src, TypeSymbol sym, bool frame = false)
    {
        if (frame && HasStructFields(sym) && ValueInFrame(sym))
        {
            VReg tree = FrameTree(sym, zero: false);
            CopyIntoTree(tree, src, sym);
            return tree;
        }
        if (HasStructFields(sym))
        {
            VReg deep = _e.Call(StructCopier(at, sym), IrTypes.Word, R(src))!;
            _heapStructs.Add(deep);
            return deep;
        }
        int size = Math.Max(1, sym.InstanceSize);
        if (frame && ValueInFrame(sym))
        {
            VReg copy = StructInFrame(sym);
            _e.Emit(Opcode.MemCopy, null, R(copy), R(src), Imm(size, IrTypes.Word));
            return copy;
        }
        VReg made = Allocate(at, size);
        CardMarkCopied(made, sym, 0, ahead: true);
        _e.Emit(Opcode.MemCopy, null, R(made), R(src), Imm(size, IrTypes.Word));
        CardMarkCopied(made, sym, 0);
        _heapStructs.Add(made);
        return made;
    }

    /// <summary>
    /// THE CARDS OF THE REFERENCES A COPY CARRIED INTO A NEW BLOCK, as the
    /// stores of them would have set (StoreNew): the bytes of a struct moved
    /// whole into a block made a moment before, which a collection may have
    /// found and made old meanwhile -- in an image whose threads stop
    /// anywhere, or where another block is made before the copy is done
    /// (StructCopier's inner blocks). One mark a word that may hold a
    /// reference (TracedFields); none for a struct of numbers.
    /// </summary>
    private void CardMarkCopied(VReg block, TypeSymbol sym, int at, bool ahead = false)
    {
        if (ahead && !CardMarkBefore) return;
        foreach ((int offset, Type type) in TracedFields(sym, at))
            if (MayHoldReference(type)) CardMarkAt(R(block), offset);
    }

    /// <summary>
    /// WHERE A STRUCT VALUE LIVES: in the frame, from the start -- a
    /// temporary, a copy at a boundary, a local's zero -- as a call's result
    /// buffer always has (ResultBuffer). Not in an iterator's or an async
    /// method's body, whose frame does not outlast a suspension. Kept as a
    /// pointer anywhere the frame does not last, it is copied to the heap
    /// first (HeapStruct, StorePlace, StoreNew), as C# keeps a struct on the
    /// heap only where it says: a box, a captured variable, a field of an
    /// object, an array's element.
    /// </summary>
    private bool FrameHoldsValues => _stateMachine is null || _valueShape is not null;

    /// <summary>At most this many bytes of one struct value in the frame (Escape's ObjectLimit, a kernel stack's sense).</summary>
    private const int FrameValueLimit = 1024;

    /// <summary>
    /// Whether a value of this struct is held in this frame: the frame
    /// holds values (FrameHoldsValues), and it -- with the blocks of the
    /// struct fields it holds by pointer (TreeBytes) -- is no larger than
    /// FrameValueLimit -- a larger one on a kernel stack of a
    /// few pages, at every site that makes one, is how a stack overflows;
    /// it is a block of the heap instead, which escape analysis frees where
    /// its life is proved to end (tier two), as it does any large array.
    /// </summary>
    private bool ValueInFrame(TypeSymbol sym) => FrameHoldsValues && TreeBytes(sym) <= FrameValueLimit;

    /// <summary>
    /// The bytes of the frame a value of the struct takes: its own, and the
    /// blocks of each struct field it holds by pointer (a field whose
    /// struct is not held in line -- a Boxed field's, a nullable's...),
    /// each a slot of the frame too (FrameTree).
    /// </summary>
    private int TreeBytes(TypeSymbol sym)
    {
        int bytes = Math.Max(4, sym.InstanceSize);
        foreach (FieldSymbol f in PointerHeldStructs(sym)) bytes += TreeBytes(StructOf(f.Type));
        return bytes;
    }

    /// <summary>The struct fields a struct holds by pointer: each a block of its own.</summary>
    private IEnumerable<FieldSymbol> PointerHeldStructs(TypeSymbol sym)
        => sym.Fields.Where(f => !f.Static && !f.Boxed && !f.Inline && IsStructValue(f.Type));

    /// <summary>
    /// A STRUCT HOLDING ANOTHER BY POINTER, IN THE FRAME: its block a slot,
    /// and each struct field it holds by pointer a slot of its own whose
    /// address the field holds -- a tree of slots, wired here, zeroed where
    /// `zero` says (the pointers kept). What `__struct_new$` made on the heap
    /// (StructMaker), made where a flat struct's value is (StructInFrame).
    /// </summary>
    private VReg FrameTree(TypeSymbol sym, bool zero)
    {
        VReg at = StructInFrame(sym, zero);
        Wire(at, sym, zero);
        return at;
    }

    /// <summary>Each pointer-held struct field of the block at `at` given a slot of its own (FrameTree).</summary>
    private void Wire(VReg at, TypeSymbol sym, bool zero)
    {
        foreach (FieldSymbol f in PointerHeldStructs(sym))
        {
            VReg inner = FrameTree(StructOf(f.Type), zero);
            _e.Store(R(at), R(inner), f.Offset, _t.WordSize);
        }
    }

    /// <summary>
    /// A STRUCT COPIED INTO A TREE OF THE FRAME, in place: the bytes of each
    /// block copied into the tree's own block, the tree's pointers kept --
    /// `b = a; b.Inner.X = 1;` leaves `a.Inner` alone, as StructCopier's
    /// new inner blocks did, with nothing made. A flat struct is its bytes.
    /// The destination is this frame's: no barrier, no card.
    /// </summary>
    private void CopyIntoTree(VReg into, VReg from, TypeSymbol sym)
    {
        List<(FieldSymbol Field, VReg Mine)> kept = new();
        foreach (FieldSymbol f in PointerHeldStructs(sym)) kept.Add((f, _e.Load(IrTypes.Word, into, f.Offset)));
        if (into != from) _e.Emit(Opcode.MemCopy, null, R(into), R(from), Imm(Math.Max(1, sym.InstanceSize), IrTypes.Word));
        foreach ((FieldSymbol f, VReg mine) in kept)
        {
            _e.Store(R(into), R(mine), f.Offset, _t.WordSize);
            if (into == from) continue;
            VReg theirs = _e.Load(IrTypes.Word, from, f.Offset);
            CopyIntoTree(mine, theirs, StructOf(f.Type));
        }
    }

    /// <summary>A tree of the frame made zero again, its pointers kept (a struct local's declaration with no initialiser).</summary>
    private void ZeroTree(VReg at, TypeSymbol sym)
    {
        List<(FieldSymbol Field, VReg Mine)> kept = new();
        foreach (FieldSymbol f in PointerHeldStructs(sym)) kept.Add((f, _e.Load(IrTypes.Word, at, f.Offset)));
        _e.Emit(Opcode.MemSet, null, R(at), new ImmOperand(0, IrType.I32), Imm(Math.Max(4, sym.InstanceSize), IrTypes.Word));
        foreach ((FieldSymbol f, VReg mine) in kept)
        {
            _e.Store(R(at), R(mine), f.Offset, _t.WordSize);
            ZeroTree(mine, StructOf(f.Type));
        }
    }

    /// <summary>
    /// `return new S(..)` BUILDS S IN THE CALLER'S RESULT BUFFER: the `new`
    /// this names takes the buffer for its storage, where it made a slot of
    /// this frame and the return copied it over -- two writes of every
    /// struct a constructor-returning method answers (List.GetEnumerator's
    /// enumerator), and a temporary holding what the struct holds: to the
    /// lifetime rules a second place the list was kept, where the result
    /// alone says it is only handed back (1908).
    /// </summary>
    private (NewExpr Made, VReg At)? _newInto;

    /// <summary>Whether the `new` NewInto was for took it.</summary>
    private bool _newTaken;

    /// <summary>The returns of this method that built their value in the result buffer, and those that did not (EmitMethod's last copy).</summary>
    private int _bufferReturns, _otherReturns;

    /// <summary>A struct's storage in this frame (FrameHoldsValues), zeroed where `zero` says.</summary>
    private VReg StructInFrame(TypeSymbol sym, bool zero = false)
    {
        int size = Math.Max(4, sym.InstanceSize);
        FrameSlot slot = _f.NewSlot(size, Math.Min(_t.Align64, Math.Max(4, sym.InlineAlign)), FrameValueSlot);
        VReg at = RegOf(new SlotOperand(slot));
        if (zero) _e.Emit(Opcode.MemSet, null, R(at), new ImmOperand(0, IrType.I32), Imm(size, IrTypes.Word));
        return at;
    }

    /// <summary>
    /// A struct value about to be kept as a pointer in the heap -- a closure's
    /// cell, a struct not held in line -- as a block of the heap: one that may
    /// be its caller's frame (a call's result buffer) is copied first.
    /// </summary>
    private VReg HeapStruct(Node at, VReg value, Type type)
        => IsStructValue(type) && !_heapStructs.Contains(value) && value.Type == IrTypes.Word
            ? CopyStruct(at, value, StructOf(type)) : value;

    /// <summary>
    /// A struct's zero value, made: a zeroed block, and in each of its
    /// struct-typed fields a zeroed block of that field's own. A field of a
    /// struct type is a VALUE, and with structs as blocks reached by pointer
    /// the value has to exist before anything reads it, copies it or writes
    /// through it -- an unassigned one was a null pointer, and reading it
    /// read address 0.
    /// </summary>
    private VReg NewStruct(Node at, TypeSymbol sym, bool frame = false)
    {
        if (frame && ValueInFrame(sym)) return FrameTree(sym, zero: true);
        VReg made = HasStructFields(sym) ? _e.Call(StructMaker(at, sym), IrTypes.Word)! : Allocate(at, Math.Max(1, sym.InstanceSize));
        _heapStructs.Add(made);
        return made;
    }

    /// <summary>
    /// Each struct-typed instance field of an object or struct block just
    /// made, given its zero value (NewStruct): what C# says every field of a
    /// new object is before a constructor or initialiser writes it. The
    /// block is fresh, so the stores need no write barrier, as the elements
    /// AllocateArray fills need none.
    /// </summary>
    private void InitStructFields(Node at, VReg obj, TypeSymbol sym)
    {
        for (TypeSymbol? t = sym; t is not null; t = t.Base)
        {
            foreach (FieldSymbol f in t.Fields)
            {
                if (f.Static || f.Boxed || f.Inline || !IsStructValue(f.Type))
                {
                    continue;
                }
                VReg inner = NewStruct(at, StructOf(f.Type));
                StoreNewReference(obj, inner, f.Offset);
            }
        }
    }

    /// <summary>Whether a struct holds a struct by value: then making or copying one is more than its bytes.</summary>
    private static bool HasStructFields(TypeSymbol sym)
        => sym.Fields.Any(f => !f.Static && !f.Boxed && !f.Inline && IsStructValue(f.Type));

    private readonly HashSet<string> _structHelpers = new(StringComparer.Ordinal);

    /// <summary>
    /// `__struct_new$T`: T's zero value (NewStruct), one function per struct
    /// type that holds another, so that each site making one is a call.
    /// </summary>
    private string StructMaker(Node at, TypeSymbol sym)
    {
        string name = "__struct_new$" + TypeKey(sym);
        if (!_structHelpers.Add(name))
        {
            return name;
        }
        Function f = new(name, IrTypes.Word) { Coalescible = true };
        Function savedFn = _f; Builder savedB = _e; Dictionary<int, Block>? savedFail = _boundsFail; HelperContext context = EnterHelper();
        _f = f; _e = new Builder(f, f.NewBlock("entry")); _boundsFail = null;

        VReg made = Allocate(at, Math.Max(1, sym.InstanceSize));
        InitStructFields(at, made, sym);
        _e.Ret(R(made));

        _m.Functions.Add(f);
        _f = savedFn; _e = savedB; _boundsFail = savedFail; LeaveHelper(context);
        return name;
    }

    /// <summary>
    /// object.MemberwiseClone (Binder.MemberwiseCloneCall), as the CLR's: a
    /// new object of the exact type the receiver is -- its descriptor found
    /// through its vtable, as GetType finds it, and the size that gives --
    /// every field copied as it is, so a reference field of the copy is the
    /// same object as the original's. The header is not copied: the
    /// synchronisation word starts clear, so a lock held on the original is
    /// not held on the copy. A struct a field holds by pointer is a value,
    /// and the copy takes its own (Runtime.CopyValueBlocks) where the
    /// descriptor says there is one (GcValueBlocks); the cards of the whole
    /// copy are marked, as the field stores would mark them. A struct's is
    /// its box's.
    /// </summary>
    private VReg EmitMemberwiseClone(CallExpr call, Expr receiver)
    {
        VReg from = Eval(receiver);
        if (receiver is not BaseExpr && _b.TypeOf(receiver) is Type held && IsStructValue(held))
        {
            from = BoxValue(call, from, held);
        }
        int w = _t.WordSize, header = _t.ObjectHeaderBytes;
        VReg vtable = Numbered(_e, _e.Load(IrTypes.Word, from, 0));
        VReg size = Numbered(_e, ReadHeadWord(_e, vtable, DescSize));
        VReg made = AllocateDynamic(call, size, described: true);
        _e.Store(R(made), R(vtable), 0, w);
        _e.Emit(Opcode.MemCopy, null, R(_e.Binary(Opcode.Add, made, header)), R(_e.Binary(Opcode.Add, from, header)),
                R(_e.Binary(Opcode.Sub, size, header)));

        // THE COPY OF EACH FIELD OF THE TYPES ABOVE, AS A FIELD'S: the bytes
        // carried them already, but a read of the original's field and a
        // store of it into the copy is what the owned-field rules see
        // (Escape.OwnedFields, EscapeOwnedUnits), and a field so read and so
        // stored owns nothing. A field of a class that copies itself, or of
        // one derived from it, is carried by no load or store at all
        // (TagsField); one of a base above it -- a library class's -- may be
        // owned by every other read and store of it, and is refused here.
        TypeSymbol? copiedType = receiver is BaseExpr ? _method?.Owner : _b.TypeOf(receiver).Symbol;
        if (copiedType is { Kind: TypeKind.Class })
        {
            for (TypeSymbol? s = copiedType; s is not null; s = s.Base)
            {
                foreach (FieldSymbol f in s.Fields)
                {
                    if (f.Static || f.Inline || f.Boxed || !TagsField(f)) continue;
                    VReg kept = _e.Load(IrTypes.Word, from, f.Offset);
                    _e.Block.Instrs[^1].Field = FieldKey(f);
                    _e.Store(R(made), R(kept), f.Offset, w);
                    _e.Block.Instrs[^1].Field = FieldKey(f);
                }
            }
        }

        // A COLLECTION'S STORAGE, now the two objects', given back by neither:
        // a collection that gives back what it outgrows says it lends it
        // (LendStorage, as a List lends the array Backing hands out). An object
        // of no such class can have none: what the copy's type derives from,
        // the receiver's static type does.
        for (TypeSymbol? s = copiedType; s is not null; s = s.Base)
        {
            if (s.Methods.FirstOrDefault(m => m.Name == "LendStorage" && m.Params.Count == 0 && !m.Static) is MethodSymbol lends)
            {
                CallDirect(lends, IrType.Void, new List<Operand> { R(from) });
                CallDirect(lends, IrType.Void, new List<Operand> { R(made) });
                break;
            }
        }

        if (RuntimeMethod("CopyValueBlocks", 1) is MethodSymbol values)
        {
            Require(values);
            Block copy = _f.NewBlock("valueblocks");
            Block copied = _f.NewBlock("cloned");
            VReg flags = ReadHeadWord(_e, vtable, DescGcFlags);
            _e.Branch(_e.Binary(Opcode.Ne, _e.Binary(Opcode.And, flags, GcValueBlocks), 0), copy, copied);
            _e.SetBlock(copy);
            _e.Call(CallLabel(values), IrType.Void, R(made));
            _e.Jump(copied);
            _e.SetBlock(copied);
        }
        if (RuntimeMethod("CardMarkObject", 1) is MethodSymbol marks)
        {
            Require(marks);
            _e.Call(CallLabel(marks), IrType.Void, R(made));
        }
        return made;
    }

    /// <summary>
    /// The structs an instance holds by pointer, each a value of its own: the
    /// field's offset (through structs held in line) and the struct, for
    /// Runtime.CopyValueBlocks to give a copy its own blocks (ValueBlockList).
    /// </summary>
    private IEnumerable<(int Offset, TypeSymbol Struct)> ValueBlocks(TypeSymbol sym, int at)
    {
        foreach (FieldSymbol f in sym.Fields)
        {
            if (f.Static || f.Boxed) continue;
            if (f.Inline)
            {
                foreach (var inner in ValueBlocks(StructOf(f.Type), at + f.Offset)) yield return inner;
                continue;
            }
            if (IsStructValue(f.Type)) yield return (at + f.Offset, StructOf(f.Type));
        }
    }

    /// <summary>
    /// The list Runtime.CopyValueBlocks reads after a reference map: how many,
    /// then for each its offset, the struct's size and the function copying a
    /// struct that holds structs of its own (StructCopier), or 0 where its
    /// bytes are all of it.
    /// </summary>
    private (byte[] Words, List<DataReloc> Relocs) ValueBlockList(Node at, IReadOnlyList<(int Offset, TypeSymbol Struct)> blocks, int start)
    {
        // 32-bit words on both targets (DescriptorLayout): a count, then per
        // block its offset, its size and its copier, a code field (or 0).
        const int u = DescriptorLayout.WordBytes;
        byte[] words = new byte[(1 + 3 * blocks.Count) * u];
        List<DataReloc> relocs = new();
        Put32(words, 0, blocks.Count);
        for (int i = 0; i < blocks.Count; i++)
        {
            (int offset, TypeSymbol held) = blocks[i];
            Put32(words, (1 + 3 * i) * u, offset);
            Put32(words, (2 + 3 * i) * u, Math.Max(1, held.InstanceSize));
            if (HasStructFields(held)) relocs.Add(new DataReloc(start + (3 + 3 * i) * u, StructCopier(at, held), 0, DataField.Code));
        }
        return (words, relocs);
    }

    /// <summary>
    /// `__struct_copy$T(src)`: a copy of a T that holds another struct -- the
    /// bytes moved, then each struct field replaced by a copy of the block
    /// it still shares with the source, all the way down.
    /// </summary>
    private string StructCopier(Node at, TypeSymbol sym)
    {
        string name = "__struct_copy$" + TypeKey(sym);
        if (!_structHelpers.Add(name))
        {
            return name;
        }
        Function f = new(name, IrTypes.Word) { Coalescible = true };
        VReg src = f.NewReg(IrTypes.Word, "src");
        f.Params.Add(src);
        Function savedFn = _f; Builder savedB = _e; Dictionary<int, Block>? savedFail = _boundsFail; HelperContext context = EnterHelper();
        _f = f; _e = new Builder(f, f.NewBlock("entry")); _boundsFail = null;

        int size = Math.Max(1, sym.InstanceSize);
        VReg made = Allocate(at, size);
        CardMarkCopied(made, sym, 0, ahead: true);
        _e.Emit(Opcode.MemCopy, null, R(made), R(src), Imm(size, IrTypes.Word));
        // The inner blocks made below may collect: the copy's references first.
        CardMarkCopied(made, sym, 0);
        foreach (FieldSymbol field in sym.Fields)
        {
            if (field.Static || field.Boxed || field.Inline || !IsStructValue(field.Type))
            {
                continue;
            }
            VReg shared = _e.Load(IrTypes.Word, made, field.Offset);
            VReg own = CopyStruct(at, shared, StructOf(field.Type));
            StoreNewReference(made, own, field.Offset);
        }
        _e.Ret(R(made));

        _m.Functions.Add(f);
        _f = savedFn; _e = savedB; _boundsFail = savedFail; LeaveHelper(context);
        return name;
    }

    /// <summary>
    /// A value of one type as another, at an assignment or call boundary.
    /// Only numeric conversions do anything; a reference stays the word it
    /// is. Widening an unsigned narrow value is a no-op because the register
    /// is canonical; narrowing re-extends so the register stays canonical.
    /// </summary>
    /// <summary>
    /// A TEST FOR System.Type: of a RuntimeType, the object a Type is when it
    /// is held as one (Runtime.TypeObject). Null for any other written type.
    /// </summary>
    private TypeSymbol? SystemTypeTested(TypeRef? written)
        => written is { Name: "Type" or "System.Type", Args.Count: 0, ArrayRank: 0 } && _b.Types.TryGetValue(CompilerAbi.TypeObject, out TypeSymbol? runtimeType)
            ? runtimeType : null;

    /// <summary>The Type a RuntimeType is, or null for null (Runtime.TypeOfObject).</summary>
    private VReg TypeOfObject(VReg value)
    {
        MethodSymbol unwrap = RuntimeMethod("TypeOfObject", 1) ?? throw new InvalidOperationException("the runtime has no TypeOfObject");
        Require(unwrap);
        return _e.Call(CallLabel(unwrap), IrTypes.Word, R(value))!;
    }

    private VReg Convert(Node at, VReg v, Type from, Type to)
    {
        if (from.IsError || to.IsError || from.Equals(to))
        {
            return v;
        }

        // A LIFTED CONVERSION. `long? folded = n;` for an `int? n` converts
        // what is IN the cell and leaves an empty one empty, which is what C#
        // does with a nullable on either side.
        //
        // A cell is an ADDRESS here, so without this the address itself was
        // sign-extended from four bytes to eight and then read through as
        // though it were the cell -- a silent wrong answer, and the one thing
        // this tree refuses to ship.
        if (from.IsNullableValue && to.IsNullableValue
            && !from.Underlying.Equals(to.Underlying))
        {
            Type inner = from.Underlying;
            Type wanted = to.Underlying;
            VReg lifted = _f.NewReg(IrTypes.Word, "lift");
            Block liftSome = _f.NewBlock("liftsome");
            Block liftEnd = _f.NewBlock("liftend");

            _e.CopyTo(lifted, R(NullableEmpty(at, to)));
            _e.Branch(HasValue(v), liftSome, liftEnd);
            _e.SetBlock(liftSome);

            VReg inside = NullableRead(v, from);

            _e.CopyTo(lifted, R(Box(at, Convert(at, inside, inner, wanted), wanted)));
            _e.Jump(liftEnd);
            _e.SetBlock(liftEnd);
            return lifted;
        }

        // A POINTER IS A NUMBER, whatever it points at (below): never boxed,
        // unboxed or taken for a Type. A pointer to a shared copy's type
        // parameter -- `(T*)address` in the one copy every reference type's
        // instantiation shares -- has its pointee's Prim, Any, and was boxed
        // as though it were a value made an object.
        bool pointers = from.IsPointer || to.IsPointer;

        // AND A VALUE BECOMING A NULLABLE ONE GOES INTO A CELL, holding what
        // the cell is declared to hold: `long? x = anInt` converts the int to a
        // long first and then puts it there.
        //
        // The checker marks most of these and Eval boxes them; this is the ones
        // a conversion reaches directly -- a switch expression's arm, converted
        // to the type the whole expression came out as, above all.
        if (!pointers && !from.IsNullableValue && to.IsNullableValue
            && from.Prim != Prim.NullLiteral && Boxable(from))
        {
            return Box(at, Convert(at, v, from, to.Underlying), to.Underlying);
        }

        // A TYPE AS AN OBJECT IS ITS RuntimeType, the one object of it the
        // runtime keeps (Runtime.TypeObject), and an object cast to Type the
        // type that object is (TypeOfObject): a Type itself is its
        // descriptor's address, which no virtual call can be made on.
        if (!pointers && from.Prim == Prim.Type && (to.Prim == Prim.Any || to.Symbol is { Kind: TypeKind.Interface })
            && RuntimeMethod("TypeObject", 1) is MethodSymbol typeObject)
        {
            Require(typeObject);
            return _e.Call(CallLabel(typeObject), IrTypes.Word, R(v))!;
        }
        if (!pointers && to.Prim == Prim.Type && (from.Prim == Prim.Any || from.Symbol is { Kind: TypeKind.Interface })
            && RuntimeMethod("TypeOfObject", 1) is MethodSymbol typeOfObject)
        {
            Require(typeOfObject);
            return _e.Call(CallLabel(typeOfObject), IrTypes.Word, R(v))!;
        }

        // BOXING AND UNBOXING. A value converted to object is copied onto the
        // heap behind an object header -- see Lowering.Box -- and a cast back
        // out checks the box is of exactly the type asked for.
        if (!pointers && to.Prim == Prim.Any && Boxable(from))
        {
            return BoxValue(at, v, from);
        }
        // A NULLABLE VALUE BOXED is its value boxed, or null when it has
        // none (C# 10.2.9): the cell itself is no object, and handed over
        // as one it was printed as though it were.
        if (!pointers && from.IsNullableValue && (to.Prim == Prim.Any || to.Symbol is { Kind: TypeKind.Interface } or { IsBoxBase: true })
            && Boxable(from.Underlying))
        {
            VReg boxed = _f.NewReg(IrTypes.Word, "nbox");
            Block some = _f.NewBlock("nbsome");
            Block end = _f.NewBlock("nbend");
            _e.CopyTo(boxed, Imm(0, IrTypes.Word));
            _e.Branch(HasValue(v), some, end);
            _e.SetBlock(some);
            VReg inside = NullableRead(v, from);
            _e.CopyTo(boxed, R(BoxValue(at, inside, from.Underlying)));
            _e.Jump(end);
            _e.SetBlock(end);
            return boxed;
        }
        if (!pointers && from.Prim == Prim.Any && Boxable(to))
        {
            return Unbox(at, v, to);
        }
        // A STRUCT OR ENUM TO AN INTERFACE IT IMPLEMENTS IS A BOX too, and an
        // interface cast back to the struct an unboxing. So is any value to
        // System.ValueType, and an enum to System.Enum, the classes every
        // box derives from (BoxBases), and the cast back out of them.
        if (!pointers && to.Symbol is { Kind: TypeKind.Interface } or { IsBoxBase: true } && Boxable(from))
        {
            return BoxValue(at, v, from);
        }
        if (!pointers && from.Symbol is { Kind: TypeKind.Interface } or { IsBoxBase: true } && Boxable(to))
        {
            return Unbox(at, v, to);
        }

        // A NULLABLE VALUE PAST HERE IS A CELL'S ADDRESS, or null: a word,
        // whatever the cell holds. The rules below read its Prim -- a bool?'s
        // is bool -- and narrowed the address to 32 bits: nothing on i386,
        // where a word is 32 bits, and in long mode a null arm of `x?.M() ==
        // true` copied as an I32 into the cell register, which the verifier
        // refused at every link.
        // AN OBJECT INTO A NULLABLE VALUE (C# 10.3.7): null is one with no
        // value, anything else unboxed as T -- a box of another type refused
        // as any unboxing is -- and the value wrapped.
        if (!pointers && (from.Prim == Prim.Any || from.Symbol is { Kind: TypeKind.Interface } or { IsBoxBase: true }) && to.IsNullableValue && Boxable(to.Underlying))
        {
            VReg made = _f.NewReg(IrTypes.Word, "unbn");
            Block some = _f.NewBlock("unbnsome"), end = _f.NewBlock("unbnend");
            _e.CopyTo(made, R(NullableEmpty(at, to)));
            _e.Branch(v, some, end);
            _e.SetBlock(some);
            _e.CopyTo(made, R(Box(at, Unbox(at, v, to.Underlying), to)));
            _e.Jump(end);
            _e.SetBlock(end);
            return made;
        }

        // NULL AS A NULLABLE VALUE is one with no value: all zero, as
        // default(T?) is, and not a null pointer.
        if (!pointers && from.Prim == Prim.NullLiteral && to.IsNullableValue)
        {
            return NullableEmpty(at, to);
        }

        // A NULLABLE VALUE TO WHAT IT HOLDS is its Value (C# 10.3.4): what is
        // in the cell, and InvalidOperationException when there is none. Taken
        // as a word it handed over the cell's address as the value.
        if (!pointers && from.IsNullableValue && !to.IsNullableValue && to.Prim != Prim.Any && to.Symbol is not ({ Kind: TypeKind.Interface } or { IsBoxBase: true }))
        {
            return Convert(at, NullableValue(v, from.Underlying), from.Underlying, to);
        }

        if (from.IsNullableValue || to.IsNullableValue)
        {
            return v;
        }

        // AN ENUM CONVERTS AS ITS UNDERLYING TYPE, whatever that is: taken as
        // int, `(long)Status.Error` of a `: uint` enum sign-extended
        // 0xC0000001 into a negative number, which is not what C# gives.
        Type f = from.IsEnumValue && from.Symbol is { } enumFrom ? Type.Plain(null, enumFrom.EnumUnderlying) : from;
        Type t = to.IsEnumValue && to.Symbol is { } enumTo ? Type.Plain(null, enumTo.EnumUnderlying) : to;

        // A POINTER CONVERTS AS AN UNSIGNED NATIVE INT (C# 23.5.1): an int
        // made one is sign-extended to the word, a uint zero-extended, a long
        // cut to it; one made a long is zero-extended. Read as its pointee's
        // Prim, an int* was an int: `(int*)n` kept 32 bits in a 64-bit word,
        // and a call taking it was handed an I32 where it reads an I64.
        if (f.IsPointer && t.IsPointer) return v;
        if (f.IsPointer) f = Type.NUInt;
        if (t.IsPointer) t = Type.NUInt;

        if (f.Prim == Prim.Bool)
            f = Type.I32;
        if (t.Prim == Prim.Bool)
            return v.Type == IrType.I32 ? v : Narrow(_e, v, f, Type.I32);

        if (!f.IsNumeric || !t.IsNumeric)
        {
            return v;
        }

        if (f.IsInteger && t.IsInteger)
        {
            return Narrow(_e, v, f, t);
        }

        if (f.IsFloat && t.IsFloat)
        {
            return _e.Unary(Opcode.FConv, R(v), IrTypes.Of(t));
        }

        if (f.IsInteger && t.IsFloat)
        {
            Opcode op = f.IsUnsigned ? Opcode.UToF : Opcode.IToF;
            return _e.Unary(op, R(v), IrTypes.Of(t));
        }

        if (f.IsFloat && t.IsInteger)
        {
            // Truncates toward zero, as C# specifies, whatever the FPU's
            // rounding mode says. To a 64-bit register for the wide types and
            // to 32 for the rest, then narrowed to canonical.
            bool wide = IsWideInteger(t);
            Opcode op = t.IsUnsigned ? Opcode.FToU : Opcode.FToI;
            VReg i = _e.Unary(op, R(v), wide ? IrType.I64 : IrType.I32);
            return wide ? i : Narrow(_e, i, t.IsUnsigned ? Type.U32 : Type.I32, t);
        }

        Error(at, $"cannot convert '{from}' to '{to}'");
        return v;
    }

    /// <summary>An integer of one width and signedness as another, canonical in the register.</summary>
    private static VReg Narrow(Builder e, VReg v, Type from, Type to)
    {
        bool fromWide = v.Type == IrType.I64;
        bool toWide = IsWideInteger(to);

        if (toWide)
        {
            if (fromWide)
                return v;
            return e.Unary(from.IsUnsigned ? Opcode.ZExt32 : Opcode.SExt32, v);
        }

        if (fromWide)
        {
            v = e.Unary(Opcode.Trunc64, v);
        }

        switch (to.Prim)
        {
            case Prim.I8: return e.Unary(Opcode.SExt8, v);
            case Prim.U8: return e.Unary(Opcode.ZExt8, v);
            case Prim.I16: return e.Unary(Opcode.SExt16, v);
            case Prim.U16 or Prim.Char: return e.Unary(Opcode.ZExt16, v);
            default: return v;
        }
    }

    /// <summary>An integer held in a 64-bit register: long, ulong, and nint and nuint in long mode.</summary>
    internal static bool IsWideInteger(Type t) =>
        t.Prim is Prim.I64 or Prim.U64 || (t.IsNative && Target.Current.WordSize == 8);

    /// <summary>The address to which a narrowing must return after arithmetic: the operand type's own width.</summary>
    private VReg Canonical(VReg v, Type t) => Narrow(_e, v, t, t);

    // ---- control-flow conditions -------------------------------------------------

    /// <summary>
    /// Branches on a condition without materialising it where a compare can
    /// feed the branch directly, and with the short-circuit operators as the
    /// control flow they are.
    /// </summary>
    private void BranchOn(Expr cond, Block ifTrue, Block ifFalse)
    {
        if (Fold.TryConst(cond, out long known))
        {
            _e.Jump(known != 0 ? ifTrue : ifFalse);
            return;
        }

        // A `&&` OR `||` OVER A TYPE OF ITS OWN is its operators, as the
        // checker rewrote it (Binder.UserLogical), and the condition that
        // type's operator true of that: not the bool short circuit below.
        if (cond is BinaryExpr { Op: BinOp.AndAlso or BinOp.OrElse } && _b.Rewrites.TryGetValue(cond, out Expr? logical)
            && logical is PatternExpr)
        {
            BranchOn(logical, ifTrue, ifFalse);
            return;
        }

        switch (cond)
        {
            case BinaryExpr { Op: BinOp.AndAlso } and:
            {
                Block mid = _f.NewBlock("and");
                BranchOn(and.Left, mid, ifFalse);
                _e.SetBlock(mid);
                BranchOn(and.Right, ifTrue, ifFalse);
                return;
            }
            case BinaryExpr { Op: BinOp.OrElse } or:
            {
                if (ConstantSet(or) is { } set && BranchOnSet(set.Operand, set.Values, ifTrue, ifFalse))
                {
                    return;
                }
                Block mid = _f.NewBlock("or");
                BranchOn(or.Left, ifTrue, mid);
                _e.SetBlock(mid);
                BranchOn(or.Right, ifTrue, ifFalse);
                return;
            }
            case UnaryExpr { Op: UnOp.Not } not:
                BranchOn(not.Operand, ifFalse, ifTrue);
                return;
        }

        VReg v = Eval(cond);
        _e.Branch(v, ifTrue, ifFalse);
    }

    // ---- the expressions --------------------------------------------------------------

    /// <summary>
    /// A const's value. A floating-point one is kept as a double's bits
    /// (Binder.RealBits), and made as a float or a double from them.
    /// </summary>
    private VReg ConstValue(ConstSym k, Expr? read = null)
    {
        if (k.Type.Prim == Prim.F32)
        {
            float single = (float)BitConverter.Int64BitsToDouble(k.Value);
            return _e.Unary(Opcode.Bits, R(_e.Const(BitConverter.SingleToInt32Bits(single), IrType.I32)), IrType.F32);
        }
        if (k.Type.Prim == Prim.F64)
            return _e.Unary(Opcode.Bits, R(_e.Const(k.Value, IrType.I64)), IrType.F64);
        // AT THE WIDTH THE CHECKER GAVE THE READ: `x > int.MaxValue` over a
        // ulong reads the int constant as a ulong one (C# 10.2.11), and made
        // at the const's own width it was an I32 in a 64-bit comparison --
        // which the backends tolerated and the IR verifier of a unit's import
        // refused.
        Type at = read is not null && k.Type.IsInteger && !k.Type.IsEnumValue && _b.TypeOf(read) is { IsInteger: true, Nullable: false } wanted
                  && !wanted.IsEnumValue ? wanted : k.Type;
        return _e.Const(k.Value, IrTypes.Of(at));
    }

    /// <summary>
    /// A floating constant the lowering can fold where C# does: a real
    /// literal, a floating const, and either negated. Every NaN it makes is
    /// .NET's one NaN, as Roslyn's constants have it.
    /// </summary>
    private double? RealConstantOf(Expr e)
    {
        double? value = e switch
        {
            LiteralExpr { Kind: Lit.Real } real => real.RealValue,
            UnaryExpr { Op: UnOp.Neg } negated when RealConstantOf(negated.Operand) is double inner => -inner,
            UnaryExpr { Op: UnOp.Plus } plus => RealConstantOf(plus.Operand),
            NameExpr or MemberExpr when _b.Resolved.TryGetValue(e, out Sym? sym) && sym is ConstSym { Type.IsFloat: true } k
                => k.Type.Prim == Prim.F32 ? (float)BitConverter.Int64BitsToDouble(k.Value) : BitConverter.Int64BitsToDouble(k.Value),
            _ => null,
        };
        return value is double v && double.IsNaN(v) ? double.NaN : value;
    }

    private VReg EvalCore(Expr e)
    {
        // A DECIMAL CONSTANT -- a literal, a const's read, a folded expression
        // -- is the struct made from its words (Binder.Decimal).
        if (_b.DecimalValues.Count > 0 && _b.DecimalValues.TryGetValue(e, out NewExpr? money))
        {
            return Eval(money);
        }

        switch (e)
        {
            case LiteralExpr { Kind: Lit.Str } str:
                return _e.Address(InternString(str.Text));

            case LiteralExpr { Kind: Lit.Real } real:
            {
                Type t = _b.TypeOf(real);
                if (t.Prim == Prim.F32)
                {
                    VReg bits = _e.Const(BitConverter.SingleToInt32Bits((float)real.RealValue), IrType.I32);
                    return _e.Unary(Opcode.Bits, R(bits), IrType.F32);
                }
                VReg bits64 = _e.Const(BitConverter.DoubleToInt64Bits(real.RealValue), IrType.I64);
                return _e.Unary(Opcode.Bits, R(bits64), IrType.F64);
            }

            case LiteralExpr l:
            {
                Type t = _b.TypeOf(l);
                long value = l.Kind switch
                {
                    Lit.Int or Lit.Char or Lit.Bool => l.IntValue,
                    _ => 0,
                };
                return _e.Const(value, IrTypes.Of(t));
            }

            case NameExpr n:
                return LoadName(n);

            case AssignExpr a:
                return EmitAssign(a);

            case BinaryExpr b:
                return EmitBinary(b);

            case UnaryExpr u:
                return EmitUnary(u);

            // A REF CONDITIONAL READ: the chosen variable's value.
            case ConditionalExpr { RefArms: true } refRead:
                return LoadPlace(PlaceOf(refRead)!);

            case ConditionalExpr c:
            {
                Type result = _b.TypeOf(c);
                // A VOID ONE (ConditionalExpr.Effect): each arm for its effect,
                // and nothing to be worth -- `() => c?.E += h` for an Action.
                if (result.IsVoid && c.Effect)
                {
                    VReg none = _f.NewReg(IrTypes.Word, "void");
                    _e.CopyTo(none, Imm(0, IrTypes.Word));
                    Block doIt = _f.NewBlock("qthen"), skip = _f.NewBlock("qelse"), done = _f.NewBlock("qend");
                    BranchOn(c.Cond, doIt, skip);
                    _e.SetBlock(doIt);
                    EvalForEffect(c.Then);
                    _e.Jump(done);
                    _e.SetBlock(skip);
                    EvalForEffect(c.Else);
                    _e.Jump(done);
                    _e.SetBlock(done);
                    return none;
                }
                VReg dest = _f.NewReg(IrTypes.Of(result), "cond");
                VReg? made = StructResultBlock(c, result);
                if (made is not null)
                {
                    _e.CopyTo(dest, R(made));
                    if (_heapStructs.Contains(made)) _heapStructs.Add(dest);
                }
                Block then = _f.NewBlock("qthen");
                Block els = _f.NewBlock("qelse");
                Block end = _f.NewBlock("qend");
                BranchOn(c.Cond, then, els);
                _e.SetBlock(then);
                // A NULL-CONDITIONAL'S EMPTY CELL (ConditionalExpr.Effect), as
                // EmitConditionalMember's: a zeroed slot of the frame, not a
                // block of the heap, where no suspension ends the frame.
                if (c.Effect && made is null && result.IsNullableValue && _stateMachine is null && c.Then is LiteralExpr { Kind: Lit.Null }
                    && EmptyIsZero(result))
                    _e.CopyTo(dest, R(EmptyCellInFrame(result)));
                else
                    SetArmResult(dest, made, c.Then, result);
                _e.Jump(end);
                _e.SetBlock(els);
                SetArmResult(dest, made, c.Else, result);
                _e.Jump(end);
                _e.SetBlock(end);
                return dest;
            }

            // `stackalloc T[n]` as an array, which a span of it is converted
            // from (Binder.StackAllocMarker); made a pointer it was rewritten.
            case CallExpr { Target: NameExpr { Name: Binder.StackAllocMarker }, Args: [NewExpr allocated] }:
                return Eval(allocated);

            case CallExpr call when _b.GetTypes.Contains(call) && call.Target is MemberExpr on:
            {
                // GetType(): the descriptor sits before the vtable the object points at.
                VReg obj = Eval(on.Target);
                VReg vt = _e.Load(IrTypes.Word, obj, 0);
                VReg own = _e.Binary(Opcode.Sub, vt, _t.DescriptorBytes);
                // A DELEGATE'S IS ITS DELEGATE TYPE (TypeFlagDelegateObject), not
                // the closure the compiler made of it -- asked only of what may
                // be one: GetType of anything else stays the one load that
                // devirtualizing folds (`source.GetType() == typeof(List<T>)`
                // answered for a LINQ source the lifetime rules then free).
                if (!MayBeDelegate(_b.TypeOf(on.Target)) || RuntimeMethod("DelegateTypeOfDescriptor", 1) is not MethodSymbol delegateType) return own;
                VReg typeOf = _f.NewReg(IrTypes.Word, "gettype");
                Block asDelegate = _f.NewBlock("gettypedelegate"), typed = _f.NewBlock("gettypeend");
                _e.CopyTo(typeOf, R(own));
                VReg flags = _e.Load(IrType.I32, own, Head(DescFlags), 4);
                _e.Branch(_e.Binary(Opcode.And, flags, TypeFlagDelegateObject), asDelegate, typed);
                _e.SetBlock(asDelegate);
                Require(delegateType);
                // A MULTICAST'S, its first target's (TypeFlagMulticastObject):
                // by loads, the object handed to no call.
                VReg delegateDesc = _f.NewReg(IrTypes.Word, "delegatedesc");
                Block multicast = _f.NewBlock("gettypemulti"), described = _f.NewBlock("gettypeface");
                _e.CopyTo(delegateDesc, R(own));
                _e.Branch(_e.Binary(Opcode.And, flags, TypeFlagMulticastObject), multicast, described);
                _e.SetBlock(multicast);
                VReg items = _e.Load(IrTypes.Word, obj, _t.ObjectHeaderBytes);
                VReg first = _e.Load(IrTypes.Word, items, _t.ArrayHeaderBytes);
                _e.CopyTo(delegateDesc, R(_e.Binary(Opcode.Sub, _e.Load(IrTypes.Word, first, 0), _t.DescriptorBytes)));
                _e.Jump(described);
                _e.SetBlock(described);
                // By the descriptor alone, a word: the object is handed to nothing.
                VReg answered = _e.Call(CallLabel(delegateType), IrTypes.Word, R(delegateDesc))!;
                _e.CopyTo(typeOf, R(answered));
                _e.Jump(typed);
                _e.SetBlock(typed);
                return typeOf;
            }

            case CallExpr call when _b.MemberwiseClones.Contains(call) && call.Target is MemberExpr copied:
                return EmitMemberwiseClone(call, copied.Target);

            // A CALL THAT RETURNS BY REFERENCE answers where the variable is;
            // as a value, it is what is there.
            case CallExpr call when RefCallee(call) is MethodSymbol answers:
                return LoadPlace(RefCallPlace(call, answers));

            case CallExpr call:
                return EmitCall(call);

            case AwaitExpr aw:
                return EmitAwait(aw);

            case CastExpr cast:
            {
                Type from = _b.TypeOf(cast.Operand);
                Type to = _b.TypeOf(cast);

                // A CONSTANT CAST TO A WHOLE TYPE IS C#'S TO WORK OUT, as a
                // constant operator is (EmitBinary): `unchecked((int)3e9)` is 0
                // as Roslyn folds it, where the conversion at run time
                // saturates to int.MaxValue.
                // NOT A CHECKED ONE TO A NATIVE INTEGER, whose width C# leaves
                // to the run (CS8778): checked((nint)long.MinValue) throws on
                // a 32-bit machine, and folded it was the low word.
                if ((to.IsInteger || to.Prim == Prim.Char) && !to.IsPointer && !to.IsNullableValue && to.Symbol is null
                    && !(_checkedDepth > 0 && to.IsNative)
                    && Fold.TryConst(cast, out long folded, NamedConstant) && Fold.Fits(folded, to))
                {
                    return _e.Const(folded, IrTypes.Of(to));
                }

                VReg v = Eval(cast.Operand);

                // `(int?)5` PUTS THE FIVE IN A CELL, and the checker marked the
                // OPERAND so that Eval did it just above. Converting again here
                // would put the cell in a cell.
                if (_b.Boxes.Contains(cast.Operand))
                {
                    return v;
                }

                // `(U)x` IN A SHARED METHOD COPY, U one of its type parameters
                // only run time knows: to what U is at this call (HiddenParam).
                if (HiddenParam(cast.Type) is { } castTo && HeldByReference(from))
                {
                    Block castCheck = _f.NewBlock("hcastck");
                    Block castOk = _f.NewBlock("hcastok");
                    Block castBad = _f.NewBlock("hcastbad");
                    _e.Branch(v, castCheck, castOk);
                    _e.SetBlock(castCheck);
                    _e.Branch(HiddenTest(v, castTo), castOk, castBad);
                    _e.SetBlock(castBad);
                    CastFailed(v, to);
                    _e.SetBlock(castOk);
                    return v;
                }

                // `(T)x` IN A SHARED COPY, T one of its class's parameters: to
                // what T is for the object at hand (CanonEntry), as `x is T`
                // asks, null passing, the object's own type the quick answer.
                // Left unchecked, a boxed int cast to a T of string was read
                // as one.
                if (cast.CanonSlot >= 0 && cast.Type is { Args.Count: 0, ArrayRank: 0, PointerDepth: 0 } && to.Prim == Prim.Any
                    && !to.IsArray && HeldByReference(from))
                {
                    Block tCheck = _f.NewBlock("tcastck");
                    Block tAsk = _f.NewBlock("tcastask");
                    Block tOk = _f.NewBlock("tcastok");
                    Block tBad = _f.NewBlock("tcastbad");
                    _e.Branch(v, tCheck, tOk);
                    _e.SetBlock(tCheck);
                    VReg wantedT = CanonEntry(cast);
                    VReg ownT = _e.Binary(Opcode.Sub, _e.Load(IrTypes.Word, v, 0), _t.DescriptorBytes);
                    _e.Branch(_e.Binary(Opcode.Eq, R(ownT), R(wantedT), IrType.I32), tOk, tAsk);
                    _e.SetBlock(tAsk);
                    _e.Branch(DescribedTest(v, wantedT), tOk, tBad);
                    _e.SetBlock(tBad);
                    CastFailedTo(v, wantedT, to);
                    _e.SetBlock(tOk);
                    return v;
                }

                // `(string)o` ASKS TOO: a string has no TypeSymbol to test against,
                // so the cast took no branch at all, and a boxed int handed to
                // `(string)o` came back as a string of its bytes -- no
                // InvalidCastException, the box read as text. The string bit
                // in the descriptor answers it (StringTest), null passing.
                if (to.Prim == Prim.String && !to.IsArray && !from.IsArray && from.Prim != Prim.String
                    && (from.Prim == Prim.Any || from.Symbol is { Kind: TypeKind.Interface }))
                {
                    Block strCheck = _f.NewBlock("scastck");
                    Block strOk = _f.NewBlock("scastok");
                    Block strBad = _f.NewBlock("scastbad");
                    _e.Branch(v, strCheck, strOk);
                    _e.SetBlock(strCheck);
                    VReg strVt = _e.Load(IrTypes.Word, v, 0);
                    VReg strFlags = Numbered(_e, _e.Load(IrType.I32, strVt, AtAnchor(DescFlags)));
                    _e.Branch(_e.Binary(Opcode.And, strFlags, 2), strOk, strBad);
                    _e.SetBlock(strBad);
                    CastFailed(v, to);
                    _e.SetBlock(strOk);
                    return v;
                }

                // A DOWNCAST ASKS, from object as from any other reference:
                // `(Cat)o` over an object holding a Dog is InvalidCastException,
                // not a Dog read as a Cat. object is a word here, not IsReference,
                // and its casts went through unchecked.
                if ((from.IsReference || from.Prim == Prim.Any) && to.IsReference && to.Symbol is TypeSymbol wanted
                    && !(from.Symbol is not null && from.Symbol.DerivesFrom(wanted)))
                {
                    // In a shared copy, to what the type is for the object at hand.
                    // In a shared method copy, to the interface over what its
                    // type arguments are at this call.
                    if (ShapeOf(cast) is { } castShape) return ShapeCheckedCast(castShape, v, to);
                    return cast.CanonSlot >= 0 ? CanonCheckedCast(cast, v, to) : CheckedCast(cast, v, wanted);
                }

                // `(byte[])o` ASKS, as any downcast does: C# throws
                // InvalidCastException for an object that is not a byte array,
                // and handing back the reference unchecked let a string be
                // indexed as bytes.
                if (to.IsArray && (from.Prim == Prim.Any || from.Symbol is { Kind: TypeKind.Interface }))
                {
                    // In a shared copy, to the array of what the type is for the object at hand.
                    return cast.CanonSlot >= 0 ? CanonCheckedCast(cast, v, to) : CheckedArrayCast(cast, v, to);
                }
                if (_checkedDepth > 0) CheckedNarrow(cast, v, from, to);
                return Convert(cast, v, from, to);
            }

            case ThisExpr { Context: true } when _structContext is not null:
                // A shared struct member's context (StructContext), not the struct.
                return _structContext;

            case ThisExpr:
                // In a closure's body: the instance it captured, from its field.
                if (_b.Resolved.TryGetValue(e, out Sym? captured) && captured is FieldSym { Field.Static: false } thisField && _this is not null)
                    return LoadPlace(PlaceOfField(thisField.Field, _this, e));
                return _this ?? Fail(e, "'this' outside an instance method");

            // 'base' names the same object as 'this'; only member lookup and
            // dispatch (viaBase in EmitCall) treat it differently. Without
            // this case every base.Member/base.Method()/base[i] fell to the
            // default arm below: a compile error plus a zero receiver.
            case BaseExpr:
                return _this ?? Fail(e, "'base' outside an instance method");

            case MemberExpr m:
                return EmitMember(m);

            case SuppressExpr sure:
                return Eval(sure.Operand);

            case NewExpr nw:
                return EmitNew(nw);

            case ThrowExpr th:
                EmitThrow(th.Value, th);
                return _e.Const(0, IrTypes.Of(_b.TypeOf(th)));

            case TupleExpr tup when _b.Tuples.TryGetValue(tup, out NewExpr? built):
                return EmitNew(built);

            case LambdaExpr lam when _b.Closures.TryGetValue(lam, out ClosureInfo? made):
                return EmitLambda(lam, made);

            case WithExpr copy when _b.TypeOf(copy).Symbol is TypeSymbol shape:
                return EmitWith(copy, shape);

            case SizeOfExpr so:
                return _e.Const(SizeOf(_b.SizeOfType(so)), IrType.I32);

            // AN ENUM'S OR A STRUCT'S TYPE IS ITS BOX'S, as a primitive's is:
            // what GetType() on one reads is the box, and typeof has to be
            // that same descriptor for the two to compare equal.
            // typeof(ICollection<T>) in a shared copy: the context's entry, or
            // where it holds none the type as the shared copy names it.
            case TypeOfExpr { CanonSlot: >= 0, Type.Args.Count: > 0 } constructedType:
            {
                VReg typeofEntry = CanonTypeEntry(constructedType);
                VReg typeofResult = _f.NewReg(IrTypes.Word, "typeofc");
                Block typeofNamed = _f.NewBlock("typeofnamed");
                Block typeofEnd = _f.NewBlock("typeofend");
                _e.CopyTo(typeofResult, R(typeofEntry));
                _e.Branch(typeofEntry, typeofEnd, typeofNamed);
                _e.SetBlock(typeofNamed);
                _e.CopyTo(typeofResult, R(_b.TypeOfs.TryGetValue(constructedType, out TypeSymbol? typeofSymbol)
                    ? _e.Address(DescriptorOf(typeofSymbol))
                    : _b.ArrayTypeOfs.TryGetValue(constructedType, out Type? typeofElement)
                        ? _e.Address(SequenceDescriptor(ElementKey(typeofElement), ElementStride(typeofElement), isString: false, elementType: typeofElement))
                        : _e.Const(0, IrTypes.Word)));
                _e.Jump(typeofEnd);
                _e.SetBlock(typeofEnd);
                return typeofResult;
            }

            case TypeOfExpr { CanonSlot: >= 0 } canonType:
                return CanonEntry(canonType);

            // typeof(Box<U>) in a shared method copy: its dictionary's entry
            // (NeedEntry), or the type as the copy names it.
            case TypeOfExpr { NeedSlot: >= 0 } neededType when _needDictionary is not null && _b.TypeOfs.TryGetValue(neededType, out TypeSymbol? neededNamed):
                // A struct by its box, as the static typeof below names it.
                return NeedOr(neededType.NeedSlot, () => _e.Address(neededNamed.Kind is TypeKind.Enum or TypeKind.Struct
                    ? BoxDescriptor(Type.Plain(neededNamed, Prim.Void)) : DescriptorOf(neededNamed)));

            // A TYPE ARGUMENT ONLY RUN TIME KNOWS (BindResult.RunTimeTypeOfs):
            // the descriptor run time finds for it, and object's where it
            // finds none -- a copy called with nothing to hand it.
            case TypeOfExpr to when _b.RunTimeTypeOfs.TryGetValue(to, out Type? runTime):
            {
                // A struct handed in made: its hidden argument itself (RunTimeDescriptor
                // keeps a struct's shape identity as it was).
                Operand found = runTime is { CanonParam: <= -2, Symbol.Kind: TypeKind.Struct } && _typeArgs is { } handed && -2 - runTime.CanonParam < handed.Length
                    ? R(handed[-2 - runTime.CanonParam]) : RunTimeDescriptor(runTime, statics: false);
                // Where none is found: object's, or a made type's own as the copy names it.
                VReg Fallback() => runTime.Symbol is { Kind: TypeKind.Struct } madeValue ? _e.Address(BoxDescriptor(Type.Plain(madeValue, Prim.Void)))
                    : runTime.Symbol is { } madeOver ? _e.Address(DescriptorOf(madeOver))
                    : _b.ArrayTypeOfs.TryGetValue(to, out Type? madeElement)
                        ? _e.Address(SequenceDescriptor(ElementKey(madeElement), ElementStride(madeElement), isString: false, elementType: madeElement))
                    : _e.Address(ObjectDescriptor());
                if (found is ImmOperand)
                {
                    return Fallback();
                }
                VReg runTimeResult = _f.NewReg(IrTypes.Word, "typeofrt");
                Block runTimeObject = _f.NewBlock("typeofobject");
                Block runTimeEnd = _f.NewBlock("typeofrtend");
                _e.CopyTo(runTimeResult, found);
                _e.Branch(found, runTimeEnd, runTimeObject);
                _e.SetBlock(runTimeObject);
                _e.CopyTo(runTimeResult, R(Fallback()));
                _e.Jump(runTimeEnd);
                _e.SetBlock(runTimeEnd);
                return runTimeResult;
            }

            // typeof(T?): Nullable`1 of T, its own descriptor.
            case TypeOfExpr to when _b.NullableTypeOfs.TryGetValue(to, out Type? nullableOf):
                return _e.Address(NullableDescriptor(nullableOf));

            // A SHARED STRUCT OVER THIS CODE'S PARAMETERS: its box, by its context.
            case TypeOfExpr to when _b.StructTypeOfs.TryGetValue(to, out Type? structOf) && StructBoxVtable(structOf) is VReg structVt:
                return _e.Binary(Opcode.Sub, structVt, _t.DescriptorBytes);

            case TypeOfExpr to when _b.TypeOfs.TryGetValue(to, out TypeSymbol? named):
                return _e.Address(named.Kind is TypeKind.Enum or TypeKind.Struct
                    ? BoxDescriptor(Type.Plain(named, Prim.Void)) : DescriptorOf(named));

            case TypeOfExpr to when _b.PrimitiveTypeOfs.TryGetValue(to, out Prim prim):
                return _e.Address(PrimitiveDescriptor(prim));

            case TypeOfExpr to when _b.ArrayTypeOfs.TryGetValue(to, out Type? element):
                return _e.Address(SequenceDescriptor(ElementKey(element), ElementStride(element), isString: false, elementType: element));

            case TypeOfExpr:
                return _e.Const(0, IrTypes.Word);

            case DefaultExpr df when IsStructValue(_b.TypeOf(df)):
                return NewStruct(df, StructOf(_b.TypeOf(df)), frame: true);

            case DefaultExpr df:
            {
                // A ZERO OF NO KNOWN TYPE is a checker that never told the
                // `default` what waited for it: lowered as a null word, a
                // struct's store copied its bytes from address 0.
                if (_b.TypeOf(df).IsError) return Fail(df, "a default whose type was never worked out");
                IrType t = IrTypes.Of(_b.TypeOf(df));
                if (t.IsFloat())
                {
                    VReg z = _e.Const(0, t == IrType.F32 ? IrType.I32 : IrType.I64);
                    return _e.Unary(Opcode.Bits, R(z), t);
                }
                return _e.Const(0, t == IrType.Void ? IrTypes.Word : t);
            }

            case RefArgExpr ra:
                return AddressOf(ra, ra.Target);

            case SwitchExpr sx:
                return EmitSwitchExpr(sx);

            case PatternExpr pat when _b.PatternSubject.TryGetValue(pat, out int held):
            {
                VReg subject = Eval(pat.Subject);
                WriteSlotLocal(held, _b.TypeOf(pat.Subject), subject);
                return Eval(pat.Test);
            }

            // A deconstructing assignment used as a value is its places read
            // back, which only places that do nothing can be.
            case SequenceExpr { Assignment: true, ReadBackPure: false } impure:
                Error(impure, "a deconstructing assignment whose places do something (a call, an index that moves) cannot be used as a value; write it as a statement");
                return _e.Const(0, IrType.I32);

            // A STATEMENT, THEN A VALUE: a positional pattern taking its subject
            // apart before its elements are tested.
            case SequenceExpr seq:
                EmitStmt(seq.Effect);
                return Eval(seq.Value);

            case SubjectExpr subject when _b.Resolved.TryGetValue(subject, out Sym? where):
            {
                Place? p = PlaceOfSym(where, subject);
                return p is null ? _e.Const(0, IrType.I32) : LoadPlace(p);
            }

            case IsExpr isx:
                return EmitIs(isx);

            // `x as U` in a shared method copy (HiddenParam).
            case AsExpr hiddenAs when HiddenParam(hiddenAs.Type) is { } asTo && HeldByReference(_b.TypeOf(hiddenAs.Operand)):
            {
                VReg v = Eval(hiddenAs.Operand);
                VReg test = HiddenTest(v, asTo);
                VReg result = _f.NewReg(IrTypes.Word, "ashidden");
                Block yes = _f.NewBlock("ashyes");
                Block end = _f.NewBlock("ashend");
                _e.CopyTo(result, Imm(0, IrTypes.Word));
                _e.Branch(test, yes, end);
                _e.SetBlock(yes);
                _e.CopyTo(result, R(v));
                _e.Jump(end);
                _e.SetBlock(end);
                return result;
            }

            case AsExpr shapedAs when ShapeOf(shapedAs) is { } asShape && HeldByReference(_b.TypeOf(shapedAs.Operand)):
            {
                VReg v = Eval(shapedAs.Operand);
                VReg test = ShapeTest(asShape, v, NamedTest(v, _b.TypeOf(shapedAs)));
                VReg result = _f.NewReg(IrTypes.Word, "asshape");
                Block yes = _f.NewBlock("asshyes");
                Block end = _f.NewBlock("asshend");
                _e.CopyTo(result, Imm(0, IrTypes.Word));
                _e.Branch(test, yes, end);
                _e.SetBlock(yes);
                _e.CopyTo(result, R(v));
                _e.Jump(end);
                _e.SetBlock(end);
                return result;
            }

            case AsExpr { CanonSlot: >= 0 } canonAs when HeldByReference(_b.TypeOf(canonAs.Operand)):
            {
                VReg v = Eval(canonAs.Operand);
                VReg test = canonAs.Type.Args.Count > 0
                    ? CanonTest(canonAs, v, NamedTest(v, _b.TypeOf(canonAs)))
                    : DescribedTest(v, CanonEntry(canonAs));
                VReg result = _f.NewReg(IrTypes.Word, "ascanon");
                Block yes = _f.NewBlock("ascyes");
                Block end = _f.NewBlock("ascend");
                _e.CopyTo(result, Imm(0, IrTypes.Word));
                _e.Branch(test, yes, end);
                _e.SetBlock(yes);
                _e.CopyTo(result, R(v));
                _e.Jump(end);
                _e.SetBlock(end);
                return result;
            }

            case AsExpr asx:
            {
                VReg v = Eval(asx.Operand);
                if (_b.StringTests.Contains(asx))
                {
                    return AsStringValue(v, _b.TypeOf(asx.Operand));
                }
                if (_b.TestedArrays.TryGetValue(asx, out Type? asArray))
                {
                    return AsArray(v, asArray);
                }
                // Any object is an object.
                if (_b.TypeOf(asx) is { Prim: Prim.Any, Symbol: null } && HeldByReference(_b.TypeOf(asx.Operand)))
                {
                    return v;
                }
                TypeSymbol? want = _b.TestedTypes.TryGetValue(asx, out TypeSymbol? resolved) ? resolved
                                 : _b.Types.TryGetValue(asx.Type.Name, out TypeSymbol? found) ? found : null;
                if (want is null && SystemTypeTested(asx.Type) is TypeSymbol runtimeType)
                {
                    return TypeOfObject(AsType(v, runtimeType));
                }
                if (want is null)
                {
                    Error(asx, "this type cannot be tested at run time");
                    return v;
                }
                return AsType(v, want);
            }

            case IndexExpr ix when _b.Indexers.TryGetValue(ix, out MethodSymbol? getter):
                return EmitInstanceCall(getter, ix.Target, ix.Args);

            case IndexExpr ix:
            {
                Type seq = _b.TypeOf(ix.Target);
                Type element = _b.TypeOf(ix);
                VReg basis = Eval(ix.Target);
                VReg index = ElementIndex(ix.Args[0], seq);
                return LoadPlace(ElementPlace(basis, index, seq, element, ix));
            }

            default:
                Error(e, $"{e.GetType().Name} is not implemented by the lowering yet");
                return _e.Const(0, IrTypes.Word);
        }
    }

    /// <summary>
    /// The descriptor an array made in shared code is stamped with, by its
    /// length or its elements alike: its type context's entry (CanonSlot), a
    /// shared method copy's dictionary entry (NeedSlot), or null for its own.
    /// </summary>
    private VReg? ArrayMadeDescriptor(NewExpr nw, Type element)
        => nw.CanonSlot >= 0 ? CanonArrayDescriptor(nw, element)
        // Not an array of a class a copy of its own makes (Derived<__canon,
        // int>): its elements are the objects the same code makes.
        : nw.NeedSlot >= 0 && _needDictionary is not null && HeldByReference(element)
          && (element.Symbol is not { Kind: TypeKind.Class } held || SharedCopy(held))
            ? NeedOr(nw.NeedSlot, () => _e.Address(SequenceDescriptor(ElementKey(element), ElementStride(element), isString: false, elementType: element)))
            : null;

    private VReg Fail(Node at, string message)
    {
        Error(at, message);
        return _e.Const(0, IrTypes.Word);
    }

    // ---- names and members --------------------------------------------------------------

    private VReg LoadName(NameExpr n)
    {
        if (!_b.Resolved.TryGetValue(n, out Sym? sym))
        {
            return Fail(n, $"'{n.Name}' did not resolve");
        }

        switch (sym)
        {
            case ConstSym k:
                return ConstValue(k, n);

            case PropertyGetSym pg:
                return CallAccessor(pg.Getter, self: true, target: null);

            case CapturedPropertyGetSym captured:
            {
                VReg env = _e.Load(IrTypes.Word, _this!, captured.Holder.Offset);
                return CallAccessor(captured.Getter, self: false, target: null, receiver: env);
            }

            case PropertySetSym:
                return Fail(n, $"the property '{n.Name}' cannot be read: it has no get accessor");

            // A fixed buffer of this struct's, read by its bare name: its first element's address.
            case FieldSym { Field.FixedLength: > 0 } when PlaceOfSym(sym, n) is Place buffer:
                return AddressOfPlace(buffer, n);

            default:
            {
                Place? p = PlaceOfSym(sym, n);
                return p is null ? _e.Const(0, IrTypes.Word) : LoadPlace(p);
            }
        }
    }

    private VReg EmitMember(MemberExpr m)
    {
        if (m.NullConditional)
        {
            return EmitConditionalMember(m);
        }

        Type target = _b.TypeOf(m.Target);

        // FURTHER ALONG A `?.` CHAIN IS STILL IN IT. `d?.TypeParams.Count` is
        // an `int?` to the checker, and nothing when `d` was nothing: read as
        // an ordinary member it called the getter on whatever `d?.TypeParams`
        // came to and handed back a plain number where a cell was promised --
        // and `!=` then read the count as though it were an address.
        if (InConditionalChain(m.Target) && !target.IsNullableValue && target.IsReference
            && ((_b.Resolved.TryGetValue(m, out Sym? chained)
                 && chained is FieldSym { Field.Static: false } or PropertyGetSym { Getter.Static: false })
                || IsIntrinsicMember(m, target)))
        {
            return EmitConditionalMember(m);
        }

        // The two members of Nullable<T>: is there a cell, and what is in it.
        if (target.IsNullableValue)
        {
            VReg cell = Eval(m.Target);
            if (m.Name == "HasValue")
            {
                return HasValue(cell);
            }
            return NullableValue(cell, target.Underlying);
        }

        if (_b.Resolved.TryGetValue(m, out Sym? sym))
        {
            switch (sym)
            {
                case PropertyGetSym pg:
                    // Another instantiation's static property, read from
                    // shared code (MemberExpr.StaticSlot): its getter from
                    // the entry, this one's where the entry holds none.
                    PendStaticAccessor(m, pg.Getter, PropertyGetter);
                    return CallAccessor(pg.Getter, self: false, target: m.Target);
                case PropertySetSym:
                    return Fail(m, $"the property '{m.Name}' cannot be read: it has no get accessor");
                case ConstSym k:
                    return ConstValue(k, m);
                case FieldSym f when f.Field.Static:
                    return LoadPlace(PlaceOfField(f.Field, null, m));
                // A fixed buffer's first element, where it is.
                case FieldSym { Field.FixedLength: > 0 } buffer:
                    return AddressOfPlace(PlaceOfField(buffer.Field, FieldBase(buffer.Field, m.Target), m), m);
                case FieldSym f:
                    return LoadPlace(PlaceOfField(f.Field, Eval(m.Target), m));
            }
        }

        if (IsIntrinsicMember(m, target)) return IntrinsicMember(m, target, Eval(m.Target));

        return Fail(m, $"'{m.Name}' cannot be read here yet");
    }

    /// <summary>A member the compiler answers itself: an array's or a string's Length, a type's Name and FullName.</summary>
    private static bool IsIntrinsicMember(MemberExpr m, Type target)
        => (m.Name == "Length" && (target.IsArray || target.Prim == Prim.String))
        || (m.Name == "LongLength" && target.IsArray)
        || (m.Name is "Name" or "FullName" or "Namespace" or "IsValueType" or "IsEnum" or "IsInterface" or "IsPrimitive" or "IsArray" or "IsClass" or "IsAbstract"
            or "NullableUnderlying$" or "ArrayElement$" or "ArrayRank$" or "BaseDescriptor$" or "Descriptor$" && target.Prim == Prim.Type);

    /// <summary>
    /// Such a member of the value `obj` holds.
    ///
    /// A TYPE'S NAME AND FULL NAME: the descriptor holds the name ToString
    /// answers -- `System.Object`, `System.Int32` -- and Name is its last
    /// part, as .NET's Type.Name is, where the library can say so.
    /// </summary>
    private VReg IntrinsicMember(MemberExpr m, Type target, VReg obj)
    {
        // WHAT KIND OF TYPE, as System.Type answers it, from the flags its
        // descriptor carries: a sequence is an array (and a string, a class),
        // a box's descriptor a value type's, an interface's its own.
        if (target.Prim == Prim.Type && m.Name is "IsValueType" or "IsEnum" or "IsInterface" or "IsPrimitive" or "IsArray" or "IsClass" or "IsAbstract")
        {
            VReg flags = Numbered(_e, _e.Load(IrType.I32, obj, Head(DescFlags), 4, false));
            int bits = m.Name switch
            {
                "IsValueType" => TypeFlagValue, "IsEnum" => TypeFlagEnum, "IsInterface" => TypeFlagInterface,
                "IsPrimitive" => TypeFlagPrimitive, "IsArray" => 1, "IsAbstract" => TypeFlagAbstract | TypeFlagInterface,
                _ => TypeFlagValue | TypeFlagInterface,
            };
            // AN ARRAY: a vector (kind 1), or a rectangular array's class
            // (TypeFlagRectangular).
            VReg masked = m.Name == "IsArray"
                ? _e.Binary(Opcode.Or,
                    R(_e.Binary(Opcode.Eq, R(_e.Binary(Opcode.And, flags, 3)), Imm(1, IrType.I32), IrType.I32)),
                    R(_e.Binary(Opcode.Ne, R(_e.Binary(Opcode.And, flags, TypeFlagRectangular)), Imm(0, IrType.I32), IrType.I32)), IrType.I32)
                : _e.Binary(Opcode.Ne, R(_e.Binary(Opcode.And, flags, bits)), Imm(0, IrType.I32), IrType.I32);
            return m.Name == "IsClass" ? _e.Binary(Opcode.Eq, R(masked), Imm(0, IrType.I32), IrType.I32) : masked;
        }
        // ITS DESCRIPTOR'S ADDRESS: the Type is that word.
        if (target.Prim == Prim.Type && m.Name == "Descriptor$")
        {
            return obj;
        }
        // ITS BASE CLASS (SystemType.BaseTypeOf$): the display's entry below
        // its own, for a descriptor at depth 1 or more -- a class's, a box's
        // (BoxBases) -- and null at 0 or below (a root class, an interface,
        // an array, a sequence).
        if (target.Prim == Prim.Type && m.Name == "BaseDescriptor$")
        {
            // The display at a depth only run time knows: inline or deep, and
            // maybe another image's (DescriptorLayout), asked of the runtime
            // (Runtime.DisplayAt), which decodes it.
            VReg depth = Numbered(_e, _e.Load(IrType.I32, obj, Head(DescDepth), 4, immutable: true));
            VReg below = _f.NewReg(IrTypes.Word, "basedesc");
            Block read = _f.NewBlock("basedescread");
            Block done = _f.NewBlock("basedescend");
            _e.CopyTo(below, Imm(0, IrTypes.Word));
            _e.Branch(_e.Binary(Opcode.GtS, depth, 0), read, done);
            _e.SetBlock(read);
            // Never a silent null: Type.BaseType with no runtime to read the
            // display is a compile that cannot be made, as DescribedAs is.
            MethodSymbol displayAt = RuntimeMethod("DisplayAt", 2) ?? throw new InvalidOperationException("the runtime has no DisplayAt");
            Require(displayAt);
            VReg index = _e.Binary(Opcode.Sub, depth, 1);
            _e.CopyTo(below, R(_e.Call(CallLabel(displayAt), IrTypes.Word, R(AsParam(obj, displayAt.Params[0].Type)), R(AsParam(index, displayAt.Params[1].Type)))!));
            _e.Jump(done);
            _e.SetBlock(done);
            return below;
        }
        // A NULLABLE'S T (NullableDescriptor): its element word where its
        // flags say Nullable`1, null for any other type -- a class's word
        // there is its type context.
        if (target.Prim == Prim.Type && m.Name == "NullableUnderlying$")
        {
            VReg nullableFlags = Numbered(_e, _e.Load(IrType.I32, obj, Head(DescFlags), 4, false));
            VReg underlying = _f.NewReg(IrTypes.Word, "underlying");
            Block readUnderlying = _f.NewBlock("nullableof");
            Block underlyingEnd = _f.NewBlock("nullableofend");
            _e.CopyTo(underlying, Imm(0, IrTypes.Word));
            _e.Branch(_e.Binary(Opcode.And, nullableFlags, TypeFlagNullable), readUnderlying, underlyingEnd);
            _e.SetBlock(readUnderlying);
            _e.CopyTo(underlying, R(ReadHeadRefFromStart(_e, obj, DescElement, DataField.Identity)));
            _e.Jump(underlyingEnd);
            _e.SetBlock(underlyingEnd);
            return underlying;
        }
        // AN ARRAY'S ELEMENT AND RANK, a vector's or a rectangular array's,
        // asked of the runtime (TypeArrayElement, TypeArrayRank): null and 0
        // for any type that is no array.
        if (target.Prim == Prim.Type && m.Name == "ArrayRank$" && RuntimeMethod("TypeArrayRank", 1) is null)
        {
            throw new InvalidOperationException("the runtime has no TypeArrayRank");
        }
        if (target.Prim == Prim.Type && m.Name is "ArrayElement$" or "ArrayRank$"
            && RuntimeMethod(m.Name == "ArrayRank$" ? "TypeArrayRank" : "TypeArrayElement", 1) is MethodSymbol asked)
        {
            Require(asked);
            VReg answer = _e.Call(CallLabel(asked), IrTypes.Of(asked.Returns), R(AsParam(obj, asked.Params[0].Type)))!;
            if (m.Name == "ArrayRank$") return answer.Type == IrType.I32 ? answer : _e.Unary(Opcode.Trunc64, R(answer), IrType.I32);
            return answer;
        }
        // AN ARRAY'S ELEMENT (ElementIdentity): its element word where its
        // flags say an array -- kind 1, a string being kind 3 -- null for any
        // other type, whose word 10 means something else. (A runtime without
        // TypeArrayElement: vectors only.)
        if (target.Prim == Prim.Type && m.Name == "ArrayElement$")
        {
            VReg kindFlags = Numbered(_e, _e.Load(IrType.I32, obj, Head(DescFlags), 4, false));
            VReg element = _f.NewReg(IrTypes.Word, "element");
            Block readElement = _f.NewBlock("elementof");
            Block elementEnd = _f.NewBlock("elementofend");
            _e.CopyTo(element, Imm(0, IrTypes.Word));
            _e.Branch(_e.Binary(Opcode.Eq, _e.Binary(Opcode.And, kindFlags, 3), 1), readElement, elementEnd);
            _e.SetBlock(readElement);
            _e.CopyTo(element, R(ReadHeadRefFromStart(_e, obj, DescElement, DataField.Identity)));
            _e.Jump(elementEnd);
            _e.SetBlock(elementEnd);
            return element;
        }
        // A readonly static table's is the constant it was made with
        // (TableLength), so a loop to its Length and the checks inside it
        // ask the same question (InductionBounds).
        if (m.Name == "Length")
            return target.IsArray && _knownLengths.TryGetValue(obj, out int tableLength) ? _e.Const(tableLength, IrType.I32)
                : target.IsArray ? _e.Unary(Opcode.ArrayLength, R(obj), IrType.I32) : CountOf(_e, obj);
        if (m.Name == "LongLength")
            return _e.Unary(Opcode.SExt32, R(_e.Unary(Opcode.ArrayLength, R(obj), IrType.I32)), IrType.I64);
        VReg full = FullNameOf(_e, ReadHeadRefFromStart(_e, obj, DescName, DataField.Same, nullable: false));
        if (m.Name == "Namespace")
        {
            MethodSymbol? space = StringMethod(m, Prelude.TypeNamespaceMethod, 1, "a type's namespace");
            return space is null ? _e.Const(0, IrTypes.Word) : _e.Call(CallLabel(space), IrTypes.Word, R(full))!;
        }
        if (m.Name == "FullName" || !HasStringMethod(Prelude.TypeNameMethod)) return full;
        MethodSymbol? simple = StringMethod(m, Prelude.TypeNameMethod, 1, "a type's name");
        return simple is null ? full : _e.Call(CallLabel(simple), IrTypes.Word, R(full))!;
    }

    /// <summary>
    /// What .NET calls a type, which is what object.ToString answers for one
    /// that declares no ToString of its own: `System.Byte`, not `byte`.
    /// </summary>
    private static string RuntimeName(Type t) => t.Prim switch
    {
        Prim.Bool => "System.Boolean",
        Prim.I8 => "System.SByte",   Prim.U8 => "System.Byte",
        Prim.I16 => "System.Int16",  Prim.U16 => "System.UInt16",
        Prim.I32 => "System.Int32",  Prim.U32 => "System.UInt32",
        Prim.I64 => "System.Int64",  Prim.U64 => "System.UInt64",
        Prim.F32 => "System.Single", Prim.F64 => "System.Double",
        Prim.Char => "System.Char",  Prim.String => "System.String",
        Prim.Any => "System.Object",
        Prim.NInt => "System.IntPtr", Prim.NUInt => "System.UIntPtr",
        Prim.Void => "System.Void",
        _ => t.Symbol is { } named ? TypeDecl.Unaside(named.Key) : t.ToString(),
    };

    /// <summary>`x?.Member`: the member when x is something, and null when it is not.</summary>
    // THROUGH CALLS, INDEXERS AND `!` TOO, the checker's own rule
    // (NullConditionalAssignment.Linked): `n?.Self().Label` is still in n's
    // chain after the call, and `a?.B!.C` after the `!` -- read plainly, the
    // first asked Label of the null the call came to, the second read C as
    // a value where the checker had made it a nullable.
    private static bool InConditionalChain(Expr e) => NullConditionalAssignment.Linked(e);

    /// <summary>
    /// An empty Nullable of this type, a zeroed slot of the frame: read, never
    /// written through, and nothing the heap holds. Only where zero bytes ARE
    /// an empty one (EmptyIsZero): a value held out of line has a block of its
    /// own NullableEmpty makes, and a zeroed cell's null pointer there was
    /// copied from address 0 (`P? v = a?.b.Pv` for a struct P holding an int?).
    /// </summary>
    private bool EmptyIsZero(Type result) => !HasStructFields(StructOf(result));

    private VReg EmptyCellInFrame(Type result)
    {
        TypeSymbol shape = StructOf(result);
        int size = Math.Max(4, shape.InstanceSize);
        FrameSlot slot = _f.NewSlot((size + 7) & ~7, Math.Min(_t.Align64, Math.Max(4, shape.InlineAlign)), "noval");
        VReg cell = RegOf(new SlotOperand(slot));
        _e.Emit(Opcode.MemSet, null, R(cell), new ImmOperand(0, IrType.I32), new ImmOperand(size, IrTypes.Word));
        return cell;
    }

    private VReg EmitConditionalMember(MemberExpr m)
    {
        Type result = _b.TypeOf(m);
        VReg dest = _f.NewReg(IrTypes.Of(result), "qm");
        VReg obj = Eval(m.Target);
        Block some = _f.NewBlock("qmsome");
        Block end = _f.NewBlock("qmend");

        // An empty Nullable when the answer is one: what `?.` gives for null.
        // A ZEROED SLOT OF THIS FRAME, not a block of the heap: the answer is
        // read, never written through -- the other arm is the member's own
        // cell inside the object -- so a cell nobody else holds is all the
        // null arm needs, and a heap one joined with an object's interior
        // was a block per `x?.Flag == false` that nothing could free. In an
        // iterator's or async body, whose frame a suspension ends, the heap.
        if (result.IsNullableValue && _stateMachine is null && EmptyIsZero(result))
        {
            _e.CopyTo(dest, R(EmptyCellInFrame(result)));
        }
        else
        {
            _e.CopyTo(dest, result.IsNullableValue ? R(NullableEmpty(m, result)) : Imm(0, dest.Type));
        }
        _e.Branch(obj, some, end);
        _e.SetBlock(some);

        // A PROPERTY IS AS ORDINARY A MEMBER AS A FIELD, and `?.` reads either.
        // The receiver has already been evaluated and tested, so the getter is
        // called with it rather than with the expression -- which would
        // evaluate the left-hand side a second time, and C# evaluates it once.
        _b.Resolved.TryGetValue(m, out Sym? sym);

        (VReg? value, Type held) = sym switch
        {
            FieldSym { Field.Static: false } f
                => (LoadPlace(PlaceOfField(f.Field, obj, m)), f.Field.Type),
            PropertyGetSym { Getter.Static: false } p
                => (CallAccessor(p.Getter, self: false, target: null, receiver: obj), p.Getter.Returns),
            _ when IsIntrinsicMember(m, _b.TypeOf(m.Target))
                => (IntrinsicMember(m, _b.TypeOf(m.Target), obj), m.Name switch { "Length" => Type.I32, "LongLength" => Type.I64, _ => Type.String }),
            _ => ((VReg?)null, result),
        };

        if (value is null)
        {
            Error(m, $"'?.' cannot read '{m.Name}' here yet");
            _e.Jump(end);
            _e.SetBlock(end);
            return dest;
        }

        if (result.IsNullableValue && !held.IsNullableValue)
        {
            value = Box(m, value, held);
        }
        _e.CopyTo(dest, R(value));
        _e.Jump(end);
        _e.SetBlock(end);
        return dest;
    }

    // ---- allocation, boxing, objects ------------------------------------------------------

    /// <summary>
    /// Memory for an object, from the runtime's allocator. Zeroed by the
    /// allocator: every field of a new object is its default, which the
    /// language promises and the code generator relies on.
    /// </summary>
    private VReg Allocate(Node at, long bytes, bool described = false)
    {
        return AllocateDynamic(at, _e.Const(bytes, IrTypes.Word), described: described);
    }

    private VReg AllocateDynamic(Node at, VReg bytes, bool leaf = false, bool described = false)
    {
        // Memory that can hold no reference -- a string, an array of bytes,
        // characters or floating-point numbers -- comes from AllocLeaf where
        // the runtime has it: the collector marks it and never scans it.
        //
        // AN OBJECT WHOSE VTABLE IS STORED NEXT comes from AllocObject: the
        // collector finds its references through the descriptor that vtable
        // names, not by trying every word (Gc.KindObject). Only where the
        // vtable really is the first thing written -- a class instance, a box,
        // a closure, an array -- and never a struct's block, a cell or a
        // coroutine's frame, whose words no descriptor describes.
        MethodSymbol? alloc = (leaf ? RuntimeMethod("AllocLeaf", 1) : null)
                           ?? (described ? RuntimeMethod("AllocObject", 1) : null)
                           ?? RuntimeMethod("Alloc", 1);
        if (alloc is null)
        {
            Error(at, $"allocation needs {RuntimeType}.Alloc, which no compiled source provides; compile with the system library");
            return _e.Const(0, IrTypes.Word);
        }
        Require(alloc);
        VReg arg = Convert(at, bytes, IrTypes.Word == IrType.I64 ? Type.I64 : Type.I32, alloc.Params[0].Type);
        VReg r = _e.Call(CallLabel(alloc), IrTypes.Of(alloc.Returns), R(arg))!;
        return r.Type == IrTypes.Word ? r : _e.Unary(Opcode.Trunc64, r);
    }

    /// <summary>
    /// What a Nullable&lt;T&gt; holds: its value, or, when it has none,
    /// InvalidOperationException as .NET's Value throws it.
    /// </summary>
    private VReg NullableValue(VReg cell, Type inner)
    {
        Block some = _f.NewBlock("nvsome"), none = _f.NewBlock("nvnone");
        _e.Branch(HasValue(cell), some, none);
        _e.SetBlock(none);
        if (RuntimeMethod("NoValue", 0) is MethodSymbol fail)
        {
            Require(fail);
            _e.Call(CallLabel(fail), IrType.Void);
        }
        _e.Emit(Opcode.Trap, null);
        _e.Unreachable();
        _e.SetBlock(some);
        return NullableRead(cell, inner.AsNullable());
    }

    /// <summary>The struct a value of this type is (BindResult.StructOf): a nullable value's Nullable&lt;T&gt; shape too.</summary>
    private TypeSymbol StructOf(Type t) => _b.StructOf(t);

    /// <summary>Whether a Nullable&lt;T&gt; has a value: its first byte, hasValue.</summary>
    private VReg HasValue(VReg nullable) => Numbered(_e, _e.Load(IrType.I32, nullable, 0, 1, false));

    /// <summary>Where a Nullable&lt;T&gt;'s value is, after hasValue at T's alignment.</summary>
    private MemPlace NullableValuePlace(VReg nullable, Type type)
    {
        FieldSymbol value = StructOf(type.IsNullableValue ? type : type.AsNullable()).Fields[1];
        return new MemPlace(R(nullable), value.Offset, value.Type, Inline: value.Inline);
    }

    /// <summary>A Nullable&lt;T&gt;'s value, read without asking whether it has one.</summary>
    private VReg NullableRead(VReg nullable, Type type) => LoadPlace(NullableValuePlace(nullable, type));

    /// <summary>A Nullable&lt;T&gt; with no value: all of it zero, as default(T?) is.</summary>
    private VReg NullableEmpty(Node at, Type type) => NewStruct(at, StructOf(type.IsNullableValue ? type : type.AsNullable()));

    /// <summary>
    /// A value made a Nullable&lt;T&gt; holding it (C# 10.2.6): hasValue set and
    /// the value after it, a struct like any other -- held in line where it
    /// is held, and on the stack where it goes no further.
    /// </summary>
    private VReg Box(Node at, VReg value, Type held)
    {
        Type nullable = held.IsNullableValue ? held : held.AsNullable();
        // A reference's `?` is an annotation: the reference is the value.
        if (!nullable.IsNullableValue)
        {
            return value;
        }
        TypeSymbol shape = StructOf(nullable);
        VReg made = NewStruct(at, shape);
        _e.Store(R(made), Imm(1, IrType.I32), 0, 1);
        FieldSymbol slot = shape.Fields[1];
        Type inner = nullable.Underlying;
        if (slot.Inline)
        {
            StoreNewElement(made, slot.Offset, inner, value);
        }
        else
        {
            if (IsStructValue(inner)) value = CopyStruct(at, value, StructOf(inner));
            StoreNew(made, value, slot.Offset, inner);
        }
        return made;
    }

    private VReg EmitNew(NewExpr nw)
    {
        Type type = _b.TypeOf(nw);
        TypeSymbol? sym = type.Symbol;

        if (nw.Utf8Bytes is { } utf8)
        {
            return _e.Address(Utf8Data(utf8));
        }

        if (nw.Elements is { } written)
        {
            Type element = type.Element ?? Type.I32;
            VReg count = _e.Const(written.Count, IrType.I32);
            VReg array = AllocateArray(nw, count, element, ArrayMadeDescriptor(nw, element));
            int stride = ElementStride(element);
            for (int i = 0; i < written.Count; i++)
            {
                VReg value = InlineElement(element) ? InlineValue(new MemPlace(R(array), 0, element, Inline: true), written[i], element) : EvalAs(written[i], element);
                StoreNewElement(array, _t.ArrayHeaderBytes + (long)i * stride, element, value);
            }
            return array;
        }

        if (nw.ArraySize is not null)
        {
            Type element = type.Element ?? Type.I32;
            VReg count = EvalAs(nw.ArraySize, Type.I32);
            return AllocateArray(nw, count, element, ArrayMadeDescriptor(nw, element));
        }

        // `new object()`: a header and nothing else, the thing to lock on.
        if (sym is null && type.Prim == Prim.Any && nw.Args.Count == 0)
        {
            VReg bare = Allocate(nw, _t.ObjectHeaderBytes, described: true);
            _e.Store(R(bare), new SymOperand(ObjectDescriptor(), _t.DescriptorBytes), 0, _t.WordSize);
            return bare;
        }

        // `new IntPtr(n)` and `new UIntPtr(n)`: the machine word the number
        // is, as a conversion makes it -- an nint is no object to allocate.
        if (sym is null && type.Prim is Prim.NInt or Prim.NUInt && nw.Args.Count == 1)
        {
            Type given = _b.TypeOf(nw.Args[0]);
            return Convert(nw, Eval(nw.Args[0]), given, type);
        }

        if (sym is null)
        {
            return Fail(nw, $"'{type}' cannot be allocated");
        }

        // MAKING ONE TOUCHES THE TYPE. Before the allocation, because the
        // initialiser may be what fills in whatever the constructor reads.
        // AND EVERY TYPE IT DERIVES FROM: their own methods read their
        // statics untested (TouchType, from inside the type), on the ground
        // that making one touched the type -- and a MethodDecl made is a
        // MemberDecl nobody made, whose shared empty list read null.
        for (TypeSymbol? made = sym; made is not null; made = made.Base) TouchType(made);

        int size = Math.Max(sym.Kind == TypeKind.Class ? _t.ObjectHeaderBytes : 1, sym.InstanceSize);
        // A STRUCT MADE IS A VALUE, in the frame from the start (StructInFrame),
        // zero as the allocator's block was, its constructor writing it there.
        bool inFrame = sym.Kind == TypeKind.Struct && ValueInFrame(sym);
        VReg obj;
        if (inFrame && _newInto is { } into && ReferenceEquals(into.Made, nw) && !HasStructFields(sym))
        {
            // BUILT WHERE IT IS RETURNED (NewInto): the caller's result
            // buffer, zeroed as a slot of this frame would be.
            _newInto = null;
            _newTaken = true;
            obj = into.At;
            _e.Emit(Opcode.MemSet, null, R(obj), new ImmOperand(0, IrType.I32), Imm(Math.Max(4, sym.InstanceSize), IrTypes.Word));
        }
        else
        {
            obj = inFrame
                ? FrameTree(sym, zero: true)
                : Allocate(nw, size, described: sym.Kind == TypeKind.Class);
        }

        if (sym.Kind == TypeKind.Class && nw.CanonSlot >= 0)
        {
            // Judged as the shared class it is in every way but its type (Instr.StoredValue).
            _e.StoreDescribed(obj, VtableOf(sym), CanonMadeVtable(nw, sym), _t.WordSize);
        }
        else if (sym.Kind == TypeKind.Class && nw.NeedSlot >= 0 && _needDictionary is not null && SharedCopy(sym))
        {
            // A shared method copy's: the type its caller found (NeedEntry),
            // judged as the shared class it is in every way but its type.
            VReg vt = _e.Binary(Opcode.Add, NeedOr(nw.NeedSlot, () => _e.Address(ClassDescriptor(sym))), _t.DescriptorBytes);
            // Stamped for the analyses with the canonical copy, the shared
            // face every instantiation it may be answers for
            // (VirtualTargets.OfSharedFace): stamped Holder<object>, it was
            // no HolderBase<string> to them, and a list a HolderBase<string>
            // kept was given back under it.
            TypeSymbol face = sym.Decl?.Canon is string canonical && _b.Types.TryGetValue(canonical, out TypeSymbol? shared) ? shared : sym;
            _e.StoreDescribed(obj, VtableOf(face), vt, _t.WordSize);
        }
        else if (sym.Kind == TypeKind.Class)
        {
            _e.Store(R(obj), VtableOf(sym), 0, _t.WordSize);
        }

        // ITS STRUCT FIELDS ARE ZERO VALUES, not null pointers, before the
        // constructor or the initialiser runs: `new XformMatrix { M11 = one }`
        // left M12 null and Clone read address 0 copying it. A tree of the
        // frame has its own already (FrameTree).
        if (!inFrame) InitStructFields(nw, obj, sym);

        MethodSymbol? ctor = _b.NewConstructors.TryGetValue(nw, out MethodSymbol? selected)
                           ? selected
                           : sym.Methods.FirstOrDefault(c => c.IsCtor && c.Params.Count == nw.Args.Count);

        // A class that declares no constructor has C#'s implicit one, which
        // chains to the base's parameterless constructor -- so a Puppy with
        // no constructor still runs Dog's, which runs Animal's.
        if (ctor is null && nw.Args.Count == 0)
        {
            ctor = ImplicitConstructor(sym);
        }

        // A "text"u8 LITERAL AS THE SPAN IT IS TYPED (Parser's Tok.Utf8Str:
        // `new ReadOnlySpan<byte>(the bytes)`): the span's pointer form over a
        // headerless blob (Utf8Blob), owner null, as .NET's own u8 literal is
        // a span over the image's data -- no array object, so nothing a
        // loader writes in an image that moves. A u8 array typed byte[] stays
        // an object (Utf8Data): the program holds it as one.
        if (ctor is not null && nw.Args is [NewExpr { Utf8Bytes: { } spanBytes }] && sym.Decl is { Template: "ReadOnlySpan" }
            && sym.Methods.FirstOrDefault(c => c.IsCtor && !c.Static && c.Params.Count == 2 && c.Params[0].Type.IsPointer && c.Params[1].Type.Prim == Prim.I32) is MethodSymbol pointerForm)
        {
            VReg bytes = _e.Binary(Opcode.Add, _e.Address(Utf8Blob(spanBytes)), Utf8BlobBytesAt);
            HintStruct(pointerForm, _b.TypeOf(nw));
            CallDirect(pointerForm, IrType.Void, new List<Operand> { R(obj), R(bytes), Imm(spanBytes.Length, IrType.I32) });
            EmitInitialiser(nw, obj);
            return obj;
        }

        if (ctor is not null)
        {
            List<Operand> args = new() { R(obj) };
            if (nw.ArgumentOrder.Count != 0)
            {
                Operand[] prepared = new Operand[nw.Args.Count];
                foreach (int index in nw.ArgumentOrder)
                    prepared[index] = R(EvalAs(nw.Args[index], ctor.Params[index]));
                args.AddRange(prepared);
            }
            else
                for (int i = 0; i < nw.Args.Count; i++)
                    args.Add(R(EvalAs(nw.Args[i], ctor.Params[i])));
            HintStruct(ctor, _b.TypeOf(nw));
            CallDirect(ctor, IrType.Void, args);
        }

        EmitInitialiser(nw, obj);
        return obj;
    }

    /// <summary>
    /// The parameterless constructor a class without one inherits: the first
    /// declared parameterless constructor up the base chain, which is what
    /// each implicit constructor in between would have called.
    /// </summary>
    private static MethodSymbol? ImplicitConstructor(TypeSymbol sym)
    {
        for (TypeSymbol? t = sym.Base; t is not null; t = t.Base)
        {
            MethodSymbol? found = t.Methods.FirstOrDefault(c => c.IsCtor && !c.Static && c.Params.Count == 0);
            if (found is not null)
            {
                return found;
            }
            if (t.Methods.Any(c => c.IsCtor && !c.Static))
            {
                return null;    // only parameterised constructors: the binder would have refused
            }
        }
        return null;
    }

    /// <summary>An array: header, count, and count times the stride, zeroed.</summary>
    /// <summary>
    /// A new array of `element`, described as such -- or by `described`, the
    /// descriptor a shared copy read for its `T[]` (CanonEntry), which says
    /// what the instantiation's element is where `element` is the machine word.
    /// </summary>
    private VReg AllocateArray(Node at, VReg count, Type element, VReg? described = null)
    {
        int stride = ElementStride(element);
        CheckArrayCount(count, stride);
        VReg bytes = stride == 1 ? count : _e.Binary(Opcode.Mul, count, stride);
        VReg total = _e.Binary(Opcode.Add, WordOf(bytes), _t.ArrayHeaderBytes);
        bool inline = InlineElement(element);
        bool references = inline && InlineHasReferences(StructOf(element));
        VReg array = AllocateDynamic(at, total, inline ? !references : LeafElement(element), described: true);
        string desc = SequenceDescriptor(ElementKey(element), stride, isString: false, inline ? references : null, elementType: element);
        if (described is not null)
        {
            // Judged as the machine word's array, which it is in every way
            // but the element type it reports (Instr.StoredValue).
            _e.StoreDescribed(array, new SymOperand(desc, _t.DescriptorBytes), _e.Binary(Opcode.Add, described, _t.DescriptorBytes), _t.WordSize);
        }
        else
        {
            _e.Store(R(array), new SymOperand(desc, _t.DescriptorBytes), 0, _t.WordSize);
        }
        _e.Emit(Opcode.InitArrayLength, null, R(array), R(count));

        // Held in line, every element is zero already: its default.
        if (inline)
        {
            return array;
        }

        // AN ARRAY OF STRUCTS HOLDS VALUES, each zero until written: `arr[1].X
        // = 5` on a fresh array is legal C#. With structs as blocks that means
        // one block per element, allocated here. Inline layout would make
        // this one allocation; that is the later design, and this is what
        // keeps the semantics right until then.
        if (IsStructValue(element))
        {
            int size = Math.Max(1, StructOf(element).InstanceSize);
            VReg index = _f.NewReg(IrType.I32, "ei");
            _e.CopyTo(index, Imm(0, IrType.I32));
            Block top = _f.NewBlock("eloop");
            Block body = _f.NewBlock("ebody");
            Block done = _f.NewBlock("edone");
            _e.Jump(top);
            _e.SetBlock(top);
            _e.Branch(_e.Binary(Opcode.LtS, index, count), body, done);
            _e.SetBlock(body);
            VReg block = NewStruct(at, StructOf(element));
            VReg slot = _e.Binary(Opcode.Add, array, ElementOffset(index, stride));
            StoreNewReference(slot, block, _t.ArrayHeaderBytes);
            _e.CopyTo(index, R(_e.Binary(Opcode.Add, index, 1)));
            _e.Jump(top);
            _e.SetBlock(done);
        }
        return array;
    }

    /// <summary>
    /// THE COUNT OF A NEW ARRAY, checked before its size is worked out: at
    /// most as many elements as fit the largest allocation, compared unsigned
    /// so that a negative count fails too. Unchecked, `new byte[-1]` asked for
    /// fifteen bytes and got a length word every index passed, and a count
    /// whose size wrapped 32 bits got a 16-byte block the same way -- and an
    /// array of structs then had its element pointers written past the end.
    /// A constant count in range folds the test away.
    /// </summary>
    private void CheckArrayCount(VReg count, int stride)
    {
        long limit = (0x7FFFFFF0L - _t.ArrayHeaderBytes) / stride;
        Block ok = _f.NewBlock("acount");
        Block bad = _f.NewBlock("abad");
        _e.Branch(_e.Binary(Opcode.LeU, count, (int)limit), ok, bad);
        _e.SetBlock(bad);
        MethodSymbol? fail = RuntimeMethod("ArraySize", 1);
        if (fail is not null)
        {
            Require(fail);
            _e.Call(CallLabel(fail), IrType.Void, R(count));
        }
        _e.Emit(Opcode.Trap, null);
        _e.Unreachable();
        _e.SetBlock(ok);
    }

    /// <summary>
    /// Whether an array of these holds nothing the collector need follow:
    /// elements too narrow to be an address, or floating point. Arrays of
    /// int, long and the pointer-sized types stay scanned -- this code keeps
    /// addresses in them -- as do structs (each element is a block), every
    /// reference type, and every NULLABLE one: a `bool?` or `double?` element
    /// is the address of its cell, with the Prim of the value inside.
    /// </summary>
    private static bool LeafElement(Type element) => !element.IsNullableValue && !element.IsReference && !element.IsArray
        && !element.IsPointer && element.Symbol is null
        && element.Prim is Prim.U8 or Prim.I8 or Prim.Bool or Prim.Char or Prim.I16 or Prim.U16 or Prim.F32 or Prim.F64;

    /// <summary>The `{ A = 1, B = 2 }` after a constructor, and collection initialisers.</summary>
    private void EmitInitialiser(NewExpr nw, VReg obj) => EmitInitBody(nw.Body, obj);

    private void EmitInitBody(InitBody body, VReg obj)
    {
        foreach (InitAdd add in body.Adds)
        {
            if (!_b.InitAdder.TryGetValue(add, out MethodSymbol? adder))
            {
                continue;
            }
            List<Operand> args = new() { R(obj) };
            for (int i = 0; i < add.Args.Count; i++)
            {
                args.Add(R(EvalAs(add.Args[i], adder.Params[i])));
            }
            CallMethod(adder, obj, args);
        }

        foreach (InitIndex one in body.Indexes)
        {
            // An array member's element, set in place; `^k` is its length less k.
            if (_b.InitElement.TryGetValue(one, out Type? array))
            {
                VReg index = one.Args[0] is FromEndExpr end
                    ? _e.Binary(Opcode.Sub, _e.Unary(Opcode.ArrayLength, R(obj), IrType.I32), EvalAs(end.Offset, Type.I32))
                    : EvalAs(one.Args[0], Type.I32);
                VReg element = EvalAs(one.Value, array.Element!);
                StorePlace(ElementPlace(obj, index, array, array.Element!, one), element);
                continue;
            }
            if (!_b.InitIndexer.TryGetValue(one, out MethodSymbol? setter))
            {
                continue;
            }
            List<Operand> args = new() { R(obj) };
            for (int i = 0; i < one.Args.Count; i++)
            {
                args.Add(R(EvalAs(one.Args[i], setter.Params[i])));
            }
            ParamSymbol vp = setter.Params[one.Args.Count];
            args.Add(R(EvalAs(one.Value, vp)));
            CallMethod(setter, obj, args);
        }

        foreach (InitAssign init in body.Inits)
        {
            // `Name = { … }` reads the member and fills in what it finds there,
            // so nothing is assigned: the nested elements run against that.
            if (init.Nested is InitBody nested)
            {
                VReg inner;

                if (_b.InitField.TryGetValue(init, out FieldSymbol? held))
                {
                    inner = LoadPlace(PlaceOfField(held, obj, init));
                }
                else if (_b.InitGetter.TryGetValue(init, out MethodSymbol? getter))
                {
                    VReg? got = CallMethod(getter, obj, new List<Operand> { R(obj) });

                    if (got is null)
                    {
                        continue;
                    }
                    inner = got;
                }
                else
                {
                    continue;
                }

                EmitInitBody(nested, inner);
                continue;
            }

            if (_b.InitField.TryGetValue(init, out FieldSymbol? field))
            {
                Place fieldPlace = PlaceOfField(field, obj, init);
                StorePlace(fieldPlace, InlineValue(fieldPlace, init.Value!, field.Type));
                continue;
            }

            if (!_b.InitSetter.TryGetValue(init, out MethodSymbol? setter))
            {
                continue;
            }
            ParamSymbol p = setter.Params[0];
            VReg v = EvalAs(init.Value!, p);
            CallMethod(setter, obj, new List<Operand> { R(obj), R(v) });
        }
    }

    /// <summary>
    /// A lambda is an object made where it was written, holding what it
    /// captured -- or, capturing nothing, one object in the data section made
    /// once for the program, as .NET caches such a delegate: every
    /// evaluation the same delegate, nothing allocated per call (a LINQ
    /// operator's predicate was 24 bytes left to the collector at every call
    /// whose iterator another unit kept).
    /// </summary>
    private VReg EmitLambda(LambdaExpr lam, ClosureInfo made)
    {
        // A CALL-ONLY LOCAL FUNCTION'S CLOSURE IS THE METHOD'S ENVIRONMENT
        // BLOCK (Binder.ArrangeLocalFunctionEnvironment): its cell variables
        // are words of the block already; what it captures by value -- `this`,
        // a parameter nothing writes -- is written into its word here.
        if (_env is { } env && _envAddr is { } block && env.Lambdas.Contains(lam))
        {
            foreach ((FieldSymbol f, Sym from) in made.Captures)
            {
                // Its own word of the block already: nothing to put there.
                if (from is LocalSym own && (DeclOf(own) is LocalDecl declared && env.Locals.ContainsKey(declared) || env.Syms.ContainsKey(own))) continue;
                if (from is ParamSym { Boxed: true } kept && env.Params.ContainsKey(kept.Index)) continue;
                // A shared variable's cell, or a value.
                if (CaptureValue(from, lam) is not { } value) continue;
                if (f.Boxed) StoreNewReference(block, value, f.Offset);
                else StoreNew(block, value, f.Offset, f.Type, f);
            }
            return block;
        }
        // A LAMBDA OF SHARED CODE (LambdaExpr.CanonEntry): its closure as the
        // instantiation's, from its type context -- the variant's static
        // object where it captures nothing; its own where the table has none.
        VReg? entry = lam.CanonEntry >= 0 && lam.CanonSelf is not null && _b.TypeOf(lam.CanonSelf).Symbol is { } home && SharedContext(home)
            && home.Decl?.TemplateArgs.Count is int parameters
            ? ContextEntryOrZero(Eval(lam.CanonSelf), home, 2 * parameters + lam.CanonEntry) : null;
        if (made.Captures.Count == 0)
        {
            return entry is null ? _e.Address(StaticClosure(made.Type)) : EntryOr(entry, StaticClosure(made.Type));
        }
        VReg obj = Allocate(lam, Math.Max(_t.ObjectHeaderBytes, made.Type.InstanceSize), described: true);
        if (entry is null) _e.Store(R(obj), VtableOf(made.Type), 0, _t.WordSize);
        else _e.StoreDescribed(obj, VtableOf(made.Type), VariantVtable(entry, VtableOf(made.Type)), _t.WordSize);

        foreach ((FieldSymbol f, Sym from) in made.Captures)
        {
            if (CaptureValue(from, lam) is not { } value) continue;

            if (f.Boxed)
            {
                StoreNewReference(obj, value, f.Offset);
            }
            else
            {
                StoreNew(obj, value, f.Offset, f.Type, f);
            }
        }

        return obj;
    }

    /// <summary>What a closure field over `from` is filled with where the closure is made: a cell, or a value.</summary>
    private VReg? CaptureValue(Sym from, LambdaExpr lam)
    {
        {
            VReg value;

            // A boxed local hands over its CELL, not the value in it: sharing
            // the address is the whole of capture by reference.
            //
            // AND ONE WITHOUT A DECLARATION HANDS OVER THE CELL TOO. A
            // pattern's binding, an `out var`, a foreach cursor: no statement
            // declared them, so their cell was made on entry and is held here
            // rather than in a local's register. Handing over the VALUE instead
            // left the closure with a field marked as a cell and a number in
            // it, and the lambda then read whatever that number addressed.
            // A VALUE TAKEN NOW: a method group's receiver, evaluated where
            // the delegate is made (Binder.MethodGroupLambda).
            if (from is ValueSym taken)
            {
                value = Eval(taken.Value);
            }
            else if (from is LocalSym { Boxed: true } cell && DeclOf(cell) is LocalDecl d)
            {
                value = LocalReg(d);
            }
            else if (from is LocalSym { Boxed: true } made2 && DeclOf(made2) is null
                     && _symCells.TryGetValue(made2, out VReg? held) && held is not null)
            {
                value = held;
            }
            else if (from is FieldSym { Field.Boxed: true } cellField)
            {
                value = _e.Load(IrTypes.Word, _this!, cellField.Field.Offset);
            }
            else if (from is ParamSym { Boxed: true } parameter && _paramCells.TryGetValue(parameter.Index, out VReg? parameterCell))
            {
                value = parameterCell;
            }
            // A GENERIC LOCAL FUNCTION'S CAPTURED VARIABLE arrives as the
            // address of the enclosing method's cell (ParamSym.Cell), which
            // is the cell: handed on as it is, the lambda shares it.
            else if (from is ParamSym { Cell: true } cellParameter)
            {
                value = _params[cellParameter.Index];
            }
            else
            {
                Place? p = PlaceOfSym(from, lam);
                if (p is null)
                {
                    return null;
                }
                value = LoadPlace(p);
            }
            return value;
        }
    }

    private readonly Dictionary<TypeSymbol, string> _staticClosures = new();

    /// <summary>
    /// THE ONE OBJECT OF A CLOSURE CLASS THAT CAPTURES NOTHING, laid down in
    /// the writable data section as an allocation would leave it: its vtable,
    /// the rest of its header zero (a lock or a hash may be written there).
    /// No collector frees it -- a pointer outside the heap is no block -- and
    /// no analysis takes it for something made here, so nothing frees it at
    /// all. One per closure class in each module.
    /// </summary>
    private string StaticClosure(TypeSymbol type)
    {
        if (_staticClosures.TryGetValue(type, out string? known)) return known;
        int w = _t.WordSize;
        long size = Math.Max(_t.ObjectHeaderBytes, type.InstanceSize);
        byte[] block = new byte[(size + w - 1) / w * w];
        string descriptor = ClassDescriptor(type);
        string sym = "sc_" + descriptor;
        DataItem item = new(sym, block)
        {
            Align = _t.Align64, FromLibrary = IsLibrary(type), SystemCode = SystemCode(type), SourcePath = SourcePathOf(type),
            Exported = false, NoReferences = true,
        };
        item.Relocs.Add(new DataReloc(0, descriptor, _t.DescriptorBytes));
        _m.Data.Add(item);
        _staticClosures[type] = sym;
        return sym;
    }

    /// <summary>`x with { A = 1 }`: allocate, copy every field, then override.</summary>
    private VReg EmitWith(WithExpr copy, TypeSymbol shape)
    {
        VReg src = Eval(copy.Source);
        VReg obj = Allocate(copy, Math.Max(_t.ObjectHeaderBytes, shape.InstanceSize), described: shape.Kind == TypeKind.Class);
        if (shape.Kind == TypeKind.Class)
        {
            _e.Store(R(obj), VtableOf(shape), 0, _t.WordSize);
        }

        for (TypeSymbol? walk = shape; walk is not null; walk = walk.Base)
        {
            foreach (FieldSymbol f in walk.Fields.Where(f => !f.Static))
            {
                // One held in line is its bytes, copied as they are.
                if (f.Inline)
                {
                    VReg from = f.Offset == 0 ? src : _e.Binary(Opcode.Add, src, f.Offset);
                    VReg to = f.Offset == 0 ? obj : _e.Binary(Opcode.Add, obj, f.Offset);
                    CardMarkCopied(obj, StructOf(f.Type), f.Offset, ahead: true);
                    _e.Emit(Opcode.MemCopy, null, R(to), R(from), Imm(Math.Max(1, StructOf(f.Type).InstanceSize), IrTypes.Word));
                    CardMarkCopied(obj, StructOf(f.Type), f.Offset);
                    continue;
                }
                VReg v = LoadPlace(new MemPlace(R(src), f.Offset, f.Type, Field: f));
                // A struct field is copied, not shared with the source.
                if (!f.Boxed && IsStructValue(f.Type))
                {
                    v = CopyStruct(copy, v, StructOf(f.Type));
                }
                StoreNew(obj, v, f.Offset, f.Type, f);
            }
        }

        foreach (InitAssign init in copy.Inits)
        {
            if (init.Value is Expr given && _b.InitField.TryGetValue(init, out FieldSymbol? field))
            {
                VReg v = EvalAs(given, field.Type);
                if (field.Inline) StorePlace(new MemPlace(R(obj), field.Offset, field.Type, false, true), v);
                else
                {
                    // With the card, as the copied fields' stores have it
                    // (StoreNew): the value's evaluation may have collected
                    // since the copy was made, and made it old.
                    CardMarkAhead(new MemPlace(R(obj), field.Offset, field.Type), v);
                    _e.Store(R(obj), R(v), field.Offset, LoadSize(field.Type));
                    // Tagged as every other store to the field is: the field
                    // proof must see what a `with` puts there.
                    if (TagsField(field)) _e.Block.Instrs[^1].Field = FieldKey(field);
                    _e.Block.Instrs[^1].Family = FieldFamily(field, field.Offset);
                    CardMark(new MemPlace(R(obj), field.Offset, field.Type), v);
                }
            }
            // Through its own accessor, on the copy (Binder: a property with a body).
            else if (init.Value is Expr set && _b.InitSetter.TryGetValue(init, out MethodSymbol? setter))
            {
                VReg v = EvalAs(set, setter.Params[0]);
                CallMethod(setter, obj, new List<Operand> { R(obj), R(v) });
            }
        }
        return obj;
    }

    // ---- type tests ------------------------------------------------------------------

    /// <summary>
    /// Whether an object is of a type. For a class: the object's descriptor
    /// display, indexed by the wanted type's depth, names the wanted type.
    /// For an interface: the object's interface array contains it. Null is
    /// never anything.
    /// </summary>
    /// <summary>
    /// Whether a reference is a string, read from the string bit in its
    /// descriptor -- the same bit Sys.IsString reads.
    ///
    /// String has no TypeSymbol to compare a descriptor against, so a type test
    /// against it cannot go through TypeTest; the bit is what the runtime has
    /// instead, and it is exact.
    /// </summary>
    private VReg StringTest(VReg obj, Type operand)
    {
        // A value type is never a string, and a load through it would read a
        // number as a pointer: decided here, from the static type.
        if (!CouldHoldReference(operand))
        {
            return _e.Const(0, IrType.I32);
        }

        VReg result = _f.NewReg(IrType.I32, "isstr");
        Block some = _f.NewBlock("strsome");
        Block end = _f.NewBlock("strend");
        _e.CopyTo(result, Imm(0, IrType.I32));
        _e.Branch(obj, some, end);
        _e.SetBlock(some);
        VReg vt = _e.Load(IrTypes.Word, obj, 0);
        VReg flags = Numbered(_e, _e.Load(IrType.I32, vt, AtAnchor(DescFlags)));
        VReg bit = _e.Binary(Opcode.And, flags, 2);
        _e.CopyTo(result, R(_e.Binary(Opcode.Ne, R(bit), Imm(0, IrType.I32), IrType.I32)));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>The same reference when it is a string, null when it is not.</summary>
    private VReg AsStringValue(VReg obj, Type operand)
    {
        VReg test = StringTest(obj, operand);
        VReg result = _f.NewReg(IrTypes.Word, "asstr");
        Block yes = _f.NewBlock("asstryes");
        Block no = _f.NewBlock("asstrno");
        Block end = _f.NewBlock("asstrend");
        _e.Branch(test, yes, no);
        _e.SetBlock(yes);
        _e.CopyTo(result, R(obj));
        _e.Jump(end);
        _e.SetBlock(no);
        _e.CopyTo(result, Imm(0, IrTypes.Word));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>Whether a value of this static type can carry an object header at all.</summary>
    private static bool CouldHoldReference(Type t)
    {
        return t.Prim is Prim.String or Prim.Any or Prim.NullLiteral
            || t.ParamName is not null
            || t.Symbol is { Kind: TypeKind.Class or TypeKind.Interface }
            || t.IsArray;
    }

    /// <summary>
    /// Whether a type tested in a shared copy names object where a type
    /// parameter stood: there object is the copy's word, any reference --
    /// not System.Object -- and by variance every List would be an
    /// IReadOnlyList<U> of it. Such a test is exact, as before variance: the
    /// test that knows U at this call is the shape's (ShapeTest).
    /// </summary>
    private bool StandInArguments(TypeSymbol want)
    {
        bool shared = _typeArgs is not null || _method?.Owner is TypeSymbol owner && (SharedCopy(owner) || CanonicalCopy(owner));
        return shared && want.TemplateArgTypes.Any(a => a.Prim == Prim.Any && a.Symbol is null || a.Symbol is TypeSymbol named && "t_" + TypeKey(named) == ObjectDispatch);
    }

    /// <summary>The class library's System.Array (Core.cor), which every array is.</summary>
    private static bool SystemArrayClass(TypeSymbol t)
        => t is { Kind: TypeKind.Class, Name: "Array", Decl: { Outer: null, TypeParams.Count: 0, Template: null } } && SystemCode(t);

    private VReg TypeTest(VReg obj, TypeSymbol want)
    {
        VReg result = _f.NewReg(IrType.I32, "is");
        Block notNull = _f.NewBlock("tnn");
        Block yes = _f.NewBlock("tyes");
        Block no = _f.NewBlock("tno");
        Block end = _f.NewBlock("tend");

        _e.Branch(obj, notNull, no);
        _e.SetBlock(notNull);
        VReg vt = _e.Load(IrTypes.Word, obj, 0);
        VReg desc = _e.Binary(Opcode.Sub, vt, _t.DescriptorBytes);

        if (want.Kind == TypeKind.Interface)
        {
            // A BOXED NUMBER, ENUM OR A STRING IS ITS SYSTEM INTERFACES
            // (BoxedFaces), asked of its descriptor here: a box of int is
            // one table in every unit, which lists no specialisation only
            // some units make.
            if (BoxedFaceTest(desc, want) is VReg boxedFace)
            {
                Block scan = _f.NewBlock("tscan0");
                _e.Branch(boxedFace, yes, scan);
                _e.SetBlock(scan);
            }
            // Scan the counted interface list (DescriptorLayout): word 4
            // names it, null for a type that implements none; its entries
            // are identity fields from its start.
            VReg wanted = _e.Address(InterfaceDescriptor(want));
            VReg list = ReadHeadRef(_e, vt, DescInterfaces, DataField.Same, nullable: true);
            VReg left = _f.NewReg(IrTypes.Word, "ifcleft");
            VReg cursor = _f.NewReg(IrTypes.Word, "ifc");
            _e.CopyTo(left, Imm(0, IrTypes.Word));
            _e.CopyTo(cursor, R(list));
            Block counted = _f.NewBlock("tlist");
            Block loop = _f.NewBlock("tscan");
            Block more = _f.NewBlock("tmore");
            // A VARIANT INTERFACE OR DELEGATE the object's class does not
            // name may still be one it is, by variance: a Func<string> is a
            // Func<object>. Asked of the runtime once the list is through
            // (Runtime.DescribedAs, which reads the variance the descriptors
            // carry); any other interface is its exact self or nothing.
            Block exhausted = no;
            if (VarianceRecord(want) is not null && !StandInArguments(want) && RuntimeMethod("DescribedAs", 2) is MethodSymbol described)
            {
                exhausted = _f.NewBlock("tvariant");
                Block savedBlock = _e.Block;
                _e.SetBlock(exhausted);
                Require(described);
                VReg answer = _e.Call(CallLabel(described), IrTypes.Of(described.Returns),
                    R(AsParam(desc, described.Params[0].Type)), R(AsParam(wanted, described.Params[1].Type)))!;
                _e.Branch(answer.Type == IrType.I32 ? answer : _e.Unary(Opcode.Trunc64, R(answer), IrType.I32), yes, no);
                _e.SetBlock(savedBlock);
            }
            // AN ARRAY IS ITS SEQUENCE INTERFACES (ArrayFaces), which its table
            // names none of: asked of the array once the list is through --
            // IEnumerable of any, IList<U> of a U[] (Runtime.DescribedAs, by
            // covariance too) -- where no variance asks the runtime already.
            else if (AnsweredByArrays(want) && ArrayFaceOf(want) == ArrayFace.Sequence)
            {
                exhausted = _f.NewBlock("tarrface");
                Block savedBlock = _e.Block;
                _e.SetBlock(exhausted);
                VReg flags = Numbered(_e, _e.Load(IrType.I32, desc, Head(DescFlags)));
                VReg array = _e.Binary(Opcode.Eq, R(_e.Binary(Opcode.And, flags, 3)), Imm(1, IrType.I32), IrType.I32);
                if (ArrayFaceElement(want) is null || RuntimeMethod("DescribedAs", 2) is not MethodSymbol askArray)
                {
                    _e.Branch(array, yes, no);
                }
                else
                {
                    Block ask = _f.NewBlock("tarrask");
                    _e.Branch(array, ask, no);
                    _e.SetBlock(ask);
                    Require(askArray);
                    VReg answer = _e.Call(CallLabel(askArray), IrTypes.Of(askArray.Returns),
                        R(AsParam(desc, askArray.Params[0].Type)), R(AsParam(wanted, askArray.Params[1].Type)))!;
                    _e.Branch(answer.Type == IrType.I32 ? answer : _e.Unary(Opcode.Trunc64, R(answer), IrType.I32), yes, no);
                }
                _e.SetBlock(savedBlock);
            }
            _e.Branch(list, counted, loop);
            _e.SetBlock(counted);
            _e.CopyTo(left, R(ReadTableCount(_e, list)));
            _e.Jump(loop);
            _e.SetBlock(loop);
            _e.Branch(left, more, exhausted);
            _e.SetBlock(more);
            _e.CopyTo(cursor, R(_e.Binary(Opcode.Add, cursor, DescriptorLayout.WordBytes)));
            _e.CopyTo(left, R(_e.Binary(Opcode.Sub, left, 1)));
            VReg entry = DecodeRef(list, _e.Load(IrType.I32, cursor, 0), MayBeIndirect);
            Block advance = _f.NewBlock("tnext");
            _e.Branch(_e.Binary(Opcode.Eq, entry, wanted), yes, advance);
            _e.SetBlock(advance);
            _e.Jump(loop);
        }
        else
        {
            if (SystemArrayClass(want))
            {
                // System.Array IS EVERY ARRAY (C# 10.2.8), which no array's
                // descriptor names among its bases: asked of the descriptor's
                // kind, an array's 1 in its low bits (Runtime.DescribedAs).
                // Not an array, it is a class like any other -- a rectangular
                // array's (__RectangularArray) derives from Array -- and the
                // test below asks its bases.
                VReg kind = _e.Binary(Opcode.And, _e.Load(IrType.I32, desc, Head(DescFlags)), 3);
                Block asClass = _f.NewBlock("tarrayclass");
                _e.Branch(_e.Binary(Opcode.Eq, kind, 1), yes, asClass);
                _e.SetBlock(asClass);
            }
            VReg depth = Numbered(_e, _e.Load(IrType.I32, desc, Head(DescDepth)));
            Block deep = _f.NewBlock("tdeep");
            _e.Branch(_e.Binary(Opcode.GeS, depth, want.Depth), deep, no);
            _e.SetBlock(deep);
            // THE DISPLAY'S ENTRY AT ITS DEPTH (DescriptorLayout): inline for
            // a class shallower than eight, in the deep display past them --
            // which a class this deep always has (its depth said so above).
            VReg entry;
            if (want.Depth < DescriptorLayout.InlineDisplay)
            {
                entry = ReadRef(_e, vt, DescriptorLayout.DisplayEntryAt(want.Depth), DataField.Identity, nullable: false);
            }
            else
            {
                VReg deepTable = ReadHeadRef(_e, vt, DescDeepDisplay, DataField.Same, nullable: false);
                entry = ReadRef(_e, deepTable, DescriptorLayout.DeepEntriesAt + (long)(want.Depth - DescriptorLayout.InlineDisplay) * DescriptorLayout.WordBytes,
                    DataField.Identity, nullable: false);
            }
            VReg wanted = _e.Address(ClassDescriptor(want));
            _e.Branch(_e.Binary(Opcode.Eq, entry, wanted), yes, no);
        }

        _e.SetBlock(yes);
        _e.CopyTo(result, Imm(1, IrType.I32));
        _e.Jump(end);
        _e.SetBlock(no);
        _e.CopyTo(result, Imm(0, IrType.I32));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>
    /// Whether an object, by its descriptor, is a box of a number, bool, char
    /// or enum, or a string, that implements a system interface
    /// (BoxedFaces): nonzero when it is; null when the interface is none of
    /// them.
    /// </summary>
    private VReg? BoxedFaceTest(VReg desc, TypeSymbol want)
    {
        Type? argument = want.TemplateArgTypes.Count == 1 ? want.TemplateArgTypes[0] : null;
        BoxedFaces.Face face = BoxedFaces.Of(want, argument);
        if (face == BoxedFaces.Face.None) return null;
        VReg Is(string descriptor) => _e.Binary(Opcode.Eq, R(desc), R(_e.Address(descriptor)), IrType.I32);
        VReg flags = Numbered(_e, _e.Load(IrType.I32, desc, Head(DescFlags)));
        VReg Flagged(int flag) => _e.Binary(Opcode.Ne, R(_e.Binary(Opcode.And, flags, flag)), new ImmOperand(0, IrType.I32), IrType.I32);
        switch (face)
        {
            case BoxedFaces.Face.Comparable:
                return _e.Binary(Opcode.Or, Flagged(TypeFlagPrimitive | TypeFlagEnum), Is(StringDescriptor()));
            case BoxedFaces.Face.Formattable:
            {
                VReg number = _e.Binary(Opcode.And, Flagged(TypeFlagPrimitive),
                    _e.Binary(Opcode.Ne, R(desc), R(_e.Address(BoxDescriptor(Type.Bool))), IrType.I32));
                return _e.Binary(Opcode.Or, Flagged(TypeFlagEnum), number);
            }
            case BoxedFaces.Face.Convertible:
            {
                // Every primitive box but nint's and nuint's, which .NET's
                // IntPtr and UIntPtr are not, any enum's, and a string.
                VReg native = _e.Binary(Opcode.Or, Is(BoxDescriptor(Type.NInt)), Is(BoxDescriptor(Type.NUInt)));
                VReg number = _e.Binary(Opcode.And, Flagged(TypeFlagPrimitive),
                    _e.Binary(Opcode.Eq, R(native), new ImmOperand(0, IrType.I32), IrType.I32));
                return _e.Binary(Opcode.Or, _e.Binary(Opcode.Or, Flagged(TypeFlagEnum), number), Is(StringDescriptor()));
            }
            default:
                if (argument is null) return null;
                if (argument.Prim == Prim.String && !argument.IsArray) return Is(StringDescriptor());
                if (argument.Symbol is null && !argument.IsArray && !argument.IsNullableValue && !argument.IsPointer
                    && BoxedFaces.IsPrimitive(argument.Prim))
                {
                    return Is(BoxDescriptor(argument));
                }
                return null;
        }
    }

    /// <summary>
    /// A [ComImport] INTERFACE'S RUNTIME-CALLABLE WRAPPER: `__Wrap`, the
    /// static method of the class ComDeclarations wrote beside the
    /// interface, or null when the type is not one. A COM object a program
    /// holds (System.__ComObject) implements no interface of its own: being
    /// cast to one is a QueryInterface for its IID, answered by a wrapper
    /// that does implement it, as .NET's cast of a __ComObject is.
    /// </summary>
    private MethodSymbol? ComWrap(TypeSymbol want)
    {
        if (want.Kind != TypeKind.Interface || want.Decl is not TypeDecl d || !ComDeclarations.IsComImport(d)) return null;
        string key = (d.Outer is null ? "" : d.Outer + ".") + ComDeclarations.RcwName(d);
        if (!_b.Types.TryGetValue(key, out TypeSymbol? rcw)) return null;
        return rcw.Methods.FirstOrDefault(m => m.Name == ComDeclarations.WrapMethod && m.Static && m.Params.Count == 1);
    }

    /// <summary>
    /// `o as IFoo` for a [ComImport] IFoo: the object itself when it
    /// implements the interface, else its wrapper's answer -- a new wrapper
    /// over the interface the COM object gave for the IID, or null when it
    /// is not a COM object or would not give one.
    /// </summary>
    private VReg ComAs(VReg obj, TypeSymbol want, MethodSymbol wrap)
    {
        VReg test = TypeTest(obj, want);
        VReg result = _f.NewReg(IrTypes.Word, "comas");
        Block yes = _f.NewBlock("comyes");
        Block no = _f.NewBlock("comno");
        Block end = _f.NewBlock("comend");
        _e.Branch(test, yes, no);
        _e.SetBlock(yes);
        _e.CopyTo(result, R(obj));
        _e.Jump(end);
        _e.SetBlock(no);
        Require(wrap);
        VReg wrapped = _e.Call(CallLabel(wrap), IrTypes.Word, R(AsParam(obj, wrap.Params[0].Type)))!;
        _e.CopyTo(result, R(wrapped));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>The object when it is of the type, null otherwise: what `as` answers.</summary>
    private VReg AsType(VReg obj, TypeSymbol want)
    {
        if (ComWrap(want) is MethodSymbol comWrap)
        {
            return ComAs(obj, want, comWrap);
        }
        VReg test = TypeTest(obj, want);
        VReg result = _f.NewReg(IrTypes.Word, "as");
        Block yes = _f.NewBlock("asyes");
        Block no = _f.NewBlock("asno");
        Block end = _f.NewBlock("asend");
        _e.Branch(test, yes, no);
        _e.SetBlock(yes);
        _e.CopyTo(result, R(obj));
        _e.Jump(end);
        _e.SetBlock(no);
        _e.CopyTo(result, Imm(0, IrTypes.Word));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>
    /// Whether an object is an array of this type: `o is byte[]`.
    ///
    /// AN ARRAY'S TYPE IS ITS DESCRIPTOR, one per element type and stride and
    /// shared by every unit (SequenceDescriptor), so the test is one address
    /// compared with another -- which is also why `(object)"ab" is byte[]` is
    /// false although a string is laid out as bytes: strings have a
    /// descriptor of their own.
    ///
    /// C#'s ARRAY COVARIANCE for `object[]`: any array whose elements are
    /// references is one, `string[]` included, and an array of values is not.
    /// The descriptor's flags say exactly that (TypeFlagReferenceElements).
    /// Between two class element types (`Dog[] is Animal[]`), and between
    /// integral value elements alike once their sign is folded (`(object)
    /// new int[1] is uint[]`, an int enum's array, as the CLR casts arrays),
    /// the array's own element (word 10, ElementIdentity) is asked of the
    /// wanted one (Runtime.ArrayOf, ElementFits) when the descriptors differ.
    /// Any other value element -- bool, char, a float, a struct -- folds with
    /// nothing, and its test is the one compare.
    /// </summary>
    private VReg ArrayTest(VReg obj, Type array)
    {
        Type element = array.Element!;
        VReg result = _f.NewReg(IrType.I32, "isarr");
        Block some = _f.NewBlock("arrsome");
        Block end = _f.NewBlock("arrend");
        _e.CopyTo(result, Imm(0, IrType.I32));
        _e.Branch(obj, some, end);
        _e.SetBlock(some);
        VReg vt = _e.Load(IrTypes.Word, obj, 0);
        VReg wanted = _e.Address(SequenceDescriptor(ElementKey(element), ElementStride(element), isString: false, elementType: element),
                                 _t.DescriptorBytes);
        _e.CopyTo(result, R(_e.Binary(Opcode.Eq, R(vt), R(wanted), IrType.I32)));
        if (element.Prim == Prim.Any && element.ArrayRank == 0)
        {
            Block other = _f.NewBlock("arrcov");
            _e.Branch(result, end, other);
            _e.SetBlock(other);
            // An array, not a string, of references (TypeFlagReferenceElements):
            // not one of structs holding references, nor of Nullable cells.
            VReg flags = Numbered(_e, ReadHeadWord(_e, vt, DescFlags));
            VReg kind = _e.Binary(Opcode.And, flags, 3 | TypeFlagReferenceElements);
            _e.CopyTo(result, R(_e.Binary(Opcode.Eq, R(kind), Imm(1 | TypeFlagReferenceElements, IrTypes.Word), IrType.I32)));
        }
        // COVARIANCE BETWEEN REFERENCE ELEMENTS: a Dog[] is an Animal[]; and
        // integral arrays folded by sign. Not the exact descriptor, then
        // asked of the element's (Runtime.ArrayOf).
        else if ((FoldsIntegral(element) ? ElementIdentity(element) : ElementDescriptor(element.AsNonNullable())) is string wantedElement
                 && RuntimeMethod("ArrayOf", 2) is MethodSymbol arrayOf)
        {
            Block other = _f.NewBlock("arrcov");
            _e.Branch(result, end, other);
            _e.SetBlock(other);
            // Asked only of an array (kind 1): anything else is no array of
            // the type, with no call made.
            Block asked = _f.NewBlock("arrask");
            VReg otherKind = _e.Binary(Opcode.And, Numbered(_e, ReadHeadWord(_e, vt, DescFlags)), 3);
            _e.Branch(_e.Binary(Opcode.Eq, otherKind, 1), asked, end);
            _e.SetBlock(asked);
            Require(arrayOf);
            VReg answer = _e.Call(CallLabel(arrayOf), IrTypes.Of(arrayOf.Returns),
                R(AsParam(obj, arrayOf.Params[0].Type)), R(AsParam(_e.Address(wantedElement), arrayOf.Params[1].Type)))!;
            _e.CopyTo(result, R(answer.Type == IrType.I32 ? answer : _e.Unary(Opcode.Trunc64, R(answer), IrType.I32)));
        }
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// Whether an array element folds with another by sign
    /// (GetNormalizedIntegralArrayElementType): an integral primitive, nint
    /// and nuint included, or an enum (whose kind is its underlying's) --
    /// never bool, char or a float, never a Nullable.
    private static bool FoldsIntegral(Type element)
    {
        if (element.IsArray || element.IsPointer || element.IsNullableValue || element.ParamName is not null) return false;
        if (element.Symbol is { Kind: TypeKind.Enum }) return true;
        return element.Symbol is null && element.Prim is Prim.I8 or Prim.I16 or Prim.I32 or Prim.I64
            or Prim.U8 or Prim.U16 or Prim.U32 or Prim.U64 or Prim.NInt or Prim.NUInt;
    }

    /// <summary>The object when it is an array of the type, null otherwise.</summary>
    private VReg AsArray(VReg obj, Type array)
    {
        VReg test = ArrayTest(obj, array);
        VReg result = _f.NewReg(IrTypes.Word, "asarr");
        Block yes = _f.NewBlock("asarryes");
        Block no = _f.NewBlock("asarrno");
        Block end = _f.NewBlock("asarrend");
        _e.Branch(test, yes, no);
        _e.SetBlock(yes);
        _e.CopyTo(result, R(obj));
        _e.Jump(end);
        _e.SetBlock(no);
        _e.CopyTo(result, Imm(0, IrTypes.Word));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>`(T[])o`: null passes, anything else must be such an array.</summary>
    private VReg CheckedArrayCast(Node at, VReg obj, Type array)
    {
        Block check = _f.NewBlock("acastck");
        Block ok = _f.NewBlock("acastok");
        Block bad = _f.NewBlock("acastbad");
        _e.Branch(obj, check, ok);
        _e.SetBlock(check);
        _e.Branch(ArrayTest(obj, array), ok, bad);
        _e.SetBlock(bad);
        CastFailed(obj, array);
        _e.SetBlock(ok);
        return obj;
    }

    /// <summary>A cast that is not a reinterpretation: null passes, anything else must be the type.</summary>
    private VReg CheckedCast(Node at, VReg obj, TypeSymbol want)
    {
        // A COM object cast to a [ComImport] interface: its wrapper, or
        // InvalidCastException when it has none to give (E_NOINTERFACE).
        if (ComWrap(want) is MethodSymbol comWrap)
        {
            VReg wrapped = ComAs(obj, want, comWrap);
            Block given = _f.NewBlock("comgiven");
            Block asked = _f.NewBlock("comasked");
            Block refused = _f.NewBlock("comrefused");
            _e.Branch(obj, asked, given);
            _e.SetBlock(asked);
            _e.Branch(wrapped, given, refused);
            _e.SetBlock(refused);
            CastFailed(obj, Type.Plain(want, Prim.Void));
            _e.SetBlock(given);
            return wrapped;
        }
        Block check = _f.NewBlock("castck");
        Block ok = _f.NewBlock("castok");
        Block bad = _f.NewBlock("castbad");
        _e.Branch(obj, check, ok);
        _e.SetBlock(check);
        _e.Branch(TypeTest(obj, want), ok, bad);
        _e.SetBlock(bad);
        CastFailed(obj, Type.Plain(want, Prim.Void));
        _e.SetBlock(ok);
        return obj;
    }

    /// <summary>
    /// The end of a cast that failed: InvalidCastException as .NET words it,
    /// "Unable to cast object of type 'X' to type 'Y'." -- the object's type
    /// read at run time, the one wanted written here -- and nothing after it.
    /// </summary>
    private void CastFailed(VReg obj, Type want)
    {
        // THE TYPE READ FIRST, the descriptor before the vtable as GetType
        // reads it, and the call handed that: a loop region's way out leaves
        // the region after these two and before the call (RegionPointsTo.
        // DescriptorReads), so the object is read before its lap's region is
        // zeroed, and nothing of it is live where the lap ends.
        if (RuntimeMethod("InvalidCastOfType", 2) is MethodSymbol typed)
        {
            Require(typed);
            VReg vt = _e.Load(IrTypes.Word, obj, 0);
            VReg descriptor = _e.Binary(Opcode.Sub, vt, _t.DescriptorBytes);
            _e.Call(CallLabel(typed), IrType.Void, R(descriptor), R(_e.Address(InternString(ShortTypeName(want)))));
        }
        else if (RuntimeMethod("InvalidCastTo", 2) is MethodSymbol named)
        {
            Require(named);
            _e.Call(CallLabel(named), IrType.Void, R(obj), R(_e.Address(InternString(ShortTypeName(want)))));
        }
        else if (RuntimeMethod("InvalidCast", 1) is MethodSymbol fail)
        {
            Require(fail);
            _e.Call(CallLabel(fail), IrType.Void, R(obj));
        }
        _e.Emit(Opcode.Trap, null);
        _e.Unreachable();
    }

    /// <summary>
    /// The end of a cast to a type only run time knows (a shared copy's T):
    /// InvalidCastException naming both types, the wanted one read off the
    /// descriptor that answered the test (Runtime.InvalidCastToType), or as
    /// CastFailed says it where the runtime has no such routine.
    /// </summary>
    private void CastFailedTo(VReg obj, VReg wanted, Type fallback)
    {
        if (RuntimeMethod("InvalidCastToType", 2) is MethodSymbol between)
        {
            Require(between);
            VReg vt = _e.Load(IrTypes.Word, obj, 0);
            VReg descriptor = _e.Binary(Opcode.Sub, vt, _t.DescriptorBytes);
            _e.Call(CallLabel(between), IrType.Void, R(descriptor), R(wanted));
            _e.Emit(Opcode.Trap, null);
            _e.Unreachable();
            return;
        }
        CastFailed(obj, fallback);
    }

    /// <summary>A type as Type.ToString writes it: its full name, a generic's arguments without their assemblies.</summary>
    private string ShortTypeName(Type t) => TypeText(DotNetTypeName(t));

    /// <summary>The library's String.TypeText, here for names written at compile time.</summary>
    private static string TypeText(string full)
    {
        int open = full.IndexOf("[[", StringComparison.Ordinal);
        if (open < 0) return full;
        System.Text.StringBuilder text = new(full[..open]);
        text.Append('[');
        int at = open + 1;
        bool first = true;
        while (at < full.Length && full[at] == '[')
        {
            int depth = 0, end = at, comma = -1;
            for (; end < full.Length; end++)
            {
                char c = full[end];
                if (c == '[') depth++;
                else if (c == ']') { depth--; if (depth == 0) break; }
                else if (c == ',' && depth == 1 && comma < 0) comma = end;
            }
            if (!first) text.Append(',');
            text.Append(TypeText(full.Substring(at + 1, (comma >= 0 ? comma : end) - at - 1)));
            first = false;
            at = end + 1;
            if (at < full.Length && full[at] == ',') at++;
        }
        return text.Append(']').Append(at + 1 <= full.Length ? full[(at + 1)..] : "").ToString();
    }

    /// <summary>
    /// THE ENTRY A SHARED COPY READS FOR ITS TYPE ARGUMENT (ICanonSlot):
    /// through its `this`'s descriptor, the table at the copy's own depth in
    /// that object's class chain (TypeContext).
    /// </summary>
    private VReg CanonEntry<T>(T at) where T : Expr, ICanonSlot
    {
        TypeSymbol shared = _b.TypeOf(at.CanonSelf!).Symbol ?? throw new InvalidOperationException("a shared copy's `this` has no class");
        VReg self = Eval(at.CanonSelf!);
        VReg vt = _e.Load(IrTypes.Word, self, 0);
        VReg context = ReadRef(_e, vt, AtAnchor(DescTypeContext), DataField.Same, nullable: true);
        VReg table = ReadRef(_e, context, (long)ContextDepth(shared) * DescriptorLayout.WordBytes, DataField.Same, nullable: true);
        return ReadEntry(_e, table, (long)(at.CanonSlot + 1) * DescriptorLayout.WordBytes);
    }

    /// <summary>
    /// The vtable `new X&lt;T&gt;()` in a shared copy stamps its object with
    /// (TypeDecl.CanonMade): the context's entry where it has one, and the
    /// shared class's own -- what it always was -- where it has none.
    /// </summary>
    private VReg CanonMadeVtable(NewExpr at, TypeSymbol shared)
    {
        TypeSymbol self = _b.TypeOf(at.CanonSelf!).Symbol ?? throw new InvalidOperationException("a shared copy's `this` has no class");
        VReg obj = Eval(at.CanonSelf!);
        VReg vt = _e.Load(IrTypes.Word, obj, 0);
        VReg context = ReadRef(_e, vt, AtAnchor(DescTypeContext), DataField.Same, nullable: true);
        VReg table = ReadRef(_e, context, (long)ContextDepth(self) * DescriptorLayout.WordBytes, DataField.Same, nullable: true);
        VReg count = Numbered(_e, ReadTableCount(_e, table));
        VReg result = _f.NewReg(IrTypes.Word, "madevt");
        Block read = _f.NewBlock("maderead");
        Block own = _f.NewBlock("madeown");
        Block done = _f.NewBlock("madedone");
        _e.Branch(_e.Binary(Opcode.LtU, Imm(at.CanonSlot, IrTypes.Word), R(count), IrType.I32), read, own);
        _e.SetBlock(read);
        VReg entry = ReadEntry(_e, table, (long)(at.CanonSlot + 1) * DescriptorLayout.WordBytes);
        Block present = _f.NewBlock("madehave");
        _e.Branch(entry, present, own);
        _e.SetBlock(present);
        _e.CopyTo(result, R(_e.Binary(Opcode.Add, entry, _t.DescriptorBytes)));
        _e.Jump(done);
        _e.SetBlock(own);
        _e.CopyTo(result, VtableOf(shared));
        _e.Jump(done);
        _e.SetBlock(done);
        return result;
    }

    /// <summary>
    /// The descriptor `new T[n]` or `new Box&lt;T&gt;[n]` in a shared copy makes
    /// its array with: the context's entry -- T's array's, or for an element
    /// made over the parameters (Monomorphiser.Canon) that array's -- where it
    /// has one, and the array as the shared copy names it where it has none.
    /// </summary>
    private VReg CanonArrayDescriptor(NewExpr nw, Type element)
    {
        VReg entry = CanonTypeEntry(nw);
        VReg result = _f.NewReg(IrTypes.Word, "madearr");
        Block named = _f.NewBlock("madearrnamed");
        Block end = _f.NewBlock("madearrend");
        _e.CopyTo(result, R(entry));
        _e.Branch(entry, end, named);
        _e.SetBlock(named);
        _e.CopyTo(result, R(_e.Address(SequenceDescriptor(ElementKey(element), ElementStride(element), isString: false, elementType: element))));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>
    /// A CONSTRUCTED TYPE OVER A SHARED COPY'S PARAMETERS, asked of an object
    /// (Monomorphiser.CanonTested): the descriptor its type context holds for
    /// that type -- ICollection of KernelModule, for a List of KernelModule --
    /// or, where it holds none, the type as the shared copy names it, over
    /// __canon. Either answers: an object the shared copy's own code made,
    /// of no known argument, lists the __canon form, as it always did.
    /// </summary>
    private VReg CanonTest<T>(T at, VReg obj, Func<VReg>? named) where T : Node, ICanonSlot
    {
        VReg entry = CanonTypeEntry(at);
        VReg result = _f.NewReg(IrType.I32, "iscanon");
        Block described = _f.NewBlock("iscdesc");
        Block namedBlock = _f.NewBlock("iscnamed");
        Block end = _f.NewBlock("iscend");
        _e.CopyTo(result, Imm(0, IrType.I32));
        _e.Branch(entry, described, namedBlock);
        _e.SetBlock(described);
        VReg found = DescribedTest(obj, entry);
        _e.CopyTo(result, R(found));
        _e.Branch(found, end, namedBlock);
        _e.SetBlock(namedBlock);
        if (named is not null) _e.CopyTo(result, R(named()));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>The entry the type context holds for a constructed type (CanonTest), 0 where its table has none.</summary>
    private VReg CanonTypeEntry<T>(T at) where T : Node, ICanonSlot
    {
        TypeSymbol self = _b.TypeOf(at.CanonSelf!).Symbol ?? throw new InvalidOperationException("a shared copy's `this` has no class");
        VReg obj = Eval(at.CanonSelf!);
        VReg vt = _e.Load(IrTypes.Word, obj, 0);
        VReg context = ReadRef(_e, vt, AtAnchor(DescTypeContext), DataField.Same, nullable: true);
        VReg table = ReadRef(_e, context, (long)ContextDepth(self) * DescriptorLayout.WordBytes, DataField.Same, nullable: true);
        VReg count = Numbered(_e, ReadTableCount(_e, table));
        VReg result = _f.NewReg(IrTypes.Word, "canonty");
        Block read = _f.NewBlock("canontyread");
        Block end = _f.NewBlock("canontyend");
        _e.CopyTo(result, Imm(0, IrTypes.Word));
        _e.Branch(_e.Binary(Opcode.LtU, Imm(at.CanonSlot, IrTypes.Word), R(count), IrType.I32), read, end);
        _e.SetBlock(read);
        _e.CopyTo(result, R(ReadEntry(_e, table, (long)(at.CanonSlot + 1) * DescriptorLayout.WordBytes)));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>A shared copy's cast to a constructed type over its parameters: null passes, anything else must be that type (CanonTest).</summary>
    private VReg CanonCheckedCast(CastExpr at, VReg obj, Type want)
    {
        Block check = _f.NewBlock("ccastck");
        Block ok = _f.NewBlock("ccastok");
        Block bad = _f.NewBlock("ccastbad");
        _e.Branch(obj, check, ok);
        _e.SetBlock(check);
        _e.Branch(CanonTest(at, obj, NamedTest(obj, want)), ok, bad);
        _e.SetBlock(bad);
        CastFailed(obj, want);
        _e.SetBlock(ok);
        return obj;
    }

    /// <summary>
    /// WHAT A CALL OF A SHARED METHOD COPY HANDS IT (Monomorphiser.CopyName):
    /// for each of its type parameters, the descriptor of what the caller
    /// bound it to where only run time knows that (CallExpr.HiddenTypeArgs)
    /// -- read from the caller's `this`'s type context, or passed on from
    /// the caller's own hidden arguments -- and 0 for the rest. A type
    /// argument the caller knows was put in the copy's body, which never
    /// reads its hidden argument.
    /// </summary>
    private List<Operand> HiddenTypeArguments(CallExpr call, int count)
    {
        List<Operand> args = new(count + 1);
        int[]? given = call.HiddenTypeArgs;
        // THE CLASS'S `this`, where the call names it (CallExpr.CanonSelf): a
        // lambda's body reads it from its closure.
        (VReg This, TypeSymbol Owner)? self = call.CanonSelf is { } named && _b.TypeOf(named).Symbol is { } owner && SharedContext(owner)
            ? (Eval(named), owner) : null;
        Operand dictionary = NeedDictionary(call, self);
        // A TYPE MADE OVER THE CALLER'S WORDS (CallExpr.HiddenMade): its
        // entry of the run, after the callee's own.
        int madeFrom = (call.HiddenNeeds?.Count ?? 0) - (call.HiddenMade?.Count ?? 0);
        for (int i = 0; i < count; i++)
        {
            args.Add(given is null || i >= given.Length ? Imm(0, IrTypes.Word)
                : given[i] == CallExpr.MadeHiddenArg ? call.HiddenMadeAt is { } at && i < at.Length && at[i] >= 0 && madeFrom >= 0 ? RunEntry(dictionary, madeFrom + at[i]) : Imm(0, IrTypes.Word)
                : self is { } of && given[i] >= 0 ? R(ContextEntry(of.This, of.Owner, 2 * given[i]))
                : RunTimeDescriptor(Type.CanonAny(given[i]), statics: false));
        }
        args.Add(dictionary);
        return args;
    }

    /// <summary>Entry `index` of a run a call hands on (NeedDictionary), or 0 where it hands none.</summary>
    private Operand RunEntry(Operand run, int index)
    {
        if (run is ImmOperand) return Imm(0, IrTypes.Word);
        VReg result = _f.NewReg(IrTypes.Word, "runentry");
        result.Number = true;
        Block read = _f.NewBlock("runread");
        Block end = _f.NewBlock("runend");
        _e.CopyTo(result, Imm(0, IrTypes.Word));
        _e.Branch(run, read, end);
        _e.SetBlock(read);
        _e.CopyTo(result, R(ReadEntry(_e, run, (long)index * DescriptorLayout.WordBytes)));
        _e.Jump(end);
        _e.SetBlock(end);
        return R(result);
    }

    /// <summary>Entry `entry` of the type context `self`'s class table holds at `owner`'s depth (TypeContext).</summary>
    private VReg ContextEntry(VReg self, TypeSymbol owner, int entry)
    {
        VReg vt = _e.Load(IrTypes.Word, self, 0);
        VReg context = ReadRef(_e, vt, AtAnchor(DescTypeContext), DataField.Same, nullable: true);
        VReg table = ReadRef(_e, context, (long)ContextDepth(owner) * DescriptorLayout.WordBytes, DataField.Same, nullable: true);
        return ReadEntry(_e, table, (long)(entry + 1) * DescriptorLayout.WordBytes);
    }

    /// <summary>
    /// THE DICTIONARY A CALL HANDS A SHARED METHOD COPY (MethodDecl.CopyNeeds):
    /// from a shared class's instance code, the run of its `this`'s type context
    /// that holds the copy's needs over this instantiation's arguments
    /// (CallExpr.HiddenNeeds, Monomorphiser.PlaceNeeds) -- where the table is
    /// long enough to hold them; 0 from anywhere else, and the copy makes
    /// what it always made.
    /// </summary>
    private Operand NeedDictionary(CallExpr call, (VReg This, TypeSymbol Owner)? self)
    {
        // FROM A SHARED METHOD COPY: the run of its own dictionary that holds
        // the callee's (Binder.PlaceCopyNeeds), where it was handed one.
        if (call.NeedCopy is not null)
        {
            if (call.HiddenNeedBase < 0 || call.HiddenNeeds is not { Count: > 0 } run || _needDictionary is null
                || !_b.Calls.TryGetValue(call, out MethodSymbol? copyCallee) || Canonical(copyCallee).Decl is not MethodDecl { CopyNeeds: { } copyAsked }
                || copyAsked.Count != run.Count - (call.HiddenMade?.Count ?? 0))
            {
                return Imm(0, IrTypes.Word);
            }
            VReg handed = _f.NewReg(IrTypes.Word, "tdictrun");
            handed.Number = true;
            Block has = _f.NewBlock("tdictrunhas");
            Block done = _f.NewBlock("tdictrunend");
            _e.CopyTo(handed, Imm(0, IrTypes.Word));
            _e.Branch(_needDictionary, has, done);
            _e.SetBlock(has);
            _e.CopyTo(handed, R(_e.Binary(Opcode.Add, _needDictionary, (long)call.HiddenNeedBase * DescriptorLayout.WordBytes)));
            _e.Jump(done);
            _e.SetBlock(done);
            return R(handed);
        }
        VReg? from = self?.This ?? ContextSelf;
        TypeSymbol? owner = self?.Owner ?? (ContextSelf is not null ? _method?.Owner : null);
        if (call.HiddenNeedBase < 0 || call.HiddenNeeds is not { Count: > 0 } needs
            || from is null || owner is null || !SharedContext(owner)
            || owner.Decl?.TemplateArgs.Count is not int parameters)
        {
            return Imm(0, IrTypes.Word);
        }
        // ONLY A RUN THE COPY READS WHOLE: a dictionary shorter than what the
        // copy now asks of it (its needs grown since the call was placed,
        // Binder.NoteCopyNeeds) would hand it what lies past the run.
        // THE COPY THAT RUNS (Canonical), whose dictionary is read.
        if (_b.Calls.TryGetValue(call, out MethodSymbol? callee) && Canonical(callee).Decl is MethodDecl { CopyNeeds: var asked }
            && (asked?.Count ?? 0) != needs.Count - (call.HiddenMade?.Count ?? 0))
        {
            return Imm(0, IrTypes.Word);
        }
        int start = 2 * parameters + call.HiddenNeedBase;
        VReg vt = _e.Load(IrTypes.Word, from, 0);
        VReg context = ReadRef(_e, vt, AtAnchor(DescTypeContext), DataField.Same, nullable: true);
        VReg table = ReadRef(_e, context, (long)ContextDepth(owner) * DescriptorLayout.WordBytes, DataField.Same, nullable: true);
        VReg count = Numbered(_e, ReadTableCount(_e, table));
        VReg result = _f.NewReg(IrTypes.Word, "tdictarg");
        result.Number = true;
        Block holds = _f.NewBlock("tdicthas");
        Block end = _f.NewBlock("tdictend");
        _e.CopyTo(result, Imm(0, IrTypes.Word));
        _e.Branch(_e.Binary(Opcode.LtU, Imm(start + needs.Count - 1, IrTypes.Word), R(count), IrType.I32), holds, end);
        _e.SetBlock(holds);
        _e.CopyTo(result, R(_e.Binary(Opcode.Add, table, (long)(1 + start) * DescriptorLayout.WordBytes)));
        _e.Jump(end);
        _e.SetBlock(end);
        return R(result);
    }

    /// <summary>
    /// A shared method copy's dictionary entry (NewExpr.NeedSlot): the
    /// descriptor its caller found for what it makes, or 0 -- no dictionary,
    /// or none there -- for the copy's own answer.
    /// </summary>
    private VReg NeedEntry(int slot)
    {
        VReg result = _f.NewReg(IrTypes.Word, "need");
        Block read = _f.NewBlock("needread");
        Block end = _f.NewBlock("needend");
        _e.CopyTo(result, Imm(0, IrTypes.Word));
        _e.Branch(_needDictionary!, read, end);
        _e.SetBlock(read);
        _e.CopyTo(result, R(ReadEntry(_e, _needDictionary!, (long)slot * DescriptorLayout.WordBytes)));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>
    /// Whether an object of this static type may be a delegate -- a closure or
    /// a multicast (TypeFlagDelegateObject): an object, a word only run time
    /// knows, a delegate type, or one of the compiler's delegate classes.
    /// Another class or interface never is: a closure derives from object and
    /// implements its delegate type alone.
    /// </summary>
    private static bool MayBeDelegate(Type t)
    {
        if (t.IsArray || t.IsPointer) return false;
        if (t.Symbol is not { } s) return t.Prim == Prim.Any;
        return s.Kind switch
        {
            TypeKind.Interface => s.Decl?.IsDelegate == true || s.Name == "IMulticastDelegate",
            TypeKind.Class => DelegateObject(s) || s.Name is "Object" or "Delegate" or "MulticastDelegate",
            _ => false,
        };
    }

    /// <summary>A descriptor where the dictionary holds one (NeedEntry), else the named one.</summary>
    private VReg NeedOr(int slot, Func<VReg> named)
    {
        VReg entry = NeedEntry(slot);
        VReg result = _f.NewReg(IrTypes.Word, "needor");
        Block own = _f.NewBlock("needown");
        Block end = _f.NewBlock("needorend");
        _e.CopyTo(result, R(entry));
        _e.Branch(entry, end, own);
        _e.SetBlock(own);
        _e.CopyTo(result, R(named()));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>
    /// A TYPE'S DESCRIPTOR WHERE RUN TIME MAY BE ASKED FOR IT (Type.CanonParam):
    /// a shared method copy's hidden argument; a shared class copy's type
    /// argument, from its `this`'s type context (TypeContext), where this
    /// function is that class's own instance code; with `statics`, any
    /// other type an interface's identity record could name, as
    /// ArgumentDescriptor names it. 0 for what none of these answer.
    /// </summary>
    private Operand RunTimeDescriptor(Type t, bool statics)
    {
        // A struct handed in made (KeyValuePair<V, K>) is no reference's identity:
        // what a shape asks of it is what it always was.
        if (t.CanonParam <= -2 && t.Symbol is not { Kind: TypeKind.Struct })
        {
            int k = -2 - t.CanonParam;
            return _typeArgs is not null && k < _typeArgs.Length ? R(_typeArgs[k]) : Imm(0, IrTypes.Word);
        }
        if (t.CanonParam >= 0)
        {
            // Only its own class's word (Type.CanonOwner): another's parameter
            // k is not this table's entry k.
            if (ContextSelf is not { } contextSelf || _method is not { } running || !SharedContext(running.Owner)
                || t.CanonOwner is string owner && owner != running.Owner.Key)
            {
                return Imm(0, IrTypes.Word);
            }
            VReg vt = _e.Load(IrTypes.Word, contextSelf, 0);
            VReg context = ReadRef(_e, vt, AtAnchor(DescTypeContext), DataField.Same, nullable: true);
            VReg table = ReadRef(_e, context, (long)ContextDepth(running.Owner) * DescriptorLayout.WordBytes, DataField.Same, nullable: true);
            return R(ReadEntry(_e, table, (long)(2 * t.CanonParam + 1) * DescriptorLayout.WordBytes));
        }
        return statics && ShapeDescriptor(t) is string named ? R(_e.Address(named)) : Imm(0, IrTypes.Word);
    }

    /// <summary>
    /// The descriptor that is a type argument's identity in an interface's
    /// identity record (ShapeRecord), or null for one that has none: a
    /// reference's as a shared copy's type context names it
    /// (ArgumentDescriptor, ShapeIdentifiable), a number's, a bool's, a
    /// char's or an enum's its box's -- one per type, every unit's copy one
    /// table -- and nothing for a struct, a pointer, a Nullable, an array or
    /// a type parameter.
    /// </summary>
    private string? ShapeDescriptor(Type t)
    {
        if (ShapeIdentifiable(t)) return ArgumentDescriptor(t);
        if (t.IsError || t.ParamName is not null || t.IsPointer || t.IsArray || t.IsNullableValue || t.Function is not null) return null;
        // Not a struct: its box's table would bring the struct's own members
        // into every program that names an interface over it.
        bool value = t.Symbol is null
            ? t.IsNumeric || t.Prim is Prim.Bool or Prim.Char
            : t.Symbol.Kind is TypeKind.Enum;
        return value ? BoxDescriptor(t) : null;
    }

    /// <summary>
    /// Whether a type argument has a descriptor that is its identity, for an
    /// interface's identity record (InterfaceDescriptor): a class, an
    /// interface, a string or object -- what a shared copy's type argument
    /// can be. Not a value type, whose ArgumentDescriptor is object's; not an
    /// array, nor anything made over a shared copy's own word.
    /// </summary>
    private static bool ShapeIdentifiable(Type t)
        => !t.IsError && t.ParamName is null && !t.IsPointer && !t.IsArray && !t.IsNullableValue
        && (t.Symbol is null ? t.Prim is Prim.String or Prim.Any
            : t.Symbol.Kind is TypeKind.Class or TypeKind.Interface && !MentionsCanon(t));

    /// <summary>
    /// A SHARED METHOD COPY'S TEST OF A GENERIC INTERFACE OVER ITS OWN TYPE
    /// PARAMETERS (BindResult.Shapes): whether the object implements the
    /// interface of that family over the descriptors its type arguments have
    /// at this call (Runtime.ShapedAs) -- IList of string, for a list of
    /// strings handed to a copy whose U is string -- or else the copy's own
    /// answer, as it names the interface over object: what a caller that
    /// could not say what U is gets, as every call did before.
    /// </summary>
    private VReg ShapeTest(CanonShape shape, VReg obj, Func<VReg>? named)
    {
        VReg result = _f.NewReg(IrType.I32, "isshape");
        _e.CopyTo(result, Imm(0, IrType.I32));
        Block namedBlock = _f.NewBlock("isshnamed");
        Block end = _f.NewBlock("isshend");
        if (CanonShape.FamilyOf(shape.Interface) is long family
            && RuntimeMethod("ShapedAs", 3 + CanonShape.MostArguments) is MethodSymbol shaped)
        {
            Require(shaped);
            Block some = _f.NewBlock("isshsome");
            _e.Branch(obj, some, end);
            _e.SetBlock(some);
            // IComparable<X> and IEquatable<X> of a string, which its table
            // does not name (BoxedFaces): the runtime answers it by X.
            long faceOf = BoxedFaces.Of(shape.Interface, Type.String) is BoxedFaces.Face.ComparableOf or BoxedFaces.Face.EquatableOf
                ? FaceOfShape : 0;
            // A CLASS is asked at its depth, by the identity record each
            // instantiation's type context holds there (TypeContext).
            bool cls = shape.Interface.Kind == TypeKind.Class;
            // AN ARRAY OR ITS WALKER, asked of its element (ArrayFaces).
            long arrayFace = ArrayFaceOf(shape.Interface) switch { ArrayFace.Sequence => ArrayFaceShape, ArrayFace.Walker => WalkerFaceShape, _ => 0 };
            long kind = cls ? ClassShape | ((long)shape.Interface.Depth << ClassShapeDepthShift) : faceOf | arrayFace;
            List<VReg> words = new()
            {
                obj,
                _e.Const(family, IrTypes.Word),
                _e.Const(shape.Args.Count | kind, IrTypes.Word),
            };
            List<VReg> given = new();
            for (int i = 0; i < CanonShape.MostArguments; i++)
            {
                Operand a = i < shape.Args.Count ? RunTimeDescriptor(shape.Args[i], statics: true) : Imm(0, IrTypes.Word);
                VReg word = a is RegOperand held ? held.Reg : _e.Const(((ImmOperand)a).Value, IrTypes.Word);
                words.Add(word);
                if (i < shape.Args.Count) given.Add(word);
            }
            // WHICH ARGUMENTS ARE OBJECT, for variance (Runtime.ShapeVariantFits):
            // object's descriptor is a class at depth 0 as every root is; its
            // address says it is object here, in the shape word the runtime
            // reads (its TypeFlagObject says so to Runtime.DescribedAs).
            if (!cls)
            {
                VReg objectDesc = _e.Address(ObjectDescriptor());
                VReg shapeWord = words[2];
                for (int i = 0; i < given.Count; i++)
                {
                    VReg isObject = _e.Binary(Opcode.Eq, R(given[i]), R(objectDesc), IrType.I32);
                    VReg bit = IrTypes.Word == IrType.I32 ? isObject : _e.Unary(Opcode.ZExt32, R(isObject), IrTypes.Word);
                    shapeWord = _e.Binary(Opcode.Or, R(shapeWord), R(_e.Binary(Opcode.Shl, bit, ShapeObjectShift + i)), IrTypes.Word);
                }
                words[2] = shapeWord;
            }
            Operand[] args = new Operand[words.Count];
            for (int i = 0; i < words.Count; i++) args[i] = R(AsParam(words[i], shaped.Params[i].Type));
            VReg answer = _e.Call(CallLabel(shaped), IrTypes.Of(shaped.Returns), args)!;
            _e.CopyTo(result, R(answer.Type == IrType.I32 ? answer : _e.Unary(Opcode.Trunc64, R(answer), IrType.I32)));
            // WITH EVERY ARGUMENT KNOWN the record's answer is the answer
            // (variance and a box's own faces included, Runtime.ShapedAs):
            // the copy's own test -- the type over object -- said yes of an
            // IList<object> where U was string, and of a Box<object>. Only an
            // argument no caller could say (0) leaves it to that test, as before.
            Block known = _f.NewBlock("isshknown");
            foreach (VReg word in given)
            {
                Block next = _f.NewBlock("isshgiven");
                _e.Branch(word, next, namedBlock);
                _e.SetBlock(next);
            }
            _e.Jump(known);
            _e.SetBlock(known);
            _e.Jump(end);
        }
        else
        {
            _e.Jump(namedBlock);
        }
        _e.SetBlock(namedBlock);
        if (named is not null) _e.CopyTo(result, R(named()));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>Runtime.ShapedAs's flag, beside the argument count: the family is IComparable`1 or IEquatable`1.</summary>
    private const long FaceOfShape = 256;

    /// <summary>Runtime.ShapedAs's flag for a class (its ShapeClass), whose depth is above ClassShapeDepthShift.</summary>
    private const long ClassShape = 512;
    private const int ShapeObjectShift = 24;
    private const int ClassShapeDepthShift = 16;

    /// <summary>The shape a test or cast asks, in a shared method copy that has its hidden arguments (ShapeTest), or null.</summary>
    private CanonShape? ShapeOf(Node node)
        => _typeArgs is not null && _b.Shapes.TryGetValue(node, out CanonShape? shape) ? shape : null;

    /// <summary>A shared method copy's cast to a generic interface over its type parameters: null passes, anything else must be one (ShapeTest).</summary>
    private VReg ShapeCheckedCast(CanonShape shape, VReg obj, Type want)
    {
        Block check = _f.NewBlock("scastck");
        Block ok = _f.NewBlock("scastok");
        Block bad = _f.NewBlock("scastbad");
        _e.Branch(obj, check, ok);
        _e.SetBlock(check);
        _e.Branch(ShapeTest(shape, obj, NamedTest(obj, want)), ok, bad);
        _e.SetBlock(bad);
        CastFailed(obj, want);
        _e.SetBlock(ok);
        return obj;
    }

    /// <summary>The shared copy's own test of a type, as it names it: an array's (ArrayTest), or a class's or an interface's (TypeTest).</summary>
    private Func<VReg>? NamedTest(VReg obj, Type? want)
        => want is null ? null
         : want.IsArray ? () => ArrayTest(obj, want)
         : want.Symbol is TypeSymbol named ? () => TypeTest(obj, named) : null;

    /// <summary>Whether a value is an object's address: a reference type, or object -- which a shared copy's T is.</summary>
    private static bool HeldByReference(Type t) => t.IsReference || t.Prim == Prim.Any && t.Symbol is null && !t.IsNullableValue;

    /// <summary>
    /// Whether a shared copy's type test can ask about a value of this type:
    /// an object's address, or a value it boxes (SharedSubject).
    /// </summary>
    private static bool SharedSubjectFits(Type t) => HeldByReference(t) || Boxable(t) || t.IsNullableValue && Boxable(t.Underlying);

    /// <summary>
    /// THE OBJECT A SHARED COPY'S TYPE TEST ASKS ABOUT: a reference as it
    /// is; a value boxed, as .NET's shared code asks it -- `5 is T` in the
    /// copy for IComparable true, in string's false, never answered as
    /// object's -- and a nullable's value boxed, or null where it holds none.
    /// A binding takes the box.
    /// </summary>
    private VReg SharedSubject(IsExpr isx, Type t)
    {
        VReg value = Eval(isx.Operand);
        if (HeldByReference(t)) return value;
        if (!t.IsNullableValue) return BoxValue(isx, value, t);
        VReg boxed = _f.NewReg(IrTypes.Word, "isbox");
        Block some = _f.NewBlock("isboxsome");
        Block end = _f.NewBlock("isboxend");
        _e.CopyTo(boxed, Imm(0, IrTypes.Word));
        _e.Branch(HasValue(value), some, end);
        _e.SetBlock(some);
        _e.CopyTo(boxed, R(BoxValue(isx, NullableRead(value, t), t.Underlying)));
        _e.Jump(end);
        _e.SetBlock(end);
        return boxed;
    }

    /// <summary>Whether an object, null being none, is of the type a descriptor read at run time names (Runtime.DescribedAs).</summary>
    private VReg DescribedTest(VReg obj, VReg want)
    {
        VReg result = _f.NewReg(IrType.I32, "isdesc");
        Block some = _f.NewBlock("isdsome");
        Block end = _f.NewBlock("isdend");
        _e.CopyTo(result, Imm(0, IrType.I32));
        _e.Branch(obj, some, end);
        _e.SetBlock(some);
        VReg desc = _e.Binary(Opcode.Sub, _e.Load(IrTypes.Word, obj, 0), _t.DescriptorBytes);
        _e.CopyTo(result, R(DescriptorTest(desc, want)));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>Whether a descriptor's type is the one another names, derives from it or implements it (Runtime.DescribedAs).</summary>
    private VReg DescriptorTest(VReg desc, VReg want)
    {
        MethodSymbol described = RuntimeMethod("DescribedAs", 2) ?? throw new InvalidOperationException("the runtime has no DescribedAs");
        Require(described);
        VReg answer = _e.Call(CallLabel(described), IrTypes.Of(described.Returns),
            R(AsParam(desc, described.Params[0].Type)), R(AsParam(want, described.Params[1].Type)))!;
        return answer.Type == IrType.I32 ? answer : _e.Unary(Opcode.Trunc64, R(answer), IrType.I32);
    }

    /// <summary>
    /// A SHARED COPY'S TEST OF A VALUE WITH NOTHING BOUND, of its own bare
    /// type parameter (`x is U`, `x is T`): of the descriptor its box would
    /// have (StructBoxVtable, else its own box descriptor), no box made -- a
    /// test, where a kernel's interrupt may be, allocates nothing. A nullable
    /// holding none is no match. Null where the value is an object's
    /// address, or a binding takes the box (SharedSubject). A test of a type
    /// made of the parameter (`x is IList<U>`: ShapeTest, CanonTest) still
    /// asks a box, as it reads the object.
    /// </summary>
    private VReg? BoxFreeTest(IsExpr isx, Type t, Func<VReg, VReg> test)
    {
        if (HeldByReference(t) || _b.PatternSlot.ContainsKey(isx)) return null;
        VReg value = Eval(isx.Operand);
        Type of = t.IsNullableValue ? t.Underlying : t;
        VReg Described() => StructBoxVtable(of) is VReg vtable
            ? _e.Binary(Opcode.Sub, vtable, _t.DescriptorBytes)
            : _e.Address(BoxDescriptor(of));
        if (!t.IsNullableValue) return test(Described());
        VReg result = _f.NewReg(IrType.I32, "isvalue");
        Block some = _f.NewBlock("isvaluesome");
        Block end = _f.NewBlock("isvalueend");
        _e.CopyTo(result, Imm(0, IrType.I32));
        _e.Branch(HasValue(value), some, end);
        _e.SetBlock(some);
        _e.CopyTo(result, R(test(Described())));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>Whether a descriptor is what a hidden type argument describes; any where the call handed none (0).</summary>
    private VReg HiddenDescribed(VReg desc, VReg want)
    {
        VReg result = _f.NewReg(IrType.I32, "ishidden");
        Block known = _f.NewBlock("ishknown");
        Block end = _f.NewBlock("ishend");
        _e.CopyTo(result, Imm(1, IrType.I32));
        _e.Branch(want, known, end);
        _e.SetBlock(known);
        _e.CopyTo(result, R(DescriptorTest(desc, want)));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>
    /// A SHARED METHOD COPY'S OWN TYPE PARAMETER, tested or cast to bare --
    /// `x is U`, `x as U`, `(U)x` -- where only run time knows what it is:
    /// its hidden argument (Lowering.HiddenTypeArguments), or null. Over
    /// the machine word it is object, which every object is.
    /// </summary>
    private VReg? HiddenParam(TypeRef t)
        => _typeArgs is not null && t.CanonIndex <= -2 && t.Args.Count == 0 && t.ArrayRank == 0 && t.PointerDepth == 0
           && -2 - t.CanonIndex < _typeArgs.Length ? _typeArgs[-2 - t.CanonIndex] : null;

    /// <summary>Whether an object is what a hidden type argument describes; any object where the call handed none (0).</summary>
    private VReg HiddenTest(VReg obj, VReg want)
    {
        VReg result = _f.NewReg(IrType.I32, "ishidden");
        Block known = _f.NewBlock("ishknown");
        Block unknown = _f.NewBlock("ishunknown");
        Block end = _f.NewBlock("ishend");
        _e.Branch(want, known, unknown);
        _e.SetBlock(known);
        _e.CopyTo(result, R(DescribedTest(obj, want)));
        _e.Jump(end);
        _e.SetBlock(unknown);
        VReg some = _f.NewReg(IrType.I32, "ishsome");
        Block nonNull = _f.NewBlock("ishnonnull");
        Block afterNull = _f.NewBlock("ishnull");
        _e.CopyTo(some, Imm(0, IrType.I32));
        _e.Branch(obj, nonNull, afterNull);
        _e.SetBlock(nonNull);
        _e.CopyTo(some, Imm(1, IrType.I32));
        _e.Jump(afterNull);
        _e.SetBlock(afterNull);
        _e.CopyTo(result, R(some));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    private VReg EmitIs(IsExpr isx)
    {
        // A TEST A GENERIC'S COPY CAN NEVER PASS (Binder): false, the operand
        // still evaluated for what it does.
        if (_b.NeverMatches.Contains(isx))
        {
            if (isx.Operand is not SubjectExpr) Eval(isx.Operand);
            return _e.Const(0, IrType.I32);
        }

        // WHETHER THERE IS ONE AT ALL (Binder: `x is object y` over a
        // reference, `x is T y` over what is a T already): before every
        // shared copy's test below, which would ask the descriptor of what
        // its static type already says.
        if (_b.NonNullPatterns.Contains(isx))
        {
            VReg present = Eval(isx.Operand);
            if (_b.PatternSlot.TryGetValue(isx, out int named))
            {
                // As the binding was declared: object, or the operand's own type.
                BindPattern(isx, named, _b.PatternSym.TryGetValue(isx, out LocalSym? declared) ? declared.Type : Type.Any, present);
            }
            return _e.Binary(Opcode.Ne, R(present), Imm(0, present.Type), IrType.I32);
        }

        // `x is U` IN A SHARED METHOD COPY, U its own type parameter (HiddenParam).
        Type asked = _b.TypeOf(isx.Operand);
        if (HiddenParam(isx.Type) is { } isTo && SharedSubjectFits(asked))
        {
            if (BoxFreeTest(isx, asked, desc => HiddenDescribed(desc, isTo)) is { } valueFound) return valueFound;
            VReg subject = SharedSubject(isx, asked);
            VReg hiddenFound = HiddenTest(subject, isTo);
            if (_b.PatternSlot.TryGetValue(isx, out int hiddenBound))
            {
                BindPattern(isx, hiddenBound, Type.Any, subject);
            }
            return hiddenFound;
        }
        // `x is IList<U>` IN A SHARED METHOD COPY: of what U is at this call
        // (ShapeTest), bound as the type it is written.
        if (ShapeOf(isx) is { } isShape && SharedSubjectFits(asked))
        {
            Type written = Type.Plain(isShape.Interface, Prim.Void);
            VReg subject = SharedSubject(isx, asked);
            VReg shapeFound = ShapeTest(isShape, subject, NamedTest(subject, written));
            if (_b.PatternSlot.TryGetValue(isx, out int shapeBound))
            {
                BindPattern(isx, shapeBound, written, subject);
            }
            return shapeFound;
        }
        // `x is ICollection<T>` IN A SHARED COPY: of what that type is for
        // the object at hand (CanonTest), bound as the type it is written.
        if (isx.CanonSlot >= 0 && isx.Type.Args.Count > 0 && SharedSubjectFits(asked) && !_b.TestedStructs.ContainsKey(isx))
        {
            Type? written = _b.TestedArrays.TryGetValue(isx, out Type? array0) ? array0
                          : _b.TestedTypes.TryGetValue(isx, out TypeSymbol? tested0) ? Type.Plain(tested0, Prim.Void)
                          : _b.Types.TryGetValue(isx.Type.Name, out TypeSymbol? named0) ? Type.Plain(named0, Prim.Void) : null;
            VReg subject = SharedSubject(isx, asked);
            VReg canonFound = CanonTest(isx, subject, NamedTest(subject, written));
            if (_b.PatternSlot.TryGetValue(isx, out int boundTo))
            {
                BindPattern(isx, boundTo, written ?? Type.Any, subject);
            }
            return canonFound;
        }
        // `x is T` IN A SHARED COPY: of what T is for the object at hand.
        if (isx.CanonSlot >= 0 && SharedSubjectFits(asked))
        {
            if (BoxFreeTest(isx, asked, desc => DescriptorTest(desc, CanonEntry(isx))) is { } valueFound) return valueFound;
            VReg tested = SharedSubject(isx, asked);
            VReg answer = DescribedTest(tested, CanonEntry(isx));
            if (_b.PatternSlot.TryGetValue(isx, out int canonNamed))
            {
                BindPattern(isx, canonNamed, Type.Any, tested);
            }
            return answer;
        }

        if (_b.NullablePatterns.Contains(isx))
        {
            // `nullable is T value`: null is false; a present cell is opened.
            Type whole = _b.TypeOf(isx.Operand);
            Type held = whole.Underlying;
            VReg cell = Eval(isx.Operand);
            VReg result = _f.NewReg(IrType.I32, "isn");
            Block some = _f.NewBlock("isnsome");
            Block end = _f.NewBlock("isnend");
            _e.CopyTo(result, Imm(0, IrType.I32));
            _e.Branch(HasValue(cell), some, end);
            _e.SetBlock(some);
            if (_b.PatternSlot.TryGetValue(isx, out int slot))
            {
                VReg v = NullableRead(cell, whole);
                if (_b.BoxedBindings.Contains(isx)) BindPattern(isx, slot, Type.Any, BoxValue(isx, v, held));
                else BindPattern(isx, slot, held, v);
            }
            _e.CopyTo(result, Imm(1, IrType.I32));
            _e.Jump(end);
            _e.SetBlock(end);
            return result;
        }

        if (_b.BoxPatterns.Contains(isx))
        {
            Type held = _b.TypeOf(isx.Operand);
            VReg value = Eval(isx.Operand);
            if (_b.PatternSlot.TryGetValue(isx, out int named))
            {
                BindPattern(isx, named, Type.Any, BoxValue(isx, value, held));
            }
            return _e.Const(1, IrType.I32);
        }

        if (_b.ValuePatterns.Contains(isx))
        {
            Type held = _b.TypeOf(isx.Operand);
            VReg v = Eval(isx.Operand);
            if (_b.PatternSlot.TryGetValue(isx, out int valueSlot))
            {
                BindPattern(isx, valueSlot, held, v);
            }
            return _e.Const(1, IrType.I32);
        }

        // `is var y` asks nothing at all: it names the subject and is true,
        // whatever the subject turned out to be -- null included.
        if (isx.Type.Name == TypeRef.Anything)
        {
            Type held = _b.TypeOf(isx.Operand);
            VReg value = Eval(isx.Operand);

            if (_b.PatternSlot.TryGetValue(isx, out int anything))
            {
                BindPattern(isx, anything, held, value);
            }
            return _e.Const(1, IrType.I32);
        }

        VReg obj = Eval(isx.Operand);

        // `is { } y` asks only that the subject is there.
        if (isx.Type.Name == TypeRef.Same && _b.TypeOf(isx.Operand).IsNullableValue)
        {
            // Over a nullable value: whether it has one, and the value named.
            Type whole = _b.TypeOf(isx.Operand);
            if (_b.PatternSlot.TryGetValue(isx, out int present))
            {
                BindPattern(isx, present, whole.Underlying, NullableRead(obj, whole));
            }
            return HasValue(obj);
        }
        if (isx.Type.Name == TypeRef.Same)
        {
            if (_b.PatternSlot.TryGetValue(isx, out int same))
            {
                BindPattern(isx, same, _b.TypeOf(isx.Operand).AsNonNullable(), obj);
            }
            return _e.Binary(Opcode.Ne, R(obj), Imm(0, obj.Type), IrType.I32);
        }

        if (_b.StringTests.Contains(isx))
        {
            VReg asString = AsStringValue(obj, _b.TypeOf(isx.Operand));
            if (_b.PatternSlot.TryGetValue(isx, out int text))
            {
                BindPattern(isx, text, Type.String, asString);
            }
            return _e.Binary(Opcode.Ne, R(asString), Imm(0, asString.Type), IrType.I32);
        }

        // A BOXED VALUE TESTED FOR ITS OWN TYPE: `o is int`. The box carries a
        // descriptor of its own, so the test is that descriptor and nothing
        // else -- `(object)(short)5 is int` is false in C#, and there is no
        // widening on the way out of a box.
        // AN INTERFACE HOLDS ONE TOO: `e is List<string>.Enumerator` over an
        // IEnumerator, a generic struct as written (TestedStructs).
        if ((_b.TypeOf(isx.Operand).Prim == Prim.Any || _b.TypeOf(isx.Operand).Symbol is { Kind: TypeKind.Interface })
            && isx.Type is { ArrayRank: 0 }
            && (_b.TestedStructs.TryGetValue(isx, out Type? testedStruct) ? testedStruct
                : isx.Type.Args.Count == 0 ? ValueTypeNamed(isx, isx.Type.Name) : null) is { } boxed)
        {
            return BoxPattern(isx, obj, boxed,
                              _b.PatternSlot.TryGetValue(isx, out int held) ? held : null);
        }

        if (_b.TestedArrays.TryGetValue(isx, out Type? array))
        {
            VReg held = AsArray(obj, array);
            if (_b.PatternSlot.TryGetValue(isx, out int named))
            {
                BindPattern(isx, named, array, held);
            }
            return _e.Binary(Opcode.Ne, R(held), Imm(0, held.Type), IrType.I32);
        }

        TypeSymbol? want = _b.TestedTypes.TryGetValue(isx, out TypeSymbol? resolved) ? resolved
                         : _b.Types.TryGetValue(isx.Type.Name, out TypeSymbol? found) ? found : null;
        if (want is null && SystemTypeTested(isx.Type) is TypeSymbol runtimeType)
        {
            VReg isType = AsType(obj, runtimeType);
            if (_b.PatternSlot.TryGetValue(isx, out int typeSlot))
            {
                BindPattern(isx, typeSlot, Type.TypeHandle, TypeOfObject(isType));
            }
            return _e.Binary(Opcode.Ne, R(isType), Imm(0, isType.Type), IrType.I32);
        }
        if (want is null)
        {
            return Fail(isx, "this type cannot be tested at run time");
        }

        VReg matched = AsType(obj, want);
        if (_b.PatternSlot.TryGetValue(isx, out int bound))
        {
            BindPattern(isx, bound, Type.Plain(want, Prim.Void), matched);
        }
        return _e.Binary(Opcode.Ne, R(matched), Imm(0, matched.Type), IrType.I32);
    }

    /// <summary>
    /// A BOXED VALUE TESTED FOR ITS OWN TYPE and, when the pattern named it,
    /// taken out of the box into that name's slot.
    ///
    /// Shared by `o is int n` and by a switch expression's `int n` arm,
    /// because the two have to agree about what the pattern means -- the arm
    /// had only the reference test, matched anything at all, and bound the
    /// box's address.
    /// </summary>
    private VReg BoxPattern(Node at, VReg obj, Type boxed, int? slot)
    {
        VReg is_ = BoxTest(obj, boxed, at);

        if (slot is not int held)
        {
            return is_;
        }

        Block open = _f.NewBlock("unbnd");
        Block after = _f.NewBlock("unbndend");

        _e.Branch(is_, open, after);
        _e.SetBlock(open);

        // A STRUCT IS A BLOCK, and what the pattern names is a COPY of it --
        // the same copy a cast out of the box makes, and for the same reason:
        // writing to what came out must not write through to the box somebody
        // else may still be holding. Reading it as one word instead gave the
        // name the struct's first field and called it the struct.
        if (BoxedBlock(boxed))
        {
            VReg inside = _e.Binary(Opcode.Add, obj, _t.ObjectHeaderBytes);

            // Into the cell when a lambda captures the binding (BindPattern).
            BindPattern(at, held, boxed, CopyStruct(at, inside, boxed.Symbol!));
        }
        else
        {
            BindPattern(at, held, boxed,
                        Numbered(_e, _e.Load(BoxSlot(boxed), obj, _t.ObjectHeaderBytes,
                                Math.Max(1, boxed.Size),
                                !boxed.IsUnsigned && boxed.Prim != Prim.Bool), NeverAddress(boxed)));
        }
        _e.Jump(after);
        _e.SetBlock(after);
        return is_;
    }

    // ---- switch expressions ---------------------------------------------------------------

    private VReg EmitSwitchExpr(SwitchExpr sx)
    {
        Type resultType = _b.TypeOf(sx);
        Type of = _b.TypeOf(sx.Subject);
        VReg result = _f.NewReg(IrTypes.Of(resultType), "swx");
        VReg? made = StructResultBlock(sx, resultType);
        if (made is not null)
        {
            _e.CopyTo(result, R(made));
            if (_heapStructs.Contains(made)) _heapStructs.Add(result);
        }
        Block end = _f.NewBlock("swxend");

        VReg subject = Eval(sx.Subject);
        if (_b.SwitchSlot.TryGetValue(sx, out int held))
        {
            WriteSlotLocal(held, of, subject);
        }

        int first = ConstantArms(sx, of, subject, resultType, result, made, end);
        for (int armAt = first; armAt < sx.Arms.Count; armAt++)
        {
            SwitchArm arm = sx.Arms[armAt];
            Block next = _f.NewBlock("swarm");
            Block body = _f.NewBlock("swbody");

            if (arm.Type is not null && _b.StringTests.Contains(arm))
            {
                VReg asString = AsStringValue(subject, of);
                if (_b.ArmSlot.TryGetValue(arm, out int text))
                {
                    BindPattern(arm, text, Type.String, asString);
                }
                _e.Branch(asString, body, next);
            }
            else if (arm.Type is not null && _b.ArmTests.Contains(arm)
                     && of.Prim == Prim.Any && arm.Type is { Args.Count: 0, ArrayRank: 0 }
                     && ValueTypeNamed(arm, arm.Type.Name) is { } boxed)
            {
                VReg matched = BoxPattern(arm, subject, boxed,
                                          _b.ArmSlot.TryGetValue(arm, out int into) ? into : null);
                _e.Branch(matched, body, next);
            }
            else if (arm.Type is { Args.Count: > 0 } && arm.CanonSlot >= 0 && _b.ArmTests.Contains(arm))
            {
                // `ICollection<T> c =>` in a shared copy: of what that type is
                // for the object at hand (CanonTest).
                Type? armWritten = _b.TestedArrays.TryGetValue(arm, out Type? armArray) ? armArray
                                 : _b.TestedTypes.TryGetValue(arm, out TypeSymbol? armType) ? Type.Plain(armType, Prim.Void) : null;
                VReg armMatched = CanonTest(arm, subject, NamedTest(subject, armWritten));
                if (_b.ArmSlot.TryGetValue(arm, out int canonBound))
                {
                    BindPattern(arm, canonBound, armWritten ?? Type.Any, subject);
                }
                _e.Branch(armMatched, body, next);
            }
            else if (arm.Type is not null && _b.ArmTests.Contains(arm)
                     && _b.TestedArrays.TryGetValue(arm, out Type? array))
            {
                VReg matched = AsArray(subject, array);
                if (_b.ArmSlot.TryGetValue(arm, out int named))
                {
                    BindPattern(arm, named, array, matched);
                }
                _e.Branch(matched, body, next);
            }
            else if (arm.Type is not null && _b.ArmTests.Contains(arm))
            {
                TypeSymbol? want = _b.TestedTypes.TryGetValue(arm, out TypeSymbol? resolved) ? resolved
                                 : _b.Types.TryGetValue(arm.Type.Name, out TypeSymbol? found) ? found : null;
                if (want is null && SystemTypeTested(arm.Type) is TypeSymbol armType)
                {
                    VReg isType = AsType(subject, armType);
                    if (_b.ArmSlot.TryGetValue(arm, out int typeSlot))
                    {
                        BindPattern(arm, typeSlot, Type.TypeHandle, TypeOfObject(isType));
                    }
                    _e.Branch(isType, body, next);
                }
                else if (want is null)
                {
                    Error(arm, "this type cannot be tested at run time");
                    _e.Jump(next);
                    _e.SetBlock(next);
                    continue;
                }
                else
                {
                    VReg matched = AsType(subject, want);
                    if (_b.ArmSlot.TryGetValue(arm, out int bound))
                    {
                        BindPattern(arm, bound, Type.Plain(want, Prim.Void), matched);
                    }
                    _e.Branch(matched, body, next);
                }
            }
            else if (arm.Type is not null && _b.NonNullArms.Contains(arm))
            {
                // `object x` over a reference: there is one, and it is named.
                if (_b.ArmSlot.TryGetValue(arm, out int present))
                {
                    BindPattern(arm, present, Type.Any, subject);
                }
                _e.Branch(_e.Binary(Opcode.Ne, R(subject), Imm(0, subject.Type), IrType.I32), body, next);
            }
            else if (arm.Type is not null && _b.NullableArms.Contains(arm))
            {
                // `int n` over an int?: one holding a value, and that value named.
                Block some = _f.NewBlock("swsome");
                _e.Branch(HasValue(subject), some, next);
                _e.SetBlock(some);
                if (_b.ArmSlot.TryGetValue(arm, out int heldValue))
                {
                    VReg inner = NullableRead(subject, of);
                    if (_b.BoxedBindings.Contains(arm)) BindPattern(arm, heldValue, Type.Any, BoxValue(arm, inner, of.Underlying));
                    else BindPattern(arm, heldValue, of.Underlying, inner);
                }
                _e.Jump(body);
            }
            else if (arm.Type is not null && _b.BoxedBindings.Contains(arm))
            {
                // `object x` over a value: always, and the value boxed.
                if (_b.ArmSlot.TryGetValue(arm, out int boxedSlot))
                {
                    BindPattern(arm, boxedSlot, Type.Any, BoxValue(arm, subject, of));
                }
                _e.Jump(body);
            }
            else if (arm.Type is not null)
            {
                if (_b.ArmSlot.TryGetValue(arm, out int named))
                {
                    BindPattern(arm, named, of, subject);
                }
                _e.Jump(body);
            }
            else if (!arm.Discard && of.IsNullableValue)
            {
                // A NULLABLE VALUE'S ARM asks its cell: `null` matches one with
                // no value, and a constant one whose value equals it (C#
                // 11.2.6, the lifted ==). Compared as the cell, `bool? h =
                // true` matched no `true =>`, and the switch threw.
                if (arm.Value is LiteralExpr { Kind: Lit.Null })
                {
                    _e.Branch(HasValue(subject), next, body);
                }
                else
                {
                    Block some = _f.NewBlock("swsome");
                    _e.Branch(HasValue(subject), some, next);
                    _e.SetBlock(some);
                    Type inner = of.Underlying;
                    VReg value = NullableRead(subject, of);
                    VReg want = EvalAs(arm.Value!, inner);
                    VReg same = inner.Prim == Prim.String ? StringEquals(arm, value, want)
                        : inner.IsFloat ? _e.Binary(Opcode.Or, _e.Binary(Opcode.FEq, value, want),
                            _e.Binary(Opcode.And, _e.Binary(Opcode.FNe, want, want), _e.Binary(Opcode.FNe, value, value)))
                        : _e.Binary(Opcode.Eq, value, want);
                    _e.Branch(same, body, next);
                }
            }
            else if (!arm.Discard)
            {
                VReg want = EvalAs(arm.Value!, of);
                VReg same;
                if (of.Prim == Prim.String)
                {
                    same = StringEquals(arm, subject, want);
                }
                else if (of.IsFloat)
                {
                    // A NaN ARM MATCHES A NaN (C# 11.2.6), which no `==` does:
                    // equal, or the arm and the subject both not themselves.
                    VReg equal = _e.Binary(Opcode.FEq, subject, want);
                    VReg bothNaN = _e.Binary(Opcode.And, _e.Binary(Opcode.FNe, want, want), _e.Binary(Opcode.FNe, subject, subject));
                    same = _e.Binary(Opcode.Or, equal, bothNaN);
                }
                else
                {
                    same = _e.Binary(Opcode.Eq, subject, want);
                }
                _e.Branch(same, body, next);
            }
            else
            {
                // `var big => …` names the subject and asks nothing of it.
                if (_b.ArmSlot.TryGetValue(arm, out int anything))
                {
                    BindPattern(arm, anything, of, subject);
                }
                _e.Jump(body);
            }

            _e.SetBlock(body);
            if (arm.When is not null)
            {
                Block guarded = _f.NewBlock("swwhen");
                BranchOn(arm.When, guarded, next);
                _e.SetBlock(guarded);
            }

            SetArmResult(result, made, arm.Result, resultType);
            _e.Jump(end);
            _e.SetBlock(next);
        }

        // Nothing matched: the binder refused this unless there is a `_`, so
        // this path is unreachable, but the register needs a definition.
        // The block of a struct result defines the register already.
        // A FLOAT'S ZERO IS MADE AS THE BITS OF AN INTEGER ZERO OF ITS SIZE, as
        // `default` makes it. An integer zero copied into the float
        // register first was a copy of one type into another, which the
        // verifier of a debug-built compiler refuses -- no such compiler
        // could build this one (tests/language/2323).
        if (made is null)
        {
            if (result.Type.IsFloat())
            {
                VReg z = _e.Const(0, result.Type == IrType.F32 ? IrType.I32 : IrType.I64);
                _e.CopyTo(result, R(_e.Unary(Opcode.Bits, R(z), result.Type)));
            }
            else
            {
                _e.CopyTo(result, Imm(0, result.Type));
            }
        }
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>
    /// THE LEADING ARMS OF A SWITCH EXPRESSION THAT ARE PLAIN CONSTANTS --
    /// no type, no binding, no guard, a value that folds -- four or more of
    /// them on an integer, char or enum subject, dispatched as a switch
    /// statement's labels are (Dispatch): a table where dense, a search
    /// otherwise, where each arm was a compare in turn. An arm whose value an
    /// earlier arm has is never reached, as it never was. What none of them
    /// takes goes on to the arms after them, tested in order as before.
    /// Answers how many arms it took (0: none, the arms are tested in order).
    /// </summary>
    private int ConstantArms(SwitchExpr sx, Type of, VReg subject, Type resultType, VReg result, VReg? made, Block end)
    {
        if (!(of.IsInteger || of.IsEnumValue) || of.IsNullableValue || of.IsPointer || of.IsArray || of.IsFloat) return 0;
        int k = 0;
        List<(long Value, Block Target)> entries = new();
        HashSet<long> seen = new();
        List<(SwitchArm Arm, Block Body)> bodies = new();
        while (k < sx.Arms.Count)
        {
            SwitchArm arm = sx.Arms[k];
            if (arm.Type is not null || arm.Discard || arm.When is not null || arm.Binding is not null
                || arm.Value is null || _b.ArmSlot.ContainsKey(arm) || !Fold.TryConst(arm.Value, out long value))
            {
                break;
            }
            Block body = _f.NewBlock("swbody");
            bodies.Add((arm, body));
            if (seen.Add(value)) entries.Add((value, body));
            k++;
        }
        if (entries.Count < 4) return 0;
        entries.Sort((a, b) => a.Value.CompareTo(b.Value));
        bool wide = IsWideInteger(of);
        if (SearchOrder(entries, of, wide) is not bool unsigned) return 0;
        Block rest = _f.NewBlock("swarm");
        Dispatch(subject, entries, 0, entries.Count, rest, wide, unsigned);
        foreach ((SwitchArm arm, Block body) in bodies)
        {
            _e.SetBlock(body);
            SetArmResult(result, made, arm.Result, resultType);
            _e.Jump(end);
        }
        _e.SetBlock(rest);
        return k;
    }

    /// <summary>
    /// `x is A or B or C or D`: an OR of four or more equalities of one
    /// subject with constants -- the parser's own subject (a place it reads
    /// again, or the pattern's SubjectExpr), the same object in every test --
    /// on an integer, char or enum. Null for anything else.
    /// </summary>
    private (Expr Operand, List<long> Values)? ConstantSet(BinaryExpr or)
    {
        List<Expr> tests = new();
        void Flatten(Expr e)
        {
            if (e is BinaryExpr { Op: BinOp.OrElse } more) { Flatten(more.Left); Flatten(more.Right); }
            else tests.Add(e);
        }
        Flatten(or);
        if (tests.Count < 4) return null;
        Expr? operand = null;
        List<long> values = new();
        foreach (Expr test in tests)
        {
            if (test is not BinaryExpr { Op: BinOp.Eq } eq || _b.Rewrites.ContainsKey(eq)) return null;
            Expr side;
            long value;
            if (Fold.TryConst(eq.Right, out value)) side = eq.Left;
            else if (Fold.TryConst(eq.Left, out value)) side = eq.Right;
            else return null;
            if (operand is null) operand = side;
            else if (!SameOperand(operand, side)) return null;
            values.Add(value);
        }
        Type of = _b.TypeOf(operand!);
        if (!(of.IsInteger || of.IsEnumValue) || of.IsNullableValue || of.IsPointer || of.IsArray || of.IsFloat) return null;
        return (operand!, values);
    }

    /// <summary>
    /// The same subject in two of a pattern's tests: the one object the
    /// parser put in each, or -- the binder having copied the tests -- the
    /// same local or parameter, which reads the same however often it is
    /// read and is read once here.
    /// </summary>
    private bool SameOperand(Expr a, Expr b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is not (NameExpr or SubjectExpr) || b.GetType() != a.GetType()) return false;
        return _b.Resolved.TryGetValue(a, out Sym? x) && _b.Resolved.TryGetValue(b, out Sym? y)
            && x is LocalSym or ParamSym && Equals(x, y);
    }

    /// <summary>
    /// A CONSTANT SET TESTED AT ONCE (ConstantSet): its subject read once,
    /// then -- where the values lie within one word's bits of each other --
    /// a range test and a bit of a mask (`c is ' ' or '\t' or '\r' or
    /// '\n'`: a subtract, a compare, a shift and a test), else the switch
    /// dispatch (Dispatch) with every value going to `ifTrue`. False where
    /// the order of a search over the values is not to be had (SearchOrder):
    /// the tests are made in turn, as before.
    /// </summary>
    private bool BranchOnSet(Expr operand, List<long> values, Block ifTrue, Block ifFalse)
    {
        Type of = _b.TypeOf(operand);
        bool wide = IsWideInteger(of);
        List<long> sorted = values.Distinct().Order().ToList();
        List<(long Value, Block Target)> entries = sorted.Select(v => (v, ifTrue)).ToList();
        if (SearchOrder(entries, of, wide) is not bool unsigned) return false;
        VReg v = Eval(operand);
        long min = sorted[0];
        long span = sorted[^1] - min + 1;
        if (!wide && span > 0 && span <= 32)
        {
            long mask = 0;
            foreach (long value in sorted) mask |= 1L << (int)(value - min);
            VReg offset = min != 0 ? _e.Binary(Opcode.Sub, v, min) : v;
            Block within = _f.NewBlock("setbits");
            _e.Branch(_e.Binary(Opcode.LtU, offset, span), within, ifFalse);
            _e.SetBlock(within);
            VReg bits = _e.Const(unchecked((int)mask), IrType.I32);
            VReg shifted = _e.Binary(Opcode.ShrU, R(bits), R(offset), IrType.I32);
            _e.Branch(_e.Binary(Opcode.And, shifted, 1), ifTrue, ifFalse);
            return true;
        }
        Dispatch(v, entries, 0, entries.Count, ifFalse, wide, unsigned);
        return true;
    }

    // ---- assignment -------------------------------------------------------------------

    private VReg EmitAssign(AssignExpr a)
    {
        if (_b.DiscardAssignments.Contains(a))
        {
            return Eval(a.Value);
        }

        if (a.Value is BinaryExpr { Op: BinOp.Coalesce } coalesce && Binder.ParsedCoalescing(a))
        {
            return EmitCoalescingAssign(a, coalesce);
        }

        Type targetType = _b.TypeOf(a.Target);

        // `r = ref other;` points the ref local at another variable: its
        // register takes the new address, and nothing is stored through it.
        if (a.Op is null && a.Value is RefArgExpr { IsOut: false, Name: null } referred
            && a.Target is NameExpr pointed && _b.Resolved.TryGetValue(pointed, out Sym? pointedSym)
            && pointedSym is LocalSym { IsRef: true } refLocal && DeclOf(refLocal) is LocalDecl refDecl)
        {
            _e.CopyTo(LocalReg(refDecl), R(Reference(referred, refLocal.Type)));
            return LoadPlace(PlaceOfSym(refLocal, a)!);
        }

        if (a.Op is null)
        {
            if (_b.PropertySetters.TryGetValue(a.Target, out MethodSymbol? propertySetter))
            {
                return EmitPropertyAssignment(a, propertySetter);
            }

            if (a.Target is IndexExpr index && _b.IndexSetters.TryGetValue(index, out MethodSymbol? setter))
            {
                return EmitIndexerAssignment(a, index, setter);
            }

            // The location first, then the value: `a[i] = f()` evaluates a
            // and i before f, and a place captures its address exactly once.
            Place? place = PlaceOf(a.Target);

            // THE PLACE KNOWS WHAT IT HOLDS, and for a plain `name = value`
            // the binder does not: it resolves the target symbol without ever
            // checking the target expression, so nothing records a type for it
            // and `TypeOf` answers Error. Converting to Error is a no-op, and
            // `long b; b = anInt;` therefore stored a 32-bit value into a
            // 64-bit location, leaving the high half whatever was there --
            // the int was neither sign- nor zero-extended. The declared type
            // of the location is the one the conversion has to target.
            Type storedAs = place is not null && targetType.IsError ? place.Type : targetType;
            VReg value = InlineValue(place, a.Value, storedAs);
            if (place is not null)
            {
                StorePlace(place, value);
            }
            return value;
        }

        // Compound: read, combine, write back, through the one place.
        BinOp op = a.Op.Value;
        Type valueType = Evaluated(a.Value);

        // A delegate += or -= is the multicast Combine or Remove the binder
        // synthesised, stored back into the same place.
        if (_b.DelegateCompounds.TryGetValue(a, out CallExpr? delegateCall))
        {
            // THE PLACE IS WORKED OUT ONCE AND USED FOR BOTH HALVES. The
            // binder synthesised Combine(target, value) over the assignment's
            // own target expression, so evaluating that call would evaluate
            // the target a second time: `Items.Add("x").Click += h` called
            // Add twice and put the item in the list twice. The current value
            // is loaded from the place instead, which the receiver has
            // already been evaluated for.
            Place? delegatePlace = PlaceOf(a.Target);
            if (delegatePlace is not null
                && _b.Calls.TryGetValue(delegateCall, out MethodSymbol? combine)
                && combine.Static && combine.Params.Count == 2)
            {
                TouchType(combine.Owner);
                VReg had = LoadPlace(delegatePlace);
                VReg operand = EvalAs(a.Value, combine.Params[1].Type);
                VReg made = CallMethod(combine, null, new List<Operand> { R(had), R(operand) })!;
                StorePlace(delegatePlace, made);
                return made;
            }
            VReg combined = Eval(delegateCall);
            if (delegatePlace is not null) StorePlace(delegatePlace, combined);
            return combined;
        }

        if (_b.PropertySetters.TryGetValue(a.Target, out MethodSymbol? ps)
            || (a.Target is IndexExpr ix2 && _b.IndexSetters.ContainsKey(ix2)))
        {
            // Accessor pair: get, combine, set. Receiver and indices once.
            return EmitAccessorCompound(a, op);
        }

        Place? p = PlaceOf(a.Target);
        if (p is null)
        {
            return Eval(a.Value);
        }

        // Same recovery as the plain form above: `x += y` on a simple name has
        // no recorded type for the name, and the place's declared type is it.
        if (targetType.IsError)
        {
            targetType = p.Type;
        }

        // A get-only virtual auto-property in its constructor is read
        // through its getter, which a class below may override.
        VReg current = _b.BackingReads.TryGetValue(a, out MethodSymbol? backingGetter)
            ? CallMethod(backingGetter, _this, new List<Operand> { R(_this!) })!
            : LoadPlace(p);
        VReg result;

        if (_b.OperatorCompounds.TryGetValue(a, out CompoundOperator? declared))
        {
            result = DeclaredOperator(a, declared, current, targetType);
        }
        else if (targetType.Prim == Prim.String && op == BinOp.Add)
        {
            VReg right = Stringify(a.Value, Eval(a.Value), valueType);
            result = StringBinary(a, BinOp.Add, current, right);
        }
        else
        {
            result = Combine(a, op, current, targetType, a.Value, valueType, targetType);
        }

        StorePlace(p, result);
        return result;
    }

    /// <summary>
    /// `a OP= b` for numeric and bool operands: promote as C# does, combine,
    /// and convert back to the target's type, which is where a compound
    /// assignment on a byte wraps.
    /// </summary>
    private VReg Combine(Node at, BinOp op, VReg left, Type leftType, Expr rightExpr, Type rightType, Type resultType)
    {
        // `n += null`: the lifted operator's empty answer.
        if (rightType.Prim == Prim.NullLiteral && resultType.IsNullableValue)
        {
            Eval(rightExpr);
            return NullableEmpty(at, resultType);
        }

        // `p += n` steps n elements, as `p + n` does.
        if (leftType.IsPointer && op is BinOp.Add or BinOp.Sub && rightType.IsInteger && !rightType.IsPointer)
        {
            return PointerStep(left, leftType, PointerCount(rightExpr), op == BinOp.Add);
        }

        // LIFTED, as `a + b` is: `n += 1` for an `int? n` stays null when n
        // is, and adds to what is in the cell when it is not.
        if (leftType.IsNullableValue || rightType.IsNullableValue)
        {
            VReg right = Eval(rightExpr);
            if (leftType.Prim == Prim.Bool && rightType.Prim == Prim.Bool && op is BinOp.And or BinOp.Or)
                return NullableLogic(at, op == BinOp.And, left, leftType, right, rightType);
            return NullableArith(at, op, left, leftType, right, rightType, resultType.IsNullableValue ? resultType : resultType.AsNullable());
        }

        Type promoted = OperandPromotion(op, leftType, rightType);
        Type rightPromoted = RightOperandPromotion(op, rightType, promoted);
        VReg l = Convert(at, left, leftType, promoted);
        VReg r = EvalAs(rightExpr, rightPromoted);
        VReg combined = Arith(at, op, l, r, promoted);
        // `x op= y` is `x = (T)(x op y)`, and in a checked context that cast
        // is checked: a byte that a compound add carries past 255 throws.
        if (_checkedDepth > 0) CheckedNarrow(at, combined, ResultTypeOf(op, promoted), resultType);
        return Convert(at, combined, ResultTypeOf(op, promoted), resultType);
    }

    /// <summary>
    /// `x op= y` through an operator a type declared (Binder.OperatorCompound),
    /// x's value already read from its place, which the caller stores the
    /// result back into: that value converted to the operator's first operand,
    /// y evaluated as its second, the operator called, and what it made
    /// converted back to x's type -- each user-defined conversion the binder
    /// found called on the value in hand, so x is never evaluated again.
    /// </summary>
    private VReg DeclaredOperator(AssignExpr a, CompoundOperator declared, VReg current, Type targetType)
    {
        // A STRUCT IS HANDED OVER AS A COPY, as any argument is (EvalAs): the
        // operator may write to its parameter, and what x holds is not its to
        // change. A value a conversion or a call has just made is nobody
        // else's, and an `in` operand is read where it is.
        VReg Passed(VReg v, ParamSymbol p)
        {
            if (IsStructValue(p.Type))
            {
                return p.ByRef || v != current ? v : CopyStruct(a, v, StructOf(p.Type), frame: true);
            }
            if (!p.ByRef)
            {
                return v;
            }
            int size = Math.Max(4, p.Type.Size);
            FrameSlot temp = _f.NewSlot(size, Math.Min(size, _t.Align64), "in");
            _e.Store(new SlotOperand(temp), RegOperand.Of(v), 0, LoadSize(p.Type));
            return RegOf(new SlotOperand(temp));
        }

        VReg Converted(MethodSymbol conversion, VReg v, Type from)
        {
            TouchType(conversion.Owner);
            ParamSymbol operand = conversion.Params[0];
            return CallMethod(conversion, null, new List<Operand> { R(Passed(Convert(a, v, from, operand.Type), operand)) })!;
        }

        MethodSymbol op = declared.Operator;
        TouchType(op.Owner);

        // LIFTED: the operator on x's value and y's where each nullable side
        // holds one, put in a nullable; empty where either is (C# 12.4.8).
        if (declared.Lifted)
        {
            VReg y = Eval(a.Value);
            Type yType = Evaluated(a.Value);
            VReg lifted = _f.NewReg(IrTypes.Word, "lifted");
            Block some = _f.NewBlock("liftsome");
            Block none = _f.NewBlock("liftnone");
            Block end = _f.NewBlock("liftend");
            if (targetType.IsNullableValue)
            {
                Block next = _f.NewBlock("liftright");
                _e.Branch(HasValue(current), next, none);
                _e.SetBlock(next);
            }
            if (yType.IsNullableValue) _e.Branch(HasValue(y), some, none);
            else _e.Jump(some);
            _e.SetBlock(some);
            Type xValue = targetType.IsNullableValue ? targetType.Underlying : targetType;
            Type yValue = yType.IsNullableValue ? yType.Underlying : yType;
            VReg lv = targetType.IsNullableValue ? NullableRead(current, targetType) : current;
            VReg rv = yType.IsNullableValue ? NullableRead(y, yType) : y;
            VReg madeValue = CallMethod(op, null, new List<Operand>
            {
                R(Passed(Convert(a, lv, xValue, op.Params[0].Type), op.Params[0])),
                R(Passed(Convert(a, rv, yValue, op.Params[1].Type), op.Params[1])),
            })!;
            _e.CopyTo(lifted, R(Box(a, Convert(a, madeValue, op.Returns, targetType.Underlying), targetType)));
            _e.Jump(end);
            _e.SetBlock(none);
            _e.CopyTo(lifted, R(NullableEmpty(a, targetType)));
            _e.Jump(end);
            _e.SetBlock(end);
            return lifted;
        }

        VReg left = current;
        Type leftType = targetType;
        if (declared.Into is MethodSymbol into)
        {
            left = Converted(into, current, targetType);
            leftType = into.Returns;
        }
        VReg first = Passed(Convert(a, left, leftType, op.Params[0].Type), op.Params[0]);
        VReg second = EvalAs(a.Value, op.Params[1]);
        VReg made = CallMethod(op, null, new List<Operand> { R(first), R(second) })!;
        if (declared.Back is MethodSymbol back)
        {
            return Convert(a, Converted(back, made, op.Returns), back.Returns, targetType);
        }
        return Convert(a, made, op.Returns, targetType);
    }

    private VReg EmitAccessorCompound(AssignExpr a, BinOp op)
    {
        Type targetType = _b.TypeOf(a.Target);
        Type valueType = Evaluated(a.Value);
        _b.OperatorCompounds.TryGetValue(a, out CompoundOperator? declared);

        if (a.Target is IndexExpr ix && _b.IndexSetters.TryGetValue(ix, out MethodSymbol? setter)
            && _b.Indexers.TryGetValue(ix, out MethodSymbol? getter))
        {
            VReg receiver = Eval(ix.Target);
            List<Operand> indices = new();
            for (int i = 0; i < ix.Args.Count; i++)
            {
                indices.Add(R(EvalAs(ix.Args[i], getter.Params[i])));
            }
            List<Operand> getArgs = new() { R(receiver) };
            getArgs.AddRange(indices);
            HintStruct(getter, _b.TypeOf(ix.Target));
            VReg current = CallMethod(getter, receiver, getArgs, ix.Target is BaseExpr)!;
            VReg result = declared is not null ? DeclaredOperator(a, declared, current, targetType)
                : targetType.Prim == Prim.String && op == BinOp.Add
                ? StringBinary(a, BinOp.Add, current, Stringify(a.Value, Eval(a.Value), valueType))
                : Combine(a, op, current, targetType, a.Value, valueType, targetType);
            List<Operand> setArgs = new() { R(receiver) };
            setArgs.AddRange(indices);
            setArgs.Add(R(result));
            HintStruct(setter, _b.TypeOf(ix.Target));
            CallMethod(setter, receiver, setArgs, ix.Target is BaseExpr);
            return result;
        }

        if (_b.PropertySetters.TryGetValue(a.Target, out MethodSymbol? ps))
        {
            VReg? receiver = null;
            MethodSymbol? pg = null;
            switch (a.Target)
            {
                case MemberExpr member:
                    receiver = ps.Static ? null : Eval(member.Target);
                    if (_b.Resolved.TryGetValue(member, out Sym? s) && s is PropertyGetSym g)
                        pg = g.Getter;
                    break;
                case NameExpr name:
                    receiver = ps.Static ? null : _this;
                    if (_b.Resolved.TryGetValue(name, out Sym? s2))
                    {
                        if (s2 is PropertyGetSym g2)
                            pg = g2.Getter;
                        if (s2 is CapturedPropertyGetSym cg)
                        {
                            pg = cg.Getter;
                            receiver = _e.Load(IrTypes.Word, _this!, cg.Holder.Offset);
                        }
                    }
                    break;
            }
            if (pg is null)
            {
                return Fail(a, "this property has no getter to read for a compound assignment");
            }
            List<Operand> getArgs = new();
            if (receiver is not null)
                getArgs.Add(R(receiver));
            PendStaticAccessor(a.Target, pg, PropertyGetter);
            VReg current = CallMethod(pg, receiver, getArgs, a.Target is MemberExpr { Target: BaseExpr })!;
            VReg result = declared is not null ? DeclaredOperator(a, declared, current, targetType)
                : targetType.Prim == Prim.String && op == BinOp.Add
                ? StringBinary(a, BinOp.Add, current, Stringify(a.Value, Eval(a.Value), valueType))
                : Combine(a, op, current, targetType, a.Value, valueType, targetType);
            List<Operand> setArgs = new();
            if (receiver is not null)
                setArgs.Add(R(receiver));
            setArgs.Add(R(result));
            PendStaticAccessor(a.Target, ps, PropertySetter);
            CallMethod(ps, receiver, setArgs, a.Target is MemberExpr { Target: BaseExpr });
            return result;
        }

        return Fail(a, "this compound assignment target is not implemented");
    }

    private VReg EmitIndexerAssignment(AssignExpr a, IndexExpr index, MethodSymbol setter)
    {
        VReg receiver = Eval(index.Target);
        List<Operand> args = new() { R(receiver) };
        for (int i = 0; i < index.Args.Count; i++)
        {
            args.Add(R(EvalAs(index.Args[i], setter.Params[i])));
        }
        ParamSymbol vp = setter.Params[^1];
        VReg value = EvalAs(a.Value, vp);
        args.Add(R(value));
        HintStruct(setter, _b.TypeOf(index.Target));
        CallMethod(setter, receiver, args, index.Target is BaseExpr);
        return value;
    }

    /// <summary>
    /// `x ??= y` AS C# HAS IT (12.22): x read once, and only an empty x has
    /// y evaluated and stored -- a setter is not called, a field not
    /// written, where x has a value. Held as `x = x ?? y` and marked
    /// (AssignExpr.Coalescing), which as an assignment wrote x back whatever
    /// it held. A plain place is worked out once and read and stored
    /// through; a property or an indexer is its getter, then its setter.
    /// Worth what x holds after, its underlying value where the binder says
    /// so (Binder.CoalescingValue).
    /// </summary>
    private VReg EmitCoalescingAssign(AssignExpr a, BinaryExpr coalesce)
    {
        Type held = _b.TypeOf(coalesce.Left);
        // A copy over a value type (an unconstrained T made int) is never
        // empty: x as it is, nothing stored (NeverEmpty).
        if (NeverEmpty(held)) return Eval(coalesce.Left);

        // A PLACE IS WORKED OUT ONCE, read and stored through: an element,
        // a ref-returning call's referent, a field of what a call answered,
        // each reached once, as C# reaches it. A property's or an indexer's
        // is its getter, then its setter where empty.
        bool accessor = _b.PropertySetters.ContainsKey(a.Target) || a.Target is IndexExpr ix && _b.IndexSetters.ContainsKey(ix);
        Place? place = accessor ? null : PlaceOf(a.Target);
        // No place, and PlaceOf has said why: the value for what follows, as
        // a plain assignment's (EmitAssign), not the error said again.
        if (!accessor && place is null) return Eval(coalesce.Right);

        VReg dest = _f.NewReg(IrTypes.Of(held), "qa");
        Block got = _f.NewBlock("qagot"), miss = _f.NewBlock("qamiss"), end = _f.NewBlock("qaend");

        VReg had = place is not null ? LoadPlace(place) : Eval(coalesce.Left);
        _e.Branch(held.IsNullableValue ? HasValue(had) : had, got, miss);

        _e.SetBlock(got);
        _e.CopyTo(dest, R(had));
        _e.Jump(end);

        _e.SetBlock(miss);
        if (place is not null)
        {
            Type targetType = _b.TypeOf(a.Target);
            VReg value = InlineValue(place, coalesce.Right, targetType.IsError ? place.Type : targetType);
            // THE JOIN IS WHAT IS STORED, written before the store: one
            // variable holding the read where it had a value and what was
            // made where it had none, as the optimiser's rules for a `??=`
            // of a field read it (OwnedElements.FillStoreShape) -- the store
            // itself still made only on the empty path.
            _e.CopyTo(dest, R(value));
            StorePlace(place, dest);
        }
        else
        {
            AssignExpr store = new() { Target = a.Target, Value = coalesce.Right, Line = a.Line, Col = a.Col };
            _e.CopyTo(dest, R(EmitAssign(store)));
        }
        _e.Jump(end);

        _e.SetBlock(end);
        return Binder.CoalescingValue(a, held, _b.TypeOf) ? NullableRead(dest, held) : dest;
    }

    private VReg EmitPropertyAssignment(AssignExpr a, MethodSymbol setter)
    {
        VReg? receiver = null;
        if (!setter.Static)
        {
            switch (a.Target)
            {
                case MemberExpr member:
                    receiver = Eval(member.Target);
                    break;
                case NameExpr when _b.Resolved.TryGetValue(a.Target, out Sym? resolved)
                                   && resolved is CapturedPropertyGetSym captured:
                    receiver = _e.Load(IrTypes.Word, _this!, captured.Holder.Offset);
                    break;
                case NameExpr when _b.Resolved.TryGetValue(a.Target, out Sym? resolved)
                                   && resolved is PropertySetSym { Holder: { } holder }:
                    receiver = _e.Load(IrTypes.Word, _this!, holder.Offset);
                    break;
                case NameExpr:
                    receiver = _this;
                    break;
                default:
                    return Fail(a.Target, "this property receiver is not implemented");
            }
        }

        ParamSymbol vp = setter.Params[^1];
        VReg value = EvalAs(a.Value, vp);
        List<Operand> args = new();
        if (receiver is not null)
            args.Add(R(receiver));
        args.Add(R(value));
        PendStaticAccessor(a.Target, setter, PropertySetter);
        CallMethod(setter, receiver, args, a.Target is MemberExpr { Target: BaseExpr });
        return value;
    }

    // ---- unary ---------------------------------------------------------------------------

    private VReg EmitUnary(UnaryExpr u)
    {
        Type type = _b.TypeOf(u);

        switch (u.Op)
        {
            case UnOp.Checked:
            {
                _checkedDepth++;
                VReg v = Eval(u.Operand);
                _checkedDepth--;
                return v;
            }

            case UnOp.Unchecked:
            {
                int outside = _checkedDepth;
                _checkedDepth = 0;
                VReg v = Eval(u.Operand);
                _checkedDepth = outside;
                return v;
            }

            case UnOp.Deref:
            {
                VReg addr = Eval(u.Operand);
                return LoadPlace(new MemPlace(R(addr), 0, type, Inline: InlineElement(type)));
            }

            case UnOp.AddressOf when _b.MethodAddresses.TryGetValue(u, out MethodSymbol? addressed):
                // `&Method`: the function pointer is the method's address.
                // Not a [StackArguments] method's: a call through the pointer
                // is this language's own, its words in registers.
                if (StackArguments(addressed))
                    Error(u, "'" + addressed.Name + "' is [StackArguments]: a call through a function pointer would pass its arguments in registers. "
                        + "Take its address with Sys.AddressOf, for code that pushes them (Sys.CallNative)");
                Require(addressed);
                return _e.Address(CallLabel(addressed));

            // `&s` OF A STRUCT VARIABLE is the address of its bytes, as
            // `ref s` hands over (StructReference): a struct not held in line
            // is a pointer to its block, and this was the address of that
            // pointer -- `((byte*)&s)[0]` read the pointer's low byte.
            case UnOp.AddressOf when u.Operand is NameExpr { } named && _b.Resolved.TryGetValue(named, out Sym? held)
                                     && held is LocalSym { IsRef: false } or ParamSym { ByRef: false }
                                     && IsStructValue(_b.TypeOf(u.Operand)):
                return StructReference(u.Operand, _b.TypeOf(u.Operand));

            case UnOp.AddressOf:
                return AddressOf(u, u.Operand, pins: true);

            case UnOp.Neg or UnOp.BitNot when _b.TypeOf(u.Operand).IsNullableValue:
                return LiftedUnary(u, _b.TypeOf(u.Operand), _b.TypeOf(u));

            case UnOp.Neg:
            {
                Type operand = _b.TypeOf(u.Operand);
                Type promoted = NumericRules.Unary(operand);
                // A uint is negated as the long it widens to (C# 12.9.3).
                if (promoted.Prim == Prim.U32 && promoted.Symbol is null) promoted = Type.I64;
                // A CONSTANT NEGATED IS A CONSTANT, which C# folds as it
                // compiles: `-double.NaN` is .NET's one NaN, the sign bit set,
                // where a negation at run time would clear it.
                if (promoted.IsFloat && RealConstantOf(u) is double folded)
                {
                    if (promoted.Prim == Prim.F32)
                    {
                        return _e.Unary(Opcode.Bits, R(_e.Const(BitConverter.SingleToInt32Bits((float)folded), IrType.I32)), IrType.F32);
                    }
                    return _e.Unary(Opcode.Bits, R(_e.Const(BitConverter.DoubleToInt64Bits(folded), IrType.I64)), IrType.F64);
                }
                VReg v = EvalAs(u.Operand, promoted);
                if (promoted.IsFloat)
                {
                    return _e.Unary(Opcode.FNeg, v);
                }
                if (_checkedDepth > 0 && !promoted.IsUnsigned)
                {
                    return CheckedArith(u, BinOp.Sub, _e.Const(0, v.Type), v, promoted);
                }
                return _e.Unary(Opcode.Neg, v);
            }

            case UnOp.Not:
            {
                VReg v = Eval(u.Operand);
                return _e.Binary(Opcode.Eq, R(v), Imm(0, v.Type), IrType.I32);
            }

            // `+x`: the value, promoted (a lifted one through its cell).
            case UnOp.Plus when _b.TypeOf(u.Operand).IsNullableValue:
                return Eval(u.Operand);

            case UnOp.Plus:
                return EvalAs(u.Operand, NumericRules.Unary(_b.TypeOf(u.Operand)));

            case UnOp.BitNot:
            {
                Type operand = _b.TypeOf(u.Operand);
                Type promoted = NumericRules.Unary(operand);
                VReg v = EvalAs(u.Operand, promoted);
                return Canonical(_e.Unary(Opcode.Not, v), promoted);
            }

            case UnOp.PreInc or UnOp.PreDec or UnOp.PostInc or UnOp.PostDec:
            {
                bool inc = u.Op is UnOp.PreInc or UnOp.PostInc;
                bool post = u.Op is UnOp.PostInc or UnOp.PostDec;
                Type operand = _b.TypeOf(u.Operand);

                if (_b.PropertySetters.ContainsKey(u.Operand)
                    || (u.Operand is IndexExpr ixp && _b.IndexSetters.ContainsKey(ixp)))
                {
                    // Through accessors: rewrite as x = x + 1 with the value
                    // fetched once. The old value is the post result.
                    LiteralExpr one = new() { Kind = Lit.Int, Text = "1", IntValue = 1, Line = u.Line, Col = u.Col };
                    AssignExpr rewritten = new() { Op = inc ? BinOp.Add : BinOp.Sub, Target = u.Operand, Value = one, Line = u.Line, Col = u.Col };
                    _b.ExprType[one] = Type.I32;
                    _b.ExprType[rewritten] = operand;
                    VReg after = EmitAccessorCompound(rewritten, inc ? BinOp.Add : BinOp.Sub);
                    if (!post)
                    {
                        return after;
                    }
                    // The pre-value is after minus the delta.
                    if (operand.IsFloat)
                    {
                        VReg floatDelta = FloatConst(1.0, operand);
                        return _e.Binary(inc ? Opcode.FSub : Opcode.FAdd, after, floatDelta);
                    }
                    VReg delta = _e.Const(1, after.Type);
                    return Canonical(_e.Binary(inc ? Opcode.Sub : Opcode.Add, after, delta), operand);
                }

                Place? p = PlaceOf(u.Operand);
                if (p is null)
                {
                    return _e.Const(0, IrTypes.Of(operand));
                }

                // A NULLABLE ONE IS LIFTED: a null stays null, and a value is
                // stepped in a new cell (a cell is a value, and whoever holds
                // the old one keeps it).
                if (operand.IsNullableValue)
                {
                    // The value before, kept apart from the place the
                    // stepped one is copied into.
                    VReg had = CopyStruct(u, LoadPlace(p), StructOf(operand));
                    VReg stepped = NullableArith(u, inc ? BinOp.Add : BinOp.Sub, had, operand, _e.Const(1, IrType.I32), Type.I32, operand);
                    StorePlace(p, stepped);
                    return post ? had : stepped;
                }

                // A copy, because a register-resident variable's place IS its
                // register, and the store below would overwrite the old value
                // that a post-increment has to hand back.
                VReg old = _e.Copy(LoadPlace(p));
                VReg updated;
                if (operand.IsFloat)
                {
                    VReg one = FloatConst(1.0, operand);
                    updated = _e.Binary(inc ? Opcode.FAdd : Opcode.FSub, old, one);
                }
                else if (operand.IsPointer)
                {
                    updated = _e.Binary(inc ? Opcode.Add : Opcode.Sub, old, PointeeStride(operand));
                }
                else
                {
                    Type promoted = NumericRules.Unary(operand);
                    VReg wide = Convert(u, old, operand, promoted);
                    VReg one = _e.Const(1, wide.Type);
                    VReg sum = _checkedDepth > 0
                        ? CheckedArith(u, inc ? BinOp.Add : BinOp.Sub, wide, one, promoted)
                        : _e.Binary(inc ? Opcode.Add : Opcode.Sub, wide, one);
                    // C#'s ++ on a narrow type steps that type: checked,
                    // sbyte.MaxValue + 1 throws rather than wrapping.
                    if (_checkedDepth > 0) CheckedNarrow(u, sum, promoted, operand);
                    updated = Convert(u, sum, promoted, operand);
                }
                StorePlace(p, updated);
                return post ? old : updated;
            }

            default:
                return Fail(u, $"unary '{u.Op}' is not implemented");
        }
    }

    /// <summary>
    /// An explicit numeric conversion in a checked context: OverflowException
    /// when the value is outside what the target holds, as C# 12.8.20 has it
    /// -- an integer outside the range, a floating value outside it after
    /// truncation, or NaN. A conversion that always fits asks nothing.
    /// </summary>
    private void CheckedNarrow(Node at, VReg v, Type from, Type to)
    {
        if (from.Symbol is not null || to.Symbol is not null || from.Nullable || to.Nullable) return;
        if (!(to.IsInteger || to.Prim == Prim.Char)) return;
        // A range as its least value, signed, and its greatest, unsigned:
        // between them every integer type's bounds are exact.
        static (long Min, ulong Max)? Range(Prim p, int word) => p switch
        {
            Prim.I8 => (sbyte.MinValue, (ulong)sbyte.MaxValue),
            Prim.U8 => (0L, byte.MaxValue),
            Prim.I16 => (short.MinValue, (ulong)short.MaxValue),
            Prim.U16 or Prim.Char => (0L, ushort.MaxValue),
            Prim.I32 => (int.MinValue, (ulong)int.MaxValue),
            Prim.U32 => (0L, uint.MaxValue),
            Prim.I64 => (long.MinValue, (ulong)long.MaxValue),
            Prim.U64 => (0L, ulong.MaxValue),
            Prim.NInt => word == 8 ? (long.MinValue, (ulong)long.MaxValue) : (int.MinValue, (ulong)int.MaxValue),
            Prim.NUInt => word == 8 ? (0L, ulong.MaxValue) : (0L, uint.MaxValue),
            _ => null,
        };
        if (Range(to.Prim, _t.WordSize) is not (long min, ulong max)) return;
        VReg bad;
        if (from.Prim is Prim.F32 or Prim.F64)
        {
            Type dbl = Type.F64;
            VReg d = from.Prim == Prim.F32 ? _e.Unary(Opcode.FConv, R(v), IrType.F64) : v;
            // Truncation keeps anything above min - 1 and below max + 1; at 64
            // bits min - 1 is no double, and min itself is the bound. An
            // unsigned target's bound is -1, exclusive, at any width.
            bool wide = max > uint.MaxValue && min < 0;
            VReg low = FloatConst(wide ? (double)min : (double)min - 1.0, dbl);
            VReg high = FloatConst((double)max + 1.0, dbl);
            VReg aboveLow = _e.Binary(wide ? Opcode.FGe : Opcode.FGt, R(d), R(low), IrType.I32);
            VReg belowHigh = _e.Binary(Opcode.FLt, R(d), R(high), IrType.I32);
            VReg fits = _e.Binary(Opcode.And, aboveLow, belowHigh);
            bad = _e.Binary(Opcode.Eq, R(fits), Imm(0, IrType.I32), IrType.I32);
        }
        else if (from.IsInteger || from.Prim == Prim.Char)
        {
            if (Range(from.Prim, _t.WordSize) is not (long fromMin, ulong fromMax)) return;
            if (fromMin >= min && fromMax <= max) return;
            if (from.Prim == Prim.U64 || from.Prim == Prim.NUInt && _t.WordSize == 8)
            {
                // Above long's range a ulong has no signed reading: compared unsigned.
                VReg u = v.Type == IrType.I64 ? v : _e.Unary(Opcode.ZExt32, R(v), IrType.I64);
                bad = _e.Binary(Opcode.GtU, R(u), Imm((long)max, IrType.I64), IrType.I32);
            }
            else
            {
                VReg w = v.Type == IrType.I64 ? v : _e.Unary(from.IsUnsigned ? Opcode.ZExt32 : Opcode.SExt32, R(v), IrType.I64);
                long hi = max > (ulong)long.MaxValue ? long.MaxValue : (long)max;
                VReg under = _e.Binary(Opcode.LtS, R(w), Imm(min, IrType.I64), IrType.I32);
                VReg over = _e.Binary(Opcode.GtS, R(w), Imm(hi, IrType.I64), IrType.I32);
                bad = _e.Binary(Opcode.Or, under, over);
            }
        }
        else
        {
            return;
        }
        Block fine = _f.NewBlock("cvok");
        Block fail = _f.NewBlock("cvovf");
        _e.Branch(bad, fail, fine);
        _e.SetBlock(fail);
        MethodSymbol? thrower = RuntimeMethod("Overflow", 0);
        if (thrower is not null)
        {
            Require(thrower);
            _e.Call(CallLabel(thrower), IrType.Void);
        }
        _e.Emit(Opcode.Trap, null);
        _e.Unreachable();
        _e.SetBlock(fine);
    }

    private VReg FloatConst(double value, Type t)
    {
        if (t.Prim == Prim.F32)
        {
            VReg bits = _e.Const(BitConverter.SingleToInt32Bits((float)value), IrType.I32);
            return _e.Unary(Opcode.Bits, R(bits), IrType.F32);
        }
        VReg bits64 = _e.Const(BitConverter.DoubleToInt64Bits(value), IrType.I64);
        return _e.Unary(Opcode.Bits, R(bits64), IrType.F64);
    }

    /// <summary>The ref-returning getter call the binder made of `x[i]` or `x.P` (Binder.RefIndexerCall), or null.</summary>
    private CallExpr? RefGetterCall(Expr e)
        => e is IndexExpr or MemberExpr && _b.Rewrites.TryGetValue(e, out Expr? made) && made is CallExpr call && RefCallee(call) is not null ? call : null;

    /// <summary>
    /// The address of the variable a ref conditional chooses: each arm's
    /// own (AddressOf its RefArgExpr's target), the one the condition picks.
    /// </summary>
    private VReg RefConditionalAddress(ConditionalExpr chosen, bool pins = false)
    {
        // A STRUCT'S IS ITS BYTES' ADDRESS, one convention for every arm --
        // a by-reference parameter's, a ref local's, a plain local's block --
        // as a struct passed by reference has it (StructReference).
        Type type = _b.TypeOf(chosen);
        bool structure = IsStructValue(type);
        // UNDER `&` (pins): each arm as `&` takes that variable alone -- a
        // struct local's bytes, anything else its place, its owner kept alive.
        VReg Arm(Expr arm)
        {
            Expr target = _b.Rewrites.TryGetValue(arm, out Expr? rewritten) && rewritten is RefArgExpr through ? through.Target : ((RefArgExpr)arm).Target;
            if (!structure) return AddressOf(arm, target, pins);
            if (!pins) return StructReference(target, type);
            bool plainLocal = target is NameExpr named && _b.Resolved.TryGetValue(named, out Sym? held) && held is LocalSym { IsRef: false } or ParamSym { ByRef: false };
            return plainLocal ? StructReference(target, type) : AddressOf(arm, target, pins: true);
        }
        VReg address = _f.NewReg(IrTypes.Word, "refcond");
        Block then = _f.NewBlock("refthen"), other = _f.NewBlock("refelse"), end = _f.NewBlock("refend");
        BranchOn(chosen.Cond, then, other);
        _e.SetBlock(then);
        _e.CopyTo(address, R(Arm(chosen.Then)));
        _e.Jump(end);
        _e.SetBlock(other);
        _e.CopyTo(address, R(Arm(chosen.Else)));
        _e.Jump(end);
        _e.SetBlock(end);
        return address;
    }

    /// <summary>
    /// The address of a local, parameter, field or element: what `&x` and a
    /// by-reference argument both ask. A pointer taken (`pins`, `&x`) to an
    /// element of an array or a string, or to a field of an object, keeps
    /// what holds it alive to the end of the block, as an address taken with
    /// Sys.ArrayData does (Addressed) and as C#'s `fixed` keeps it: the
    /// pointer is a number, which the collector does not follow.
    /// </summary>
    private VReg AddressOf(Node at, Expr target, bool pins = false)
    {
        if (target is ConditionalExpr { RefArms: true } chosen)
        {
            return RefConditionalAddress(chosen, pins);
        }
        // Its getter's answer is the address.
        if (RefGetterCall(target) is CallExpr getter)
        {
            return EmitCall(getter);
        }

        if (target is IndexExpr index && index.Args.Count == 1 && !_b.Indexers.ContainsKey(index))
        {
            Type sequence = _b.TypeOf(index.Target);
            Type element = _b.TypeOf(index);
            VReg basis = Eval(index.Target);
            if (pins && !sequence.IsPointer) Addressed(basis);
            VReg i = ElementIndex(index.Args[0], sequence);
            MemPlace p = ElementPlace(basis, i, sequence, element, at);
            return p.Offset == 0 ? RegOf(p.Address) : _e.Binary(Opcode.Add, RegOf(p.Address), p.Offset);
        }

        if (target is MemberExpr me && _b.Resolved.TryGetValue(me, out Sym? ms) && ms is FieldSym fs)
        {
            VReg? owner = fs.Field.Static ? null : FieldBase(fs.Field, me.Target);
            if (pins && owner is not null && fs.Field.Owner.Kind == TypeKind.Class) Addressed(owner);
            Place p = PlaceOfField(fs.Field, owner, at);
            return AddressOfPlace(p, at);
        }

        if (target is UnaryExpr { Op: UnOp.Deref } deref)
        {
            return Eval(deref.Operand);
        }

        // A ref-returning call's answer is the address.
        if (target is CallExpr call && RefCallee(call) is not null)
        {
            return EmitCall(call);
        }

        if (target is NameExpr n && _b.Resolved.TryGetValue(n, out Sym? sym))
        {
            if (sym is ParamSym { ByRef: true } p)
            {
                // Already an address: pass it on rather than the address of it.
                return _params[p.Index];
            }
            if (sym is LocalSym { IsRef: true } && PlaceOfSym(sym, at) is MemPlace { Address: RegOperand held })
            {
                // So is a ref local.
                return held.Reg;
            }
            Place? place = PlaceOfSym(sym, at);
            if (place is null)
            {
                return _e.Const(0, IrTypes.Word);
            }
            if (place is RegPlace)
            {
                return Fail(at, "this variable's address was not planned for; it should have been found by the scan");
            }
            return AddressOfPlace(place, at);
        }

        return Fail(at, "only a local, a parameter, a field or an array element has an address");
    }

    /// <summary>
    /// The value to store into `place`: for a struct held in line, the
    /// struct as it is -- StorePlace copies its bytes in, so the copy EvalAs
    /// makes of a struct it did not just make would be made for nothing;
    /// for anything else, EvalAs's.
    /// </summary>
    private VReg InlineValue(Place? place, Expr value, Type storedAs)
    {
        if (place is MemPlace { Inline: true } && IsStructValue(storedAs))
        {
            // `default` WANTED AS A TUPLE: EvalAs makes the tuple of it (the
            // checker typed it as the null literal), a static's or a field's.
            if (value is DefaultExpr && TupleShapeOf(storedAs) is not null) return EvalAs(value, storedAs);
            // Already made what it is stored as -- a number the checker marked
            // to go into a Nullable -- it is not converted a second time.
            // From what a declared conversion made of it, where one did
            // (Evaluated): `f ??= money` into a long? field is a long by then.
            VReg made = Eval(value);
            return _b.Boxes.Contains(value) ? made : Convert(value, made, Evaluated(value), storedAs);
        }
        return EvalAs(value, storedAs);
    }

    /// <summary>
    /// A struct variable passed by reference: the address of its bytes. A
    /// by-reference parameter passed on is one already. One held in line is
    /// where it is; any other holds a pointer to its block, which is the
    /// address -- made first, zero, for a variable that has none yet (an
    /// `out` local not assigned).
    ///
    /// <paramref name="fresh"/> for a variable the argument DECLARES -- `out
    /// var d`, `out Pair d`, `out _` -- which C# makes new each time the
    /// declaration runs: it gets a zeroed block of its own rather than
    /// whatever its slot last held, which in a loop is the previous
    /// iteration's struct and before any, whatever was in the frame.
    /// </summary>
    private VReg StructReference(Expr target, Type type, bool fresh = false)
    {
        // A struct's cell (ParamSym.Cell) holds the struct; that is read below.
        if (target is NameExpr n && _b.Resolved.TryGetValue(n, out Sym? s) && s is ParamSym { ByRef: true, Cell: false } passed)
        {
            return _params[passed.Index];
        }
        if (InlineFieldAddress(target) is { } inLine)
        {
            return inLine;
        }
        Place? place = PlaceOf(target);
        if (place is null)
        {
            return _e.Const(0, IrTypes.Word);
        }
        if (place is MemPlace { Inline: true })
        {
            return LoadPlace(place);
        }
        if (fresh)
        {
            VReg made = NewStruct(target, StructOf(type));
            StorePlace(place, made);
            return made;
        }
        return StructBlock(place, target, type);
    }

    /// <summary>
    /// The block a struct variable held as a pointer points at, made first,
    /// zero, when it has none yet.
    /// </summary>
    private VReg StructBlock(Place place, Node target, Type type)
    {
        VReg held = LoadPlace(place);
        VReg result = _f.NewReg(IrTypes.Word, "sref");
        Block make = _f.NewBlock("srefmake");
        Block done = _f.NewBlock("srefdone");
        _e.CopyTo(result, R(held));
        _e.Branch(held, done, make);
        _e.SetBlock(make);
        // The parameter's struct type, not the argument's: an argument may
        // name the variable through a type that carries no symbol of its own.
        VReg zero = NewStruct(target, StructOf(type));
        StorePlace(place, zero);
        _e.CopyTo(result, R(zero));
        _e.Jump(done);
        _e.SetBlock(done);
        return result;
    }

    /// <summary>
    /// THE ADDRESS OF A FIELD OF NULL THROWS, as .NET's ldflda does: `ref
    /// c.f`, and a call of a struct's method on one held in line in `c`
    /// (`c.s.M()`), throw NullReferenceException where they are written
    /// when `c` is null, whatever is done with the address after. Taking
    /// the address reads nothing, so the object's first word is read for
    /// the fault (Runtime.NullFault), as a call on null reads it -- not on
    /// `this`, never null, nor on a struct's storage. A field read or
    /// written faults by itself and is not asked.
    /// </summary>
    private VReg FieldBase(FieldSymbol f, Expr target)
    {
        VReg obj = f.Owner.Kind == TypeKind.Struct ? InlineFieldAddress(target) ?? Eval(target) : Eval(target);
        if (f.Owner.Kind == TypeKind.Class && !ReferenceEquals(obj, _this))
        {
            _e.Load(IrTypes.Word, obj, 0);
        }
        return obj;
    }

    /// <summary>
    /// The address of a struct held in line in an object (FieldSymbol.Inline),
    /// with its object's null fault (FieldBase); null for any other
    /// expression -- and for one in a `?.` chain, which never throws, or a
    /// member of a Nullable, which EmitMember reads its own way.
    /// </summary>
    private VReg? InlineFieldAddress(Expr e)
    {
        if (e is not MemberExpr me || me.NullConditional || InConditionalChain(me.Target) || _b.TypeOf(me.Target).IsNullableValue
            || !_b.Resolved.TryGetValue(me, out Sym? sym) || sym is not FieldSym { Field: { Inline: true, Static: false } field })
        {
            return null;
        }
        return LoadPlace(PlaceOfField(field, FieldBase(field, me.Target), me));
    }

    private VReg AddressOfPlace(Place p, Node at)
    {
        if (p is not MemPlace m)
        {
            return Fail(at, "this value has no address");
        }
        if (m.Inline)
        {
            // A STATIC'S OWN BYTES (StaticHeldInline) are where the symbol is,
            // never moved and nothing to pin: `&_s` is that address. One held
            // in line in an object moves with it, and has no pointer to pass.
            if (m.Address is not SymOperand)
            {
                return Fail(at, "a struct field held in line in its object (FieldSymbol.Inline) has no pointer to it to pass by reference");
            }
            VReg statics = RegOf(m.Address);
            return m.Offset == 0 ? statics : _e.Binary(Opcode.Add, statics, m.Offset);
        }
        VReg basis = RegOf(m.Address);
        if (m.Offset == 0) return basis;
        VReg address = _e.Binary(Opcode.Add, basis, m.Offset);
        // A reference field's address carries the field, as its loads and
        // stores do: whatever is written through it (ref, out, Interlocked)
        // is seen by no field proof, and the escape pass refuses to own it.
        if (m.Field is FieldSymbol field && TagsField(field)) _e.Block.Instrs[^1].Field = FieldKey(field);
        return address;
    }

    private VReg RegOf(Operand o)
    {
        if (o is RegOperand r)
        {
            return r.Reg;
        }
        VReg v = _f.NewReg(o.Type);
        _e.CopyTo(v, o);
        return v;
    }

    // ---- binary ---------------------------------------------------------------------------

    private VReg EmitBinary(BinaryExpr b)
    {
        Type whole = _b.TypeOf(b);

        // A CONSTANT EXPRESSION IS C#'S TO WORK OUT, named constants and all,
        // at the types C# gives it: unchecked MinValue / -1 is MinValue and
        // MinValue % -1 is 0 there, where the same division made at run time
        // throws.
        if (_checkedDepth == 0 && Fold.TryConst(b, out long folded, NamedConstant) && !whole.IsFloat && Fold.Fits(folded, whole))
        {
            return _e.Const(folded, IrTypes.Of(whole));
        }

        if (b.Op is BinOp.AndAlso or BinOp.OrElse)
        {
            VReg result = _f.NewReg(IrType.I32, "sc");
            Block yes = _f.NewBlock("sctrue");
            Block no = _f.NewBlock("scfalse");
            Block end = _f.NewBlock("scend");
            BranchOn(b, yes, no);
            _e.SetBlock(yes);
            _e.CopyTo(result, Imm(1, IrType.I32));
            _e.Jump(end);
            _e.SetBlock(no);
            _e.CopyTo(result, Imm(0, IrType.I32));
            _e.Jump(end);
            _e.SetBlock(end);
            return result;
        }

        Type left = _b.TypeOf(b.Left);
        Type right = _b.TypeOf(b.Right);

        if (b.Op is BinOp.Eq or BinOp.Ne
            && (left.IsNullableValue || right.IsNullableValue)
            && left.Prim != Prim.NullLiteral && right.Prim != Prim.NullLiteral)
        {
            return NullableEquality(b, left, right);
        }

        // A NULLABLE VALUE AGAINST NULL asks whether it has a value: it is a
        // struct, and never a null pointer.
        if (b.Op is BinOp.Eq or BinOp.Ne
            && (left.IsNullableValue && right.Prim == Prim.NullLiteral || right.IsNullableValue && left.Prim == Prim.NullLiteral))
        {
            VReg some = HasValue(left.IsNullableValue ? Eval(b.Left) : Eval(b.Right));
            if (left.IsNullableValue) Eval(b.Right); else Eval(b.Left);
            return b.Op == BinOp.Ne ? some : _e.Binary(Opcode.Eq, R(some), Imm(0, IrType.I32), IrType.I32);
        }

        // AND THE ORDERED ONES ARE LIFTED TOO: `n > 3` for an `int? n` is false
        // when there is no n, and the comparison of what is IN the cell when
        // there is. Left to the ordinary path it compared the cell's address.
        if (b.Op is BinOp.Lt or BinOp.Gt or BinOp.Le or BinOp.Ge
            && (left.IsNullableValue || right.IsNullableValue)
            && left.Prim != Prim.NullLiteral && right.Prim != Prim.NullLiteral)
        {
            return NullableOrder(b, left, right);
        }

        if (b.Op == BinOp.Coalesce)
        {
            return Coalesce(b, left, right, whole);
        }

        bool againstNull = b.Op is BinOp.Eq or BinOp.Ne
                        && (left.Prim == Prim.NullLiteral || right.Prim == Prim.NullLiteral);

        if (!againstNull && (left.Prim == Prim.String || right.Prim == Prim.String))
        {
            // A CHAIN IS ONE JOIN. `a + b + c + d` was three calls, each making
            // a string only to copy it into the next; flattened, the parts are
            // made text left to right, adjacent literals are joined now -- so
            // `"ab" + "cd"` IS the literal "abcd", as C# makes it -- an empty
            // one is dropped (`"" + e` for an enum is its name, the table's own
            // string, and `"" + s` is s), and one Concat makes the rest in one
            // allocation (EmitConcat).
            if (b.Op == BinOp.Add)
            {
                List<Expr> parts = new();
                ConcatParts(b, parts);
                return EmitConcat(b, parts);
            }

            // EQUALITY TAKES A NULL STRING AS IT IS. String.Equals answers for
            // one, as .NET's does; made into "" first, no name and the empty
            // name were the same name.
            bool equality = b.Op is BinOp.Eq or BinOp.Ne;
            VReg l = equality && left.Prim == Prim.String ? Eval(b.Left) : Stringify(b.Left, Eval(b.Left), left);
            VReg r = equality && right.Prim == Prim.String ? Eval(b.Right) : Stringify(b.Right, Eval(b.Right), right);
            return StringBinary(b, b.Op, l, r);
        }

        // Pointer arithmetic: an address plus a scaled count, either way
        // round for a sum (C# 23.6.7), each side evaluated where it is written.
        if (left.IsPointer && b.Op is BinOp.Add or BinOp.Sub && right.IsInteger && !right.IsPointer)
        {
            VReg p = Eval(b.Left);
            return PointerStep(p, left, PointerCount(b.Right), b.Op == BinOp.Add);
        }
        if (right.IsPointer && b.Op == BinOp.Add && left.IsInteger && !left.IsPointer)
        {
            VReg n = PointerCount(b.Left);
            return PointerStep(Eval(b.Right), right, n, add: true);
        }

        // AND ARITHMETIC IS LIFTED: `a + b` over an `int?` is null when either
        // side is, and the sum, in a new cell, when both have a value.
        if (b.Op is BinOp.Add or BinOp.Sub or BinOp.Mul or BinOp.Div or BinOp.Rem
                or BinOp.And or BinOp.Or or BinOp.Xor or BinOp.Shl or BinOp.Shr or BinOp.UShr
            && (left.IsNullableValue || right.IsNullableValue)
            && left.Prim != Prim.NullLiteral && right.Prim != Prim.NullLiteral
            && !(left.Prim == Prim.String || right.Prim == Prim.String))
        {
            return left.Prim == Prim.Bool && right.Prim == Prim.Bool && b.Op is BinOp.And or BinOp.Or
                ? NullableLogic(b, left, right)
                : NullableArith(b, left, right, _b.TypeOf(b));
        }

        if (left.IsPointer && right.IsPointer && b.Op == BinOp.Sub)
        {
            VReg diff = _e.Binary(Opcode.Sub, Eval(b.Left), Eval(b.Right));
            int stride = PointeeStride(left);
            VReg elems = stride == 1 ? diff : _e.Binary(Opcode.DivS, diff, stride);
            return elems.Type == IrType.I64 ? elems : _e.Unary(Opcode.SExt32, elems);
        }

        // References, pointers, bools, enums and Type values compare as words.
        // A TYPE BESIDE AN OBJECT is the object it is (C#'s reference
        // equality, the Type converted): `boxed == typeof(T)` compares two
        // RuntimeTypes, one object a type, as .NET's two RuntimeTypes.
        if (b.Op is BinOp.Eq or BinOp.Ne or BinOp.Lt or BinOp.Gt or BinOp.Le or BinOp.Ge
            && !(left.IsNumeric && right.IsNumeric))
        {
            bool typeAsObject = b.Op is BinOp.Eq or BinOp.Ne
                && (left.Prim == Prim.Type && (right.Prim == Prim.Any || right.Symbol is { Kind: TypeKind.Interface })
                    || right.Prim == Prim.Type && (left.Prim == Prim.Any || left.Symbol is { Kind: TypeKind.Interface }));
            VReg l = typeAsObject && left.Prim == Prim.Type ? Convert(b.Left, Eval(b.Left), left, Type.Any) : Eval(b.Left);
            VReg r = typeAsObject && right.Prim == Prim.Type ? Convert(b.Right, Eval(b.Right), right, Type.Any) : Eval(b.Right);
            (l, r) = SameWidth(l, r);
            bool unsigned = left.IsPointer || right.IsPointer || left.IsReference || right.IsReference;
            return Compare(b.Op, l, r, unsigned, floating: false);
        }

        Type promoted = OperandPromotion(b.Op, left, right);
        Type rightPromoted = RightOperandPromotion(b.Op, right, promoted);
        VReg lv = EvalAs(b.Left, promoted);
        VReg rv = EvalAs(b.Right, rightPromoted);
        VReg made = Arith(b, b.Op, lv, rv, promoted);

        // AN ENUM'S STEP IS ITS WIDTH: `e + 56` on a byte enum at 200 is 0,
        // C#'s (E)(U)(x + y), and the distance between two is a U too.
        if (b.Op is BinOp.Add or BinOp.Sub && !whole.IsNullableValue
            && (whole.Symbol is { Kind: TypeKind.Enum } || left.Symbol is { Kind: TypeKind.Enum } && right.Symbol is { Kind: TypeKind.Enum }))
        {
            return Convert(b, made, ResultTypeOf(b.Op, promoted), whole);
        }
        return made;
    }

    private (VReg, VReg) SameWidth(VReg l, VReg r)
    {
        if (l.Type == r.Type)
            return (l, r);
        if (l.Type == IrType.I64)
            return (l, _e.Unary(Opcode.ZExt32, r));
        if (r.Type == IrType.I64)
            return (_e.Unary(Opcode.ZExt32, l), r);
        return (l, r);
    }

    /// <summary>`a ?? b` for references and for nullable cells.</summary>
    private VReg Coalesce(BinaryExpr b, Type left, Type right, Type result)
    {
        // A VALUE TYPE IS NEVER NULL: `x ?? y` over an unconstrained T, the
        // copy over int, is x -- its zero no null to test for -- and y is
        // not evaluated, as C# has it.
        if (NeverEmpty(left)) return Convert(b, Eval(b.Left), left, result);

        VReg dest = _f.NewReg(IrTypes.Of(result), "nc");
        Block got = _f.NewBlock("ncgot");
        Block miss = _f.NewBlock("ncmiss");
        Block end = _f.NewBlock("ncend");

        VReg l = Eval(b.Left);
        _e.Branch(left.IsNullableValue ? HasValue(l) : l, got, miss);

        _e.SetBlock(got);
        if (left.IsNullableValue && !result.IsNullableValue)
        {
            _e.CopyTo(dest, R(Convert(b, NullableRead(l, left), left.Underlying, result)));
        }
        else
        {
            _e.CopyTo(dest, R(l));
        }
        _e.Jump(end);

        _e.SetBlock(miss);
        VReg r = Eval(b.Right);
        // MADE TEXT ONLY WHERE THE WHOLE IS: `s ?? o` over a string and an
        // object is an object (Binder's rule), and the object was made the
        // string of its ToString -- a boxed 42 came back as "42".
        if (right.Prim != Prim.String && result.Prim == Prim.String)
        {
            r = Stringify(b.Right, r, right);
        }
        else if (!_b.Boxes.Contains(b.Right))
        {
            // From what a declared conversion made of it, where one did.
            r = Convert(b, r, Evaluated(b.Right), result);
        }
        _e.CopyTo(dest, R(r));
        _e.Jump(end);
        _e.SetBlock(end);
        return dest;
    }

    /// <summary>A value of a non-nullable value type, in a copy over one: nothing `??` can find empty.</summary>
    private static bool NeverEmpty(Type t)
        => !t.IsNullableValue && !t.IsReference && !t.IsPointer && !t.IsError && t.ParamName is null && t.Function is null
        && t.Prim is not (Prim.Any or Prim.NullLiteral) && (t.Symbol is null ? t.Prim != Prim.Void : t.Symbol.Kind is TypeKind.Struct or TypeKind.Enum);

    /// <summary>Two nullable cells are equal when both are empty or both hold the same value.</summary>
    private VReg NullableEquality(BinaryExpr b, Type left, Type right)
    {
        Type inner = (left.IsNullableValue ? left : right).Underlying;
        VReg result = _f.NewReg(IrType.I32, "nq");
        Block same = _f.NewBlock("nqsame");
        Block differ = _f.NewBlock("nqdiff");
        Block compare = _f.NewBlock("nqcmp");
        Block end = _f.NewBlock("nqend");

        VReg l = Eval(b.Left);
        VReg r = Eval(b.Right);
        VReg lv, rv;

        if (left.IsNullableValue && right.IsNullableValue)
        {
            Block lSome = _f.NewBlock("nqls");
            Block lNone = _f.NewBlock("nqln");
            _e.Branch(HasValue(l), lSome, lNone);
            _e.SetBlock(lNone);
            _e.Branch(HasValue(r), differ, same);
            _e.SetBlock(lSome);
            _e.Branch(HasValue(r), compare, differ);
            _e.SetBlock(compare);
            lv = NullableRead(l, left);
            rv = NullableRead(r, right);
        }
        else if (left.IsNullableValue)
        {
            _e.Branch(HasValue(l), compare, differ);
            _e.SetBlock(compare);
            lv = NullableRead(l, left);
            rv = Convert(b, r, right, inner);
        }
        else
        {
            _e.Branch(HasValue(r), compare, differ);
            _e.SetBlock(compare);
            lv = Convert(b, l, left, inner);
            rv = NullableRead(r, right);
        }

        VReg eq = inner.IsFloat ? _e.Binary(Opcode.FEq, lv, rv) : _e.Binary(Opcode.Eq, lv, rv);
        _e.Branch(eq, same, differ);

        _e.SetBlock(same);
        _e.CopyTo(result, Imm(b.Op == BinOp.Eq ? 1 : 0, IrType.I32));
        _e.Jump(end);
        _e.SetBlock(differ);
        _e.CopyTo(result, Imm(b.Op == BinOp.Eq ? 0 : 1, IrType.I32));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>
    /// `<`, `>`, `<=`, `>=` with a Nullable&lt;T&gt; on either side: false unless
    /// both have a value, and then the comparison of the two values under the
    /// same promotion the plain operator would use.
    /// </summary>
    private VReg NullableOrder(BinaryExpr b, Type left, Type right)
    {
        Type leftInner = left.IsNullableValue ? left.Underlying : left;
        Type rightInner = right.IsNullableValue ? right.Underlying : right;
        Type promoted = OperandPromotion(b.Op, leftInner, rightInner);
        VReg result = _f.NewReg(IrType.I32, "no");
        Block leftHas = _f.NewBlock("nolhas");
        Block compare = _f.NewBlock("nocmp");
        Block end = _f.NewBlock("noend");

        VReg l = Eval(b.Left);
        VReg r = Eval(b.Right);

        _e.CopyTo(result, Imm(0, IrType.I32));

        if (left.IsNullableValue)
        {
            _e.Branch(HasValue(l), leftHas, end);
        }
        else
        {
            _e.Jump(leftHas);
        }

        _e.SetBlock(leftHas);

        if (right.IsNullableValue)
        {
            _e.Branch(HasValue(r), compare, end);
        }
        else
        {
            _e.Jump(compare);
        }

        _e.SetBlock(compare);

        VReg lv = left.IsNullableValue ? NullableRead(l, left) : l;
        VReg rv = right.IsNullableValue ? NullableRead(r, right) : r;

        lv = Convert(b.Left, lv, leftInner, promoted);
        rv = Convert(b.Right, rv, rightInner, promoted);
        _e.CopyTo(result, R(Compare(b.Op, lv, rv, promoted.IsUnsigned, promoted.IsFloat)));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>
    /// A lifted arithmetic operator: null (the null cell) when either operand
    /// is, else the operation on what is in them, in a new cell of the result
    /// type.
    /// </summary>
    private VReg NullableArith(BinaryExpr b, Type left, Type right, Type whole)
    {
        VReg l = Eval(b.Left);
        VReg r = Eval(b.Right);
        return NullableArith(b, b.Op, l, left, r, right, whole);
    }

    private VReg NullableArith(Node b, BinOp op, VReg l, Type left, VReg r, Type right, Type whole)
    {
        Type leftInner = left.IsNullableValue ? left.Underlying : left;
        Type rightInner = right.IsNullableValue ? right.Underlying : right;
        Type promoted = OperandPromotion(op, leftInner, rightInner);
        Type rightPromoted = RightOperandPromotion(op, rightInner, promoted);
        VReg result = _f.NewReg(IrTypes.Word, "na");
        Block leftHas = _f.NewBlock("nalhas");
        Block both = _f.NewBlock("naboth");
        Block end = _f.NewBlock("naend");

        _e.CopyTo(result, R(NullableEmpty(b, whole)));

        if (left.IsNullableValue) _e.Branch(HasValue(l), leftHas, end); else _e.Jump(leftHas);
        _e.SetBlock(leftHas);
        if (right.IsNullableValue) _e.Branch(HasValue(r), both, end); else _e.Jump(both);
        _e.SetBlock(both);

        VReg lv = left.IsNullableValue ? NullableRead(l, left) : l;
        VReg rv = right.IsNullableValue ? NullableRead(r, right) : r;
        lv = Convert(b, lv, leftInner, promoted);
        rv = Convert(b, rv, rightInner, rightPromoted);
        VReg made = Arith(b, op, lv, rv, promoted);
        // A compound assignment's cast back to a narrow cell is checked as
        // Combine's is; an operator's own answer always fits and asks nothing.
        if (_checkedDepth > 0) CheckedNarrow(b, made, ResultTypeOf(op, promoted), whole.Underlying);
        VReg value = Convert(b, made, ResultTypeOf(op, promoted), whole.Underlying);
        _e.CopyTo(result, R(Box(b, value, whole)));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>
    /// `-x` and `~x` for a nullable x: null stays null, a value is negated
    /// or complemented in a new cell.
    /// </summary>
    private VReg LiftedUnary(UnaryExpr u, Type operand, Type whole)
    {
        Type inner = operand.Underlying;
        Type promoted = NumericRules.Unary(inner);
        VReg cell = Eval(u.Operand);
        VReg result = _f.NewReg(IrTypes.Word, "nu");
        Block has = _f.NewBlock("nuhas");
        Block end = _f.NewBlock("nuend");
        _e.CopyTo(result, R(NullableEmpty(u, whole.IsNullableValue ? whole : promoted.AsNullable())));
        _e.Branch(HasValue(cell), has, end);
        _e.SetBlock(has);
        VReg v = Convert(u, NullableRead(cell, operand), inner, promoted);
        VReg made = u.Op == UnOp.Neg
            ? (promoted.IsFloat ? _e.Unary(Opcode.FNeg, v) : _e.Unary(Opcode.Neg, v))
            : Canonical(_e.Unary(Opcode.Not, v), promoted);
        Type held = whole.IsNullableValue ? whole.Underlying : promoted;
        _e.CopyTo(result, R(Box(u, Convert(u, made, promoted, held), held.AsNullable())));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>
    /// `bool?` &amp; and |, three-valued as C# has them: false &amp; anything is
    /// false and true | anything is true, even null; otherwise null if either
    /// is null. The answer is a cell, or null.
    /// </summary>
    private VReg NullableLogic(BinaryExpr b, Type left, Type right)
    {
        VReg lv = Eval(b.Left);
        VReg rv = Eval(b.Right);
        return NullableLogic(b, b.Op == BinOp.And, lv, left, rv, right);
    }

    private VReg NullableLogic(Node b, bool and, VReg lv, Type left, VReg rv, Type right)
    {
        // Each side as 0 false, 1 true, 2 null.
        VReg l = Tri(lv, left);
        VReg r = Tri(rv, right);
        VReg result = _f.NewReg(IrTypes.Word, "nl");
        Block decided = _f.NewBlock("nldec");
        Block nulled = _f.NewBlock("nlnull");
        Block end = _f.NewBlock("nlend");
        VReg answer = _f.NewReg(IrType.I32, "nlval");

        // The deciding value on either side settles it: false for &, true for |.
        VReg decisive = _e.Const(and ? 0 : 1, IrType.I32);
        VReg leftDecides = _e.Binary(Opcode.Eq, R(l), R(decisive), IrType.I32);
        VReg rightDecides = _e.Binary(Opcode.Eq, R(r), R(decisive), IrType.I32);
        VReg either = _e.Binary(Opcode.Or, leftDecides, rightDecides);
        Block check = _f.NewBlock("nlchk");
        _e.CopyTo(answer, R(decisive));
        _e.Branch(either, decided, check);

        _e.SetBlock(check);
        VReg leftNull = _e.Binary(Opcode.Eq, R(l), Imm(2, IrType.I32), IrType.I32);
        VReg rightNull = _e.Binary(Opcode.Eq, R(r), Imm(2, IrType.I32), IrType.I32);
        VReg anyNull = _e.Binary(Opcode.Or, leftNull, rightNull);
        _e.CopyTo(answer, R(_e.Const(and ? 1 : 0, IrType.I32)));
        _e.Branch(anyNull, nulled, decided);

        _e.SetBlock(nulled);
        _e.CopyTo(result, R(NullableEmpty(b, Type.Bool.AsNullable())));
        _e.Jump(end);

        _e.SetBlock(decided);
        _e.CopyTo(result, R(Box(b, answer, Type.Bool.AsNullable())));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// A bool or bool? as 0 (false), 1 (true) or 2 (null).
    private VReg Tri(VReg v, Type t)
    {
        if (!t.IsNullableValue) return v.Type == IrType.I32 ? v : Narrow(_e, v, Type.I32, Type.I32);
        VReg tri = _f.NewReg(IrType.I32, "tri");
        Block some = _f.NewBlock("trisome");
        Block end = _f.NewBlock("triend");
        _e.CopyTo(tri, Imm(2, IrType.I32));
        _e.Branch(HasValue(v), some, end);
        _e.SetBlock(some);
        _e.CopyTo(tri, R(NullableRead(v, t)));
        _e.Jump(end);
        _e.SetBlock(end);
        return tri;
    }

    /// <summary>The C# binary numeric promotion, with shifts taking their width from the left alone.</summary>
    private static Type OperandPromotion(BinOp op, Type left, Type right)
    {
        Type l = left.IsEnumValue && left.Symbol is { } enumLeft ? Type.Plain(null, enumLeft.EnumUnderlying) : left;
        Type r = right.IsEnumValue && right.Symbol is { } enumRight ? Type.Plain(null, enumRight.EnumUnderlying) : right;
        if (l.Prim == Prim.Bool)
            l = Type.I32;
        if (r.Prim == Prim.Bool)
            r = Type.I32;

        if (op is BinOp.Shl or BinOp.Shr or BinOp.UShr)
        {
            return NumericRules.Unary(l);
        }
        if (NumericRules.TryBinary(l, r, out Type promoted))
        {
            return promoted;
        }
        if (l.IsNumeric)
            return NumericRules.Unary(l);
        return Type.I32;
    }

    private static Type RightOperandPromotion(BinOp op, Type right, Type promoted)
        => op is BinOp.Shl or BinOp.Shr or BinOp.UShr ? Type.I32 : promoted;

    private static Type ResultTypeOf(BinOp op, Type promoted)
        => op is BinOp.Eq or BinOp.Ne or BinOp.Lt or BinOp.Gt or BinOp.Le or BinOp.Ge ? Type.Bool : promoted;

    /// <summary>One arithmetic or comparison over promoted operands.</summary>
    private VReg Arith(Node at, BinOp op, VReg l, VReg r, Type operand)
    {
        bool fp = operand.IsFloat;
        bool un = operand.IsUnsigned;

        if (op is BinOp.Eq or BinOp.Ne or BinOp.Lt or BinOp.Gt or BinOp.Le or BinOp.Ge)
        {
            return Compare(op, l, r, un, fp);
        }

        if (fp)
        {
            Opcode fop = op switch
            {
                BinOp.Add => Opcode.FAdd,
                BinOp.Sub => Opcode.FSub,
                BinOp.Mul => Opcode.FMul,
                BinOp.Div => Opcode.FDiv,
                _ => Opcode.FAdd,
            };
            if (op == BinOp.Rem)
            {
                MethodSymbol? rem = RequireRuntime(at, operand.Prim == Prim.F32 ? "RemainderSingle" : "Remainder", 2, "'%' on floating point");
                return rem is null ? l : _e.Call(CallLabel(rem), l.Type, R(l), R(r))!;
            }
            return _e.Binary(fop, l, r);
        }

        if (_checkedDepth > 0 && op is BinOp.Add or BinOp.Sub or BinOp.Mul)
        {
            return CheckedArith(at, op, l, r, operand);
        }

        switch (op)
        {
            case BinOp.Add: return Canonical(_e.Binary(Opcode.Add, l, r), operand);
            case BinOp.Sub: return Canonical(_e.Binary(Opcode.Sub, l, r), operand);
            case BinOp.Mul: return Canonical(_e.Binary(Opcode.Mul, l, r), operand);
            case BinOp.And: return _e.Binary(Opcode.And, l, r);
            case BinOp.Or: return _e.Binary(Opcode.Or, l, r);
            case BinOp.Xor: return _e.Binary(Opcode.Xor, l, r);
            case BinOp.Shl: return Canonical(_e.Binary(Opcode.Shl, R(l), R(r), l.Type), operand);
            case BinOp.Shr: return _e.Binary(un ? Opcode.ShrU : Opcode.ShrS, R(l), R(r), l.Type);
            case BinOp.UShr: return _e.Binary(Opcode.ShrU, R(l), R(r), l.Type);

            case BinOp.Div:
            case BinOp.Rem:
                // THE PAIR ALREADY MADE (DividePaired): the first division's
                // zero test covered this divisor, unchanged since, so neither
                // the test nor the division is made again.
                if (PairedAnswer(op, l, r, !un) is VReg made) return made;
                DivideByZeroCheck(at, r);
                return Divide(at, op, l, r, operand);

            default:
                return Fail(at, $"binary '{op}' is not implemented");
        }
    }

    /// <summary>
    /// Integer division or remainder by a divisor known not to be zero.
    /// A SIGNED DIVISOR OF -1 NEVER REACHES THE DIVISION. .NET throws
    /// OverflowException for MinValue / -1 and for MinValue % -1, checked or
    /// unchecked, where IDIV traps on both; any other dividend divided by -1
    /// is its negation and leaves no remainder. So neither the machine's
    /// division nor the 64-bit helper ever sees -1, and a constant divisor
    /// folds the test away to the plain division. The ordinary division's
    /// block is made first, so that it is laid out straight after the test
    /// and the common case takes no jump.
    /// </summary>
    private VReg Divide(Node at, BinOp op, VReg l, VReg r, Type operand)
    {
        bool un = operand.IsUnsigned;
        Opcode dop = op == BinOp.Div ? (un ? Opcode.DivU : Opcode.DivS) : (un ? Opcode.RemU : Opcode.RemS);
        if (UsesPairedDivision(l))
            return DividePaired(at, op, l, r, !un);
        if (un)
            return MachineDivide(at, dop, l, r, operand);

        VReg answer = _f.NewReg(l.Type, op == BinOp.Div ? "quotient" : "remainder");
        Block normal = _f.NewBlock("divnormal"), minusOne = _f.NewBlock("divminusone");
        Block fail = _f.NewBlock("divoverflow"), fits = _f.NewBlock("divfits"), done = _f.NewBlock("divdone");
        _e.Branch(_e.Binary(Opcode.Ne, R(r), Imm(-1, r.Type), IrType.I32), normal, minusOne);
        _e.SetBlock(normal);
        _e.CopyTo(answer, R(MachineDivide(at, dop, l, r, operand)));
        _e.Jump(done);
        _e.SetBlock(minusOne);
        long minimum = l.Type == IrType.I64 ? long.MinValue : int.MinValue;
        _e.Branch(_e.Binary(Opcode.Eq, R(l), Imm(minimum, l.Type), IrType.I32), fail, fits);
        _e.SetBlock(fail);
        MethodSymbol? thrower = RuntimeMethod("Overflow", 0);
        if (thrower is not null) { Require(thrower); _e.Call(CallLabel(thrower), IrType.Void); }
        _e.Emit(Opcode.Trap, null); _e.Unreachable();
        _e.SetBlock(fits);
        _e.CopyTo(answer, op == BinOp.Div ? R(Canonical(_e.Unary(Opcode.Neg, l), operand)) : Imm(0, l.Type));
        _e.Jump(done);
        _e.SetBlock(done);
        return answer;
    }

    /// <summary>
    /// The division itself: the machine's. On a 32-bit target with a cache
    /// that holds it (InlinesLargeExpansions) a 64-bit one is the backend's
    /// whole (Select.SelectDivide64), with no call; with a small cache it
    /// never comes here (Divide takes it to DividePaired). NOTHING about the
    /// divisor is decided by scanning the function as lowered so far: a
    /// local's or a parameter's later assignments are not there yet, and a
    /// loop's `divisor /= 10` was once taken for its first value.
    /// </summary>
    private VReg MachineDivide(Node at, Opcode dop, VReg l, VReg r, Type operand)
    {
        bool signedDivision = dop is Opcode.DivS or Opcode.RemS;
        // A CACHE THAT HOLDS IT: the whole 64-bit division inline at every
        // site -- the backend's (SelectDivide64): DIV once or twice for a
        // 32-bit divisor, a normalised DIV and a correction for a wider one,
        // a reciprocal for a constant -- with no call, so no frame and no
        // registers saved around one. A small cache takes the runtime test
        // below and calls for the rare 64-bit divisor instead.
        if (l.Type == IrType.I64 && !_t.NativeI64 && InlinesLargeExpansions)
            return _e.Binary(dop, R(l), R(r), IrType.I64);
        return Canonical(_e.Binary(dop, l, r), operand);
    }

    /// <summary>
    /// A 64-BIT `/` OR `%` WHERE THE DIVISION IS NOT EXPANDED INLINE (a small
    /// instruction cache): the quotient and the remainder of l and r made
    /// together, from one run-time test of the divisor's width -- inline
    /// DivX and RemX by the divisor narrowed where it fits 32 bits (the one
    /// not used falls away; both used, DivRemReuse takes the remainder from
    /// the quotient), the runtime's quotient and l - q*r where it does not.
    /// `q = a / b; r = a % b` then tests once and divides once: the pair is
    /// recorded here (_lastDivide), and PairedAnswer, asked before the next
    /// `/` or `%` makes its own zero test, gives it back -- the test and the
    /// division both skipped -- only in the same block with no instruction
    /// between writing l or r: a local's register is written again by its
    /// next assignment, and a loop's divisor changes. (The memo outlives its
    /// function until the next division clears it; it can match only its own
    /// function's blocks.)
    /// Signed, a divisor of -1 gives -l and 0 (long.MinValue throws, for
    /// both, as .NET does), as Divide's own test does.
    /// </summary>
    private VReg DividePaired(Node at, BinOp op, VReg l, VReg r, bool signed)
    {
        VReg quotient = _f.NewReg(IrType.I64, "quotient64"), remainder = _f.NewReg(IrType.I64, "remainder64");
        Block? done = null;
        if (signed)
        {
            Block normal = _f.NewBlock("divnormal"), minusOne = _f.NewBlock("divminusone");
            Block fail = _f.NewBlock("divoverflow"), fits = _f.NewBlock("divfits");
            done = _f.NewBlock("divdone");
            _e.Branch(_e.Binary(Opcode.Ne, R(r), Imm(-1, r.Type), IrType.I32), normal, minusOne);
            _e.SetBlock(minusOne);
            _e.Branch(_e.Binary(Opcode.Eq, R(l), Imm(long.MinValue, IrType.I64), IrType.I32), fail, fits);
            _e.SetBlock(fail);
            MethodSymbol? thrower = RuntimeMethod("Overflow", 0);
            if (thrower is not null) { Require(thrower); _e.Call(CallLabel(thrower), IrType.Void); }
            _e.Emit(Opcode.Trap, null); _e.Unreachable();
            _e.SetBlock(fits);
            _e.CopyTo(quotient, R(_e.Unary(Opcode.Neg, l)));
            _e.CopyTo(remainder, Imm(0, IrType.I64));
            _e.Jump(done);
            _e.SetBlock(normal);
        }
        Block inline = _f.NewBlock("div64fits"), wide = _f.NewBlock("div64wide"), joined = done ?? _f.NewBlock("div64done");
        VReg low = _e.Unary(Opcode.Trunc64, R(r), IrType.I32);
        VReg narrowed = _e.Unary(signed ? Opcode.SExt32 : Opcode.ZExt32, R(low), IrType.I64);
        // The divisor the inline division is given is that extension, made
        // here and defined once, so the backend's proof of its width holds
        // whatever else the function assigns.
        _e.Branch(_e.Binary(Opcode.Eq, R(narrowed), R(r), IrType.I32), inline, wide);
        _e.SetBlock(inline);
        _e.CopyTo(quotient, R(_e.Binary(signed ? Opcode.DivS : Opcode.DivU, R(l), R(narrowed), IrType.I64)));
        _e.CopyTo(remainder, R(_e.Binary(signed ? Opcode.RemS : Opcode.RemU, R(l), R(narrowed), IrType.I64)));
        _e.Jump(joined);
        _e.SetBlock(wide);
        VReg q = RuntimeDivide(at, signed ? Opcode.DivS : Opcode.DivU, l, r);
        _e.CopyTo(quotient, R(q));
        _e.CopyTo(remainder, R(_e.Binary(Opcode.Sub, l, _e.Binary(Opcode.Mul, q, r))));
        _e.Jump(joined);
        _e.SetBlock(joined);
        _lastDivide = new DivideMemo(joined, joined.Instrs.Count, l, r, signed, quotient, remainder);
        return op == BinOp.Div ? quotient : remainder;
    }

    /// <summary>
    /// The earlier division's answer for this `/` or `%` of the same l and r
    /// (DividePaired): only on a small-cache 32-bit target, in the block that
    /// division ended in, with nothing since writing l or r -- straight-line
    /// code after it, so its zero test and its division hold here. Null
    /// otherwise, and the memo dropped once it can no longer match.
    /// </summary>
    private VReg? PairedAnswer(BinOp op, VReg l, VReg r, bool signed)
    {
        if (_lastDivide is not { } memo) return null;
        if (memo.Block != _e.Block) { _lastDivide = null; return null; }
        if (!UsesPairedDivision(l)) return null;
        if (memo.L != l || memo.R != r || memo.Signed != signed || WrittenSince(memo.Block, memo.At, l, r)) return null;
        return op == BinOp.Div ? memo.Quotient : memo.Remainder;
    }

    /// <summary>A 64-bit division on a 32-bit target with a small cache: DividePaired's, and PairedAnswer's to reuse. One test for both.</summary>
    private bool UsesPairedDivision(VReg l) => l.Type == IrType.I64 && !_t.NativeI64 && !InlinesLargeExpansions;

    private sealed record DivideMemo(Block Block, int At, VReg L, VReg R, bool Signed, VReg Quotient, VReg Remainder);
    private DivideMemo? _lastDivide;

    /// <summary>Whether any instruction of `block` from `from` on writes a or b.</summary>
    private static bool WrittenSince(Block block, int from, VReg a, VReg b)
    {
        for (int k = from; k < block.Instrs.Count; k++)
            if (block.Instrs[k].Dest is { } written && (written == a || written == b)) return true;
        return false;
    }

    /// <summary>
    /// WHETHER CODE SIZE MAY BE SPENT FOR SPEED: an expansion of some sixty
    /// to eighty instructions at every site (a 64-bit division's three
    /// paths and signs), in place of a call, where the processor's level-1
    /// instruction cache is 32 KB or more (X86Cpu.InstructionCacheKb: the
    /// K6, the Athlons, the Geode LX, the 6x86MX); a 386, 486, Pentium, P6 or
    /// Pentium 4, with 8 to 16, keeps the call and the cache for the loop it
    /// is in.
    /// </summary>
    private bool InlinesLargeExpansions => _t.X86Profile.InstructionCacheKb >= 32;

    /// <summary>A 64-bit division by the runtime's helper, for a divisor of more than 32 bits.</summary>
    private VReg RuntimeDivide(Node at, Opcode dop, VReg l, VReg r)
    {
        string helper = dop switch
        {
            Opcode.DivS => "DivS", Opcode.DivU => "DivU", Opcode.RemS => "RemS", _ => "RemU",
        };
        MethodSymbol? h = RequireRuntime(at, helper, 2, "64-bit division");
        return h is null ? l : _e.Call(CallLabel(h), IrType.I64, R(l), R(r))!;
    }

    /// <summary>
    /// A 64-bit checked multiply without a 128-bit product or a division:
    /// a*b from the 32-bit halves, ah:al and bh:bl. Unsigned it overflows
    /// where both high halves are nonzero, where the one cross product
    /// (ah*bl or al*bh) reaches past 32 bits, or where adding it, shifted, to
    /// al*bl carries out -- each product of two zero-high values one MUL on a
    /// 32-bit target. Signed it is the magnitudes' product, which may reach
    /// 2^63 only for a negative result, and the sign given back. As LLVM's
    /// umul.with.overflow is legalised for i386 (mull, seto, setb).
    /// </summary>
    private (VReg Result, VReg Overflow) CheckedMultiply64(VReg l, VReg r, bool unsigned)
    {
        if (unsigned) return UnsignedChecked64(l, r);
        VReg ls = _e.Binary(Opcode.ShrS, R(l), Imm(63, IrType.I32), IrType.I64);
        VReg rs = _e.Binary(Opcode.ShrS, R(r), Imm(63, IrType.I32), IrType.I64);
        VReg lm = _e.Binary(Opcode.Sub, R(_e.Binary(Opcode.Xor, l, ls)), R(ls), IrType.I64);
        VReg rm = _e.Binary(Opcode.Sub, R(_e.Binary(Opcode.Xor, r, rs)), R(rs), IrType.I64);
        (VReg product, VReg wrapped) = UnsignedChecked64(lm, rm);
        VReg negative = _e.Binary(Opcode.Xor, ls, rs);
        // long.MaxValue, or 2^63 where the result is negative.
        VReg limit = _e.Binary(Opcode.Sub, Imm(long.MaxValue, IrType.I64), R(negative), IrType.I64);
        VReg beyond = _e.Binary(Opcode.GtU, R(product), R(limit), IrType.I32);
        VReg result = _e.Binary(Opcode.Sub, R(_e.Binary(Opcode.Xor, product, negative)), R(negative), IrType.I64);
        return (result, _e.Binary(Opcode.Or, wrapped, beyond));
    }

    private (VReg Result, VReg Overflow) UnsignedChecked64(VReg a, VReg b)
    {
        ImmOperand low32 = Imm(0xFFFFFFFFL, IrType.I64), zero = Imm(0, IrType.I64), thirtyTwo = Imm(32, IrType.I32);
        VReg ah = _e.Binary(Opcode.ShrU, R(a), thirtyTwo, IrType.I64), al = _e.Binary(Opcode.And, R(a), low32, IrType.I64);
        VReg bh = _e.Binary(Opcode.ShrU, R(b), thirtyTwo, IrType.I64), bl = _e.Binary(Opcode.And, R(b), low32, IrType.I64);
        VReg both = _e.Binary(Opcode.And,
            _e.Binary(Opcode.Ne, R(ah), zero, IrType.I32), _e.Binary(Opcode.Ne, R(bh), zero, IrType.I32));
        // One of ah, bh is zero where it matters, so this is one product.
        VReg cross = _e.Binary(Opcode.Add, _e.Binary(Opcode.Mul, ah, bl), _e.Binary(Opcode.Mul, al, bh));
        VReg crossHigh = _e.Binary(Opcode.Ne, R(_e.Binary(Opcode.ShrU, R(cross), thirtyTwo, IrType.I64)), zero, IrType.I32);
        VReg low = _e.Binary(Opcode.Mul, al, bl);
        VReg result = _e.Binary(Opcode.Add, low, _e.Binary(Opcode.Shl, R(cross), thirtyTwo, IrType.I64));
        VReg carry = _e.Binary(Opcode.LtU, result, low);
        return (result, _e.Binary(Opcode.Or, both, _e.Binary(Opcode.Or, crossHigh, carry)));
    }

    /// <summary>C# throws on integer division by zero; the machine would trap, but a trap is not an exception.</summary>
    private void DivideByZeroCheck(Node at, VReg divisor)
    {
        Block ok = _f.NewBlock("divok");
        Block zero = _f.NewBlock("divzero");
        _e.Branch(_e.Binary(Opcode.Ne, R(divisor), Imm(0, divisor.Type), IrType.I32), ok, zero);
        _e.SetBlock(zero);
        MethodSymbol? fail = RuntimeMethod("DivideByZero", 0);
        if (fail is not null)
        {
            Require(fail);
            _e.Call(CallLabel(fail), IrType.Void);
        }
        _e.Emit(Opcode.Trap, null);
        _e.Unreachable();
        _e.SetBlock(ok);
    }

    private VReg Compare(BinOp op, VReg l, VReg r, bool unsigned, bool floating)
    {
        Opcode oc = (op, unsigned, floating) switch
        {
            (BinOp.Eq, _, false) => Opcode.Eq,
            (BinOp.Ne, _, false) => Opcode.Ne,
            (BinOp.Lt, false, false) => Opcode.LtS,
            (BinOp.Le, false, false) => Opcode.LeS,
            (BinOp.Gt, false, false) => Opcode.GtS,
            (BinOp.Ge, false, false) => Opcode.GeS,
            (BinOp.Lt, true, false) => Opcode.LtU,
            (BinOp.Le, true, false) => Opcode.LeU,
            (BinOp.Gt, true, false) => Opcode.GtU,
            (BinOp.Ge, true, false) => Opcode.GeU,
            (BinOp.Eq, _, true) => Opcode.FEq,
            (BinOp.Ne, _, true) => Opcode.FNe,
            (BinOp.Lt, _, true) => Opcode.FLt,
            (BinOp.Le, _, true) => Opcode.FLe,
            (BinOp.Gt, _, true) => Opcode.FGt,
            _ => Opcode.FGe,
        };
        return _e.Binary(oc, R(l), R(r), IrType.I32);
    }

    /// <summary>
    /// Checked add, subtract and multiply: the operation, then the overflow
    /// test in plain arithmetic -- signed add overflows when the operands
    /// agree in sign and the result disagrees; a 32-bit multiply is done 64
    /// bits wide (one IMUL or MUL into EDX:EAX on a 32-bit target) and
    /// overflows when the product does not narrow back; a 64-bit one is
    /// checked from its halves (CheckedMultiply64), as LLVM's i386 lowering
    /// of umul.with.overflow does, with no division anywhere. On overflow the
    /// runtime throws.
    /// </summary>
    private VReg CheckedArith(Node at, BinOp op, VReg l, VReg r, Type operand)
    {
        bool un = operand.IsUnsigned;
        IrType t = l.Type;
        VReg result;
        VReg overflow;

        switch (op)
        {
            case BinOp.Add:
                result = _e.Binary(Opcode.Add, l, r);
                if (un)
                {
                    overflow = _e.Binary(Opcode.LtU, result, l);
                }
                else
                {
                    VReg a = _e.Binary(Opcode.Xor, result, l);
                    VReg b = _e.Binary(Opcode.Xor, result, r);
                    overflow = _e.Binary(Opcode.LtS, R(_e.Binary(Opcode.And, a, b)), Imm(0, t), IrType.I32);
                }
                break;

            case BinOp.Sub:
                result = _e.Binary(Opcode.Sub, l, r);
                if (un)
                {
                    overflow = _e.Binary(Opcode.LtU, l, r);
                }
                else
                {
                    VReg a = _e.Binary(Opcode.Xor, l, r);
                    VReg b = _e.Binary(Opcode.Xor, result, l);
                    overflow = _e.Binary(Opcode.LtS, R(_e.Binary(Opcode.And, a, b)), Imm(0, t), IrType.I32);
                }
                break;

            default:
                if (t == IrType.I32)
                {
                    // Every 32-bit product fits in 64 bits: done that wide, it
                    // overflowed exactly when it does not narrow back.
                    Opcode widen = un ? Opcode.ZExt32 : Opcode.SExt32;
                    VReg wide = _e.Binary(Opcode.Mul, R(_e.Unary(widen, R(l), IrType.I64)), R(_e.Unary(widen, R(r), IrType.I64)), IrType.I64);
                    result = _e.Unary(Opcode.Trunc64, R(wide), IrType.I32);
                    overflow = un
                        ? _e.Binary(Opcode.Ne, R(_e.Binary(Opcode.ShrU, R(wide), Imm(32, IrType.I32), IrType.I64)), Imm(0, IrType.I64), IrType.I32)
                        : _e.Binary(Opcode.Ne, R(_e.Unary(Opcode.SExt32, R(result), IrType.I64)), R(wide), IrType.I32);
                    break;
                }
                (result, overflow) = CheckedMultiply64(l, r, un);
                break;
        }

        // Narrow types overflow when the canonical value does not round-trip.
        if (operand.Prim is Prim.I8 or Prim.U8 or Prim.I16 or Prim.U16 or Prim.Char)
        {
            VReg narrowed = Canonical(result, operand);
            overflow = _e.Binary(Opcode.Or, overflow, _e.Binary(Opcode.Ne, narrowed, result));
            result = narrowed;
        }

        Block fine = _f.NewBlock("ckok");
        Block fail = _f.NewBlock("ckovf");
        _e.Branch(overflow, fail, fine);
        _e.SetBlock(fail);
        MethodSymbol? thrower = RuntimeMethod("Overflow", 0);
        if (thrower is not null)
        {
            Require(thrower);
            _e.Call(CallLabel(thrower), IrType.Void);
        }
        _e.Emit(Opcode.Trap, null);
        _e.Unreachable();
        _e.SetBlock(fine);
        return result;
    }

    // ---- strings ----------------------------------------------------------------------------

    /// <summary>The standard library's one-character-as-a-string, what a char joined to a string becomes.</summary>
    private const string FromCharMethod = "FromByte";

    /// <summary>Whether the linked String provides this, without complaining
    /// when it does not.</summary>
    private bool HasStringMethod(string method)
        => _b.Types.TryGetValue(Prelude.StringType, out TypeSymbol? type)
        && type.Methods.Any(m => m.Name == method && m.Static && m.Params.Count == 1);

    private MethodSymbol? StringMethod(Node at, string method, int argCount, string because)
    {
        if (_b.Types.TryGetValue(Prelude.StringType, out TypeSymbol? type))
        {
            // THE ALL-STRING OVERLOAD when there are several of the arity:
            // Concat has (string, string) beside (object?, object?) and a
            // span pair, and `a + b` means the first.
            List<MethodSymbol> named = type.Methods
                .Where(m => m.Name == method && m.Static && m.Params.Count == argCount).ToList();
            MethodSymbol? found = named.FirstOrDefault(m => m.Params.All(p => p.Type.Prim == Prim.String))
                                  ?? named.FirstOrDefault();
            if (found is not null)
            {
                Require(found);
                return found;
            }
        }
        Error(at, $"{because} needs {Prelude.StringType}.{method}, which no compiled source provides; compile with the standard library (stdlib/src/System/Core.cor, which corc library-sources names)");
        return null;
    }

    /// <summary>'+' and the comparisons on strings are calls into the standard library's String.</summary>
    private VReg StringBinary(Node at, BinOp op, VReg l, VReg r)
    {
        if (op is not (BinOp.Add or BinOp.Eq or BinOp.Ne or BinOp.Lt or BinOp.Gt or BinOp.Le or BinOp.Ge))
        {
            return Fail(at, $"'{op}' has no meaning for strings");
        }

        string what = op == BinOp.Add ? "joining strings with '+'" : $"comparing strings with '{op}'";
        MethodSymbol? routine = StringMethod(at, op == BinOp.Add ? Prelude.ConcatMethod : Prelude.CompareMethod, 2, what);
        if (routine is null)
        {
            return l;
        }

        if (op is BinOp.Eq or BinOp.Ne && StringEqualsRoutine() is MethodSymbol equals)
        {
            VReg same = EqualStrings(l, r, equals);

            return op == BinOp.Eq ? same : _e.Binary(Opcode.Eq, R(same), Imm(0, same.Type), IrType.I32);
        }

        VReg answer = _e.Call(CallLabel(routine), IrTypes.Of(routine.Returns), R(l), R(r))!;
        if (op == BinOp.Add)
        {
            return answer;
        }

        // The routine answers -1, 0 or 1; the operator turns that into a bool.
        VReg zero = _e.Const(0, answer.Type);
        return Compare(op, answer, zero, unsigned: false, floating: false);
    }

    /// <summary>
    /// String.Equals(string, string), when the library compiled has one: the
    /// routine that takes a null. A freestanding program with its own String
    /// and no Equals falls back to Compare, as it always did.
    /// </summary>
    private MethodSymbol? StringEqualsRoutine()
    {
        if (!_b.Types.TryGetValue(Prelude.StringType, out TypeSymbol? type))
        {
            return null;
        }

        MethodSymbol? found = type.Methods.FirstOrDefault(
            m => m.Name == "Equals" && m.Static && m.Params.Count == 2
              && m.Params.All(p => p.Type.Prim == Prim.String));

        if (found is not null)
        {
            Require(found);
        }
        return found;
    }

    /// <summary>
    /// `a == b` of strings with String.Equals's own first answers inline:
    /// the same string is equal (every literal is one object, and a table's
    /// key is very often the very string it was given), a null is equal to
    /// nothing else, and strings of different lengths differ. Only what is
    /// left -- two strings of one length -- calls Equals, which looks at the
    /// characters. A lexer's `if (word == "class")` and a dictionary's key
    /// test made the call for every one of them.
    /// </summary>
    private VReg EqualStrings(VReg a, VReg b, MethodSymbol equals)
    {
        IrType returns = IrTypes.Of(equals.Returns);
        VReg result = _f.NewReg(returns);
        Block same = _f.NewBlock("streq.same"), notSame = _f.NewBlock("streq.check"), aHeld = _f.NewBlock("streq.held"),
            bothHeld = _f.NewBlock("streq.lengths"), compare = _f.NewBlock("streq.call"), differ = _f.NewBlock("streq.differ"),
            done = _f.NewBlock("streq.done");
        _e.Branch(_e.Binary(Opcode.Eq, R(a), R(b), IrType.I32), same, notSame);
        _e.SetBlock(same);
        _e.Emit(Opcode.Copy, result, Imm(1, returns));
        _e.Jump(done);
        _e.SetBlock(notSame);
        _e.Branch(_e.Binary(Opcode.Eq, R(a), Imm(0, a.Type), IrType.I32), differ, aHeld);
        _e.SetBlock(aHeld);
        _e.Branch(_e.Binary(Opcode.Eq, R(b), Imm(0, b.Type), IrType.I32), differ, bothHeld);
        _e.SetBlock(bothHeld);
        _e.Branch(_e.Binary(Opcode.Ne, R(CountOf(_e, a)), R(CountOf(_e, b)), IrType.I32), differ, compare);
        _e.SetBlock(compare);
        VReg called = _e.Call(CallLabel(equals), returns, R(a), R(b))!;
        _e.Emit(Opcode.Copy, result, R(called));
        _e.Jump(done);
        _e.SetBlock(differ);
        _e.Emit(Opcode.Copy, result, Imm(0, returns));
        _e.Jump(done);
        _e.SetBlock(done);
        return result;
    }

    private VReg StringEquals(Node at, VReg a, VReg b)
    {
        if (StringEqualsRoutine() is MethodSymbol equals)
        {
            return EqualStrings(a, b, equals);
        }

        MethodSymbol? routine = StringMethod(at, Prelude.CompareMethod, 2, "comparing strings in a switch arm");
        if (routine is null)
        {
            return _e.Const(0, IrType.I32);
        }
        VReg answer = _e.Call(CallLabel(routine), IrTypes.Of(routine.Returns), R(a), R(b))!;
        return _e.Binary(Opcode.Eq, R(answer), Imm(0, answer.Type), IrType.I32);
    }

    /// <summary>
    /// The operands of a chain of string joins, left to right: a `+` whose
    /// either side is a string and that the checker did not make a call of (a
    /// user-defined operator) is a join, and its operands are the chain's.
    /// One rewritten INTO a call that takes it -- an interpolated string
    /// converted to a struct by its implicit operator -- is a join again
    /// inside that call (_rewriting), where it is the string written: left
    /// whole there, it was its own only part, and lowering it went round
    /// itself until the compiler's stack ran out.
    /// </summary>
    private void ConcatParts(Expr e, List<Expr> parts)
    {
        if (e is BinaryExpr { Op: BinOp.Add } join && (!_b.Rewrites.ContainsKey(join) || _rewriting.Contains(join))
            && (_b.TypeOf(join.Left).Prim == Prim.String || _b.TypeOf(join.Right).Prim == Prim.String))
        {
            ConcatParts(join.Left, parts);
            ConcatParts(join.Right, parts);
            return;
        }
        parts.Add(e);
    }

    /// <summary>
    /// A flattened chain of joins (ConcatParts): adjacent string literals
    /// joined here, as C# joins constant strings; an empty literal dropped;
    /// every other part made text in order (Stringify); and the whole made
    /// once -- String.Concat of two, three or four, or of an array beyond
    /// that, which does not outlive the call and so is a frame slot, not a
    /// heap object (Escape).
    /// </summary>
    private VReg EmitConcat(Node at, List<Expr> parts)
    {
        List<object> pieces = new();       // string: a literal's text; VReg: a part made text
        foreach (Expr part in parts)
        {
            if (part is LiteralExpr { Kind: Lit.Str } literal && !_b.Rewrites.ContainsKey(part))
            {
                if (pieces.Count > 0 && pieces[^1] is string before)
                    pieces[^1] = before + literal.Text;
                else
                    pieces.Add(literal.Text);
                continue;
            }
            pieces.Add(Stringify(part, Eval(part), _b.TypeOf(part)));
        }
        pieces.RemoveAll(p => p is "");
        if (pieces.Count == 0)
        {
            return _e.Address(InternString(""));
        }
        List<VReg> made = pieces.Select(p => p is string text ? _e.Address(InternString(text)) : (VReg)p).ToList();
        if (made.Count == 1)
        {
            return made[0];
        }
        if (made.Count == 2)
        {
            return StringBinary(at, BinOp.Add, made[0], made[1]);
        }
        if (made.Count <= 4 && StringMethod(at, Prelude.ConcatMethod, made.Count, "joining strings with '+'") is MethodSymbol some)
        {
            return _e.Call(CallLabel(some), IrTypes.Of(some.Returns), made.Select(R).ToArray())!;
        }
        MethodSymbol? many = _b.Types.TryGetValue(Prelude.StringType, out TypeSymbol? strings)
            ? strings.Methods.FirstOrDefault(m => m.Name == Prelude.ConcatMethod && m.Static && m.Params.Count == 1
                                                && m.Params[0].Type is { IsArray: true, Element.Prim: Prim.String })
            : null;
        if (many is null)
        {
            VReg joined = made[0];
            for (int i = 1; i < made.Count; i++) joined = StringBinary(at, BinOp.Add, joined, made[i]);
            return joined;
        }
        Require(many);
        VReg array = AllocateArray(at, _e.Const(made.Count, IrType.I32), Type.String);
        for (int i = 0; i < made.Count; i++)
        {
            _e.Store(R(array), R(made[i]), _t.ArrayHeaderBytes + i * _t.WordSize, _t.WordSize);
        }
        return _e.Call(CallLabel(many), IrTypes.Of(many.Returns), R(array))!;
    }


    /// <summary>
    /// A descriptor's name word spelt out (DescriptorName, String.TypeFullName):
    /// the name itself where it has no short assembly in it, else the full
    /// name, made once.
    /// </summary>
    private VReg FullNameOf(Builder e, VReg name)
    {
        if (!HasStringMethod(Prelude.TypeFullNameMethod)) return name;
        MethodSymbol? spelt = StringMethod(new MethodDecl { Name = Prelude.TypeFullNameMethod, Line = 0, Col = 0 }, Prelude.TypeFullNameMethod, 1, "a type's full name");
        return spelt is null ? name : e.Call(CallLabel(spelt), IrTypes.Word, R(name))!;
    }

    /// <summary>A type's descriptor rendered as Type.ToString renders it (Prelude.TypeTextMethod).</summary>
    private VReg TypeText(Expr at, VReg type)
    {
        VReg full = FullNameOf(_e, ReadHeadRefFromStart(_e, type, DescName, DataField.Same, nullable: false));
        MethodSymbol? text = HasStringMethod(Prelude.TypeTextMethod)
            ? StringMethod(at, Prelude.TypeTextMethod, 1, "a type's text") : null;
        return text is null ? full : _e.Call(CallLabel(text), IrTypes.Word, R(full))!;
    }

    /// <summary>A non-string operand of a string expression rendered as text.</summary>
    private VReg Stringify(Expr at, VReg v, Type type)
    {
        if (type.Prim == Prim.String)
        {
            // A NULL STRING JOINED TO ANOTHER IS THE EMPTY STRING, which is
            // what C# prints -- `"x " + (string)null` is "x ", not a fault on
            // reading null's length.
            //
            // Asked HERE and not inside String.Concat, because nullability is
            // explicit in this language and the type already says which of the
            // two this is. Concat is small enough to be inlined at every join,
            // so two tests inside it are two tests at every join in the
            // program: on the kernel that was twenty-three kilobytes of code
            // to ask a question the type had already answered. A plain
            // `string` now costs nothing and a `string?` costs the one test
            // C# would have made you write.
            return type.Nullable ? OrEmpty(v) : v;
        }

        // `s + null` AND `s += null` JOIN NOTHING: the literal is a null
        // string to C#, and that is the empty one.
        if (type.Prim == Prim.NullLiteral)
        {
            return _e.Address(InternString(""));
        }

        if (type.Prim == Prim.Any || type.ParamName is not null
            || type.Symbol is { Kind: TypeKind.Class or TypeKind.Interface })
        {
            return ObjectString(v, NarrowKey(type));
        }

        // A TYPE IS ITS NAME AS Type.ToString WRITES IT: the full name its
        // descriptor holds, a generic's arguments without their assemblies
        // -- `"t " + typeof(List<int>)` is
        // "t System.Collections.Generic.List`1[System.Int32]" -- and a null
        // one is nothing, as a null object is.
        if (type.Prim == Prim.Type)
        {
            if (!type.Nullable)
            {
                return TypeText(at, v);
            }
            VReg typeName = _f.NewReg(IrTypes.Word, "tts");
            Block some = _f.NewBlock("ttssome");
            Block none = _f.NewBlock("ttsnone");
            Block end = _f.NewBlock("ttsend");
            _e.Branch(v, some, none);
            _e.SetBlock(some);
            _e.CopyTo(typeName, R(TypeText(at, v)));
            _e.Jump(end);
            _e.SetBlock(none);
            _e.CopyTo(typeName, R(_e.Address(InternString(""))));
            _e.Jump(end);
            _e.SetBlock(end);
            return typeName;
        }

        // A NULLABLE VALUE IS ITS VALUE, OR NOTHING AT ALL. `"n " + n` for an
        // empty `int?` is "n " in C#, and for a full one the number -- and
        // a Nullable<T> here is a CELL, so without this the address of the
        // cell was rendered as a number and an empty one rendered as zero.
        if (type.IsNullableValue)
        {
            Type inner = type.Underlying;
            VReg result = _f.NewReg(IrTypes.Word, "nts");
            Block some = _f.NewBlock("ntssome");
            Block none = _f.NewBlock("ntsnone");
            Block end = _f.NewBlock("ntsend");

            _e.Branch(HasValue(v), some, none);
            _e.SetBlock(some);
            _e.CopyTo(result, R(Stringify(at, NullableRead(v, type), inner)));
            _e.Jump(end);
            _e.SetBlock(none);
            _e.CopyTo(result, R(_e.Address(InternString(""))));
            _e.Jump(end);
            _e.SetBlock(end);
            return result;
        }

        // A STRUCT SAYS WHAT ITS OWN ToString SAYS, and its type's name when
        // it declared none -- which is what object.ToString answers for
        // everything else here. `"at " + point` is ordinary C# and was
        // refused outright; a boxed struct already reached the struct's
        // ToString, and an unboxed one has to reach the same one.
        //
        // The call is direct because a struct has no vtable to dispatch
        // through, and the register holding a struct holds its address, which
        // is what the method wants for `this`.
        if (type.Symbol is { Kind: TypeKind.Struct } shape && !type.IsNullableValue)
        {
            MethodSymbol? own = shape.FindMethods("ToString")
                                     .FirstOrDefault(m => !m.Static && m.Params.Count == 0);

            if (own is null)
            {
                return _e.Address(InternString(shape.Name));
            }

            // Through CallDirect: a shared struct's is handed its context.
            HintStruct(own, type);
            return CallDirect(own, IrTypes.Word, new List<Operand> { R(v) })!;
        }

        if (!type.IsInteger && type.Prim != Prim.Bool && !type.IsFloat
            && type.Symbol is not { Kind: TypeKind.Enum })
        {
            // AN ARRAY SAYS WHAT IT IS, which is the whole of what
            // object.ToString has to say about one: .NET prints
            // `System.Byte[]`, and a record with an array member prints that
            // in the ToString the compiler writes for it. Nothing on the heap
            // here carries a name for an array and nothing has to -- the type
            // is known where the join is written.
            if (type.IsArray && type.Element is Type element)
            {
                string spelt = RuntimeName(element);

                for (int i = 0; i < Math.Max(1, type.ArrayRank); i++)
                {
                    spelt += "[]";
                }
                return _e.Address(InternString(spelt));
            }

            return Fail(at, $"'{type}' cannot be joined to a string" + (!Switches.TraceJoin ? "" : " in " + _f.Name + " prim=" + type.Prim + " sym=" + type.Symbol?.Name + " param=" + type.ParamName + " nullable=" + type.Nullable));
        }

        // AN ENUM IS ITS MEMBER'S NAME, which .NET reads out of the type's
        // metadata and this reads out of the table the code generator wrote
        // for it -- see Lowering.Enum.cs. Before the integer arm, because an
        // enum IS an integer here and would otherwise print as one, which is
        // exactly how `"x " + Colour.Green` came to say "x 5".
        if (type.Symbol is { Kind: TypeKind.Enum } named && EnumText(at, v, named) is VReg text)
        {
            return text;
        }

        // A CHAR CONTRIBUTES ITS CHARACTER, NOT ITS CODE. `"x" + c` is "xb" in
        // C#, not "x98": char is an integer type here, so without this it would
        // take the number path and render the code point as digits.
        bool asChar = type.Prim == Prim.Char;
        bool asBool = type.Prim == Prim.Bool;
        bool asReal = type.IsFloat;

        // AN UNSIGNED SIXTY-FOUR-BIT NUMBER IS NOT A SIGNED ONE. Everything
        // narrower fits in a long with its value intact, so the signed
        // formatter is exact for it; a ulong with its top bit set does not,
        // and reads as negative. Falls back where no library provides the
        // unsigned formatter, which is what a freestanding build with its own
        // minimal String does.
        bool asUnsigned = type.Prim is Prim.U64
                       || (type.Prim is Prim.NUInt && _t.WordSize == 8);
        string method = asChar ? FromCharMethod
                      : asBool ? Prelude.FromBoolMethod
                      : asReal && type.Prim == Prim.F32 && HasStringMethod(Prelude.FromSingleMethod) ? Prelude.FromSingleMethod
                      : asReal ? Prelude.FromDoubleMethod
                      : asUnsigned && HasStringMethod(Prelude.FromUIntMethod) ? Prelude.FromUIntMethod
                      : Prelude.FromIntMethod;
        string because = asChar ? "joining a char to a string"
                       : asBool ? "joining a bool to a string"
                       : asReal ? "joining a floating-point number to a string"
                       : "joining a number to a string";
        MethodSymbol? render = StringMethod(at, method, 1, because);
        if (render is null)
        {
            return v;
        }
        VReg arg = Convert(at, v, type, render.Params[0].Type);
        return _e.Call(CallLabel(render), IrTypes.Word, R(arg))!;
    }

    /// <summary>A string, or the empty string when it is null.</summary>
    private VReg OrEmpty(VReg v)
    {
        VReg result = _f.NewReg(IrTypes.Word, "oes");
        Block none = _f.NewBlock("oesnone");
        Block end = _f.NewBlock("oesend");

        _e.CopyTo(result, R(v));
        _e.Branch(v, end, none);
        _e.SetBlock(none);
        _e.CopyTo(result, R(_e.Address(InternString(""))));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>
    /// What an object's ToString says, through the shared slot; null renders
    /// as "". `narrow` is the type the object is known to be, when it is
    /// (NarrowSymbol): the call names its descriptor rather than object's,
    /// so the ToStrings that can answer are that type's and its subclasses'
    /// rather than every one in the program -- and a sealed class's is
    /// called directly. A class is never a string, so is not asked whether
    /// it is one.
    /// </summary>
    private VReg ObjectString(VReg obj, TypeSymbol? narrow = null)
    {
        narrow = NarrowSymbol(narrow);
        VReg result = _f.NewReg(IrTypes.Word, "ts");
        Block some = _f.NewBlock("tssome");
        Block none = _f.NewBlock("tsnone");
        Block call = _f.NewBlock("tscall");
        Block end = _f.NewBlock("tsend");
        _e.Branch(obj, some, none);
        _e.SetBlock(some);
        VReg vt = _e.Load(IrTypes.Word, obj, 0);

        if (narrow is { Kind: TypeKind.Class })
        {
            _e.Jump(call);
        }
        else
        {
            // A STRING HELD AS AN OBJECT IS ITS OWN ToString, which is what .NET
            // says and what this has to say too: a string has no vtable at all --
            // its first word points at the descriptor every string shares, and
            // the slot behind that is somebody else's data. Reading it and calling
            // through it is how `object b = "hi"; "b " + b` crashed.
            Block text = _f.NewBlock("tstext");
            VReg flags = Numbered(_e, _e.Load(IrType.I32, vt, AtAnchor(DescFlags)));
            _e.Branch(_e.Binary(Opcode.And, flags, 2), text, call);
            _e.SetBlock(text);
            _e.CopyTo(result, R(obj));
            _e.Jump(end);
        }

        _e.SetBlock(call);
        // Declared on object: every type's ToString slot (Escape.IndirectTargets),
        // unless the type it is narrowed to says whose.
        VReg said = AskSlot(_e, obj, vt, _b.ToStringSlot, narrow, IrTypes.Word, R(obj));
        _e.CopyTo(result, R(said));
        _e.Jump(end);
        _e.SetBlock(none);
        _e.CopyTo(result, R(_e.Address(InternString(""))));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }
}
