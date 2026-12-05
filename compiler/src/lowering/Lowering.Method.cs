#nullable enable
using Corsac.Lang.Ir;

namespace Corsac.Lang.Lower;

using Block = Corsac.Lang.Ir.Block;
using AstBlock = Corsac.Lang.Block;

public sealed partial class Lowering
{
    // ---- per-method state -------------------------------------------------------

    private Function _f = null!;
    private Builder _e = null!;
    private MethodSymbol? _method;
    private MethodDecl? _decl;

    /// <summary>Where each source local lives: a register, or a frame slot when its address is taken.</summary>
    private readonly Dictionary<LocalDecl, VReg> _localRegs = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LocalDecl, FrameSlot> _localSlots = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Compiler-made slots -- a switch subject, a pattern binding, a foreach
    /// cursor -- keyed by slot number AND type. The binder reuses numbers
    /// across scopes, sometimes at different types, so the number alone does
    /// not name a register.
    /// </summary>
    private readonly Dictionary<(int Slot, IrType Type), VReg> _slotRegs = new();

    /// <summary>A binder-numbered slot's declaration, when it has one.</summary>
    private readonly Dictionary<int, LocalDecl> _slotDecl = new();

    private VReg? _this;
    /// <summary>A shared struct member's context (StructContext): a token whose first word is its instantiation's box's.</summary>
    private VReg? _structContext;
    private VReg[] _params = Array.Empty<VReg>();
    private FrameSlot?[] _paramSlots = Array.Empty<FrameSlot>();

    /// <summary>Locals and parameters whose address is taken, found by a scan before emission.</summary>
    private readonly HashSet<LocalDecl> _addressTakenLocals = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<int> _addressTakenParams = new();

    /// <summary>
    /// Address-taken locals the binder made without a declaration statement:
    /// `out int v` in an argument list, the names a deconstruction binds.
    /// Keyed by the symbol itself, which is all such a local has.
    /// </summary>
    private readonly HashSet<LocalSym> _addressTakenSyms = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LocalSym, FrameSlot> _symSlots = new(ReferenceEqualityComparer.Instance);

    /// <summary>Struct variables a ref local refers into, kept in one block (PlaceOfSym).</summary>
    private readonly HashSet<Sym> _refAliased = new();

    /// <summary>
    /// The CELL of a captured local that no declaration statement made: an
    /// `out var`, a pattern's binding, a foreach cursor.
    ///
    /// An ordinary local's cell is allocated where it is declared. These have
    /// no declaration to allocate at, so the cell is made once on entry --
    /// which is where a closure's display would hold it anyway, and is what
    /// keeps `while (q.TryDequeue(out Interval? cur)) { list.RemoveAll(a =>
    /// a.End &lt; cur.Start); }` working: the lambda reads the same cell the
    /// loop writes.
    /// </summary>
    private readonly Dictionary<LocalSym, VReg> _symCells = new(ReferenceEqualityComparer.Instance);
    // A captured parameter something writes (ParamSym.Boxed): its cell, by index.
    private readonly Dictionary<int, VReg> _paramCells = new();

    /// <summary>Each loop's exits, and how many handlers were open when it began: a break out of a try runs the finally first.</summary>
    // `Continues` is how many handlers are open where Continue leads, which is
    // not where Break leads when this entry is a SWITCH: `continue` inside one
    // belongs to the loop around it.
    private readonly List<(Block Break, Block Continue, int Handlers, int Continues)> _loops = new();

    /// <summary>Captured locals whose cell was made at the top of their block, ahead of a local function.</summary>
    private readonly HashSet<LocalDecl> _cellsMade = new(ReferenceEqualityComparer.Instance);
    /// <summary>The same for captured variables no statement declares -- a pattern's binding, an `out var` (UndeclaredIn).</summary>
    private readonly HashSet<LocalSym> _symCellsMade = new(ReferenceEqualityComparer.Instance);

    /// <summary>A constructor's field initialisers, emitted before its base constructor's call and left out of its body.</summary>
    private readonly HashSet<Stmt> _initialisersRun = new(ReferenceEqualityComparer.Instance);
    private readonly List<(Dictionary<SwitchCase, Block> Cases, int Handlers)> _switchBodies = new();

    /// <summary>Open try blocks, innermost last: a finally to run on the way out, or null for a catch.</summary>
    private readonly List<(FrameSlot Record, AstBlock? Finally)> _openHandlers = new();

    /// <summary>
    /// The catch bodies being lowered, innermost last: how many handlers were
    /// open around each, the slot its exception is kept in, and the clause.
    /// Every way out of one but handing the exception on ends it (CatchEnd).
    /// </summary>
    private readonly List<(int Depth, FrameSlot Keep, CatchClause Clause)> _openCatches = new();

    /// <summary>The descriptor of the type each open catch takes; null for a catch of everything.</summary>
    private readonly Dictionary<FrameSlot, string?> _catchTypes = new();

    private Block? _returnBlock;
    private VReg? _returnValue;

    /// <summary>The caller's buffer this method writes its struct result to (Buffered), or null.</summary>
    private VReg? _resultBuffer;

    /// <summary>
    /// A SHARED METHOD COPY'S HIDDEN ARGUMENTS (Monomorphiser.CopyName): the
    /// descriptor of each of its type arguments, as its caller found it, 0
    /// where the caller could not. After the declared parameters and the
    /// result buffer, one word each, numbers to every analysis -- a
    /// descriptor is read-only data, never an object a region or the
    /// collector need follow. Null in every other function, a lambda's
    /// included, whose tests then answer as the copy over object.
    /// </summary>
    private VReg[]? _typeArgs;

    /// <summary>A shared method copy's dictionary (MethodDecl.CopyNeeds), its last hidden argument; null outside one.</summary>
    private VReg? _needDictionary;

    /// <summary>The hidden arguments the next direct call of this method passes (EmitCall, CallDirect).</summary>
    private (MethodSymbol Method, List<Operand> Args)? _pendingTypeArgs;
    /// <summary>A call's context read from the caller's type context (CallExpr.ContextSlot), for CallDirect.</summary>
    private (MethodSymbol Method, VReg Context)? _pendingContext;

    /// <summary>Struct values known to be blocks of the heap, which a store into the heap may keep as they are.</summary>
    private readonly HashSet<VReg> _heapStructs = new();

    /// <summary>
    /// A STRUCT LOCAL OWNS ITS STORAGE, a slot of the frame (HomedStruct):
    /// its place is that slot, held in line -- read as the slot's address,
    /// written by a copy of the value's bytes into it, with no barrier and no
    /// card, the frame being a root the collector scans. Bound instead to a
    /// value's own storage -- a conditional's block, a call's result buffer,
    /// one slot for every time its site runs -- the local was that site's,
    /// and the site's next run wrote over it while reading it (`text = c ?
    /// Empty : text[1..]` round a loop). A declared local's; a binder-made
    /// one (a pattern's name, a foreach cursor, an `out var`) is bound
    /// through its register still.
    /// </summary>
    private readonly Dictionary<LocalDecl, FrameSlot> _structHomes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<LocalDecl, bool> _homedLocals = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int, FrameSlot> _paramTrees = new();

    /// <summary>The registers holding a readonly static table just read, with its length (LoadPlace).</summary>
    private readonly Dictionary<VReg, int> _knownLengths = new();

    private readonly Dictionary<FieldSymbol, int> _tableLengths = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// A readonly static table's constant length, where the whole array lies within the null page's reach of a null
    /// pointer -- its every element's address faults as a null array's
    /// length read does -- or null.
    /// </summary>
    private int? TableLength(FieldSymbol f)
    {
        if (!_tableLengths.TryGetValue(f, out int length))
        {
            length = -1;
            // As it was WRITTEN (FieldDecl.DeclaredInit: the initialiser
            // itself has moved to StaticInit$): `static readonly T[] x = new
            // T[N]`, N a literal or a constant of its own type.
            if (f.Owner.Decl is TypeDecl { TypeParams.Count: 0 } owner && f.Type.Element is Type element
                && owner.Members.OfType<FieldDecl>().FirstOrDefault(d => d.Name == f.Name) is { } declared
                && declared.Mods.HasFlag(Mods.Static) && declared.Mods.HasFlag(Mods.Readonly) && !f.ThreadStatic
                // No static constructor, which may assign a readonly static
                // again -- another array, of another length.
                && !owner.Members.OfType<MethodDecl>().Any(m => m.Mods.HasFlag(Mods.Static) && (m.IsCtor || m.Name == "StaticConstructorBody$"))
                && declared.Type is { ArrayRank: 1, PointerDepth: 0 }
                && declared.DeclaredInit is NewExpr { Elements: null, ArraySize: { } size, Utf8Bytes: null, Body.Inits.Count: 0, Body.Adds.Count: 0, Body.Indexes.Count: 0 }
                && (IntegerConstantOf(size) ?? (size is NameExpr named && _b.Constants.TryGetValue((f.Owner, named.Name), out long constant) ? constant : (long?)null)) is long written
                && written >= 0 && written <= 4096 && _t.ArrayHeaderBytes + written * ElementStride(element) <= 4096)
                length = (int)written;
            _tableLengths[f] = length;
        }
        return length >= 0 ? length : null;
    }
    private readonly Dictionary<(int, TypeSymbol), FrameSlot> _symHomes = new();

    /// <summary>A tree's own bytes being stored, its pointers put back after (StorePlace).</summary>
    private bool _storingFlat;

    /// <summary>A declared struct local's own slot (_structHomes), made the first time it is asked for.</summary>
    private FrameSlot StructHome(LocalDecl d, Type type)
    {
        if (_structHomes.TryGetValue(d, out FrameSlot? home)) return home;
        // Sized by the binder's type for the declaration where it has one,
        // as HomedLocal judges it.
        TypeSymbol sym = StructOf(_b.LocalType.TryGetValue(d, out Type? declared) ? declared : type);
        home = TreeHome(sym);
        _structHomes[d] = home;
        return home;
    }

    /// <summary>
    /// A home's slot; for a struct holding another by pointer, a tree of
    /// slots (FrameTree) wired AT THE FUNCTION'S ENTRY, before anything can
    /// write it, and not zeroed there (its declaration does that); its
    /// blocks are written only in place after -- copies into it
    /// (CopyIntoTree), a whole field written into the block it holds
    /// (StorePlace) -- so every block of it is the frame's.
    /// </summary>
    private FrameSlot TreeHome(TypeSymbol sym)
    {
        FrameSlot home = _f.NewSlot(Math.Max(4, sym.InstanceSize), Math.Min(_t.Align64, Math.Max(4, sym.InlineAlign)), FrameValueSlot);
        if (HasStructFields(sym)) AtEntry(() => Wire(RegOf(new SlotOperand(home)), sym, zero: false));
        return home;
    }

    /// <summary>
    /// A binder-made struct local's own storage (a pattern's name, a foreach
    /// cursor), by its slot number and struct: what a declared local's is
    /// (StructHome). Bound by a copy into it, so a later lap's binding or
    /// assignment never writes storage a site handed it.
    /// </summary>
    private FrameSlot SymHome(int slot, Type type)
    {
        TypeSymbol sym = StructOf(type);
        if (_symHomes.TryGetValue((slot, sym), out FrameSlot? home)) return home;
        home = TreeHome(sym);
        _symHomes[(slot, sym)] = home;
        return home;
    }

    /// <summary>Code emitted at the start of the function's entry block, before anything else it does.</summary>
    private void AtEntry(Action emit)
    {
        Builder saved = _e;
        Block scratch = _f.NewBlock("atentry");
        _e = new Builder(_f, scratch);
        try { emit(); }
        finally { _e = saved; }
        _f.Blocks.Remove(scratch);
        _f.Blocks[0].Instrs.InsertRange(0, scratch.Instrs);
    }

    /// <summary>
    /// A by-value struct parameter holding another by pointer: a tree home
    /// of its own, the caller's value copied into it at the entry -- its
    /// assignments are copies into that, never the parameter's register
    /// pointed at a site's storage that a loop's next lap writes.
    /// </summary>
    private FrameSlot ParamTree(int index, Type type)
    {
        if (_paramTrees.TryGetValue(index, out FrameSlot? home)) return home;
        TypeSymbol sym = StructOf(type);
        home = _f.NewSlot(Math.Max(4, sym.InstanceSize), Math.Min(_t.Align64, Math.Max(4, sym.InlineAlign)), FrameValueSlot);
        VReg given = _params[index];
        // After the wiring TreeHome would emit: both at the entry, the copy
        // inserted first and so run last.
        AtEntry(() => CopyIntoTree(RegOf(new SlotOperand(home)), given, sym));
        AtEntry(() => Wire(RegOf(new SlotOperand(home)), sym, zero: false));
        _paramTrees[index] = home;
        return home;
    }

    /// <summary>Whether a value of this type, in this body, is a struct a local or parameter holds in its own storage.</summary>
    private bool HomedStruct(Type type) => IsStructValue(type) && ValueInFrame(StructOf(type));

    /// <summary>
    /// Whether a declared local is held in its own storage (HomedStruct),
    /// decided ONCE, by whichever asks first -- its declaration or a read of
    /// it before (a goto, an earlier switch section) -- and asked the same
    /// of both after: the declaration judged by the binder's type for it,
    /// a read by the symbol's, and had the two ever differed, the
    /// declaration wrote a register every read passed by for a slot no one
    /// wrote.
    /// </summary>
    private bool HomedLocal(LocalDecl d, Type type)
    {
        if (_homedLocals.TryGetValue(d, out bool homed)) return homed;
        homed = HomedStruct(_b.LocalType.TryGetValue(d, out Type? declared) ? declared : type);
        _homedLocals[d] = homed;
        return homed;
    }

    /// <summary>What a `return` converts its value to: the method's return type, or an async method's task result.</summary>
    private Type? _returnType;
    private int _checkedDepth;

    /// <summary>
    /// THE BLOCKS THAT REPORT A FAILED BOUNDS CHECK, ONE A STATEMENT'S LINE, made on
    /// demand: the call in each is the frame the stack trace reads, and its
    /// return address finds its line in the line table (Encoder.Lines). One a
    /// function reported every fault at the line of its first check. Go keys
    /// its panic blocks the same way (ssagen's s.panics, by function and line);
    /// .NET's JIT shares one a function and loses the line. The line is the
    /// statement's (Builder.Line, set per statement), which is what the line
    /// table records for every instruction of it: a statement written over
    /// several lines reports its first, and its checks share one block.
    /// CommonTailMerge keeps blocks of different lines apart.
    /// </summary>
    private Dictionary<int, Block>? _boundsFail;

    // THE METHOD'S LOCAL-FUNCTION ENVIRONMENT, where it has one
    // (BindResult.Environments): the block in its frame, and its address.
    private LocalEnvironment? _env;
    private VReg? _envAddr;

