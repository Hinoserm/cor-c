#nullable enable
using Corsac.Lang.Ir;

namespace Corsac.Lang.Opt;

using Block = Corsac.Lang.Ir.Block;

/// <summary>
/// A virtual call on an object whose making is in sight is a direct call.
///
/// An object made here has the type it was made with, and the vtable word
/// lowering stores into it as it is made is never written again. So the load
/// of that word is the vtable's symbol; a slot read from the vtable is read
/// from read-only data, at a relocation that names the method; and the
/// indirect call through it is a call of that method. The iterator a
/// `foreach` asks for its enumerator, a lambda invoked where it was written,
/// an enumerator boxed and walked: each was a call nothing could see into,
/// and an unknown call lets every argument escape -- the object itself
/// first, so not one of them was ever freed.
///
/// Three steps, each needing the last: a load of word 0 of a fresh object
/// (an allocation's register, through copies) whose one store of word 0 is
/// a symbol, made where it dominates the load, becomes that symbol; a load
/// at a constant offset from a read-only item, at a relocation, becomes the
/// symbol the relocation names (as ReadOnlyFold does); and a callindirect
/// whose target is a copy of a function's symbol becomes a call of it.
/// </summary>
public sealed class Devirtualize : IModulePass
{
    public string Name => "devirtualize";

    /// <summary>How many indirect calls became direct.</summary>
    public int Resolved { get; private set; }

    public void Run(Module m)
    {
        // ANOTHER UNIT'S CLASSES TOO, as this one knows them (ShadowData),
        // as LateCleanup and the link read them: a stream made here and
        // disposed, Stream.Dispose() inlined, called Dispose(true) through
        // the MemoryStream descriptor only the library holds. Left indirect
        // here, it was an unknown call in the IR this unit's link hints are
        // taken from (RegionSummary, EscapeHints) -- the stream and what it
        // holds handed to nobody knows what -- though the link's own late
        // passes then made it direct.
        Dictionary<string, DataItem> items = ReadOnlyItems(m);
        if (items.Count == 0) return;
        // THE MODULE'S FUNCTIONS BY NAME, for what a call made of a
        // parameter says of it once it returns (ReturnsOnlyIfNotNull).
        Dictionary<string, Function>? byName = null;
        _callees = name =>
        {
            if (byName is null)
            {
                byName = new(StringComparer.Ordinal);
                foreach (Function g in m.Functions) byName.TryAdd(g.Name, g);
            }
            return byName.GetValueOrDefault(name);
        };
        _guards = new();
        try
        {
            foreach (Function f in m.Functions) Run(f, items);
        }
        finally { _callees = null; _guards = null; }
    }

    private Func<string, Function?>? _callees;
    private Dictionary<(string, int), bool>? _guards;

    /// <summary>
    /// The argument checks a function's null tests may rely on, worked out
    /// beforehand (PrecomputeGuards) for a pass that runs functions side by
    /// side: a guard is then only read, never worked out from a function
    /// another worker may be rewriting.
    /// </summary>
    internal void UseGuards(Dictionary<(string, int), bool> guards)
    {
        _guards = guards;
        _guardsFixed = true;
        _callees = static _ => null;
    }

    private bool _guardsFixed;

    /// <summary>
    /// For every call some function makes of one of its class parameters
    /// (Function.ParamClasses), whether the callee returns only when that
    /// argument is not null (ReturnsOnlyIfNotNull), one function after
    /// another: what LateCleanup's workers then read.
    /// </summary>
    internal static Dictionary<(string, int), bool> PrecomputeGuards(Module m)
    {
        Dictionary<string, Function> byName = new(StringComparer.Ordinal);
        foreach (Function g in m.Functions) byName.TryAdd(g.Name, g);
        Dictionary<(string, int), bool> guards = new();
        foreach (Function f in m.Functions)
        {
            if (f.ParamClasses is not { Count: > 0 } classes) continue;
            Dictionary<VReg, Instr?> single = new();
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                    if (i.Dest is { } d) single[d] = single.ContainsKey(d) ? null : i;
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                {
                    if (i.Op != Opcode.Call || i.Callee is not { } name) continue;
                    for (int k = 0; k < i.Operands.Count; k++)
                        if (ParamThrough(i.Operands[k], classes, single) is not null)
                            ReturnsOnlyIfNotNull(name, k, n => byName.GetValueOrDefault(n), guards, false);
                }
        }
        return guards;
    }

    /// <summary>The class parameter a register is, through copies; null when it is not one.</summary>
    private static VReg? ParamThrough(Operand o, IReadOnlyDictionary<VReg, string[]> held, Dictionary<VReg, Instr?> single)
    {
        for (int depth = 0; depth < 8; depth++)
        {
            if (o is not RegOperand { Reg: var r }) return null;
            if (held.ContainsKey(r)) return r;
            if (!single.TryGetValue(r, out Instr? d) || d is not { Op: Opcode.Copy, Operands.Count: 1 }) return null;
            o = d.Operands[0];
        }
        return null;
    }

    internal void Run(Function f, Dictionary<string, DataItem> items)
    {
        bool any = false;
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
                if (i.Op == Opcode.CallIndirect) { any = true; break; }

        Defs defs = PipelineAnalyses.DefsOf(f, buildCfg: false);
        Cfg? cfg = null;
        int word = IrTypes.Word.Bytes();

        // The fresh object a register holds the address of, through copies:
        // the allocation that made it, or null.
        Instr? Made(Operand o)
        {
            for (int hops = 0; hops < 8; hops++)
            {
                if (o is not RegOperand r || !defs.IsSingle(r.Reg) || defs.Definition(r.Reg) is not { } d) return null;
                if (d.Op == Opcode.Call && Escape.IsAllocator(d.Callee)) return d;
                if (d.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32)) return null;
                o = d.Operands[0];
            }
            return null;
        }
        // A register's value as a symbol, through copies.
        SymOperand? Symbol(Operand o)
        {
            for (int hops = 0; hops < 8; hops++)
            {
                if (o is SymOperand s) return s;
                if (o is not RegOperand r || !defs.IsSingle(r.Reg) || defs.Definition(r.Reg) is not { Op: Opcode.Copy } d) return null;
                o = d.Operands[0];
            }
            return null;
        }

        // 1. WHAT A FRESH OBJECT'S WORD HOLDS, where it was stored in sight and
        //    nothing that could write it since can reach the load: the vtable
        //    a virtual call reads, the state an inlined GetEnumerator tests on
        //    the iterator just made. Forwarded only from the one store of that
        //    word, which must dominate the load, and only when no call taking
        //    the object, no copy of it anywhere it could be written through,
        //    and no store of it into memory comes between -- on any path,
        //    round a loop included.
        ForwardFreshFields(f, defs, Made);
        // 1b. A TEST OF THE TYPE OF ONE OF A FEW OBJECTS MADE HERE -- Where's
        //     iterator over a List or over anything else, joined, then asked
        //     by an inlined Sum whether it is a List or an array -- answered
        //     where every object it can be answers alike.
        //     The definitions are found again only where they are read
        //     next, below: found again after a fold and then once more,
        //     with nothing changed between, the first was never read.
        FoldTypeTests(f, items);
        FoldParamClassTests(f, items, _callees, _guards, _guardsFixed);
        if (!any) return;
        // Fresh: the one before is the pipeline's, kept for other passes.
        defs = new(f, buildCfg: false);

        // 2. A slot read from read-only data at a relocation.
        HashSet<VReg>? emptySlots = null;
        foreach (Block b in f.Blocks)
            for (int k = 0; k < b.Instrs.Count; k++)
            {
                Instr i = b.Instrs[k];
                // A slot read (IrInfo.IsSlotRead), or the flags word's load.
                bool slotRead = IrInfo.IsSlotRead(i) && i.Dest is not null;
                bool flagsRead = i.Op == Opcode.Load && i.Size == 4 && i.Dest is not null;
                if (!slotRead && !flagsRead) continue;
                if (Symbol(i.Operands[0]) is not { } table || !items.TryGetValue(table.Name, out DataItem? item)) continue;
                long at = table.Offset + i.Offset;
                int hit = slotRead ? RelocIndex(item, at) : -1;
                if (hit < 0 || item.Relocs[hit] is not { Symbol: { } named } exact)
                {
                    // A SLOT A TYPE DOES NOT FILL, in its whole descriptor (one
                    // this unit wrote, naming itself): a method its objects do
                    // not have -- an interface's, asked of an iterator that
                    // is no collection, on the path a failed `is` guards. A
                    // call through it is never made.
                    if (slotRead && table.Name.StartsWith("t_", StringComparison.Ordinal) && at >= Target.Current.DescriptorBytes && !Shadowed(table.Name, item))
                        (emptySlots ??= new()).Add(i.Dest!);
                    // A type's flags word (Lowering's DescFlags): what a
                    // string's ToString, a sequence's walk, tests the
                    // descriptor for. Written by lowering and nothing after
                    // it, unlike words the link fills in.
                    // (32 bits on both targets, DescriptorLayout, read as such.)
                    if (flagsRead && table.Name.StartsWith("t_", StringComparison.Ordinal) && at == DescriptorLayout.HeaderWordOffset(DescFlagsWord)
                        && at + 4 <= item.Bytes.Length && RelocIndex(item, at) < 0)
                        b.Instrs[k] = new Instr { Op = Opcode.Copy, Dest = i.Dest, Line = i.Line,
                            Operands = { new ImmOperand(i.Signed ? BitConverter.ToInt32(item.Bytes, (int)at) : BitConverter.ToUInt32(item.Bytes, (int)at), i.Dest!.Type) } };
                    continue;
                }
                b.Instrs[k] = new Instr { Op = Opcode.Copy, Dest = i.Dest, Line = i.Line, Operands = { new SymOperand(named, exact.Addend) } };
            }
        // In the storage of the one just made here, which nothing else holds.
        defs = new(f, false, false, defs);

