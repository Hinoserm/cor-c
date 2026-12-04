#nullable enable
using Corsac.Lang.Ir;

namespace Corsac.Lang.Lower;

using Block = Corsac.Lang.Ir.Block;
using AstBlock = Corsac.Lang.Block;

public sealed partial class Lowering
{
    private static bool UsesVirtualDispatch(MethodSymbol m)
        => m.VtableSlot >= 0 && !m.Static && m.Owner.Kind != TypeKind.Struct;

    /// <summary>
    /// A STRUCT RETURNED THROUGH ITS CALLER'S STORAGE, as .NET's return buffer:
    /// a method returning a struct held in line takes, after its own
    /// parameters, the address it writes its result to, and answers that
    /// address. The caller hands it a slot of its own frame (ResultBuffer), so
    /// a struct a call makes is no allocation at all. Not a method C calls or
    /// that calls C, nor an async one whose result goes into a Task -- but an
    /// `async ValueTask` one is, as every other method returning the struct
    /// is (an interface's or a delegate's Invoke it implements among them).
    /// </summary>
    private bool Buffered(MethodSymbol m)
        => IsStructValue(m.Returns) && StructOf(m.Returns).HeldInline && (!m.Async || IsValueTaskType(m.Returns)) && !m.IsCtor && !m.RefReturn
        && NativeImportOf(m) is null && !CalledByC(m) && m.Decl is not { File: "<prelude>" };

    /// <summary>
    /// Where a call's struct result is written: a slot of this frame, one per
    /// call site -- or, in an iterator's or an async method's body, whose frame
    /// does not outlast a suspension, a block of the heap. An `async
    /// ValueTask` body's slot is a field of its machine (AsyncTransform), which
    /// does: awaiting a ValueTask, or anything whose awaiter is a struct, makes
    /// nothing there.
    /// </summary>
    private VReg ResultBuffer(Node at, Type type)
    {
        TypeSymbol shape = StructOf(type);
        int size = Math.Max(4, shape.InstanceSize);
        if (_stateMachine is not null && _valueShape is null)
        {
            VReg made = Allocate(at, size);
            _heapStructs.Add(made);
            return made;
        }
        FrameSlot slot = _f.NewSlot(size, Math.Min(_t.Align64, Math.Max(4, shape.InlineAlign)), "result");
        return RegOf(new SlotOperand(slot));
    }

    /// <summary>
    /// A result buffer of the heap, written by its callee with no card marks:
    /// its references' cards marked after the call, for a collection that
    /// may have made the block old under the call.
    /// </summary>
    private void MarkBuffer(VReg buffer, Type type)
    {
        if (!_heapStructs.Contains(buffer)) return;
        foreach ((int at, Type field) in TracedFields(StructOf(type), 0))
        {
            if (MayHoldReference(field)) CardMarkAt(R(buffer), at);
        }
    }

    /// <summary>
    /// What a method answers in a register: its value's, or for one that
    /// returns by reference (MethodSymbol.RefReturn) the address of the
    /// variable, a word whatever the variable holds.
    /// </summary>
    private static IrType ReturnIr(MethodSymbol m) => m.RefReturn ? IrTypes.Word : IrTypes.Of(m.Returns);

    /// <summary>
    /// The method a call returns a variable of, or null (ReturnIr). A
    /// delegate's call -- a ref-returning local function's -- is its Invoke's,
    /// and EmitCall calls that through the interface slot, answering the
    /// address the closure's Invoke returned.
    /// </summary>
    private MethodSymbol? RefCallee(CallExpr call)
        => _b.Invocations.TryGetValue(call, out MethodSymbol? invoke)
           ? invoke.RefReturn ? invoke : null
           : _b.Calls.TryGetValue(call, out MethodSymbol? m) && m.RefReturn ? m : null;

    /// <summary>
    /// The variable a ref-returning call answers: the call made, and its
    /// address the place -- a struct's the address of its bytes, as a
    /// by-reference parameter's is.
    /// </summary>
    private MemPlace RefCallPlace(CallExpr call, MethodSymbol m)
        => new(R(EmitCall(call)), 0, m.Returns, false, IsStructValue(m.Returns));

    /// <summary>
    /// The context of `owner`'s instantiation this code runs in, where it has
    /// one: its own `this` in an instance method or a context static of the
    /// class or of one derived from it; in a closure, the context or the
    /// instance it captured. Null anywhere else.
    /// </summary>
    private VReg? ContextHere(TypeSymbol owner)
    {
        static bool Derives(TypeSymbol? t, TypeSymbol owner)
        {
            for (; t is not null; t = t.Base) if (ReferenceEquals(t, owner)) return true;
            return false;
        }
        // A shared struct member's own context (StructContext).
        if (_structContext is not null && _method is not null && ReferenceEquals(_method.Owner, owner)) return _structContext;
        if (_this is null || _method is null || !HasThis(_method)) return null;
        if (Derives(_method.Owner, owner)) return _this;
        // A struct's `$this` in a closure is a copy of the struct, no context.
        foreach (FieldSymbol f in _method.Owner.Fields)
            if ((f.Name == "$context" || f.Name == "$this" && owner.Kind != TypeKind.Struct) && !f.Static && Derives((f.ContextOf ?? f.Type).Symbol, owner))
                return _e.Load(IrTypes.Word, _this, f.Offset);
        return null;
    }