    /// <summary>
    /// The cell of a captured variable: its word in the method's environment
    /// block when it lives there (Binder.ArrangeLocalFunctionEnvironment),
    /// else one made on the heap.
    /// </summary>
    private VReg CellFor(Node at, long bytes, LocalDecl? local = null, int parameter = -1, LocalSym? symbol = null)
    {
        if (_env is { } env && _envAddr is { } block
            && (local is not null && env.Locals.TryGetValue(local, out int offset) || parameter >= 0 && env.Params.TryGetValue(parameter, out offset)
                || symbol is not null && env.Syms.TryGetValue(symbol, out offset)))
            return _e.Binary(Opcode.Add, block, offset);
        return Allocate(at, bytes);
    }

    private void ResetMethodState()
    {
        _env = null;
        _envAddr = null;
        _localRegs.Clear();
        _localSlots.Clear();
        _slotRegs.Clear();
        _slotDecl.Clear();
        _addressTakenLocals.Clear();
        _addressTakenParams.Clear();
        _addressTakenSyms.Clear();
        _refAliased.Clear();
        _symSlots.Clear();
        _symCells.Clear();
        _symCellsMade.Clear();
        _paramCells.Clear();
        _loops.Clear();
        _switchBodies.Clear();
        _openHandlers.Clear();
        _openCatches.Clear();
        _this = null;
        _structContext = null;
        _returnBlock = null;
        _returnValue = null;
        _resultBuffer = null;
        _newInto = null; _bufferReturns = 0; _otherReturns = 0;
        _typeArgs = null;
        _needDictionary = null;
        _pendingTypeArgs = null;
        _pendingContext = null;
        _structReceiver = null;
        _structQualified = null;
        _heapStructs.Clear();
        _structHomes.Clear();
        _homedLocals.Clear();
        _paramTrees.Clear();
        _knownLengths.Clear();
        _symHomes.Clear();
        _returnType = null;
        _boundsFail = null;
        _checkedDepth = 0;
    }

    /// <summary>
    /// The descriptors of the class a parameter is declared as and of its
    /// ancestors, root first, as its display lists them, where every
    /// object it can hold is one of that class or of one derived from it
    /// (Function.ParamClasses); null where that is not what the descriptor
    /// would say. Not in shared code -- a canonical copy's types stand in for
    /// every argument, and what it makes is stamped with the canonical copy's
    /// descriptor -- nor for a shared class itself, an interface, object, a
    /// string, an array, a delegate or a struct. Nor System.Array: every
    /// array is one, and no array's descriptor names it among its ancestors,
    /// so a call on such a parameter narrowed to Array's subclasses left
    /// every array out of its targets.
    /// </summary>
    private string[]? ParamClass(MethodSymbol m, Type t)
    {
        if (t.IsArray || t.IsPointer || t.IsNullableValue || t.ParamName is not null || t.Prim is Prim.Any or Prim.String
            || t.Symbol is not { Kind: TypeKind.Class } c || c.Decl is not TypeDecl d || d.IsDelegate || c.Structural
            || SharedCopy(c) || CanonicalCopy(c) || c.Name.Contains(Monomorphiser.CanonName, StringComparison.Ordinal)
            || "t_" + TypeKey(c) == ObjectDispatch || SystemArrayClass(c))
            return null;
        if (Monomorphiser.SharedMethodCopy(m.Name) > 0 || SharedCopy(m.Owner) || CanonicalCopy(m.Owner)
            || m.Owner.Name.Contains(Monomorphiser.CanonName, StringComparison.Ordinal))
            return null;
        // NOR A CLASS WHOSE ARGUMENTS HOLD A REFERENCE TYPE AT ANY DEPTH:
        // shared code makes `new X<(T, int)>` stamped with the canonical
        // copy's descriptor where its context has no entry for it
        // (CanonMadeVtable), and such an object can be handed to a parameter
        // declared X<(string, int)>, whose own chain it does not carry.
        if (MentionsReference(c, 0)) return null;
        // NAMED, NOT MADE: ClassDescriptor would write the descriptor and its
        // vtable here, pulling methods into a unit that never uses them. The
        // names are the ones it gives a class (and its display holds).
        List<string> chain = new();
        for (TypeSymbol? s = c; s is not null; s = s.Base) chain.Insert(0, "t_" + TypeKey(s));
        return chain.Count == c.Depth + 1 ? chain.ToArray() : null;
    }

    /// <summary>
    /// The interfaces the class a parameter is declared as implements, by the
    /// names their descriptors have (InterfaceDescriptor's), as its own
    /// descriptor lists them (ClassDescriptor: the closure of every one its
    /// chain names) -- named, not made, as ParamClass's chain is.
    /// </summary>
    private HashSet<string> ParamInterfaces(TypeSymbol c)
    {
        List<TypeSymbol> faces = new();
        for (TypeSymbol? s = c; s is not null; s = s.Base)
            foreach (TypeSymbol i in s.Interfaces) AddInterfaceClosure(i, faces);
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (TypeSymbol face in faces) names.Add("i_" + TypeKey(face));
        return names;
    }

    /// <summary>
    /// Whether a class's type arguments, at any depth, name a reference type
    /// -- `object` and `dynamic` among them, which are the machine word
    /// (Prim.Any) rather than a class, and run shared code as any class does.
    /// </summary>
    private static bool MentionsReference(TypeSymbol c, int depth)
    {
        if (depth > 8) return true;
        foreach (Type argument in c.TemplateArgTypes)
            if (argument.IsReference || argument.Prim == Prim.Any || argument.Dynamic
                || argument.Symbol is { } inner && MentionsReference(inner, depth + 1)) return true;
        return false;
    }

    /// <summary>Whether a type, or one it derives from, implements an interface: its instance methods may be reached through one's table.</summary>
    private static bool ImplementsAny(TypeSymbol t)
    {
        for (TypeSymbol? s = t; s is not null; s = s.Base) if (s.Interfaces.Count > 0) return true;
        return false;
    }

    private void EmitMethod(MethodSymbol m, MethodDecl decl)
    {
        ResetMethodState();
        _method = m;
        _decl = decl;
        // The method's own file first: a partial class's methods are in several.
        (_in, _inPath) = FileOf(m, m.Decl, own: true);

        // [StackArguments] IS A STATIC METHOD'S: one reached through a
        // descriptor or a delegate's own Invoke is called as every method of
        // its slot is, its arguments in registers, whatever its name says.
        // Nor an async one's or a generic type's static, whose body is another
        // function under another label (the state machine's, BodyLabel).
        if (StackArguments(m) && (!m.Static || m.IsCtor))
            Error(decl, "[StackArguments] is for a static method: '" + m.Name + "' is called through its object");
        else if (StackArguments(m) && (m.Async || TakesContext(m)))
            Error(decl, "[StackArguments] is for a plain static method: '" + m.Name + "' is async, or a generic type's, and its body is not the function its address names");

        if (_moveNext.TryGetValue(m, out AsyncMethod? running))
        {
            EmitMoveNext(running);
            return;
        }

        if (_iterators.TryGetValue(m, out IteratorMethod? iterating))
        {
            EmitIteratorMoveNext(iterating);
            return;
        }

        if (decl.Body is { Iterator: true })
        {
            EmitIteratorKickoff(m, decl);
            return;
        }

        if (m.Async)
        {
            EmitKickoff(m, decl);
            return;
        }

        // A METHOD C CALLS is a body and a thunk C enters by (EmitFromCThunk).
        bool fromC = CalledByC(m) && !_insideCopy;
        if (fromC && TakesContext(m)) Error(decl, $"'{m.Name}': a method C calls is static and takes no generic context");
        _f = new Function((TakesContext(m) ? BodyLabel(m) : Label(m)) + (_insideCopy ? "$inside" : fromC ? FromCBody : ""), ReturnIr(m))
        {
            SourceFile = _in, Line = decl.Line, Display = Display(m) + (_insideCopy ? " (inside)" : ""), FromLibrary = IsLibrary(m.Owner), SystemCode = SystemCodeHere(m.Owner), SourcePath = SourcePathOf(m),
            Coalescible = decl.LocalCopy || m.Owner.Decl?.Specialised == true, GenericCode = GenericCode(m),
            // A body C's thunk calls is the thunk's alone: nothing else reaches it, past the way in (EmitFromCThunk).
            Exported = m.Owner.Decl?.LocalOnly != true && !fromC,
            // A TYPE'S INITIALISER BODY STAYS A ROUTINE OF ITS OWN: the link
            // runs it in the type's place (Lto.Preinit, NotePreinitType).
            NoInlining = NoInlining(decl) || (m.Static && decl.Name == "StaticInitBody$") || fromC, Unjudged = decl.AutoAccessor,
            // A copy that runs inside its caller's state is called directly only.
            Dispatched = !_insideCopy && !m.Static && (m.Virtual || m.Override || m.Abstract || ImplementsAny(m.Owner)),
            // CALLED BY ITS ADDRESS IN THE PLATFORM'S C CONVENTION ([StackArguments]):
            // in a 64-bit Windows image that is Windows' x64 convention -- a
            // thread's start routine, the vectored fault handler -- so the
            // backend writes the way in (Function.NativeEntry); a direct call
            // of this language's still reaches the body (Linker.LinkPe).
            NativeEntry = Windows && _t.WordSize == 8 && StackArguments(m) && !_insideCopy && !fromC,
            InsideState = _insideCopy,
        };
        Block entry = _f.NewBlock("entry");
        _e = new Builder(_f, entry);

        if (m.Static && !m.IsCtor && !_insideCopy)
        {
            Entries[$"{m.Owner.Name}.{m.Name}"] = Label(m);
        }
        // --packed-report: where the processor's state is kept, and why.
        if (PackedReport && !_insideCopy && PackedStateHere && _b.PackedState.TryGetValue(m, out string? why))
            Console.Error.WriteLine($"{Path.GetFileName(_in)}:{decl.Line}: packed: '{Display(m)}' keeps the processor's state ({why})");

        // Parameters: `this` first, then the declared ones, each a register
        // the backend fills from wherever its convention put them.
        int declared = m.Params.Count;
        _params = new VReg[declared];
        _paramSlots = new FrameSlot?[declared];

        // A SHARED STRUCT MEMBER'S CONTEXT first (StructContext), before its
        // `this`, the struct's address, as CallDirect passes it.
        if (StructContext(m))
        {
            // An address: a token, or the box a box's stub hands it.
            _structContext = _f.NewReg(IrTypes.Word, "context");
            _f.Params.Add(_structContext);
        }

        // A context static's context too (ContextStatic), first as `this` is.
        if (HasThis(m))
        {
            _this = _f.NewReg(IrTypes.Word, "this");
            _f.Params.Add(_this);
        }

        for (int i = 0; i < declared; i++)
        {
            ParamSymbol p = m.Params[i];
            _params[i] = _f.NewReg(p.ByRef ? IrTypes.Word : IrTypes.Of(p.Type), p.Name);
            _params[i].Number = !p.ByRef && NeverAddress(p.Type);
            _f.Params.Add(_params[i]);
            if (!p.ByRef && HomedStruct(p.Type)) (_f.ValueParams ??= new())[_params[i]] = Math.Max(1, StructOf(p.Type).InstanceSize);
            if (!p.ByRef && ParamClass(m, p.Type) is string[] classOf)
            {
                (_f.ParamClasses ??= new())[_params[i]] = classOf;
                (_f.ParamInterfaces ??= new())[_params[i]] = ParamInterfaces(p.Type.Symbol!);
            }
        }

        if (Buffered(m))
        {
            _resultBuffer = _f.NewReg(IrTypes.Word, "retbuf");
            _f.Params.Add(_resultBuffer);
        }

        // A SHARED METHOD COPY'S TYPE ARGUMENTS, last (CallDirect passes them).
        int hidden = Monomorphiser.SharedMethodCopy(m.Name);
        if (hidden > 0)
        {
            _typeArgs = new VReg[hidden];
            for (int i = 0; i < hidden; i++)
            {
                _typeArgs[i] = _f.NewReg(IrTypes.Word, "targ" + i);
                _typeArgs[i].Number = true;
                _f.Params.Add(_typeArgs[i]);
            }
            // AND ITS DICTIONARY (MethodDecl.CopyNeeds), after them: the
            // descriptors of what it makes over them, 0 from a call that has
            // none to hand it.
            _needDictionary = _f.NewReg(IrTypes.Word, "tdict");
            _needDictionary.Number = true;
            _f.Params.Add(_needDictionary);
        }

        // What a constructor does, told to the link while its body is held (Lto.Preinit).
        if (decl.IsCtor) NotePreinitConstructor(m, decl);
        if (m.Static && decl.Name == "StaticInit$" && m.Params.Count == 0) NotePreinitType(m);
        ScanAddressTaken(decl.Body!);
        // AND THE CONSTRUCTOR'S `: this(...)` OR `: base(...)`, whose
        // arguments are this method's too: `: this(name, out bool unused)`
        // takes the address of a local of its own.
        if (decl.Init is { } init)
        {
            foreach (Expr argument in init.Args) ScanAddressTaken(argument);
        }
        // The local-function environment first: the parameters' cells below
        // may be words of it. Zeroed, as every cell begins.
        if (_stateMachine is null && _b.Environments.TryGetValue(decl, out LocalEnvironment? environment))
        {
            FrameSlot block = _f.NewSlot(environment.Bytes, 8, Corsac.Lang.Opt.Escape.EnvironmentSlot);
            _env = environment;
            _envAddr = RegOf(new SlotOperand(block));
            _e.Emit(Opcode.MemSet, null, R(_envAddr), new ImmOperand(0, IrType.I32), new ImmOperand(environment.Bytes, IrTypes.Word));
        }
        MakeCapturedCells(decl.Body!);
        MakeParamCells(decl.Body!);

        // A parameter whose address is taken gets a frame slot it is copied
        // into on entry; the register is never read again.
        for (int i = 0; i < declared; i++)
        {
            if (_addressTakenParams.Contains(i) && !m.Params[i].ByRef)
            {
                Type pt = m.Params[i].Type;
                FrameSlot slot = _f.NewSlot(Math.Max(4, pt.Size), Math.Min(Math.Max(4, pt.Size), _t.Align64), m.Params[i].Name);
                _paramSlots[i] = slot;
                _e.Store(new SlotOperand(slot), RegOperand.Of(_params[i]), 0, pt.Size);
            }
        }

        _returnBlock = _f.NewBlock("ret");
        if (!m.Returns.IsVoid)
        {
            _returnValue = _f.NewReg(ReturnIr(m), "result");
        }

        // THE FIELD INITIALISERS FIRST, then the base constructor (C# 15.11.3):
        // a virtual method the base calls -- WinForms' Control calls several --
        // sees the derived class's fields already set. They head the body
        // (Binder.Initialisers), and are left out when it is emitted.
        if (decl.IsCtor && !m.Static && decl.Init is not { IsThis: true } && decl.Body is { } ctorBody)
        {
            foreach (Stmt first in ctorBody.Statements)
            {
                if (first is not AstBlock { FieldInitialiser: true }) break;
                EmitStmt(first);
                _initialisersRun.Add(first);
            }
        }

        // A chained constructor runs before the body, on the same object.
        if (decl.Init is not null && !m.Static)
        {
            TypeSymbol? owner = decl.Init.IsThis ? m.Owner : m.Owner.Base;
            MethodSymbol? chained = _b.Chained.TryGetValue(decl, out MethodSymbol? chosen)
                ? chosen
                : owner?.Methods.FirstOrDefault(c => c.IsCtor && c.Params.Count == decl.Init.Args.Count);

            if (chained is not null)
            {
                // Named arguments are evaluated where they were written and
                // passed where they belong, as `new`'s are.
                List<Operand> args = new() { RegOperand.Of(_this!) };
                if (decl.Init.ArgumentOrder.Count != 0)
                {
                    Operand[] prepared = new Operand[decl.Init.Args.Count];
                    foreach (int index in decl.Init.ArgumentOrder)
                        prepared[index] = RegOperand.Of(EvalAs(decl.Init.Args[index], chained.Params[index]));
                    args.AddRange(prepared);
                }
                else
                {
                    for (int i = 0; i < decl.Init.Args.Count; i++)
                    {
                        args.Add(RegOperand.Of(EvalAs(decl.Init.Args[i], chained.Params[i])));
                    }
                }
                CallDirect(chained, IrType.Void, args);
            }
        }

        // AND AN UNWRITTEN ONE RUNS TOO: a constructor that names no other
        // calls its base's parameterless one first, which is C#'s rule and is
        // where the base's own field initialisers live.
        if (decl.IsCtor && decl.Init is null && !m.Static
            && NearestConstructor(m.Owner.Base) is MethodSymbol inherited)
        {
            CallDirect(inherited, IrType.Void, new List<Operand> { RegOperand.Of(_this!) });
        }

        if (NativeImportOf(m) is NativeImport native)
        {
            EmitNativeBody(m, native);
        }
        else
        {
            // A STATIC'S STEP (Lto.Preinit): told to the link, and left at
            // once where the link laid the field down made.
            if (decl.PreinitField is string preinit && NotePreinitCandidate(m, decl, preinit))
            {
                PreinitGuard(m, preinit);
            }
            EmitStmt(decl.Body!);
        }

        if (!_e.Closed)
        {
            // Falling off the end. A void method returns; a valued one cannot
            // get here in a program the binder accepted, so the register holds
            // whatever it holds.
            _e.Jump(_returnBlock);
        }

        _e.SetBlock(_returnBlock);
        KeepHeldToReturn();
        if (_resultBuffer is not null && _returnValue is not null)
        {
            // THE RESULT INTO THE CALLER'S BUFFER, and its address answered:
            // bytes only. A buffer is the caller's frame, or a block the caller
            // made for it and marks the cards of itself (ResultBuffer).
            // Not where every return built its value there (NewInto).
            if (_otherReturns > 0 || _bufferReturns == 0)
                _e.Emit(Opcode.MemCopy, null, R(_resultBuffer), R(_returnValue), Imm(Math.Max(1, StructOf(m.Returns).InstanceSize), IrTypes.Word));
            _e.Ret(RegOperand.Of(_resultBuffer));
        }
        else
        {
            _e.Ret(_returnValue is null ? null : RegOperand.Of(_returnValue));
        }

        FrameValuesKept(_f, decl);
        _m.Functions.Add(_f);
        if (TakesContext(m)) ContextStub(m);
        if (fromC) EmitFromCThunk(m, decl);
        _method = null;
        _decl = null;
    }

