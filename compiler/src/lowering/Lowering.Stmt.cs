#nullable enable
using Corsac.Lang.Ir;
using Corsac.Lang.X86;

namespace Corsac.Lang.Lower;

using Block = Corsac.Lang.Ir.Block;
using AstBlock = Corsac.Lang.Block;

public sealed partial class Lowering
{
    /// <summary>
    /// An expression evaluated for what it does, its value dropped: a
    /// statement's, a for step's. `(a, b) = pair` there is its assignment,
    /// not its places read back (SequenceExpr.Assignment).
    /// </summary>
    private void EvalForEffect(Expr e)
    {
        if (e is SequenceExpr { Assignment: true } deconstructing) EmitStmt(deconstructing.Effect);
        else Eval(e);
    }

    private void EmitStmt(Stmt s)
    {
        // One of a block's own statements leaves the arrays it addressed to
        // the block; anything else -- a branch or loop body written without
        // braces -- keeps them to its own end, the last point every path
        // through it shares.
        bool inBlockList = _inBlockList;
        _inBlockList = false;
        int addressedBefore = _addressed.Count;
        // WHICH LINE THE READER IS ON. Everything this statement becomes is
        // stamped with it on its way into a block, which is what lets a stack
        // trace say `in file.cor:line N` rather than naming the function and
        // stopping there.
        if (s.Line > 0)
        {
            _e.Line = s.Line;
        }

        if (_e.Closed && s is not LabeledStmt)
        {
            // Control already left: a return, throw, break or continue above.
            // Anything after it in the block is dead, and emitting it would
            // start an unreachable block nobody jumps to -- up to a label,
            // which a goto reaches.
            return;
        }

        switch (s)
        {
            case AstBlock b:
            {
                int outside = _checkedDepth;
                if (b.ArithmeticContext != 0)
                    _checkedDepth = b.ArithmeticContext == 1 ? 1 : 0;
                // THE BLOCK'S LABELS, each a block of its own made afresh every
                // time this block is emitted (a finally is emitted once for
                // every way out of its try), with the handlers open where it
                // is: a goto leaves the trys opened since.
                Dictionary<LabeledStmt, (Block Target, int Depth)>? labels = null;
                foreach (Stmt statement in b.Statements)
                    for (Stmt? at = statement; at is LabeledStmt l; at = l.Body)
                    {
                        labels ??= new(ReferenceEqualityComparer.Instance);
                        labels[l] = (_f.NewBlock("label"), _openHandlers.Count);
                    }
                if (labels is not null) _labelTargets.Add(labels);
                try
                {
                // A LOCAL FUNCTION IS CALLABLE FROM THE TOP OF ITS BLOCK, which is
                // C#'s rule and is how they are written: `return flow;` and then
                // the helpers, below everything that calls them. Its closure is
                // made where the block starts, not where the text is -- made at
                // the text, one written after the return was never made at all
                // and the call went through whatever the register held.
                //
                // What it captures has to exist first, so the cells of this
                // block's own captured locals are made here too, and their
                // declarations fill them in when they are reached.
                if (b.Statements.Any(st => st is LocalDecl { LocalFunction: true }))
                {
                    // Names a deconstruction declares are this block's too,
                    // declared by the block the binder made of it:
                    // `(Function f, ...) = reads[n]; bool Uses() => f...`.
                    foreach (LocalDecl early in b.Statements
                                                 .SelectMany(st => st is DeconstructStmt ds && _b.Lowered.TryGetValue(ds, out Stmt? apart) && apart is AstBlock made
                                                                   ? made.Statements : Enumerable.Repeat(st, 1))
                                                 .OfType<LocalDecl>()
                                                 .SelectMany(d => d.Also.Prepend(d)))
                    {
                        if (_b.BoxedLocals.Contains(early) && _cellsMade.Add(early))
                        {
                            Type held = _b.LocalType.TryGetValue(early, out Type? known) ? known : Type.I32;

                            _e.CopyTo(LocalReg(early),
                                      RegOperand.Of(CellFor(early, Math.Max(_t.WordSize, held.Size), early)));
                        }
                    }

                    // And the block's captured variables no statement
                    // declares, made new each time the block is entered.
                    List<LocalSym> undeclared = new();
                    foreach (Stmt st in b.Statements) UndeclaredIn(st, undeclared);
                    foreach (LocalSym early in undeclared)
                    {
                        if (_symCells.TryGetValue(early, out VReg? cell) && cell is not null
                            && (_env is not { } env || !env.Syms.ContainsKey(early)))
                        {
                            _e.CopyTo(cell, RegOperand.Of(Allocate(b, Math.Max(_t.WordSize, Math.Max(1, early.Type.Size)))));
                            _symCellsMade.Add(early);
                        }
                    }

                    foreach (LocalDecl function in b.Statements.OfType<LocalDecl>().Where(d => d.LocalFunction))
                    {
                        EmitLocalDecl(function);
                    }
                }

                foreach (Stmt inner in b.Statements)
                {
                    if (inner is LocalDecl { LocalFunction: true } || _initialisersRun.Contains(inner))
                    {
                        continue;
                    }

                    if (_e.Closed && labels is null)
                    {
                        break;
                    }
                    _inBlockList = true;
                    EmitStmt(inner);
                }
                }
                finally
                {
                    _checkedDepth = outside;
                    if (labels is not null) _labelTargets.RemoveAt(_labelTargets.Count - 1);
                }
                break;
            }

            case LabeledStmt labeled:
                if (LabelTarget(labeled) is { } here)
                {
                    if (!_e.Closed) _e.Jump(here.Target);
                    _e.SetBlock(here.Target);
                }
                EmitStmt(labeled.Body);
                break;

            case GotoStmt jump:
                if (_b.Gotos.TryGetValue(jump, out LabeledStmt? label) && LabelTarget(label) is { } there)
                {
                    UnwindTo(there.Depth);
                    _e.Jump(there.Target);
                }
                else
                {
                    Error(jump, $"goto {jump.Label} has no bound label");
                }
                break;

            case LocalDecl d:
                EmitLocalDecl(d);
                break;

            case UsingDeclStmt u:
                // `using var x = ...;` -- the declaration, and Dispose on the
                // way out of the enclosing block. The binder rewrote the block
                // if it needed to; here it is the declaration.
                EmitLocalDecl(u.Declaration);
                break;

            case ExprStmt e:
                EvalForEffect(e.Expr);
                break;

            case AsmStmt asm:
                LowerAsm(asm);
                break;

            case IfStmt i:
            {
                if (Fold.TryConst(i.Cond, out long known))
                {
                    if (known != 0)
                    {
                        EmitStmt(i.Then);
                    }
                    else if (i.Else is not null)
                    {
                        EmitStmt(i.Else);
                    }
                    break;
                }

                Block then = _f.NewBlock("then");
                Block end = _f.NewBlock("endif");
                Block els = i.Else is null ? end : _f.NewBlock("else");

                BranchOn(i.Cond, then, els);
                _e.SetBlock(then);
                EmitStmt(i.Then);
                if (!_e.Closed)
                {
                    _e.Jump(end);
                }

                if (i.Else is not null)
                {
                    _e.SetBlock(els);
                    EmitStmt(i.Else);
                    if (!_e.Closed)
                    {
                        _e.Jump(end);
                    }
                }
                _e.SetBlock(end);
                break;
            }

            case WhileStmt w:
            {
                if (Fold.TryConst(w.Cond, out long known) && known == 0)
                {
                    break;
                }

                Block top = _f.NewBlock("while");
                Block body = _f.NewBlock("whilebody");
                Block end = _f.NewBlock("endwhile");

                _e.Jump(top);
                _e.SetBlock(top);
                BranchOn(w.Cond, body, end);
                _e.SetBlock(body);
                _loops.Add((end, top, _openHandlers.Count, _openHandlers.Count));
                EmitStmt(w.Body);
                _loops.RemoveAt(_loops.Count - 1);
                if (!_e.Closed)
                {
                    _e.Jump(top);
                }
                _e.SetBlock(end);
                break;
            }

            case DoStmt d2:
            {
                Block top = _f.NewBlock("do");
                Block cond = _f.NewBlock("docond");
                Block end = _f.NewBlock("enddo");

                _e.Jump(top);
                _e.SetBlock(top);
                _loops.Add((end, cond, _openHandlers.Count, _openHandlers.Count));
                EmitStmt(d2.Body);
                _loops.RemoveAt(_loops.Count - 1);
                if (!_e.Closed)
                {
                    _e.Jump(cond);
                }
                _e.SetBlock(cond);
                BranchOn(d2.Cond, top, end);
                _e.SetBlock(end);
                break;
            }

            case ForStmt f:
            {
                if (f.Init is not null)
                {
                    EmitStmt(f.Init);
                }

                if (f.Cond is not null && Fold.TryConst(f.Cond, out long known) && known == 0)
                {
                    break;
                }

                Block top = _f.NewBlock("for");
                Block body = _f.NewBlock("forbody");
                Block step = _f.NewBlock("forstep");
                Block end = _f.NewBlock("endfor");

                _e.Jump(top);
                _e.SetBlock(top);
                if (f.Cond is not null && !(Fold.TryConst(f.Cond, out long always) && always != 0))
                {
                    BranchOn(f.Cond, body, end);
                }
                else
                {
                    _e.Jump(body);
                }

                _e.SetBlock(body);
                _loops.Add((end, step, _openHandlers.Count, _openHandlers.Count));
                EmitStmt(f.Body);
                _loops.RemoveAt(_loops.Count - 1);
                if (!_e.Closed)
                {
                    _e.Jump(step);
                }

                _e.SetBlock(step);
                foreach (Expr e2 in f.Step)
                {
                    // A step is a statement: `(i, j) = (i + 1, j - 1)` is
                    // its assignment, not its places read back.
                    EvalForEffect(e2);
                }
                _e.Jump(top);
                _e.SetBlock(end);
                break;
            }

            case DeconstructStmt taken when _b.Lowered.TryGetValue(taken, out Stmt? apart):
                EmitStmt(apart);
                break;

            case ForeachStmt fe:
                EmitForeach(fe);
                break;

            case SwitchStmt sw:
                EmitSwitch(sw);
                break;

            case YieldStmt y:
                EmitYield(y);
                break;

            case ReturnStmt r:
            {
                if (r.Value is not null && _method is not null && _returnValue is not null)
                {
                    // Through a buffer the value is copied in at the end, so
                    // it is not copied here as well.
                    Type wanted = _returnType ?? _method.Returns;
                    // `return ref x;` answers the variable's address.
                    // `return new S(..)`: built in the buffer itself (NewInto).
                    Expr answered = _b.Rewrites.TryGetValue(r.Value, out Expr? rewrittenValue) ? rewrittenValue : r.Value;
                    bool direct = _resultBuffer is not null && _openHandlers.Count == 0 && !_method.RefReturn
                        && answered is NewExpr { ArraySize: null } built && _b.TypeOf(answered) is Type builtType
                        && IsStructValue(builtType) && IsStructValue(wanted) && !wanted.IsNullableValue && !builtType.IsNullableValue
                        && ReferenceEquals(StructOf(builtType), StructOf(wanted));
                    if (direct) { _newInto = ((NewExpr)answered, _resultBuffer!); _newTaken = false; }
                    VReg v = _method.RefReturn && r.Value is RefArgExpr referred ? Reference(referred, wanted)
                        : _resultBuffer is not null && _openHandlers.Count == 0
                        ? InlineValue(new MemPlace(R(_resultBuffer), 0, wanted, Inline: true), r.Value, wanted)
                        : EvalAs(r.Value, wanted);
                    _newInto = null;
                    if (_resultBuffer is not null) { if (direct && _newTaken) _bufferReturns++; else _otherReturns++; }
                    // A STRUCT ANSWERED WITH NO BUFFER is the caller's to keep:
                    // a block of the heap, never this frame's (HeapStruct).
                    // Buffered says which have none: a struct not held in
                    // line, a Task-returning async method's, a native
                    // import's, one C calls, a <prelude> method's. A `ref`
                    // return answers an address, not a value.
                    if (_resultBuffer is null && !_method.RefReturn && IsStructValue(wanted)) v = HeapStruct(r, v, wanted);
                    _e.CopyTo(_returnValue, RegOperand.Of(v));
                }
                // `return Os.Syscall(..., Sys.ArrayData(path))`: the value is
                // made, and the array must live until here, not only until
                // its address was taken.
                KeepAddressed(0, forget: false);
                UnwindToReturn();
                _e.Jump(_returnBlock!);
                break;
            }

            case ThrowStmt th:
                if (th.IsRethrow) Rethrow(Eval(th.Value), th);
                else EmitThrow(th.Value, th);
                break;

            // A VARIANT THAT NEVER RUNS -- one after the first --cpu covers,
            // one with a feature a --disable-NAME bans, one with SSE in
            // freestanding code whose --cpu has none, any but the last in long
            // mode (Sys.PackedChoose never picks them) -- is nothing: its
            // bytes would be dead weight in a kernel.
            case TryStmt { Catches.Count: 0, Finally.Statements: [ExprStmt { Expr: CallExpr leave }] }
                when PackedLeaveOf(leave) is int features && PackedVariantNeverRuns(PackedNumberOf(leave), features):
                break;

            // A PACKED BLOCK'S BODY, its variant's features known to every
            // packed operation in it (Lowering.PackedIntrinsic) for as long as
            // it is lowered -- its finally's copies, at a return or a break,
            // among it. Where its state is nothing (hosted code, long mode) it
            // is its body alone: its finally gave nothing back, and a landing
            // pad for it cost a handler on every run and kept the method from
            // being inlined.

            case TryStmt { Catches.Count: 0, Finally.Statements: [ExprStmt { Expr: CallExpr leave }] } t
                when PackedLeaveOf(leave) is int features:
                _packedFeatures.Push(features);
                try
                {
                    // KEPT, the state is taken before and given back on every
                    // way out, and the calls inside run inside it ($inside).
                    if (KeepsState(PackedKindOf(leave)))
                    {
                        _stateKept++;
                        _keptBlocks.Add((PackedKindOf(leave), PackedNumberOf(leave), features));
                        try { EmitTry(t); }
                        finally { _stateKept--; _keptBlocks.RemoveAt(_keptBlocks.Count - 1); }
                    }
                    else EmitStmt(t.Body);
                }
                finally { _packedFeatures.Pop(); }
                break;

            case TryStmt t:
                EmitTry(t);
                break;

            case BreakStmt:
                if (_loops.Count > 0)
                {
                    UnwindTo(_loops[^1].Handlers);
                    _e.Jump(_loops[^1].Break);
                }
                break;

            case ContinueStmt:
                if (_loops.Count > 0)
                {
                    UnwindTo(_loops[^1].Continues);
                    _e.Jump(_loops[^1].Continue);
                }
                break;

            case GotoCaseStmt jump:
                if (_b.GotoCases.TryGetValue(jump, out SwitchCase? destination)
                    && _switchBodies.Count > 0
                    && _switchBodies[^1].Cases.TryGetValue(destination, out Block? target))
                {
                    UnwindTo(_switchBodies[^1].Handlers);
                    _e.Jump(target);
                }
                else
                {
                    Error(jump, "goto case has no bound switch label");
                }
                break;

            default:
                Error(s, $"{s.GetType().Name} is not implemented by the lowering yet");
                break;
        }

        if (s is AstBlock || !inBlockList) KeepAddressed(addressedBefore);
    }