    /// <summary>Entry `slot` of `self`'s type context at `owner`'s depth; 0 where the table is shorter (another unit's).</summary>
    private VReg ContextEntryOrZero(VReg self, TypeSymbol owner, int slot)
    {
        int w = _t.WordSize;
        VReg vt = _e.Load(IrTypes.Word, self, 0);
        VReg context = ReadRef(_e, vt, AtAnchor(DescTypeContext), DataField.Same, nullable: true);
        VReg table = ReadRef(_e, context, (long)ContextDepth(owner) * DescriptorLayout.WordBytes, DataField.Same, nullable: true);
        VReg count = Numbered(_e, ReadTableCount(_e, table));
        VReg result = _f.NewReg(IrTypes.Word, "ctxentry");
        Block read = _f.NewBlock("ctxread"), end = _f.NewBlock("ctxend");
        _e.CopyTo(result, Imm(0, IrTypes.Word));
        _e.Branch(_e.Binary(Opcode.LtU, Imm(slot, IrTypes.Word), R(count), IrType.I32), read, end);
        _e.SetBlock(read);
        _e.CopyTo(result, R(ReadRef(_e, table, (long)(slot + 1) * DescriptorLayout.WordBytes, DataField.Identity, nullable: true)));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>`entry` where it is not 0, else the address of `own`.</summary>
    private VReg EntryOr(VReg entry, string own)
    {
        VReg result = _f.NewReg(IrTypes.Word, "entryor");
        Block mine = _f.NewBlock("entryown"), end = _f.NewBlock("entryend");
        _e.CopyTo(result, R(entry));
        _e.Branch(entry, end, mine);
        _e.SetBlock(mine);
        _e.CopyTo(result, R(_e.Address(own)));
        _e.Jump(end);
        _e.SetBlock(end);
        return result;
    }

    /// <summary>
    /// The static type of what a shared struct's member is called on (or
    /// made as), with the words it holds (Type.UseArgs), for CallDirect to
    /// find its context by (StructContextEntry); for that member only.
    /// </summary>
    private (MethodSymbol Method, Type Receiver)? _structReceiver;

    /// <summary>A shared struct's static called through its type's name, whose arguments CallDirect does not know (EmitCall).</summary>
    private MethodSymbol? _structQualified;

    /// <summary>Notes what `m` is called on, where `m` is a shared struct's member.</summary>
    private void HintStruct(MethodSymbol m, Type? on)
    {
        if (on is not null && m.Owner.Kind == TypeKind.Struct && on.UseArgs is { Count: > 0 }) _structReceiver = (m, on);
    }

    /// <summary>
    /// The context entry this shared code's type context holds for a shared
    /// struct over its parameters (Binder.NoteStructContext): the struct
    /// spelt over them, marked "context"; null where it holds none.
    /// </summary>
    private VReg? StructContextEntry(MethodSymbol canonical, Type held)
        => StructContext(canonical) ? StructContextOf(held) : null;

    /// <summary>
    /// The token of a shared struct a shared method copy holds over its own
    /// hidden arguments, from its dictionary (Binder.NoteStructContext): the
    /// struct spelt over the copy's parameters, marked "context"; null where
    /// it holds none, or was handed no dictionary.
    /// </summary>
    private VReg? CopyStructContext(Type held)
    {
        if (_needDictionary is null || _method?.Decl is not MethodDecl { CopyNeeds: { } needs, CopyParams: { } own }
            || Binder.SpellHidden(held.AsNonNullable(), own, 0) is not TypeRef face)
            return null;
        face.MadeFor = "context";
        string key = Monomorphiser.NeedKey(face);
        int at = needs.FindIndex(n => Monomorphiser.NeedKey(n) == key);
        return at < 0 ? null : NeedEntry(at);
    }

    /// <summary>The token of a shared struct held over this code's parameters, from its type context (StructContextEntry); null where it has none.</summary>
    private VReg? StructContextOf(Type held)
    {
        if (_method?.Owner is not { } home) return null;
        VReg? self = ContextSelf;
        // IN A LAMBDA, its class's: the context or the instance its closure holds.
        if (!SharedContext(home) && _this is not null)
        {
            FieldSymbol? holder = home.Fields.FirstOrDefault(f => f.Name is "$context" or "$this" && !f.Static
                && (f.ContextOf ?? f.Type).Symbol is { } of && SharedContext(of) && (f.Name == "$context" || of.Kind == TypeKind.Class));
            if (holder is null) return null;
            home = (holder.ContextOf ?? holder.Type).Symbol!;
            self = _e.Load(IrTypes.Word, _this, holder.Offset);
        }
        if (self is null || !SharedContext(home)
            || home.Decl is not { CanonMadeWritten: { } written, TemplateParams: { } ps, TemplateArgs.Count: int parameters }
            || Binder.FaceOverParams(held.AsNonNullable(), ps, home.Key) is not TypeRef face)
            return null;
        face.MadeFor = "context";
        string key = Monomorphiser.EntryKey(face);
        int at = written.FindIndex(w => Monomorphiser.EntryKey(w) == key);
        return at < 0 ? null : ContextEntryOrZero(self, home, 2 * parameters + at);
    }

    /// <summary>A direct call by label; the callee is marked reachable.</summary>
    private VReg? CallDirect(MethodSymbol m, IrType returns, List<Operand> args)
    {
        // ANOTHER INSTANTIATION'S, CALLED FROM SHARED CODE (StaticWord): the
        // function its entry gives, called with the declared arguments alone
        // -- that instantiation's code is its own, handed no context -- and
        // where the entry gives none, this one, as it is called otherwise.
        if (_pendingStatic is { } through && ReferenceEquals(through.Method, m))
        {
            _pendingStatic = null;
            if (EntryCallable(m))
            {
                // Its type touched first, as a call of a static touches it.
                VReg word = StaticWord(through.Entry, through.Place, through.Touch);
                VReg? result = returns == IrType.Void ? null : _f.NewReg(returns, "staticcall");
                // A NUMBER where the result is one, as CallMethod marks a
                // direct call's (NeverAddress): on both ways and the join.
                bool number = result is not null && !m.RefReturn && NeverAddress(m.Returns);
                if (number) result!.Number = true;
                Block via = _f.NewBlock("staticvia"), mine = _f.NewBlock("staticmine"), end = _f.NewBlock("staticend");
                _e.Branch(word, via, mine);
                _e.SetBlock(via);
                VReg? viaResult = _e.CallIndirect(R(word), returns, args.ToArray(), StaticTableCall.Marker);
                if (ByValueOperands(m, args.Count) is ulong viaByValue and not 0) _e.Block.Instrs[^1].PassedByValue = viaByValue;
                if (number) _e.Block.Instrs[^1].Number = true;
                if (result is not null) _e.CopyTo(result, R(viaResult!));
                _e.Jump(end);
                _e.SetBlock(mine);
                TouchType(m.Owner);
                VReg? ownResult = CallDirect(m, returns, args);
                if (number) for (int k = _e.Block.Instrs.Count - 1; k >= 0; k--) if (_e.Block.Instrs[k].Dest == ownResult) { _e.Block.Instrs[k].Number = true; break; }
                if (result is not null) _e.CopyTo(result, R(ownResult!));
                _e.Jump(end);
                _e.SetBlock(end);
                return result;
            }
        }
        Require(m);
        ulong byValue = ByValueOperands(m, args.Count);
        VReg? buffer = Buffered(m) ? ResultHome(m) ?? ResultBuffer(_decl ?? (Node)new MethodDecl { Name = m.Name, Line = 0, Col = 0 }, m.Returns) : null;
        if (buffer is not null) args = new List<Operand>(args) { R(buffer) };
        // A SHARED METHOD COPY'S HIDDEN TYPE ARGUMENTS, after the buffer as
        // its parameters have them (EmitMethod): what the call found for
        // them (EmitCall), and 0 -- the copy over object's answers -- from
        // any call that found nothing.
        int hidden = Monomorphiser.SharedMethodCopy(m.Name);
        if (hidden > 0)
        {
            List<Operand>? given = _pendingTypeArgs is { } pending && ReferenceEquals(pending.Method, m) ? pending.Args : null;
            _pendingTypeArgs = null;
            args = new List<Operand>(args);
            // The type arguments, then the dictionary (HiddenTypeArguments).
            for (int i = 0; i < hidden + 1; i++)
            {
                args.Add(given is not null && i < given.Count ? given[i] : Imm(0, IrTypes.Word));
            }
        }
        // THE PROGRAM'S OWN SOURCE CALLING INTO THE COLLECTOR -- asking its
        // heap where a block is, collecting -- means it has one, whatever its
        // allocations need (Escape). Reading a counter (a getter) does not.
        if (_f is { FromLibrary: false } && m.Owner.Name is "Gc" or "HeapChunks" or "GcLock" or "GcRoots" or "GcThreads"
            && !m.Name.StartsWith("get_", StringComparison.Ordinal))
            _m.CallsCollector = true;
        // A CONTEXT STATIC (ContextStatic): its body, handed the context of
        // the instantiation called -- its token, for one named by its own
        // arguments; from shared code, the context this code has (ContextHere),
        // which the caller's own instantiation's is.
        string label = CallLabel(m);
        (MethodSymbol Method, VReg Context)? read = _pendingContext is { } p && ReferenceEquals(p.Method, m) ? p : null;
        _pendingContext = null;
        Type? held = _structReceiver is { } hint && ReferenceEquals(hint.Method, m) ? hint.Receiver : null;
        _structReceiver = null;
        bool qualified = _structQualified is { } named && ReferenceEquals(named, m);
        _structQualified = null;
        if (Canonical(m) is var canonical && TakesContext(canonical))
        {
            // An entry read from this code's context or dictionary first: a
            // shared method copy names the class over object, which is not
            // what its caller's type argument was.
            Operand context = read is { } entry ? R(EntryOr(entry.Context, ContextToken(m.Owner.Decl?.Canon is not null ? m.Owner : canonical.Owner)))
                // A SHARED METHOD COPY'S over its hidden arguments: its dictionary's entry.
                : held is not null && StructContext(canonical) && CopyStructContext(held) is VReg copyHeld
                    ? R(EntryOr(copyHeld, ContextToken(m.Owner.Decl?.Canon is not null ? m.Owner : canonical.Owner)))
                // A COPY SHARING ITS CODE spelt over this shared code's words
                // and others (KeyValuePair<T, string> in a Holder<T>): its
                // instantiation's, from this code's type context.
                : held is not null && StructContext(canonical) && m.Owner.Decl?.Canon is not null && StructContextOf(held) is VReg sharerHeld
                    ? R(EntryOr(sharerHeld, ContextToken(m.Owner)))
                : m.Owner.Decl?.Canon is not null ? R(_e.Address(ContextToken(m.Owner)))
                // A SHARED STRUCT THIS SHARED CODE HOLDS OVER ITS PARAMETERS --
                // another's, or its own over them otherwise (Pair<B, A> in
                // Pair's) -- its instantiation's token, from this code's type
                // context; the canonical copy's where that holds none.
                : held is not null && StructContext(canonical) && !Binder.OwnUse(held, canonical.Owner)
                    ? StructContextEntry(canonical, held) is VReg entryHeld ? R(EntryOr(entryHeld, ContextToken(canonical.Owner))) : R(_e.Address(ContextToken(canonical.Owner)))
                // A STATIC OF IT NAMED BY ITS TYPE (`Pair<B, A>.Make()`), whose
                // arguments nothing here reads: the canonical copy's, never this
                // code's own instantiation, which may not be the one named.
                : qualified && StructContext(canonical) ? R(_e.Address(ContextToken(canonical.Owner)))
                : ContextHere(canonical.Owner) is { } here ? R(here)
                : R(_e.Address(ContextToken(canonical.Owner)));
            args = new List<Operand>(args);
            args.Insert(0, context);
            byValue <<= 1;
            label = BodyLabel(canonical);
        }
        label = InsideLabel(m, label);
        string called = label;
        Operand[] passed = args.ToArray();
        // One that calls a plain native runs on the thread's own state
        // (BindResult.PackedNatives), given back around it.
        VReg? made = _b.PackedNatives.Contains(m) ? OnOwnState(() => _e.Call(called, returns, passed)) : _e.Call(called, returns, passed);
        if (byValue != 0 && !_b.PackedNatives.Contains(m) && !called.StartsWith(NativeCall.Prefix, StringComparison.Ordinal))
            _e.Block.Instrs[^1].PassedByValue = byValue;
        // A CALL THAT NEVER COMES BACK ENDS ITS BLOCK: a method proved never
        // to return (Binder.CallNeverReturns) -- ThrowHelper's, which only
        // throw, Environment.Exit, whose calls end in a loop round exit(2) --
        // is followed by nothing. Left to fall through, the path past it
        // joined the code after, every value live there was live across the
        // call, and the register allocator moved a loop's index and sum out
        // of the registers a call clobbers, into ones it saves or onto the
        // stack, for a throw that never returns to use them -- List's indexer
        // inlined into a loop spilled its counter in every lap.
        //
        // PROVED, NOT DECLARED: [DoesNotReturn] informs C#'s null analysis
        // and nothing else, and a method marked with it that does return
        // returns to code that goes on (it ended the program here once).
        // And IN CODE ANOTHER UNIT MAY COMPILE TOO, by the callee's text
        // alone, which every unit reads alike: a generic copy the link keeps
        // one of (Function.Coalescible), and what is not exported -- a
        // lambda's body, an async method's MoveNext -- which a copy's
        // certificate takes in with it (DefinitionSemantics). The library
        // proves more of its own methods than a program compiled against its
        // declarations can, and two copies of List<int>'s indexer that
        // differed were refused.
        if (returns == IrType.Void && buffer is null && _b.NeverReturns?.Invoke(m, _f.Coalescible || !_f.Exported) == true)
        {
            _e.Emit(Opcode.Trap, null);
            _e.Unreachable();
            _e.SetBlock(_f.NewBlock("afternoreturn"));
        }
        if (buffer is not null) MarkBuffer(buffer, m.Returns);
        // A struct a method of source returns other than through a buffer is
        // made for this caller.
        if (!Buffered(m) && !m.RefReturn && IsStructValue(m.Returns) && m.Decl is { File: not "<prelude>" }) _e.Block.Instrs[^1].Field = Instr.FreshStruct;
        return made;
    }

    /// <summary>
    /// The operands of a direct call to `m`, `given` of them, that are structs
    /// passed by value, and a struct method's receiver (Instr.PassedByValue):
    /// what the callee reads or copies and never keeps, whichever image's it
    /// is -- an iterator or an async method too, whose machine keeps copies
    /// (MachineArgument, MachineReceiver). None where the operands are not
    /// the receiver and the parameters one for one, nor for a method that
    /// answers by reference, which may answer a place inside its receiver;
    /// nor an `in` parameter, which is the caller's own variable, not a copy.
    /// </summary>
    private static ulong ByValueOperands(MethodSymbol m, int given)
    {
        int first = m.Static ? 0 : 1;
        if (m.RefReturn || given != first + m.Params.Count || given > 63) return 0;
        ulong mask = !m.Static && m.Owner.Kind == TypeKind.Struct ? 1UL : 0;
        for (int k = 0; k < m.Params.Count; k++)
            if (!m.Params[k].ByRef && !m.Params[k].ReadOnly && IsStructValue(m.Params[k].Type)) mask |= 1UL << (first + k);
        return mask;
    }

    /// <summary>Whether a type is, extends or implements another.</summary>
    private static bool Derives(TypeSymbol type, TypeSymbol of)
    {
        for (TypeSymbol? at = type; at is not null; at = at.Base)
        {
            if (at == of) return true;
            List<TypeSymbol> faces = new();
            foreach (TypeSymbol face in at.Interfaces) AddInterfaceClosure(face, faces);
            if (faces.Contains(of)) return true;
        }
        return false;
    }

    /// <summary>
    /// A call on a receiver: virtual through the vtable when the method is,
    /// direct otherwise. The receiver, when there is one, is args[0].
    /// </summary>
    private VReg? CallMethod(MethodSymbol m, VReg? receiver, List<Operand> args, bool viaBase = false, TypeSymbol? through = null)
    {
        VReg? answered = CallMethodCore(m, receiver, args, viaBase, through);
        // WHAT IT ANSWERS IS A NUMBER where its declared result is one
        // (NeverAddress), whatever any override's summary hands back: an
        // int on a 32-bit target is a word, as an address is, and a box's
        // GetHashCode() reached through every override's carried 1316's
        // items out of Work in the sum it answered (Instr.Number).
        if (answered is not null && !m.RefReturn && NeverAddress(m.Returns))
        {
            for (int k = _e.Block.Instrs.Count - 1; k >= 0; k--)
            {
                Instr made = _e.Block.Instrs[k];
                if (made.Dest != answered) continue;
                if (made.Op is Opcode.Call or Opcode.CallIndirect) made.Number = true;
                break;
            }
        }
        return answered;
    }

    private VReg? CallMethodCore(MethodSymbol m, VReg? receiver, List<Operand> args, bool viaBase, TypeSymbol? through)
    {
        IrType returns = ReturnIr(m);

        // EVERY CALL INTO A TYPE TOUCHES IT (Lowering.StaticInit), whichever
        // path made it: a static property's getter or setter, a compound
        // assignment through one, a struct's accessor. They are static
        // methods like any other, about to read what the initialisers set;
        // `static Cursor Default { get { return _default; } }` answered null
        // until something else had touched Cursors. EmitCall has already
        // asked for an ordinary call, before its arguments, and the optimiser
        // folds the repeat.
        // Not one called through a table (CallDirect's StaticWord), which
        // touches the type its word is for, and this one only where the
        // table holds none.
        if ((m.Static || m.Owner.Kind == TypeKind.Struct) && !(_pendingStatic is { } viaTable && ReferenceEquals(viaTable.Method, m)))
        {
            TouchType(m.Owner);
        }

        // A SEALED CLASS'S SLOT HOLDS ONE METHOD, so a call through a receiver
        // whose type is one is a direct call to it (SealedImplementation):
        // `xs[i].Area()` on a sealed Sq read the vtable and called through it
        // in every lap, where a direct call can be inlined. The receiver is
        // still read first, as any call on a reference is, so null still
        // throws at the call.
        if (UsesVirtualDispatch(m) && !viaBase && receiver is not null
            && SealedImplementation(through ?? m.Owner, m) is MethodSymbol sealedTarget)
        {
            if (!ReferenceEquals(receiver, _this)) _e.Load(IrTypes.Word, receiver, 0);
            return CallDirect(sealedTarget, returns, args);
        }

        if (UsesVirtualDispatch(m) && !viaBase && receiver is not null)
        {
            if (m.VtableSlot == _b.ToStringSlot && m.Params.Count == 0)
            {
                // ObjectString recognizes strings, whose descriptor has no
                // callable vtable. Unlike concatenation, an explicit instance
                // call on null must still fault: retain the original read.
                // Narrowed to what the receiver is known to be: the type the
                // call was made through, when it is one with this ToString,
                // else the class that declared the one called.
                _e.Load(IrTypes.Word, receiver, 0);
                return ObjectString(receiver, through is not null && (through.Kind == TypeKind.Interface || Derives(through, m.Owner)) ? through
                    : m.Owner.Name == "object" ? null : m.Owner);
            }
            VReg vt = _e.Load(IrTypes.Word, receiver, 0);
            SlotCalled(m.VtableSlot);
            VReg fn = ReadSlot(_e, vt, m.VtableSlot);
            VReg? buffer = Buffered(m) ? ResultHome(m) ?? ResultBuffer(_decl ?? (Node)new MethodDecl { Name = m.Name, Line = 0, Col = 0 }, m.Returns) : null;
            if (buffer is not null) args = new List<Operand>(args) { R(buffer) };
            VReg? called = _e.CallIndirect(R(fn), returns, args);
            // THE RECEIVER'S OWN TYPE when it is narrower than the method's:
            // what can answer `walker.Dispose()` on an IEnumerator<int> is an
            // enumerator, not every IDisposable in the program -- a
            // TextWriter's Dispose among the targets let every foreach's
            // sequence go (Escape.IndirectTargets reads this).
            _e.Block.Instrs[^1].DispatchType = DispatchName(through is not null && through != m.Owner && Derives(through, m.Owner) ? through : m.Owner);
            if (buffer is not null) MarkBuffer(buffer, m.Returns);
            // Whatever implementation answers, a struct it returns other than
            // through a buffer is a copy made for this caller.
            if (!Buffered(m) && !m.RefReturn && IsStructValue(m.Returns)) _e.Block.Instrs[^1].Field = Instr.FreshStruct;
            // NOT ONE THAT RETURNS BY REFERENCE: what it answers is an address
            // its closure's captures may reach -- an element of an array it
            // holds -- so the closure is not merely run by the call, and the
            // escape pass asks the overrides instead (Escape, DelegateInvoke).
            else if (m.Name == "Invoke" && m.Owner.Kind == TypeKind.Interface && !m.RefReturn) _e.Block.Instrs[^1].Field = Instr.DelegateInvoke;
            return called;
        }

        // A CALL ON NULL THROWS AT THE CALL, as C#'s callvirt has it, whether
        // or not the method then reads `this`: the receiver's first word is
        // read, and on a null one that read is the NullReferenceException
        // (Runtime.NullFault). Not on `this`, which is never null, nor on a
        // base call, nor on a struct, whose receiver is an address of storage.
        if (receiver is not null && !m.Static && !viaBase && m.Owner.Kind != TypeKind.Struct
            && !ReferenceEquals(receiver, _this))
        {
            _e.Load(IrTypes.Word, receiver, 0);
        }

        return CallDirect(m, returns, args);
    }

    /// <summary>
    /// The method a sealed class (or its nearest ancestor) puts in `m`'s slot,
    /// when the receiver's type is that class: a class method of source, not
    /// a generic virtual, not object's own Equals, GetHashCode, ToString or CompareTo
    /// (whose stubs are made per unit, SealedTarget), and not a shared generic
    /// copy's, whose hidden type arguments a virtual call does not pass. What
    /// is decided here is decided from declarations alone, alike in every unit.
    /// </summary>
    private MethodSymbol? SealedImplementation(TypeSymbol? t, MethodSymbol m)
    {
        if (t is not { Kind: TypeKind.Class, Decl: TypeDecl d } || !d.Mods.HasFlag(Mods.Sealed) || t.Structural || SharedCopy(t)
            || m.Owner.Kind != TypeKind.Class || m.GenericVirtual || m.VtableSlot < 0
            || m.VtableSlot == _b.ToStringSlot || m.VtableSlot == _b.EqualsSlot || m.VtableSlot == _b.HashSlot || m.VtableSlot == _b.CompareSlot
            || (t != m.Owner && !Derives(t, m.Owner)))
            return null;
        for (TypeSymbol? s = t; s is not null; s = s.Base)
        {
            if (s.Methods.FirstOrDefault(x => x.VtableSlot == m.VtableSlot && !x.Static) is not MethodSymbol own) continue;
            return own is { Abstract: false, Decl: not null, GenericVirtual: false } && own.Owner.Kind == TypeKind.Class
                && !SharedCopy(own.Owner) && Monomorphiser.SharedMethodCopy(own.Name) == 0 ? own : null;
        }
        return null;
    }

    private VReg CallAccessor(MethodSymbol accessor, bool self, Expr? target, VReg? receiver = null, VReg? value = null)
    {
        List<Operand> args = new();
        VReg? recv = null;

        if (!accessor.Static)
        {
            recv = receiver ?? (self ? _this : target is not null ? Eval(target) : null);
            if (recv is null)
            {
                return Fail(target ?? (Node)_decl!, "this accessor has no receiver");
            }
            args.Add(R(recv));
        }

        if (value is not null)
        {
            args.Add(R(value));
        }

        // base.Prop must reach the base implementation directly, the same as
        // a base.Method() call in EmitCall -- otherwise an override that
        // reads/writes base.Prop calls back into itself through the vtable.
        bool viaBase = target is BaseExpr;
        if (target is not null) HintStruct(accessor, _b.TypeOf(target));
        VReg? r = CallMethod(accessor, recv, args, viaBase);
        return r ?? _e.Const(0, IrTypes.Word);
    }

    /// <summary>
    /// OBJECT'S MEMBERS ON A STRUCT THAT DECLARES NONE are ValueType's, asked
    /// of the boxed value: its descriptor's slots compare, hash and name it by
    /// its fields, as .NET boxes a struct to call an inherited Equals.
    /// </summary>
    private VReg BoxedForObject(MethodSymbol target, Expr on, VReg receiver)
    {
        if (target.Owner.Name == "object" && !target.Static && _b.TypeOf(on) is { } of
            && of.Symbol is { Kind: TypeKind.Struct } && !of.IsNullableValue && !of.IsPointer && !of.IsArray)
        {
            return BoxValue(on, receiver, of);
        }
        return receiver;
    }

    private VReg EmitInstanceCall(MethodSymbol target, Expr on, List<Expr> argExprs, Expr? extra = null)
    {
        VReg receiver = BoxedForObject(target, on, Eval(on));
        List<Operand> args = new() { R(receiver) };
        for (int i = 0; i < argExprs.Count; i++)
        {
            args.Add(R(EvalAs(argExprs[i], target.Params[i])));
        }
        if (extra is not null)
        {
            ParamSymbol p = target.Params[argExprs.Count];
            args.Add(R(EvalAs(extra, p)));
        }
        bool viaBase = on is BaseExpr;
        HintStruct(target, _b.TypeOf(on));
        return CallMethod(target, receiver, args, viaBase) ?? _e.Const(0, IrTypes.Word);
    }

    /// <summary>
    /// ARRAY.RESIZE OF A VARIABLE OR A FIELD, as .NET defines it: nothing for
    /// an array of that size already, else a new array, the old one's
    /// elements copied in, and an assignment over the caller's variable --
    /// made here an assignment the lowering sees as one, the variable's or
    /// field's new value an ordinary store the lifetime rules read as any
    /// other: an owned field's old value freed where the new one is stored
    /// (Escape, ApplyOwnedFields). Written through the `ref`, the store was
    /// nobody's field's, and every array a buffer outgrew was the
    /// collector's -- 131,000 mmaps and munmaps in sshd's packet path. A FLAT
    /// ELEMENT'S array (a number, bool, char or enum) is resized right here
    /// (below); any other's goes through a frame word the library's Resize
    /// is handed, and comes back by the same store. The variable's place is
    /// taken first, then the size, then its value, in the order the call
    /// reads them.
    /// </summary>
    private VReg? ResizeInPlace(CallExpr call, MethodSymbol target)
    {
        // Array.Resize<T>(ref T[], int) by its shape: a copy of the generic
        // method is named for its arguments (Resize$byte$76), not Resize.
        if (!target.Static || target.Name != "Resize" && !target.Name.StartsWith("Resize$", StringComparison.Ordinal)
            || target.Owner.Name != "Array" || call.Args.Count != 2
            || call.Args[0] is not RefArgExpr { IsOut: false, Name: null, Declare: null } referred
            || target.Params.Count != 2 || !target.Params[0].ByRef || target.Params[0].Type is not { IsArray: true }
            || target.Params[1].Type.Prim != Prim.I32) return null;
        Place? place = PlaceOf(referred.Target);
        if (place is null) return null;
        VReg size = EvalAs(call.Args[1], target.Params[1].Type);
        VReg old = LoadPlace(place);
        // A FLAT ELEMENT'S ARRAY -- numbers, no reference, no struct, no type
        // parameter -- RESIZED HERE, as the library's Resize does it: a new
        // array of the size, the old one's first elements copied in, the new
        // one stored. The old is only read and the new is fresh, which the
        // lifetime rules see -- through the library's call they saw the old
        // array leave by the place's address, and a payload's buffer grown in
        // a loop was never given back (the sshd case). A size below zero is
        // the library's to refuse, as .NET's.
        if (target.Params[0].Type.Element is { } element && FlatElement(element) && target.Params[0].Type.ArrayRank == 1)
        {
            int stride = ElementStride(element);
            Block refused = _f.NewBlock("resizeneg"), grown = _f.NewBlock("resizegrow"), copying = _f.NewBlock("resizecopy"),
                stored = _f.NewBlock("resizestore"), done = _f.NewBlock("resizedone"), sized = _f.NewBlock("resizesized"), asked = _f.NewBlock("resizeasked");
            _e.Branch(_e.Binary(Opcode.LtS, R(size), new ImmOperand(0, IrType.I32), IrType.I32), refused, sized);

            // The library's Resize refuses a size below zero with its
            // ArgumentOutOfRangeException, and never comes back: nothing
            // follows it here -- a store of what it left would be a store of
            // no fresh object, and the field owned by nobody.
            _e.SetBlock(refused);
            ResizeThroughLibrary(call, target, place, old, size, returns: false);

            // OF THAT SIZE ALREADY, NOTHING, as .NET's: the array kept, and
            // every alias of it still the caller's.
            _e.SetBlock(sized);
            _e.Branch(old, asked, grown);
            _e.SetBlock(asked);
            VReg length = _e.Unary(Opcode.ArrayLength, R(old), IrType.I32);
            _e.Branch(_e.Binary(Opcode.Eq, R(length), R(size), IrType.I32), done, grown);

            _e.SetBlock(grown);
            VReg made = AllocateArray(call, size, element);
            _e.Branch(old, copying, stored);

            // Its length read again here: `grown` is reached without `asked`
            // too (no array yet), and a register of `asked`'s would be read
            // where its block does not lead.
            _e.SetBlock(copying);
            VReg had = _e.Unary(Opcode.ArrayLength, R(old), IrType.I32);
            VReg count = _f.NewReg(IrType.I32, "kept");
            Block fewer = _f.NewBlock("resizefewer"), all = _f.NewBlock("resizeall"), copy = _f.NewBlock("resizedo");
            _e.Branch(_e.Binary(Opcode.LtS, R(had), R(size), IrType.I32), fewer, all);
            _e.SetBlock(fewer); _e.CopyTo(count, R(had)); _e.Jump(copy);
            _e.SetBlock(all); _e.CopyTo(count, R(size)); _e.Jump(copy);
            _e.SetBlock(copy);
            VReg bytes = stride == 1 ? count : _e.Binary(Opcode.Mul, count, stride);
            _e.Emit(Opcode.MemCopy, null, R(_e.Binary(Opcode.Add, made, _t.ArrayHeaderBytes)), R(_e.Binary(Opcode.Add, old, _t.ArrayHeaderBytes)), R(WordOf(bytes)));
            // Numbers, never addresses, where the element can hold none
            // (MoveBytes): a long or an nint the runtime keeps addresses in.
            if (NeverAddress(element)) _e.Block.Instrs[^1].Number = true;
            _e.Jump(stored);

            _e.SetBlock(stored);
            StorePlace(place, made);
            _e.Jump(done);

            _e.SetBlock(done);
            return Void();
        }
        ResizeThroughLibrary(call, target, place, old, size);
        return Void();
    }

    /// <summary>A flat array element: a number, a bool, a char or an enum -- no reference, no struct, no type parameter.</summary>
    private static bool FlatElement(Type element)
        => element.IsEnumValue
            || element.Symbol is null && element.Element is null && !element.IsArray && element.PointerDepth == 0 && element.ParamName is null
            && !element.IsNullableValue && element.Prim is Prim.Bool or Prim.I8 or Prim.I16 or Prim.I32 or Prim.I64 or Prim.U8 or Prim.U16
                or Prim.U32 or Prim.U64 or Prim.NInt or Prim.NUInt or Prim.F32 or Prim.F64 or Prim.Char;

    /// <summary>
    /// Array.Resize called as the library has it, over a frame word holding
    /// the place's array (ResizeInPlace): what it leaves there is stored.
    /// </summary>
    private void ResizeThroughLibrary(CallExpr call, MethodSymbol target, Place place, VReg old, VReg size, bool returns = true)
    {
        FrameSlot word = _f.NewSlot(_t.WordSize, _t.WordSize, "resized");
        VReg at = _e.SlotAddress(word);
        // Where it never returns -- a size below zero, refused before the
        // array is looked at -- it is handed none: the place's array goes
        // nowhere on that way, and the same exception is thrown.
        _e.Store(R(at), returns ? R(old) : new ImmOperand(0, IrTypes.Word), 0, _t.WordSize);
        // A SHARED COPY'S HIDDEN TYPE ARGUMENTS and context, as every call
        // gives them (EmitCall): read as zero, a copy over object made the
        // grown array of the wrong element type.
        PendHiddenArguments(call, target);
        CallDirect(target, IrType.Void, new List<Operand> { R(at), R(size) });
        if (!returns)
        {
            _e.Unreachable();
            return;
        }
        VReg made = _e.Load(IrTypes.Word, at, 0, _t.WordSize);
        StorePlace(place, made);
    }

    /// <summary>
    /// What a call of a shared copy is handed besides its arguments, for
    /// CallDirect to take: the hidden type arguments, and another shared
    /// class's static's context from this code's (Monomorphiser.CanonContextCall).
    /// </summary>
    private void PendHiddenArguments(CallExpr call, MethodSymbol target)
    {
        int hiddenCount = Monomorphiser.SharedMethodCopy(target.Name);
        _pendingTypeArgs = hiddenCount > 0 ? (target, HiddenTypeArguments(call, hiddenCount)) : null;
        _pendingContext = call.ContextSlot >= 0 && call.CanonSelf is { } contextSelf && _b.TypeOf(contextSelf).Symbol is { } contextOwner
            && SharedContext(contextOwner) ? (target, ContextEntryOrZero(Eval(contextSelf), contextOwner, call.ContextSlot))
            : call.ContextNeed >= 0 && _needDictionary is not null ? (target, NeedEntry(call.ContextNeed)) : null;
        // A STATIC OF ANOTHER INSTANTIATION OF A TYPE COPIED PER ARGUMENT
        // (Monomorphiser.CanonStaticCall): its table by the name, from this
        // code's type context or dictionary, read at the place of the
        // overload bound here.
        _pendingStatic = null;
        // ITS PLACE AMONG THE TYPE'S AS THE CALL NAMES THE TYPE, its bases'
        // statics by the name among them -- `Derived<T>.F(x)` reaching
        // Base's F -- as the table of the named instantiation lists them.
        // A static every instantiation shares -- a non-generic base's -- or
        // one named through a type sharing its code is the one this code
        // names (ThroughTable): called directly, with its own type arguments
        // or context as before.
        if ((call.StaticCallSlot >= 0 || call.StaticCallNeed >= 0) && target.Static
            && call.Target is MemberExpr { Target: var named } member && ThroughTable(named, target.Owner))
        {
            TypeSymbol? listed = _b.TypeOf(named).Symbol;
            int place = listed is null ? -1 : StaticsByName(listed, target.Name).IndexOf(target);
            // A call no table can serve -- a generic static method, one
            // handed a result buffer or a struct by value -- is refused,
            // never the copy over object's run in its place; and so is one
            // whose entry this code cannot read.
            if (place < 0 || !EntryCallable(target))
                Error(call, $"'{target.Owner.Name}.{target.Name}' is called from code shared by every reference argument, and it is {(place < 0 ? "a generic or unlisted static" : "handed what a call through a table cannot hand it (a struct result or a struct by value)")}; C# runs each instantiation's own, which that code cannot find");
            else if (StaticEntry(call.CanonSelf, call.StaticCallSlot, call.StaticCallNeed) is VReg entry)
                _pendingStatic = (target, entry, place, Inherits(member.Target, target) is not true);
            else
                Error(call, $"'{target.Owner.Name}.{target.Name}' is called from shared code with no type context or dictionary to find its instantiation's in (internal)");
        }
    }

    private VReg EmitCall(CallExpr call)
    {
        _callDepth++;
        try { return EmitCallBody(call); }
        finally { _callDepth--; }
    }

    /// <summary>How many calls deep the expression being lowered is (EmitCall): which call a result's home is for (ResultInto).</summary>
    private int _callDepth;

    /// <summary>
    /// WHERE THE NEXT CALL OF THIS METHOD, AT THIS DEPTH, WRITES ITS STRUCT
    /// RESULT: a local's own storage, handed over as the result buffer, for
    /// a declaration `P p = F(..)` -- the variable is not assigned yet, so
    /// nothing F reads can be it. Made in a buffer of its own and copied
    /// into the local, the result was two slots and a copy; and the copy
    /// of a struct holding a collection (a foreach's enumerator) was a
    /// second holder of it to every lifetime rule that asks who reads a
    /// list (1908: its elements went to the collector).
    /// </summary>
    private (VReg Home, MethodSymbol Method, int Depth)? _resultInto;

    /// <summary>Whether the call ResultInto was for took it.</summary>
    private bool _resultTaken;

    /// <summary>The result buffer of a call of `m`: the home waiting for it (ResultInto), or null.</summary>
    private VReg? ResultHome(MethodSymbol m)
    {
        if (_resultInto is not { } into || into.Depth != _callDepth || !ReferenceEquals(into.Method, m)) return null;
        _resultInto = null;
        _resultTaken = true;
        return into.Home;
    }

    private VReg EmitCallBody(CallExpr call)
    {
        if (_b.PointerCalls.TryGetValue(call, out FunctionPointer? pointer))
        {
            return EmitPointerCall(call, pointer);
        }

        if (KnobNotGiven(call) is VReg off)
        {
            return off;
        }

        // Enum.HasFlag: (value & flag) == flag.
        if (_b.EnumHasFlags.Contains(call) && call.Target is MemberExpr on && call.Args.Count == 1)
        {
            Type et = _b.TypeOf(on.Target);
            VReg v = Eval(on.Target);
            VReg flag = EvalAs(call.Args[0], et);
            VReg both = _e.Binary(Opcode.And, v, flag);
            return _e.Binary(Opcode.Eq, both, flag);
        }

        // System.Enum's statics, over the table this enum's names are in.
        if (_b.EnumStatics.TryGetValue(call, out (TypeSymbol Enum, string Name) statics))
        {
            return EmitEnumStatic(call, statics.Enum, statics.Name);
        }

        // object.ReferenceEquals and the static object.Equals: the same reference or not.
        if (_b.Calls.TryGetValue(call, out MethodSymbol? rooted)
            && rooted.Static && rooted.Owner.Name == "object" && call.Args.Count == 2)
        {
            VReg a = EvalAs(call.Args[0], rooted.Params[0].Type);
            VReg b = EvalAs(call.Args[1], rooted.Params[1].Type);

            if (rooted.Name != "Equals")
            {
                return _e.Binary(Opcode.Eq, a, b);
            }

            // object.Equals(a, b) IS NOT ReferenceEquals. .NET: the same
            // reference, or neither of them null and a.Equals(b) says so --
            // asked of a's OWN Equals, through its slot. `Equals(Element,
            // other.Element)` is how a type compares what it is made of, and
            // answered by reference two equal types were different types.
            // Asked of a's own Equals, so a's static type bounds who answers --
            // when a was not boxed to be handed here (KeyEqualsStub).
            Type first = _b.TypeOf(call.Args[0]);
            bool reference = first.Prim == Prim.String || first.IsArray || first.Symbol is { Kind: TypeKind.Class or TypeKind.Interface };
            return _e.Call(KeyEqualsStub(reference && !first.IsNullableValue ? first : null, table: false), IrType.I32, R(a), R(b))!;
        }

        // Calling a value is calling its Invoke through the interface slot.
        if (_b.Invocations.TryGetValue(call, out MethodSymbol? invoke))
        {
            // A LOCAL FUNCTION IS ITS OWN LAMBDA, always: the local holding it
            // is never assigned again, so the call runs that closure's Invoke,
            // called directly rather than read out of the closure's slot. A
            // known callee is one the lifetime rules can ask about -- a call
            // through the slot reached every delegate's Invoke of the shape --
            // and one the inliner can take.
            if (_b.LocalFunctionCalls.TryGetValue(call, out LocalDecl? function) && function.Init is LambdaExpr local
                && _b.Closures.TryGetValue(local, out ClosureInfo? closure) && !invoke.RefReturn
                && !SharedCopy(closure.Type) && Monomorphiser.SharedMethodCopy(closure.Invoke.Name) == 0
                && closure.Invoke.Params.Count == call.Args.Count)
            {
                VReg localReceiver = Eval(call.Target);
                Operand[] prepared = new Operand[call.Args.Count];
                IEnumerable<int> order = call.LocalArgumentOrder.Count != 0 ? call.LocalArgumentOrder : Enumerable.Range(0, call.Args.Count);
                foreach (int index in order)
                    prepared[index] = R(EvalAs(call.Args[index], invoke.Params[index]));
                List<Operand> ordered = new() { R(localReceiver) };
                ordered.AddRange(prepared);
                VReg? answered = CallDirect(closure.Invoke, ReturnIr(closure.Invoke), ordered);
                if (answered is not null && NeverAddress(closure.Invoke.Returns) && _e.Block.Instrs.Count > 0
                    && _e.Block.Instrs[^1] is { Op: Opcode.Call } made && made.Dest == answered)
                    made.Number = true;
                return answered ?? _e.Const(0, IrTypes.Word);
            }
            if (call.LocalArgumentOrder.Count != 0)
            {
                VReg localReceiver = Eval(call.Target);
                Operand[] prepared = new Operand[call.Args.Count];
                foreach (int index in call.LocalArgumentOrder)
                    prepared[index] = R(EvalAs(call.Args[index], invoke.Params[index]));
                List<Operand> ordered = new() { R(localReceiver) };
                ordered.AddRange(prepared);
                return CallMethod(invoke, localReceiver, ordered) ?? _e.Const(0, IrTypes.Word);
            }
            return EmitInstanceCall(invoke, call.Target, call.Args);
        }

        if (!_b.Calls.TryGetValue(call, out MethodSymbol? target))
        {
            if (_b.AddressOf.TryGetValue(call, out MethodSymbol? named))
            {
                if (named.Decl?.File == "<prelude>")
                {
                    return Fail(call, $"the intrinsic '{named.Owner.Name}.{named.Name}' has no callable address");
                }

                // A DELEGATE OVER A STATIC METHOD touches the type here, where
                // the address is taken: the call that follows is indirect and
                // has no name to hang the trigger on.
                if (named.Static)
                {
                    TouchType(named.Owner);
                }
                Require(named);
                // An address, the nuint Sys.AddressOf answers: the word.
                return _e.Address(CallLabel(named));
            }
            return Fail(call, "this call did not resolve to a method");
        }

        if (ResizeInPlace(call, target) is VReg resized)
        {
            return resized;
        }

        if (target.Owner.Name is Prelude.TypeName or Prelude.MathType
            && target.Decl?.File == "<prelude>")
        {
            return EmitIntrinsic(call, target);
        }
        if (target.Owner.Name == Prelude.PackedType && target.Decl?.File == "<prelude>")
        {
            return PackedIntrinsic(call, target);
        }
        if (ProcessorHasFolded(call, target) is bool known)
        {
            return _e.Const(known ? 1 : 0, IrTypes.Of(target.Returns));
        }

        VReg? receiver = null;
        List<Operand> args = new();

        if (target.Static)
        {
            // CALLING A STATIC METHOD TOUCHES THE TYPE: before the arguments
            // are worked out, since the method is about to read whatever its
            // initialisers set. One shared code reaches through a table
            // (CallExpr.StaticCallSlot) touches the instantiation it means,
            // after them (CallMethodCore, CallDirect).
            if (call.StaticCallSlot < 0 && call.StaticCallNeed < 0) TouchType(target.Owner);
        }
        else
        {
            if (_b.CapturedReceivers.TryGetValue(call, out FieldSymbol? capturedReceiver))
            {
                receiver = _e.Load(IrTypes.Word, _this!, capturedReceiver.Offset);
            }
            else
            {
                switch (call.Target)
                {
                    case MemberExpr m:
                        // A struct held in line in an object: its address,
                        // with the object's null fault (FieldAddress).
                        receiver = BoxedForObject(target, m.Target, InlineFieldAddress(m.Target) ?? Eval(m.Target));
                        break;
                    case NameExpr:
                        receiver = _this;
                        break;
                    default:
                        return Fail(call, "this receiver form is not implemented yet");
                }
            }

            if (receiver is null)
            {
                return Fail(call, "an instance method was called without a receiver");
            }

            // A STRUCT CAN COME INTO BEING WITHOUT A `new` -- `S s =
            // default(S);` -- so its instance calls ask as well. A class
            // cannot: to have one is to have made one, and making one asked.
            if (target.Owner.Kind == TypeKind.Struct)
            {
                TouchType(target.Owner);
            }
            args.Add(R(receiver));
        }

        // A GENERIC VIRTUAL CALL is bound to the template, whose parameters
        // are still T; the arguments are converted to what T is at this call.
        _b.GenericDispatches.TryGetValue(call, out GenericDispatch? dispatch);
        IReadOnlyList<ParamSymbol> parameters = dispatch?.Params ?? target.Params;

        for (int i = 0; i < call.Args.Count; i++)
        {
            ParamSymbol p = parameters[i];
            args.Add(R(EvalAs(call.Args[i], p)));
        }

        if (dispatch is not null && receiver is not null)
        {
            return GenericVirtualDispatch(dispatch, receiver, args) ?? _e.Const(0, IrTypes.Word);
        }

        bool viaBase = call.Target is MemberExpr { Target: BaseExpr };
        if (target.GenericVirtual && !viaBase)
        {
            return Fail(call, "the generic virtual call to '" + target.Signature + "' was never given its dispatch");
        }

        TypeSymbol? through = call.Target is MemberExpr { Target: var throughExpr } && _b.TypeOf(throughExpr) is { IsArray: false, PointerDepth: 0, Symbol: TypeSymbol { Kind: TypeKind.Class or TypeKind.Interface } st } ? st : null;
        // Read after the arguments, which may make calls of their own.
        PendHiddenArguments(call, target);
        if (call.Target is MemberExpr { Target: var structOn })
        {
            HintStruct(target, _b.TypeOf(structOn));
            if (target.Static && target.Owner.Kind == TypeKind.Struct) _structQualified = target;
        }
        VReg? result = CallMethod(target, receiver, args, viaBase, through);
        return result ?? _e.Const(0, IrTypes.Word);
    }

    /// <summary>
    /// A call of a generic virtual method (Binder.GenericVirtualCall): the
    /// receiver tested against every class that overrides it, deepest first,
    /// and the first that matches called directly. What none of them matches
    /// runs the method's own implementation -- or, when that is abstract,
    /// raises MissingMethodException, because the receiver's class overrides
    /// the method somewhere this call could not see.
    /// </summary>
    private VReg? GenericVirtualDispatch(GenericDispatch dispatch, VReg receiver, List<Operand> args)
    {
        // Each copy answers as its method does (ReturnIr): an address when
        // the method returns by reference.
        IrType returns = dispatch.Fallback is MethodSymbol answering ? ReturnIr(answering)
            : dispatch.Targets.Count > 0 ? ReturnIr(dispatch.Targets[0].Copy) : IrTypes.Of(dispatch.Returns);
        VReg? result = dispatch.Returns.IsVoid ? null : _f.NewReg(returns, "gvm");
        Block end = _f.NewBlock("gvmend");

        // THROUGH NULL IT FAULTS, as a call through a vtable does: C# checks
        // the receiver of every virtual call, and the type tests below would
        // otherwise send null quietly to the fallback.
        _e.Load(IrTypes.Word, receiver, 0);

        void Land(MethodSymbol copy, bool boxed = false)
        {
            // A STRUCT'S METHOD ON ITS BOX takes the value, past the header,
            // as `this` -- what the box's interface stub does for a slot.
            List<Operand> passed = args;
            if (boxed)
            {
                passed = new List<Operand>(args);
                passed[0] = R(_e.Binary(Opcode.Add, receiver, _t.ObjectHeaderBytes));
            }
            VReg? got = CallDirect(copy, returns, passed);
            if (result is not null && got is not null)
            {
                _e.CopyTo(result, R(got));
            }
            _e.Jump(end);
        }

        foreach ((TypeSymbol type, MethodSymbol copy) in dispatch.Targets)
        {
            Block hit = _f.NewBlock("gvmhit");
            Block next = _f.NewBlock("gvmnext");
            bool boxed = type.Kind == TypeKind.Struct;
            _e.Branch(boxed ? BoxTest(receiver, Type.Plain(type, Prim.Void)) : TypeTest(receiver, type), hit, next);
            _e.SetBlock(hit);
            Land(copy, boxed);
            _e.SetBlock(next);
        }

        if (dispatch.Fallback is MethodSymbol own)
        {
            Land(own);
        }
        else
        {
            MethodSymbol? missing = RuntimeMethod("GenericVirtualMissing", 2);
            if (missing is not null)
            {
                Require(missing);
                _e.Call(CallLabel(missing), IrType.Void, R(receiver), R(_e.Address(InternString(dispatch.Method))));
            }
            _e.Emit(Opcode.Trap, null);
            _e.Unreachable();
        }

        _e.SetBlock(end);
        return result;
    }
}