    /// <summary>
    /// A CONTEXT STATIC'S C# LABEL (ContextStatic): its body handed the
    /// canonical copy's own context, and every argument after it as it came
    /// -- the buffer, hidden type arguments and dictionary with them. What
    /// names the label rather than calling it (an address taken, Entries)
    /// gets the copy over object's answers, as every static did.
    /// </summary>
    private void ContextStub(MethodSymbol m)
    {
        Function stub = new(Label(m), ReturnIr(m))
        {
            SourceFile = _f.SourceFile, Line = _f.Line, Display = _f.Display, FromLibrary = _f.FromLibrary, SystemCode = _f.SystemCode,
            SourcePath = _f.SourcePath, Coalescible = _f.Coalescible, Exported = _f.Exported,
        };
        Builder e = new(stub, stub.NewBlock("entry"));
        List<Operand> args = new() { RegOperand.Of(e.Address(ContextToken(m.Owner))) };
        foreach (VReg p in _f.Params.Skip(1))
        {
            VReg mine = stub.NewReg(p.Type, p.Name);
            mine.Number = p.Number;
            stub.Params.Add(mine);
            args.Add(RegOperand.Of(mine));
        }
        VReg? result = e.Call(_f.Name, stub.Returns, args.ToArray());
        e.Ret(result is null ? null : RegOperand.Of(result));
        _m.Functions.Add(stub);
    }

    /// <summary>What a method C calls has its body called under: its label and this.</summary>
    private const string FromCBody = "$fromc";

    /// <summary>
    /// THE WAY IN FROM C to a method C calls ([UnmanagedCallersOnly]), under
    /// its label: the thread running again (EnterFromC), its type touched, the
    /// body called with every argument as it came -- a call of its own,
    /// never put in place here -- and the thread counted as in C again on the
    /// way out (LeaveToC). It gives no callee-saved register a value
    /// (Function.KeepsCallerRegisters), so they hold C's own as it leaves,
    /// which the way out copies for the collector to read while C runs
    /// (Runtime.EnterNative, Sys.CallerRegister): read inside a body that used them,
    /// they were the body's, and C's -- a managed caller's beyond it, for a
    /// callback -- were gone with the body's frame. stdcall's arguments are
    /// taken off here; the body is called as C calls anything.
    /// </summary>
    private void EmitFromCThunk(MethodSymbol m, MethodDecl decl)
    {
        Function body = _f;
        Builder bodyBuilder = _e;
        Function thunk = new(Label(m), body.Returns)
        {
            SourceFile = body.SourceFile, Line = body.Line, Display = body.Display, FromLibrary = body.FromLibrary, SystemCode = body.SystemCode,
            SourcePath = body.SourcePath, Exported = m.Owner.Decl?.LocalOnly != true, Unjudged = true, KeepsCallerRegisters = true,
            // C calls it by Windows' x64 convention in a 64-bit Windows image.
            NativeEntry = Windows && _t.WordSize == 8,
            // Called by C only; put in place in anything, it would lose the
            // register file it is made with.
            NoInlining = true,
        };
        _f = thunk;
        _e = new Builder(thunk, thunk.NewBlock("entry"));
        List<Operand> args = new();
        int k = 0;
        foreach (VReg p in body.Params)
        {
            VReg mine = thunk.NewReg(p.Type, p.Name);
            mine.Number = p.Number;
            thunk.Params.Add(mine);
            // A NARROW INTEGER FROM C, its upper bits undefined (Windows' x64
            // and i386 conventions leave them so, as C's results: Native's
            // Narrow on a result), made canonical for the body, which takes
            // its parameters as this compiler's callers leave them.
            // A bool too (Roslyn allows it, an unmanaged type, though not a
            // blittable one): C's is 0 or 1 in the low byte, the rest undefined,
            // so it is zero-extended from its byte, never tested whole.
            VReg passed = mine;
            if (k < m.Params.Count && !m.Params[k].ByRef && m.Params[k].Type.Prim is Prim.I8 or Prim.U8 or Prim.I16 or Prim.U16 or Prim.Char
                && p.Type == IrType.I32)
                passed = Narrow(_e, mine, m.Params[k].Type, m.Params[k].Type);
            else if (k < m.Params.Count && !m.Params[k].ByRef && m.Params[k].Type.Prim == Prim.Bool && p.Type == IrType.I32)
                passed = Narrow(_e, mine, Type.U8, Type.U8);
            args.Add(RegOperand.Of(passed));
            k++;
        }
        if (_t.WordSize == 4 && CalledStdcall(m))
        {
            // STDCALL'S CALLEE TAKES ITS ARGUMENTS OFF: every parameter a
            // word, a 64-bit one two, as the stack holds them.
            int pops = 0;
            foreach (ParamSymbol p in m.Params) pops += !p.ByRef && IrTypes.Of(p.Type) is IrType.I64 or IrType.F64 ? 8 : 4;
            thunk.CalleePops = pops;
        }
        VReg? chain = EnterFromC(decl);
        // ITS OWN TYPE IS TOUCHED, as Main's is (EmitRunMain): C enters here
        // from outside, so no other method of the type need have run first,
        // and a DLL's export is the first code of its type that runs. Its
        // static arrays had no storage until this was done.
        TouchType(m.Owner, fromOutside: true);
        VReg? result = _e.Call(body.Name, body.Returns, args.ToArray());
        if (chain is not null) LeaveToC(decl, chain);
        _e.Ret(result is null ? null : RegOperand.Of(result));
        _m.Functions.Add(thunk);
        _f = body;
        _e = bodyBuilder;
    }

    /// <summary>
    /// The parameterless constructor of the nearest base that has any. A base
    /// with none of its own passes the question up, since its unwritten one
    /// would only have done the same.
    /// </summary>
    private static MethodSymbol? NearestConstructor(TypeSymbol? from)
    {
        for (TypeSymbol? at = from; at is not null; at = at.Base)
        {
            List<MethodSymbol> ctors = at.Methods.Where(c => c.IsCtor && !c.Static).ToList();

            if (ctors.Count > 0)
            {
                return ctors.FirstOrDefault(c => c.Params.Count == 0 && c.Decl?.Body is not null);
            }
        }
        return null;
    }

    // ---- where things live -------------------------------------------------------

    /// <summary>
    /// Finds every local and parameter whose address is taken -- by `&x`, by a
    /// `ref`/`out` argument, or by a pointer -- so it can be given memory
    /// rather than a register before anything reads it.
    /// </summary>
    private void ScanAddressTaken(Node n)
    {
        switch (n)
        {
            case LocalDecl { IsRef: true, Init: RefArgExpr referred }:
                MarkRefAliased(referred.Target);
                break;
            case AssignExpr { Op: null, Value: RefArgExpr { IsOut: false, Name: null } referred }:
                MarkRefAliased(referred.Target);
                break;
            case RefArgExpr ra:
                MarkAddressTaken(ra.Target);
                break;
            case UnaryExpr { Op: UnOp.AddressOf } u:
                MarkAddressTaken(u.Operand);
                break;

            // AN `in` ARGUMENT IS PASSED BY ADDRESS TOO, and the call site says
            // nothing about it -- that is the whole of what `in` is. So the
            // argument does not carry the word the scan looks for, and what the
            // call resolved to has to be asked instead.
            case CallExpr call when _b.Calls.TryGetValue(call, out MethodSymbol? target)
                                 || _b.Invocations.TryGetValue(call, out target):
                for (int i = 0; i < call.Args.Count && i < target.Params.Count; i++)
                {
                    if (target.Params[i].ReadOnly)
                    {
                        MarkAddressTaken(call.Args[i]);
                    }
                }
                break;
        }
        List<Node> children = Children(n);
        foreach (Node child in children) ScanAddressTaken(child);
        ReturnChildren(children);
    }

    /// <summary>
    /// A CELL FOR EVERY CAPTURED PARAMETER SOMETHING WRITES, holding what the
    /// caller passed: from here on the cell is the parameter, for this method
    /// and every closure over it. Found by its uses in this body and by the
    /// closures made here -- not inside them, whose parameters are their own.
    /// </summary>
    private void MakeParamCells(Node n)
    {
        if (n is Expr e && _b.Resolved.TryGetValue(e, out Sym? sym) && sym is ParamSym { Boxed: true } named)
            MakeParamCell(named, e);
        if (n is LambdaExpr lambda)
        {
            if (_b.Closures.TryGetValue(lambda, out ClosureInfo? made))
                foreach ((FieldSymbol _, Sym from) in made.Captures)
                    if (from is ParamSym { Boxed: true } captured) MakeParamCell(captured, lambda);
            return;
        }
        List<Node> children = Children(n);
        foreach (Node child in children) MakeParamCells(child);
        ReturnChildren(children);
    }

    private void MakeParamCell(ParamSym p, Node at)
    {
        if (p.Index >= _params.Length || _paramCells.ContainsKey(p.Index)) return;
        VReg cell = CellFor(at, Math.Max(_t.WordSize, Math.Max(1, p.Type.Size)), parameter: p.Index);
        // A struct parameter's bytes are its caller's: the cell holds a copy (HeapStruct).
        StoreIntoCell(cell, HeapStruct(at, _params[p.Index], p.Type), p.Type);
        _paramCells[p.Index] = cell;
    }

    /// <summary>
    /// A cell for every captured local this method has that no statement
    /// declares. One allocation each, on entry, because the cell IS the
    /// variable once something has captured it.
    /// </summary>
    private void MakeCapturedCells(Node n)
    {
        if (n is Expr e && _b.Resolved.TryGetValue(e, out Sym? sym)
            && sym is LocalSym { Boxed: true } held && DeclOf(held) is null
            && !_symCells.ContainsKey(held))
        {
            _symCells[held] = CellFor(e, Math.Max(_t.WordSize, Math.Max(1, held.Type.Size)), symbol: held);
        }

        // AND A PATTERN'S BINDING, whose only mention in the body may be inside
        // the lambda that captured it -- `owner.Canon is string canonical`
        // followed by `t => t.Name == canonical` reads the name nowhere else,
        // so nothing above would find a use of it to make the cell from.
        PatternCell(n);

        // A switch expression's arms are not among its children, only what
        // they hold: `o switch { long v => () => v * 3 }` named v nowhere else.
        if (n is SwitchExpr sx)
        {
            foreach (SwitchArm arm in sx.Arms) PatternCell(arm);
        }

        List<Node> children = Children(n);
        foreach (Node child in children) MakeCapturedCells(child);
        ReturnChildren(children);
    }

    private void PatternCell(Node n)
    {
        if (_b.PatternSym.TryGetValue(n, out LocalSym? bound) && bound.Boxed
            && DeclOf(bound) is null && !_symCells.ContainsKey(bound))
        {
            _symCells[bound] = CellFor(n, Math.Max(_t.WordSize, Math.Max(1, bound.Type.Size)), symbol: bound);
        }
    }

    /// <summary>
    /// The struct local or by-value parameter a ref local refers to, or holds
    /// a field of (PlaceOfSym): kept in one block for as long as it lives.
    /// </summary>
    private void MarkRefAliased(Expr target)
    {
        // A REF CONDITIONAL aliases both its arms' variables.
        if (target is ConditionalExpr { RefArms: true, Then: RefArgExpr thenArm, Else: RefArgExpr elseArm })
        {
            MarkRefAliased(thenArm.Target);
            MarkRefAliased(elseArm.Target);
            return;
        }
        while (target is MemberExpr { Target: { } inner } && IsStructValue(_b.TypeOf(inner)))
        {
            target = inner;
        }
        if (target is NameExpr name && _b.Resolved.TryGetValue(name, out Sym? sym)
            && sym is LocalSym { IsRef: false } or ParamSym { ByRef: false })
        {
            _refAliased.Add(sym);
        }
    }

