#nullable enable
using Corsac.Lang.Ir;
using System.Threading.Tasks;

namespace Corsac.Lang.Opt;

using Block = Corsac.Lang.Ir.Block;

/// <summary>
/// Inlining: a call to a small function, or to one called from exactly one
/// place, becomes the function's body at the call site.
///
/// On a 486 a call is not cheap -- the push of the arguments, the call, the
/// frame setup, the epilogue and the caller's stack adjustment are a dozen
/// instructions around a body that is often three -- and the lowering
/// produces a great many small functions, because the standard library is
/// written as small functions and the prelude's intrinsics route through
/// runtime routines. Inlining is what turns that shape into straight-line
/// code the rest of the optimiser can see through: constants flow into
/// the body, dead branches fold, and the register allocator sees one
/// function instead of a call it has to save everything around.
///
/// The IR makes this mechanical. A callee's blocks, registers and frame
/// slots are cloned into the caller with fresh identities, the arguments
/// are copied into the cloned parameters, the call site's block is split
/// so the instructions after the call become the continuation, and every
/// return in the clone becomes a copy into the call's destination and a
/// jump to the continuation. Nothing is SSA, so no phi nodes are needed.
///
/// What is refused: recursive functions (a cycle in the call graph),
/// functions containing exception landing pads or handler records (their
/// unwind state names a frame, and moving them is a job for later),
/// functions whose address is taken (something calls them indirectly, so
/// the body must stay), and anything over the size budget unless it has a
/// single caller, where inlining shrinks the program rather than growing
/// it. Callees are processed bottom-up so a leaf inlined into its caller
/// travels with that caller when it is inlined in turn.
/// </summary>
public sealed class Inline : IParallelModulePass
{
    public string Name => "inline";

    /// <summary>Optional profitability diagnostics; never changes decisions.</summary>
    public Action<Function, Function, string>? TraceDecision { get; set; }

    /// <summary>Bodies up to this many instructions are inlined wherever they are called.</summary>
    public int SmallBody { get; init; } = 40;

    /// <summary>Bounded allowance for argument staging, pushes and callee
    /// reloads avoided by inlining. This is a size/call-cost estimate, not
    /// a measured cycle model. Zero preserves the ordinary fixed budget.</summary>
    public int ArgumentWordCredit { get; init; }

    /// <summary>Extra duplication cost for conditional control flow. Kept
    /// separate from growth accounting and allocation-exposure budgets.</summary>
    public int ConditionalBranchCost { get; init; }

    /// <summary>Bounded extra budget when a constant argument controls a branch.
    /// Folding that branch can expose non-escaping allocation paths.</summary>
    public int ConstantBranchBody { get; init; } = 160;

    /// <summary>Expose child allocations made while initializing a fresh local owner.
    /// The normal growth, recursion and exception-region guards still apply.</summary>
    public int FreshOwnerBody { get; init; } = 320;

    /// <summary>
    /// A callee this size or smaller that makes a virtual call on an object
    /// its caller has just made and handed it -- a List built from an
    /// iterator Select made, a sequence walked by foreach -- comes into the
    /// caller, where the object's type is known: the call through it is then
    /// direct (Devirtualize) and the object the caller's to free.
    /// </summary>
    public int FreshArgumentBody { get; init; } = 320;

    /// <summary>
    /// Whether a callee with a try of its own may come in (Inlineable); never
    /// into an async body or iterator. Off: on, a LINQ test went from 59% of
    /// its blocks freed by the program to 48% -- whole consumers came in, and
    /// what they walked then reached calls through a vtable that nothing made
    /// direct. Kept for the pass that devirtualizes after it.
    /// </summary>
    public bool InlineHandlers { get; init; }

    /// <summary>
    /// A callee this size or smaller every return of which is an object it
    /// has just made -- an iterator method's machine, a factory -- comes into
    /// the caller, which then knows the object's type (FreshArgumentBody,
    /// Devirtualize).
    /// </summary>
    public int FreshResultBody { get; init; } = 120;

    /// <summary>Optional separate growth cap for exposing child allocations.
    /// Zero keeps the ordinary growth cap; size policies can preserve this
    /// opportunity without expanding unrelated arithmetic helpers.</summary>
    public int FreshOwnerGrowthLimit { get; init; }

    /// <summary>A function may not grow past this many instructions by inlining.</summary>
    public int GrowthLimit { get; init; } = 4000;

    /// <summary>
    /// NOR PAST THIS MANY BY A BODY WITH ONE CALLER, which otherwise moves
    /// whatever its size, as it shrinks the image: the passes over one
    /// function -- escape, regions, the allocator -- grow faster than the
    /// function does, and dynamic's dispatcher over every primitive's
    /// members, moved into the unit's one call of it, was a single function
    /// of 4.6 MB that took 3.6 GB and twice the time to compile.
    /// </summary>
    public int SingleCallerLimit { get; init; } = 60000;

    /// <summary>
    /// A BODY WITH ONE CALLER STAYS WHERE IT IS, past this many instructions,
    /// when the unit is a library's or a module's: nothing there is dropped
    /// for want of a caller (RemoveDeadFunctions keeps every export), so the
    /// body moved was a copy. The GUI module's record dispatcher, a hundred
    /// kilobytes, was in its one caller, that caller in its own one, and
    /// itself: three times. A call to a body this size costs nothing beside
    /// it.
    /// </summary>
    public int KeptBodyCopyLimit { get; init; } = 300;


    /// <summary>
    /// Bodies up to this many instructions are inlined however large the
    /// caller has grown: no bigger than the call they replace -- arguments
    /// pushed, the call, the frame, the result moved -- they cannot grow it.
    /// Past the growth limit every getter, Math.Min and List indexer in the
    /// compiler's own large methods stayed a call.
    /// </summary>
    public int TinyBody { get; init; } = 12;

    /// <summary>
    /// Keep the free helper alive even though nothing calls it yet. Escape
    /// analysis has not run when the first inlining round strips dead code,
    /// and it is escape analysis that inserts the calls; without this the
    /// helper would be gone before the pass that needs it. The round after
    /// escape analysis leaves this off, so a program that gained no free
    /// still carries none of it.
    /// </summary>
    public bool KeepFreeHelper { get; init; }

    /// <summary>Functions never inlined in this run, by label (the link's first round keeps the allocators).</summary>
    public IReadOnlyCollection<string> Keep { get; init; } = Array.Empty<string>();

    /// <summary>The run that puts Runtime.AllocFastSized in place (AllocatorFastPaths), which every other run keeps a call.</summary>
    public bool PlacesAllocations { get; init; }

    public int Workers { get; set; } = 1;

    /// <summary>
    /// The names the last run kept whether or not anything called them: what
    /// the sweep after the late passes keeps as well (Pipeline.RunLate), the
    /// allocators the backend puts in place among them.
    /// </summary>
    internal IReadOnlySet<string>? Pinned { get; private set; }

    public void Run(Module m)
    {
        bool keepsEverything = m.Entry is null;
        // A body's stores as of this run: a round that inlined into it since
        // may have given it one.
        lock (_storesField) _storesField.Clear();
        Dictionary<string, Function> byName = new(StringComparer.Ordinal);
        foreach (Function f in m.Functions)
        {
            byName[f.Name] = f;
        }

        HashSet<string> addressTaken;
        Dictionary<string, int> callers;
        HashSet<Function> recursive;
        List<Function> order;
        if (Workers > 1 && m.Functions.Count > 1)
        {
            Analyses analysis = AnalyzeParallel(m, byName, Workers);
            addressTaken = analysis.Addresses;
            callers = analysis.Callers;
            recursive = analysis.Recursive;
            order = analysis.Order;
        }
        else
        {
            addressTaken = AddressTaken(m);
            callers = CountCallers(m);
            recursive = RecursiveFunctions(m, byName);
            order = BottomUp(m, byName);
        }
        // TWO QUESTIONS, NOT ONE. Whether a body must stay -- something takes
        // its address: a vtable slot, a delegate -- and whether a call to it
        // may become its body. Every virtual and interface method is in a
        // vtable, so answering the second with the first kept every direct
        // call to List.Count, List[i], Add, TryGetValue, Equals and GetHashCode
        // a call. Only these are never inlined: what the later passes find by
        // name (below) and what the caller asked to keep.
        HashSet<string> pinned = new(Keep, StringComparer.Ordinal);
        if (KeepFreeHelper)
        {
            pinned.Add(Escape.Freer);
            pinned.Add(Escape.HeldFreer);
            pinned.Add(Escape.FieldFreer);
            pinned.Add(Escape.ReplacedFreer);
            pinned.Add(Escape.OwnedReplacedFreer);
            pinned.Add(OwnedElements.Freer);
            pinned.Add(OwnedElements.ArrayFreer);
            pinned.Add(OwnedElements.Marker);
            pinned.Add(Escape.StorageFreer);
            // What the region pass calls (RegionPointsTo), after the inliner has run.
            pinned.Add(RegionPointsTo.Enter);
            pinned.Add(RegionPointsTo.Leave);
            pinned.Add(RegionPointsTo.LoopTop);
            pinned.Add(RegionPointsTo.InRegion);
            pinned.Add(RegionPointsTo.Near);
            pinned.Add(RegionPointsTo.Catch);
            // An array grown where it is (Runtime.GrowInPlace), a call the
            // lifetime and region passes know by name to keep nothing
            // (Escape.IsCollectorNote, RegionPointsTo.Harmless). Inlined,
            // its body handed the collection's storage to Gc.RegionGrow,
            // whose stores into the thread's block leaked it: never owned,
            // never made beside its collection, never a region's top, so
            // never grown where it was.
            pinned.Add(Corsac.Lang.Lto.RuntimeAbi.GrowInPlace);
            // What a program that needs no collector allocates and frees with.
            pinned.Add(Escape.ManualAllocator);
            pinned.Add(Escape.ManualObjectAllocator);
            pinned.Add(Escape.ManualFreer);
            pinned.Add(Escape.ManualLive);
            // And the collector's free and liveness test, which such a
            // program's frees are retargeted from: inlined first, the calls
            // to retarget would be gone and the collector with them kept.
            pinned.Add(Escape.CollectorFreer);
            pinned.Add(Escape.CollectorLive);
            // And what a thread tells the collector, which such a program drops.
            pinned.Add(Escape.ThreadBlocking);
            pinned.Add(Escape.ThreadBlockingWith);
            pinned.Add(Escape.RuntimeBlocking);
            pinned.Add(Escape.ThreadUnblocking);
            pinned.Add(Escape.ThreadSafePoint);
            pinned.Add(Escape.ThreadRegister);
            // And the question whether there is one, answered only then.
            pinned.Add(Escape.CollectorQuery);
            // A catch body's end, which that pass makes a free: an empty
            // routine, and inlined first there would be nothing to make one.
            pinned.Add(Escape.CatchEnder);
            // What a barrier on a replaced object becomes (ScalarObjects).
            pinned.Add(Escape.ValueBarrier);
        }
        // THE ALLOCATION PUT IN PLACE AFTER EVERY INLINER (AllocatorFastPaths),
        // which nothing calls until then: kept by every one, and given to none.
        if (!PlacesAllocations) pinned.Add(AllocatorFastPaths.Sized);
        // Not a region's where there is no collector (Escape's NeedsHeap): only
        // the collector's heap has regions, and kept, it kept the collector.
        if (!PlacesAllocations && m.NeedsHeap) pinned.Add(AllocatorFastPaths.RegionSized);
        if (!PlacesAllocations) pinned.Add(AllocatorFastPaths.Fast);
        addressTaken.UnionWith(pinned);
        _keepCalls = m.KeepCalls;
        _module = m;
        _private = m.LibraryPrivate();
        _namesPrivate.Clear();

        // Bottom-up over the call graph: callees before callers, so a leaf
        // reaches its caller's caller already folded in. Functions in a
        // cycle are left in place.
        foreach (Function caller in order)
        {
#if COR_SELFHOST_BENCHMARK
            Corsac.Program.BenchmarkStage("inline-begin " + caller.Name + " instructions=" + Size(caller));
#endif
            InlineInto(caller, byName, pinned, addressTaken, callers, recursive, keepsEverything);
#if COR_SELFHOST_BENCHMARK
            Corsac.Program.BenchmarkStage("inline-end " + caller.Name + " instructions=" + Size(caller));
#endif
        }

        Pinned = pinned;
        RemoveDeadFunctions(m, pinned);
    }

