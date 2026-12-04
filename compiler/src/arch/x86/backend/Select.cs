#nullable enable
using Corsac.Lang.Ir;

using Corsac.Lang.Calls;
using Corsac.Lang.Backends;

namespace Corsac.Lang.X86;

using Block = Corsac.Lang.Ir.Block;

/// <summary>
/// Instruction selection: one IR function into machine instructions over
/// virtual registers.
///
/// The output is in a form the allocator can work with directly: every
/// two-address instruction is preceded by a move into its destination (the
/// allocator coalesces the move away when it can), fixed-register
/// instructions read and write the physical registers by name, and I64
/// values are two virtual registers from here on. Floating-point values
/// never enter a virtual register at all: each lives in a frame slot and
/// every operation is fld / op / fstp, as the design says.
/// </summary>
internal sealed partial class Selector
{
    private readonly Function _f;
    private readonly MFunction _m;
    private readonly List<string> _errors;
    // BY THE REGISTER'S NUMBER, in arrays: a function's registers are
    // numbered from 0 (Function.NewReg), and a table of every one of them
    // keyed by its number was an entry, a bucket and a hash for what is a
    // slot. The largest function's tables are what selection holds at most.
    private readonly ByRegister<MReg> _lo;
    private readonly ByRegister<MReg> _hi;
    private readonly Dictionary<Block, MBlock> _heads = new();
    private readonly UseCounts _useCount;
    private readonly Dictionary<VReg, Instr?> _definitions = new();
    /// <summary>
    /// Every definition of a register defined more than once, or of a
    /// parameter, in instruction order. A register defined once has its one
    /// definition in _definitions and no list: most registers are, and a list
    /// each was an object for nearly every instruction selected.
    /// </summary>
    private readonly Dictionary<VReg, List<Instr>> _rangeDefinitions = new();
    private int _rangeVisits;
    private MBlock _cur = null!;
    private Block _sourceBlock = null!;
    private int _splits;
    private readonly bool _automaticPacked;
    /// <summary>Whether SSE may be selected anywhere in the function (MFunction.SseState): code whose thread owns its state (Lowering.OwnsFpuState), where --cpu has it.</summary>
    private readonly bool _packedSse;

    /// <summary>
    /// THE KEPT STATE SELECTION IS INSIDE (PackedRegions): 1 the x87's save,
    /// 2 FXSAVE's, which keeps SSE's too, 0 none. Hosted code may pack anywhere already (_automaticPacked); a
    /// freestanding function only between a block's save and its give-back,
    /// and what is selected there says so (MInstr.OwnsState). The blocks a
    /// selection is inside, innermost lowest, two bits each (PackedRegions):
    /// an inner block's give-back is back inside the outer one.
    /// </summary>
    private int _packedState;
    private int _packedNow => (_packedState & 3) is var now and not 0 ? now : _packedBase;

    /// <summary>
    /// The state a method's $inside copy runs inside (Function.InsideState),
    /// outside any block of its own: its caller's, saved by FXSAVE where
    /// --cpu has SSE (SettlePackedSaves: a call to such a copy), else the
    /// x87's. 0 for every other function.
    /// </summary>
    private readonly int _packedBase;

    /// <summary>Whether a packed group may be selected here: code whose thread owns its state (Lowering.OwnsFpuState), or inside a packed block.</summary>
    private bool PackedHere => _automaticPacked || _packedNow != 0;

    /// <summary>Whether SSE may be selected here: code whose thread owns its state, or inside a state FXSAVE kept.</summary>
    private bool SseHere => _packedSse || _packedNow == 2;

    private static readonly MReg Eax = MReg.Of(Gpr.Eax);
    private static readonly MReg Ecx = MReg.Of(Gpr.Ecx);
    private static readonly MReg Edx = MReg.Of(Gpr.Edx);
    private static readonly MReg Ebx = MReg.Of(Gpr.Ebx);
    private static readonly MReg Esi = MReg.Of(Gpr.Esi);
    private static readonly MReg Edi = MReg.Of(Gpr.Edi);
    private static readonly MReg Esp = MReg.Of(Gpr.Esp);
    private static readonly MReg Ebp = MReg.Of(Gpr.Ebp);

    /// <summary>
    /// i386 code for a shared object: what reaches the image's own data
    /// through the GOT register (the float pool, the store sequences' stubs
    /// read out of the GOT). Long mode reaches its data RIP-relative and
    /// leaves this unset; whether the barrier calls the runtime is
    /// _barrierCallsRuntime's, both modes.
    /// </summary>
    private bool _positionIndependent;

    /// <summary>
    /// THE IMAGE MOVES (a shared object, a position-independent program, a
    /// module): its jump tables hold their blocks' distances from the
    /// table's start (DescriptorLayout), never an address a loader writes.
    /// </summary>
    private bool _relativeTables;

    /// <summary>Whether the barrier's slow path calls the runtime rather than the object's stub (MachineIntrinsics.Barrier, CardMark): in a position-independent object, either mode.</summary>
    private bool _barrierCallsRuntime;

    /// <summary>
    /// Long mode's position-independent object, whose store sequences are
    /// another image's -- a kernel module's, its kernel's (X64Backend.RefStoreStub):
    /// each stub is called through its GOT slot, `call [rip + stub@GOTPCREL]`,
    /// one instruction that keeps every register. i386's reads the slot into
    /// a register first (_positionIndependent, MOp.CallKeepInd).
    /// </summary>
    private bool _sequencesThroughGot;

    /// <summary>A Windows image: the thread block is in a TLS slot of the TEB, not behind GS.</summary>
    private bool _windowsTls;

    /// <summary>The word holding that slot's number, which the Windows runtime fills from TlsAlloc.</summary>
    /// <summary>
    /// WINDOWS' TLS SLOTS, wherever the system keeps them: the offset in the
    /// thread's own block (FS) of the word to start from, and what to add to
    /// that word to reach the runtime's slot. NT keeps the slots in the TEB,
    /// so the word is the TEB's own address (0x18) and the offset 0xE10 + 4 *
    /// slot; Windows 9x keeps them in an array the thread block points to
    /// (0x2C) and the offset is 4 * slot. The runtime fills both as it takes
    /// its slot (Sys.SetThreadBlockSlot), and one sequence serves either.
    /// </summary>
    public const string TlsBaseSymbol = "__corsac_tls_base";
    public const string TlsOffsetSymbol = "__corsac_tls_offset";

    /// <summary>
    /// The runtime's copy and fill around the caches (Runtime.StreamCopy,
    /// StreamFill), where the image has them and this code is an operating
    /// system's guest (i386's borrow the x87's state, which only such code
    /// owns; long mode's borrow nothing and follow the same rule): a copy
    /// or fill of _streamBytes and over calls them -- behind a compare where
    /// its length is known only as it runs (StreamedOr). Null otherwise.
    /// </summary>
    private string? _streamCopy, _streamFill;

    /// <summary>
    /// The streaming length: three quarters of the last cache --cpu's
    /// processor keeps a thread's data in (X86Cpu.LastLevelCacheKb; glibc's
    /// per-thread rule): a block that long the cache would not keep anyway,
    /// so stored around it, it evicts nothing. A shorter one is read again
    /// soon, and stored around the cache it would be fetched back from
    /// memory; the inline REP MOVS is the copy for it. A processor with no
    /// cache of its own has nothing to stream around: never. (One whose
    /// --cpu has no MOVNTQ keeps the compare and the call: the image may run
    /// on one that has, and Runtime.StreamCopy asks the processor it runs
    /// on, copying the ordinary way where it has none.)
    /// </summary>
    private readonly int _streamBytes
        = Target.Current.X86Profile.LastLevelCacheKb is var kb and > 0 ? kb * 768 : int.MaxValue;

    private Selector(Function f, List<string> errors, bool automaticPacked, bool sse)
    {
        _f = f;
        _m = new MFunction(f) { AutomaticPacked = automaticPacked, SseState = sse };
        _packedSse = sse;
        _lo = new ByRegister<MReg>(f.RegCount);
        _hi = new ByRegister<MReg>(f.RegCount);
        _useCount = new UseCounts(f.RegCount);
        _errors = errors;
        _automaticPacked = automaticPacked;
        X86Cpu cpu = Target.Current.X86Profile;
        _packedBase = automaticPacked || !f.InsideState || cpu.Fpu == "none" ? 0 : cpu.Has(X86Feature.Sse) ? 2 : 1;
        // THE XMM CLASS (Select.Sse): floats where --cpu has SSE, doubles where
        // it has SSE2, in code that owns that state.
        _xmm32 = sse && cpu.Has(X86Feature.Sse);
        _xmm64 = _xmm32 && cpu.Has(X86Feature.Sse2);
        _m.XmmSpillWidth = _xmm64 ? 8 : 4;
        NoteDefinitions();
    }

    /// <summary>
    /// Each register's one definition, or every one of a register defined
    /// more than once (a parameter's unknown entry value among them): what
    /// the bounds on a value's bits are read from (UnsignedBits, ZeroHigh).
    /// Both modes' constructors ask.
    /// </summary>
    private void NoteDefinitions()
    {
        foreach (VReg parameter in _f.Params) _definitions[parameter] = null;
        foreach (Block b in _f.Blocks)
        foreach (Instr instruction in b.Instrs)
            if (instruction.Dest is { } dest)
            {
                if (!_definitions.TryGetValue(dest, out Instr? prior))
                {
                    _definitions[dest] = instruction;
                    continue;
                }
                _definitions[dest] = null;
                if (!_rangeDefinitions.TryGetValue(dest, out List<Instr>? definitions))
                {
                    _rangeDefinitions[dest] = definitions = new();
                    if (prior is not null) definitions.Add(prior);
                }
                definitions.Add(instruction);
            }
    }

    /// <summary>
    /// A PACKED OPERATION (Lowering.PackedIntrinsic, MachineIntrinsics.
    /// PackedOp and the rest): its operands taken from the packed registers
    /// that hold them, or loaded into one (PackedIn), the instruction on a
    /// register of its own, and the result kept there as its buffer's
    /// (PackedOut) for the next operation to take. Probed: the
    /// block's variant that holds it runs only where the processor has its
    /// features (Sys.PackedChoose).
    /// </summary>
    private void SelectPackedOp(string name, Instr i)
    {
        MInstr P(MOp op, params MOperand[] operands) => Emit(new MInstr(op, operands) { Probed = true });
        MImm N(int register) => Imm(register);
        Operand Address(int k) => i.Operands[k];
        string[] part = name[MachineIntrinsics.PackedOpPrefix.Length..].Split('.');
        switch (part[0])
        {
            case "mov":
            {
                int value = PackedIn(false, Address(1), 8);
                PackedOut(false, Address(0), 8, value, copy: true);
                break;
            }
            case "op":
            case "3d":
            {
                int a = PackedIn(false, Address(1), 8);
                (MOperand b, int pinned) = PackedSourceOf(false, Address(2), 8, a);
                int made = PackedResult(false, a, pinned);
                if (part[0] == "op") P(MOp.MmxOp, Imm(Convert.ToByte(part[1], 16)), b, N(made));
                else P(MOp.ThreeDNowOp, Imm(Convert.ToByte(part[1], 16)), b, N(made));
                PackedOut(false, Address(0), 8, made, copy: false);
                break;
            }
            case "shift":
            {
                int a = PackedIn(false, Address(1), 8);
                int made = PackedResult(false, a, -1);
                P(MOp.MmxShiftImm, Imm(Convert.ToByte(part[1], 16)), Imm(int.Parse(part[2])), Imm(int.Parse(part[3])), N(made));
                PackedOut(false, Address(0), 8, made, copy: false);
                break;
            }
            case "shuffle":
            {
                (MOperand a, int pinned) = PackedSourceOf(false, Address(1), 8, -1);
                int made = PackedFree(false, pinned, -1);
                P(MOp.MmxShuffleW, a, Imm(int.Parse(part[1])), N(made));
                PackedOut(false, Address(0), 8, made, copy: false);
                break;
            }
            case "extract":
            {
                int a = PackedIn(false, Address(0), 8);
                P(MOp.MmxExtractW, i.Dest is not null ? Lo(i.Dest) : Temp(), Imm(int.Parse(part[1])), N(a));
                break;
            }
            case "insert":
            {
                int a = PackedIn(false, Address(1), 8);
                int made = PackedResult(false, a, -1);
                P(MOp.MmxInsertW, R(i.Operands[2]), Imm(int.Parse(part[1])), N(made));
                PackedOut(false, Address(0), 8, made, copy: false);
                break;
            }
            case "storent":
            {
                int value = PackedIn(false, Address(1), 8);
                PackedStoredTo(Address(0), 8);
                P(MOp.MmxStoreNt, PackedAt(Address(0)), N(value));
                break;
            }
            case "fence":
                P(MOp.Sfence);
                return;
            // A CACHE LINE ASKED FOR AHEAD: no register touched, nothing
            // given up (MachineIntrinsics.PackedPrefetch).
            case "prefetch":
                P(part[1] switch { "nta" => MOp.PrefetchNta, "write" => MOp.PrefetchWrite, _ => MOp.PrefetchLine }, PackedAt(Address(0)));
                return;
            // MOVD: four bytes into a register of their own, the high four
            // zero -- a register holding any of them newer than memory
            // written back first -- and the result kept as its buffer's.
            case "ld32":
            {
                PackedLetGo(PackedPlaceOf(Address(1)), 4, replaced: false);
                int made = PackedFree(false, -1, -1);
                P(MOp.MmxLoadD, PackedAt(Address(1)), N(made));
                PackedOut(false, Address(0), 8, made, copy: false);
                break;
            }
            case "st32":
            {
                int value = PackedIn(false, Address(1), 8);
                PackedStoredTo(Address(0), 4);
                P(MOp.MmxStoreD, PackedAt(Address(0)), N(value));
                break;
            }
            // THE XMM REGISTERS' (SSE, SSE2). They are not the x87's, and
            // leave the MMX registers as they were.
            case "x":
            {
                int a = PackedIn(true, Address(1), 16);
                (MOperand b, int pinned) = PackedSourceOf(true, Address(2), 16, a);
                int made = PackedResult(true, a, pinned);
                P(MOp.XmmOpRR, Imm(Convert.ToByte(part[1], 16)), Imm(Convert.ToByte(part[2], 16)), N(made), b);
                PackedOut(true, Address(0), 16, made, copy: false);
                return;
            }
            case "xshift":
            {
                int a = PackedIn(true, Address(1), 16);
                int made = PackedResult(true, a, -1);
                P(MOp.XmmShiftImm, Imm(Convert.ToByte(part[1], 16)), Imm(int.Parse(part[2])), Imm(int.Parse(part[3])), N(made));
                PackedOut(true, Address(0), 16, made, copy: false);
                return;
            }
            case "xshuffle":
            {
                (MOperand a, int pinned) = PackedSourceOf(true, Address(1), 16, -1);
                int made = PackedFree(true, pinned, -1);
                P(MOp.XmmOpRR, Imm(Convert.ToByte(part[1], 16)), Imm(0x70), N(made), a, Imm(int.Parse(part[2])));
                PackedOut(true, Address(0), 16, made, copy: false);
                return;
            }
            case "xstorent":
            {
                int value = PackedIn(true, Address(1), 16);
                PackedStoredTo(Address(0), 16);
                P(MOp.XmmStoreNt, PackedAt(Address(0)), N(value));
                return;
            }
            case "xextract":
            {
                int a = PackedIn(true, Address(0), 16);
                P(MOp.XmmExtractW, i.Dest is not null ? Lo(i.Dest) : Temp(), Imm(int.Parse(part[1])), N(a));
                return;
            }
            case "xinsert":
            {
                int a = PackedIn(true, Address(1), 16);
                int made = PackedResult(true, a, -1);
                P(MOp.XmmInsertW, R(i.Operands[2]), Imm(int.Parse(part[1])), N(made));
                PackedOut(true, Address(0), 16, made, copy: false);
                return;
            }
            case "xf":
            case "f2":
            {
                // Four floats (xf), or two (f2: a Packed64's, its eight bytes
                // in the register's low half, MOVLPS in and out).
                int bytes = part[0] == "xf" ? 16 : 8;
                byte prefix = Convert.ToByte(part[1], 16), op = Convert.ToByte(part[2], 16);
                int immediate = int.Parse(part[3]);
                bool unary = part[4] == "1";
                int made;
                if (unary)
                {
                    (MOperand a, int pinned) = PackedSourceOf(true, Address(1), bytes, -1);
                    made = PackedFree(true, pinned, -1);
                    if (immediate >= 0) P(MOp.XmmOpRR, Imm(prefix), Imm(op), N(made), a, Imm(immediate));
                    else P(MOp.XmmOpRR, Imm(prefix), Imm(op), N(made), a);
                }
                else
                {
                    int a = PackedIn(true, Address(1), bytes);
                    (MOperand b, int pinned) = PackedSourceOf(true, Address(2), bytes, a);
                    made = PackedResult(true, a, pinned);
                    if (immediate >= 0) P(MOp.XmmOpRR, Imm(prefix), Imm(op), N(made), b, Imm(immediate));
                    else P(MOp.XmmOpRR, Imm(prefix), Imm(op), N(made), b);
                }
                PackedOut(true, Address(0), bytes, made, copy: false);
                return;
            }
            default:
                Error("unknown packed operation " + name);
                return;
        }
        _mmxDirty = true;
    }

    // THE PACKED REGISTERS A BLOCK'S OPERATIONS KEEP THEIR VALUES IN
    // (SelectPackedOp): mm0-mm7 and xmm0-xmm7, each the bytes at a place --
    // a buffer's, a Packed64 or Packed128 local's, a Load's source -- as its
    // last operation left them, written there only when they must be
    // (PackedRegistersBefore, an eviction). The next operation on them takes
    // them from the register: a chain of operations is a chain of registers,
    // as a hand-written loop is. Physical registers: the allocator gives the
    // general registers only, and nothing it inserts touches these.
    //
    // A PLACE is where the bytes are, not the register that names them
    // (PackedPlaceOf): a frame slot and an offset into it, or an address
    // register and an offset from it, through the copies and constant
    // additions that make one address of another. Two names of one place are
    // one entry; two places that share a byte are never both held (each
    // operation lets the other go first), so a register is never older than
    // memory another name reads.
    private sealed class PackedRegisters
    {
        /// <summary>The operand the value's address is (its write-back's), null where the register holds nothing.</summary>
        public readonly Operand?[] Name = new Operand?[8];
        public readonly object?[] Root = new object?[8];
        public readonly long[] Offset = new long[8];
        public readonly int[] Bytes = new int[8];
        public readonly bool[] Dirty = new bool[8];
        public readonly bool[] Buffer = new bool[8];
        public readonly long[] Used = new long[8];

        public bool Overlaps(int r, object root, long offset, int bytes)
            => Name[r] is not null && ReferenceEquals(Root[r], root) && Offset[r] < offset + bytes && offset < Offset[r] + Bytes[r];

        public void Clear()
        {
            for (int r = 0; r < 8; r++) { Name[r] = null; Root[r] = null; Dirty[r] = false; }
        }
    }

    private readonly PackedRegisters _mm = new(), _xmm = new();

    /// <summary>The first XMM register a packed value may take: 0, or past the float class's where a function has both (Select.Sse).</summary>
    private int _packedXmmFirst;
    private long _packedClock;

    /// <summary>Whether either file may hold anything: where neither does, nothing before an instruction has anything to give up.</summary>
    private bool _packedHeld;

    private PackedRegisters PackedFile(bool xmm) => xmm ? _xmm : _mm;

    private readonly record struct PackedPlace(object Root, long Offset, bool Buffer);

    /// <summary>Every register's place, as its single definition makes it (PackedPlaceOf); and the slots whose address goes anywhere but a packed operation's address, a load's or store's, or another address of them.</summary>
    private Dictionary<VReg, (object Root, long Offset)>? _packedPlaces;
    private HashSet<FrameSlot>? _packedEscaped;

    /// <summary>
    /// The place an operand names: a buffer where it is in a frame slot
    /// whose address nothing else is given -- not a call, a stored value, a
    /// register set more than once -- so that no other address of it can be
    /// made, and an operation through any of its names is the only way its
    /// bytes change; else memory any store may change.
    /// </summary>
    private PackedPlace PackedPlaceOf(Operand o)
    {
        if (_packedPlaces is null) PackedFindPlaces();
        (object root, long offset) = o switch
        {
            SlotOperand s => (s.Slot, 0L),
            RegOperand r => PackedPlaceOfRegister(r.Reg),
            _ => ((object)o, 0L),
        };
        return new(root, offset, root is FrameSlot slot && !_packedEscaped!.Contains(slot));
    }

    /// <summary>Whether a register's value is the same through the whole function: defined once, or a parameter never set.</summary>
    private bool PackedStable(VReg v)
        => _definitions.TryGetValue(v, out Instr? d) && (d is not null || !_rangeDefinitions.ContainsKey(v));

    private (object Root, long Offset) PackedPlaceOfRegister(VReg v)
    {
        if (_packedPlaces!.TryGetValue(v, out var known)) return known;
        // A cycle's answer, and every register's not made of another: itself.
        _packedPlaces[v] = (v, 0);
        (object Root, long Offset) made = (v, 0);
        if (_definitions.TryGetValue(v, out Instr? d) && d is not null)
        {
            (object Root, long Offset)? Of(Operand o) => o switch
            {
                SlotOperand s => (s.Slot, 0L),
                RegOperand r => PackedPlaceOfRegister(r.Reg) is var p && (p.Root is FrameSlot || p.Root is VReg w && PackedStable(w)) ? p : null,
                _ => null,
            };
            long? Constant(Operand o) => o switch
            {
                ImmOperand c => c.Value,
                RegOperand r when _definitions.TryGetValue(r.Reg, out Instr? k) && k is { Op: Opcode.Copy, Operands: [ImmOperand c] } => c.Value,
                _ => null,
            };
            // Another address of a place that does not move: the slot, or a
            // register set once. One set again would leave this one naming
            // its old value's place under its new value's name.
            if (d.Op == Opcode.Copy && d.Operands.Count == 1 && Of(d.Operands[0]) is { } same) made = same;
            else if (d.Op == Opcode.Add && d.Operands.Count == 2)
            {
                if (Of(d.Operands[0]) is { } a && Constant(d.Operands[1]) is long n) made = (a.Root, a.Offset + n);
                else if (Of(d.Operands[1]) is { } b && Constant(d.Operands[0]) is long m) made = (b.Root, b.Offset + m);
            }
        }
        _packedPlaces[v] = made;
        return made;
    }

    private void PackedFindPlaces()
    {
        _packedPlaces = new(ReferenceEqualityComparer.Instance);
        _packedEscaped = new(ReferenceEqualityComparer.Instance);
        foreach (Block b in _f.Blocks)
            foreach (Instr i in b.Instrs)
            {
                bool packed = i.Op == Opcode.Call && i.Callee is { } c && c.StartsWith(MachineIntrinsics.PackedOpPrefix, StringComparison.Ordinal);
                bool inserts = packed && (i.Callee!.StartsWith(MachineIntrinsics.PackedOpPrefix + "insert.", StringComparison.Ordinal)
                    || i.Callee.StartsWith(MachineIntrinsics.PackedOpPrefix + "xinsert.", StringComparison.Ordinal));
                for (int k = 0; k < i.Operands.Count; k++)
                {
                    FrameSlot? slot = i.Operands[k] switch
                    {
                        SlotOperand s => s.Slot,
                        RegOperand r => PackedPlaceOfRegister(r.Reg).Root as FrameSlot,
                        _ => null,
                    };
                    if (slot is null) continue;
                    bool address = packed && !(inserts && k == 2)
                        || i.Op is Opcode.Load && k == 0
                        || i.Op is Opcode.Store && k == 0
                        || i.Op is Opcode.MemCopy or Opcode.MemSet && k < 2
                        || i.Op is >= Opcode.Eq and <= Opcode.GeU
                        || i.Op is Opcode.Copy or Opcode.Add && i.Dest is { } d && ReferenceEquals(PackedPlaceOfRegister(d).Root, slot);
                    if (!address) _packedEscaped.Add(slot);
                }
            }
    }

    /// <summary>The memory an entry's bytes are written back to, or loaded from: its name's, made anew for each instruction that reads it.</summary>
    private MMem PackedAt(Operand name)
        => name is SlotOperand s ? MMem.Frame(_m.Frame.SlotOffset(s.Slot)) : new MMem(R(name), 0);

    private static int PackedFind(PackedRegisters file, PackedPlace place)
    {
        for (int r = 0; r < 8; r++)
            if (file.Name[r] is not null && ReferenceEquals(file.Root[r], place.Root) && file.Offset[r] == place.Offset) return r;
        return -1;
    }

    /// <summary>A register's value written back to its place, where its last operation left it there not.</summary>
    private void PackedWriteBack(bool xmm, int r)
    {
        PackedRegisters file = PackedFile(xmm);
        if (!file.Dirty[r] || file.Name[r] is not { } name) return;
        if (!xmm) Emit(new MInstr(MOp.MmxStore, PackedAt(name), Imm(r)) { Probed = true });
        else Emit(new MInstr(file.Bytes[r] == 16 ? MOp.XmmStore : MOp.XmmStoreLow, PackedAt(name), Imm(r)) { Probed = true });
        file.Dirty[r] = false;
    }

    /// <summary>
    /// Every register of either file holding bytes of [place, place +
    /// bytes) let go -- written back first, unless `replaced` and the range
    /// covers all of its bytes, which the operation is about to make anew --
    /// but `keep`'s, which the operation still reads: written back and
    /// held, clean. Clean registers may share bytes, all as memory has them;
    /// a dirty one shares none.
    /// </summary>
    private void PackedLetGo(PackedPlace place, int bytes, bool replaced, bool keepXmm = false, int keep = -1)
    {
        for (int f = 0; f < 2; f++)
        {
            bool xmm = f == 1;
            PackedRegisters file = PackedFile(xmm);
            for (int r = 0; r < 8; r++)
            {
                if (!file.Overlaps(r, place.Root, place.Offset, bytes)) continue;
                if (xmm == keepXmm && r == keep) { if (!replaced) PackedWriteBack(xmm, r); continue; }
                bool covered = place.Offset <= file.Offset[r] && file.Offset[r] + file.Bytes[r] <= place.Offset + bytes;
                if (!(replaced && covered)) PackedWriteBack(xmm, r);
                file.Name[r] = null;
                file.Dirty[r] = false;
            }
        }
    }

    /// <summary>A register for a value: a free one, else the least recently used not `pinned` (or `pinned2`), written back first.</summary>
    private int PackedFree(bool xmm, int pinned, int pinned2)
    {
        PackedRegisters file = PackedFile(xmm);
        int pick = -1;
        for (int r = xmm ? _packedXmmFirst : 0; r < 8; r++)
        {
            if (r == pinned || r == pinned2) continue;
            if (file.Name[r] is null) { pick = r; break; }
            if (pick < 0 || file.Used[r] < file.Used[pick]) pick = r;
        }
        PackedWriteBack(xmm, pick);
        file.Name[pick] = null;
        file.Dirty[pick] = false;
        file.Used[pick] = ++_packedClock;
        return pick;
    }

    private void PackedHold(bool xmm, int r, Operand name, PackedPlace place, int bytes, bool dirty)
    {
        PackedRegisters file = PackedFile(xmm);
        file.Name[r] = name;
        file.Root[r] = place.Root;
        file.Offset[r] = place.Offset;
        file.Bytes[r] = bytes;
        file.Buffer[r] = place.Buffer;
        file.Dirty[r] = dirty;
        file.Used[r] = ++_packedClock;
        _packedHeld = true;
    }

    /// <summary>The register holding the bytes at `address`, loaded there if no register does -- every other holding any of them written back and let go first. `pinned`: a register the operation still reads, kept.</summary>
    private int PackedIn(bool xmm, Operand address, int bytes, int pinned = -1)
    {
        PackedRegisters file = PackedFile(xmm);
        PackedPlace place = PackedPlaceOf(address);
        int r = PackedFind(file, place);
        if (r >= 0 && file.Bytes[r] >= bytes) { file.Used[r] = ++_packedClock; return r; }
        PackedLetGo(place, bytes, replaced: false, xmm, pinned);
        r = PackedFree(xmm, pinned, -1);
        if (!xmm) Emit(new MInstr(MOp.MmxLoad, PackedAt(address), Imm(r)) { Probed = true });
        else Emit(new MInstr(bytes == 16 ? MOp.XmmLoad : MOp.XmmLoadLow, Imm(r), PackedAt(address)) { Probed = true });
        PackedHold(xmm, r, address, place, bytes, dirty: false);
        return r;
    }

    /// <summary>An operation's second operand: its register where one holds it, else the memory itself, which the instruction reads where it is.</summary>
    private (MOperand Source, int Pinned) PackedSourceOf(bool xmm, Operand address, int bytes, int pinned)
    {
        PackedRegisters file = PackedFile(xmm);
        PackedPlace place = PackedPlaceOf(address);
        int r = PackedFind(file, place);
        if (r >= 0 && file.Bytes[r] >= bytes) { file.Used[r] = ++_packedClock; return (Imm(r), r); }
        // Not SSE's memory forms, which fault on sixteen bytes not aligned so
        // -- a Store's target, a local, may be anywhere -- and read sixteen
        // where a Packed64's are eight: MOVUPS or MOVLPS into a register. Nor
        // memory a register holds any of its bytes newer than.
        if (xmm || PackedAnyOverlaps(place, bytes)) { int loaded = PackedIn(xmm, address, bytes, pinned); return (Imm(loaded), loaded); }
        return (PackedAt(address), -1);
    }

    private bool PackedAnyOverlaps(PackedPlace place, int bytes)
    {
        for (int r = 0; r < 8; r++)
            if (_mm.Overlaps(r, place.Root, place.Offset, bytes) || _xmm.Overlaps(r, place.Root, place.Offset, bytes)) return true;
        return false;
    }

    /// <summary>The register an operation's result is made in: a copy of its first operand's, which the operation then works on.</summary>
    private int PackedResult(bool xmm, int first, int pinned)
    {
        int made = PackedFree(xmm, first, pinned);
        if (!xmm) Emit(new MInstr(MOp.MmxOp, Imm(0x6F), Imm(first), Imm(made)) { Probed = true });
        else Emit(new MInstr(MOp.XmmOpRR, Imm(0), Imm(0x28), Imm(made), Imm(first)) { Probed = true });
        return made;
    }