    private void MarkAddressTaken(Expr target)
    {
        if (target is not NameExpr name || !_b.Resolved.TryGetValue(name, out Sym? sym))
        {
            return;
        }
        switch (sym)
        {
            case LocalSym { IsRef: true }:
                break;
            case LocalSym { Boxed: false } l:
                _addressTakenSyms.Add(l);
                foreach ((LocalDecl d, LocalSym s) in _b.LocalSymbols)
                {
                    if (ReferenceEquals(s, l))
                    {
                        _addressTakenLocals.Add(d);
                    }
                }
                break;
            case ParamSym { ByRef: false } p:
                _addressTakenParams.Add(p.Index);
                break;
        }
    }

    /// <summary>Every child node of a statement or expression, for the scans.</summary>
    /// <summary>Everything written inside one pair of initialiser braces.</summary>
    private static void InitChildren(InitBody body, List<Node> into)
    {
        foreach (InitAssign init in body.Inits)
        {
            if (init.Nested is InitBody nested)
            {
                InitChildren(nested, into);
            }
            else if (init.Value is Expr given)
            {
                into.Add(given);
            }
        }

        foreach (InitAdd add in body.Adds)
        {
            foreach (Expr e in add.Args)
            {
                into.Add(e);
            }
        }

        foreach (InitIndex one in body.Indexes)
        {
            foreach (Expr e in one.Args)
            {
                into.Add(e);
            }
            into.Add(one.Value);
        }
    }

    /// <summary>
    /// A node's children, into a list of this lowering's own, handed back with
    /// it emptied for the next (ReturnChildren): an iterator a node, as these
    /// walks were, was a heap object for every node of every body walked, a
    /// third of a gigabyte of a large unit's lowering.
    /// </summary>
    private List<Node> Children(Node n)
    {
        List<Node> into = _childLists.Count > 0 ? _childLists.Pop() : new List<Node>();
        ChildrenInto(n, into);
        return into;
    }

    private void ReturnChildren(List<Node> list)
    {
        list.Clear();
        _childLists.Push(list);
    }

    private readonly Stack<List<Node>> _childLists = new();

    private void ChildrenInto(Node n, List<Node> into)
    {
        switch (n)
        {
            case AstBlock b: foreach (Stmt s in b.Statements) into.Add(s); break;
            case LocalDecl d:
                if (d.Init is not null)
                {
                    into.Add(d.Init);
                }
                foreach (LocalDecl also in d.Also) into.Add(also);
                break;
            case UsingDeclStmt u: into.Add(u.Declaration); break;
            case ExprStmt e: into.Add(e.Expr); break;
            case IfStmt i:
                into.Add(i.Cond); into.Add(i.Then);
                if (i.Else is not null)
                {
                    into.Add(i.Else);
                }
                break;
            case WhileStmt w: into.Add(w.Cond); into.Add(w.Body); break;
            case LabeledStmt l: into.Add(l.Body); break;
            case DoStmt d: into.Add(d.Body); into.Add(d.Cond); break;
            case ForStmt f:
                if (f.Init is not null)
                {
                    into.Add(f.Init);
                }
                if (f.Cond is not null)
                {
                    into.Add(f.Cond);
                }
                foreach (Expr s in f.Step) into.Add(s);
                into.Add(f.Body);
                break;
            case ForeachStmt fe:
                into.Add(fe.Sequence); into.Add(fe.Body);
                if (_b.Lowered.TryGetValue(fe, out Stmt? low))
                {
                    into.Add(low);
                }
                break;
            case DeconstructStmt ds:
                if (_b.Lowered.TryGetValue(ds, out Stmt? low2))
                {
                    into.Add(low2);
                }
                break;
            case ReturnStmt r:
                if (r.Value is not null)
                {
                    into.Add(r.Value);
                }
                break;
            case YieldStmt y:
                if (y.Value is not null)
                {
                    into.Add(y.Value);
                }
                break;
            case ThrowStmt t: into.Add(t.Value); break;
            case AsmStmt asm: foreach (NameExpr name in asm.Names) into.Add(name); break;
            case SwitchStmt sw:
                into.Add(sw.Subject);
                foreach (SwitchCase c in sw.Cases)
                {
                    if (c.Pattern is not null)
                    {
                        into.Add(c.Pattern);
                    }
                    foreach (Stmt s in c.Body) into.Add(s);
                }
                break;
            case TryStmt ts:
                into.Add(ts.Body);
                // The clause itself, whose variable a lambda may capture
                // (MakeCapturedCells finds it through PatternSym), then its parts.
                foreach (CatchClause c in ts.Catches)
                {
                    into.Add(c);
                }
                if (ts.Finally is not null)
                {
                    into.Add(ts.Finally);
                }
                break;
            case CatchClause cc:
                if (cc.When is not null)
                {
                    into.Add(cc.When);
                }
                into.Add(cc.Body);
                break;
            case ThrowExpr te: into.Add(te.Value); break;
            case GotoCaseStmt gc:
                if (gc.Value is not null)
                {
                    into.Add(gc.Value);
                }
                break;
            case TupleExpr tu: foreach (Expr e in tu.Items) into.Add(e); break;
            case RangeExpr rg:
                if (rg.From is not null)
                {
                    into.Add(rg.From);
                }
                if (rg.To is not null)
                {
                    into.Add(rg.To);
                }
                break;
            case FromEndExpr fe2: into.Add(fe2.Offset); break;
            case PatternExpr p: into.Add(p.Subject); into.Add(p.Test); break;
            case SequenceExpr q: into.Add(q.Effect); into.Add(q.Value); break;
            case SuppressExpr s: into.Add(s.Operand); break;
            case MemberExpr m: into.Add(m.Target); break;
            case CallExpr c: into.Add(c.Target); foreach (Expr a in c.Args) into.Add(a); break;
            case IndexExpr ix: into.Add(ix.Target); foreach (Expr a in ix.Args) into.Add(a); break;
            case WithExpr w:
                into.Add(w.Source);
                InitChildren(w.Body, into);
                break;
            case NewExpr nw:
                foreach (Expr a in nw.Args) into.Add(a);
                if (nw.ArraySize is not null)
                {
                    into.Add(nw.ArraySize);
                }
                if (nw.Elements is not null)
                {
                    foreach (Expr e in nw.Elements) into.Add(e);
                }
                InitChildren(nw.Body, into);
                break;
            case UnaryExpr u: into.Add(u.Operand); break;
            case BinaryExpr b: into.Add(b.Left); into.Add(b.Right); break;
            case AssignExpr a: into.Add(a.Target); into.Add(a.Value); break;
            case ConditionalExpr c: into.Add(c.Cond); into.Add(c.Then); into.Add(c.Else); break;
            case CastExpr c: into.Add(c.Operand); break;
            case RefArgExpr r: into.Add(r.Target); break;
            case IsExpr i: into.Add(i.Operand); break;
            case AsExpr a: into.Add(a.Operand); break;
            case AwaitExpr a: into.Add(a.Operand); break;
            case SwitchExpr sx:
                into.Add(sx.Subject);
                foreach (SwitchArm arm in sx.Arms)
                {
                    if (arm.Value is not null)
                    {
                        into.Add(arm.Value);
                    }
                    if (arm.When is not null)
                    {
                        into.Add(arm.When);
                    }
                    into.Add(arm.Result);
                }
                break;
            case LambdaExpr l:
                if (l.Body is not null)
                {
                    into.Add(l.Body);
                }
                if (l.BlockBody is not null)
                {
                    into.Add(l.BlockBody);
                }
                break;
        }
    }

    /// <summary>The register holding a compiler-numbered slot at the given type.</summary>
    private VReg SlotReg(int slot, IrType type)
    {
        if (!_slotRegs.TryGetValue((slot, type), out VReg? r))
        {
            r = _f.NewReg(type, $"s{slot}");
            _slotRegs[(slot, type)] = r;
        }
        return r;
    }

    /// <summary>The register a local declaration lives in, made at its declaration.</summary>
    private VReg LocalReg(LocalDecl d)
    {
        if (!_localRegs.TryGetValue(d, out VReg? r))
        {
            Type t = _b.LocalType.TryGetValue(d, out Type? declared) ? declared
                   : d.Init is not null ? _b.TypeOf(d.Init) : Type.I32;
            bool boxed = _b.BoxedLocals.Contains(d);
            r = _f.NewReg(boxed || d.IsRef ? IrTypes.Word : IrTypes.Of(t), d.Name);
            _localRegs[d] = r;
            if (_b.LocalSlot.TryGetValue(d, out int slot))
            {
                _slotDecl[slot] = d;
            }
        }
        return r;
    }

    private LocalDecl? DeclOf(LocalSym l)
    {
        if (_slotDecl.TryGetValue(l.Slot, out LocalDecl? d)
            && _b.LocalSymbols.TryGetValue(d, out LocalSym? s) && ReferenceEquals(s, l))
        {
            return d;
        }
        LocalDecl? found = _b.DeclOf(l);
        if (found is not null)
        {
            _slotDecl[l.Slot] = found;
        }
        return found;
    }

    // ---- places: where an lvalue is -------------------------------------------------

    /// <summary>
    /// An assignable location. Reading and writing one is decided here, once,
    /// rather than at each of the dozen constructs that assign.
    /// </summary>
    private abstract record Place(Type Type);

    /// <summary>A value in a register: an ordinary local or parameter.</summary>
    private sealed record RegPlace(VReg Reg, Type Type) : Place(Type);

    /// <summary>
    /// A value in memory at an address plus offset: a field, an element, a
    /// cell, a slot. `Inline`: a struct held in line (FieldSymbol.Inline) --
    /// the bytes there ARE the struct, so its value is their address and a
    /// store copies bytes in.
    /// </summary>
    private sealed record MemPlace(Operand Address, long Offset, Type Type, bool Volatile = false, bool Inline = false, VReg? CovariantArray = null, FieldSymbol? Field = null) : Place(Type)
    {
        /// <summary>Its loads and stores name no field (Instr.Field): another instantiation's static, reached through a table (OtherStaticAddress).</summary>
        public bool Untagged { get; init; }
    }

    /// <summary>
    /// A field's name as the IR carries it on the loads and stores of it
    /// (Instr.Field): ONE NAME FOR EVERY INSTANTIATION THAT SHARES A COPY --
    /// `Box<string>.Items` stored by a program's own code and read by the
    /// shared getter `Box<__canon>.Get` are one field of one layout, and named
    /// two ways the owned-field rules judged the getter's read against
    /// another field: the store's was owned, and freed a list the getter had
    /// handed out. Named by the copy the instantiation shares (Decl.Canon).
    /// </summary>
    private static string FieldKey(FieldSymbol f) => f.KeyMade ??= FieldOwnerKey(f.Owner) + "::" + f.Name;

    /// <summary>
    /// The type a field key names as its owner (FieldKey): the copy a shared
    /// instantiation shares (Decl.Canon), or the type itself. Its descriptor
    /// symbol, "t_" and this, is what a class descriptor lists as a shared
    /// copy of its chain (DataItem.SharedCopies), so the owned-field maps
    /// find the fields keyed by it.
    /// </summary>
    private static string FieldOwnerKey(TypeSymbol t) => t.Decl is { Canon: string canon } ? Escaped(canon) : TypeKey(t);

    /// <summary>
    /// WHICH FIELD A LOAD OR STORE IS, for region inference (Instr.Family):
    /// an instance field of a class, accessed at its own offset from the
    /// object's start -- as C# compiles `o.f`, the object of the class or of
    /// one derived from it. Named by its declaring class and its name; a
    /// specialisation of a generic class by its template and arity, so the
    /// shared copy's code and a copy's own name one field one way. Null for
    /// a static, a struct's field (held in a local, an array or a class:
    /// reached through an address into something), and an access at any
    /// other offset: what region inference cannot know the class of.
    /// And null for a field that holds no reference: a family names a
    /// REFERENCE field, so a load of one that finds a word never read as a
    /// reference is a load from an object of another class, which reads
    /// nothing (RegionEscape.Loaded). A number, an address kept as one
    /// among them, stays the untyped word's, "the unknown object at most".
    /// </summary>
    private static string? FieldFamily(FieldSymbol f, long offset)
    {
        if (f.Static || f.Owner.Kind != TypeKind.Class || f.Inline || f.Offset <= 0 || offset != f.Offset || HoldsNumber(f.Type)) return null;
        if (f.FamilyMade is string made) return made;
        TypeSymbol owner = f.Owner;
        string declaring = owner.Decl is { Specialised: true, Template: string template } d ? template + "`" + d.TemplateArgs.Count : TypeKey(owner);
        return f.FamilyMade = declaring + "::" + f.Name;
    }

    /// <summary>
    /// A number and only that: no class, struct or array, nothing nullable,
    /// and not `object` or a type parameter, which may hold a reference
    /// (Prim.Any). An enum is its number.
    /// </summary>
    private static bool HoldsNumber(Corsac.Lang.Type ty)
        => !ty.IsArray && !ty.IsNullableValue && ty.Symbol is not { Kind: TypeKind.Class or TypeKind.Interface or TypeKind.Struct }
            && ty.Prim is Prim.Bool or Prim.I8 or Prim.I16 or Prim.I32 or Prim.I64 or Prim.U8 or Prim.U16 or Prim.U32 or Prim.U64
                or Prim.NInt or Prim.NUInt or Prim.F32 or Prim.F64 or Prim.Char;

    /// <summary>
    /// Whether a field's loads and stores carry it (Instr.Field): a reference,
    /// held by a class or statically. NOT ONE AN OBJECT MAY HAVE COPIED BY
    /// BYTES (TypeDecl.MemberwiseCopied, somewhere in its class's chain):
    /// object.MemberwiseClone puts what it holds in a second object with no
    /// store of the field, and a field the analyses found owned would free
    /// what the copy still holds. A field of a class above the one that
    /// copies is refused where the copy is made (EmitMemberwiseClone).
    /// </summary>
    private bool TagsField(FieldSymbol f) => HoldsReference(f.Type) && (f.Static || f.Owner.Kind == TypeKind.Class && !CopiedChain(f.Owner));

    /// <summary>
    /// Whether a class or one of its bases is one whose code may copy its
    /// objects by bytes (TypeDecl.MemberwiseCopied), or one that says its
    /// fields OWN NOTHING ([FieldsOwnNothing]): they hold only what the
    /// object was handed, as a `yield` method's machine does -- LINQ's
    /// iterator classes (Enumerable.Iterator). Untagged, no field of it is
    /// ever one the analyses find owns what it holds, so freeing such an
    /// object frees it alone, and the lifetime rules may take one made by
    /// a function for the box it hands back holding its parameter
    /// (Escape.ClassMadeHere).
    /// </summary>
    private static bool CopiedChain(TypeSymbol t)
    {
        for (TypeSymbol? s = t; s is not null; s = s.Base)
        {
            if (s.Decl?.MemberwiseCopied == true || s.Decl?.Attributes.Contains("FieldsOwnNothing") == true) return true;
        }
        return false;
    }