    private HashSet<Instr> _keepCalls = new(ReferenceEqualityComparer.Instance);

    /// <summary>The module run over, and what of its library code no image exports (Module.LibraryPrivate).</summary>
    private Module? _module;
    private HashSet<string> _private = new(StringComparer.Ordinal);

    /// <summary>Each body's answer to whether it names one of them, as of this run: callees are done before their callers.</summary>
    private readonly Dictionary<Function, bool> _namesPrivate = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// NOT ACROSS AN IMAGE'S EDGE WITH ITS LIBRARY'S PRIVATE CODE IN IT. A
    /// library body another image supplies (Module.GoesElsewhere) put into
    /// code this one keeps, where it names what its library withholds
    /// (Module.LibraryPrivate): the image would carry its own copy of each
    /// -- of a static, a second one of the library's -- or name what the
    /// library never exports. Called, the body runs in its library with its
    /// own. A body naming only what the libraries export comes in as before.
    /// </summary>
    internal bool CrossesImage(Function caller, Function callee)
    {
        if (_private.Count == 0 || _module is not { } m || m.GoesElsewhere(caller) || !m.GoesElsewhere(callee)) return false;
        if (_namesPrivate.TryGetValue(callee, out bool known)) return known;
        bool names = NamesAny(callee, _private);
        _namesPrivate[callee] = names;
        return names;
    }

    /// <summary>Whether a body calls, or takes the address of, any of `names`.</summary>
    internal static bool NamesAny(Function f, IReadOnlySet<string> names)
    {
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
            {
                if (i.Callee is { } callee && names.Contains(callee)) return true;
                foreach (Operand o in i.Operands)
                    if (o is SymOperand symbol && names.Contains(symbol.Name)) return true;
            }
        return false;
    }

    private readonly Dictionary<Function, bool> _storesField = new(ReferenceEqualityComparer.Instance);

    /// <summary>Whether a body stores a register into an object's field.</summary>
    private bool StoresField(Function f)
    {
        lock (_storesField)
        {
            if (_storesField.TryGetValue(f, out bool known)) return known;
        }
        bool stores = f.Blocks.Any(b => b.Instrs.Any(i => i.Op == Opcode.Store && i.Field is not null
            && i.Operands.Count >= 2 && i.Operands[1] is RegOperand));
        lock (_storesField) _storesField[f] = stores;
        return stores;
    }

    private sealed class Analyses
    {
        public HashSet<string> Addresses = null!;
        public Dictionary<string, int> Callers = null!;
        public HashSet<Function> Recursive = null!;
        public List<Function> Order = null!;
    }

    private static Analyses AnalyzeParallel(Module module, Dictionary<string, Function> byName, int workers)
    {
        // Keep captured cells/task allocations entirely off the serial path.
        // Each analysis writes one private result before the join publishes it.
        Analyses result = new();
        int active = Math.Min(workers, 4);
        Task[] tasks = new Task[active];
        for (int worker = 0; worker < active; worker++)
        {
            int lane = worker;
            tasks[worker] = Corsac.UnitScope.Run(() =>
            {
                for (int analysis = lane; analysis < 4; analysis += active)
                {
                    if (analysis == 0) result.Addresses = AddressTaken(module);
                    else if (analysis == 1) result.Callers = CountCallers(module);
                    else if (analysis == 2) result.Recursive = RecursiveFunctions(module, byName);
                    else result.Order = BottomUp(module, byName);
                }
            });
        }
        Task.WhenAll(tasks).Wait();
        return result;
    }