    /// <summary>
    /// The result in register `r` as the bytes at `address`: kept there,
    /// written back later, for a buffer, which no address but its own names;
    /// stored at once anywhere else -- a Store's target may be any memory --
    /// and every register taken from memory that is not a buffer's let go,
    /// which that store may have changed. `copy`: the value is another's (a
    /// move), made in a register of its own.
    /// </summary>
    private void PackedOut(bool xmm, Operand address, int bytes, int r, bool copy)
    {
        PackedRegisters file = PackedFile(xmm);
        PackedPlace place = PackedPlaceOf(address);
        if (!place.Buffer)
        {
            PackedForgetOutside();
            if (!xmm) Emit(new MInstr(MOp.MmxStore, PackedAt(address), Imm(r)) { Probed = true });
            else Emit(new MInstr(bytes == 16 ? MOp.XmmStore : MOp.XmmStoreLow, PackedAt(address), Imm(r)) { Probed = true });
            // The register is what memory holds now: the next read of it
            // takes the register.
            if (file.Name[r] is null) PackedHold(xmm, r, address, place, bytes, dirty: false);
            return;
        }
        PackedLetGo(place, bytes, replaced: true, xmm, r);
        if (copy && file.Name[r] is not null)
        {
            // A move onto its own bytes changes nothing; onto some of them,
            // the rest written back and the register the new place's.
            if (file.Overlaps(r, place.Root, place.Offset, bytes))
            {
                if (file.Offset[r] == place.Offset && file.Bytes[r] == bytes) return;
                PackedWriteBack(xmm, r);
            }
            else
            {
                int own = PackedFree(xmm, r, -1);
                if (!xmm) Emit(new MInstr(MOp.MmxOp, Imm(0x6F), Imm(r), Imm(own)) { Probed = true });
                else Emit(new MInstr(MOp.XmmOpRR, Imm(0), Imm(0x28), Imm(own), Imm(r)) { Probed = true });
                r = own;
            }
        }
        PackedHold(xmm, r, address, place, bytes, dirty: true);
    }

    /// <summary>A store of the operation's own (MOVNTQ, MOVNTDQ, MOVD) to `address`: the registers holding its bytes let go, or, not a buffer's, every one memory may hold.</summary>
    private void PackedStoredTo(Operand address, int bytes)
    {
        PackedPlace place = PackedPlaceOf(address);
        if (place.Buffer) PackedLetGo(place, bytes, replaced: true);
        else PackedForgetOutside();
    }

    /// <summary>Every register holding a value taken from memory that is not a buffer's -- which a store to such memory may have changed -- let go. They are never newer than it.</summary>
    private void PackedForgetOutside()
    {
        for (int f = 0; f < 2; f++)
        {
            PackedRegisters file = PackedFile(f == 1);
            for (int r = 0; r < 8; r++)
                if (file.Name[r] is not null && !file.Buffer[r])
                {
                    PackedWriteBack(f == 1, r);
                    file.Name[r] = null;
                }
        }
    }

    /// <summary>Every register written back; and, `forget`, let go -- what it held may change, or the registers may.</summary>
    private void PackedFlush(bool forget)
    {
        if (!_packedHeld) return;
        for (int r = 0; r < 8; r++)
        {
            PackedWriteBack(false, r);
            PackedWriteBack(true, r);
        }
        if (!forget) return;
        _mm.Clear();
        _xmm.Clear();
        _packedHeld = false;
    }

    /// <summary>
    /// BEFORE AN IR INSTRUCTION, WHAT THE PACKED REGISTERS MUST GIVE UP
    /// (the registers above): what was taken through a register it sets
    /// anew, which names other memory after it (p = q); nothing more for a
    /// packed operation, nor for the general registers' own arithmetic;
    /// their values written back before a load, which may read them; written
    /// back and let go before anything else -- a store, a call, float code
    /// (the x87's registers are the MMX ones), the block's end -- which may
    /// change what they hold, or them.
    /// </summary>
    private void PackedRegistersBefore(Instr i)
    {
        if (!_packedHeld) return;
        if (i.Dest is { } d)
            for (int f = 0; f < 2; f++)
            {
                PackedRegisters file = PackedFile(f == 1);
                for (int r = 0; r < 8; r++)
                    if (file.Name[r] is RegOperand name && (ReferenceEquals(name.Reg, d) || ReferenceEquals(file.Root[r], d)))
                    {
                        PackedWriteBack(f == 1, r);
                        file.Name[r] = null;
                    }
            }
        if (i.Op == Opcode.Call && i.Callee is { } c && c.StartsWith(MachineIntrinsics.PackedOpPrefix, StringComparison.Ordinal)) return;
        bool floats = i.Dest is { Type: IrType.F32 or IrType.F64 };
        foreach (Operand o in i.Operands) floats |= o.Type is IrType.F32 or IrType.F64;
        if (!floats && i.Op is Opcode.Copy or Opcode.Add or Opcode.Sub or Opcode.Mul or Opcode.And or Opcode.Or or Opcode.Xor
                or Opcode.Shl or Opcode.ShrS or Opcode.ShrU or Opcode.Neg or Opcode.Not
                or >= Opcode.Eq and <= Opcode.GeU or Opcode.SExt8 or Opcode.SExt16 or Opcode.ZExt8 or Opcode.ZExt16
                or Opcode.SExt32 or Opcode.ZExt32 or Opcode.Trunc64 or Opcode.LabelAddr)
            return;
        PackedFlush(forget: floats || i.Op != Opcode.Load);
    }

    /// <summary>
    /// THE MMX REGISTERS HOLD A PACKED OPERATION'S LANES (SelectPackedOp)
    /// from it to the next x87 instruction, call or return, which finds the
    /// x87 stack full unless it is emptied first (EMMS): where each IR block
    /// starts so (PackedDirty), and as its selection goes.
    /// </summary>
    private bool _mmxDirty;

    /// <summary>Whether an IR instruction wants the x87 stack empty: a real call, a system call, a return, or anything of a float type (the x87's).</summary>
    private static bool WantsX87(Instr i)
    {
        if (i.Op is Opcode.CallIndirect or Opcode.Syscall or Opcode.Ret or Opcode.Unwind or Opcode.Trap) return true;
        // An asm block finds the x87 stack empty, whatever it runs: its rules
        // are checked from there (InlineAsm.Analyze).
        // A call to a function that never touches the FPU's state (FpuFree)
        // finds the MMX registers as the caller left them, and leaves them.
        if (i.Op == Opcode.Call) return i.Callee is not { } c || !c.StartsWith(MachineIntrinsics.Prefix, StringComparison.Ordinal) && c != "__exception" && !FpuFree.Known(c)
            || c.StartsWith(MachineIntrinsics.Asm, StringComparison.Ordinal);
        if (i.Dest is { Type: IrType.F32 or IrType.F64 }) return true;
        foreach (Operand o in i.Operands) if (o.Type is IrType.F32 or IrType.F64) return true;
        return false;
    }

    /// <summary>
    /// Whether an IR instruction in a packed block needs the x87's save
    /// (SettlePackedSaves): float code, a call through a pointer or to the
    /// operating system, a call to a routine that may run float code -- not
    /// a trap or a throw, which leave the block.
    /// </summary>
    private static bool SettleWantsX87(Instr i)
    {
        if (i.Op is Opcode.CallIndirect or Opcode.Syscall) return true;
        // A landing pad's `__exception` is no call: the object thrown, which
        // the landing left in a register. Counted as one, every block with a
        // finally -- the compiler's own around a body -- kept the x87's
        // save, even a variant without the packed registers.
        if (i.Op == Opcode.Call)
            return i.Callee is not { } c || !c.StartsWith(MachineIntrinsics.Prefix, StringComparison.Ordinal) && c != "__exception" && !FpuFree.Known(c)
                || AsmUsesFloatState(i);
        if (i.Op is Opcode.Ret or Opcode.Unwind or Opcode.Trap) return false;
        if (i.Dest is { Type: IrType.F32 or IrType.F64 }) return true;
        foreach (Operand o in i.Operands) if (o.Type is IrType.F32 or IrType.F64) return true;
        return false;
    }

    /// <summary>The handler landing an instruction sets up -- its label taken (Lowering's handler records) -- which no edge reaches, or null.</summary>
    private static Block? LandingOf(Instr i)
        => i.Op == Opcode.LabelAddr && i.Targets.Count > 0 && i.Targets[0].IsLandingPad ? i.Targets[0] : null;

    /// <summary>Whether an IR instruction leaves the MMX registers empty: the x87 wanted (an EMMS before it), an EMMS of its own, a packed block's save or give-back.</summary>
    private static bool EmptiesMmx(Instr i)
        => WantsX87(i) || i.Op == Opcode.Call && i.Callee is MachineIntrinsics.PackedEnd or MachineIntrinsics.PackedEndFast or MachineIntrinsics.StreamEnd
            or MachineIntrinsics.PackedSaveX87 or MachineIntrinsics.PackedRestoreX87 or MachineIntrinsics.PackedSaveFxsr or MachineIntrinsics.PackedRestoreFxsr;

    /// <summary>Whether an IR instruction is a packed operation that leaves lanes in the MMX registers: MMX's and 3DNow!'s, not the XMM registers', SFENCE or a prefetch.</summary>
    private static bool PackedOpCall(Instr i)
        => i.Op == Opcode.Call && i.Callee is { } c && c.StartsWith(MachineIntrinsics.PackedOpPrefix, StringComparison.Ordinal) && c != MachineIntrinsics.PackedFence
            && !c.StartsWith(MachineIntrinsics.PackedPrefetchPrefix, StringComparison.Ordinal)
            && !c.StartsWith(MachineIntrinsics.PackedOpPrefix + "x", StringComparison.Ordinal) && !c.StartsWith(MachineIntrinsics.PackedOpPrefix + "f2.", StringComparison.Ordinal);

    /// <summary>
    /// A PACKED BLOCK'S SAVE, SETTLED from what its code uses, before the
    /// function is selected (Lowering's PackedEnter writes it unsettled,
    /// MachineIntrinsics.PackedSave): FXSAVE where an XMM register may be
    /// used, where --cpu has SSE -- SSE's packed operations in it, its own
    /// or a callee's inlined there, or a call to a method's $inside copy,
    /// which may use them in its caller's state; the x87's (FNSTENV, or FNSAVE where the stack is in
    /// use) where its code has float code, a packed operation, a call (the
    /// callee's own float code), a packed block inside it, or the packed
    /// groups may run (a variant with MMX on a --cpu with it); none where it
    /// touches nothing of the FPU's, or there is no FPU. The code a block
    /// holds is what its save reaches before its give-back, along the
    /// function's edges, and a handler's landing from where its label is
    /// taken (LandingOf): a catch inside the block is the block's code.
    /// </summary>
    private static void SettlePackedSaves(Function f)
    {
        List<(Block Block, Instr At, int Kind, int Number, int Features, bool Saves)> marks = new();
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
            {
                if (i.Op != Opcode.Call || i.Callee is not { } c) continue;
                bool saves = c.StartsWith(MachineIntrinsics.PackedSavePrefix, StringComparison.Ordinal);
                if (!saves && !c.StartsWith(MachineIntrinsics.PackedRestorePrefix, StringComparison.Ordinal)) continue;
                string[] part = c[(saves ? MachineIntrinsics.PackedSavePrefix : MachineIntrinsics.PackedRestorePrefix).Length..].Split('.');
                marks.Add((b, i, int.Parse(part[0]), int.Parse(part[1]), int.Parse(part[2]), saves));
            }
        if (marks.Count == 0) return;
        X86Cpu profile = Target.Current.X86Profile;
        bool fpu = profile.Fpu != "none";
        // BY THE BLOCK'S WHOLE NAME -- kind, number and features: blocks of
        // two files' methods inlined into one may share a number, and a
        // block's copies (a finally's, a loop's) settle as one, the largest
        // save any copy needs.
        Dictionary<string, string?> settled = new(StringComparer.Ordinal);
        foreach (var save in marks.Where(m => m.Saves))
        {
            bool xmm = false, x87 = false, inside = false;
            HashSet<Block> seen = new(ReferenceEqualityComparer.Instance);
            Stack<(Block, int)> work = new();
            work.Push((save.Block, save.Block.Instrs.IndexOf(save.At) + 1));
            while (work.Count > 0)
            {
                (Block b, int from) = work.Pop();
                bool closed = false;
                for (int k = from; k < b.Instrs.Count && !closed; k++)
                {
                    Instr i = b.Instrs[k];
                    if (i.Op == Opcode.Call && i.Callee is { } c)
                    {
                        if (c == MachineIntrinsics.PackedRestore(save.Kind, save.Number, save.Features)) { closed = true; continue; }
                        if (c.EndsWith("$inside", StringComparison.Ordinal)) inside = true;
                    }
                    // A native that uses the FPU (Sys.CallNativeFloat) may use SSE.
                    if (i.Op == Opcode.CallIndirect && i.Callee == NativeCall.IndirectUsingFpu) xmm = true;
                    if (i.Op == Opcode.Call && i.Callee is { } named)
                    {
                        if (named.StartsWith(MachineIntrinsics.PackedPrefetchPrefix, StringComparison.Ordinal) || named == MachineIntrinsics.PackedFence) { }
                        else if (named.StartsWith(MachineIntrinsics.PackedOpPrefix + "x", StringComparison.Ordinal)
                            || named.StartsWith(MachineIntrinsics.PackedOpPrefix + "f2.", StringComparison.Ordinal)) xmm = true;
                        else if (named.StartsWith(MachineIntrinsics.PackedOpPrefix, StringComparison.Ordinal)
                            || named.StartsWith(MachineIntrinsics.PackedSavePrefix, StringComparison.Ordinal)) x87 = true;
                    }
                    if (SettleWantsX87(i)) x87 = true;
                    // An asm block that uses SSE: its XMM registers saved too.
                    if (AsmUsesSse(i)) xmm = true;
                    if (LandingOf(i) is { } pad && seen.Add(pad)) work.Push((pad, 0));
                }
                if (closed) continue;
                foreach (Block next in b.Successors)
                    if (seen.Add(next)) work.Push((next, 0));
            }
            if ((save.Features & PackedOps.Mmx) != 0 && profile.Mmx) x87 = true;
            // FXSAVE also where the XMM registers are used by code that is
            // not the variant's own -- a callee inlined here, or a method's
            // $inside copy called, which saves nothing and may run its own
            // SSE variant -- wherever --cpu has SSE: only there does
            // freestanding code have an SSE variant at all.
            bool fx = profile.Has(X86Feature.Sse) && (xmm || inside);
            string key = save.Kind + "." + save.Number + "." + save.Features;
            string? kind = fx ? "fx" : x87 && fpu ? "x87" : null;
            string? had = settled.GetValueOrDefault(key);
            settled[key] = had == "fx" || kind == "fx" ? "fx" : had ?? kind;
        }
        List<Operand> dropped = new();
        // An area settled to the x87's save is its 112 bytes, not FXSAVE's
        // room Lowering gave a block that might have needed it.
        Dictionary<VReg, FrameSlot> areas = new(ReferenceEqualityComparer.Instance);
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
                if (i.Op == Opcode.Copy && i.Dest is { } d && i.Operands is [SlotOperand area]) areas[d] = area.Slot;
        foreach (var m in marks)
        {
            string? kind = settled.GetValueOrDefault(m.Kind + "." + m.Number + "." + m.Features);
            int at = m.Block.Instrs.IndexOf(m.At);
            if (kind is null) { m.Block.Instrs.RemoveAt(at); dropped.Add(m.At.Operands[0]); continue; }
            if (kind == "x87" && m.At.Operands[0] is RegOperand { Reg: var named } && areas.TryGetValue(named, out FrameSlot? x87Area) && x87Area.Bytes > 112)
                x87Area.Bytes = 112;
            string callee = (kind, m.Saves) switch
            {
                ("fx", true) => MachineIntrinsics.PackedSaveFxsr,
                ("fx", false) => MachineIntrinsics.PackedRestoreFxsr,
                (_, true) => MachineIntrinsics.PackedSaveX87,
                _ => MachineIntrinsics.PackedRestoreX87,
            };
            Instr made = new() { Op = Opcode.Call, Callee = callee, Line = m.At.Line };
            made.Operands.AddRange(m.At.Operands);
            m.Block.Instrs[at] = made;
        }
        // A DROPPED SAVE'S AREA goes with it: the copy of its address that
        // nothing reads now, and the slot nothing names, so the frame keeps
        // none of its bytes.
        HashSet<VReg> unused = new(dropped.OfType<VReg>(), ReferenceEqualityComparer.Instance);
        if (unused.Count == 0) return;
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
                foreach (Operand o in i.Operands)
                    if (o is VReg v) unused.Remove(v);
        HashSet<FrameSlot> freed = new(ReferenceEqualityComparer.Instance);
        foreach (Block b in f.Blocks)
            b.Instrs.RemoveAll(i =>
            {
                if (i.Op != Opcode.Copy || i.Dest is not { } d || !unused.Contains(d) || i.Operands.Count != 1 || i.Operands[0] is not SlotOperand slot) return false;
                freed.Add(slot.Slot);
                return true;
            });
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
                foreach (Operand o in i.Operands)
                    if (o is SlotOperand s) freed.Remove(s.Slot);
        f.Slots.RemoveAll(freed.Contains);
    }

    /// <summary>
    /// WHERE THE MMX REGISTERS MAY HOLD A PACKED OPERATION'S LANES as each IR
    /// block starts, on any path there (null where the function has none):
    /// what SelectPackedOp leaves, until an instruction empties them.
    /// </summary>
    private static Dictionary<Block, bool>? PackedDirty(Function f, Dictionary<Block, int>? regions)
    {
        if (!f.Blocks.Any(b => b.Instrs.Any(PackedOpCall))) return null;
        Dictionary<Block, bool> at = new(ReferenceEqualityComparer.Instance) { [f.Entry] = false };
        Stack<Block> work = new();
        work.Push(f.Entry);
        // A LANDING PAD MAY BE REACHED WITH THE LANES STILL IN THE REGISTERS:
        // a throw or a fault in a callee that never touches the FPU's state
        // (FpuFree), called with them there and no EMMS before it, lands here
        // as they were -- so a pad starts as one that may hold them, and its
        // float code empties them first (an EMMS on a cold path). BUT NOT A
        // PAD OUTSIDE EVERY PACKED BLOCK in code that owns no state (the
        // regions known: !AutomaticPacked): there every packed operation is
        // inside a block, and every way out of one -- a throw's too, through
        // the block's finally -- gives the saved state back, so no lane is
        // left; the state is the caller's, which an EMMS would write and the
        // encoder refuses.
        foreach (Block b in f.Blocks)
            if (b.IsLandingPad)
            {
                bool mayHold = regions is null || regions.GetValueOrDefault(b) != 0;
                at[b] = mayHold;
                work.Push(b);
            }
        while (work.Count > 0)
        {
            Block b = work.Pop();
            bool dirty = at[b];
            void Join(Block next, bool now)
            {
                bool had = at.TryGetValue(next, out bool known);
                if (!had || (now && !known)) { at[next] = (had && known) || now; work.Push(next); }
            }
            foreach (Instr i in b.Instrs)
            {
                dirty = PackedOpCall(i) || (!EmptiesMmx(i) && dirty);
                if (LandingOf(i) is { } pad) Join(pad, dirty);
            }
            foreach (Block next in b.Successors) Join(next, dirty);
        }
        return at;
    }

    /// <summary>
    /// WHAT THE LINK NEEDS TO SAY WHERE A FUNCTION'S FLOAT CODE RUNS
    /// (Lto.X87Notes, X86Backend.X87InBlocksOnly): the line of its first
    /// float code outside its own packed blocks, where `floats` asks (-1
    /// for none), and its direct calls, each with whether it is made inside
    /// a block; every symbol it takes the address of goes into `taken`. A
    /// function whose every call is made inside a block runs under its
    /// callers' block -- whose save covers a call -- and needs none of its
    /// own: the link alone sees every caller. A parameter's landing-pad home
    /// stored on entry (Opt.LandingPadHomes) is words copied from the
    /// arguments, no x87.
    /// </summary>
    internal static Corsac.Lang.Lto.X87Notes.Fact X87Fact(Function f, bool floats, HashSet<string> taken)
    {
        Dictionary<Block, int>? regions = PackedRegions(f);
        int floatLine = -1;
        List<Corsac.Lang.Lto.X87Notes.Call> calls = new();
        // A CALL THROUGH A FIELD'S LOAD (Sys.CallNative or CallNativeFloat of a native whose
        // address the kernel's start left in a static): a call to the
        // routine in it (X87Notes.InField). The load's value used any other
        // way takes that routine anywhere: its address is taken -- but its
        // test against 0 (`if (Natives.X != 0)`) and a branch on it, which
        // take nothing. A register loaded from two fields takes both.
        Dictionary<VReg, string> loaded = new(ReferenceEqualityComparer.Instance);
        foreach (Block b in f.Blocks)
            foreach (Instr i in b.Instrs)
                if (i.Op == Opcode.Load && i.Dest is { } d && i.Offset == 0 && i.Operands is [SymOperand { Name: var field, Offset: 0 }])
                {
                    if (loaded.TryGetValue(d, out string? other) && other != field)
                    {
                        taken.Add(Corsac.Lang.Lto.X87Notes.InField(other));
                        taken.Add(Corsac.Lang.Lto.X87Notes.InField(field));
                    }
                    loaded[d] = field;
                }
        foreach (Block b in f.Blocks)
        {
            int state = regions?.GetValueOrDefault(b) ?? 0;
            foreach (Instr i in b.Instrs)
            {
                if (i.Op == Opcode.Call)
                    state = i.Callee switch
                    {
                        MachineIntrinsics.PackedSaveX87 => state << 2 | 1,
                        MachineIntrinsics.PackedSaveFxsr => state << 2 | 2,
                        MachineIntrinsics.PackedRestoreX87 or MachineIntrinsics.PackedRestoreFxsr => state >> 2,
                        _ => state,
                    };
                // A static named otherwise than by such a load or a store into
                // it -- its address passed on -- takes the routine in it too.
                for (int k = 0; k < i.Operands.Count; k++)
                    if (i.Operands[k] is SymOperand sym)
                    {
                        taken.Add(sym.Name);
                        bool read = i.Op == Opcode.Load && i.Dest is not null && loaded.ContainsKey(i.Dest);
                        bool storedInto = k == 0 && i.Op is Opcode.Store or Opcode.MemCopy or Opcode.MemSet;
                        if (!read && !storedInto) taken.Add(Corsac.Lang.Lto.X87Notes.InField(sym.Name));
                    }
                if (i.Op == Opcode.Call && i.Callee is { } callee && !callee.StartsWith(MachineIntrinsics.Prefix, StringComparison.Ordinal) && callee != "__exception")
                    calls.Add(new(callee, i.Line, state != 0));
                if (loaded.Count > 0)
                    for (int k = 0; k < i.Operands.Count; k++)
                        if (i.Operands[k] is RegOperand { Reg: var used } && loaded.TryGetValue(used, out string? holder))
                        {
                            if (k == 0 && i.Op == Opcode.CallIndirect) calls.Add(new(Corsac.Lang.Lto.X87Notes.InField(holder), i.Line, state != 0));
                            else if (i.Op == Opcode.Branch || i.Op is >= Opcode.Eq and <= Opcode.GeU && i.Operands.Count == 2
                                     && i.Operands[1 - k] is ImmOperand { Value: 0 }) { }
                            else taken.Add(Corsac.Lang.Lto.X87Notes.InField(holder));
                        }
                if (!floats || floatLine >= 0 || state != 0 || i.Op == Opcode.Ret) continue;
                if (i.Op == Opcode.Store && i.Operands is [SlotOperand { Slot.Name: { } home }, RegOperand { Reg: var stored }]
                    && home.StartsWith("home", StringComparison.Ordinal) && f.Params.Contains(stored))
                    continue;
                if (i.Dest is { Type: IrType.F32 or IrType.F64 } || i.Operands.Any(o => o.Type is IrType.F32 or IrType.F64)
                    || AsmFloatCode(i)) floatLine = i.Line;
            }
        }
        return new(f.Name, f.Display ?? f.Name, Path.GetFileName(f.SourceFile ?? ""), floatLine, f.Dispatched, calls.ToArray());
    }

    /// <summary>
    /// WHERE A FUNCTION'S PACKED BLOCKS ARE, by the blocks each IR block
    /// starts inside (0 outside every one): after a save (PackedSaveX87,
    /// PackedSaveFxsr) and before its give-back, on every path there -- a
    /// block some path reaches outside is outside, and a handler's landing,
    /// which no edge reaches, takes the state where its label is taken (a
    /// catch or a finally's copy inside a block is inside it; PackedDirty
    /// counts on that for a pad outside every block). The
    /// saves and give-backs are calls, which no packed group spans, so the
    /// blocks the optimiser splits or joins keep their places.
    /// </summary>
    private static Dictionary<Block, int>? PackedRegions(Function f)
    {
        // The blocks open, innermost in the low two bits: a save pushes its
        // kind, a give-back pops back to the block around it.
        static int After1(Instr i, int state)
            => i.Op != Opcode.Call ? state : i.Callee switch
            {
                MachineIntrinsics.PackedSaveX87 => state << 2 | 1,
                MachineIntrinsics.PackedSaveFxsr => state << 2 | 2,
                MachineIntrinsics.PackedRestoreX87 or MachineIntrinsics.PackedRestoreFxsr => state >> 2,
                _ => state,
            };
        if (!f.Blocks.Any(b => b.Instrs.Any(i => i.Op == Opcode.Call && i.Callee is MachineIntrinsics.PackedSaveX87 or MachineIntrinsics.PackedSaveFxsr)))
            return null;
        Dictionary<Block, int> at = new(ReferenceEqualityComparer.Instance) { [f.Entry] = 0 };
        Stack<Block> work = new();
        work.Push(f.Entry);
        while (work.Count > 0)
        {
            Block b = work.Pop();
            void Join(Block next, int leaving)
            {
                int was = at.TryGetValue(next, out int known) ? known : -1;
                int now = was == -1 ? leaving : was == leaving ? was : 0;
                if (now != was) { at[next] = now; work.Push(next); }
            }
            // A HANDLER'S LANDING is reached from where it was set up (its
            // label taken, LandingOf), in the blocks open there: a catch or a
            // finally's throw copy inside a block is inside it.
            int state = at[b];
            foreach (Instr i in b.Instrs)
            {
                state = After1(i, state);
                if (LandingOf(i) is { } pad) Join(pad, state);
            }
            foreach (Block next in b.Successors) Join(next, state);
        }
        return at;
    }

    public static MFunction Run(Function f, List<string> errors, bool automaticPacked = true, bool positionIndependent = false, bool windowsTls = false,
        string? streamCopy = null, string? streamFill = null, X86Backend.X87Facts? x87 = null, bool relativeTables = false)
    {
        // The mode is the process's (X86Mode), which the walk and every
        // width left unsaid read: this is i386's entry, RunLong long mode's.
        if (X86Mode.Long) throw new InvalidOperationException("the i386 selector was asked for a function in long mode");
        // NOT IN THE STREAM ROUTINES THEMSELVES, whose own copy and fill are
        // the long way they fall back on: a block overlapping itself copied
        // there called the routine again, and again, until the stack ran out.
        bool stream = automaticPacked && f.Name != streamCopy && f.Name != streamFill;
        if (!automaticPacked) SettlePackedSaves(f);
        // The program's own code: not the system library's -- written in its
        // trees (Function.SystemCode), however a kernel names their files --
        // nor what the compiler makes itself (__box_tostring_System_Double
        // and its kin); both run where their callers do. A unit compiled
        // with --lib is the program's all the same (FromLibrary says so of
        // every function in it): a kernel's every unit but its entry is one,
        // and the check passed over all of them.
        if (!automaticPacked && x87 is not null) x87.Add(f, floats: !f.SystemCode && !f.Name.StartsWith("__", StringComparison.Ordinal));
        Selector s = new(f, errors, automaticPacked, automaticPacked)
        {
            _positionIndependent = positionIndependent, _barrierCallsRuntime = positionIndependent, _windowsTls = windowsTls, _relativeTables = relativeTables,
            _streamCopy = stream ? streamCopy : null, _streamFill = stream ? streamFill : null,
        };
        s.Select();
        return s._m;
    }

    private void Error(string what) => _errors.Add($"{_f.Name}: {what}");

    // ---- emission ----------------------------------------------------------

    /// <summary>The source line of the IR instruction being selected, stamped on everything it becomes.</summary>
    private int _line;

    private MInstr Emit(MInstr i)
    {
        if (_packedNow != 0 && i.OwnsState == 0) i = Owning(i);
        i.Line = _line;
        _cur.Instrs.Add(i);
        return i;
    }

    private MInstr Emit(MOp op, params MOperand[] ops) => Emit(new MInstr(op, ops));

    /// <summary>The same instruction, marked as selected inside the packed block (MInstr.OwnsState).</summary>
    private MInstr Owning(MInstr i)
    {
        // Everything of the instruction but who owns the state (MInstr.Rebuilt's one list).
        MInstr n = i.Rebuilt(i.Table, (byte)_packedNow);
        n.Operands.AddRange(i.Operands);
        return n;
    }

    // The common arities written out, so no `params` array is made per instruction.
    private MInstr Emit(MOp op) => Emit(new MInstr(op));
    private MInstr Emit(MOp op, MOperand a) => Emit(new MInstr(op, a));
    private MInstr Emit(MOp op, MOperand a, MOperand b) => Emit(new MInstr(op, a, b));
    private MInstr Emit(MOp op, MOperand a, MOperand b, MOperand c) => Emit(new MInstr(op, a, b, c));

    private MInstr EmitW(MOp op, int width, params MOperand[] ops) => Emit(new MInstr(op, ops) { Width = width });
    private MInstr EmitW(MOp op, int width, MOperand a) => Emit(new MInstr(op, a) { Width = width });
    private MInstr EmitW(MOp op, int width, MOperand a, MOperand b) => Emit(new MInstr(op, a, b) { Width = width });

    private void Jcc(Cond c, MBlock target) => Emit(new MInstr(MOp.Jcc, new MLabel(target)) { Cond = c });

    private void Jmp(MBlock target) => Emit(MOp.Jmp, new MLabel(target));

    /// <summary>Start a fresh block right after the current one and continue there.</summary>
    private MBlock Split()
    {
        MBlock b = _m.NewBlock($"{_cur.Name}.{_splits++}", _cur);
        _cur = b;
        return b;
    }