    private VReg LoadPlace(Place p)
    {
        switch (p)
        {
            case RegPlace r:
                return r.Reg;
            case MemPlace { Inline: true } held:
            {
                // A struct held in line: the value is where its bytes are.
                // Every consumer that keeps it copies it (EvalAs, CopyStruct),
                // as it copies any struct it did not just make.
                if (held.Volatile)
                {
                    _e.Emit(Opcode.CompilerFence, null);
                }
                VReg basis = RegOf(held.Address);
                return held.Offset == 0 ? basis : _e.Binary(Opcode.Add, basis, held.Offset);
            }
            case MemPlace m:
            {
                IrType it = IrTypes.Of(m.Type);
                VReg v = _e.Load(it, m.Address, m.Offset, LoadSize(m.Type), !m.Type.IsUnsigned && m.Type.Prim != Prim.Bool);
                if (m.Field is FieldSymbol read && !m.Untagged && TagsField(read)) _e.Block.Instrs[^1].Field = FieldKey(read);
                if (m.Field is FieldSymbol readFamily && !m.Untagged && m.Address is RegOperand) _e.Block.Instrs[^1].Family = FieldFamily(readFamily, m.Offset);
                if (NeverAddress(m.Type)) _e.Block.Instrs[^1].Number = true;
                // A VOLATILE READ IS AN ACQUIRE, and a volatile write a release
                // (ECMA-335 I.12.6.7), which x86's ordering gives every load
                // and store: no later access passes a load, no store passes
                // an earlier one, and the streaming stores end in an sfence
                // (StreamEnd). What is left is the optimiser's to keep -- a
                // compiler fence, as .NET's JIT emits nothing on x86 and x64.
                // `lock or [esp]` after each read and before each write was a
                // locked bus cycle for an ordering the processor already
                // keeps; and it never ordered a write before a later read (no
                // volatile access does, in C#: Interlocked or MemoryBarrier).
                if (m.Volatile)
                {
                    _e.Emit(Opcode.CompilerFence, null);
                }
                // A readonly static table's value: its length known (BoundsCheck).
                if (m.Field is FieldSymbol { Static: true } table && !m.Untagged && TableLength(table) is int tableLength) _knownLengths[v] = tableLength;
                return v;
            }
            default:
                throw new InvalidOperationException();
        }
    }

    private void StorePlace(Place p, VReg value)
    {
        switch (p)
        {
            case RegPlace r:
                _e.CopyTo(r.Reg, RegOperand.Of(value));
                break;
            case MemPlace { Inline: true, Volatile: false, Address: SlotOperand home } framed:
            {
                // Into a struct's storage in the frame (_structHomes): its
                // bytes, with no barrier and no card.
                VReg into = RegOf(home);
                if (framed.Offset != 0) into = _e.Binary(Opcode.Add, into, framed.Offset);
                // A tree's blocks each copied into its own (CopyIntoTree).
                if (HasStructFields(StructOf(framed.Type))) CopyIntoTree(into, value, StructOf(framed.Type));
                else if (into != value) _e.Emit(Opcode.MemCopy, null, R(into), R(value), Imm(Math.Max(1, StructOf(framed.Type).InstanceSize), IrTypes.Word));
                break;
            }
            case MemPlace { Inline: true } tree when !_storingFlat && HasStructFields(StructOf(tree.Type)):
            {
                // A STRUCT HOLDING ANOTHER BY POINTER, written through a
                // reference to it (a `ref`, a struct's `this`): its bytes as
                // any inline struct's, its pointers then put back -- the
                // place keeps its own blocks, written over in turn -- never
                // the value's blocks shared, so `r = y; r.Inner.X = 1;`
                // leaves y alone. Barriered: the place may be the heap's.
                TypeSymbol sym = StructOf(tree.Type);
                VReg basis = RegOf(tree.Address);
                VReg into = tree.Offset == 0 ? basis : _e.Binary(Opcode.Add, basis, tree.Offset);
                List<(FieldSymbol Field, VReg Mine)> kept = new();
                foreach (FieldSymbol f in PointerHeldStructs(sym)) kept.Add((f, _e.Load(IrTypes.Word, into, f.Offset)));
                _storingFlat = true;
                try { StorePlace(new MemPlace(R(into), 0, tree.Type, tree.Volatile, true), value); }
                finally { _storingFlat = false; }
                foreach ((FieldSymbol f, VReg mine) in kept)
                {
                    MemPlace field = new(R(into), f.Offset, f.Type);
                    ReferenceBarrier(field, mine);
                    _e.Store(R(into), R(mine), f.Offset, _t.WordSize);
                    CardMark(field, mine);
                    VReg theirs = _e.Load(IrTypes.Word, value, f.Offset);
                    StorePlace(new MemPlace(R(mine), 0, f.Type, false, true), theirs);
                }
                break;
            }
            case MemPlace { Inline: true } held:
            {
                // Its bytes copied in from the value's: no pointer stored,
                // nothing made. Each reference in it is written over as any
                // stored reference is: the old one reported to a marking
                // collector first, the card marked after.
                if (held.Volatile)
                {
                    _e.Emit(Opcode.CompilerFence, null);
                }
                VReg basis = RegOf(held.Address);
                VReg into = held.Offset == 0 ? basis : _e.Binary(Opcode.Add, basis, held.Offset);
                int bytes = Math.Max(1, StructOf(held.Type).InstanceSize);
                List<(int Offset, VReg Value)> references = new();
                // A STRUCT'S REFERENCES STORED AS SEQUENCES, where stores are
                // (StoreSequences): each written alone first, barrier and card
                // with it, as a field is, and then the bytes copied over them
                // with the same words. A stop between a barrier's test and a
                // copy that takes the whole struct at once would let the copy
                // land over a reference nobody reported.
                if (MakesStoreSequences)
                {
                    foreach ((int offset, Type type) in TracedFields(StructOf(held.Type), 0))
                    {
                        if (!MayHoldReference(type)) continue;
                        VReg word = _e.Load(IrTypes.Word, value, offset);
                        MemPlace place = new(R(into), offset, type);
                        ReferenceBarrier(place, word);
                        _e.Store(R(into), R(word), offset, _t.WordSize);
                        CardMark(place, word);
                    }
                    _e.Emit(Opcode.MemCopy, null, R(into), R(value), Imm(bytes, IrTypes.Word));
                    break;
                }
                foreach ((int offset, Type type) in TracedFields(StructOf(held.Type), 0))
                {
                    if (!MayHoldReference(type)) continue;
                    VReg word = _e.Load(IrTypes.Word, value, offset);
                    references.Add((offset, word));
                    ReferenceBarrier(new MemPlace(R(into), offset, type), word);
                    CardMarkAhead(new MemPlace(R(into), offset, Type.String), word);
                }
                _e.Emit(Opcode.MemCopy, null, R(into), R(value), Imm(bytes, IrTypes.Word));
                foreach ((int offset, VReg word) in references)
                {
                    CardMark(new MemPlace(R(into), offset, Type.String), word);
                }
                break;
            }
            case MemPlace m:
                // A release: x86 keeps every store after the accesses before
                // it (LoadPlace's acquire).
                if (m.Volatile)
                {
                    _e.Emit(Opcode.CompilerFence, null);
                }
                if (m.CovariantArray is VReg array)
                {
                    StoreCheck(array, value, m.Type);
                }
                // A STRUCT FIELD HELD BY POINTER IS WRITTEN IN ITS OWN BLOCK:
                // the value's bytes copied into the block the field holds
                // (a tree of the frame's, an object's), barriered there as
                // any struct held in line is -- never the field pointed at
                // another block, which left a frame tree holding a heap block
                // its in-place copies then wrote with no barrier, and `ref
                // var r = ref o.In; o.In = v;` with r on the old one. A field
                // holding no block yet gets a heap copy, as before.
                if (IsStructValue(m.Type) && value.Type == IrTypes.Word && m.Field is FieldSymbol { Inline: false } && !m.Volatile)
                {
                    VReg mine = _e.Load(IrTypes.Word, m.Address, m.Offset, LoadSize(m.Type));
                    Block copyIn = _f.NewBlock("fieldcopy");
                    Block fresh = _f.NewBlock("fieldnew");
                    Block done = _f.NewBlock("fielddone");
                    _e.Branch(R(mine), copyIn, fresh);
                    _e.SetBlock(copyIn);
                    StorePlace(new MemPlace(R(mine), 0, m.Type, false, true), value);
                    _e.Jump(done);
                    _e.SetBlock(fresh);
                    StorePlace(new MemPlace(m.Address, m.Offset, m.Type, false, false) { Field = null }, value);
                    _e.Jump(done);
                    _e.SetBlock(done);
                    break;
                }
                // A struct kept as a pointer in memory is a block of the heap,
                // not a caller's result buffer (HeapStruct).
                if (IsStructValue(m.Type)) value = HeapStruct(_decl ?? (Node)new MethodDecl { Name = "", Line = 0, Col = 0 }, value, m.Type);
                ReferenceBarrier(m, value);
                CardMarkAhead(m, value);
                _e.Store(m.Address, RegOperand.Of(value), m.Offset, LoadSize(m.Type));
                if (m.Field is FieldSymbol written && !m.Untagged && TagsField(written)) _e.Block.Instrs[^1].Field = FieldKey(written);
                if (m.Field is FieldSymbol writtenFamily && !m.Untagged && m.Address is RegOperand) _e.Block.Instrs[^1].Family = FieldFamily(writtenFamily, m.Offset);
                CardMark(m, value);
                break;
        }
    }

    /// <summary>
    /// THE WRITE BARRIER. A collector that marks while the program runs must
    /// hear of every reference the program overwrites, or an object reachable
    /// when the mark began can be unlinked from under it and swept while
    /// still in use. So a store of anything that may be a reference is
    /// preceded by one load and one branch -- <c>Runtime.Marking</c>, zero
    /// except while such a mark is under way -- and, when it is set, a call
    /// to <c>Runtime.WriteBarrier(slot, value)</c>, which reads what is about
    /// to be overwritten. A store into a freshly made object overwrites
    /// nothing and has no barrier: those go straight to the builder and not
    /// through here.
    ///
    /// A store through a pointer to a local is reported too; the collector
    /// reads a number that is not a reference as exactly that.
    /// </summary>
    private void ReferenceBarrier(MemPlace m, VReg value)
    {
        if (!MayHoldReference(m.Type) || value.Type != IrTypes.Word || _inBarrier)
        {
            return;
        }
        if (!_b.Types.TryGetValue(RuntimeType, out TypeSymbol? rt))
        {
            return;
        }
        FieldSymbol? flag = rt.Fields.FirstOrDefault(f => f.Static && f.Name == "Marking");
        MethodSymbol? barrier = RuntimeMethod("WriteBarrier", 2);
        if (flag is null || barrier is null)
        {
            return;                         // a runtime with no concurrent collector
        }
        // The collector's own code stores no references it needs to hear of,
        // and must not call itself.
        if (_method is { Owner.Name: "Gc" or "GcThreads" or "GcLock" or "GcRoots" or "HeapChunks" or "Runtime" or "Platform" })
        {
            return;
        }

        Require(barrier);
        // AND ITS VALUE FORM, which the optimiser makes of a barrier whose
        // object it keeps in registers (ScalarObjects); present, so that it can.
        if (RuntimeMethod("WriteBarrierValues", 2) is MethodSymbol values)
        {
            Require(values);
        }
        RequireSequenceRoutines();
        _statics.Add(flag);

        Block report = _f.NewBlock("barrier");
        Block store = _f.NewBlock("stored");
        VReg marking = Numbered(_e, _e.Load(IrType.I32, new SymOperand(StaticSymbol(flag)), 0, 4));
        _e.Branch(marking, report, store);

        _e.SetBlock(report);
        _inBarrier = true;
        VReg slot = RegOf(m.Address);
        if (m.Offset != 0)
        {
            slot = _e.Binary(Opcode.Add, slot, m.Offset);
        }
        // The runtime declares both as `long`; an address is not a signed thing.
        VReg a = IrTypes.Of(barrier.Params[0].Type) == IrType.I64 && slot.Type != IrType.I64 ? _e.Unary(Opcode.ZExt32, slot) : slot;
        VReg b = IrTypes.Of(barrier.Params[1].Type) == IrType.I64 && value.Type != IrType.I64 ? _e.Unary(Opcode.ZExt32, value) : value;
        _e.Call(CallLabel(barrier), IrType.Void, R(a), R(b));
        _inBarrier = false;
        _e.Jump(store);
        _e.SetBlock(store);
    }

    private bool _inBarrier;

    /// <summary>
    /// Whether this compile's reference stores are made as sequences
    /// (StoreSequences): asked, on i386 or in long mode, of a runtime with a
    /// concurrent collector's barrier and a card table, which the sequences
    /// read.
    /// </summary>
    /// <summary>
    /// What the store sequences call (X86Backend and X64Backend, "THE STORE SEQUENCES"):
    /// Runtime.WriteBarrier, and the three routines that report, store and
    /// mark the card while a mark is under way. The backend writes the stubs
    /// only into a module that has all four, and a program compiled whole,
    /// with no link to keep them, had only the first: its stubs were never
    /// written, and its calls of them did not link.
    /// </summary>
    private void RequireSequenceRoutines()
    {
        if (!MakesStoreSequences) return;
        foreach ((string name, int arity) in new[] { ("WriteBarrier", 2), ("WriteBarrierStore", 2), ("WriteBarrierExchange", 2), ("WriteBarrierCompareExchange", 3) })
            if (RuntimeMethod(name, arity) is MethodSymbol routine) Require(routine);
    }

    private bool MakesStoreSequences
        => StoreSequences && _t.Name is "x86" or "x86-64" && _b.Types.TryGetValue(RuntimeType, out TypeSymbol? rt)
            && rt.Fields.Any(f => f.Static && f.Name == "Marking") && rt.Fields.Any(f => f.Static && f.Name == "Cards")
            && RuntimeMethod("WriteBarrier", 2) is not null;

    /// <summary>
    /// Whether an array whose elements are written as this type may be one
    /// of a type derived from it, so that a store into it must be checked:
    /// object, an interface, a class that is not sealed. Not a sealed class
    /// or a string -- nothing derives from them -- nor a value type; and not
    /// a type parameter's, which in shared generic code is a word of any
    /// type: List&lt;T&gt; stores into its T[] at every Add, and the check
    /// there would cost every list on a slow processor what .NET's own
    /// shared code pays (a departure recorded in X86-BACKEND.md).
    /// </summary>
    private static bool MayBeCovariant(Type element)
        => element.ParamName is null && !element.IsNullableValue && !element.IsPointer
        && (element.Prim == Prim.Any
            || element.Symbol is { Kind: TypeKind.Interface }
            || element.Symbol is { Kind: TypeKind.Class } c && c.Decl is { } d && !d.Mods.HasFlag(Mods.Sealed) && !c.Structural);