    private void InlineInto(Function caller, Dictionary<string, Function> byName,
                            HashSet<string> pinned, HashSet<string> addressTaken, Dictionary<string, int> callers,
                            HashSet<Function> recursive, bool keepsEverything)
    {
        int size = Size(caller);
        Func<string, bool> factory = name => byName.TryGetValue(name, out Function? made) && MakesWhatItReturnsOnce(made, byName);
        bool changed = true;
        // Many rejected call sites ask the same definition/CFG questions.
        // Reuse the analysis only until Expand mutates this caller.
        Defs? callerDefs = null;
        FreshValues? callerFresh = null, staleFresh = null;
        // The caller's blocks that lie on a loop, found once until a call is
        // expanded into it (LoopBlocks): a walk of the whole function for
        // every call site weighed was minutes on a library's single unit.
        HashSet<Block>? loopBlocks = null;
        // And those on no way to a return (ColdBlocks), as long.
        HashSet<Block>? coldBlocks = null;

        while (changed)
        {
            changed = false;

            foreach (Block b in caller.Blocks.ToList())
            {
                for (int i = 0; i < b.Instrs.Count; i++)
                {
                    Instr call = b.Instrs[i];
                    if (call.Op != Opcode.Call || call.Callee is null)
                    {
                        continue;
                    }
                    // Another unit's, or the runtime's: no body here to weigh.
                    if (!byName.TryGetValue(call.Callee, out Function? callee))
                    {
                        continue;
                    }
                    // EVERY REFUSAL SAID (TraceDecision), not only the size
                    // rules': a callee in a call cycle was skipped before any
                    // trace line, and --trace-opt showed nothing for it.
                    if (ReferenceEquals(callee, caller))
                    {
                        TraceDecision?.Invoke(caller, callee, "keep: calls itself");
                        continue;
                    }
                    if (_keepCalls.Contains(call))
                    {
                        TraceDecision?.Invoke(caller, callee, "keep: a call an expansion kept");
                        continue;
                    }
                    // The collector's own notes stay calls: the escape rules
                    // know them by name, and inlined their ring store reads
                    // as the reported object escaping.
                    // A callee with a try of its own comes in only to show its
                    // caller's fresh object to the calls it makes on it
                    // (FreshDispatched) -- a List built from an iterator, a
                    // Join over one -- or everywhere, with InlineHandlers.
                    bool handlers = caller.Async is null && (InlineHandlers
                        || !Inlineable(callee, pinned) && Size(callee) <= FreshArgumentBody && FreshDispatched(caller, call, callee, ref callerFresh, ref staleFresh, factory));
                    string? refused = NotInlineable(callee, pinned, handlers)
                        ?? (recursive.Contains(callee) ? "in a call cycle"
                            : Escape.IsCollectorLeaf(callee.Name) ? "the collector's leaf"
                            : CrossesImage(caller, callee) ? "another image's" : null);
                    if (refused is not null)
                    {
                        TraceDecision?.Invoke(caller, callee, "keep: " + refused);
                        continue;
                    }
                    // NOT INTO AN ASYNC FUNCTION OR AN ITERATOR, a body that
                    // stores into an object's field: whose values the owned-
                    // field rules cannot follow across a suspension, so one
                    // such store refuses the field for every object of the
                    // type in the program. A List.Add spliced into one
                    // iterator's MoveNext left every List's array to the
                    // collector. Called, the store stays in the callee.
                    if (caller.Async is not null && StoresField(callee))
                    {
                        TraceDecision?.Invoke(caller, callee, "keep: stores a field, into an async body or iterator");
                        continue;
                    }

                    int calleeSize = Size(callee);
                    // NOT ON A COLD PATH, past what a call costs: a block that
                    // only throws (no way on from it returns or loops), or a
                    // static initialiser, run once. Expanded there, a body
                    // grew its caller for a path taken once or never -- and a
                    // caller grown past its own small limit stays a call at
                    // every site of its own (Processor.Has, its Ask a throw-
                    // and-once initialiser).
                    //
                    // Not where the caller is such a path from its first
                    // block on -- Runtime.NullFault, a throw helper: nothing
                    // warm is grown there, the function IS the path taken
                    // out of line (grown past the tiny limit it stays a call
                    // at its callers' cold blocks, which is what it is for),
                    // and what it makes for its exception (the
                    // trace Exception.Placed$ stores) must be seen stored
                    // where it is made, or it is left to a collector that a
                    // program with none then links (EscapeHeap.HeldByFields).
                    // Not the program's entry (Function.ProgramEntry), cold
                    // throughout as well, ending in the exit: it took the
                    // whole of Main into it, whose calls then lost what the
                    // passes after give a function of its own (test 2410's
                    // gates their caller's region). And only a step with no
                    // loop in it (Placed$, Thrown$ folded into it): one that
                    // loops, as Runtime.Frames does, stays a call, as every
                    // callee past the tiny limit did here before 7f2a8eba.
                    // The ordinary rules below then weigh the step as any
                    // other (a single caller's exemption among them).
                    bool coldPath = Escape.IsStaticInitialiser(callee.Name)
                        || (coldBlocks ??= ColdBlocks(caller, loopBlocks ??= LoopBlocks(caller))).Contains(b);
                    // (Not a throw moved out of its function, ThrowOutline's
                    // NAME$throw$DIGEST: its calls are the cold path they were in
                    // the function, and only a tiny one goes in -- taken
                    // whole as a step, Math.Clamp's message took its
                    // formatting in, 1,377 bytes a throw.)
                    bool throwStep = coldPath && !Escape.IsStaticInitialiser(callee.Name) && coldBlocks!.Contains(caller.Blocks[0])
                        && !caller.ProgramEntry && !HasLoop(callee) && !ThrowOutline.IsStub(caller.Name);
                    if (calleeSize > TinyBody && coldPath && !throwStep)
                    {
                        TraceDecision?.Invoke(caller, callee,
                            Escape.IsStaticInitialiser(callee.Name) ? $"keep: static initialiser body={calleeSize} tiny-limit={TinyBody}"
                            : ThrowOutline.IsStub(caller.Name) ? $"keep: a moved throw's call stays a call, as in the cold path it came from body={calleeSize}"
                            : coldBlocks!.Contains(caller.Blocks[0]) ? $"keep: cold throughout, the entry or a step with a loop body={calleeSize}"
                            : $"keep: cold path body={calleeSize} tiny-limit={TinyBody}");
                        continue;
                    }
                    int argumentWords = ArgumentWordCredit == 0 ? 0
                        : callee.Params.Sum(p => (p.Type.Bytes() + IrTypes.Word.Bytes() - 1) / IrTypes.Word.Bytes());
                    int smallBody = SmallBody + Math.Min(24, argumentWords * ArgumentWordCredit);
                    // THE HOT PATH'S COST ONLY IN A LOOP, where the call is paid
                    // every time round; anywhere else the body's whole size, or
                    // the image grew a tenth for nothing measurable.
                    int ordinaryCost = calleeSize;
                    if (calleeSize > SmallBody && (loopBlocks ??= LoopBlocks(caller)).Contains(b))
                    {
                        ordinaryCost = HotSize(callee);
                    }
                    int calleeBranches = BranchCost(callee);
                    ordinaryCost += calleeBranches;
                    // One caller makes a body free to move only if it then goes:
                    // one whose address is taken stays, and would be twice.
                    bool single = callers.GetValueOrDefault(callee.Name) == 1 && !addressTaken.Contains(callee.Name)
                                  && size + calleeSize <= SingleCallerLimit
                                  && (!keepsEverything || !callee.Exported || calleeSize <= KeptBodyCopyLimit);
                    bool specializesBranch = calleeSize <= ConstantBranchBody
                        && ConstantControlsBranch(callee, call);
                    // The context walk builds definition/CFG information. Do
                    // not pay for it when ordinary eligibility already decides
                    // the call, or the hard growth budget will reject it.
                    bool exposesChildren = ordinaryCost > smallBody && !single && !specializesBranch
                        && size + calleeSize <= Math.Max(GrowthLimit, FreshOwnerGrowthLimit)
                        && calleeSize <= FreshOwnerBody
                        && callee.Blocks.Any(x => x.Instrs.Any(y => y.Op == Opcode.Call && Escape.IsAllocator(y.Callee)))
                        && FreshOwner(caller, b, i, call, ref callerDefs);
                    bool dispatchesFresh = ordinaryCost > smallBody && !single && !specializesBranch && !exposesChildren
                        && size + calleeSize <= GrowthLimit
                        && (calleeSize <= FreshArgumentBody && FreshDispatched(caller, call, callee, ref callerFresh, ref staleFresh, factory)
                            || calleeSize <= FreshResultBody && call.Dest is not null && MakesWhatItReturnsOnce(callee, byName));
                    exposesChildren |= dispatchesFresh;
                    if (ordinaryCost > smallBody && !single && !specializesBranch && !exposesChildren)
                    {
                        TraceDecision?.Invoke(caller, callee, $"keep: body={calleeSize} cost={ordinaryCost} small-limit={smallBody} caller={size} sites={callers.GetValueOrDefault(callee.Name)}");
                        continue;
                    }
                    // NOR A ONE-CALLER BODY THAT WOULD SPOIL ITS CALLER'S OWN
                    // EXPANSION: a caller small enough to become each of its
                    // sites (two or more), put over its small limit by a body
                    // that only its one call made free, stays a call at all of
                    // them. Ask went into Features and Features into Has, 66
                    // units against Has's limit of 40, and every call of Has
                    // stayed one. Bottom-up, the callee's single call is the
                    // caller's to weigh; the caller's many are worth more.
                    // Weighed as its sites outside a loop will weigh it, by its
                    // whole size and its branches (BranchCost) -- one in a loop
                    // weighs only its hot path.
                    if (single && ordinaryCost > smallBody && !specializesBranch && !exposesChildren
                        && callers.GetValueOrDefault(caller.Name) >= 2 && !addressTaken.Contains(caller.Name)
                        && size + BranchCost(caller) is int grown && grown <= SmallLimit(caller)
                        && grown + calleeSize + calleeBranches > SmallLimit(caller) && Inlineable(caller, pinned))
                    {
                        TraceDecision?.Invoke(caller, callee, $"keep: one caller, but caller={size}+{calleeSize} would pass its own small-limit={SmallLimit(caller)} at its {callers.GetValueOrDefault(caller.Name)} sites");
                        continue;
                    }
                    if (size + calleeSize > GrowthLimit && !single && !exposesChildren && calleeSize > TinyBody)
                    {
                        TraceDecision?.Invoke(caller, callee, $"keep: growth caller={size} body={calleeSize} limit={GrowthLimit}");
                        continue;
                    }

                    if (Switches.TraceInline is { } dbg && caller.Name.Contains(dbg, StringComparison.Ordinal))
                        Console.Error.WriteLine($"inline debug: {callee.Name} into {caller.Name} async={caller.Async is not null} stores={StoresField(callee)}");
                    TraceDecision?.Invoke(caller, callee, $"expand: body={calleeSize} small-limit={smallBody} caller={size} single={single} constant-branch={specializesBranch} fresh-owner={exposesChildren}");
                    Expand(caller, b, i, call, callee, _keepCalls);
                    callerDefs = null;
                    staleFresh = callerFresh ?? staleFresh;
                    callerFresh = null;
                    loopBlocks = null;
                    coldBlocks = null;
                    size += calleeSize;
                    callers[callee.Name] = callers.GetValueOrDefault(callee.Name) - 1;
                    foreach (Instr inner in callee.Blocks.SelectMany(x => x.Instrs))
                    {
                        if (inner.Op == Opcode.Call && inner.Callee is not null)
                        {
                            callers[inner.Callee] = callers.GetValueOrDefault(inner.Callee) + 1;
                        }
                    }
                    changed = true;
                    break;      // the block was split; start it over
                }
                if (changed)
                {
                    break;
                }
            }
        }
    }

    // This is a profitability hint, not a value substitution: Expand still
    // preserves the entire body, then the ordinary verified passes fold it.
    // Tracking dependencies conservatively can overestimate the benefit but
    // cannot change the program's meaning. Existing recursion, EH, address-
    // taken and total-growth guards remain in force.
    internal static bool ConstantControlsBranch(Function callee, Instr call)
    {
        HashSet<VReg>? depends = null;
        for (int p = 0; p < callee.Params.Count && p < call.Operands.Count; p++)
            if (call.Operands[p] is ImmOperand)
            {
                depends ??= new HashSet<VReg>();
                depends.Add(callee.Params[p]);
            }
        if (depends is null) return false;
        bool changed;
        do
        {
            changed = false;
            foreach (Instr i in callee.Blocks.SelectMany(b => b.Instrs))
            {
                if (!i.Operands.OfType<RegOperand>().Any(r => depends.Contains(r.Reg))) continue;
                if (i.Op is Opcode.Branch or Opcode.Switch) return true;
                if (i.Dest is not null && i.Op is Opcode.Copy or Opcode.SExt32 or Opcode.ZExt32
                    or Opcode.Trunc64 or Opcode.Eq or Opcode.Ne or Opcode.LtS or Opcode.LeS
                    or Opcode.GtS or Opcode.GeS or Opcode.LtU or Opcode.LeU or Opcode.GtU or Opcode.GeU)
                    changed |= depends.Add(i.Dest);
            }
        } while (changed);
        return false;
    }

    /// <summary>Whether a body can be moved into a caller at all.</summary>
    internal static bool Inlineable(Function callee, HashSet<string> pinned, bool handlers = false)
        => NotInlineable(callee, pinned, handlers) is null;