    /// <summary>A block placed after the current one, for code the current block jumps around.</summary>
    private MBlock Aside() => _m.NewBlock($"{_cur.Name}.{_splits++}", _cur);

    private MReg Temp() => _m.NewReg();

    private static MImm Imm(long v) => new(v);

    private void Mov(MOperand dst, MOperand src) => Emit(MOp.Mov, dst, src);

    // ---- one word or two: what the two modes differ in -----------------------
    //
    // A METHOD THAT SERVES BOTH MODES asks these and names every width it
    // emits (EmitW, MovW): an instruction's width left unsaid is the mode's
    // word (MInstr.Width), which is right for an address and for i386's every
    // integer, and wrong for an I32 in long mode -- a 64-bit operation on a
    // value whose upper half is nobody's.

    /// <summary>Whether a value of this type is a pair of registers: an I64 on i386, and nothing in long mode.</summary>
    private static bool Pairs(IrType t) => t == IrType.I64 && !X86Mode.Long;

    /// <summary>The bytes of the one register an integer of this type is in: four, and eight for an I64 in long mode.</summary>
    private static int WordOf(IrType t) => t == IrType.I64 && X86Mode.Long ? 8 : 4;

    /// <summary>A move of `width` bytes between registers, or from an immediate or to or from memory.</summary>
    private void MovW(MOperand dst, MOperand src, int width) => EmitW(MOp.Mov, width, dst, src);

    /// <summary>
    /// An integer operand of `width` bytes as the source of an instruction: a
    /// register or an immediate. Long mode's immediate is thirty-two bits
    /// sign-extended, a wider constant a register (RML), and a symbol's
    /// address a register too, RIP-relative; i386's is the operand as it is.
    /// </summary>
    private MOperand RM(Operand o, int width) => X86Mode.Long ? RML(o, width) : RM(o);

    // ---- symbol references ------------------------------------------------
    //
    // Every reference to a named thing passes through here, so a
    // position-independent mode can later swap the absolute forms for
    // GOT-relative ones without touching the selection of any opcode.

    /// <summary>The address of a symbol as an immediate: an Abs32 relocation.</summary>
    private static MImm SymbolAddress(string name, long addend) => MImm.Sym(name, addend);

    /// <summary>A memory operand at a symbol plus a displacement.</summary>
    private static MMem SymbolMem(string name, long disp) => MMem.Abs(name, checked((int)disp));

    private void CallSymbol(string name) => Emit(new MInstr(MOp.Call, SymbolAddress(name, 0)) { CallReloc = RelocKind.Rel32 });

    // ---- operands ----------------------------------------------------------

    private MReg Lo(VReg v)
    {
        MReg? r = _lo[v.Id];
        if (r is null)
        {
            r = _m.NewReg();
            _lo[v.Id] = r;
            // Both halves of a 64-bit integer are integers: telling the
            // stack maps so is the one bit of precision available while a
            // reference and an int are both an I32 in the IR. (In long mode
            // an I64 is one register, and may be a reference.)
            if (v.Type == IrType.I64 && !X86Mode.Long)
            {
                _m.WideHalves.Add(r.Id);
            }
        }
        return r;
    }

    private MReg Hi(VReg v)
    {
        MReg? r = _hi[v.Id];
        if (r is null)
        {
            r = _m.NewReg();
            _hi[v.Id] = r;
            _m.WideHalves.Add(r.Id);
        }
        return r;
    }

    /// <summary>
    /// An integer operand in a register: its own, or a temporary made of a
    /// constant, a symbol's address or a frame slot's. Long mode's way with
    /// the last three is its own (RL: a constant by the shortest move that
    /// makes it, a symbol RIP-relative or through its GOT slot).
    /// </summary>
    private MReg R(Operand o)
    {
        if (X86Mode.Long) return RL(o);
        switch (o)
        {
            case RegOperand r:
                return Lo(r.Reg);
            case SlotOperand s:
            {
                MReg t = Temp();
                Emit(MOp.Lea, t, MMem.Frame(_m.Frame.SlotOffset(s.Slot)));
                return t;
            }
            default:
            {
                MReg t = Temp();
                Mov(t, RM(o));
                return t;
            }
        }
    }

    /// <summary>An I32 operand as a register or an immediate: the source side of an ALU instruction.</summary>
    private MOperand RM(Operand o) => o switch
    {
        RegOperand r => Lo(r.Reg),
        ImmOperand i => Imm((int)i.Value),
        SymOperand s => SymbolAddress(s.Name, s.Offset),
        SlotOperand => R(o),
        _ => throw new InvalidOperationException(o.GetType().Name),
    };

    /// <summary>The two halves of an I64 operand as ALU sources.</summary>
    private (MOperand Lo, MOperand Hi) PairRM(Operand o) => o switch
    {
        RegOperand r => (Lo(r.Reg), ZeroHigh(o) ? Imm(0) : Hi(r.Reg)),
        ImmOperand i => (Imm((int)i.Value), Imm((int)(i.Value >> 32))),
        _ => throw new InvalidOperationException($"{o} is not an I64"),
    };

    private (MReg Lo, MReg Hi) Pair(Operand o)
    {
        if (o is RegOperand r)
        {
            return (Lo(r.Reg), Hi(r.Reg));
        }
        (MOperand lo, MOperand hi) = PairRM(o);
        MReg tl = Temp();
        MReg th = Temp();
        Mov(tl, lo);
        Mov(th, hi);
        return (tl, th);
    }

    private static int FWidth(IrType t) => t == IrType.F32 ? 4 : 8;

    /// <summary>
    /// The home of a floating-point virtual register: one of the x87's, never
    /// one of the XMM class. A constant's, made once by Bits from bits known
    /// everywhere, is the pool's word (PoolHome), read where it is wanted and
    /// never written.
    /// </summary>
    private MMem FHome(VReg v) => InXmm(v.Type)
        ? throw new InvalidOperationException($"{_f.Name}: {v}, of the XMM class, has no home")
        : PoolHome(v) ?? MMem.Frame(_m.Frame.FloatHome(v));

    /// <summary>The pool's word a float constant of the x87's lives in (FHome), or null.</summary>
    private MMem? PoolHome(VReg v) => PoolConstant(v);

    private MMem FHome(Operand o) => o is RegOperand r ? FHome(r.Reg) : throw new InvalidOperationException($"{o} is not a float register");

    /// <summary>A float onto the x87 stack: from its home, or from an XMM register through the scratch.</summary>
    private void Fld(Operand o)
    {
        if (InXmm(o.Type))
        {
            EmitW(MOp.Fld, FWidth(o.Type), FloatInMemory(o));
            return;
        }
        EmitW(MOp.Fld, FWidth(o.Type), FHome(o));
    }

    /// <summary>The x87's top into a float: its home, or an XMM register through the scratch.</summary>
    private void Fstp(VReg d)
    {
        if (InXmm(d.Type))
        {
            EmitW(MOp.Fstp, FWidth(d.Type), FloatScratch);
            MovF(X(d), FloatScratch, FWidth(d.Type));
            return;
        }
        EmitW(MOp.Fstp, FWidth(d.Type), FHome(d));
    }

    // (Everything of the reference kept, a device's mark among it: MMem.WithDisp.)
    private static MMem Displaced(MMem source, int delta) => source.WithDisp(delta);

    // Copy bits, not numbers: this also preserves signaling-NaN payloads and
    // avoids touching x87 state for ordinary same-width floating-point moves.
    private void CopyFloatBits(MMem destination, MMem source, int bytes)
    {
        MReg low = Temp(); Mov(low, source);
        if (bytes == 4) { Mov(destination, low); return; }
        MReg high = Temp(); Mov(high, Displaced(source, 4));
        Mov(destination, low); Mov(Displaced(destination, 4), high);
    }

    /// <summary>The memory an address operand plus displacement names.</summary>
    private MMem Address(Operand addr, long offset)
    {
        // Long mode's addresses are its own (AddressL): a symbol RIP-relative
        // or through its GOT slot, a constant address through a register
        // where thirty-two bits do not hold it.
        if (X86Mode.Long) return AddressL(addr, offset);
        int disp = checked((int)offset);
        switch (addr)
        {
            case RegOperand r when r.Type == IrType.I32:
                return new MMem(Lo(r.Reg), disp);
            case SymOperand s:
                return SymbolMem(s.Name, s.Offset + disp);
            case SlotOperand s:
                return MMem.Frame(_m.Frame.SlotOffset(s.Slot) + disp);
            case ImmOperand i:
            {
                // AN ABSOLUTE ADDRESS IS 32 BITS OF DISPLACEMENT, and on i386
                // the top half of the space is as addressable as the bottom:
                // the kernel is at 0xC0000000. The word is kept as its bits
                // (0xBFFFFFF0 is disp32 0xBFFFFFF0, which reads as a negative
                // int); only a value that is not 32 bits at all is refused.
                long at = i.Value + disp;
                if (at < int.MinValue || at > uint.MaxValue)
                {
                    Error($"the address 0x{at:X} does not fit in 32 bits");
                    return new MMem(null, 0);
                }
                return new MMem(null, unchecked((int)at));
            }
            default:
                Error($"cannot address through {addr} of type {addr.Type}");
                return new MMem(null, 0);
        }
    }

    private static bool Aliases(VReg? dest, Operand o) => dest is not null && o is RegOperand r && r.Reg == dest;

    // ---- the walk -----------------------------------------------------------

    private void Select()
    {
        foreach (Block b in _f.Blocks)
        {
            _heads[b] = _m.NewBlock(b.Label, null, b);
        }
        foreach (Block b in _f.Blocks)
        {
            foreach (Instr i in b.Instrs)
            {
                foreach (Operand o in i.Operands)
                {
                    if (o is RegOperand r)
                    {
                        _useCount.Count(r.Reg.Id);
                    }
                }
            }
        }

        // PACKED128 VALUES IN THE CLASS where they can be (Select.PackedValues),
        // found once every definition is known; spilled whole, sixteen bytes.
        // AN XMM PACKED OPERATION ON NONE OF THEM -- every one, where nothing
        // is taken -- goes through the packed registers, which then hold
        // XMM4 to XMM7 (PackedFree) and the class XMM0 to XMM3 (X86Target),
        // so neither knows of the other.
        // LONG MODE HAS NO PACKED REGISTERS: every packed operation is on
        // the class's registers (Select.PackedValues), a value taken or
        // not, so its packed state is none in every block and the class
        // keeps every XMM register; its spills are of the whole register
        // wherever a function names an operation on them.
        bool longMode = X86Mode.Long;
        // (Where it makes a value in one: a function that only fences,
        // prefetches or stores a word around the caches keeps its frame as it was.)
        if (longMode && UsesPackedValues(_f))
        {
            PackedFindValues();
            _m.XmmSpillWidth = 16;
        }
        if (!longMode)
        {
            if (_xmm32 && UsesPackedRegisters(_f)) PackedFindValues();
            if (PackedValueMode) _m.XmmSpillWidth = 16;
            if (PackedValueMode ? PackedOperationsOutside() : _xmm32 && UsesPackedRegisters(_f))
            {
                _packedXmmFirst = MFunction.XmmShared;
                _m.XmmClassCount = MFunction.XmmShared;
            }
        }

        _cur = _heads[_f.Entry];
        Emit(MOp.Prologue);
        LoadParams();

        Dictionary<Block, int>? packedIn = longMode || _automaticPacked ? null : PackedRegions(_f);
        // (A $inside copy runs in its caller's block from its first
        // instruction: every pad of it may hold lanes, as in code that owns
        // its state.)
        Dictionary<Block, bool>? dirtyIn = longMode ? null : PackedDirty(_f, _packedBase != 0 ? null : packedIn);
        foreach (Block b in _f.Blocks)
        {
            _cur = _heads[b];
            _sourceBlock = b;
            _constants.Clear();
            _packedState = packedIn?.GetValueOrDefault(b) ?? 0;
            _mmxDirty = dirtyIn?.GetValueOrDefault(b) ?? false;
            // A block begins with no packed register held: its last ended so.
            _mm.Clear();
            _xmm.Clear();
            _packedHeld = false;
            for (int n = 0; n < b.Instrs.Count; n++)
            {
                Instr i = b.Instrs[n];
                _line = i.Line;
                NoteConstant(i);
                // LONG MODE'S METHODS, where a method is not yet the family's
                // one (Select.Long.cs): its asm blocks, its fused branches and
                // its instructions.
                if (longMode)
                {
                    if (TryInlineAsmL(b.Instrs, n, out int asmTakenL))
                    {
                        n += asmTakenL - 1;
                        continue;
                    }
                    // A rotate by a constant, written as its two shifts (TryRotate).
                    if (TryRotate(b.Instrs, n, out int rotated))
                    {
                        n += rotated - 1;
                        continue;
                    }
                    if (IsCompare(i.Op) && i.Dest is not null && n + 1 < b.Instrs.Count && FusesInto(i, b.Instrs[n + 1]))
                    {
                        SelectFusedBranch(i, b.Instrs[n + 1]);
                        n++;
                        continue;
                    }
                    SelectInstrL(i);
                    continue;
                }
                PackedRegistersBefore(i);
                if (_mmxDirty && WantsX87(i))
                {
                    Emit(new MInstr(MOp.Emms) { Probed = true });
                    _mmxDirty = false;
                }
                else if (_mmxDirty && EmptiesMmx(i)) _mmxDirty = false;
                // An asm block and its results, as one (Select.InlineAsm).
                if (TryInlineAsm(b.Instrs, n, out int asmTaken))
                {
                    n += asmTaken - 1;
                    continue;
                }
                // Not where Packed128 values are the class's: their slots' bytes
                // are not in memory for a pattern to read (Select.PackedValues).
                int consumed = 0;
                if (!PackedValueMode && (TryPackedArithmetic(b.Instrs, n, out consumed) || TryPackedRounding(b.Instrs, n, out consumed)
                    || TryPackedShifts(b.Instrs, n, out consumed)
                    || TryPackedConversions(b.Instrs, n, out consumed)
                    || TryPackedFloatArithmetic(b.Instrs, n, out consumed)
                    || TryPackedDotProducts(b.Instrs, n, out consumed)
                    || TryPackedComparisons(b.Instrs, n, out consumed))
                    || TryRotate(b.Instrs, n, out consumed))
                {
                    // Their own MMX code uses mm0 and mm1.
                    PackedFlush(forget: true);
                    n += consumed - 1;
                    continue;
                }
                if (IsCompare(i.Op) && i.Dest is not null && n + 1 < b.Instrs.Count
                    && FusesInto(i, b.Instrs[n + 1]))
                {
                    PackedRegistersBefore(b.Instrs[n + 1]);
                    SelectFusedBranch(i, b.Instrs[n + 1]);
                    n++;
                    continue;
                }
                SelectInstr(i);
            }
            if (b.Terminator is null)
            {
                Error($"block {b.Label} has no terminator");
            }
        }
    }

    /// <summary>
    /// THE PARAMETERS FROM WHERE THE CONVENTION PUT THEM (Conventions.
    /// Current's plan of the function's signature), both modes: each one a
    /// register carries from its register, first thing -- the register is
    /// live from the entry to here, so nothing the allocator places before
    /// takes it -- and only then what came on the stack, each from its
    /// place above the frame's base. i386's body that keeps them all on the
    /// stack (an asm block naming it) is the convention's stack-only form:
    /// it finds them all there, as its way in pushed them (RegisterArgs.
    /// StackEntry). What moves a value of a type from a place is the
    /// mode's (ParamFromStack, ParamFromStackL); where the place is, is not.
    /// </summary>
    private void LoadParams()
    {
        bool longMode = X86Mode.Long;
        Convention convention = Conventions.Current;
        IrType[] types = new IrType[_f.Params.Count];
        for (int k = 0; k < types.Length; k++) types[k] = _f.Params[k].Type;
        CallPlan plan = convention.Arguments(types, longMode || RegisterArgs.BodyInRegisters(_f));
        for (int k = 0; k < types.Length; k++)
        {
            ArgPlace place = plan.Places[k];
            if (!place.InRegister) continue;
            VReg p = _f.Params[k];
            if (!longMode) Mov(Lo(p), MReg.Of(place.Register));
            else if (place.Kind == PlaceKind.Float) EmitW(MOp.MovF, Width(p.Type), V(p), MReg.Xmm(place.Register));
            else if (p.Type.IsInt()) MovL(V(p), MReg.Of(place.Register), Width(p.Type));
            else Error($"parameter {p} has type {p.Type}");
        }
        for (int k = 0; k < types.Length; k++)
        {
            ArgPlace place = plan.Places[k];
            if (place.InRegister) continue;
            if (longMode) ParamFromStackL(_f.Params[k], convention.StackArgumentsAt + place.Offset);
            else ParamFromStack(_f.Params[k], convention.StackArgumentsAt + place.Offset);
        }
    }

    /// <summary>i386: a parameter from its words on the stack, by its type -- a 64-bit integer's two halves, a float into the XMM class or left where it is as the x87's home.</summary>
    private void ParamFromStack(VReg p, int off)
    {
        switch (p.Type)
        {
            case IrType.I32:
                Mov(Lo(p), MMem.Frame(off));
                break;
            case IrType.I64:
                Mov(Lo(p), MMem.Frame(off));
                Mov(Hi(p), MMem.Frame(off + 4));
                break;
            case IrType.F32:
            case IrType.F64:
                // Of the XMM class, loaded from its word (a home, FamilyTarget.Homes);
                // of the x87's, that word its home.
                if (InXmm(p.Type)) MovF(X(p), MMem.Frame(off), FWidth(p.Type));
                else _m.Frame.PlaceFloatParam(p, off);
                break;
            default:
                Error($"parameter {p} has type {p.Type}");
                break;
        }
    }

    /// <summary>
    /// Registers this block has so far set to an integer constant and not
    /// redefined, so a branch on one of them can be resolved here rather
    /// than testing a register everyone can see is zero.
    /// </summary>
    private readonly Dictionary<int, long> _constants = new();

    private void NoteConstant(Instr i)
    {
        if (i.Dest is null)
        {
            return;
        }
        // A word's constant: an I32, and in long mode an I64 too.
        if (i.Op == Opcode.Copy && i.Operands[0] is ImmOperand imm && (X86Mode.Long ? i.Dest.Type.IsInt() : i.Dest.Type == IrType.I32))
        {
            _constants[i.Dest.Id] = imm.Value;
        }
        else
        {
            _constants.Remove(i.Dest.Id);
        }
    }

    private static bool IsCompare(Opcode op) => op is >= Opcode.Eq and <= Opcode.GeU or >= Opcode.FEq and <= Opcode.FGe;

    /// <summary>
    /// A compare whose only consumer is the branch right after it need not
    /// produce a 0/1: the flags go straight into the jcc.
    /// </summary>
    private bool FusesInto(Instr cmp, Instr next)
        => next.Op == Opcode.Branch && next.Operands[0] is RegOperand r && r.Reg == cmp.Dest
           && _useCount.GetValueOrDefault(r.Reg.Id) == 1;

    /// <summary>
    /// A ROTATE BY A CONSTANT, written as its two shifts and their OR --
    /// `(x >> r) | (x << (32 - r))`, each a value of one use -- is one ROR:
    /// of thirty-two bits in an I32, or in an I64 that holds a 32-bit value
    /// (masked before and after, or known to have a zero upper half); and
    /// in long mode of a whole word, the counts making sixty-four. Both
    /// modes; an arithmetic right shift is no rotate's.
    /// </summary>
    private bool TryRotate(List<Instr> instructions, int at, out int consumed)
    {
        consumed = 0;
        bool SingleUse(Instr i) => i.Dest is { } d && _useCount.GetValueOrDefault(d.Id) == 1
            && _definitions.TryGetValue(d, out Instr? definition) && ReferenceEquals(definition, i);
        bool Input(Instr i, VReg? r) => i.Operands.Count == 2 && i.Operands[0] is RegOperand operand && operand.Reg == r;
        bool Mask(Instr i) => i.Op == Opcode.And && i.Dest?.Type == IrType.I64
            && i.Operands.Count == 2 && i.Operands[1] is ImmOperand { Value: 4294967295 };
        bool Combine(Instr i, VReg? a, VReg? b) => i.Op == Opcode.Or && i.Operands.Count == 2
            && i.Operands[0] is RegOperand x && i.Operands[1] is RegOperand y
            && ((x.Reg == a && y.Reg == b) || (x.Reg == b && y.Reg == a));
        bool IsRight(Instr i, bool wide) => i.Op == Opcode.ShrU || (wide && i.Op == Opcode.ShrS);
        bool ShiftPair(Instr a, Instr b, bool wide) =>
            (a.Op == Opcode.Shl && IsRight(b, wide)) || (IsRight(a, wide) && b.Op == Opcode.Shl);

        VReg? source = null;
        Instr right, left, result;
        if (at + 5 < instructions.Count && Mask(instructions[at]) && Mask(instructions[at + 2])
            && instructions[at].Operands[0] is RegOperand first
            && instructions[at + 2].Operands[0] is RegOperand second && first.Reg == second.Reg
            && first.Type == IrType.I64)
        {
            right = instructions[at + 1]; left = instructions[at + 3]; result = instructions[at + 5];
            if (right.Op == Opcode.Shl) (right, left) = (left, right);
            if (right.Op is not (Opcode.ShrS or Opcode.ShrU) || left.Op != Opcode.Shl
                || !Input(instructions[at + 1], instructions[at].Dest)
                || !Input(instructions[at + 3], instructions[at + 2].Dest)
                || !Combine(instructions[at + 4], right.Dest, left.Dest)
                || !Mask(result) || !Input(result, instructions[at + 4].Dest)) return false;
            source = first.Reg;
            consumed = 6;
        }
        else if (at + 3 < instructions.Count && ShiftPair(instructions[at], instructions[at + 1], true)
            && instructions[at].Dest?.Type == IrType.I64
            && instructions[at].Operands[0] is RegOperand shared && ZeroHigh(shared)
            && Input(instructions[at + 1], shared.Reg)
            && Combine(instructions[at + 2], instructions[at].Dest, instructions[at + 1].Dest)
            && Mask(instructions[at + 3]) && Input(instructions[at + 3], instructions[at + 2].Dest))
        {
            right = instructions[at]; left = instructions[at + 1]; result = instructions[at + 3];
            if (right.Op == Opcode.Shl) (right, left) = (left, right);
            source = shared.Reg;
            consumed = 4;
        }
        // (Long mode's word rotates whole: the same three instructions of
        // an I64, their counts making sixty-four.)
        else if (at + 2 < instructions.Count && ShiftPair(instructions[at], instructions[at + 1], false)
            && (instructions[at].Dest?.Type == IrType.I32 || X86Mode.Long && instructions[at].Dest?.Type == IrType.I64)
            && instructions[at].Operands[0] is RegOperand first32
            && Input(instructions[at + 1], first32.Reg)
            && Combine(instructions[at + 2], instructions[at].Dest, instructions[at + 1].Dest))
        {
            right = instructions[at]; left = instructions[at + 1]; result = instructions[at + 2];
            if (right.Op == Opcode.Shl) (right, left) = (left, right);
            source = first32.Reg;
            consumed = 3;
        }
        else return false;
        // Thirty-two bits rotate, but the three-instruction form of a long
        // mode word: the masked forms above are a 32-bit value's in an I64.
        int bits = consumed == 3 && result.Dest?.Type == IrType.I64 ? 64 : 32;
        if (right.Operands[1] is not ImmOperand rightCount || left.Operands[1] is not ImmOperand leftCount
            || rightCount.Value < 1 || rightCount.Value > bits - 1 || leftCount.Value != bits - rightCount.Value)
            return false;
        for (int n = at; n < at + consumed - 1; n++)
            if (!SingleUse(instructions[n]) || instructions[n].Dest == source
                || instructions[n].Dest?.Type != result.Dest?.Type) return false;
        if (source.Type != result.Dest?.Type) return false;
        NoteConstant(result);
        _line = result.Line;
        if (X86Mode.Long)
        {
            // One register: a 32-bit rotate of it clears its upper half, as
            // the masks said (an I64 holding a 32-bit value), and a word's
            // rotates the whole.
            int width = bits / 8;
            MReg to = V(result.Dest!);
            MovW(to, V(source), width);
            EmitW(MOp.Ror, width, to, Imm(rightCount.Value));
            return true;
        }
        Mov(Lo(result.Dest!), Lo(source));
        Emit(MOp.Ror, Lo(result.Dest!), Imm(rightCount.Value));
        if (result.Dest!.Type == IrType.I64) Mov(Hi(result.Dest), Imm(0));
        return true;
    }

    /// <summary>
    /// THE OPCODES WHOSE CASE BELOW SERVES LONG MODE TOO. Long mode comes here
    /// for what its own dispatch (SelectInstrL) has no case of; an opcode
    /// whose case is still i386's alone is refused there, never selected as
    /// i386 would select it. The list grows as cases are made the family's,
    /// and is gone when they all are.
    /// </summary>
    private static bool BothModes(Opcode op)
        => op is Opcode.LoadRef or Opcode.Neg or Opcode.Not or Opcode.ByteSwap or Opcode.Fence or Opcode.CompilerFence or Opcode.Jump or Opcode.Unreachable
            or Opcode.Trap or Opcode.Pause or Opcode.Shl or Opcode.ShrS or Opcode.ShrU or Opcode.SExt8 or Opcode.SExt16 or Opcode.ZExt8
            or Opcode.ZExt16 or Opcode.Branch or (>= Opcode.Eq and <= Opcode.GeU) or Opcode.ArrayLength or Opcode.InitArrayLength
            or Opcode.LabelAddr or Opcode.StackPointer or Opcode.FramePointer or Opcode.Trunc64 or Opcode.SExt32 or Opcode.ZExt32
            or Opcode.Add or Opcode.Sub or Opcode.And or Opcode.Or or Opcode.Xor or Opcode.Mul or Opcode.Copy
            or (>= Opcode.AtomicSwap and <= Opcode.AtomicCas) or Opcode.FAdd or Opcode.FSub or Opcode.FMul or Opcode.FDiv or Opcode.FNeg
            or Opcode.FSqrt or (>= Opcode.FEq and <= Opcode.FGe) or Opcode.FConv or Opcode.Bits or Opcode.Load or Opcode.Store or Opcode.DivS or Opcode.DivU or Opcode.RemS or Opcode.RemU or Opcode.MemCopy or Opcode.MemSet
            or Opcode.IToF or Opcode.UToF or Opcode.Switch or Opcode.FToI or Opcode.FToU;

