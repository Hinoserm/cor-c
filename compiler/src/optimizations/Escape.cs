#nullable enable
using Corsac.Lang.Ir;
using Corsac.Lang.Lto;

namespace Corsac.Lang.Opt;

using Block = Corsac.Lang.Ir.Block;

/// <summary>
/// Escape analysis: an object whose reference never leaves the function
/// that made it does not need the heap.
///
/// The collector is the last resort, not the first (see the design's
/// "Memory" section). Most objects have lifetimes the compiler can prove:
/// the buffer a number is formatted into, an enumerator, a closure that is
/// called and dropped. After inlining, each of those is an allocation and
/// its every use in one function, and this pass decides whether the
/// reference ESCAPES -- is stored somewhere that outlives the function,
/// returned, handed to a callee that keeps it, or captured by anything the
/// analysis cannot see. One that does not escape becomes a frame slot,
/// zeroed as the allocator would have zeroed it, and the call is gone.
///
/// The rules are conservative in every direction the analysis cannot see:
/// a store of the pointer as a VALUE escapes, an indirect call escapes, an
/// atomic escapes, and a callee's parameter escapes unless the callee was
/// analysed and proved otherwise. What does NOT escape: using the pointer
/// as the base of a load or store (that is reading or writing the object),
/// copying it, adding a constant to it (a field address), passing it to a
/// system call (the kernel reads the memory during the call and keeps no
/// pointer -- a rule the runtime keeps by design), and passing it to a
/// callee whose summary says the parameter stays put.
///
/// An allocation inside a loop may be promoted only if nothing derived from
/// the previous iteration's object is still live when the allocation runs
/// again, since the slot is reused: that is the liveness check.
///
/// After promotion, if no allocation is reachable from the entry, the
/// program needs no collector, and Module.NeedsHeap says so.
/// </summary>
public sealed partial class Escape : IModulePass
{
    public string Name => "escape";

    /// <summary>The allocator every `new` calls. Its label is the runtime contract.</summary>
    public const string Allocator = Corsac.Lang.Lto.RuntimeAbi.Alloc;

    /// <summary>The allocator for memory that holds no references (strings, byte arrays).</summary>
    public const string LeafAllocator = Corsac.Lang.Lto.RuntimeAbi.AllocLeaf;

    /// <summary>Runtime.AllocObject: an object the caller gives its vtable next, scanned by its descriptor.</summary>
    public const string ObjectAllocator = Corsac.Lang.Lto.RuntimeAbi.AllocObject;

    /// <summary>Any of the collecting allocators: every pass that follows an allocation follows all three.</summary>
    public static bool IsAllocator(string? callee) => callee == Allocator || callee == LeafAllocator || callee == ObjectAllocator;

    /// <summary>--collector-report FILE: where the allocations left to the collector are written (Report).</summary>
    public static string? CollectorReport { get; set; }

    /// <summary>What made each allocation escape, as the analysis found it, while a report is wanted.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Instr, string> Escaped = new();

    private static readonly object ReportGate = new();

    /// <summary>An allocation an earlier run placed a free for: not reported.</summary>
    private static readonly string FreedMark = "freed by the compiler";

    /// <summary>
    /// THE ALLOCATIONS LEFT TO THE COLLECTOR, written to CollectorReport: each
    /// allocator call still in the module once every lifetime pass has run
    /// -- not put in the frame, not freed by the compiler, not given to a
    /// region -- with its function, its size and what made it escape (the
    /// instruction the analysis stopped at), or why else it was left. What
    /// the memory tiers' work (tier 1 frame, tier 2 compiler frees, tier 3
    /// collector) reads to find what still reaches tier 3.
    /// </summary>
    public static void Report(Module m)
    {
        // At the link, each function's word is its code as the backend
        // regenerates it (ReportFunction), not a late run whose result a
        // later run replaced.
        if (CollectorReport is null || m.AtLink) return;
        foreach (Function f in m.Functions) ReportFunction(f);
    }

    /// <summary>One function's allocations left to the collector, as its code now stands.</summary>
    public static void ReportFunction(Function f)
    {
        if (CollectorReport is null) return;
        {
            System.Text.StringBuilder text = new();
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                {
                    if (i.Op != Opcode.Call || !IsAllocator(i.Callee)) continue;
                    string size = i.Operands.Count > 0 && i.Operands[0] is ImmOperand { Value: var n } ? n.ToString() : "?";
                    string why = Escaped.TryGetValue(i, out string? reason) ? reason : "not judged (made after the lifetime passes, or no free point found)";
                    if (ReferenceEquals(why, FreedMark)) continue;
                    text.Append(f.Name).Append('\t').Append(size).Append('\t').Append(why.Replace('\t', ' ').Replace('\n', ' ')).Append('\n');
                }
            // THE LAST RUN'S WORD: the link runs a unit's late passes again
            // once the whole program has answered its conditions, and what
            // that run leaves is what is linked.
            lock (ReportGate) ReportLines[f.Name] = text.ToString();
        }
    }

    /// <summary>Each function's allocations left to the collector, as its last run of the late passes left them.</summary>
    private static readonly Dictionary<string, string> ReportLines = new(StringComparer.Ordinal);

    /// <summary>The report written, once, as the compile or link ends.</summary>
    public static void WriteReport()
    {
        if (CollectorReport is not { } path) return;
        lock (ReportGate)
        {
            System.Text.StringBuilder all = new();
            foreach (string name in ReportLines.Keys.Order(StringComparer.Ordinal)) all.Append(ReportLines[name]);
            // Appended: a link's worker processes each add their own.
            File.AppendAllText(path, all.ToString());
        }
    }

    /// <summary>The write barrier compiled code calls with the slot being overwritten.</summary>
    public const string Barrier = Corsac.Lang.Lto.RuntimeAbi.WriteBarrier;

    /// <summary>The same told the overwritten reference itself (Runtime.WriteBarrierValues).</summary>
    public const string ValueBarrier = Corsac.Lang.Lto.RuntimeAbi.WriteBarrierValues;

    /// <summary>At most this many bytes of a frame go to promoted objects.</summary>
    public int FrameBudget { get; init; } = 4096;

    /// <summary>A promoted object may be at most this large.</summary>
    public int ObjectLimit { get; init; } = 1024;

    public int Promoted { get; private set; }

    public void Run(Module m)
    {
        // The frees this run inserted are known to the analyses through a
        // thread's static (_inserted); left set, it kept the last unit's IR
        // alive for as long as the thread lived. The flow graphs Reaches
        // built (_reachGraphs) hold their functions, so they go too.
        _repeating = new(ReferenceEqualityComparer.Instance);
        AnalysisCache.Open();
        Dictionary<Instr, Instr>? sequences = m.AtLink ? StoresOfSequences(m.Functions) : null;
        try { RunCore(m); }
        finally { if (sequences is not null) SequencesAgain(m.Functions, sequences); AnalysisCache.Close(); _freedFacts = null; _repeating = null; _reachGraphs = null; _inserted = null; _indirect = null; _held = null; _fieldsOf = null; _heldStamps = null; _copies = null; _typeItems = null; _shadowItems = null; _typedFieldsOf = null; _stampItems = null; }
    }

    /// <summary>
    /// A STORE SEQUENCE READ AS THE STORE IT IS, while the rules run at the
    /// link. A unit built with store sequences (Lowering.StoreSequences, the
    /// kernel's) ends its late passes with every reference store fused into
    /// `call refstore(slot, value)` or `call cardstore(slot, value)`
    /// (CardMarks.FuseStores), and its archived IR is that: to these rules
    /// a call to a name with no summary, which keeps what it is handed --
    /// every object a kernel unit stored anywhere, into an object of its own
    /// frame too, was left to the collector at the link. Each such call is
    /// a store of a word here, and the call again after (SequencesAgain),
    /// with whatever operands the rules gave the store.
    /// </summary>
    internal static Dictionary<Instr, Instr> StoresOfSequences(IEnumerable<Function> functions)
    {
        Dictionary<Instr, Instr> stores = new(ReferenceEqualityComparer.Instance);
        foreach (Function f in functions)
            foreach (Block b in f.Blocks)
                for (int k = 0; k < b.Instrs.Count; k++)
                {
                    Instr call = b.Instrs[k];
                    if (call.Op != Opcode.Call || call.Dest is not null || call.Operands.Count != 2
                        || call.Callee is not (CardMarks.RefStore or CardMarks.CardStore)) continue;
                    Instr store = new() { Op = Opcode.Store, Size = IrTypes.Word.Bytes() };
                    store.Operands.Add(call.Operands[0]);
                    store.Operands.Add(call.Operands[1]);
                    b.Instrs[k] = store;
                    stores[store] = call;
                }
        return stores;
    }

    /// <summary>Each store a sequence was read as, the sequence's call again, with the store's operands now.</summary>
    internal static void SequencesAgain(IEnumerable<Function> functions, Dictionary<Instr, Instr> stores)
    {
        if (stores.Count == 0) return;
        foreach (Function f in functions)
            foreach (Block b in f.Blocks)
                for (int k = 0; k < b.Instrs.Count; k++)
                {
                    if (!stores.TryGetValue(b.Instrs[k], out Instr? call)) continue;
                    Instr store = b.Instrs[k];
                    call.Operands.Clear();
                    call.Operands.Add(store.Operands[0]);
                    call.Operands.Add(store.Operands.Count > 1 ? store.Operands[1] : new ImmOperand(0, IrTypes.Word));
                    b.Instrs[k] = call;
                }
    }

    /// <summary>
    /// A UNIT IS OVER ON THIS THREAD (ProjectCompile): everything the
    /// analyses keep in thread statics is let go, including what Run leaves
    /// set on purpose for the rest of a compile. A project's units compile one
    /// after another on a dozen long-lived threads, and what survived a unit
    /// was the next one's to carry: _returnsFirst and _bodies held every
    /// function name of the last unit, and _invokeOnly was never emptied at
    /// all, so it gathered the names of every unit the thread had compiled --
    /// and a later unit could read an answer an earlier one made for a
    /// function of the same name, which a unit compiled alone never sees.
    /// Emptied, each unit starts as it would in a process of its own.
    /// </summary>
    internal static void ForgetThread()
    {
        _reachGraphs = null; _inserted = null; _indirect = null; _held = null; _fieldsOf = null; _heldStamps = null;
        _repeating = null;
        AnalysisCache.Close();
        Cfg.ForgetThread();
        _copies = null; _typeItems = null; _shadowItems = null; _typedFieldsOf = null; _stampItems = null;
        _returnsFirst = null; _bodies = null; _invokeOnly = null; _unresolvedWhy = null; UsedAfterWhy = null;
        OwnedFieldEscape.Forget();
    }

    private void RunCore(Module m)
    {
        Dictionary<string, Function> byName = new(StringComparer.Ordinal);
        foreach (Function f in m.Functions)
        {
            byName[f.Name] = f;
        }
        _defined.UnionWith(byName.Keys);
        _byName = byName;
        // THIS RUN'S OWN: what an earlier run on this thread answered of a
        // function of the same name is no answer here -- a backend at the link
        // regenerated units one after another on one thread, in whatever order
        // its plans came, and kept a closure local by another unit's answer.
        _invokeOnly = null;
        _returnsFirst = new(StringComparer.Ordinal);
        _held = new(StringComparer.Ordinal);
        _heldStamps = new(StringComparer.Ordinal);
        _copies = new(StringComparer.Ordinal);
        // This unit's own descriptors, whole: a shadow of another unit's
        // class lists only some of its methods.
        _typeItems = new(StringComparer.Ordinal);
        foreach (DataItem d in m.Data) if (d.ReadOnly && !d.Zero) _typeItems[d.Name] = d;
        _shadowItems = m.ShadowData;
        _typedFieldsOf = TypedFields;
        _fieldsOf = _paramFields;
        _bodies = _defined;
        _hinting = m.LeavesLinkHints;
        _inserted = _bookkeeping;
        _unresolvedWhy = Switches.AllocReport ? new() : null;
        _module = m;
        _fieldElements.Clear();
        _replacing.Clear(); _heldBy.Clear(); _heldCalls.Clear(); _returning.Clear();
        _elementReadHints.Clear(); _elementHandOffHints.Clear(); _elementCallHints.Clear();
        _storedParameters = null;
        _items = null;
        _indirect = IndirectTargets(m, byName);
        // A UNIT'S OWN OVERRIDES OF ITS VIRTUAL CALLS, for the order of the
        // summaries alone: its calls name the link's question (VirtualCallees),
        // but a call on an object of a type known here -- a LINQ iterator a
        // caller made and walks, its MoveNext found by its stamp (TypedTargets)
        // -- reads that type's method's summary, which must be made first.
        // Made in module order, the iterator's MoveNext, an instantiation
        // made late, came after the caller that asked it, and was no answer.
        _orderIndirect = m.PreserveExports || m.Entry is null ? IndirectTargets(m, byName, ordering: true) : null;
        _reachGraphs = null;

        // Which parameters of which functions escape: pessimistic until a
        // function has been analysed, bottom-up over the call graph so a
        // callee's answer is known before its callers ask. Cycles keep the
        // pessimistic answer.
        Dictionary<string, bool[]> summaries = new(StringComparer.Ordinal);
        _summaries = summaries;
        SeedKnown(summaries);
        foreach (string made in AlwaysFresh) if (!byName.ContainsKey(made)) _fresh.Add(made);
        foreach (List<Function> cycle in CallCycles(m, byName))
        {
            SummariseCycle(cycle, summaries);
            foreach (Function f in cycle) SummariseReturnsFirst(f, summaries);
            foreach (Function f in cycle) SummariseCopies(f);
            foreach (Function f in cycle) SummariseHeld(f, summaries);
            foreach (Function f in cycle) InvokeOnly(f, summaries);
            // ROUND AGAIN INSIDE A CYCLE while it finds more: a member may
            // return what another makes, and be asked first -- Substring can
            // throw, its message is built, and StringBuilder.ToString, which
            // hands back Substring's string, was never fresh. Found fresh
            // only grows, so this settles.
            List<Function> todo = cycle;
            for (int round = 0; round < 4 && todo.Count > 0; round++)
            {
            int freshBefore = _fresh.Count;
            foreach (Function f in todo)
            {
            // Whether what it returns is a fresh object it hands over: made
            // here (or by a callee that hands it over in turn), never stored
            // anywhere and never let go of any other way. Its caller then
            // owns the object as if it had made it (Fresh, PromoteIn).
            // As a condition on other units (EscapeHints); fresh here and
            // now when the condition is already true.
            LifetimeCondition? freshHint = FreshHint(f, summaries, out List<Instr>? origins, out HashSet<VReg>? chain);
            _freshHints[f.Name] = freshHint;
            if (PromoteTrace is { } pt && f.Name.Contains(pt, StringComparison.Ordinal))
                Console.Error.WriteLine($"freshhint {f.Name}: {(freshHint is null ? "not fresh" : freshHint.IsTrue ? "fresh" : "fresh if " + string.Join(",", freshHint.Stays.Select(s => s.Callee + ":" + s.Argument).Concat(freshHint.Fresh)))}");
            if (freshHint is not null && (freshHint.IsTrue || _hinting))
            {
                LifetimeFields? returned = _hinting ? new() : null;
                FieldSummary left = FreshFields(f, summaries, origins!, chain!, returned);
                if (freshHint.IsTrue)
                {
                    _fresh.Add(f.Name);
                    _freshOrigins[f.Name] = new HashSet<Instr>(origins!, ReferenceEqualityComparer.Instance);
                    _freshFields[f.Name] = left;
                }
                if (returned is not null) _freshFieldHints[f.Name] = returned;
            }
            // What it does to each field of every object it is handed
            // (EscapeFields): the reference fields that hold only objects
            // made for them may be freed with an owner that dies.
            _paramFields[f.Name] = ParameterFields(f, summaries);
            }
            if (cycle.Count == 1 || _fresh.Count == freshBefore) break;
            todo = todo.Where(f => !_fresh.Contains(f.Name)).ToList();
            }
            // THE FIELD SUMMARIES ONCE MORE INSIDE A CYCLE: a member asked
            // before another it calls found none for it and was opaque -- an
            // iterator's Dispose, which resumes its MoveNext, is in a cycle
            // with every MoveNext that disposes what it walked. Each answer
            // of the first round is a cautious one, so one taken from it is.
            if (cycle.Count > 1)
                foreach (Function f in cycle) _paramFields[f.Name] = ParameterFields(f, summaries);
        }

        // The link's own run: what the per-function rules after it ask (Module.LinkReturnsFirst).
        if (m.AtLink)
        {
            m.LinkReturnsFirst = new(_returnsFirst!, StringComparer.Ordinal);
            m.LinkBodies = new(_defined, StringComparer.Ordinal);
            m.LinkCopies = _copies!.ToDictionary(item => item.Key, item => item.Value.Select(stamp => (stamp.Descriptor, stamp.Base)).ToArray(), StringComparer.Ordinal);
            m.LinkTypeItems = new(_typeItems!, StringComparer.Ordinal);
            m.LinkCopyDirty = _copyFields.ToDictionary(item => item.Key, item => item.Value.Dirty.Order().ToArray(), StringComparer.Ordinal);
        }

        // What is thrown that was not just made, now that the functions
        // handing back fresh objects are known.
        _foreignTypes = !m.PreserveExports && m.Entry is not null ? ForeignThrows(m, summaries) : new HashSet<string>(StringComparer.Ordinal) { "*" };
        bool Provided(string helper) => byName.ContainsKey(helper) || m.RuntimeHelpers.Contains(helper);
        bool canFree = Provided(Freer);
        _storageFreer = Provided(StorageFreer);
        _heldFreer = Provided(HeldFreer);
        _descriptors = _items ??= m.Data.ToDictionary(d => d.Name, StringComparer.Ordinal);
        _stampItems = _descriptors;
        bool canFreeFields = canFree && Provided(FieldFreer);
        _fieldSites = canFreeFields && Provided(FieldKeeper);
        _headerlessFreer = Provided(OwnedReplacedFreer);
        // At the link's own run of a unit's late passes (Module.AtLink), a key
        // of its own: its field sites are defined from its records (attached
        // to the regenerated object), never from the compile's alike-named.
        _unitKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(m.Name + (m.AtLink ? "@link" : ""))))[..16];
        OwnedFieldEscape fields = new(byName, summaries);
        // ONLY A CATCH THE PROGRAM CAN REACH KEEPS ANYTHING: one in code nothing
        // calls -- a Forms dispatcher storing what posted work threw, in a
        // program with no window -- made every exception anywhere the
        // collector's.
        _reachedFunctions = !m.PreserveExports && m.Entry is not null ? Reached(m) : null;
        // Its catches, before OwnCaught makes those that free what they
        // caught into frees: the throw budget asks whether one repeats.
        NoteCatchEnds(m);
        // Elements owned through a field: judged over a whole program; in a
        // unit's compile, for the link; in the link's run of a unit's late
        // passes, with its answer (OwnedElements).
        _elementFacts = m.AtLink ? m.OwnedFields : null;
        _elementMode = !canFree || !Provided(OwnedElements.Marker) ? ElementMode.Off
            : !m.PreserveExports && m.Entry is not null ? ElementMode.Whole
            : m.AtLink ? _elementFacts is not null ? ElementMode.Linked : ElementMode.Off
            : _hinting ? ElementMode.Hints : ElementMode.Off;
        _arrayFreer = canFree && Provided(OwnedElements.ArrayFreer);
        if (canFree) ConfirmOwnedElements(m, summaries);
        // The catches judged with the whole program's escapes where the link
        // has them, as the owned elements are (OwnedElements.WithLinkEscapes).
        Dictionary<string, bool[]> catchSummaries = m.AtLink ? WithLinkEscapes(summaries, m.LinkEscapes) : summaries;
        foreach (Function f in m.Functions)
        {
            PromoteIn(f, summaries, canFree, fields);
            if (canFree) OwnCaught(f, catchSummaries);
            ThrownIn(f, summaries);
            if (canFree && Provided(ReplacedFreer)) OwnVariables(f, summaries);
            if (canFreeFields) OwnFields(f, summaries);
        }

        m.LifetimeHints = _hinting ? Hints(m, Provided) : null;
        PermanentStatics(m);
        if (canFree) OwnedFields(m, byName, summaries);
        // A unit of a larger program: its side of the same judgement, as
        // hints, or the link's answer applied (EscapeOwnedUnits).
        if (canFree) OwnedFieldsInUnit(m, byName, summaries);
        MarkElementsThroughFields();
        ElementSites();
        // A unit's side of the link's decision on a collector, its lifetimes now all decided.
        if (_hinting && m.PreserveExports)
        {
            Lto.HeapRecords records = HeapRecordsOf(m, summaries);
            if (m.HeapRecordsAsBytes)
            {
                foreach ((string function, string[] gone) in m.HeapGone ?? new()) records.Gone[function] = gone;
                m.HeapRecordBytes = records.Write();
                m.HeapRecords = null;
            }
            else m.HeapRecords = records;
        }
        // The link's answer for a unit it makes again: no collector.
        bool linkedWithout = m.AtLink && m.LinkHeap == false;
        m.NeedsHeap = !linkedWithout && AnyAllocationReachable(m, byName);
        // A PROGRAM THAT SAID IT RUNS WITHOUT A COLLECTOR gets none: what is
        // left is named, one note each, and is never given back.
        if (m.NeedsHeap && m.NoCollector && !m.PreserveExports && m.Entry is not null && byName.TryGetValue(m.Entry, out Function? main))
        {
            foreach (string site in CollectorSites(m, byName, main, paths: false))
                Console.Error.WriteLine($"note: --no-collector: an allocation in {site} is never given back");
            m.NeedsHeap = false;
        }
        if (Switches.AllocReport) AllocationReport(m, byName);
        LastRun = (Promoted, Owned, OwnedReturns, FreshFunctions, FieldsOwned, VariablesOwned);

        // THE PROGRAM'S ANSWER TO Runtime.CollectorLinked(), now that it is
        // known: a constant, which the passes after this fold, taking what
        // only a collector would do or say out with the branch it was under.
        if (!m.PreserveExports && m.Entry is not null || linkedWithout)
            foreach (Function f in m.Functions) AnswerCollectorQuery(f, m.NeedsHeap);

        // A PROGRAM THAT NEEDS NO COLLECTOR STILL ALLOCATES AND FREES: what
        // the compiler owns is given back where it dies, and what lives to
        // the end or is made once is never given back. That is malloc and
        // free, which the runtime provides beside the collector and sharing
        // nothing with it (Runtime.AllocManual). Every allocation goes there,
        // and the collector's free and its liveness test -- all the runtime's
        // own frees reach -- become the manual heap's; then nothing calls
        // into the collector, and it goes the way of every unreachable
        // function, its stack maps with it (the driver asks NeedsHeap).
        // At the link the image holds the manual heap: it decided only where it does.
        if (!m.NeedsHeap && (linkedWithout || byName.ContainsKey(ManualAllocator) && byName.ContainsKey(ManualObjectAllocator)
            && byName.ContainsKey(ManualFreer) && byName.ContainsKey(ManualLive)))
            foreach (Function f in m.Functions) ToManualHeap(f);
    }

    /// <summary>
    /// Runtime.CollectorLinked() answered in `f`, a constant, and -- where
    /// the answer is no -- the branches under it folded away now: the inliner
    /// that follows drops what nothing calls, and a call under a branch never
    /// taken -- AtExit's report of the collector's counts -- was a caller
    /// still, and kept the collector it called.
    /// </summary>
    public static bool AnswerCollectorQuery(Function f, bool heap)
    {
        bool answered = false;
        foreach (Block b in f.Blocks)
            for (int k = 0; k < b.Instrs.Count; k++)
                if (b.Instrs[k] is { Op: Opcode.Call, Callee: CollectorQuery, Dest: { } answer } asked)
                {
                    b.Instrs[k] = new Instr
                    {
                        Op = Opcode.Copy, Dest = answer, Line = asked.Line,
                        Operands = { new ImmOperand(heap ? 1 : 0, answer.Type) },
                    };
                    f.Edited();
                    answered = true;
                }
        if (answered && !heap)
            foreach (IPass cleanup in new IPass[] { new ConstantAndCopyPropagation(), new ConstantFold(), new BranchSimplify(), new DeadCodeElimination() })
                cleanup.Run(f);
        return answered;
    }

    /// <summary>
    /// `f` made for the manual heap: every allocation the collector's
    /// allocators made, its free and its liveness test, the manual heap's,
    /// and the bookkeeping for a collector there will not be -- a barrier, a
    /// card mark, a mark, a thread's word that it is blocking or at a
    /// safepoint -- gone, none of which has any other effect. And the
    /// question whether there is a collector answered no. Whether anything changed.
    /// </summary>
    public static bool WithoutCollector(Function f) => AnswerCollectorQuery(f, heap: false) | ToManualHeap(f);

    /// <summary>
    /// The question answered no and the notes dropped, the allocations left
    /// as they are -- for a body another unit's code is about to take in,
    /// whose allocations the lifetime rules still know by their names.
    /// </summary>
    public static bool WithoutCollectorNotes(Function f)
    {
        bool changed = AnswerCollectorQuery(f, heap: false);
        foreach (Block b in f.Blocks)
            changed |= b.Instrs.RemoveAll(i => i.Op == Opcode.Call && i.Dest is null
                && (IsCollectorNote(i.Callee) || IsThreadNote(i.Callee))) > 0;
        if (changed) f.Edited();
        return changed;
    }

    private static bool ToManualHeap(Function f)
    {
        bool changed = false;
        foreach (Block b in f.Blocks)
        {
            for (int k = 0; k < b.Instrs.Count; k++)
            {
                Instr i = b.Instrs[k];
                if (i.Op != Opcode.Call)
                {
                    continue;
                }
                if (i.Dest is null && (IsCollectorNote(i.Callee) || IsThreadNote(i.Callee)))
                {
                    b.Instrs.RemoveAt(k);
                    f.Edited();
                    changed = true;
                    k--;
                    continue;
                }
                string? to = i.Callee switch
                {
                    Allocator or LeafAllocator => ManualAllocator,
                    ObjectAllocator => ManualObjectAllocator,
                    CollectorFreer => ManualFreer,
                    CollectorLive => ManualLive,
                    _ => null,
                };
                if (to is null)
                {
                    continue;
                }

                // The manual heap's allocator in the collector's
                // place: the call's marks are the allocation's.
                Instr retargeted = new()
                {
                    Op = Opcode.Call, Dest = i.Dest, Callee = to, Line = i.Line,
                    Field = i.Field, RegionSite = i.RegionSite, DispatchType = i.DispatchType,
                };
                retargeted.Operands.AddRange(i.Operands);
                retargeted.PassedByValue = i.PassedByValue;   // after the operands it counts
                b.Instrs[k] = retargeted;
                f.Edited();
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>The heap of a program that needs no collector: malloc, for a block and for an object.</summary>
    public const string ManualAllocator = Corsac.Lang.Lto.RuntimeAbi.AllocManual;
    public const string ManualObjectAllocator = Corsac.Lang.Lto.RuntimeAbi.AllocManualObject;

    /// <summary>Its free, and whether a pointer is a live object of it (what Gc.Free and Gc.LiveObject become).</summary>
    public const string ManualFreer = Corsac.Lang.Lto.RuntimeAbi.FreeManual;
    public const string ManualLive = Corsac.Lang.Lto.RuntimeAbi.ManualObject;

    /// <summary>The collector's own free and liveness test, which the runtime's frees call.</summary>
    public const string CollectorFreer = "m_Gc_Free_1_V$NUInt_r$V$Void";
    public const string CollectorLive = "m_Gc_LiveObject_1_V$NUInt_r$V$Bool";

    /// <summary>A thread telling the collector it blocks, is back, or is at a safepoint.</summary>
    public const string ThreadBlocking = "m_GcThreads_BeginBlocking_0_r$V$Void";
    /// <summary>
    /// The same, handed its caller's registers (GcThreads.BeginBlockingWith),
    /// and the runtime's own way to it, which is nothing more
    /// (Runtime.BeginBlocking): a program without a collector has neither.
    /// </summary>
    public const string ThreadBlockingWith = "m_GcThreads_BeginBlockingWith_5_V$NUInt_V$NUInt_V$NUInt_V$NUInt_V$NUInt_r$V$Void";
    public const string RuntimeBlocking = "m_Runtime_BeginBlocking_0_r$V$Void";
    public const string ThreadUnblocking = "m_GcThreads_EndBlocking_0_r$V$Void";
    public const string ThreadSafePoint = "m_GcThreads_SafePoint_1_V$I32_r$V$Void";
    /// <summary>Whether a call is a thread's note to the collector, which a program without one drops.</summary>
    public static bool IsThreadNote(string? callee)
        => callee is ThreadBlocking or ThreadBlockingWith or RuntimeBlocking or ThreadUnblocking or ThreadSafePoint or ThreadRegister;

    /// <summary>The runtime asking whether the program has a collector (answered here, per program).</summary>
    public const string CollectorQuery = "m_Runtime_CollectorLinked_0_r$V$Bool";

    /// <summary>
    /// Where the fault handler sends a thread that dereferenced null, to throw
    /// NullReferenceException: named by the handler's address, run only by a
    /// program that has already faulted.
    /// </summary>
    public const string NullFault = "m_Runtime_NullFault_2_V$NUInt_V$NUInt_r$V$Void";

    /// <summary>A thread made known to the collector as it starts.</summary>
    public const string ThreadRegister = "m_GcThreads_Register_1_V$NUInt_r$V$Void";

    /// <summary>
    /// Giving a block back by hand. The compiler calls this only for an
    /// object whose whole life it has proved, which is why the runtime may
    /// keep it as cheap as it likes; it ignores anything that is not the
    /// payload of a live block, so freeing a zero is a no-op.
    /// </summary>
    public const string Freer = Corsac.Lang.Lto.RuntimeAbi.Free;

    /// <summary>
    /// Giving back a pointer that is still its object's -- in a region or on
    /// the heap -- with what it owns (Runtime.FreeHeld): an object at its
    /// last use in the block that made it (FreeAtLastUse), an owned
    /// variable's where a lap with a region ends (PlaceLapFrees), and one
    /// whose site runs once a call at its returns and throws (OnceFreer) --
    /// each where the runtime provides it (_heldFreer), else Runtime.Free.
    /// </summary>
    public const string HeldFreer = Corsac.Lang.Lto.RuntimeAbi.FreeHeld;
    private bool _heldFreer;

    /// <summary>How many allocations this pass gave an explicit free rather than a frame slot.</summary>
    public int Owned { get; private set; }

    /// <summary>
    /// Allocation calls this pass took ownership of. They keep calling the
    /// real allocator -- a bump region cannot give memory back -- but they
    /// are not a reason to link a collector, because their memory comes
    /// back by a free the compiler placed, not by a collection.
    /// </summary>
    private readonly HashSet<Instr> _owned = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The instructions that make a promoted object: the copy of its frame
    /// slot's address that stands where its allocation was. Such an object
    /// is this function's own, proved never to escape it, and zeroed where it
    /// is made, as the allocator's memory is.
    /// </summary>
    private readonly HashSet<Instr> _promotedMade = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The zeroing that stands where a promoted object's allocation was: its
    /// making, as the allocator's call was, and no use of the object a lap
    /// before stored somewhere (HandedOverWithField).
    /// </summary>
    private readonly HashSet<Instr> _promotedZeroing = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Whether `made` makes an object no other thread can see: a promoted
    /// object, or an allocation of this function that never escapes it.
    /// Replacing an owned field's value frees the old one only in such an
    /// object (OwnedFields, ApplyOwnedFields).
    /// </summary>
    private bool PrivateOwner(Function f, Instr made, Dictionary<string, bool[]> summaries, Dictionary<Instr, bool> known)
    {
        if (_promotedMade.Contains(made)) return true;
        if (made is not { Op: Opcode.Call, Dest: { } ownerReg } || !IsAllocator(made.Callee)) return false;
        if (!known.TryGetValue(made, out bool isPrivate))
            known[made] = isPrivate = !Analyse(f, new[] { ownerReg }, summaries, made).Escapes;
        return isPrivate;
    }

    // ---- fresh returns ----------------------------------------------------------------
    //
    // AN OBJECT HANDED OVER IS OWNED BY WHOEVER TAKES IT. A helper that makes
    // an object and returns it -- the value array a blit is built in, a list
    // of clip rectangles, a string made of pieces -- lets it escape by
    // returning it, and on that ground alone every such object used to be the
    // collector's, however short its life in the caller. But a return is not
    // a store: the helper keeps nothing, and the caller receives the only
    // reference there is. So a function whose every return is an object it
    // made (or received from a callee that hands its object over in turn, or
    // null), and which lets that object go no other way, is summarised as
    // RETURNING FRESH; and at a call to such a function the result is an
    // owned allocation of the caller, with the caller's escape and liveness
    // proofs, freed at its last use like any other (Own). Chains of helpers
    // compose, because a function that returns a fresh call's result
    // unchanged is itself fresh.

    /// <summary>Functions whose every return hands over a fresh object.</summary>
    private HashSet<string> _fresh = new(StringComparer.Ordinal);

    /// <summary>Calls to fresh-returning functions whose result this pass took ownership of.</summary>
    private readonly HashSet<Instr> _ownedCalls = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// For each function that returns a fresh object, what makes the object it
    /// returns: its allocations and the calls to fresh callees it hands on.
    /// Those are the caller's to free wherever the call is owned.
    /// </summary>
    private readonly Dictionary<string, HashSet<Instr>> _freshOrigins = new(StringComparer.Ordinal);

    /// <summary>Each fresh origin's answer to HandsBackLeafOrBox: a leaf, or a block stamped a box.</summary>
    private Dictionary<Instr, bool>? _boxOrigins;

    /// <summary>
    /// WHETHER EVERY OBJECT A FRESH FUNCTION HANDS BACK IS A LEAF OR A BOX --
    /// a List's enumerator boxed for IEnumerable -- through the fresh calls
    /// it hands on. Given back, such an object takes nothing with it: a leaf
    /// holds no reference, and a box (a struct's copy) has no owned fields
    /// and no storage (only a class owns storage), so its free cannot free
    /// what a read of an owned field gave, even one the box holds.
    /// </summary>
    private bool HandsBackLeafOrBox(string callee, int depth = 0)
    {
        if (depth > 8 || !_freshOrigins.TryGetValue(callee, out HashSet<Instr>? origins) || origins.Count == 0 || _module is null) return false;
        if (_boxOrigins is null)
        {
            _boxOrigins = new(ReferenceEqualityComparer.Instance);
            HashSet<Instr> all = new(_freshOrigins.Values.SelectMany(o => o), ReferenceEqualityComparer.Instance);
            foreach (Function g in _module.Functions)
                foreach (Block b in g.Blocks)
                    foreach (Instr i in b.Instrs)
                        if (all.Contains(i) && i.Op == Opcode.Call && i.Dest is not null && (i.Callee == LeafAllocator
                            || IsAllocator(i.Callee) && StampOf(g, i.Dest) is { Descriptor: var stamp } && stamp.StartsWith("b_", StringComparison.Ordinal)))
                            _boxOrigins[i] = true;
        }
        return origins.All(o => _boxOrigins.ContainsKey(o)
            || o is { Op: Opcode.Call, Callee: { } next } && !IsAllocator(next) && HandsBackLeafOrBox(next, depth + 1));
    }

    /// <summary>The runtime's routine a catch body's end calls (Lowering.EndCatch).</summary>
    /// <summary>The runtime's end of a catch body's hold on its exception (Runtime.CatchEnd).</summary>
    public const string CatchEnder = "m_Runtime_CatchEnd_1_V$Any_r$V$Void";

    public static bool IsCatchEnd(string? callee) => callee is not null && callee.StartsWith("m_Runtime_CatchEnd_1_", StringComparison.Ordinal);

    /// <summary>The runtime's routine an exception nothing catches goes to.</summary>
    public const string Unhandled = "m_Runtime_Unhandled_1_V$Any_r$V$Void";

    /// <summary>
    /// The types of the catches that keep what they caught (OwnCaught), null
    /// for one that takes everything: a thrown object any of them can take is
    /// the collector's.
    /// </summary>
    private readonly HashSet<string> _keptCatches = new(StringComparer.Ordinal);
    private bool _keptCatchAll;
    private void KeepCatch(Instr end) { if (end.DispatchType is string t) _keptCatches.Add(t); else _keptCatchAll = true; }
    private void KeepCaughtIn(Function f, Instr end, string why = "")
    {
        if (_reachedFunctions is not null && !_reachedFunctions.Contains(f.Name)) return;
        if (_unresolvedWhy is not null) _unresolvedWhy.Add($"catch keeping {end.DispatchType ?? "everything"} in {f.Name}:{end.Line}{(why.Length > 0 ? " (" + why + ")" : "")}");
        KeepCatch(end);
        if (!_keptCatchesIn.TryGetValue(f.Name, out HashSet<string>? kept)) _keptCatchesIn[f.Name] = kept = new(StringComparer.Ordinal);
        kept.Add(end.DispatchType ?? "*");
    }

    /// <summary>What the entry reaches, in a closed program; null where anything may be called.</summary>
    private HashSet<string>? _reachedFunctions;

    /// <summary>The exact type of each thrown allocation (ThrownIn): the descriptor its header is stamped with.</summary>
    private readonly Dictionary<Instr, string> _thrownType = new(ReferenceEqualityComparer.Instance);

    /// <summary>Allocations whose only way out is being thrown (ThrownIn).</summary>
    private readonly HashSet<Instr> _thrown = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// A CAUGHT EXCEPTION IS THE CATCH'S TO FREE. Lowering ends each catch
    /// body's hold on its exception at every way out but handing it on
    /// (Runtime.CatchEnd). The exception is in the slot the landing pad kept
    /// it in; if nothing the body does with it lets it go anywhere -- stored,
    /// captured, handed to a callee that keeps it -- each end becomes a free.
    /// Rethrowing hands it on and is not an escape. Otherwise the ends stay
    /// calls that do nothing, and some catch is known to keep what it caught.
    /// </summary>
    /// <summary>
    /// What the program throws that it did not just make: `throw error` of one
    /// held elsewhere, a stored exception thrown again (a type initializer's
    /// failure, ExceptionDispatchInfo). A catch frees what it caught only when
    /// nothing held elsewhere can arrive there, so a catch that can take one
    /// of these types keeps its exception. The types come from the static a
    /// thrown value is read from and the objects every store puts there;
    /// where they cannot be told, "*": every catch keeps.
    /// </summary>
    private HashSet<string> _foreignTypes = new(StringComparer.Ordinal);
    private Module? _module;
    private Dictionary<string, DataItem>? _items;

    private HashSet<string> ForeignThrows(Module m, Dictionary<string, bool[]> summaries)
    {
        HashSet<string> types = new(StringComparer.Ordinal);
        Dictionary<string, List<(Function F, Instr Store)>> staticStores = new(StringComparer.Ordinal);
        foreach (Function f in m.Functions)
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                    if (i.Op == Opcode.Store && i.Operands.Count == 2 && i.Operands[0] is SymOperand { Name: var into })
                    {
                        if (!staticStores.TryGetValue(into, out var list)) staticStores[into] = list = new();
                        list.Add((f, i));
                    }
        // Only what the program can reach throws anything. Each throw judged
        // by what it throws (ThrowVerdict).
        HashSet<string> reached = Reached(m);
        foreach (Function f in m.Functions.Where(g => reached.Contains(g.Name)))
        {
            ThrowScope? scope = null;
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                {
                    if (i.Op != Opcode.Unwind || i.Operands.Count < 2) continue;
                    scope ??= new ThrowScope(f);
                    if (ThrowVerdict(scope, i, summaries) is not { } verdict) continue;
                    string type = verdict.Type;
                    if (!type.StartsWith("s:", StringComparison.Ordinal))
                    {
                        types.Add(type);
                        _unresolvedWhy?.Add($"thrown foreign {type} in {f.Name}:{i.Line}");
                        continue;
                    }
                    string stat = type[2..];
                    bool known = staticStores.TryGetValue(stat, out var into) && into.All(w =>
                    {
                        if (w.Store.Operands[1] is ImmOperand { Value: 0 }) return true;
                        if (w.Store.Operands[1] is not RegOperand { Reg: var put }) return false;
                        string? stamped = StampedType(w.F, put);
                        if (stamped is null) return false;
                        types.Add(stamped);
                        return true;
                    });
                    if (!known) types.Add("*");
                    if (Switches.AllocReport)
                        Console.Error.WriteLine($"alloc report: {f.Name} throws what it did not make ({(known ? "from " + stat : "unknown")}); catches that can take it keep it");
                }
        }
        return types;
    }

    /// <summary>
    /// One function's throws, judged together: the slots its catches keep
    /// what they received in, and its liveness, made when first asked.
    /// </summary>
    private sealed class ThrowScope
    {
        public ThrowScope(Function f)
        {
            F = f;
            Writes = new RegisterWrites(f);
            foreach (Block b in f.Blocks)
            {
                HasPads |= b.IsLandingPad;
                foreach (Instr i in b.Instrs)
                    if (i.Op == Opcode.Store && i.Operands.Count == 2 && i.Operands[0] is SlotOperand { Slot: var slot }
                        && i.Operands[1] is RegOperand { Reg: var v } && Received(v))
                        CaughtSlots.Add(slot);
            }
        }
        public Function F { get; }
        public RegisterWrites Writes { get; }
        /// <summary>The slots what a landing pad received is kept in: a catch's variable.</summary>
        public HashSet<FrameSlot> CaughtSlots { get; } = new();
        public bool HasPads { get; }
        public Liveness? Live { get; set; }
        public HashSet<VReg>? PadLive { get; set; }
        public bool ReceivedJudged { get; set; }
        public (string Type, LifetimeCondition? Unless)? ReceivedAnswer { get; set; }

        /// <summary>What a landing pad received, through the copies that may carry it to the catch variable's store.</summary>
        public bool Received(VReg v)
        {
            for (int hop = 0; hop < 8; hop++)
            {
                if (!Writes.TryGetValue(v, out WriteList vw) || vw.Count != 1) return false;
                if (vw[0] is { Op: Opcode.Call, Callee: "__exception" }) return true;
                if (vw[0] is not { Op: Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32, Operands: [RegOperand from] }) return false;
                v = from.Reg;
            }
            return false;
        }
    }

    /// <summary>
    /// WHAT ONE THROW HANDS A CATCH THAT IT DID NOT JUST MAKE: null when
    /// nothing -- an object made for the throw and let go of by it, or what a
    /// landing pad received handed on untouched (Instr.HandedOn); otherwise
    /// the type it may be ("*" for any, "s:" and a static it was read from),
    /// and, in a unit, the condition on other units under which it is not
    /// foreign after all. An object made here but kept somewhere before the
    /// throw, or still held here when a catch of this function takes it, is
    /// not the catch's to free (the thrower reads it again after); nor is
    /// what a catch here received and kept, rethrown (`throw;`) or let
    /// through by a filter that kept it.
    /// </summary>
    private (string Type, LifetimeCondition? Unless)? ThrowVerdict(ThrowScope s, Instr site, Dictionary<string, bool[]> summaries)
    {
        Operand o = site.Operands[1];
        for (int hop = 0; hop < 8 && o is RegOperand { Reg: var r }; hop++)
        {
            if (!s.Writes.TryGetValue(r, out WriteList ws)) return ("*", null);
            if (ws.Count != 1) return JoinedVerdict(s, r, summaries);
            Instr d = ws[0];
            if (d is { Op: Opcode.Call, Callee: "__exception" } || d.Op == Opcode.Load && d.Operands is [SlotOperand { Slot: var from }] && s.CaughtSlots.Contains(from))
                return site.DispatchType == Instr.HandedOn ? null : ReceivedVerdict(s, summaries);
            if (d is { Op: Opcode.Call, Dest: { } made, Callee: { } callee } && (IsAllocator(callee) || _fresh.Contains(callee) || _hinting && !IsIntrinsic(callee)))
            {
                Needs? needs = _hinting ? new(this) : null;
                if (!IsAllocator(callee) && !_fresh.Contains(callee) && !needs!.AllowFresh(callee)) return ("*", null);
                Flow kept = Analyse(s.F, new[] { made }, summaries, d, handOff: true, needs: needs);
                string type = StampedType(s.F, made) ?? "*";
                if (kept.Escapes || HeldPastThrow(s, kept)) return (type, null);
                return needs is { Condition.IsTrue: false } ? (type, needs.Condition) : null;
            }
            if (d.Op == Opcode.Load && d.Operands is [SymOperand { Name: var named }]) return ("s:" + named, null);
            if (d.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32) || d.Operands.Count != 1) return ("*", null);
            o = d.Operands[0];
        }
        return ("*", null);
    }

    /// <summary>
    /// A THROW OF A VARIABLE EACH ARM OF A CHOICE FILLED: `Exception made;`
    /// set to one new exception or another by the errno, then thrown -- what
    /// an exception-making helper is once inlined into its thrower (Interop's
    /// errno to exception, inlined into FileStream.RawWrite). Every write,
    /// back through the copies that carry it, must be an object made for it
    /// (an allocation or a call that hands back a new one); those are judged
    /// as one object, and the variable, written only with them, is that
    /// object. Anything else written into it -- a parameter, a load, a caught
    /// exception -- is any exception at all, as one write of it would be.
    /// </summary>
    private (string Type, LifetimeCondition? Unless)? JoinedVerdict(ThrowScope s, VReg thrown, Dictionary<string, bool[]> summaries)
    {
        List<VReg> made = new();
        HashSet<VReg> seen = new() { thrown };
        Stack<VReg> walk = new();
        walk.Push(thrown);
        Needs? needs = _hinting ? new(this) : null;
        while (walk.TryPop(out VReg? r))
        {
            if (!s.Writes.TryGetValue(r, out WriteList ws) || ws.Count == 0) return ("*", null);
            foreach (Instr d in ws)
            {
                if (d is { Op: Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32, Operands: [RegOperand { Reg: var from }] })
                {
                    if (seen.Add(from))
                    {
                        if (seen.Count > 64) return ("*", null);
                        walk.Push(from);
                    }
                    continue;
                }
                if (d is { Op: Opcode.Call, Dest: { } result, Callee: { } callee } && callee != "__exception"
                    && (IsAllocator(callee) || _fresh.Contains(callee) || _hinting && !IsIntrinsic(callee)))
                {
                    if (!IsAllocator(callee) && !_fresh.Contains(callee) && !needs!.AllowFresh(callee)) return ("*", null);
                    made.Add(result);
                    continue;
                }
                return ("*", null);
            }
        }
        if (made.Count == 0) return ("*", null);
        HashSet<string?> types = made.Select(m => StampedType(s.F, m)).ToHashSet();
        string type = types.Count == 1 && types.First() is { } one ? one : "*";
        Flow kept = Analyse(s.F, made, summaries, null, handOff: true, needs: needs);
        if (kept.Escapes || !kept.Derived.Contains(thrown) || kept.Borrowed.Contains(thrown) || HeldPastThrow(s, kept)) return (type, null);
        return needs is { Condition.IsTrue: false } ? (type, needs.Condition) : null;
    }

    /// <summary>
    /// What every landing pad of the function received, judged once: kept
    /// anywhere, or still held where a catch here takes it again, it is no
    /// later catch's to free.
    /// </summary>
    private (string Type, LifetimeCondition? Unless)? ReceivedVerdict(ThrowScope s, Dictionary<string, bool[]> summaries)
    {
        if (s.ReceivedJudged) return s.ReceivedAnswer;
        s.ReceivedJudged = true;
        HashSet<VReg> roots = new();
        // Into the catch variable's own slot is no escape: its loads are roots too.
        HashSet<Instr> intoCatch = new(ReferenceEqualityComparer.Instance);
        foreach (Block b in s.F.Blocks)
            foreach (Instr i in b.Instrs)
            {
                if (i.Dest is not null && (i is { Op: Opcode.Call, Callee: "__exception" }
                    || i.Op == Opcode.Load && i.Operands is [SlotOperand { Slot: var from }] && s.CaughtSlots.Contains(from)))
                    roots.Add(i.Dest);
                if (i.Op == Opcode.Store && i.Operands is [SlotOperand { Slot: var into }, _] && s.CaughtSlots.Contains(into)) intoCatch.Add(i);
            }
        if (roots.Count == 0) return s.ReceivedAnswer = ("*", null);
        Needs? needs = _hinting ? new(this) : null;
        Flow received = Analyse(s.F, roots, summaries, null, intoCatch, handOff: true, needs: needs);
        if (received.Escapes || HeldPastThrow(s, received))
        {
            _unresolvedWhy?.Add($"received kept in {s.F.Name} via {received.Why?.Op} {received.Why?.Callee}");
            return s.ReceivedAnswer = ("*", null);
        }
        return s.ReceivedAnswer = needs is { Condition.IsTrue: false } ? ("*", needs.Condition) : null;
    }

    /// <summary>Whether what a throw hands on is still held here where a catch of this function takes it.</summary>
    private static bool HeldPastThrow(ThrowScope s, Flow kept)
    {
        if (!s.HasPads) return false;
        if (kept.HeldWrites is { Count: > 0 }) return true;
        s.Live ??= AnalysisCache.LivenessOf(s.F);
        s.PadLive ??= PadLive(s.Live);
        return kept.Derived.Any(r => !s.Live.Tracks(r) || s.PadLive.Contains(r));
    }

    /// <summary>
    /// A type's static initialisation, run once under its guard: the guarded
    /// StaticInit$, and what it runs -- StaticInitBody$, where the field
    /// initialisers are, and StaticConstructorBody$, the `static T()` body. A
    /// static only these write is written once; matched on StaticInit$ alone,
    /// every initialiser's store was taken for a write after it.
    /// </summary>
    internal static bool IsStaticInitialiser(string name)
        => name.Contains("_StaticInit$", StringComparison.Ordinal) || name.Contains("_StaticInitBody$", StringComparison.Ordinal)
           || name.Contains("_StaticConstructorBody$", StringComparison.Ordinal);

    /// <summary>
    /// ForeignThrows for a unit that is not the whole program: each throw of
    /// something not made here, said so the link can judge it with every
    /// unit's (LifetimeHints.Throws): unknown, read from a static, or the
    /// result of a function only the whole program can call fresh. And every
    /// static store's stamped type, and the statics stored outside a static
    /// initialiser, for the same judgement and for PermanentStatics.
    /// </summary>
    private void ThrowHints(Module m, LifetimeHints hints)
    {
        foreach (Function f in m.Functions)
        {
            bool initialiser = IsStaticInitialiser(f.Name);
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                {
                    if (i.Op == Opcode.Store && i.Operands.Count == 2 && i.Operands[0] is SymOperand { Name: var into })
                    {
                        if (!initialiser) hints.StaticWrites.Add(into);
                        if (i.Operands[1] is ImmOperand { Value: 0 }) continue;
                        string? type = i.Operands[1] is RegOperand { Reg: var put } ? StampedType(f, put) : null;
                        hints.StaticStores.Add((into, type ?? "*"));
                    }
                }
            // Each throw as a whole program judges it (ThrowVerdict), what it
            // rests on of other units the condition for the link.
            ThrowScope? scope = null;
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                {
                    if (i.Op != Opcode.Unwind || i.Operands.Count < 2) continue;
                    scope ??= new ThrowScope(f);
                    if (ThrowVerdict(scope, i, _summaries ?? new()) is { } verdict) hints.Throws.Add(new(f.Name, verdict.Type, verdict.Unless));
                }
        }
    }

    /// <summary>What the entry and static initialisers reach over calls, named addresses and data.</summary>
    private static HashSet<string> Reached(Module m)
    {
        // A descriptor's methods are reached by the calls that reach them when
        // every virtual call is resolved (IndirectTargets), as CollectorSites
        // walks; otherwise by the descriptor itself.
        bool everyMethod = _indirect is null || m.Functions.Any(f => f.Blocks.Any(b => b.Instrs.Any(i =>
            i.Op == Opcode.CallIndirect && i.DispatchType is not null && !_indirect.ContainsKey(i))));
        Dictionary<string, Function> byName = new(StringComparer.Ordinal);
        foreach (Function f in m.Functions) byName[f.Name] = f;
        Dictionary<string, DataItem> data = new(StringComparer.Ordinal);
        foreach (DataItem d in m.Data) data[d.Name] = d;
        HashSet<string> reached = new(StringComparer.Ordinal);
        Stack<string> pending = new();
        void Reach(string name) { if (reached.Add(name)) pending.Push(name); }
        if (m.Entry is not null) Reach(m.Entry);
        foreach (Function f in m.Functions) if (f.Name.Contains("StaticInit$", StringComparison.Ordinal)) Reach(f.Name);
        while (pending.TryPop(out string? name))
        {
            if (data.TryGetValue(name, out DataItem? item))
            {
                bool descriptor = IsDescriptor(name);
                foreach (DataReloc r in item.Relocs)
                    if (everyMethod || !descriptor || !byName.ContainsKey(r.Symbol)) Reach(r.Symbol);
                continue;
            }
            if (!byName.TryGetValue(name, out Function? g)) continue;
            foreach (Block b in g.Blocks)
                foreach (Instr i in b.Instrs)
                {
                    if (i.Callee is not null) Reach(i.Callee);
                    foreach (Operand o in i.Operands) if (o is SymOperand sym) Reach(sym.Name);
                    if (i.Op == Opcode.CallIndirect && _indirect is not null && _indirect.TryGetValue(i, out string[]? targets))
                        foreach (string t in targets) Reach(t);
                }
        }
        return reached;
    }

    /// <summary>The descriptor stamped into the object an allocation made and `r` holds, or null.</summary>
    private static string? StampedType(Function f, VReg r)
    {
        RegisterWrites writes = new(f);
        VReg? made = null;
        VReg at = r;
        for (int hop = 0; hop < 8; hop++)
        {
            if (!writes.TryGetValue(at, out WriteList ws) || ws.Count != 1) return null;
            Instr d = ws[0];
            if (d.Op == Opcode.Call && IsAllocator(d.Callee)) { made = d.Dest; break; }
            if (d.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32) || d.Operands is not [RegOperand next]) return null;
            at = next.Reg;
        }
        if (made is null) return null;
        foreach (Block b in f.Blocks)
            foreach (Instr st in b.Instrs)
                if (st.Op == Opcode.Store && st.Offset == 0 && st.Operands.Count >= 2 && st.Operands[1] is SymOperand { Name: var t }
                    && t.StartsWith("t_", StringComparison.Ordinal) && st.Operands[0] is RegOperand { Reg: var into }
                    && (into == made || Stamped(f, into, made)))
                    return t;
        return null;
    }

    /// <summary>Whether a catch can take something thrown that was not just made (_foreignTypes).</summary>
    private bool CatchesForeign(Instr end)
    {
        // The link's answer for a unit of a closed image (Module.ForeignCatchable).
        // A SHARED COPY'S CATCH (`catch (GenEx<T>)`, Lowering.EmitCatching)
        // names its type over __canon and takes every instantiation of it:
        // any of them among what may arrive is one it can take
        // (VirtualTargets.Answers).
        if (_module is { PreserveExports: true, ForeignCatchable: { } catchable })
            return catchable.Count > 0 && (end.DispatchType is not string taken || catchable.Contains(taken)
                || VirtualTargets.SharedFace(taken) is string family && catchable.Any(c => c.StartsWith(family, StringComparison.Ordinal)));
        if (_foreignTypes.Count == 0) return false;
        if (_foreignTypes.Contains("*") || end.DispatchType is not string caught) return true;
        Dictionary<string, DataItem> items = _items ??= _module!.Data.ToDictionary(d => d.Name, StringComparer.Ordinal);
        return _foreignTypes.Any(t => VirtualTargets.Answers(Ancestry(items, t), caught));
    }

    private void OwnCaught(Function f, Dictionary<string, bool[]> summaries)
    {
        if (f.Async is not null)
        {
            foreach (Block b in f.Blocks) foreach (Instr i in b.Instrs) if (i.Op == Opcode.Call && IsCatchEnd(i.Callee)) KeepCaughtIn(f, i);
            return;
        }
        Dictionary<VReg, Instr> defs = new();
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
                if (i.Dest is not null) defs[i.Dest] = i;
        Dictionary<FrameSlot, List<(Block Block, Instr End)>> ends = new();
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
                if (i.Op == Opcode.Call && IsCatchEnd(i.Callee) && i.Operands.Count == 1 && i.Operands[0] is RegOperand held
                    && defs.TryGetValue(held.Reg, out Instr? load) && load.Op == Opcode.Load && load.Operands.Count >= 1
                    && load.Operands[0] is SlotOperand { Slot: var keep })
                {
                    if (!ends.TryGetValue(keep, out var list)) ends[keep] = list = new();
                    list.Add((b, i));
                }
                else if (i.Op == Opcode.Call && IsCatchEnd(i.Callee)) KeepCaughtIn(f, i);
        // One liveness for the function, whatever number of catches it has.
        Liveness? catchLiveness = null;
        foreach ((FrameSlot keep, var list) in ends)
        {
            HashSet<VReg> roots = new();
            HashSet<Instr> stores = new(ReferenceEqualityComparer.Instance);
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                {
                    if (i.Op == Opcode.Load && i.Dest is not null && i.Operands.Count >= 1 && i.Operands[0] is SlotOperand { Slot: var from } && from == keep)
                        roots.Add(i.Dest);
                    if (i.Op == Opcode.Store && i.Operands.Count >= 2 && i.Operands[0] is SlotOperand { Slot: var into } && into == keep)
                    {
                        stores.Add(i);
                        if (i.Operands[1] is RegOperand value) roots.Add(value.Reg);
                    }
                }
            Flow flow = Analyse(f, roots, summaries, null, stores, handOff: true);
            // KEPT ONLY FOR WANT OF WHAT ANOTHER UNIT DOES -- the caught
            // object's Message read through a virtual call another unit
            // answers: the condition under which it is freed, for the link,
            // which runs this again with the whole program's escapes.
            if (_hinting && !_module!.AtLink && flow.Escapes && roots.Count > 0)
            {
                Needs needs = new(this);
                Flow wanting = Analyse(f, roots, summaries, null, stores, handOff: true, needs: needs);
                if (!wanting.Escapes && !needs.Condition.IsTrue
                    && !UsedAfterEnd(f, keep, wanting, list, catchLiveness ??= AnalysisCache.LivenessOf(f)))
                    AddPending(needs.Condition);
            }
            bool keptAnyway = flow.Escapes || list.Any(e => CatchesForeign(e.End));
            if (!keptAnyway) catchLiveness ??= AnalysisCache.LivenessOf(f);
            if (keptAnyway || UsedAfterEnd(f, keep, flow, list, catchLiveness!))
            {
                string why = flow.Escapes ? $"escapes via {flow.Why?.Op} {flow.Why?.Callee}" : keptAnyway ? "may catch something not just made" : "used after the catch ends: " + UsedAfterWhy;
                foreach ((_, Instr end) in list) KeepCaughtIn(f, end, why);
                continue;
            }
            // Frees go in below: the function's liveness is another from here.
            catchLiveness = null;
            foreach ((Block b, Instr end) in list)
            {
                // Runtime.Free takes a long on every target (AppendFree).
                List<Instr> made = new();
                Instr free = AppendFree(f, made, ((RegOperand)end.Operands[0]).Reg, end.Line);
                int at = b.Instrs.IndexOf(end);
                b.Instrs.RemoveAt(at);
                b.Instrs.InsertRange(at, made);
                f.Edited();
                _bookkeeping.UnionWith(made);
                Owned++;
            }
        }
    }

    /// <summary>
    /// Whether what a catch holds is still used after one of its ends: a
    /// register derived from it live past the end or into a handler, or the
    /// catch's slot read again where the end reaches. The end is where the
    /// free would go, and lowering does not always put it last -- `throw x;`
    /// of an alias of the caught object, and a finally inside the catch that
    /// a return leaves through, both end the catch first.
    /// </summary>
    [ThreadStatic] private static string? UsedAfterWhy;

    private static bool UsedAfterEnd(Function f, FrameSlot keep, Flow flow, List<(Block Block, Instr End)> ends, Liveness liveness)
    {
        HashSet<VReg> pads = PadLive(liveness);
        if (flow.Derived.Any(r => !liveness.Tracks(r) || pads.Contains(r))) { UsedAfterWhy = "held into a landing pad"; return true; }
        bool ReadsKept(Instr i) => i.Operands.Any(o => o is RegOperand r && flow.Derived.Contains(r.Reg))
            || i.Op == Opcode.Load && i.Operands.Count >= 1 && i.Operands[0] is SlotOperand { Slot: var s } && s == keep;
        foreach ((Block b, Instr end) in ends)
        {
            int at = b.Instrs.IndexOf(end);
            for (int k = at + 1; k < b.Instrs.Count; k++) if (ReadsKept(b.Instrs[k])) { UsedAfterWhy = "read after the end, in its block: " + b.Instrs[k]; return true; }
            if (b.Terminator is Instr term && ReadsKept(term)) { UsedAfterWhy = "read by the end block's terminator"; return true; }
            if (flow.Derived.Any(r => liveness.IsLiveOut(b, r))) { UsedAfterWhy = "live out of the end block: " + string.Join(",", flow.Derived.Where(r => liveness.IsLiveOut(b, r))); return true; }
            // Every block the end reaches, as far as a store into the slot: past
            // one, the slot holds the NEXT thing caught -- a catch in a loop
            // stores each exception there and reads it back, and those reads
            // are not of this one.
            Cfg cfg = ReachGraph(f);
            HashSet<Block> seen = new(ReferenceEqualityComparer.Instance);
            Stack<Block> work = new();
            void Next(Block x)
            {
                foreach (Block n in cfg.Succs(x)) work.Push(n);
                foreach (Instr i in x.Instrs) if (i.Op == Opcode.LabelAddr) foreach (Block t in i.Targets) work.Push(t);
            }
            Next(b);
            while (work.TryPop(out Block? x))
            {
                if (!seen.Add(x)) continue;
                bool replaced = false;
                foreach (Instr i in x.Instrs)
                {
                    // The slot written first: what goes in is the next catch's.
                    if (i.Op == Opcode.Store && i.Operands is [SlotOperand { Slot: var into }, _] && into == keep) { replaced = true; break; }
                    if (ReadsKept(i)) { UsedAfterWhy = "read later in " + x.Label + ": " + i; return true; }
                }
                if (replaced) continue;
                if (x.Terminator is Instr t && ReadsKept(t)) return true;
                Next(x);
            }
        }
        return false;
    }

    /// <summary>Whether `to` is reachable from `from` (one step at least) along edges that do not pass through `avoid`.</summary>
    private static bool ReachesAvoidingBlock(Cfg cfg, Block from, Block to, Block avoid)
    {
        HashSet<Block> seen = new(ReferenceEqualityComparer.Instance);
        Stack<Block> work = new();
        foreach (Block n in cfg.Succs(from)) work.Push(n);
        while (work.TryPop(out Block? x))
        {
            if (ReferenceEquals(x, to)) return true;
            if (ReferenceEquals(x, avoid) || !seen.Add(x)) continue;
            foreach (Block n in cfg.Succs(x)) work.Push(n);
        }
        return false;
    }

    /// <summary>Whether register `into` is `made` narrowed or copied (the stamping store's address).</summary>
    private static bool Stamped(Function f, VReg into, VReg made)
    {
        foreach (Block b in f.Blocks)
            foreach (Instr d in b.Instrs)
                if (d.Dest == into && d.Op is Opcode.Copy or Opcode.Trunc64 && d.Operands.Count == 1 && d.Operands[0] is RegOperand { Reg: var from } && from == made)
                    return true;
        return false;
    }

    /// <summary>
    /// An allocation whose only way out of its function is being thrown: what
    /// catches it frees it (OwnCaught), and nothing catching it is the program
    /// ending. Covered only where no catch keeps what it caught.
    /// </summary>
    private void ThrownIn(Function f, Dictionary<string, bool[]> summaries)
    {
        if (f.Async is not null) return;
        // The parameters' answers too, in a unit as in a whole program: what
        // lets a callee's `this` go is what keeps every caller's object.
        if (Switches.AllocReportOnly is { } named && f.Name.Contains(named, StringComparison.Ordinal))
            for (int p = 0; p < f.Params.Count; p++)
            {
                Flow why = Analyse(f, new[] { f.Params[p] }, summaries, null);
                Console.Error.WriteLine($"alloc report: {f.Name} param {p} escapes={why.Escapes} via {why.Why}");
            }
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
            {
                if (i.Op != Opcode.Call || !IsAllocator(i.Callee) || i.Dest is null || _owned.Contains(i)) continue;
                if (Switches.AllocReportOnly is { } which && f.Name.Contains(which, StringComparison.Ordinal))
                {
                    Flow why = Analyse(f, new[] { i.Dest }, summaries, i, handOff: true);
                    Console.Error.WriteLine($"alloc report: {f.Name}:{i.Line} escapes={why.Escapes} via {why.Why?.Op} {why.Why?.Callee} {string.Join(" ", why.Why?.Operands.Select(o => o.ToString()) ?? Array.Empty<string>())}");
                }
                if (Analyse(f, new[] { i.Dest }, summaries, i).Escapes && !Analyse(f, new[] { i.Dest }, summaries, i, handOff: true).Escapes)
                {
                    _thrown.Add(i);
                    // Its exact type: the descriptor stamped into its first word.
                    foreach (Block s2 in f.Blocks)
                        foreach (Instr st in s2.Instrs)
                            if (st.Op == Opcode.Store && st.Offset == 0 && st.Operands.Count >= 2 && st.Operands[1] is SymOperand { Name: var t }
                                && t.StartsWith("t_", StringComparison.Ordinal) && st.Operands[0] is RegOperand { Reg: var into }
                                && (into == i.Dest || Stamped(f, into, i.Dest)))
                                _thrownType[i] = t;
                }
            }
    }

    /// <summary>
    /// In an owned-field map's count word: the element bits follow the field
    /// bits (ArrayFieldElements; Runtime.FreeOwnedFields' ElementMapFlag).
    /// </summary>
    public const long ElementMapFlag = 0x40000000;

    /// <summary>The runtime's free of what an owned field held before a store replaces it.</summary>
    public const string OwnedReplacedFreer = Corsac.Lang.Lto.RuntimeAbi.FreeOwnedReplaced;

    /// <summary>The owned-field decisions, for the allocation report.</summary>
    private readonly List<string> _fieldReport = new();

    /// <summary>How many fields OwnedFields found own what they hold, of those it judged, for the allocation report.</summary>
    private (int Owned, int Judged) _fieldsJudged;

    /// <summary>Allocations an owned field holds (OwnedFields): freed with the object that owns the field.</summary>
    private readonly HashSet<Instr> _fieldOwned = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Whether a free this run inserted (_inserted) gives back `value` in `f`,
    /// or a copy of it: the object has an owner of its own here. An owned
    /// variable (Own, OwnAfter) counts too, though its frees read the object
    /// back out of its slot and name no register of it: the allocation or
    /// call `value` comes from, through copies written once, is one this run
    /// owns (_owned, _ownedCalls) -- a loop's `h.Current = Make()` freed each
    /// lap by the variable and again by the field it was stored in (1230).
    /// </summary>
    private bool FreedByThisRun(Function f, VReg value)
    {
        if (_inserted is null) return false;
        FreedFacts facts = FreedFactsOf(f);
        VReg at = value;
        for (int hops = 0; hops < 8 && facts.Defined.TryGetValue(at, out Instr? def) && def is not null; hops++)
        {
            if (_owned.Contains(def) || _ownedCalls.Contains(def)) return true;
            if (def.Op is not (Opcode.Copy or Opcode.ZExt32 or Opcode.Trunc64) || def.Operands is not [RegOperand { Reg: var from }]) break;
            at = from;
        }
        return facts.Freed.Contains(value);
    }

    /// <summary>
    /// A function's facts for FreedByThisRun, made once per OwnedFields run:
    /// each register's one definition (null where written more than once),
    /// and every register a free this run inserted gives back -- the freed
    /// register and, back through every copy that writes it, what it was
    /// copied from, a variable's every write followed.
    /// </summary>
    private sealed record FreedFacts(Dictionary<VReg, Instr?> Defined, HashSet<VReg> Freed);

    private Dictionary<Function, FreedFacts>? _freedFacts;

    private FreedFacts FreedFactsOf(Function f)
    {
        _freedFacts ??= new();
        if (_freedFacts.TryGetValue(f, out FreedFacts? known)) return known;
        Dictionary<VReg, Instr?> defined = new();
        Dictionary<VReg, List<Instr>> writes = new();
        Stack<VReg> work = new();
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
            {
                if (i.Dest is { } d)
                {
                    defined[d] = defined.ContainsKey(d) ? null : i;
                    if (!writes.TryGetValue(d, out List<Instr>? ws)) writes[d] = ws = new();
                    ws.Add(i);
                }
                if (i.Op == Opcode.Call && i.Callee is Freer or HeldFreer && _inserted!.Contains(i) && i.Operands is [RegOperand { Reg: var freed }])
                    work.Push(freed);
            }
        HashSet<VReg> reached = new();
        while (work.TryPop(out VReg? r))
        {
            if (!reached.Add(r) || !writes.TryGetValue(r, out List<Instr>? ws)) continue;
            foreach (Instr w in ws)
                if (w.Op is Opcode.Copy or Opcode.ZExt32 or Opcode.Trunc64 && w.Operands is [RegOperand { Reg: var from }]) work.Push(from);
        }
        return _freedFacts[f] = new FreedFacts(defined, reached);
    }

    /// <summary>
    /// A FIELD THAT OWNS WHAT IT HOLDS, over the whole program: every store
    /// into it, anywhere, stores an object made for it -- a fresh allocation or
    /// a fresh function's result that nothing else keeps -- or null or static
    /// data; and every read of it keeps the value within the reading block,
    /// letting it go nowhere and dead before anything that could free it (a
    /// free, a catch's end, a call that may store into the field, a call this
    /// pass cannot see). Then the field's objects are the owner's: a store
    /// that may replace one frees it first (Runtime.FreeOwnedReplaced), and
    /// freeing the owner frees them, by the owned-field map its type's
    /// descriptor carries (word 11, read by Runtime.FreeOwnedFields) -- the
    /// dynamic type's, so a subclass's own fields go too. Instance fields of
    /// classes only (lowering tags no other): a struct is copied byte for byte.
    /// </summary>

    private void OwnedFields(Module m, Dictionary<string, Function> byName, Dictionary<string, bool[]> summaries)
    {
        _freedFacts = null;
        if (m.PreserveExports || m.Entry is null || !byName.ContainsKey(OwnedReplacedFreer) && !m.RuntimeHelpers.Contains(OwnedReplacedFreer)) return;

        List<(Function F, Block B, Instr I)> stores = new(), loads = new(), fieldAddresses = new();
        foreach (Function f in m.Functions)
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                {
                    if (i.Field is null || i.Operands.Count < 1 || i.Operands[0] is SymOperand || i.ReturnsFreshStruct) continue;
                    if (i.Op == Opcode.Store) stores.Add((f, b, i));
                    else if (i.Op == Opcode.Load) loads.Add((f, b, i));
                    // A field's address taken (ref, out, Interlocked on it):
                    // what is read and written through it is none of the
                    // loads and stores above, and proves nothing.
                    else fieldAddresses.Add((f, b, i));
                }
        HashSet<string> candidates = new(stores.Select(s => s.I.Field!).Concat(loads.Select(l => l.I.Field!)), StringComparer.Ordinal);

        // A COLLECTION'S OWN FREES OF THE STORAGE IT REPLACES (EscapeSelfFrees),
        // each function's found once; and the fields some store of which is
        // one's pair, whose values those frees give back.
        Dictionary<Function, SelfFrees> selfOf = new();
        HashSet<string> selfFreed = new(StringComparer.Ordinal);
        foreach (Function f in m.Functions)
        {
            SelfFrees mine = SelfFreesOf(f, _inserted);
            if (ReferenceEquals(mine, SelfFrees.None)) continue;
            selfOf[f] = mine;
            foreach (Instr st in mine.Stores) selfFreed.Add(st.Field!);
        }
        SelfFrees SelfOf(Function f) => selfOf.GetValueOrDefault(f) ?? SelfFrees.None;
        Dictionary<Function, HashSet<VReg>> writtenOf = new();
        HashSet<VReg> WrittenIn(Function f) => writtenOf.TryGetValue(f, out HashSet<VReg>? known) ? known : writtenOf[f] = Written(f);

        // A `??=` OF A FIELD (FillStoreShape): `o.f ??= new
        // T()` stores back the value it read of o.f, or an object made where
        // that read found it null. It replaces nothing -- when nothing that
        // may store into the field runs between the test and the store
        // (FillsReplaceNothing, below) -- so it is no writer of the field and
        // no danger to a read of it; the object made is held by the field as
        // any fresh object stored is; and the value read, stored back and
        // used after, is a read of the field, judged as one.
        Dictionary<Instr, Fill> fills = new(ReferenceEqualityComparer.Instance);
        Dictionary<Instr, (Instr Store, Fill Fill)> restoring = new(ReferenceEqualityComparer.Instance);
        {
            Dictionary<Function, (Defs, RegisterWrites)> shapes = new();
            foreach ((Function f, Block _, Instr st) in stores)
            {
                if (st.Operands.Count < 2 || st.Operands[1] is not RegOperand) continue;
                if (!loads.Any(l => ReferenceEquals(l.F, f) && l.I.Field == st.Field)) continue;
                if (!shapes.TryGetValue(f, out var shape)) shapes[f] = shape = (new Defs(f), new RegisterWrites(f));
                if (FillStoreShape(f, shape.Item1, shape.Item2, st) is not { } fill) continue;
                fills[st] = fill;
                foreach (Instr restore in fill.Restores) restoring[restore] = (st, fill);
            }
        }
        if (candidates.Count == 0) return;

        // Who may store into each field: the functions that do, and every
        // function that may call one of them.
        Dictionary<string, List<Function>> callers = new(StringComparer.Ordinal);
        foreach (Function f in m.Functions)
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                {
                    IEnumerable<string> callees = i.Op == Opcode.Call && i.Callee is not null ? new[] { i.Callee }
                        : i.Op == Opcode.CallIndirect && _indirect is not null && _indirect.TryGetValue(i, out string[]? t) ? t : Array.Empty<string>();
                    foreach (string c in callees)
                    {
                        if (!callers.TryGetValue(c, out List<Function>? list)) callers[c] = list = new();
                        list.Add(f);
                    }
                }
        Dictionary<string, HashSet<string>> mayWrite = new(StringComparer.Ordinal);
        // Whether a store fills a field of an object made for it (assigned
        // below, once the call sites are known): it cannot touch an object
        // anyone else is reading.
        Func<Function, Instr, bool> initializing = (_, _) => false;
        Dictionary<string, HashSet<string>> mayFill = new(StringComparer.Ordinal);
        // A `??=` is no writer to a read (it puts back what is there, or fills
        // what was null), but is one to another `??=` whose read it follows:
        // that one would put back the value from before it (FillsReplaceNothing).
        HashSet<string> MayWrite(string field, bool fillsToo = false)
        {
            Dictionary<string, HashSet<string>> cache = fillsToo ? mayFill : mayWrite;
            if (cache.TryGetValue(field, out HashSet<string>? known)) return known;
            HashSet<string> set = new(StringComparer.Ordinal);
            Stack<string> work = new(stores.Where(s => s.I.Field == field && !initializing(s.F, s.I) && (fillsToo || !fills.ContainsKey(s.I))).Select(s => s.F.Name));
            while (work.Count > 0)
            {
                string name = work.Pop();
                if (!set.Add(name)) continue;
                if (callers.TryGetValue(name, out List<Function>? up)) foreach (Function c in up) work.Push(c.Name);
            }
            return cache[field] = set;
        }

        // Functions whose address is taken -- named by code or by a descriptor
        // -- may be called where their callers cannot be seen.
        HashSet<string> addressed = new(StringComparer.Ordinal);
        foreach (DataItem d in m.Data) foreach (DataReloc r in d.Relocs) addressed.Add(r.Symbol);
        foreach (Function f in m.Functions) foreach (Block b in f.Blocks) foreach (Instr i in b.Instrs)
            foreach (Operand o in i.Operands) if (o is SymOperand sym) addressed.Add(sym.Name);
        // Functions a descriptor names are called through their slots, and
        // those calls are resolved (IndirectTargets); any other taken
        // address may be called from where nothing can be seen.
        HashSet<string> slotted = new(StringComparer.Ordinal);
        foreach (DataItem d in m.Data) if (IsDescriptor(d.Name)) foreach (DataReloc r in d.Relocs) slotted.Add(r.Symbol);
        HashSet<string> codeNamed = new(StringComparer.Ordinal);
        foreach (Function g in m.Functions) foreach (Block bb in g.Blocks) foreach (Instr i in bb.Instrs)
            foreach (Operand o in i.Operands) if (o is SymOperand sym) codeNamed.Add(sym.Name);
        bool unresolvedVirtual = m.Functions.Any(g => g.Blocks.Any(bb => bb.Instrs.Any(i => i.Op == Opcode.CallIndirect && i.DispatchType is not null
            && (_indirect is null || !_indirect.ContainsKey(i)))));
        bool IsVirtualTarget(string name) => slotted.Contains(name) && !codeNamed.Contains(name) && !unresolvedVirtual;
        // Each function's direct call sites, found once.
        Dictionary<string, List<(Function G, Block B, int At)>> sites = new(StringComparer.Ordinal);
        foreach (Function g in m.Functions)
            foreach (Block b in g.Blocks)
                for (int k = 0; k < b.Instrs.Count; k++)
                    if (b.Instrs[k] is { Op: Opcode.Call, Callee: string callee })
                    {
                        if (!sites.TryGetValue(callee, out var list)) sites[callee] = list = new();
                        list.Add((g, b, k));
                    }
        Dictionary<Function, RegisterWrites> writesOf = new();
        Dictionary<(Function, int), List<Instr>?> sinks = new();
        // WHAT EVERY CALLER HANDS OVER FOR PARAMETER `index`: the fresh objects
        // taken over, or null when some caller does not hand one over.
        List<Instr>? Sink(Function f, int index, int depth)
        {
            if (sinks.TryGetValue((f, index), out List<Instr>? known)) return known;
            sinks[(f, index)] = null;       // in progress: not a sink, until shown one
            if (depth > 6 || addressed.Contains(f.Name) || f == byName.GetValueOrDefault(m.Entry!)) return null;
            List<Instr> handed = new();
            bool any = false;
            foreach ((Function g, Block b, int k) in sites.GetValueOrDefault(f.Name) ?? new())
                    {
                        Instr c = b.Instrs[k];
                        any = true;
                        if (index >= c.Operands.Count) return null;
                        Operand arg = c.Operands[index];
                        if (arg is ImmOperand { Value: 0 } or SymOperand) continue;
                        if (arg is not RegOperand a || Sources(g, a.Reg) is not { } sources) return null;
                        foreach (Source src in sources)
                        {
                            if (src.Kind is SourceKind.Null or SourceKind.Static) continue;
                            if (src.Kind == SourceKind.Parameter)
                            {
                                if (Analyse(g, new[] { g.Params[src.Index] }, summaries, null, consumers: new(ReferenceEqualityComparer.Instance) { c }).Escapes
                                    || Sink(g, src.Index, depth + 1) is not List<Instr> up) return null;
                                handed.AddRange(up);
                                continue;
                            }
                            if (src.Kind != SourceKind.Fresh || src.Made!.Dest is null) return null;
                            // Freed by the caller already (another rule owns it):
                            // it cannot be handed on as well.
                            if (_owned.Contains(src.Made) || _ownedCalls.Contains(src.Made)) return null;
                            Flow flow = Analyse(g, new[] { src.Made.Dest }, summaries, src.Made, consumers: new(ReferenceEqualityComparer.Instance) { c });
                            if (flow.Escapes) return null;
                            // Nothing of it read after the call that took it.
                            Liveness live = AnalysisCache.LivenessOf(g);
                            if (flow.Derived.Any(r => !live.Tracks(r) || live.IsLiveOut(b, r))) return null;
                            for (int after = k + 1; after < b.Instrs.Count; after++)
                                if (b.Instrs[after].Operands.Any(o => o is RegOperand r && flow.Derived.Contains(r.Reg))) return null;
                            handed.Add(src.Made);
                        }
                    }
            return sinks[(f, index)] = any ? handed : null;
        }

        // HANDED OVER AT THE STORE: once the field holds the object, nothing
        // here reads it any other way -- no register of it read after the
        // store in its block, none live out of it. A field that owns an
        // object its maker still uses would free it under the maker.
        bool HandedOver(Function f, Block b, Instr st, HashSet<VReg> derived)
            => HandedOverWithField(f, b, st, derived, StoresLive(f));

        // THE LIVENESS OF THE FUNCTION WHOSE STORES ARE BEING JUDGED, kept
        // while they are: the judging edits nothing, and between two of one
        // function's stores its callers' and callees' analyses (Sink, Analyse)
        // pushed it out of the analysis cache, so it was worked out afresh
        // for nearly every store -- a twentieth of what a native compile left
        // the collector. Let go as the next function's stores begin.
        Function? storesOf = null;
        Liveness? storesLive = null;
        Liveness StoresLive(Function f)
        {
            if (!ReferenceEquals(f, storesOf) || storesLive is null)
            {
                storesOf = f;
                storesLive = AnalysisCache.LivenessOf(f);
            }
            return storesLive;
        }

        // Where a value comes from, through copies and joins.
        Dictionary<(Function, VReg), List<Source>?> sourcesOf = new();
        List<Source>? Sources(Function f, VReg r)
        {
            if (sourcesOf.TryGetValue((f, r), out List<Source>? known)) return known;
            List<Source> found = new();
            HashSet<VReg> seen = new();
            Stack<VReg> work = new();
            work.Push(r);
            if (!writesOf.TryGetValue(f, out RegisterWrites? writes)) writesOf[f] = writes = new(f);
            while (work.Count > 0 && found.Count < 16)
            {
                VReg at = work.Pop();
                if (!seen.Add(at)) continue;
                int param = f.Params.IndexOf(at);
                if (param >= 0) { found.Add(new Source(SourceKind.Parameter, param, null)); continue; }
                if (!writes.TryGetValue(at, out WriteList ws)) { found.Add(new Source(SourceKind.Unknown, 0, null)); continue; }
                foreach (Instr w in ws)
                {
                    if (w.Op is Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 or Opcode.Phi)
                    {
                        foreach (Operand o in w.Operands)
                        {
                            // Null and static data are one kind each however
                            // often they come: a table of messages is many
                            // literals, and only the other sources count.
                            if (o is ImmOperand { Value: 0 }) { if (!found.Any(x => x.Kind == SourceKind.Null)) found.Add(new Source(SourceKind.Null, 0, null)); }
                            else if (o is SymOperand) { if (!found.Any(x => x.Kind == SourceKind.Static)) found.Add(new Source(SourceKind.Static, 0, null)); }
                            else if (o is RegOperand from) work.Push(from.Reg);
                            // AN OBJECT THIS PASS PUT IN THE FRAME is no heap
                            // block, as static data is none: nothing to hold,
                            // and Free, handed one, finds no block to free. A
                            // Dictionary's first arrays, made in its
                            // constructor, are such; refused, the field was
                            // never owned, and every array Grow put in it after
                            // was left to the collector.
                            else if (o is SlotOperand && _promotedMade.Contains(w)) { if (!found.Any(x => x.Kind == SourceKind.Static)) found.Add(new Source(SourceKind.Static, 0, null)); }
                            else found.Add(new Source(SourceKind.Unknown, 0, null));
                        }
                        continue;
                    }
                    found.Add(Fresh(w) ? new Source(SourceKind.Fresh, 0, w) : new Source(SourceKind.Unknown, 0, w));
                }
            }
            if (work.Count > 0) found.Add(new Source(SourceKind.Unknown, 0, null));
            return sourcesOf[(f, r)] = found;
        }

        static Instr? Origin(Dictionary<VReg, Instr> defs, VReg r)
        {
            for (int hop = 0; hop < 8 && defs.TryGetValue(r, out Instr? d); hop++)
            {
                if (d.Op is Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 && d.Operands.Count == 1 && d.Operands[0] is RegOperand from) { r = from.Reg; continue; }
                return d;
            }
            return null;
        }
        Dictionary<Function, Dictionary<VReg, Instr>> defsOf = new();
        Dictionary<VReg, Instr> Defs(Function f)
        {
            if (defsOf.TryGetValue(f, out var d)) return d;
            d = new();
            HashSet<VReg> many = new();
            foreach (Block b in f.Blocks) foreach (Instr i in b.Instrs) if (i.Dest is not null && !d.TryAdd(i.Dest, i)) many.Add(i.Dest);
            foreach (VReg r in many) d.Remove(r);
            return defsOf[f] = d;
        }
        bool Fresh(Instr? d) => d is { Op: Opcode.Call } && (IsAllocator(d.Callee) || IsFreshCall(d));

        // CONSTRUCTORS' OWN STORES. A function whose every call passes, as its
        // first argument, an object the caller has just made -- or the
        // caller's own first argument, the caller being such a function (a
        // base constructor) -- stores into a new object when it stores into
        // its first argument. Found outward from `new`, so the set is a
        // least one.
        HashSet<string> freshThis = new(StringComparer.Ordinal);
        // The call must come straight after the object is made, as a
        // constructor's does: in the same block, nothing between reading it.
        Dictionary<Function, Cfg> freshCfgs = new();
        bool FreshFirst(Function g, Block at, int index, Operand arg)
        {
            if (arg is not RegOperand r) return false;
            if (g.Params.Count > 0 && r.Reg == g.Params[0]) return freshThis.Contains(g.Name);
            if (Origin(Defs(g), r.Reg) is not { Op: Opcode.Call } made || !IsAllocator(made.Callee)) return false;
            HashSet<VReg> names = new() { made.Dest! };
            bool Untouched(Block b, int start, int end)
            {
                for (int k = start; k < end; k++)
                {
                    Instr i = b.Instrs[k];
                    bool uses = i.Operands.Any(o => o is RegOperand u && names.Contains(u.Reg));
                    if (!uses) continue;
                    if (i.Op is Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 && i.Dest is not null) { names.Add(i.Dest); continue; }
                    // Stamping its descriptor is making it.
                    if (i.Op == Opcode.Store && i.Operands[1] is SymOperand) continue;
                    return false;
                }
                return true;
            }
            int from = at.Instrs.IndexOf(made);
            if (from >= 0) return from <= index && Untouched(at, from + 1, index);
            // MADE IN A BLOCK BEFORE THE CALL'S: the arguments evaluated between
            // the allocation and the constructor -- a `??`, a conditional --
            // are blocks of their own. Fresh still where the allocation's block
            // dominates the call's, no way from the call comes round to it
            // again but through the allocation, and nothing on any way between
            // touches the object but a copy or its stamp. Refused, every
            // constructor called so -- ArgumentException's, as x86-64 lowers its
            // callers -- was no object's making, its stores writes of the
            // field, and every caller of it a writer.
            Block? madeIn = g.Blocks.FirstOrDefault(b => b.Instrs.Contains(made));
            if (madeIn is null) return false;
            if (!freshCfgs.TryGetValue(g, out Cfg? cfg)) freshCfgs[g] = cfg = new Cfg(g);
            if (!cfg.Dominates(madeIn, at) || ReachesAvoidingBlock(cfg, at, at, madeIn)) return false;
            if (!Untouched(madeIn, madeIn.Instrs.IndexOf(made) + 1, madeIn.Instrs.Count)) return false;
            HashSet<Block> between = new(ReferenceEqualityComparer.Instance);
            Stack<Block> work = new();
            foreach (Block n in cfg.Succs(madeIn)) work.Push(n);
            while (work.TryPop(out Block? x))
            {
                if (ReferenceEquals(x, at) || ReferenceEquals(x, madeIn) || !between.Add(x)) continue;
                // Only the blocks on a way to the call: the rest are none of its business.
                if (!ReachesAvoidingBlock(cfg, x, at, madeIn)) { between.Remove(x); continue; }
                foreach (Block n in cfg.Succs(x)) work.Push(n);
            }
            foreach (Block x in between) if (!Untouched(x, 0, x.Instrs.Count)) return false;
            return Untouched(at, 0, index);
        }
        for (bool grew = true; grew;)
        {
            grew = false;
            foreach (Function g in m.Functions)
            {
                if (freshThis.Contains(g.Name) || g.Params.Count == 0 || addressed.Contains(g.Name)
                    || !sites.TryGetValue(g.Name, out var calls) || calls.Count == 0) continue;
                if (calls.All(c => c.B.Instrs[c.At] is { Operands.Count: > 0 } call && FreshFirst(c.G, c.B, c.At, call.Operands[0])))
                {
                    freshThis.Add(g.Name);
                    grew = true;
                }
            }
        }
        // A store in a function into an object that function made is into
        // something no reader outside it had before the function ran.
        // AND WHAT THE THROW WRITES INTO WHAT IS THROWN (IntoThrown): the
        // exception's own record of where it was thrown, as much its making
        // as a constructor's. Counted as a writer, every call that could
        // throw could replace an exception's frames, and no exception owned
        // its trace.
        initializing = (g, st) => st.Operands[0] is RegOperand baseReg
            && (g.Params.Count > 0 && baseReg.Reg == g.Params[0] && freshThis.Contains(g.Name)
                || IntoThrown(g, baseReg.Reg)
                || Origin(Defs(g), baseReg.Reg) is { Op: Opcode.Call } made && IsAllocator(made.Callee));

        HashSet<string> refused = new(StringComparer.Ordinal);
        Dictionary<string, (string Name, long Offset)?>? fieldStamps = null;
        // Each type's fields stored or read anywhere, by its descriptor.
        Dictionary<string, List<string>> fieldsOfType = new(StringComparer.Ordinal);
        foreach (string c in candidates)
        {
            int split = c.IndexOf("::", StringComparison.Ordinal);
            if (split <= 0) continue;
            string owner = "t_" + c[..split];
            if (!fieldsOfType.TryGetValue(owner, out List<string>? list)) fieldsOfType[owner] = list = new();
            list.Add(c);
        }
        // A TYPE THAT CAN OWN NOTHING: every field of it and its ancestors
        // refused already -- a number, a field stored from anywhere -- so
        // its owned-field map will be empty; and no storage of its own.
        // Refusals only grow, so a yes stays a yes.
        HashSet<string> ownsNothing = new(StringComparer.Ordinal);
        bool OwnsNothing(string type)
        {
            if (ownsNothing.Contains(type)) return true;
            int w = Target.Current.WordSize;
            Dictionary<string, DataItem> items = _items ??= m.Data.ToDictionary(d => d.Name, StringComparer.Ordinal);
            // Its gc flags (32 bits, DescriptorLayout): bit 2, it owns its storage.
            int gcAt = Corsac.Lang.Ir.DescriptorLayout.HeaderWordOffset(Corsac.Lang.Ir.DescriptorLayout.GcFlags);
            bool none = type.StartsWith("t_", StringComparison.Ordinal) && items.TryGetValue(type, out DataItem? item)
                && item.Bytes.Length >= gcAt + 4 && (item.Bytes[gcAt] & 2) == 0
                && FieldOwners(items, type).All(t => !fieldsOfType.TryGetValue(t, out List<string>? fields) || fields.All(refused.Contains));
            if (none) ownsNothing.Add(type);
            return none;
        }
        bool reporting = Switches.AllocReport;
        void Refuse(string field, string why, Function f, Instr at)
        {
            if (refused.Add(field) && reporting) _fieldReport.Add($"{field} refused: {why} in {f.Name}:{at.Line}");
        }
        foreach ((Function f, _, Instr at) in fieldAddresses) Refuse(at.Field!, "its address is taken (ref, out)", f, at);
        List<(Instr Origin, Instr Store)> held = new();
        // Stores whose object is used after them, with the object made: each a
        // read of its field from the store on (ForwardedRead).
        Dictionary<Instr, VReg> forwarded = new(ReferenceEqualityComparer.Instance);
        storesOf = null;
        storesLive = null;
        foreach ((Function f, Block b, Instr st) in stores)
        {
            // AN ASYNC BODY'S STORES ARE JUDGED AS ANY OTHER'S. The analysis
            // runs before AsyncTransform, on ordinary IR with suspension
            // markers; a fresh object stored and dead after is handed over
            // whether or not the body suspends later -- and refusing them
            // refused, for every object of the type, the fields of a List
            // whose Add was spliced into one iterator's MoveNext.
            if (st.Operands.Count < 2) { Refuse(st.Field!, "odd store", f, st); continue; }
            // A VALUE THIS RUN FREES ITSELF, stored into the field: the free
            // a call result got for not escaping (PromoteIn) -- a store into
            // a field of an object promoted to the frame is no escape -- and
            // the field's own frees, at the next store into it and with its
            // owner, gave back the same object twice (1230's worker, held
            // in a frame Holder's owned field and freed at the end of every
            // lap as well). A field cannot own what is given back elsewhere.
            if (st.Operands[1] is RegOperand storedValue && FreedByThisRun(f, storedValue.Reg))
            {
                Refuse(st.Field!, "a value stored into it is freed here as well", f, st);
                continue;
            }
            if (fills.TryGetValue(st, out Fill? filling))
            {
                // What it made held by the field from the store on; the
                // variable it went through is the field's value after, a read.
                if (filling.Made.Any(x => x.Dest is null)) { Refuse(st.Field!, "odd ??=", f, st); continue; }
                if (filling.Made.Count > 0)
                {
                    Flow alone = Analyse(f, filling.Made.Select(x => x.Dest!).ToList(), summaries, filling.Made.Count == 1 ? filling.Made[0] : null,
                        new HashSet<Instr>(ReferenceEqualityComparer.Instance) { st }, joinable: filling.Joins);
                    // Dead once stored, but for the variable: a `??=` round a
                    // loop makes the next lap's object in the same registers.
                    Liveness fillLive = StoresLive(f);
                    int stAt = b.Instrs.IndexOf(st);
                    // The variable the read reaches and its copies are the
                    // field's value after the store, judged as the read they
                    // hold (below); one only what was made goes through is not.
                    HashSet<VReg> fieldValue = FillRestored(f, filling);
                    bool usedAfter = alone.Derived.Any(r => !fieldValue.Contains(r)
                        && (!fillLive.Tracks(r) || fillLive.IsLiveOut(b, r)
                            || b.Instrs.Skip(stAt + 1).Any(i => i.Operands.Any(o => o is RegOperand q && q.Reg == r))));
                    if (alone.Escapes || usedAfter)
                    { Refuse(st.Field!, $"??= stores {st.Operands[1]}, which is used after it is stored", f, st); continue; }
                    foreach (Instr made in filling.Made) held.Add((made, st));
                }
                continue;
            }
            switch (st.Operands[1])
            {
                case ImmOperand { Value: 0 }:
                case SymOperand:
                    continue;
                case RegOperand v when Origin(Defs(f), v.Reg) is Instr made && Fresh(made) && made.Dest is not null
                    && Analyse(f, new[] { made.Dest }, summaries, made, new HashSet<Instr>(ReferenceEqualityComparer.Instance) { st }) is { Escapes: false } alone:
                    // USED AFTER IT IS STORED -- a constructor's `_items.Add(..)`
                    // once the field's read was forwarded to what was stored --
                    // is a read of the field from the store on, and judged as
                    // one below (ForwardedRead).
                    if (!HandedOver(f, b, st, alone.Derived)) forwarded[st] = made.Dest;
                    held.Add((made, st));
                    continue;
                case RegOperand v when Sources(f, v.Reg) is { } sources && sources.All(src => src.Kind != SourceKind.Unknown):
                {
                    // A value from a parameter or a join: every source must be
                    // null, static data, a fresh object this store keeps, or a
                    // parameter every caller hands over (a sink).
                    bool ok = true;
                    HashSet<Instr> only = new(ReferenceEqualityComparer.Instance) { st };
                    // STORES TO THE SAME FIELD ON PATHS THAT EXCLUDE EACH OTHER
                    // -- a different exception made in each branch, the one
                    // message stored into whichever it is -- are one store: no
                    // run passes two of them, so the object goes to one owner.
                    foreach ((Function g, Block other, Instr sibling) in stores)
                        if (ReferenceEquals(g, f) && !ReferenceEquals(sibling, st) && sibling.Field == st.Field
                            && !Reaches(f, b, other) && !Reaches(f, other, b))
                            only.Add(sibling);
                    // THE FRESH SOURCES TOGETHER: two objects joined on their
                    // way to the store are one value there, and each alone
                    // would see the join also holding the other.
                    List<Instr> made = sources.Where(x => x.Kind == SourceKind.Fresh).Select(x => x.Made!).Distinct().ToList();
                    Flow? together = made.Count == 0 || made.Any(x => x.Dest is null) ? null
                        : Analyse(f, made.Select(x => x.Dest!).ToList(), summaries, made.Count == 1 ? made[0] : null, only);
                    if (made.Any(x => x.Dest is null) || together is { Escapes: true }
                        || together is not null && !HandedOver(f, b, st, together.Derived))
                    {
                        ok = false;
                    }
                    foreach (Source src in ok ? sources : new List<Source>())
                    {
                        if (src.Kind == SourceKind.Fresh)
                        {
                            held.Add((src.Made!, st));
                        }
                        else if (src.Kind == SourceKind.Parameter)
                        {
                            if (Analyse(f, new[] { f.Params[src.Index] }, summaries, null, only).Escapes
                                || Sink(f, src.Index, 0) is not List<Instr> handed) { ok = false; break; }
                            foreach (Instr h in handed) held.Add((h, st));
                        }
                    }
                    if (ok) continue;
                    string which = string.Join(",", sources.Where(x => x.Kind == SourceKind.Parameter).Select(x => f.Params[x.Index].ToString()));
                    string why = together is { Escapes: true, Why: { } via } ? $" (its {made.Count} fresh source(s) escape via {via.Op} {via.Callee} {string.Join(" ", via.Operands)})" : "";
                    Refuse(st.Field!, $"stores {st.Operands[1]}, which a caller does not hand over{(which.Length > 0 ? " (" + which + ")" : "")}{why}", f, st);
                    continue;
                }
                default:
                {
                    // Name what made the value, where one writer is known.
                    string from = st.Operands[1] is RegOperand stored && Sources(f, stored.Reg) is { } seen
                        && seen.FirstOrDefault(x => x.Kind == SourceKind.Unknown).Made is Instr maker
                        ? $" (from {maker.Op} {maker.Callee})" : "";
                    Refuse(st.Field!, $"stores {st.Operands[1]}, not a fresh object{from}", f, st);
continue;
                }
            }
        }

        // FILLS REPLACE NOTHING: between each read the store puts back and
        // the store, nothing that may store into the field, another `??=`
        // included -- else the store would put back the value from before it,
        // replacing what was stored there, and a fill no writer (FillWindow).
        foreach ((Instr st, Fill fill) in fills)
        {
            if (refused.Contains(st.Field!)) continue;
            (Function f, Block at, _) = stores.First(x => ReferenceEquals(x.I, st));
            HashSet<string> writers = MayWrite(st.Field!, fillsToo: true);
            Instr? unsafeAt = FillWindow(f, new Cfg(f), fill, at, st).FirstOrDefault(i =>
                i.Op == Opcode.CallIndirect && (_indirect is null || !_indirect.TryGetValue(i, out string[]? t) || t.Any(writers.Contains))
                || i.Op == Opcode.Call && i.Callee is not null && writers.Contains(i.Callee) && !NeverWritesFields(i.Callee)
                || i.Op == Opcode.Store && i.Field == st.Field);
            if (unsafeAt is not null) Refuse(st.Field!, $"??= may meet another store at {unsafeAt.Op} {unsafeAt.Callee}", f, st);
        }

        // THE FIRST STORE INTO AN OBJECT JUST MADE -- a record's `with` filling
        // its copy -- replaces nothing: the object's memory is zero where it
        // is made, and this store is the field's only one there, not round a
        // loop. No danger to a read of anything.
        Dictionary<Instr, bool> firstFill = new(ReferenceEqualityComparer.Instance);
        Dictionary<Function, Cfg> cfgOf = new();
        bool FirstFill(Function f, Instr st) => FirstStoreIntoMade(f, st, firstFill, cfgOf);

        // One liveness per function, however many loads it has.
        Dictionary<Function, Liveness> livenessOf = new();
        Dictionary<Function, FirstStores> firstOf = new();
        FirstStores FirstOf(Function f) => firstOf.TryGetValue(f, out FirstStores? known) ? known : firstOf[f] = new FirstStores(f, Defs(f), _promotedMade, _promotedZeroing);
        Dictionary<Function, HashSet<VReg>> padsOf = new();
        // A BORROWED RETURN: a getter handing back what its object's owned
        // field holds. The value is the object's still, so every call to the
        // getter is a read of the field, judged as one where it is made (the
        // calls are added to the reads below).
        List<(Function F, Block B, Instr I, string Field)> reads = loads.Select(l => (l.F, l.B, l.I, l.I.Field!)).ToList();
        foreach ((Function f, Block b, Instr st) in stores) if (forwarded.ContainsKey(st)) reads.Add((f, b, st, st.Field!));
        HashSet<(string Function, string Field)> borrowing = new();
        Dictionary<Function, HashSet<VReg>> returnedOf = new();
        HashSet<VReg> Returned(Function f)
        {
            if (returnedOf.TryGetValue(f, out HashSet<VReg>? known)) return known;
            HashSet<VReg> chain = new();
            RegisterWrites writes = new(f);
            Stack<VReg> work = new();
            foreach (Block rb in f.Blocks)
                if (rb.Terminator is { Op: Opcode.Ret, Operands: [RegOperand back] }) work.Push(back.Reg);
            while (work.TryPop(out VReg? r))
            {
                if (!chain.Add(r) || !writes.TryGetValue(r, out WriteList ws)) continue;
                foreach (Instr w in ws)
                    if (w.Op is Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 or Opcode.Phi)
                        foreach (Operand o in w.Operands) if (o is RegOperand from) work.Push(from.Reg);
            }
            return returnedOf[f] = chain;
        }
        for (int n = 0; n < reads.Count; n++)
        {
            (Function f, Block b, Instr ld, string field) = reads[n];
            // A free the compiler placed for a LEAF this function made -- a
            // temporary string, an array of numbers -- gives back something
            // that holds no object, so nothing it frees can be the value read
            // or anything owning it. (Any other object freed here could own
            // what was read: made here, its field read, then freed.)
            bool FreesOwnMaking(Block x, int k)
            {
                Instr free = x.Instrs[k];
                if (free.Operands.Count == 0 || free.Operands[0] is not RegOperand freed) return false;
                Instr? made = Origin(Defs(f), freed.Reg);
                // AN OWNED SLOT'S FREE -- what the slot held, loaded where the
                // function leaves -- is its record's: the object it made there.
                if (made is { Op: Opcode.Load } && RecordedOrigin(f, free) is Instr recordedOrigin) made = recordedOrigin;
                // A VIRTUAL CALL'S FRESH RESULT -- an enumerator asked of an
                // interface -- where every override it reaches hands back a
                // leaf or a box: those the receiver's own type answers, when a
                // field every store fills with one type gave it (FieldStamps),
                // or else every override the program has.
                if (made is { Op: Opcode.CallIndirect } && IsFreshCall(made))
                {
                    string[]? targets = made.Operands.Count > 1 && made.Operands[1] is RegOperand { Reg: var receiver }
                        && Origin(Defs(f), receiver) is { Op: Opcode.Load, Field: string from }
                        && (fieldStamps ??= FieldStamps(stores, Defs)).GetValueOrDefault(from) is { } typed
                        && StampTarget(f, Defs(f), made, typed) is string one ? new[] { one }
                        : _indirect is not null && _indirect.TryGetValue(made, out string[]? all) ? all : null;
                    return targets is { Length: > 0 } && targets.All(t => HandsBackLeafOrBox(t));
                }
                if (made is not { Op: Opcode.Call, Callee: { } callee }) return false;
                if (callee == LeafAllocator) return true;
                // Or a box made here or handed back fresh (HandsBackLeafOrBox),
                // or an object made here of a type that can own nothing: no
                // field of it or its ancestors is stored or read anywhere --
                // so none is owned, and its free takes no field's value with
                // it -- and it keeps no storage (a closure of numbers).
                if (IsAllocator(callee) && made.Dest is not null && StampOf(f, made.Dest) is { Descriptor: var stamp }
                    && (stamp.StartsWith("b_", StringComparison.Ordinal) || OwnsNothing(stamp))) return true;
                return IsFreshCall(made) && HandsBackLeafOrBox(callee);
            }
            if (refused.Contains(field)) continue;
            // An async body's reads too: only one still held across a
            // suspension is refused (below), where code that runs meanwhile
            // could replace the field and free what was read.
            // A FORWARDED READ is the object a store put there, from the store
            // on: the uses of it the store's own judgement found after it.
            VReg? value = ld.Op == Opcode.Store ? forwarded.GetValueOrDefault(ld) : ld.Dest;
            if (value is null) { Refuse(field, "odd load", f, ld); continue; }
            // Handed back again by a caller is followed too, once per function
            // (borrowing), so the chain of getters ends.
            HashSet<VReg>? back = f.Name == m.Entry ? null : Returned(f);
            // Stored back by a `??=`: through its variable, into the field it came from.
            restoring.TryGetValue(ld, out var restored);
            // What is loaded is of the one type every store puts there, where
            // there is one (FieldStamps): a virtual call on it is that type's.
            fieldStamps ??= FieldStamps(stores, Defs);
            HashSet<Instr>? putBack = restored.Store is null && ld.Op != Opcode.Store ? null : new HashSet<Instr>(ReferenceEqualityComparer.Instance);
            if (restored.Store is not null) putBack!.Add(restored.Store);
            if (ld.Op == Opcode.Store) putBack!.Add(ld);
            // A self-replacing free of what was read takes it over (EscapeSelfFrees).
            SelfFrees mine = SelfOf(f);
            Flow flow = Analyse(f, new[] { value }, summaries, ld, returnable: back is { Count: > 0 } ? back : null,
                ownedStores: putBack, joinable: restored.Fill?.Joins, consumers: mine.Frees.Count > 0 ? mine.Frees : null,
                exact: ld.Op == Opcode.Load ? fieldStamps.GetValueOrDefault(field) : null);
            if (flow.Escapes) { Refuse(field, $"read escapes via {flow.Why?.Op} {flow.Why?.Callee}", f, ld); continue; }
            if (back is not null && flow.Derived.Overlaps(back))
            {
                // Handed back: every call of this function reads the field.
                if (addressed.Contains(f.Name) && !IsVirtualTarget(f.Name)) { Refuse(field, $"read handed back by {f.Name}, whose address is taken", f, ld); continue; }
                if (borrowing.Add((f.Name, field)))
                    foreach (Function g in m.Functions)
                        foreach (Block cb in g.Blocks)
                            foreach (Instr call in cb.Instrs)
                                if (call.Dest is not null && (call.Op == Opcode.Call && call.Callee == f.Name
                                    || call.Op == Opcode.CallIndirect && _indirect is not null && _indirect.TryGetValue(call, out string[]? targets) && targets.Contains(f.Name)))
                                    reads.Add((g, cb, call, field));
            }
            // DEAD BEFORE ANYTHING THAT COULD FREE IT: wherever what was read
            // is live -- in this block after the read, and in every block it
            // is live into or out of, around a loop too -- nothing may store
            // to the field, free, or call what might. Into a handler --
            // a foreach's finally disposing the box a walk of it is held in --
            // liveness does not follow it, so wherever that handler can be
            // entered from counts as where it is live (PadLiveAt).
            Liveness liveness = AnalysisCache.LivenessOf(f);
            if (!padsOf.TryGetValue(f, out HashSet<VReg>? pads)) padsOf[f] = pads = PadLive(liveness);
            if (flow.Derived.Any(r => !liveness.Tracks(r))) { Refuse(field, "read lives where liveness does not follow it", f, ld); continue; }
            bool intoPad = flow.Derived.Overlaps(pads);
            HashSet<string> writers = MayWrite(field);
            Instr? unsafeAt = null;
            HashSet<VReg> inside = ReadInterior(f, Defs(f), value);
            // A BLOCK WHERE NOTHING OF IT IS: not live into it, not made in it,
            // not the read's own -- where LiveStretch finds nothing, and the
            // walk below looks at none of its instructions unless the value
            // goes into a handler. In a large function (BlockReaders) such a
            // block is passed by without a walk of its instructions: each read
            // walked every instruction of 1321's dynamic dispatch.
            BlockReaders? liveIndex = intoPad || flow.Derived.Any(r => (uint)r.Id >= (uint)f.RegCount) ? null : AnalysisCache.ReadersOf(f);
            ulong[]? making = null;
            if (liveIndex is not null)
            {
                making = liveIndex.NewSet();
                foreach (VReg r in flow.Derived) BlockReaders.Mark(making, liveIndex.Writers(r));
            }
            int xAt = -1;
            foreach (Block x in f.Blocks)
            {
                xAt++;
                if (making is not null && !ReferenceEquals(x, b) && (making[xAt >> 6] & (1UL << xAt)) == 0 && !LiveInto(liveness, x, flow.Derived)) continue;
                (int from, int to) = LiveStretch(liveness, x, ReferenceEquals(x, b) ? b.Instrs.IndexOf(ld) : -1, flow.Derived);
                for (int k = 0; k < x.Instrs.Count && unsafeAt is null; k++)
                {
                    if ((k < from || k >= to) && !(intoPad && PadLiveOverlaps(liveness, x, k, flow.Derived))) continue;
                    Instr i = x.Instrs[k];
                    // Nor a self-replacing free of the same object's other
                    // field, nor a free of an element of the value read
                    // (EscapeSelfFrees): neither gives back, or writes into,
                    // anything the value read is or is inside.
                    if (i.Op == Opcode.Call && IsFreeCall(i.Callee)
                        && (FreesOtherField(f, Defs(f), WrittenIn(f), mine, i, ld) || FreesElementOf(Defs(f), i, inside))) continue;
                    // A FREE OF A LEAF THIS FUNCTION MADE (FreesOwnMaking) writes no
                    // field either, whatever the free reaches elsewhere: a leaf
                    // owns nothing for Runtime.Free to clear. Counted as a writer,
                    // the x86-64 Exception.Message's own temporary string, freed
                    // where the getter returns, refused Exception._message its
                    // owner, and no exception thrown and caught was freed whole.
                    bool ownFree = i.Op == Opcode.Call && IsFreeCall(i.Callee) && FreesOwnMaking(x, k);
                    bool danger = i.Op == Opcode.CallIndirect && (_indirect is null || !_indirect.TryGetValue(i, out _))
                        || i.Op == Opcode.CallIndirect && _indirect!.TryGetValue(i, out string[]? t) && t.Any(writers.Contains)
                        || i.Op == Opcode.Call && (IsFreeCall(i.Callee) && !ownFree
                                                   || IsCatchEnd(i.Callee) || i.Callee == OwnedReplacedFreer
                                                   || i.Callee is not null && writers.Contains(i.Callee) && !NeverWritesFields(i.Callee) && !ownFree)
                        // ANY owned field's store, not only this one's: the
                        // free a replacement gets (below) frees the old value's
                        // own owned fields too (Runtime.FreeOwnedFields), so
                        // replacing o.A frees o.A.B -- the value read here.
                        // Not a field already refused, which is never owned and
                        // whose stores free nothing; not a `??=`, nor the first
                        // store into an object just made (FirstFill, FirstStores),
                        // which replace nothing; nor a store into the value read
                        // itself (StoreIntoRead); nor a self-replacing free's
                        // store, which frees nothing of its own.
                        || i.Op == Opcode.Store && i.Field is not null && candidates.Contains(i.Field) && !refused.Contains(i.Field)
                           && !fills.ContainsKey(i) && !FirstFill(f, i) && !StoreIntoRead(i, inside) && !FirstOf(f).Fills(x, k)
                           && !mine.Stores.Contains(i)
                        || i.Op == Opcode.Call && i.Callee == AsyncFrame.Suspend;
                    if (danger) unsafeAt = i;
                }
                if (unsafeAt is not null) break;
            }
            if (unsafeAt is not null) Refuse(field, $"read live across {unsafeAt.Op} {unsafeAt.Callee}" + (unsafeAt.Operands.FirstOrDefault() is RegOperand { Reg: var what } && Origin(Defs(f), what) is Instr maker ? $" of {maker.Op} {maker.Callee}{maker.Field} {(maker.Op == Opcode.Load ? RecordedOrigin(f, unsafeAt) : null)}" : "") + $" (the read {ld})", f, unsafeAt);
        }

        HashSet<string> owned = new(candidates.Where(c => !refused.Contains(c)), StringComparer.Ordinal);
        _fieldsJudged = (owned.Count, candidates.Count);
        if (owned.Count == 0) return;

        // THE ARRAY FIELDS WHOSE ARRAYS OWN THEIR ELEMENTS (ArrayFieldElements):
        // judged now, before the replacements' frees go in.
        HashSet<string> elementOwned = byName.ContainsKey(OwnedElements.ArrayFreer) || m.RuntimeHelpers.Contains(OwnedElements.ArrayFreer)
            ? ArrayFieldElements(owned, stores, loads, new HashSet<Instr>(fills.Keys.Concat(forwarded.Keys), ReferenceEqualityComparer.Instance),
                new HashSet<string>(borrowing.Select(pair => pair.Field), StringComparer.Ordinal), field => MayWrite(field), livenessOf, padsOf, summaries)
            : new HashSet<string>(StringComparer.Ordinal);
        if (reporting) foreach (string field in elementOwned) _fieldReport.Add($"{field} owns its array's elements");

        // Replacing a value frees it -- ONLY IN AN OBJECT NO OTHER THREAD CAN
        // SEE: one this function made and that never escapes it, on the heap
        // or promoted to its frame (zeroed where it is made). The proof
        // above is of one thread: a field of a shared object replaced under a
        // lock on one processor freed the value another had just read under
        // the same lock (and an interrupt handler's the same). Anywhere else
        // the old value is the collector's. The object's first store finds
        // nothing there, which the freer ignores.
        Dictionary<Instr, bool> privateOwner = new(ReferenceEqualityComparer.Instance);
        // WHAT A STORE MAY REPLACE AND LEAVE (StoreMayReplace), judged before
        // the frees of what it replaces go in: a field such a store can run
        // into more than once holds nothing the collector is spared for
        // (CollectorSites, the fields that leak).
        foreach ((Function f, Block b, Instr st) in stores)
            if (owned.Contains(st.Field!) && StoreMayReplace(f, b, st, SelfOf(f), FirstOf(f), firstFill, cfgOf, summaries, privateOwner))
                _replacing.Add((f, b, st.Field!, st.Operands[0] is RegOperand { Reg: var into } && IntoThrown(f, into)));
        foreach ((Function f, Block b, Instr st) in stores)
        {
            if (!owned.Contains(st.Field!)) continue;
            // NOT WHERE THE FUNCTION FREES THE FIELD'S VALUE ITSELF
            // (EscapeSelfFrees): its own free is the value's one.
            if (SelfOf(f).FreedFields.Contains(st.Field!)) continue;
            if (st.Operands[0] is not RegOperand baseReg || Origin(Defs(f), baseReg.Reg) is not Instr madeOwner
                || !PrivateOwner(f, madeOwner, summaries, privateOwner)) continue;
            int at = b.Instrs.IndexOf(st);
            // THE OLD VALUE READ BEFORE THE STORE AND FREED AFTER IT: the
            // store stays where its barrier left it, in the block a store
            // sequence is made of (CardMarks.FuseStores) -- freed first and
            // inlined there, the free split the block between the two and the
            // store could not be made one -- and the field never names a
            // freed object, which a concurrent mark could otherwise report.
            VReg old = f.NewReg(IrTypes.Word);
            Instr load = new() { Op = Opcode.Load, Dest = old, Offset = st.Offset, Size = st.Size, Line = st.Line };
            load.Operands.Add(st.Operands[0]);
            List<Instr> after = new();
            // Both machine words, as the runtime's frees take on every target.
            Instr free = new() { Op = Opcode.Call, Callee = OwnedReplacedFreer, Line = st.Line };
            free.Operands.Add(Word(f, after, RegOperand.Of(old), st.Line));
            free.Operands.Add(Word(f, after, st.Operands[1], st.Line));
            after.Add(free);
            b.Instrs.InsertRange(at + 1, after);
            b.Instrs.Insert(at, load);
            _bookkeeping.Add(load);
            _bookkeeping.UnionWith(after);
        }

        // What calls replace in each function's own objects (FreeReplacedAcrossCalls).
        // Not a field some collection frees itself as it replaces it
        // (EscapeSelfFrees): the call may have given the old value back.
        {
            Dictionary<string, List<long>> byOwner = new(StringComparer.Ordinal);
            foreach ((_, _, Instr st) in stores)
                if (owned.Contains(st.Field!) && !selfFreed.Contains(st.Field!))
                {
                    string owner = "t_" + st.Field![..st.Field!.IndexOf("::", StringComparison.Ordinal)];
                    if (!byOwner.TryGetValue(owner, out List<long>? list)) byOwner[owner] = list = new();
                    if (!list.Contains(st.Offset)) list.Add(st.Offset);
                }
            Dictionary<string, DataItem> described = new(StringComparer.Ordinal);
            foreach (DataItem d in m.Data) described[d.Name] = d;
            Dictionary<string, List<long>> ofType = new(StringComparer.Ordinal);
            List<long> OwnedOf(string descriptor)
            {
                if (ofType.TryGetValue(descriptor, out List<long>? known)) return known;
                HashSet<string> up = described.ContainsKey(descriptor) ? FieldOwners(described, descriptor) : new HashSet<string>(StringComparer.Ordinal) { descriptor };
                return ofType[descriptor] = up.Where(byOwner.ContainsKey).SelectMany(a => byOwner[a]).Distinct().Order().ToList();
            }
            HashSet<string> handers = new(borrowing.Where(pair => owned.Contains(pair.Field)).Select(pair => pair.Function), StringComparer.Ordinal);
            foreach (Function f in m.Functions)
                if (f.Async is null) FreeReplacedAcrossCalls(f, summaries, privateOwner, OwnedOf, handers.Contains);
        }

        // NOT AN OBJECT MADE AGAIN BEFORE IT IS STORED: round a loop into a
        // local that only the last one reaches the field from, the earlier
        // ones are dropped and no owner frees them (MadeAgainBeforeStored).
        Dictionary<Instr, Function> storedIn = new(ReferenceEqualityComparer.Instance);
        foreach ((Function f, Block _, Instr st) in stores) storedIn[st] = f;
        foreach ((Instr made, Instr st) in held)
        {
            if (!owned.Contains(st.Field!)) continue;
            if (!storedIn.TryGetValue(st, out Function? holder) || MadeAgainBeforeStored(holder, made, st)) continue;
            _heldBy[made] = st.Field!;
            if (IsAllocator(made.Callee)) _fieldOwned.Add(made);
            else { if (!_ownedCalls.Contains(made)) _heldCalls.Add(made); _ownedCalls.Add(made); }
        }

        // Each class's owned-field map, its ancestors' fields included; and
        // which of them own their array's elements (the map's element bits).
        Dictionary<string, List<long>> offsets = new(StringComparer.Ordinal);
        Dictionary<string, List<long>> elementOffsets = new(StringComparer.Ordinal);
        foreach ((_, _, Instr st) in stores)
            if (owned.Contains(st.Field!))
            {
                string owner = "t_" + st.Field![..st.Field!.IndexOf("::", StringComparison.Ordinal)];
                if (!offsets.TryGetValue(owner, out List<long>? list)) offsets[owner] = list = new();
                if (!list.Contains(st.Offset)) list.Add(st.Offset);
                if (!elementOwned.Contains(st.Field!)) continue;
                if (!elementOffsets.TryGetValue(owner, out List<long>? elements)) elementOffsets[owner] = elements = new();
                if (!elements.Contains(st.Offset)) elements.Add(st.Offset);
            }
        int w = Target.Current.WordSize;
        // THE MAP IS METADATA (DescriptorLayout): 32-bit units on both targets
        // -- its count (with ElementMapFlag), the field bits, the element bits,
        // one bit a machine word of the object -- named by header word 11, a
        // same field.
        const int u = DescriptorLayout.WordBytes;
        int ownedAt = DescriptorLayout.HeaderWordOffset(DescriptorLayout.OwnedMap);
        Dictionary<string, DataItem> items = new(StringComparer.Ordinal);
        foreach (DataItem d in m.Data) items[d.Name] = d;
        foreach (DataItem d in m.Data.Where(d => d.Name.StartsWith("t_", StringComparison.Ordinal)).ToList())
        {
            HashSet<string> owners = FieldOwners(items, d.Name);
            List<long> mine = owners.Where(offsets.ContainsKey).SelectMany(a => offsets[a]).Distinct().ToList();
            if (mine.Count == 0 || !d.Descriptor || d.Bytes.Length < DescriptorLayout.LeastBytes || mine.Any(o => o % w != 0)) continue;
            int words = (int)(mine.Max() / w) + 1;
            uint[] bits = new uint[(words + 31) / 32];
            foreach (long o in mine) bits[(int)(o / w) / 32] |= 1u << (int)(o / w % 32);
            // THE ELEMENT BITS, after the field bits and as many words, where
            // a field of it owns its array's elements; the count says they
            // follow (ElementMapFlag, read by Runtime.FreeOwnedFields).
            List<long> elementsMine = owners.Where(elementOffsets.ContainsKey).SelectMany(a => elementOffsets[a]).Distinct().Where(mine.Contains).ToList();
            uint[] elementBits = new uint[elementsMine.Count > 0 ? bits.Length : 0];
            foreach (long o in elementsMine) elementBits[(int)(o / w) / 32] |= 1u << (int)(o / w % 32);
            byte[] block = new byte[(1 + bits.Length + elementBits.Length) * u];
            long countWord = words | (elementBits.Length > 0 ? ElementMapFlag : 0);
            for (int k = 0; k < u; k++) block[k] = (byte)(countWord >> (8 * k));
            for (int i = 0; i < bits.Length; i++) for (int k = 0; k < 4; k++) block[(1 + i) * u + k] = (byte)(bits[i] >> (8 * k));
            for (int i = 0; i < elementBits.Length; i++) for (int k = 0; k < 4; k++) block[(1 + bits.Length + i) * u + k] = (byte)(elementBits[i] >> (8 * k));
            string sym = "om_" + d.Name[2..];
            m.Data.Add(new DataItem(sym, block) { ReadOnly = true, Metadata = true, Exported = false, Align = u });
            d.Relocs.Add(new DataReloc(ownedAt, sym, 0, DataField.Same));
        }
        if (byName.ContainsKey(FieldFreer) || m.RuntimeHelpers.Contains(FieldFreer)) FreeFramedOwnedFields(items, offsets);
    }

    /// <summary>
    /// A FRAME OBJECT'S OWNED FIELDS GO WITH IT: an object promoted to the
    /// frame (PromoteIn) is never handed to Runtime.Free, whose
    /// FreeOwnedFields reads the map above, so what its owned fields held --
    /// the parser a function makes and drops, its tokens' wrapper in `_t` --
    /// was left to the collector. They are freed where it dies, as its clean
    /// fields are (SlotFieldFrees): before the slot is made again round a
    /// loop, and on every return. A field freed there already is found empty.
    /// </summary>
    private void FreeFramedOwnedFields(Dictionary<string, DataItem> items, Dictionary<string, List<long>> offsets)
    {
        if (offsets.Count == 0) return;
        int word = IrTypes.Word.Bytes();
        foreach ((Function f, List<OwnedRecord> records) in _records)
            foreach (OwnedRecord r in records)
            {
                if (r.Slot is null || r.SlotAddress is null) continue;
                // Its type, by the descriptor stamped into it.
                HashSet<VReg> names = Derivations(f, new[] { r.Root, r.SlotAddress });
                string? type = null;
                bool several = false;
                foreach (Block b in f.Blocks)
                    foreach (Instr i in b.Instrs)
                        if (i.Op == Opcode.Store && i.Offset == 0 && i.Operands.Count >= 2 && i.Operands[1] is SymOperand { Name: var table } && table.StartsWith("t_", StringComparison.Ordinal)
                            && (i.Operands[0] is SlotOperand { Slot: var into } && into == r.Slot || i.Operands[0] is RegOperand { Reg: var at } && names.Contains(at)))
                        {
                            if (type is null) type = table;
                            else if (type != table) several = true;
                        }
                if (type is null || several || !items.ContainsKey(type)) continue;
                List<long> mine = FieldOwners(items, type).Where(offsets.ContainsKey).SelectMany(a => offsets[a]).Distinct()
                    .Where(o => o >= word && (r.Bytes < 0 || o + word <= r.Bytes)).OrderBy(o => o).ToList();
                // Where it dies, nothing read from such a field or stored
                // there still in use: round a loop, the next lap's object is
                // made while the last one's may be held; at a return, what is
                // handed back.
                Liveness? liveness = null;
                HashSet<VReg>? pads = null;
                mine.RemoveAll(o =>
                {
                    List<VReg> values = new();
                    List<VReg?> stored = new();
                    foreach (Block b in f.Blocks)
                        foreach (Instr i in b.Instrs)
                        {
                            if (i.Op is not (Opcode.Load or Opcode.Store) || i.Offset != o || i.Operands.Count < 1) continue;
                            if (!(i.Operands[0] is SlotOperand { Slot: var s } && s == r.Slot || i.Operands[0] is RegOperand { Reg: var at } && names.Contains(at))) continue;
                            if (i.Op == Opcode.Load && i.Dest is not null) values.Add(i.Dest);
                            else if (i.Op == Opcode.Store && i.Operands.Count >= 2 && i.Operands[1] is RegOperand { Reg: var v }) { values.Add(v); stored.Add(v); }
                            else if (i.Op == Opcode.Store) stored.Add(null);
                        }
                    if (values.Count == 0) return false;
                    // ONLY EVER A CHILD IN THE FRAME TOO -- a captured
                    // variable's cell beside its closure: nothing to give back.
                    if (stored.Count > 0 && stored.All(v => FrameMade(f, v))) return true;
                    HashSet<VReg> held = Derivations(f, values);
                    foreach (Block b in f.Blocks)
                        if (b.Terminator is { Op: Opcode.Ret } ret && ret.Operands.Any(x => x is RegOperand { Reg: var back } && held.Contains(back))) return true;
                    if (r.Renew is null) return false;
                    liveness ??= AnalysisCache.LivenessOf(f);
                    pads ??= PadLive(liveness);
                    return LiveAt(f, liveness, pads, r.Renew, held);
                });
                if (mine.Count == 0) continue;
                OwnedElements.Say(f, $"frame {type}: owned fields at {string.Join(",", mine)} freed where it dies");
                SlotFieldFrees(f, r, mine.Select(o => (o, FieldFreer)).ToList());
            }
    }

    /// <summary>Whether control can go from block `from` to block `to` (not counting staying in `from`), unwinds included.</summary>
    /// <summary>Every block reachable from `from` by one or more edges (as Reaches follows them), found in one walk.</summary>
    private static HashSet<Block> ReachedFrom(Function f, Block from)
    {
        Cfg cfg = ReachGraph(f);
        HashSet<Block> seen = new(ReferenceEqualityComparer.Instance);
        Stack<Block> work = new();
        void Next(Block x)
        {
            foreach (Block n in cfg.Succs(x)) work.Push(n);
            foreach (Instr i in x.Instrs) if (i.Op == Opcode.LabelAddr) foreach (Block t in i.Targets) work.Push(t);
        }
        Next(from);
        while (work.TryPop(out Block? x))
            if (seen.Add(x)) Next(x);
        return seen;
    }

    private static bool Reaches(Function f, Block from, Block to)
    {
        // One graph per function for the run: a function with many stores
        // asks this for every pair.
        Cfg cfg = ReachGraph(f);
        HashSet<Block> seen = new(ReferenceEqualityComparer.Instance);
        Stack<Block> work = new();
        void Next(Block x)
        {
            foreach (Block n in cfg.Succs(x)) work.Push(n);
            foreach (Instr i in x.Instrs) if (i.Op == Opcode.LabelAddr) foreach (Block t in i.Targets) work.Push(t);
        }
        Next(from);
        while (work.TryPop(out Block? x))
        {
            if (ReferenceEquals(x, to)) return true;
            if (seen.Add(x)) Next(x);
        }
        return false;
    }

    /// <summary>
    /// A runtime routine that writes no field of the program's objects, whatever
    /// it reaches: an allocator (the collector it may run calls no program
    /// code -- there are no finalisers -- and its failure is a throw, which
    /// leaves by the handlers the rules already judge), and the array store
    /// check, which only throws. Reachable from everything through those
    /// throws, they made every field read live across an allocation unowned:
    /// Dictionary's order, read across the `new int[]` of its own Tidy.
    /// </summary>
    /// <summary>
    /// RUNTIME ROUTINES THAT READ WHAT THEY ARE HANDED AND KEEP NONE OF IT,
    /// known whether or not this unit holds their bodies. A unit compiled on
    /// its own has no summary for another unit's function and takes every
    /// argument to escape: the store check every reference written into an
    /// array of a shared generic makes -- List's Grow copying into its new
    /// array -- let the array go, and no List's array was ever its own.
    /// </summary>
    private static readonly (string Name, int Params)[] KeepsNothing =
    {
        ("m_Runtime_ArrayStoreCheck_2_V$NUInt_V$NUInt_r$V$Void", 2),
        // Its refusal, out of line: says what the free journal knows and throws.
        (ArrayStoreRefused, 2),
        // CopyTo's check of an array's element, and its refusal (Lowering.ArrayFaces).
        (ArrayCopyCheck, 2),
        (ArrayCopyRefused, 2),
        // A failed cast's exception names the object's type; it keeps no reference.
        ("m_Runtime_InvalidCastTo_2_V$Any_V$String_r$V$Void", 2),
        // And from the object's type alone (Lowering.CastFailed): the descriptor, no object.
        ("m_Runtime_InvalidCastOfType_2_V$Type_V$String_r$V$Void", 2),
        // The string routines that read their strings and keep none of them:
        // comparing, searching, hashing, and copying into a new one.
        ("m_String_Compare_2_V$String_V$String_r$V$I32", 2),
        ("m_String_Compare_3_V$String_V$String_T$StringComparison_r$V$I32", 3),
        ("m_String_Compare_3_V$String_V$String_V$Bool_r$V$I32", 3),
        ("m_String_CompareOrdinal_2_V$String_V$String_r$V$I32", 2),
        ("m_String_CompareOrdinal_5_V$String_V$I32_V$String_V$I32_V$I32_r$V$I32", 5),
        ("m_String_Contains_2_V$String_V$Char_r$V$Bool", 2),
        ("m_String_Contains_2_V$String_V$String_r$V$Bool", 2),
        ("m_String_Contains_3_V$String_V$String_T$StringComparison_r$V$Bool", 3),
        ("m_String_EndsWith_2_V$String_V$Char_r$V$Bool", 2),
        ("m_String_EndsWith_2_V$String_V$String_r$V$Bool", 2),
        ("m_String_EndsWith_3_V$String_V$String_T$StringComparison_r$V$Bool", 3),
        ("m_String_Equals_2_V$String_V$String_r$V$Bool", 2),
        ("m_String_Equals_3_V$String_V$String_T$StringComparison_r$V$Bool", 3),
        ("m_String_GetHashCode_1_V$String_r$V$I32", 1),
        ("m_String_IndexOf_2_V$String_V$I32_r$V$I32", 2),
        ("m_String_IndexOf_2_V$String_V$String_r$V$I32", 2),
        ("m_String_IndexOf_3_V$String_V$Char_V$I32_r$V$I32", 3),
        ("m_String_IndexOf_3_V$String_V$String_T$StringComparison_r$V$I32", 3),
        ("m_String_IndexOf_3_V$String_V$String_V$I32_r$V$I32", 3),
        ("m_String_IndexOf_4_V$String_V$Char_V$I32_V$I32_r$V$I32", 4),
        ("m_String_IndexOf_4_V$String_V$String_V$I32_T$StringComparison_r$V$I32", 4),
        ("m_String_IsNullOrEmpty_1_V$String_r$V$Bool", 1),
        ("m_String_IsNullOrWhiteSpace_1_V$String_r$V$Bool", 1),
        ("m_String_KeyHash_1_V$String_r$V$I32", 1),
        ("m_String_LastIndexOf_2_V$String_V$I32_r$V$I32", 2),
        ("m_String_LastIndexOf_2_V$String_V$String_r$V$I32", 2),
        ("m_String_LastIndexOf_3_V$String_V$Char_V$I32_r$V$I32", 3),
        ("m_String_LastIndexOf_3_V$String_V$String_T$StringComparison_r$V$I32", 3),
        ("m_String_StartsWith_2_V$String_V$Char_r$V$Bool", 2),
        ("m_String_StartsWith_2_V$String_V$String_r$V$Bool", 2),
        ("m_String_StartsWith_3_V$String_V$String_T$StringComparison_r$V$Bool", 3),
        ("m_Runtime_StringHashCode_1_V$String_r$V$I32", 1),
        ("m_String_Concat_2_V$String_V$String_r$V$String", 2),
        ("m_String_Concat_3_V$String_V$String_V$String_r$V$String", 3),
        ("m_String_Concat_4_V$String_V$String_V$String_V$String_r$V$String", 4),
        ("m_String_Substring_2_V$String_V$I32_r$V$String", 2),
        ("m_String_Substring_3_V$String_V$I32_V$I32_r$V$String", 3),
    };

    /// <summary>
    /// LIBRARY ROUTINES THAT ALWAYS HAND BACK A STRING MADE FOR THE CALL --
    /// Sys.NewChars and the parts copied in, never an argument returned as it
    /// is -- known fresh in a unit that does not hold their bodies. A name
    /// built with `a + "." + b` to look something up, then dropped, was the
    /// collector's: the unit could not see that Concat made it.
    /// </summary>
    private static readonly string[] AlwaysFresh =
    {
        "m_String_Concat_2_V$String_V$String_r$V$String",
        "m_String_Concat_3_V$String_V$String_V$String_r$V$String",
        "m_String_Concat_4_V$String_V$String_V$String_V$String_r$V$String",
        "m_String_Substring_2_V$String_V$I32_r$V$String",
        "m_String_Substring_3_V$String_V$I32_V$I32_r$V$String",
        "m_String_FromInt_1_V$I64_r$V$String",
    };

    /// <summary>
    /// FUNCTIONS WHOSE FIRST ARGUMENT LEAVES ONLY BY BEING HANDED BACK: a
    /// builder's Append returns the builder, an iterator's GetEnumerator
    /// returns itself. Summarised as escaping it, every StringBuilder the
    /// compiler builds a name in was the collector's. A caller takes the
    /// result for the argument again (Analyse).
    /// </summary>
    [ThreadStatic] private static HashSet<string>? _returnsFirst;
    /// <summary>The functions this run holds bodies for: their own answers stand (ReturnsFirst).</summary>
    [ThreadStatic] private static HashSet<string>? _bodies;

    private static readonly string[] ReturnsFirstKnown =
    {
        "m_StringBuilder_Append_", "m_StringBuilder_AppendLine_", "m_StringBuilder_AppendFormat_", "m_StringBuilder_AppendJoin_",
        "m_StringBuilder_Insert_", "m_StringBuilder_Remove_", "m_StringBuilder_Replace_", "m_StringBuilder_Clear_0_r$T$StringBuilder",
    };

    /// <summary>EitherResult's answer that the result lets the object go, kept so a call's overrides ask once.</summary>
    private static readonly LifetimeCondition NoEither = new();

    /// <summary>How deep a call's result is judged apart for an either-need (EitherResult): two calls, no more.</summary>
    [ThreadStatic] private static int _eitherDepth;

    /// <summary>
    /// What a call's result asks, taken for the object its first argument
    /// was -- as it is where the callee hands that argument back -- or null
    /// where that result would let it go whatever the other units do.
    /// </summary>
    private static LifetimeCondition? EitherResult(Function f, Instr call, Dictionary<string, bool[]> summaries, Needs needs)
    {
        Needs inner = needs.Nested();
        _eitherDepth++;
        try
        {
            Flow result = Analyse(f, new[] { call.Dest! }, summaries, null, needs: inner);
            return result.Escapes ? null : inner.Condition;
        }
        finally { _eitherDepth--; }
    }

    private static bool ReturnsFirst(string callee)
    {
        if (_returnsFirst?.Contains(callee) == true) return true;
        // In a unit that does not hold the library's bodies.
        if (_bodies?.Contains(callee) == true) return false;
        foreach (string known in ReturnsFirstKnown) if (callee.StartsWith(known, StringComparison.Ordinal)) return true;
        return false;
    }

    private void SummariseReturnsFirst(Function f, Dictionary<string, bool[]> summaries)
    {
        if (f.Params.Count == 0 || f.Params[0].Type is not (IrType.I32 or IrType.I64)) return;
        if (!summaries.TryGetValue(f.Name, out bool[]? escapes) || escapes.Length == 0 || !escapes[0]) return;
        Flow returned = Analyse(f, new[] { f.Params[0] }, summaries, null, returnsAny: true);
        if (PromoteTrace is { } pt && f.Name.Contains(pt, StringComparison.Ordinal))
            Console.Error.WriteLine($"returnsfirst {f.Name}: {!returned.Escapes} via {returned.Why}");
        if (returned.Escapes) return;
        (_returnsFirst ??= new(StringComparer.Ordinal)).Add(f.Name);
        // THE ARGUMENT OR A BLOCK MADE HERE (Analyse's join): handed back as
        // the argument only where that block is a copy of the argument's own
        // words (SummariseCopies) -- an iterator's second enumerator, not
        // `return flag ? arg : new Unrelated()`.
        if (returned.JoinedFresh)
        {
            SummariseCopies(f);
            if (_copies?.ContainsKey(f.Name) != true) _returnsFirst.Remove(f.Name);
        }
    }

    /// <summary>
    /// FUNCTIONS THAT KEEP AN ARGUMENT ONLY IN THE BOX THEY HAND BACK: a
    /// List's enumerator through IEnumerable -- the struct that walks the
    /// list, boxed in a block made for it and returned -- and every other
    /// collection's the same way. Summarised as escaping it, every list a
    /// LINQ call or a `foreach` over an interface was handed was the
    /// collector's, and so was every list a worker object held in a field and
    /// walked so. The argument goes nowhere but into the box, at known
    /// offsets; a caller takes the result as frame memory is taken that holds
    /// the object (Analyse's holders): read back out, it is the object, and
    /// the box may go only to calls that keep nothing of it and leave those
    /// offsets clean (their field summaries). Only a box: a struct's copy has
    /// no owned fields, so freeing the box never frees what it holds.
    /// Per function, per parameter, the offsets (null: not so); at the link,
    /// the whole program's answer (LifetimeFacts.Held), a virtual call's
    /// symbol's included.
    /// </summary>
    [ThreadStatic] private static Dictionary<string, long[]?[]>? _held;

    /// <summary>
    /// What a function does to each parameter's fields, as Analyse reads it
    /// when a box holding an object is handed to a call: this run's own
    /// summaries (ParameterFields), or at the link the whole program's.
    /// </summary>
    [ThreadStatic] private static Dictionary<string, FieldSummary?[]>? _fieldsOf;

    private static long[]? Held(string callee, int argument)
        => _held is not null && _held.TryGetValue(callee, out long[]?[]? held) && argument >= 0 && argument < held.Length ? held[argument] : null;

    /// <summary>The descriptors a stamp is looked up in (ExactOverrides): the module's, or the link's.</summary>
    [ThreadStatic] private static Dictionary<string, DataItem>? _stampItems;

    /// <summary>The method a stamped descriptor's table holds at `at` bytes into it (OwnedFieldEscape's closure Invoke); null where none is known.</summary>
    internal static string? StampMethod(string descriptor, long at)
    {
        if (_stampItems is null || !_stampItems.TryGetValue(descriptor, out DataItem? item)) return null;
        foreach (DataReloc reloc in item.Relocs)
            if (reloc.Offset == at && reloc.Addend == 0) return reloc.Symbol;
        return null;
    }

    /// <summary>
    /// The method a virtual call reaches on a receiver stamped
    /// <paramref name="stamp"/>: read from the table the receiver's first word
    /// points at, at a constant slot; null where the call is not that shape.
    /// </summary>
    private static string? StampTarget(Function f, Dictionary<VReg, Instr> defs, Instr call, (string Name, long Offset) stamp)
    {
        if (_stampItems is null || call.Op != Opcode.CallIndirect || call.Operands.Count < 2
            || call.Operands[0] is not RegOperand { Reg: var method } || call.Operands[1] is not RegOperand { Reg: var receiver }
            || !defs.TryGetValue(method, out Instr? slotLoad) || !IrInfo.IsSlotRead(slotLoad) || slotLoad is not { Operands: [RegOperand { Reg: var table }] }
            || !defs.TryGetValue(table, out Instr? header) || header is not { Op: Opcode.Load, Offset: 0, Operands: [RegOperand { Reg: var self }] }
            || !ReferenceEquals(Origin(defs, self), Origin(defs, receiver)) || Origin(defs, self) is null
            || !_stampItems.TryGetValue(stamp.Name, out DataItem? item)) return null;
        long at = stamp.Offset + slotLoad.Offset;
        foreach (DataReloc reloc in item.Relocs)
            if (reloc.Offset == at && reloc.Addend == 0) return reloc.Symbol;
        return null;

        static Instr? Origin(Dictionary<VReg, Instr> defs, VReg r)
        {
            for (int hop = 0; hop < 8 && defs.TryGetValue(r, out Instr? d); hop++)
            {
                if (d.Op is Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 && d.Operands is [RegOperand from]) { r = from.Reg; continue; }
                return d;
            }
            return null;
        }
    }

    /// <summary>
    /// Which parameters `f` keeps only in the box it returns: escaping by its
    /// summary, and kept by nothing once returning a block made here, stamped
    /// a box, that holds it -- with the offsets it is held at. As a condition
    /// on other units, the same with what they must keep nothing of
    /// (_heldHints).
    /// </summary>
    private void SummariseHeld(Function f, Dictionary<string, bool[]> summaries)
    {
        if (f.Async is not null || !summaries.TryGetValue(f.Name, out bool[]? escapes)) return;
        long[]?[]? held = null;
        Stamp[]?[]? stamps = null;
        LifetimeHeld?[]? hints = null;
        // One stamp for every box any parameter is held in, or none.
        (string Name, long Offset)? stamp = null;
        bool stamped = true;
        for (int p = 0; p < f.Params.Count && p < escapes.Length; p++)
        {
            if (!escapes[p] || f.Params[p].Type is not (IrType.I32 or IrType.I64)) continue;
            Needs? needs = _hinting ? new(this) : null;
            Flow flow = Analyse(f, new[] { f.Params[p] }, summaries, null, needs: needs, returnsHolder: true);
            if (PromoteTrace is { } pt && f.Name.Contains(pt, StringComparison.Ordinal))
                Console.Error.WriteLine($"held {f.Name}:{p} escapes={flow.Escapes} via {flow.Why} at [{string.Join(",", flow.HeldReturned?.Order() ?? Enumerable.Empty<long>())}] roots={flow.HeldRoots?.Count} ownsNothing={flow.HeldOwnsNothing} condition={(needs is null ? "none" : needs.Condition.IsTrue ? "true" : "conditional")}");
            if (flow.Escapes || flow.HeldReturned is not { Count: > 0 } offsets || flow.HeldRoots is null || !flow.HeldOwnsNothing) continue;
            long[] at = offsets.Order().ToArray();
            if (needs is null || needs.Condition.IsTrue)
            {
                (held ??= new long[]?[f.Params.Count])[p] = at;
                (stamps ??= new Stamp[]?[f.Params.Count])[p] = flow.HeldStamps;
            }
            if (needs is not null) (hints ??= new LifetimeHeld?[f.Params.Count])[p] = new LifetimeHeld(needs.Condition, at);
        }
        if (held is not null) (_held ??= new(StringComparer.Ordinal))[f.Name] = held;
        if (stamps is not null) (_heldStamps ??= new(StringComparer.Ordinal))[f.Name] = stamps;
        if (hints is not null) _heldHints[f.Name] = hints;
    }

    /// <summary>
    /// What the block a Held function hands back is, per parameter, where
    /// every way it is made says: the descriptors stamped into it. A virtual
    /// call on that block reaches only those types' methods (Analyse's
    /// TypedTargets); null where one way is not known.
    /// </summary>
    [ThreadStatic] private static Dictionary<string, Stamp[]?[]>? _heldStamps;

    private static Stamp[]? HeldStamps(string callee, int argument)
        => _heldStamps is not null && _heldStamps.TryGetValue(callee, out Stamp[]?[]? all) && argument >= 0 && argument < all.Length ? all[argument] : null;

    /// <summary>A descriptor stamped into a block's first word, and where in it the methods begin (the stamp's offset).</summary>
    internal readonly record struct Stamp(string Descriptor, long Base);

    /// <summary>
    /// Every read-only item of this unit, its descriptors whole (a shadow of
    /// another unit's class lists only some of its methods, and is not
    /// here): where a call on an object of a known type finds its method,
    /// and what the tests of its type read (DeadUnder).
    /// </summary>
    [ThreadStatic] private static Dictionary<string, DataItem>? _typeItems;

    /// <summary>This unit's descriptors of other units' classes (Module.ShadowData), for what their flags say (FieldsOwnNothing).</summary>
    [ThreadStatic] private static Dictionary<string, DataItem>? _shadowItems;

    /// <summary>
    /// FUNCTIONS THAT HAND BACK THEIR FIRST ARGUMENT OR A COPY OF ITS WORDS:
    /// an iterator's GetEnumerator, the machine itself the first time and a
    /// new machine with the same arguments after. Whatever the argument holds
    /// at an offset, what comes back holds there too, and the argument goes
    /// nowhere else; the copy is stamped a type that owns no field. A caller
    /// holding an object in the argument holds it in the result (Analyse's
    /// HolderCall).
    /// </summary>
    [ThreadStatic] private static Dictionary<string, Stamp[]>? _copies;

    /// <summary>
    /// What a copying function does to its first argument's fields, as
    /// SummariseCopies found it: its words read into the copy, at the same
    /// places, or compared; nothing but numbers and null stored into it.
    /// Read where the callers follow what comes back as the argument's own
    /// words (FieldUses' throughCopies, Analyse's HolderCall).
    /// </summary>
    private readonly Dictionary<string, FieldSummary> _copyFields = new(StringComparer.Ordinal);

    /// <summary>
    /// The functions a call reaches: a direct call's callee; a virtual call
    /// on the object itself (one of `addresses`, at its base) whose types are
    /// known, each type's method at the slot it reads -- none for a type
    /// that has none there, which the call never reaches with that object;
    /// otherwise every override (IndirectTargets), or null where not known.
    /// </summary>
    private static string[]? CallTargets(Defs defs, Instr call, Dictionary<VReg, long> addresses, Stamp[]? kinds)
    {
        if (call.Op == Opcode.Call) return call.Callee is null ? null : new[] { call.Callee };
        if (call.Op != Opcode.CallIndirect) return null;
        if (kinds is { Length: > 0 } && _typeItems is not null && call.Operands.Count >= 2
            && call.Operands[1] is RegOperand { Reg: var self } && addresses.TryGetValue(self, out long at) && at == 0
            && call.Operands[0] is RegOperand { Reg: var method } && defs.IsSingle(method)
            && defs.Definition(method) is { Operands: [RegOperand { Reg: var table }] } slot && IrInfo.IsSlotRead(slot) && defs.IsSingle(table)
            && defs.Definition(table) is { Op: Opcode.Load, Offset: 0, Operands: [RegOperand { Reg: var from }] }
            && addresses.TryGetValue(from, out long fromAt) && fromAt == 0
            && TypedSlot(kinds, slot.Offset) is { } typed)
            return typed;
        return _indirect is not null && _indirect.TryGetValue(call, out string[]? targets) ? targets : null;
    }

    /// <summary>
    /// The methods objects of these types have at a slot: each descriptor's
    /// relocation there. A descriptor with none there is a type whose objects
    /// never take the call. Null when a descriptor is not this run's to read.
    /// </summary>
    private static string[]? TypedSlot(Stamp[] kinds, long slot)
    {
        if (_typeItems is null) return null;
        List<string> found = new();
        foreach (Stamp t in kinds)
        {
            if (!_typeItems.TryGetValue(t.Descriptor, out DataItem? item)) return null;
            long at = t.Base + slot;
            foreach (DataReloc r in item.Relocs)
                if (r.Offset == at && r.Addend == 0) { if (!found.Contains(r.Symbol)) found.Add(r.Symbol); break; }
        }
        return found.ToArray();
    }

    /// <summary>
    /// What a function does to the fields of its parameter `p` when that is an
    /// object of these types (FieldUses with kinds): the virtual calls on it
    /// each type's own method. Asked by a caller that knows what it hands
    /// over -- an iterator's machine to List's constructor, which walks it
    /// through IEnumerable. Null where the body is not here, the parameter
    /// escapes, or the question is already being asked further up.
    /// </summary>
    private FieldSummary? TypedFields(string callee, int p, Stamp[] kinds)
    {
        if (_summaries is null || _byName is null || !_byName.TryGetValue(callee, out Function? g) || p >= g.Params.Count
            || g.Async is not null && !IteratorBody(g)) return null;
        if (!_summaries.TryGetValue(callee, out bool[]? escapes) || p >= escapes.Length || escapes[p]) return null;
        string key = callee + "#" + p + "#" + string.Join(",", kinds.Select(k => k.Descriptor + "+" + k.Base).Order(StringComparer.Ordinal));
        if (_typedFields.TryGetValue(key, out FieldSummary? known)) return known;
        if (_typedDepth >= 4) return null;
        _typedFields[key] = null;           // in progress: a cautious answer
        _typedDepth++;
        try { return _typedFields[key] = FieldUses(g, new[] { g.Params[p] }, _summaries, null, null, kinds: kinds); }
        finally { _typedDepth--; }
    }

    private readonly Dictionary<string, FieldSummary?> _typedFields = new(StringComparer.Ordinal);
    private int _typedDepth;
    private Dictionary<string, Function>? _byName;

    /// <summary>The run's TypedFields, for Analyse, which is static.</summary>
    [ThreadStatic] private static Func<string, int, Stamp[], FieldSummary?>? _typedFieldsOf;

    /// <summary>
    /// Whether a typed answer (_typedFieldsOf) that follows every use of
    /// the argument also says it is kept by nothing: the link's (LinkTyped),
    /// which reads the callee's body whatever its summary says. A unit's own
    /// TypedFields answers only for a parameter that stays already.
    /// </summary>
    [ThreadStatic] private static bool _typedKeeps;

    /// <summary>The link's bodies of what a function calls (RunAtLink's callees), and the unit's own functions, which LinkTyped leaves to the unit's run.</summary>
    private Func<string, Function?>? _linkCallees;
    private HashSet<string>? _linkOwn;
    private Dictionary<string, bool[]>? _linkSummaries;

    /// <summary>
    /// ANOTHER UNIT'S FUNCTION READ AT THE LINK FOR THE TYPES OF WHAT IT IS
    /// HANDED: its body, brought in to be read (IrLinkOptimizer's read
    /// imports), asked what it does to parameter `p` when that is an object
    /// of these types -- the virtual calls on it, and on the copies of its
    /// words it is handed back (Copies), each type's own method; the tests
    /// of a type it is not, answered (DeadUnder). Null unless every use of
    /// the parameter is followed: then it is kept nowhere, and the summary
    /// says what becomes of its words. Sum, handed Select's iterator, walks
    /// it through IEnumerable and keeps neither it nor its source.
    /// </summary>
    private FieldSummary? LinkTyped(string callee, int p, Stamp[] kinds)
    {
        if (_linkCallees is null || _linkSummaries is null || _linkOwn is null || kinds.Length == 0 || _linkOwn.Contains(callee)) return null;
        string key = "link#" + callee + "#" + p + "#" + string.Join(",", kinds.Select(k => k.Descriptor + "+" + k.Base).Order(StringComparer.Ordinal));
        if (_typedFields.TryGetValue(key, out FieldSummary? known)) return known;
        _typedFields[key] = null;
        Function? g = _linkCallees(callee);
        if (g is null || p >= g.Params.Count || g.Async is not null || g.Params[p].Type is not (IrType.I32 or IrType.I64)) return null;
        FieldSummary fields = FieldUses(g, new[] { g.Params[p] }, _linkSummaries, null, null, kinds: kinds);
        if (PromoteTrace is { } pt && callee.Contains(pt, StringComparison.Ordinal) || FieldTrace is { } ft && callee.Contains(ft, StringComparison.Ordinal))
            Console.Error.WriteLine($"link typed {callee}:{p} as {string.Join(",", kinds.Select(k => k.Descriptor))}: {(fields.Opaque ? "opaque " + fields.Why : "dirty " + string.Join(",", fields.Dirty.Order()))}");
        return _typedFields[key] = fields.Opaque ? null : fields;
    }

    /// <summary>What a copying function's copies are stamped (Copies), or null where it is not one.</summary>
    private static Stamp[]? Copies(string callee) => _copies is not null && _copies.TryGetValue(callee, out Stamp[]? stamps) ? stamps : null;

    private void SummariseCopies(Function f)
    {
        if (f.Async is not null || f.Params.Count == 0 || !ReturnsFirst(f.Name)) return;
        RegisterWrites writes = new(f);
        void Refused(int where, Instr? at = null)
        {
            if (PromoteTrace is { } pt && f.Name.Contains(pt, StringComparison.Ordinal)) Console.Error.WriteLine($"copies {f.Name} refused at check {where}: {at}");
        }
        // The argument and its copies; the blocks made here and theirs.
        HashSet<VReg> self = new() { f.Params[0] };
        HashSet<VReg> made = new();
        HashSet<VReg> addresses = new();
        List<Stamp> stamps = new();
        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                {
                    if (i.Dest is null || !writes.TryGetValue(i.Dest, out WriteList ws) || ws.Count != 1) continue;
                    if (i.Op == Opcode.Call && i.Callee is Allocator or ObjectAllocator)
                    {
                        // A machine, or AN OBJECT OF A CLASS (ClassMadeHere): an
                        // iterator class's copy, whose fields are written below
                        // with the argument's own words only -- no object made
                        // for them, so none is a field that owns what it holds.
                        if (StampOf(f, i.Dest) is Stamp stamp && stamp.Base == Target.Current.DescriptorBytes
                            && (OwnsNoField(stamp.Descriptor) || ClassMadeHere(f, i.Dest)) && made.Add(i.Dest))
                        {
                            grew = true;
                            if (!stamps.Contains(stamp)) stamps.Add(stamp);
                        }
                        continue;
                    }
                    if (i.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32) || i.Operands is not [RegOperand { Reg: var from }]) continue;
                    if (self.Contains(from) && self.Add(i.Dest)) grew = true;
                    if (made.Contains(from) && made.Add(i.Dest)) grew = true;
                }
        }
        // THE ARGUMENT OR ITS COPY, joined on the way to the return: a
        // variable every write of which is a copy of one or the other (a
        // class's `return this;` and `return new X(this);`, one result).
        HashSet<VReg> joined = new();
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
                if (i.Dest is { } d && !self.Contains(d) && !made.Contains(d) && !joined.Contains(d) && !f.Params.Contains(d)
                    && writes.TryGetValue(d, out WriteList ws) && ws.Count > 1)
                {
                    bool only = true;
                    foreach (Instr w in ws)
                        if (w is not { Op: Opcode.Copy, Operands: [RegOperand { Reg: var from }] } || !self.Contains(from) && !made.Contains(from)) { only = false; break; }
                    if (only) joined.Add(d);
                }
        // A word of the argument, by the register it is loaded into.
        Dictionary<VReg, Instr> loaded = new();
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
                if (i.Op == Opcode.Load && i.Dest is not null && i.Operands is [RegOperand { Reg: var from }] && self.Contains(from)
                    && writes.TryGetValue(i.Dest, out WriteList ws) && ws.Count == 1)
                    loaded[i.Dest] = i;
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
            {
                if (i.Op == Opcode.Ret)
                {
                    if (i.Operands is not [RegOperand { Reg: var back }] || !self.Contains(back) && !made.Contains(back) && !joined.Contains(back)) { Refused(1); return; }
                    continue;
                }
                if (i.Op == Opcode.Copy && i.Dest is { } joining && joined.Contains(joining)) continue;
                bool touchesMade = false, touchesLoaded = false;
                foreach (Operand o in i.Operands)
                    if (o is RegOperand { Reg: var r })
                    {
                        touchesMade |= made.Contains(r) || addresses.Contains(r);
                        touchesLoaded |= loaded.ContainsKey(r);
                    }
                if (!touchesMade && !touchesLoaded) continue;
                if (i.Dest is not null && made.Contains(i.Dest)) continue;
                switch (i.Op)
                {
                    // A word stored into the copy: the descriptor, a number, or
                    // the argument's own word at the same place and width.
                    case Opcode.Store when i.Operands.Count == 2 && i.Operands[0] is RegOperand { Reg: var into } && made.Contains(into):
                        if (i.Operands[1] is SymOperand or ImmOperand) continue;
                        if (i.Operands[1] is RegOperand { Reg: var v } && loaded.TryGetValue(v, out Instr? load)
                            && load.Offset == i.Offset && load.Size == i.Size) continue;
                        { Refused(2, i); return; }
                    // The copy's field address, for its card mark only.
                    case Opcode.Add when i.Dest is not null && i.Operands is [RegOperand { Reg: var from }, ImmOperand] && made.Contains(from):
                        addresses.Add(i.Dest);
                        continue;
                    case Opcode.Call when IsCollectorNote(i.Callee) && !touchesLoaded:
                        continue;
                    // The card mark of a word stored into the copy (an inlined
                    // constructor's field store, the address the copy's own):
                    // it is told the word, and keeps nothing.
                    case Opcode.Call when i.Callee == Barrier && i.Operands is [RegOperand { Reg: var at }, _] && addresses.Contains(at):
                        continue;
                    // A number of the argument compared, the state tested.
                    case var _ when IrInfo.IsIntCompare(i.Op) && !touchesMade:
                        continue;
                    default:
                        { Refused(3, i); return; }
                }
            }
        // Each field address made only for a card mark.
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
                if (i.Op != Opcode.Call || !IsCollectorNote(i.Callee))
                    foreach (Operand o in i.Operands)
                        if (o is RegOperand { Reg: var r } && addresses.Contains(r)) { Refused(4); return; }
        // THE ARGUMENT ITSELF: read at its words, compared, written with
        // numbers and null (the state), handed back -- nothing else. What
        // it does to the argument's fields, then: the words a number is
        // written over are dirty, and none is let go.
        FieldSummary fields = new();
        int word = IrTypes.Word.Bytes();
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
            {
                bool usesSelf = false;
                foreach (Operand o in i.Operands) if (o is RegOperand { Reg: var r } && self.Contains(r)) { usesSelf = true; break; }
                if (!usesSelf || i.Dest is not null && self.Contains(i.Dest)) continue;
                switch (i.Op)
                {
                    case Opcode.Load when i.Operands is [RegOperand] && i.Dest is not null && loaded.ContainsKey(i.Dest):
                    case Opcode.Ret:
                    case Opcode.Copy when i.Dest is not null && joined.Contains(i.Dest):
                        continue;
                    case Opcode.Store when i.Operands.Count == 2 && i.Operands[0] is RegOperand { Reg: var into } && self.Contains(into)
                        && i.Operands[1] is ImmOperand or SymOperand:
                        if (i.Operands[1] is ImmOperand { Value: 0 }) continue;
                        for (long o = i.Offset - ((i.Offset % word) + word) % word; o < i.Offset + i.Size; o += word) fields.Dirty.Add(o);
                        continue;
                    case var _ when IrInfo.IsIntCompare(i.Op) || i.Op == Opcode.Branch:
                        continue;
                    default:
                        { Refused(5, i); return; }
                }
            }
        if (PromoteTrace is { } pt && f.Name.Contains(pt, StringComparison.Ordinal)) Console.Error.WriteLine($"copies {f.Name} dirty [{string.Join(",", fields.Dirty.Order())}]");
        (_copies ??= new(StringComparer.Ordinal))[f.Name] = stamps.ToArray();
        _copyFields[f.Name] = fields;
    }

    /// <summary>
    /// Whether the block `made` makes is stamped, where it is made, with a
    /// type that owns none of its fields: a box (`b_...`), a struct's copy;
    /// or an iterator's machine (`t_Iter$...`), whose every word lowering
    /// writes untagged -- the receiver, the arguments, the state -- so no
    /// owned-field rule ever takes one (OwnedFields reads tagged fields
    /// only), and nothing derives from the class. Freeing either gives back
    /// the block alone, never what it holds.
    /// </summary>
    private static bool StampedBox(Function f, VReg made) => OwnsNoField(StampOf(f, made)?.Descriptor);

    /// <summary>
    /// Whether a class's descriptor says its fields own nothing (lowering's
    /// TypeFlagFieldsOwnNothing, in its flags word): read from the descriptor
    /// this run holds (the link's, with every unit's real descriptor), this
    /// unit's own, or this unit's shadow of another unit's class.
    /// </summary>
    private static bool FieldsOwnNothing(string descriptor)
    {
        // This run's descriptors, then this unit's own, then its shadows of
        // other units' classes (Lowering.ShadowDescriptor): the first that has it.
        DataItem? item = null;
        if (_stampItems?.TryGetValue(descriptor, out item) != true && _typeItems?.TryGetValue(descriptor, out item) != true
            && _shadowItems?.TryGetValue(descriptor, out item) != true) return false;
        int at = Corsac.Lang.Ir.DescriptorLayout.HeaderWordOffset(Corsac.Lang.Ir.DescriptorLayout.Flags);   // Lowering's DescFlags word, 32 bits
        if (item.Bytes.Length < at + 4) return false;
        long flags = BitConverter.ToInt32(item.Bytes, at);
        return (flags & Corsac.Lang.Lower.Lowering.TypeFlagFieldsOwnNothing) != 0;
    }

    /// <summary>
    /// Whether the block `made` makes is an object of a class, allocated and
    /// stamped here with its own descriptor (`t_...`, at the methods' base):
    /// its type exactly known, no shared copy's (StampOf), so no subclass's
    /// fields come with it -- and A CLASS WHOSE FIELDS OWN NOTHING: no store
    /// into it here names its field (Instr.Field), which lowering leaves off
    /// only for a class that says so or may be copied by bytes
    /// (Lowering.CopiedChain). A tagged field may be found, over the whole
    /// program, to own what it holds (OwnedFields, the link's
    /// OwnedFieldSolver: a parameter's store is fresh where every caller
    /// hands a fresh object), and freeing the block would then free the
    /// parameter its caller frees too.
    /// </summary>
    private static bool ClassMadeHere(Function f, VReg made)
    {
        if (StampOf(f, made) is not Stamp stamp || stamp.Base != Target.Current.DescriptorBytes
            || !stamp.Descriptor.StartsWith("t_", StringComparison.Ordinal) || !FieldsOwnNothing(stamp.Descriptor)) return false;
        RegisterWrites writes = AnalysisCache.WritesOf(f);
        WriteList ws = writes.TryGetValue(made, out WriteList found) ? found : default;
        if (ws.Count != 1 || ws[0] is not { Op: Opcode.Call, Callee: Allocator or ObjectAllocator }) return false;
        // The block and the addresses into it: its copies, and constants added.
        HashSet<VReg> into = new() { made };
        for (bool grew = true; grew;)
        {
            grew = false;
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                    if (i.Dest is { } d && !into.Contains(d) && writes.TryGetValue(d, out WriteList dw) && dw.Count == 1
                        && (i.Op is Opcode.Copy && i.Operands is [RegOperand { Reg: var from }] && into.Contains(from)
                            || i.Op is Opcode.Add && i.Operands is [RegOperand { Reg: var bas }, ImmOperand] && into.Contains(bas)))
                    { into.Add(d); grew = true; }
        }
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
                if (i.Op == Opcode.Store && i.Field is not null && i.Operands.Count >= 1 && i.Operands[0] is RegOperand { Reg: var at } && into.Contains(at))
                    return false;
        return true;
    }

    /// <summary>The descriptor stored into the first word of the block `made` makes, where it is made; null for none, or for two different.</summary>
    private static Stamp? StampOf(Function f, VReg made)
        => StampIndex(f).TryGetValue(made, out Stamp? stamp) ? stamp : null;

    /// <summary>
    /// EVERY ALLOCATION'S STAMP IN ONE WALK: each header store of a descriptor
    /// counted for the register it stores into and for every register that
    /// register is a copy of -- StampOf's answer, null where two stores
    /// disagree. Asked once per question before, it walked the function for
    /// every allocation and walked it again for every store: 5% of a native
    /// self-compile. A stamp is written by lowering and never again, so the
    /// index holds until the function grows (inlining brings its callee's).
    /// </summary>
    private static Dictionary<VReg, Stamp?> StampIndex(Function f)
    {
        int count = 0;
        foreach (Block b in f.Blocks) count += b.Instrs.Count;
        if (f.AnalysisIndex is { Index: Dictionary<VReg, Stamp?> index } kept && kept.Instructions == count) return index;
        Dictionary<VReg, List<VReg>> copiedFrom = new();
        foreach (Block b in f.Blocks)
            foreach (Instr d in b.Instrs)
                if (d.Dest is { } dest && d.Op is Opcode.Copy or Opcode.Trunc64 && d.Operands.Count == 1 && d.Operands[0] is RegOperand { Reg: var from })
                {
                    if (!copiedFrom.TryGetValue(dest, out List<VReg>? sources)) copiedFrom[dest] = sources = new List<VReg>(1);
                    sources.Add(from);
                }
        Dictionary<VReg, Stamp?> made = new();
        void Note(VReg r, Stamp stamp)
        {
            if (!made.TryGetValue(r, out Stamp? had)) made[r] = stamp;
            else if (had is { } h && h != stamp) made[r] = null;
        }
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
                // NOT A SHARED COPY'S HEADER (Builder.StoreDescribed): what it
                // names is the copy's own descriptor, and the object is of the
                // instantiation read at run time -- `o is Holder<string>` was
                // folded false on the copy's own type, and a store of it into a
                // static judged a store of something else.
                if (i.Op == Opcode.Store && i.Offset == 0 && i.Operands.Count == 2 && i.Operands[1] is SymOperand { Name: var t, Offset: var at }
                    && IsDescriptor(t) && i.Operands[0] is RegOperand { Reg: var into })
                {
                    Stamp stamp = new(t, at);
                    Note(into, stamp);
                    if (copiedFrom.TryGetValue(into, out List<VReg>? sources))
                        foreach (VReg source in sources) if (source != into) Note(source, stamp);
                }
        f.AnalysisIndex = new KeptIndex(count, made);
        return made;
    }

    /// <summary>An iterator's MoveNext: a body run a step at a time in its machine (Lowering.Iterator), not an async method's.</summary>
    internal static bool IteratorBody(Function f) => f.Async is { Kind: CoroutineKind.Iterator };

    /// <summary>A descriptor whose objects own no field: a box's, or a compiler-made iterator's (StampedBox).</summary>
    private static bool OwnsNoField(string? descriptor)
        => descriptor is not null && (descriptor.StartsWith("b_", StringComparison.Ordinal) || IteratorMachine(descriptor)
            // AN ARRAY'S WALKER (Lowering.ArrayWalker), the enumerator an
            // array hands out as a sequence: the compiler's own, its words
            // written untagged as an iterator's.
            || descriptor.StartsWith("t_ArrayEnumerator$0024", StringComparison.Ordinal));

    /// <summary>
    /// An iterator machine's descriptor: `Iter$` and the method's identity
    /// (ClosureIdentity, 64 hex digits), escaped as type keys are. Not a
    /// class of the program's own called Iter&lt;T&gt;, whose key has the
    /// type arguments there.
    /// </summary>
    private static bool IteratorMachine(string descriptor)
    {
        const string prefix = "t_Iter$0024";
        if (descriptor.Length != prefix.Length + 64 || !descriptor.StartsWith(prefix, StringComparison.Ordinal)) return false;
        for (int k = prefix.Length; k < descriptor.Length; k++)
            if (!char.IsAsciiHexDigitUpper(descriptor[k]) && !char.IsAsciiDigit(descriptor[k])) return false;
        return true;
    }

    internal static void SeedKnown(Dictionary<string, bool[]> summaries)
    {
        foreach ((string name, int count) in KeepsNothing) summaries.TryAdd(name, new bool[count]);
    }

    /// <summary>Whether `name` is one of the routines known to keep nothing it is handed (KeepsNothing).</summary>
    internal static bool KnownToKeepNothing(string name)
    {
        foreach ((string known, int _) in KeepsNothing) if (known == name) return true;
        return false;
    }

    private void InvokeOnly(Function f, Dictionary<string, bool[]> summaries)
    {
        if (!summaries.TryGetValue(f.Name, out bool[]? escapes) || !escapes.Any(e => e)) return;
        bool any = false;
        foreach (Block b in f.Blocks) foreach (Instr i in b.Instrs) if (i.Field == Instr.DelegateInvoke) { any = true; break; }
        if (!any) return;
        _invokeOnly ??= new(StringComparer.Ordinal);
        bool[] only = new bool[f.Params.Count];
        for (int p = 0; p < f.Params.Count && p < escapes.Length; p++)
            if (escapes[p]) only[p] = !Analyse(f, new[] { f.Params[p] }, summaries, null, invokeReceiverStays: true).Escapes;
        _invokeOnly[f.Name] = only;
    }

    /// <summary>Whether `made` is a closure the compiler wrote: its vtable is a Lambda class's.</summary>
    private static bool IsClosure(Function f, Instr made) => ClosureStamp(f, made) is not null;

    /// <summary>
    /// The table a closure the compiler wrote is stamped with -- its Lambda
    /// class's descriptor and the offset its table begins at -- when every
    /// stamp of it names the same one; null for anything else.
    /// </summary>
    private static (string Name, long Offset)? ClosureStamp(Function f, Instr made)
    {
        if (made.Dest is null) return null;
        HashSet<VReg> same = new() { made.Dest };
        (string Name, long Offset)? found = null;
        // ONE WALK, IN ORDER, OF THE BLOCKS THAT READ WHAT IT HAS FOUND
        // (BlockReaders), in a large function: a copy of one found is found
        // from there on, as the walk of the whole function finds it, and a
        // block that reads it after the walk has passed is passed as before.
        // Walked whole, twice for every allocation, it was a tenth of 1321's
        // lifetime pass.
        BlockReaders? index = AnalysisCache.ReadersOf(f);
        ulong[]? bearing = index?.NewSet();
        if (index is not null)
        {
            BlockReaders.Mark(bearing!, index.Odd);
            BlockReaders.Mark(bearing!, index.Readers(made.Dest));
        }
        int blockCount = index?.Blocks.Length ?? f.Blocks.Count;
        for (int place = index is null ? 0 : index.Next(bearing!, 0); place >= 0 && place < blockCount;
             place = index is null ? place + 1 : index.Next(bearing!, place + 1))
            foreach (Instr i in (index is null ? f.Blocks[place] : index.Blocks[place]).Instrs)
            {
                if (i.Dest is not null && i.Op is Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 && i.Operands[0] is RegOperand r && same.Contains(r.Reg))
                {
                    same.Add(i.Dest);
                    if (index is not null) BlockReaders.Mark(bearing!, index.Readers(i.Dest));
                }
                if (i.Op == Opcode.Store && i.Offset == 0 && i.Operands.Count >= 2 && i.Operands[0] is RegOperand bas && same.Contains(bas.Reg)
                    && i.Operands[1] is SymOperand vt && vt.Name.StartsWith("t_", StringComparison.Ordinal) && vt.Name.Contains("Lambda$", StringComparison.Ordinal))
                {
                    if (found is { } known && (known.Name != vt.Name || known.Offset != vt.Offset)) return null;
                    found = (vt.Name, vt.Offset);
                }
            }
        return found;
    }

    /// <summary>The blocks of a large function listed (BlockReaders), in order, each once, with those that read what has no number.</summary>
    internal static IEnumerable<Block> Listed(BlockReaders index, IEnumerable<int>? blocks, params IEnumerable<int>?[] more)
    {
        ulong[] set = index.NewSet();
        BlockReaders.Mark(set, index.Odd);
        if (blocks is not null) foreach (int k in blocks) set[k >> 6] |= 1UL << k;
        foreach (IEnumerable<int>? other in more) if (other is not null) foreach (int k in other) set[k >> 6] |= 1UL << k;
        for (int k = index.Next(set, 0); k >= 0; k = index.Next(set, k + 1)) yield return index.Blocks[k];
    }

    // The routines that write no field (described above KeepsNothing), and
    // THE STORE CHECK'S TYPE TEST (Runtime.DescribedAs) where the check is
    // inlined: it and all it calls (BoxedFace, VariantFits) read type
    // descriptors and write nothing at all. Taken for a call that might write
    // anything, it stood between Grow's read of a List's array of references
    // and its store of the bigger one, the List's own free of the old array
    // was no self-replacing free (EscapeSelfFrees), and the field was refused.
    internal static bool NeverWritesFields(string callee) =>
        IsAllocator(callee) || callee == "m_Runtime_ArrayStoreCheck_2_V$NUInt_V$NUInt_r$V$Void" || callee == ArrayStoreRefused || callee == DescribedAs
        || callee == ArrayCopyCheck || callee == ArrayCopyRefused;

    /// <summary>Runtime.ArrayStoreRefused(array, value): an array store check's refusal, kept out of line.</summary>
    internal const string ArrayStoreRefused = "m_Runtime_ArrayStoreRefused_2_V$NUInt_V$NUInt_r$V$Void";

    /// <summary>Runtime.ArrayCopyCheck(array, value) and its refusal: CopyTo's check of an element copied into an array (Lowering.ArrayFaces).</summary>
    internal const string ArrayCopyCheck = "m_Runtime_ArrayCopyCheck_2_V$NUInt_V$NUInt_r$V$Void", ArrayCopyRefused = "m_Runtime_ArrayCopyRefused_2_V$NUInt_V$NUInt_r$V$Void";

    /// <summary>Runtime.DescribedAs(desc, want): whether a type is another or derives from it, read from their descriptors.</summary>
    internal const string DescribedAs = "m_Runtime_DescribedAs_2_V$NUInt_V$NUInt_r$V$Bool";

    private enum SourceKind { Null, Static, Parameter, Fresh, Unknown }
    private readonly record struct Source(SourceKind Kind, int Index, Instr? Made);

    /// <summary>An object's descriptor: a class's (t_), an array's or a string's (q_), a boxed primitive's (v_) or struct's (b_).</summary>
    internal static bool IsDescriptor(string name) => name.Length > 2 && name[1] == '_' && name[0] is 't' or 'q' or 'v' or 'b';

    /// <summary>
    /// THE OWNERS OF THE FIELDS AN OBJECT OF THIS TYPE HOLDS, as field keys
    /// name them: its ancestry, and the shared copy each class of it stands
    /// on (DataItem.SharedCopies) -- a Box&lt;string&gt;'s Items is keyed by
    /// Box&lt;__canon&gt; (Lowering.FieldKey), whose descriptor its ancestry
    /// never names. Only what shares a copy: Box&lt;int&gt; has a layout of its
    /// own and keys its fields by itself. For the owned-field maps and what
    /// must agree with them; a call's targets go by Ancestry alone.
    /// </summary>
    private static HashSet<string> FieldOwners(Dictionary<string, DataItem> items, string type)
    {
        HashSet<string> found = Ancestry(items, type);
        List<string>? copies = null;
        foreach (string t in found)
            if (items.TryGetValue(t, out DataItem? d) && d.SharedCopies is { } shared) (copies ??= new()).AddRange(shared);
        if (copies is not null) found.UnionWith(copies);
        return found;
    }

    internal static HashSet<string> Ancestry(Dictionary<string, DataItem> items, string type)
    {
        // Its inline display's entries (DescriptorLayout), and what its deep
        // display and its interface list name.
        int deepAt = Corsac.Lang.Ir.DescriptorLayout.HeaderWordOffset(Corsac.Lang.Ir.DescriptorLayout.DeepDisplay), interfacesAt = Corsac.Lang.Ir.DescriptorLayout.HeaderWordOffset(Corsac.Lang.Ir.DescriptorLayout.Interfaces);
        int inlineEnd = Corsac.Lang.Ir.DescriptorLayout.InlineDisplay * Corsac.Lang.Ir.DescriptorLayout.WordBytes;
        HashSet<string> found = new(StringComparer.Ordinal) { type };
        Stack<string> pending = new();
        pending.Push(type);
        void Up(string symbol)
        {
            if ((symbol.StartsWith("t_", StringComparison.Ordinal) || symbol.StartsWith("i_", StringComparison.Ordinal)) && found.Add(symbol))
                pending.Push(symbol);
        }
        while (pending.Count > 0)
        {
            string at = pending.Pop();
            if (!items.TryGetValue(at, out DataItem? t)) continue;
            foreach (DataReloc r in t.Relocs)
            {
                if (t.Descriptor && r.Offset >= 0 && r.Offset < inlineEnd) Up(r.Symbol);
                else if ((r.Offset == deepAt || r.Offset == interfacesAt) && items.TryGetValue(r.Symbol, out DataItem? table))
                    foreach (DataReloc up in table.Relocs) Up(up.Symbol);
            }
        }
        return found;
    }

    /// <summary>The run's parameter summaries, for the allocation report only.</summary>
    private Dictionary<string, bool[]>? _summaries;

    /// <summary>Allocations that live until the program ends (PermanentStatics): never garbage, so no collector's.</summary>
    private readonly HashSet<Instr> _permanent = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// A STATIC FIELD SET ONLY BY A STATIC INITIALISER holds what it is given
    /// until the program ends -- C#'s `static readonly`, and any static nothing
    /// else assigns. An allocation a static initialiser makes once (not in a
    /// loop) and stores into such a field is therefore never garbage: it needs
    /// no collector and is never freed. Judged over the whole program only,
    /// since another unit could assign the field; the object may be read and
    /// handed anywhere, which changes nothing, since it is never freed.
    /// </summary>
    private void PermanentStatics(Module m)
    {
        if (m.PreserveExports || m.Entry is null) return;
        static bool IsStaticInit(Function f) => IsStaticInitialiser(f.Name);
        Dictionary<string, bool> onlyInitialisers = new(StringComparer.Ordinal);
        foreach (Function f in m.Functions)
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                    if (i.Op == Opcode.Store && i.Operands.Count >= 2 && i.Operands[0] is SymOperand { Name: var field } && field.StartsWith("s_", StringComparison.Ordinal))
                        onlyInitialisers[field] = (!onlyInitialisers.TryGetValue(field, out bool was) || was) && IsStaticInit(f);
        foreach (Function f in m.Functions)
        {
            if (!IsStaticInit(f)) continue;
            HashSet<Block>? repeating = null;
            Dictionary<VReg, Instr> made = new();
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                    if (i.Op == Opcode.Call && IsAllocator(i.Callee) && i.Dest is not null) made[i.Dest] = i;
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                {
                    if (i.Op != Opcode.Store || i.Operands.Count < 2 || i.Operands[0] is not SymOperand { Name: var field }
                        || !onlyInitialisers.TryGetValue(field, out bool only) || !only
                        || i.Operands[1] is not RegOperand { Reg: var value } || !made.TryGetValue(value, out Instr? alloc)) continue;
                    repeating ??= Repeating(f);
                    if (repeating.Contains(BlockOf(f, alloc))) continue;
                    _permanent.Add(alloc);
                }
        }

        static Block BlockOf(Function f, Instr i) => f.Blocks.First(b => b.Instrs.Contains(i));
    }

    /// <summary>How many of the owned allocations were a fresh function's result.</summary>
    public int OwnedReturns { get; private set; }

    /// <summary>The last run's counts, for --stats: frame slots, owned allocations, of those fresh results, fresh functions -- this unit's (UnitScope).</summary>
    public static (int Promoted, int Owned, int OwnedReturns, int Fresh, int Fields, int Variables) LastRun
    {
        get => Corsac.UnitScope.Current.EscapeRun;
        private set => Corsac.UnitScope.Current.EscapeRun = value;
    }

    /// <summary>
    /// How many of this unit's functions were found to return a fresh object
    /// -- not the library's routines taken as fresh without their bodies here
    /// (AlwaysFresh), which the set holds too.
    /// </summary>
    public int FreshFunctions => _fresh.Count(_defined.Contains);

    /// <summary>Whether a call's result is an object its callee hands over.</summary>
    public bool IsFreshCall(Instr i) => i.Op == Opcode.Call && i.Callee is not null && _fresh.Contains(i.Callee) || i.ReturnsFreshStruct || FreshOverrides(i);

    /// <summary>
    /// A VIRTUAL CALL HANDS OVER WHAT EVERY OVERRIDE IT REACHES HANDS OVER.
    /// Whichever runs, the object it returns is one it made and kept nowhere,
    /// so the caller owns it as it owns a direct call's. The overrides are
    /// the call's resolved targets (IndirectTargets): the functions every
    /// descriptor holds at its slot over a whole program, or, in a unit and
    /// at the link, the one symbol standing for all of them, which the link
    /// finds fresh only when each override is (Lto.LifetimeSolver). A call
    /// nothing resolved, or one that reaches nothing, is never fresh.
    /// </summary>
    private static bool FreshOverrides(Instr i, HashSet<string> fresh)
        => i.Op == Opcode.CallIndirect && i.Dest is not null && _indirect is not null && _indirect.TryGetValue(i, out string[]? targets)
           && targets.Length > 0 && targets.All(fresh.Contains);

    private bool FreshOverrides(Instr i) => FreshOverrides(i, _fresh);

    /// <summary>The one symbol a unit's virtual call stands for (VirtualCallee), when it has one.</summary>
    private static string? VirtualSymbol(Instr i)
        => i.Op == Opcode.CallIndirect && _indirect is not null && _indirect.TryGetValue(i, out string[]? targets)
           && targets is [string one] && one.StartsWith(VirtualPrefix, StringComparison.Ordinal) ? one : null;

    /// <summary>
    /// What a fresh struct result's record names as the callee that filled it
    /// (OwnedRecord.FreshCallee): the callee when it is a fresh function of
    /// its own, and otherwise OpaqueCallee -- its fields were filled by code
    /// this analysis did not see, and none of them is the caller's to free.
    /// </summary>
    private string FreshCalleeOf(Instr call)
    {
        if (call.Callee is not null && _fresh.Contains(call.Callee)) return call.Callee;
        // A virtual call with one fresh target -- a unit's symbol for all its
        // overrides, whose returned fields the link merged from each -- is
        // read as that target; with several, nothing says which ran.
        if (FreshOverrides(call) && _indirect!.TryGetValue(call, out string[]? targets) && targets is [string one]) return one;
        return OpaqueCallee;
    }
    internal const string OpaqueCallee = "\u0001opaque";

    /// <summary>
    /// Whether every return of `f` hands over a fresh object. The returned
    /// register is followed back through copies, width changes and phis to
    /// its origins, each of which must be an allocation or a call to a
    /// function already found fresh (callees are summarised first); a null
    /// on some path is allowed. Each origin must then not escape in any way
    /// but the return itself -- and only the object's base goes back, never
    /// a field address.
    /// </summary>
    private static bool ReturnsFresh(Function f, Dictionary<string, bool[]> summaries, HashSet<string> fresh,
        out List<Instr>? found, out HashSet<VReg>? returned, Needs? needs = null)
    {
        found = null;
        returned = null;
        if (f.Async is not null || f.Returns is not (IrType.I32 or IrType.I64))
        {
            return false;
        }

        // Every definition of every register, since the returned one may be
        // written on more than one path.
        Dictionary<VReg, List<Instr>> defs = new();
        List<Instr> returns = new();
        foreach (Block b in f.Blocks)
        {
            foreach (Instr i in b.Instrs)
            {
                if (i.Dest is not null)
                {
                    if (!defs.TryGetValue(i.Dest, out List<Instr>? list)) defs[i.Dest] = list = new();
                    list.Add(i);
                }
                if (i.Op == Opcode.Ret)
                {
                    returns.Add(i);
                }
            }
        }
        if (returns.Count == 0)
        {
            return false;
        }

        HashSet<VReg> chain = new();
        List<Instr> origins = new();
        Stack<VReg> work = new();
        bool any = false;
        foreach (Instr ret in returns)
        {
            if (ret.Operands.Count != 1) return false;
            switch (ret.Operands[0])
            {
                case ImmOperand { Value: 0 }:
                    continue;
                // A string literal is handed back as null is: freeing it
                // does nothing, and a string owns no fields.
                case SymOperand { Name: var literal } when literal.StartsWith("str_", StringComparison.Ordinal):
                    continue;
                case RegOperand r:
                    work.Push(r.Reg);
                    any = true;
                    break;
                default:
                    return false;
            }
        }
        if (!any)
        {
            return false;
        }

        int counted = 0;
        while (work.TryPop(out VReg? reg))
        {
            if (!chain.Add(reg)) continue;
            if (f.Params.Contains(reg) || !defs.TryGetValue(reg, out List<Instr>? writers)) return false;
            // A TABLE OF MESSAGES -- a register written only with a string
            // literal, one for each `return "..."` -- counts nothing against
            // the bound, as Sources counts static data once however often.
            if (!writers.All(d => d.Op == Opcode.Copy && d.Operands is [SymOperand { Name: var lit }] && lit.StartsWith("str_", StringComparison.Ordinal))
                && ++counted > 64) return false;
            foreach (Instr d in writers)
            {
                if (d.Op == Opcode.Call && (IsAllocator(d.Callee) || (d.Callee is not null && fresh.Contains(d.Callee))))
                {
                    origins.Add(d);
                    continue;
                }
                // Made by a function whose answer waits on another unit.
                if (d.Op == Opcode.Call && d.Callee is not null && needs is not null && needs.AllowFresh(d.Callee))
                {
                    origins.Add(d);
                    continue;
                }
                // HANDED BACK FROM A VIRTUAL CALL: fresh when every override
                // it reaches is (FreshOverrides), or, in a unit, when the link
                // finds the one symbol standing for them all fresh -- a
                // condition like another unit's function. A wrapper of
                // Encoding.UTF8.GetBytes is then as fresh as GetBytes, and
                // so, in turn, is a wrapper of the wrapper.
                if (d.Op == Opcode.CallIndirect && d.Dest is not null
                    && (FreshOverrides(d, fresh) || needs is not null && VirtualSymbol(d) is string overrides && needs.AllowFresh(overrides)))
                {
                    origins.Add(d);
                    continue;
                }
                if (d.Op is Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 or Opcode.SExt32 or Opcode.Phi)
                {
                    if (d.Operands.Count == 0 || (d.Op != Opcode.Phi && d.Operands.Count != 1)) return false;
                    foreach (Operand o in d.Operands)
                    {
                        if (o is ImmOperand { Value: 0 }) continue;
                        if (o is SymOperand { Name: var literal } && literal.StartsWith("str_", StringComparison.Ordinal)) continue;
                        if (o is not RegOperand from) return false;
                        work.Push(from.Reg);
                    }
                    continue;
                }
                return false;
            }
        }
        if (origins.Count == 0)
        {
            return false;
        }

        foreach (Instr origin in origins)
        {
            Flow flow = Analyse(f, new[] { origin.Dest! }, summaries, origin, returnable: chain, needs: needs);
            if (flow.Escapes) return false;
        }
        found = origins;
        returned = chain;
        return true;
    }

    // ---- the escape question ------------------------------------------------------

    /// <summary>
    /// Everything derived from a set of root registers -- copies, width
    /// changes, constant offsets -- and whether any of it escapes. The
    /// derived set grows to a fixed point because a derivation may be
    /// written before the register it derives from is known to matter.
    /// </summary>
    internal sealed class Flow
    {
        public HashSet<VReg> Derived { get; } = new();
        /// <summary>
        /// The derived registers that may hold something else as well -- a
        /// variable walking a structure, `cur = root` then `cur = n` -- and
        /// only borrow the object: a use of one is a use of the object, but
        /// what it hands on need not be the object.
        /// </summary>
        public HashSet<VReg> Borrowed { get; } = new();
        public bool Escapes { get; set; }
        public Instr? Source { get; init; }
        /// <summary>The instruction the object escaped through, for a diagnostic.</summary>
        public Instr? Why { get; set; }
        /// <summary>The blocks made here and returned holding the object (returnsHolder), and where in them it is.</summary>
        public List<VReg>? HeldRoots { get; set; }
        /// <summary>Whether a returned variable was joined with a block made here (returnsAny): what SummariseCopies must find a copy of the argument's words.</summary>
        public bool JoinedFresh { get; set; }
        public HashSet<long>? HeldReturned { get; set; }
        /// <summary>Whether every block returned holding it owns no field (a box, an iterator's machine), and what each is, where all are known.</summary>
        public bool HeldOwnsNothing { get; set; }
        public Stamp[]? HeldStamps { get; set; }
        /// <summary>
        /// WHERE IT IS PUT INTO MEMORY MADE HERE AND READ BACK OUT (HolderUse):
        /// each store that writes it into a holder, with the word; each
        /// instruction that reads a held word -- a load of it, the holder's
        /// bytes copied, the holder handed to a call or handed back -- with the
        /// word, or -1 for any word of that holder. What HeldAtSelf asks
        /// whether the last lap's object is still read after this lap's is made.
        /// </summary>
        public List<(Instr At, object Root, long Offset)>? HeldWrites { get; set; }
        public List<(Instr At, object Root, long Offset)>? HeldReads { get; set; }
        /// <summary>
        /// THE REGISTERS THAT MAY HOLD AN EARLIER HOLDER: each written more
        /// than once (HolderAlias: the holder or null), or copied from one,
        /// with the blocks made here it may address. Round a loop that makes
        /// such a block anew, one read before it is written again still
        /// holds the block an earlier lap made (HeldAtSelf).
        /// </summary>
        public List<(VReg Register, VReg[] Blocks)>? HeldVariables { get; set; }
    }

    internal static Flow Analyse(Function f, IEnumerable<VReg> roots, Dictionary<string, bool[]> summaries, Instr? source,
        HashSet<Instr>? ownedStores = null, HashSet<VReg>? returnable = null, HashSet<VReg>? joinable = null,
        Needs? needs = null, bool handOff = false, HashSet<Instr>? consumers = null,
        bool invokeReceiverStays = false, bool closure = false, bool returnsAny = false, bool returnsHolder = false, HashSet<Instr>? holderConsumers = null,
        (string Name, long Offset)? exact = null)
    {
        Flow flow = new() { Source = source };
        foreach (VReg r in roots)
        {
            flow.Derived.Add(r);
        }
        // AN OBJECT MADE HERE IS OF THE TYPE IT WAS STAMPED WITH (StampOf: its
        // own descriptor, never a shared copy's), as exactly as an owned field
        // whose stores all make one type: a virtual call on it reaches that
        // type's method alone (ExactOverrides).
        if (exact is null && source is { Op: Opcode.Call, Dest: { } sourceMade } && IsAllocator(source.Callee)
            && StampOf(f, sourceMade) is Stamp sourceStamp && sourceStamp.Base == Target.Current.DescriptorBytes)
            exact = (sourceStamp.Descriptor, sourceStamp.Base);

        // A register with more than one definition may hold something else
        // at another time; anything derived through it is unknowable. The
        // definitions counted once A FUNCTION STATE, not once an allocation:
        // this runs for every allocation of the function, and an array the
        // function's size made each time -- a dictionary before it -- was the
        // pass's own largest allocation, a tenth of what the collector took
        // in a native compile (AnalysisCache, kept while the function stands).
        Defs defs = AnalysisCache.DefsOf(f, buildCfg: false);

        // ONLY THE BLOCKS THAT CAN BEAR ON THE QUESTION, in order, in a large
        // function (BlockReaders): those that read a register derived from the
        // object or one holding frame memory that holds it, and -- once some
        // frame memory does -- those that name a frame slot. A walk of the
        // whole function passes every other instruction over without a look
        // (`touches`, TouchesHolder; the source acts only on what is derived),
        // so a walk of these blocks alone, round until nothing changes, is the
        // same walk: the same answer, the same instruction blamed. A block
        // that comes to bear after the walk has passed it is walked the next
        // time round, as the whole walk would. Walked whole, the 3,313
        // allocations of 1321's dynamic dispatch -- 372 thousand instructions
        // -- were a billion looks, a third of the compile.
        BlockReaders? index = AnalysisCache.ReadersOf(f);
        ulong[]? bearing = index?.NewSet();
        bool slotsBear = false;
        void Bears(VReg r)
        {
            if (index is not null) BlockReaders.Mark(bearing!, index.Readers(r));
        }
        void SlotsBear()
        {
            if (index is null || slotsBear) return;
            slotsBear = true;
            BlockReaders.Mark(bearing!, index.Slots);
        }
        if (index is not null)
        {
            BlockReaders.Mark(bearing!, index.Odd);
            foreach (VReg r in flow.Derived) Bears(r);
        }

        HashSet<VReg>? pending = null;
        RegisterWrites? writes = null;
        // A Dictionary's views taken for the object's own (OwnedElements.ViewOf).
        HashSet<VReg>? views = null;
        // FRAME MEMORY HOLDING THE OBJECT: a struct made for a moment -- the
        // Enumerator `foreach` keeps, lowered as a block the pass then puts
        // in the frame -- or a frame slot it is copied into. A pointer stored
        // there has not left: what is loaded back out is the object again,
        // and the holder itself must go nowhere but other frame memory.
        // Each holder register: the block or slot it addresses (its root)
        // and how far into it; each root: the offsets that hold the object.
        Dictionary<VReg, (object Root, long Delta)>? holderRegs = null;
        Dictionary<object, HashSet<long>>? held = null;
        // Frame blocks taken as one (MergeFrameWrites): each to the one that
        // stands for them all.
        Dictionary<object, object>? sameSlot = null;
        // Call results that hold the object (Held), and the holders handed to
        // calls, which the object must outlive.
        HashSet<VReg>? boxes = null;
        HashSet<VReg>? handed = null;
        // WHAT EACH HOLDER IS, where that is known: the descriptor stamped
        // into a block made here, or what a Held callee's block is. A virtual
        // call on one reaches its own type's method only (TypedTargets), not
        // every override of the slot -- an iterator's MoveNext is not asked
        // what it does to the word a List's enumerator holds the list in.
        // Roots taken as one that were not all known are absent; so are those
        // that cannot be handed to a call as a box (`refusedRoots`).
        Dictionary<object, Stamp[]?>? kinds = null;
        HashSet<object>? refusedRoots = null;
        // VARIABLES WHOSE MERGE WAITS ON A REGISTER NOT YET READ
        // (MergeFrameWrites): a write copies the result of a call that may
        // hand back a holder, or another such join -- Where's iterators made
        // apart, the first one met before the others. Each is joined once
        // that register is a holder; one still waiting when nothing changes
        // is an escape.
        HashSet<VReg>? waitingMerges = null;
        // The registers that hold the object itself, or null, and nothing
        // else: the roots, and what is only ever copied from them (exact).
        HashSet<VReg>? bases = null;
        // And those holding an object of its exact type, or null (OfExactType).
        HashSet<VReg>? ofExact = null;
        // Words of a frame block holding the block's own address (HolderUse).
        HashSet<(object Root, long Offset)>? selfRefs = null;
        // The holders' writes and reads, for Flow.HeldWrites and HeldReads.
        HashSet<(Instr At, object Root, long Offset)>? heldWrites = null, heldReads = null;
        // Holder registers written more than once, and their copies (Flow.HeldVariables).
        HashSet<VReg>? holderVariables = null;
        bool changed = true;
        int blockCount = index?.Blocks.Length ?? f.Blocks.Count;
        while (changed && !flow.Escapes)
        {
            changed = false;
            for (int place = index is null ? 0 : index.Next(bearing!, 0); place >= 0 && place < blockCount;
                 place = index is null ? place + 1 : index.Next(bearing!, place + 1))
            {
                Block b = index is null ? f.Blocks[place] : index.Blocks[place];
                foreach (Instr i in b.Instrs)
                {
                    if (ReferenceEquals(i, source))
                    {
                        // A CALL HANDED THE LAST OBJECT IT MADE -- `keep =
                        // Chain(i, keep)` round a loop -- may keep it, in the
                        // object it hands back as much as anywhere: owned,
                        // the old one was given back while the new one's
                        // field still held it. An argument goes where the
                        // callee's summary says, as at any other call.
                        if (i.Op == Opcode.Call && i.Callee is { } made && !IsAllocator(made))
                        {
                            summaries.TryGetValue(made, out bool[]? kept);
                            for (int a = 0; a < i.Operands.Count; a++)
                            {
                                if (i.Operands[a] is not RegOperand arg || !flow.Derived.Contains(arg.Reg)) continue;
                                if (kept is not null && a < kept.Length && !kept[a]) continue;
                                if (needs is not null && needs.Allow(made, a)) continue;
                                flow.Escapes = true;
                                flow.Why ??= i;
                            }
                            if (flow.Escapes) break;
                        }
                        continue;
                    }
                    // THIS PASS'S OWN BOOKKEEPING: the store that remembers an
                    // owned object in its slot. Judging the rest of a group
                    // after one of it was owned, that store of the one already
                    // owned was taken for the group's escape.
                    if (i.Op == Opcode.Store && _inserted?.Contains(i) == true)
                    {
                        continue;
                    }

                    if (held is not null && TouchesHolder(i))
                    {
                        HolderUse(i);
                        if (flow.Escapes) { flow.Why ??= i; break; }
                    }

                    // The operands read directly: IrInfo.Uses is an iterator, and
                    // this is every instruction of the function, for every
                    // allocation, until the derived set stops growing.
                    bool touches = false;
                    foreach (Operand o in i.Operands)
                    {
                        if (o is RegOperand r && flow.Derived.Contains(r.Reg))
                        {
                            touches = true;
                            break;
                        }
                    }
                    if (!touches)
                    {
                        continue;
                    }
                    // Read through a borrow: whatever it hands on may be
                    // something else, so nothing may take it over.
                    bool borrowing = false;
                    if (flow.Borrowed.Count > 0)
                    {
                        foreach (Operand o in i.Operands)
                        {
                            if (o is RegOperand r && flow.Borrowed.Contains(r.Reg))
                            {
                                borrowing = true;
                                break;
                            }
                        }
                    }

                    switch (i.Op)
                    {
                        case Opcode.Copy:
                        case Opcode.Trunc64:
                        case Opcode.ZExt32:
                        case Opcode.SExt32:
                            Derive(i.Dest, borrowing);
                            break;

                        case Opcode.Add:
                        case Opcode.Sub:
                            // A field or element address: the pointer plus a
                            // constant, or plus a register that is not itself
                            // derived (an index). Two derived pointers added
                            // together is not an address anyone means.
                            if (i.Operands[1] is RegOperand r1 && flow.Derived.Contains(r1.Reg)
                                && i.Operands[0] is RegOperand r0 && flow.Derived.Contains(r0.Reg))
                            {
                                flow.Escapes = true;
                            }
                            Derive(i.Dest, borrowing);
                            break;

                        case Opcode.Load:
                        case Opcode.ArrayLength:
                            // Reading the object, or reading through a field
                            // address. The loaded value is not the pointer.
                            break;

                        case Opcode.ShrS:
                        case Opcode.ShrU:
                        case Opcode.Mul:
                        case Opcode.Xor:
                        case Opcode.DivS:
                        case Opcode.DivU:
                        case Opcode.RemS:
                        case Opcode.RemU:
                            // A NUMBER MADE OF THE ADDRESS -- a hash: shifted,
                            // multiplied, mixed. Nothing in managed code turns
                            // it back into a reference, so the object has not
                            // gone anywhere. A Dictionary's hash of a key it
                            // might be handed null for (Sys.Word of the key)
                            // made every key it was asked about escape.
                            // (And, Or and Shl stay below: masking and tagging
                            // can leave a pointer.)
                            break;

                        case Opcode.Store:
                        case Opcode.InitArrayLength:
                            // Writing INTO the object is fine; writing the
                            // pointer itself somewhere is the escape.
                            // A store that hands the object to its owner
                            // hands on what a borrow holds, which may be
                            // something else: kept by nothing, or twice.
                            if (i.Operands[1] is RegOperand v && flow.Derived.Contains(v.Reg)
                                && (ownedStores is null || !ownedStores.Contains(i) || flow.Borrowed.Contains(v.Reg)))
                            {
                                // Not a borrow into frame memory: what is loaded
                                // back out is taken for the object itself.
                                if (i.Op == Opcode.Store && !flow.Borrowed.Contains(v.Reg)
                                    && HolderAt(i.Operands[0], 0) is var (root, delta))
                                {
                                    Hold(root, delta + i.Offset);
                                    (heldWrites ??= new()).Add((i, root, delta + i.Offset));
                                }
                                else flow.Escapes = true;
                            }
                            break;

                        case Opcode.MemCopy:
                        case Opcode.MemSet:
                            // Bytes move; pointers do not.
                            break;

                        case Opcode.Eq:
                        case Opcode.Ne:
                        case Opcode.LtS:
                        case Opcode.LeS:
                        case Opcode.GtS:
                        case Opcode.GeS:
                        case Opcode.LtU:
                        case Opcode.LeU:
                        case Opcode.GtU:
                        case Opcode.GeU:
                        case Opcode.Branch:
                        case Opcode.Switch:
                            break;

                        case Opcode.Syscall:
                            // The kernel reads during the call and keeps no
                            // pointer: the runtime's contract with this pass.
                            break;

                        case Opcode.Ret when returnsAny && !borrowing:
                            // Handed back to the caller, who is told so
                            // (ReturnsFirst): its result is the argument.
                            break;

                        case Opcode.Ret when returnable is not null:
                            // Handing the object back: not an escape when it
                            // is the object's base, by a register of the
                            // returned chain (ReturnsFresh).
                            if (i.Operands.Count != 1 || i.Operands[0] is not RegOperand back || !returnable.Contains(back.Reg))
                            {
                                flow.Escapes = true;
                            }
                            break;

                        case Opcode.Phi when returnable is not null && i.Dest is not null && returnable.Contains(i.Dest):
                            // Joining it with another of the returned origins,
                            // or with null, on the way to the return.
                            Derive(i.Dest, borrowing);
                            break;

                        case Opcode.Call when IsCatchEnd(i.Callee) && !borrowing:
                            // A catch body's hold on its exception ending: a
                            // use, and the free the pass may make it.
                            break;

                        case Opcode.Unwind when handOff && !borrowing:
                        case Opcode.Call when handOff && !borrowing && i.Callee == Unhandled:
                            // Thrown: handed to whatever catches it, or to
                            // the program's end. Not kept here.
                            break;

                        case Opcode.Call when IsPlainUse(i.Callee):
                            // A use and nothing more: the object stays live
                            // to here (an address taken from it, GC.KeepAlive)
                            // and nothing gets a pointer it could keep. On a
                            // promoted object it keeps a frame slot, which is
                            // there until the function returns anyway.
                            break;

                        case Opcode.Call when IsCollectorNote(i.Callee):
                            // The collector told of a reference (a write
                            // barrier): it keeps no pointer the program can
                            // use, and refuses to mark a block given back.
                            break;

                        case Opcode.Call when i.Operands.Count == 2 && i.Operands[0] is RegOperand walked && flow.Derived.Contains(walked.Reg)
                            && OwnedElements.WalkerOf(f, i, _inserted) is { } walker:
                            // A FOREACH OVER IT, the enumerator kept a call
                            // (OwnedElements): the struct in the frame holds
                            // it, and is handed only to its own MoveNext,
                            // Current and Dispose. Its address is the object
                            // here -- each of those calls a use, judged by its
                            // summary -- and the walk keeps it alive. The
                            // slot's own address among them (Walker), taken
                            // inside the lap that walks (LoopInvariant leaves
                            // an address's copy where it is): one taken before
                            // the object is made would be live at its making,
                            // and the object then freed by nobody.
                            foreach (VReg w in walker) Derive(w, borrowing);
                            break;

                        case Opcode.Call when i.Operands.Count == 1 && i.Operands[0] is RegOperand viewed && flow.Derived.Contains(viewed.Reg)
                            && OwnedElements.ViewOf(f, i, _inserted) is { } view:
                            // ITS VALUES OR KEYS, the view kept a call: an object
                            // holding it, handed only to the view's own walk
                            // (above) and Count. The view is the object here
                            // too -- but an object of its own, which this pass
                            // may have given back after its last use.
                            foreach (VReg seen in view) Derive(seen, borrowing);
                            (views ??= new()).UnionWith(view);
                            break;

                        case Opcode.Call when views is not null && IsFreeCall(i.Callee) && _inserted?.Contains(i) == true
                            && OnlyViews(i):
                            // THE VIEW GIVEN BACK by this pass, a fresh object
                            // handed over by Values: the view goes, not what
                            // it holds.
                            break;

                        case Opcode.Call:
                        {
                            if (i.Callee is null)
                            {
                                flow.Escapes = true;
                                break;
                            }
                            // A free that was there before this run: the object
                            // is already owned, and owning it again would free
                            // it twice (the link reruns this pass over frees
                            // the unit compile put in).
                            // A call that takes the object over (a sink
                            // parameter, OwnedFields, a field's replaced value
                            // given back): handed on, not lost.
                            if (consumers is not null && consumers.Contains(i) && !borrowing) break;
                            if (IsFreeCall(i.Callee) && _inserted?.Contains(i) != true)
                            {
                                foreach (Operand o in i.Operands)
                                    if (o is RegOperand r && flow.Derived.Contains(r.Reg)) { flow.Escapes = true; flow.Why ??= i; }
                                break;
                            }
                            summaries.TryGetValue(i.Callee, out bool[]? summary);
                            for (int a = 0; a < i.Operands.Count; a++)
                            {
                                if (i.Operands[a] is not RegOperand arg || !flow.Derived.Contains(arg.Reg)) continue;
                                if (summary is not null && a < summary.Length && !summary[a]) continue;
                                // THE OBJECT ITSELF, OF THE TYPE STAMPED INTO IT HERE,
                                // handed to another unit's function the link read for
                                // that type (LinkTyped): kept by nothing there.
                                if (_typedKeeps && !borrowing && IsBase(arg.Reg) && RootKinds() is { } own
                                    && _typedFieldsOf?.Invoke(i.Callee, a, own) is { Opaque: false }) continue;
                                if (closure && _invokeOnly is not null && _invokeOnly.TryGetValue(i.Callee, out bool[]? only)
                                    && a < only.Length && only[a]) continue;
                                // Asked for the link (EscapeHints): another
                                // unit's function, or one of this unit's whose
                                // own answer waits on another unit, is a
                                // condition rather than an escape.
                                // HANDED BACK AND KEPT NOWHERE ELSE: the call's
                                // result is the object again (a builder's
                                // Append, an iterator's GetEnumerator) -- known
                                // here, not a condition on the link.
                                if (a == 0 && ReturnsFirst(i.Callee)) { Derive(i.Dest, borrowing); continue; }
                                // A STRUCT PASSED BY VALUE to a callee with no
                                // summary here -- another image's -- (Instr.
                                // PassedByValue): its body copies what it keeps.
                                // A summary, where there is one, is the answer.
                                if (summary is null && i.PassesByValue(a)) continue;
                                // KEPT ONLY IN THE BOX IT HANDS BACK (Held):
                                // the result holds the object, as frame memory
                                // does, at the offsets the callee put it.
                                if (!borrowing && Held(i.Callee, a) is long[] boxed && HoldsResult(i, boxed, HeldStamps(i.Callee, a))) continue;
                                // HANDED BACK, PERHAPS, by a call another unit
                                // answers -- a virtual GetEnumerator may be an
                                // iterator's, which returns itself: kept nowhere,
                                // or handed back with what is done here with the
                                // result holding too. The result judged apart,
                                // as the object, for that other way's needs.
                                if (a == 0 && needs is not null && i.Dest is not null && !borrowing && _eitherDepth < 2 && !needs.Defines(i.Callee)
                                    && EitherResult(f, i, summaries, needs) is LifetimeCondition handedBack && needs.AllowEither(i.Callee, 0, handedBack)) continue;
                                if (needs is not null && needs.Allow(i.Callee, a)) continue;
                                flow.Escapes = true;
                            }
                            // The result of a call that took the pointer is
                            // otherwise not assumed to be the pointer: a callee
                            // that returns its argument some other way is
                            // summarised as escaping it.
                            break;
                        }

                        case Opcode.CallIndirect when Devirtualize.IsNoTarget(i.DispatchType):
                            // No object made here has the method (Devirtualize.
                            // Guarded): what is derived from one never runs it.
                            break;

                        case Opcode.CallIndirect when (invokeReceiverStays || closure) && i.Field == Instr.DelegateInvoke
                            && !DerivedFrom(i, 2):
                            // The receiver of a delegate's Invoke, and nothing
                            // derived passed as an argument: the parameter
                            // escapes only this way (InvokeOnly), or the closure
                            // itself is being invoked (its body cannot let it go).
                            break;

                        case Opcode.CallIndirect when IndirectOverrides(i) is string[] overrides:
                        {
                            // Every override it can reach, together: an
                            // argument stays put only if it does in each.
                            // Operand 0 is the method; the arguments follow.
                            for (int a = 1; a < i.Operands.Count; a++)
                            {
                                if (i.Operands[a] is not RegOperand arg || !flow.Derived.Contains(arg.Reg)) continue;
                                List<long>? boxedAt = null;
                                List<Stamp>? boxedAs = null;
                                bool untyped = false, handedBack = false;
                                LifetimeCondition? eitherBack = null;
                                foreach (string o in overrides)
                                {
                                    if (summaries.TryGetValue(o, out bool[]? summary) && a - 1 < summary.Length && !summary[a - 1]) continue;
                                    // HANDED BACK BY THIS OVERRIDE (ReturnsFirst):
                                    // an iterator's GetEnumerator, among a List's
                                    // and an array's -- the result may be it.
                                    if (a == 1 && ReturnsFirst(o)) { handedBack = true; continue; }
                                    // Kept by this override only in the box it
                                    // returns (Held): the result holds it.
                                    if (!borrowing && Held(o, a - 1) is long[] boxed)
                                    {
                                        (boxedAt ??= new()).AddRange(boxed);
                                        if (HeldStamps(o, a - 1) is Stamp[] stamped) (boxedAs ??= new()).AddRange(stamped);
                                        else untyped = true;
                                        continue;
                                    }
                                    // Kept nowhere, or handed back with the
                                    // result's own needs holding (EitherResult),
                                    // where the link answers for the override.
                                    if (a == 1 && needs is not null && i.Dest is not null && !borrowing && _eitherDepth < 2 && !needs.Defines(o)
                                        && (eitherBack ??= EitherResult(f, i, summaries, needs) ?? NoEither) is var resultNeeds && !ReferenceEquals(resultNeeds, NoEither)
                                        && needs.AllowEither(o, 0, resultNeeds)) continue;
                                    if (needs is not null && needs.Allow(o, a - 1)) continue;
                                    if (PromoteTrace is { } pt && f.Name.Contains(pt, StringComparison.Ordinal))
                                        Console.Error.WriteLine($"indirect {f.Name}: {i} argument {a - 1} kept by override {o}");
                                    flow.Escapes = true;
                                    break;
                                }
                                if (flow.Escapes) break;
                                if (handedBack) Derive(i.Dest, borrowing);
                                if (boxedAt is not null && !HoldsResult(i, boxedAt, untyped ? null : boxedAs?.ToArray())) { flow.Escapes = true; break; }
                            }
                            break;
                        }

                        default:
                            // Returned, unwound, atomically exchanged, passed
                            // indirectly, or anything else: gone.
                            flow.Escapes = true;
                            break;
                    }

                    if (flow.Escapes)
                    {
                        flow.Why ??= i;
                        break;
                    }
                }
                if (flow.Escapes)
                {
                    break;
                }
            }

            // A REGISTER WRITTEN MORE THAN ONCE -- a variable, a joined value
            // -- is the object's too if EVERY write puts this object in it (a
            // copy of what is derived) or null: then it can hold nothing else.
            // Anything else written to it and it is unknowable, which is an
            // escape. Judged once the rest has settled, since what is derived
            // grows as the analysis goes.
            if (!changed && !flow.Escapes && pending is { Count: > 0 })
            {
                writes ??= AnalysisCache.WritesOf(f);
                bool resolved = false;
                foreach (VReg d in pending.ToList())
                {
                    // Or the address of the frame's own memory: a struct
                    // local is a block the lowering makes, and one a struct
                    // is assigned into is pointed at the frame slot the value
                    // was built in -- the List walk of a foreach. A register
                    // that holds the object or the frame holds nothing else.
                    bool mine = f.Params.Contains(d) is false && writes.TryGetValue(d, out WriteList all) && OnlyMine(all, null);
                    if (!mine) continue;
                    pending.Remove(d);
                    // Resolved only when it adds something: one already known
                    // to be the object's, pended again by a later read of it,
                    // must not stand in for progress while another pending
                    // register -- one that holds something else -- waits.
                    if (flow.Derived.Add(d))
                    {
                        Bears(d);
                        resolved = true;
                        changed = true;
                    }
                }
                // REGISTERS THAT ONLY HOLD EACH OTHER: `x ??= new T()` is
                // `nc = x; if (nc == null) { nc = made; } x = nc` -- x from
                // null or nc, nc from x or the object -- and each waited on
                // the other above, so every lazily made helper escaped. The
                // largest group of pending registers whose every write is
                // null, the object, the frame or another of the group can
                // hold nothing else: all of it is the object's.
                if (!resolved && pending.Count > 0)
                {
                    HashSet<VReg> group = new(pending);
                    // And every register they are copied from, back to the
                    // first that is not: `x` above is only ever read from.
                    Stack<VReg> sources = new(group);
                    while (sources.TryPop(out VReg? d))
                        if (writes.TryGetValue(d, out WriteList from))
                            foreach (Instr w in from)
                                if (w.Op is Opcode.Copy && w.Operands is [RegOperand { Reg: var r }]
                                    && !flow.Derived.Contains(r) && group.Count < 64 && group.Add(r))
                                    sources.Push(r);
                    group.RemoveWhere(f.Params.Contains);
                    bool shrank = true;
                    while (shrank && group.Count > 0)
                    {
                        shrank = false;
                        foreach (VReg d in group.ToList())
                        {
                            bool closed = writes.TryGetValue(d, out WriteList all) && OnlyMine(all, group);
                            if (!closed) { group.Remove(d); shrank = true; }
                        }
                    }
                    foreach (VReg d in group)
                    {
                        pending.Remove(d);
                        if (flow.Derived.Add(d)) { Bears(d); resolved = true; changed = true; }
                    }
                }
                // THE ARGUMENT OR A BLOCK MADE HERE, joined on the way to the
                // return (ReturnsFirst): an iterator class's GetEnumerator,
                // `if (_state == 0) return this; return new X(this);` --
                // itself the first time, a copy after, as a `yield` method's
                // machine hands back with two returns. What comes back is the
                // argument or a new block, never another's object: handed
                // back, not borrowed. Whether the copy holds only the
                // argument's own words is SummariseCopies' to say.
                if (!resolved && returnsAny && pending.Count > 0)
                {
                    foreach (VReg d in pending.ToList())
                    {
                        if (f.Params.Contains(d) || !writes.TryGetValue(d, out WriteList all)) continue;
                        bool joined = true, fresh = false;
                        foreach (Instr w in all)
                        {
                            if (w is not { Op: Opcode.Copy, Operands: [RegOperand { Reg: var from }] }) { joined = false; break; }
                            if (flow.Derived.Contains(from) && !flow.Borrowed.Contains(from)) continue;
                            if (writes.TryGetValue(from, out WriteList fw) && fw.Count == 1 && fw[0] is { Op: Opcode.Call, Callee: Allocator or ObjectAllocator }) { fresh = true; continue; }
                            joined = false;
                            break;
                        }
                        if (!joined) continue;
                        if (fresh) flow.JoinedFresh = true;
                        pending.Remove(d);
                        if (flow.Derived.Add(d)) { Bears(d); resolved = true; changed = true; }
                    }
                }
                // Still some that can hold another value, and nothing more to
                // learn: each is at most a BORROW -- `cur = root`, then `cur =
                // n` as it walks down -- and is followed as one. Read through,
                // written through, compared, handed to a call that keeps
                // nothing: the object is used and no more, whatever else the
                // register holds at other times. Anything that hands on what
                // it holds -- stored, returned, joined into a variable the
                // object's owner frees, taken over by a call -- is the escape,
                // judged where it happens. Its uses are the object's uses, so
                // a free placed at the object's last use waits for them too.
                if (!resolved && pending.Count > 0)
                {
                    foreach (VReg d in pending)
                    {
                        if (flow.Derived.Add(d))
                        {
                            Bears(d);
                            flow.Borrowed.Add(d);
                            changed = true;
                        }
                    }
                    pending.Clear();
                }
            }
        }

        // What holds the object and was handed to a call is used as long as
        // the object is: its registers join the derived ones (as borrows, for
        // what they are: other objects), for where the object is last used.
        if (!flow.Escapes && waitingMerges is not null)
            foreach (VReg w in waitingMerges)
                if (!holderRegs!.ContainsKey(w)) { flow.Escapes = true; break; }
        if (!flow.Escapes && handed is not null)
            foreach (VReg r in handed)
                if (flow.Derived.Add(r)) flow.Borrowed.Add(r);
        if (!flow.Escapes && flow.HeldRoots is not null)
        {
            flow.HeldReturned = new();
            foreach (VReg root in flow.HeldRoots)
                if (held is not null && held.TryGetValue(Canon(root), out HashSet<long>? at)) flow.HeldReturned.UnionWith(at);
            // A loop, not All with a lambda: a lambda calling Acceptable would
            // take it, and every local function it calls, out of the frame's
            // environment (Binder.ArrangeLocalFunctionEnvironment).
            flow.HeldOwnsNothing = true;
            foreach (VReg root in flow.HeldRoots)
                if (!Acceptable(root)) { flow.HeldOwnsNothing = false; break; }
            List<Stamp>? stamps = new();
            foreach (VReg root in flow.HeldRoots)
            {
                if (KindsOf(root) is not { } those) { stamps = null; break; }
                foreach (Stamp s in those) if (!stamps.Contains(s)) stamps.Add(s);
            }
            flow.HeldStamps = stamps?.ToArray();
        }
        // By the holders as they stand at the end: slots merged since a write
        // or read was seen are one holder (MergeFrameWrites).
        if (heldWrites is not null) flow.HeldWrites = Canonical(heldWrites);
        if (heldReads is not null) flow.HeldReads = Canonical(heldReads);
        // And the blocks made here each variable may address: its holder's,
        // or every one taken as one with it (MergeFrameWrites).
        if (holderVariables is not null && holderRegs is not null)
            foreach (VReg v in holderVariables)
            {
                if (!holderRegs.TryGetValue(v, out var at)) continue;
                object one = Canon(at.Root);
                List<VReg> blocks = new();
                if (one is VReg made) blocks.Add(made);
                if (sameSlot is not null)
                    foreach ((object was, object into) in sameSlot)
                        if (was is VReg member && Equals(Canon(into), one) && !blocks.Contains(member)) blocks.Add(member);
                if (blocks.Count > 0) (flow.HeldVariables ??= new()).Add((v, blocks.ToArray()));
            }
        return flow;

        bool TouchesHolder(Instr i)
        {
            foreach (Operand o in i.Operands)
                if (Holding(o) is not null) return true;
            return false;
        }

        // The root and offset of a holder already holding the object, or null.
        (object Root, long Delta)? Holding(Operand o)
        {
            if (o is SlotOperand { Slot: var slot }) { object one = Canon(slot); return held!.ContainsKey(one) ? (one, 0) : null; }
            return o is RegOperand { Reg: var r } && holderRegs!.TryGetValue(r, out var at) ? at : null;
        }

        // What may hold the object, and where in it: a frame slot, or a block
        // made here by the allocator (not a leaf's), through copies and
        // constant field addresses, every register of the chain written once.
        // Its registers are remembered, so every use of them is judged.
        (object Root, long Delta)? HolderAt(Operand o, int depth)
        {
            if (o is SlotOperand { Slot: var slot }) return (Canon(slot), 0);
            if (depth > 4 || o is not RegOperand { Reg: var r }) return null;
            holderRegs ??= new();
            if (holderRegs.TryGetValue(r, out var known)) return known;
            writes ??= AnalysisCache.WritesOf(f);
            if (!writes.TryGetValue(r, out WriteList ws) || ws.Count != 1)
            {
                if (PromoteTrace is { } pt && f.Name.Contains(pt, StringComparison.Ordinal))
                    Console.Error.WriteLine($"holderat {f.Name}: {r} written {(writes.TryGetValue(r, out WriteList seen) ? seen.Count : 0)} times");
                return null;
            }
            Instr w = ws[0];
            (object Root, long Delta)? at = w.Op switch
            {
                Opcode.Call when w.Callee is Allocator or ObjectAllocator && w.Dest is not null => (w.Dest, 0),
                Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 or Opcode.SExt32 => HolderAt(w.Operands[0], depth + 1),
                Opcode.Add when w.Operands[1] is ImmOperand plus && HolderAt(w.Operands[0], depth + 1) is var (root, delta)
                    => (root, delta + plus.Value),
                _ => null,
            };
            if (PromoteTrace is { } traced && f.Name.Contains(traced, StringComparison.Ordinal))
                Console.Error.WriteLine($"holderat {f.Name}: {r} from {w} -> {(at is null ? "nothing" : at.Value.Root + " +" + at.Value.Delta)}");
            if (at is not null)
            {
                holderRegs[r] = at.Value;
                Bears(r);
                if (at.Value.Root is VReg made && made != r && holderRegs.TryAdd(made, (made, 0))) Bears(made);
                changed = true;
            }
            return at;
        }

        object Canon(object root) => sameSlot is not null && sameSlot.TryGetValue(root, out object? one) ? one : root;

        // The holders' writes or reads by their holders' canonical roots, the
        // first of each kept, in the order they were seen. A LOOP, NOT A
        // LAMBDA: a delegate calling Canon put this whole method's captured
        // state -- every local the local functions share -- in an object made
        // at each call, and every read of it in the instruction loop a load.
        List<(Instr At, object Root, long Offset)> Canonical(HashSet<(Instr At, object Root, long Offset)> held)
        {
            List<(Instr At, object Root, long Offset)> list = new(held.Count);
            HashSet<(Instr At, object Root, long Offset)> seen = new(held.Count);
            foreach ((Instr At, object Root, long Offset) w in held)
            {
                (Instr At, object Root, long Offset) one = (w.At, Canon(w.Root), w.Offset);
                if (seen.Add(one)) list.Add(one);
            }
            return list;
        }

        // The frame slot an operand is the address of, through single copies.
        object? FrameSlotOf(Operand o, int depth)
        {
            if (o is SlotOperand { Slot: var slot }) return slot;
            if (depth > 4 || o is not RegOperand { Reg: var r }) return null;
            writes ??= AnalysisCache.WritesOf(f);
            return writes.TryGetValue(r, out WriteList ws) && ws.Count == 1 && ws[0] is { Op: Opcode.Copy, Operands: [var from] }
                ? FrameSlotOf(from, depth + 1) : null;
        }

        // A STRUCT VARIABLE POINTED AT MORE THAN ONE BLOCK -- the zeroed one
        // it starts in, made here, then the frame slot a value was built in
        // (a foreach's List walk) -- may hold the object wherever it points:
        // those blocks are taken as one, what any holds held by all. Anything
        // else written to it, and nothing can be said.
        // Null where a write copies a register not a holder yet: asked again
        // once it is (waitingMerges).
        bool? MergeFrameWrites(VReg d, object root)
        {
            writes ??= AnalysisCache.WritesOf(f);
            if (!writes.TryGetValue(d, out WriteList ws)) return false;
            bool waiting = false;
            List<object> slots = new();
            bool tracing = PromoteTrace is { } pt && f.Name.Contains(pt, StringComparison.Ordinal);
            if (tracing) Console.Error.WriteLine($"merge {f.Name}: {d} to {root}, {ws.Count} writes");
            foreach (Instr w in ws)
            {
                if (tracing) Console.Error.WriteLine($"merge {f.Name}:   write {w}");
                if (w is not { Op: Opcode.Copy, Operands: [var from] }) return false;
                if (FrameSlotOf(from, 0) is object slot) slots.Add(slot);
                else if (from is RegOperand { Reg: var source } && source != d && HolderAt(from, 1) is (object block, 0)) slots.Add(block);
                // A HOLDER A CALL HANDED BACK (Held), or null: Where's iterator
                // made over an array, over a List, over anything else, the
                // three joined in the one it returns.
                else if (from is RegOperand { Reg: var result } && result != d && holderRegs!.TryGetValue(result, out var handedBack) && handedBack.Delta == 0)
                    slots.Add(handedBack.Root);
                else if (from is ImmOperand { Value: 0 }) continue;
                // NOT KNOWN YET: a call's result that may hand back a holder
                // (Held), or another variable joining such results -- a `?:`
                // over two factories, one inlined with its own result
                // variable. Asked again once it is a holder (waitingMerges);
                // never one, and the object escapes.
                else if (from is RegOperand { Reg: var later } && later != d && !f.Params.Contains(later)) waiting = true;
                else return false;
            }
            if (waiting) return null;
            object one = Canon(root);
            if (tracing) Console.Error.WriteLine($"merge {f.Name}:   into {one}: {string.Join(", ", slots)}");
            foreach (object slot in slots)
            {
                object was = Canon(slot);
                if (was == one) continue;
                // What they are together: each's types, or not known; handed
                // to a call as a box only where each could be.
                Stamp[]? those = KindsOf(was), these = KindsOf(one);
                bool boxed = Acceptable(was) && Acceptable(one);
                (kinds ??= new())[one] = those is null || these is null ? null : those.Concat(these).Distinct().ToArray();
                if (!boxed) (refusedRoots ??= new()).Add(one);
                sameSlot ??= new();
                foreach (object k in sameSlot.Keys.ToList()) if (sameSlot[k] == was) sameSlot[k] = one;
                sameSlot[was] = one;
                if (held is not null && held.Remove(was, out HashSet<long>? offsets))
                    foreach (long o in offsets) Hold(one, o);
                if (holderRegs is not null)
                    foreach ((VReg reg, (object Root, long Delta) at) in holderRegs.ToList())
                        if (at.Root == was) holderRegs[reg] = (one, at.Delta);
                changed = true;
            }
            return true;
        }

        void Hold(object root, long offset)
        {
            root = Canon(root);
            held ??= new();
            SlotsBear();
            holderRegs ??= new();
            if (!held.TryGetValue(root, out HashSet<long>? offsets)) held[root] = offsets = new();
            if (offsets.Add(offset)) changed = true;
        }

        bool Holds(object root, long offset) => held!.TryGetValue(Canon(root), out HashSet<long>? offsets) && offsets.Contains(offset);

        // A use of frame memory that holds the object.
        void HolderUse(Instr i)
        {
            switch (i.Op)
            {
                case Opcode.Copy:
                case Opcode.Trunc64:
                case Opcode.ZExt32:
                case Opcode.SExt32:
                    if (i.Dest is null || Holding(i.Operands[0]) is not var (root, delta)) { flow.Escapes = true; return; }
                    HolderAlias(i.Dest, root, delta, i.Operands[0]);
                    return;
                case Opcode.Add:
                    if (i.Dest is null || i.Operands[1] is not ImmOperand plus || Holding(i.Operands[0]) is not var (r2, d2))
                    { flow.Escapes = true; return; }
                    HolderAlias(i.Dest, r2, d2 + plus.Value, i.Operands[0]);
                    return;
                case Opcode.Load:
                    // What was stored at this offset is what is read back.
                    if (Holding(i.Operands[0]) is not var (r3, d3)) { flow.Escapes = true; return; }
                    if (Holds(r3, d3 + i.Offset)) { Derive(i.Dest); (heldReads ??= new()).Add((i, r3, d3 + i.Offset)); }
                    // Its own address, read back from a word of it (below):
                    // the holder again.
                    else if (i.Dest is not null && selfRefs is not null && selfRefs.Contains((Canon(r3), d3 + i.Offset))) HolderAlias(i.Dest, r3, 0);
                    return;
                case Opcode.Store:
                    // Into it is fine; its address stored anywhere is not --
                    // but into a word of the same frame block it stays in the
                    // frame: a call-only local function's variable holds its
                    // closure, which is the method's environment block that
                    // variable lives in (Binder.ArrangeLocalFunctionEnvironment).
                    if (Holding(i.Operands[1]) is var (sr, sd))
                    {
                        if (sd == 0 && sr is FrameSlot { Name: EnvironmentSlot } && HolderAt(i.Operands[0], 0) is var (dr, dd) && Equals(Canon(dr), Canon(sr)))
                        {
                            if ((selfRefs ??= new()).Add((Canon(sr), dd + i.Offset))) changed = true;
                            return;
                        }
                        flow.Escapes = true;
                    }
                    return;
                case Opcode.MemSet:
                    if (Holding(i.Operands[0]) is null) flow.Escapes = true;
                    return;
                case Opcode.MemCopy:
                    // Its bytes copied out are the object again: only into
                    // more frame memory, at the same distance.
                    if (Holding(i.Operands[1]) is var (from, fromDelta) && held!.TryGetValue(from, out HashSet<long>? offsets))
                    {
                        (heldReads ??= new()).Add((i, from, -1));
                        long count = i.Operands.Count > 2 && i.Operands[2] is ImmOperand n ? n.Value : long.MaxValue;
                        List<long> moved = new();
                        foreach (long o in offsets) if (o >= fromDelta && o - fromDelta < count) moved.Add(o - fromDelta);
                        if (moved.Count == 0) return;
                        if (count == long.MaxValue || HolderAt(i.Operands[0], 0) is not var (to, toDelta)) { flow.Escapes = true; return; }
                        // A WRITE OF THE OBJECT INTO THE WORDS IT LANDS IN, as a
                        // store into them is (HeldAtSelf): a tuple made of it,
                        // copied into a nullable and that into a variable kept
                        // round a loop (`first = (name, made)`), held the last
                        // lap's object in the variable's words, which no store
                        // had written, and the object was freed at the next
                        // lap's making while the variable still held it -- the
                        // linker built 64-bit read a freed contract
                        // (X86CodeGenerationContract.Disagreeing).
                        foreach (long o in moved)
                        {
                            Hold(to, toDelta + o);
                            (heldWrites ??= new()).Add((i, to, toDelta + o));
                        }
                    }
                    return;
                case Opcode.Eq:
                case Opcode.Ne:
                case Opcode.Branch:
                    return;
                case Opcode.Call when IsCollectorNote(i.Callee) || IsPlainUse(i.Callee):
                    return;
                // A call no object here has the method for (Devirtualize): never made.
                case Opcode.CallIndirect when Devirtualize.IsNoTarget(i.DispatchType):
                    return;
                // An array's count, read where it might be one: a number.
                case Opcode.ArrayLength:
                    return;
                case Opcode.Ret when returnsHolder && i.Operands is [RegOperand] && Holding(i.Operands[0]) is (VReg returned, 0):
                    // A BLOCK MADE HERE, handed back whole (SummariseHeld):
                    // what it holds goes with it to the caller and nowhere
                    // else, and the caller takes the result for a holder.
                    if (!(flow.HeldRoots ??= new()).Contains(returned)) flow.HeldRoots.Add(returned);
                    (heldReads ??= new()).Add((i, returned, -1));
                    return;
                // Frame memory holding it handed to a call that takes what it
                // holds over (OwnedElements: a tuple put into a stash), as a
                // consumer takes the object itself.
                case Opcode.Call when holderConsumers?.Contains(i) == true:
                    HeldBy(i);
                    return;
                case Opcode.Call or Opcode.CallIndirect when !IsCollectorNote(i.Callee) && !IsPlainUse(i.Callee):
                    if (!HolderCall(i)) flow.Escapes = true;
                    else HeldBy(i);
                    return;
                default:
                    flow.Escapes = true;
                    return;
            }
        }

        // A call handed a holder may read any word of it.
        void HeldBy(Instr i)
        {
            foreach (Operand o in i.Operands)
                if (Holding(o) is var (root, _)) (heldReads ??= new()).Add((i, root, -1));
        }

        void HolderAlias(VReg d, object root, long delta, Operand? from = null)
        {
            if (PromoteTrace is { } pt && f.Name.Contains(pt, StringComparison.Ordinal))
                Console.Error.WriteLine($"alias {f.Name}: {d} to {root} +{delta} defs {defs.Count(d)}");
            // Written more than once, or copied from one that is: it may hold
            // a block an earlier lap made (Flow.HeldVariables).
            if (defs.Count(d) > 1 || from is RegOperand { Reg: var source } && holderVariables?.Contains(source) == true)
                if ((holderVariables ??= new()).Add(d)) changed = true;
            if (defs.Count(d) > 1)
            {
                // A VARIABLE THAT HOLDS THE HOLDER OR NULL -- an enumerator
                // set to null before the `try` that disposes it -- is the
                // holder wherever it is not null: every write is null or a
                // copy of a register already known to address the same place.
                writes ??= AnalysisCache.WritesOf(f);
                if (!writes.TryGetValue(d, out WriteList all) || !OnlyHolder(all, root, delta))
                {
                    bool? merged = delta != 0 ? false : MergeFrameWrites(d, root);
                    if (merged is null) { (waitingMerges ??= new()).Add(d); return; }
                    if (merged == false) { flow.Escapes = true; return; }
                    root = Canon(root);
                }
            }
            if (holderRegs!.TryAdd(d, (root, delta))) { Bears(d); changed = true; }
        }

        // A CALL'S RESULT THAT HOLDS THE OBJECT (Held): a block made for the
        // call, holding it at `offsets`, which becomes a holder here -- of the
        // types the callee stamps it with, where those are known.
        bool HoldsResult(Instr call, IEnumerable<long> offsets, Stamp[]? stamps)
        {
            if (call.Dest is not { } result || defs.Count(result) > 1) return false;
            foreach (long o in offsets) Hold(result, o);
            HolderAlias(result, result, 0);
            (boxes ??= new()).Add(result);
            (kinds ??= new())[Canon(result)] = stamps;
            return !flow.Escapes;
        }

        // What a root is: the types it was given (HoldsResult, a merge), or
        // the descriptor stamped into a block made here; null if not known.
        Stamp[]? KindsOf(object root)
        {
            root = Canon(root);
            if (kinds is not null && kinds.TryGetValue(root, out Stamp[]? known)) return known;
            writes ??= AnalysisCache.WritesOf(f);
            return root is VReg made && writes.TryGetValue(made, out WriteList ws) && ws.Count == 1 && ws[0] is { Op: Opcode.Call, Callee: Allocator or ObjectAllocator }
                && StampOf(f, made) is Stamp stamp && stamp.Base == Target.Current.DescriptorBytes ? new[] { stamp } : null;
        }

        // THE ONE TYPE EVERY ROOT IS, where each is a block made here and
        // stamped with it (KindsOf); null otherwise.
        Stamp[]? RootKinds()
        {
            Stamp[]? one = null;
            foreach (VReg r in roots)
            {
                if (KindsOf(r) is not [Stamp stamp]) return null;
                if (one is null) one = new[] { stamp };
                else if (one[0] != stamp) return null;
            }
            return one;
        }

        // Whether a root may be handed to a call as a box: a block that owns
        // none of its fields, made here (StampedBox) or handed back by a call
        // that holds the object in it (boxes), and every root taken with it.
        // Or AN OBJECT OF A CLASS WHOSE FIELDS OWN NOTHING made here
        // (ClassMadeHere): a LINQ iterator written as a class (.NET's
        // ArrayWhereIterator), as a yield machine is. No store into it names
        // a field, so no field of it is ever found to own what it holds:
        // freeing it frees the block alone, and what it holds stays the
        // caller's -- a parameter, or an object made here -- as a box's does.
        bool Acceptable(object root)
        {
            root = Canon(root);
            if (refusedRoots is not null && refusedRoots.Contains(root)) return false;
            return root is VReg box && (boxes?.Contains(box) == true || StampedBox(f, box) || ClassMadeHere(f, box));
        }

        // The methods a virtual call on a holder of known types reaches: each
        // type's own, at the slot the call reads -- when the holder is the
        // receiver, the table its first word, and every type's descriptor here
        // to read. Otherwise null, and the call is every override of the slot.
        string[]? TypedTargets(Instr call, object root)
        {
            if (call.Op != Opcode.CallIndirect || call.Operands.Count < 2 || KindsOf(root) is not { Length: > 0 } types || _typeItems is null
                || call.Operands[0] is not RegOperand { Reg: var method }) return null;
            writes ??= AnalysisCache.WritesOf(f);
            if (!writes.TryGetValue(method, out WriteList ws) || ws.Count != 1 || ws[0] is not { Operands: [RegOperand { Reg: var table }] } slot || !IrInfo.IsSlotRead(slot)
                || !writes.TryGetValue(table, out WriteList ts) || ts.Count != 1 || ts[0] is not { Op: Opcode.Load, Offset: 0, Operands: [RegOperand { Reg: var self }] }
                || Holding(RegOperand.Of(self)) is not (var selfRoot, 0) || !Equals(Canon(selfRoot), Canon(root))) return null;
            List<string> found = new();
            foreach (Stamp t in types)
            {
                if (!_typeItems.TryGetValue(t.Descriptor, out DataItem? item)) return null;
                long at = t.Base + slot.Offset;
                string? target = null;
                foreach (DataReloc r in item.Relocs) if (r.Offset == at && r.Addend == 0) { target = r.Symbol; break; }
                if (target is null) return null;
                if (!found.Contains(target)) found.Add(target);
            }
            return found.ToArray();
        }

        // A VIRTUAL CALL'S OVERRIDES: the one the receiver's own table holds
        // where its stamp is known (ExactOverrides), or else every override
        // the program has for the slot (_indirect).
        string[]? IndirectOverrides(Instr call)
        {
            if (ExactOverrides(call) is string[] exactly) return exactly;
            return _indirect is not null && _indirect.TryGetValue(call, out string[]? all) ? all : null;
        }

        // THROUGH A TABLE WHOSE STAMP IS KNOWN: the receiver is the object
        // itself, stamped `exact` (an owned field every store fills with an
        // object made of one type) -- a box's own types are TypedTargets';
        // the method is read from the table its
        // first word points at, at a constant slot -- the descriptor's own
        // entry there, and nothing else, is what runs.
        string[]? ExactOverrides(Instr call)
        {
            if (_stampItems is null || call.Op != Opcode.CallIndirect || call.Operands.Count < 2
                || call.Operands[0] is not RegOperand { Reg: var method } || call.Operands[1] is not RegOperand { Reg: var receiver }) return null;
            if (exact is null) return null;
            writes ??= AnalysisCache.WritesOf(f);
            if (!writes.TryGetValue(method, out WriteList methodWrites) || methodWrites.Count != 1
                || methodWrites[0] is not { Operands: [RegOperand { Reg: var table }] } slotLoad || !IrInfo.IsSlotRead(slotLoad)
                || !writes.TryGetValue(table, out WriteList tableWrites) || tableWrites.Count != 1
                || tableWrites[0] is not { Op: Opcode.Load, Offset: 0, Operands: [RegOperand { Reg: var self }] }) return null;
            (string Name, long Offset)? stamp = OfExactType(receiver) && OfExactType(self) ? exact : null;
            if (stamp is not { } known || !_stampItems.TryGetValue(known.Name, out DataItem? item)) return null;
            long at = known.Offset + slotLoad.Offset;
            foreach (DataReloc reloc in item.Relocs)
                if (reloc.Offset == at && reloc.Addend == 0) return new[] { reloc.Symbol };
            return null;
        }

        // Whether `r` holds an object of the exact type (`exact`) or null and
        // nothing else: the object itself (IsBase), or what a call hands back
        // that is the object or a copy of its words of that one type
        // (Copies: an iterator's GetEnumerator, made direct after the late
        // inliner and not inlined), through copies. A virtual call on it
        // reaches that type's method, whichever of the two it is.
        bool OfExactType(VReg r)
        {
            if (IsBase(r)) return true;
            if (exact is not { } kind) return false;
            if (ofExact is null)
            {
                ofExact = new(bases!);
                writes ??= AnalysisCache.WritesOf(f);
                bool Same(Instr w) => w is { Op: Opcode.Call, Callee: { } callee } && w.Operands.Count > 0 && w.Operands[0] is RegOperand { Reg: var of }
                    && ofExact.Contains(of) && Copies(callee) is { Length: > 0 } made && made.All(m => m.Descriptor == kind.Name && m.Base == kind.Offset);
                for (bool grew = true; grew;)
                {
                    grew = false;
                    foreach (Block bb in f.Blocks)
                        foreach (Instr w in bb.Instrs)
                        {
                            if (w.Dest is not { } d || ofExact.Contains(d) || f.Params.Contains(d) || !writes.TryGetValue(d, out WriteList all)) continue;
                            bool only = true;
                            for (int k = 0; k < all.Count && only; k++)
                                only = Same(all[k]) || all[k].Op is Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 && all[k].Operands.Count == 1
                                    && (all[k].Operands[0] is ImmOperand { Value: 0 } || all[k].Operands[0] is RegOperand { Reg: var y } && ofExact.Contains(y));
                            if (!only) continue;
                            ofExact.Add(d);
                            grew = true;
                        }
                }
            }
            return ofExact.Contains(r);
        }

        // Whether `r` holds the object itself or null and nothing else: a
        // root, or written only by copies of such registers and by null.
        bool IsBase(VReg r)
        {
            if (bases is null)
            {
                bases = new(roots);
                writes ??= AnalysisCache.WritesOf(f);
                for (bool grew = true; grew;)
                {
                    grew = false;
                    foreach (Block bb in f.Blocks)
                        foreach (Instr w in bb.Instrs)
                        {
                            if (w.Dest is not { } d || bases.Contains(d) || f.Params.Contains(d)
                                || w.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32) || w.Operands is not [RegOperand { Reg: var from }]
                                || !bases.Contains(from) || !writes.TryGetValue(d, out WriteList all)) continue;
                            bool only = true;
                            for (int k = 0; k < all.Count && only; k++)
                                only = all[k].Op is Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 && all[k].Operands.Count == 1
                                    && (all[k].Operands[0] is ImmOperand { Value: 0 } || all[k].Operands[0] is RegOperand { Reg: var y } && bases.Contains(y));
                            if (!only) continue;
                            bases.Add(d);
                            grew = true;
                        }
                }
            }
            return bases.Contains(r);
        }

        // LOOPS, NOT LAMBDAS: a lambda capturing flow, views or writes made
        // each of them a cell on the heap, and everything put in one went to
        // the collector; a local function called by name keeps them in the
        // frame (Binder.ArrangeLocalFunctionEnvironment).

        // Every register operand of a free this pass inserted is a view or
        // nothing derived (the view given back, not what it holds).
        bool OnlyViews(Instr i)
        {
            for (int k = 0; k < i.Operands.Count; k++)
                if (i.Operands[k] is RegOperand { Reg: var r } && flow.Derived.Contains(r) && !views!.Contains(r)) return false;
            return true;
        }

        // Whether an operand from `first` on is derived from the object.
        bool DerivedFrom(Instr i, int first)
        {
            for (int k = first; k < i.Operands.Count; k++)
                if (i.Operands[k] is RegOperand q && flow.Derived.Contains(q.Reg)) return true;
            return false;
        }

        // Every write a copy of null, a literal, the frame's own memory, or a
        // register derived and not borrowed -- or, given a group, one of it.
        bool OnlyMine(WriteList all, HashSet<VReg>? group)
        {
            for (int k = 0; k < all.Count; k++)
            {
                Instr w = all[k];
                if (w.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 or Opcode.SExt32) || w.Operands.Count != 1) return false;
                Operand o = w.Operands[0];
                if (o is ImmOperand { Value: 0 } || Literal(o, writes!) || FrameAddress(o, writes!)) continue;
                if (o is RegOperand { Reg: var from } && (flow.Derived.Contains(from) && !flow.Borrowed.Contains(from) || group is not null && group.Contains(from))) continue;
                return false;
            }
            return true;
        }

        // Every write null or a copy of a register addressing the same place.
        bool OnlyHolder(WriteList all, object root, long delta)
        {
            for (int k = 0; k < all.Count; k++)
            {
                Instr w = all[k];
                if (w.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 or Opcode.SExt32) || w.Operands.Count != 1) return false;
                if (w.Operands[0] is ImmOperand { Value: 0 }) continue;
                if (w.Operands[0] is RegOperand { Reg: var from } && holderRegs!.TryGetValue(from, out var at) && Equals(at.Root, root) && at.Delta == delta) continue;
                return false;
            }
            return true;
        }

        // --trace-escape: why the words a call was handed are dirty.
        static string DirtyWhy(FieldSummary? uses, HashSet<long> holds)
        {
            if (uses?.DirtyWhy is not { } why) return "";
            System.Text.StringBuilder said = new();
            foreach (var kv in why)
                if (holds.Contains(kv.Key)) said.Append("\n    +").Append(kv.Key).Append(": ").Append(kv.Value);
            return said.ToString();
        }

        // A HOLDER HANDED TO A CALL: a box -- a block made here and stamped
        // one, or a call's result that holds the object -- at its base, to
        // functions that each keep nothing of that argument and whose field
        // summary of it leaves every offset holding the object clean (not
        // let go, not overwritten with anything else). A runtime free of a
        // box gives back the box alone: a box has no owned fields. Or to one
        // that hands it back or a copy of its words (Copies): the result
        // holds the object where the box did.
        bool HolderCall(Instr i)
        {
            int first = i.Op == Opcode.CallIndirect ? 1 : 0;
            for (int o = 0; o < i.Operands.Count; o++)
            {
                if (Holding(i.Operands[o]) is not var (root, delta)) continue;
                // Memory that holds nothing of the object: nothing of it goes.
                if (!held!.TryGetValue(root, out HashSet<long>? holding) || holding.Count == 0) continue;
                // A FRAME BLOCK HANDED WHOLE TO A FUNCTION BY NAME -- a call-only
                // local function's environment, which is its closure
                // (Binder.ArrangeLocalFunctionEnvironment) -- is judged as a box
                // is: the callee keeps nothing of it, and its field summary
                // leaves every word holding the object clean. Its own memory,
                // so nothing to accept of how it was made.
                VReg? box = root as VReg;
                // Or AN OBJECT PROMOTED TO THE FRAME ("obj", PromoteIn), handed
                // whole to its own methods: what it holds goes with it as with
                // a box -- a register allocator whose constructor filled its
                // tables, run method by method.
                // Only for a child of no constant size, which no frame can
                // hold: one that has a size goes in the frame with its owner
                // (PromoteIn's frame children), better than freed after it.
                bool frameBlock = box is null && i.Op == Opcode.Call && i.Callee is not null && delta == 0
                    && (root is FrameSlot { Name: EnvironmentSlot }
                        || root is FrameSlot { Name: "obj" } && i.Operands[o].Type == IrTypes.Word
                           && source is { Op: Opcode.Call } made && IsAllocator(made.Callee) && made.Operands.Count > 0 && !ConstantSize(f, made.Operands[0], out _));
                if (!frameBlock && (o < first || delta != 0 || box is null || !Acceptable(box)))
                {
                    if (PromoteTrace is { } pt && f.Name.Contains(pt, StringComparison.Ordinal)) Console.Error.WriteLine($"holder {f.Name}: {i} operand {o} not a box's base ({root} +{delta})");
                    return false;
                }
                if (i.Op == Opcode.Call && i.Callee is Freer or HeldFreer && i.Operands.Count == 1) continue;
                // Or the library's spelling of that free, as an owned field's
                // old value (StorageFreed): the box alone, given back as by
                // Runtime.Free, and at once where it is its region's top.
                if (o == 0 && StorageFreed(i, writes ??= AnalysisCache.WritesOf(f)) is not null) continue;
                string[]? targets = i.Op == Opcode.Call ? (i.Callee is null ? null : new[] { i.Callee })
                    // On the receiver of a type known here: that type's method.
                    : o == first && TypedTargets(i, box!) is { } typed ? typed
                    : IndirectOverrides(i) is string[] found ? found
                    // Through the one function's address (Devirtualize's
                    // answer for a box it saw made): that function.
                    : i.Operands[0] is RegOperand { Reg: var method } && (writes ??= AnalysisCache.WritesOf(f)).TryGetValue(method, out WriteList known) && known.Count == 1
                      && known[0] is { Op: Opcode.Copy, Operands: [SymOperand { Name: var named, Offset: 0 }] } ? new[] { named } : null;
                // No method there in any type it is: never called with it.
                if (targets is { Length: 0 } && i.Op == Opcode.CallIndirect && o == first && box is not null && KindsOf(box) is { Length: > 0 }) continue;
                if (targets is not { Length: > 0 })
                {
                    if (PromoteTrace is { } pt && f.Name.Contains(pt, StringComparison.Ordinal)) Console.Error.WriteLine($"holder {f.Name}: {i} reaches nothing known");
                    return false;
                }
                HashSet<long> holds = held!.TryGetValue(root, out HashSet<long>? at) ? at : new();
                Stamp[]? boxKinds = box is null ? null : KindsOf(box);
                List<Stamp>? copiedAs = null;
                foreach (string t in targets)
                {
                    int p = o - first;
                    // HANDED BACK, OR A COPY OF ITS WORDS (Copies): an
                    // iterator's GetEnumerator. The result holds the object.
                    if (p == 0 && Copies(t) is Stamp[] copies) { if (box is null) return false; (copiedAs ??= new()).AddRange(copies); continue; }
                    bool keeps = !summaries.TryGetValue(t, out bool[]? summary) || p >= summary.Length || summary[p];
                    // What it does to the box's words: for the box's own
                    // types where those are known (TypedFields), so a call
                    // on it inside reaches its type's method alone.
                    FieldSummary? typedUses = boxKinds is { Length: > 0 } && (!keeps || _typedKeeps) ? _typedFieldsOf?.Invoke(t, p, boxKinds) : null;
                    // KEPT BY NOTHING, FOR THE BOX'S OWN TYPES: another unit's
                    // function the link read for them (LinkTyped), every use of
                    // the box there followed -- none kept, returned or stored.
                    if (keeps && _typedKeeps && typedUses is { Opaque: false }) keeps = false;
                    FieldSummary? uses = keeps ? null
                        : typedUses is not null ? typedUses
                        : _fieldsOf is not null && _fieldsOf.TryGetValue(t, out FieldSummary?[]? fields) && p < fields.Length ? fields[p] : null;
                    if (keeps || uses is not { Opaque: false } || holds.Any(uses.Dirty.Contains))
                    {
                        if (PromoteTrace is { } pt && f.Name.Contains(pt, StringComparison.Ordinal))
                            Console.Error.WriteLine($"holder {f.Name}: {i} to {t}:{p} keeps={keeps} summary={(summaries.TryGetValue(t, out bool[]? said) ? string.Concat(said.Select(b => b ? '1' : '0')) : "none")} fields={(uses is null ? "none" : uses.Opaque ? "opaque " + uses.Why : "dirty " + string.Join(",", uses.Dirty.Order()))} at {string.Join(",", holds.Order())}"
                                + DirtyWhy(uses, holds));
                        return false;
                    }
                }
                if (copiedAs is not null && i.Dest is { } result)
                {
                    // The box again, or a box the callee stamped with the
                    // same words: a holder of its own, at the same offsets.
                    if (defs.Count(result) > 1) return false;
                    Stamp[]? same = KindsOf(box!) is { } was ? was.Concat(copiedAs).Distinct().ToArray() : null;
                    foreach (long h in holds.ToList()) Hold(result, h);
                    HolderAlias(result, result, 0);
                    (boxes ??= new()).Add(result);
                    (kinds ??= new())[Canon(result)] = same;
                    if (flow.Escapes) return false;
                }
                // Its uses are the object's: it lives as long as they last.
                (handed ??= new()).Add(((RegOperand)i.Operands[o]).Reg);
            }
            return true;
        }

        // A frame slot's address, or a register only ever given one.
        static bool FrameAddress(Operand o, RegisterWrites writes)
        {
            if (o is SlotOperand) return true;
            return o is RegOperand { Reg: var r } && writes.TryGetValue(r, out WriteList ws) && ws.Count == 1
                && ws[0] is { Op: Opcode.Copy, Operands: [SlotOperand] };
        }

        // Whether every use of `r` makes a number of it or compares it, through
        // copies: shifts right, multiplies, mixes, divisions, comparisons.
        bool NumberOnly(VReg r, int depth)
        {
            if (depth > 4) return false;
            // Every reader, wherever it is: in a large function, only the
            // blocks listed as reading it and those reading what has no number.
            IEnumerable<Block> readersOf = index is null ? f.Blocks : Listed(index, index.Readers(r));
            foreach (Block nb in readersOf)
                foreach (Instr use in nb.Instrs)
                {
                    bool reads = false;
                    foreach (Operand o in use.Operands) if (o is RegOperand q && q.Reg == r) { reads = true; break; }
                    if (!reads) continue;
                    if (use.Op is Opcode.ShrS or Opcode.ShrU or Opcode.Mul or Opcode.Xor or Opcode.DivS or Opcode.DivU
                        or Opcode.RemS or Opcode.RemU || IrInfo.IsIntCompare(use.Op)) continue;
                    if (use.Op is Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 or Opcode.SExt32 && use.Dest is not null
                        && use.Dest != r && NumberOnly(use.Dest, depth + 1)) continue;
                    return false;
                }
            return true;
        }

        void Derive(VReg? d, bool borrowed = false)
        {
            if (d is null)
            {
                return;
            }
            if (borrowed)
            {
                // What a borrow holds is not known to be the object: it may
                // not join what is returned or owned as the object, nor a
                // register already taken to hold the object alone.
                if (returnable is not null && returnable.Contains(d) || joinable is not null && joinable.Contains(d)
                    || flow.Derived.Contains(d) && !flow.Borrowed.Contains(d))
                {
                    flow.Escapes = true;
                    return;
                }
            }
            if (flow.Derived.Contains(d))
            {
                return;
            }
            if (defs.Count(d) > 1 && (returnable is null || !returnable.Contains(d))
                && (joinable is null || !joinable.Contains(d)))
            {
                // A JOIN THAT IS ONLY EVER A NUMBER -- a hash's word, the
                // argument an inlined mixer took from each of three branches --
                // takes nothing anywhere: no escape, and nothing to follow.
                if (NumberOnly(d, 0)) return;
                (pending ??= new()).Add(d);
                return;
            }
            if (flow.Derived.Add(d))
            {
                Bears(d);
                if (borrowed) flow.Borrowed.Add(d);
                changed = true;
            }
        }
    }

    /// <summary>
    /// A string literal, named or through the one copy that loaded it: what
    /// `s ?? ""` joins with. It is static data, not a heap block, and its
    /// type owns no fields, so the frees an owner makes pass it by -- a
    /// register that holds either the object or a literal is as much the
    /// object's as one that holds either the object or null.
    /// </summary>
    private static bool Literal(Operand o, RegisterWrites writes)
    {
        if (o is RegOperand { Reg: var r } && writes.TryGetValue(r, out WriteList ws) && ws.Count == 1
            && ws[0] is { Op: Opcode.Copy, Operands.Count: 1 } load)
            o = load.Operands[0];
        return o is SymOperand { Name: var name } && name.StartsWith("str_", StringComparison.Ordinal);
    }

    /// <summary>
    /// The allocations a register written more than once joins, when every
    /// write is one of them (through copies) or null: each made once by a
    /// constant-sized allocation with a register of its own. Null otherwise.
    /// </summary>
    private List<Instr>? JoinedAllocations(Function f, VReg joined, long budget, List<VReg>? promoted = null)
    {
        RegisterWrites writes = new(f);
        if (!writes.TryGetValue(joined, out WriteList into) || into.Count < 2 || f.Params.Contains(joined)) return null;
        List<Instr> group = new();
        foreach (Instr w in into)
        {
            if (w.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32) || w.Operands.Count != 1) return null;
            if (w.Operands[0] is ImmOperand { Value: 0 }) continue;
            if (w.Operands[0] is not RegOperand { Reg: var from }) return null;
            Instr? made = null;
            for (int hop = 0; hop < 8; hop++)
            {
                if (!writes.TryGetValue(from, out WriteList ws) || ws.Count != 1 || f.Params.Contains(from)) return null;
                Instr d = ws[0];
                if (d.Op == Opcode.Call && IsAllocator(d.Callee)) { made = d; break; }
                // A member already given a frame slot (an earlier turn of
                // this): still one of the group, judged with it.
                if (d.Op == Opcode.Copy && d.Operands is [SlotOperand { Slot.Name: "obj" }] && promoted is not null)
                {
                    promoted.Add(from);
                    break;
                }
                if (d.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32) || d.Operands is not [RegOperand next]) return null;
                from = next.Reg;
            }
            if (made is null)
            {
                if (promoted is not null && promoted.Count > 0) continue;
                return null;
            }
            if (!ConstantSize(f, made.Operands[0], out long size) || size <= 0 || size > ObjectLimit || size > budget) return null;
            if (!group.Contains(made)) group.Add(made);
        }
        return group.Count + (promoted?.Count ?? 0) >= 2 && group.Count >= 1 ? group : null;
    }

    // ---- recursion ---------------------------------------------------------------------
    //
    // A FUNCTION IN A CYCLE OF CALLS used to be summarised before its callees
    // in the cycle were, and a callee with no summary lets everything escape:
    // every parameter anywhere in a recursive family escaped, whatever the
    // functions did with it. win32k's dispatcher is one such family -- a
    // call can make a callback, whose calls come back into it -- and every
    // object it handed a handler went to the collector on that ground alone.
    //
    // Whether a parameter escapes is a monotone question: a callee's
    // parameter escaping can only make more of the caller's escape. So a
    // cycle is solved as such questions are, to its least fixed point:
    // every parameter of the cycle starts as staying put, each function is
    // summarised again with what the others were found to do, until nothing
    // changes. A parameter that escapes somewhere on the cycle is found to,
    // however far round the cycle that is; one that only travels round it
    // does not. If a cycle does not settle within the bound (it always does:
    // each round can only turn answers from no to yes), it goes back to the
    // old answer, everything escaping.

    private const int CycleRounds = 64;

    private static bool CallsItself(Function f)
    {
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
                if (i.Op == Opcode.Call && i.Callee == f.Name) return true;
        return false;
    }

    /// <summary>
    /// The module's functions as the cycles of its call graph (Tarjan's
    /// strongly connected components), callees' cycles before their
    /// callers'; a function in no cycle is a cycle of one. Iterative, since
    /// a call chain can be deeper than a thread's stack.
    /// </summary>
    /// <summary>
    /// Each virtual call's possible callees (IndirectTargets), for the analyses
    /// that are static: set for the length of a run.
    /// </summary>
    [ThreadStatic] private static Dictionary<Instr, string[]>? _indirect;

    /// <summary>A unit's own overrides of each virtual call, for CallCycles' order alone (see Run).</summary>
    [ThreadStatic] private static Dictionary<Instr, string[]>? _orderIndirect;

    /// <summary>
    /// Per function, per parameter: whether it escapes only as the receiver
    /// of a delegate's Invoke (Instr.DelegateInvoke) -- Enumerable.Any's
    /// predicate. A closure the compiler made, handed to such a parameter,
    /// stays: its Invoke cannot let it go. Anything else handed there may be
    /// a class implementing the interface by hand, and escapes as before.
    /// </summary>
    [ThreadStatic] private static Dictionary<string, bool[]>? _invokeOnly;
    /// <summary>
    /// The flow graph Reaches last built, for the function it was built of.
    ///
    /// ONE, NOT ONE A FUNCTION. Every function the run asked about kept its
    /// graph to the end of the run -- the unit's blocks again as edge arrays,
    /// for all of its functions at once -- where the questions come a
    /// function at a time: a function with many stores asks for every pair,
    /// and then the next function is asked about. A graph is only its
    /// blocks' edges, which nothing in the run changes (it adds frees, never
    /// a block or a branch), so one built again is the one that was kept.
    /// </summary>
    [ThreadStatic] private static Cfg? _reachGraphs;

    private static Cfg ReachGraph(Function f)
    {
        if (_reachGraphs is { } kept && kept.Function == f) return kept;
        return _reachGraphs = new Cfg(f);
    }
    /// <summary>--alloc-report: why each virtual call it could not resolve was left.</summary>
    [ThreadStatic] private static List<string>? _unresolvedWhy;

    /// <summary>
    /// A VIRTUAL CALL IS EVERY OVERRIDE IT CAN REACH. The call loads the
    /// object's descriptor from its first word, the method from a slot at a
    /// fixed offset in it, and calls that with the object first. Over a whole
    /// program every descriptor is here, so the methods a call can reach are
    /// the ones every descriptor holds at that slot, and its summary is theirs
    /// together: an argument escapes if it escapes in any of them. Only for a
    /// whole program -- a library's descriptors are not all its consumers' --
    /// and only for the call shape just described; any other indirect call is
    /// left unresolved, and an escape, as before.
    /// </summary>
    /// <summary>
    /// A VIRTUAL CALL IN A UNIT THAT IS NOT THE WHOLE PROGRAM names every
    /// override it can reach by one symbol no unit defines: its declaring type
    /// and slot. A condition on it (EscapeHints) is a condition on each of
    /// them together, which the link resolves from every descriptor in the
    /// image (Lto.VirtualTargets) and answers as for any function.
    /// </summary>
    public const string VirtualPrefix = "__virtual:";

    /// <summary>The frame slot a method's call-only local functions share (Lowering, LocalEnvironment): the only frame block the holder rules let a call take whole.</summary>
    public const string EnvironmentSlot = "env";

    public static string VirtualCallee(string declaring, long slot) => VirtualPrefix + declaring + "+" + slot;

    /// <summary>
    /// The same, on a receiver known to be of class <paramref name="within"/>
    /// or one derived from it (`@` and its descriptor): a parameter declared
    /// as that class (Function.ParamClasses), which the link answers from
    /// that class's descriptors alone (Lto.VirtualTargets.Parse).
    /// </summary>
    public static string VirtualCallee(string declaring, string within, long slot) => VirtualPrefix + declaring + "@" + within + "+" + slot;

    /// <summary>
    /// The call's declaring type and slot, when it has the shape of a virtual
    /// call: the method loaded from the object's own descriptor, the object
    /// passed first. <paramref name="single"/> maps each register written once
    /// to its instruction; <paramref name="many"/> holds those written more.
    /// </summary>
    private static (string Declaring, long Slot)? VirtualSlot(Instr i, Dictionary<VReg, Instr> single, HashSet<VReg> many)
    {
        if (i.Op != Opcode.CallIndirect || i.Operands.Count < 2 || i.DispatchType is not string declaring
            || i.Operands[0] is not RegOperand { Reg: var target } || i.Operands[1] is not RegOperand { Reg: var self }
            || many.Contains(target) || !single.TryGetValue(target, out Instr? method)
            || !IrInfo.IsSlotRead(method) || method.Operands[0] is not RegOperand { Reg: var table }
            || many.Contains(table) || !single.TryGetValue(table, out Instr? header)
            || header.Op != Opcode.Load || header.Offset != 0 || header.Operands.Count < 1
            || header.Operands[0] is not RegOperand { Reg: var from } || Origin(from) != Origin(self)) return null;
        return (declaring, method.Offset);

        // The same object through the copies an inlined helper makes of its
        // argument (KeyHash's, in a comparer's GetHashCode).
        VReg Origin(VReg r)
        {
            for (int hops = 0; hops < 8 && !many.Contains(r) && single.TryGetValue(r, out Instr? d)
                 && d.Op is Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 && d.Operands[0] is RegOperand { Reg: var next }; hops++)
                r = next;
            return r;
        }
    }

    /// <summary>
    /// Every virtual call of a unit's functions, each to its one symbol for
    /// all its overrides (VirtualCallee); only those <paramref name="known"/>
    /// admits, when it is given -- the ones the link has an answer for.
    /// </summary>
    internal static Dictionary<Instr, string[]> VirtualCallees(IEnumerable<Function> functions, Func<string, bool>? known = null)
    {
        Dictionary<Instr, string[]> result = new(ReferenceEqualityComparer.Instance);
        foreach (Function f in functions)
        {
            Dictionary<VReg, Instr> single = new();
            HashSet<VReg> many = new();
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                    if (i.Dest is not null && !single.TryAdd(i.Dest, i)) many.Add(i.Dest);
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                {
                    if (i.Op == Opcode.CallIndirect && PromoteTrace is { } tv && f.Name.Contains(tv, StringComparison.Ordinal))
                        Console.Error.WriteLine($"virtual {f.Name}: {i} dispatch={i.DispatchType} slot={VirtualSlot(i, single, many)}");
                    if (i.Op == Opcode.CallIndirect && VirtualSlot(i, single, many) is var (declaring, slot))
                    {
                        // ON A CLASS PARAMETER NOTHING HERE WRITES: what the
                        // caller passed, of that class or one derived from
                        // it, whatever overrides the rest of the program has.
                        string name = ReceiverClass(f, i, single, many) is string within
                            ? VirtualCallee(declaring, within, slot) : VirtualCallee(declaring, slot);
                        // A NAME THE LINK DID NOT ANSWER, its plain one may be:
                        // every override of the slot, more than the `@` name's
                        // targets and so as sound (an inlined body's call, named
                        // by the function it now sits in).
                        if (known is null || known(name)) result[i] = new[] { name };
                        else if (VirtualTargets.Plain(name) is var plain && known(plain)) result[i] = new[] { plain };
                    }
                }
        }
        return result;
    }

    internal static Dictionary<Instr, string[]>? IndirectTargetsOf(Module m, Dictionary<string, Function> byName) => IndirectTargets(m, byName);

    /// <summary>
    /// The class a virtual call's receiver is declared as, where it is a
    /// class parameter of `f` nothing in it writes (Function.ParamClasses),
    /// through the copies an inlined body makes of it; null otherwise.
    /// </summary>
    private static string? ReceiverClass(Function f, Instr call, Dictionary<VReg, Instr> single, HashSet<VReg> many)
    {
        if (f.ParamClasses is not { Count: > 0 } classes || call.Operands.Count < 2 || call.Operands[1] is not RegOperand { Reg: var r }) return null;
        for (int hops = 0; hops < 8; hops++)
        {
            if (classes.TryGetValue(r, out string[]? chain))
                return single.ContainsKey(r) || many.Contains(r) ? null : chain[^1];
            if (many.Contains(r) || !single.TryGetValue(r, out Instr? d)
                || d.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32) || d.Operands is not [RegOperand { Reg: var next }]) return null;
            r = next;
        }
        return null;
    }

    private static Dictionary<Instr, string[]>? IndirectTargets(Module m, Dictionary<string, Function> byName, bool ordering = false)
    {
        // Not the whole program: each virtual call stands for its overrides
        // under one name, for the link to answer (VirtualCallees).
        // A unit of a program the link will finish (LeavesLinkHints) names its
        // virtual calls too: an argument handed through an interface -- a key
        // to a dictionary's comparer -- is then a condition on every override,
        // which the link answers, not an escape no unit can take back.
        // For the ORDER of the summaries alone (CallCycles, `ordering`), the
        // overrides this module has, worked out below as for a whole program.
        if (!ordering && (m.PreserveExports || m.Entry is null)) return m.PreserveExports || m.LeavesLinkHints ? VirtualCallees(m.Functions) : null;

        // Where in a descriptor its methods begin: the offsets objects are
        // stamped with (`store @t_Type+48` into the new object's first word).
        HashSet<long> bases = new();
        foreach (Function f in m.Functions)
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                    if (i.Op == Opcode.Store && i.Offset == 0 && i.Operands.Count >= 2
                        && i.Operands[1] is SymOperand { Name: var t, Offset: var at } && IsDescriptor(t))
                        bases.Add(at);
        if (bases.Count == 0) return null;
        // Every kind of object's descriptor: a class's, an array's or a
        // string's, a boxed primitive's, a boxed struct's. An interface call
        // lands on any of them that implements it.
        List<DataItem> descriptors = m.Data.Where(d => IsDescriptor(d.Name)).ToList();
        // A type's descriptor names its ancestors (what `is` tests read), so
        // the descriptors of a type and its subclasses are the ones that are
        // it or name it. Slot offsets are each hierarchy's own: the same
        // offset is another method entirely in an unrelated class.
        Dictionary<string, DataItem> items = new(StringComparer.Ordinal);
        foreach (DataItem d in m.Data) items[d.Name] = d;
        // A type's ancestry: the classes and interfaces its tables name.
        // The whole chain, not only what one table lists: a missed ancestor
        // would drop an override from a call's targets, and the summary would
        // then be wrong rather than cautious.
        Dictionary<string, HashSet<string>> ancestry = new(StringComparer.Ordinal);
        HashSet<string> Ancestors(string type) =>
            ancestry.TryGetValue(type, out HashSet<string>? known) ? known : ancestry[type] = Ancestry(items, type);
        Dictionary<(string, long), string[]> bySlot = new();
        // WHAT THE PROGRAM CAN MAKE AN OBJECT OF, worked out below (Rta):
        // a descriptor that only data nothing reaches names -- a type kept
        // for its own type record, as List<DictionaryEntry> -- has no
        // objects, and answers no call.
        HashSet<string> madeTypes = new(StringComparer.Ordinal);
        bool Made(DataItem d) => madeTypes.Contains(d.Name);

        // WHETHER A SLOT HAS A TYPE THAT ANSWERS IT IN NO TABLE (MayAnswer:
        // an array's sequence faces, a box's or a string's system
        // interfaces): an empty slot is then a call this cannot see the
        // targets of. Without one, an empty slot is a call no object can take.
        HashSet<(string, long)> faced = new();
        string[] Slot(string declaring, long slot)
        {
            if (bySlot.TryGetValue((declaring, slot), out string[]? known)) return known;
            HashSet<string> found = new(StringComparer.Ordinal);
            // Every object is an object: a call declared on it reaches the
            // slot of every descriptor, whatever its ancestry lists.
            bool everyType = declaring == "t_object";
            foreach (DataItem d in descriptors)
            {
                // A box or a string answers its system interfaces in no
                // table of it (VirtualTargets.MayAnswer).
                // A shared generic's face is any instantiation's (VirtualTargets.Answers).
                if (!everyType && !Corsac.Lang.Lto.VirtualTargets.Answers(Ancestors(d.Name), declaring) && !Corsac.Lang.Lto.VirtualTargets.MayAnswer(d.Name, declaring)) continue;
                // A type no code makes an object of (Made) is no call's target:
                // List<DictionaryEntry>'s FreeStorage, reached from Runtime.Free,
                // kept a collector for a program that needs none (1821).
                if (!Made(d) && !Corsac.Lang.Lto.VirtualTargets.MayAnswer(d.Name, declaring)) continue;
                if (Corsac.Lang.Lto.VirtualTargets.MayAnswer(d.Name, declaring)) faced.Add((declaring, slot));
                foreach (DataReloc r in d.Relocs)
                    if (r.Addend == 0 && bases.Contains(r.Offset - slot)) found.Add(r.Symbol);
            }
            return bySlot[(declaring, slot)] = found.ToArray();
        }


        // THE TYPES MADE, BY WHAT RUNS (rapid type analysis): from the entry,
        // the static initialisers and the runtime's own routines (the calls
        // the lifetime passes and the backend add are to them), each function
        // reached reaches what it calls and names. A descriptor named by
        // reached code, or by data reached that is not a descriptor -- a
        // static object laid out in advance, a type's record -- is made; one
        // named only as another's ancestor is not. A descriptor's methods are
        // reached only through the virtual calls of reached code, each to
        // the slot of the types made so far, until nothing new is reached.
        // Code that nothing runs makes nothing: a never-run library routine
        // that builds a List<DictionaryEntry> kept FreeStorage a target of
        // Runtime.Free's call, and with it a collector (1821).
        {
            HashSet<string> reachedNames = new(StringComparer.Ordinal);
            Stack<string> work = new();
            HashSet<(string, long)> virtualCalls = new();
            void Reach(string name, bool fromDescriptor)
            {
                if (byName.ContainsKey(name))
                {
                    if (!fromDescriptor && reachedNames.Add(name)) work.Push(name);
                    return;
                }
                if (!items.TryGetValue(name, out DataItem? item)) return;
                bool descriptor = IsDescriptor(name);
                if (descriptor && !fromDescriptor) madeTypes.Add(name);
                if (!reachedNames.Add(name)) return;
                foreach (DataReloc r in item.Relocs) Reach(r.Symbol, descriptor);
            }
            if (m.Entry is not null) Reach(m.Entry, false);
            // A library's, for the order alone: every function may be called.
            if (ordering && m.Entry is null) foreach (Function f in m.Functions) Reach(f.Name, false);
            foreach (Function f in m.Functions)
                if (f.Name.Contains("StaticInit$", StringComparison.Ordinal)
                    || f.Name.StartsWith("m_Runtime_", StringComparison.Ordinal) || f.Name.StartsWith("m_Gc_", StringComparison.Ordinal))
                    Reach(f.Name, false);
            int round = 0;
            while (true)
            {
                while (work.TryPop(out string? name))
                {
                    Function g = byName[name];
                    Dictionary<VReg, Instr> single = new();
                    HashSet<VReg> many = new();
                    foreach (Block b in g.Blocks)
                        foreach (Instr i in b.Instrs)
                            if (i.Dest is not null && !single.TryAdd(i.Dest, i)) many.Add(i.Dest);
                    foreach (Block b in g.Blocks)
                        foreach (Instr i in b.Instrs)
                        {
                            if (i.Callee is not null) Reach(i.Callee, false);
                            foreach (Operand o in i.Operands) if (o is SymOperand sym) Reach(sym.Name, false);
                            if (i.Op == Opcode.CallIndirect && VirtualSlot(i, single, many) is var (declaring, slot)) virtualCalls.Add((declaring, slot));
                        }
                }
                // Each virtual call, against the types made so far.
                int before = reachedNames.Count + madeTypes.Count;
                bySlot.Clear();
                foreach ((string declaring, long slot) in virtualCalls.ToList())
                    foreach (string target in Slot(declaring, slot)) Reach(target, false);
                if (work.Count == 0 && reachedNames.Count + madeTypes.Count == before) break;
                if (++round > 10000) throw new InvalidOperationException(m.Name + ": the types a program makes did not settle");
            }
            bySlot.Clear();
        }

        Dictionary<Instr, string[]> result = new(ReferenceEqualityComparer.Instance);
        Dictionary<string, bool> instantiated = new(StringComparer.Ordinal);
        foreach (Function f in m.Functions)
        {
            Dictionary<VReg, Instr> single = new();
            HashSet<VReg> many = new();
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                    if (i.Dest is not null && !single.TryAdd(i.Dest, i)) many.Add(i.Dest);
            bool traced = PromoteTrace is { } pt && f.Name.Contains(pt, StringComparison.Ordinal);
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                {
                    if (i.Op != Opcode.CallIndirect || i.Operands.Count < 2
                        || i.Operands[0] is not RegOperand { Reg: var target } || i.Operands[1] is not RegOperand { Reg: var self }
                        || many.Contains(target) || !single.TryGetValue(target, out Instr? method)
                        || !IrInfo.IsSlotRead(method) || method.Operands[0] is not RegOperand { Reg: var table }
                        || many.Contains(table) || !single.TryGetValue(table, out Instr? header)
                        || header.Op != Opcode.Load || header.Offset != 0 || header.Operands.Count < 1
                        || header.Operands[0] is not RegOperand { Reg: var from } || from != self)
                    {
                        if (traced && i.Op == Opcode.CallIndirect) Console.Error.WriteLine($"targets {f.Name}: {i} not a table call");
                        continue;
                    }
                    if (i.DispatchType is not string declaring)
                    {
                        if (traced) Console.Error.WriteLine($"targets {f.Name}: {i} no dispatch type");
                        continue;
                    }
                    // NO OBJECT OF THE TYPE EXISTS: no descriptor of an
                    // object the program can make (Made) is it or derives
                    // from it -- an interface the library tests for and
                    // nothing made implements -- so the call is never made,
                    // and calls nothing.
                    if (!instantiated.TryGetValue(declaring, out bool made))
                        instantiated[declaring] = made = declaring == "t_object"
                            || descriptors.Any(d => Corsac.Lang.Lto.VirtualTargets.MayAnswer(d.Name, declaring)
                                || Made(d) && Corsac.Lang.Lto.VirtualTargets.Answers(Ancestors(d.Name), declaring));
                    if (!made)
                    {
                        if (traced) Console.Error.WriteLine($"targets {f.Name}: {i} {declaring}: no object of the type");
                        result[i] = Array.Empty<string>();
                        continue;
                    }
                    string[] targets = Slot(declaring, method.Offset);
                    // A SLOT NO TYPE MADE FILLS, where no type answers the
                    // interface outside its table (MayAnswer: an array's
                    // faces, a box's or a string's system interfaces), reaches
                    // nothing. A concrete class fills every slot of every
                    // interface it lists (Binder.AssignSlots), so only a type
                    // with no objects answered: an abstract one an `is`
                    // names, which looks made (__RectangularArray, named by
                    // Array.Rank). Left unresolved, one such call reaches
                    // every method of every live type, and a collector (1821).
                    // The link answers an unfilled slot the same way
                    // (VirtualTargets.Index.Targets).
                    if (targets.Length == 0 && !faced.Contains((declaring, method.Offset)))
                    {
                        if (traced) Console.Error.WriteLine($"targets {f.Name}: {i} {declaring}+{method.Offset}: no made type fills it");
                        result[i] = Array.Empty<string>();
                        continue;
                    }
                    // A slot no descriptor fills is not a call this knows.
                    if (targets.Length == 0 || targets.Any(t => !byName.ContainsKey(t)))
                    {
                        _unresolvedWhy?.Add($"{f.Name} {declaring}+{method.Offset}: "
                            + (targets.Length == 0 ? "no descriptor fills the slot" : "not code: " + string.Join(",", targets.Where(t => !byName.ContainsKey(t)).Take(4))));
                        continue;
                    }
                    if (traced) Console.Error.WriteLine($"targets {f.Name}: {i} {declaring}+{method.Offset} -> {string.Join(",", targets.Order(StringComparer.Ordinal))}");
                    result[i] = targets;
                }
        }
        return result;
    }

    private static List<List<Function>> CallCycles(Module m, Dictionary<string, Function> byName)
    {
        List<List<Function>> result = new();
        Dictionary<Function, int> index = new(), low = new();
        HashSet<Function> onStack = new();
        Stack<Function> stack = new();
        int next = 0;
        Dictionary<Function, List<Function>> callees = new();
        foreach (Function f in m.Functions)
        {
            List<Function> list = new();
            HashSet<Function> seen = new();
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                {
                    if (i.Op == Opcode.Call && i.Callee is not null && byName.TryGetValue(i.Callee, out Function? c) && seen.Add(c))
                        list.Add(c);
                    // A virtual call's overrides are its callees too, so they
                    // are summarised before it is.
                    else if (i.Op == Opcode.CallIndirect)
                    {
                        if (_indirect is not null && _indirect.TryGetValue(i, out string[]? targets))
                            foreach (string t in targets)
                                if (byName.TryGetValue(t, out Function? o) && seen.Add(o)) list.Add(o);
                        if (_orderIndirect is not null && _orderIndirect.TryGetValue(i, out string[]? own))
                            foreach (string t in own)
                                if (byName.TryGetValue(t, out Function? o) && seen.Add(o)) list.Add(o);
                    }
                }
            callees[f] = list;
        }
        foreach (Function root in m.Functions)
        {
            if (index.ContainsKey(root)) continue;
            Stack<(Function F, int Next)> work = new();
            work.Push((root, 0));
            index[root] = low[root] = next++;
            stack.Push(root); onStack.Add(root);
            while (work.Count > 0)
            {
                (Function f, int at) = work.Pop();
                List<Function> outs = callees[f];
                if (at < outs.Count)
                {
                    work.Push((f, at + 1));
                    Function c = outs[at];
                    if (!index.ContainsKey(c))
                    {
                        index[c] = low[c] = next++;
                        stack.Push(c); onStack.Add(c);
                        work.Push((c, 0));
                    }
                    else if (onStack.Contains(c))
                    {
                        low[f] = Math.Min(low[f], index[c]);
                    }
                    continue;
                }
                // f is finished: its low link goes to whoever called it.
                if (work.Count > 0)
                {
                    Function parent = work.Peek().F;
                    low[parent] = Math.Min(low[parent], low[f]);
                }
                if (low[f] == index[f])
                {
                    List<Function> cycle = new();
                    Function w;
                    do { w = stack.Pop(); onStack.Remove(w); cycle.Add(w); } while (w != f);
                    result.Add(cycle);
                }
            }
        }
        return result;
    }

    /// <summary>For each parameter: whether the function lets it escape. Returning it counts.</summary>
    // ---- promotion -----------------------------------------------------------------

    private static List<Block> PromotionOrder(Function f)
    {
        // Spend a bounded frame budget on repeatedly executed allocations
        // before one-time setup. This is only a selection heuristic: no IR
        // moves, and every escape, renewal and liveness proof still runs.
        // The function's graph as the lifetime rules keep it (AnalysisCache),
        // with its dominators, shared with the liveness and definitions.
        Cfg cfg = AnalysisCache.CfgOf(f);
        if (cfg.Roots.Count != 1) return f.Blocks.ToList();
        Dictionary<Block, int> depth = new();
        foreach (Block header in f.Blocks)
        {
            Block[] latches = cfg.Preds(header).Where(p => cfg.Dominates(header, p)).ToArray();
            if (latches.Length == 0) continue;
            HashSet<Block> loop = new() { header };
            Stack<Block> work = new(latches);
            while (work.TryPop(out Block? block))
                if (loop.Add(block)) foreach (Block pred in cfg.Preds(block)) work.Push(pred);
            if (loop.Any(b => !cfg.Dominates(header, b))) continue;
            foreach (Block block in loop) depth[block] = depth.GetValueOrDefault(block) + 1;
        }
        // Stable ties preserve the existing owner-before-child opportunity.
        return f.Blocks.OrderByDescending(b => depth.GetValueOrDefault(b)).ToList();
    }

    /// <summary>
    /// The allocations' results among a join's writes, through copies and
    /// through the joins it is written from, whatever their other writes are.
    /// </summary>
    private static List<VReg>? FreshWrites(Function f, VReg joined)
    {
        RegisterWrites writes = new(f);
        if (!writes.TryGetValue(joined, out WriteList top) || top.Count < 2) return null;
        List<VReg> made = new();
        HashSet<VReg> seen = new();
        void Walk(VReg r, int depth)
        {
            if (depth > 8 || !seen.Add(r) || !writes.TryGetValue(r, out WriteList list)) return;
            foreach (Instr d in list)
            {
                if (d.Op == Opcode.Call && IsAllocator(d.Callee)) { if (!made.Contains(d.Dest!)) made.Add(d.Dest!); continue; }
                if (d.Op is Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 && d.Operands[0] is RegOperand next) Walk(next.Reg, depth + 1);
            }
        }
        Walk(joined, 0);
        return made;
    }

    /// <summary>The allocations' results a join holds, when every write of it is one (WrittenOnlyFresh).</summary>
    private static List<VReg>? FreshGroup(Function f, VReg joined)
    {
        if (!WrittenOnlyFresh(f, joined)) return null;
        Dictionary<VReg, Instr> single = new();
        HashSet<VReg> many = new();
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
                if (i.Dest is { } d && !ReferenceEquals(d, joined) && !single.TryAdd(d, i)) many.Add(d);
        List<VReg> group = new();
        foreach (Block b in f.Blocks)
            foreach (Instr w in b.Instrs)
            {
                if (!ReferenceEquals(w.Dest, joined) || w.Operands[0] is not RegOperand from) continue;
                VReg r = from.Reg;
                for (int depth = 0; depth < 8 && !many.Contains(r) && single.TryGetValue(r, out Instr? d); depth++)
                {
                    if (d.Op == Opcode.Call && IsAllocator(d.Callee)) { if (!group.Contains(d.Dest!)) group.Add(d.Dest!); break; }
                    if (d.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32) || d.Operands[0] is not RegOperand next) break;
                    r = next.Reg;
                }
            }
        return group.Count > 1 ? group : null;
    }

    /// <summary>Whether every write of the register is a copy of an allocation's result (or null).</summary>
    private static bool WrittenOnlyFresh(Function f, VReg joined)
    {
        Dictionary<VReg, Instr> single = new();
        HashSet<VReg> many = new();
        List<Instr> writes = new();
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
            {
                if (i.Dest is not { } d) continue;
                if (ReferenceEquals(d, joined)) writes.Add(i);
                else if (!single.TryAdd(d, i)) many.Add(d);
            }
        if (writes.Count < 2) return false;
        foreach (Instr w in writes)
        {
            if (w.Op == Opcode.Copy && w.Operands[0] is ImmOperand { Value: 0 }) continue;
            if (w.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32) || w.Operands[0] is not RegOperand from) return false;
            VReg r = from.Reg;
            bool made = false;
            for (int depth = 0; depth < 8 && !many.Contains(r) && single.TryGetValue(r, out Instr? d); depth++)
            {
                if (d.Op == Opcode.Call && IsAllocator(d.Callee)) { made = true; break; }
                if (d.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32) || d.Operands[0] is not RegOperand next) break;
                r = next.Reg;
            }
            if (!made) return false;
        }
        return true;
    }

    /// <summary>--trace-escape FUNCTION: each allocation PromoteIn looks at there, and what it decided.</summary>
    /// <summary>--trace-escape NAME: the functions whose decisions are said (Driver.Run).</summary>
    internal static string? PromoteTrace;

    private void PromoteIn(Function f, Dictionary<string, bool[]> summaries, bool canFree, OwnedFieldEscape fields)
    {
        // AN ASYNC BODY'S OR AN ITERATOR'S FRAME does not outlive a
        // suspension, and an object held across one would be gone when it
        // resumed -- so an object that IS held across one is left alone, and
        // one dead before every suspension is promoted or owned as anywhere
        // else (SuspendsWhileLive). Refusing the whole body left every
        // `yield return (a, b)` a tuple of the heap, one per element.
        bool coroutine = f.Async is not null;

        if (canFree && !coroutine) OwnFreshResults(f, summaries);
        // The function's addresses scanned once while this only asks of it,
        // and again after each change it makes (OwnedFieldEscape.Cache).
        OwnedFieldEscape.Cache(f);
        try { PromoteInCore(f, summaries, canFree, fields, coroutine); }
        finally { OwnedFieldEscape.Uncache(); }
    }

    private void PromoteInCore(Function f, Dictionary<string, bool[]> summaries, bool canFree, OwnedFieldEscape fields, bool coroutine)
    {

        int budget = FrameBudget;
        // ONE ANALYSIS FOR THE WHOLE FUNCTION. Promoting an allocation or
        // owning one adds registers, slots and frees of its own and takes
        // away the allocator call's read of its size; no block is added, no
        // older register gains a definition, and the only older register
        // gaining a read is the owned object's own, just after it is made,
        // which no other allocation derives from. So what liveness
        // and the definition counts said before stays right, or errs toward
        // live, for every register a later candidate is judged on. Made again
        // after each promotion, a whole kernel in one module spent its build
        // solving liveness once per object.
        Liveness? liveness = null;
        HashSet<VReg>? pads = null;
        Defs? defs = null;
        UseIndex? uses = null;
        HashSet<Block>? repeating = null;
        List<OwnedFieldEscape.Owner> owners = new();

        // TWICE, WHEN AN OWNER CAME LATE: an object stored into another the
        // function makes after it -- a List a foreach's enumerator holds --
        // is judged before its owner is promoted, and is anchored to it only
        // on a second look. Nothing is hinted the second time round.
        HashSet<Instr>? anchorLater = null;
        for (int sweep = 0; sweep < 2; sweep++)
        {
        if (sweep == 1 && (anchorLater is null || owners.Count == 0)) break;
        foreach (Block b in AnalysisCache.Kept(f, AnalysisCache.PromotionOrder, PromotionOrder))
        {
            for (int k = 0; k < b.Instrs.Count; k++)
            {
                Instr i = b.Instrs[k];
                if (i.Op != Opcode.Call || !IsAllocator(i.Callee) || i.Dest is null || i.Operands.Count != 1
                    || _owned.Contains(i) || sweep == 1 && !anchorLater!.Contains(i))
                {
                    continue;
                }

                bool sized = ConstantSize(f, i.Operands[0], out long size)
                             && size > 0 && size <= ObjectLimit && size <= budget;
                bool tracing = PromoteTrace is { } pt && f.Name.Contains(pt, StringComparison.Ordinal);
                if (tracing) Console.Error.WriteLine($"promote {f.Name}: {i} sized={sized} canFree={canFree}");
                if (!sized && !canFree)
                {
                    continue;
                }

                _oneRoot[0] = i.Dest;
                Flow flow = Analyse(f, _oneRoot, summaries, i, closure: IsClosure(f, i));
                OwnedFieldEscape.Owner promotedOwner = new() { Block = b, Root = i.Dest, Bytes = size, Stamp = ClosureStamp(f, i) };
                promotedOwner.Aliases.Add(i.Dest);
                bool canAnchor = true;
                defs ??= flow.Escapes && sized && owners.Count != 0 ? AnalysisCache.DefsOf(f) : null;
                if (flow.Escapes && sized && owners.Count != 0 && defs!.IsSingle(i.Dest))
                {
                    HashSet<VReg> roots = new() { i.Dest };
                    HashSet<Instr> stores = new();
                    Defs fieldDefs = defs;
                    for (int attempt = 0; attempt < 16 && flow.Escapes; attempt++)
                    {
                        bool added = false;
                        foreach (var owner in owners)
                        {
                            // The owner must be freshly made on every execution
                            // of this child allocation, including loop iterations.
                            // Across blocks, every cycle back to the child must
                            // pass through the owner creation again. An owner
                            // outside an inner allocation loop does not qualify.
                            if (!fieldDefs.IsSingle(owner.Root)
                                || !OwnedFieldEscape.OwnerRenews(fieldDefs.Cfg, owner.Block, b))
                            {
                                if (tracing) Console.Error.WriteLine($"promote {f.Name}: {i} owner {owner.Root} single={fieldDefs.IsSingle(owner.Root)} renews={OwnedFieldEscape.OwnerRenews(fieldDefs.Cfg, owner.Block, b)}");
                                continue;
                            }
                            var addresses = OwnedFieldEscape.Addresses(f, owner.Aliases);
                            // A store of something derived reads it: in a large
                            // function, only the blocks that read what is derived.
                            BlockReaders? storeIndex = AnalysisCache.ReadersOf(f);
                            IEnumerable<Block> storeBlocks = storeIndex is null ? f.Blocks
                                : Listed(storeIndex, null, flow.Derived.Select(storeIndex.Readers).Where(l => l is not null).SelectMany(l => l!).ToList());
                            foreach (var targetBlock in storeBlocks)
                            foreach (Instr store in targetBlock.Instrs)
                            {
                                if (store.Op != Opcode.Store || stores.Contains(store) || store.Size != IrTypes.Word.Bytes()
                                    || !fieldDefs.Cfg.Dominates(b, targetBlock)
                                    || (targetBlock == b && targetBlock.Instrs.IndexOf(store) <= k)
                                    || store.Operands[1] is not RegOperand value || !flow.Derived.Contains(value.Reg)
                                    || store.Operands[0] is not RegOperand address || !addresses.TryGetValue(address.Reg, out long offset)
                                    || offset < 0 || store.Offset < 0 || offset > owner.Bytes - store.Offset) continue;
                                long field = offset + store.Offset;
                                if (field > owner.Bytes - store.Size) continue;
                                HashSet<VReg> loaded = new();
                                OwnedFieldEscape.Field referenceField = new(field, store.Size);
                                if (!fields.ReadsOwner(f, owner, new[] { referenceField }, loaded))
                                {
                                    if (tracing) Console.Error.WriteLine($"promote {f.Name}: {i} owner {owner.Root} field +{field}: a read of it goes further, at {OwnedFieldEscape.LastRefusal}");
                                    continue;
                                }
                                var childAddresses = OwnedFieldEscape.Addresses(f, promotedOwner.Aliases);
                                if (!childAddresses.TryGetValue(value.Reg, out long childOffset) || childOffset != 0)
                                    canAnchor = false;
                                promotedOwner.Aliases.UnionWith(loaded);
                                promotedOwner.Stores.Add(store);
                                promotedOwner.Parents.Add((owner, referenceField));
                                stores.Add(store); roots.UnionWith(loaded); added = true;
                            }
                        }
                        if (!added) break;
                        flow = Analyse(f, roots, summaries, i, stores);
                    }
                }
                // OBJECTS JOINED ONLY WITH EACH OTHER -- `c ? new A() : new A()`,
                // a span of one literal or another -- are one object as far as
                // anything after the join can tell, and are judged together:
                // if none of them escapes, each gets a slot of its own.
                // A list of its own only when there is a join to fill it: an
                // empty one read-only for every other allocation judged.
                List<VReg> promotedMembers = NoMembers;
                if (flow.Escapes && sized && flow.Why is { Op: Opcode.Copy, Dest: { } joined }
                    && JoinedAllocations(f, joined, budget, promotedMembers = new List<VReg>()) is { } group && group.Contains(i))
                {
                    Flow together = Analyse(f, group.Select(g => g.Dest!).Concat(promotedMembers).ToList(), summaries, i);
                    if (!together.Escapes) flow = together;
                }
                bool judgedWithGroup = false;
                // A HEAP OBJECT JOINED WITH OTHERS EACH MADE HERE -- an inlined
                // factory's paths (an iterator over a List, an array, anything
                // else) writing one result -- is followed through the join:
                // each is owned on its own (its own slot), so whichever one
                // the join holds is freed once.
                if (flow.Escapes && !sized && flow.Why is { Op: Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32, Dest: { } heapJoin }
                    && FreshGroup(f, heapJoin) is { } heapGroup && heapGroup.Contains(i.Dest))
                {
                    // Judged together, as JoinedAllocations judges sized ones:
                    // what each join after it holds -- the enumerator each one's
                    // GetEnumerator hands back -- is then one of the group's.
                    Flow together = Analyse(f, heapGroup, summaries, i, closure: IsClosure(f, i));
                    judgedWithGroup = true;
                    // And the objects made here that a later join takes in with
                    // them: an inlined GetEnumerator's copy of a started iterator.
                    for (int widen = 0; widen < 4 && together.Escapes && together.Why is { Op: Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32, Dest: { } later }
                         && FreshWrites(f, later) is { Count: > 0 } more && more.Any(m => !heapGroup.Contains(m)); widen++)
                    {
                        foreach (VReg m in more) if (!heapGroup.Contains(m)) heapGroup.Add(m);
                        together = Analyse(f, heapGroup, summaries, i, closure: IsClosure(f, i));
                    }
                    if (tracing) Console.Error.WriteLine($"promote {f.Name}: {i} with its group of {heapGroup.Count}: escapes={together.Escapes} via {together.Why}");
                    if (!together.Escapes) flow = together;
                }
                if (tracing) Console.Error.WriteLine($"promote {f.Name}: {i} escapes={flow.Escapes} via {flow.Why}");
                if (flow.Escapes)
                {
                    // An escape at a free an earlier run placed for it is its
                    // free: tier two, not the collector's.
                    if (CollectorReport is not null)
                    {
                        if (flow.Why is { Op: Opcode.Call } freeing && IsFreeCall(freeing.Callee)) Escaped.AddOrUpdate(i, FreedMark);
                        else Escaped.AddOrUpdate(i, "escapes at: " + (flow.Why?.ToString() ?? "(no instruction named)"));
                    }
                    if (sweep == 0 && sized && flow.Why is { Op: Opcode.Store }) (anchorLater ??= new(ReferenceEqualityComparer.Instance)).Add(i);
                    // Left to the collector: say why, for the link (EscapeHints).
                    if (_hinting && sweep == 0)
                    {
                        liveness ??= AnalysisCache.LivenessOf(f);
                        pads ??= PadLive(liveness);
                        Pending(f, b, i, summaries, liveness, pads, null);
                    }
                    continue;
                }

                // Inside a loop the slot -- or, for an owned allocation, the
                // one pointer the function remembers -- is reused each time
                // round, so the previous object must be dead by the time this
                // runs again.
                liveness ??= AnalysisCache.LivenessOf(f);
                pads ??= PadLive(liveness);
                // A group's members already promoted this pass hold their own
                // slots, reached through registers made after the liveness was
                // solved: not this slot's previous object.
                // Judged with a group, what is derived holds the others too, and
                // the registers owning one of them added (its slot, its copy)
                // are newer than the liveness: not this object's.
                HashSet<VReg> selfDerived = promotedMembers.Count == 0 && !judgedWithGroup ? flow.Derived
                    : flow.Derived.Where(r => liveness.Tracks(r)).ToHashSet();
                // A CHILD MADE BEFORE ITS OWNER -- a captured variable's cell,
                // then the closure that holds it -- has, round a loop, the
                // last lap's owner still about where it is made: that owner
                // must be dead there, or what reads the child through it --
                // the last lap's closure, invoked -- finds this lap's.
                foreach ((OwnedFieldEscape.Owner parent, _) in promotedOwner.Parents)
                {
                    if (defs is null || MadeBefore(defs, parent, b, i)) continue;
                    if (ReferenceEquals(selfDerived, flow.Derived)) selfDerived = new HashSet<VReg>(selfDerived);
                    foreach (VReg alias in OwnedFieldEscape.Addresses(f, parent.Aliases).Keys) if (liveness.Tracks(alias)) selfDerived.Add(alias);
                }
                if (LiveAtSelf(liveness, pads, b, i, selfDerived) || HeldAtSelf(f, liveness, b, i, flow))
                {
                    if (tracing) Console.Error.WriteLine($"promote {f.Name}: {i} live at its own making");
                    _liveAtMaking.Add(i);
                    continue;
                }
                // Held across a suspension, an object can only stay on the heap:
                // AsyncTransform makes every frame slot a field of the state
                // machine and saves every live register there, so the pointer
                // an owned allocation keeps (Own's slot) survives, but an
                // object's own bytes in a frame slot would be a block inside
                // the machine.
                bool heldAcross = coroutine && SuspendsWhileLive(f, liveness, pads, flow.Derived);
                if (heldAcross && sized)
                {
                    sized = false;
                    if (!canFree) continue;
                }

                if (!sized)
                {
                    // Tier 1 all the same: the size is only known at run time
                    // (`new byte[n]`, a string of a computed length), so there
                    // is no frame slot to put it in, but the lifetime is just
                    // as proved. Keep the allocation and free it on the way
                    // out -- and, in a loop, free last time's before making
                    // this one, so the function holds at most one at once.
                    long ownedBytes = ConstantSize(f, i.Operands[0], out long constant) ? constant : -1;
                    // Dead within its own block: one free at its last use.
                    uses ??= AnalysisCache.Kept(f, AnalysisCache.UseIndex, MakeUseIndex);
                    if (FreeAtLastUse(f, b, i, flow.Derived, liveness, pads, uses, ownedBytes))
                    {
                        _owned.Add(i);
                        Owned++;
                        continue;
                    }
                    repeating ??= Repeating(f);
                    if (Own(f, b, i, ownedBytes, repeating.Contains(b)))
                    {
                        _owned.Add(i);
                        Owned++;
                        // The allocation moved: instructions went in before it,
                        // and two after it that must not be scanned again.
                        k = b.Instrs.IndexOf(i) + 2;
                    }
                    continue;
                }

                int bytes = (int)((size + 7) & ~7L);
                FrameSlot slot = f.NewSlot(bytes, 8, "obj");
                VReg addr = f.NewReg(IrTypes.Word, "stackobj");

                // The allocator answers zeroed memory; so does this -- the
                // object's own bytes, which its constructor may write over
                // entirely (Dse then drops this), not the slot's rounding.
                List<Instr> replacement = new()
                {
                    new Instr { Op = Opcode.Copy, Dest = addr, Operands = { new SlotOperand(slot) }, Line = i.Line },
                    new Instr { Op = Opcode.MemSet, Operands = { RegOperand.Of(addr), new ImmOperand(0, IrType.I32), new ImmOperand(size, IrTypes.Word) }, Line = i.Line },
                };
                if (i.Dest.Type == IrTypes.Word)
                {
                    replacement.Add(new Instr { Op = Opcode.Copy, Dest = i.Dest, Operands = { RegOperand.Of(addr) }, Line = i.Line });
                }
                else
                {
                    replacement.Add(new Instr { Op = Opcode.ZExt32, Dest = i.Dest, Operands = { RegOperand.Of(addr) }, Line = i.Line });
                }

                b.Instrs.RemoveAt(k);
                b.Instrs.InsertRange(k, replacement); OwnedFieldEscape.Changed(); f.Edited();
                _promotedMade.Add(replacement[0]);
                _promotedZeroing.Add(replacement[1]);
                // ONLY ROUND A CYCLE IS THERE A PREVIOUS OCCUPANT: off every
                // loop (pads' re-entry included, Repeating) the slot is made
                // at most once a call, and before that it holds what entry
                // left there -- zeros -- so a free before it finds nothing
                // and is not placed. The return frees stay: a path may leave
                // without making it, and they read the entry's zeros then.
                repeating ??= Repeating(f);
                bool repeats = repeating.Contains(b);
                Record(f, new OwnedRecord { Origin = replacement[1], Root = i.Dest, SlotAddress = addr, Slot = slot, Renew = repeats ? replacement[1] : null, Bytes = bytes });
                k += replacement.Count - 1;
                bool storage = _storageFreer && OwnsStorage(b, replacement[^1]);
                if (i.Field == Instr.OwnsElements || storage)
                {
                    // Its elements given back before the slot is filled again
                    // round a loop, and on every return; the slot's first word zeroed on
                    // entry, so the first such call finds no collection there.
                    // Then its storage: the arrays a collection made in the
                    // frame grows are the heap's (FreeStorageInFrame).
                    if (repeats)
                    {
                        List<Instr> before = new();
                        AppendElementFree(f, before, i, addr, i.Line);
                        if (storage) AppendStorageFree(f, before, addr, i.Line);
                        int renewAt = b.Instrs.IndexOf(replacement[1]);
                        b.Instrs.InsertRange(renewAt, before); OwnedFieldEscape.Changed(); f.Edited();
                        _bookkeeping.UnionWith(before);
                        k += before.Count;
                        // Again where each lap ends, where the loop has a region (PlaceLapFrees):
                        // noted whatever is known yet -- on one image's compile the region pass
                        // decides after this one -- and placed only where a loop is opened.
                        NoteLapFree(f, new LapFree { Slot = slot, Renew = replacement[1], Roots = new HashSet<VReg>(flow.Derived) { i.Dest, addr },
                                ElementFreer = i.Field == Instr.OwnsElements ? (_arrayOwners.Contains(i) ? OwnedElements.ArrayFreer : OwnedElements.Freer) : null,
                                Storage = storage });
                    }
                    foreach (Block exit in f.Blocks)
                    {
                        if (exit.Terminator is not { Op: Opcode.Ret }) continue;
                        VReg at = f.NewReg(IrTypes.Word, "elementsAt");
                        List<Instr> last = new() { new Instr { Op = Opcode.Copy, Dest = at, Operands = { new SlotOperand(slot) }, Line = exit.Instrs[^1].Line } };
                        AppendElementFree(f, last, i, at, exit.Instrs[^1].Line);
                        if (storage) AppendStorageFree(f, last, at, exit.Instrs[^1].Line);
                        exit.Instrs.InsertRange(exit.Instrs.Count - 1, last); OwnedFieldEscape.Changed(); f.Edited();
                        _bookkeeping.UnionWith(last);
                    }
                    VReg zeroAt = f.NewReg(IrTypes.Word, "elementsAt");
                    List<Instr> entry = new()
                    {
                        new Instr { Op = Opcode.Copy, Dest = zeroAt, Operands = { new SlotOperand(slot) }, Line = EntryLine(f, i.Line) },
                        new Instr { Op = Opcode.Store, Size = IrTypes.Word.Bytes(), Operands = { RegOperand.Of(zeroAt), new ImmOperand(0, IrTypes.Word) }, Line = EntryLine(f, i.Line) },
                    };
                    f.Entry.Instrs.InsertRange(0, entry); OwnedFieldEscape.Changed(); f.Edited();
                    _bookkeeping.UnionWith(entry);
                    if (ReferenceEquals(b, f.Entry)) k += entry.Count;
                }
                budget -= bytes;
                Promoted++;
                // Only base references may anchor another generation: an
                // interior reference would need a translated descendant path.
                if (canAnchor) owners.Add(promotedOwner);
            }
        }
        }
    }

    // Whether `v` holds nothing but an object promoted to the frame
    // (PromoteIn): its one writer, through copies, the copy of its slot's
    // address that promotion made.
    private bool FrameMade(Function f, VReg? v)
    {
        for (int hop = 0; hop < 8 && v is not null; hop++)
        {
            Instr? only = null;
            int writes = 0;
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                    if (ReferenceEquals(i.Dest, v)) { only = i; writes++; }
            if (writes != 1 || only is null) return false;
            if (_promotedMade.Contains(only)) return true;
            if (only.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32) || only.Operands is not [RegOperand { Reg: var from }]) return false;
            v = from;
        }
        return false;
    }

    // Whether an owner's own object is made before `made`, in block `b`: its
    // root's making dominates it.
    private static bool MadeBefore(Defs defs, OwnedFieldEscape.Owner owner, Block b, Instr made)
    {
        if (!defs.Cfg.Dominates(owner.Block, b)) return false;
        if (owner.Block != b) return true;
        int at = -1;
        for (int k = 0; k < b.Instrs.Count; k++) if (ReferenceEquals(b.Instrs[k].Dest, owner.Root)) { at = k; break; }
        return at >= 0 && at < b.Instrs.IndexOf(made);
    }

    /// <summary>
    /// WHETHER A REFERENCE STORED INTO A FIELD IS HANDED OVER WITH IT: after
    /// `st`, the registers holding it (`derived`) are only ever used to reach
    /// into it -- read or written through, measured, compared -- and nothing
    /// while any of them is live could replace the field or free its owner: no
    /// call but an allocation or a note to the collector, no other store to
    /// that field. A constructor fills the array it has just stored through
    /// the register it made it in; refused, no array field was ever owned.
    /// </summary>
    private static bool HandTrace => Switches.HandedTrace;

    private bool HandedOverWithField(Function f, Block b, Instr st, HashSet<VReg> derived, Liveness live)
    {
        foreach (VReg r in derived)
        {
            if (!live.Tracks(r)) { if (HandTrace) Console.Error.WriteLine($"handed {f.Name} {st}: untracked"); return false; }
        }
        // ONLY WHAT RUNS AFTER THE STORE: the blocks reachable from it (its
        // own block again only round a loop). Before it, the object is
        // handed to its constructor, as it must be.
        //
        // The set, the stack and the live set of the walk are this pass's,
        // emptied for each question rather than made for it: asked for every
        // store of a fresh object into a field, they were most of what the
        // pass gave the collector.
        HashSet<Block> after = _handedAfter;
        Stack<Block> reach = _handedReach;
        after.Clear();
        reach.Clear();
        foreach (Block s in live.Cfg.Succs(b)) reach.Push(s);
        while (reach.TryPop(out Block? next))
            if (after.Add(next)) foreach (Block s in live.Cfg.Succs(next)) reach.Push(s);
        foreach (Block x in f.Blocks)
        {
            if (!ReferenceEquals(x, b) && !after.Contains(x)) continue;
            int start = ReferenceEquals(x, b) && !after.Contains(b) ? b.Instrs.IndexOf(st) : -1;
            int at = x.Instrs.Count;
            ulong[] liveAfter = live.LiveOutInto(x, ref _handedLive);
            // WalkBackwards by hand: each instruction's step is taken as the
            // next one up is reached, so a `continue` below still takes it.
            for (int place = x.Instrs.Count - 1; place >= 0; place--)
            {
                if (place < x.Instrs.Count - 1) live.StepBackwards(x.Instrs[place + 1], liveAfter, skipNewer: true);
                Instr i = x.Instrs[place];
                at--;
                if (at <= start) break;
                // Nor the zeroing that makes a promoted object again round a
                // loop: the next one's making, as an allocator's call is.
                if (ReferenceEquals(i, st) || _bookkeeping.Contains(i) || _promotedZeroing.Contains(i)) continue;
                bool reads = false;
                for (int k = 0; k < i.Operands.Count; k++)
                {
                    if (i.Operands[k] is not RegOperand r || !derived.Contains(r.Reg)) continue;
                    reads = true;
                    bool through = k == 0 && i.Op is Opcode.Load or Opcode.Store or Opcode.ArrayLength or Opcode.InitArrayLength
                        || IrInfo.IsIntCompare(i.Op)
                        || i.Op == Opcode.Call && IsCollectorNote(i.Callee)
                        || i.Op is Opcode.Add or Opcode.Sub or Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 && i.Dest is { } d && derived.Contains(d);
                    if (!through) { if (HandTrace) Console.Error.WriteLine($"handed {f.Name} {st}: read by {i}"); return false; }
                }
                bool holding = reads;
                // A register this instruction writes holds its new value after
                // it, not the stored one: a loop's next `x = Make()`.
                if (!holding) foreach (VReg r in derived) if (!ReferenceEquals(r, i.Dest) && Liveness.Test(liveAfter, r.Id)) { holding = true; break; }
                if (!holding) continue;
                if (i.Op == Opcode.Call && i.Callee is not null && !IsAllocator(i.Callee) && !IsCollectorNote(i.Callee)
                    || i.Op is Opcode.CallIndirect or Opcode.Unwind
                    || i.Op == Opcode.Store && i.Field is not null && i.Field == st.Field)
                { if (HandTrace) Console.Error.WriteLine($"handed {f.Name} {st}: held across {i}"); return false; }
            }
        }
        return true;
    }

    /// <summary>Never written: the joined members of an allocation that has no join.</summary>
    private static readonly List<VReg> NoMembers = new();
    /// <summary>One allocation's register as Analyse's roots, which it reads once as it starts.</summary>
    private readonly VReg[] _oneRoot = new VReg[1];

    private readonly HashSet<Block> _handedAfter = new(ReferenceEqualityComparer.Instance);
    private readonly Stack<Block> _handedReach = new();
    private ulong[]? _handedLive;

    /// <summary>The runtime's release of a frame-made collection's storage (Runtime.FreeStorageInFrame).</summary>
    public const string StorageFreer = "m_Runtime_FreeStorageInFrame_1_V$Any_r$V$Void";
    private bool _storageFreer;
    /// <summary>Whether FreeOwnedReplaced is there for an owner with no descriptor's fields (OwnFields).</summary>
    private bool _headerlessFreer;
    /// <summary>The type descriptors this pass can read: the module's, or the link's (RunAtLink).</summary>
    private Dictionary<string, DataItem>? _descriptors;

    /// <summary>
    /// Whether the object made just before `made` -- whose vtable the next few
    /// instructions store, `@t_T+vtable` -- is of a type that owns storage:
    /// its descriptor's GC flags say so (Lowering's GcOwnsStorage).
    /// </summary>
    private bool OwnsStorage(Block b, Instr made)
    {
        if (_descriptors is null) return false;
        int word = IrTypes.Word.Bytes();
        int at = b.Instrs.IndexOf(made);
        if (made.Dest is null) return false;
        // THIS object's vtable: stored through its own register or a copy of
        // it -- not the next allocation's, a few instructions on, which is
        // what a look for any vtable store found after an object whose own
        // store had gone (a four-byte object holding no storage was "freed").
        HashSet<VReg> mine = new() { made.Dest };
        for (int k = at + 1; k < b.Instrs.Count && k <= at + 4; k++)
        {
            Instr next = b.Instrs[k];
            if (next.Op is Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 && next.Dest is not null
                && next.Operands is [RegOperand { Reg: var from }] && mine.Contains(from)) { mine.Add(next.Dest); continue; }
            if (next is not { Op: Opcode.Store, Operands: [RegOperand { Reg: var into }, SymOperand { Name: var table, Offset: var offset }] }
                || !mine.Contains(into)) continue;
            if (!table.StartsWith("t_", StringComparison.Ordinal) || offset != Target.Current.DescriptorBytes) return false;
            int gcAt = Corsac.Lang.Ir.DescriptorLayout.HeaderWordOffset(Corsac.Lang.Ir.DescriptorLayout.GcFlags);
            if (!_descriptors.TryGetValue(table, out DataItem? descriptor) || descriptor.Bytes.Length < gcAt + 4) return false;
            long flags = BitConverter.ToInt32(descriptor.Bytes, gcAt);
            return (flags & 2) != 0;
        }
        return false;
    }

    private static void AppendStorageFree(Function f, List<Instr> output, VReg pointer, int line)
    {
        VReg argument = Word(f, output, pointer, line, "storageOf");
        output.Add(new Instr { Op = Opcode.Call, Callee = StorageFreer, Operands = { RegOperand.Of(argument) }, Line = line });
    }

    /// <summary>
    /// Take ownership of an allocation whose size is not a constant: the
    /// function keeps its pointer in one frame slot, frees whatever the slot
    /// held before allocating again, and frees the slot on every return.
    ///
    /// The slot, not the register, is what the frees read, because the
    /// allocation need not run on the path that reaches a given return: a
    /// slot zeroed on entry says "nothing to free", and the runtime's free
    /// ignores a zero. It is also what makes a loop safe -- the pointer the
    /// slot holds is last time's object, which the liveness check has already
    /// proved dead here.
    ///
    /// Conservative on two counts. An Unwind out of the function does not
    /// free (the same terminator also jumps to a landing pad inside the
    /// function, where the object may still be live, and the two are not
    /// distinguished here), so an escaping exception leaks one object per
    /// site. And nothing is freed at a call that never returns; the process
    /// is ending there anyway.
    /// </summary>
    private bool Own(Function f, Block block, Instr alloc, long bytes = -1, bool repeats = true)
    {
        // Only a site that can run again has last time's object to give
        // back; one on no cycle of the graph finds its slot empty.
        OwnedRecord record = new() { Origin = alloc, Root = alloc.Dest!, Renew = repeats ? alloc : null, Bytes = bytes };
        List<(Block Block, int Index)> exits = new();
        foreach (Block b in f.Blocks)
        {
            if (b.Terminator is { Op: Opcode.Ret })
            {
                exits.Add((b, b.Instrs.Count - 1));
            }
        }
        // A function with no return -- the entry, which exits by a system
        // call -- still gains: the free before the next allocation is what
        // keeps a loop flat, and what the last iteration holds dies with the
        // process.
        int word = IrTypes.Word.Bytes();
        FrameSlot slot = f.NewSlot(word, word, "owned");

        // Entry: nothing owned yet. (Inserted code takes its neighbour's
        // line, so the line table's runs are not split by it.)
        VReg entryAddr = f.NewReg(IrTypes.Word, "ownedp");
        int entryLine = EntryLine(f, alloc.Line);
        f.Entry.Instrs.InsertRange(0, new List<Instr>
        {
            new Instr { Op = Opcode.Copy, Dest = entryAddr, Operands = { new SlotOperand(slot) }, Line = entryLine },
            new Instr { Op = Opcode.Store, Size = word, Operands = { RegOperand.Of(entryAddr), new ImmOperand(0, IrTypes.Word) }, Line = entryLine },
        });

        int at = block.Instrs.IndexOf(alloc);
        if (at < 0)
        {
            return false;
        }

        // Before the allocation: give back what the last one made.
        VReg addr = f.NewReg(IrTypes.Word, "ownedp");
        List<Instr> releasePrevious = new()
        {
            new Instr { Op = Opcode.Copy, Dest = addr, Operands = { new SlotOperand(slot) }, Line = alloc.Line },
        };
        if (repeats)
        {
            VReg prev = f.NewReg(IrTypes.Word, "owned");
            releasePrevious.Add(new Instr { Op = Opcode.Load, Size = word, Dest = prev, Operands = { RegOperand.Of(addr) }, Line = alloc.Line });
            AppendElementFree(f, releasePrevious, alloc, prev, alloc.Line);
            record.Frees.Add((block, AppendFree(f, releasePrevious, prev, alloc.Line), prev));
            // AND THE SLOT EMPTIED: a call that throws never stores its
            // result, and a handler in this function -- or in one this is
            // inlined into -- goes on to the next lap's free or a return's
            // with the slot still naming what was just given back. A loop
            // whose call threw once freed the same object twice.
            releasePrevious.Add(new Instr { Op = Opcode.Store, Size = word, Operands = { RegOperand.Of(addr), new ImmOperand(0, IrTypes.Word) }, Line = alloc.Line });
        }
        block.Instrs.InsertRange(at, releasePrevious);
        _bookkeeping.UnionWith(releasePrevious);

        // After it: remember the new one.
        VReg made = f.NewReg(IrTypes.Word, "owned");
        Instr resize = alloc.Dest!.Type == IrTypes.Word
            ? new Instr { Op = Opcode.Copy, Dest = made, Operands = { RegOperand.Of(alloc.Dest) }, Line = alloc.Line }
            : new Instr { Op = IrTypes.Word == IrType.I32 ? Opcode.Trunc64 : Opcode.ZExt32,
                Dest = made, Operands = { RegOperand.Of(alloc.Dest) }, Line = alloc.Line };
        List<Instr> remember = new()
        {
            resize,
            new Instr { Op = Opcode.Store, Size = word, Operands = { RegOperand.Of(addr), RegOperand.Of(made) }, Line = alloc.Line },
        };
        block.Instrs.InsertRange(block.Instrs.IndexOf(alloc) + 1, remember);
        _bookkeeping.UnionWith(remember);

        foreach ((Block b, int _) in exits)
        {
            int r = b.Instrs.Count - 1;
            VReg a = f.NewReg(IrTypes.Word, "ownedp");
            VReg p = f.NewReg(IrTypes.Word, "owned");
            int exitLine = b.Instrs[r].Line;
            List<Instr> releaseExit = new()
            {
                new Instr { Op = Opcode.Copy, Dest = a, Operands = { new SlotOperand(slot) }, Line = exitLine },
                new Instr { Op = Opcode.Load, Size = word, Dest = p, Operands = { RegOperand.Of(a) }, Line = exitLine },
            };
            AppendElementFree(f, releaseExit, alloc, p, exitLine);
            record.Frees.Add((b, AppendFree(f, releaseExit, p, exitLine, OnceFreer(record)), p));
            // THE SLOT EMPTIED TOO, as the lap's is: in an async body -- this
            // function's, or one it is inlined into after this pass -- its
            // frame is a field of the heap's machine (AsyncTransform), which
            // outlives the return, and the slot named the freed block until
            // the machine died: an old block's word for an address the next
            // block of that size lay at, scanned whole (the machine's words
            // are all read), keeping that block, and taken by the checks for
            // a lost mark. In a plain frame a store the return makes dead.
            releaseExit.Add(new Instr { Op = Opcode.Store, Size = word, Operands = { RegOperand.Of(a), new ImmOperand(0, IrTypes.Word) }, Line = exitLine });
            b.Instrs.InsertRange(r, releaseExit);
            _bookkeeping.UnionWith(releaseExit);
        }
        ReleaseAtThrows(f, slot, alloc, record);
        NoteHeldLapFree(f, slot, alloc, made, repeats);

        Record(f, record);
        return true;
    }

    /// <summary>
    /// AN OWNED VARIABLE IN A LOOP THE LINK GAVE A REGION: its renewal frees
    /// last lap's object after the header has given that lap's region back,
    /// through a pointer that may name what this lap made in the same place
    /// -- which Runtime.Free ignores, so what such an object owned on the
    /// heap went to the collector every lap (1529). Given back where each
    /// lap ends instead (PlaceLapFrees, Held), while the region holds it.
    /// </summary>
    private void NoteHeldLapFree(Function f, FrameSlot slot, Instr origin, VReg made, bool repeats)
    {
        // Noted whatever is known of regions yet (the region pass may decide
        // after this one); placed only where a loop is opened.
        if (!repeats || !_heldFreer) return;
        NoteLapFree(f, new LapFree { Slot = slot, Renew = origin, Roots = new HashSet<VReg> { origin.Dest!, made }, Held = true,
            ElementFreer = origin.Field == Instr.OwnsElements ? (_arrayOwners.Contains(origin) ? OwnedElements.ArrayFreer : OwnedElements.Freer) : null });
    }

    /// <summary>
    /// AND BEFORE EVERY THROW that leaves the function: a block that ends in a
    /// trap never reaches a return, so what the slot holds there -- a
    /// message's number, made on the way to the throw and read by a string's
    /// concatenation inlined round a loop -- was given back only at the slot's
    /// renewal or a return, and a throw per lap left one each time. The
    /// object does not escape, so with the frame gone it is dead at the
    /// block's last call -- unless that call is handed it, a helper that
    /// never returns reading what it was given, where it stays. The slot is emptied
    /// after, as a return's free leaves nothing behind either.
    /// </summary>
    private void ReleaseAtThrows(Function f, FrameSlot slot, Instr made, OwnedRecord record)
    {
        // NOT WHERE THE UNWIND MAY STAY IN THE FUNCTION: a throw inside a try
        // here lands in its handler, and what runs after the catch may read
        // the object -- owned where it was made, before the try, where no
        // handler could be entered, and given back under the code after the
        // catch. Only an unwind that leaves the frame takes the object's
        // last use with it.
        if (f.Blocks.Any(b => b.IsLandingPad)) return;
        HashSet<VReg> derived = Derivations(f, new[] { made.Dest! });
        int word = IrTypes.Word.Bytes();
        foreach (Block b in f.Blocks)
        {
            // A trap after a call that never comes back, or the throw's own
            // unwind (an inlined Runtime.Throw): before either.
            int last = b.Terminator is { Op: Opcode.Unwind } ? b.Instrs.Count - 1
                : b.Terminator is { Op: Opcode.Unreachable } ? b.Instrs.FindLastIndex(x => x.Op is Opcode.Call or Opcode.CallIndirect) : -1;
            if (last < 0 || ReferenceEquals(b.Instrs[last], made)) continue;
            if (b.Instrs[last].Operands.Any(o => o is RegOperand { Reg: var r } && derived.Contains(r))) continue;
            int line = b.Instrs[last].Line;
            VReg a = f.NewReg(IrTypes.Word, "ownedp");
            VReg p = f.NewReg(IrTypes.Word, "owned");
            List<Instr> release = new()
            {
                new Instr { Op = Opcode.Copy, Dest = a, Operands = { new SlotOperand(slot) }, Line = line },
                new Instr { Op = Opcode.Load, Size = word, Dest = p, Operands = { RegOperand.Of(a) }, Line = line },
            };
            AppendElementFree(f, release, made, p, line);
            record.Frees.Add((b, AppendFree(f, release, p, line, OnceFreer(record)), p));
            release.Add(new Instr { Op = Opcode.Store, Size = word, Operands = { RegOperand.Of(a), new ImmOperand(0, IrTypes.Word) }, Line = line });
            b.Instrs.InsertRange(last, release);
            _bookkeeping.UnionWith(release);
        }
    }

    /// <summary>
    /// A fresh call's result owned by `f` if it does not escape here either
    /// and no earlier result from the same call is still in use when it runs
    /// again. True if ownership was taken (five instructions follow the call).
    /// </summary>
    /// <summary>
    /// Every fresh function's result in `f` the caller can own: all of them
    /// judged against ONE analysis of the function as it stands, then owned.
    /// Owning one inserts only bookkeeping of its own -- a slot, frees, a
    /// store of that result -- which touches no register another result's
    /// judgement rests on; judged one at a time with the analysis made again
    /// after each, a function with thousands of such calls cost thousands of
    /// liveness solutions.
    /// </summary>
    private void OwnFreshResults(Function f, Dictionary<string, bool[]> summaries)
    {
        if (f.Async is not null) return;
        List<(Block Block, Instr Call)> calls = new();
        List<(Block Block, Instr Call)> waiting = new();
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
            {
                if (IsFreshCall(i) && i.Dest is not null && !_ownedCalls.Contains(i)) calls.Add((b, i));
                else if (_hinting && i.Op == Opcode.Call && i.Callee is not null && i.Dest is { Type: IrType.I32 or IrType.I64 }
                         && !IsAllocator(i.Callee) && !IsCollectorNote(i.Callee) && !_bookkeeping.Contains(i))
                    waiting.Add((b, i));
                // A virtual call's, on every override it can reach: the
                // link knows them all, and whether each hands over.
                else if (_hinting && i.Dest is { Type: IrType.I32 or IrType.I64 } && VirtualSymbol(i) is not null && !_bookkeeping.Contains(i))
                    waiting.Add((b, i));
            }
        if (PromoteTrace is { } pt && f.Name.Contains(pt, StringComparison.Ordinal))
            foreach (Instr i in f.Blocks.SelectMany(b => b.Instrs).Where(i => i.Op == Opcode.Call && i.Callee is not null && i.Dest is not null && !IsAllocator(i.Callee)))
                Console.Error.WriteLine($"fresh {f.Name}: {i} fresh={IsFreshCall(i)} hinting={_hinting}");
        if (calls.Count == 0 && waiting.Count == 0) return;
        Defs defs = AnalysisCache.DefsOf(f, buildCfg: false);
        HashSet<VReg>? addresses = waiting.Count == 0 ? null : AddressRegisters(f);
        waiting.RemoveAll(w => !defs.IsSingle(w.Call.Dest!) || !addresses!.Contains(w.Call.Dest!));
        Liveness? liveness = null;
        HashSet<VReg>? pads = null;
        List<(Block Block, Instr Call, bool ReadsPrevious, HashSet<VReg> Derived)> chosen = new();
        foreach ((Block b, Instr call) in calls)
        {
            if (!defs.IsSingle(call.Dest!)) continue;
            Flow flow = Analyse(f, new[] { call.Dest! }, summaries, call);
            bool tracing = PromoteTrace is { } traced && f.Name.Contains(traced, StringComparison.Ordinal);
            if (tracing) Console.Error.WriteLine($"fresh {f.Name}: {call} escapes={flow.Escapes} via {flow.Why}");
            if (flow.Escapes)
            {
                // Into another unit's function, perhaps only: a condition for
                // the link, as an allocation's is -- a name built and handed
                // to a table's lookup is the link's to free.
                if (_hinting)
                {
                    liveness ??= AnalysisCache.LivenessOf(f);
                    pads ??= PadLive(liveness);
                    Pending(f, b, call, summaries, liveness, pads, call.Callee);
                }
                continue;
            }
            liveness ??= AnalysisCache.LivenessOf(f);
            pads ??= PadLive(liveness);
            if (LiveAtSelf(liveness, pads, b, call, flow.Derived) || HeldAtSelf(f, liveness, b, call, flow))
            {
                if (tracing) Console.Error.WriteLine($"fresh {f.Name}: {call} live at its own making");
                _liveAtMaking.Add(call);
                continue;
            }
            // BEFORE THE CALL WHEN THE CALL CANNOT BE READING IT (see below).
            // AND NOT AT ALL WHEN IT MAY KEEP WHAT IT READS: `first =
            // level.Fresh(first)` hands last lap's result to the call that
            // makes this lap's, which stores it in the object it returns --
            // given back after the call, the old one was freed under the new
            // one's field, and the next walk of the chain read freed memory.
            bool readsPrevious = false, keepsPrevious = false;
            for (int a = 0; a < call.Operands.Count; a++)
            {
                if (call.Operands[a] is not RegOperand arg || !flow.Derived.Contains(arg.Reg)) continue;
                readsPrevious = true;
                if (KeepsArgument(call, a, summaries)) keepsPrevious = true;
            }
            if (keepsPrevious)
            {
                if (tracing) Console.Error.WriteLine($"fresh {f.Name}: {call} keeps its own last result");
                _liveAtMaking.Add(call);
                continue;
            }
            chosen.Add((b, call, readsPrevious, flow.Derived));
        }
        UseIndex? uses = chosen.Count == 0 ? null : AnalysisCache.Kept(f, AnalysisCache.UseIndex, MakeUseIndex);
        HashSet<Block>? repeating = null;
        foreach ((Block b, Instr call, bool readsPrevious, HashSet<VReg> derived) in chosen)
        {
            // Dead within its own block: one free at its last use.
            if (FreeAtLastUse(f, b, call, derived, liveness!, pads!, uses!, -1))
            {
                _records[f][^1].FreshCallee = FreshCalleeOf(call);
                _ownedCalls.Add(call);
                Owned++;
                OwnedReturns++;
                continue;
            }
            repeating ??= Repeating(f);
            OwnFreshResult(f, b, call, readsPrevious, repeating.Contains(b));
        }

        // A result from a function whose answer waits on another unit: owned
        // here if the link finds it fresh (EscapeHints). Judged against the
        // same analysis, before anything above changed the function.
        if (!_hinting) return;
        foreach ((Block b, Instr call) in waiting)
        {
            liveness ??= AnalysisCache.LivenessOf(f);
            pads ??= PadLive(liveness);
            Pending(f, b, call, summaries, liveness, pads, call.Callee ?? VirtualSymbol(call));
        }
    }

    /// <summary>
    /// Which of a call's `operands` are objects, read off the callee's label
    /// (Lowering.Label: `m_Owner_Name_N_p1_..._pN_r$ret`, each parameter
    /// mangled without an underscore of its own, the return after the last
    /// `_r$` and read past): arrays, classes and type
    /// parameters; a receiver ahead of the N. Null when the label is not one.
    /// Only ever a reason to ask the link about a result, which it answers
    /// by the callee's own body, so a wrong guess costs a question, no more.
    /// </summary>
    private static bool[]? ReferenceParameters(string callee, int operands)
    {
        if (!callee.StartsWith("m_", StringComparison.Ordinal)) return null;
        int end = callee.Length;
        // What it returns is after the parameters (Lowering.Label).
        int returns = callee.LastIndexOf(Corsac.Lang.Lower.Lowering.ReturnMark, StringComparison.Ordinal);
        if (returns > 0) end = returns;
        bool[] references = new bool[operands];
        int position = end;
        for (int k = operands - 1; k >= 0; k--)
        {
            int start = callee.LastIndexOf('_', position - 1);
            if (start < 0) return null;
            int length = position - start - 1;
            // The parameter count: everything before it is the receiver.
            if (length > 0 && callee[start + 1] is >= '0' and <= '9')
            {
                if (!int.TryParse(callee.AsSpan(start + 1, length), out int count) || count != operands - 1 - k) return null;
                for (int r = 0; r <= k; r++) references[r] = true;
                return references;
            }
            if (length < 2 || callee[start + 2] != '$') return null;
            references[k] = callee[start + 1] is 'A' or 'T' or 'G';
            position = start;
        }
        // Every operand a parameter: the count must come next.
        int before = callee.LastIndexOf('_', position - 1);
        if (before < 0 || !int.TryParse(callee.AsSpan(before + 1, position - before - 1), out int all) || all != operands) return null;
        return references;
    }

    /// <summary>
    /// Every register used as the address of the memory it points at -- read
    /// through, written through, its length taken -- directly or through the
    /// copies and width changes that lead to such a use: what tells a call's
    /// object result from a number, which the IR types do not. One pass over
    /// the function, then back along the copies, for all of its calls at once.
    /// </summary>
    private static HashSet<VReg> AddressRegisters(Function f)
    {
        HashSet<VReg> used = new();
        Dictionary<VReg, List<VReg>> copiedFrom = new();
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
            {
                if (i.Op is Opcode.Load or Opcode.Store or Opcode.ArrayLength or Opcode.InitArrayLength
                    && i.Operands.Count > 0 && i.Operands[0] is RegOperand address)
                    used.Add(address.Reg);
                // HANDED TO A CALL AS AN OBJECT: `HashData(stream.ToArray())`
                // never reads the array here, it only passes it on. The
                // callee's label spells its parameter types; a leading
                // operand the label does not count is the receiver.
                if (i.Op == Opcode.Call && i.Callee is not null && i.Operands.Count > 0
                    && ReferenceParameters(i.Callee, i.Operands.Count) is { } references)
                    for (int k = 0; k < i.Operands.Count; k++)
                        if (references[k] && i.Operands[k] is RegOperand passed) used.Add(passed.Reg);
                if (i.Op is Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 or Opcode.SExt32 && i.Dest is not null
                    && i.Operands.Count == 1 && i.Operands[0] is RegOperand from)
                {
                    if (!copiedFrom.TryGetValue(i.Dest, out List<VReg>? sources)) copiedFrom[i.Dest] = sources = new();
                    sources.Add(from.Reg);
                }
            }
        Stack<VReg> work = new(used);
        while (work.TryPop(out VReg? r))
            if (copiedFrom.TryGetValue(r, out List<VReg>? sources))
                foreach (VReg source in sources)
                    if (used.Add(source)) work.Push(source);
        return used;
    }

    /// <summary>
    /// Whether a call may keep what it is handed as operand `a` past its
    /// return -- in the object it hands back (Held), anywhere else, or as
    /// that object itself (ReturnsFirst): a callee with no summary here keeps
    /// all but a struct passed by value (Instr.PassedByValue), and a virtual
    /// call keeps what any override it reaches keeps.
    /// </summary>
    private static bool KeepsArgument(Instr call, int a, Dictionary<string, bool[]> summaries)
    {
        static bool Keeps(Dictionary<string, bool[]> summaries, string callee, int p, bool byValue)
            => p == 0 && ReturnsFirst(callee)
               || (summaries.TryGetValue(callee, out bool[]? summary) ? p >= summary.Length || summary[p] : !byValue);
        if (call.Op == Opcode.Call) return call.Callee is not { } callee || Keeps(summaries, callee, a, call.PassesByValue(a));
        if (call.Op == Opcode.CallIndirect)
        {
            // Operand 0 is the method; the arguments follow.
            return a == 0 || _indirect is null || !_indirect.TryGetValue(call, out string[]? targets) || targets.Length == 0
                || targets.Any(t => Keeps(summaries, t, a - 1, false));
        }
        return true;
    }

    private bool OwnFreshResult(Function f, Block b, Instr call, bool readsPrevious, bool repeats = true)
    {
        // BEFORE THE CALL WHEN THE CALL CANNOT BE READING IT. The previous
        // result is reachable only through registers derived from it (it
        // does not escape), so a call that is handed none of them cannot
        // see it: give it back first, as Own does for an allocation, and the
        // callee's own allocation lands on the same bytes through the
        // collector's lock-free top-of-buffer path. A call handed the old
        // object -- x = Grow(x) -- gives it back after instead.
        if (readsPrevious ? !OwnAfter(f, b, call, repeats) : !Own(f, b, call, -1, repeats)) return false;
        // Own/OwnAfter recorded the object's frees; the callee is what filled its fields.
        _records[f][^1].FreshCallee = FreshCalleeOf(call);
        _ownedCalls.Add(call);
        Owned++;
        OwnedReturns++;
        return true;
    }

    /// <summary>
    /// Own's shape for an object that arrives from a call rather than an
    /// allocation: the slot's previous object is given back AFTER the call,
    /// not before it, since the call may be reading that object -- `x =
    /// Grow(x)` hands the old one in to make the new one -- and the liveness
    /// proof has already shown that nothing uses the old one once the call
    /// is made. Frees at every return as Own does.
    /// </summary>
    private bool OwnAfter(Function f, Block block, Instr call, bool repeats = true)
    {
        int at = block.Instrs.IndexOf(call);
        if (at < 0) return false;
        OwnedRecord record = new() { Origin = call, Root = call.Dest!, Renew = repeats ? call : null, RenewAfter = true };
        int word = IrTypes.Word.Bytes();
        FrameSlot slot = f.NewSlot(word, word, "owned");

        VReg entryAddr = f.NewReg(IrTypes.Word, "ownedp");
        int entryLine = EntryLine(f, call.Line);
        f.Entry.Instrs.InsertRange(0, new List<Instr>
        {
            new Instr { Op = Opcode.Copy, Dest = entryAddr, Operands = { new SlotOperand(slot) }, Line = entryLine },
            new Instr { Op = Opcode.Store, Size = word, Operands = { RegOperand.Of(entryAddr), new ImmOperand(0, IrTypes.Word) }, Line = entryLine },
        });

        at = block.Instrs.IndexOf(call);
        VReg addr = f.NewReg(IrTypes.Word, "ownedp");
        VReg prev = f.NewReg(IrTypes.Word, "owned");
        VReg made = f.NewReg(IrTypes.Word, "owned");
        List<Instr> after = new()
        {
            new Instr { Op = Opcode.Copy, Dest = addr, Operands = { new SlotOperand(slot) }, Line = call.Line },
        };
        if (repeats)
        {
            after.Add(new Instr { Op = Opcode.Load, Size = word, Dest = prev, Operands = { RegOperand.Of(addr) }, Line = call.Line });
            AppendElementFree(f, after, call, prev, call.Line);
            record.Frees.Add((block, AppendFree(f, after, prev, call.Line), prev));
        }
        after.Add(call.Dest!.Type == IrTypes.Word
            ? new Instr { Op = Opcode.Copy, Dest = made, Operands = { RegOperand.Of(call.Dest) }, Line = call.Line }
            : new Instr { Op = IrTypes.Word == IrType.I32 ? Opcode.Trunc64 : Opcode.ZExt32,
                Dest = made, Operands = { RegOperand.Of(call.Dest) }, Line = call.Line });
        after.Add(new Instr { Op = Opcode.Store, Size = word, Operands = { RegOperand.Of(addr), RegOperand.Of(made) }, Line = call.Line });
        block.Instrs.InsertRange(at + 1, after);
        _bookkeeping.UnionWith(after);

        foreach (Block b in f.Blocks)
        {
            if (b.Terminator is not { Op: Opcode.Ret }) continue;
            int r = b.Instrs.Count - 1;
            VReg a = f.NewReg(IrTypes.Word, "ownedp");
            VReg p = f.NewReg(IrTypes.Word, "owned");
            int exitLine = b.Instrs[r].Line;
            List<Instr> releaseExit = new()
            {
                new Instr { Op = Opcode.Copy, Dest = a, Operands = { new SlotOperand(slot) }, Line = exitLine },
                new Instr { Op = Opcode.Load, Size = word, Dest = p, Operands = { RegOperand.Of(a) }, Line = exitLine },
            };
            AppendElementFree(f, releaseExit, call, p, exitLine);
            record.Frees.Add((b, AppendFree(f, releaseExit, p, exitLine, OnceFreer(record)), p));
            b.Instrs.InsertRange(r, releaseExit);
            _bookkeeping.UnionWith(releaseExit);
        }
        ReleaseAtThrows(f, slot, call, record);
        NoteHeldLapFree(f, slot, call, made, repeats);
        Record(f, record);
        return true;
    }

    /// <summary>
    /// Where each register is read, and in which block, as the function
    /// stood when asked: made once per function. The instructions the
    /// lifetime passes add read only registers of their own, so it stays
    /// right for every register a later candidate is judged on.
    /// </summary>
    private static UseIndex MakeUseIndex(Function f) => new(f);

    /// <summary>Every register's readers and every instruction's block; kept while the function stands (AnalysisCache), read and never written.</summary>
    private sealed class UseIndex
    {
        public readonly Dictionary<VReg, List<Instr>> Readers = new();
        public readonly Dictionary<Instr, Block> Home = new(ReferenceEqualityComparer.Instance);
        public UseIndex(Function f)
        {
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                {
                    Home[i] = b;
                    foreach (Operand o in i.Operands)
                    {
                        if (o is not RegOperand use) continue;
                        if (!Readers.TryGetValue(use.Reg, out List<Instr>? list)) Readers[use.Reg] = list = new();
                        list.Add(i);
                    }
                }
        }
    }

    /// <summary>
    /// FREED AT ITS LAST USE: an object whose every use, and every use of
    /// what is derived from it, lies in the block that made it, after it, with
    /// none of it live out of the block or read by a handler, is given back
    /// right after the last of those uses. No slot, no frees at the returns,
    /// no giving back of last time's before the next: one call. What most
    /// temporaries are -- a string made and handed to the next concatenation
    /// -- and, owned the slot way, each cost a slot and two frees.
    /// </summary>
    private bool FreeAtLastUse(Function f, Block b, Instr made, HashSet<VReg> derived, Liveness liveness,
        HashSet<VReg> pads, UseIndex uses, long bytes)
    {
        if (made.Dest is null) return false;
        foreach (VReg r in derived)
            if (pads.Contains(r) || !liveness.Tracks(r) || liveness.IsLiveOut(b, r)) return false;
        Instr? last = null;
        int lastAt = b.Instrs.IndexOf(made);
        if (lastAt < 0) return false;
        int madeAt = lastAt;
        foreach (VReg r in derived)
        {
            if (!uses.Readers.TryGetValue(r, out List<Instr>? readers)) continue;
            foreach (Instr reader in readers)
            {
                if (ReferenceEquals(reader, made) || _bookkeeping.Contains(reader)) continue;
                if (!uses.Home.TryGetValue(reader, out Block? home) || !ReferenceEquals(home, b)) return false;
                int at = b.Instrs.IndexOf(reader);
                if (at < madeAt) return false;
                if (at > lastAt) { lastAt = at; last = reader; }
            }
        }
        // A branch on it: there is no after in this block.
        if (last is not null && ReferenceEquals(last, b.Terminator)) return false;
        List<Instr> free = new();
        AppendElementFree(f, free, made, made.Dest, b.Instrs[lastAt].Line);
        // THE POINTER IS STILL ITS OBJECT'S -- made in this block, freed in
        // it -- so a region's object is given back with what it owns
        // (Runtime.FreeHeld); Runtime.Free leaves a region's block alone, as
        // a pointer out of a slot may name what a later lap made there, and
        // a loop's Named gave its name to the collector every lap (1529).
        Instr call = AppendFree(f, free, made.Dest, b.Instrs[lastAt].Line, _heldFreer ? HeldFreer : Freer);
        b.Instrs.InsertRange(lastAt + 1, free);
        _bookkeeping.UnionWith(free);
        // The owned field rules see it as dying at that free.
        OwnedRecord record = new() { Origin = made, Root = made.Dest, Renew = call, Bytes = bytes };
        record.Frees.Add((b, call, made.Dest));
        Record(f, record);
        return true;
    }

    /// <summary>The blocks on some cycle of the graph: the only places an allocation site runs twice in one call.</summary>
    private static HashSet<Block> Repeating(Function f)
    {
        if (_repeating is not null && _repeating.TryGetValue(f, out HashSet<Block>? known)) return known;
        HashSet<Block> found = RepeatingBlocks(f);
        _repeating?.Add(f, found);
        return found;
    }

    /// <summary>
    /// EACH FUNCTION'S LOOPS, while a run lasts (RunCore). The run asks for
    /// them from five places -- the arrays it confirms, what to place in the
    /// frame, what each fresh result is -- each in a walk over every function
    /// of its own, and each asked again: a flow graph and two walks over it,
    /// with their tables, every time. Which blocks repeat is the flow graph's
    /// alone, and a run adds instructions, never a block or a branch, so the
    /// answer found once stands for the rest of the run; a function's sets
    /// hold only its loops' blocks. Only inside a run: the link's
    /// per-function rules (RunAtLink) ask between inliners.
    /// </summary>
    [ThreadStatic] private static Dictionary<Function, HashSet<Block>>? _repeating;

    private static HashSet<Block> RepeatingBlocks(Function f)
    {
        Cfg cfg = new(f);
        int count = f.Blocks.Count;
        // A LANDING PAD IS ENTERED FROM WHERE ITS HANDLER WAS INSTALLED (the
        // LabelAddr naming it), by an unwind no edge of the graph shows. With
        // that edge added, a pad that leads back into the loop that installed
        // it is on the loop's cycle, and one that leaves the loop is not --
        // it runs at most once however often its handler went in.
        List<Block>?[]? into = null;
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
                if (i.Op == Opcode.LabelAddr)
                    foreach (Block pad in i.Targets) ((into ??= new List<Block>?[count])[b.Order] ??= new()).Add(pad);
        int Degree(int b) => cfg.Succs(f.Blocks[b]).Count + (into?[b]?.Count ?? 0);
        Block Successor(int b, int k)
        {
            Edges succs = cfg.Succs(f.Blocks[b]);
            return k < succs.Count ? succs[k] : into![b]![k - succs.Count];
        }
        // THE STRONGLY CONNECTED PARTS (Tarjan's, by block position): a block
        // repeats if its part has two blocks or it is its own successor. One
        // walk over arrays, where two walks over sets and a lazy sequence of
        // successors per block were most of what the lifetime pass allocated
        // for this question; the blocks found are the same.
        int[] index = new int[count], low = new int[count];
        bool[] onStack = new bool[count];
        Array.Fill(index, -1);
        Stack<int> open = new();
        Stack<(int Block, int Next)> walk = new();
        HashSet<Block> repeating = new(ReferenceEqualityComparer.Instance);
        int counter = 0;
        for (int root = 0; root < count; root++)
        {
            if (index[root] >= 0) continue;
            index[root] = low[root] = counter++; open.Push(root); onStack[root] = true;
            walk.Push((root, 0));
            while (walk.Count > 0)
            {
                (int b, int next) = walk.Pop();
                if (next < Degree(b))
                {
                    walk.Push((b, next + 1));
                    int c = Successor(b, next).Order;
                    if (index[c] < 0)
                    {
                        index[c] = low[c] = counter++; open.Push(c); onStack[c] = true;
                        walk.Push((c, 0));
                    }
                    else if (onStack[c]) low[b] = Math.Min(low[b], index[c]);
                    continue;
                }
                if (walk.Count > 0) { int up = walk.Peek().Block; low[up] = Math.Min(low[up], low[b]); }
                if (low[b] != index[b]) continue;
                int top = open.Pop();
                onStack[top] = false;
                if (top == b)
                {
                    // Alone: a cycle only through an edge to itself.
                    for (int k = 0; k < Degree(b); k++)
                        if (Successor(b, k).Order == b) { repeating.Add(f.Blocks[b]); break; }
                    continue;
                }
                repeating.Add(f.Blocks[top]);
                do { top = open.Pop(); onStack[top] = false; repeating.Add(f.Blocks[top]); } while (top != b);
            }
        }
        return repeating;
    }

    /// <summary>The line the function's first instruction has: what code put before it is given.</summary>
    internal static int EntryLine(Function f, int otherwise) => f.Entry.Instrs.Count > 0 ? f.Entry.Instrs[0].Line : otherwise;

    /// <summary>An operand as a machine word, for a runtime routine that takes an nint (a null, a symbol, a register).</summary>
    internal static Operand Word(Function f, List<Instr> output, Operand value, int line)
    {
        switch (value)
        {
            case ImmOperand imm:
                return new ImmOperand(imm.Value, IrTypes.Word);
            case RegOperand { Reg: var r } when r.Type == IrTypes.Word:
                return value;
            case RegOperand { Reg.Type: IrType.I32 or IrType.I64 } reg:
                return RegOperand.Of(Word(f, output, reg.Reg, line));
            default:
            {
                VReg word = f.NewReg(IrTypes.Word);
                output.Add(new Instr { Op = Opcode.Copy, Dest = word, Operands = { value }, Line = line });
                return RegOperand.Of(word);
            }
        }
    }

    /// <summary>A register as a machine word: itself, or widened or narrowed to one.</summary>
    internal static VReg Word(Function f, List<Instr> output, VReg r, int line, string? name = null)
    {
        if (r.Type == IrTypes.Word || r.Type is not (IrType.I32 or IrType.I64)) return r;
        VReg word = f.NewReg(IrTypes.Word, name);
        output.Add(new Instr { Op = IrTypes.Word == IrType.I64 ? Opcode.ZExt32 : Opcode.Trunc64, Dest = word,
            Operands = { RegOperand.Of(r) }, Line = line });
        return word;
    }

    /// <summary>
    /// The free of an owned variable's object at a return or a throw: one
    /// whose site runs once a call (no renewal) was made outside every lap,
    /// so no lap's region can have given it back and made something else
    /// there -- its pointer is still its object's, and a region's object is
    /// given back with what it owns (Runtime.FreeHeld). One made round a loop
    /// may be last lap's, read after the header gave that lap back: Free,
    /// which leaves a region's block alone; its lap's end gave it back
    /// (LapFree.Held).
    /// </summary>
    private string OnceFreer(OwnedRecord record) => record.Renew is null && _heldFreer ? HeldFreer : Freer;

    private static Instr AppendFree(Function f, List<Instr> output, VReg pointer, int line, string callee = Freer)
    {
        // Ownership slots are machine words, and so is Runtime.Free's parameter.
        VReg argument = Word(f, output, pointer, line, "freeAddress");
        Instr free = new Instr { Op = Opcode.Call, Callee = callee,
            Operands = { RegOperand.Of(argument) }, Line = line };
        output.Add(free);
        return free;
    }

    /// <summary>Whether any register derived from the allocation is live just before it: a loop carrying last time's object.</summary>
    // LANDING PADS HAVE NO PREDECESSORS in the control-flow graph: an
    // exception arrives at a catch from anywhere in its try, and nothing
    // the handler reads is live anywhere else as the graph sees it. For a
    // lifetime that is exactly wrong -- an object freed inside a try and
    // read in its catch was read after it was given back. So a register a
    // handler reads before writing is taken to be live at every point in
    // the function, wherever the try that reaches it is.
    internal static HashSet<VReg> PadLive(Liveness liveness)
    {
        HashSet<VReg> live = new();
        foreach (Block b in liveness.Cfg.Function.Blocks)
            if (b.IsLandingPad) live.UnionWith(liveness.LiveIn(b));
        return live;
    }

    internal static bool LiveAtSelf(Liveness liveness, Block b, Instr alloc, HashSet<VReg> derived)
        => LiveAtSelf(liveness, PadLive(liveness), b, alloc, derived);

    /// <summary>
    /// WHETHER THE LAST LAP'S OBJECT IS STILL READ, out of memory, after this
    /// lap's is made: LiveAtSelf asks of registers, and an object put into a
    /// holder made here (Analyse: a struct, a frame slot, an object of this
    /// function) is alive in that word, not in any register, until this
    /// lap's replaces it there. A stack's growth -- `items` freed before the
    /// bigger array is made, then copied out of -- read a freed array: the
    /// words that may still hold an earlier object, walked forward from the
    /// allocation; a store of this lap's object clears its word, and a read
    /// of a word still so held, before the walk comes round to the allocation
    /// again, is the old object read.
    /// </summary>
    internal static bool HeldAtSelf(Function f, Liveness liveness, Block b, Instr alloc, Flow flow)
    {
        if (flow.HeldWrites is not { Count: > 0 } writes || flow.HeldReads is not { Count: > 0 } reads || alloc.Dest is null) return false;
        if (!Repeating(f).Contains(b)) return false;
        RegisterWrites all = AnalysisCache.WritesOf(f);
        // A HOLDER MADE ROUND A LOOP IS A BLOCK A LAP, and a word of one is not
        // a word of another: this lap's store clears this lap's block's word,
        // and the walk below takes every register for the one block. A
        // variable that may hold a block an earlier lap made (Flow.HeldVariables:
        // `prev = holder` at the end of the lap), live where this lap's object
        // is made, still reaches the last lap's object in that block's word:
        // read through it, the old object is read after the new one is made
        // (`prev.Items[0]`, of a List made each lap in one frame slot, read
        // the new lap's List).
        if (flow.HeldVariables is { Count: > 0 } variables)
        {
            HashSet<Block> repeating = Repeating(f);
            HashSet<VReg>? earlier = null;
            foreach ((VReg variable, VReg[] blocks) in variables)
                foreach (VReg block in blocks)
                    if (!all.TryGetValue(block, out WriteList made) || made.Count != 1 || BlockOf(made[0]) is not { } where || repeating.Contains(where))
                    {
                        (earlier ??= new()).Add(variable);
                        break;
                    }
            if (earlier is not null && reads.Any(r => r.At.Operands.Any(o => o is RegOperand { Reg: var through } && earlier.Contains(through)))
                && LiveAtSelf(liveness, PadLive(liveness), b, alloc, earlier))
                return true;
        }
        Block? BlockOf(Instr i)
        {
            foreach (Block x in f.Blocks)
                if (x.Instrs.Contains(i)) return x;
            return null;
        }
        // This lap's object: the allocation's result, through single copies.
        bool ThisLap(Operand o)
        {
            for (int depth = 0; depth < 8 && o is RegOperand { Reg: var r }; depth++)
            {
                if (r == alloc.Dest) return true;
                if (!all.TryGetValue(r, out WriteList ws) || ws.Count != 1
                    || ws[0] is not { Op: Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 or Opcode.SExt32 } copy) return false;
                o = copy.Operands[0];
            }
            return false;
        }
        Dictionary<Instr, List<(object Root, long Offset)>> wrote = new(ReferenceEqualityComparer.Instance), read = new(ReferenceEqualityComparer.Instance);
        foreach ((Instr at, object root, long offset) in writes)
            (wrote.TryGetValue(at, out var list) ? list : wrote[at] = new()).Add((root, offset));
        foreach ((Instr at, object root, long offset) in reads)
            (read.TryGetValue(at, out var list) ? list : read[at] = new()).Add((root, offset));
        // A landing pad is entered from where its handler went in (RepeatingBlocks).
        Dictionary<Block, List<Block>>? pads = null;
        foreach (Block x in f.Blocks)
            foreach (Instr i in x.Instrs)
                if (i.Op == Opcode.LabelAddr)
                    foreach (Block pad in i.Targets) ((pads ??= new(ReferenceEqualityComparer.Instance)).TryGetValue(x, out var to) ? to : pads[x] = new()).Add(pad);
        Dictionary<Block, HashSet<(object, long)>> entry = new(ReferenceEqualityComparer.Instance);
        Queue<(Block Block, int From, HashSet<(object, long)> Held)> work = new();
        work.Enqueue((b, b.Instrs.IndexOf(alloc) + 1, writes.Select(w => (w.Root, w.Offset)).ToHashSet()));
        while (work.Count > 0)
        {
            (Block at, int from, HashSet<(object, long)> state) = work.Dequeue();
            bool round = false;
            for (int k = from; k < at.Instrs.Count && state.Count > 0; k++)
            {
                Instr i = at.Instrs[k];
                if (ReferenceEquals(i, alloc)) { round = true; break; }
                if (read.TryGetValue(i, out var reading))
                    foreach ((object root, long offset) in reading)
                        if (offset < 0 ? state.Any(word => Equals(word.Item1, root)) : state.Contains((root, offset))) return true;
                if (wrote.TryGetValue(i, out var writing) && i.Operands.Count > 1 && ThisLap(i.Operands[1]))
                    foreach ((object root, long offset) in writing) state.Remove((root, offset));
                // A copy of words between holders (MemCopy, Analyse): its
                // source is read as any word of its root, so a copy from
                // words that may hold an earlier lap's object has answered
                // held above; one reaching here lands this lap's object or
                // none, and the words it lands in hold no earlier lap's.
                else if (writing is not null && i.Op == Opcode.MemCopy)
                    foreach ((object root, long offset) in writing) state.Remove((root, offset));
            }
            if (round || state.Count == 0) continue;
            List<Block> next = new();
            foreach (Block s in liveness.Cfg.Succs(at)) next.Add(s);
            if (pads is not null && pads.TryGetValue(at, out List<Block>? entered)) next.AddRange(entered);
            foreach (Block s in next)
            {
                if (!entry.TryGetValue(s, out var known)) { entry[s] = known = new(state); work.Enqueue((s, 0, new(known))); }
                else
                {
                    int before = known.Count;
                    known.UnionWith(state);
                    if (known.Count != before) work.Enqueue((s, 0, new(known)));
                }
            }
        }
        return false;
    }

    /// <summary>
    /// WHERE EACH LANDING PAD CAN BE ENTERED FROM: the blocks between the
    /// store of its label into a handler record (PushHandler) and the load
    /// of that record's link that takes it off again (PopHandler), as an
    /// over-approximation -- a pop's block is counted in, and a pad whose push
    /// is not found protects everything. What a pad reads is live where the
    /// pad can be entered, not everywhere: a foreach's finally reads its
    /// enumerator, and that made every iterator a loop walks look alive at
    /// the next one's making, so none was ever freed.
    /// </summary>
    internal static HashSet<VReg> PadLiveAt(Liveness liveness, Block at, int index = int.MaxValue)
    {
        HashSet<VReg> live = PadWhole(liveness, at);
        // In a push's own block, the pad is entered only after the push: an
        // allocation before it, in the same block, is outside its reach.
        if (liveness.PadFrom!.TryGetValue(at, out var from))
        {
            bool copied = false;
            foreach ((int after, HashSet<VReg> reads) in from)
            {
                if (index <= after) continue;
                if (!copied) { live = new HashSet<VReg>(live); copied = true; }
                live.UnionWith(reads);
            }
        }
        return live;
    }

    /// <summary>
    /// Whether `set` meets what a pad reads where instruction `index` of `at`
    /// can enter it: PadLiveAt(...).Overlaps(set), with no set made. Asked of
    /// every instruction of a block a pad can be entered from, the copy and
    /// the closure a lambda over `index` made were each call's.
    /// </summary>
    internal static bool PadLiveOverlaps(Liveness liveness, Block at, int index, HashSet<VReg> set)
    {
        if (PadWhole(liveness, at).Overlaps(set)) return true;
        if (liveness.PadFrom!.TryGetValue(at, out var from))
            foreach ((int after, HashSet<VReg> reads) in from)
                if (index > after && reads.Overlaps(set)) return true;
        return false;
    }

    /// <summary>What every pad `at` can enter reads, the push in its own block aside: kept with the liveness it was made from.</summary>
    private static HashSet<VReg> PadWhole(Liveness liveness, Block at)
    {
        Dictionary<Block, HashSet<VReg>>? table = liveness.PadRegions;
        if (table is null)
        {
            table = new(ReferenceEqualityComparer.Instance);
            liveness.PadFrom = new(ReferenceEqualityComparer.Instance);
            BuildPadRegions(liveness, table, liveness.PadFrom);
            liveness.PadRegions = table;
        }
        return table.TryGetValue(at, out HashSet<VReg>? whole) ? whole : Empty;
    }
    private static readonly HashSet<VReg> Empty = new();

    private static void BuildPadRegions(Liveness liveness, Dictionary<Block, HashSet<VReg>> table,
        Dictionary<Block, List<(int After, HashSet<VReg> Reads)>> partial)
    {
        Function f = liveness.Cfg.Function;
        Cfg cfg = liveness.Cfg;
        table[f.Entry] = table.GetValueOrDefault(f.Entry) ?? new HashSet<VReg>();
        // A handler record reached through a register written once with its
        // address (`%r = copy &slot`), as a coroutine's body keeps it.
        Dictionary<VReg, FrameSlot>? slotOf = null;
        FrameSlot? SlotAt(Operand o)
        {
            if (o is SlotOperand direct) return direct.Slot;
            if (o is not RegOperand r) return null;
            if (slotOf is null)
            {
                slotOf = new();
                Dictionary<VReg, int> writes = new();
                foreach (Block b in f.Blocks)
                    foreach (Instr i in b.Instrs)
                        if (i.Dest is { } d)
                        {
                            writes[d] = writes.GetValueOrDefault(d) + 1;
                            if (i.Op == Opcode.Copy && i.Operands[0] is SlotOperand { } s0) slotOf[d] = s0.Slot;
                        }
                foreach ((VReg d, int n) in writes) if (n > 1) slotOf.Remove(d);
            }
            return slotOf.TryGetValue(r.Reg, out FrameSlot? slot) ? slot : null;
        }
        foreach (Block pad in f.Blocks)
        {
            if (!pad.IsLandingPad) continue;
            HashSet<VReg> reads = liveness.LiveIn(pad).ToHashSet();
            if (reads.Count == 0) continue;
            // The push: a labeladdr of this pad stored into a frame slot.
            (Block B, int I, FrameSlot Record)? push = null;
            foreach (Block b in f.Blocks)
                for (int k = 0; k < b.Instrs.Count && push is null; k++)
                {
                    Instr i = b.Instrs[k];
                    if (i.Op != Opcode.LabelAddr || i.Dest is null || i.Targets.Count != 1 || !ReferenceEquals(i.Targets[0], pad)) continue;
                    for (int j = k + 1; j < b.Instrs.Count; j++)
                        if (b.Instrs[j] is { Op: Opcode.Store } st && st.Operands.Count >= 2 && st.Operands[1] is RegOperand v && v.Reg == i.Dest
                            && SlotAt(st.Operands[0]) is { } slot)
                        { push = (b, j, slot); break; }
                }
            List<Block> region;
            if (push is not { } p)
            {
                region = f.Blocks.ToList();
            }
            else
            {
                bool Pops(Block b) => b.Instrs.Any(i => i.Op == Opcode.Load && i.Offset == 0 && SlotAt(i.Operands[0]) == p.Record);
                region = new();
                HashSet<Block> seen = new(ReferenceEqualityComparer.Instance);
                Stack<Block> work = new();
                // A pop later in the push's own block ends it there.
                bool closedHere = p.B.Instrs.Skip(p.I + 1).Any(i => i.Op == Opcode.Load && i.Offset == 0 && SlotAt(i.Operands[0]) == p.Record);
                if (!closedHere) foreach (Block n in cfg.Succs(p.B)) work.Push(n);
                while (work.Count > 0)
                {
                    Block b = work.Pop();
                    if (!seen.Add(b)) continue;
                    region.Add(b);
                    if (Pops(b)) continue;
                    foreach (Block n in cfg.Succs(b)) work.Push(n);
                }
                // The push's own block, unless a path round a loop comes back
                // into it with the handler still pushed: from the push on.
                if (!seen.Contains(p.B))
                {
                    if (!partial.TryGetValue(p.B, out var list)) partial[p.B] = list = new();
                    list.Add((p.I, reads));
                }
            }
            foreach (Block b in region)
            {
                if (!table.TryGetValue(b, out HashSet<VReg>? live)) table[b] = live = new();
                live.UnionWith(reads);
            }
        }
    }

    /// <summary>
    /// The same, with the pads' live registers given: a caller asking about
    /// many allocations works them out once. The analysis may be older than
    /// the function (see <see cref="Liveness.WalkBackwards"/>); a derived
    /// register it does not know is taken to be live.
    /// </summary>
    internal static bool LiveAtSelf(Liveness liveness, HashSet<VReg> pads, Block b, Instr alloc, HashSet<VReg> derived)
    {
        // Only the pads that can be entered here keep what they read alive here.
        HashSet<VReg> padsHere = pads.Count == 0 ? pads : PadLiveAt(liveness, b, b.Instrs.IndexOf(alloc));
        foreach (VReg r in derived)
        {
            if (padsHere.Contains(r) || !liveness.Tracks(r)) return true;
        }
        // NOT ROUND A LOOP, what a register holds before the allocation is no
        // earlier lap's object of its own: a replaced object's field, its
        // barrier reading the old value up to the store (ScalarObjects), is
        // live from the entry and held only null there, and the message a
        // dropped exception was made with was never given back.
        if (!Repeating(liveness.Cfg.Function).Contains(b)) return false;
        foreach ((Instr i, ulong[] liveAfter) in liveness.WalkBackwards(b, skipNewer: true))
        {
            if (!ReferenceEquals(i, alloc))
            {
                continue;
            }
            // Live after the allocation minus what it defines is live before
            // it, as far as derived registers go: none of them is defined
            // by the allocation except its own result.
            foreach (VReg r in derived)
            {
                if (!ReferenceEquals(r, alloc.Dest) && Liveness.Test(liveAfter, r.Id))
                {
                    return true;
                }
            }
            return false;
        }
        return true;
    }

    /// <summary>
    /// Whether any of an object's registers is live across a suspension of a
    /// coroutine body (AsyncFrame.Suspend): live after the suspension, so in
    /// use when the body resumes. A register the analysis does not know, or
    /// one a landing pad reads, is taken to be.
    /// </summary>
    private static bool SuspendsWhileLive(Function f, Liveness liveness, HashSet<VReg> pads, HashSet<VReg> derived)
    {
        foreach (VReg r in derived)
        {
            if (pads.Contains(r) || !liveness.Tracks(r)) return true;
        }
        foreach (Block b in f.Blocks)
        {
            if (!b.Instrs.Any(x => x.Op == Opcode.Call && x.Callee == AsyncFrame.Suspend)) continue;
            foreach ((Instr i, ulong[] liveAfter) in liveness.WalkBackwards(b, skipNewer: true))
            {
                if (i.Op != Opcode.Call || i.Callee != AsyncFrame.Suspend) continue;
                foreach (VReg r in derived)
                {
                    if (Liveness.Test(liveAfter, r.Id)) return true;
                }
            }
        }
        return false;
    }

    private static bool ConstantSize(Function f, Operand o, out long size)
    {
        size = 0;
        for (int hops = 0; hops < 8; hops++)
        {
            switch (o)
            {
                case ImmOperand imm:
                    size = imm.Value;
                    return true;
                case RegOperand r:
                {
                    Instr? def = SingleDefinition(f, r.Reg);
                    if (def is null || def.Operands.Count != 1)
                    {
                        return false;
                    }
                    if (def.Op is not (Opcode.Copy or Opcode.SExt32 or Opcode.ZExt32 or Opcode.Trunc64))
                    {
                        return false;
                    }
                    o = def.Operands[0];
                    break;
                }
                default:
                    return false;
            }
        }
        return false;
    }

    private static Instr? SingleDefinition(Function f, VReg r)
    {
        Instr? found = null;
        foreach (Block b in f.Blocks)
        {
            foreach (Instr i in b.Instrs)
            {
                if (ReferenceEquals(i.Dest, r))
                {
                    if (found is not null)
                    {
                        return null;
                    }
                    found = i;
                }
            }
        }
        return found;
    }

    // ---- the module's verdict ----------------------------------------------------------

    private bool AnyAllocationReachable(Module m, Dictionary<string, Function> byName)
    {
        if (m.PreserveExports || m.Entry is null || !byName.TryGetValue(m.Entry, out Function? entry))
        {
            return true;        // a library: its consumers decide
        }
        // A PROGRAM THAT TALKS TO THE COLLECTOR ITSELF has one (Lowering).
        if (m.CallsCollector) return true;
        return CollectorSites(m, byName, entry, paths: false).Count > 0;
    }



    /// <summary>
    /// THE ALLOCATIONS A COLLECTOR IS STILL NEEDED FOR, reachable from the
    /// entry over code and data. A function reaches what it calls and every
    /// symbol it names; a data item -- a vtable, a descriptor -- every symbol
    /// its relocations name. A block that ends in a trap is the program dying,
    /// and what it allocates on the way decides nothing.
    ///
    /// An allocation this pass owns is freed on every path out of its
    /// function. So is the object a fresh function RETURNS, wherever the call
    /// to it is owned: the caller frees it. Such an allocation counts only if
    /// its function is reached through a call that does not own the result
    /// and runs more than once (a call that runs once makes it once) --
    /// through any path at all -- and a function's other allocations count
    /// wherever it is reached. Judging the returned object by the function
    /// alone made every program that called a fresh helper need a collector.
    ///
    /// PAST THE BUDGET, for the report alone: where unwinds are unbounded the
    /// answer is the reasons, and nothing else is looked at; asked to go on,
    /// it walks as if they were bounded and answers the sites that would be
    /// left, which is the rest of what stands between the program and no
    /// collector (AllocationReport).
    /// </summary>
    private List<string> CollectorSites(Module m, Dictionary<string, Function> byName, Function entry, bool paths, bool pastBudget = false)
    {
        Dictionary<string, DataItem> data = new(StringComparer.Ordinal);
        foreach (DataItem d in m.Data) data[d.Name] = d;

        // A DESCRIPTOR'S METHODS ARE REACHED BY THE CALLS THAT REACH THEM. A
        // virtual call the pass resolved (IndirectTargets) reaches exactly its
        // overrides, so a live type's other methods -- an exception's
        // ToString, its trace -- are not reached just because the type is.
        // Any virtual call left unresolved could reach any of them, and then
        // every method of every live descriptor is reached, as before. An
        // indirect call that is not virtual calls through an address some
        // code or data named, which the walk follows anyway.
        bool everyMethod = m.Functions.Any(f => f.Blocks.Any(b => b.Instrs.Any(i =>
            i.Op == Opcode.CallIndirect && i.DispatchType is not null && (_indirect is null || !_indirect.ContainsKey(i)))));

        // Whether each symbol has been reached, and whether through a use
        // that does not own a fresh result (true is the stronger state).
        Dictionary<string, bool> reached = new(StringComparer.Ordinal);
        Dictionary<string, string> reachedFrom = new(StringComparer.Ordinal);
        Stack<(string Name, bool Unowned)> work = new();
        void Reach(string name, bool unowned, string? from)
        {
            if (reached.TryGetValue(name, out bool was) && (was || !unowned)) return;
            reached[name] = unowned;
            if (from is not null) reachedFrom[name] = from;
            work.Push((name, unowned));
        }
        Reach(entry.Name, true, null);

        List<string> sites = new();
        HashSet<Instr> counted = new(ReferenceEqualityComparer.Instance);
        OnceRun once = new(m, byName, entry);
        // THE THROW BUDGET: a catch that can run more than once, or an async
        // body, lets unwinds come round without bound, and what they leave
        // behind with them -- a collector, each the reason.
        List<string> repeating = RepeatingCatches(m, once);
        if (repeating.Count > 0 && !pastBudget) return paths ? repeating.Select(r => r + "\n      what unwinds to it is unbounded").ToList() : repeating;
        // A held object of a field that leaks is no owner's to free.
        HashSet<string> leaky = LeakyFields(once);
        bool Leaky(Instr i) => _heldBy.TryGetValue(i, out string? field) && leaky.Contains(field);
        while (work.Count > 0)
        {
            (string name, bool unowned) = work.Pop();
            if (reached[name] != unowned) continue;     // superseded by a stronger visit
            if (data.TryGetValue(name, out DataItem? item))
            {
                bool descriptor = IsDescriptor(name);
                foreach (DataReloc r in item.Relocs)
                    if (everyMethod || !descriptor || !byName.ContainsKey(r.Symbol)) Reach(r.Symbol, true, name);
                continue;
            }
            if (!byName.TryGetValue(name, out Function? f)) continue;
            _freshOrigins.TryGetValue(f.Name, out HashSet<Instr>? origins);
            foreach (Block b in f.Blocks)
            {
                // A BLOCK THAT ENDS IN A TRAP goes on into its last call -- a
                // throw, and what the unwind runs -- unless that call ends the
                // program (DyingFrom): the entry stub's Runtime.Exit, after its
                // Main. What it makes on the way to the trap is made on the way
                // to one of boundedly many unwinds (the throw budget), and so
                // is what is thrown.
                bool trapping = b.Terminator is { Op: Opcode.Unreachable };
                int dying = trapping ? DyingFrom(b) : b.Instrs.Count;
                int lastCall = trapping ? b.Instrs.FindLastIndex(x => x.Op is Opcode.Call or Opcode.CallIndirect) : -1;
                for (int at = 0; at < b.Instrs.Count && at < dying; at++)
                {
                    Instr i = b.Instrs[at];
                    bool origin = origins is not null && origins.Contains(i);
                    if (!(trapping && at < lastCall) && i.Callee is not null && IsAllocator(i.Callee) && !_owned.Contains(i) && !_permanent.Contains(i)
                        && !(_fieldOwned.Contains(i) && !Leaky(i)) && !(_thrown.Contains(i) && Doomed(f, b)) && !once.RunsOnce(f, b)
                        && (!origin || unowned) && counted.Add(i))
                    {
                        // AND WHY: the instruction the object escapes through,
                        // which is what there is to fix.
                        string why = "";
                        if (paths && i.Dest is not null)
                        {
                            Flow flow = Analyse(f, new[] { i.Dest }, _summaries ?? new(), i);
                            why = flow.Escapes && flow.Why is { } via
                                ? $"\n      escapes: {via.Op} {via.Callee} {string.Join(" ", via.Operands)}{(via.Field is null ? "" : " field " + via.Field)}"
                                : "\n      escapes: no (kept for its lifetime, not its flow)";
                        }
                        sites.Add(paths ? $"{f.Name}:{i.Line} {i.Callee}{why}\n      reached: {Path(f.Name)}" : f.Name);
                    }
                    if (i.Callee is not null && !_owned.Contains(i))
                    {
                        // The callee's returned object is freed here when the
                        // call is owned; handed on as this function's own
                        // result, it is owned exactly as far as this one is.
                        // A CALL THAT RUNS ONCE makes the object it returns
                        // once, kept or not, so the callee's fresh result
                        // counts nothing here, as for a call that frees it: a
                        // static initialiser's failure message, String.Concat
                        // returned into TypeInitializationException (1823).
                        // The callee's other allocations count as ever.
                        bool ownedCall = _ownedCalls.Contains(i) && !(_heldCalls.Contains(i) && Leaky(i));
                        bool callUnowned = ownedCall || once.RunsOnce(f, b) ? false : origin ? unowned : true;
                        Reach(i.Callee, callUnowned, f.Name);
                    }
                    foreach (Operand o in i.Operands) if (o is SymOperand sym) Reach(sym.Name, true, f.Name);
                    if (i.Op == Opcode.CallIndirect && _indirect is not null && _indirect.TryGetValue(i, out string[]? targets))
                        foreach (string t in targets) Reach(t, true, f.Name);
                }
            }
        }
        return sites;

        string Path(string name)
        {
            List<string> chain = new() { name };
            while (reachedFrom.TryGetValue(chain[^1], out string? up) && chain.Count < 8 && !chain.Contains(up)) chain.Add(up);
            return string.Join(" <- ", chain);
        }
    }

    /// <summary>
    /// Where a block that ends in a trap starts dying: its last call, when
    /// that call ends the program (RuntimeAbi.EndsProcess); otherwise the
    /// block's length -- a throw comes back by an unwind, to a catch -- and
    /// nothing at all where it calls nothing.
    /// </summary>
    internal static int DyingFrom(Block b)
    {
        if (b.Terminator is not { Op: Opcode.Unreachable }) return b.Instrs.Count;
        for (int at = b.Instrs.Count - 1; at >= 0; at--)
            if (b.Instrs[at].Op is Opcode.Call or Opcode.CallIndirect)
                return b.Instrs[at].Op == Opcode.Call && RuntimeAbi.EndsProcess(b.Instrs[at].Callee) ? at : b.Instrs.Count;
        return 0;
    }

    /// <summary>
    /// WHAT RUNS AT MOST ONCE IN A RUN. An allocation made at most once needs
    /// no collector: were it never freed, it would cost one object for the
    /// life of the program, as a C program's tables made at start-up do --
    /// the tables a probe makes, the message a fatal path builds. The entry
    /// and every static initialiser run once; so does a function every direct
    /// call to which is in a block that runs once of a function that does,
    /// and whose address nothing takes. Found from that start outward, so a
    /// recursive function is never among them. A block runs once when it is
    /// on no cycle, a landing pad's entry from its handler's install counted
    /// (Repeating).
    /// </summary>
    private sealed class OnceRun
    {
        private readonly HashSet<string> _once = new(StringComparer.Ordinal);
        private readonly Dictionary<Function, HashSet<Block>> _blocks = new();

        public OnceRun(Module m, Dictionary<string, Function> byName, Function entry)
        {
            HashSet<string> addressed = new(StringComparer.Ordinal);
            foreach (DataItem d in m.Data) foreach (DataReloc r in d.Relocs) addressed.Add(r.Symbol);
            // Only calls the program can make count against a function: a
            // caller nothing reaches runs never, not many times. Reached over
            // calls, named addresses and data, as widely as anything is.
            Dictionary<string, DataItem> data = new(StringComparer.Ordinal);
            foreach (DataItem d in m.Data) data[d.Name] = d;
            HashSet<string> reached = new(StringComparer.Ordinal) { entry.Name };
            Stack<string> pending = new();
            pending.Push(entry.Name);
            foreach (Function f in m.Functions)
                if (f.Name.Contains("StaticInit$", StringComparison.Ordinal) && reached.Add(f.Name)) pending.Push(f.Name);
            while (pending.TryPop(out string? name))
            {
                if (data.TryGetValue(name, out DataItem? item))
                {
                    foreach (DataReloc r in item.Relocs) if (reached.Add(r.Symbol)) pending.Push(r.Symbol);
                    continue;
                }
                if (!byName.TryGetValue(name, out Function? g)) continue;
                foreach (Block b in g.Blocks)
                    foreach (Instr i in b.Instrs)
                    {
                        if (i.Callee is not null && reached.Add(i.Callee)) pending.Push(i.Callee);
                        foreach (Operand o in i.Operands) if (o is SymOperand sym && reached.Add(sym.Name)) pending.Push(sym.Name);
                    }
            }
            Dictionary<string, List<(Function F, Block B)>> calls = new(StringComparer.Ordinal);
            foreach (Function f in m.Functions.Where(f => reached.Contains(f.Name)))
                foreach (Block b in f.Blocks)
                    foreach (Instr i in b.Instrs)
                    {
                        foreach (Operand o in i.Operands) if (o is SymOperand sym) addressed.Add(sym.Name);
                        if (i.Op == Opcode.Call && i.Callee is not null)
                        {
                            if (!calls.TryGetValue(i.Callee, out var list)) calls[i.Callee] = list = new();
                            list.Add((f, b));
                        }
                    }
            _once.Add(entry.Name);
            foreach (Function f in m.Functions)
                if (IsStaticInitialiser(f.Name) && f.Async is null) _once.Add(f.Name);

            // A LATCHED FUNCTION RUNS ONCE HOWEVER OFTEN IT IS CALLED: it
            // begins `if (done) return; done = true;` on a static nothing
            // anywhere sets to anything but true, and whose address nothing
            // takes. Every call after the first returns at the test.
            Dictionary<string, bool> latchOnly = new(StringComparer.Ordinal);
            foreach (Function f in m.Functions.Where(f => reached.Contains(f.Name)))
                foreach (Block b in f.Blocks)
                    foreach (Instr i in b.Instrs)
                    {
                        if (i.Op == Opcode.Store && i.Operands.Count == 2 && i.Operands[0] is SymOperand { Name: var flag })
                        {
                            latchOnly[flag] = latchOnly.GetValueOrDefault(flag, true) && i.Operands[1] is ImmOperand { Value: not 0 };
                            if (i.Operands[1] is SymOperand { Name: var stored }) latchOnly[stored] = false;
                        }
                        else
                            for (int k = 0; k < i.Operands.Count; k++)
                                if (i.Operands[k] is SymOperand { Name: var named } && !(i.Op == Opcode.Load && k == 0))
                                    latchOnly[named] = false;
                    }
            _latchOnly = latchOnly;
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (Function f in m.Functions)
                {
                    if (_once.Contains(f.Name) || f.Async is not null || addressed.Contains(f.Name)
                        || !calls.TryGetValue(f.Name, out var sites) || sites.Count == 0) continue;
                    if (sites.All(site => _once.Contains(site.F.Name) && BlockOnce(site.F, site.B)))
                    {
                        _once.Add(f.Name);
                        changed = true;
                    }
                }
            }
        }

        public bool RunsOnce(Function f, Block b) => _once.Contains(f.Name) && BlockOnce(f, b) || LatchedBlocks(f).Contains(b);

        private Dictionary<string, bool> _latchOnly = new(StringComparer.Ordinal);
        private readonly Dictionary<Function, HashSet<Block>> _latched = new();

        /// <summary>
        /// THE BLOCKS A LATCH LETS THROUGH ONCE: `if (done) ...; done = true;`
        /// on a static nothing sets but to true and whose address nothing
        /// takes. The block that sets it is entered only from the test, only
        /// while the flag is clear, and sets it before any call could come
        /// back round -- so it runs at most once in the whole run, whoever
        /// calls its function and however often (or from a loop the function
        /// was inlined into). So does every block it dominates that cannot
        /// come round to itself again without passing through it.
        /// </summary>
        private HashSet<Block> LatchedBlocks(Function f)
        {
            if (_latched.TryGetValue(f, out HashSet<Block>? known)) return known;
            HashSet<Block> found = new(ReferenceEqualityComparer.Instance);
            foreach ((Block b, HashSet<string> flags) in LatchedBy(f))
                if (flags.Any(flag => _latchOnly.GetValueOrDefault(flag))) found.Add(b);
            _latched[f] = found;
            return found;
        }

        /// <summary>
        /// Each block a latch would let through once, with the flags whose
        /// latch would (LatchedBlocks): a flag counts only where nothing
        /// anywhere sets it but to true, which the whole program says.
        /// </summary>
        internal static Dictionary<Block, HashSet<string>> LatchedBy(Function f)
        {
            Dictionary<Block, HashSet<string>> found = new(ReferenceEqualityComparer.Instance);
            if (f.Async is not null) return found;
            // Each register written once: a flag read into a local before a
            // loop, tested in it, was the flag's old value lap after lap.
            Dictionary<VReg, Instr> defs = new();
            HashSet<VReg> many = new();
            foreach (Block b in f.Blocks) foreach (Instr i in b.Instrs) if (i.Dest is not null && !defs.TryAdd(i.Dest, i)) many.Add(i.Dest);
            Cfg? cfg = null;
            foreach (Block test in f.Blocks)
            {
                if (test.Terminator is not { Op: Opcode.Branch, Operands: [RegOperand { Reg: var cond }] } branch || branch.Targets.Count != 2
                    || many.Contains(cond) || !defs.TryGetValue(cond, out Instr? read)) continue;
                Block clear = branch.Targets[1];
                if (read is { Op: Opcode.Eq, Operands: [RegOperand { Reg: var inner }, ImmOperand { Value: 0 }] })
                {
                    clear = branch.Targets[0];
                    if (many.Contains(inner) || !defs.TryGetValue(inner, out read)) continue;
                }
                // THE FLAG READ IN THE TEST'S OWN BLOCK, where it is tested: the
                // value as it is when the latch decides.
                if (read is not { Op: Opcode.Load, Operands: [SymOperand { Name: var flag } at] } || ReferenceEquals(clear, test) || !test.Instrs.Contains(read)) continue;
                cfg ??= new Cfg(f);
                if (cfg.Preds(clear).Count != 1 || cfg.IsRoot(clear)) continue;
                bool sets = false;
                foreach (Instr i in clear.Instrs)
                {
                    if (i.Op is Opcode.Call or Opcode.CallIndirect) break;
                    if (i.Op == Opcode.Store && i.Operands[0] is SymOperand { Name: var set } where && set == flag && where.Offset == at.Offset
                        && i.Operands[1] is ImmOperand { Value: not 0 }) { sets = true; break; }
                }
                if (!sets) continue;
                foreach (Block b in f.Blocks)
                {
                    if (!cfg.Dominates(clear, b)) continue;
                    if (ReferenceEquals(b, clear) || !ComesRound(cfg, b, clear))
                    {
                        if (!found.TryGetValue(b, out HashSet<string>? flags)) found[b] = flags = new(StringComparer.Ordinal);
                        flags.Add(flag);
                    }
                }
            }
            return found;
        }

        /// <summary>Whether `b` can reach itself again without passing through `latch`.</summary>
        private static bool ComesRound(Cfg cfg, Block b, Block latch)
        {
            // The unwind into a landing pad goes from where its handler was
            // installed (the LabelAddr), as Repeating counts it.
            static IEnumerable<Block> Next(Cfg cfg, Block x) =>
                cfg.Succs(x).Concat(x.Instrs.Where(i => i.Op == Opcode.LabelAddr).SelectMany(i => i.Targets));
            HashSet<Block> seen = new(ReferenceEqualityComparer.Instance);
            Stack<Block> work = new(Next(cfg, b));
            while (work.TryPop(out Block? x))
            {
                if (ReferenceEquals(x, b)) return true;
                if (ReferenceEquals(x, latch) || !seen.Add(x)) continue;
                foreach (Block next in Next(cfg, x)) work.Push(next);
            }
            return false;
        }

        private bool BlockOnce(Function f, Block b)
        {
            if (!_blocks.TryGetValue(f, out var known))
            {
                _blocks[f] = known = Repeating(f);
            }
            return !known.Contains(b);
        }
    }

    /// <summary>
    /// --alloc-report: every allocation a collector would still be needed
    /// for -- reachable from the entry over code and data as
    /// AnyAllocationReachable walks it, not promoted to the frame and not
    /// owned -- one line each, function and source line, on stderr. What is
    /// left between a program and needing no collector at all.
    /// </summary>
    private void AllocationReport(Module m, Dictionary<string, Function> byName)
    {
        if (m.Entry is null || !byName.TryGetValue(m.Entry, out Function? entry))
        {
            Console.Error.WriteLine("alloc report: " + m.Name + " has no entry; compile the whole program to see it");
            return;
        }
        // The throw budget and the fields that leak, as CollectorSites decides with them.
        OnceRun budget = new(m, byName, entry);
        List<string> repeating = RepeatingCatches(m, budget);
        List<string> sites = CollectorSites(m, byName, entry, paths: true, pastBudget: true);
        foreach (string line in _fieldReport.Where(l => Switches.AllocReportOnly is not { } which || l.Contains(which, StringComparison.Ordinal)))
            Console.Error.WriteLine("alloc report: field " + line);
        Console.Error.WriteLine($"alloc report: owned fields {_fieldsJudged.Owned} of {_fieldsJudged.Judged}");
        Console.Error.WriteLine($"alloc report: thrown {_thrown.Count} ({_thrownType.Count} typed), catches keeping: {(_keptCatchAll ? "everything; " : "")}{string.Join(", ", _keptCatches.Take(12))}");
        Console.Error.WriteLine($"alloc report: unwinds {(repeating.Count == 0 ? "bounded" : "unbounded: " + string.Join("; ", repeating.Take(6)))}");
        HashSet<string> leaking = LeakyFields(budget);
        if (leaking.Count > 0) Console.Error.WriteLine($"alloc report: fields a store may replace unfreed, more than once: {string.Join(", ", leaking.Order(StringComparer.Ordinal).Take(12))}");
        if (Switches.AllocReportOnly is { } which)
            foreach (Function f in m.Functions.Where(f => f.Name.Contains(which, StringComparison.Ordinal)))
                for (int p2 = 0; p2 < f.Params.Count; p2++)
                {
                    Flow why = Analyse(f, new[] { f.Params[p2] }, _summaries ?? new(), null);
                    Console.Error.WriteLine($"alloc report: {f.Name} param {p2} escapes={why.Escapes} via {why.Why?.Op} {why.Why?.Callee} {string.Join(" ", why.Why?.Operands.Select(o => o.ToString()) ?? Array.Empty<string>())}");
                }
        int indirect = m.Functions.Sum(f => f.Blocks.Sum(b => b.Instrs.Count(i => i.Op == Opcode.CallIndirect)));
        Console.Error.WriteLine($"alloc report: virtual calls resolved {_indirect?.Count ?? 0} of {indirect}"
            + string.Concat((_indirect ?? new()).Values.Where(t => Switches.AllocReportOnly is { } only && t.Any(x => x.Contains(only, StringComparison.Ordinal))).Take(3).Select(t => "; [" + string.Join(", ", t) + "]"))
            + string.Concat(m.Functions.SelectMany(f => f.Blocks.SelectMany(b => b.Instrs).Select(i => (f, i)))
                .Where(x => x.i.Op == Opcode.CallIndirect && x.i.DispatchType is not null && (_indirect is null || !_indirect.ContainsKey(x.i)))
                .GroupBy(x => x.i.DispatchType).Take(12)
                .Select(g => "; unresolved " + g.Key + " in " + string.Join(", ", g.Select(x => x.f.Name + ":" + x.i.Line).Distinct().Take(6)))));
        foreach (string why in _unresolvedWhy ?? new()) Console.Error.WriteLine("alloc report: unresolved " + why);
        Console.Error.WriteLine("alloc report: thrown not just made: " + string.Join(", ", (_foreignTypes ?? new HashSet<string>()).Order(StringComparer.Ordinal).Take(20)));
        // UNBOUNDED UNWINDS ARE A COLLECTOR ON THEIR OWN, each the reason; the
        // sites listed after them are those a walk as if the budget held
        // finds, which the program would still need one for without them.
        if (repeating.Count > 0)
        {
            Console.Error.WriteLine($"alloc report: {repeating.Count} unwind(s) without bound still need a collector");
            foreach (string why in repeating.OrderBy(x => x, StringComparer.Ordinal)) Console.Error.WriteLine("  " + why + "\n      what unwinds to it is unbounded");
            Console.Error.WriteLine($"alloc report: past the throw budget, as if unwinds were bounded: {sites.Count} allocation(s) still need a collector");
        }
        else
            Console.Error.WriteLine($"alloc report: {sites.Count} allocation(s) still need a collector");
        foreach (string site in sites.OrderBy(x => x, StringComparer.Ordinal)) Console.Error.WriteLine("  " + site);
    }
}