        // 3. The call through it.
        foreach (Block b in f.Blocks)
            for (int k = 0; k < b.Instrs.Count; k++)
            {
                Instr i = b.Instrs[k];
                if (i.Op != Opcode.CallIndirect || i.Operands.Count < 1) continue;
                if (emptySlots is not null && i.Operands[0] is RegOperand { Reg: var empty } && emptySlots.Contains(empty) && defs.IsSingle(empty))
                {
                    i.DispatchType = Marked(i.DispatchType);
                    continue;
                }
                // A method, one of the routines an array answers its
                // sequence interfaces with (Lowering.ArrayFaces), or a box's
                // stub for its struct's member (Lowering.BoxInterfaceStub).
                // Left a call through its address, a stub was an address
                // taken to the link's region solvers -- a root, whose result
                // is every caller's -- and a boxed List<T>.Enumerator's
                // Current gave every object any list held to the unknown
                // (1211, with List<T> the non-generic IList).
                if (Symbol(i.Operands[0]) is not { Offset: 0 } target
                    || !(target.Name.StartsWith("m_", StringComparison.Ordinal) || target.Name.StartsWith("__array", StringComparison.Ordinal)
                         || target.Name.StartsWith("__box_", StringComparison.Ordinal))) continue;
                // A struct made for the call is made for it whoever answers
                // it (FreshStruct); a delegate's Invoke is a slot's call no
                // more, and a direct call needs no declaring type.
                Instr call = new() { Op = Opcode.Call, Dest = i.Dest, Line = i.Line, Callee = target.Name, Field = Fresh(i) };
                for (int a = 1; a < i.Operands.Count; a++) call.Operands.Add(i.Operands[a]);
                b.Instrs[k] = call;
                Resolved++;
            }