    private void SelectInstr(Instr i)
    {
        if (X86Mode.Long && !BothModes(i.Op))
        {
            Error($"unsupported opcode {i.Op}");
            return;
        }
        switch (i.Op)
        {
            case Opcode.Copy:
                SelectCopy(i);
                break;
            case Opcode.Add:
            case Opcode.Sub:
            case Opcode.And:
            case Opcode.Or:
            case Opcode.Xor:
                SelectAlu(i);
                break;
            case Opcode.Mul:
                SelectMul(i);
                break;
            case Opcode.DivS:
            case Opcode.DivU:
            case Opcode.RemS:
            case Opcode.RemU:
                SelectDiv(i);
                break;
            case Opcode.Shl:
            case Opcode.ShrS:
            case Opcode.ShrU:
                SelectShift(i);
                break;
            case Opcode.Neg:
            case Opcode.Not:
                SelectUnary(i);
                break;
            case Opcode.ByteSwap:
            {
                VReg d = i.Dest!;
                if (!Pairs(d.Type))
                {
                    // One register: long mode's processor has BSWAP, of
                    // either width; i386's may be a 386 (ByteSwapWord).
                    int w = WordOf(d.Type);
                    MovW(Lo(d), RM(i.Operands[0], w), w);
                    if (X86Mode.Long) EmitW(MOp.Bswap, w, Lo(d)); else ByteSwapWord(Lo(d));
                }
                else
                {
                    // Snapshot both halves before assigning either one:
                    // reversing an I64 also exchanges its low/high words.
                    var source = PairRM(i.Operands[0]);
                    MReg low = Temp(), high = Temp();
                    Mov(low, source.Hi); Mov(high, source.Lo);
                    ByteSwapWord(low); ByteSwapWord(high);
                    Mov(Lo(d), low); Mov(Hi(d), high);
                }
                break;
            }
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
                SelectCompare(i);
                break;
            case Opcode.FAdd:
            case Opcode.FSub:
            case Opcode.FMul:
            case Opcode.FDiv:
                if (InXmm(i.Dest!.Type)) SseAlu(i);
                else SelectFloatAlu(i);
                break;
            case Opcode.FNeg:
                if (InXmm(i.Dest!.Type))
                {
                    SseNeg(i);
                    break;
                }
                Fld(i.Operands[0]);
                Emit(MOp.Fchs);
                Fstp(i.Dest!);
                break;
            case Opcode.FSqrt:
                if (InXmm(i.Dest!.Type))
                {
                    SseSqrt(i);
                    break;
                }
                Fld(i.Operands[0]);
                Emit(MOp.Fsqrt);
                Fstp(i.Dest!);
                break;
            case Opcode.FEq:
            case Opcode.FNe:
            case Opcode.FLt:
            case Opcode.FLe:
            case Opcode.FGt:
            case Opcode.FGe:
                SelectFloatCompare(i);
                break;
            case Opcode.SExt8:
            case Opcode.SExt16:
            case Opcode.ZExt8:
            case Opcode.ZExt16:
                SelectNarrow(i);
                break;
            // BETWEEN AN I32 AND AN I64. On i386 the I64 is a pair: its low
            // word taken, or a high word made. In long mode it is the one
            // register: a 32-bit move clears the upper half -- which IS the
            // truncation's result as an I32 and the zero extension -- and
            // MOVSXD fills it with the sign.
            case Opcode.Trunc64:
                if (X86Mode.Long) MovW(Lo(i.Dest!), RM(i.Operands[0], 4), 4);
                else Mov(Lo(i.Dest!), PairRM(i.Operands[0]).Lo);
                break;
            case Opcode.SExt32:
            {
                if (X86Mode.Long)
                {
                    if (i.Operands[0] is ImmOperand sextImm) LoadConstant(Lo(i.Dest!), unchecked((int)sextImm.Value), 8);
                    else EmitW(MOp.Movsx, 4, Lo(i.Dest!), R(i.Operands[0]));
                    break;
                }
                Mov(Lo(i.Dest!), RM(i.Operands[0]));
                Mov(Hi(i.Dest!), Lo(i.Dest!));
                Emit(MOp.Sar, Hi(i.Dest!), Imm(31));
                break;
            }
            case Opcode.ZExt32:
                if (X86Mode.Long)
                {
                    MovW(Lo(i.Dest!), RM(i.Operands[0], 4), 4);
                    break;
                }
                // A move of zero rather than xor: the allocator then knows the
                // half is a constant it can remake instead of spilling, and
                // the peephole turns what survives into xor anyway.
                Mov(Lo(i.Dest!), RM(i.Operands[0]));
                Mov(Hi(i.Dest!), Imm(0));
                break;
            case Opcode.FConv:
                if (InXmm(i.Dest!.Type) && InXmm(i.Operands[0].Type))
                {
                    SseConvert(i);
                    break;
                }
                Fld(i.Operands[0]);
                Fstp(i.Dest!);
                break;
            case Opcode.IToF:
            case Opcode.UToF:
                // A signed integer of one register to a float of the XMM class
                // is the one instruction. An unsigned one is long mode's own
                // (a 64-bit conversion, halved where its top bit is set), and
                // i386's the x87's with its pairs.
                if (i.Op == Opcode.IToF && InXmm(i.Dest!.Type) && !Pairs(i.Operands[0].Type)) SseFromInt(i);
                else if (X86Mode.Long) SelectUnsignedToFloat(i);
                else SelectIntToFloat(i);
                break;
            case Opcode.FToI:
            case Opcode.FToU:
                // To thirty-two bits from the XMM class: the truncating
                // instruction, and the classification only where it answered
                // "indefinite". To sixty-four bits: long mode's own, from the
                // float's bits; i386's the x87's.
                if (i.Dest!.Type == IrType.I32 && InXmm(i.Operands[0].Type))
                {
                    if (i.Op == Opcode.FToI) SseToInt(i);
                    else SseToUInt(i);
                }
                else if (X86Mode.Long) SelectFloatToInteger(i);
                else SelectFloatToInt(i);
                break;
            case Opcode.Bits:
                SelectBits(i);
                break;
            case Opcode.Load:
                SelectLoad(i);
                break;
            case Opcode.LoadRef:
                SelectLoadRef(i);
                break;
            case Opcode.ArrayLength:
                MovW(Lo(i.Dest!), Address(i.Operands[0], Target.Current.ArrayCountOffset), WordOf(i.Dest!.Type));
                break;
            case Opcode.InitArrayLength:
            {
                int w = WordOf(i.Operands[1].Type);
                MovW(Address(i.Operands[0], Target.Current.ArrayCountOffset), RM(i.Operands[1], w), w);
                break;
            }
            case Opcode.Store:
                SelectStore(i);
                break;
            case Opcode.MemCopy:
                SelectMemCopy(i);
                break;
            case Opcode.MemSet:
                if (PackedValueMemSet(i)) break;
                // (Long mode: a small clear of known length as stores, any other by the string instructions.)
                if (X86Mode.Long)
                {
                    if (!SmallSetL(i)) SelectMemSet(i);
                    break;
                }
                if (SelectFrameSet(i)) break;
                SelectMemSet(i);
                break;
            case Opcode.AtomicSwap:
            case Opcode.AtomicAdd:
            case Opcode.AtomicAnd:
            case Opcode.AtomicOr:
            case Opcode.AtomicXor:
            case Opcode.AtomicCas:
                SelectAtomic(i);
                break;
            case Opcode.Fence:
                // MFENCE where every processor has it; a locked OR of the stack's top word where one may not.
                Emit(X86Mode.Long ? MOp.Mfence : MOp.LockOrEsp);
                break;
            case Opcode.CompilerFence:
                // TSO: loads are not passed by later loads or stores, nor
                // stores by earlier ones. Nothing is encoded; the mark keeps
                // the passes after this one from moving accesses across it.
                Emit(MOp.CompilerFence);
                break;
            case Opcode.Call:
            case Opcode.CallIndirect:
                SelectCall(i);
                break;
            case Opcode.Ret:
                SelectRet(i);
                break;
            case Opcode.Jump:
                Jmp(_heads[i.Targets[0]]);
                break;
            case Opcode.Branch:
                SelectBranch(i);
                break;
            case Opcode.Switch:
                SelectSwitch(i);
                break;
            case Opcode.Unreachable:
                // UD2 where every processor has it. i386's may be a 486, which
                // has none: a breakpoint trap is the loudest thing it has.
                Emit(X86Mode.Long ? MOp.Ud2 : MOp.Int3);
                break;
            case Opcode.Unwind:
                SelectUnwind(i);
                break;
            case Opcode.LabelAddr:
                // The block's address: a constant the image is linked with, and
                // in long mode RIP-relative, as every address of the image is.
                if (X86Mode.Long) Emit(MOp.Lea, Lo(i.Dest!), new MMem(null, 0) { Label = _heads[i.Targets[0]] });
                else Mov(Lo(i.Dest!), MImm.Of(_heads[i.Targets[0]]));
                break;
            case Opcode.StackPointer:
                Mov(Lo(i.Dest!), Esp);
                break;
            case Opcode.FramePointer:
                Mov(Lo(i.Dest!), Ebp);
                break;
            case Opcode.Syscall:
                SelectSyscall(i);
                break;
            case Opcode.Trap:
                // A breakpoint the program may run on from: marked, so that
                // nothing before it is taken for dead (Peephole.BeforeTrap).
                Emit(MOp.Int3, new MImm(1));
                break;
            case Opcode.Pause:
                Emit(MOp.Pause);
                break;
            default:
                Error($"unsupported opcode {i.Op}");
                break;
        }
    }

    // ---- moves --------------------------------------------------------------

    private void SelectCopy(Instr i)
    {
        if (PackedValueCopy(i)) return;
        VReg d = i.Dest!;
        Operand src = i.Operands[0];
        switch (d.Type)
        {
            // One register: a frame slot's address by LEA in both modes; what
            // else long mode copies is its own way with constants and
            // symbols (CopyWordL).
            case IrType.I32:
            case IrType.I64 when X86Mode.Long:
                if (src is SlotOperand s)
                {
                    Emit(MOp.Lea, Lo(d), MMem.Frame(_m.Frame.SlotOffset(s.Slot)));
                }
                else if (X86Mode.Long)
                {
                    CopyWordL(d, src);
                }
                else
                {
                    Mov(Lo(d), RM(src));
                }
                break;
            case IrType.I64:
            {
                (MOperand lo, MOperand hi) = PairRM(src);
                Mov(Lo(d), lo);
                Mov(Hi(d), hi);
                break;
            }
            default:
                if (src is RegOperand r && r.Reg == d)
                {
                    break;
                }
                if (InXmm(d.Type))
                {
                    if (src is ImmOperand) SseFromBits(d, src);
                    else SseCopy(d, src);
                    break;
                }
                CopyFloatBits(FHome(d), FHome(src), FWidth(d.Type));
                break;
        }
    }

    // ---- integer arithmetic ---------------------------------------------------

    private static MOp AluOp(Opcode op) => op switch
    {
        Opcode.Add => MOp.Add,
        Opcode.Sub => MOp.Sub,
        Opcode.And => MOp.And,
        Opcode.Or => MOp.Or,
        _ => MOp.Xor,
    };

    /// <summary>
    /// The destination registers for a result, or fresh temporaries when the
    /// IR reuses a source register as the destination in a way the
    /// two-address form would clobber. Returns whether temporaries were used;
    /// the caller then moves them into place.
    /// </summary>
    private (MReg Lo, MReg Hi, bool Temp) DestPair(Instr i, int firstSource = 1)
    {
        VReg d = i.Dest!;
        bool clobbers = false;
        for (int k = firstSource; k < i.Operands.Count; k++)
        {
            clobbers |= Aliases(d, i.Operands[k]);
        }
        if (clobbers)
        {
            return (Temp(), Pairs(d.Type) ? Temp() : Lo(d), true);
        }
        return (Lo(d), Pairs(d.Type) ? Hi(d) : Lo(d), false);
    }

    private void Commit(Instr i, (MReg Lo, MReg Hi, bool Temp) dest)
    {
        if (!dest.Temp)
        {
            return;
        }
        MovW(Lo(i.Dest!), dest.Lo, WordOf(i.Dest!.Type));
        if (Pairs(i.Dest!.Type))
        {
            Mov(Hi(i.Dest!), dest.Hi);
        }
    }

    private void SelectAlu(Instr i)
    {
        var dest = DestPair(i);
        MOp op = AluOp(i.Op);
        if (i.Op == Opcode.Add && Pairs(i.Dest!.Type))
        {
            _rangeVisits = 0;
            int leftBits = UnsignedBits(i.Operands[0]), rightBits = UnsignedBits(i.Operands[1]);
            if (Math.Max(leftBits, rightBits) + 1 <= 32)
            {
                // Both unsigned inputs and their complete sum fit one word.
                // Merely knowing each input fits is insufficient: that case
                // can still carry and must keep the ordinary ADD/ADC pair.
                Mov(dest.Lo, PairRM(i.Operands[0]).Lo);
                Emit(MOp.Add, dest.Lo, PairRM(i.Operands[1]).Lo);
                Mov(dest.Hi, Imm(0));
                Commit(i, dest);
                return;
            }
        }
        if (i.Op == Opcode.And && i.Dest!.Type.IsInt())
        {
            Operand value = i.Operands[0], maskOperand = i.Operands[1];
            if (value is ImmOperand) (value, maskOperand) = (maskOperand, value);
            if (maskOperand is ImmOperand mask)
            {
                _rangeVisits = 0;
                int bits = Math.Min(i.Dest.Type.Bytes() * 8, UnsignedBits(value));
                ulong possible = bits == 64 ? ulong.MaxValue : (1UL << bits) - 1;
                if ((unchecked((ulong)mask.Value) & possible) == possible)
                {
                    if (!Pairs(i.Dest.Type)) MovW(dest.Lo, RM(value, WordOf(i.Dest.Type)), WordOf(i.Dest.Type));
                    else
                    {
                        var pair = PairRM(value);
                        Mov(dest.Lo, pair.Lo); Mov(dest.Hi, pair.Hi);
                    }
                    Commit(i, dest);
                    return;
                }
            }
        }
        if (!Pairs(i.Dest!.Type))
        {
            int w = WordOf(i.Dest.Type);
            // AN ADDRESS PLUS A CONSTANT, OR TWO REGISTERS ADDED, IS ONE LEA
            // and no move, where a register is an address's width (long
            // mode's I64): the three-operand form x86 has always had. (An
            // I32's, and i386's, are made of the move and the add by
            // AddressFold where they are an address's.)
            if (op == MOp.Add && w == 8 && !dest.Temp && i.Operands[0] is RegOperand ar && !Aliases(i.Dest, i.Operands[0]))
            {
                if (i.Operands[1] is ImmOperand bi && bi.Value is >= int.MinValue and <= int.MaxValue)
                {
                    Emit(MOp.Lea, dest.Lo, new MMem(Lo(ar.Reg), (int)bi.Value));
                    return;
                }
                if (i.Operands[1] is RegOperand br)
                {
                    Emit(MOp.Lea, dest.Lo, new MMem(Lo(ar.Reg), 0) { Index = Lo(br.Reg) });
                    return;
                }
            }
            BitOrAlu(op, dest.Lo, RM(i.Operands[0], w), RM(i.Operands[1], w), w);
        }
        else
        {
            (MOperand alo, MOperand ahi) = PairRM(i.Operands[0]);
            (MOperand blo, MOperand bhi) = PairRM(i.Operands[1]);
            if (op is MOp.And or MOp.Or or MOp.Xor)
            {
                BitOrAlu(op, dest.Lo, alo, blo, 4);
                BitOrAlu(op, dest.Hi, ahi, bhi, 4);
            }
            else
            {
                // An addition's constant on the left goes right, where the
                // rule below looks for it.
                if (op == MOp.Add && alo is MImm { IsPlain: true, Value: 0 } && blo is not MImm)
                {
                    (alo, blo) = (blo, alo);
                    (ahi, bhi) = (bhi, ahi);
                }
                // A LOW WORD OF ZERO CARRIES NOTHING (or borrows nothing): `x +
                // 0x1_0000_0000L` is the low word as it was and the high one
                // added, where ADD of 0 then ADC wrote the low word for no
                // reason and tied the high half to its flags.
                if (op is MOp.Add or MOp.Sub && blo is MImm { IsPlain: true, Value: 0 })
                {
                    Mov(dest.Lo, alo);
                    Mov(dest.Hi, ahi);
                    if (bhi is not MImm { IsPlain: true, Value: 0 }) Emit(op, dest.Hi, bhi);
                    Commit(i, dest);
                    return;
                }
                Mov(dest.Lo, alo);
                Mov(dest.Hi, ahi);
                Emit(op, dest.Lo, blo);
                MOp hiOp = op == MOp.Add ? MOp.Adc : op == MOp.Sub ? MOp.Sbb : op;
                Emit(hiOp, dest.Hi, bhi);
            }
        }
        Commit(i, dest);
    }

    // IR bitwise operations do not expose flags. In particular, an I64 mask
    // may have an identity/absorbing half even when the whole mask does not.
    // Do not apply these rules to add/sub: the high half consumes carry.
    // One register of `width` bytes. (An immediate of eight is thirty-two
    // bits sign-extended, RM: all ones is -1 there too, and zero zero.)
    private void BitOrAlu(MOp op, MReg dest, MOperand left, MOperand right, int width)
    {
        if (op is MOp.And or MOp.Or or MOp.Xor)
        {
            if (left is MImm { IsPlain: true } && right is not MImm) (left, right) = (right, left);
            if (right is MImm { IsPlain: true } imm)
            {
                int mask = unchecked((int)imm.Value);
                if ((op == MOp.And && mask == 0) || (op == MOp.Or && mask == -1))
                { MovW(dest, Imm(mask), width); return; }
                if ((op == MOp.And && mask == -1) || (op is MOp.Or or MOp.Xor && mask == 0))
                { MovW(dest, left, width); return; }
                if (op == MOp.Xor && mask == -1)
                { MovW(dest, left, width); EmitW(MOp.Not, width, dest); return; }
            }
        }
        MovW(dest, left, width);
        EmitW(op, width, dest, right);
    }

    // Structural facts only: no assumption about mutable memory contents or
    // signed ranges. A multiply-defined register (including a parameter
    // assigned again) is unknown. Depth bounds make cycles conservative.
    private bool ZeroHigh(Operand operand, int depth = 0)
    {
        if (operand is ImmOperand immediate) return immediate.Value >= 0 && immediate.Value <= uint.MaxValue;
        if (depth == 0 && operand is RegOperand candidate
            && _definitions.TryGetValue(candidate.Reg, out Instr? unique) && unique is null)
        {
            _rangeVisits = 0;
            return UnsignedBits(operand) <= 32;
        }
        if (depth >= 8 || operand is not RegOperand register
            || !_definitions.TryGetValue(register.Reg, out Instr? def) || def is null) return false;
        if (def.Op == Opcode.ZExt32) return true;
        if (def.Op == Opcode.Load && !def.Signed && def.Size <= 4) return true;
        if (def.Op is Opcode.Shl or Opcode.Add or Opcode.ShrS)
        {
            _rangeVisits = 0;
            return UnsignedBits(operand) <= 32;
        }
        if (def.Op == Opcode.And && def.Operands.Count == 2)
            return ZeroHigh(def.Operands[0], depth + 1) || ZeroHigh(def.Operands[1], depth + 1);
        if (def.Op is Opcode.Or or Opcode.Xor && def.Operands.Count == 2)
            return ZeroHigh(def.Operands[0], depth + 1) && ZeroHigh(def.Operands[1], depth + 1);
        return def.Op == Opcode.ShrU && def.Dest?.Type == IrType.I64
            && def.Operands.Count == 2 && def.Operands[1] is ImmOperand shift && (shift.Value & 63) >= 32;
    }

    // Conservative unsigned upper bound, expressed as occupied bits. Unknown
    // values use 64. Every definition contributes to a register's bound;
    // parameters include an unknown entry value even when assigned later.
    private int UnsignedBits(Operand operand, int depth = 0)
    {
        if (operand is ImmOperand imm)
        {
            if (imm.Value < 0) return 64;
            ulong value = (ulong)imm.Value;
            int bits = 0;
            while (value != 0) { bits++; value >>= 1; }
            return bits;
        }
        if (depth >= 8 || ++_rangeVisits > 256 || operand is not RegOperand r
            || _f.Params.Contains(r.Reg) || !_definitions.TryGetValue(r.Reg, out Instr? only)) return 64;
        if (only is not null) return Math.Max(0, DefinitionBits(only, depth));
        int bound = 0;
        List<Instr> definitions = _rangeDefinitions[r.Reg];
        foreach (Instr definition in definitions)
        {
            bound = Math.Max(bound, DefinitionBits(definition, depth));
            if (bound == 64) break;
        }
        return bound;
    }

    private int DefinitionBits(Instr def, int depth)
    {
        if (def.Op == Opcode.Load && !def.Signed && def.Size is 1 or 2 or 4 or 8)
            return def.Size * 8;
        if (def.Op == Opcode.ZExt8) return 8;
        if (def.Op == Opcode.ZExt16) return 16;
        if (def.Op == Opcode.ZExt32) return Math.Min(32, UnsignedBits(def.Operands[0], depth + 1));
        if (def.Op == Opcode.Copy && def.Operands[0].Type == def.Dest?.Type)
            return UnsignedBits(def.Operands[0], depth + 1);
        if (def.Operands.Count != 2 || def.Dest?.Type != IrType.I64) return 64;
        int left = UnsignedBits(def.Operands[0], depth + 1);
        if ((def.Op == Opcode.ShrU || (def.Op == Opcode.ShrS && left <= 63))
            && def.Operands[1] is ImmOperand shift)
            return Math.Max(0, left - (int)(shift.Value & 63));
        if (def.Op == Opcode.Shl && def.Operands[1] is ImmOperand leftShift)
            return left == 0 ? 0 : Math.Min(64, left + (int)(leftShift.Value & 63));
        int right = UnsignedBits(def.Operands[1], depth + 1);
        return def.Op switch
        {
            Opcode.And => Math.Min(left, right),
            Opcode.Or or Opcode.Xor => Math.Max(left, right),
            Opcode.Add => Math.Min(64, Math.Max(left, right) + 1),
            Opcode.Mul => left == 0 || right == 0 ? 0 : Math.Min(64, left + right),
            _ => 64,
        };
    }

    /// <summary>
    /// `dest = src * factor`, 32 bits wrapping, as the processor --cpu names
    /// runs it best: IMUL, or shifts, LEAs, adds and subtracts where those
    /// are quicker -- the same product modulo 2^32 (2^64 at a width of eight,
    /// in long mode, where every step is written at the width: a 32-bit LEA
    /// clears the register's upper half as a 32-bit move does), and nothing reads the
    /// flags of a multiplication selected here (a checked one is
    /// CheckedArith's). IMUL r, r, imm is 10 and unpaired on a Pentium (and
    /// AP-500 replaces one with six simple instructions); 2 or 3 on the K6,
    /// whose manual keeps IMUL wherever the shifts and adds would take 3
    /// clocks or more (AMD 21924, "Use integer multiply over shift-add
    /// sequences"); 4 on a Pentium Pro; on a 486 about 10 plus the bits of
    /// the constant, 13 to 42, where a shift is 2 clocks and a LEA with an
    /// index 2 (AP-500), and each step waits on the last; the K7's IMUL is 4
    /// and the K8's 3, a scaled LEA 2 on both (Agner Fog's tables). So at most
    /// 5, 2, 3 or 5 instructions replace it on the Pentium, the K6, the
    /// Pentium Pro and the 486 -- on a 486, 7 to 9 clocks at worst -- 4 on the
    /// Geode LX, whose IMUL by an immediate is 4 to 7 clocks and every step of a
    /// recipe (LEA, a left shift, ADD, SUB) one (AMD 33234, Table 8-26) -- and 2 on
    /// the K7, 1 on the K8.
    /// The forms: n * 2^k, with n one of 1; 3, 5, 9 (one LEA); their
    /// products two at a time (two); 1 + {2,4,8} * {3,5,9} (two: 7, 11, 13,
    /// 19, 21, 25, 37, 41, 73); 2^j - 1 (a move, a shift and a subtract);
    /// 2^j + 1 (a move, a shift and an add); the shift by k last, and a
    /// negation for a negative factor. A source that is the destination is
    /// copied first where the recipe reads it after writing the destination:
    /// before the two LEAs of 1 + b * a, where the copy is one instruction
    /// more, and in place of the move of 2^j +- 1, where it is not.
    /// </summary>
    private void MulByConstant(MReg dest, MReg src, int factor, int width)
    {
        int limit = CpuModel.K6 ? 2 : CpuModel.K8 ? 1 : CpuModel.K7 ? 2 : CpuModel.P5 ? 5 : CpuModel.Scalar ? 5 : CpuModel.GeodeLx ? 4 : 3;
        long c = Math.Abs((long)factor);
        bool negate = factor < 0;
        if (c == 0)
        {
            MovW(dest, Imm(0), width);
            return;
        }
        int k = 0;
        while ((c & 1) == 0) { c >>= 1; k++; }
        static int Scale(long n) => n is 3 or 5 or 9 ? (int)n - 1 : 0;
        // The odd part's recipe and its instructions.
        int body; int kind = -1; long a = 0, b = 0; int j = 0;
        if (c == 1) { body = 0; kind = 0; }
        else if (Scale(c) != 0) { body = 1; kind = 1; a = c; }
        else
        {
            body = int.MaxValue;
            foreach (long x in new long[] { 3, 5, 9 })
                foreach (long y in new long[] { 3, 5, 9 })
                    if (x * y == c && body > 2) { body = 2; kind = 2; a = x; b = y; }
            foreach (long x in new long[] { 3, 5, 9 })
                foreach (long y in new long[] { 2, 4, 8 })
                    if (1 + y * x == c && body > 2) { body = 2; kind = 3; a = x; b = y; }
            for (int t = 2; t < 31 && body > 2; t++)
            {
                if (c == (1L << t) - 1) { body = 3; kind = 4; j = t; }
                else if (c == (1L << t) + 1) { body = 3; kind = 5; j = t; }
            }
        }
        // The recipes that read the source after writing the destination.
        bool copies = dest.Id == src.Id && kind >= 3;
        // (Two LEAs with the source's copy before them are three instructions.
        // A move, a shift and an add are three whichever register is moved:
        // the source's copy takes the place of the move into the destination,
        // which holds the source already.)
        int cost = body == int.MaxValue ? int.MaxValue : body + (k > 0 ? 1 : 0) + (negate ? 1 : 0) + (copies && kind == 3 ? 1 : 0);
        // LONG MODE'S PROCESSORS, BY LATENCY: each step waits on the last, so
        // a recipe is its steps' clocks added, and it replaces IMUL only
        // where that is less than IMUL's. The K8 (and the baseline tuned as
        // it): IMUL three clocks at 32 bits and four at 64, a LEA with an
        // index two, a shift, an add or a move one -- AMD 25112 8.2: a
        // replacement only at two clocks or fewer for 32 bits, three for 64.
        // The K10 the same (Agner Fog's instruction tables, as all of what
        // follows). The Core line and the levels tuned as it: IMUL three --
        // five at 64 bits on the Core 2 -- and a LEA of a base and a scaled
        // index one. The Pentium 4's sixty-four-bit Nocona: IMUL ten, a LEA
        // with an index three and a half, the rest one.
        if (X86Mode.Long)
        {
            // (Nocona's three and a half counted as four: whole clocks, and never a recipe that is not quicker.)
            int lea = CpuModel.IntelCore || CpuModel.LevelAboveBaseline ? 1 : CpuModel.NetBurst ? 4 : 2;
            int imul = CpuModel.NetBurst ? 10 : CpuModel.Core2 && width == 8 ? 5 : CpuModel.IntelCore || CpuModel.LevelAboveBaseline ? 3
                : width == 8 ? 4 : 3;
            // The odd part: a move; one LEA; two, and the source's copy before
            // them where the second reads it after the first wrote; a move, a
            // shift and an add or a subtract -- or, the source being the
            // destination, its copy beside the shift and then the add: two.
            int clocks = kind switch { 0 => 1, 1 => lea, 2 => 2 * lea, 3 => 2 * lea + (copies ? 1 : 0), 4 or 5 => copies ? 2 : 3, _ => int.MaxValue };
            if (clocks != int.MaxValue) clocks += (k > 0 ? 1 : 0) + (negate ? 1 : 0);
            cost = clocks < imul ? 0 : int.MaxValue;
        }
        if (cost > limit)
        {
            EmitW(MOp.Imul3, width, dest, src, Imm(factor));
            return;
        }
        MMem Scaled(MReg? baseReg, MReg index, long n) => new(baseReg, 0) { Index = index, Scale = (int)n };
        // The source read after the destination is written (a subtract, an
        // add, the second LEA's base): one register for both is copied first.
        if (copies)
        {
            MReg copy = Temp();
            MovW(copy, src, width);
            src = copy;
        }
        switch (kind)
        {
            case 0:
                MovW(dest, src, width);
                break;
            case 1:
                EmitW(MOp.Lea, width, dest, Scaled(src, src, Scale(a)));
                break;
            case 2:
                EmitW(MOp.Lea, width, dest, Scaled(src, src, Scale(a)));
                EmitW(MOp.Lea, width, dest, Scaled(dest, dest, Scale(b)));
                break;
            case 3:
                // c = 1 + b * a: dest = a * src, then src + dest * b.
                EmitW(MOp.Lea, width, dest, Scaled(src, src, Scale(a)));
                EmitW(MOp.Lea, width, dest, Scaled(src, dest, b));
                break;
            // (The source copied because it is the destination: the
            // destination holds it already, and no move is written into it.)
            case 4:
                if (!copies) MovW(dest, src, width);
                EmitW(MOp.Shl, width, dest, Imm(j));
                EmitW(MOp.Sub, width, dest, src);
                break;
            case 5:
                if (!copies) MovW(dest, src, width);
                EmitW(MOp.Shl, width, dest, Imm(j));
                EmitW(MOp.Add, width, dest, src);
                break;
        }
        if (k == 1) EmitW(MOp.Add, width, dest, dest);
        else if (k > 1) EmitW(MOp.Shl, width, dest, Imm(k));
        if (negate) EmitW(MOp.Neg, width, dest);
    }

    private void SelectMul(Instr i)
    {
        var dest = DestPair(i);
        if (!Pairs(i.Dest!.Type))
        {
            // One register. By a constant an IMUL's immediate holds (any of
            // an I32's; thirty-two bits sign-extended of long mode's I64),
            // as the processor runs it best (MulByConstant); the constant on
            // the left is the same product.
            int w = WordOf(i.Dest.Type);
            Operand value = i.Operands[0], by = i.Operands[1];
            if (X86Mode.Long && value is ImmOperand && by is not ImmOperand) (value, by) = (by, value);
            if (by is ImmOperand imm && (w == 4 || imm.Value is >= int.MinValue and <= int.MaxValue))
            {
                MulByConstant(dest.Lo, R(value), (int)imm.Value, w);
            }
            else
            {
                MovW(dest.Lo, RM(value, w), w);
                EmitW(MOp.Imul, w, dest.Lo, RM(by, w));
            }
            Commit(i, dest);
            return;
        }

        Operand left = i.Operands[0], right = i.Operands[1];
        if (left is ImmOperand && right is not ImmOperand) (left, right) = (right, left);
        _rangeVisits = 0;
        if (UnsignedBits(left) + UnsignedBits(right) <= 32)
        {
            // The entire product, not merely each input, fits unsigned I32.
            // IMUL's low word is the same unsigned product; no widening MUL,
            // EDX:EAX clobbers or cross products are needed.
            MReg product = Temp();
            if (right is ImmOperand factor)
                Emit(MOp.Imul3, product, Pair(left).Lo, Imm(unchecked((int)factor.Value)));
            else
            {
                Mov(product, PairRM(left).Lo);
                Emit(MOp.Imul, product, PairRM(right).Lo);
            }
            Mov(dest.Lo, product); Mov(dest.Hi, Imm(0));
            Commit(i, dest);
            return;
        }
        if (right is ImmOperand constant)
        {
            (MOperand low, MOperand high) = PairRM(left);
            uint bottom = unchecked((uint)constant.Value);
            int top = unchecked((int)(constant.Value >> 32));
            if (bottom == 0)
            {
                // The only surviving product is low(left)*high(constant).
                Mov(dest.Hi, low);
                Emit(MOp.Imul3, dest.Hi, dest.Hi, Imm(top));
                Mov(dest.Lo, Imm(0));
                Commit(i, dest);
                return;
            }
            if (top == 0)
            {
                MReg upper = Temp(), multiplier = Temp();
                bool narrow = ZeroHigh(left);
                if (!narrow) { Mov(upper, high); Emit(MOp.Imul3, upper, upper, Imm(unchecked((int)bottom))); }
                Mov(multiplier, Imm(unchecked((int)bottom)));
                Mov(Eax, low); Emit(MOp.Mul, multiplier);
                Mov(dest.Lo, Eax); Mov(dest.Hi, Edx);
                if (!narrow) Emit(MOp.Add, dest.Hi, upper);
                Commit(i, dest);
                return;
            }
        }

        if (SignNarrow(left) && SignNarrow(right) && left is not ImmOperand)
        {
            // TWO VALUES SIGN-EXTENDED FROM 32 BITS (a checked int multiply's
            // widening, `(long)a * b`): their whole product is IMUL's EDX:EAX,
            // one instruction where the general case below takes three.
            MReg factor = Temp();
            Mov(factor, PairRM(right).Lo);
            Mov(Eax, PairRM(left).Lo);
            Emit(MOp.ImulWide, factor);
            Mov(dest.Lo, Eax); Mov(dest.Hi, Edx);
            Commit(i, dest);
            return;
        }

        // (ah:al) * (bh:bl) mod 2^64 = al*bl + ((ah*bl + al*bh) << 32).
        // One widening mul for the low product and two truncating imuls for
        // the cross terms; the ah*bh term never reaches the low 64 bits.
        (MReg al, MReg ah) = Pair(i.Operands[0]);
        (MReg bl, MReg bh) = Pair(i.Operands[1]);
        bool aNarrow = ZeroHigh(i.Operands[0]), bNarrow = ZeroHigh(i.Operands[1]);
        MReg cross = Temp();
        if (!aNarrow) { Mov(cross, ah); Emit(MOp.Imul, cross, bl); }
        if (!bNarrow)
        {
            MReg cross2 = aNarrow ? cross : Temp();
            Mov(cross2, al); Emit(MOp.Imul, cross2, bh);
            if (!aNarrow) Emit(MOp.Add, cross, cross2);
        }
        Mov(Eax, al);
        Emit(MOp.Mul, bl);
        Mov(dest.Lo, Eax);
        Mov(dest.Hi, Edx);
        if (!aNarrow || !bNarrow) Emit(MOp.Add, dest.Hi, cross);
        Commit(i, dest);
    }