    /// <summary>
    /// Why a body may not become its callers' (Inlineable), said for the
    /// trace (TraceDecision) -- or null where it may.
    /// </summary>
    internal static string? NotInlineable(Function callee, HashSet<string> pinned, bool handlers = false)
    {
        if (callee.Blocks.Count == 0) return "no body here";
        if (pinned.Contains(callee.Name)) return "pinned";
        if (callee.Async is not null) return "async";
        if (callee.NoInlining) return "NoInlining";

        // A NOTE TO THE COLLECTOR STAYS A CALL: the write barrier's slow path
        // and what it reports with (Escape.IsCollectorNote). Escape analysis
        // knows such a call keeps no pointer the program can use; spliced in,
        // its body is a store of the reference into the collector's log, and
        // every object whose field a barrier guarded escaped. Whether that
        // happened was the inliner's size arithmetic of the day. The fast path
        // -- the Marking test -- is already inline at every store.
        if (Escape.IsCollectorNote(callee.Name))
        {
            return "a note to the collector";
        }

        // ITS CALLER'S REGISTERS, read where its own prologue saved them
        // (Sys.CallerRegister): put in place, they would be another's.
        foreach (Block b in callee.Blocks)
            foreach (Instr i in b.Instrs)
                if (i.Op == Opcode.Call && i.Callee == Corsac.Lang.X86.MachineIntrinsics.CallerRegister) return "reads its caller's registers";

        // A TRY IN THE CALLEE comes along whole when the caller asks for it
        // (handlers): its record is a frame slot cloned with the others, its
        // pad a block cloned and named by the cloned labeladdr, the stack and
        // frame it saves the caller's -- where the pad then runs -- and the
        // record links to whatever handler the caller has open, as a call's
        // would. A foreach over a sequence has one, for Dispose, and a List
        // built from an iterator was a call that let the iterator go.
        if (handlers) return null;
        foreach (Block b in callee.Blocks)
        {
            if (b.IsLandingPad)
            {
                return "a handler of its own";
            }
            foreach (Instr i in b.Instrs)
            {
                switch (i.Op)
                {
                    case Opcode.Unwind:
                    case Opcode.LabelAddr:
                    case Opcode.StackPointer:
                    case Opcode.FramePointer:
                        return "unwinds, or reads its own frame";
                    case Opcode.Call when i.Callee == "__exception":
                        return "a landing pad's exception";
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Whether an argument the call passes is an object the caller made (an
    /// allocator's result, through copies) on which the callee makes a
    /// virtual call: the call FreshArgumentBody brings into sight.
    /// </summary>
    private static bool FreshDispatched(Function caller, Instr call, Function callee, ref FreshValues? cached, ref FreshValues? stale, Func<string, bool>? factory)
    {
        // Made in the stale one's storage, which is then this one's alone.
        // AN OBJECT A FACTORY MADE IS MADE HERE TOO (MakesWhatItReturns): the
        // iterator Select makes of a List itself, or by a call of its own for
        // any other sequence, is fresh either way, and the walk it is handed
        // to (string.Join's foreach) comes into sight as it did when every
        // way was a `yield` machine made in line.
        if (cached is null)
        {
            cached = new FreshValues(caller, stale) { Factory = factory };
            stale = null;
        }
        FreshValues fresh = cached;
        for (int k = 0; k < call.Operands.Count && k < callee.Params.Count; k++)
        {
            if (call.Operands[k] is not RegOperand value || !fresh.Made(value.Reg)) continue;
            // The parameter, through the copies the callee makes of it, as
            // the receiver of a call through a vtable.
            HashSet<VReg> param = new() { callee.Params[k] };
            bool grew = true;
            while (grew)
            {
                grew = false;
                foreach (Block b in callee.Blocks)
                    foreach (Instr i in b.Instrs)
                        if (i.Dest is { } dest && !param.Contains(dest) && i.Op is Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32
                            && i.Operands[0] is RegOperand from && param.Contains(from.Reg))
                        { param.Add(dest); grew = true; }
            }
            foreach (Block b in callee.Blocks)
                foreach (Instr i in b.Instrs)
                    if (i.Op == Opcode.CallIndirect && i.Operands.Count > 1 && i.Operands[1] is RegOperand receiver && param.Contains(receiver.Reg))
                        return true;
        }
        return false;
    }

    // Asked at every call site of a callee: answered once a callee, while
    // nothing has been inlined into it (its size says so).
    private readonly Dictionary<Function, (int Size, bool Answer)> _makes = new(ReferenceEqualityComparer.Instance);
    private bool MakesWhatItReturnsOnce(Function callee, Dictionary<string, Function> byName)
    {
        int size = Size(callee);
        if (_makes.TryGetValue(callee, out var known) && known.Size == size) return known.Answer;
        // No, while it is asked: a cycle of factories makes nothing.
        _makes[callee] = (size, false);
        bool answer = MakesWhatItReturns(callee, name => byName.TryGetValue(name, out Function? made) && MakesWhatItReturnsOnce(made, byName));
        _makes[callee] = (size, answer);
        return answer;
    }

    /// <summary>
    /// Whether every return hands back an object the function made: an
    /// allocator's result, through copies -- and through a variable every
    /// write of which is such a copy (the result an inlined body joins) --
    /// or the result of a call to another such function (`factory`): LINQ's
    /// Select making an array's or a List's iterator itself, and any other
    /// kind in a function of its own, kept out of line.
    /// </summary>
    private static bool MakesWhatItReturns(Function f, Func<string, bool> factory)
    {
        FreshValues fresh = new(f) { Factory = factory };
        bool any = false;
        foreach (Block b in f.Blocks)
        {
            if (b.Terminator is not { Op: Opcode.Ret } ret) continue;
            if (ret.Operands.Count != 1 || ret.Operands[0] is not RegOperand back || !fresh.Made(back.Reg)) return false;
            any = true;
        }
        return any;
    }

    /// <summary>
    /// The registers of a function that hold only objects it made: an
    /// allocator's result, through copies, and a variable every write of
    /// which is such a copy (what an inlined factory's paths join).
    /// </summary>
    private sealed class FreshValues
    {
        private readonly RegisterWrites _writes;
        // By register number: 0 not asked, 1 no, 2 yes. A register made since
        // has no writes in the index, and is no allocation's, as before.
        private readonly byte[] _known;
        private readonly int _registers;
        // IN THE STORAGE OF THE LAST ONE, made stale by an inline into the
        // same caller: a whole index of the caller made afresh after every
        // inline was a thirtieth of what a native compile left the collector.
        public FreshValues(Function f, FreshValues? spare = null)
        {
            _writes = new RegisterWrites(f, spare?._writes);
            _registers = f.RegCount;
            _known = spare is not null && spare._known.Length >= _registers ? spare._known : new byte[_registers];
            Array.Clear(_known, 0, _registers);
        }
        /// <summary>Whether a direct call's callee hands back only what it makes (MakesWhatItReturns): its result is made here too. Null: no call is.</summary>
        public Func<string, bool>? Factory { get; init; }
        public bool Made(VReg r) => Made(r, 0);
        private bool Made(VReg r, int depth)
        {
            if ((uint)r.Id < (uint)_registers && _known[r.Id] != 0) return _known[r.Id] == 2;
            if (depth > 8 || !_writes.TryGetValue(r, out WriteList defs)) return false;
            _known[r.Id] = 1;   // a cycle of copies is no allocation
            foreach (Instr d in defs)
            {
                bool ok = d.Op == Opcode.Call && Escape.IsAllocator(d.Callee)
                    || d.Op == Opcode.Call && d.Callee is { } maker && Factory is not null && Factory(maker)
                    || d.Op is Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 && d.Operands[0] is RegOperand next && Made(next.Reg, depth + 1);
                if (!ok) return false;
            }
            _known[r.Id] = 2;
            return true;
        }
    }

    private static bool FreshOwner(Function caller, Block block, int index, Instr call, ref Defs? cached)
    {
        if (call.Operands.Count == 0) return false;
        Operand value = call.Operands[0];
        // This proof only asks for unique definition sites in the same block.
        // Constructing predecessor/successor tables here adds no information.
        Defs defs = cached ??= new Defs(caller, buildCfg: false);
        for (int depth = 0; depth < 8 && value is RegOperand r; depth++)
        {
            if (defs.Site(r.Reg) is not { } site || !ReferenceEquals(site.Block, block)
                || site.Index >= index) return false;
            Instr definition = block.Instrs[site.Index];
            if (definition.Op == Opcode.Call && Escape.IsAllocator(definition.Callee)) return true;
            if (definition.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32)
                || definition.Operands.Count != 1) return false;
            value = definition.Operands[0];
            index = site.Index;
        }
        return false;
    }

    /// <summary>What a body's conditional branches add to its cost as a callee (ConditionalBranchCost each).</summary>
    private int BranchCost(Function f)
        => ConditionalBranchCost == 0 ? 0
            : ConditionalBranchCost * f.Blocks.Sum(block => block.Instrs.Count(instruction => instruction.Op is Opcode.Branch or Opcode.Switch));

    /// <summary>A function's small-body limit as a callee: SmallBody and its arguments' credit, as InlineInto weighs each call.</summary>
    private int SmallLimit(Function f)
    {
        int words = ArgumentWordCredit == 0 ? 0
            : f.Params.Sum(p => (p.Type.Bytes() + IrTypes.Word.Bytes() - 1) / IrTypes.Word.Bytes());
        return SmallBody + Math.Min(24, words * ArgumentWordCredit);
    }

    /// <summary>
    /// THE BLOCKS NO WAY RETURNS FROM: every way on from them ends in a throw,
    /// a trap or an unreachable end, never a return nor a loop. Warm are a
    /// block that returns, one in a loop (LoopBlocks; a server's endless loop
    /// returns never and runs always), one with no ending known, and any with
    /// a way on to a warm one; the rest are cold.
    ///
    /// A FUNCTION WITH NO RETURN AND NO LOOP IS COLD THROUGHOUT, and rightly:
    /// it runs once for each call, which never comes back -- a throw helper,
    /// or a Main that ends in Environment.Exit, which runs once in all.
    /// </summary>
    private static HashSet<Block> ColdBlocks(Function f, HashSet<Block> loops)
    {
        // Back from the warm ones along their ways in, each block once: a
        // sweep of every block until none changed went one block a sweep
        // through a function laid out forwards.
        Dictionary<Block, List<Block>> into = new(ReferenceEqualityComparer.Instance);
        foreach (Block b in f.Blocks)
        {
            if (b.Terminator is not { } end) continue;
            void From(Block t)
            {
                if (!into.TryGetValue(t, out List<Block>? ways)) into[t] = ways = new();
                ways.Add(b);
            }
            foreach (Block t in end.Targets) From(t);
            if (end.Default is { } fallback) From(fallback);
        }
        HashSet<Block> warm = new(ReferenceEqualityComparer.Instance);
        Stack<Block> pending = new();
        foreach (Block b in f.Blocks)
            if ((b.Terminator is not { } end || end.Op == Opcode.Ret || loops.Contains(b)) && warm.Add(b)) pending.Push(b);
        while (pending.Count > 0)
            if (into.TryGetValue(pending.Pop(), out List<Block>? ways))
                foreach (Block p in ways)
                    if (warm.Add(p)) pending.Push(p);
        HashSet<Block> cold = new(ReferenceEqualityComparer.Instance);
        foreach (Block b in f.Blocks) if (!warm.Contains(b)) cold.Add(b);
        return cold;
    }

    /// <summary>Whether any of a function's blocks is in a loop (LoopBlocks).</summary>
    private static bool HasLoop(Function f) => LoopBlocks(f).Count > 0;

    /// <summary>
    /// Every block that can reach itself, which is to say inside a loop: those in a
    /// strongly connected part of the graph of more than one block, or with
    /// an edge to themselves. Tarjan's, without recursion.
    /// </summary>
    private static HashSet<Block> LoopBlocks(Function f)
    {
        HashSet<Block> inLoop = new(ReferenceEqualityComparer.Instance);
        Dictionary<Block, int> index = new(ReferenceEqualityComparer.Instance), low = new(ReferenceEqualityComparer.Instance);
        HashSet<Block> onStack = new(ReferenceEqualityComparer.Instance);
        Stack<Block> stack = new();
        Stack<(Block Block, int Next)> calls = new();
        int counter = 0;
        static Block? Successor(Block b, int k)
        {
            if (b.Terminator is not { } end) return null;
            if (k < end.Targets.Count) return end.Targets[k];
            return k == end.Targets.Count ? end.Default : null;
        }
        static int Successors(Block b) => b.Terminator is { } end ? end.Targets.Count + 1 : 0;
        foreach (Block root in f.Blocks)
        {
            if (index.ContainsKey(root)) continue;
            calls.Push((root, 0));
            index[root] = low[root] = counter++;
            stack.Push(root); onStack.Add(root);
            while (calls.Count > 0)
            {
                (Block v, int k) = calls.Pop();
                bool descended = false;
                int count = Successors(v);
                while (k < count)
                {
                    Block? w = Successor(v, k++);
                    if (w is null) continue;
                    if (ReferenceEquals(w, v)) inLoop.Add(v);
                    if (!index.ContainsKey(w))
                    {
                        calls.Push((v, k));
                        calls.Push((w, 0));
                        index[w] = low[w] = counter++;
                        stack.Push(w); onStack.Add(w);
                        descended = true;
                        break;
                    }
                    if (onStack.Contains(w)) low[v] = Math.Min(low[v], index[w]);
                }
                if (descended) continue;
                if (low[v] == index[v])
                {
                    List<Block> part = new();
                    Block w;
                    do { w = stack.Pop(); onStack.Remove(w); part.Add(w); } while (!ReferenceEquals(w, v));
                    if (part.Count > 1) foreach (Block member in part) inLoop.Add(member);
                }
                if (calls.Count > 0) { Block parent = calls.Peek().Block; low[parent] = Math.Min(low[parent], low[v]); }
            }
        }
        return inLoop;
    }

    /// <summary>
    /// What a body costs where it runs, for the small-body test: its size
    /// without the collector's bookkeeping -- a store's barrier, which is a
    /// test of the marking flag and a call under it, and its card mark --
    /// and without a block that only throws or dies. Inlined where the
    /// object is the caller's frame's, the bookkeeping goes; a cold path
    /// runs once if ever. List's enumerator's MoveNext was 57 by count and
    /// 37 by this, and every foreach over a list called it.
    /// </summary>
    private static int HotSize(Function f)
    {
        int n = 0;
        foreach (Block b in f.Blocks)
        {
            if (b.Terminator is { Op: Opcode.Unreachable } || b.Instrs.Any(i => i.Op == Opcode.Call && i.Callee is { } c
                    && (c.StartsWith("m_ThrowHelper_", StringComparison.Ordinal) || c == "m_Runtime_IndexOutOfRange_0_r$V$Void")))
            {
                continue;
            }
            for (int k = 0; k < b.Instrs.Count; k++)
            {
                Instr i = b.Instrs[k];
                if (i.Op == Opcode.Call && i.Callee is Corsac.Lang.Lto.RuntimeAbi.CardMark or Corsac.Lang.Lto.RuntimeAbi.CardMarkObject
                        or Corsac.Lang.Lto.RuntimeAbi.ShadeObject)
                {
                    continue;
                }
                // The card's field address, which only the bookkeeping takes.
                if (k + 1 < b.Instrs.Count && i.Op == Opcode.Add && b.Instrs[k + 1] is { Op: Opcode.Call, Callee: Corsac.Lang.Lto.RuntimeAbi.CardMark }) continue;
                if (SnapshotBarrier(b, k)) continue;
                n++;
            }
        }
        return n;
    }

    /// <summary>
    /// A body's weight: its instructions, but for the SNAPSHOT BARRIER's
    /// (Lowering.ReferenceBarrier) -- the test of Runtime.Marking and the
    /// block that calls Runtime.WriteBarrier while it is set, run only while
    /// a concurrent mark is under way. Every reference store of an inlined
    /// constructor brings one; weighed as the store itself, a factory that
    /// makes one of several kinds of object (LINQ's Where and Select, each
    /// kind's constructor inlined) was over every limit, and never reached
    /// the caller that walks what it makes. They stay in the code as they
    /// are; only the weighing leaves them out.
    /// </summary>
    private static int Size(Function f)
    {
        int n = 0;
        foreach (Block b in f.Blocks)
            for (int k = 0; k < b.Instrs.Count; k++)
                if (!SnapshotBarrier(b, k)) n++;
        return n;
    }

    /// <summary>Runtime.Marking, the barrier's test.</summary>
    private const string MarkingFlag = "s_Runtime_Marking_t$V$I32";

    /// <summary>
    /// Whether instruction `k` of `b` is the snapshot barrier's
    /// (Lowering.ReferenceBarrier), the one weighing of it Size and HotSize
    /// share: the read of Runtime.Marking and the branch on it, the call of
    /// Runtime.WriteBarrier (or its value form), the field address it alone
    /// takes (none at offset 0), and the jump back of the block it is in.
    /// </summary>
    private static bool SnapshotBarrier(Block b, int k)
    {
        Instr i = b.Instrs[k];
        if (i.Op == Opcode.Call && i.Callee is Corsac.Lang.Lto.RuntimeAbi.WriteBarrier or Corsac.Lang.Lto.RuntimeAbi.WriteBarrierValues) return true;
        if (i.Op == Opcode.Load && i.Operands.Count > 0 && i.Operands[0] is SymOperand { Name: MarkingFlag }) return true;
        if (i.Op == Opcode.Branch && k > 0 && b.Instrs[k - 1] is { Op: Opcode.Load, Operands: [SymOperand { Name: MarkingFlag }] }) return true;
        if (k + 1 < b.Instrs.Count && i.Op == Opcode.Add && b.Instrs[k + 1] is { Op: Opcode.Call, Callee: Corsac.Lang.Lto.RuntimeAbi.WriteBarrier }) return true;
        return i.Op == Opcode.Jump && b.Instrs.Count <= 3 && b.Instrs.Any(x => x.Op == Opcode.Call && x.Callee == Corsac.Lang.Lto.RuntimeAbi.WriteBarrier);
    }

    /// <summary>
    /// Replaces the call at <paramref name="index"/> of <paramref name="site"/>
    /// with a clone of the callee's body. A call of the body that `keep`
    /// holds is kept in its clone as well.
    /// </summary>
    internal static void Expand(Function caller, Block site, int index, Instr call, Function callee, HashSet<Instr>? keep = null)
    {
        Dictionary<VReg, VReg> regs = new();
        Dictionary<FrameSlot, FrameSlot> slots = new();
        Dictionary<Block, Block> blocks = new();

        VReg Reg(VReg r)
        {
            if (!regs.TryGetValue(r, out VReg? made))
            {
                made = caller.NewReg(r.Type, r.Name);
                regs[r] = made;
            }
            return made;
        }

        FrameSlot Slot(FrameSlot s)
        {
            if (!slots.TryGetValue(s, out FrameSlot? made))
            {
                made = caller.NewSlot(s.Bytes, s.Align, s.Name);
                slots[s] = made;
            }
            return made;
        }

        Operand Op(Operand o) => o switch
        {
            RegOperand r => RegOperand.Of(Reg(r.Reg)),
            SlotOperand s => new SlotOperand(Slot(s.Slot)),
            _ => o,
        };

        // The continuation: everything after the call, in a block of its own.
        int firstNew = caller.Blocks.Count;
        Block cont = caller.NewBlock("inl");
        cont.Instrs.AddRange(site.Instrs.Skip(index + 1));
        site.Instrs.RemoveRange(index, site.Instrs.Count - index);

        foreach (Block b in callee.Blocks)
        {
            Block made = caller.NewBlock(b.Label + "$");
            made.IsLandingPad = b.IsLandingPad;
            // A loop the link gave a region of its own keeps it wherever its
            // body goes, as its sites keep theirs (RegionSite below): what a
            // lap makes and is done with by the lap's end is so in the caller
            // too.
            made.RegionLoop = b.RegionLoop;
            made.RegionLoopBytes = b.RegionLoopBytes;
            blocks[b] = made;
        }

        // Arguments into the cloned parameters.
        for (int p = 0; p < callee.Params.Count; p++)
        {
            VReg param = Reg(callee.Params[p]);
            site.Instrs.Add(new Instr { Op = Opcode.Copy, Dest = param, Operands = { call.Operands[p] } });
        }
        site.Instrs.Add(new Instr { Op = Opcode.Jump, InitialTargets = new[] { blocks[callee.Entry] } });

        // WHERE AN INLINED INSTRUCTION IS, for a trace: at the call, as .NET
        // reports a method its JIT inlined -- the callee is not a frame of its
        // own, and the caller's frame is at the line that called it. A line
        // of the callee's would name a place in another file than the one
        // the caller's frame gives (FrameTable names one file a function),
        // and moving between the two lines cost the table bytes at each step.

        foreach (Block b in callee.Blocks)
        {
            Block into = blocks[b];
            foreach (Instr i in b.Instrs)
            {
                if (i.Op == Opcode.Ret)
                {
                    if (call.Dest is not null && i.Operands.Count > 0)
                    {
                        // A number the call answered (Instr.Number) stays one where its result is taken.
                        into.Instrs.Add(new Instr { Op = Opcode.Copy, Dest = call.Dest, Operands = { Op(i.Operands[0]) }, Number = call.Number });
                    }
                    into.Instrs.Add(new Instr { Op = Opcode.Jump, InitialTargets = new[] { cont } });
                    continue;
                }

                Instr made = new()
                {
                    Op = i.Op,
                    Dest = i.Dest is null ? null : Reg(i.Dest),
                    Size = i.Size,
                    Signed = i.Signed,
                    Offset = i.Offset,
                    Callee = i.Callee,
                    DispatchType = i.DispatchType,
                    Field = i.Field,
                    Number = i.Number,
                    Family = i.Family,
                    RegionSite = i.RegionSite,
                    Device = i.Device,
                    Immutable = i.Immutable,
                    Line = call.Line,
                    Default = i.Default is null ? null : blocks[i.Default],
                };
                foreach (Operand o in i.Operands)
                {
                    made.Operands.Add(Op(o));
                }
                // WHICH ARGUMENTS ARE STRUCTS PASSED BY VALUE goes with the call
                // (Instr.Clone carries it too), after the operands it counts:
                // dropped here, a call to another image's function inlined into
                // a caller lost what kept its argument's block in the frame
                // (Escape), and the copy of the struct was allocated from the
                // heap each time -- a driver adding to a PhysicalAddress through
                // the kernel's operator, a block every packet.
                made.PassedByValue = i.PassedByValue;
                foreach (Block t in i.Targets)
                {
                    made.WritableTargets.Add(blocks[t]);
                }
                // A CALL KEPT IS KEPT WHEREVER ITS BODY GOES: a function whose
                // collection owns its elements (OwnedElements) inlined into its
                // caller brings the candidate with it, and its calls cloned
                // unkept were inlined there in turn, the candidate refused.
                if (keep is not null && keep.Contains(i)) keep.Add(made);
                into.Instrs.Add(made);
            }
        }

        // THE BODY AND THE CONTINUATION WHERE THE CALL WAS, not at the end of
        // the caller: the callee's blocks right after the call's, in their
        // order, and the code after the call after them. Made at the end,
        // what follows a call inlined with a branch in it -- a static
        // constructor's check in a getter -- came after the rest of the
        // function in the order the register allocator scans (its blocks'
        // order), its values read there before they were made. In test
        // 2689's RouteOf, as in the kernel's Tcp.RouteOf, that left `long
        // generation = Routes.Generation + 1` given up at its definition:
        // two frame slots, `mov [hi], 0 ; adc [hi], 0`. Block.Order is stale
        // after this for the blocks moved past; Cfg makes it again.
        int at = caller.Blocks.IndexOf(site);
        if (at >= 0)
        {
            List<Block> spliced = caller.Blocks.GetRange(firstNew + 1, caller.Blocks.Count - firstNew - 1);
            spliced.Add(cont);
            caller.Blocks.RemoveRange(firstNew, caller.Blocks.Count - firstNew);
            caller.Blocks.InsertRange(at + 1, spliced);
        }
    }

    /// <summary>Functions named as data -- vtable entries, function pointers -- stay callable by address.</summary>
    internal static HashSet<string> AddressTaken(Module m)
    {
        HashSet<string> taken = new(StringComparer.Ordinal);
        foreach (DataItem d in m.Data)
        {
            foreach (DataReloc r in d.Relocs)
            {
                taken.Add(r.Symbol);
            }
        }
        foreach (Function f in m.Functions)
        {
            foreach (Block b in f.Blocks)
            {
                foreach (Instr i in b.Instrs)
                {
                    foreach (Operand o in i.Operands)
                    {
                        if (o is SymOperand s)
                        {
                            taken.Add(s.Name);
                        }
                    }
                }
            }
        }
        if (m.Entry is not null)
        {
            taken.Add(m.Entry);
        }
        return taken;
    }

    private static Dictionary<string, int> CountCallers(Module m)
    {
        Dictionary<string, int> count = new(StringComparer.Ordinal);
        foreach (Function f in m.Functions)
        {
            foreach (Block b in f.Blocks)
            {
                foreach (Instr i in b.Instrs)
                {
                    if (i.Op == Opcode.Call && i.Callee is not null)
                    {
                        count[i.Callee] = count.GetValueOrDefault(i.Callee) + 1;
                    }
                }
            }
        }
        return count;
    }

    /// <summary>
    /// Every function that calls itself, directly or through some chain of
    /// other functions. `Inlineable` only ever refuses a call site whose
    /// callee is the literal caller object it is being expanded into --
    /// which stops a function from being spliced into itself, but a callee
    /// that merely calls itself keeps that self-call verbatim in its
    /// cloned body. Inlined into anyone else, the clone's self-call no
    /// longer names the caller, so nothing stops it from being inlined
    /// again inside its own clone, and again inside that one, growing
    /// without bound (until the growth budget finally chokes it off). This
    /// is the set that must stay out of <see cref="Inlineable"/> instead.
    /// </summary>
    internal static HashSet<Function> RecursiveFunctions(Module m, Dictionary<string, Function> byName)
    {
        HashSet<Function> cyclic = new();
        HashSet<Function> done = new();
        HashSet<Function> onPath = new();
        List<Function> path = new();

        void Visit(Function f)
        {
            if (done.Contains(f))
            {
                return;
            }
            if (onPath.Contains(f))
            {
                // A back edge to f: f and everything called on the way to
                // this point can reach f again, so all of it is recursive.
                int at = path.IndexOf(f);
                for (int j = at; j < path.Count; j++)
                {
                    cyclic.Add(path[j]);
                }
                return;
            }

            onPath.Add(f);
            path.Add(f);
            foreach (Block b in f.Blocks)
            {
                foreach (Instr i in b.Instrs)
                {
                    if (i.Op == Opcode.Call && i.Callee is not null && byName.TryGetValue(i.Callee, out Function? callee))
                    {
                        Visit(callee);
                    }
                }
            }
            path.RemoveAt(path.Count - 1);
            onPath.Remove(f);
            done.Add(f);
        }

        foreach (Function f in m.Functions)
        {
            Visit(f);
        }
        return cyclic;
    }

    /// <summary>Callees before callers; members of a cycle in arbitrary order among themselves.</summary>
    private static List<Function> BottomUp(Module m, Dictionary<string, Function> byName)
    {
        List<Function> order = new();
        HashSet<Function> done = new();
        HashSet<Function> onPath = new();

        void Visit(Function f)
        {
            if (!done.Add(f))
            {
                return;
            }
            onPath.Add(f);
            foreach (Block b in f.Blocks)
            {
                foreach (Instr i in b.Instrs)
                {
                    if (i.Op == Opcode.Call && i.Callee is not null
                        && byName.TryGetValue(i.Callee, out Function? callee) && !onPath.Contains(callee))
                    {
                        Visit(callee);
                    }
                }
            }
            onPath.Remove(f);
            order.Add(f);
        }

        foreach (Function f in m.Functions)
        {
            Visit(f);
        }
        return order;
    }

    /// <summary>
    /// A function nothing live calls or names any more is gone: inlining
    /// copied it everywhere it was wanted. REACHED, NOT MERELY NAMED: what
    /// the entry, the names kept for later passes (<paramref name="pinned"/>)
    /// and the exports lead to is kept, and nothing else -- a function only a
    /// dead one called or took the address of goes with it, and so does a
    /// cycle of them. Counted by callers, a program with no collector kept
    /// the collector's worker thread, which only the dead code starting it
    /// named, and with it a hundred of the collector's routines.
    /// DATA THE SAME WAY: an item is reached when something live names it,
    /// and only then do its relocations lead anywhere. Every item counted as
    /// a root, hello world kept four hundred of the collector's messages that
    /// only its dropped routines printed -- thirty kilobytes of its sixty-five
    /// of read-only data -- and three hundred of its statics; and a program
    /// kept the descriptor of a type only dead code made, with the methods
    /// its vtable named (CancellationTokenSource's Dispose, in 764).
    /// Exported symbols a library must keep are not touched. Answers whether
    /// anything went.
    /// </summary>
    internal static bool RemoveDeadFunctions(Module m, IReadOnlySet<string> pinned)
    {
        if (m.Entry is null)
        {
            return false;     // a library: everything is an export
        }
        // A COROUTINE'S CARD MARK IS CALLED FROM CODE NOT YET WRITTEN: the
        // suspensions become saves and calls after the optimiser has finished
        // (AsyncTransform), so while any function is one, its helper stays.
        bool coroutines = m.Functions.Any(fn => fn.Async is not null);
        // WHAT THE LINK WILL CALL FOR THIS UNIT, from its lifetime hints: a
        // field site becomes Runtime.FreeField or Runtime.KeepField when the
        // link defines it (IrLinkOptimizer.DefineFieldSites), and the frees a
        // regenerated unit gains are the hints' helpers. Nothing in the unit
        // calls them yet, so the last inliner dropped KeepField -- an empty
        // routine nothing else calls -- and every link of a program whose
        // unit had a field site stopped with "Field sites need
        // Runtime.KeepField, which no object defines".
        HashSet<string> forLink = new(StringComparer.Ordinal);
        if (m.LifetimeHints is { } hints)
        {
            if (hints.FieldSites.Count > 0) { forLink.Add(Escape.FieldKeeper); forLink.Add(Escape.FieldFreer); }
            forLink.UnionWith(hints.Helpers);
        }
        // NOR ARE THE STORE SEQUENCES' BARRIERS: the backend writes the stubs
        // (X86Backend, "THE STORE SEQUENCES") into the module that defines
        // Runtime.WriteBarrier and the three routines they call while marking
        // (WriteBarrierStore, WriteBarrierExchange,
        // WriteBarrierCompareExchange), and the stubs are their callers. A
        // program whose own stores the optimiser had all removed or proved
        // fresh left them none in the IR, they went, the stubs with them, and
        // the link failed on the library's Interlocked ("undefined symbol
        // __corsac_refxchg").
        bool sequences = m.RuntimeHelpers.Contains(Corsac.Lang.Lto.RuntimeAbi.RefStore);

        Dictionary<string, Function> byName = new(StringComparer.Ordinal);
        foreach (Function f in m.Functions) byName.TryAdd(f.Name, f);
        Dictionary<string, DataItem> dataByName = new(StringComparer.Ordinal);
        foreach (DataItem d in m.Data) dataByName.TryAdd(d.Name, d);
        HashSet<string> live = new(StringComparer.Ordinal);
        HashSet<string> liveData = new(StringComparer.Ordinal);
        Stack<Function> work = new();
        Stack<DataItem> dataWork = new();
        void Reach(string name)
        {
            if (byName.TryGetValue(name, out Function? f) && live.Add(name)) work.Push(f);
            if (dataByName.TryGetValue(name, out DataItem? d) && liveData.Add(name)) dataWork.Push(d);
        }
        // A METHOD A VTABLE HOLDS IS REACHED BY A CALL THROUGH ITS SLOT, not
        // by the descriptor naming it. Every method of every class whose
        // objects were made was kept: hello world's StreamWriter brought all
        // of TextWriter's Write and WriteLine overloads, and with them
        // String.Format, StringBuilder's formatting, every number's and
        // double's formats and the culture's tables, none of which it calls.
        // In a closed image every call is here, so a slot's method is kept
        // when something reads that slot (VirtualSlotUses) of a class the
        // descriptor is or derives from -- of any descriptor, for a read made
        // otherwise than for a class's virtual call -- and the slots nothing
        // reads are left empty, as an abstract method's are. Not where code
        // outside the IR may call through a slot: the objects linked in
        // beside it, a coroutine's frame laid out after the optimiser, the
        // link's run of a unit's passes.
        bool bySlot = m.ClosedImage && !m.PreserveExports && !m.AtLink && !coroutines && m.ObjectNames.Count == 0;
        // WHICH TABLES ARE MADE (below) needs no slot read, and holds where a
        // coroutine's frame keeps the slots from being judged: nothing laid
        // out after the optimiser makes an object of a table the IR names.
        bool byMade = m.ClosedImage && !m.PreserveExports && !m.AtLink && m.ObjectNames.Count == 0;
        int methods = Target.Current.DescriptorBytes;
        Dictionary<long, HashSet<string>> slotReads = new();
        Dictionary<long, List<(DataItem Table, string Method)>> waiting = new();
        Dictionary<string, HashSet<string>> ancestry = new(StringComparer.Ordinal);
        bool Answers(DataItem table, string through)
        {
            if (through == VirtualSlotUses.Any) return true;
            // AN ARRAY'S TABLE, AND ITS WALKER'S, answer a sequence interface's
            // slot for the arrays the interface is over (ArrayAnswers).
            if (through.StartsWith("i_", StringComparison.Ordinal))
                return !ArrayTable(table.Name) || ArrayAnswers(table, through);
            // A box's or an array's table answers object's and its system
            // interfaces' slots, whatever a call names it by.
            if (!table.Name.StartsWith("t_", StringComparison.Ordinal)) return true;
            if (!ancestry.TryGetValue(table.Name, out HashSet<string>? up)) ancestry[table.Name] = up = Escape.Ancestry(dataByName, table.Name);
            return Corsac.Lang.Lto.VirtualTargets.Answers(up, through) || Corsac.Lang.Lto.VirtualTargets.MayAnswer(table.Name, through);
        }
        // Whether an array's table, or its walker's, answers a call through an
        // interface (Lowering.ArrayFaces): one over the array's own element,
        // or over a reference where its elements are references -- covariance
        // -- and IEnumerable, or any interface that says nothing of arrays,
        // as before. An interface of another unit's answers.
        int word = Target.Current.WordSize;
        bool ArrayAnswers(DataItem table, string through)
        {
            if (!dataByName.TryGetValue(through, out DataItem? face) || face.Bytes.Length < Corsac.Lang.Ir.DescriptorLayout.HeadBytes) return true;
            long flags = Flags(face);
            bool sequence = (flags & ArrayFaceFlag) != 0, walker = (flags & WalkerFaceFlag) != 0;
            string? array = table.Name.StartsWith("q_", StringComparison.Ordinal) ? table.Name : Word10(table);
            // One over a shared copy's word, which only an array of
            // references is: arrays are words, values are not. Any other --
            // IEnumerator and IDisposable, which a walker's table names --
            // answers as it did.
            if (!sequence && !walker)
                return Corsac.Lang.Lto.VirtualTargets.SharedFace(through) is null
                    || array is null || !dataByName.TryGetValue(array, out DataItem? of) || (Flags(of) & ReferenceElementsFlag) != 0;
            if (Word10(face) is not string elements || array is null || elements == array) return true;
            // References by covariance; values by the CLR's folded integral
            // kinds (Runtime.ElementFits: an int[] answers IList<uint>), kept
            // for any two value arrays -- reaching more is safe, a hole is not.
            return dataByName.TryGetValue(array, out DataItem? had) && dataByName.TryGetValue(elements, out DataItem? wanted)
                && ((Flags(had) & ReferenceElementsFlag) != 0) == ((Flags(wanted) & ReferenceElementsFlag) != 0);
        }
        // The flags and word 10 (DescriptorLayout: 32 bits each, past the start).
        int flagsAt = Corsac.Lang.Ir.DescriptorLayout.HeaderWordOffset(Corsac.Lang.Ir.DescriptorLayout.Flags), elementAt = Corsac.Lang.Ir.DescriptorLayout.HeaderWordOffset(Corsac.Lang.Ir.DescriptorLayout.Element);
        long Flags(DataItem d) => d.Bytes.Length < flagsAt + 4 ? 0 : BitConverter.ToInt32(d.Bytes, flagsAt);
        string? Word10(DataItem d)
        {
            foreach (DataReloc r in d.Relocs) if (r.Offset == elementAt) return r.Symbol;
            return null;
        }
        void SlotRead(string through, long slot)
        {
            if (!(slotReads.TryGetValue(slot, out HashSet<string>? reads) ? reads : slotReads[slot] = new(StringComparer.Ordinal)).Add(through)) return;
            if (!waiting.TryGetValue(slot, out List<(DataItem Table, string Method)>? held)) return;
            held.RemoveAll(h =>
            {
                if (!Answers(h.Table, through)) return false;
                Reach(h.Method);
                return true;
            });
        }
        // A TABLE NO OBJECT IS MADE OF answers no slot: a descriptor only
        // compared with -- `value is double` in String.FormatBoxed, which every
        // box's IFormattable slot reaches -- is kept for the comparison, and
        // its methods wait until something makes an object of it: code that
        // names it otherwise than to compare (an allocation's stamp, a typeof
        // handed on), or data that is no descriptor (a literal, a table laid
        // down, a dictionary of descriptors). Taken for made, every box's
        // table kept every number's formatting, double's and its tables
        // among them, in a program that boxed no double.
        HashSet<string> made = new(StringComparer.Ordinal);
        Dictionary<string, List<(DataItem Table, long Slot, string Method)>> unmade = new(StringComparer.Ordinal);
        void Made(string table)
        {
            if (!made.Add(table) || !unmade.Remove(table, out List<(DataItem Table, long Slot, string Method)>? held)) return;
            foreach (var (t, slot, method) in held)
            {
                if (bySlot) TableMethod(t, slot, method);
                else Reach(method);
            }
        }
        void Unmade(DataItem table, long slot, string method)
            => (unmade.TryGetValue(table.Name, out var held) ? held : unmade[table.Name] = new()).Add((table, slot, method));
        void TableMethod(DataItem table, long slot, string method)
        {
            if (!made.Contains(table.Name))
            {
                Unmade(table, slot, method);
                return;
            }
            if (slotReads.TryGetValue(slot, out HashSet<string>? reads) && reads.Any(through => Answers(table, through))) Reach(method);
            else (waiting.TryGetValue(slot, out List<(DataItem, string)>? held) ? held : waiting[slot] = new()).Add((table, method));
        }
        Reach(m.Entry);
        foreach (string name in pinned) Reach(name);
        // AN EXPORTING IMAGE'S UNIT'S PUBLIC SURFACE (Module.PublicSymbols,
        // OptionalSymbols): what a kernel or a library exports for images
        // nobody has built yet, kept here as at its link. Kept, not pinned: a
        // call to one may still become its body. Not a program's: what its
        // entry unit makes public nobody else can call.
        if (m.ExportsSurface)
        {
            foreach (string name in m.PublicSymbols) Reach(name);
            foreach (string name in m.OptionalSymbols) Reach(name);
            // And what another image's copy of its generic code calls (`^`).
            foreach (string name in m.ReachedSymbols) Reach(name);
            // And the split library's, kept where the kernel's link reaches them.
            foreach (string name in m.KeptSymbols) Reach(name);
        }
        foreach (string name in forLink) Reach(name);
        if (coroutines) { Reach(AsyncTransform.CardMarkObject); Reach(AsyncTransform.ShadeObject); }
        if (sequences)
        {
            Reach(Corsac.Lang.Lto.RuntimeAbi.WriteBarrier);
            Reach(Corsac.Lang.Lto.RuntimeAbi.WriteBarrierStore);
            Reach(Corsac.Lang.Lto.RuntimeAbi.WriteBarrierExchange);
            Reach(Corsac.Lang.Lto.RuntimeAbi.WriteBarrierCompareExchange);
            Reach(Corsac.Lang.X86.X86Backend.Atomics386Lock);
        }
        // AND THE STREAMING COPY AND FILL a backend calls for a long
        // block (Runtime.StreamCopy, StreamFill): no IR names them.
        if (m.RuntimeHelpers.Contains(Corsac.Lang.Lto.RuntimeAbi.StreamCopy)) Reach(Corsac.Lang.Lto.RuntimeAbi.StreamCopy);
        if (m.RuntimeHelpers.Contains(Corsac.Lang.Lto.RuntimeAbi.StreamFill)) Reach(Corsac.Lang.Lto.RuntimeAbi.StreamFill);
        // WHAT CODE NOT IN THE IR NAMES: the backend's card stub and store
        // sequences read the card table and the marking flag (X86Backend),
        // and the main thread's block and the word that finds it are the
        // runtime's, which the other objects of the program name
        // (Lowering.ThreadBlock0, ThreadBlockSelf).
        Reach(CardMarks.Cards);
        Reach(Corsac.Lang.X86.X86Backend.MarkingFlag);
        Reach(Corsac.Lang.Lower.Lowering.ThreadBlock0);
        Reach(Corsac.Lang.Lower.Lowering.ThreadBlockSelf);
        Reach(Corsac.Lang.X86.Selector.TlsBaseSymbol);
        Reach(Corsac.Lang.X86.Selector.TlsOffsetSymbol);
        // And what the objects linked in beside this one name (--with): an
        // entry stub's write to a static, its call into the program.
        foreach (string name in m.ObjectNames) Reach(name);
        foreach (string name in m.PreinitNames) Reach(name);
        // AND EVERY MODULE INITIALISER (Module.Initializers): nothing in the
        // IR calls one -- a function the link makes does, the program's
        // start's or a shared object's DT_INIT.
        foreach (string initializer in m.Initializers) Reach(initializer);
        // A COROUTINE'S FRAME IS LAID OUT AFTER THE OPTIMISER (AsyncTransform),
        // which writes its size into the item its frame names (SizeSymbol),
        // clears the word saying whether its machine may start in its
        // kickoff's frame (StackSymbol) where it may not, and calls the card
        // mark and the shade reached above. Those two items are known from
        // the start, and stay; nothing else it names is data.
        if (coroutines)
            foreach (Function f in m.Functions)
                if (f.Async is AsyncFrame frame)
                {
                    Reach(frame.SizeSymbol);
                    if (frame.StackSymbol is string stack) Reach(stack);
                    if (frame.SuspendResult is SymOperand result) Reach(result.Name);
                }
        // AT THE LINK'S RUN OF A UNIT'S LATE PASSES (Module.AtLink) every item
        // stays: the bodies it brings in after them are the unit's archived
        // ones (UnitBackend's Callee: the allocators, the region helpers), from
        // before these passes, and may name what nothing here does. What the
        // image does not keep goes after them, judged over those bodies
        // (UnitBackend.PruneAfterLate).
        if (m.AtLink)
            foreach (DataItem d in m.Data) Reach(d.Name);
        if (m.PreserveExports)
        {
            foreach (Function f in m.Functions)
                if (f.Exported) Reach(f.Name);
            foreach (DataItem d in m.Data)
                if (d.Exported) Reach(d.Name);
        }
        void Close()
        {
            while (work.Count > 0 || dataWork.Count > 0)
            {
                if (dataWork.Count > 0)
                {
                    DataItem d = dataWork.Pop();
                    bool descriptor = byMade && Escape.IsDescriptor(d.Name);
                    foreach (DataReloc r in d.Relocs)
                    {
                        bool method = descriptor && r.Offset >= methods && r.Addend == 0 && byName.ContainsKey(r.Symbol);
                        if (method && bySlot) TableMethod(d, r.Offset - methods, r.Symbol);
                        else if (method && !made.Contains(d.Name)) Unmade(d, r.Offset - methods, r.Symbol);
                        else Reach(r.Symbol);
                        // Data that is no descriptor makes what it names: a
                        // descriptor's own words (its bases, its element) do not,
                        // and nor does its display (inline in the descriptor; past
                        // depth 8 Lowering's deep display "dd_", the ancestors'
                        // descriptors), which names the bases a type test
                        // walks: taken for making them, every class with a
                        // subclass was made, and a base nothing makes an object
                        // of kept its own methods in its slots. Nor does an
                        // identity record ("$shape": a generic interface's or
                        // class's arguments, a rectangular array's element), which
                        // names types for comparison only: taken for making them,
                        // a T[,] of a struct kept the struct's box's methods in a
                        // program that never boxes one.
                        if (byMade && !descriptor && !d.Name.StartsWith("dd_", StringComparison.Ordinal) && !d.Name.EndsWith("$shape", StringComparison.Ordinal)
                            && Escape.IsDescriptor(r.Symbol)) Made(r.Symbol);
                    }
                    continue;
                }
                Function reached = work.Pop();
                if (bySlot) VirtualSlotUses.Of(reached, SlotRead);
                Instr[]? flat = null;
                foreach (Block b in reached.Blocks)
                    foreach (Instr i in b.Instrs)
                    {
                        if (i.Callee is { } callee)
                        {
                            Reach(callee);
                            // AND WHAT A MACHINE INTRINSIC BECOMES A CALL TO: the
                            // snapshot barrier the card-mark pass writes out
                            // (CardMarks.Expand) calls Runtime.WriteBarrier from
                            // the backend's stub, and a position-independent card
                            // mark calls Runtime.CardMark (the x86 backend's
                            // SelectCall). Swept after that pass, the barrier went
                            // and the stub called nothing.
                            if (callee == Corsac.Lang.X86.MachineIntrinsics.Barrier) Reach(Corsac.Lang.Lto.RuntimeAbi.WriteBarrier);
                            else if (callee == Corsac.Lang.X86.MachineIntrinsics.CardMark) Reach(Corsac.Lang.Lto.RuntimeAbi.CardMark);
                        }
                        foreach (Operand o in i.Operands)
                            if (o is SymOperand s)
                            {
                                Reach(s.Name);
                                if (byMade && !made.Contains(s.Name) && Escape.IsDescriptor(s.Name)
                                    && !Corsac.Lang.Metadata.IrUnitCodec.ComparedOnly(flat ??= reached.Blocks.SelectMany(x => x.Instrs).ToArray(), s.Name))
                                    Made(s.Name);
                            }
                    }
            }
        }
        Close();
        // THE POLL A LOOP'S BACK EDGE CALLS (BackEdgePolls), which the backend
        // writes after this. It reaches nothing of the collector's itself
        // (Runtime.PollHook), so keeping it keeps no collector.
        if (m.SafepointPolls && byName.ContainsKey(BackEdgePolls.Poll) && !live.Contains(BackEdgePolls.Poll))
        {
            Reach(BackEdgePolls.Poll);
            Close();
        }
        int gone = m.Functions.RemoveAll(f => !live.Contains(f.Name));
        gone += m.Data.RemoveAll(d => !liveData.Contains(d.Name));
        // The slots nothing reads, left empty: their methods went -- and those
        // of a table no object was made of.
        if (bySlot || byMade)
        {
            HashSet<DataItem> emptied = new(ReferenceEqualityComparer.Instance);
            foreach (List<(DataItem Table, long Slot, string Method)> held in unmade.Values)
                foreach (var (table, _, method) in held)
                    if (!live.Contains(method) && table.Relocs.RemoveAll(r => r.Offset >= methods && r.Symbol == method) > 0) emptied.Add(table);
            foreach (List<(DataItem Table, string Method)> held in waiting.Values)
                foreach (var (table, method) in held)
                    if (!live.Contains(method) && table.Relocs.RemoveAll(r => r.Offset >= methods && r.Symbol == method) > 0) emptied.Add(table);

            // AN ARRAY'S TABLE ENDS AT ITS LAST SLOT LEFT, and its walker's:
            // the sequence interfaces' slots (Lowering.ArrayFaces) are high,
            // and an image that calls none of them through an array kept
            // every array's table as long as the highest, empty.
            foreach (DataItem table in emptied)
            {
                if (!ArrayTable(table.Name) || !liveData.Contains(table.Name)) continue;
                // A slot's width (DescriptorLayout.SlotBytes: 4, or the word with --absolute-slots).
                int slotBytes = Corsac.Lang.Ir.DescriptorLayout.SlotBytes(Corsac.Lang.Lower.Lowering.AbsoluteSlots, word);
                int end = methods + ObjectSlots * slotBytes;
                foreach (DataReloc r in table.Relocs) end = Math.Max(end, (int)r.Offset + (r.Field != DataField.None ? 4 : word));
                if (end < table.Bytes.Length) table.Bytes = table.Bytes[..end];
            }
        }
        return gone > 0;
    }

    /// <summary>An array's descriptor, or its walker's (Lowering.ArrayFaces).</summary>
    private static bool ArrayTable(string name)
        => name.StartsWith("q_array_", StringComparison.Ordinal) || name.StartsWith("t_ArrayEnumerator$0024", StringComparison.Ordinal);

    // Lowering's flags of a sequence interface an array is, the walker's
    // IEnumerator<T>, and an array of references (Lowering.ArrayFaces).
    private const long ArrayFaceFlag = 2048, WalkerFaceFlag = 0x100000, ReferenceElementsFlag = 0x400000;

    /// <summary>The slots every table has, object's own four (ToString, Equals, GetHashCode, CompareTo).</summary>
    private const int ObjectSlots = 4;
}