        // 4. A call on one of a few objects made here: one test of the vtable
        //    for each, a direct call under it.
        Guarded(f, items);
    }

    /// <summary>
    /// EVERY WRITE OF EACH REGISTER as the function stood when this was made,
    /// by number: the first in an array, a list only for a register written
    /// more than once. A list for every register, in a table keyed by it,
    /// was most of what this pass left the collector -- made for every
    /// function. Instructions, not places, as Guarded's splits move them. A
    /// parameter has none to be read, and a register made since none at all.
    /// </summary>
    private sealed class Writes
    {
        private readonly Instr?[] _first;
        private readonly Dictionary<int, List<Instr>>? _more;

        public Writes(Function f)
        {
            int regs = f.RegCount;
            _first = regs == 0 ? Array.Empty<Instr?>() : new Instr?[regs];
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                    if (i.Dest is { Id: var id } && id < regs)
                    {
                        if (_first[id] is not { } one) { _first[id] = i; continue; }
                        _more ??= new();
                        if (!_more.TryGetValue(id, out List<Instr>? list)) _more[id] = list = new() { one };
                        list.Add(i);
                    }
            foreach (VReg p in f.Params)
                if (p.Id < regs) { _first[p.Id] = null; _more?.Remove(p.Id); }
        }

        /// <summary>How many writes `r` has.</summary>
        public int Count(VReg r)
        {
            if (r.Id >= _first.Length || _first[r.Id] is null) return 0;
            return _more is not null && _more.TryGetValue(r.Id, out List<Instr>? list) ? list.Count : 1;
        }

        /// <summary>The `k`th write of `r`, in the order the blocks hold them.</summary>
        public Instr At(VReg r, int k)
            => _more is not null && _more.TryGetValue(r.Id, out List<Instr>? list) ? list[k] : _first[r.Id]!;

        /// <summary>The one write of `r`, or null for none or several.</summary>
        public Instr? Single(VReg r) => Count(r) == 1 ? _first[r.Id] : null;

        /// <summary>Whether some register's one write is an allocation.</summary>
        public bool AnySingleAllocation
        {
            get
            {
                for (int id = 0; id < _first.Length; id++)
                    if (_first[id] is { Op: Opcode.Call } c && Escape.IsAllocator(c.Callee) && (_more is null || !_more.ContainsKey(id)))
                        return true;
                return false;
            }
        }
    }

    /// <summary>
    /// A class of another unit as this one knows it (Lowering.ShadowDescriptor):
    /// no name, only some of its methods; a slot it leaves empty says nothing.
    /// </summary>
    private static bool Shadowed(string name, DataItem item)
        => name.StartsWith("t_", StringComparison.Ordinal) && !item.Relocs.Any(rel => rel.Offset == DescriptorLayout.HeaderWordOffset(DescriptorLayout.Name));

    /// <summary>The first relocation of an item at this offset, or -1: a loop, where a closure over the offset was made for every load from a descriptor.</summary>
    private static int RelocIndex(DataItem item, long at)
    {
        for (int k = 0; k < item.Relocs.Count; k++)
        {
            if (item.Relocs[k].Offset == at) return k;
        }
        return -1;
    }

    /// <summary>
    /// GUARDED, WHEN THE RECEIVER IS ONE OF A KNOWN FEW: a register every
    /// write of which is an object made in this function -- an inlined
    /// factory's paths (Select's iterator over an array, a List, anything
    /// else) joined in one result -- has one of those objects' types, each
    /// known from the vtable stored into it. A call through its vtable
    /// becomes a test against each and a direct call under each test: what
    /// each callee does with its arguments is then known, and the objects
    /// are this function's to free. The last type takes no test.
    /// </summary>
    private void Guarded(Function f, Dictionary<string, DataItem> items)
    {
        bool indirect = false;
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
                indirect |= i.Op == Opcode.CallIndirect;
        if (!indirect) return;
        int word = IrTypes.Word.Bytes();
        Writes writes = new(f);
        // The vtable stored into each object as it is made.
        Dictionary<Instr, SymOperand> stamped = new(ReferenceEqualityComparer.Instance);
        Instr? MadeBy(VReg r)
        {
            for (int depth = 0; depth < 8 && writes.Single(r) is { } d; depth++)
            {
                if (d.Op == Opcode.Call && Escape.IsAllocator(d.Callee)) return d;
                if (d.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32) || d.Operands[0] is not RegOperand next) return null;
                r = next.Reg;
            }
            return null;
        }
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
                if (i.Op == Opcode.Store && i.Offset == 0 && i.Operands.Count == 2 && i.Operands[0] is RegOperand at
                    && i.Operands[1] is SymOperand { Name: var t } vt && t.StartsWith("t_", StringComparison.Ordinal)
                    && MadeBy(at.Reg) is { } alloc)
                    stamped.TryAdd(alloc, vt);
        if (stamped.Count == 0) return;
        // The objects a register can hold, when they are all made here.
        bool Origins(VReg r, List<Instr> into, HashSet<VReg> seen, int depth)
        {
            if (depth > 8 || !seen.Add(r)) return depth <= 8;
            if (MadeBy(r) is { } one) { into.Add(one); return true; }
            int count = writes.Count(r);
            if (count == 0) return false;
            for (int w = 0; w < count; w++)
            {
                Instr d = writes.At(r, w);
                // Null before it is set (a foreach's enumerator): no call is
                // made through it then.
                if (d.Op == Opcode.Copy && d.Operands[0] is ImmOperand { Value: 0 }) continue;
                if (d.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32) || d.Operands[0] is not RegOperand next
                    || !Origins(next.Reg, into, seen, depth + 1)) return false;
            }
            return true;
        }
        for (int bi = 0; bi < f.Blocks.Count; bi++)
        {
            Block b = f.Blocks[bi];
            for (int k = 0; k < b.Instrs.Count; k++)
            {
                Instr i = b.Instrs[k];
                if (i.Op != Opcode.CallIndirect || i.Operands.Count < 2 || i.Operands[0] is not RegOperand fn
                    || writes.Single(fn.Reg) is not { } slotLoad || !IrInfo.IsSlotRead(slotLoad)
                    || slotLoad.Operands[0] is not RegOperand vt
                    || writes.Single(vt.Reg) is not { Op: Opcode.Load, Offset: 0 } vtLoad || vtLoad.Operands[0] is not RegOperand recv) continue;
                List<Instr> origins = new();
                // One origin as well as several: the `as` a cast made, written
                // with the object and with null, has one.
                if (!Origins(recv.Reg, origins, new HashSet<VReg>(), 0) || origins.Count == 0) continue;
                // Each type's method in the slot read. A type with nothing
                // there cannot be the receiver -- the call would fault -- as
                // when a cast to an interface it lacks guards the call.
                List<(SymOperand Vtable, string Target)> cases = new();
                bool known = true;
                foreach (Instr origin in origins)
                {
                    if (!stamped.TryGetValue(origin, out SymOperand? table) || !items.TryGetValue(table.Name, out DataItem? item)) { known = false; break; }
                    long at = table.Offset + slotLoad.Offset;
                    if (at < 0) { known = false; break; }
                    // NOTHING THERE IN A WHOLE DESCRIPTOR -- one this unit wrote,
                    // naming itself -- is a method its objects lack; in another
                    // unit's class as this one shadows it (ShadowDescriptor),
                    // which lists only some of its methods, it is not known.
                    // Interface slots are numbered over the whole program and
                    // may lie past a table's end.
                    bool whole = !Shadowed(table.Name, item);
                    int found = at < item.Bytes.Length ? item.Relocs.FindIndex(rel => rel.Offset == at) : -1;
                    if (found < 0) { if (whole) continue; known = false; break; }
                    DataReloc there = item.Relocs[found];
                    if (there.Symbol is not { } target || there.Addend != 0 || !target.StartsWith("m_", StringComparison.Ordinal)) { known = false; break; }
                    if (!cases.Any(c => c.Vtable.Name == table.Name && c.Vtable.Offset == table.Offset)) cases.Add((table, target));
                }
                if (!known || cases.Count > 4) continue;
                if (cases.Count == 0)
                {
                    // None of them has it: whatever runs this call, it is not
                    // one of these objects (Escape reads the mark).
                    i.DispatchType = Marked(i.DispatchType);
                    continue;
                }
                Instr Direct(string target, VReg? into)
                {
                    Instr call = new() { Op = Opcode.Call, Dest = into, Line = i.Line, Callee = target, Field = Fresh(i) };
                    for (int a = 1; a < i.Operands.Count; a++) call.Operands.Add(i.Operands[a]);
                    return call;
                }
                Resolved++;
                if (cases.Select(c => c.Target).Distinct(StringComparer.Ordinal).Count() == 1)
                {
                    b.Instrs[k] = Direct(cases[0].Target, i.Dest);
                    continue;
                }
                // Split: the tests where the call was, the rest after them.
                Block after = f.NewBlock("devirt");
                after.Instrs.AddRange(b.Instrs.Skip(k + 1));
                b.Instrs.RemoveRange(k, b.Instrs.Count - k);
                if (after.Terminator is { } end)
                {
                    foreach (Block s in end.Targets) Phi.Rename(s, b, after);
                    if (end.Default is { } d) Phi.Rename(d, b, after);
                }
                Block test = b;
                for (int c = 0; c < cases.Count; c++)
                {
                    Block each = f.NewBlock("devirt");
                    VReg? got = i.Dest is null ? null : f.NewReg(i.Dest.Type, i.Dest.Name);
                    each.Instrs.Add(Direct(cases[c].Target, got));
                    if (got is not null) each.Instrs.Add(new Instr { Op = Opcode.Copy, Dest = i.Dest, Operands = { RegOperand.Of(got) }, Line = i.Line });
                    each.Instrs.Add(new Instr { Op = Opcode.Jump, InitialTargets = new[] { after }, Line = i.Line });
                    if (c == cases.Count - 1)
                    {
                        test.Instrs.Add(new Instr { Op = Opcode.Jump, InitialTargets = new[] { each }, Line = i.Line });
                        break;
                    }
                    Block next = f.NewBlock("devirt");
                    VReg same = f.NewReg(IrType.I32, "isType");
                    test.Instrs.Add(new Instr { Op = Opcode.Eq, Dest = same, Operands = { RegOperand.Of(vt.Reg), new SymOperand(cases[c].Vtable.Name, cases[c].Vtable.Offset) }, Line = i.Line });
                    test.Instrs.Add(new Instr { Op = Opcode.Branch, Operands = { RegOperand.Of(same) }, InitialTargets = new[] { each, next }, Line = i.Line });
                    test = next;
                }
                break;   // the block was split; the rest of it is `after`, met later
            }
        }
    }

    /// <summary>
    /// A comparison whose every possible answer is the same, where one side
    /// is read from the descriptor of an object made here: the register
    /// read holds one of a few objects, all made in this function with their
    /// vtables stored as they are made (or null, through which nothing is
    /// read), so its first word is one of those vtables -- the word lowering
    /// writes once and nothing writes again. Words read on from a vtable at
    /// constant offsets are read-only data: a relocation's symbol, or the
    /// number lowering wrote (a type's depth). `x is T[]`, `x is List&lt;T&gt;`
    /// and their like, asked of Where's iterator, become constants, and the
    /// paths they guard go with BranchSimplify and dead-code elimination.
    /// </summary>
    private static bool FoldTypeTests(Function f, Dictionary<string, DataItem> items)
    {
        int word = IrTypes.Word.Bytes();
        // Nothing made here, nothing to ask about: known before any table.
        bool anyAlloc = false;
        foreach (Block b in f.Blocks)
        {
            foreach (Instr i in b.Instrs)
                if (i.Op == Opcode.Call && i.Dest is not null && Escape.IsAllocator(i.Callee)) { anyAlloc = true; break; }
            if (anyAlloc) break;
        }
        if (!anyAlloc) return false;
        Writes writes = new(f);
        if (!writes.AnySingleAllocation) return false;
        // The vtable stored into each object as it is made: its one store of
        // word 0, a symbol, through the allocation's own register chain.
        Dictionary<Instr, SymOperand?> stamped = new(ReferenceEqualityComparer.Instance);
        Instr? MadeBy(VReg r)
        {
            for (int depth = 0; depth < 8 && writes.Single(r) is { } d; depth++)
            {
                if (d.Op == Opcode.Call && Escape.IsAllocator(d.Callee)) return d;
                if (d.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32) || d.Operands[0] is not RegOperand next) return null;
                r = next.Reg;
            }
            return null;
        }
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
                if (i.Op == Opcode.Store && i.Offset == 0 && i.Operands.Count >= 2 && i.Operands[0] is RegOperand at && MadeBy(at.Reg) is { } alloc)
                {
                    // More than one store of word 0, or one not of a vtable:
                    // the word is not known.
                    // A vtable is a descriptor at its methods (DescriptorBytes on), never a
                    // type's identity (typeof, the descriptor itself) kept as data.
                    // Not one a shared generic copy wrote: what it holds is read at run time (Instr.StoredValue).
                    SymOperand? vt = i.Operands.Count == 2 && i.Operands[1] is SymOperand { Name: var t, Offset: var o } s && o == Target.Current.DescriptorBytes
                        && t.Length > 2 && t[1] == '_' && t[0] is 't' or 'q' or 'b' or 'v' ? s : null;
                    stamped[alloc] = stamped.ContainsKey(alloc) ? null : vt;
                }
        if (stamped.Count == 0) return false;
        bool Origins(VReg r, List<Instr> into, HashSet<VReg> seen, int depth)
        {
            if (depth > 8 || !seen.Add(r)) return depth <= 8;
            if (MadeBy(r) is { } one) { into.Add(one); return true; }
            int count = writes.Count(r);
            if (count == 0) return false;
            for (int w = 0; w < count; w++)
            {
                Instr d = writes.At(r, w);
                if (d.Op == Opcode.Copy && d.Operands[0] is ImmOperand { Value: 0 }) continue;
                if (d.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32) || d.Operands[0] is not RegOperand next
                    || !Origins(next.Reg, into, seen, depth + 1)) return false;
            }
            return true;
        }
        // Every value an operand can have, as symbols with offsets or
        // numbers; null if not known.
        List<(string? Sym, long Value)>? Values(Operand o, int depth)
        {
            if (depth > 10) return null;
            if (o is ImmOperand imm) return new() { (null, imm.Value) };
            if (o is SymOperand sym) return new() { (sym.Name, sym.Offset) };
            if (o is not RegOperand { Reg: var r } || writes.Single(r) is not { } d) return null;
            switch (d.Op)
            {
                case Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 when d.Operands.Count == 1:
                    return Values(d.Operands[0], depth + 1);
                case Opcode.Add or Opcode.Sub when d.Operands.Count == 2 && d.Operands[1] is ImmOperand plus:
                    return Values(d.Operands[0], depth + 1)?.Select(v => (v.Sym, d.Op == Opcode.Add ? v.Value + plus.Value : v.Value - plus.Value)).ToList();
                case Opcode.Load when d.Operands.Count == 1 && d.Operands[0] is RegOperand { Reg: var from }:
                {
                    if (d.Offset == 0 && d.Size == word)
                    {
                        List<Instr> origins = new();
                        if (Origins(from, origins, new HashSet<VReg>(), 0) && origins.Count is > 0 and <= 8)
                        {
                            List<(string?, long)> tables = new();
                            foreach (Instr origin in origins)
                            {
                                if (!stamped.TryGetValue(origin, out SymOperand? vt) || vt is null) return null;
                                if (!tables.Contains((vt.Name, vt.Offset))) tables.Add((vt.Name, vt.Offset));
                            }
                            return tables;
                        }
                    }
                    if (Values(d.Operands[0], depth + 1) is not { } bases) return null;
                    List<(string?, long)> read = new();
                    foreach ((string? table, long into) in bases)
                    {
                        if (table is null || !items.TryGetValue(table, out DataItem? item)) return null;
                        long w = into + d.Offset;
                        int found = item.Relocs.FindIndex(rel => rel.Offset == w);
                        if (found >= 0)
                        {
                            // A metadata word holds its distance until the
                            // link (DescriptorLayout): read only by LoadRef.
                            if (d.Size != word || item.Relocs[found].Field != DataField.None) return null;
                            read.Add((item.Relocs[found].Symbol, item.Relocs[found].Addend));
                            continue;
                        }
                        // A number lowering wrote -- not in another unit's class
                        // as this one shadows it, which leaves its relocations
                        // out: a word there may be one.
                        if (Shadow(table, item) || item.Relocs.Any(rel => rel.Offset < w + d.Size && rel.Offset + (rel.Field != DataField.None ? 4 : word) > w)) return null;
                        if (w < 0 || w + d.Size > item.Bytes.Length || d.Size is not (4 or 8) || !item.IsConstantAt(w, d.Size, word)) return null;
                        read.Add((null, d.Size == 8 ? BitConverter.ToInt64(item.Bytes, (int)w) : (d.Signed ? BitConverter.ToInt32(item.Bytes, (int)w) : BitConverter.ToUInt32(item.Bytes, (int)w))));
                    }
                    return read;
                }
                // A METADATA REFERENCE (Opcode.LoadRef) of a record known here:
                // the symbol its word's relocation names.
                case Opcode.LoadRef when d.Operands.Count == 1:
                {
                    if (Values(d.Operands[0], depth + 1) is not { } bases) return null;
                    List<(string?, long)> read = new();
                    foreach ((string? table, long into) in bases)
                    {
                        if (table is null || !items.TryGetValue(table, out DataItem? item)) return null;
                        long w = into + d.Offset;
                        if (item.Relocs.Find(rel => rel.Offset == w && rel.Field != DataField.None) is not { Symbol: { } named } exact) return null;
                        read.Add((named, exact.Addend));
                    }
                    return read;
                }
                default:
                    return null;
            }
        }
        bool folded = false;
        foreach (Block b in f.Blocks)
            for (int k = 0; k < b.Instrs.Count; k++)
            {
                Instr i = b.Instrs[k];
                if (!IrInfo.IsIntCompare(i.Op) || i.Dest is null || i.Operands.Count != 2) continue;
                // Only where one side is read from an object made here.
                if (Values(i.Operands[0], 0) is not { } xs || Values(i.Operands[1], 0) is not { } ys) continue;
                bool? answer = null;
                foreach (var x in xs)
                    foreach (var y in ys)
                    {
                        bool? one;
                        if (x.Sym is not null || y.Sym is not null)
                            one = i.Op is Opcode.Eq or Opcode.Ne && x.Sym is not null && y.Sym is not null
                                ? (i.Op == Opcode.Eq) == (x.Sym == y.Sym && x.Value == y.Value) : null;
                        else one = i.Op switch
                        {
                            Opcode.Eq => x.Value == y.Value, Opcode.Ne => x.Value != y.Value,
                            Opcode.LtS => x.Value < y.Value, Opcode.LeS => x.Value <= y.Value,
                            Opcode.GtS => x.Value > y.Value, Opcode.GeS => x.Value >= y.Value,
                            _ => null,
                        };
                        if (one is null || answer is not null && answer != one) { answer = null; goto next; }
                        answer = one;
                    }
                next:
                if (answer is not bool known) continue;
                b.Instrs[k] = new Instr { Op = Opcode.Copy, Dest = i.Dest, Line = i.Line, Operands = { new ImmOperand(known ? 1 : 0, i.Dest.Type) } };
                folded = true;
            }
        return folded;

        // A class of another unit as this one knows it (Lowering.ShadowDescriptor):
        // no name, only some of its methods.
        bool Shadow(string name, DataItem item)
            => name.StartsWith("t_", StringComparison.Ordinal) && !item.Relocs.Any(rel => rel.Offset == DescriptorLayout.HeaderWordOffset(DescriptorLayout.Name));
    }

    /// <summary>
    /// A TYPE TEST OF A PARAMETER ITS DECLARED CLASS ANSWERS (Function.ParamClasses).
    /// A parameter declared as class C holds null or an object of C or of a
    /// class derived from it, stamped with that class's descriptor; every such
    /// descriptor's depth is at least C's, and its display lists C's
    /// ancestors and C itself first, as C's does. So, where the test reads
    /// them (Lowering.TypeTest, ArrayTest) -- after its null check, so the
    /// object is there: a depth compared with C's or less is deep enough; a
    /// display entry at C's depth or less is the one C's display holds; and
    /// the vtable compared with one of a type not derived from C (an array's,
    /// another branch's) is not it. `source is T[]` and `source is List<T>`
    /// asked by Where of a List the caller handed in are answered, and the
    /// general walk they guard -- an enumerator through an interface, which
    /// keeps the List for all the analysis knows -- goes with it, so the
    /// parameter is proved kept by nothing and the caller frees its List.
    /// A test of a class below C reads what only the object says, and is
    /// left; one of C itself or above it is answered.
    /// </summary>
    private static bool FoldParamClassTests(Function f, Dictionary<string, DataItem> items,
        Func<string, Function?>? callees, Dictionary<(string, int), bool>? guards, bool guardsFixed)
    {
        if (f.ParamClasses is not { Count: > 0 } classes) return false;
        int word = IrTypes.Word.Bytes();
        // Where the words the type tests read are, past a descriptor's start
        // (DescriptorLayout): its depth, its interface list's reference; the
        // display inline before its header, entry d at 4d.
        int depthAt = DescriptorLayout.HeaderWordOffset(Lower.Lowering.DescriptorDepthWord);
        int interfacesAt = DescriptorLayout.HeaderWordOffset(Lower.Lowering.DescriptorInterfacesWord);
        int deepAt = DescriptorLayout.HeaderWordOffset(Lower.Lowering.DescriptorDeepDisplayWord);
        Dictionary<VReg, Instr?> single = new();
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
                if (i.Dest is { } d) single[d] = single.ContainsKey(d) ? null : i;
        // Only a parameter nothing here writes: it holds what the caller passed.
        Dictionary<VReg, string[]> held = new();
        foreach (VReg p in f.Params)
            if (classes.TryGetValue(p, out string[]? chain) && !single.ContainsKey(p)) held[p] = chain;
        if (held.Count == 0) return false;
        bool folded = FoldCheckedNulls(f, held, single, callees, guards, guardsFixed);

        // What a register is, read from a parameter: the object itself, an
        // address `At` bytes into its descriptor, its display, its depth, or
        // the descriptor its display names at an index C's covers.
        (Kind Kind, VReg Param, string[] Chain, long At)? Read(Operand o, int depth)
        {
            if (depth > 12 || o is not RegOperand { Reg: var r }) return null;
            if (held.TryGetValue(r, out string[]? chain)) return (Kind.Object, r, chain, 0);
            if (!single.TryGetValue(r, out Instr? d) || d is null) return null;
            switch (d.Op)
            {
                case Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 when d.Operands.Count == 1 && d.Dest!.Type == IrTypes.Word:
                    return Read(d.Operands[0], depth + 1);
                case Opcode.Add or Opcode.Sub when d.Operands.Count == 2 && d.Operands[1] is ImmOperand plus:
                    return Read(d.Operands[0], depth + 1) is { Kind: Kind.Descriptor } inner
                        ? (Kind.Descriptor, inner.Param, inner.Chain, d.Op == Opcode.Add ? inner.At + plus.Value : inner.At - plus.Value) : null;
                case Opcode.Load when d.Operands.Count == 1:
                {
                    if (Read(d.Operands[0], depth + 1) is not { } from) return null;
                    if (from.Kind == Kind.Object && d.Offset == 0 && d.Size == word)
                        return (Kind.Descriptor, from.Param, from.Chain, Target.Current.DescriptorBytes);
                    if (from.Kind == Kind.Descriptor && from.At + d.Offset == depthAt && d.Size == 4)
                        return (Kind.Depth, from.Param, from.Chain, 0);
                    return null;
                }
                // A METADATA REFERENCE read from the descriptor (Opcode.LoadRef):
                // its interface list, or an inline display entry the class's
                // chain covers.
                case Opcode.LoadRef when d.Operands.Count == 1:
                {
                    if (Read(d.Operands[0], depth + 1) is not { Kind: Kind.Descriptor } from) return null;
                    long at = from.At + d.Offset;
                    if (at == interfacesAt) return (Kind.Interfaces, from.Param, from.Chain, 0);
                    if (d.RefField == DescriptorLayout.FieldKind.Identity && at >= 0 && at < DescriptorLayout.InlineDisplay * DescriptorLayout.WordBytes
                        && at % DescriptorLayout.WordBytes == 0 && at / DescriptorLayout.WordBytes < from.Chain.Length)
                        return (Kind.Named, from.Param, from.Chain, at / DescriptorLayout.WordBytes);
                    return null;
                }
                default:
                    return null;
            }
        }
        SymOperand? Symbol(Operand o, int depth)
        {
            if (o is SymOperand s) return s;
            if (depth > 8 || o is not RegOperand { Reg: var r } || !single.TryGetValue(r, out Instr? d) || d is not { Op: Opcode.Copy }) return null;
            return Symbol(d.Operands[0], depth + 1);
        }
        long? Number(Operand o, int depth)
        {
            if (o is ImmOperand imm) return imm.Value;
            if (depth > 8 || o is not RegOperand { Reg: var r } || !single.TryGetValue(r, out Instr? d) || d is not { Op: Opcode.Copy }) return null;
            return Number(d.Operands[0], depth + 1);
        }
        // Whether a descriptor is of a type derived from the class (or the
        // class), as the unit's own copy of it says: its depth, and its
        // display at the class's depth. Null where the unit does not hold
        // it whole -- another unit's class as this one shadows it has no
        // display -- and so cannot say.
        bool? Below(string name, string[] chain)
        {
            if (name == chain[^1]) return true;
            if (!items.TryGetValue(name, out DataItem? item) || depthAt + 4 > item.Bytes.Length
                || item.Relocs.Any(rel => rel.Offset < depthAt + 4 && rel.Offset + word > depthAt)) return null;
            int depthOf = BitConverter.ToInt32(item.Bytes, depthAt);
            if (depthOf < chain.Length - 1) return false;
            // Its display at the class's depth: inline, or in its deep display.
            int index = chain.Length - 1;
            if (index < DescriptorLayout.InlineDisplay)
                return item.Relocs.Find(rel => rel.Offset == DescriptorLayout.DisplayEntryOffset(index) && rel.Field == DataField.Identity) is { Symbol: { } inline, Addend: 0 } ? inline == chain[^1] : null;
            if (item.Relocs.Find(rel => rel.Offset == deepAt) is not { Symbol: { } deep, Addend: 0 } || !items.TryGetValue(deep, out DataItem? table)) return null;
            return table.Relocs.Find(rel => rel.Offset == DescriptorLayout.DeepEntriesAt + (index - DescriptorLayout.InlineDisplay) * DescriptorLayout.WordBytes)
                is { Symbol: { } at, Addend: 0 } ? at == chain[^1] : null;
        }

        foreach (Block b in f.Blocks)
            for (int k = 0; k < b.Instrs.Count; k++)
            {
                Instr i = b.Instrs[k];
                if (!IrInfo.IsIntCompare(i.Op) || i.Dest is null || i.Operands.Count != 2) continue;
                if (Read(i.Operands[0], 0) is not { } x) continue;
                bool? answer = null;
                switch (x.Kind)
                {
                    // Deep enough for C or above it: every object here is.
                    case Kind.Depth when Number(i.Operands[1], 0) is long want && want <= x.Chain.Length - 1:
                        answer = i.Op switch
                        {
                            Opcode.GeS => true, Opcode.LtS => false,
                            Opcode.GtS when want < x.Chain.Length - 1 => true, Opcode.LeS when want < x.Chain.Length - 1 => false,
                            _ => null,
                        };
                        break;
                    // An ancestor's place in the display: the same descriptor in each.
                    case Kind.Named when i.Op is Opcode.Eq or Opcode.Ne && Symbol(i.Operands[1], 0) is { } named
                        && !named.Name.Contains(Monomorphiser.CanonName, StringComparison.Ordinal):
                        answer = (i.Op == Opcode.Eq) == (named.Name == x.Chain[x.At] && named.Offset == 0);
                        break;
                    // The descriptor itself, compared with one exact type's: never
                    // one that is not C or derived from it.
                    // Never a canonical copy's: what shared code makes may be
                    // stamped with one whatever it is (Lowering.ParamClass).
                    case Kind.Descriptor when i.Op is Opcode.Eq or Opcode.Ne && Symbol(i.Operands[1], 0) is { } exact
                        && !exact.Name.Contains(Monomorphiser.CanonName, StringComparison.Ordinal)
                        && exact.Offset == x.At && Below(exact.Name, x.Chain) == false:
                        answer = i.Op == Opcode.Ne;
                        break;
                }
                if (answer is not bool known) continue;
                b.Instrs[k] = new Instr { Op = Opcode.Copy, Dest = i.Dest, Line = i.Line, Operands = { new ImmOperand(known ? 1 : 0, i.Dest.Type) } };
                folded = true;
            }

        // THE INTERFACE SCAN (Lowering's TypeTest of an interface): a block
        // that reads the parameter's descriptor's interface list (word 4, a
        // metadata reference) and branches on it -- null, none -- into the
        // counted loop that decodes each entry and compares it with the
        // interface wanted, equal is yes. Where the parameter's class lists
        // that interface (Function.ParamInterfaces), every object it can hold
        // does, and the scan is its yes from the start. Only ever yes: a
        // class derived from it may list more.
        if (f.ParamInterfaces is { Count: > 0 } faces)
            foreach (Block pre in f.Blocks)
            {
                if (pre.Terminator is not { Op: Opcode.Branch, Operands: [RegOperand { Reg: var list }] } branch) continue;
                if (Read(RegOperand.Of(list), 0) is not { Kind: Kind.Interfaces } of || !faces.TryGetValue(of.Param, out HashSet<string>? listed)) continue;
                // THIS SCAN'S OWN VALUES: what is computed from its list --
                // the cursor, each entry read and decoded (Lowering's counted
                // scan, DecodeRef). The compare it ends in tests one of them
                // against the interface wanted; any other compare is not its.
                HashSet<VReg> fromList = new() { list };
                for (bool grew = true; grew;)
                {
                    grew = false;
                    foreach (Block b in f.Blocks)
                        foreach (Instr i in b.Instrs)
                            if (i.Dest is { } d && !fromList.Contains(d) && i.Op is Opcode.Copy or Opcode.Add or Opcode.Sub or Opcode.Load or Opcode.Phi or Opcode.SExt32 or Opcode.ZExt32 or Opcode.Trunc64
                                && i.Operands.Any(o => o is RegOperand { Reg: var r } && fromList.Contains(r)))
                            {
                                fromList.Add(d);
                                grew = true;
                            }
                }
                // The compare with the interface wanted, a few blocks on: past
                // the count, the loop's test, the entry's decode -- never past
                // another scan's start (a block that branches on an interface
                // list), whose compare is that scan's.
                (Block Yes, SymOperand Wanted)? found = null;
                HashSet<Block> seen = new(ReferenceEqualityComparer.Instance);
                Queue<(Block Block, int Hops)> work = new();
                foreach (Block t in branch.Targets) work.Enqueue((t, 0));
                while (work.Count > 0 && found is null)
                {
                    (Block at, int hops) = work.Dequeue();
                    if (hops > 6 || !seen.Add(at)) continue;
                    if (!ReferenceEquals(at, pre) && at.Terminator is { Op: Opcode.Branch, Operands: [RegOperand { Reg: var other }] }
                        && Read(RegOperand.Of(other), 0) is { Kind: Kind.Interfaces }) continue;
                    for (int n = 0; n + 1 < at.Instrs.Count; n++)
                        if (at.Instrs[n] is { Op: Opcode.Eq, Operands: [var left, var right], Dest: { } hit }
                            && at.Instrs[n + 1] is { Op: Opcode.Branch, Targets: [Block yes, _], Operands: [RegOperand { Reg: var taken }] } && ReferenceEquals(taken, hit)
                            && (Symbol(right, 0) is { Offset: 0 } r0 && left is RegOperand { Reg: var lv } && fromList.Contains(lv) ? r0
                                : Symbol(left, 0) is { Offset: 0 } l0 && right is RegOperand { Reg: var rv } && fromList.Contains(rv) ? l0 : null) is { } wanted)
                        {
                            found = (yes, wanted);
                            break;
                        }
                    if (at.Terminator is { } next) foreach (Block t in next.Targets) work.Enqueue((t, hops + 1));
                }
                if (found is not { } scan || !listed.Contains(scan.Wanted.Name)) continue;
                // An edge into yes it did not have: only where yes takes no
                // phi, which would want a value from here.
                if (scan.Yes.Instrs.Any(i => i.Op == Opcode.Phi)) continue;
                foreach (Block t in branch.Targets) Phi.RemoveIncoming(t, pre);
                pre.Instrs[^1] = new Instr { Op = Opcode.Jump, InitialTargets = new[] { scan.Yes }, Line = branch.Line };
                folded = true;
            }
        return folded;
    }

    private enum Kind { Object, Descriptor, Depth, Named, Interfaces }

    /// <summary>
    /// A NULL TEST OF A PARAMETER AFTER A CALL THAT WOULD NOT HAVE RETURNED
    /// HAD IT BEEN NULL, made a jump to its other side: LINQ's argument check
    /// (Enumerable.NotNull) throws on a null source, and the null test the
    /// inlined `source is List<T> list` makes after it then has one answer.
    /// Left, its null side went on to Where's general walk, handed the same
    /// source -- a path no call can take, which kept every caller's List
    /// alive for all the analysis knew. A test in the call's block after it,
    /// or in a block only the call's block leads into (dominated by it).
    ///
    /// AND THE SAME CHECK INLINED: a test of the parameter whose null side
    /// never comes back -- it ends in Unreachable, as a throw moved out of
    /// its function (ThrowOutline) leaves its call, or in Unwind, a throw to
    /// a handler (a landing pad is a root of the Cfg, dominated by nothing)
    /// -- and whose not-null side is entered from the test's block alone
    /// (its only predecessor, and no root). THAT RULE IS THE PROOF: every
    /// block the not-null side dominates is reached only past the test, with
    /// the parameter (written nowhere) not null, whatever the other side
    /// does; the null side's ending only picks out the throw's shape. Once
    /// NotNull's throw went out of it, NotNull was small enough
    /// to inline into Where, and its call -- the only guard this looked for --
    /// was gone: Where's general walk came back on the null side of `source
    /// is List<T>`, and every LINQ walk of a caller's List kept it (1311).
    /// </summary>
    private static bool FoldCheckedNulls(Function f, Dictionary<VReg, string[]> held, Dictionary<VReg, Instr?> single,
        Func<string, Function?>? callees, Dictionary<(string, int), bool>? guards, bool guardsFixed)
    {
        // The parameter a register is, through copies.
        VReg? ParamOf(Operand o)
        {
            for (int depth = 0; depth < 8; depth++)
            {
                if (o is not RegOperand { Reg: var r }) return null;
                if (held.ContainsKey(r)) return r;
                if (!single.TryGetValue(r, out Instr? d) || d is not { Op: Opcode.Copy, Operands.Count: 1 }) return null;
                o = d.Operands[0];
            }
            return null;
        }
        List<(Block Block, VReg Param)>? checks = null;
        // The guard calls, where the callees' bodies are at hand to judge.
        if (callees is not null && guards is not null)
        {
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                    if (i.Op == Opcode.Call && i.Callee is { } name)
                        for (int k = 0; k < i.Operands.Count; k++)
                            if (ParamOf(i.Operands[k]) is { } p && ReturnsOnlyIfNotNull(name, k, callees, guards, guardsFixed))
                                (checks ??= new()).Add((b, p));
        }
        // The graph made only for a function that has a check: most have none,
        // and a kernel builds a hundred thousand of them (Cfg).
        Cfg? cfg = null;
        // The inlined check: a branch on the parameter (or its compare with
        // null) whose null side ends without coming back.
        foreach (Block b in f.Blocks)
        {
            if (b.Terminator is not { Op: Opcode.Branch, Targets.Count: 2, Operands: [RegOperand { Reg: var tested }] } guard
                || guard.Targets[0] == guard.Targets[1]) continue;
            (VReg? p, Block? notNullSide) = (ParamOf(RegOperand.Of(tested)), guard.Targets[0]);
            if (p is null && single.TryGetValue(tested, out Instr? compare) && compare is { Op: Opcode.Eq or Opcode.Ne, Operands: [var operand, ImmOperand { Value: 0 }] })
                (p, notNullSide) = (ParamOf(operand), compare.Op == Opcode.Eq ? guard.Targets[1] : guard.Targets[0]);
            if (p is null) continue;
            Block nullSide = ReferenceEquals(guard.Targets[0], notNullSide) ? guard.Targets[1] : guard.Targets[0];
            if (nullSide.Terminator?.Op is not (Opcode.Unreachable or Opcode.Unwind)) continue;
            // Entered past the test alone, or a way round it (a loop's
            // header, a join a handler reaches) could bring the parameter in
            // null: as ReturnsOnlyIfNotNull asks of a guard's own side.
            cfg ??= new Cfg(f);
            if (ReferenceEquals(notNullSide, b) || cfg.IsRoot(notNullSide)
                || cfg.Preds(notNullSide) is not { Count: 1 } preds || !ReferenceEquals(preds[0], b)) continue;
            (checks ??= new()).Add((notNullSide, p));
        }
        if (checks is null) return false;
        cfg ??= new Cfg(f);
        bool folded = false;
        foreach (Block b in f.Blocks)
        {
            if (b.Terminator is not { Op: Opcode.Branch, Targets.Count: 2, Operands: [RegOperand { Reg: var c }] } branch
                || branch.Targets[0] == branch.Targets[1]) continue;
            (VReg? p, Block? notNull) = (ParamOf(RegOperand.Of(c)), branch.Targets[0]);
            if (p is null && single.TryGetValue(c, out Instr? test) && test is { Op: Opcode.Eq or Opcode.Ne, Operands: [var tested, ImmOperand { Value: 0 }] })
                (p, notNull) = (ParamOf(tested), test.Op == Opcode.Eq ? branch.Targets[1] : branch.Targets[0]);
            if (p is null) continue;
            // The call before the branch, in its block or one it is reached through.
            bool after = false;
            foreach ((Block at, VReg checkedParam) in checks)
                if (ReferenceEquals(checkedParam, p) && (ReferenceEquals(at, b) || cfg.Dominates(at, b))) { after = true; break; }
            if (!after) continue;
            // The edge to the null side gone, and with it what its phis took from here.
            Block nullSide = ReferenceEquals(branch.Targets[0], notNull) ? branch.Targets[1] : branch.Targets[0];
            Phi.RemoveIncoming(nullSide, b);
            b.Instrs[^1] = new Instr { Op = Opcode.Jump, InitialTargets = new[] { notNull }, Line = branch.Line };
            folded = true;
        }
        return folded;
    }

    /// <summary>
    /// Whether a function returns only when its argument at `k` is not null:
    /// the parameter written nowhere in it, and every return it makes in a
    /// block entered only from the side of a test of that parameter on which
    /// it is not null. An exception's landing pad is a way in of its own, so
    /// a return after a catch is not one of them.
    /// </summary>
    private static bool ReturnsOnlyIfNotNull(string name, int k, Func<string, Function?> callees, Dictionary<(string, int), bool> guards, bool guardsFixed)
    {
        if (guards.TryGetValue((name, k), out bool known)) return known;
        // Worked out beforehand, or not at all: another worker may be
        // rewriting the callee (UseGuards).
        if (guardsFixed) return false;
        guards[(name, k)] = false;
        if (callees(name) is not { } g || k >= g.Params.Count || g.Async is not null) return false;
        VReg p = g.Params[k];
        Dictionary<VReg, Instr?> defs = new();
        foreach (Block b in g.Blocks)
            foreach (Instr i in b.Instrs)
                if (i.Dest is { } d) defs[d] = defs.ContainsKey(d) ? null : i;
        if (defs.ContainsKey(p)) return false;
        Cfg cfg = new(g);
        List<Block> notNull = new();
        foreach (Block b in g.Blocks)
        {
            if (b.Terminator is not { Op: Opcode.Branch, Targets.Count: 2, Operands: [RegOperand { Reg: var c }] } branch
                || branch.Targets[0] == branch.Targets[1]) continue;
            Block? side = ReferenceEquals(c, p) ? branch.Targets[0]
                : defs.GetValueOrDefault(c) is { Op: Opcode.Eq or Opcode.Ne, Operands: [RegOperand { Reg: var tested }, ImmOperand { Value: 0 }] } test && ReferenceEquals(tested, p)
                    ? (test.Op == Opcode.Eq ? branch.Targets[1] : branch.Targets[0]) : null;
            if (side is null || ReferenceEquals(side, b) || cfg.IsRoot(side) || cfg.Preds(side) is not { Count: 1 } preds || !ReferenceEquals(preds[0], b)) continue;
            notNull.Add(side);
        }
        if (notNull.Count == 0) return false;
        bool returns = false;
        foreach (Block b in cfg.ReversePostorder)
        {
            if (b.Terminator?.Op != Opcode.Ret) continue;
            returns = true;
            bool guarded = false;
            foreach (Block side in notNull)
                if (cfg.Dominates(side, b)) { guarded = true; break; }
            if (!guarded) return false;
        }
        return guards[(name, k)] = returns;
    }

    // What a direct call made of `i` keeps of its Field: a struct made for
    // it alone (Instr.FreshStruct). Escape reads a delegate's Invoke mark on
    // any call, and a direct one is not through a slot.
    private static string? Fresh(Instr i) => i.Field == Instr.FreshStruct ? Instr.FreshStruct : null;

    // The backend's own names write no field -- except the store sequences
    // (CardMarks.FuseStores), each of which IS a field's store: a fresh
    // object's field forwarded past one read the value stored before it --
    // the empty array a constructor put there, under the one an initialiser
    // stored after, and SystemArt.Icon indexed past its end.
    private static bool KeepsFields(string? callee) =>
        callee is not null && (Escape.IsAllocator(callee) || Escape.NeverWritesFields(callee) || Escape.IsCollectorNote(callee)
            || callee == "m_Runtime_InvalidCastTo_2_V$Any_V$String_r$V$Void" || callee == "m_Runtime_InvalidCastOfType_2_V$Type_V$String_r$V$Void"
            || callee.StartsWith("__x86.i.", StringComparison.Ordinal) && !StoreSequence(callee));

    private static bool StoreSequence(string callee) =>
        callee is CardMarks.RefStore or CardMarks.CardStore
            || callee == Corsac.Lang.X86.MachineIntrinsics.RefExchange || callee == Corsac.Lang.X86.MachineIntrinsics.RefCompareExchange
            // A long compare-exchanged writes the eight bytes it was given,
            // which may be a field's (Interlocked on a long field).
            || callee == Corsac.Lang.X86.MachineIntrinsics.Cas64
            // The streaming stores write a block's 64 bytes.
            || callee == Corsac.Lang.X86.MachineIntrinsics.StreamCopy64 || callee == Corsac.Lang.X86.MachineIntrinsics.StreamFill64
            // An asm block may write any memory, through any address it is given.
            || callee.StartsWith(Corsac.Lang.X86.MachineIntrinsics.Asm, StringComparison.Ordinal);

    private static readonly string? Trace = Switches.TraceForward;

    private static void ForwardFreshFields(Function f, Defs defs, Func<Operand, Instr?> made)
    {
        int word = IrTypes.Word.Bytes();
        // Every register derived from each fresh object, with its offset into
        // it; -1 for an address into it at an offset not known.
        Dictionary<Instr, Dictionary<VReg, long>> objects = new(ReferenceEqualityComparer.Instance);
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
                if (i.Op == Opcode.Call && Escape.IsAllocator(i.Callee) && i.Dest is not null)
                    objects[i] = new() { [i.Dest] = 0 };
        if (objects.Count == 0) return;
        // WHICH OBJECT EACH REGISTER IS DERIVED FROM, in one table: a
        // register defined once is derived from its one source, so from one
        // object at most. Asked of every object for every instruction, this
        // was instructions times allocations on each round.
        Dictionary<VReg, (Instr Object, long At)> sourceOf = new();
        foreach ((Instr alloc, Dictionary<VReg, long> first) in objects) sourceOf[alloc.Dest!] = (alloc, 0);
        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                {
                    // A register with two definitions holds something else at
                    // times: it is not followed, and a copy into it counts as a
                    // write where it happens (below), since what is stored
                    // through it later is not known to be another object.
                    if (i.Dest is null || i.Operands.Count == 0 || i.Operands[0] is not RegOperand r || !defs.IsSingle(i.Dest)) continue;
                    if (!sourceOf.TryGetValue(r.Reg, out (Instr Object, long At) source)) continue;
                    Dictionary<VReg, long> d = objects[source.Object];
                    if (d.ContainsKey(i.Dest)) continue;
                    long at = source.At;
                    long? to = i.Op switch
                    {
                        Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 => at,
                        Opcode.Add when i.Operands[1] is ImmOperand k && at >= 0 => at + k.Value,
                        Opcode.Add => -1,
                        _ => null,
                    };
                    if (to is long t) { d[i.Dest] = t; sourceOf.TryAdd(i.Dest, (source.Object, t)); grew = true; }
                }
        }

        Cfg? cfg = null;
        Cfg G() => cfg ??= PipelineAnalyses.CfgOf(f);
        // WHAT EACH OBJECT'S REGISTERS TOUCH, indexed once: the registers that
        // may hold it among other things (aliases), their writes, and the
        // instructions that mention one of its registers, in order. Each
        // object walked the whole function for each of these -- instructions
        // times allocations, on every run -- and counted an alias's writes by
        // walking it again. Made again after a load is forwarded: what the
        // next object sees is the function as it now is.
        Dictionary<VReg, List<Instr>> aliasOwners = new();
        Dictionary<Instr, HashSet<VReg>> aliasesOf = new(ReferenceEqualityComparer.Instance);
        Dictionary<VReg, List<Instr>> writesOf = new();
        Dictionary<Instr, List<(Block B, int I)>> touchedBy = new(ReferenceEqualityComparer.Instance);
        Dictionary<Instr, (Block B, int I)> madeAt = new(ReferenceEqualityComparer.Instance);
        foreach (Block b in f.Blocks)
            for (int k = 0; k < b.Instrs.Count; k++)
                if (objects.ContainsKey(b.Instrs[k])) madeAt[b.Instrs[k]] = (b, k);
        void Index()
        {
            aliasOwners.Clear(); aliasesOf.Clear(); writesOf.Clear(); touchedBy.Clear();
            foreach (Instr o in objects.Keys) { aliasesOf[o] = new HashSet<VReg>(); touchedBy[o] = new List<(Block B, int I)>(); }
            bool more = true;
            while (more)
            {
                more = false;
                foreach (Block b in f.Blocks)
                    foreach (Instr i in b.Instrs)
                    {
                        if (i.Dest is null || i.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 or Opcode.Add)
                            || i.Operands[0] is not RegOperand from) continue;
                        if (sourceOf.TryGetValue(from.Reg, out (Instr Object, long At) direct))
                            more |= AliasTo(i.Dest, direct.Object);
                        if (aliasOwners.TryGetValue(from.Reg, out List<Instr>? owners))
                            for (int n = 0; n < owners.Count; n++) more |= AliasTo(i.Dest, owners[n]);
                    }
            }
            foreach (Block b in f.Blocks)
                for (int k = 0; k < b.Instrs.Count; k++)
                {
                    Instr i = b.Instrs[k];
                    if (i.Dest is not null && aliasOwners.ContainsKey(i.Dest))
                    {
                        if (!writesOf.TryGetValue(i.Dest, out List<Instr>? list)) writesOf[i.Dest] = list = new();
                        list.Add(i);
                    }
                    Instr? last = null;
                    foreach (Operand op in i.Operands)
                    {
                        if (op is not RegOperand r) continue;
                        if (sourceOf.TryGetValue(r.Reg, out (Instr Object, long At) direct) && !ReferenceEquals(direct.Object, last))
                            Touch(direct.Object, b, k, ref last);
                        if (aliasOwners.TryGetValue(r.Reg, out List<Instr>? owners))
                            foreach (Instr owner in owners) Touch(owner, b, k, ref last);
                    }
                }
        }
        bool AliasTo(VReg r, Instr owner)
        {
            if (objects[owner].ContainsKey(r) || !aliasesOf[owner].Add(r)) return false;
            if (!aliasOwners.TryGetValue(r, out List<Instr>? list)) aliasOwners[r] = list = new List<Instr>(1);
            list.Add(owner);
            return true;
        }
        void Touch(Instr owner, Block b, int k, ref Instr? last)
        {
            List<(Block B, int I)> at = touchedBy[owner];
            if (at.Count > 0 && ReferenceEquals(at[^1].B, b) && at[^1].I == k) return;
            at.Add((b, k));
            last = owner;
        }
        Index();
        bool forwarded = false;
        foreach ((Instr alloc, Dictionary<VReg, long> derived) in objects)
        {
            if (forwarded) { Index(); forwarded = false; }
            // Registers that may hold the object among other things (a copy
            // into a register with two definitions), and their copies: a
            // store or a call through one may write it.
            HashSet<VReg> aliases = aliasesOf[alloc];
            // A register given only null and this object (a foreach's enumerator,
            // zeroed first): a load through it reads this object -- through
            // null it would not return -- though a store through it is still
            // a write where it happens, as for any alias.
            // UNLESS IT IS CARRIED PAST THE MAKING: read after the allocation
            // before anything writes it again, round a loop that makes the
            // object anew, it holds the one an earlier lap made (`prev = b`
            // at the end of the lap, `prev.V` read in the next), whose words
            // this lap's stores never wrote. Of that one only the vtable is
            // known: the same for every object the one allocation makes.
            HashSet<VReg> nullOrThis = new(), carried = new();
            foreach (VReg a in aliases)
            {
                if (defs.IsSingle(a) || !writesOf.TryGetValue(a, out List<Instr>? ws)) continue;
                if (ws.All(w => w.Op == Opcode.Copy && (w.Operands[0] is ImmOperand { Value: 0 }
                        || w.Operands[0] is RegOperand { Reg: var from } && derived.TryGetValue(from, out long o) && o == 0)))
                {
                    nullOrThis.Add(a);
                    if (ReadBeforeWritten(G(), a, madeAt[alloc].B, madeAt[alloc].I)) carried.Add(a);
                }
                else if (Trace is { } tt && f.Name.Contains(tt, StringComparison.Ordinal))
                    Console.Error.WriteLine($"forward {f.Name} alias {a}: writes {ws.Count}: {string.Join("; ", ws.Select(w => w.ToString()))}");
            }
            List<(Block B, int I, long At, int Size, Operand Value)> stores = new();
            List<(Block B, int I)> writers = new();
            foreach ((Block b, int k) in touchedBy[alloc])
                {
                    Instr i = b.Instrs[k];
                    if (ReferenceEquals(i, alloc)) continue;
                    bool uses = false, viaAlias = false;
                    foreach (Operand o in i.Operands)
                    {
                        if (o is not RegOperand r) continue;
                        if (derived.ContainsKey(r.Reg)) uses = true;
                        else if (aliases.Contains(r.Reg)) viaAlias = true;
                    }
                    if (viaAlias && !uses)
                    {
                        // Through an alias: only what can write memory counts.
                        if (i.Op is Opcode.Store or Opcode.MemCopy or Opcode.MemSet or Opcode.CallIndirect
                            || i.Op == Opcode.Call && !KeepsFields(i.Callee))
                            writers.Add((b, k));
                        continue;
                    }
                    if (!uses) continue;
                    switch (i.Op)
                    {
                        case Opcode.Store:
                            if (i.Operands.Count >= 2 && i.Operands[1] is RegOperand v && derived.ContainsKey(v.Reg)) { writers.Add((b, k)); break; }
                            if (i.Operands[0] is RegOperand bas && derived.TryGetValue(bas.Reg, out long at) && at >= 0)
                                stores.Add((b, k, at + i.Offset, i.Size, i.StoredValue));
                            else writers.Add((b, k));
                            break;
                        case Opcode.Load:
                        case Opcode.ArrayLength:
                        case Opcode.Branch:
                            break;
                        case Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 or Opcode.Add when i.Dest is not null
                            && (derived.ContainsKey(i.Dest) || aliases.Contains(i.Dest)):
                            break;
                        case Opcode.Call when KeepsFields(i.Callee):
                            break;
                        default:
                            if (IrInfo.IsIntCompare(i.Op)) break;
                            writers.Add((b, k));
                            break;
                    }
                }
            if (stores.Count == 0) continue;

            // Whether a write can be followed by the load on the SAME object:
            // a path from it to the load that does not go back through the
            // allocation. Round a loop that makes the object again, the
            // registers name the new one, and the write was to the old.
            (Block allocBlock, int allocAt) = madeAt[alloc];
            bool Reaches((Block B, int I) w, Block lb, int li)
            {
                if (ReferenceEquals(w.B, lb) && w.I < li && !(ReferenceEquals(lb, allocBlock) && w.I < allocAt && allocAt < li)) return true;
                if (ReferenceEquals(w.B, allocBlock) && w.I < allocAt) return false;
                HashSet<Block> seen = new(ReferenceEqualityComparer.Instance);
                Stack<Block> work = new(G().Succs(w.B));
                while (work.Count > 0)
                {
                    Block b = work.Pop();
                    if (!seen.Add(b)) continue;
                    if (ReferenceEquals(b, lb) && !(ReferenceEquals(b, allocBlock) && allocAt < li)) return true;
                    if (ReferenceEquals(b, allocBlock)) continue;
                    foreach (Block n in G().Succs(b)) work.Push(n);
                }
                return false;
            }

            (Block B, int I) FirstReaching(List<(Block B, int I)> from, Block lb, int li)
            {
                foreach (var w in from) if (Reaches(w, lb, li)) return w;
                return default;
            }

            foreach ((Block lb, int li) in touchedBy[alloc])
                {
                    Instr l = lb.Instrs[li];
                    if (l.Op != Opcode.Load || l.Dest is null || l.Dest.Type.IsFloat() || l.Operands[0] is not RegOperand lr) continue;
                    long lat;
                    bool earlier = false;
                    if (nullOrThis.Contains(lr.Reg)) { lat = 0; earlier = carried.Contains(lr.Reg); }
                    else if (!derived.TryGetValue(lr.Reg, out lat) || lat < 0) continue;
                    long at = lat + l.Offset;
                    bool trace = Trace is { } t && f.Name.Contains(t, StringComparison.Ordinal);
                    // Only the stores that can come before this load on the same
                    // object: one after it (the `state = 0` of the branch the
                    // test chooses) is no business of the load's.
                    // THE VTABLE, wherever it is read: the object's one store of
                    // word 0 is its making's, and a load through it anywhere --
                    // a finally's Dispose, which the graph shows no edge into --
                    // reads that.
                    if (at == 0 && l.Size == word)
                    {
                        int all = 0;
                        (Block B, int I, long At, int Size, Operand Value) only = default;
                        foreach (var st in stores)
                            if (st.At < word && 0 < st.At + st.Size && all++ == 0) only = st;
                        if (all == 1 && only.At == 0 && only.Value is SymOperand vt)
                        {
                            lb.Instrs[li] = new Instr { Op = Opcode.Copy, Dest = l.Dest, Line = l.Line, Operands = { new SymOperand(vt.Name, vt.Offset) } };
                            continue;
                        }
                    }
                    if (earlier) { if (trace) Console.Error.WriteLine($"forward {f.Name} {l}: {lr.Reg} may hold an earlier lap's"); continue; }
                    // Counted in a loop, to two: a lambda over `at` made a cell,
                    // an iterator and a list for every load in the function.
                    int touching = 0;
                    (Block B, int I, long At, int Size, Operand Value) s0 = default;
                    foreach (var st in stores)
                        if (st.At < at + l.Size && at < st.At + st.Size && Reaches((st.B, st.I), lb, li) && touching++ == 0)
                        {
                            s0 = st;
                        }
                        else if (touching > 1) break;
                    if (touching != 1) { if (trace) Console.Error.WriteLine($"forward {f.Name} {l}: {touching} stores"); continue; }
                    if (s0.At != at || s0.Size != l.Size || l.Size > word) continue;
                    bool first = ReferenceEquals(s0.B, lb) ? s0.I < li : G().Dominates(s0.B, lb);
                    if (!first)
                    { if (trace) Console.Error.WriteLine($"forward {f.Name} {l}: store not first"); continue; }
                    // The vtable word is the object's type, which nothing but its
                    // making writes: a call cannot change it, only a store could.
                    // Only where word 0 IS a vtable -- a symbol stored there: a
                    // captured variable's cell keeps its value in word 0, and
                    // the lambda writes it.
                    bool vtableWord = at == 0 && s0.Value is SymOperand;
                    if (!vtableWord && FirstReaching(writers, lb, li) is { B: not null } bad)
                    { if (trace) Console.Error.WriteLine($"forward {f.Name} {l}: writer {bad.B.Instrs[bad.I]}"); continue; }
                    Operand value = s0.Value switch
                    {
                        ImmOperand im => new ImmOperand(im.Value, l.Dest.Type),
                        SymOperand sy when l.Size == word => new SymOperand(sy.Name, sy.Offset),
                        RegOperand rv when defs.IsSingle(rv.Reg) && rv.Reg.Type == l.Dest.Type && l.Size == word => RegOperand.Of(rv.Reg),
                        _ => null!,
                    };
                    if (value is null) continue;
                    // A narrower load reads a narrower value: only an
                    // immediate is narrowed here, as the load would read it.
                    if (value is ImmOperand narrow && l.Size < 8)
                    {
                        long bits = l.Size == 4 ? (l.Signed ? (int)narrow.Value : (uint)narrow.Value)
                                  : l.Size == 2 ? (l.Signed ? (short)narrow.Value : (ushort)narrow.Value)
                                  : (l.Signed ? (sbyte)narrow.Value : (byte)narrow.Value);
                        value = new ImmOperand(bits, l.Dest.Type);
                    }
                    else if (l.Size < word) continue;
                    if (trace) Console.Error.WriteLine($"forward {f.Name} {l} in {lb.Label}: FORWARDED {value} from {s0.B.Instrs[s0.I]} in {s0.B.Label} alloc in {allocBlock.Label} writers [{string.Join("; ", writers.Select(w => w.B.Label + ":" + w.B.Instrs[w.I]))}]");
                    lb.Instrs[li] = new Instr { Op = Opcode.Copy, Dest = l.Dest, Line = l.Line, Operands = { value } };
                    forwarded = true;
                }
        }
    }

    // Whether `r` is read after the instruction at `at` before anything
    // writes it again, on some path of the graph: whether what it held
    // there is still wanted -- live just after that instruction.
    private static bool ReadBeforeWritten(Cfg cfg, VReg r, Block block, int at)
    {
        HashSet<Block> seen = new(ReferenceEqualityComparer.Instance);
        Stack<(Block B, int From)> work = new();
        work.Push((block, at + 1));
        while (work.Count > 0)
        {
            (Block b, int from) = work.Pop();
            bool written = false;
            for (int k = from; k < b.Instrs.Count && !written; k++)
            {
                Instr i = b.Instrs[k];
                foreach (Operand o in i.Operands)
                    if (o is RegOperand { Reg: var used } && ReferenceEquals(used, r)) return true;
                written = ReferenceEquals(i.Dest, r);
            }
            if (written) continue;
            foreach (Block n in cfg.Succs(b))
                if (seen.Add(n)) work.Push((n, 0));
        }
        return false;
    }

    /// <summary>
    /// A call through a vtable no object this function made can be the
    /// receiver of (Guarded): the mark, then the type the call dispatched
    /// on. Its receiver is one of those objects or null, so it never
    /// completes; the argument summary still names it by its slot
    /// (ArgumentSummary.RawSlot), which only adds what that slot's calls
    /// pass.
    /// </summary>
    public const string NoTarget = "\u0001no-target";

    /// <summary>Whether a call's dispatch type carries the mark (NoTarget).</summary>
    public static bool IsNoTarget(string? dispatch) => dispatch is not null && dispatch.StartsWith(NoTarget, StringComparison.Ordinal);

    /// <summary>The type a marked call dispatched on, or null where it said none; an unmarked one's own.</summary>
    public static string? Dispatched(string? dispatch) => IsNoTarget(dispatch) ? (dispatch!.Length > NoTarget.Length + 1 ? dispatch[(NoTarget.Length + 1)..] : null) : dispatch;

    private static string Marked(string? dispatch) => dispatch is null || IsNoTarget(dispatch) ? dispatch ?? NoTarget : NoTarget + ":" + dispatch;

    /// <summary>Lowering's DescFlags: the descriptor word a type's kind is in.</summary>
    private const int DescFlagsWord = 6;

    internal static Dictionary<string, DataItem> ReadOnlyItems(Module m)
    {
        Dictionary<string, DataItem> items = new(StringComparer.Ordinal);
        foreach (DataItem d in m.Data)
            if (d.ReadOnly && !d.Zero) items[d.Name] = d;
        foreach ((string name, DataItem shadow) in m.ShadowData) items.TryAdd(name, shadow);
        return items;
    }
}