    private static bool PowerOfTwo(ulong v) => v != 0 && (v & (v - 1)) == 0;

    /// <summary>
    /// A value sign-extended from 32 bits: SExt32's, a signed load of four
    /// bytes or fewer, or a constant in int's range. Its low word is the
    /// whole of it, read as a signed int.
    /// </summary>
    private bool SignNarrow(Operand operand)
    {
        if (operand is ImmOperand immediate) return immediate.Value >= int.MinValue && immediate.Value <= int.MaxValue;
        if (operand is not RegOperand register || !_definitions.TryGetValue(register.Reg, out Instr? def) || def is null) return false;
        return def.Op == Opcode.SExt32 || def.Op == Opcode.Load && def.Signed && def.Size <= 4;
    }

    /// <summary>
    /// A 64-BIT DIVISION OR REMAINDER INLINE, on a target with no 64-bit
    /// divide; every one Lowering.MachineDivide gives the backend:
    ///
    /// - by a CONSTANT (UnsignedByConstant): a multiplication by its magic
    ///   number -- the high 64 bits of the dividend times a 64-bit
    ///   reciprocal, four MULs or two, and a shift (Granlund and Montgomery,
    ///   as the 32-bit DivideByConstant has it); a power of two a shift and a
    ///   mask; above 2^63 a compare; DIV for a 32-bit constant on a 386 or
    ///   486, and on a Pentium where a remainder is wanted. A signed one
    ///   divides the magnitudes and gives the signs back.
    /// - by a value PROVED 32 BITS (zero-extended, or sign-extended for a
    ///   signed division), DIV of the high word where it is at least the
    ///   divisor, then of the remainder and the low word (DivideBy32).
    /// - by ANY OTHER (SelectDivideAny64): its high word tested, DivideBy32
    ///   or the normalised division.
    ///
    /// No 64-bit division leaves the backend as a call.
    /// </summary>
    private void SelectDivide64(Instr i, bool signed, bool rem)
    {
        Operand a = i.Operands[0];
        Operand d = i.Operands[1];
        if (d is ImmOperand constant)
        {
            long c = constant.Value;
            if (c == 0)
            {
                // Never run: the division-by-zero test before it throws. A
                // constant zero reaches here only through folding.
                Mov(Lo(i.Dest!), Imm(0)); Mov(Hi(i.Dest!), Imm(0));
                return;
            }
            (MReg alo, MReg ahi) = Copied(a);
            if (!signed)
            {
                (MReg qlo, MReg qhi, MReg rlo, MReg rhi) = UnsignedByConstant(alo, ahi, unchecked((ulong)c), rem);
                Mov(Lo(i.Dest!), rem ? rlo : qlo); Mov(Hi(i.Dest!), rem ? rhi : qhi);
                return;
            }
            MReg sign = SignOf(ahi);
            Negate(alo, ahi, sign);                       // the magnitude, 2^63 for MinValue
            ulong magnitude = c < 0 ? unchecked((ulong)(-c)) : (ulong)c;
            (MReg slo, MReg shi, MReg tlo, MReg thi) = UnsignedByConstant(alo, ahi, magnitude, rem);
            if (rem) { Negate(tlo, thi, sign); Mov(Lo(i.Dest!), tlo); Mov(Hi(i.Dest!), thi); return; }
            if (c < 0) Emit(MOp.Not, sign);               // the quotient's sign is the dividend's, flipped
            Negate(slo, shi, sign);
            Mov(Lo(i.Dest!), slo); Mov(Hi(i.Dest!), shi);
            return;
        }

        _rangeVisits = 0;
        bool zeroHigh = ZeroHigh(d);
        if (!zeroHigh && !(signed && SignNarrow(d)))
        {
            SelectDivideAny64(i, signed, rem);
            return;
        }
        MReg divisor = Temp();
        Mov(divisor, PairRM(d).Lo);
        if (!signed)
        {
            (MOperand ulo, MOperand uhi) = PairRM(a);
            (MReg qlo, MReg qhi, MReg r) = DivideBy32(ulo, uhi, divisor, ZeroHigh(a));
            Mov(Lo(i.Dest!), rem ? r : qlo); Mov(Hi(i.Dest!), rem ? Imm(0) : qhi);
            return;
        }
        (MReg nlo, MReg nhi) = Copied(a);
        MReg dividendSign = SignOf(nhi);
        Negate(nlo, nhi, dividendSign);
        MReg quotientSign = Temp();
        Mov(quotientSign, dividendSign);
        if (!zeroHigh)
        {
            // The divisor's magnitude, 2^31 for int.MinValue: still 32 bits.
            MReg divisorSign = Temp();
            Mov(divisorSign, divisor); Emit(MOp.Sar, divisorSign, Imm(31));
            Emit(MOp.Xor, divisor, divisorSign); Emit(MOp.Sub, divisor, divisorSign);
            Emit(MOp.Xor, quotientSign, divisorSign);
        }
        (MReg plo, MReg phi, MReg left) = DivideBy32(nlo, nhi, divisor, false);
        if (rem)
        {
            MReg leftHi = Temp();
            Mov(leftHi, Imm(0));
            Negate(left, leftHi, dividendSign);
            Mov(Lo(i.Dest!), left); Mov(Hi(i.Dest!), leftHi);
            return;
        }
        Negate(plo, phi, quotientSign);
        Mov(Lo(i.Dest!), plo); Mov(Hi(i.Dest!), phi);
        return;
    }

    /// <summary>
    /// ANY 64-BIT DIVISOR, inline: the divisor's magnitudes, then by its high
    /// word -- zero, DivideBy32; not, the normalised division (Hacker's
    /// Delight, figure 9-5): BSR finds its top bit k, SHLD takes its top 32
    /// bits normalised, one DIV of the dividend halved by them (the halving
    /// keeps the quotient within 32 bits), the quotient shifted down by k and
    /// one less unless zero, then the remainder by one MUL and an IMUL and the
    /// correction of at most one made without a branch. The quotient of a
    /// divisor of more than 32 bits fits 32. Signs given back as elsewhere.
    /// </summary>
    private void SelectDivideAny64(Instr i, bool signed, bool rem)
    {
        (MReg alo, MReg ahi) = Copied(i.Operands[0]);
        (MReg blo, MReg bhi) = Copied(i.Operands[1]);
        MReg? dividendSign = null, quotientSign = null;
        if (signed)
        {
            dividendSign = SignOf(ahi);
            MReg divisorSign = SignOf(bhi);
            Negate(alo, ahi, dividendSign);
            Negate(blo, bhi, divisorSign);
            quotientSign = Temp();
            Mov(quotientSign, dividendSign); Emit(MOp.Xor, quotientSign, divisorSign);
        }
        MReg qlo = Temp(), qhi = Temp(), rlo = Temp(), rhi = Temp();
        MBlock anchor = _cur;
        MBlock narrow = _m.NewBlock("div64-narrow" + _splits++, anchor);
        MBlock wide = _m.NewBlock("div64-wide" + _splits++, narrow);
        MBlock done = _m.NewBlock("div64-done" + _splits++, wide);
        Emit(MOp.Test, bhi, bhi); Jcc(Cond.Ne, wide); Jmp(narrow);

        _cur = narrow;
        _rangeVisits = 0;
        (MReg nlo, MReg nhi, MReg left) = DivideBy32(alo, ahi, blo, !signed && ZeroHigh(i.Operands[0]));
        Mov(qlo, nlo); Mov(qhi, nhi); Mov(rlo, left); Mov(rhi, Imm(0));
        Jmp(done);

        _cur = wide;
        MReg k = Temp(), top = Temp(), halfLo = Temp(), halfHi = Temp(), q = Temp(), cross = Temp();
        Emit(MOp.Bsr, k, bhi);                                  // the divisor's top bit, 0..31
        Mov(Ecx, Imm(31)); Emit(MOp.Sub, Ecx, k);               // n = 31 - k
        Mov(top, bhi); EmitCl(MOp.Shld, top, blo);              // (b << n) >> 32: at least 2^31
        Mov(halfLo, alo); Mov(halfHi, ahi);
        Emit(MOp.Shrd, halfLo, halfHi, Imm(1)); Emit(MOp.Shr, halfHi, Imm(1));
        Mov(Eax, halfLo); Mov(Edx, halfHi);
        Emit(MOp.Div, top);                                     // its high word below `top`: it fits
        Mov(q, Eax);
        Mov(Ecx, k); EmitCl(MOp.Shr, q);                        // (q1 << n) >> 31 = q1 >> k
        Emit(MOp.Sub, q, Imm(1)); Emit(MOp.Adc, q, Imm(0));    // one less, unless zero
        // r = a - q*b, mod 2^64.
        Mov(cross, q); Emit(MOp.Imul, cross, bhi);
        Mov(Eax, q); Emit(MOp.Mul, blo);
        Emit(MOp.Add, Edx, cross);
        Mov(rlo, alo); Mov(rhi, ahi);
        Emit(MOp.Sub, rlo, Eax); Emit(MOp.Sbb, rhi, Edx);
        // r >= b: one more, and b taken off. The borrow of r - b says.
        MReg tlo = Temp(), thi = Temp(), below = Temp(), keep = Temp();
        Mov(below, Imm(0));
        Mov(tlo, rlo); Mov(thi, rhi);
        Emit(MOp.Sub, tlo, blo); Emit(MOp.Sbb, thi, bhi);
        Emit(MOp.Sbb, below, below);                            // -1 where r < b
        Emit(MOp.Add, q, Imm(1)); Emit(MOp.Add, q, below);
        Mov(keep, rlo); Emit(MOp.Xor, keep, tlo); Emit(MOp.And, keep, below); Emit(MOp.Xor, tlo, keep);
        Mov(keep, rhi); Emit(MOp.Xor, keep, thi); Emit(MOp.And, keep, below); Emit(MOp.Xor, thi, keep);
        Mov(qlo, q); Mov(qhi, Imm(0)); Mov(rlo, tlo); Mov(rhi, thi);
        Jmp(done);

        _cur = done;
        if (rem)
        {
            if (dividendSign is not null) Negate(rlo, rhi, dividendSign);
            Mov(Lo(i.Dest!), rlo); Mov(Hi(i.Dest!), rhi);
            return;
        }
        if (quotientSign is not null) Negate(qlo, qhi, quotientSign);
        Mov(Lo(i.Dest!), qlo); Mov(Hi(i.Dest!), qhi);
    }

    /// <summary>An I64 operand's two words in fresh registers of this instruction's own, free to change.</summary>
    private (MReg Lo, MReg Hi) Copied(Operand o)
    {
        (MOperand lo, MOperand hi) = PairRM(o);
        MReg l = Temp(), h = Temp();
        Mov(l, lo); Mov(h, hi);
        return (l, h);
    }

    /// <summary>0 for a nonnegative high word, -1 for a negative one.</summary>
    private MReg SignOf(MReg high)
    {
        MReg sign = Temp();
        Mov(sign, high); Emit(MOp.Sar, sign, Imm(31));
        return sign;
    }

    /// <summary>(hi:lo ^ mask) - mask: the value negated where mask is -1, unchanged where it is 0.</summary>
    private void Negate(MReg lo, MReg hi, MReg mask)
    {
        Emit(MOp.Xor, lo, mask); Emit(MOp.Xor, hi, mask);
        Emit(MOp.Sub, lo, mask); Emit(MOp.Sbb, hi, mask);
    }

    /// <summary>
    /// hi:lo / divisor and its remainder, divisor 32 bits and not zero, as
    /// Linux's div_u64_rem and MSVC's _aulldiv do it: DIV of the high word
    /// (EDX zero, so it cannot overflow) only where the high word is at
    /// least the divisor -- below it, that quotient is zero and the high word
    /// is its own remainder -- then DIV of that remainder and the low word,
    /// whose quotient always fits. A clock's nanoseconds by 1000000000 take
    /// the one DIV: their high word is below it. No test at all where the
    /// high word is known zero.
    /// </summary>
    private (MReg Qlo, MReg Qhi, MReg Remainder) DivideBy32(MOperand lo, MOperand hi, MReg divisor, bool highZero)
    {
        MReg qlo = Temp(), qhi = Temp(), r = Temp(), carried = Temp();
        Mov(qhi, Imm(0));
        if (highZero) Mov(carried, Imm(0));
        else
        {
            Mov(carried, hi);
            MBlock anchor = _cur;
            MBlock high = _m.NewBlock("div64-high" + _splits++, anchor);
            MBlock low = _m.NewBlock("div64-low" + _splits++, high);
            Emit(MOp.Cmp, carried, divisor); Jcc(Cond.B, low); Jmp(high);
            _cur = high;
            Mov(Eax, carried); Mov(Edx, Imm(0));
            Emit(MOp.Div, divisor);
            Mov(qhi, Eax); Mov(carried, Edx);
            Jmp(low);
            _cur = low;
        }
        Mov(Eax, lo); Mov(Edx, carried);
        Emit(MOp.Div, divisor);
        Mov(qlo, Eax); Mov(r, Edx);
        return (qlo, qhi, r);
    }

    /// <summary>
    /// hi:lo / c and hi:lo % c, unsigned, c not zero. One: itself. A power
    /// of two: a shift and a mask. Above 2^63: a compare, the quotient 0 or
    /// 1. A 32-bit c on a 386 or 486, or on a Pentium with a remainder:
    /// DivideBy32. Anything else: the high 64 bits of the 128-bit product
    /// with c's magic number (DivisionMagic.ForUnsigned; an even c whose
    /// magic would need 65 bits divides by its power of two first),
    /// shifted; the remainder the dividend less the quotient times c, only
    /// where it is asked for.
    /// </summary>
    private (MReg Qlo, MReg Qhi, MReg Rlo, MReg Rhi) UnsignedByConstant(MReg lo, MReg hi, ulong c, bool wantRemainder)
    {
        MReg qlo = Temp(), qhi = Temp(), rlo = Temp(), rhi = Temp();
        if (c == 1)
        {
            Mov(qlo, lo); Mov(qhi, hi); Mov(rlo, Imm(0)); Mov(rhi, Imm(0));
            return (qlo, qhi, rlo, rhi);
        }
        if (PowerOfTwo(c))
        {
            int k = System.Numerics.BitOperations.TrailingZeroCount(c);
            Mov(qlo, lo); Mov(qhi, hi); ShiftRight(qlo, qhi, k);
            if (wantRemainder)
            {
                ulong mask = c - 1;
                Mov(rlo, lo); Mov(rhi, hi);
                Emit(MOp.And, rlo, Imm(unchecked((int)(uint)mask))); Emit(MOp.And, rhi, Imm(unchecked((int)(uint)(mask >> 32))));
            }
            return (qlo, qhi, rlo, rhi);
        }
        if (c > (1UL << 63))
        {
            // ABOVE 2^63 the quotient is 0 or 1: n >= c, by the borrow of
            // n - c. No magic number of the usual form exists for some of
            // them (0xFFFFFFFFFFFFFFFE).
            MReg tl = Temp(), th = Temp(), below = Temp();
            Mov(below, Imm(0));                               // SBB reads it; any value does
            Mov(tl, lo); Mov(th, hi);
            Emit(MOp.Sub, tl, Imm(unchecked((int)(uint)c))); Emit(MOp.Sbb, th, Imm(unchecked((int)(uint)(c >> 32))));
            Emit(MOp.Sbb, below, below);                      // -1 where n < c
            Mov(qlo, below); Emit(MOp.Add, qlo, Imm(1)); Mov(qhi, Imm(0));
            if (wantRemainder)
            {
                // n where n < c, n - c otherwise.
                MReg keep = Temp(), keepHigh = Temp();
                Mov(rlo, tl); Mov(rhi, th);
                Mov(keep, lo); Emit(MOp.Xor, keep, tl); Emit(MOp.And, keep, below); Emit(MOp.Xor, rlo, keep);
                Mov(keepHigh, hi); Emit(MOp.Xor, keepHigh, th); Emit(MOp.And, keepHigh, below); Emit(MOp.Xor, rhi, keepHigh);
            }
            return (qlo, qhi, rlo, rhi);
        }
        if ((CpuModel.Scalar || CpuModel.P5 && wantRemainder) && c <= uint.MaxValue)
        {
            // THE 386 AND THE 486 DIVIDE: MUL there takes 9 to 42 clocks by
            // the multiplier's bits against DIV's 38 to 40 (Intel 486 manual;
            // Agner Fog), so the magic's four MULs cost more than DIV's one or
            // two. The PENTIUM, with MUL at 10 unpaired and DIV at 41, divides
            // where a remainder is wanted -- the magic's seven multiplies then,
            // DIV's EDX for nothing -- and multiplies for a quotient alone,
            // some 45 clocks against DIV's 41 to 82.
            MReg constant = Temp();
            Mov(constant, Imm(unchecked((int)(uint)c)));
            (MReg dlo, MReg dhi, MReg left) = DivideBy32(lo, hi, constant, false);
            Mov(qlo, dlo); Mov(qhi, dhi); Mov(rlo, left); Mov(rhi, Imm(0));
            return (qlo, qhi, rlo, rhi);
        }
        // Everywhere else the magic: MUL r32 is 3 clocks on a K6, K7 or K8,
        // 4 to 5 on a P6 and 10 on a Pentium, DIV 18 to 40 and more (Agner
        // Fog's tables), and GCC and Clang call __udivdi3 here even so.
        DivisionMagic.Unsigned magic = DivisionMagic.ForUnsigned(c, 64);
        MReg slo = lo, shi = hi;
        if (magic.PreShift > 0)
        {
            // An even divisor whose magic would need 65 bits: its power of two first.
            slo = Temp(); shi = Temp();
            Mov(slo, lo); Mov(shi, hi); ShiftRight(slo, shi, magic.PreShift);
        }
        (MReg tlo, MReg thi) = MultiplyHigh64(slo, shi, magic.Magic);
        if (!magic.Add)
        {
            Mov(qlo, tlo); Mov(qhi, thi); ShiftRight(qlo, qhi, magic.PostShift);
        }
        else
        {
            // The 65-bit magic: ((n - t) >> 1) + t, then the rest of the shift.
            Mov(qlo, lo); Mov(qhi, hi);
            Emit(MOp.Sub, qlo, tlo); Emit(MOp.Sbb, qhi, thi);
            ShiftRight(qlo, qhi, 1);
            Emit(MOp.Add, qlo, tlo); Emit(MOp.Adc, qhi, thi);
            ShiftRight(qlo, qhi, magic.PostShift);
        }
        if (wantRemainder)
        {
            // n - q * c, mod 2^64: qlo*clo whole, the cross terms' low words
            // above it, each by MulByConstant (a word of 1 a move, of 0 a
            // zero, a small one shifts and LEAs where --cpu says).
            MReg factor = Temp(), cross = Temp(), cross2 = Temp();
            Mov(factor, Imm(unchecked((int)(uint)c)));
            MulByConstant(cross, qhi, unchecked((int)(uint)c), 4);
            MulByConstant(cross2, qlo, unchecked((int)(uint)(c >> 32)), 4);
            Mov(Eax, qlo); Emit(MOp.Mul, factor);
            Emit(MOp.Add, Edx, cross); Emit(MOp.Add, Edx, cross2);
            Mov(rlo, lo); Mov(rhi, hi);
            Emit(MOp.Sub, rlo, Eax); Emit(MOp.Sbb, rhi, Edx);
        }
        return (qlo, qhi, rlo, rhi);
    }

    /// <summary>hi:lo >>= n, logical, 0 &lt;= n &lt; 64.</summary>
    private void ShiftRight(MReg lo, MReg hi, int n)
    {
        if (n == 0) return;
        if (n >= 32)
        {
            Mov(lo, hi);
            if (n > 32) Emit(MOp.Shr, lo, Imm(n - 32));
            Mov(hi, Imm(0));
            return;
        }
        Emit(MOp.Shrd, lo, hi, Imm(n));
        Emit(MOp.Shr, hi, Imm(n));
    }

    /// <summary>
    /// The high 64 bits of (hi:lo) * m, unsigned: the four 32-by-32 products,
    /// the low one's high word and the two cross products' low words added
    /// with their carries into the high one. Two products when m fits 32
    /// bits (2^63 - 1's magic is 3 and an add): the product is 96 bits then.
    /// </summary>
    private (MReg Lo, MReg Hi) MultiplyHigh64(MReg lo, MReg hi, ulong m)
    {
        MReg m0 = Temp(), w = Temp(), rlo = Temp(), rhi = Temp();
        Mov(m0, Imm(unchecked((int)(uint)m)));
        Mov(Eax, lo); Emit(MOp.Mul, m0); Mov(w, Edx);                 // hi(a0*m0)
        if (m >> 32 == 0)
        {
            // A product of 96 bits: its high 64 are the top word of
            // a1*m0 + hi(a0*m0), and nothing above.
            Mov(Eax, hi); Emit(MOp.Mul, m0);                           // a1*m0
            Emit(MOp.Add, Eax, w); Emit(MOp.Adc, Edx, Imm(0));
            Mov(rlo, Edx); Mov(rhi, Imm(0));
            return (rlo, rhi);
        }
        MReg m1 = Temp(), l01 = Temp(), h01 = Temp(), l10 = Temp(), h10 = Temp();
        Mov(m1, Imm(unchecked((int)(uint)(m >> 32))));
        Mov(Eax, lo); Emit(MOp.Mul, m1); Mov(l01, Eax); Mov(h01, Edx);  // a0*m1
        Mov(Eax, hi); Emit(MOp.Mul, m0); Mov(l10, Eax); Mov(h10, Edx);  // a1*m0
        Mov(Eax, hi); Emit(MOp.Mul, m1); Mov(rlo, Eax); Mov(rhi, Edx);  // a1*m1
        Emit(MOp.Add, w, l01); Emit(MOp.Adc, rlo, h01); Emit(MOp.Adc, rhi, Imm(0));
        Emit(MOp.Add, w, l10); Emit(MOp.Adc, rlo, h10); Emit(MOp.Adc, rhi, Imm(0));
        return (rlo, rhi);
    }

    /// <summary>
    /// A QUOTIENT OR REMAINDER BY A CONSTANT IN ONE REGISTER, both modes, at
    /// a width of four bytes or (long mode's I64) eight, by the numbers
    /// DivisionMagic gives every machine: a multiplication by the magic
    /// number and shifts (Granlund and Montgomery). DIV is 41 clocks on a
    /// Pentium and IDIV 46, both unpaired; the K6 gives two bits of quotient
    /// a clock, some 18 for 32 bits, against a two-clock multiply (AMD 21924,
    /// "Replace integer division by constants with multiplication by the
    /// reciprocal"); a 486 divides in 40 to 43; a K8's 64-bit DIV is dozens
    /// against a multiply of four or five. How each machine multiplies:
    ///
    /// - THE HIGH HALF BY THE WIDE MULTIPLY (i386, and long mode at eight
    ///   bytes): the magic in EAX or RAX, the dividend the multiplier, the
    ///   high half in EDX or RDX. A 486 stops multiplying at the
    ///   multiplier's highest bit (MUL and IMUL, 13 to 42 clocks), and a
    ///   dividend is mostly small where a magic number has all its bits.
    /// - LONG MODE AT FOUR BYTES: the dividend widened to 64 bits and one
    ///   IMUL of it, the high half and the shift one shift by 32 more, as
    ///   GCC and Clang write it. A magic of 33 bits (the Add form) is
    ///   instead shifted up into one 64-bit constant whose product's high
    ///   word is the quotient: (n * ((2^32 + m) << (64 - p))) >> 64, which is
    ///   n * (2^32 + m) >> p exactly -- a MUL and nothing after it (LLVM
    ///   pull request 181288, February 2026, "Optimize 32-bit udiv with
    ///   33-bit magic constants on 64-bit targets": its author measured a
    ///   billion divisions by 7, 19 and 107 at 40% quicker on a Xeon, and
    ///   counted about 23% of 31-bit divisors as taking that form).
    ///
    /// AN UNSIGNED dividend known to have fewer bits (UnsignedBits) asks a
    /// smaller magic, which needs the Add form less often, and a divisor
    /// above what it can hold makes the quotient zero. An even divisor whose
    /// magic would need the Add form divides by its power of two first. A
    /// POWER OF TWO is a shift, or a mask for the remainder; signed, with the
    /// bias that truncates toward zero (as SignedPowerOfTwo writes it in the
    /// IR, here for a constant that became one later). Long mode's unsigned
    /// 64-bit divisor above 2^63 is a compare: the quotient is 0 or 1. The
    /// remainder is the dividend less the quotient times the divisor
    /// (MulByConstant). False for 0, 1 and -1, whose DIV is the answer they
    /// need: the trap the check before it promises, or the identity.
    /// </summary>
    private bool DivideByConstant(Instr i, bool signed, bool rem, long value, int w)
    {
        int bits = w * 8;
        bool longMode = X86Mode.Long;
        // The divisor as the width reads it.
        long divisor = w == 4 ? (signed ? unchecked((int)value) : unchecked((uint)value)) : value;
        if (divisor == 0 || divisor == 1 || signed && divisor == -1) return false;
        VReg d = i.Dest!;
        MReg n = Temp();
        MovW(n, RM(i.Operands[0], w), w);
        MReg q;
        if (!signed)
        {
            ulong ud = w == 4 ? unchecked((uint)divisor) : unchecked((ulong)divisor);
            if (PowerOfTwo(ud))
            {
                // (n is this instruction's own copy: changed in place.)
                int k = System.Numerics.BitOperations.TrailingZeroCount(ud);
                if (!rem) EmitW(MOp.Shr, w, n, Imm(k));
                else if (k < 32) EmitW(MOp.And, w, n, Imm(unchecked((int)(uint)(ud - 1))));
                else
                {
                    // A mask wider than an immediate: the bits above it shifted out and back.
                    EmitW(MOp.Shl, w, n, Imm(bits - k));
                    EmitW(MOp.Shr, w, n, Imm(bits - k));
                }
                MovW(Lo(d), n, w);
                return true;
            }
            if (w == 8 && ud > 1UL << 63)
            {
                // ABOVE 2^63 the quotient is 0 or 1 -- n >= d -- by the
                // borrow of n - d, as UnsignedByConstant's pair form has it.
                MReg k = Temp(), below = Temp();
                LoadConstant(k, divisor, 8);
                EmitW(MOp.Mov, 4, below, Imm(0));              // SBB reads it; any value does
                EmitW(MOp.Cmp, 8, n, k);
                EmitW(MOp.Sbb, 8, below, below);               // -1 where n < d
                if (!rem)
                {
                    EmitW(MOp.Add, 8, below, Imm(1));
                    MovW(Lo(d), below, 8);
                    return true;
                }
                // n where n < d, n - d otherwise.
                EmitW(MOp.Not, 8, below);
                EmitW(MOp.And, 8, below, k);
                MReg left = Temp();
                MovW(left, n, 8);
                EmitW(MOp.Sub, 8, left, below);
                MovW(Lo(d), left, 8);
                return true;
            }
            _rangeVisits = 0;
            int known = Math.Min(bits, UnsignedBits(i.Operands[0]));
            if ((UInt128)ud >= UInt128.One << known)
            {
                // The dividend below the divisor: the quotient 0, the remainder itself.
                MovW(Lo(d), rem ? n : Imm(0), w);
                return true;
            }
            DivisionMagic.Unsigned magic = DivisionMagic.ForUnsigned(ud, bits, bits - known);
            MReg source = n;
            if (magic.PreShift > 0)
            {
                source = Temp();
                MovW(source, n, w);
                EmitW(MOp.Shr, w, source, Imm(magic.PreShift));
            }
            if (longMode && w == 4)
            {
                q = Temp();
                if (!magic.Add)
                {
                    MovW(q, source, 4);                        // zero-extended
                    if (magic.Magic <= int.MaxValue) Emit(new MInstr(MOp.Imul3, q, q, Imm((long)magic.Magic)) { Width = 8 });
                    else
                    {
                        MReg m = Temp();
                        LoadConstant(m, (long)magic.Magic, 8);
                        EmitW(MOp.Imul, 8, q, m);
                    }
                    EmitW(MOp.Shr, 8, q, Imm(32 + magic.PostShift));
                }
                else
                {
                    // The 33-bit magic shifted up into one word: p = PostShift + 33.
                    ulong wide = (ulong)((UInt128.One << 32 | magic.Magic) << (31 - magic.PostShift));
                    MReg m = Temp();
                    LoadConstant(m, unchecked((long)wide), 8);
                    MovW(Eax, source, 4);                      // zero-extended
                    EmitW(MOp.MulWide, 8, m);
                    MovW(q, Edx, 8);
                }
            }
            else
            {
                MReg t = Temp();
                if (longMode) LoadConstant(Eax, unchecked((long)magic.Magic), 8);
                else Mov(Eax, Imm(unchecked((int)(uint)magic.Magic)));
                EmitW(longMode ? MOp.MulWide : MOp.Mul, w, source);
                MovW(t, Edx, w);
                if (!magic.Add)
                {
                    if (magic.PostShift > 0) EmitW(MOp.Shr, w, t, Imm(magic.PostShift));
                    q = t;
                }
                else
                {
                    // ((n - t) >> 1) + t, then the rest of the shift.
                    q = Temp();
                    MovW(q, n, w);
                    EmitW(MOp.Sub, w, q, t);
                    EmitW(MOp.Shr, w, q, Imm(1));
                    EmitW(MOp.Add, w, q, t);
                    if (magic.PostShift > 0) EmitW(MOp.Shr, w, q, Imm(magic.PostShift));
                }
            }
        }
        else
        {
            ulong magnitude = divisor < 0 ? unchecked(0UL - (ulong)divisor) : (ulong)divisor;
            if (PowerOfTwo(magnitude))
            {
                // n + (2^k - 1 where n is negative), then the shift: toward zero.
                int k = System.Numerics.BitOperations.TrailingZeroCount(magnitude);
                MReg bias = Temp();
                MovW(bias, n, w);
                EmitW(MOp.Sar, w, bias, Imm(bits - 1));
                EmitW(MOp.Shr, w, bias, Imm(bits - k));
                if (rem)
                {
                    // n less (n + bias) with its low k bits cleared.
                    EmitW(MOp.Add, w, bias, n);
                    if (k < 32) EmitW(MOp.And, w, bias, Imm(-(1L << k)));
                    else
                    {
                        EmitW(MOp.Shr, w, bias, Imm(k));
                        EmitW(MOp.Shl, w, bias, Imm(k));
                    }
                    EmitW(MOp.Sub, w, n, bias);
                    MovW(Lo(d), n, w);
                    return true;
                }
                EmitW(MOp.Add, w, n, bias);
                EmitW(MOp.Sar, w, n, Imm(k));
                if (divisor < 0) EmitW(MOp.Neg, w, n);
                MovW(Lo(d), n, w);
                return true;
            }
            DivisionMagic.Signed magic = DivisionMagic.ForSigned(divisor, bits);
            // Where the magic's sign is not the divisor's, the dividend
            // added or taken off the high half.
            MOp correct = divisor > 0 && magic.Magic < 0 ? MOp.Add : divisor < 0 && magic.Magic > 0 ? MOp.Sub : MOp.Nop;
            q = Temp();
            if (longMode && w == 4)
            {
                EmitW(MOp.Movsx, 4, q, n);
                Emit(new MInstr(MOp.Imul3, q, q, Imm(magic.Magic)) { Width = 8 });
                if (correct == MOp.Nop) EmitW(MOp.Sar, 8, q, Imm(32 + magic.Shift));
                else
                {
                    EmitW(MOp.Sar, 8, q, Imm(32));
                    EmitW(correct, 4, q, n);
                    if (magic.Shift > 0) EmitW(MOp.Sar, 4, q, Imm(magic.Shift));
                }
            }
            else
            {
                if (longMode) LoadConstant(Eax, magic.Magic, 8);
                else Mov(Eax, Imm(unchecked((int)magic.Magic)));
                EmitW(MOp.ImulWide, w, n);
                MovW(q, Edx, w);
                if (correct != MOp.Nop) EmitW(correct, w, q, n);
                if (magic.Shift > 0) EmitW(MOp.Sar, w, q, Imm(magic.Shift));
            }
            // Toward zero: one more for a negative quotient.
            MReg sign = Temp();
            MovW(sign, q, w);
            EmitW(MOp.Shr, w, sign, Imm(bits - 1));
            EmitW(MOp.Add, w, q, sign);
        }
        if (!rem)
        {
            MovW(Lo(d), q, w);
            return true;
        }
        MReg product = Temp();
        if (w == 4 || divisor is >= int.MinValue and <= int.MaxValue) MulByConstant(product, q, unchecked((int)divisor), w);
        else
        {
            MReg k = Temp();
            LoadConstant(k, divisor, 8);
            MovW(product, q, 8);
            EmitW(MOp.Imul, 8, product, k);
        }
        MReg r = Temp();
        MovW(r, n, w);
        EmitW(MOp.Sub, w, r, product);
        MovW(Lo(d), r, w);
        return true;
    }