    /// <summary>
    /// THE COVARIANT STORE'S CHECK: a value stored into an array that may be
    /// one of a derived element type. Nothing when the value is null or the
    /// array is exactly the type written -- one load and one compare -- and
    /// otherwise Runtime.ArrayStoreCheck, which refuses a Cat stored into a
    /// Dog[] held as an Animal[] with ArrayTypeMismatchException.
    /// </summary>
    private void StoreCheck(VReg array, VReg value, Type element)
    {
        if (RuntimeMethod("ArrayStoreCheck", 2) is not MethodSymbol check || value.Type != IrTypes.Word)
        {
            return;
        }
        Block notNull = _f.NewBlock("stchk");
        Block slow = _f.NewBlock("stslow");
        Block done = _f.NewBlock("stdone");
        _e.Branch(value, notNull, done);
        _e.SetBlock(notNull);
        VReg vt = _e.Load(IrTypes.Word, array, 0);
        VReg exact = _e.Address(SequenceDescriptor(ElementKey(element), ElementStride(element), isString: false, elementType: element), _t.DescriptorBytes);
        Block byElement = _f.NewBlock("stelem");
        _e.Branch(_e.Binary(Opcode.Eq, R(vt), R(exact), IrType.I32), done, byElement);
        // OR THE VALUE IS EXACTLY THE ARRAY'S ELEMENT, or the array holds
        // any object: what a shared generic copy's T[] -- a string[] since
        // it reads its arguments (TypeContext) -- meets at every List.Add,
        // never the type written there.
        _e.SetBlock(byElement);
        int w = _t.WordSize;
        VReg held = ReadRef(_e, vt, AtAnchor(DescElement), DataField.Identity, nullable: true);
        Block compare = _f.NewBlock("stsame");
        Block named = _f.NewBlock("stnamed");
        _e.Branch(held, named, done);
        // AN ARRAY OF OBJECT takes any reference: its element is object's own
        // descriptor (ElementIdentity).
        _e.SetBlock(named);
        _e.Branch(_e.Binary(Opcode.Eq, R(held), R(_e.Address(ObjectDescriptor())), IrType.I32), done, compare);
        _e.SetBlock(compare);
        VReg described = _e.Binary(Opcode.Sub, _e.Load(IrTypes.Word, value, 0), _t.DescriptorBytes);
        _e.Branch(_e.Binary(Opcode.Eq, R(held), R(described), IrType.I32), done, slow);
        _e.SetBlock(slow);
        Require(check);
        _e.Call(CallLabel(check), IrType.Void, R(AsParam(array, check.Params[0].Type)), R(AsParam(value, check.Params[1].Type)));
        _e.Jump(done);
        _e.SetBlock(done);
    }

    /// <summary>
    /// A coroutine saves its frame into its machine at each suspension and
    /// marks the machine's cards there (AsyncTransform), when the runtime has
    /// cards: the helper it calls is then part of the program.
    /// </summary>
    private void RequireCardMarkObject()
    {
        if (_b.Types.TryGetValue(RuntimeType, out TypeSymbol? rt) && rt.Fields.Any(f => f.Static && f.Name == "Cards")
            && RuntimeMethod("CardMarkObject", 1) is MethodSymbol helper)
        {
            Require(helper);
        }
        // And what it reports of the machine before saving over it, while a
        // collection marks (Runtime.ShadeObject).
        if (RuntimeMethod("ShadeObject", 1) is MethodSymbol shade) Require(shade);
    }

    /// <summary>
    /// The mark before the store as well, where a thread can be stopped
    /// between the two (CardMarkBefore): nothing elsewhere.
    /// </summary>
    private void CardMarkAhead(MemPlace m, VReg value)
    {
        if (CardMarkBefore) CardMark(m, value);
    }

    /// <summary>
    /// THE CARD MARK, after the store, as a generational collector needs it:
    /// the byte for the kilobyte the reference went into is set, so the next
    /// minor collection reads that kilobyte for pointers old objects hold into
    /// young ones (Gc, generations). A load of <c>Runtime.Cards</c>, a test, a
    /// shift, an add and a byte store; nothing when the table is 0 -- a
    /// freestanding image, a 64-bit one, one whose collector has no
    /// generations. After, not before: a collection that clears the card
    /// between a mark and the store it stands for would miss the store --
    /// and in an image whose threads stop anywhere, before as well
    /// (CardMarkBefore, CardMarkAhead).
    /// Where the Marking test is omitted -- the collector's own code, a
    /// runtime without Cards -- so is this. (The table is there on both
    /// targets where the kernel commits memory on first touch -- and, in long
    /// mode, the image and its stack lie in the 47 bits a table covers:
    /// Gc.StartGenerations.)
    /// </summary>
    private void CardMark(MemPlace m, VReg value)
    {
        if (!MayHoldReference(m.Type) || value.Type != IrTypes.Word)
        {
            return;
        }
        CardMarkAt(m.Address, m.Offset);
    }

    /// <summary>
    /// A reference written straight into a block being made -- an array's
    /// elements, a box, a cell, a struct's own block, a state machine's
    /// fields -- which takes no barrier (the block is new: nothing in it is
    /// overwritten) but DOES take the card mark. A collection can fall
    /// between the block's allocation and these stores, and find it and make
    /// it old; the stores that follow are old-to-young pointers like any
    /// other, and the card is how the next minor collection hears of them.
    /// </summary>
    private void StoreNew(VReg block, VReg value, long offset, Type type, FieldSymbol? field = null)
    {
        if (IsStructValue(type)) value = HeapStruct(_decl ?? (Node)new MethodDecl { Name = "", Line = 0, Col = 0 }, value, type);
        CardMarkAhead(new MemPlace(R(block), offset, type), value);
        _e.Store(R(block), R(value), offset, LoadSize(type));
        if (field is not null && TagsField(field)) _e.Block.Instrs[^1].Field = FieldKey(field);
        if (field is not null) _e.Block.Instrs[^1].Family = FieldFamily(field, offset);
        CardMark(new MemPlace(R(block), offset, type), value);
    }

    /// <summary>
    /// THE FIRST VALUE INTO A CAPTURED VARIABLE'S CELL, with the cell's card
    /// as StoreNew has a new block's: what is evaluated, or copied to the
    /// heap (HeapStruct), between the cell's allocation and this store may
    /// collect and make the cell old, and the value stored is then an old
    /// block's pointer to a young one, which the next minor collection hears
    /// of by the card alone. No barrier: the cell is new and holds nothing.
    /// A struct's block is a pointer whatever the struct holds, so its card
    /// is set whatever its type says of references.
    /// </summary>
    private void StoreIntoCell(VReg cell, VReg value, Type type)
    {
        bool pointer = IsStructValue(type) && value.Type == IrTypes.Word;
        if (CardMarkBefore) { if (pointer) CardMarkAt(R(cell), 0); else CardMark(new MemPlace(R(cell), 0, type), value); }
        _e.Store(R(cell), R(value), 0, LoadSize(type));
        if (pointer) CardMarkAt(R(cell), 0); else CardMark(new MemPlace(R(cell), 0, type), value);
    }

    /// <summary>StoreNew for a word the caller knows is a reference -- a struct's block, an object.</summary>
    private void StoreNewReference(VReg block, VReg value, long offset)
    {
        if (CardMarkBefore) CardMarkAt(R(block), offset);
        _e.Store(R(block), R(value), offset, _t.WordSize);
        CardMarkAt(R(block), offset);
    }

    private void CardMarkAt(Operand address, long offset)
    {
        if (_inBarrier)
        {
            return;
        }
        if (!_b.Types.TryGetValue(RuntimeType, out TypeSymbol? rt)
            || rt.Fields.FirstOrDefault(f => f.Static && f.Name == "Cards") is not FieldSymbol cards)
        {
            return;
        }
        // NOT IN THE COLLECTOR'S AND THE RUNTIME'S OWN CODE -- EXCEPT A STATIC'S
        // STORE. A minor collection reads only the statics' cards that are
        // set (Gc.ScanStatics), so a reference stored into a static with no
        // card is one it never sees: Runtime's stop signal and CRC tables,
        // a bare-metal Platform's console. The mark is a byte stored into
        // the card table, committed for the statics from the moment it
        // exists (Gc.StartGenerations), and calls nothing.
        if (_method is { Owner.Name: "Gc" or "GcThreads" or "GcLock" or "GcRoots" or "HeapChunks" or "Runtime" or "Platform" }
            && address is not SymOperand)
        {
            return;
        }
        if (RuntimeMethod("CardMark", 1) is not MethodSymbol mark)
        {
            return;
        }
        // A CALL UNTIL THE LAST PASS, which writes it out (CardMarks): to the
        // lifetime passes it is a note to the collector, as the barrier is.
        _statics.Add(cards);
        Require(mark);
        VReg slot = RegOf(address);
        if (offset != 0)
        {
            slot = _e.Binary(Opcode.Add, slot, offset);
        }
        VReg arg = IrTypes.Of(mark.Params[0].Type) == IrType.I64 && slot.Type != IrType.I64 ? _e.Unary(Opcode.ZExt32, slot) : slot;
        _e.Call(CallLabel(mark), IrType.Void, R(arg));
    }

    /// <summary>Whether a stored value of this type may be a reference the collector follows.</summary>
    private bool MayHoldReference(Type t)
        => LoadSize(t) == _t.WordSize && !t.IsPointer
        && (HoldsReference(t) || t.ParamName is not null || t.Prim is Prim.Any);

    /// <summary>
    /// A NUMBER THAT IS NEVER AN ADDRESS, for region inference (VReg.Number,
    /// Instr.Number): on a 32-bit target a pointer and an int are both I32,
    /// and an int handed to a callee that throws, or widened to a long, read
    /// as an address that escapes. Bool, char, the integers of thirty-two
    /// bits or fewer, float, double, and an enum held in one of those. Not a
    /// long or a nint -- the runtime keeps addresses in both -- nor a
    /// pointer, a reference, an array, a nullable's cell, a struct or a type
    /// parameter. An address is never cast to an int here; the runtime goes
    /// through nint.
    /// </summary>
    private static bool NeverAddress(Type t)
    {
        if (t.IsPointer || t.IsArray || t.IsReference || t.IsNullableValue || t.ParamName is not null || t.Function is not null) return false;
        if (t.IsEnumValue) return t.Symbol!.EnumUnderlying is not (Prim.I64 or Prim.U64 or Prim.NInt or Prim.NUInt);
        return t.Symbol is null && t.Prim is Prim.Bool or Prim.Char or Prim.I8 or Prim.I16 or Prim.I32
            or Prim.U8 or Prim.U16 or Prim.U32 or Prim.F32 or Prim.F64;
    }

    /// <summary>
    /// THE COUNT A STRING OR A SEQUENCE KEEPS in its header, read: a number,
    /// never an address (Instr.Number), as a field of int is. Unmarked, a
    /// string's Length on a 32-bit target was a word read out of the string
    /// for region inference -- whatever its summary said the string's words
    /// held -- and a sum of lengths handed back from a boundary carried
    /// objects to its caller: 1290's Work answered Sum(s) plus a row's
    /// name's Length, and its rows, merged with the strings in Sheet.Make's
    /// summary, were the unknown object's in Run when the total was printed.
    /// </summary>
    private VReg CountOf(Builder e, VReg of)
        => Numbered(e, e.Load(IrType.I32, of, _t.ArrayCountOffset));

    /// <summary>
    /// A LOAD JUST MADE, MARKED A NUMBER (Instr.Number) where `number` says
    /// it is never an address: a type's flags, depth or entry count read
    /// from its descriptor; a Nullable's has-value byte; a box's value of a
    /// number type (NeverAddress); a float's bits; a string's characters; an
    /// iterator's state or a view's cursor; a machine's size; errno. Region
    /// inference takes an unmarked word read out of an object for whatever
    /// that object's words hold -- on a 32-bit target an int and an address
    /// are one word -- and a number made from one carried objects wherever
    /// it went (1290's string Length). Only `read`, the load the builder
    /// made last, is marked.
    /// </summary>
    private static VReg Numbered(Builder e, VReg read, bool number = true)
    {
        Instr last = e.Block.Instrs[^1];
        if (number && last.Op == Opcode.Load && ReferenceEquals(last.Dest, read)) last.Number = true;
        return read;
    }

    /// <summary>How many bytes a value of a type occupies in memory.</summary>
    private int LoadSize(Type t) => Math.Max(1, t.Size);

    /// <summary>
    /// A NEW CELL FOR A CAPTURED VARIABLE NO STATEMENT DECLARES, where its
    /// declaration runs -- a pattern's binding, an `out var` -- as a foreach's
    /// cursor has one each time round: every entry of the scope it is
    /// declared in is a new variable (C#), and a lambda keeps the one it was
    /// made with. The cell made once on entry (MakeCapturedCells) was every
    /// lap's: `if (o is not IrArchive archive) continue; ... () =>
    /// archive.ReadBody(key)` gave each body the last unit's archive, and the
    /// compiler built by itself failed to link ("Missing IR record"); an `out
    /// int v` in a loop gave every lambda the last v. Not one in the method's
    /// environment block, which only a call-only local function reads, within
    /// the lap.
    /// </summary>
    private void FreshCell(Node at, LocalSym named, VReg cell)
    {
        // NOR ONE MADE AT THE TOP OF ITS BLOCK, ahead of the block's local
        // functions, whose closures hold that cell (UndeclaredIn): Peephole's
        // `LiveOut(m, out int[] liveIn)` and the local function Jumped reading
        // liveIn -- made again at the `out`, the closure read the empty one.
        if (_symCellsMade.Contains(named)) return;
        if (_env is { } env && env.Syms.ContainsKey(named)) return;
        _e.CopyTo(cell, RegOperand.Of(Allocate(at, Math.Max(_t.WordSize, Math.Max(1, named.Type.Size)))));
    }

    /// <summary>
    /// THE CAPTURED VARIABLES NO STATEMENT DECLARES THAT A BLOCK'S OWN
    /// STATEMENTS DECLARE: a pattern's binding or an `out var` anywhere in
    /// them, but not inside a nested block, a loop, a lambda or a local
    /// function -- each of those is a scope entered again, or later, and its
    /// variables are made new there (FreshCell). Their cells are made at the
    /// top of the block when it has local functions, as its declared locals'
    /// are, and so before the closures that hold them.
    /// </summary>
    private void UndeclaredIn(Node n, List<LocalSym> into)
    {
        if (n is AstBlock or LambdaExpr or LocalDecl { LocalFunction: true } or ForeachStmt or WhileStmt or DoStmt or ForStmt) return;
        if (_b.PatternSym.TryGetValue(n, out LocalSym? bound) && bound.Boxed && DeclOf(bound) is null) into.Add(bound);
        if (n is SwitchExpr sx)
        {
            foreach (SwitchArm arm in sx.Arms)
            {
                if (_b.PatternSym.TryGetValue(arm, out LocalSym? armBound) && armBound.Boxed && DeclOf(armBound) is null) into.Add(armBound);
            }
        }
        if (n is RefArgExpr { Name: not null, Target: NameExpr name } && _b.Resolved.TryGetValue(name, out Sym? sym)
            && sym is LocalSym { Boxed: true } declared && DeclOf(declared) is null) into.Add(declared);
        List<Node> children = Children(n);
        foreach (Node child in children) UndeclaredIn(child, into);
        ReturnChildren(children);
    }