/// <summary>
/// AFTER THE LATE INLINER, BEFORE THE LIFETIME RULES: what inlining a call
/// Devirtualize made direct exposed, folded. An iterator's inlined
/// GetEnumerator tests the state its constructor stored a few instructions
/// before: forwarded, the test is a constant, the branch that would make a
/// second iterator goes, and the enumerator is the one object the rules can
/// follow -- which a register holding either of two never was.
/// </summary>
public sealed class LateCleanup : IParallelModulePass
{
    public string Name => "late-cleanup";

    /// <summary>
    /// SPREAD OVER THE PIPELINE'S WORKERS, as the passes it runs are
    /// everywhere else (Pipeline.RunFunctions): each function's rounds read
    /// only the function and the unit's read-only data, so a function comes
    /// out the same whichever worker takes it and whatever runs beside it.
    /// One worker after another took every function of the unit, and at the
    /// link's run of the unit holding the runtime and the class library that
    /// was a second of fifteen passes a function with the machine idle.
    /// </summary>
    public int Workers { get; set; } = 1;

    public void Run(Module m)
    {
        Dictionary<string, DataItem> items = Devirtualize.ReadOnlyItems(m);
        IPass[] after = { new ConstantAndCopyPropagation(), new ConstantFold { AcrossFunction = true }, new BranchSimplify(), new DeadCodeElimination() };
        // THE ARGUMENT CHECKS, WORKED OUT BEFORE THE WORKERS START: what the
        // late inliner brought in -- `source is List<T>` of a parameter after
        // LINQ's NotNull -- is folded here or nowhere, and a guard read from
        // a callee another worker is rewriting is no answer (Devirtualize.UseGuards).
        // Without them the null side of that test stayed, and its general
        // walk kept every caller's List for all the lifetime rules knew (1311).
        Dictionary<(string, int), bool> guards = Devirtualize.PrecomputeGuards(m);
        FunctionWorkers.Run(m, Workers, (f, index) =>
        {
            // The function's graph and definitions kept from one walk to the
            // next while it has their shape, as in a pipeline (PipelineAnalyses).
            bool kept = PipelineAnalyses.Begin(f);
            try { Each(f); }
            finally { if (kept) PipelineAnalyses.End(); }
        });

        void Each(Function f)
        {
            // One of its own a function: it counts what it resolves.
            Devirtualize devirtualize = new();
            devirtualize.UseGuards(guards);
            // Twice round: a test folded to a constant is a register until it
            // is propagated into the branch that reads it, and the branch gone,
            // the enumerator is the one object, whose vtable can then be read.
            for (int round = 0; round < 3; round++)
            {
                devirtualize.Run(f, items);
                foreach (IPass p in after) p.Run(f);
            }
            if (Switches.DumpFunction == f.Name)
            {
                System.Text.StringBuilder text = new();
                f.Dump(text);
                Console.Error.WriteLine("== after late-cleanup " + f.Name + "\n" + text);
            }
        }
    }
}