    private void SelectDiv(Instr i)
    {
        bool signed = i.Op is Opcode.DivS or Opcode.RemS;
        bool rem = i.Op is Opcode.RemS or Opcode.RemU;
        // A CONSTANT DIVISOR, ONE REGISTER (an I32, or long mode's I64):
        // DivideByConstant, both modes. 0 is DivideByZeroCheck's, -1 signed
        // never reaches here (Lowering.Divide); both, and 1, are DIV's.
        if (i.Operands[1] is ImmOperand divisorConstant
            && (i.Dest!.Type == IrType.I32 || X86Mode.Long && i.Dest.Type == IrType.I64)
            && DivideByConstant(i, signed, rem, divisorConstant.Value, WordOf(i.Dest.Type))) return;
        if (i.Operands[1] is ImmOperand constant && constant.Value is 3 or 5 or 10
            && Pairs(i.Dest!.Type) && ZeroHigh(i.Operands[0]))
        {
            // Exact unsigned quotients over [0, 2^32-1]: high32(n*m) >> s.
            // ceil(2^33/3), ceil(2^34/5), ceil(2^35/10), respectively.
            int shift = constant.Value == 3 ? 1 : constant.Value == 5 ? 2 : 3;
            int magic = constant.Value == 3 ? unchecked((int)0xaaaaaaab) : unchecked((int)0xcccccccd);
            MReg numerator = Temp(), quotient = Temp();
            Mov(numerator, i.Dest.Type == IrType.I64 ? PairRM(i.Operands[0]).Lo : RM(i.Operands[0]));
            // The dividend the multiplier, as DivideByConstant's.
            Mov(Eax, Imm(magic));
            Emit(MOp.Mul, numerator);
            Mov(quotient, Edx); Emit(MOp.Shr, quotient, Imm(shift));
            if (rem)
            {
                MReg product = Temp();
                MulByConstant(product, quotient, (int)constant.Value, 4);
                Mov(Lo(i.Dest), numerator); Emit(MOp.Sub, Lo(i.Dest), product);
            }
            else Mov(Lo(i.Dest), quotient);
            if (i.Dest.Type == IrType.I64) Mov(Hi(i.Dest), Imm(0));
            return;
        }
        if (Pairs(i.Dest!.Type) && ZeroHigh(i.Operands[0]) && ZeroHigh(i.Operands[1]))
        {
            // Both I64 values are nonnegative and fit in 32 unsigned bits.
            // Signed/unsigned division therefore agree. Keep DIV's zero-
            // divisor trap rather than folding away exceptional behavior.
            MReg divisor = Temp();
            Mov(divisor, PairRM(i.Operands[1]).Lo);
            Mov(Eax, PairRM(i.Operands[0]).Lo);
            Mov(Edx, Imm(0));
            Emit(MOp.Div, divisor);
            Mov(Lo(i.Dest), rem ? Edx : Eax);
            Mov(Hi(i.Dest), Imm(0));
            return;
        }
        if (!Pairs(i.Dest!.Type))
        {
            // ONE REGISTER, of four bytes or (long mode's I64) eight: the
            // dividend in EDX:EAX at that width, over the operand. A zero
            // divisor, and the most negative value over minus one, trap as
            // the hardware traps, which the runtime makes the exception C#
            // promises.
            // The divisor must not be an immediate and must not be EAX or
            // EDX; a fresh temporary loaded from whatever it is satisfies
            // both, and coalescing removes the move when it was a register.
            int w = WordOf(i.Dest.Type);
            MReg divisor = Temp();
            MovW(divisor, RM(i.Operands[1], w), w);
            MovW(Eax, RM(i.Operands[0], w), w);
            if (signed)
            {
                // The sign into EDX: CDQ, and long mode's form at the width (CQO at eight).
                if (X86Mode.Long) EmitW(MOp.Cwd, w); else Emit(MOp.Cdq);
            }
            else
            {
                EmitW(MOp.Xor, 4, Edx, Edx);
            }
            EmitW(signed ? MOp.Idiv : MOp.Div, w, divisor);
            MovW(Lo(i.Dest), rem ? Edx : Eax, w);
            return;
        }

        // EVERY 64-BIT DIVISION INLINE (SelectDivide64): no helper is called,
        // and none is defined.
        SelectDivide64(i, signed, rem);
    }

    private void SelectShift(Instr i)
    {
        MOp op = i.Op switch
        {
            Opcode.Shl => MOp.Shl,
            Opcode.ShrU => MOp.Shr,
            _ => MOp.Sar,
        };
        var dest = DestPair(i);
        Operand count = i.Operands[1];

        if (!Pairs(i.Dest!.Type))
        {
            // One register, of four bytes or (an I64 in long mode) eight: the
            // count is taken modulo its bits by the processor and by this.
            int w = WordOf(i.Dest.Type);
            MovW(dest.Lo, RM(i.Operands[0], w), w);
            if (count is ImmOperand c)
            {
                EmitW(op, w, dest.Lo, Imm(c.Value & (w * 8 - 1)));
            }
            else
            {
                MovW(Ecx, RM(count, 4), 4);
                EmitW(op, w, dest.Lo, Ecx);
            }
            Commit(i, dest);
            return;
        }

        (MOperand alo, MOperand ahi) = PairRM(i.Operands[0]);
        if (op == MOp.Shl && count is ImmOperand smallCount)
        {
            int n = (int)(smallCount.Value & 63);
            _rangeVisits = 0;
            if (n < 32 && UnsignedBits(i.Operands[0]) + n <= 32)
            {
                Mov(dest.Lo, alo);
                if (n != 0) Emit(MOp.Shl, dest.Lo, Imm(n));
                Mov(dest.Hi, Imm(0));
                Commit(i, dest);
                return;
            }
        }
        if (op != MOp.Shl && count is ImmOperand narrowCount && ZeroHigh(i.Operands[0]))
        {
            int n = (int)(narrowCount.Value & 63);
            // A nonnegative I64 with no upper bits needs only a logical
            // low-word shift, including when the IR requested signed shift.
            Mov(dest.Lo, n >= 32 ? Imm(0) : alo);
            if (n > 0 && n < 32) Emit(MOp.Shr, dest.Lo, Imm(n));
            Mov(dest.Hi, Imm(0));
            Commit(i, dest);
            return;
        }
        if (count is ImmOperand wideCount && (wideCount.Value & 63) >= 32)
        {
            int n = (int)(wideCount.Value & 63) - 32;
            // Only one source half contributes. Do not first copy the half
            // that is immediately overwritten: it creates needless spills.
            if (op == MOp.Shl)
            {
                Mov(dest.Hi, alo);
                if (n != 0) Emit(MOp.Shl, dest.Hi, Imm(n));
                Mov(dest.Lo, Imm(0));
            }
            else
            {
                Mov(dest.Lo, ahi);
                if (op == MOp.Shr) Mov(dest.Hi, Imm(0));
                else { Mov(dest.Hi, ahi); Emit(MOp.Sar, dest.Hi, Imm(31)); }
                if (n != 0) Emit(op, dest.Lo, Imm(n));
            }
            Commit(i, dest);
            return;
        }
        Mov(dest.Lo, alo);
        Mov(dest.Hi, ahi);

        if (count is ImmOperand ci)
        {
            int n = (int)(ci.Value & 63);
            if (n == 0)
            {
                // Nothing to shift.
            }
            else if (n < 32)
            {
                if (op == MOp.Shl)
                {
                    Emit(MOp.Shld, dest.Hi, dest.Lo, Imm(n));
                    Emit(MOp.Shl, dest.Lo, Imm(n));
                }
                else
                {
                    Emit(MOp.Shrd, dest.Lo, dest.Hi, Imm(n));
                    Emit(op, dest.Hi, Imm(n));
                }
            }
            else if (op == MOp.Shl)
            {
                Mov(dest.Hi, dest.Lo);
                Emit(MOp.Xor, dest.Lo, dest.Lo);
                if (n > 32)
                {
                    Emit(MOp.Shl, dest.Hi, Imm(n - 32));
                }
            }
            else
            {
                Mov(dest.Lo, dest.Hi);
                if (op == MOp.Shr)
                {
                    Emit(MOp.Xor, dest.Hi, dest.Hi);
                }
                else
                {
                    Emit(MOp.Sar, dest.Hi, Imm(31));
                }
                if (n > 32)
                {
                    Emit(op, dest.Lo, Imm(n - 32));
                }
            }
            Commit(i, dest);
            return;
        }

        // A variable count: the double shift handles counts under 32 (the
        // hardware masks CL to five bits), and a branch fixes up the rest.
        Mov(Ecx, RM(count));
        if (op == MOp.Shl)
        {
            EmitCl(MOp.Shld, dest.Hi, dest.Lo);
            EmitCl(MOp.Shl, dest.Lo);
        }
        else
        {
            EmitCl(MOp.Shrd, dest.Lo, dest.Hi);
            EmitCl(op, dest.Hi);
        }
        Emit(MOp.Test, Ecx, Imm(32));
        MBlock big = Aside();
        MBlock done = _m.NewBlock($"{_cur.Name}.{_splits++}", big);
        Jcc(Cond.E, done);
        _cur = big;
        if (op == MOp.Shl)
        {
            Mov(dest.Hi, dest.Lo);
            Emit(MOp.Xor, dest.Lo, dest.Lo);
        }
        else
        {
            Mov(dest.Lo, dest.Hi);
            if (op == MOp.Shr)
            {
                Emit(MOp.Xor, dest.Hi, dest.Hi);
            }
            else
            {
                Emit(MOp.Sar, dest.Hi, Imm(31));
            }
        }
        _cur = done;
        Commit(i, dest);
    }

    /// <summary>A shift by CL: the count operand is the byte register.</summary>
    private void EmitCl(MOp op, MReg dest, MReg? src = null)
    {
        if (src is null)
        {
            Emit(op, dest, Ecx);
        }
        else
        {
            Emit(op, dest, src, Ecx);
        }
    }

    private void SelectUnary(Instr i)
    {
        MOp op = i.Op == Opcode.Neg ? MOp.Neg : MOp.Not;
        VReg d = i.Dest!;
        if (!Pairs(d.Type))
        {
            int w = WordOf(d.Type);
            MovW(Lo(d), RM(i.Operands[0], w), w);
            EmitW(op, w, Lo(d));
            return;
        }
        (MOperand lo, MOperand hi) = PairRM(i.Operands[0]);
        Mov(Lo(d), lo);
        Mov(Hi(d), hi);
        if (op == MOp.Not)
        {
            Emit(MOp.Not, Lo(d));
            Emit(MOp.Not, Hi(d));
        }
        else
        {
            // -(h:l) = ~(h:l) + 1 = (-l, ~h + borrow); `neg lo` sets carry when lo was nonzero.
            Emit(MOp.Neg, Lo(d));
            Emit(MOp.Adc, Hi(d), Imm(0));
            Emit(MOp.Neg, Hi(d));
        }
    }

    // ---- comparisons ----------------------------------------------------------

    private static Cond CondOf(Opcode op) => op switch
    {
        Opcode.Eq => Cond.E,
        Opcode.Ne => Cond.Ne,
        Opcode.LtS => Cond.L,
        Opcode.LeS => Cond.Le,
        Opcode.GtS => Cond.G,
        Opcode.GeS => Cond.Ge,
        Opcode.LtU => Cond.B,
        Opcode.LeU => Cond.Be,
        Opcode.GtU => Cond.A,
        _ => Cond.Ae,
    };

    /// <summary>Set the flags for an integer compare; returns the condition that means "true".</summary>
    private Cond IntCompare(Instr i)
    {
        Cond c = CondOf(i.Op);
        Operand a = i.Operands[0];
        Operand b = i.Operands[1];
        bool narrow64 = Pairs(a.Type) && ZeroHigh(a) && ZeroHigh(b);
        if (narrow64)
        {
            // Positive I64 operands are ordered by their unsigned low words,
            // not by the sign bit of those low words.
            c = c switch { Cond.L => Cond.B, Cond.Le => Cond.Be, Cond.G => Cond.A, Cond.Ge => Cond.Ae, _ => c };
        }
        if (!Pairs(a.Type) || narrow64)
        {
            // One register each (a pair's low words, where the high are zero).
            int w = WordOf(a.Type);
            if (a is not RegOperand && b is RegOperand)
            {
                (a, b) = (b, a);
                c = c.Swap();
            }
            MReg ra = R(a);
            if (b is ImmOperand { Value: 0 })
            {
                // Against zero, test is a byte shorter than cmp and says the same.
                EmitW(MOp.Test, w, ra, ra);
            }
            else
            {
                EmitW(MOp.Cmp, w, ra, RM(b, w));
            }
            return c;
        }

        if (c is Cond.E or Cond.Ne)
        {
            if (a is not RegOperand && b is RegOperand)
            {
                (a, b) = (b, a);
            }
            (MOperand alo, MOperand ahi) = PairRM(a);
            (MOperand blo, MOperand bhi) = PairRM(b);
            // ZF of (alo ^ blo) | (ahi ^ bhi); a zero half of b needs no xor at all.
            MReg t = Temp();
            Mov(t, alo);
            if (blo is not MImm { IsPlain: true, Value: 0 })
            {
                Emit(MOp.Xor, t, blo);
            }
            if (bhi is MImm { IsPlain: true, Value: 0 })
            {
                Emit(MOp.Or, t, ahi);
            }
            else
            {
                MReg u = Temp();
                Mov(u, ahi);
                Emit(MOp.Xor, u, bhi);
                Emit(MOp.Or, t, u);
            }
            return c;
        }

        // A subtract with borrow leaves SF, OF and CF describing the whole
        // 64-bit difference, but ZF only its high half; so less-than and
        // greater-or-equal read straight off it, and the other two are the
        // same test with the operands exchanged.
        if (c is Cond.Le or Cond.G or Cond.Be or Cond.A)
        {
            (a, b) = (b, a);
            c = c.Swap();
        }
        (MReg xl, MReg xh) = Pair(a);
        (MOperand yl, MOperand yh) = PairRM(b);
        MReg h = Temp();
        Emit(MOp.Cmp, xl, yl);
        Mov(h, xh);
        Emit(MOp.Sbb, h, yh);
        return c;
    }

    /// <summary>Materialise a condition as 0 or 1 in a byte-capable register, widened.</summary>
    private void SetCond(Cond c, VReg dest)
    {
        // THROUGH A TEMPORARY: with the byte set in `dest` itself, a dest the
        // allocator kept in the frame was `setcc [slot]; mov r, [slot];
        // movzx r, r8; mov [slot], r` -- a byte stored and a word loaded from
        // the same slot at once (a store-forwarding stall where there is
        // such a thing), four instructions for one. The temporary lives for
        // two instructions and is a register.
        MReg d = Lo(dest);
        MReg t = Temp();
        // (Any of long mode's registers has a low byte.)
        if (!X86Mode.Long) _m.ByteRegs.Add(t.Id);
        Emit(new MInstr(MOp.Setcc, t) { Cond = c, Width = 1 });
        EmitW(MOp.Movzx, 1, d, t);
    }

    private void SelectCompare(Instr i)
    {
        Cond c = IntCompare(i);
        SetCond(c, i.Dest!);
    }

    /// <summary>
    /// How an x87 compare result maps to flags. After fucompp / fnstsw /
    /// sahf, CF is "below", ZF is "equal" and PF is "unordered", with all
    /// three set for unordered; every ordered relation is chosen so that
    /// pattern reads as false, and equality has to test parity separately.
    /// The Pentium Pro's fucomip leaves exactly those three flags, so one
    /// mapping serves both.
    /// </summary>
    private readonly record struct FloatCond(Cond Cond, bool ParityFalse, bool ParityTrue);

    private FloatCond FloatCompare(Instr i)
    {
        Operand a = i.Operands[0];
        Operand b = i.Operands[1];
        // On the x87, ST(0) is whichever was loaded second and the flags
        // describe ST(0) ? ST(1); the order here is that of every relation.
        bool aOnTop = i.Op is Opcode.FGt or Opcode.FGe or Opcode.FEq or Opcode.FNe;
        if (InXmm(a.Type))
        {
            // UCOMISS x, y leaves the flags FUCOMIP leaves for ST(0) = x, ST(1) = y.
            SseCompare(aOnTop ? a : b, aOnTop ? b : a);
        }
        else
        {
            Fld(aOnTop ? b : a);
            Fld(aOnTop ? a : b);
            // WHERE THE FPU SETS EFLAGS ITSELF, from the Pentium Pro on, the
            // comparison is one instruction and EAX stays free. fnstsw is slow
            // on the P6 and the K7, and it writes AX, which the allocator must
            // keep clear or spill around at every comparison.
            if (Target.Current.X86Profile.FloatCmov)
            {
                Emit(MOp.Fucomipp);
            }
            else
            {
                Emit(MOp.Fucompp);
                Emit(MOp.Fnstsw);
                Emit(MOp.Sahf);
            }
        }
        return i.Op switch
        {
            Opcode.FEq => new FloatCond(Cond.E, true, false),
            Opcode.FNe => new FloatCond(Cond.Ne, false, true),
            Opcode.FLt or Opcode.FGt => new FloatCond(Cond.A, false, false),
            _ => new FloatCond(Cond.Ae, false, false),
        };
    }

    private void SelectFloatCompare(Instr i)
    {
        FloatCond fc = FloatCompare(i);
        MReg d = Lo(i.Dest!);
        // (Any of long mode's registers has a low byte.)
        if (!X86Mode.Long) _m.ByteRegs.Add(d.Id);
        Emit(new MInstr(MOp.Setcc, d) { Cond = fc.Cond, Width = 1 });
        if (fc.ParityFalse || fc.ParityTrue)
        {
            MReg p = Temp();
            if (!X86Mode.Long) _m.ByteRegs.Add(p.Id);
            Emit(new MInstr(MOp.Setcc, p) { Cond = fc.ParityFalse ? Cond.Np : Cond.P, Width = 1 });
            EmitW(fc.ParityFalse ? MOp.And : MOp.Or, 1, d, p);
        }
        EmitW(MOp.Movzx, 1, d, d);
    }

    private void SelectFloatAlu(Instr i)
    {
        MOp op = i.Op switch
        {
            Opcode.FAdd => MOp.Fadd,
            Opcode.FSub => MOp.Fsub,
            Opcode.FMul => MOp.Fmul,
            _ => MOp.Fdiv,
        };
        Fld(i.Operands[0]);
        EmitW(op, FWidth(i.Operands[1].Type), FHome(i.Operands[1]));
        Fstp(i.Dest!);
    }

    // ---- conversions ------------------------------------------------------------

    private void SelectNarrow(Instr i)
    {
        VReg d = i.Dest!;
        MReg src = R(i.Operands[0]);
        MReg lo = Lo(d);
        if (X86Mode.Long)
        {
            // Every register has a low byte and a low word, and MOVZX clears
            // the rest of the register; MOVSX carries the sign through the
            // whole register for an I64, and for an I32 is written into the
            // low half, which clears the upper (MInstr.To32).
            bool signed = i.Op is Opcode.SExt8 or Opcode.SExt16;
            int from = i.Op is Opcode.SExt8 or Opcode.ZExt8 ? 1 : 2;
            if (signed) Emit(new MInstr(MOp.Movsx, lo, src) { Width = from, To32 = WordOf(d.Type) == 4 });
            else EmitW(MOp.Movzx, from, lo, src);
            return;
        }
        switch (i.Op)
        {
            case Opcode.ZExt8:
                // `and` rather than movzx from a byte register: any register can do it.
                Mov(lo, src);
                Emit(MOp.And, lo, Imm(0xFF));
                break;
            case Opcode.ZExt16:
                EmitW(MOp.Movzx, 2, lo, src);
                break;
            case Opcode.SExt16:
                EmitW(MOp.Movsx, 2, lo, src);
                break;
            default:
                _m.ByteRegs.Add(src.Id);
                EmitW(MOp.Movsx, 1, lo, src);
                break;
        }
        if (d.Type == IrType.I64)
        {
            if (i.Op is Opcode.ZExt8 or Opcode.ZExt16)
            {
                Emit(MOp.Xor, Hi(d), Hi(d));
            }
            else
            {
                Mov(Hi(d), lo);
                Emit(MOp.Sar, Hi(d), Imm(31));
            }
        }
    }

    private void SelectIntToFloat(Instr i)
    {
        Operand src = i.Operands[0];
        int s = _m.Frame.Scratch;
        bool wide = src.Type == IrType.I64;
        if (wide)
        {
            (MOperand lo, MOperand hi) = PairRM(src);
            Mov(MMem.Frame(s), lo);
            Mov(MMem.Frame(s + 4), hi);
        }
        else
        {
            Mov(MMem.Frame(s), RM(src));
            if (i.Op == Opcode.UToF)
            {
                // fild is signed: a 32-bit unsigned value is the 64-bit value with a zero high half.
                Mov(MMem.Frame(s + 4), Imm(0));
            }
        }
        EmitW(MOp.Fild, wide || i.Op == Opcode.UToF ? 8 : 4, MMem.Frame(s));
        if (wide && i.Op == Opcode.UToF)
        {
            // fild read the value as signed; a set top bit means it was 2^64 too small.
            // 2^64 is a power of two, so a single-precision constant is exact.
            Emit(MOp.Test, MMem.Frame(s + 4), Imm(int.MinValue));
            MBlock fix = Aside();
            MBlock done = _m.NewBlock($"{_cur.Name}.{_splits++}", fix);
            Jcc(Cond.E, done);
            _cur = fix;
            Emit(MOp.Push, Imm(0x5F800000));
            EmitW(MOp.Fadd, 4, new MMem(Esp, 0));
            Emit(MOp.Add, Esp, Imm(4));
            _cur = done;
        }
        Fstp(i.Dest!);
    }

    private void SelectFloatToIntCore(Instr i, bool unsignedHighHalf = false)
    {
        VReg d = i.Dest!;
        // IN RANGE, SSE TRUNCATES AS C# DOES. SelectFloatToInt has sent NaN,
        // overflow and the negative unsigned cases to blocks of their own, so
        // the operand here is finite and inside the destination's range, where
        // cvttss2si and cvttsd2si answer exactly what .NET does, and need no
        // FNSTCW/FLDCW round trip: FLDCW is an expensive instruction on the P6
        // and the K7. They read the float's home, or its XMM register. Only
        // code whose thread owns its state (Lowering.OwnsFpuState), and only
        // where --cpu has SSE: the operating system enables it (CR4.OSFXSR)
        // and keeps it, as it keeps the x87 and MMX state AutomaticPacked
        // borrows -- Linux wherever the processor has it, Windows where that
        // --cpu says it does. 32-bit SSE has no 64-bit integer result, so
        // Int64, and the UInt32 that needs the 64-bit store, stay on the x87
        // (a UInt32 of the XMM class never comes here: SseToUInt).
        bool single = FWidth(i.Operands[0].Type) == 4;
        if (!unsignedHighHalf && i.Op == Opcode.FToI && d.Type == IrType.I32 && SseHere
            && Target.Current.X86Profile.Has(single ? X86Feature.Sse : X86Feature.Sse2))
        {
            Emit(single ? MOp.Cvttss2si : MOp.Cvttsd2si, Lo(d), InXmm(i.Operands[0].Type) ? X(i.Operands[0]) : FHome(i.Operands[0]));
            return;
        }
        int s = _m.Frame.Scratch;
        Fld(i.Operands[0]);
        if (unsignedHighHalf)
        {
            // Convert the upper half of UInt64 through a signed FISTP, without
            // overflowing its signed range. The power-of-two subtraction is exact.
            Emit(MOp.Push, Imm(0x5f000000));
            EmitW(MOp.Fsub, 4, new MMem(Esp, 0)); Emit(MOp.Add, Esp, Imm(4));
        }
        // fistp rounds by the control word, which defaults to nearest; C#
        // truncates. Save the word, set RC=11 (chop), convert, restore.
        EmitW(MOp.Fnstcw, 2, MMem.Frame(s));
        MReg cw = Temp();
        EmitW(MOp.Movzx, 2, cw, MMem.Frame(s));
        Emit(MOp.Or, cw, Imm(0xC00));
        EmitW(MOp.Mov, 2, MMem.Frame(s + 2), cw);
        EmitW(MOp.Fldcw, 2, MMem.Frame(s + 2));
        // An unsigned 32-bit result needs the 64-bit store: the 32-bit form
        // cannot represent anything above 2^31 - 1.
        bool qword = d.Type == IrType.I64 || i.Op == Opcode.FToU;
        EmitW(MOp.Fistp, qword ? 8 : 4, MMem.Frame(s + 8));
        EmitW(MOp.Fldcw, 2, MMem.Frame(s));
        Mov(Lo(d), MMem.Frame(s + 8));
        if (d.Type == IrType.I64)
        {
            Mov(Hi(d), MMem.Frame(s + 12));
            if (unsignedHighHalf) Emit(MOp.Or, Hi(d), Imm(int.MinValue));
        }
    }

    private void SelectBits(Instr i)
    {
        VReg d = i.Dest!;
        Operand src = i.Operands[0];
        if (InXmm(d.Type))
        {
            SseFromBits(d, src);
            return;
        }
        if (InXmm(src.Type))
        {
            SseToBits(d, src);
            return;
        }
        // An x87 constant's home is the pool's word: nothing to write.
        if (PoolHome(d) is not null) return;
        switch (d.Type)
        {
            case IrType.I32:
                Mov(Lo(d), FHome(src));
                break;
            case IrType.I64:
            {
                MMem home = FHome(src);
                Mov(Lo(d), home);
                Mov(Hi(d), Displaced(home, 4));
                break;
            }
            case IrType.F32:
                Mov(FHome(d), RM(src));
                break;
            default:
            {
                (MOperand lo, MOperand hi) = PairRM(src);
                MMem home = FHome(d);
                Mov(home, lo);
                Mov(Displaced(home, 4), hi);
                break;
            }
        }
    }

    // ---- memory -------------------------------------------------------------------

    private void SelectLoad(Instr i)
    {
        if (PackedValueLane(i)) return;
        VReg d = i.Dest!;
        MMem m = PackedValueBytes(i.Operands[0], i.Offset) ?? Address(i.Operands[0], i.Offset);
        if (i.Device) m = m.AsDevice();
        LoadInto(d, m, i.Size, i.Signed);
    }

    /// <summary>
    /// A METADATA REFERENCE READ (Opcode.LoadRef, DescriptorLayout): the 32-bit
    /// word, sign-extended to the machine's, and the anchor added -- the
    /// operand itself when it is the anchor (an object's word 0: `mov r,[vt+o];
    /// add r,vt`), or the operand plus RefAnchor (`lea r,[base+r+a]`). A
    /// nullable reference that is 0 stays 0; a tagged one (an identity field a
    /// compile that is not the whole program reads) with bit 0 set is read
    /// through the slot it names, out of line. One sequence on both targets.
    /// </summary>
    private void SelectLoadRef(Instr i)
    {
        VReg d = i.Dest!;
        MReg r = Lo(d);
        int word = X86Mode.Word;
        MMem at = Address(i.Operands[0], i.Offset);
        if (X86Mode.Long) EmitW(MOp.Movsx, 4, r, at);
        else MovW(r, at, 4);
        // THE HOT PATH FALLS THROUGH: `done` right after this block (the jump
        // to it the encoder drops), the read through a slot out of line at
        // the function's end -- a not-taken test and branch on the direct
        // path, as the design counts it (4.2), no taken jump over a cold block.
        MBlock? done = i.RefNullable || i.RefTagged ? _m.NewBlock($"{_cur.Name}.{_splits++}", _cur) : null;
        MBlock? indirect = i.RefTagged ? _m.NewBlock($"{_cur.Name}.{_splits++}") : null;
        if (i.RefNullable)
        {
            EmitW(MOp.Test, word, r, r);
            Jcc(Cond.E, done!);
        }
        if (indirect is not null)
        {
            EmitW(MOp.Test, 4, r, Imm(1));
            Jcc(Cond.Ne, indirect);
        }
        AddAnchor(i, r);
        if (done is null) return;
        Jmp(done);
        if (indirect is not null)
        {
            // The slot's address is the anchor plus the word less its tag.
            _cur = indirect;
            AddAnchor(i, r);
            MovW(r, new MMem(r, -1), word);
            Jmp(done);
        }
        _cur = done;
    }