    /// <summary>FreshCell for the variable an expression names, when it is one.</summary>
    private void FreshCell(Node at, Expr named)
    {
        if (named is NameExpr name && _b.Resolved.TryGetValue(name, out Sym? sym) && sym is LocalSym { Boxed: true } local
            && DeclOf(local) is null && _symCells.TryGetValue(local, out VReg? cell) && cell is not null)
            FreshCell(at, local, cell);
    }

    /// <summary>
    /// Where a pattern's binding goes: the slot it was given, or the heap cell
    /// it was given instead when a lambda captured it.
    /// </summary>
    private void BindPattern(Node at, int slot, Type held, VReg value)
    {
        _b.PatternSym.TryGetValue(at, out LocalSym? named);
        bool structValue = IsStructValue(held) && value.Type == IrTypes.Word;
        // A STRUCT BOUND BY A PATTERN IS A COPY, as C# makes it: the operand
        // may be a variable's own storage (StructHome), written over in place
        // by the variable's next assignment -- `if (x is var v) { x = y; }`
        // left v with y. Made where the binding keeps a pointer (a cell, a
        // slot holding the address); a name with its own storage is bound by
        // a copy into that.
        if (named is not null && named.Boxed && _symCells.TryGetValue(named, out VReg? cell) && cell is not null)
        {
            if (structValue && !_heapStructs.Contains(value)) value = CopyStruct(at, value, StructOf(held), frame: true);
            FreshCell(at, named, cell);
            StoreIntoCell(cell, HeapStruct(at, value, held), held);
            return;
        }

        // A NAME WHOSE ADDRESS IS TAKEN LIVES IN THE FRAME (StorageOfSym), and
        // is written there: `F() is not int slot && !d.TryGetValue(k, out
        // slot)` hands slot's address to the call, and the pattern's value,
        // put in the register its number names, was never read -- every read
        // went to the frame, holding whatever an earlier lap's call wrote.
        // The compiler built by itself numbered interface slots so.
        if (named is not null && _addressTakenSyms.Contains(named) && StorageOfSym(named, at) is MemPlace place)
        {
            if (structValue && !_heapStructs.Contains(value)) value = CopyStruct(at, value, StructOf(held), frame: true);
            StorePlace(place, value);
            return;
        }

        // A STRUCT NAME WITH ITS OWN STORAGE (SymHome), by its slot and
        // type as every read of it finds it (StorageOfSym): a copy into it.
        if (structValue && HomedStruct(held))
        {
            StorePlace(new MemPlace(new SlotOperand(SymHome(slot, held)), 0, held, false, true), value);
            return;
        }

        if (structValue && !_heapStructs.Contains(value)) value = CopyStruct(at, value, StructOf(held), frame: true);
        _e.CopyTo(SlotReg(slot, IrTypes.Of(held)), RegOperand.Of(value));
    }

    /// <summary>
    /// A binder-made local written by number -- a pattern's or a switch's
    /// subject -- where every read of it finds it (StorageOfSym): a struct
    /// with its own storage (SymHome) by a copy into that, anything else in
    /// the register its number names.
    /// </summary>
    private void WriteSlotLocal(int slot, Type type, VReg value)
    {
        if (IsStructValue(type) && value.Type == IrTypes.Word && HomedStruct(type))
        {
            StorePlace(new MemPlace(new SlotOperand(SymHome(slot, type)), 0, type, false, true), value);
            return;
        }
        _e.CopyTo(SlotReg(slot, IrTypes.Of(type)), RegOperand.Of(value));
    }

    /// <summary>The place a resolved name denotes, or null with an error.</summary>
    private Place? PlaceOfSym(Sym sym, Node at)
    {
        Place? storage = StorageOfSym(sym, at);

        // A STRUCT VARIABLE A REF LOCAL REFERS TO IS ITS BLOCK, in place
        // (ScanAddressTaken's _refAliased). Assigning the variable a whole new
        // value otherwise points it at a new block, and the ref local -- the
        // address of the old one -- would go on reading what was there. So it
        // is held as a struct in line is: read as the address of its bytes,
        // written by copying into them, and both names see every write.
        if (storage is not null and not MemPlace { Inline: true } && _refAliased.Contains(sym) && IsStructValue(storage.Type))
        {
            return new MemPlace(RegOperand.Of(StructBlock(storage, at, storage.Type)), 0, storage.Type, false, true);
        }
        return storage;
    }

    /// <summary>Where a resolved name's own storage is: a register, a slot, a cell.</summary>
    private Place? StorageOfSym(Sym sym, Node at)
    {
        switch (sym)
        {
            // A REF LOCAL HOLDS AN ADDRESS, as a by-reference parameter does:
            // its place is what is there. A struct one is the address of the
            // struct's bytes, read as that address and written by a copy in.
            case LocalSym { IsRef: true } reference:
            {
                LocalDecl? d = DeclOf(reference);
                if (d is null)
                {
                    Error(at, $"'{reference.Name}' has no declaration");
                    return null;
                }
                return new MemPlace(RegOperand.Of(LocalReg(d)), 0, reference.Type, false, IsStructValue(reference.Type));
            }

            case LocalSym { Boxed: true } b:
            {
                LocalDecl? d = DeclOf(b);
                if (d is null)
                {
                    // No statement declared it -- an `out var`, a pattern's
                    // binding, a foreach cursor -- so its cell was made on
                    // entry instead. See MakeCapturedCells.
                    if (_symCells.TryGetValue(b, out VReg? cell) && cell is not null)
                    {
                        return new MemPlace(RegOperand.Of(cell), 0, b.Type);
                    }

                    Error(at, $"'{b.Name}' has no declaration");
                    return null;
                }
                // The register holds the cell's address; the value is in the cell.
                return new MemPlace(RegOperand.Of(LocalReg(d)), 0, b.Type);
            }

            case LocalSym l:
            {
                LocalDecl? d = DeclOf(l);
                if (d is null)
                {
                    // A binder-made local without a declaration: a foreach
                    // cursor, a pattern name, an `out var`. It has a slot
                    // number and that is all; it gets a register per type,
                    // or frame memory when something takes its address.
                    if (_addressTakenSyms.Contains(l))
                    {
                        if (!_symSlots.TryGetValue(l, out FrameSlot? made))
                        {
                            int size = Math.Max(4, l.Type.Size);
                            made = _f.NewSlot(size, Math.Min(size, _t.Align64), l.Name);
                            _symSlots[l] = made;
                        }
                        return new MemPlace(new SlotOperand(made), 0, l.Type);
                    }
                    // A struct's: its own storage, as a declared local's
                    // (SymHome), bound and assigned by copies into it.
                    if (HomedStruct(l.Type))
                    {
                        return new MemPlace(new SlotOperand(SymHome(l.Slot, l.Type)), 0, l.Type, false, true);
                    }
                    return new RegPlace(SlotReg(l.Slot, IrTypes.Of(l.Type)), l.Type);
                }
                if (_addressTakenLocals.Contains(d))
                {
                    return new MemPlace(new SlotOperand(LocalSlot(d, l.Type)), 0, l.Type);
                }
                // Its own storage, written by a copy into it (HomedStruct).
                if (HomedLocal(d, l.Type))
                {
                    return new MemPlace(new SlotOperand(StructHome(d, l.Type)), 0, l.Type, false, true);
                }
                return new RegPlace(LocalReg(d), l.Type);
            }

            case ParamSym p:
                if (p.ByRef)
                {
                    // A struct by reference is the address of its bytes
                    // (StructReference): read as that address, written by a
                    // copy into it, as a struct held in line is. A captured
                    // variable's cell (ParamSym.Cell) holds the struct as a
                    // boxed local's does.
                    return new MemPlace(RegOperand.Of(_params[p.Index]), 0, p.Type, false, IsStructValue(p.Type) && !p.Cell);
                }
                if (_paramCells.TryGetValue(p.Index, out VReg? paramCell))
                {
                    return new MemPlace(RegOperand.Of(paramCell), 0, p.Type);
                }
                if (_paramSlots[p.Index] is FrameSlot ps)
                {
                    return new MemPlace(new SlotOperand(ps), 0, p.Type);
                }
                // A STRUCT PARAMETER IS ITS CALLER'S COPY, the callee's own
                // (EvalAs copies every argument but a fresh one), written by a
                // copy into it as a struct local's storage is (HomedStruct).
                if (HomedStruct(p.Type) && HasStructFields(StructOf(p.Type)))
                {
                    return new MemPlace(new SlotOperand(ParamTree(p.Index, p.Type)), 0, p.Type, false, true);
                }
                if (HomedStruct(p.Type))
                {
                    return new MemPlace(RegOperand.Of(_params[p.Index]), 0, p.Type, false, true);
                }
                return new RegPlace(_params[p.Index], p.Type);

            case ThisSym { Context: true } t when _structContext is not null:
                return new RegPlace(_structContext, t.Type);

            case ThisSym t:
                return new RegPlace(_this!, t.Type);

            case FieldSym f:
                return PlaceOfField(f.Field, null, at);

            case CapturedFieldSym captured:
            {
                VReg env = _e.Load(IrTypes.Word, _this!, captured.Holder.Offset);
                return new MemPlace(RegOperand.Of(env), captured.Field.Offset, captured.Field.Type, captured.Field.Volatile);
            }

            default:
                Error(at, "this name is not a storage location");
                return null;
        }
    }

    /// <summary>The frame memory for an address-taken local.</summary>
    private FrameSlot LocalSlot(LocalDecl d, Type t)
    {
        if (!_localSlots.TryGetValue(d, out FrameSlot? s))
        {
            int size = Math.Max(4, t.Size);
            s = _f.NewSlot(size, Math.Min(size, _t.Align64), d.Name);
            _localSlots[d] = s;
        }
        return s;
    }

    /// <summary>The place a field is: a static's symbol, or an offset from an object.</summary>
    private Place PlaceOfField(FieldSymbol f, VReg? instance, Node at)
    {
        if (f.Static)
        {
            FieldSymbol store = SharedStatic(f);
            // ANOTHER INSTANTIATION'S, READ FROM SHARED CODE (MemberExpr.StaticSlot):
            // where its field is, from the table this code's type context or
            // dictionary holds for it, its type touched (OtherStaticAddress).
            VReg? other = at is MemberExpr { StaticSlot: >= 0 } or MemberExpr { StaticNeed: >= 0 } ? OtherStaticAddress(f, store, (MemberExpr)at, at) : null;
            // READING OR WRITING A STATIC TOUCHES THE TYPE, which is one of
            // the three things C# says runs its initialisers.
            if (other is null) TouchType(f.Owner);
            _statics.Add(store);
            // [ThreadStatic]: this thread's cell for the field, made the first
            // time this thread touches it. No field tag: the cell is no static's
            // storage, and nothing shares it with another thread.
            VReg? cell = other ?? (store.ThreadStatic ? ThreadStaticCell(store, at) : null);
            // A STRUCT OF NUMBERS IS ITS STATIC'S OWN BYTES (StaticHeldInline):
            // no block made the first time anything touches it, no test of
            // the word for null, no compare-and-swap -- and nothing the heap
            // must be there for, which a kernel's first writes to its statics
            // are not. Another instantiation's too, at its address.
            bool another = other is not null && !store.ThreadStatic;
            bool inLine = (cell is null || another) && StaticHeldInline(store);
            // Another instantiation's carries the field for what a struct held
            // by pointer is written by (StorePlace) but names no field to the
            // analyses (Untagged): its storage is not the one this code names.
            MemPlace place = another
                ? new MemPlace(RegOperand.Of(cell!), 0, f.Type, f.Volatile, Inline: inLine, Field: store) { Untagged = true }
                : cell is not null
                ? new MemPlace(RegOperand.Of(cell), 0, f.Type, f.Volatile)
                : new MemPlace(new SymOperand(StaticSymbol(store)), 0, f.Type, f.Volatile, Inline: inLine, Field: store);

            // A STATIC STRUCT FIELD IS A VALUE TOO, zero until written; static
            // storage starts as zero bytes, which for a struct held by pointer
            // is a null one. One its declaration gives a value is set by the
            // type's StaticInit$ before anything can reach it; one without has
            // its zero value made the first time anything does -- read,
            // copied or written a field at a time -- as an instance field's is
            // when its object is made (InitStructFields). Put there with a
            // compare-and-swap, so that two processors touching it first agree
            // on one block and a field written into the loser's is not lost.
            if (!inLine && !f.Boxed && !f.Initialised && IsStructValue(f.Type))
            {
                VReg at2 = cell ?? _e.Address(StaticSymbol(store));
                VReg held = _e.Load(IrTypes.Word, at2, 0);
                Block make = _f.NewBlock("szmake");
                Block made = _f.NewBlock("szdone");
                _e.Branch(held, made, make);
                _e.SetBlock(make);
                VReg zero = NewStruct(at, StructOf(f.Type));
                VReg old = _e.Reg(IrTypes.Word);
                // THE CARD OF THE WORD THE BLOCK GOES INTO, as every store of
                // a reference takes it (CardMarkAt): a minor collection reads
                // only the statics whose cards are set (Gc.ScanStatics), and
                // a block put here with none was the static's alone and
                // swept at the next one -- the value then written into the
                // static, in place, went over whatever had the block since
                // (VirtualTargets._last, a nullable tuple: the compiler's
                // own link died in the collector, one run in two). No
                // barrier: the word held null, and the block is new.
                Operand into = cell is null ? new SymOperand(StaticSymbol(store)) : R(cell);
                if (CardMarkBefore) CardMarkAt(into, 0);
                EmitAtomic(Opcode.AtomicCas, old, R(at2), R(_e.Const(0, IrTypes.Word)), R(zero));
                CardMarkAt(into, 0);
                _e.Jump(made);
                _e.SetBlock(made);
            }
            return place;
        }

        VReg obj = instance ?? _this!;

        // A captured local's field holds the cell; the value is in the cell.
        if (f.Boxed)
        {
            VReg cell = _e.Load(IrTypes.Word, obj, f.Offset);
            return new MemPlace(RegOperand.Of(cell), 0, f.Type, f.Volatile);
        }

        return new MemPlace(RegOperand.Of(obj), f.Offset, f.Type, f.Volatile, f.Inline, Field: f);
    }

    /// <summary>
    /// Whether a static field of a struct type is held in line: the struct's
    /// bytes are the static's storage, as an instance field of it is the
    /// object's (FieldSymbol.Inline), where the struct is held in line
    /// everywhere (TypeSymbol.HeldInline) and has no reference in it: a
    /// reference written into the static's bytes would need the barrier and
    /// the card every stored reference has, which the static's word pointing
    /// at a block already gets. Decided from the types alone, so the unit
    /// that declares the static and every unit that touches it agree on its
    /// size. Not a [ThreadStatic], whose cell is a word. The static's data is
    /// zero (bss), so it is scanned with the other statics as roots, as every
    /// number static is: a number that looks like an address retains at most
    /// what it looks like.
    /// </summary>
    private bool StaticHeldInline(FieldSymbol f)
        => f.Static && !f.ThreadStatic && !f.Boxed && !f.Type.IsNullableValue && !f.Type.IsPointer && !f.Type.IsArray
        && IsStructValue(f.Type) && StructOf(f.Type) is { HeldInline: true } held && !InlineHasReferences(held);