/// <summary>
/// A closure's `$this` that its body never reads is not stored.
///
/// Every lambda written in an instance method is given the instance, used or
/// not, so that a lambda inside a lambda can reach it; a lambda that reads
/// only its own locals then carries `this` into whatever it is handed to --
/// a Select, a Where -- and `this` escapes there. The register allocator's
/// `s => index[s]` kept the whole Allocator, and every array it owns, from
/// being freed. A closure class is the unit's own, so every read of its
/// fields is in the unit: a `$this` field nothing loads is never needed, and
/// its stores go.
/// </summary>
public sealed class DeadClosureThis : IModulePass
{
    public string Name => "dead-closure-this";

    public int Removed { get; private set; }

    public void Run(Module m)
    {
        // The `$this` stores of closures, by field key, with the offset each writes.
        Dictionary<string, HashSet<long>> candidates = new(StringComparer.Ordinal);
        foreach (Function f in m.Functions)
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                    if (i.Op == Opcode.Store && i.Field is { } field && field.EndsWith("::$this", StringComparison.Ordinal)
                        && field.Contains("Lambda$", StringComparison.Ordinal))
                    {
                        if (!candidates.TryGetValue(field, out HashSet<long>? at)) candidates[field] = at = new();
                        at.Add(i.Offset);
                    }
        if (candidates.Count == 0) return;
        HashSet<string> dead = new(StringComparer.Ordinal);
        foreach ((string field, HashSet<long> offsets) in candidates)
        {
            if (offsets.Count != 1) continue;
            long at = offsets.First();
            // The closure's own methods, by their labels: only they are handed
            // the closure as `this`, and only through `this` is `$this` read --
            // by its Invoke, or to copy into a closure made inside it. None
            // found, it is kept: nothing is known.
            string prefix = "m_" + Decode(field[..field.IndexOf("::", StringComparison.Ordinal)]).Replace('.', '$') + "_";
            List<Function> methods = m.Functions.Where(f => f.Name.StartsWith(prefix, StringComparison.Ordinal) && f.Params.Count > 0).ToList();
            if (methods.Count == 0 || methods.Any(f => ReadsAt(f, at))) continue;
            dead.Add(field);
        }
        if (dead.Count == 0) return;
        foreach (Function f in m.Functions)
            foreach (Block b in f.Blocks)
                b.Instrs.RemoveAll(i =>
                {
                    bool gone = i.Op == Opcode.Store && i.Field is { } field && dead.Contains(field);
                    if (gone) Removed++;
                    return gone;
                });
    }