    /// <summary>A LoadRef's anchor added to the word in `r`: the operand, plus RefAnchor.</summary>
    private void AddAnchor(Instr i, MReg r)
    {
        int word = X86Mode.Word;
        if (i.Operands[0] is RegOperand b && (b.Type == IrType.I32 || b.Type == IrType.I64))
        {
            if (i.RefAnchor == 0) EmitW(MOp.Add, word, r, Lo(b.Reg));
            else EmitW(MOp.Lea, word, r, new MMem(Lo(b.Reg), i.RefAnchor) { Index = r });
            return;
        }
        // A record the code names (a descriptor, a table): its anchor's
        // address made as any symbol's, then added.
        MReg anchor = Temp();
        EmitW(MOp.Lea, word, anchor, Address(i.Operands[0], i.RefAnchor));
        EmitW(MOp.Add, word, r, anchor);
    }

    /// <summary>`size` bytes at `m` into d, widened as d's type and `signed` say: SelectLoad's, and an asm block's slot read back (TryInlineAsm, TryInlineAsmL).</summary>
    private void LoadInto(VReg d, MMem m, int size, bool signed)
    {
        if (d.Type.IsFloat())
        {
            // A width the XMM class converts itself; SSE alone has no double.
            if (InXmm(d.Type) && (size == FWidth(d.Type) || _xmm64)) { SseLoad(d, m, size); return; }
            if (size == FWidth(d.Type)) { CopyFloatBits(FHome(d), m, size); return; }
            EmitW(MOp.Fld, size, m);
            Fstp(d);
            return;
        }
        // AN INTEGER'S ONE REGISTER IN LONG MODE holds all of it: MOVSX there
        // carries the sign through the whole register for an I64 and is
        // written into the low half for an I32 (MInstr.To32), four signed
        // bytes into an I64 are MOVSXD, four unsigned a 32-bit move, and
        // eight one move. On i386 an I64 is the pair, its high word made
        // after.
        MReg lo = Lo(d);
        switch (size)
        {
            case 1:
            case 2:
                if (signed) Emit(new MInstr(MOp.Movsx, lo, m) { Width = size, To32 = X86Mode.Long && d.Type == IrType.I32 });
                else EmitW(MOp.Movzx, size, lo, m);
                break;
            case 4:
                if (X86Mode.Long && signed && d.Type == IrType.I64) EmitW(MOp.Movsx, 4, lo, m);
                else MovW(lo, m, 4);
                break;
            case 8:
            {
                if (d.Type != IrType.I64)
                {
                    Error("8-byte load into a 32-bit register");
                    return;
                }
                if (X86Mode.Long)
                {
                    MovW(lo, m, 8);
                    break;
                }
                MMem m4 = Displaced(m, 4);
                // Load the half that is not the base register last, so the
                // address survives until both halves are read.
                if (m.Base is not null && m.Base.Id == lo.Id)
                {
                    Mov(Hi(d), m4);
                    Mov(lo, m);
                }
                else
                {
                    Mov(lo, m);
                    Mov(Hi(d), m4);
                }
                break;
            }
            default:
                Error($"load of size {size}");
                break;
        }
        if (Pairs(d.Type) && size < 8)
        {
            if (signed)
            {
                Mov(Hi(d), lo);
                Emit(MOp.Sar, Hi(d), Imm(31));
            }
            else
            {
                Emit(MOp.Xor, Hi(d), Hi(d));
            }
        }
    }

    private void SelectStore(Instr i)
    {
        // Long mode: a Packed64 kept in a register, written whole (Select.PackedValues).
        if (X86Mode.Long && PackedValueStore(i)) return;
        MMem m = Address(i.Operands[0], i.Offset);
        // A device's register (Instr.Device): the operand says so to every
        // pass after (MMem.Device), as a device's load's does.
        if (i.Device) m = m.AsDevice();
        StoreFrom(m, i.StoredValue, i.Size);
    }

    /// <summary>`size` bytes of v at `m`: SelectStore's, and an asm block's slot filled (TryInlineAsm, TryInlineAsmL).</summary>
    private void StoreFrom(MMem m, Operand v, int size)
    {
        if (v.Type.IsFloat())
        {
            if (InXmm(v.Type) && (size == FWidth(v.Type) || _xmm64)) { SseStore(m, v, size); return; }
            if (size == FWidth(v.Type)) { CopyFloatBits(m, FHome(v), size); return; }
            Fld(v);
            EmitW(MOp.Fstp, size, m);
            return;
        }
        switch (size)
        {
            case 1:
            case 2:
            {
                // The low bytes of the value's (low) register. Any of long
                // mode's registers has a low byte.
                MOperand src = Pairs(v.Type) ? PairRM(v).Lo : RM(v, 4);
                if (src is MReg r && size == 1 && !X86Mode.Long)
                {
                    _m.ByteRegs.Add(r.Id);
                }
                if (src is MImm imm)
                {
                    src = Imm(imm.Value & (size == 1 ? 0xFF : 0xFFFF));
                }
                EmitW(MOp.Mov, size, m, src);
                break;
            }
            case 4:
                MovW(m, Pairs(v.Type) ? PairRM(v).Lo : RM(v, 4), 4);
                break;
            case 8:
            {
                if (X86Mode.Long)
                {
                    // One register, or an immediate thirty-two bits hold sign-extended (RM).
                    MovW(m, RM(v, 8), 8);
                    break;
                }
                (MOperand lo, MOperand hi) = PairRM(v);
                Mov(m, lo);
                Mov(Displaced(m, 4), hi);
                break;
            }
            default:
                Error($"store of size {size}");
                break;
        }
    }

    private bool SelectFrameSet(Instr i)
    {
        if (SelectMmxFrameZero(i)) return true;
        if (i.Operands[2] is not ImmOperand count || count.Value < 0 || count.Value > 32
            || i.Operands[1] is not ImmOperand fill) return false;
        if (count.Value == 0) return true;
        Operand address = i.Operands[0];
        for (int depth = 0; depth < 8 && address is RegOperand r; depth++)
        {
            if (!_definitions.TryGetValue(r.Reg, out Instr? definition) || definition is null
                || definition.Op is not (Opcode.Copy or Opcode.Trunc64 or Opcode.ZExt32)) return false;
            address = definition.Operands[0];
        }
        // Restrict widened stores to known frame storage, never arbitrary
        // pointers or device memory. Frame slot alignment also avoids AC faults.
        if (address is not SlotOperand slot || slot.Slot.Align < 4 || count.Value > slot.Slot.Bytes) return false;
        int start = _m.Frame.SlotOffset(slot.Slot);
        int length = (int)count.Value;
        uint repeated = unchecked((uint)(byte)fill.Value * 0x01010101u);
        int offset = 0;
        while (offset + 4 <= length)
        {
            EmitW(MOp.Mov, 4, MMem.Frame(start + offset), Imm(unchecked((int)repeated)));
            offset += 4;
        }
        if (offset + 2 <= length)
        {
            EmitW(MOp.Mov, 2, MMem.Frame(start + offset), Imm(repeated & 65535));
            offset += 2;
        }
        if (offset < length) EmitW(MOp.Mov, 1, MMem.Frame(start + offset), Imm(repeated & 255));
        return true;
    }

    // WHOLE WORDS, like MemCopy beside it. This wrote one byte a time --
    // rep stosb for every length, however long -- while a copy of the same
    // bytes went four at a time. On a Pentium 233 that made CLEARING a page
    // 185 microseconds against 47 to COPY one: four times the cost for half
    // the memory traffic, on the path of every anonymous page fault, every
    // new page table and every frame the allocator hands out. No emulator
    // shows it; the board was asked and said so.
    private void SelectMemSet(Instr i)
    {
        if (_streamFill is { } fill) StreamedOr(i, fill, () => InlineMemSet(i));
        else InlineMemSet(i);
    }

    /// <summary>
    /// A LONG BLOCK THE RUNTIME'S WAY: `inline`, the REP form, where the
    /// length is under _streamBytes, and a call of `routine` (the destination,
    /// the source or the fill value, the length: three words, as
    /// Runtime.StreamCopy and StreamFill take them) where it is not. Here, past every pass that
    /// reads the MemCopy or the MemSet as what it is (escape, regions, the
    /// fields' rules), and not in the IR, where it would be a call to them.
    /// </summary>
    private void StreamedOr(Instr i, string routine, Action inline)
    {
        bool longMode = X86Mode.Long;
        // A processor with no cache to stream around: the inline form, asking nothing.
        if (_streamBytes == int.MaxValue) { inline(); return; }
        // A LENGTH KNOWN HERE asks nothing as it runs: under _streamBytes
        // the inline form alone, at it and over the call alone.
        if (i.Operands[2] is ImmOperand { Value: var known })
        {
            if (known < _streamBytes) inline();
            else StreamCall(i, routine, longMode ? RL(i.Operands[2]) : null);
            return;
        }
        MReg n = Temp();
        if (longMode)
        {
            MovL(n, RL(i.Operands[2]));
            EmitW(MOp.Cmp, 8, n, Imm(_streamBytes));
        }
        else
        {
            Mov(n, RM(i.Operands[2]));
            Emit(MOp.Cmp, n, Imm(_streamBytes));
        }
        MBlock big = Aside();
        MBlock done = _m.NewBlock($"{_cur.Name}.{_splits++}", big);
        Jcc(Cond.Ae, big);
        inline();
        Jmp(done);
        _cur = big;
        StreamCall(i, routine, n);
        Jmp(done);
        _cur = done;
    }

    /// <summary>
    /// The call of a stream routine: the destination, the source or the
    /// fill value, and the length (`n`, where it is in a register already;
    /// else the instruction's own operand). A CALL LIKE ANY OTHER to the
    /// allocator: in long mode it changes every XMM register and the
    /// general ones a call may, on a path that runs only for a block of
    /// _streamBytes and over, where the REP form changed four registers.
    /// </summary>
    private void StreamCall(Instr i, string routine, MReg? n)
    {
        bool longMode = X86Mode.Long;
        // Its three words in the registers the convention gives a call's
        // first three (Conventions.Current: EAX, EDX, ECX; RDI, RSI, RDX).
        ArgPlace[] places = Conventions.Current.Arguments(StreamWords).Places;
        MReg first = MReg.Of(places[0].Register), second = MReg.Of(places[1].Register), third = MReg.Of(places[2].Register);
        if (longMode)
        {
            // Each value in a register of its own before any goes to its place.
            MReg to = RL(i.Operands[0]), other = RL(i.Operands[1]);
            MovL(first, to);
            MovL(second, other);
            MovL(third, n!);
            Emit(new MInstr(MOp.Call, MImm.Sym(routine, 0)) { IntArgs = 3 });
        }
        else
        {
            Mov(first, RM(i.Operands[0]));
            Mov(second, RM(i.Operands[1]));
            Mov(third, n is not null ? n : RM(i.Operands[2]));
            Emit(new MInstr(MOp.Call, SymbolAddress(routine, 0), first, second, third) { CallReloc = RelocKind.Rel32 });
        }
    }

    /// <summary>The stream routines' three arguments as the convention places them: three words (a long mode word's place is an int's too).</summary>
    private static readonly IrType[] StreamWords = { IrType.I32, IrType.I32, IrType.I32 };

    // ---- the string instructions, a word of the mode at a time ------------------
    //
    // REP STOS and REP MOVS take their address and count in the mode's whole
    // registers and go by its word -- MOVSD's four bytes, MOVSQ's eight --
    // with what is left over a byte at a time. One method each for both
    // modes: the word, the instruction and the shift that divides by it are
    // what differ.

    private static int StringWord => X86Mode.Word;
    private static int StringShift => X86Mode.Long ? 3 : 2;

    /// <summary>A constant count into ECX (RCX): long mode's by the shortest move that makes it.</summary>
    private void StringCount(long count)
    {
        if (X86Mode.Long) LoadConstant(Ecx, count, 8); else Mov(Ecx, Imm(count));
    }

    private void InlineMemSet(Instr i)
    {
        int word = StringWord;
        MOp words = X86Mode.Long ? MOp.RepStosq : MOp.RepStosd;
        MovW(Edi, RM(i.Operands[0], word), word);

        // The fill byte in every lane of the word, so the words below carry it.
        if (i.Operands[1] is ImmOperand fill)
        {
            if (X86Mode.Long) LoadConstant(Eax, unchecked((long)((byte)fill.Value * 0x0101010101010101UL)), 8);
            else Mov(Eax, Imm(unchecked((int)((uint)(byte)fill.Value * 0x01010101u))));
        }
        else if (X86Mode.Long)
        {
            // No IMUL takes sixty-four bits of immediate: the ones in a register.
            MReg ones = Temp();
            EmitW(MOp.Movzx, 1, Eax, R(i.Operands[1]));
            MovW(ones, Imm(0x0101010101010101L), 8);
            EmitW(MOp.Imul, 8, Eax, ones);
        }
        else
        {
            Mov(Eax, RM(i.Operands[1]));
            Emit(MOp.And, Eax, Imm(0xFF));
            Emit(MOp.Imul3, Eax, Eax, Imm(unchecked((int)0x01010101u)));
        }

        if (i.Operands[2] is ImmOperand n)
        {
            if (n.Value / word > 0)
            {
                StringCount(n.Value / word);
                Emit(words);
            }
            if (n.Value % word > 0)
            {
                StringCount(n.Value % word);
                Emit(MOp.RepStosb);
            }
            return;
        }

        MovW(Ecx, RM(i.Operands[2], word), word);
        // REP consumes ECX, so the remainder is kept before the words go.
        MReg remainder = Temp();
        MovW(remainder, Ecx, word);
        EmitW(MOp.Shr, word, Ecx, Imm(StringShift));
        Emit(words);
        MovW(Ecx, remainder, word);
        EmitW(MOp.And, word, Ecx, Imm(word - 1));
        Emit(MOp.RepStosb);
    }

    private void SelectMemCopy(Instr i)
    {
        // A packed value kept in a register, copied whole (both modes).
        if (PackedValueMemCopy(i)) return;
        // Long mode: a small copy of known length as moves (SmallCopyL), any
        // other by the string instructions. i386's ways with the MMX
        // registers, a small copy and the runtime's streamed routine are
        // its own.
        if (X86Mode.Long)
        {
            if (SmallCopyL(i)) return;
            if (_streamCopy is { } streamed) StreamedOr(i, streamed, () => InlineMemCopy(i));
            else InlineMemCopy(i);
            return;
        }
        if (SelectMmxFrameCopy(i)) return;
        if (SelectSmallCopy(i)) return;
        if (_streamCopy is { } copy) StreamedOr(i, copy, () => InlineMemCopy(i));
        else InlineMemCopy(i);
    }

    private void InlineMemCopy(Instr i)
    {
        int word = StringWord;
        MOp words = X86Mode.Long ? MOp.RepMovsq : MOp.RepMovsd;
        MovW(Edi, RM(i.Operands[0], word), word);
        MovW(Esi, RM(i.Operands[1], word), word);
        if (i.Operands[2] is ImmOperand n)
        {
            // A constant length: whole words with movsd (movsq), the remainder with movsb.
            if (n.Value / word > 0)
            {
                StringCount(n.Value / word);
                Emit(words);
            }
            if (n.Value % word > 0)
            {
                StringCount(n.Value % word);
                Emit(MOp.RepMovsb);
            }
            return;
        }
        MovW(Ecx, RM(i.Operands[2], word), word);
        // Runtime-sized copies (including heap reallocation) should move whole
        // words rather than dispatching every byte separately on legacy x86.
        // Retain the original count across REP, which consumes ECX.
        MReg remainder = Temp();
        MovW(remainder, Ecx, word);
        EmitW(MOp.Shr, word, Ecx, Imm(StringShift));
        Emit(words);
        MovW(Ecx, remainder, word);
        EmitW(MOp.And, word, Ecx, Imm(word - 1));
        Emit(MOp.RepMovsb);
    }

    // A SMALL CONSTANT COPY IS WORD MOVES, not REP MOVSD: a struct of two or
    // three words (an enumerator, a tuple, a span) is copied at every foreach
    // and every pass by value, and REP's start-up costs more than the copy --
    // the hottest instruction of the native compiler's escape analysis was
    // one. In ascending order a word at a time, as MOVSD goes, so an
    // overlapping copy reads what it read before.
    private const int SmallCopyBytes = 32;

    private static bool Addressable(Operand o) => o is RegOperand { Type: IrType.I32 } or SymOperand or SlotOperand;

    private bool SelectSmallCopy(Instr i)
    {
        if (i.Operands[2] is not ImmOperand { Value: > 0 and <= SmallCopyBytes } n
            || !Addressable(i.Operands[0]) || !Addressable(i.Operands[1])) return false;
        MMem destination = Address(i.Operands[0], 0), source = Address(i.Operands[1], 0);
        int offset = 0;
        for (; offset + 4 <= n.Value; offset += 4)
        {
            MReg word = Temp();
            Mov(word, Displaced(source, offset));
            Mov(Displaced(destination, offset), word);
        }
        for (; offset < n.Value; offset++)
        {
            // Stored a byte: one of the four with a low byte (ByteRegs).
            MReg tail = Temp();
            _m.ByteRegs.Add(tail.Id);
            EmitW(MOp.Movzx, 1, tail, Displaced(source, offset));
            EmitW(MOp.Mov, 1, Displaced(destination, offset), tail);
        }
        return true;
    }

    private void SelectAtomic(Instr i)
    {
        VReg d = i.Dest!;
        if (Pairs(d.Type))
        {
            Error("64-bit atomics are not available on a 486");
            return;
        }
        // One register, of the value's width (eight for long mode's I64).
        int w = WordOf(d.Type);
        MMem m = Address(i.Operands[0], 0);
        switch (i.Op)
        {
            // THE RESULT'S REGISTER IS WRITTEN BEFORE THE MEMORY IS NAMED, so
            // one that is also the address -- `p = swap(*p, v)` -- goes
            // through a temporary (DestPair, every operand counted, so one
            // that is the value too: a move the allocator makes nothing of):
            // written first, the instruction addressed through the value.
            // (The 64-bit LOCK XADD, XCHG and CMPXCHG are long mode's: a 486
            // had none, the error above.)
            case Opcode.AtomicSwap:
            {
                // xchg with a memory operand locks the bus by itself.
                var dest = DestPair(i, 0);
                MovW(dest.Lo, RM(i.Operands[1], w), w);
                EmitW(MOp.Xchg, w, m, dest.Lo);
                Commit(i, dest);
                break;
            }
            case Opcode.AtomicAdd:
            {
                var dest = DestPair(i, 0);
                MovW(dest.Lo, RM(i.Operands[1], w), w);
                Emit(new MInstr(MOp.Xadd, m, dest.Lo) { Width = w, Lock = true });
                Commit(i, dest);
                break;
            }
            case Opcode.AtomicCas:
            {
                MReg value = R(i.Operands[2]);
                MovW(Eax, RM(i.Operands[1], w), w);
                Emit(new MInstr(MOp.Cmpxchg, m, value) { Width = w, Lock = true });
                MovW(Lo(d), Eax, w);
                break;
            }
            default:
            {
                // No single locked instruction returns the old value of a
                // bitwise op: read, compute, and cmpxchg until it sticks.
                MOp op = i.Op == Opcode.AtomicAnd ? MOp.And : i.Op == Opcode.AtomicOr ? MOp.Or : MOp.Xor;
                MOperand v = RM(i.Operands[1], w);
                MovW(Eax, m, w);
                MBlock loop = Split();
                MReg t = Temp();
                MovW(t, Eax, w);
                EmitW(op, w, t, v);
                Emit(new MInstr(MOp.Cmpxchg, m, t) { Width = w, Lock = true });
                Jcc(Cond.Ne, loop);
                Split();
                MovW(Lo(d), Eax, w);
                break;
            }
        }
    }

    // ---- calls ----------------------------------------------------------------------

    /// <summary>Push one argument; returns the bytes it took.</summary>
    private int PushArg(Operand o)
    {
        switch (o.Type)
        {
            case IrType.I64:
            {
                (MOperand lo, MOperand hi) = PairRM(o);
                Emit(MOp.Push, hi);
                Emit(MOp.Push, lo);
                return 8;
            }
            case IrType.F64 when InXmm(o.Type):
            case IrType.F32 when InXmm(o.Type):
                return SsePush(o);
            case IrType.F64:
            {
                MMem home = FHome(o);
                Emit(MOp.Push, Displaced(home, 4));
                Emit(MOp.Push, home);
                return 8;
            }
            case IrType.F32:
                Emit(MOp.Push, FHome(o));
                return 4;
            default:
                Emit(MOp.Push, RM(o));
                return 4;
        }
    }

    /// <summary>
    /// The pseudo-call at the head of a landing pad (`__exception`), both
    /// modes: the unwinder arrived with the exception in the accumulator
    /// and nothing else defined. False for any other call.
    /// </summary>
    private bool LandingPadHead(Instr i)
    {
        if (i.Op != Opcode.Call || i.Callee != "__exception") return false;
        if (i.Dest is not null) Emit(MOp.Mov, Whole(i.Dest), MReg.Of(Gpr.Eax));
        return true;
    }

    /// <summary>Where the convention puts a call's arguments: its operands from `first` on (a call through an address has the address before them), in the register form or the stack-only one.</summary>
    private static CallPlan PlanOf(Instr i, int first, bool registers = true)
    {
        IrType[] types = new IrType[i.Operands.Count - first];
        for (int k = 0; k < types.Length; k++) types[k] = i.Operands[first + k].Type;
        return Conventions.Current.Arguments(types, registers);
    }

    /// <summary>
    /// A CALL, both modes: the landing pad's pseudo-call and a machine
    /// intrinsic are no calls at all; any other is its arguments placed as
    /// the convention says and the call made (CallSequence), and then the
    /// result taken from where the convention brings it back (TakeResult).
    /// </summary>
    private void SelectCall(Instr i)
    {
        bool longMode = X86Mode.Long;
        if (LandingPadHead(i)) return;

        if (_barrierCallsRuntime && i.Op == Opcode.Call && i.Callee is MachineIntrinsics.CardMark or MachineIntrinsics.Barrier)
        {
            Instr routine = new()
            {
                Op = Opcode.Call, Line = i.Line,
                Callee = i.Callee == MachineIntrinsics.CardMark ? Corsac.Lang.Lto.RuntimeAbi.CardMark : Corsac.Lang.Lto.RuntimeAbi.WriteBarrier,
            };
            routine.Operands.AddRange(i.Operands);
            SelectCall(routine);
            return;
        }

        if (i.Op == Opcode.Call && i.Callee is { } callee && callee.StartsWith(MachineIntrinsics.Prefix, StringComparison.Ordinal))
        {
            if (longMode) SelectMachineIntrinsicL(callee, i); else SelectMachineIntrinsic(callee, i);
            return;
        }

        int first = i.Op == Opcode.CallIndirect ? 1 : 0;
        CallSequence(i, first);
        if (i.Dest is not null) TakeResult(i.Dest);
    }

    /// <summary>
    /// A CALL'S SEQUENCE, both modes, from the convention's plan (PlanOf):
    /// the stack made ready for what the callee may assume, the stack
    /// arguments pushed the last first, the target read, the register
    /// arguments made and then moved to their homes, the call, the stack
    /// put back. What is the mode's own is said where it is: how an
    /// argument is pushed (PushArgument), i386's register form and the
    /// words a stub entry sets itself (RegisterArgs), and how the call says
    /// what it reads.
    /// </summary>
    private void CallSequence(Instr i, int first)
    {
        bool longMode = X86Mode.Long;
        int w = X86Mode.Word;
        Convention convention = Conventions.Current;
        bool native = NativeCall.Is(i);
        // WHERE EACH ARGUMENT GOES is the convention's word (PlanOf), as at
        // the callee's entry (LoadParams): System V's one form; i386's
        // register form for a call to a function that takes its first words
        // so (RegisterArgs.Applies), its stack-only one for a call into C
        // and the rest.
        CallPlan plan = PlanOf(i, first, longMode || !native && RegisterArgs.Applies(i));
        // A CALL INTO WINDOWS from a 64-bit Windows image is Windows' x64
        // convention's (Conventions.Windows64): positional registers, the
        // shadow space under the stack arguments, a float copied into its
        // general register too. The image's own calls stay System V's.
        bool win64 = longMode && native && X86Mode.Windows;
        int shadow = 0;
        if (win64)
        {
            IrType[] types = new IrType[i.Operands.Count - first];
            for (int k = 0; k < types.Length; k++) types[k] = i.Operands[first + k].Type;
            plan = Conventions.Windows64.Arguments(types);
            shadow = Conventions.Windows64.StackArgumentsAt - 16;
        }

        // THE STACK AT WHAT THE CALLEE MAY ASSUME. This backend's frames keep
        // the convention's own alignment, so a pad beneath the arguments
        // brings a call to it (System V's sixteen: none, or a word). A call
        // into C that asks more than the frames keep -- i386 System V's
        // sixteen, where GCC keeps SSE spills, against this backend's four
        // -- has the stack pointer kept, aligned down and then padded; the
        // arguments themselves are all reached through the frame base or
        // registers, never through the stack pointer, so moving it under
        // them is safe.
        int alignment = native && !win64 ? convention.NativeStackAlignment : convention.StackAlignment;
        int pad = (alignment - (plan.StackBytes + shadow) % alignment) % alignment;
        MReg? savedSp = null;
        if (alignment > convention.StackAlignment)
        {
            savedSp = _m.NewReg();
            MovW(savedSp, Esp, w);
            EmitW(MOp.And, w, Esp, Imm(-alignment));
        }
        if (pad != 0) EmitW(MOp.Sub, w, Esp, Imm(pad));

        // THE STACK ARGUMENTS, the last first.
        int pushed = 0;
        for (int k = i.Operands.Count - 1; k >= first; k--)
            if (!plan.Places[k - first].InRegister) pushed += PushArgument(i.Operands[k]);

        // A call through an address as one by name: a virtual or an
        // interface slot, a delegate's target, a word (Sys.Call). The
        // address is the register it is in: the allocation keeps it out of
        // the registers the arguments are moved into (they are written
        // while it is live), may leave it in memory (Roles.Foldable), and a
        // target loaded only to be called is called where it lies
        // (AddressFold's step 5).
        MReg? target = i.Op == Opcode.CallIndirect ? longMode ? RL(i.Operands[0]) : R(i.Operands[0]) : null;

        // THE REGISTER ARGUMENTS, each made first and only then moved to its
        // home: making one may need a temporary, and none of the homes may
        // be taken while it is made. Not i386's words a function's way in
        // with its numbers sets itself (RegisterArgs.Given).
        int given = longMode ? 0 : RegisterArgs.Given(i);
        List<(MOperand Value, ArgPlace Place, int Width)> moves = new();
        for (int k = first; k < i.Operands.Count; k++)
        {
            ArgPlace place = plan.Places[k - first];
            if (!place.InRegister || (given >> k & 1) != 0) continue;
            Operand o = i.Operands[k];
            if (place.Kind == PlaceKind.Float) moves.Add((F(o), place, Width(o.Type)));
            else moves.Add((longMode ? RL(o) : RM(o), place, w));
        }
        // (i386's call names the registers it reads; long mode's counts them, IntArgs and FloatArgs.)
        List<MOperand> reads = new(moves.Count + 1);
        foreach ((MOperand value, ArgPlace place, int width) in moves)
        {
            MReg home = place.Kind == PlaceKind.Float ? MReg.Xmm(place.Register) : MReg.Of(place.Register);
            EmitW(place.Kind == PlaceKind.Float ? MOp.MovF : MOp.Mov, width, home, value);
            reads.Add(home);
        }
        // Windows' variadic callee takes a float from the general register of
        // its position (Microsoft's convention: "duplicated in the
        // corresponding general-purpose register"); every callee ignores it.
        if (win64)
        {
            foreach ((MOperand _, ArgPlace place, int _) in moves)
                if (place.Kind == PlaceKind.Float)
                    EmitW(MOp.MovGx, 8, MReg.Of(Corsac.Lang.X86.Conventions.Win64Positions[place.Register]), MReg.Xmm(place.Register));
            // The shadow space, under the stack arguments pushed above.
            EmitW(MOp.Sub, w, Esp, Imm(shadow));
        }

        // A CALL INTO C where the convention has a variadic callee read how
        // many vector registers carry arguments (System V's AL): every other
        // function ignores it, so a native call always says.
        if (native && !win64 && convention.NativeCountsVectorArguments) MovW(Eax, Imm(plan.Floats), 4);

        if (target is null && !native && i.Callee == Corsac.Lang.Lto.RuntimeAbi.Poll && i.Operands.Count == 0)
        {
            // THE BACK EDGE'S POLL keeps the general registers (MOp.CallSafe).
            Emit(new MInstr(MOp.CallSafe, SymbolAddress(i.Callee!, 0)));
        }
        else
        {
            MOperand callee = target is not null ? target : SymbolAddress(NativeCall.Symbol(i.Callee!), 0);
            MOp op = target is null ? MOp.Call : MOp.CallInd;
            if (longMode) Emit(new MInstr(op, callee) { IntArgs = plan.Generals, FloatArgs = plan.Floats, FloatMask = plan.FloatMask, NativeAl = native && !win64, Win64 = win64 });
            else
            {
                reads.Insert(0, callee);
                Emit(new MInstr(op, reads.ToArray()) { Native = native });
            }
        }

        if (savedSp is not null) MovW(Esp, savedSp, w);
        else if (pushed + pad + shadow > 0) EmitW(MOp.Add, w, Esp, Imm(pushed + pad + shadow));
    }

    /// <summary>One stack argument pushed, the mode's way; the bytes it took.</summary>
    private int PushArgument(Operand o)
    {
        if (!X86Mode.Long) return PushArg(o);
        if (o.Type.IsFloat())
        {
            EmitW(MOp.Sub, 8, Rsp, Imm(8));
            EmitW(MOp.MovF, Width(o.Type), new MMem(Rsp, 0), F(o));
        }
        else
        {
            Emit(MOp.Push, RML(o, 8));
        }
        return 8;
    }