    /// <summary>
    /// The arrays whose address this block took (Sys.ArrayData), each with
    /// the function it belongs to: a lambda lowered in the middle of a
    /// statement has registers of its own.
    /// </summary>
    private readonly List<(Function Function, VReg Array)> _addressed = new();

    /// <summary>
    /// AN ADDRESS TAKEN FROM AN ARRAY KEEPS THE ARRAY ALIVE TO THE END OF THE
    /// BLOCK IT WAS TAKEN IN, as C#'s `fixed` does for its block -- or to a
    /// return, whichever comes first. The block and not the statement:
    /// `long at = Sys.ArrayData(buffer);` and the call that uses `at` are
    /// usually two statements. The address is a number,
    /// which the collector does not follow; the array's last use as a
    /// reference was taking it. `Os.Read(fd, Sys.ArrayData(buffer), n)` then
    /// left the buffer unreachable for the whole of a blocking read -- while
    /// the collector may run -- and the kernel wrote into memory that could be
    /// someone else's by then.
    /// </summary>
    ///
    /// Kept in a register of its own, zeroed where the function starts and
    /// set where the address is taken: that may be one arm of `?:` or `&&`,
    /// and the block's end is reached by the other arm too, where a register
    /// set only in the first would hold whatever was there before.
    private void Addressed(VReg array, bool toReturn = false)
    {
        VReg keep = _f.NewReg(array.Type);
        List<Instr> entry = _f.Entry.Instrs;
        int first = 0;
        while (first < entry.Count && entry[first].Op == Opcode.Phi) first++;
        entry.Insert(first, new Instr { Op = Opcode.Copy, Dest = keep, Operands = { new ImmOperand(0, array.Type) } });
        _e.CopyTo(keep, RegOperand.Of(array));
        if (toReturn) _heldToReturn.Add((_f, keep));
        else _addressed.Add((_f, keep));
    }