    /// <summary>Whether anything reads the word at `at` of the method's `this`, or reads it in a way not followed.</summary>
    private static bool ReadsAt(Function f, long at)
    {
        Dictionary<VReg, long> derived = new() { [f.Params[0]] = 0 };
        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach (Block b in f.Blocks)
                foreach (Instr i in b.Instrs)
                {
                    if (i.Dest is null || derived.ContainsKey(i.Dest) || i.Operands.Count == 0 || i.Operands[0] is not RegOperand r
                        || !derived.TryGetValue(r.Reg, out long o)) continue;
                    long? to = i.Op switch
                    {
                        Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32 => o,
                        Opcode.Add when i.Operands[1] is ImmOperand k && o >= 0 => o + k.Value,
                        Opcode.Add => -1,
                        _ => null,
                    };
                    if (to is long t) { derived[i.Dest] = t; grew = true; }
                }
        }
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
            {
                if (i.Op == Opcode.Load && i.Operands[0] is RegOperand r && derived.TryGetValue(r.Reg, out long o)
                    && (o < 0 || o + i.Offset <= at && at < o + i.Offset + i.Size))
                    return true;
                // Copied whole, or handed on: whatever reads it then is not seen.
                // A store's address is passed over by its position, not by
                // reference: one register stored through itself has one
                // operand object in both places (RegOperand.Of).
                if (i.Op is Opcode.MemCopy or Opcode.Call or Opcode.CallIndirect or Opcode.Store)
                    for (int k = i.Op == Opcode.Store ? 1 : 0; k < i.Operands.Count; k++)
                        if (i.Operands[k] is RegOperand q && derived.ContainsKey(q.Reg))
                            return true;
            }
        return false;
    }

    /// <summary>A type key back from Lowering.TypeKey's escaped form: `$` and four hex digits a character.</summary>
    private static string Decode(string escaped)
    {
        System.Text.StringBuilder sb = new();
        for (int k = 0; k < escaped.Length; k++)
        {
            if (escaped[k] == '$' && k + 4 < escaped.Length + 0 && k + 5 <= escaped.Length
                && int.TryParse(escaped.Substring(k + 1, 4), System.Globalization.NumberStyles.HexNumber, null, out int c))
            {
                sb.Append((char)c);
                k += 4;
            }
            else sb.Append(escaped[k]);
        }
        return sb.ToString();
    }
}