    /// <summary>
    /// A CALL'S RESULT FROM WHERE THE CONVENTION BRINGS IT BACK (Conventions.
    /// Current's Result), both modes: long mode's from RAX or XMM0; i386's
    /// a word from EAX, a 64-bit integer's two from EAX and EDX, a float
    /// off the x87's stack.
    /// </summary>
    private void TakeResult(VReg d)
    {
        ArgPlace[] back = Conventions.Current.Result(d.Type);
        if (X86Mode.Long)
        {
            if (back[0].Kind == PlaceKind.Float) EmitW(MOp.MovF, Width(d.Type), V(d), MReg.Xmm(back[0].Register));
            else MovL(V(d), MReg.Of(back[0].Register), Width(d.Type));
            return;
        }
        if (back[0].Kind == PlaceKind.FloatStack)
        {
            Fstp(d);
            return;
        }
        Mov(Lo(d), MReg.Of(back[0].Register));
        if (back.Length > 1) Mov(Hi(d), MReg.Of(back[1].Register));
    }

    /// <summary>
    /// A RETURN: the value into the convention's place for it (Conventions.
    /// Current's Result), then the way out -- which says what carries the
    /// value, for the registers the instruction reads (Implicit.Uses): by
    /// its width on i386 (EAX, or EDX with it), by the counts in long mode.
    /// </summary>
    private void SelectRet(Instr i)
    {
        bool longMode = X86Mode.Long;
        int ints = 0, floats = 0, width = 0;
        if (i.Operands.Count > 0)
        {
            Operand v = i.Operands[0];
            ArgPlace[] back = Conventions.Current.Result(v.Type);
            if (longMode)
            {
                if (back[0].Kind == PlaceKind.Float)
                {
                    EmitW(MOp.MovF, Width(v.Type), MReg.Xmm(back[0].Register), F(v));
                    floats = 1;
                }
                else
                {
                    int w = Width(v.Type);
                    MOperand src = RML(v, w);
                    MovL(MReg.Of(back[0].Register), src, w);
                    ints = 1;
                }
            }
            else if (back[0].Kind == PlaceKind.FloatStack) Fld(v);
            else if (back.Length == 1)
            {
                Mov(MReg.Of(back[0].Register), RM(v));
                width = 4;
            }
            else
            {
                (MOperand lo, MOperand hi) = PairRM(v);
                Mov(MReg.Of(back[0].Register), lo);
                Mov(MReg.Of(back[1].Register), hi);
                width = 8;
            }
        }
        Emit(longMode ? new MInstr(MOp.Epilogue) { IntArgs = ints, FloatArgs = floats } : new MInstr(MOp.Epilogue) { Width = width });
    }

    // ---- control ---------------------------------------------------------------------

    private void SelectBranch(Instr i)
    {
        MBlock t = _heads[i.Targets[0]];
        MBlock f = _heads[i.Targets[1]];
        Operand c = i.Operands[0];
        // A KNOWN CONDITION IS TESTED AT ITS OWN WIDTH, as the TEST below
        // would: an I32 whose long carries junk above bit 31 is only its
        // low half (a word here is an I32).
        if (c is ImmOperand imm)
        {
            Jmp(Corsac.Lang.Opt.IrInfo.Normalise(imm.Value, c.Type) != 0 ? t : f);
            return;
        }
        if (c is RegOperand cr && _constants.TryGetValue(cr.Reg.Id, out long known))
        {
            Jmp(Corsac.Lang.Opt.IrInfo.Normalise(known, c.Type) != 0 ? t : f);
            return;
        }
        MReg r = R(c);
        EmitW(MOp.Test, WordOf(c.Type), r, r);
        Jcc(Cond.Ne, t);
        Jmp(f);
    }

    private void SelectFusedBranch(Instr cmp, Instr br)
    {
        MBlock t = _heads[br.Targets[0]];
        MBlock f = _heads[br.Targets[1]];
        if (cmp.Op is >= Opcode.FEq and <= Opcode.FGe)
        {
            FloatCond fc = FloatCompare(cmp);
            if (fc.ParityFalse)
            {
                Jcc(Cond.P, f);
            }
            else if (fc.ParityTrue)
            {
                Jcc(Cond.P, t);
            }
            Jcc(fc.Cond, t);
            Jmp(f);
            return;
        }
        Cond c = IntCompare(cmp);
        Jcc(c, t);
        Jmp(f);
    }

    /// <summary>The jump tables long mode has named in this function (their symbols' numbers).</summary>
    private int _tables;

    private void SelectSwitch(Instr i)
    {
        // The index is thirty-two bits. Long mode's in a register of its own
        // with its upper half clear, since the jump indexes by all sixty-four.
        MReg idx;
        if (X86Mode.Long)
        {
            idx = Temp();
            MovW(idx, RM(i.Operands[0], 4), 4);
        }
        else idx = R(i.Operands[0]);
        EmitW(MOp.Cmp, 4, idx, Imm(i.Targets.Count));
        Jcc(Cond.Ae, _heads[i.Default!]);
        List<MBlock> table = i.Targets.Select(b => _heads[b]).ToList();
        if (_relativeTables)
        {
            // A RELATIVE TABLE (MInstr.RelativeTable): its address, its
            // entry (a 32-bit distance, widened), the two added, a jump.
            // Named as the object's own (X86Backend.RelativeTablePrefix): Pic
            // reaches it from the GOT pointer (GOTOFF), never through a slot.
            string named = $"{X86Backend.RelativeTablePrefix}{_f.Name}${_tables++}";
            MReg tableAt = Temp(), target = Temp();
            Emit(MOp.Lea, tableAt, X86Mode.Long ? MMem.Rip(named, 0) : SymbolMem(named, 0));
            MMem entry = new(tableAt, 0) { Index = idx, Scale = 4 };
            if (X86Mode.Long) EmitW(MOp.Movsx, 4, target, entry);
            else MovW(target, entry, 4);
            EmitW(MOp.Add, X86Mode.Word, target, tableAt);
            Emit(new MInstr(MOp.JmpTable, target) { Table = table, TableSymbol = named, RelativeTable = true });
            return;
        }
        if (!X86Mode.Long)
        {
            // The table's address is the instruction's own displacement.
            Emit(new MInstr(MOp.JmpTable, idx) { Table = table });
            return;
        }
        // LONG MODE'S TABLE IS REACHED RIP-RELATIVE: its address in a register
        // of its own, loaded by an instruction before the jump -- the jump
        // reads both it and the index, so the allocator keeps them apart.
        string symbol = $"{_f.Name}$table{_tables++}";
        MReg at = Temp();
        Emit(MOp.Lea, at, MMem.Rip(symbol, 0));
        Emit(new MInstr(MOp.JmpTable, idx, at) { Table = table, TableSymbol = symbol });
    }

    private void SelectUnwind(Instr i)
    {
        // Once ESP and EBP change, no frame-relative operand is valid, so
        // everything is in fixed registers before the first of them moves.
        Mov(Ecx, RM(i.Operands[0]));
        Mov(Eax, RM(i.Operands[1]));
        Mov(Esp, new MMem(Ecx, 8));
        Mov(Ebp, new MMem(Ecx, 12));
        Emit(MOp.JmpInd, new MMem(Ecx, 4));
    }

    // ---- the instructions only a driver or a kernel may execute -----------------------

    /// <summary>
    /// A machine instruction the language offers as a `Sys.*` intrinsic and
    /// that no sequence of ordinary IR can express: port I/O, the interrupt
    /// flag, the descriptor-table registers, the control registers.
    ///
    /// Lowering emits these as calls to reserved names rather than as new IR
    /// opcodes so that every pass between lowering and here treats them as
    /// what they are -- something with effects, which may not be moved,
    /// duplicated or deleted -- without having to be taught one by one. The
    /// call is never emitted: it is replaced, here, by the instruction.
    ///
    /// Operands go to the registers the hardware fixes (the port in DX, the
    /// datum in AL/AX/EAX, the string forms' ESI/EDI/ECX) and the allocator
    /// learns the dependency from Implicit.Uses, exactly as it does for
    /// the system-call trap.
    /// </summary>
    private void ByteSwapWord(MReg value)
    {
        if (Target.Current.X86Profile.Has(global::Corsac.Lang.X86.X86Feature.I486)) { Emit(MOp.Bswap, value); return; }
        // 386 has no BSWAP: exchange adjacent bytes, then exchange 16-bit halves.
        // General-register temporaries avoid constraining allocation to AL/AH.
        MReg other = Temp(); Mov(other, value);
        Emit(MOp.Shl, value, Imm(8)); Emit(MOp.And, value, Imm(unchecked((int)0xff00ff00)));
        Emit(MOp.Shr, other, Imm(8)); Emit(MOp.And, other, Imm(0x00ff00ff));
        Emit(MOp.Or, value, other); Emit(MOp.Ror, value, Imm(16));
    }

    private void SelectMachineIntrinsic(string name, Instr i)
    {
        if (name.StartsWith(MachineIntrinsics.PackedOpPrefix, StringComparison.Ordinal))
        {
            if (PackedValueMode && XmmValueOp(name, out string[] part) && TouchesPackedValue(i)) SelectPackedValueOp(part, i);
            else SelectPackedOp(name, i);
            return;
        }
        // The ones that are one instruction in both modes (Select.Intrinsics.cs).
        if (SelectFamilyIntrinsic(name, i)) return;
        switch (name)
        {
            case MachineIntrinsics.Out8:
            case MachineIntrinsics.Out16:
            case MachineIntrinsics.Out32:
            {
                int w = name == MachineIntrinsics.Out8 ? 1 : name == MachineIntrinsics.Out16 ? 2 : 4;
                Mov(Edx, RM(i.Operands[0]));
                Mov(Eax, RM(i.Operands[1]));
                EmitW(MOp.Out, w);
                return;
            }
            case MachineIntrinsics.InString16:
            case MachineIntrinsics.OutString16:
            {
                bool read = name == MachineIntrinsics.InString16;
                Mov(Edx, RM(i.Operands[0]));
                Mov(read ? Edi : Esi, RM(i.Operands[1]));
                Mov(Ecx, RM(i.Operands[2]));
                Emit(read ? MOp.RepInsw : MOp.RepOutsw);
                return;
            }
            case MachineIntrinsics.Lidt:
            case MachineIntrinsics.Lgdt:
            case MachineIntrinsics.Invlpg:
            {
                MReg addr = R(i.Operands[0]);
                MOp op = name == MachineIntrinsics.Lidt ? MOp.Lidt
                       : name == MachineIntrinsics.Lgdt ? MOp.Lgdt
                       : MOp.Invlpg;
                // INVLPG is the 486's, and a kernel that also runs on a 386
                // asks which it is on and reloads CR3 there instead: named
                // by the source, it is Probed as the Pentium's four below.
                Emit(new MInstr(op, new MMem(addr, 0)) { Probed = op == MOp.Invlpg });
                return;
            }
            // NAMED BY THE SOURCE, and so Probed, as INVLPG is: CR4 is the
            // Pentium's (Isa.Requires), and a kernel that also runs on a 486
            // asks which it is on before it reads or writes it.
            case MachineIntrinsics.ReadCr:
                // INTO A TEMPORARY WHERE NOTHING READS IT, as x86-64's: a read
                // whose value was stored to a static nothing reads loses its
                // destination with the store, and keeps its probe.
                Emit(new MInstr(MOp.MovFromCr, i.Dest is not null ? Lo(i.Dest) : Temp(), ControlRegister(i.Operands[0])) { Probed = true });
                return;
            case MachineIntrinsics.WriteCr:
                Emit(new MInstr(MOp.MovToCr, R(i.Operands[1]), ControlRegister(i.Operands[0])) { Probed = true });
                return;
            case MachineIntrinsics.CardMark:
                // The slot's card, set by the object's stub, which keeps
                // every register (X86Backend.CardStub): seven bytes a store
                // where the load, test, shift and store took forty.
                Mov(Eax, R(i.Operands[0]));
                Emit(MOp.CallKeep, MImm.Sym(X86Backend.CardStub, 0), Eax);
                _m.UsesCardStub = true;
                return;
            case MachineIntrinsics.Barrier:
                Mov(Eax, R(i.Operands[0]));
                Mov(Edx, R(i.Operands[1]));
                Emit(MOp.CallKeep, MImm.Sym(X86Backend.BarrierStub, 0), Eax, Edx);
                _m.UsesBarrierStub = true;
                return;
            case MachineIntrinsics.RefStore:
            case MachineIntrinsics.CardStore:
            {
                // A REFERENCE STORED IN ONE SEQUENCE (CardMarks.FuseStores):
                // the slot in EAX, the value in EDX, every register kept, by
                // the image's stub -- the kernel's, from a module, read out of
                // the GOT, for it is the kernel's range of them that its ring 0
                // will not stop a thread inside (X86Backend.RefStoreStub).
                string stub = name == MachineIntrinsics.RefStore ? X86Backend.RefStoreStub : X86Backend.CardStoreStub;
                MReg? target = null;
                if (_positionIndependent)
                {
                    target = Temp();
                    Mov(target, SymbolAddress(stub, 0));
                }
                Mov(Eax, R(i.Operands[0]));
                Mov(Edx, R(i.Operands[1]));
                if (target is null) Emit(MOp.CallKeep, MImm.Sym(stub, 0), Eax, Edx);
                else Emit(MOp.CallKeepInd, target, Eax, Edx);
                return;
            }
            case MachineIntrinsics.RefExchange:
            case MachineIntrinsics.RefCompareExchange:
            {
                // A REFERENCE EXCHANGED AS A SEQUENCE (Sys.ExchangeReference):
                // xchg's stub takes the slot in EAX and the value in EDX, the
                // compare-exchange's the slot in ECX, the value in EDX and the
                // expected one in EAX -- CMPXCHG's own -- and both answer in
                // EAX, every other register kept.
                bool swap = name == MachineIntrinsics.RefExchange;
                string stub = swap ? X86Backend.RefExchangeStub : X86Backend.RefCompareExchangeStub;
                MReg? target = null;
                if (_positionIndependent)
                {
                    target = Temp();
                    Mov(target, SymbolAddress(stub, 0));
                }
                if (swap)
                {
                    Mov(Eax, R(i.Operands[0]));
                    Mov(Edx, R(i.Operands[1]));
                    if (target is null) Emit(MOp.CallKeepEax, MImm.Sym(stub, 0), Eax, Edx);
                    else Emit(MOp.CallKeepEaxInd, target, Eax, Edx);
                }
                else
                {
                    Mov(Ecx, R(i.Operands[0]));
                    Mov(Edx, R(i.Operands[2]));
                    Mov(Eax, R(i.Operands[1]));
                    if (target is null) Emit(MOp.CallKeepEax, MImm.Sym(stub, 0), Eax, Ecx, Edx);
                    else Emit(MOp.CallKeepEaxInd, target, Eax, Ecx, Edx);
                }
                if (i.Dest is not null) Mov(Lo(i.Dest), Eax);
                return;
            }
            case MachineIntrinsics.ThreadBlock:
                // The self pointer at gs:[0]. A machine intrinsic and not an
                // ordinary load because nothing before here knows that GS is
                // not DS, and a pass that hoisted it above a SetGs would read
                // another thread's block.
                if (i.Dest is not null && _windowsTls)
                {
                    // WINDOWS: user code has no GS, and FS is the thread's
                    // TEB. The block is in the TLS slot the runtime took
                    // (TlsAlloc), whose number is a word of the image.
                    MReg r = Lo(i.Dest);
                    Emit(MOp.Mov, r, SymbolMem(TlsBaseSymbol, 0));
                    Emit(MOp.FsLoad, r);
                    Emit(MOp.Add, r, SymbolMem(TlsOffsetSymbol, 0));
                    Emit(MOp.Mov, r, new MMem(r, 0));
                }
                else if (i.Dest is not null)
                {
                    Emit(MOp.GsSelf, Lo(i.Dest));
                }
                return;
            // THE PENTIUM'S FOUR, NAMED BY THE SOURCE: a kernel reaches each
            // only after asking the processor (CPUID's own presence is the
            // EFLAGS.ID test), so each is Probed and the emitted-code audit
            // leaves it to that check rather than to --cpu.
            case MachineIntrinsics.ReadMsr:
            case MachineIntrinsics.ReadTsc:
                if (name == MachineIntrinsics.ReadMsr)
                {
                    Mov(Ecx, R(i.Operands[0]));
                    Emit(new MInstr(MOp.Rdmsr) { Probed = true });
                }
                else
                {
                    Emit(new MInstr(MOp.Rdtsc) { Probed = true });
                }
                if (i.Dest is not null)
                {
                    Mov(Lo(i.Dest), Eax);
                    Mov(Hi(i.Dest), Edx);
                }
                return;
            case MachineIntrinsics.WriteMsr:
            {
                MReg msr = R(i.Operands[0]);
                (MOperand lo, MOperand hi) = PairRM(i.Operands[1]);
                Mov(Eax, lo);
                Mov(Edx, hi);
                Mov(Ecx, msr);
                Emit(new MInstr(MOp.Wrmsr) { Probed = true });
                return;
            }
            case MachineIntrinsics.Cpuid:
            {
                MReg leaf = R(i.Operands[0]);
                MReg subleaf = R(i.Operands[1]);
                MReg into = R(i.Operands[2]);
                MReg keep = _m.NewReg();
                Mov(keep, into);
                Mov(Eax, leaf);
                Mov(Ecx, subleaf);
                Emit(new MInstr(MOp.Cpuid) { Probed = true });
                MReg a = _m.NewReg(), b = _m.NewReg(), c = _m.NewReg(), d = _m.NewReg();
                Mov(a, Eax);
                Mov(b, MReg.Of(Gpr.Ebx));
                Mov(c, Ecx);
                Mov(d, Edx);
                Mov(new MMem(keep, 0), a);
                Mov(new MMem(keep, 4), b);
                Mov(new MMem(keep, 8), c);
                Mov(new MMem(keep, 12), d);
                return;
            }
            case MachineIntrinsics.SwapGs:
                Error("swapgs is a long-mode instruction; i386 has no GS base to swap");
                return;
            case MachineIntrinsics.DoublePrecision:
            {
                if (Target.Current.X86Profile.Fpu == "none")
                {
                    return;
                }
                // PC, bits 8 and 9 of the control word, to 10: 53 bits.
                int s = _m.Frame.Scratch;
                EmitW(MOp.Fnstcw, 2, MMem.Frame(s));
                MReg cw = Temp();
                EmitW(MOp.Movzx, 2, cw, MMem.Frame(s));
                Emit(MOp.And, cw, Imm(~0x300));
                Emit(MOp.Or, cw, Imm(0x200));
                EmitW(MOp.Mov, 2, MMem.Frame(s), cw);
                EmitW(MOp.Fldcw, 2, MMem.Frame(s));
                return;
            }
            // THE PACKED ROUTINES' INSTRUCTIONS, each Probed: the runtime
            // reaches them only after Processor said the processor has them.
            // MM0 and MM1 only, nothing left in them from one to the next.
            // (PREFETCHNTA is the family's, Select.Intrinsics.cs; 3DNow!'s PREFETCH is i386's alone.)
            case MachineIntrinsics.StreamPrefetchLine:
                Emit(new MInstr(MOp.PrefetchLine, new MMem(R(i.Operands[0]), 0)) { Probed = true });
                return;
            case MachineIntrinsics.StreamCopy64:
            case MachineIntrinsics.StreamFill64:
            {
                // A cache line: eight movq loads (one, of the pattern, for a
                // fill) and eight movntq stores through MM0.
                MReg to = R(i.Operands[0]), from = R(i.Operands[1]);
                bool fill = name == MachineIntrinsics.StreamFill64;
                if (fill) Emit(new MInstr(MOp.MmxLoad, new MMem(from, 0)) { Probed = true });
                for (int k = 0; k < 64; k += 8)
                {
                    if (!fill) Emit(new MInstr(MOp.MmxLoad, new MMem(from, k)) { Probed = true });
                    Emit(new MInstr(MOp.MmxStoreNt, new MMem(to, k)) { Probed = true });
                }
                return;
            }
            case MachineIntrinsics.StreamEnd:
                Emit(new MInstr(MOp.Sfence) { Probed = true });
                Emit(new MInstr(MOp.Emms) { Probed = true });
                return;
            case MachineIntrinsics.PackedSaveX87:
            case MachineIntrinsics.PackedRestoreX87:
            case MachineIntrinsics.PackedSaveFxsr:
            case MachineIntrinsics.PackedRestoreFxsr:
            {
                // The area's address in EAX, which the sequences name;
                // FXSAVE wants it at sixteen (Lowering: 16 bytes
                // more than the 528 it fills). The selection inside the block
                // from here on, or back in the one around it.
                bool fx = name is MachineIntrinsics.PackedSaveFxsr or MachineIntrinsics.PackedRestoreFxsr;
                Mov(Eax, R(i.Operands[0]));
                if (fx)
                {
                    Emit(MOp.Add, Eax, Imm(15));
                    Emit(MOp.And, Eax, Imm(-16));
                }
                // The save and its give-back are the block's own: FXSAVE is
                // SSE's state, which the audit lets only a state FXSAVE keeps touch.
                Emit(new MInstr(name switch
                {
                    MachineIntrinsics.PackedSaveX87 => MOp.PackedSaveX87,
                    MachineIntrinsics.PackedRestoreX87 => MOp.PackedRestoreX87,
                    MachineIntrinsics.PackedSaveFxsr => MOp.PackedSaveFxsr,
                    _ => MOp.PackedRestoreFxsr,
                }) { OwnsState = (byte)(fx ? 2 : 1), Probed = fx });
                _packedState = name switch
                {
                    MachineIntrinsics.PackedSaveX87 => _packedState << 2 | 1,
                    MachineIntrinsics.PackedSaveFxsr => _packedState << 2 | 2,
                    _ => _packedState >> 2,
                };
                return;
            }
            case MachineIntrinsics.PackedEnd:
            case MachineIntrinsics.PackedEndFast:
                Emit(new MInstr(name == MachineIntrinsics.PackedEnd ? MOp.Emms : MOp.Femms) { Probed = true });
                return;
            case MachineIntrinsics.PackedFindChar4:
            case MachineIntrinsics.PackedFindChar8:
                if (i.Dest is not null)
                    Emit(new MInstr(name == MachineIntrinsics.PackedFindChar4 ? MOp.MmxFindW4 : MOp.MmxFindW8, Lo(i.Dest),
                        new MMem(R(i.Operands[0]), 0), new MMem(R(i.Operands[1]), 0)) { Probed = true });
                return;
            case MachineIntrinsics.PackedEqual8:
                if (i.Dest is not null)
                    Emit(new MInstr(MOp.MmxEqual8, Lo(i.Dest), new MMem(R(i.Operands[0]), 0), new MMem(R(i.Operands[1]), 0)) { Probed = true });
                return;
            case MachineIntrinsics.CpuidPresent:
            {
                // WHETHER CPUID IS THERE: EFLAGS.ID (bit 21) can be changed
                // only on a processor that has it -- every Pentium, and the
                // later 486s. Flipped, read back, and put as it was.
                if (i.Dest is null) return;
                MReg flags = Temp(), was = Temp();
                Emit(MOp.ReadFlags, flags);
                Mov(was, flags);
                Emit(MOp.Xor, flags, Imm(1 << 21));
                Emit(MOp.WriteFlags, flags);
                Emit(MOp.ReadFlags, flags);
                Emit(MOp.WriteFlags, was);
                Emit(MOp.Xor, flags, was);
                Emit(MOp.Shr, flags, Imm(21));
                Emit(MOp.And, flags, Imm(1));
                Mov(Lo(i.Dest), flags);
                return;
            }
            case MachineIntrinsics.Cas64:
            {
                // LOCK CMPXCHG8B: the Pentium's, reached only after its CPUID
                // bit was seen (Processor.Cas64), so Probed. Every register it
                // names is a fixed one -- the address in ESI too -- so none is
                // left for the allocator to find beside the four it takes:
                // with the address in a register of its own and a CAS loop's
                // guess live across it, i386's six ran out.
                (MOperand expectLo, MOperand expectHi) = PairRM(i.Operands[1]);
                (MOperand valueLo, MOperand valueHi) = PairRM(i.Operands[2]);
                Mov(Esi, R(i.Operands[0]));
                Mov(Eax, expectLo);
                Mov(Edx, expectHi);
                Mov(Ebx, valueLo);
                Mov(Ecx, valueHi);
                Emit(new MInstr(MOp.Cmpxchg8b, new MMem(Esi, 0)) { Lock = true, Probed = true, Width = 8 });
                if (i.Dest is not null)
                {
                    Mov(Lo(i.Dest), Eax);
                    Mov(Hi(i.Dest), Edx);
                }
                return;
            }
            case MachineIntrinsics.PerCpuRead:
                if (i.Dest is null) return;
                if (i.Operands[0] is ImmOperand { Value: var readAt }) Emit(MOp.GsLoadAt, Lo(i.Dest), new MImm(readAt));
                else Emit(MOp.GsLoadReg, Lo(i.Dest), R(i.Operands[0]));
                return;
            case MachineIntrinsics.PerCpuWrite:
                if (i.Operands[0] is ImmOperand { Value: var writeAt }) Emit(MOp.GsStoreAt, new MImm(writeAt), R(i.Operands[1]));
                else Emit(MOp.GsStoreReg, R(i.Operands[0]), R(i.Operands[1]));
                return;
            case MachineIntrinsics.SetTlsBlock:
                // WINDOWS: the block into the runtime's TLS slot, found as
                // ThreadBlock finds it (TlsBaseSymbol).
                Mov(Edx, R(i.Operands[0]));
                Emit(MOp.Mov, Ecx, SymbolMem(TlsBaseSymbol, 0));
                Emit(MOp.FsLoad, Ecx);
                Emit(MOp.Add, Ecx, SymbolMem(TlsOffsetSymbol, 0));
                Emit(MOp.Mov, new MMem(Ecx, 0), Edx);
                return;
            case MachineIntrinsics.SehChain:
                if (i.Dest is not null) Emit(MOp.FsSehChain, Lo(i.Dest));
                return;
            case MachineIntrinsics.SetSehChain:
                Emit(MOp.FsSehChainStore, R(i.Operands[0]));
                return;
            case MachineIntrinsics.LoadSegments:
                // DS, ES, FS, GS and SS all take the one data selector, which
                // the instruction reads from AX. CS is the far jump's business
                // and not this one's.
                Mov(Eax, RM(i.Operands[0]));
                Emit(MOp.LoadSegments);
                return;
            default:
                Error($"unknown machine intrinsic {name}");
                return;
        }
    }

    /// <summary>
    /// The control register number, which has to have been a constant: the
    /// instruction encodes it and there is no form that reads one from a
    /// register.
    /// </summary>
    private MImm ControlRegister(Operand o)
    {
        long n = o switch
        {
            ImmOperand imm => imm.Value,
            RegOperand r when _constants.TryGetValue(r.Reg.Id, out long k) => k,
            _ => -1,
        };
        if (n is < 0 or > 7)
        {
            Error("the control register number must be a constant 0 to 7");
            n = 0;
        }
        return Imm(n);
    }

    // ---- the operating system --------------------------------------------------------

    /// <summary>
    /// Linux i386: number in EAX, arguments in EBX, ECX, EDX, ESI, EDI, EBP,
    /// result in EAX. The sixth argument displaces the frame pointer for the
    /// duration of the trap. This is the only OS-specific selection.
    /// </summary>
    private void SelectSyscall(Instr i)
    {
        MReg[] regs = { Ebx, Ecx, Edx, Esi, Edi };
        int args = i.Operands.Count - 1;
        if (args > 6)
        {
            Error("syscall with more than six arguments");
            return;
        }
        // A SIXTH ARGUMENT NOT A CONSTANT FIRST, onto the stack, while every
        // register is free: once the number and five arguments hold the
        // other six, a seventh is there only where nothing else is live, and
        // the value read into one from the frame had none -- "no register"
        // for any six-argument call not inlined into its caller. EBP, saved
        // above it, takes it from there for the trap. A constant goes into
        // EBP itself once EBP is saved.
        bool sixth = args == 6;
        // Within a word, signed or not: unsigned literals are taken as they are.
        MImm? constant = sixth && i.Operands[6] is ImmOperand { Value: >= int.MinValue and <= uint.MaxValue } known ? new MImm(unchecked((int)known.Value)) : null;
        if (sixth && constant is null) Emit(MOp.Push, RM(i.Operands[6]));
        Mov(Eax, RM(i.Operands[0]));
        for (int k = 0; k < Math.Min(args, 5); k++)
        {
            Mov(regs[k], RM(i.Operands[k + 1]));
        }
        if (sixth)
        {
            Emit(MOp.Push, Ebp);
            if (constant is not null) Mov(Ebp, constant);
            else Mov(Ebp, new MMem(Esp, 4));
        }
        // The argument count rides along, so the trap reads only those registers (Implicit.Uses).
        Emit(MOp.SyscallTrap, new MImm(i.Offset == 0 ? 0x80 : i.Offset), new MImm(args));
        if (sixth)
        {
            Emit(MOp.Pop, Ebp);
            if (constant is null) Emit(MOp.Lea, Esp, new MMem(Esp, 4));
        }
        Mov(Lo(i.Dest!), Eax);
    }
}

/// <summary>
/// A value for each of a function's registers, by its number (VReg.Id):
/// null until set. Sized by the function's register count and grown if a
/// number is past it, so a number nobody set reads null as a missing key did.
/// </summary>
internal sealed class ByRegister<T> where T : class
{
    private T?[] _slots;

    public ByRegister(int count) => _slots = new T?[Math.Max(count, 1)];

    public T? this[int id]
    {
        get => (uint)id < (uint)_slots.Length ? _slots[id] : null;
        set
        {
            if (id >= _slots.Length) Array.Resize(ref _slots, Math.Max(id + 1, _slots.Length * 2));
            _slots[id] = value;
        }
    }
}

/// <summary>How many times each of a function's registers is read, by its number: 0 for one never counted.</summary>
internal sealed class UseCounts
{
    private int[] _counts;

    public UseCounts(int count) => _counts = new int[Math.Max(count, 1)];

    public void Count(int id)
    {
        if (id >= _counts.Length) Array.Resize(ref _counts, Math.Max(id + 1, _counts.Length * 2));
        _counts[id]++;
    }

    public int GetValueOrDefault(int id) => (uint)id < (uint)_counts.Length ? _counts[id] : 0;
}