    /// <summary>
    /// A [ThreadStatic] field's cell on this thread: Runtime.ThreadStaticCell,
    /// handed the word with the field's number and the bytes a cell needs --
    /// a static's own size, a struct held by pointer being a word.
    ///
    /// IN LINE, THE WAY EVERY TOUCH BUT A THREAD'S FIRST GOES, where the
    /// thread's table is the word of its block: the field's number, the
    /// table, its length and the cell read as the words they are
    /// (ThreadStatics.Cell), and the call made only for a field not numbered
    /// yet, a table too short or none, or a cell not made. Called every
    /// time, it was a cast and a check of the table's type at every touch --
    /// 2.7% of a GL program's thread in the ICD's. A program's table is
    /// always its block's (Linux's Platform.ThreadStaticsHook is the
    /// constant 0); a bare-metal runtime's -- a Windows image's, a kernel's
    /// -- is unless a kernel installed the hook, whose system calls find
    /// their own, so there the hook is read first and the call made when it
    /// is set.
    /// </summary>
    private VReg ThreadStaticCell(FieldSymbol f, Node at)
    {
        if (RuntimeMethod("ThreadStaticCell", 2) is not MethodSymbol helper)
        {
            Error(at, $"[ThreadStatic] needs {RuntimeType}.ThreadStaticCell, which no compiled source provides; compile with the system library");
            return _e.Const(0, IrTypes.Word);
        }
        Require(helper);
        long bytes = Math.Max(_t.WordSize, Math.Max(1, f.Type.Size));
        VReg numberAt = _e.Address(ThreadStaticIndex(f));
        VReg Slow()
        {
            VReg made = _e.Call(CallLabel(helper), IrTypes.Of(helper.Returns), R(numberAt), R(_e.Const(bytes, IrTypes.Word)))!;
            return made.Type == IrTypes.Word ? made : _e.Unary(Opcode.Trunc64, made);
        }
        FieldSymbol? hook = null;
        if (Freestanding)
        {
            hook = _b.Types.TryGetValue("Platform", out TypeSymbol? platform) ? platform.FindField("ThreadStaticsHook") : null;
            if (hook is not { Static: true, ThreadStatic: false }) return Slow();
        }
        int w = _t.WordSize;
        IrType word = IrTypes.Word;
        VReg cell = _e.Reg(word, "cell");
        Block counted = _f.NewBlock("ts.table"), inside = _f.NewBlock("ts.inside"), found = _f.NewBlock("ts.found");
        Block slow = _f.NewBlock("ts.slow"), done = _f.NewBlock("ts.done");
        if (hook is not null)
        {
            Block own = _f.NewBlock("ts.own");
            VReg installed = _e.Load(word, new SymOperand(StaticSymbol(hook)), 0);
            _e.Branch(_e.Binary(Opcode.Eq, R(installed), Imm(0, word), IrType.I32), own, slow);
            _e.SetBlock(own);
        }
        VReg number = _e.Load(word, numberAt, 0);
        VReg table = _e.Load(word, ThreadBlockNow(), TlsThreadStatics / 4 * w);
        _e.Branch(_e.Binary(Opcode.Eq, R(table), Imm(0, word), IrType.I32), slow, counted);
        _e.SetBlock(counted);
        // Numbered 1 up: slot 0 is the table's node, and 0 a field not numbered
        // yet -- which the subtraction sends past every length.
        VReg length = _e.Load(IrType.I32, table, _t.ArrayCountOffset, 4, signed: false);
        if (word != IrType.I32) length = _e.Unary(Opcode.ZExt32, length);
        VReg past = _e.Binary(Opcode.GeU, R(_e.Binary(Opcode.Sub, R(number), Imm(1, word), word)),
            R(_e.Binary(Opcode.Sub, R(length), Imm(1, word), word)), IrType.I32);
        _e.Branch(past, slow, inside);
        _e.SetBlock(inside);
        VReg slot = _e.Binary(Opcode.Add, R(table), R(_e.Binary(Opcode.Shl, R(number), Imm(w == 8 ? 3 : 2, IrType.I32), word)), word);
        VReg held = _e.Load(word, slot, _t.ArrayHeaderBytes);
        _e.Branch(_e.Binary(Opcode.Eq, R(held), Imm(0, word), IrType.I32), slow, found);
        _e.SetBlock(found);
        _e.CopyTo(cell, R(held));
        _e.Jump(done);
        _e.SetBlock(slow);
        _e.CopyTo(cell, R(Slow()));
        _e.Jump(done);
        _e.SetBlock(done);
        return cell;
    }

    /// <summary>The place an assignable expression denotes.</summary>
    private Place? PlaceOf(Expr target)
    {
        switch (target)
        {
            case NameExpr n when _b.Resolved.TryGetValue(n, out Sym? sym):
                return PlaceOfSym(sym, n);

            case MemberExpr m when _b.Resolved.TryGetValue(m, out Sym? sym) && sym is FieldSym f:
                if (f.Field.Static)
                {
                    return PlaceOfField(f.Field, null, m);
                }
                return PlaceOfField(f.Field, Eval(m.Target), m);

            // A REF CONDITIONAL: the variable it chooses, by its address.
            case ConditionalExpr { RefArms: true } refChosen:
            {
                Type chosenType = _b.TypeOf(refChosen);
                VReg chosenAt = RefConditionalAddress(refChosen);
                // A struct's address is its bytes' (RefConditionalAddress): in line there.
                return new MemPlace(RegOperand.Of(chosenAt), 0, chosenType, Inline: IsStructValue(chosenType));
            }

            case UnaryExpr { Op: UnOp.Deref } deref:
            {
                Type pointee = _b.TypeOf(deref);
                VReg addr = Eval(deref.Operand);
                // A STRUCT IS IN LINE where a pointer points (ElementPlace).
                return new MemPlace(RegOperand.Of(addr), 0, pointee, Inline: InlineElement(pointee));
            }

            case IndexExpr ix when !_b.Indexers.ContainsKey(ix) && !_b.IndexSetters.ContainsKey(ix):
            {
                Type seq = _b.TypeOf(ix.Target);
                Type element = _b.TypeOf(ix);
                VReg basis = Eval(ix.Target);
                VReg index = ElementIndex(ix.Args[0], seq);
                return ElementPlace(basis, index, seq, element, ix);
            }

            case SubjectExpr subject when _b.Resolved.TryGetValue(subject, out Sym? where):
                return PlaceOfSym(where, subject);

            case CallExpr call when RefCallee(call) is MethodSymbol answers:
                return RefCallPlace(call, answers);

            default:
                Error(target, "this assignment target is not implemented yet");
                return null;
        }
    }

    /// <summary>
    /// Where an element of an array, string or pointer is, with the bounds
    /// check an array needs. The check is against the count as an unsigned
    /// compare, so a negative index fails it too.
    /// </summary>
    private MemPlace ElementPlace(VReg basis, VReg index, Type sequence, Type element, Node at)
    {
        int stride = sequence.Prim == Prim.String ? 2 : sequence.IsPointer ? PointeeStride(sequence) : ElementStride(element);
        Type stored = sequence.Prim == Prim.String ? Type.Char : element;

        if (sequence.IsPointer)
        {
            // A STRUCT IS IN LINE where a pointer points, as in an array.
            VReg addr = _e.Binary(Opcode.Add, basis, ElementOffset(index, stride));
            return new MemPlace(RegOperand.Of(addr), 0, stored, Inline: InlineElement(stored));
        }

        BoundsCheck(basis, index, at, sequence.IsArray);
        VReg addr2 = _e.Binary(Opcode.Add, basis, ElementOffset(index, stride));
        return new MemPlace(RegOperand.Of(addr2), _t.ArrayHeaderBytes, stored,
            Inline: sequence.Prim != Prim.String && InlineElement(stored),
            CovariantArray: sequence.IsArray && MayBeCovariant(stored) ? basis : null);
    }

    private void BoundsCheck(VReg array, VReg index, Node at, bool managedArray)
    {
        // A READONLY STATIC TABLE OF A CONSTANT LENGTH (TableLength): the check is against the constant -- no load of
        // the length, and one compare of an index decides every table of
        // that length it reads. TCP's state is parallel arrays by connection:
        // its segment handler made 502 such checks, a seventh of its
        // instructions. The field holds that array or, inside its own
        // type's initialisation, null: the element's read then faults in the
        // null page as the length's would have (TableLength's bound).
        VReg count = managedArray && _knownLengths.TryGetValue(array, out int known) ? _e.Const(known, IrType.I32)
            : managedArray ? _e.Unary(Opcode.ArrayLength, R(array), IrType.I32) : CountOf(_e, array);
        VReg ok = _e.Binary(Opcode.LtU, index, count);
        Block good = _f.NewBlock("inbounds");
        _e.Branch(ok, good, BoundsFail());
        _e.SetBlock(good);
    }

    private Block BoundsFail()
    {
        _boundsFail ??= new();
        int line = _e.Line;
        if (!_boundsFail.TryGetValue(line, out Block? fail))
        {
            fail = _f.NewBlock("outofrange");
            _boundsFail[line] = fail;
            Block was = _e.Block;
            _e.SetBlock(fail);
            MethodSymbol? thrower = RuntimeMethod("IndexOutOfRange", 0);
            if (thrower is not null)
            {
                Require(thrower);
                _e.Call(CallLabel(thrower), IrType.Void);
            }
            _e.Emit(Opcode.Trap, null);
            _e.Unreachable();
            _e.SetBlock(was);
        }
        return fail;
    }

    private VReg LoadElement(VReg basis, VReg index, Type element, Node at)
    {
        Type seq = Type.ArrayOf(element);
        return LoadPlace(ElementPlace(basis, index, seq, element, at));
    }

    /// <summary>
    /// The byte offset of element `index`, `stride` bytes each, as a word.
    /// THE INDEX IS WIDENED BEFORE IT IS SCALED, as C# works out a pointer's
    /// element offset, in native int: scaled in 32 bits first, `&p[0x20000000]`
    /// of an int* wrapped to two gigabytes below p in long mode. Widened
    /// first, the scaling is also what an x86-64 addressing mode does, and
    /// the backend folds the shift into [base + index*stride] (AddressFold).
    /// On i386 the index is already the word's width and nothing changes.
    /// </summary>
    private VReg ElementOffset(VReg index, int stride)
    {
        VReg wide = WordOf(index);
        return stride == 1 ? wide : _e.Binary(Opcode.Mul, wide, stride);
    }

    /// <summary>
    /// An integer as a count of elements for pointer arithmetic, in the word.
    /// C#'s `p + e`, `p[e]` and `p += e` take an int, uint, long or ulong e
    /// (C# 23.6.7): an int is sign-extended, a uint zero-extended, and a long
    /// or ulong cut to the word. Read as an int, each was cut to 32 bits and
    /// sign-extended, so a long index lost its upper half and a uint past two
    /// gigabytes went backwards.
    /// </summary>
    private VReg PointerCount(Expr e)
    {
        Type t = _b.TypeOf(e);
        if (t.Prim is Prim.I64 or Prim.U64 or Prim.NInt or Prim.NUInt && !t.IsPointer)
        {
            return WordOf(EvalAs(e, t));
        }
        if (t.Prim == Prim.U32 && !t.IsPointer)
        {
            VReg u = EvalAs(e, Type.U32);
            return IrTypes.Word == IrType.I64 ? _e.Unary(Opcode.ZExt32, R(u), IrType.I64) : u;
        }
        return WordOf(EvalAs(e, Type.I32));
    }

    /// <summary>`p + n` or `p - n` for a pointer p and a count PointerCount made: n elements on, each the pointee's size.</summary>
    private VReg PointerStep(VReg p, Type pointer, VReg count, bool add)
        => _e.Binary(add ? Opcode.Add : Opcode.Sub, p, ElementOffset(count, PointeeStride(pointer)));

    /// <summary>
    /// An element access's index: through a pointer the word PointerCount
    /// makes, and into an array the int its bounds check takes. An array
    /// takes a uint, long or ulong index too (C# 12.8.12.2), converted to the
    /// native int as the CLI converts it -- a long or ulong the word cannot
    /// hold throws OverflowException, as conv.ovf.i and conv.ovf.i.un do --
    /// and one past int's range is past every array's end. Read as an int,
    /// `a[0x100000001L]` was a[1].
    /// </summary>
    private VReg ElementIndex(Expr e, Type sequence)
    {
        if (sequence.IsPointer)
        {
            return PointerCount(e);
        }
        Type t = _b.TypeOf(e);
        if (!sequence.IsArray || t.IsPointer || t.Prim is not (Prim.U32 or Prim.I64 or Prim.U64 or Prim.NInt or Prim.NUInt))
        {
            return EvalAs(e, Type.I32);
        }
        VReg v = EvalAs(e, t);
        // A uint, or a native integer of a 32-bit word: the bounds check
        // compares unsigned, and every array ends below two gigabytes.
        if (v.Type == IrType.I32)
        {
            return v;
        }
        VReg? overflows = (t.Prim, _t.WordSize) switch
        {
            (Prim.U64, 8) => _e.Binary(Opcode.LtS, R(v), Imm(0, IrType.I64), IrType.I32),
            (Prim.U64, _) => _e.Binary(Opcode.GtU, R(v), Imm(int.MaxValue, IrType.I64), IrType.I32),
            (Prim.I64, 4) => _e.Binary(Opcode.Or,
                _e.Binary(Opcode.LtS, R(v), Imm(int.MinValue, IrType.I64), IrType.I32),
                _e.Binary(Opcode.GtS, R(v), Imm(int.MaxValue, IrType.I64), IrType.I32)),
            _ => null,
        };
        if (overflows is not null)
        {
            Block fail = _f.NewBlock("indexoverflow"), fits = _f.NewBlock("indexfits");
            _e.Branch(overflows, fail, fits);
            _e.SetBlock(fail);
            MethodSymbol? thrower = RuntimeMethod("Overflow", 0);
            if (thrower is not null) { Require(thrower); _e.Call(CallLabel(thrower), IrType.Void); }
            _e.Emit(Opcode.Trap, null);
            _e.Unreachable();
            _e.SetBlock(fits);
        }
        Block inRange = _f.NewBlock("indexint");
        _e.Branch(_e.Binary(Opcode.GtU, R(v), Imm(int.MaxValue, IrType.I64), IrType.I32), BoundsFail(), inRange);
        _e.SetBlock(inRange);
        return _e.Unary(Opcode.Trunc64, v);
    }

    /// <summary>An I32 index widened to the word, for address arithmetic.</summary>
    private VReg WordOf(VReg v)
    {
        if (v.Type == IrTypes.Word)
        {
            return v;
        }
        return v.Type == IrType.I64 ? _e.Unary(Opcode.Trunc64, v) : _e.Unary(Opcode.SExt32, v);
    }
}