    /// <summary>
    /// The arrays a `stackalloc` to a pointer made (Sys.FrameData), kept
    /// alive where the function returns -- every return reaches its return
    /// block -- since C# keeps that memory for the whole call: a pointer to
    /// it may be copied out of the block that declared the first.
    /// </summary>
    private readonly List<(Function Function, VReg Array)> _heldToReturn = new();

    /// <summary>Keeps alive, in the return block, the arrays this function's stackallocs made (Addressed).</summary>
    private void KeepHeldToReturn()
    {
        for (int i = _heldToReturn.Count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(_heldToReturn[i].Function, _f)) continue;
            _e.Call(MachineIntrinsics.KeepAlive, IrType.Void, RegOperand.Of(_heldToReturn[i].Array));
            _heldToReturn.RemoveAt(i);
        }
    }

    private bool _inBlockList;

    /// <summary>
    /// Keeps alive, here, the arrays addressed since entry `from` (a block's
    /// own), and forgets them -- or, at a return, keeps every one this
    /// function still holds and forgets none: the paths that do not return
    /// need them to their blocks' ends.
    /// </summary>
    private void KeepAddressed(int from = 0, bool forget = true)
    {
        if (_addressed.Count <= from) return;
        for (int i = _addressed.Count - 1; i >= from; i--)
        {
            if (!ReferenceEquals(_addressed[i].Function, _f)) continue;
            if (!_e.Closed) _e.Call(MachineIntrinsics.KeepAlive, IrType.Void, RegOperand.Of(_addressed[i].Array));
            if (forget) _addressed.RemoveAt(i);
        }
    }

    private void EmitLocalDecl(LocalDecl d)
    {
        // A REF LOCAL is given the address of the variable it names, and
        // that is all it ever holds (PlaceOfSym).
        if (d.IsRef)
        {
            if (d.Init is RefArgExpr referred && _b.LocalType.TryGetValue(d, out Type? referredType))
            {
                _e.CopyTo(LocalReg(d), R(Reference(referred, referredType)));
            }
            foreach (LocalDecl also in d.Also)
            {
                EmitLocalDecl(also);
            }
            return;
        }

        bool boxed = _b.BoxedLocals.Contains(d);
        Type type = _b.LocalType.TryGetValue(d, out Type? declared)
                  ? declared
                  : d.Init is not null ? _b.TypeOf(d.Init) : Type.I32;

        // A captured local lives in a heap cell the closure shares; the
        // register holds the cell's address, made here at the declaration
        // because that is the first moment the name exists.
        if (boxed && !_cellsMade.Contains(d))
        {
            VReg cell = CellFor(d, Math.Max(_t.WordSize, type.Size), d);
            _e.CopyTo(LocalReg(d), RegOperand.Of(cell));
        }

        if (d.Init is not null)
        {
            // A HOMED STRUCT LOCAL DECLARED WITH A CALL'S RESULT: the call
            // writes its storage (ResultInto), and there is nothing to copy.
            if (!boxed && !_addressTakenLocals.Contains(d) && HomedLocal(d, type) && !HasStructFields(StructOf(type))
                && (_b.Rewrites.TryGetValue(d.Init, out Expr? rewritten) ? rewritten : d.Init) is CallExpr made
                && _b.Calls.TryGetValue(made, out MethodSymbol? maker) && Buffered(maker) && RefCallee(made) is null
                && ReferenceEquals(StructOf(maker.Returns), StructOf(type)) && !maker.Returns.IsNullableValue && !type.IsNullableValue)
            {
                VReg home = RegOf(new SlotOperand(StructHome(d, type)));
                _resultInto = (home, maker, _callDepth + 1);
                _resultTaken = false;
                VReg answered = EvalAs(d.Init, type);
                _resultInto = null;
                if (!_resultTaken) StorePlace(new MemPlace(new SlotOperand(StructHome(d, type)), 0, type, false, true), answered);
                foreach (LocalDecl also in d.Also) EmitLocalDecl(also);
                return;
            }
            VReg value = EvalAs(d.Init, type);
            if (boxed)
            {
                // A STRUCT'S CELL HOLDS A HEAP COPY (HeapStruct), as StorePlace
                // writes one: the value a call answers is in its caller's
                // result buffer, and a cell holding that buffer's address held
                // a frame long gone when the lambda ran (Monomorphiser's
                // deferred members, natively).
                // With the cell's card (StoreIntoCell): the initialiser may
                // have collected since the cell was made, and made it old.
                StoreIntoCell(LocalReg(d), HeapStruct(d, value, type), type);
            }
            else if (_addressTakenLocals.Contains(d))
            {
                _e.Store(new SlotOperand(LocalSlot(d, type)), RegOperand.Of(value), 0, LoadSize(type));
            }
            else if (HomedLocal(d, type))
            {
                // ITS OWN STORAGE, the value copied in (HomedStruct).
                StorePlace(new MemPlace(new SlotOperand(StructHome(d, type)), 0, type, false, true), value);
            }
            else
            {
                _e.CopyTo(LocalReg(d), RegOperand.Of(value));
            }
        }
        else if (IsStructValue(type))
        {
            // A STRUCT LOCAL WITH NO INITIALISER IS A VALUE ALREADY, zero until
            // written, and C# lets it be written a field at a time (`Pair p;
            // p.A = 1;`): a local held in its own storage (HomedLocal) has
            // that slot zeroed here; any other has the block its fields live
            // in made here -- in the frame, or on the heap for a cell.
            if (!boxed && !_addressTakenLocals.Contains(d) && HomedLocal(d, type))
            {
                VReg home = RegOf(new SlotOperand(StructHome(d, type)));
                if (HasStructFields(StructOf(type))) ZeroTree(home, StructOf(type));
                else _e.Emit(Opcode.MemSet, null, R(home), new ImmOperand(0, IrType.I32), Imm(Math.Max(1, StructOf(type).InstanceSize), IrTypes.Word));
                foreach (LocalDecl also in d.Also) EmitLocalDecl(also);
                return;
            }
            VReg zero = NewStruct(d, StructOf(type), frame: !boxed);
            if (boxed)
            {
                StoreIntoCell(LocalReg(d), zero, type);
            }
            else if (_addressTakenLocals.Contains(d))
            {
                _e.Store(new SlotOperand(LocalSlot(d, type)), RegOperand.Of(zero), 0, LoadSize(type));
            }
            else
            {
                _e.CopyTo(LocalReg(d), RegOperand.Of(zero));
            }
        }
        else if (!boxed)
        {
            // Make the register exist so later reads have a definition,
            // and give the address-taken kind its slot.
            if (_addressTakenLocals.Contains(d))
            {
                LocalSlot(d, type);
            }
            LocalReg(d);
        }

        foreach (LocalDecl also in d.Also)
        {
            EmitLocalDecl(also);
        }
    }

    /// <summary>
    /// A loop over an array or a string. Anything else was rewritten by the
    /// binder into GetEnumerator and MoveNext, which arrive here as ordinary
    /// statements.
    /// </summary>
    private void EmitForeach(ForeachStmt fe)
    {
        if (_b.Lowered.TryGetValue(fe, out Stmt? rewritten))
        {
            EmitStmt(rewritten);
            return;
        }

        if (!_b.ForeachSlot.TryGetValue(fe, out int elem))
        {
            Error(fe, "foreach did not bind");
            return;
        }

        Type sequenceType = _b.TypeOf(fe.Sequence);
        Type element = sequenceType.Element
                    ?? (sequenceType.Prim == Prim.String ? Type.Char : Type.I32);

        VReg seq = Eval(fe.Sequence);
        VReg index = _f.NewReg(IrType.I32, "i");
        _e.CopyTo(index, new ImmOperand(0, IrType.I32));
        VReg count = sequenceType.IsArray ? _e.Unary(Opcode.ArrayLength, R(seq), IrType.I32) : CountOf(_e, seq);

        Block top = _f.NewBlock("foreach");
        Block body = _f.NewBlock("febody");
        Block step = _f.NewBlock("festep");
        Block end = _f.NewBlock("endforeach");

        _e.Jump(top);
        _e.SetBlock(top);
        _e.Branch(_e.Binary(Opcode.LtS, index, count), body, end);

        _e.SetBlock(body);
        // No bounds check: the loop's own test is the bound.
        int stride = sequenceType.Prim == Prim.String ? 2 : ElementStride(element);
        Type stored = sequenceType.Prim == Prim.String ? Type.Char : element;
        VReg addr = _e.Binary(Opcode.Add, seq, ElementOffset(index, stride));
        bool inline = sequenceType.Prim != Prim.String && InlineElement(stored);
        VReg value = LoadPlace(new MemPlace(RegOperand.Of(addr), _t.ArrayHeaderBytes, stored, Inline: inline));
        // A CURSOR A LAMBDA CAPTURES is read through its cell, so the element
        // goes there -- a new cell each time round, as C# 5 has it, so each
        // lambda keeps its own iteration's value. Written to the slot, the
        // body and the lambdas read a cell nothing had filled. NOT ONE IN THE
        // METHOD'S ENVIRONMENT BLOCK (FreshCell): a call-only local function
        // in the loop reads its word there, and a cell made anew each lap
        // left the word empty -- `foreach (string path in files)` with such a
        // function naming path read null. The word is the frame's, written
        // in place as a pattern's binding there is (BindPattern), never
        // stored as into a block just made.
        if (_b.PatternSym.TryGetValue(fe, out LocalSym? named) && named.Boxed
            && _symCells.TryGetValue(named, out VReg? cell) && cell is not null)
        {
            FreshCell(fe, named, cell);
            // In the block, in place; else into its new cell, where a lambda
            // keeps a copy of the element, not where it is in the array.
            if (_env is { } env && env.Syms.ContainsKey(named))
                _e.Store(RegOperand.Of(cell), RegOperand.Of(value), 0, LoadSize(element));
            else
                StoreNew(cell, inline ? CopyStruct(fe, value, StructOf(stored)) : value, 0, element);
        }
        else
        {
            // A struct element's cursor is a copy, as C#'s is: not where the
            // element is in the array, which the body may write -- into the
            // cursor's own storage where it has one (SymHome).
            if (IsStructValue(element) && value.Type == IrTypes.Word && HomedStruct(element)
                && (named is null || !_addressTakenSyms.Contains(named)))
            {
                WriteSlotLocal(elem, element, value);
            }
            else
            {
                VReg cursor = SlotReg(elem, IrTypes.Of(element));
                if (IsStructValue(element) && value.Type == IrTypes.Word && !_heapStructs.Contains(value))
                    value = CopyStruct(fe, value, StructOf(element), frame: true);
                _e.CopyTo(cursor, RegOperand.Of(value));
            }
        }

        _loops.Add((end, step, _openHandlers.Count, _openHandlers.Count));
        EmitStmt(fe.Body);
        _loops.RemoveAt(_loops.Count - 1);
        if (!_e.Closed)
        {
            _e.Jump(step);
        }

        _e.SetBlock(step);
        _e.CopyTo(index, RegOperand.Of(_e.Binary(Opcode.Add, index, 1)));
        _e.Jump(top);
        _e.SetBlock(end);
    }

    private void EmitSwitch(SwitchStmt sw)
    {
        Block end = _f.NewBlock("endswitch");
        Block[] bodies = sw.Cases.Select(_ => _f.NewBlock("case")).ToArray();
        Block? defaultBlock = null;
        Dictionary<SwitchCase, Block> caseBlocks = new(ReferenceEqualityComparer.Instance);

        for (int i = 0; i < sw.Cases.Count; i++)
        {
            caseBlocks[sw.Cases[i]] = bodies[i];
            if (sw.Cases[i].Pattern is null)
            {
                defaultBlock = bodies[i];
            }
        }
        _switchBodies.Add((caseBlocks, _openHandlers.Count));

        // The subject once, into its slot; every label is a condition over a
        // SubjectExpr that reads it.
        Type of = _b.TypeOf(sw.Subject);
        VReg subject = Eval(sw.Subject);
        WriteSlotLocal(_b.SwitchSubject[sw], of, subject);
        // The value its constant cases are dispatched on: never a struct.
        VReg held = subject;

        Block fallback = defaultBlock ?? end;

        // NOT A NULLABLE VALUE'S, whose word is its cell: each label is asked
        // as the lifted == it is (BranchOn), or `case true:` of a bool? that
        // was true went to the default.
        if (!of.IsNullableValue && ConstantCases(sw, bodies) is { } entries && SearchOrder(entries, of, IsWideInteger(of)) is bool unsigned)
        {
            Dispatch(held, entries, 0, entries.Count, fallback, IsWideInteger(of), unsigned);
        }
        else if (of.Prim == Prim.String && StringCases(sw, bodies) is { } byLength)
        {
            DispatchStrings(sw, held, bodies, byLength, fallback);
        }
        else
        {
            for (int i = 0; i < sw.Cases.Count; i++)
            {
                if (sw.Cases[i].Pattern is not Expr label)
                {
                    continue;
                }
                Block next = _f.NewBlock("nextcase");
                BranchOn(label, bodies[i], next);
                _e.SetBlock(next);
            }
            _e.Jump(fallback);
        }

        for (int i = 0; i < sw.Cases.Count; i++)
        {
            _e.SetBlock(bodies[i]);

            // Stacked labels: `case 1: case 3:` is one label with no body
            // that shares the next one's. Falling through to it is what the
            // language means here, and the only fall-through it allows.
            if (sw.Cases[i].Body.Count == 0 && i + 1 < sw.Cases.Count)
            {
                _e.Jump(bodies[i + 1]);
                continue;
            }

            // `continue` IN A SWITCH IS THE LOOP'S, and only `break` is the
            // switch's own. Given the switch's end for both, `default:
            // continue;` fell out of the switch and ran the rest of the loop's
            // body with the last turn's values.
            _loops.Add(_loops.Count > 0
                ? (end, _loops[^1].Continue, _openHandlers.Count, _loops[^1].Continues)
                : (end, end, _openHandlers.Count, _openHandlers.Count));
            // The section's locals of an earlier section's name that a closure
            // holds: a cell of their own each time the section is entered,
            // as a declared local's is at its declaration.
            if (_b.SectionLocals.TryGetValue(sw.Cases[i], out List<LocalSym>? sectionLocals))
                foreach (LocalSym local in sectionLocals)
                    if (local.Boxed && _symCells.TryGetValue(local, out VReg? cell) && cell is not null) FreshCell(sw.Cases[i].Body[0], local, cell);
            foreach (Stmt body in sw.Cases[i].Body)
            {
                EmitStmt(body);
                if (_e.Closed)
                {
                    break;
                }
            }
            _loops.RemoveAt(_loops.Count - 1);
            if (!_e.Closed)
            {
                _e.Jump(end);
            }
        }

        _e.SetBlock(end);
        _switchBodies.RemoveAt(_switchBodies.Count - 1);
    }

    /// <summary>
    /// Every label as an integer constant equality on the subject -- char and
    /// enum constants too (Fold.TryConst) -- with its body, sorted by value;
    /// null when any label is something else, or a value is labelled twice
    /// (the branches sort that out, as they always did).
    /// </summary>
    private List<(long Value, Block Target)>? ConstantCases(SwitchStmt sw, Block[] bodies)
    {
        List<(long Value, Block Target)> entries = new();
        for (int i = 0; i < sw.Cases.Count; i++)
        {
            if (sw.Cases[i].Pattern is null)
            {
                continue;
            }
            if (!TryCaseConstant(sw.Cases[i].Pattern!, out long value))
            {
                return null;
            }
            entries.Add((value, bodies[i]));
        }
        if (entries.Count == 0) return null;
        entries.Sort((a, b) => a.Value.CompareTo(b.Value));
        for (int i = 1; i < entries.Count; i++)
        {
            if (entries[i].Value == entries[i - 1].Value) return null;
        }
        return entries;
    }

    /// <summary>
    /// THE ORDER A SEARCH OVER THE SORTED VALUES COMPARES IN, which must be
    /// the order they were sorted in, or a value is sent the wrong way and
    /// never reaches its own label: unsigned (true) where no value is
    /// negative and every one fits below the key's sign bit, or the subject
    /// is unsigned -- a key above every value goes right whichever its sign,
    /// and matches nothing there -- signed (false) where some are negative
    /// and the subject is signed. Null where neither holds: the labels are
    /// tried in turn, as before.
    /// </summary>
    private static bool? SearchOrder(List<(long Value, Block Target)> entries, Type of, bool wide)
    {
        long sign = wide ? long.MinValue : int.MinValue;
        bool negative = entries[0].Value < 0;
        bool unsignedSubject = of.IsUnsigned || of.Prim is Prim.Char or Prim.Bool;
        if (!negative)
        {
            long top = entries[^1].Value;
            if (unsignedSubject || wide || top <= int.MaxValue) return true;
            return null;
        }
        if (!unsignedSubject && (wide || entries[0].Value >= sign)) return false;
        return null;
    }

    /// <summary>
    /// THE SWITCH OVER entries[lo, hi): a jump table where they are dense --
    /// at most twice as many entries as cases, and eight more, and at least
    /// four cases -- a run of compares where there are three or fewer, and
    /// otherwise a split at the middle value and each half the same way.
    /// The whole switch dense is the one table it always was; a sparse one
    /// (a lexer's punctuation, a parser's token kinds) is log n compares down
    /// to a dense cluster's table or a short run, where it was a compare for
    /// every label before its own. Every leaf asks its value exactly (a
    /// table's range, a compare's equality), so a key between labels finds
    /// the fallback. A 64-bit key's table takes its range in 64 bits before
    /// the index is narrowed: narrowed first, a value 2^32 away from a label
    /// was that label.
    /// </summary>
    private void Dispatch(VReg key, List<(long Value, Block Target)> entries, int lo, int hi, Block fallback, bool wide, bool unsigned)
    {
        int n = hi - lo;
        if (n == 0)
        {
            _e.Jump(fallback);
            return;
        }
        long min = entries[lo].Value;
        long max = entries[hi - 1].Value;
        long span = max - min + 1;
        if (n >= 4 && span > 0 && span <= 2L * n + 8 && span <= 4096)
        {
            Block[] table = new Block[span];
            Array.Fill(table, fallback);
            for (int i = lo; i < hi; i++) table[entries[i].Value - min] = entries[i].Target;
            VReg index = min != 0 ? _e.Binary(Opcode.Sub, key, min) : key;
            if (wide)
            {
                Block within = _f.NewBlock("switchtable");
                _e.Branch(_e.Binary(Opcode.LtU, index, span), within, fallback);
                _e.SetBlock(within);
                index = _e.Unary(Opcode.Trunc64, index);
            }
            _e.Switch(RegOperand.Of(index), table, fallback);
            return;
        }
        if (n <= 3)
        {
            for (int i = lo; i < hi; i++)
            {
                Block next = i + 1 < hi ? _f.NewBlock("nextcase") : fallback;
                _e.Branch(_e.Binary(Opcode.Eq, key, entries[i].Value), entries[i].Target, next);
                if (next != fallback) _e.SetBlock(next);
            }
            return;
        }
        int mid = lo + n / 2;
        Block below = _f.NewBlock("switchbelow");
        Block above = _f.NewBlock("switchabove");
        _e.Branch(_e.Binary(unsigned ? Opcode.LtU : Opcode.LtS, key, entries[mid].Value), below, above);
        _e.SetBlock(below);
        Dispatch(key, entries, lo, mid, fallback, wide, unsigned);
        _e.SetBlock(above);
        Dispatch(key, entries, mid, hi, fallback, wide, unsigned);
    }

    /// <summary>
    /// A SWITCH ON A STRING, every label a literal and four or more of them,
    /// none of them null: the cases grouped by their length, in the order
    /// they are written within each. Null for any other.
    /// </summary>
    private SortedDictionary<int, List<int>>? StringCases(SwitchStmt sw, Block[] bodies)
    {
        SortedDictionary<int, List<int>> byLength = new();
        int count = 0;
        for (int i = 0; i < sw.Cases.Count; i++)
        {
            if (sw.Cases[i].Pattern is null) continue;
            if (sw.Cases[i].Pattern is not BinaryExpr { Op: BinOp.Eq } eq) return null;
            LiteralExpr? literal = (eq.Left, eq.Right) switch
            {
                (SubjectExpr, LiteralExpr { Kind: Lit.Str } r) => r,
                (LiteralExpr { Kind: Lit.Str } l, SubjectExpr) => l,
                _ => null,
            };
            // As written, not rewritten by the binder into something else.
            if (literal is null || _b.Rewrites.ContainsKey(eq) || _b.Rewrites.ContainsKey(literal)) return null;
            if (!byLength.TryGetValue(literal.Text.Length, out List<int>? group)) byLength[literal.Text.Length] = group = new();
            group.Add(i);
            count++;
        }
        return count >= 4 ? byLength : null;
    }

    /// <summary>
    /// The string switch by its subject's length first (Dispatch, over the
    /// lengths the labels have), then the labels of that length compared in
    /// the order they are written: a keyword switch compares the few labels
    /// as long as the subject where it compared every one before its own.
    /// A null subject equals no literal, and goes where no label matched.
    /// </summary>
    private void DispatchStrings(SwitchStmt sw, VReg held, Block[] bodies, SortedDictionary<int, List<int>> byLength, Block fallback)
    {
        Block counted = _f.NewBlock("switchlength");
        _e.Branch(_e.Binary(Opcode.Eq, held, 0), fallback, counted);
        _e.SetBlock(counted);
        VReg length = CountOf(_e, held);
        List<(long Value, Block Target)> entries = new();
        List<(Block Group, List<int> Cases)> groups = new();
        foreach ((int len, List<int> cases) in byLength)
        {
            Block group = _f.NewBlock("switchgroup");
            entries.Add((len, group));
            groups.Add((group, cases));
        }
        Dispatch(length, entries, 0, entries.Count, fallback, wide: false, unsigned: true);
        foreach ((Block group, List<int> cases) in groups)
        {
            _e.SetBlock(group);
            foreach (int i in cases)
            {
                Block next = _f.NewBlock("nextcase");
                BranchOn(sw.Cases[i].Pattern!, bodies[i], next);
                _e.SetBlock(next);
            }
            _e.Jump(fallback);
        }
    }

    /// <summary>A case label of the form `subject == constant`, or `constant` on its own.</summary>
    private bool TryCaseConstant(Expr pattern, out long value)
    {
        // `case Open:` is parsed as a type pattern and bound as the value
        // pattern it is (Binder: a constant that hides no type): the label is
        // the rewrite's.
        if (_b.Rewrites.TryGetValue(pattern, out Expr? bound)) pattern = bound;
        if (pattern is BinaryExpr { Op: BinOp.Eq } eq)
        {
            if (eq.Left is SubjectExpr && Fold.TryConst(eq.Right, out value, NamedConstant)) return true;
            if (eq.Right is SubjectExpr && Fold.TryConst(eq.Left, out value, NamedConstant)) return true;
        }
        return Fold.TryConst(pattern, out value, NamedConstant);
    }

    /// <summary>
    /// A NAMED CONSTANT'S VALUE: an enum member or a `const` the checker
    /// resolved, integral. Without it a switch over an enum -- `switch
    /// (n.Kind)`, every pass of the compiler's own -- never made its jump
    /// table, and ran a compare and a branch for every case above the one
    /// taken.
    ///
    /// With its type, which the folder works each step out at. nint.MinValue
    /// and its kin are named as constants here but are not C#'s: they are
    /// properties, so an expression made of them is worked out at run time.
    /// </summary>
    private (long Value, Prim Type)? NamedConstant(Expr e)
        => e is MemberExpr or NameExpr && _b.Resolved.TryGetValue(e, out Sym? sym)
            && e is not MemberExpr { Target: NameExpr { Name: "nint" or "nuint" } }
            && sym is ConstSym { Text: null } k ? (k.Value, Fold.Whole(k.Type)) : null;

    // ---- exceptions ----------------------------------------------------------------

    private const int HandlerBytes = 16;
    private const int HandlerPrev = 0, HandlerAddr = 4, HandlerSp = 8, HandlerFp = 12;

    /// <summary>
    /// Opens a handler: a record on this frame, linked at the head of the
    /// chain, remembering where to land and what the stack and frame pointers
    /// were. The offsets are the word size times the field index, so the
    /// record is the same shape on a 64-bit target.
    /// </summary>
    private FrameSlot PushHandler(Block landing)
    {
        int w = _t.WordSize;
        FrameSlot rec = _f.NewSlot(4 * w, w, "handler");
        VReg recAddr = _e.SlotAddress(rec);
        // The thread's block read once: nothing between here and the head's
        // write can move this thread to another block (no call, no change
        // of GS) -- read twice, every try's entry loaded it twice.
        VReg block = ThreadBlockNow();
        VReg head = ChainRead(block, TlsHandler / 4 * w);
        ChainWrite(recAddr, R(head), HandlerPrev / 4 * w);
        ChainWrite(recAddr, R(_e.LabelAddress(landing)), HandlerAddr / 4 * w);
        VReg sp = _e.Reg(IrTypes.Word, "sp");
        _e.Emit(Opcode.StackPointer, sp);
        ChainWrite(recAddr, R(sp), HandlerSp / 4 * w);
        VReg fp = _e.Reg(IrTypes.Word, "fp");
        _e.Emit(Opcode.FramePointer, fp);
        ChainWrite(recAddr, R(fp), HandlerFp / 4 * w);
        ChainWrite(block, R(recAddr), TlsHandler / 4 * w);
        return rec;
    }

    /// <summary>
    /// A WORD OF THE HANDLER CHAIN, read or written: a record's link, its
    /// landing, its stack and frame pointers, and the chain's head in the
    /// thread block. Frame and code addresses, never a reference to an
    /// object, so numbers (Instr.Number) to every analysis that follows
    /// references. As references, each record was the thread block's, read
    /// back as the unknown object's; and in an iterator or an async body,
    /// whose frame the machine saves, the record saved into the machine was
    /// a place whose every load read whatever any place was written --
    /// stored back into the chain, everything the machine held became the
    /// unknown object's, and none of it was ever given back.
    /// </summary>
    private VReg ChainRead(VReg address, long offset) => Numbered(_e, _e.Load(IrTypes.Word, address, offset));

    private void ChainWrite(VReg address, Operand value, long offset)
    {
        _e.Store(R(address), value, offset);
        _e.Block.Instrs[^1].Number = true;
    }

    /// <summary>Closes the innermost handler: the chain's head goes back to what it was.</summary>
    private void PopHandler(FrameSlot rec)
    {
        int w = _t.WordSize;
        VReg recAddr = _e.SlotAddress(rec);
        VReg prev = ChainRead(recAddr, HandlerPrev / 4 * w);
        ChainWrite(ThreadBlockNow(), R(prev), TlsHandler / 4 * w);
    }

    /// <summary>
    /// Throws: unlinks the head record and unwinds to it with the object. No
    /// handler at all is the program's fault, and the runtime says so.
    /// </summary>
    private void EmitThrow(Expr value, Node at)
    {
        VReg obj = Eval(value);

        // WHERE THIS THROW IS, recorded into the exception before anything
        // unwinds, because afterwards the stack no longer says. The frame
        // pointer is read HERE and handed over, so the answer does not depend
        // on whether the runtime's own helpers were inlined into each other.
        //
        // Only a `throw expr`, never a bare `throw;`: a rethrow keeps the
        // trace the first throw recorded, which is what C# promises and the
        // whole reason the two are spelled differently.
        if (RuntimeMethod("Capture", 4) is MethodSymbol capture)
        {
            Require(capture);
            VReg frame = _e.Reg(IrTypes.Word, "fp");
            _e.Emit(Opcode.FramePointer, frame);
            // A frame chain names callers, not the current instruction. Keep
            // the throwing source location explicitly, even if Capture or its
            // callers are inlined; no extra machine frame is required.
            string site = "   at " + (_f.Display ?? _f.Name);
            string file = _f.SourceFile ?? at.File;
            if (!string.IsNullOrEmpty(file)) site += " in " + file + ":line " + at.Line;
            // AS BYTES, as a descriptor's name is (InternNameBytes): spelt out
            // only when the trace is read (Exception.Named). Every throw's
            // line in UTF-16 was 220 KB of the GUI module.
            // AND WHERE AN EXCEPTION KEEPS ITS SITE (Exception._siteName): the
            // collector's cut of a module's range clears a site into it
            // (Gc.BlockReferencesInto, Runtime.ExceptionSite$). The compile's
            // constant: taking the field's address in the library made every
            // exception escape, and none was freed where caught.
            _e.Call(CallLabel(capture), IrType.Void, R(obj), R(AsParam(frame, capture.Params[1].Type)), new SymOperand(InternNameBytes(site)),
                new ImmOperand(ExceptionSiteAt(), IrTypes.Word));
        }

        // A throw that leaves catch bodies -- no handler opened inside them
        // since -- ends their hold on their exceptions, after the new one is
        // made (it may carry the old one as its inner exception) and before
        // it unwinds. Not a catch's own exception thrown again: that is
        // handed on, not ended.
        for (int c = _openCatches.Count - 1; c >= 0 && _openCatches[c].Depth >= _openHandlers.Count; c--)
        {
            if (value is NameExpr { Name: var thrown } && thrown == _openCatches[c].Clause.Name) continue;
            EndCatch(_openCatches[c].Keep);
        }

        Rethrow(obj, at);
    }

    /// <summary>
    /// The end of a catch body's hold on its exception: Runtime.CatchEnd,
    /// which does nothing. The escape pass makes it a free when the body let
    /// the exception go nowhere else (Escape.OwnCaught).
    /// </summary>
    private void EndCatch(FrameSlot keep)
    {
        if (RuntimeMethod("CatchEnd", 1) is not MethodSymbol end) return;
        Require(end);
        VReg held = _e.Load(IrTypes.Word, new SlotOperand(keep));
        _e.Call(CallLabel(end), IrType.Void, R(held));
        // What the catch takes: the escape pass judges thrown objects by the
        // catches their type can reach (Escape.ThrownIn); none is a catch-all.
        _e.Block.Instrs[^1].DispatchType = _catchTypes.GetValueOrDefault(keep);
    }

    /// `leaving`: this unwind leaves a coroutine's method (AsyncFrame.LeavingUnwinds).
    private void Rethrow(VReg obj, Node at, bool handedOn = false, bool leaving = false)
    {
        int w = _t.WordSize;
        VReg head = ChainRead(ThreadBlockNow(), TlsHandler / 4 * w);
        Block none = _f.NewBlock("nohandler");
        Block some = _f.NewBlock("unwind");
        _e.Branch(head, some, none);

        _e.SetBlock(some);
        VReg prev = ChainRead(head, HandlerPrev / 4 * w);
        ChainWrite(ThreadBlockNow(), R(prev), TlsHandler / 4 * w);
        _e.Emit(Opcode.Unwind, null, RegOperand.Of(head), RegOperand.Of(obj));
        // What a landing pad received, handed on untouched (Instr.HandedOn).
        if (handedOn) _e.Block.Instrs[^1].DispatchType = Instr.HandedOn;
        if (leaving && _f.Async is { } coroutine) coroutine.LeavingUnwinds.Add(_e.Block.Instrs[^1]);

        _e.SetBlock(none);
        MethodSymbol? unhandled = RuntimeMethod("Unhandled", 1);
        if (unhandled is not null)
        {
            Require(unhandled);
            _e.Call(CallLabel(unhandled), IrType.Void, RegOperand.Of(obj));
        }
        _e.Emit(Opcode.Trap, null);
        _e.Unreachable();

        // Whatever follows is unreachable; give it a block so emission can continue.
        _e.SetBlock(_f.NewBlock("afterthrow"));
    }

    /// <summary>The exception object on entry to a landing pad.</summary>
    private VReg LandingValue(Block pad)
    {
        pad.IsLandingPad = true;
        _e.SetBlock(pad);
        return _e.Call("__exception", IrTypes.Word)!;
    }

    private void EmitTry(TryStmt t)
    {
        if (t.Finally is not null && t.Catches.Count > 0)
        {
            EmitProtected(t.Finally, () =>
            {
                TryStmt inner = new() { Body = t.Body, Line = t.Line, Col = t.Col };
                inner.Catches.AddRange(t.Catches);
                EmitTry(inner);
            });
            return;
        }

        if (t.Finally is not null)
        {
            EmitProtected(t.Finally, () => EmitStmt(t.Body));
            return;
        }

        EmitCatching(t);
    }

    /// <summary>
    /// A body under a finally. The block is emitted twice -- once on the
    /// normal path, once on the unwinding path -- because sharing one copy
    /// needs a return address for it, and that is a second thing to get
    /// right on the path where something has already gone wrong.
    /// </summary>
    private void EmitProtected(AstBlock fin, Action body)
    {
        Block landing = _f.NewBlock("finally");
        Block end = _f.NewBlock("endfinally");

        FrameSlot rec = PushHandler(landing);
        _openHandlers.Add((rec, fin));
        body();
        _openHandlers.RemoveAt(_openHandlers.Count - 1);

        if (!_e.Closed)
        {
            PopHandler(rec);
            EmitStmt(fin);
            if (!_e.Closed)
            {
                _e.Jump(end);
            }
        }

        // Unwinding: the record is already unlinked. Run the block and carry
        // on outward with the same object.
        VReg exc = LandingValue(landing);
        FrameSlot keep = _f.NewSlot(_t.WordSize, _t.WordSize, "exc");
        _e.Store(new SlotOperand(keep), RegOperand.Of(exc));
        EmitStmt(fin);
        if (!_e.Closed)
        {
            VReg again = _e.Load(IrTypes.Word, new SlotOperand(keep));
            Rethrow(again, fin, handedOn: true);
        }

        _e.SetBlock(end);
    }

    /// <summary>
    /// A try with catches: each clause is a type test on the object the
    /// unwinder handed over, then an optional filter. Nothing matching means
    /// it was never this method's to deal with.
    /// </summary>
    private void EmitCatching(TryStmt t)
    {
        Block landing = _f.NewBlock("catch");
        Block end = _f.NewBlock("endtry");

        FrameSlot rec = PushHandler(landing);
        _openHandlers.Add((rec, null));
        EmitStmt(t.Body);
        _openHandlers.RemoveAt(_openHandlers.Count - 1);

        if (!_e.Closed)
        {
            PopHandler(rec);
            _e.Jump(end);
        }

        VReg exc = LandingValue(landing);
        FrameSlot keep = _f.NewSlot(_t.WordSize, _t.WordSize, "exc");
        _e.Store(new SlotOperand(keep), RegOperand.Of(exc));

        foreach (CatchClause c in t.Catches)
        {
            Block next = _f.NewBlock("nocatch");
            Block body = _f.NewBlock("catchbody");
            VReg obj = _e.Load(IrTypes.Word, new SlotOperand(keep));

            if (_b.CatchType.TryGetValue(c, out TypeSymbol? want))
            {
                // A shared copy's catch of a type over its parameters asks
                // what that type is for the object at hand (CanonTest), or
                // in a shared method copy at this call (ShapeTest), as `is`
                // does: over the machine word it names a type nothing throws.
                VReg matched = ShapeOf(c) is { } caughtShape
                    ? ShapeTest(caughtShape, obj, () => TypeTest(obj, want))
                    : c.CanonSlot >= 0 ? CanonTest(c, obj, () => TypeTest(obj, want))
                    : TypeTest(obj, want);
                _e.Branch(matched, body, next);
            }
            else
            {
                _e.Jump(body);
            }

            _e.SetBlock(body);
            if (_b.CatchSlot.TryGetValue(c, out int slot))
            {
                // Into the cell when a lambda captures it (BindPattern).
                BindPattern(c, slot, Type.Any, obj);
            }

            if (c.When is Expr filter)
            {
                Block accepted = _f.NewBlock("filtered");
                BranchOn(filter, accepted, next);
                _e.SetBlock(accepted);
            }

            _openCatches.Add((_openHandlers.Count, keep, c));
            // What the escape pass judges the catch by (EndCatch): a shared
            // copy's names its type over __canon, which Escape.CatchesForeign
            // takes for every instantiation of it; a shared method copy's
            // takes whatever its type arguments make it, everything to the
            // escape pass.
            _catchTypes[keep] = ShapeOf(c) is not null ? null
                : _b.CatchType.TryGetValue(c, out TypeSymbol? caught) ? DescriptorOf(caught) : null;
            EmitStmt(c.Body);
            _openCatches.RemoveAt(_openCatches.Count - 1);
            if (!_e.Closed)
            {
                EndCatch(keep);
                _e.Jump(end);
            }
            _catchTypes.Remove(keep);
            _e.SetBlock(next);
        }

        // Nothing here wanted it: handed on as it came, unless a filter may have kept it.
        VReg leftover = _e.Load(IrTypes.Word, new SlotOperand(keep));
        Rethrow(leftover, t, handedOn: t.Catches.All(c => c.When is null));
        _e.SetBlock(end);
    }

    /// <summary>
    /// Leaves every open try on the way to a return: each record unlinked and
    /// each finally run, innermost first. The return value is already in its
    /// register, which the finally blocks do not touch.
    /// </summary>
    private void UnwindToReturn() => UnwindTo(0);

    /// <summary>The labels of the blocks being emitted, innermost last (AstBlock, GotoStmt).</summary>
    private readonly List<Dictionary<LabeledStmt, (Block Target, int Depth)>> _labelTargets = new();

    private (Block Target, int Depth)? LabelTarget(LabeledStmt label)
    {
        for (int k = _labelTargets.Count - 1; k >= 0; k--)
            if (_labelTargets[k].TryGetValue(label, out var found)) return found;
        return null;
    }

    /// <summary>
    /// Leaves every try opened since <paramref name="depth"/> handlers were
    /// open: a break, continue or goto case out of a try, or a return out of
    /// all of them.
    /// </summary>
    private void UnwindTo(int depth)
    {
        // Out of the catch bodies this leaves, innermost first: a break,
        // continue, return or goto ends each one's hold on its exception.
        for (int c = _openCatches.Count - 1; c >= 0 && _openCatches[c].Depth >= depth; c--)
        {
            EndCatch(_openCatches[c].Keep);
        }

        List<(FrameSlot Record, AstBlock? Finally)> saved = _openHandlers.ToList();

        for (int i = saved.Count - 1; i >= depth; i--)
        {
            PopHandler(saved[i].Record);

            if (saved[i].Finally is AstBlock fin)
            {
                // The finally runs with only the handlers OUTSIDE it open, so
                // a return inside it unwinds those and not itself again.
                _openHandlers.Clear();
                _openHandlers.AddRange(saved.Take(i));
                EmitStmt(fin);
                if (_e.Closed)
                {
                    break;
                }
            }
        }

        _openHandlers.Clear();
        _openHandlers.AddRange(saved);
    }

    /// <summary>
    /// The offset in an exception of its site field (Exception._siteName),
    /// for Runtime.Capture to hand the collector; 0 where the library compiled
    /// here has no such field. A field inside the object's header (its
    /// descriptor and sync words) would have the collector clear a header word.
    /// </summary>
    private long ExceptionSiteAt()
    {
        if (!_b.Types.TryGetValue("Exception", out TypeSymbol? exception) || exception.Kind != TypeKind.Class
            || exception.FindField("_siteName") is not { Static: false } site)
            return 0;
        if (site.Offset < _t.ObjectHeaderBytes) throw new InvalidOperationException($"Exception._siteName at offset {site.Offset}, inside the object's {_t.ObjectHeaderBytes}-byte header");
        return site.Offset;
    }
}
