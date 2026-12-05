#nullable enable
using System.Diagnostics;
using System.Text;
using Corsac.Lang;
using Corsac.Lang.Ir;
using Corsac.Lang.X86;
using Corsac.Lang.Elf;
using Block = Corsac.Lang.Ir.Block;

// Hand-built IR through the x86 backend, with the bytes checked against
// objdump. `corc build test/unit/x86` builds and runs it; the built x86tests
// runs from anywhere.
// Exit code is the number of failed checks.

namespace Corsac.Tests.X86;

internal static class Program
{
    private static int _failures;

    /// <summary>The division-by-a-constant checkers _start calls (DivisionByConstant.AddI386).</summary>
    private static List<string> _divisionCheckers = new();

    /// <summary>
    /// MInstr.Rebuilt, THE ONE LIST of what an instruction carries besides its
    /// operands, carries every property: each is set to a value no default has
    /// and must come back the same through a copy. Win64 left out of it once
    /// turned every Windows call into a System V one after the allocator, its
    /// R8 and R9 arguments dropped as dead.
    /// </summary>
    private static void RebuiltCarriesEverything()
    {
        MInstr original = new(MOp.Call);
        List<System.Reflection.PropertyInfo> set = new();
        foreach (System.Reflection.PropertyInfo p in typeof(MInstr).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            // Op is the constructor's; Table and OwnsState are Rebuilt's arguments.
            if (!p.CanWrite || p.Name is nameof(MInstr.Op) or nameof(MInstr.Table) or nameof(MInstr.OwnsState)) continue;
            object? value = p.PropertyType == typeof(bool) ? true
                : p.PropertyType == typeof(int) ? 7
                : p.PropertyType == typeof(byte) ? (byte)3
                : p.PropertyType == typeof(string) ? "carried"
                : p.PropertyType.IsEnum ? Enum.GetValues(p.PropertyType).GetValue(Enum.GetValues(p.PropertyType).Length - 1)
                : Nullable.GetUnderlyingType(p.PropertyType) is { IsEnum: true } inner ? Enum.GetValues(inner).GetValue(Enum.GetValues(inner).Length - 1)
                : null;
            if (value is null) continue;
            p.SetValue(original, value);
            set.Add(p);
        }
        MInstr copy = original.Rebuilt(null, original.OwnsState);
        foreach (System.Reflection.PropertyInfo p in set)
            Check(Equals(p.GetValue(copy), p.GetValue(original)), "MInstr.Rebuilt carries " + p.Name);
        Check(set.Any(p => p.Name == nameof(MInstr.Win64)), "MInstr.Rebuilt's check reaches Win64");
    }

    private static void DeferredFunctions()
    {
        Module shells = new("deferred");
        Module eager = new("deferred");
        Function Load(int index)
        {
            Function f = new("deferred" + index, IrType.I32) { Exported = true };
            new Builder(f, f.NewBlock()).Ret(new ImmOperand(index, IrType.I32));
            return f;
        }
        for (int i = 0; i < 7; i++)
        {
            shells.Functions.Add(new Function("deferred" + i, IrType.Void) { Exported = true });
            eager.Functions.Add(Load(i));
        }
        List<string> errors = new();
        ObjectFile expected = new X86Backend { EmitLinkSummary = true }.Generate(eager, errors);
        // THE SAME OBJECT BUT FOR THE FPU-FREE MARKERS (FpuFree.Marker): a
        // module whose bodies are all there says which of its functions
        // never touch the FPU's state with a local symbol each, for the
        // other units of its image; one whose bodies come as they are
        // compiled judges a function only when a call to it is asked about
        // (X86Backend.DeferredFacts) and writes no markers -- nothing reads
        // them of a unit regenerated at the link. The code is the same.
        int markers = expected.Symbols.RemoveAll(symbol => symbol.Name.EndsWith(FpuFree.Suffix, StringComparison.Ordinal));
        Check(markers == 7, "a module with its bodies marks its functions that never touch the FPU's state (" + markers + " of 7)");
        foreach (int workers in new[] { 1, 4 })
        {
            int[] loads = new int[7];
            X86Backend backend = new()
            {
                Workers = workers, EmitLinkSummary = true, FunctionMemoryBudget = 200,
                FunctionLoadBytes = _ => 100,
                FunctionLoader = i => { System.Threading.Interlocked.Increment(ref loads[i]); return Load(i); },
            };
            ObjectFile actual = backend.Generate(shells, errors);
            Check(ElfWriter.WriteObject(actual).SequenceEqual(ElfWriter.WriteObject(expected)), "deferred codegen preserves object bytes");
            Check(loads.All(count => count == 1) && shells.Functions.All(f => f.Blocks.Count == 0), "deferred bodies loaded once and not retained in module");
            Check(backend.PeakBatchBytes <= 200 && backend.PeakBatchFunctions <= 2, "deferred worker window respects budget");
        }
        // Bigger than the whole budget: compiled alone, never refused, and
        // the same bytes -- memory sizes the work, not the code.
        foreach (int workers in new[] { 1, 4 })
        {
            X86Backend alone = new()
            {
                Workers = workers, EmitLinkSummary = true, FunctionLoader = Load, FunctionLoadBytes = _ => 201, FunctionMemoryBudget = 200,
            };
            ObjectFile oversized = alone.Generate(shells, errors);
            Check(errors.Count == 0 && ElfWriter.WriteObject(oversized).SequenceEqual(ElfWriter.WriteObject(expected)),
                "oversized deferred function compiled alone to the same bytes");
            Check(alone.PeakBatchFunctions == 1, "oversized deferred functions are batched one at a time");
        }
    }

    /// <summary>
    /// THE FPU-FREE VERDICT WHERE BODIES COME ONE AT A TIME
    /// (X86Backend.DeferredFacts): a function judged when asked about, by
    /// its body and every function of the module it reaches, each loaded
    /// once; the same answers a module with all its bodies gives.
    /// </summary>
    private static void DeferredFpuFacts()
    {
        // a -> b -> c (plain); e -> d (a float); f <-> g (each other, nothing else); h -> an unknown outside.
        string[] names = { "a", "b", "c", "d", "e", "f", "g", "h" };
        Function Body(int index)
        {
            Function f = new(names[index], IrType.I32) { Exported = true };
            Builder at = new(f, f.NewBlock());
            void Call(string callee) => at.Call(callee, IrType.I32);
            switch (names[index])
            {
                case "a": Call("b"); break;
                case "b": Call("c"); break;
                case "e": Call("d"); break;
                case "f": Call("g"); break;
                case "g": Call("f"); break;
                case "h": Call("somebody_elses"); break;
                case "d":
                    f.NewReg(IrType.F64);
                    at.Emit(Opcode.Copy, f.NewReg(IrType.F64), new ImmOperand(0, IrType.F64));
                    break;
            }
            at.Ret(new ImmOperand(index, IrType.I32));
            return f;
        }
        Module shells = new("deferred-facts"), eager = new("deferred-facts");
        for (int i = 0; i < names.Length; i++)
        {
            shells.Functions.Add(new Function(names[i], IrType.I32) { Exported = true });
            eager.Functions.Add(Body(i));
        }
        HashSet<string> whole = FpuFree.Compute(eager, polls: false, out HashSet<string> defined);
        int[] loads = new int[names.Length];
        X86Backend.DeferredFacts facts = new(shells, i => { System.Threading.Interlocked.Increment(ref loads[i]); return Body(i); }, false, defined);
        Check(facts.Free("a") && loads[0] == 1 && loads[1] == 1 && loads[2] == 1 && loads.Skip(3).All(n => n == 0),
            "a function asked about is judged by its body and those it reaches, and no other is loaded");
        Check(facts.Free("b") && facts.Free("c") && loads[1] == 1 && loads[2] == 1, "those it reached are answered without loading again");
        Check(!facts.Free("e") && !facts.Free("d"), "a function that calls one touching the FPU's state is not free");
        Check(facts.Free("f") && facts.Free("g"), "two functions that call only each other are free");
        Check(!facts.Free("h"), "a call to a function no fact calls free is not free");
        Check(names.All(n => facts.Free(n) == whole.Contains(n)), "every answer is the one a module with all its bodies gives");
        Check(loads.All(n => n == 1), "each body loaded once");
    }

    private static int Main(string[] args)
    {
        if (args.Contains("--benchmark-packed")) return PackedMemoryBenchmarks.Run(args.FirstOrDefault(argument => argument.StartsWith("--benchmark-filter="))?.Substring(19));
        Target.Current = Target.X86;
        Target.X86.X86Profile = X86Cpu.Parse(args);
        // ONE CHECK ALONE, the one a change is about, without the rest.
        if (args.Contains("--only=ebp-value-forward"))
        {
            EbpValueNotForwardedAcrossItsWrite();
            Console.WriteLine(_failures == 0 ? "ALL CHECKS PASSED" : $"{_failures} CHECK(S) FAILED");
            return _failures;
        }
        EmittedInstructionAudit.Run(Check);
        DivisionByConstant.LongMode(Check);
        PruneArithmetic();
        EbpValueNotForwardedAcrossItsWrite();
        RepeatingMemoryRegions();
        DeferredFunctions();
        RebuiltCarriesEverything();
        DeferredFpuFacts();
        PicExceptionEntry();
        PicRelativeSwitch();
        SelfRelativeTablePending();
        string outDir = Path.Combine(Path.GetTempPath(), "corsac-x86tests");
        Directory.CreateDirectory(outDir);

        Module m = new("tests");
        Add(m);
        Loop(m);
        Mul64(m);
        Float(m);
        Calls(m);
        Exit42(m);
        Pressure(m);
        Switch(m);
        Shift64(m);
        Cmp64(m);
        Landing(m);
        Evict(m);
        Convert(m);
        Bytes(m);
        SmallFills(m);
        PackedFrames(m);
        PackedArithmeticFrames(m);
        PackedInPlaceFrames(m);
        PackedComparisonFrames(m);
        PackedRoundingFrames(m);
        PackedShiftFrames(m);
        PackedConversionFrames(m);
        PackedFloatArithmeticFrames(m);
        SaturatingFloatCasts(m);
        PackedDotFrames(m);
        ByteSwaps(m);
        Exit(m);
        UDiv64(m);
        CmpZero(m);
        Choosers(m);
        ConstBranch(m);
        DeadLoad(m);
        Remat(m);
        SpilledBool(m);
        CopyPerms(m);
        DynamicCopyBoundaries(m);
        ByteWord(m);
        Mmap6(m);
        Ports(m);
        _divisionCheckers = DivisionByConstant.AddI386(m);
        Start(m);
        m.Data.Add(new DataItem("greeting", Encoding.ASCII.GetBytes("hi\n")) { ReadOnly = true, Align = 1 });
        DataItem table = new("table", new byte[8]);
        table.Relocs.Add(new DataReloc(0, "sum", 0));
        table.Relocs.Add(new DataReloc(4, "greeting", 1));
        m.Data.Add(table);
        m.Data.Add(new DataItem("counter", new byte[4]) { Zero = true });
        m.Data.Add(new DataItem("procexe", Encoding.ASCII.GetBytes("/proc/self/exe\0")) { ReadOnly = true, Align = 1 });
        // Keeps the executable over two pages, so mmap6 has a page 1 to map.
        m.Data.Add(new DataItem("ballast", Enumerable.Range(0, 8192).Select(k => (byte)(k * 7 + 1)).ToArray()));

        X86Backend backend = new() { AutomaticPacked = !args.Contains("--kernel-abi") };
        string asm = backend.Assembly(m);
        bool usesBswap = Target.X86.X86Profile.Has(X86Feature.I486);
        Check(FunctionAsm(asm, "bswap32").Contains("bswap ") == usesBswap, "byte-swap instruction respects CPU profile");
        Check(FunctionAsm(asm, "bswap64_inplace").Contains("bswap ") == usesBswap, "wide byte-swap instruction respects CPU profile");
        bool floatCmov = Target.X86.X86Profile.FloatCmov;
        Check(FunctionAsm(asm, "fma").Contains("fucomip ") == floatCmov && FunctionAsm(asm, "fma").Contains("fnstsw ") != floatCmov,
            "float comparison sets EFLAGS with FUCOMIP exactly where the profile has it");
        bool packed = Target.X86.X86Profile.Mmx && backend.AutomaticPacked;
        Check(FunctionAsm(asm, "packed_frames").Contains("movq ") == packed, "packed frame operations respect MMX exclusion and ABI");
        Check(FunctionAsm(asm, "packed_frames").Contains("femms") == (packed && Target.X86.X86Profile.ThreeDNow), "packed frame exit respects 3DNow selection");
        Check(FunctionAsm(asm, "packed_arithmetic").Contains("paddb") == packed, "adjacent byte arithmetic is packed automatically");
        Check(FunctionAsm(asm, "packed_arithmetic").Contains("pmullw") == packed, "adjacent low-word products are packed automatically");
        Check(FunctionAsm(asm, "packed_inplace_left").Contains("paddd") == packed, "exact left in-place arithmetic is packed");
        Check(FunctionAsm(asm, "packed_inplace_right").Contains("paddd") == packed, "exact right in-place arithmetic is packed");
        Check(!FunctionAsm(asm, "packed_inplace_shifted").Contains("paddd"), "shifted alias dependency stays scalar");
        Check(FunctionAsm(asm, "packed_compare_signed").Contains("pcmpeqb") == packed, "byte equality masks are packed");
        Check(FunctionAsm(asm, "packed_compare_signed").Contains("pcmpgtw") == packed, "signed word comparison masks are packed");
        Check(!FunctionAsm(asm, "packed_compare_unsigned").Contains("pcmpgtb"), "unsigned bytes do not use signed packed comparison");
        Check(!FunctionAsm(asm, "packed_compare_mixed").Contains("pcmpeqb"), "mixed extension equality remains scalar");
        Check(FunctionAsm(asm, "packed_rounding").Contains("pmulhw") == packed, "signed high-word products are packed automatically");
        Check(FunctionAsm(asm, "packed_rounding").Contains("pavgusb") == (packed && Target.X86.X86Profile.ThreeDNow), "rounded byte averages use 3DNow when enabled");
        Check(FunctionAsm(asm, "packed_rounding").Contains("pmulhrw") == (packed && Target.X86.X86Profile.ThreeDNow), "rounded signed high-word products use 3DNow when enabled");
        foreach (string mnemonic in new[] { "psllw", "pslld", "psrlw", "psrld", "psraw", "psrad" })
            Check(FunctionAsm(asm, "packed_shifts").Contains(mnemonic) == packed, mnemonic + " selected with correct profile");
        Check(FunctionAsm(asm, "packed_conversions").Contains("pi2fd") == (packed && Target.X86.X86Profile.ThreeDNow), "exact word-to-float conversions use PI2FD");
        Check(FunctionAsm(asm, "packed_conversions").Contains("pi2fw") == (packed && Target.X86.X86Profile.ThreeDNowExtended), "signed word conversion uses plus extension only when enabled");
        foreach (string mnemonic in new[] { "pfadd", "pfsubr", "pfmul", "pf2id" })
            Check(FunctionAsm(asm, "packed_float_math").Contains(mnemonic) == (packed && Target.X86.X86Profile.ThreeDNow), mnemonic + " selected only with proven floating range");
        Check(FunctionAsm(asm, "packed_dot").Contains("pmaddwd") == packed, "signed word dot products use PMADDWD");
        string casts = FunctionAsm(asm, "saturating_float_casts");
        Check(casts.Contains("cvttss2si") == (Target.X86.X86Profile.Has(X86Feature.Sse) && backend.AutomaticPacked),
            "in-range float-to-int casts use CVTTSS2SI only with SSE and hosted state");
        Check(casts.Contains("cvttsd2si") == (Target.X86.X86Profile.Has(X86Feature.Sse2) && backend.AutomaticPacked),
            "in-range double-to-int casts use CVTTSD2SI only with SSE2 and hosted state");
        File.WriteAllText(Path.Combine(outDir, "tests.asm"), asm);
        Console.WriteLine(asm);

        List<string> errors = new();
        ObjectFile obj = backend.Generate(m, errors);
        foreach (string e in errors)
        {
            Fail("backend error: " + e);
        }

        Section text = obj.Section(".text");
        string bin = Path.Combine(outDir, "text.bin");
        File.WriteAllBytes(bin, text.Bytes.ToArray());

        Console.WriteLine("---- symbols ----");
        foreach (Symbol s in obj.Symbols)
        {
            Console.WriteLine($"{s.Name,-24} {(s.Section?.Name ?? "UND"),-8} +{s.Offset,-5} size {s.Size,-4} {(s.Global ? "global" : "local")}{(s.IsFunction ? " func" : "")}");
        }
        Console.WriteLine("---- relocations ----");
        foreach (Section s in obj.Sections)
        {
            foreach (Relocation r in s.Relocs)
            {
                Console.WriteLine($"{s.Name} +{r.Offset:x4} {r.Kind} {r.Symbol}{(r.Addend != 0 ? $"{r.Addend:+0;-0}" : "")}");
            }
        }

        Console.WriteLine("---- objdump ----");
        string dump = Run("objdump", $"-D -b binary -m i386 -M intel {bin}");
        // Label the disassembly with function starts so it is readable.
        Dictionary<long, string> starts = obj.Symbols.Where(s => s.IsFunction).ToDictionary(s => s.Offset, s => s.Name);
        foreach (string line in dump.Split('\n'))
        {
            string t = line.TrimStart();
            int colon = t.IndexOf(':');
            if (colon > 0 && long.TryParse(t[..colon], System.Globalization.NumberStyles.HexNumber, null, out long at) && starts.TryGetValue(at, out string? name))
            {
                Console.WriteLine($"<{name}>:");
            }
            Console.WriteLine(line);
        }

        Check(!dump.Contains("(bad)"), "objdump decoded every byte");
        Check(!System.Text.RegularExpressions.Regex.IsMatch(dump, @"\tnop\s*\n[^\n]*\tnop\s*\n"), "padding never uses two single-byte nops in a row");
        Check(obj.Symbols.Where(s => s.IsFunction).All(s => s.Offset % 4 == 0), "functions are 4-byte aligned");
        Check(backend.Statistics().Contains("  add\n") && backend.Statistics().Contains("total in"), "per-function code sizes are reported");
        Check(errors.Count == 0, "no backend errors");
        Check(!obj.Section(".text").Relocs.Any(r => r.Symbol == "__udivdi3"), "a 64-bit divide is inline, never a call (Select.SelectDivide64)");
        Check(obj.Symbols.Any(s => s.Name == "table" && s.Section?.Name == ".data"), "table lands in .data");
        Check(obj.Symbols.Any(s => s.Name == "counter" && s.Section?.Name == ".bss"), "counter lands in .bss");
        Check(obj.Section(".data").Relocs.Count == 2, "data relocations converted");
        Check(obj.Section(".rodata").Relocs.Count >= 3, "jump table entries relocated");
        Check(!asm.Contains("cpuid"), "no post-486 instructions");
        // CMOV only where the profile has it (IfConvert), and then in each
        // shape it folds: a diamond, a long's two halves, a triangle.
        foreach (string chooser in new[] { "maxof", "pick64", "clampneg" })
            Check(FunctionAsm(asm, chooser).Contains("cmov") == Target.X86.X86Profile.Has(X86Feature.Cmov),
                chooser + " uses CMOV exactly where the profile has it");
        Check(asm.Contains("cmov") == Target.X86.X86Profile.Has(X86Feature.Cmov), "no CMOV without the profile's CMOV");

        // Code-quality checks on the assembly text, one per known bad pattern.
        string cmpZero = FunctionAsm(asm, "cmpzero");
        Check(!System.Text.RegularExpressions.Regex.IsMatch(cmpZero, @"xor \w+, 0\b"), "compare with zero emits no xor r, 0");
        Check(System.Text.RegularExpressions.Regex.IsMatch(cmpZero, @"test (\w+), \1") && !cmpZero.Contains("cmp "), "32-bit compare with zero is a test");
        // The second half a register or its own stack slot, folded in.
        Check(System.Text.RegularExpressions.Regex.IsMatch(cmpZero, @"or \w+, (\w+|\[[^\]]+\])"), "64-bit compare with zero is an or of the halves");
        Check(!System.Text.RegularExpressions.Regex.IsMatch(asm, @"mov (\[ebp-\d+\]), (\w+)\n\s+mov \2, \1\n"), "no reload straight after a store to the same slot");
        Check(!System.Text.RegularExpressions.Regex.IsMatch(asm, @"mov (\w+), \[ebp-\d+\]\n\s+xor \1, \1\n"), "no reload before a register is zeroed");
        string exit42 = FunctionAsm(asm, "exit42");
        Check(exit42.Contains("mov ebx, 42") && exit42.Contains("mov eax, 1") && !exit42.Contains("mov ebx, e"), "syscall immediates go straight to their registers");
        string constBranch = FunctionAsm(asm, "constbranch");
        Check(!constBranch.Contains("test") && !System.Text.RegularExpressions.Regex.IsMatch(constBranch, @"\n\s+j(?!mp)[a-z]{1,2} \."), "branch on a constant is folded");
        string deadLoad = FunctionAsm(asm, "deadload");
        Check(deadLoad.Split("[counter]").Length == 2, "a load overwritten before use is dropped");
        string addAsm = FunctionAsm(asm, "add");
        Check(!addAsm.Contains("sub esp") && !addAsm.Contains("push ebx"), "a leaf with no locals has a minimal prologue");
        // AROUND a jump: the conditional's target is the label right after
        // the jump. A jump to the next block the encoder drops, and --asm
        // still lists, is not one.
        Check(!System.Text.RegularExpressions.Regex.IsMatch(FunctionAsm(asm, "sum"), @"j\w+ (\.[\w-]+)\n\s+jmp \.[\w-]+\n\1:"), "conditional jump around a jump is inverted");

        // But not between a flag's maker and what reads it: a compare and
        // the cmov it feeds (IfConvert), a subtract and the SBB or ADC that
        // takes its borrow (a 64-bit pair's compare and negation): an xor
        // would write the flags they read. Only there: the instruction after
        // the move reads the flags, and the last before it that is no move
        // wrote them.
        string[] flagWriters = { "cmp", "test", "sub", "sbb", "add", "adc", "neg", "and", "or", "xor", "shl", "shr", "sar", "shld", "shrd", "inc", "dec", "imul", "mul", "bt" };
        string[] asmLines = asm.Split('\n');
        int zeroingByMove = 0;
        for (int line = 1; line + 1 < asmLines.Length; line++)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(asmLines[line], @"^\s+mov e\w\w, 0$")) continue;
            string after = asmLines[line + 1].Trim().Split(' ')[0];
            int back = line - 1;
            while (back > 0 && asmLines[back].Trim().Split(' ')[0] is "mov" or "lea") back--;
            string before = asmLines[back].Trim().Split(' ')[0];
            bool flagsLive = flagWriters.Contains(before) && (after.StartsWith("cmov") || after is "sbb" or "adc");
            if (!flagsLive) zeroingByMove++;
        }
        Check(zeroingByMove == 0, $"zeroing a register uses xor ({zeroingByMove} by a move where the flags are free)");
        string remat = FunctionAsm(asm, "remat");
        Check(!System.Text.RegularExpressions.Regex.IsMatch(remat, @"mov (\w+), 77\n\s+mov \[ebp-\d+\], \1"), "a spilled constant is rematerialised, not stored");
        Check(remat.Contains(", 77"), "a rematerialised constant folds into its use");
        Check(!System.Text.RegularExpressions.Regex.IsMatch(asm, @"mov (e\w\w), (e\w\w)\n\s+mov \[ebp-\d+\], \1\n\s+(xor|mov) \1,"), "a copy feeding only a store is forwarded");

        StackMaps(obj);

        int expectedFunctions = m.Functions.Count;
        Check(obj.Symbols.Count(s => s.IsFunction) == expectedFunctions, "one symbol per function");

        // End to end: link a static executable and run it. _start exits 42
        // when every runtime check passes, else the 1-based number of the
        // first Expect that failed.
        try
        {
            byte[] exe = Linker.Link(new[] { obj }, "_start");
            string exePath = Path.Combine(outDir, "e2e");
            File.WriteAllBytes(exePath, exe);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(exePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            string? emulation = args.FirstOrDefault(argument => argument.StartsWith("--qemu-cpu="));
            ProcessStartInfo start = new(emulation is null ? exePath : "qemu-i386") { RedirectStandardOutput = true };
            if (emulation is not null) { start.ArgumentList.Add("-cpu"); start.ArgumentList.Add(emulation[11..]); start.ArgumentList.Add(exePath); }
            using Process p = Process.Start(start)!;
            if (!p.WaitForExit(30000)) { p.Kill(true); p.WaitForExit(); throw new InvalidOperationException("Generated-code execution timed out"); }
            Check(p.ExitCode == 42, $"end-to-end executable exits 42 (got {p.ExitCode}{(p.ExitCode is > 0 and < 42 ? $": runtime check {p.ExitCode} (1-based, in Start) failed" : "")})");
        }
        catch (Exception e) when (e is LinkException or InvalidOperationException)
        {
            Fail("link failed: " + e.Message);
        }

        // Spot checks of encodings that are easy to get wrong.
        CheckDump(dump, "push   ebp", "prologue push");
        CheckDump(dump, "mov    ebp,esp", "prologue mov");
        CheckDump(dump, "leave", "epilogue leave");
        CheckDump(dump, "int    0x80", "syscall trap");
        CheckDump(dump, "cdq", "signed divide prep");
        CheckDump(dump, "fstp   QWORD PTR", "x87 store");
        CheckDump(dump, "shld", "64-bit shift");
        CheckDump(dump, "sbb", "64-bit compare");
        CheckDump(dump, "jmp    DWORD PTR [e", "jump table dispatch");

        // The driver and kernel instructions. Nothing here can run on Linux
        // in user mode -- every one of them faults -- so what is tested is
        // the encoding: objdump's decoding of the bytes, and the assembly
        // dump beside it, for the one function that contains them.
        string ports = FunctionAsm(asm, "ports");
        Check(ports.Length > 0, "the port-I/O function reached the assembly dump");
        foreach (string line in new[]
        {
            "in al, dx", "in ax, dx", "in eax, dx",
            "out dx, al", "out dx, ax", "out dx, eax",
            "rep insw", "rep outsw",
            "cli", "sti", "hlt",
            "lgdt [", "lidt [", "invlpg [",
            "mov cr3,", "mov ds, ax", "mov ss, ax",
        })
        {
            Check(ports.Contains(line), $"--asm prints '{line}'");
        }
        // A control register is read into whichever register the allocator
        // gives it: eax holds the other instructions' operands here.
        Check(System.Text.RegularExpressions.Regex.IsMatch(ports, @"mov e\w\w, cr0"), "--asm prints a read of cr0");
        // The narrow reads zero the whole of EAX first, because IN AL leaves
        // the other three bytes as they were and the language promises a
        // canonical unsigned byte.
        Check(System.Text.RegularExpressions.Regex.IsMatch(ports, @"xor eax, eax
\s+in al, dx"), "a byte port read zeroes EAX first");
        Check(System.Text.RegularExpressions.Regex.IsMatch(ports, @"mov edx, 1016
\s+xor eax, eax
\s+in al, dx"), "the port goes to DX before the read");

        string portBytes = FunctionDump(dump, obj, "ports");
        Check(portBytes.Length > 0, "the port-I/O function was found in the disassembly");
        foreach ((string bytes, string what) in new[]
        {
            ("ec", "in al,dx"),
            ("66 ed", "in ax,dx"),
            ("ed", "in eax,dx"),
            ("ee", "out dx,al"),
            ("66 ef", "out dx,ax"),
            ("ef", "out dx,eax"),
            ("f3 66 6d", "rep insw"),
            ("f3 66 6f", "rep outsw"),
            ("fa", "cli"),
            ("fb", "sti"),
            ("f4", "hlt"),
            ("8e d8", "mov ds,ax"),
        })
        {
            Check(portBytes.Contains("\t" + bytes + " "), $"encoding of {what} is {bytes}");
        }
        Check(System.Text.RegularExpressions.Regex.IsMatch(portBytes, @"\t0f 20 c[0-7] "), "encoding of a cr0 read is 0f 20 /r");
        // The table's and the page's address, and CR3's value, in whichever
        // register the allocator gives them -- the function's argument, which
        // comes in a register (RegisterArgs) the port reads then want: the
        // memory forms of 0F 01 /2, /3 and /7 through a plain base register
        // (mod 00, neither ESP nor EBP), and 0F 22 /3 from any register.
        Check(System.Text.RegularExpressions.Regex.IsMatch(portBytes, @"\t0f 01 1[0-367] "), "encoding of lgdt [r32] is 0f 01 /2");
        Check(System.Text.RegularExpressions.Regex.IsMatch(portBytes, @"\t0f 01 1[89abef] "), "encoding of lidt [r32] is 0f 01 /3");
        Check(System.Text.RegularExpressions.Regex.IsMatch(portBytes, @"\t0f 01 3[89abef] "), "encoding of invlpg [r32] is 0f 01 /7");
        Check(System.Text.RegularExpressions.Regex.IsMatch(portBytes, @"\t0f 22 d[89a-f] "), "encoding of mov cr3,r32 is 0f 22 /3");
        // objdump has to agree about what the bytes mean, not just that they
        // are there: a wrong prefix would still be bytes.
        CheckDump(portBytes, "in     al,dx", "objdump reads the byte port read");
        CheckDump(portBytes, "in     ax,dx", "objdump reads the word port read");
        CheckDump(portBytes, "in     eax,dx", "objdump reads the dword port read");
        CheckDump(portBytes, "out    dx,al", "objdump reads the byte port write");
        CheckDump(portBytes, "rep ins WORD PTR", "objdump reads rep insw");
        CheckDump(portBytes, "rep outs dx,WORD PTR", "objdump reads rep outsw");
        CheckDump(portBytes, "cli", "objdump reads cli");
        CheckDump(portBytes, "hlt", "objdump reads hlt");
        Check(System.Text.RegularExpressions.Regex.IsMatch(portBytes, @"mov\s+e\w\w,cr0"), "objdump reads a control-register read");
        Check(System.Text.RegularExpressions.Regex.IsMatch(portBytes, @"mov\s+cr3,e\w\w"), "objdump reads a control-register write");

        Flat();

        Console.WriteLine(_failures == 0 ? "ALL CHECKS PASSED" : $"{_failures} CHECK(S) FAILED");
        return _failures;
    }

    /// <summary>
    /// The flat output: what a machine with no loader is given.
    ///
    /// Its own little module, because what is being tested is the layout and
    /// the layout depends on which function comes first -- a flat image is
    /// entered at its first byte, and the linker refuses one whose entry is
    /// anywhere else.
    /// </summary>
    /// <summary>
    /// A SELF-RELATIVE TABLE'S WORDS (DataItem.SelfRelative, a type context's
    /// argument table) pend with distance 0, each its own anchor; a table
    /// anchored at its start pends with its word's offset.
    /// </summary>
    private static void SelfRelativeTablePending()
    {
        Module m = new("selfrel");
        (Function f, Builder b) = New(m, "f", IrType.I32);
        b.Ret(I(0));
        _ = f;
        DataItem self = new("ta_T$0", new byte[12]) { ReadOnly = true, Metadata = true, Align = 4, SelfRelative = true };
        self.Relocs.Add(new DataReloc(4, "f", 0, DataField.Identity));
        self.Relocs.Add(new DataReloc(8, "f", 0, DataField.Identity));
        DataItem start = new("tc_T", new byte[12]) { ReadOnly = true, Metadata = true, Align = 4 };
        start.Relocs.Add(new DataReloc(8, "f", 0, DataField.Same));
        m.Data.Add(self);
        m.Data.Add(start);
        List<string> errors = new();
        ObjectFile obj = new X86Backend().Generate(m, errors);
        Check(errors.Count == 0, "the self-relative fixture generates without error: " + string.Join("; ", errors));
        int Word(string name, int offset)
        {
            Symbol sym = obj.Symbols.Single(x => x.Name == name);
            return BitConverter.ToInt32(sym.Section!.Bytes.Skip((int)sym.Offset + offset).Take(4).ToArray());
        }
        Check(Word("ta_T$0", 4) == (int)Corsac.Lang.Ir.DescriptorLayout.FieldKind.Identity
            && Word("ta_T$0", 8) == (int)Corsac.Lang.Ir.DescriptorLayout.FieldKind.Identity,
            "a self-relative table's words pend at distance 0");
        Check(Word("tc_T", 8) == (8 | (int)Corsac.Lang.Ir.DescriptorLayout.FieldKind.Same), "a start-anchored table's word pends at its offset");
    }

    private static void Flat()
    {
        Module m = new("flat");
        (Function entry, Builder be) = New(m, "boot", IrType.Void);
        be.Call("helper", IrType.Void, new SymOperand("message"));
        be.Store(new SymOperand("flag"), I(1));
        be.Unreachable();
        _ = entry;
        (Function helper, Builder bh) = New(m, "helper", IrType.Void, IrType.I32);
        bh.Store(new SymOperand("slot"), R(helper.Params[0]));
        bh.Ret();
        m.Data.Add(new DataItem("message", Encoding.ASCII.GetBytes("bare\n")) { ReadOnly = true, Align = 1 });
        m.Data.Add(new DataItem("slot", new byte[] { 1, 2, 3, 4 }));
        m.Data.Add(new DataItem("flag", new byte[8]) { Zero = true });

        List<string> errors = new();
        ObjectFile obj = new X86Backend().Generate(m, errors);
        Check(errors.Count == 0, "the flat module generates without error");

        const uint at = 0x10000;
        Linker.FlatImage image;
        try
        {
            image = Linker.LinkFlat(new[] { ("flat", obj) }, "boot", at);
        }
        catch (LinkException e)
        {
            Fail("flat link failed: " + e.Message);
            return;
        }

        uint text = (uint)obj.Section(".text").Size;
        Check(image.Base == at, "the flat image is based where it was asked for");
        Check(image.Entry == at, "a flat image is entered at its first byte");
        Check(image.TextSize == text, "the flat image's code is all of .text");
        Check(image.BssSize == 8, "the .bss a loader has to zero is reported, not written");
        // Code, constants and data and nothing else, give or take each
        // section's own alignment -- there is no page-sized hole between the
        // read-only group and the writable one, which is the whole difference
        // from the ELF layout.
        uint parts = image.TextSize + image.ReadOnlySize + image.DataSize;
        Check(image.Bytes.Length >= parts && image.Bytes.Length < parts + 32,
              $"the flat image is code, constants and data and nothing else ({image.Bytes.Length} for {parts})");
        Check(image.MemorySize == image.Bytes.Length + image.BssSize, "the memory an image occupies includes its .bss");
        // No headers: the first byte of the file is the first byte of code.
        Check(image.Bytes[0] == 0x55, "the flat image begins with the entry's prologue and no header");
        // The sections follow each other with no page-sized hole: the string
        // is inside the image, not a page further on.
        int found = IndexOf(image.Bytes, Encoding.ASCII.GetBytes("bare\n"));
        Check(found >= (int)text && found < image.Bytes.Length, "the constants sit immediately after the code");
        Check(IndexOf(image.Bytes, new byte[] { 1, 2, 3, 4 }) >= found, "initialised data follows the constants");
        // The call's relocation was applied against the flat addresses, so
        // the absolute reference to `message` names where it really is.
        uint messageAddr = at + (uint)found;
        Check(IndexOf(image.Bytes, BitConverter.GetBytes(messageAddr)) >= 0,
              $"a reference to a constant resolved to its flat address 0x{messageAddr:x}");

        // And an entry that is not first is refused rather than quietly
        // producing an image that runs the wrong function.
        try
        {
            Linker.LinkFlat(new[] { ("flat", obj) }, "helper", at);
            Fail("a flat image whose entry is not first is refused");
        }
        catch (LinkException)
        {
            Check(true, "a flat image whose entry is not first is refused");
        }
    }

    private static int IndexOf(byte[] haystack, byte[] needle)
    {
        for (int i = 0; i + needle.Length <= haystack.Length; i++)
        {
            int k = 0;
            while (k < needle.Length && haystack[i + k] == needle[k])
            {
                k++;
            }
            if (k == needle.Length)
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>
    /// The disassembly of one function, found by its symbol's offset and
    /// ending at the next function's. The dump is of a raw .text image, so
    /// the addresses are offsets from the start of the section.
    /// </summary>
    private static string FunctionDump(string dump, ObjectFile obj, string name)
    {
        Symbol? sym = obj.Symbols.Find(x => x.IsFunction && x.Name == name);
        if (sym is null)
        {
            return "";
        }
        List<string> kept = new();
        foreach (string line in dump.Split('\n'))
        {
            string t = line.TrimStart();
            int colon = t.IndexOf(':');
            if (colon <= 0 || !long.TryParse(t[..colon], System.Globalization.NumberStyles.HexNumber, null, out long at))
            {
                continue;
            }
            if (at >= sym.Offset && at < sym.Offset + sym.Size)
            {
                kept.Add(t);
            }
        }
        return string.Join('\n', kept);
    }

    /// <summary>The assembly text of one function, from its label to the next global line.</summary>
    private static string FunctionAsm(string asm, string name)
    {
        int at = asm.IndexOf("\n" + name + ":\n", StringComparison.Ordinal);
        if (at < 0)
        {
            return "";
        }
        int end = asm.IndexOf("\nglobal ", at + 1, StringComparison.Ordinal);
        return end < 0 ? asm[at..] : asm[at..end];
    }

    /// <summary>
    /// The stack-map table: header, one entry per call, and a slot bitmap
    /// per entry that has live references in the frame.
    ///
    /// `pressure` keeps ten values live across a call, more than the three
    /// callee-saved registers, so its entry is the one that proves both
    /// halves of the format: a register mask AND a bitmap of frame slots.
    /// </summary>
    private static void StackMaps(ObjectFile obj)
    {
        Section? s = obj.Sections.Find(x => x.Name == X86Backend.StackMapSection);
        if (s is null)
        {
            Fail("the stack-map section exists");
            return;
        }

        byte[] b = s.Bytes.ToArray();
        uint W(int at) => (uint)(b[at] | (b[at + 1] << 8) | (b[at + 2] << 16) | (b[at + 3] << 24));

        Check(W(0) == StackMapTable.Magic, "stack maps begin with the CSM2 magic");
        Check(W(4) == StackMapTable.Version, "stack maps are version 0");
        List<StackMapTable.Function>? functions = StackMapTable.Decode(b);
        Check(functions is not null && functions.Count > 0, "the table decodes to its end");
        functions ??= new();
        Check(StackMapTable.Encode(functions).SequenceEqual(b), "the table encodes again to the same bytes");

        // ONE RELOCATION FOR THE WHOLE TABLE, in the header: the base is the
        // start of the first function that has a call site, and every
        // function's start is measured from there.
        Check(s.Relocs.Count == 1 && s.Relocs[0].Offset == StackMapTable.BaseOffset, "the table's one relocation is its base");
        string baseFunction = s.Relocs.Count == 1 ? s.Relocs[0].Symbol : "";

        Symbol? baseSymbol = obj.Symbols.Find(y => y.Name == baseFunction && y.Section is not null);
        Check(baseSymbol is not null, "the base names a defined function");
        List<Symbol> text = obj.Symbols
            .Where(y => baseSymbol is not null && ReferenceEquals(y.Section, baseSymbol.Section) && y.Size > 0)
            .OrderBy(y => y.Offset).ToList();
        string Owner(int fromBase)
        {
            if (baseSymbol is null) return "";
            long target = baseSymbol.Offset + fromBase;
            for (int k = text.Count - 1; k >= 0; k--)
            {
                if (text[k].Offset == target) return text[k].Name;
            }
            return "";
        }
        Check(obj.Symbols.Any(y => y.Name == X86Backend.StackMapStart && y.Offset == 0 && !y.Global)
            && obj.Symbols.Any(y => y.Name == X86Backend.StackMapEnd && y.Offset == b.Length && !y.Global),
            "object-local start and end symbols bracket the table");

        Check(functions.All(f => Owner(f.Start) != ""), "every function record starts at a function this object defines");
        Check(functions.All(f => f.Sites.All(site => (site.Live & ~0b1100_1000u) == 0)), "a stack map names only callee-saved registers");

        StackMapTable.Function? pressure = functions.Find(f => Owner(f.Start) == "pressure");
        if (pressure is not null)
        {
            Check(pressure.Sites.Any(site => site.Live != 0), "the pressure call site keeps references in callee-saved registers");
            Check(pressure.Sites.Any(site => site.Slots.Length > 0), "the pressure call site has a frame bitmap");
            Check(pressure.FrameSize >= 4, "the pressure call site records its frame size");
            Check(pressure.Sites.All(site => site.Slots.All(word => 4 * (word + 1) <= pressure.FrameSize + 128)),
                "the bitmap covers no more than the frame it describes");
        }
        else
        {
            Fail("pressure has a stack map");
        }
    }

    private static void Check(bool ok, string what)
    {
        Console.WriteLine($"[{(ok ? "ok" : "FAIL")}] {what}");
        if (!ok)
        {
            _failures++;
        }
    }

    private static void CheckDump(string dump, string needle, string what) => Check(dump.Contains(needle), $"{what}: '{needle}'");

    private static void Fail(string what) => Check(false, what);

    private static string Run(string exe, string args)
    {
        ProcessStartInfo psi = new(exe, args) { RedirectStandardOutput = true, RedirectStandardError = true };
        using Process p = Process.Start(psi)!;
        string o = p.StandardOutput.ReadToEnd();
        string e = p.StandardError.ReadToEnd();
        p.WaitForExit();
        return o + e;
    }

    // ---- the functions -----------------------------------------------------------

    /// <summary>What pressure(p) computes, in C#, so the runtime check has a number to compare with.</summary>
    private static int PressureExpected(int p)
    {
        int[] vs = Enumerable.Range(0, 10).Select(k => p * (k + 3)).ToArray();
        int acc = vs[0];
        for (int k = 1; k < 10; k++)
        {
            acc ^= vs[k];
        }
        int d = acc / p;
        int r = (int)((uint)d % (uint)vs[9]);
        int sh = r >> (vs[8] & 31);
        return (sbyte)sh;
    }

    /// <summary>What landing(nonzero) does to the counter: an atomic add of one, then an atomic or of the value read.</summary>
    private static int LandingExpected(ref int counter)
    {
        int old = counter;
        counter += 1;
        int seen = counter;
        counter |= old;
        return seen;
    }

    private static int EvictExpected(int p)
    {
        int t = 0;
        for (int i = 0; i < p; i++)
        {
            t = (t + i) * 3;
        }
        int sum = 0;
        for (int k = 0; k < 8; k++)
        {
            sum += p * (k + 1);
        }
        return sum + t;
    }

    private static (Function F, Builder B) New(Module m, string name, IrType ret, params IrType[] ps)
    {
        Function f = new(name, ret);
        foreach (IrType t in ps)
        {
            f.Params.Add(f.NewReg(t, $"p{f.Params.Count}"));
        }
        Block entry = f.NewBlock("entry");
        m.Functions.Add(f);
        return (f, new Builder(f, entry));
    }

    /// <summary>
    /// Every instruction a driver or a bootloader needs and no ordinary code
    /// can express. Never called: each one of these faults in user mode, so
    /// the function exists to be encoded and disassembled, not to run.
    ///
    /// The reserved callee names are the seam between lowering and selection
    /// -- lowering emits a call, the selector emits the instruction -- and
    /// building them directly here tests the selector without dragging the
    /// whole front end into this project.
    /// </summary>
    private static void Ports(Module m)
    {
        (Function f, Builder b) = New(m, "ports", IrType.I32, IrType.I32);
        const string p = "__x86.i.";
        VReg byteIn = b.Call(p + "in8", IrType.I32, I(0x3F8))!;
        b.Call(p + "out8", IrType.Void, I(0x3F8), R(byteIn));
        VReg wordIn = b.Call(p + "in16", IrType.I32, I(0x1F0))!;
        b.Call(p + "out16", IrType.Void, I(0x1F0), R(wordIn));
        VReg longIn = b.Call(p + "in32", IrType.I32, I(0xCFC))!;
        b.Call(p + "out32", IrType.Void, I(0xCF8), R(longIn));
        b.Call(p + "insw", IrType.Void, I(0x1F0), R(f.Params[0]), I(256));
        b.Call(p + "outsw", IrType.Void, I(0x1F0), R(f.Params[0]), I(256));
        b.Call(p + "cli", IrType.Void);
        b.Call(p + "sti", IrType.Void);
        b.Call(p + "hlt", IrType.Void);
        b.Call(p + "lgdt", IrType.Void, R(f.Params[0]));
        b.Call(p + "lidt", IrType.Void, R(f.Params[0]));
        b.Call(p + "invlpg", IrType.Void, R(f.Params[0]));
        VReg cr0 = b.Call(p + "readcr", IrType.I32, I(0))!;
        b.Call(p + "writecr", IrType.Void, I(0), R(b.Binary(Opcode.Or, cr0, 1)));
        b.Call(p + "writecr", IrType.Void, I(3), R(f.Params[0]));
        b.Call(p + "loadsegments", IrType.Void, I(0x10));
        b.Ret(R(b.Binary(Opcode.Add, b.Binary(Opcode.Add, byteIn, wordIn), longIn)));
    }

    private static RegOperand R(VReg v) => RegOperand.Of(v);
    private static ImmOperand I(long v, IrType t = IrType.I32) => new(v, t);

    /// <summary>int add(int a, int b) { return a + b; }</summary>
    private static void Add(Module m)
    {
        (Function f, Builder b) = New(m, "add", IrType.I32, IrType.I32, IrType.I32);
        VReg s = b.Binary(Opcode.Add, f.Params[0], f.Params[1]);
        b.Ret(R(s));
    }

    /// <summary>int sum(int n) { int s = 0; for (i = 0; i &lt; n; i++) s += i; return s; }</summary>
    private static void Loop(Module m)
    {
        (Function f, Builder b) = New(m, "sum", IrType.I32, IrType.I32);
        VReg s = b.Reg(IrType.I32, "s");
        VReg i = b.Reg(IrType.I32, "i");
        b.CopyTo(s, I(0));
        b.CopyTo(i, I(0));
        Block head = f.NewBlock("head");
        Block body = f.NewBlock("body");
        Block exit = f.NewBlock("exit");
        b.Jump(head);
        b.SetBlock(head);
        VReg c = b.Binary(Opcode.LtS, i, f.Params[0]);
        b.Branch(c, body, exit);
        b.SetBlock(body);
        b.CopyTo(s, R(b.Binary(Opcode.Add, s, i)));
        b.CopyTo(i, R(b.Binary(Opcode.Add, i, 1)));
        b.Jump(head);
        b.SetBlock(exit);
        b.Ret(R(s));
    }

    /// <summary>long mul64(long a, long b) { return a * b / 3; } -- also exercises the helper call.</summary>
    private static void Mul64(Module m)
    {
        (Function f, Builder b) = New(m, "mul64", IrType.I64, IrType.I64, IrType.I64);
        VReg p = b.Binary(Opcode.Mul, f.Params[0], f.Params[1]);
        VReg q = b.Binary(Opcode.DivU, p, 3);
        b.Ret(R(q));
    }

    /// <summary>double fma(double a, double b, int c) { return a * b + (double)c; } with a compare too.</summary>
    private static void Float(Module m)
    {
        (Function f, Builder b) = New(m, "fma", IrType.F64, IrType.F64, IrType.F64, IrType.I32);
        VReg p = b.Binary(Opcode.FMul, f.Params[0], f.Params[1]);
        VReg c = b.Unary(Opcode.IToF, R(f.Params[2]), IrType.F64);
        VReg s = b.Binary(Opcode.FAdd, p, c);
        VReg lt = b.Binary(Opcode.FLt, s, f.Params[0]);
        Block yes = f.NewBlock("yes");
        Block no = f.NewBlock("no");
        b.Branch(lt, yes, no);
        b.SetBlock(yes);
        VReg t = b.Unary(Opcode.FToI, R(s), IrType.I32);
        VReg back = b.Unary(Opcode.IToF, R(t), IrType.F64);
        b.Ret(R(back));
        b.SetBlock(no);
        VReg sq = b.Unary(Opcode.FSqrt, s);
        b.Ret(R(sq));
    }

    /// <summary>int calls(int x) { return add(x, 42) + sum(x) + (*fp)(x); } with a load from a static.</summary>
    private static void Calls(Module m)
    {
        (Function f, Builder b) = New(m, "calls", IrType.I32, IrType.I32);
        VReg a = b.Call("add", IrType.I32, R(f.Params[0]), I(42))!;
        VReg s = b.Call("sum", IrType.I32, R(f.Params[0]))!;
        VReg t = b.Binary(Opcode.Add, a, s);
        VReg fp = b.Load(IrType.I32, new SymOperand("table"));
        VReg r = b.CallIndirect(R(fp), IrType.I32, new Operand[] { R(f.Params[0]) })!;
        VReg u = b.Binary(Opcode.Add, t, r);
        b.Ret(R(u));
    }

    /// <summary>void exit42() { syscall(1, 42); }</summary>
    private static void Exit42(Module m)
    {
        (Function f, Builder b) = New(m, "exit42", IrType.Void);
        b.Syscall(I(1), new Operand[] { I(42) });
        b.Unreachable();
        _ = f;
    }

    /// <summary>Ten values live at once across a call: forces spills and callee-saved use.</summary>
    private static void Pressure(Module m)
    {
        (Function f, Builder b) = New(m, "pressure", IrType.I32, IrType.I32);
        List<VReg> vs = new();
        for (int k = 0; k < 10; k++)
        {
            vs.Add(b.Binary(Opcode.Mul, f.Params[0], k + 3));
        }
        b.Call("sum", IrType.Void, R(f.Params[0]));
        VReg acc = vs[0];
        for (int k = 1; k < 10; k++)
        {
            acc = b.Binary(Opcode.Xor, acc, vs[k]);
        }
        VReg d = b.Binary(Opcode.DivS, acc, f.Params[0]);
        VReg r = b.Binary(Opcode.RemU, d, vs[9]);
        VReg sh = b.Binary(Opcode.ShrS, r, vs[8]);
        VReg by = b.Unary(Opcode.SExt8, sh);
        b.Store(new SymOperand("counter"), R(by), 0, 1);
        b.Ret(R(by));
    }

    /// <summary>int sw(int k) { switch (k) { case 0: return 10; case 1: return 20; case 2: return 30; default: return -1; } }</summary>
    private static void Switch(Module m)
    {
        (Function f, Builder b) = New(m, "sw", IrType.I32, IrType.I32);
        Block c0 = f.NewBlock("c0");
        Block c1 = f.NewBlock("c1");
        Block c2 = f.NewBlock("c2");
        Block d = f.NewBlock("dflt");
        b.Switch(R(f.Params[0]), new[] { c0, c1, c2 }, d);
        b.SetBlock(c0);
        b.Ret(I(10));
        b.SetBlock(c1);
        b.Ret(I(20));
        b.SetBlock(c2);
        b.Ret(I(30));
        b.SetBlock(d);
        b.Ret(I(-1));
    }

    /// <summary>long sh(long a, int n) { return (a &lt;&lt; n) + (a &gt;&gt; 40) + ((ulong)a &gt;&gt; n); }</summary>
    private static void Shift64(Module m)
    {
        (Function f, Builder b) = New(m, "sh64", IrType.I64, IrType.I64, IrType.I32);
        VReg x = b.Binary(Opcode.Shl, R(f.Params[0]), R(f.Params[1]), IrType.I64);
        VReg y = b.Binary(Opcode.ShrS, f.Params[0], 40);
        VReg z = b.Binary(Opcode.ShrU, R(f.Params[0]), R(f.Params[1]), IrType.I64);
        VReg s = b.Binary(Opcode.Add, x, y);
        VReg t = b.Binary(Opcode.Add, s, z);
        VReg n = b.Unary(Opcode.Neg, t);
        b.Ret(R(n));
    }

    /// <summary>int cmp64(long a, long b) { return a &lt; b ? 1 : (a == b) + (int)(a &gt; b unsigned); }</summary>
    private static void Cmp64(Module m)
    {
        (Function f, Builder b) = New(m, "cmp64", IrType.I32, IrType.I64, IrType.I64);
        VReg lt = b.Binary(Opcode.LtS, f.Params[0], f.Params[1]);
        Block yes = f.NewBlock("yes");
        Block no = f.NewBlock("no");
        b.Branch(lt, yes, no);
        b.SetBlock(yes);
        b.Ret(I(1));
        b.SetBlock(no);
        VReg eq = b.Binary(Opcode.Eq, f.Params[0], f.Params[1]);
        VReg gt = b.Binary(Opcode.GtU, f.Params[0], f.Params[1]);
        VReg s = b.Binary(Opcode.Add, eq, gt);
        VReg w = b.Unary(Opcode.SExt32, s);
        VReg tr = b.Unary(Opcode.Trunc64, w);
        b.Ret(R(tr));
    }

    /// <summary>Eight values live across a loop that needs registers of its own: the allocator must evict.</summary>
    private static void Evict(Module m)
    {
        (Function f, Builder b) = New(m, "evict", IrType.I32, IrType.I32);
        List<VReg> vs = new();
        for (int k = 0; k < 8; k++)
        {
            vs.Add(b.Binary(Opcode.Mul, f.Params[0], k + 1));
        }
        VReg t = b.Reg(IrType.I32, "t");
        VReg i = b.Reg(IrType.I32, "i");
        b.CopyTo(t, I(0));
        b.CopyTo(i, I(0));
        Block head = f.NewBlock("head");
        Block body = f.NewBlock("body");
        Block exit = f.NewBlock("exit");
        b.Jump(head);
        b.SetBlock(head);
        b.Branch(b.Binary(Opcode.LtS, i, f.Params[0]), body, exit);
        b.SetBlock(body);
        b.CopyTo(t, R(b.Binary(Opcode.Mul, b.Binary(Opcode.Add, t, i), 3)));
        b.CopyTo(i, R(b.Binary(Opcode.Add, i, 1)));
        b.Jump(head);
        b.SetBlock(exit);
        VReg acc = t;
        foreach (VReg v in vs)
        {
            acc = b.Binary(Opcode.Add, acc, v);
        }
        b.Ret(R(acc));
    }

    /// <summary>uint convert(uint x) { return (uint)((double)x / 65536.0); } plus an unsigned 64-bit round trip.</summary>
    private static void Convert(Module m)
    {
        (Function f, Builder b) = New(m, "convert", IrType.I32, IrType.I32);
        VReg d = b.Unary(Opcode.UToF, R(f.Params[0]), IrType.F64);
        VReg k = b.Unary(Opcode.IToF, I(65536), IrType.F64);
        VReg q = b.Binary(Opcode.FDiv, d, k);
        VReg r = b.Unary(Opcode.FToU, R(q), IrType.I32);
        // (ulong)0xFFFFFFFF00000000 as a double is 2^64 - 2^32; back to u64 and >> 32 gives 0xFFFFFFFF... too big to
        // survive fistp, so use a value below 2^63 with the top bit of the low half set instead.
        VReg big = b.Const(0x7FFFFFFF80000000L, IrType.I64);
        VReg bf = b.Unary(Opcode.UToF, R(big), IrType.F64);
        VReg half = b.Binary(Opcode.FDiv, bf, b.Unary(Opcode.IToF, I(2), IrType.F64));
        VReg back = b.Unary(Opcode.FToU, R(half), IrType.I64);
        VReg hi = b.Unary(Opcode.Trunc64, R(b.Binary(Opcode.ShrU, R(back), I(32), IrType.I64)), IrType.I32);
        VReg ok = b.Binary(Opcode.Eq, hi, 0x3FFFFFFF);
        VReg f32 = b.Unary(Opcode.FConv, R(k), IrType.F32);
        VReg bits = b.Unary(Opcode.Bits, R(f32), IrType.I32);
        VReg isF = b.Binary(Opcode.Eq, bits, 0x47800000);  // 65536.0f
        VReg both = b.Binary(Opcode.And, ok, isF);
        VReg res = b.Binary(Opcode.Mul, r, both);
        b.Ret(R(res));
    }

    /// <summary>
    /// A FRAME-POINTER-FREE LEAF'S EBP holding a value (MReg.EbpData): a slot
    /// stored from it, EBP's value replaced, the slot reloaded and stored
    /// through the new value. The reload is not forwarded from EBP across
    /// the write that replaced it -- `mov [ebp], ebp` was GcThreads.
    /// CaptureBuffersInto in the PIC libcorsacrt, every buffer's base its
    /// table slot's own address (Peephole.Bit).
    /// </summary>
    private static void EbpValueNotForwardedAcrossItsWrite()
    {
        MFunction machine = new(new Function("ebp-value-forward", IrType.I32)) { FramePointerFree = true };
        MBlock block = new("entry"); machine.Blocks.Add(block);
        MReg ebp = MReg.Of(Gpr.Ebp), ecx = MReg.Of(Gpr.Ecx), esi = MReg.Of(Gpr.Esi), value = MReg.EbpData;
        MMem Slot() => new(ebp, -16) { IsSpill = true };
        block.Instrs.Add(new MInstr(MOp.Mov, value, new MMem(ecx, 0)));
        block.Instrs.Add(new MInstr(MOp.Mov, Slot(), value));
        block.Instrs.Add(new MInstr(MOp.Mov, value, ecx));
        block.Instrs.Add(new MInstr(MOp.Add, value, esi));
        block.Instrs.Add(new MInstr(MOp.Mov, esi, Slot()));
        block.Instrs.Add(new MInstr(MOp.Mov, new MMem(value, 0), esi));
        block.Instrs.Add(new MInstr(MOp.Mov, MReg.Of(Gpr.Eax), esi));
        block.Instrs.Add(new MInstr(MOp.Ret));
        Peephole.Run(machine);
        // What reaches the store through EBP's new value is the slot's, not
        // EBP's: neither the reload made a move from EBP's value nor the
        // store made one of EBP's value through itself.
        List<MInstr> after = machine.Blocks.SelectMany(b => b.Instrs).ToList();
        bool forwarded = after.Any(i => i.Op == MOp.Mov && i.Operands[0] is MReg { Id: (int)Gpr.Esi } && i.Operands[1] is MReg { Id: MReg.EbpDataId })
            || after.Any(i => i.Op == MOp.Mov && i.Operands[0] is MMem { Base.Id: MReg.EbpDataId } && i.Operands[1] is MReg { Id: MReg.EbpDataId });
        Check(!forwarded, "a reload is not forwarded from EBP's value across the write that replaced it");

        // AND THE OTHER HALF: EBP's value written is not the frame moved. A
        // slot stored from ESI is still ESI's across it, in its own block and
        // in the next: no reload is left. Both run through StepHeld
        // (ForwardSpillLoadsAcrossBlocks, which Run calls before the
        // block-local passes), which forwards within a block as well.
        foreach (bool across in new[] { false, true })
        {
            MFunction other = new(new Function("ebp-value-keeps-" + (across ? "across" : "within"), IrType.I32)) { FramePointerFree = true };
            MBlock first = new("entry"); other.Blocks.Add(first);
            MBlock second = first;
            if (across) { second = new MBlock("next"); other.Blocks.Add(second); }
            MReg edx = MReg.Of(Gpr.Edx);
            first.Instrs.Add(new MInstr(MOp.Mov, esi, new MMem(ecx, 4)));
            first.Instrs.Add(new MInstr(MOp.Mov, Slot(), esi));
            second.Instrs.Add(new MInstr(MOp.Mov, value, ecx));
            second.Instrs.Add(new MInstr(MOp.Mov, edx, Slot()));
            second.Instrs.Add(new MInstr(MOp.Mov, new MMem(value, 0), edx));
            second.Instrs.Add(new MInstr(MOp.Mov, MReg.Of(Gpr.Eax), edx));
            second.Instrs.Add(new MInstr(MOp.Ret));
            Peephole.Run(other);
            bool reloaded = other.Blocks.SelectMany(b => b.Instrs).Any(i => i.Op == MOp.Mov && i.Operands[0] is MReg
                && i.Operands[1] is MMem { Base.Id: (int)Gpr.Ebp, Disp: -16 });
            Check(!reloaded, "a slot is forwarded across a write of EBP's value " + (across ? "into the next block" : "in its block"));
        }

        // THE BLOCK-LOCAL PASSES ON THEIR OWN, called directly where Run's
        // StepHeld would already have rewritten the reload: ForwardSpillLoads
        // refuses EBP's value replaced (Bit's guard: a WritesFrame stop
        // leaves it refused too) and forwards ESI across it;
        // ForwardXmmSpillLoads forwards XMM0 across it, not past a store to
        // a slot less than 16 bytes from the one reloaded (a 16-byte slot's
        // reach, whatever the store's width), and past one 16 bytes away.
        List<MInstr> refused = new()
        {
            new MInstr(MOp.Mov, Slot(), value),
            new MInstr(MOp.Mov, value, ecx),
            new MInstr(MOp.Mov, esi, Slot()),
        };
        Peephole.ForwardSpillLoads(refused);
        Check(refused[2].Operands[1] is MMem, "ForwardSpillLoads: no reload forwarded from EBP's value across its write");
        List<MInstr> kept = new()
        {
            new MInstr(MOp.Mov, Slot(), esi),
            new MInstr(MOp.Mov, value, ecx),
            new MInstr(MOp.Mov, MReg.Of(Gpr.Edx), Slot()),
        };
        Peephole.ForwardSpillLoads(kept);
        Check(kept[2].Operands[1] is MReg { Id: (int)Gpr.Esi }, "ForwardSpillLoads: a slot forwarded across EBP's value written");
        List<MInstr> xmm = new()
        {
            new MInstr(MOp.MovF, Slot(), MReg.Xmm(0)) { Width = 8 },
            new MInstr(MOp.Mov, value, ecx),
            new MInstr(MOp.MovF, MReg.Xmm(1), Slot()) { Width = 8 },
        };
        Peephole.ForwardXmmSpillLoads(xmm);
        Check(xmm[2].Operands[1] is MReg { IsXmm: true }, "ForwardXmmSpillLoads: a slot forwarded across EBP's value written");
        List<MInstr> overlapped = new()
        {
            new MInstr(MOp.MovF, Slot(), MReg.Xmm(0)) { Width = 8 },
            new MInstr(MOp.Mov, value, ecx),
            new MInstr(MOp.MovF, new MMem(ebp, -12) { IsSpill = true }, MReg.Xmm(2)) { Width = 8 },
            new MInstr(MOp.MovF, MReg.Xmm(1), Slot()) { Width = 8 },
        };
        Peephole.ForwardXmmSpillLoads(overlapped);
        Check(overlapped[3].Operands[1] is MMem, "ForwardXmmSpillLoads: no forward past a store to an overlapping slot");
        overlapped[2] = new MInstr(MOp.MovF, new MMem(ebp, -24) { IsSpill = true }, MReg.Xmm(2)) { Width = 8 };
        Peephole.ForwardXmmSpillLoads(overlapped);
        Check(overlapped[3].Operands[1] is MMem, "ForwardXmmSpillLoads: no forward past a store to a slot 8 bytes away");
        overlapped[2] = new MInstr(MOp.MovF, new MMem(ebp, -32) { IsSpill = true }, MReg.Xmm(2)) { Width = 8 };
        overlapped[3] = new MInstr(MOp.MovF, MReg.Xmm(1), Slot()) { Width = 8 };
        Peephole.ForwardXmmSpillLoads(overlapped);
        Check(overlapped[3].Operands[1] is MReg { IsXmm: true }, "ForwardXmmSpillLoads: a forward past a store to a slot 16 bytes away");
    }

    /// <summary>Fill a buffer, copy it, read a byte back through narrow loads and stores.</summary>
    private static void PruneArithmetic()
    {
        foreach (string mode in new[] { "dead", "live-flags", "carry-input", "zero-shift", "rotate-flags",
            "memory", "division", "physical", "boundary", "live-value", "bswap-flags" })
        {
            MFunction machine = new(new Function("prune-" + mode, IrType.I32));
            MBlock block = new("entry"); machine.Blocks.Add(block);
            MReg r = machine.NewReg(), other = machine.NewReg(), condition = machine.NewReg();
            MReg eax = MReg.Of(Gpr.Eax);
            machine.ByteRegs.Add(condition.Id);
            block.Instrs.Add(new MInstr(MOp.Mov, eax, new MImm(7)));
            block.Instrs.Add(new MInstr(MOp.Mov, r, new MImm(17)));
            block.Instrs.Add(new MInstr(MOp.Mov, other, new MImm(3)));
            MInstr operation = mode == "division" ? new MInstr(MOp.Div, r)
                : new MInstr(MOp.Add, mode == "physical" ? eax : r,
                    mode == "memory" ? new MMem(eax, 0) : new MImm(1));
            operation.Line = 123456; block.Instrs.Add(operation);
            if (mode == "carry-input") block.Instrs.Add(new MInstr(MOp.Adc, other, new MImm(0)));
            if (mode == "zero-shift") block.Instrs.Add(new MInstr(MOp.Shl, other, new MImm(0)));
            if (mode == "rotate-flags") block.Instrs.Add(new MInstr(MOp.Ror, other, new MImm(1)));
            if (mode == "bswap-flags") block.Instrs.Add(new MInstr(MOp.Bswap, other));
            if (mode is "live-flags" or "zero-shift" or "rotate-flags" or "bswap-flags")
            {
                block.Instrs.Add(new MInstr(MOp.Setcc, condition) { Width = 1, Cond = mode == "rotate-flags" ? Cond.E : Cond.B });
                block.Instrs.Add(new MInstr(MOp.Movzx, condition, condition) { Width = 1 });
                block.Instrs.Add(new MInstr(MOp.Mov, eax, condition));
            }
            else
            {
                if (mode != "boundary") block.Instrs.Add(new MInstr(MOp.Cmp, eax, eax));
                block.Instrs.Add(new MInstr(MOp.Mov, eax, mode == "live-value" ? r : mode == "carry-input" ? other : new MImm(0)));
            }
            block.Instrs.Add(new MInstr(MOp.Ret));
            Allocator.Run(machine);
            Check(machine.Blocks.SelectMany(b => b.Instrs).Any(i => i.Line == 123456 && i.Op == operation.Op)
                == (mode != "dead"), "preallocation dead arithmetic guard: " + mode);
        }
    }

    private static void ByteSwaps(Module m)
    {
        (Function narrow, Builder nb) = New(m, "bswap32", IrType.I32, IrType.I32);
        nb.Ret(R(nb.Unary(Opcode.ByteSwap, narrow.Params[0])));
        (Function wide, Builder wb) = New(m, "bswap64_inplace", IrType.I64, IrType.I64);
        wb.Emit(Opcode.ByteSwap, wide.Params[0], R(wide.Params[0]));
        wb.Ret(R(wide.Params[0]));
    }

    private static void PackedFrames(Module m)
    {
        (Function function, Builder b) = New(m, "packed_frames", IrType.I32);
        VReg okay = b.Const(1, IrType.I32);
        FrameSlot source = function.NewSlot(144, 8, "source"), destination = function.NewSlot(144, 8, "destination");
        foreach (int length in new[] { 0, 1, 31, 32, 33, 63, 64, 65, 127, 128, 129 })
        {
            void Repeat(Action body)
            {
                VReg repetitions = b.Const(2, IrType.I32);
                Block loop = function.NewBlock("repeat"), done = function.NewBlock("done");
                b.Jump(loop); b.SetBlock(loop); body();
                b.CopyTo(repetitions, R(b.Binary(Opcode.Sub, repetitions, 1)));
                b.Branch(b.Binary(Opcode.Ne, repetitions, 0), loop, done); b.SetBlock(done);
            }
            for (int offset = 0; offset < 144; offset++)
            {
                b.Store(new SlotOperand(source), I((offset * 37 + 19) & 255), offset, 1);
                b.Store(new SlotOperand(destination), I(0xa5), offset, 1);
            }
            Repeat(() => b.Emit(Opcode.MemCopy, null, new SlotOperand(destination), new SlotOperand(source), I(length)));
            for (int offset = 0; offset < 144; offset++)
            {
                VReg actual = b.Load(IrType.I32, new SlotOperand(destination), offset, 1, false);
                okay = b.Binary(Opcode.And, okay, b.Binary(Opcode.Eq, actual, offset < length ? (offset * 37 + 19) & 255 : 0xa5));
            }
            Repeat(() => b.Emit(Opcode.MemSet, null, new SlotOperand(destination), I(0), I(length)));
            for (int offset = 0; offset < 144; offset++)
            {
                VReg actual = b.Load(IrType.I32, new SlotOperand(destination), offset, 1, false);
                okay = b.Binary(Opcode.And, okay, b.Binary(Opcode.Eq, actual, offset < length ? 0 : 0xa5));
            }
            VReg real = b.Unary(Opcode.IToF, I(7), IrType.F64);
            okay = b.Binary(Opcode.And, okay, b.Binary(Opcode.Eq, b.Unary(Opcode.FToI, R(real), IrType.I32), 7));
        }
        b.Ret(R(okay));
    }

    private static void PackedArithmeticFrames(Module m)
    {
        (Function function, Builder b) = New(m, "packed_arithmetic", IrType.I32);
        FrameSlot left = function.NewSlot(40, 8), right = function.NewSlot(40, 8), destination = function.NewSlot(40, 8);
        VReg okay = b.Const(1, IrType.I32);
        foreach (Opcode operation in new[] { Opcode.Add, Opcode.Sub, Opcode.And, Opcode.Or, Opcode.Xor, Opcode.Mul })
        foreach (int width in new[] { 1, 2, 4 })
        {
            int mask = width == 4 ? -1 : (1 << (8 * width)) - 1;
            for (int offset = 0; offset < 40; offset += width)
            {
                b.Store(new SlotOperand(left), I(unchecked((int)0x8000fff0 + offset * 37)), offset, width);
                b.Store(new SlotOperand(right), I(unchecked((int)0xffff8001 + offset * 97)), offset, width);
                b.Store(new SlotOperand(destination), I(0x55), offset, width);
            }
            for (int offset = 0; offset < 32; offset += width)
            {
                VReg a = b.Load(IrType.I32, new SlotOperand(left), offset, width, true);
                VReg c = b.Load(IrType.I32, new SlotOperand(right), offset, width, true);
                VReg value = b.Binary(operation, a, c); b.Store(new SlotOperand(destination), R(value), offset, width);
            }
            for (int offset = 0; offset < 40; offset += width)
            {
                int a = unchecked((int)0x8000fff0 + offset * 37), c = unchecked((int)0xffff8001 + offset * 97);
                int expected = (offset >= 32 ? 0x55 : operation switch { Opcode.Add => unchecked(a + c), Opcode.Sub => unchecked(a - c),
                    Opcode.And => a & c, Opcode.Or => a | c, Opcode.Xor => a ^ c, _ => unchecked(a * c) }) & mask;
                VReg actual = b.Load(IrType.I32, new SlotOperand(destination), offset, width, false);
                okay = b.Binary(Opcode.And, okay, b.Binary(Opcode.Eq, actual, expected));
            }
        }
        b.Ret(R(okay));
    }

    private static void PackedInPlaceFrames(Module m)
    {
        foreach (string mode in new[] { "left", "right", "shifted" })
        {
            (Function function, Builder b) = New(m, "packed_inplace_" + mode, IrType.I32);
            FrameSlot left = function.NewSlot(72, 8), right = function.NewSlot(72, 8);
            FrameSlot destination = mode == "right" ? right : left;
            int shift = mode == "shifted" ? 1 : 0;
            int[] a = Enumerable.Range(0, 18).Select(i => unchecked(int.MaxValue - i * 19)).ToArray();
            int[] c = Enumerable.Range(0, 18).Select(i => i * 97 + 101).ToArray();
            for (int i = 0; i < 18; i++)
            {
                b.Store(new SlotOperand(left), I(a[i]), i * 4, 4);
                b.Store(new SlotOperand(right), I(c[i]), i * 4, 4);
            }
            for (int i = 0; i < 16; i++)
            {
                VReg x = b.Load(IrType.I32, new SlotOperand(left), i * 4, 4, true);
                VReg y = b.Load(IrType.I32, new SlotOperand(right), i * 4, 4, true);
                b.Store(new SlotOperand(destination), R(b.Binary(Opcode.Add, x, y)), (i + shift) * 4, 4);
                (mode == "right" ? c : a)[i + shift] = unchecked(a[i] + c[i]);
            }
            VReg okay = b.Const(1, IrType.I32);
            for (int i = 0; i < 18; i++)
            {
                VReg x = b.Load(IrType.I32, new SlotOperand(left), i * 4, 4, true);
                VReg y = b.Load(IrType.I32, new SlotOperand(right), i * 4, 4, true);
                okay = b.Binary(Opcode.And, okay, b.Binary(Opcode.Eq, x, a[i]));
                okay = b.Binary(Opcode.And, okay, b.Binary(Opcode.Eq, y, c[i]));
            }
            b.Ret(R(okay));
        }
    }

    private static void PackedComparisonFrames(Module m)
    {
        foreach (string mode in new[] { "signed", "unsigned", "mixed" })
        {
            (Function function, Builder b) = New(m, "packed_compare_" + mode, IrType.I32);
            FrameSlot left = function.NewSlot(40, 8), right = function.NewSlot(40, 8), destination = function.NewSlot(40, 8);
            VReg okay = b.Const(1, IrType.I32);
            int[] values = [int.MinValue, int.MaxValue, -1, 0, 1, 127, 128, 255, 32767, 32768, 65535];
            foreach (Opcode operation in new[] { Opcode.Eq, Opcode.GtS })
            foreach (int width in new[] { 1, 2, 4 })
            {
                bool signedA = mode != "unsigned", signedB = mode == "signed";
                int Extend(int value, bool signed) => width == 1 ? signed ? (sbyte)value : (byte)value
                    : width == 2 ? signed ? (short)value : (ushort)value : value;
                int Mask(int value) => width == 1 ? (byte)value : width == 2 ? (ushort)value : value;
                for (int i = 0; i < 40 / width; i++)
                {
                    b.Store(new SlotOperand(left), I(values[i % values.Length]), i * width, width);
                    b.Store(new SlotOperand(right), I(values[(i % 3 == 0 ? i : i + 1) % values.Length]), i * width, width);
                    b.Store(new SlotOperand(destination), I(0x55), i * width, width);
                }
                for (int i = 0; i < 32 / width; i++)
                {
                    VReg a = b.Load(IrType.I32, new SlotOperand(left), i * width, width, signedA);
                    VReg c = b.Load(IrType.I32, new SlotOperand(right), i * width, width, signedB);
                    b.Store(new SlotOperand(destination), R(b.Unary(Opcode.Neg, b.Binary(operation, a, c))), i * width, width);
                }
                for (int i = 0; i < 40 / width; i++)
                {
                    int a = Extend(values[i % values.Length], signedA), c = Extend(values[(i % 3 == 0 ? i : i + 1) % values.Length], signedB);
                    int expected = i >= 32 / width ? 0x55 : Mask((operation == Opcode.Eq ? a == c : a > c) ? -1 : 0);
                    VReg actual = b.Load(IrType.I32, new SlotOperand(destination), i * width, width, false);
                    okay = b.Binary(Opcode.And, okay, b.Binary(Opcode.Eq, actual, expected));
                }
            }
            b.Ret(R(okay));
        }
    }

    private static void PackedRoundingFrames(Module m)
    {
        (Function function, Builder b) = New(m, "packed_rounding", IrType.I32);
        FrameSlot left = function.NewSlot(32, 8), right = function.NewSlot(32, 8), destination = function.NewSlot(32, 8);
        VReg okay = b.Const(1, IrType.I32);
        int[] values = [0, -1, 1, 32767, -32768, 255, 128, 127, 0x7007, 0x7ffe, 0x5321, 0xec22];
        foreach (int kind in new[] { 0, 1, 2 })
        {
            int width = kind == 0 ? 1 : 2;
            for (int offset = 0; offset < 32; offset += width)
            {
                b.Store(new SlotOperand(left), I(values[offset / width % values.Length]), offset, width);
                b.Store(new SlotOperand(right), I(values[(offset / width + 1) % values.Length]), offset, width);
            }
            for (int offset = 0; offset < 32; offset += width)
            {
                VReg a = b.Load(IrType.I32, new SlotOperand(left), offset, width, width == 2);
                VReg c = b.Load(IrType.I32, new SlotOperand(right), offset, width, width == 2);
                VReg value = b.Binary(kind == 0 ? Opcode.Add : Opcode.Mul, a, c);
                if (kind != 1) value = b.Binary(Opcode.Add, value, kind == 0 ? 1 : 32768);
                value = b.Binary(Opcode.ShrS, value, kind == 0 ? 1 : 16);
                b.Store(new SlotOperand(destination), R(value), offset, width);
            }
            for (int offset = 0; offset < 32; offset += width)
            {
                int a = values[offset / width % values.Length], c = values[(offset / width + 1) % values.Length];
                int expected = kind == 0 ? ((byte)a + (byte)c + 1) >> 1 : ((short)a * (short)c + (kind == 2 ? 32768 : 0)) >> 16;
                VReg actual = b.Load(IrType.I32, new SlotOperand(destination), offset, width, false);
                okay = b.Binary(Opcode.And, okay, b.Binary(Opcode.Eq, actual, expected & (width == 1 ? 255 : 65535)));
            }
        }
        b.Ret(R(okay));
    }

    private static void PackedShiftFrames(Module m)
    {
        (Function function, Builder b) = New(m, "packed_shifts", IrType.I32);
        FrameSlot source = function.NewSlot(64, 8), destination = function.NewSlot(64, 8);
        VReg okay = b.Const(1, IrType.I32);
        foreach (int width in new[] { 2, 4 })
        foreach (bool signed in new[] { false, true })
        foreach (Opcode operation in new[] { Opcode.Shl, Opcode.ShrU, Opcode.ShrS })
        foreach (int count in new[] { 0, 1, 15, 16, 31, 32, 33, -1 })
        {
            for (int offset = 0; offset < 64; offset += width)
                b.Store(new SlotOperand(source), I(unchecked((int)0x9e3779b9 * (offset + 1))), offset, width);
            for (int offset = 0; offset < 64; offset += width)
            {
                VReg value = b.Load(IrType.I32, new SlotOperand(source), offset, width, signed);
                b.Store(new SlotOperand(destination), R(b.Binary(operation, value, count)), offset, width);
            }
            for (int offset = 0; offset < 64; offset += width)
            {
                int value = unchecked((int)0x9e3779b9 * (offset + 1));
                if (width == 2) value = signed ? (short)value : (ushort)value;
                int expected = operation == Opcode.Shl ? value << count : operation == Opcode.ShrS ? value >> count : (int)((uint)value >> count);
                if (width == 2) expected &= 65535;
                VReg actual = b.Load(IrType.I32, new SlotOperand(destination), offset, width, false);
                okay = b.Binary(Opcode.And, okay, b.Binary(Opcode.Eq, actual, expected));
            }
        }
        b.Ret(R(okay));
    }

    private static void PackedConversionFrames(Module m)
    {
        (Function function, Builder b) = New(m, "packed_conversions", IrType.I32);
        FrameSlot source = function.NewSlot(32, 8), destination = function.NewSlot(64, 8);
        VReg okay = b.Const(1, IrType.I32);
        int[] values = [0, -1, 1, 32767, -32768, 65535, 255, 128, 127, 0x7007, 0x7ffe, 0x5321, 0xec22, 2, -2, 16385];
        foreach (bool signed in new[] { false, true })
        {
            for (int lane = 0; lane < values.Length; lane++) b.Store(new SlotOperand(source), I(values[lane]), lane * 2, 2);
            for (int lane = 0; lane < values.Length; lane++)
            {
                VReg value = b.Load(IrType.I32, new SlotOperand(source), lane * 2, 2, signed);
                VReg real = b.Unary(Opcode.IToF, R(value), IrType.F32);
                b.Store(new SlotOperand(destination), R(real), lane * 4, 4);
            }
            for (int lane = 0; lane < values.Length; lane++)
            {
                float expected = signed ? (short)values[lane] : (ushort)values[lane];
                VReg actual = b.Load(IrType.I32, new SlotOperand(destination), lane * 4, 4, false);
                okay = b.Binary(Opcode.And, okay, b.Binary(Opcode.Eq, actual, BitConverter.SingleToInt32Bits(expected)));
            }
        }
        b.Ret(R(okay));
    }

    private static void PackedFloatArithmeticFrames(Module m)
    {
        (Function function, Builder b) = New(m, "packed_float_math", IrType.I32);
        FrameSlot left = function.NewSlot(32, 8), right = function.NewSlot(32, 8), destination = function.NewSlot(64, 8);
        VReg okay = b.Const(1, IrType.I32);
        int[] values = [0, -1, 1, 32767, -32768, 65535, 65535, 255, 128, 127, 0x7007, 0x7ffe, 0x5321, 0xec22, 2, -2];
        foreach (Opcode operation in new[] { Opcode.FAdd, Opcode.FSub, Opcode.FMul })
        foreach (bool leftSigned in new[] { false, true })
        foreach (bool rightSigned in new[] { false, true })
        foreach (bool integerResult in new[] { false, true })
        {
            for (int lane = 0; lane < values.Length; lane++)
            {
                b.Store(new SlotOperand(left), I(values[lane]), lane * 2, 2);
                b.Store(new SlotOperand(right), I(values[(lane + 1) % values.Length]), lane * 2, 2);
            }
            for (int lane = 0; lane < values.Length; lane++)
            {
                VReg a = b.Load(IrType.I32, new SlotOperand(left), lane * 2, 2, leftSigned);
                VReg af = b.Unary(Opcode.IToF, R(a), IrType.F32);
                VReg c = b.Load(IrType.I32, new SlotOperand(right), lane * 2, 2, rightSigned);
                VReg cf = b.Unary(Opcode.IToF, R(c), IrType.F32);
                VReg result = b.Binary(operation, af, cf);
                if (integerResult) result = b.Unary(Opcode.FToI, R(result), IrType.I32);
                b.Store(new SlotOperand(destination), R(result), lane * 4, 4);
            }
            for (int lane = 0; lane < values.Length; lane++)
            {
                float a = leftSigned ? (short)values[lane] : (ushort)values[lane];
                float c = rightSigned ? (short)values[(lane + 1) % values.Length] : (ushort)values[(lane + 1) % values.Length];
                float result = operation == Opcode.FAdd ? a + c : operation == Opcode.FSub ? a - c : a * c;
                int expected = integerResult ? unchecked((int)result) : BitConverter.SingleToInt32Bits(result);
                VReg actual = b.Load(IrType.I32, new SlotOperand(destination), lane * 4, 4, false);
                okay = b.Binary(Opcode.And, okay, b.Binary(Opcode.Eq, actual, expected));
            }
        }
        b.Ret(R(okay));
    }

    private static void SaturatingFloatCasts(Module m)
    {
        (Function function, Builder b) = New(m, "saturating_float_casts", IrType.I32);
        VReg okay = b.Const(1, IrType.I32);
        double[] inputs = [double.NaN, double.PositiveInfinity, double.NegativeInfinity, 0.0, -0.0, double.Epsilon,
            -double.Epsilon, 1.75, -1.75, 2147483647.0, 2147483648.0, -2147483648.0, -2147483649.0,
            4294967295.0, 4294967296.0, 9223372036854774784.0, 9223372036854775808.0,
            9223372036854777856.0, -9223372036854775808.0, 18446744073709549568.0, 18446744073709551616.0, 1e30, -1e30];
        foreach (bool single in new[] { false, true })
        foreach (bool wide in new[] { false, true })
        foreach (bool unsigned in new[] { false, true })
        foreach (double input in inputs)
        {
            double rounded = single ? (float)input : input;
            long bits = single ? BitConverter.SingleToInt32Bits((float)input) : BitConverter.DoubleToInt64Bits(input);
            VReg real = b.Unary(Opcode.Bits, I(bits, single ? IrType.I32 : IrType.I64), single ? IrType.F32 : IrType.F64);
            IrType resultType = wide ? IrType.I64 : IrType.I32;
            VReg result = b.Unary(unsigned ? Opcode.FToU : Opcode.FToI, R(real), resultType);
            long expected = wide ? (unsigned ? unchecked((long)(ulong)rounded) : unchecked((long)rounded))
                : unsigned ? unchecked((int)(uint)rounded) : unchecked((int)rounded);
            okay = b.Binary(Opcode.And, okay, b.Binary(Opcode.Eq, R(result), I(expected, resultType), IrType.I32));
        }
        b.Ret(R(okay));
    }

    private static void PackedDotFrames(Module m)
    {
        (Function function, Builder b) = New(m, "packed_dot", IrType.I32);
        FrameSlot left = function.NewSlot(32, 8), right = function.NewSlot(32, 8), destination = function.NewSlot(32, 8);
        int[] aValues = [-32768, -32768, 32767, -32768, -1, 1, 0, 0, 1, 2, 3, 4, 32767, 32767, -2, 7];
        int[] bValues = [-32768, -32768, -32768, 32767, 1, -1, 32767, -32768, 2, 3, 4, 5, 32767, 32767, 7, -2];
        for (int lane = 0; lane < 16; lane++)
        {
            b.Store(new SlotOperand(left), I(aValues[lane]), lane * 2, 2);
            b.Store(new SlotOperand(right), I(bValues[lane]), lane * 2, 2);
        }
        for (int lane = 0; lane < 16; lane += 2)
        {
            VReg a = b.Load(IrType.I32, new SlotOperand(left), lane * 2, 2, true);
            VReg c = b.Load(IrType.I32, new SlotOperand(right), lane * 2, 2, true);
            VReg ac = b.Binary(Opcode.Mul, a, c);
            VReg d = b.Load(IrType.I32, new SlotOperand(left), lane * 2 + 2, 2, true);
            VReg e = b.Load(IrType.I32, new SlotOperand(right), lane * 2 + 2, 2, true);
            VReg de = b.Binary(Opcode.Mul, d, e);
            b.Store(new SlotOperand(destination), R(b.Binary(Opcode.Add, ac, de)), lane * 2, 4);
        }
        VReg okay = b.Const(1, IrType.I32);
        for (int lane = 0; lane < 16; lane += 2)
        {
            int expected = unchecked(aValues[lane] * bValues[lane] + aValues[lane + 1] * bValues[lane + 1]);
            okay = b.Binary(Opcode.And, okay, b.Binary(Opcode.Eq, b.Load(IrType.I32, new SlotOperand(destination), lane * 2, 4), expected));
        }
        b.Ret(R(okay));
    }

    private static void RepeatingMemoryRegions()
    {
        Function function = new("loop-profitability", IrType.Void);
        Block entry = function.NewBlock("entry"), header = function.NewBlock("header"), body = function.NewBlock("body"),
            optional = function.NewBlock("optional"), latch = function.NewBlock("latch"), exit = function.NewBlock("exit"),
            unreachable = function.NewBlock("unreachable-cycle");
        new Builder(function, entry).Jump(header);
        new Builder(function, header).Branch(I(1), body, exit);
        new Builder(function, body).Branch(I(1), optional, latch);
        new Builder(function, optional).Jump(latch);
        new Builder(function, latch).Jump(header);
        new Builder(function, exit).Ret();
        new Builder(function, unreachable).Branch(I(1), unreachable, entry);
        HashSet<Block> repeating = RepeatingRegions.Find(function);
        Check(repeating.Contains(header) && repeating.Contains(body) && repeating.Contains(latch), "mandatory multi-block loop regions recognized");
        Check(!repeating.Contains(optional) && !repeating.Contains(entry) && !repeating.Contains(exit), "conditional and one-shot regions do not receive growing packed-memory code");
        Block addressSource = function.NewBlock("address-source");
        Builder addressBuilder = new(function, addressSource);
        addressBuilder.LabelAddress(latch);
        addressBuilder.Ret();
        repeating = RepeatingRegions.Find(function);
        Check(!repeating.Contains(header) && !repeating.Contains(body), "address-taken loop entry prevents a false dominance proof");
        for (int index = function.Blocks.Count; index <= 512; index++) function.NewBlock("bounded");
        Check(RepeatingRegions.Find(function).Count == 0, "packed loop analysis has a fixed memory bound");
    }

    private static void SmallFills(Module m)
    {
        (Function f, Builder b) = New(m, "small_fills", IrType.I32);
        VReg okay = b.Const(1, IrType.I32);
        foreach (int length in new[] { 0, 1, 2, 3, 7, 16, 31, 32, 33 })
        foreach (int fill in new[] { 0, -1, 0x1234 })
        {
            FrameSlot slot = f.NewSlot(40, length == 7 ? 1 : 4, "fill");
            b.Emit(Opcode.MemSet, null, new SlotOperand(slot), I(0x7e), I(40));
            b.Emit(Opcode.MemSet, null, new SlotOperand(slot), I(fill), I(length));
            for (int offset = 0; offset < 40; offset++)
            {
                VReg actual = b.Load(IrType.I32, new SlotOperand(slot), offset, 1, false);
                VReg equal = b.Binary(Opcode.Eq, actual, offset < length ? fill & 255 : 0x7e);
                okay = b.Binary(Opcode.And, okay, equal);
            }
        }
        b.Ret(R(okay));
    }

    private static void Bytes(Module m)
    {
        (Function f, Builder b) = New(m, "bytes", IrType.I32);
        FrameSlot src = f.NewSlot(16, 4, "src");
        FrameSlot dst = f.NewSlot(16, 4, "dst");
        b.Emit(Opcode.MemSet, null, new SlotOperand(src), I(65), I(16));
        b.Store(new SlotOperand(src), I(-2), 5, 2);
        b.Emit(Opcode.MemCopy, null, new SlotOperand(dst), new SlotOperand(src), I(16));
        VReg a = b.Load(IrType.I32, new SlotOperand(dst), 0, 1, false);
        VReg w = b.Load(IrType.I32, new SlotOperand(dst), 5, 2, true);
        VReg wz = b.Load(IrType.I32, new SlotOperand(dst), 5, 2, false);
        VReg r = b.Binary(Opcode.Add, a, w);        // 65 + -2 = 63
        VReg r2 = b.Binary(Opcode.Sub, r, b.Unary(Opcode.ZExt16, wz));   // 63 - 65534
        VReg r3 = b.Binary(Opcode.Add, r2, 65534);
        b.Ret(R(r3));
    }

    /// <summary>
    /// A shift-and-subtract 64-bit division in IR, under the name of the
    /// helper the backend once called (it calls none now: line 222 checks):
    /// a workout for every 64-bit operation the selector has.
    /// </summary>
    private static void UDiv64(Module m)
    {
        (Function f, Builder b) = New(m, "__udivdi3", IrType.I64, IrType.I64, IrType.I64);
        VReg n = f.Params[0];
        VReg d = f.Params[1];
        VReg q = b.Reg(IrType.I64, "q");
        VReg r = b.Reg(IrType.I64, "r");
        VReg i = b.Reg(IrType.I32, "i");
        b.CopyTo(q, I(0, IrType.I64));
        b.CopyTo(r, I(0, IrType.I64));
        b.CopyTo(i, I(63));
        Block head = f.NewBlock("head");
        Block body = f.NewBlock("body");
        Block sub = f.NewBlock("sub");
        Block next = f.NewBlock("next");
        Block done = f.NewBlock("done");
        b.Jump(head);
        b.SetBlock(head);
        b.Branch(b.Binary(Opcode.LtS, i, 0), done, body);
        b.SetBlock(body);
        VReg bit = b.Binary(Opcode.And, b.Binary(Opcode.ShrU, R(n), R(i), IrType.I64), 1);
        b.CopyTo(r, R(b.Binary(Opcode.Or, b.Binary(Opcode.Shl, r, 1), bit)));
        b.Branch(b.Binary(Opcode.GeU, r, d), sub, next);
        b.SetBlock(sub);
        b.CopyTo(r, R(b.Binary(Opcode.Sub, r, d)));
        b.CopyTo(q, R(b.Binary(Opcode.Or, q, b.Binary(Opcode.Shl, R(b.Const(1, IrType.I64)), R(i), IrType.I64))));
        b.Jump(next);
        b.SetBlock(next);
        b.CopyTo(i, R(b.Binary(Opcode.Sub, i, 1)));
        b.Jump(head);
        b.SetBlock(done);
        b.Ret(R(q));
    }

    /// <summary>int cmpzero(long a, int b) { return a == 0 ? 1 : b == 0 ? 2 : 3; }</summary>
    private static void CmpZero(Module m)
    {
        (Function f, Builder b) = New(m, "cmpzero", IrType.I32, IrType.I64, IrType.I32);
        Block one = f.NewBlock("one");
        Block rest = f.NewBlock("rest");
        Block two = f.NewBlock("two");
        Block three = f.NewBlock("three");
        b.Branch(b.Binary(Opcode.Eq, f.Params[0], 0), one, rest);
        b.SetBlock(one);
        b.Ret(I(1));
        b.SetBlock(rest);
        b.Branch(b.Binary(Opcode.Eq, f.Params[1], 0), two, three);
        b.SetBlock(two);
        b.Ret(I(2));
        b.SetBlock(three);
        b.Ret(I(3));
    }

    /// <summary>
    /// int maxof(int a, int b) => a > b ? a : b; long pick64(int c, long a,
    /// long b) => c != 0 ? a : b; int clampneg(int x) { if (x &lt; 0) x = 0;
    /// return x; } -- small choices, as the lowering leaves them.
    /// </summary>
    private static void Choosers(Module m)
    {
        {
            (Function f, Builder b) = New(m, "maxof", IrType.I32, IrType.I32, IrType.I32);
            VReg r = f.NewReg(IrType.I32, "r");
            Block yes = f.NewBlock("yes"), no = f.NewBlock("no"), join = f.NewBlock("join");
            b.Branch(b.Binary(Opcode.GtS, f.Params[0], f.Params[1]), yes, no);
            b.SetBlock(yes); b.CopyTo(r, R(f.Params[0])); b.Jump(join);
            b.SetBlock(no); b.CopyTo(r, R(f.Params[1])); b.Jump(join);
            b.SetBlock(join); b.Ret(R(r));
        }
        {
            (Function f, Builder b) = New(m, "pick64", IrType.I64, IrType.I32, IrType.I64, IrType.I64);
            VReg r = f.NewReg(IrType.I64, "r");
            Block yes = f.NewBlock("yes"), no = f.NewBlock("no"), join = f.NewBlock("join");
            b.Branch(b.Binary(Opcode.Ne, f.Params[0], 0), yes, no);
            b.SetBlock(yes); b.CopyTo(r, R(f.Params[1])); b.Jump(join);
            b.SetBlock(no); b.CopyTo(r, R(f.Params[2])); b.Jump(join);
            b.SetBlock(join); b.Ret(R(r));
        }
        {
            (Function f, Builder b) = New(m, "clampneg", IrType.I32, IrType.I32);
            VReg r = f.NewReg(IrType.I32, "r");
            b.CopyTo(r, R(f.Params[0]));
            Block neg = f.NewBlock("neg"), join = f.NewBlock("join");
            b.Branch(b.Binary(Opcode.LtS, r, 0), neg, join);
            b.SetBlock(neg); b.CopyTo(r, I(0)); b.Jump(join);
            b.SetBlock(join); b.Ret(R(r));
        }
    }

    /// <summary>int constbranch() { bool c = false; if (c) return 1; return 7; } -- as the lowering leaves it.</summary>
    private static void ConstBranch(Module m)
    {
        (Function f, Builder b) = New(m, "constbranch", IrType.I32);
        VReg c = b.Const(0, IrType.I32);
        Block yes = f.NewBlock("yes");
        Block no = f.NewBlock("no");
        b.Branch(c, yes, no);
        b.SetBlock(yes);
        b.Ret(I(1));
        b.SetBlock(no);
        b.Ret(I(7));
    }

    /// <summary>int deadload() { x = counter; x = counter; return x; } -- the first load is dead.</summary>
    private static void DeadLoad(Module m)
    {
        (Function f, Builder b) = New(m, "deadload", IrType.I32);
        VReg x = b.Reg(IrType.I32, "x");
        for (int k = 0; k < 2; k++)
        {
            f.Blocks[0].Instrs.Add(new Instr { Op = Opcode.Load, Dest = x, Operands = { new SymOperand("counter") }, Size = 4 });
        }
        b.Ret(R(x));
    }

    /// <summary>A constant kept live across a call with the registers full: it must be remade, not spilled.</summary>
    private static void Remat(Module m)
    {
        (Function f, Builder b) = New(m, "remat", IrType.I32, IrType.I32);
        VReg c = b.Const(77, IrType.I32);
        List<VReg> vs = new();
        for (int k = 0; k < 8; k++)
        {
            vs.Add(b.Binary(Opcode.Mul, f.Params[0], k + 2));
        }
        b.Call("sum", IrType.Void, R(f.Params[0]));
        VReg acc = c;
        foreach (VReg v in vs)
        {
            acc = b.Binary(Opcode.Add, acc, v);
        }
        acc = b.Binary(Opcode.Add, acc, c);
        b.Ret(R(acc));
    }

    /// <summary>
    /// A bool from setcc, kept live across a call with the registers full
    /// so it is spilled, then read back: the reload must be the 32-bit slot,
    /// never the byte register the setcc wrote.
    /// </summary>
    private static void SpilledBool(Module m)
    {
        (Function f, Builder b) = New(m, "spilledbool", IrType.I32, IrType.I32, IrType.I32);
        VReg lt = b.Binary(Opcode.LtS, f.Params[0], f.Params[1]);
        VReg ge = b.Binary(Opcode.GeU, f.Params[0], f.Params[1]);
        List<VReg> vs = new();
        for (int k = 0; k < 8; k++)
        {
            vs.Add(b.Binary(Opcode.Mul, f.Params[0], k + 2));
        }
        b.Call("sum", IrType.Void, R(f.Params[1]));
        VReg acc = b.Binary(Opcode.Shl, lt, 8);
        acc = b.Binary(Opcode.Or, acc, ge);
        foreach (VReg v in vs)
        {
            acc = b.Binary(Opcode.Add, acc, v);
        }
        b.Ret(R(acc));
    }

    /// <summary>
    /// Every way three parameters can be handed to MemCopy as (dst, src, n),
    /// so whatever registers they arrive in, the moves into EDI, ESI and
    /// ECX cannot clobber one another. Each copies n bytes and returns the
    /// last byte copied plus n.
    /// </summary>
    private static void DynamicCopyBoundaries(Module m)
    {
        (Function helper, Builder h) = New(m, "dynamic_copy", IrType.Void, IrType.I32, IrType.I32, IrType.I32);
        h.Emit(Opcode.MemCopy, null, R(helper.Params[0]), R(helper.Params[1]), R(helper.Params[2])); h.Ret();
        (Function f, Builder b) = New(m, "dynamic_copy_boundaries", IrType.I32);
        FrameSlot source = f.NewSlot(40, 4), destination = f.NewSlot(40, 4);
        VReg okay = b.Const(1, IrType.I32);
        for (int shift = 0; shift < 4; shift++)
        foreach (int count in new[] { 0, 1, 2, 3, 4, 7, 8, 15, 16, 31, 32, 33 })
        {
            for (int i = 0; i < 40; i++)
            {
                b.Store(new SlotOperand(source), I((i * 37 + 128) & 255), i, 1);
                b.Store(new SlotOperand(destination), I(0x55), i, 1);
            }
            int destinationOffset = 3 - shift;
            VReg dst = b.Binary(Opcode.Add, b.SlotAddress(destination), destinationOffset);
            VReg src = b.Binary(Opcode.Add, b.SlotAddress(source), shift);
            b.Call("dynamic_copy", IrType.Void, R(dst), R(src), I(count));
            for (int i = 0; i < 40; i++)
            {
                int expected = i >= destinationOffset && i < destinationOffset + count
                    ? ((i - destinationOffset + shift) * 37 + 128) & 255 : 0x55;
                VReg value = b.Load(IrType.I32, new SlotOperand(destination), i, 1, false);
                okay = b.Binary(Opcode.And, okay, b.Binary(Opcode.Eq, value, expected));
            }
        }
        b.Ret(R(okay));
    }

    private static void CopyPerms(Module m)
    {
        int[][] perms = { new[] { 0, 1, 2 }, new[] { 0, 2, 1 }, new[] { 1, 0, 2 }, new[] { 1, 2, 0 }, new[] { 2, 0, 1 }, new[] { 2, 1, 0 } };
        for (int p = 0; p < perms.Length; p++)
        {
            (Function f, Builder b) = New(m, $"copyperm{p}", IrType.I32, IrType.I32, IrType.I32, IrType.I32);
            VReg dst = f.Params[perms[p][0]];
            VReg src = f.Params[perms[p][1]];
            VReg n = f.Params[perms[p][2]];
            // Use each operand once before the copy so it is already in a register the allocator chose.
            VReg t = b.Binary(Opcode.Add, b.Binary(Opcode.Add, dst, src), n);
            b.Emit(Opcode.MemCopy, null, R(dst), R(src), R(n));
            VReg last = b.Load(IrType.I32, R(b.Binary(Opcode.Add, dst, n)), -1, 1, false);
            VReg r = b.Binary(Opcode.Add, last, n);
            b.Binary(Opcode.Sub, t, t);
            b.Ret(R(r));
        }
    }

    /// <summary>
    /// long byteword(int b0, int b1, int b2, int b3): the unoptimised
    /// shape of `b0 | (b1 &lt;&lt; 8) | (b2 &lt;&lt; 16) | ((long)b3 &lt;&lt; 24)`, where
    /// each distance is a register copied from a constant. A peephole once
    /// forwarded that copy into the shift's CL operand, which the encoding
    /// ignores, so the shifts used a stale CL: 0xabcdef12 became 0xab7fa012.
    /// </summary>
    private static void ByteWord(Module m)
    {
        (Function f, Builder b) = New(m, "byteword", IrType.I64, IrType.I32, IrType.I32, IrType.I32, IrType.I32);
        VReg d8 = b.Const(8, IrType.I32);
        VReg s1 = b.Binary(Opcode.Shl, f.Params[1], d8);
        VReg acc = b.Binary(Opcode.Or, f.Params[0], s1);
        VReg d16 = b.Const(16, IrType.I32);
        VReg s2 = b.Binary(Opcode.Shl, f.Params[2], d16);
        acc = b.Binary(Opcode.Or, acc, s2);
        VReg wide = b.Unary(Opcode.SExt32, acc);
        VReg d24 = b.Const(24, IrType.I32);
        VReg hi = b.Unary(Opcode.SExt32, f.Params[3]);
        VReg s3 = b.Binary(Opcode.Shl, R(hi), R(d24), IrType.I64);
        VReg w = b.Binary(Opcode.Or, wide, s3);
        b.Ret(R(w));
    }

    /// <summary>
    /// int mmap6(): a six-argument syscall whose sixth argument, which
    /// travels in EBP, changes the result. It maps page 1 of its own
    /// executable with mmap2(0, 4096, PROT_READ, MAP_PRIVATE, fd, pgoff),
    /// where pgoff is a register computed at run time, and compares the
    /// first word with what pread64 finds at file offset 4096. A dropped or
    /// wrong sixth argument maps some other page (or faults), and a frame
    /// pointer not restored after the trap shows up in the canary local.
    /// Returns 1 when all of that holds.
    /// </summary>
    private static void Mmap6(Module m)
    {
        (Function f, Builder b) = New(m, "mmap6", IrType.I32);
        FrameSlot canarySlot = f.NewSlot(4, 4, "canary");
        FrameSlot buf = f.NewSlot(4, 4, "buf");
        b.Store(new SlotOperand(canarySlot), I(0x5EED));
        VReg fd = b.Syscall(I(5), new Operand[] { new SymOperand("procexe"), I(0), I(0) });
        VReg n = b.Syscall(I(180), new Operand[] { R(fd), new SlotOperand(buf), I(4), I(4096), I(0) });
        VReg fromFile = b.Load(IrType.I32, new SlotOperand(buf));
        // pgoff = n - 3: one, but only once pread has run.
        VReg pgoff = b.Binary(Opcode.Sub, n, 3);
        VReg page1 = b.Syscall(I(192), new Operand[] { I(0), I(4096), I(1), I(2), R(fd), R(pgoff) });
        VReg page0 = b.Syscall(I(192), new Operand[] { I(0), I(4096), I(1), I(2), R(fd), I(0) });
        VReg mapped = b.Load(IrType.I32, R(page1));
        VReg magic = b.Load(IrType.I32, R(page0));
        VReg canary = b.Load(IrType.I32, new SlotOperand(canarySlot));
        VReg c1 = b.Binary(Opcode.Eq, n, 4);
        VReg c2 = b.Binary(Opcode.Eq, mapped, fromFile);
        VReg c3 = b.Binary(Opcode.Eq, magic, 0x464C457F);
        VReg c4 = b.Binary(Opcode.Ne, mapped, magic);
        VReg c5 = b.Binary(Opcode.Eq, canary, 0x5EED);
        VReg all = b.Binary(Opcode.And, b.Binary(Opcode.And, c1, c2), b.Binary(Opcode.And, b.Binary(Opcode.And, c3, c4), c5));
        b.Syscall(I(91), new Operand[] { R(page1), I(4096) });
        b.Syscall(I(91), new Operand[] { R(page0), I(4096) });
        b.Syscall(I(6), new Operand[] { R(fd) });
        b.Ret(R(all));
    }

    /// <summary>void exit(int code) -- Linux exit via int 0x80.</summary>
    private static void Exit(Module m)
    {
        (Function f, Builder b) = New(m, "exit", IrType.Void, IrType.I32);
        b.Syscall(I(1), new Operand[] { R(f.Params[0]) });
        b.Unreachable();
    }

    /// <summary>_start: every runtime check in turn; exit 42 if all pass, else the first failing check's number plus one.</summary>
    private static void Start(Module m)
    {
        (Function f, Builder b) = New(m, "_start", IrType.Void);
        m.Entry = "_start";
        int n = 0;

        void Expect(VReg got, Operand want, Opcode cmp = Opcode.Eq)
        {
            n++;
            Block ok = f.NewBlock("ok");
            Block bad = f.NewBlock("bad");
            b.Branch(b.Binary(cmp, R(got), want, IrType.I32), ok, bad);
            b.SetBlock(bad);
            b.Call("exit", IrType.Void, I(n));
            b.Unreachable();
            b.SetBlock(ok);
        }

        Expect(b.Call("add", IrType.I32, I(2), I(3))!, I(5));
        Expect(b.Call("small_fills", IrType.I32)!, I(1));
        Expect(b.Call("packed_frames", IrType.I32)!, I(1));
        Expect(b.Call("packed_arithmetic", IrType.I32)!, I(1));
        Expect(b.Call("dynamic_copy_boundaries", IrType.I32)!, I(1));
        Expect(b.Call("packed_inplace_left", IrType.I32)!, I(1));
        Expect(b.Call("packed_inplace_right", IrType.I32)!, I(1));
        Expect(b.Call("packed_inplace_shifted", IrType.I32)!, I(1));
        Expect(b.Call("packed_compare_signed", IrType.I32)!, I(1));
        Expect(b.Call("packed_compare_unsigned", IrType.I32)!, I(1));
        Expect(b.Call("packed_compare_mixed", IrType.I32)!, I(1));
        Expect(b.Call("packed_rounding", IrType.I32)!, I(1));
        Expect(b.Call("packed_shifts", IrType.I32)!, I(1));
        Expect(b.Call("packed_conversions", IrType.I32)!, I(1));
        Expect(b.Call("packed_float_math", IrType.I32)!, I(1));
        Expect(b.Call("saturating_float_casts", IrType.I32)!, I(1));
        Expect(b.Call("packed_dot", IrType.I32)!, I(1));
        Expect(b.Call("bswap32", IrType.I32, I(0x11223344))!, I(0x44332211));
        Expect(b.Call("bswap32", IrType.I32, I(unchecked((int)0x80000001)))!, I(0x01000080));
        Expect(b.Call("bswap64_inplace", IrType.I64, I(0x0123456789abcdefL, IrType.I64))!,
            I(unchecked((long)0xefcdab8967452301UL), IrType.I64));
        Expect(b.Call("bswap64_inplace", IrType.I64, I(long.MinValue, IrType.I64))!, I(128, IrType.I64));
        Expect(b.Call("sum", IrType.I32, I(10))!, I(45));
        Expect(b.Call("mul64", IrType.I64, I(0x100000001L, IrType.I64), I(0x300000003L, IrType.I64))!, I(0x200000001L, IrType.I64));
        VReg fm = b.Call("fma", IrType.F64, I(3, IrType.I64), I(0x4000000000000000L, IrType.I64), I(1))!;
        // fma's first argument is 3 as raw bits: a denormal, so a*b is ~0 and the result is 1.0 + tiny -> 1.
        Expect(b.Unary(Opcode.FToI, R(fm), IrType.I32), I(1));
        Expect(b.Call("calls", IrType.I32, I(3))!, I(51));
        Expect(b.Call("pressure", IrType.I32, I(3))!, I(PressureExpected(3)));
        Expect(b.Call("sw", IrType.I32, I(1))!, I(20));
        Expect(b.Call("sw", IrType.I32, I(7))!, I(-1));
        Expect(b.Call("sw", IrType.I32, I(-1))!, I(-1));
        // sh64(1<<20, 33): (1<<53) + (0) + (1<<20 >>> 33 = 0) = 1<<53; negated.
        Expect(b.Call("sh64", IrType.I64, I(1L << 20, IrType.I64), I(33))!, I(-(1L << 53), IrType.I64));
        Expect(b.Call("sh64", IrType.I64, I(-1L << 40, IrType.I64), I(3))!, I(-(((-1L << 40) << 3) + (-1L << 40 >> 40) + (long)(unchecked((ulong)(-1L << 40)) >> 3)), IrType.I64));
        Expect(b.Call("cmp64", IrType.I32, I(-1, IrType.I64), I(1, IrType.I64))!, I(1));
        Expect(b.Call("cmp64", IrType.I32, I(1, IrType.I64), I(-1, IrType.I64))!, I(0));
        Expect(b.Call("cmp64", IrType.I32, I(5, IrType.I64), I(5, IrType.I64))!, I(1));
        Expect(b.Call("cmp64", IrType.I32, I(0x100000000L, IrType.I64), I(0xFFFFFFFFL, IrType.I64))!, I(1));
        // pressure() left its result in the counter's low byte; landing() then works on it.
        int counter = PressureExpected(3);
        Expect(b.Call("landing", IrType.I32, I(5))!, I(LandingExpected(ref counter)));
        Expect(b.Call("landing", IrType.I32, I(5))!, I(LandingExpected(ref counter)));
        Expect(b.Call("landing", IrType.I32, I(0))!, I(-13));
        Expect(b.Call("evict", IrType.I32, I(3))!, I(EvictExpected(3)));
        Expect(b.Call("evict", IrType.I32, I(9))!, I(EvictExpected(9)));
        Expect(b.Call("convert", IrType.I32, I(-1))!, I(65535));
        Expect(b.Call("bytes", IrType.I32)!, I(63));
        Expect(b.Call("cmpzero", IrType.I32, I(0, IrType.I64), I(5))!, I(1));
        Expect(b.Call("cmpzero", IrType.I32, I(1L << 40, IrType.I64), I(0))!, I(2));
        Expect(b.Call("cmpzero", IrType.I32, I(1, IrType.I64), I(9))!, I(3));
        Expect(b.Call("constbranch", IrType.I32)!, I(7));
        Expect(b.Call("maxof", IrType.I32, I(3), I(7))!, I(7));
        Expect(b.Call("maxof", IrType.I32, I(-1), I(-5))!, I(-1));
        Expect(b.Call("maxof", IrType.I32, I(int.MinValue), I(int.MaxValue))!, I(int.MaxValue));
        Expect(b.Call("pick64", IrType.I64, I(1), I(1L << 40, IrType.I64), I(-1, IrType.I64))!, I(1L << 40, IrType.I64));
        Expect(b.Call("pick64", IrType.I64, I(0), I(1L << 40, IrType.I64), I(-1, IrType.I64))!, I(-1, IrType.I64));
        Expect(b.Call("clampneg", IrType.I32, I(-5))!, I(0));
        Expect(b.Call("clampneg", IrType.I32, I(9))!, I(9));
        Expect(b.Call("deadload", IrType.I32)!, I(counter));
        Expect(b.Call("remat", IrType.I32, I(3))!, I(77 * 2 + 3 * Enumerable.Range(2, 8).Sum()));
        Expect(b.Call("byteword", IrType.I64, I(0x12), I(0xEF), I(0xCD), I(0xAB))!, I(0xABCDEF12L, IrType.I64));
        Expect(b.Call("byteword", IrType.I64, I(0xFF), I(0xFF), I(0xFF), I(0xFF))!, I(0xFFFFFFFFL, IrType.I64));
        Expect(b.Call("mmap6", IrType.I32)!, I(1));
        foreach (string checker in _divisionCheckers) Expect(b.Call(checker, IrType.I32)!, I(1));
        Expect(b.Call("spilledbool", IrType.I32, I(2), I(5))!, I(256 + 0 + 2 * Enumerable.Range(2, 8).Sum()));
        Expect(b.Call("spilledbool", IrType.I32, I(-3), I(5))!, I(256 + 1 + -3 * Enumerable.Range(2, 8).Sum()));
        Expect(b.Call("spilledbool", IrType.I32, I(9), I(5))!, I(0 + 1 + 9 * Enumerable.Range(2, 8).Sum()));
        FrameSlot buf = f.NewSlot(32, 4, "buf");
        b.Emit(Opcode.MemSet, null, new SlotOperand(buf), I(0x5A), I(16));
        for (int p = 0; p < 6; p++)
        {
            int[][] perms = { new[] { 0, 1, 2 }, new[] { 0, 2, 1 }, new[] { 1, 0, 2 }, new[] { 1, 2, 0 }, new[] { 2, 0, 1 }, new[] { 2, 1, 0 } };
            int[] perm = perms[p];
            VReg dstAddr = b.Binary(Opcode.Add, R(b.SlotAddress(buf)), I(16), IrType.I32);
            VReg srcAddr = b.SlotAddress(buf);
            Operand[] args = new Operand[3];
            args[perm[0]] = R(dstAddr);
            args[perm[1]] = R(srcAddr);
            args[perm[2]] = I(5 + p);
            Expect(b.Call($"copyperm{p}", IrType.I32, args)!, I(0x5A + 5 + p));
        }
        b.Call("exit", IrType.Void, I(42));
        b.Unreachable();
    }

    /// <summary>
    /// A SWITCH IN AN IMAGE THAT MOVES (MInstr.RelativeTable): its table of
    /// distances, named once, encoded on every pass the encoder makes (at
    /// least two), and two functions' tables each their own. The name set
    /// once kept from pass to pass refused every such switch.
    /// </summary>
    private static void PicRelativeSwitch()
    {
        Module module = new("pic-relative-switch");
        Switch(module);
        (Function g, Builder b) = New(module, "sw2", IrType.I32, IrType.I32);
        Block c0 = g.NewBlock("c0"), c1 = g.NewBlock("c1"), d = g.NewBlock("dflt");
        b.Switch(R(g.Params[0]), new[] { c0, c1 }, d);
        b.SetBlock(c0); b.Ret(I(1));
        b.SetBlock(c1); b.Ret(I(2));
        b.SetBlock(d); b.Ret(I(0));
        List<string> errors = new();
        ObjectFile image = new X86Backend { PositionIndependent = true }.Generate(module, errors);
        Check(errors.Count == 0, "PIC switches compile: " + string.Join("; ", errors));
        Check(image.Symbols.Count(s => s.Name.StartsWith(X86Backend.RelativeTablePrefix, StringComparison.Ordinal)) == 2,
            "each function's relative table is named once");
    }

    private static void PicExceptionEntry()
    {
        Module module = new("pic-exception-entry");
        Landing(module);
        module.Data.Add(new DataItem("counter", new byte[4]) { Zero = true });
        List<string> errors = new();
        ObjectFile image = new X86Backend { PositionIndependent = true }.Generate(module, errors);
        Check(errors.Count == 0, "PIC exception fixture compiles");
        Check(image.Section(".text").Relocs.Count(r => r.Kind == RelocKind.GotPc) == 2,
            "PIC GOT is reconstructed at both function and exception entry");
    }

    /// <summary>A try/catch shape: record in a frame slot, LabelAddr, Unwind, and a landing pad.</summary>
    private static void Landing(Module m)
    {
        (Function f, Builder b) = New(m, "landing", IrType.I32, IrType.I32);
        FrameSlot rec = f.NewSlot(16, 4, "handler");
        Block pad = f.NewBlock("pad");
        pad.IsLandingPad = true;
        Block body = f.NewBlock("body");
        VReg recAddr = b.SlotAddress(rec);
        VReg h = b.LabelAddress(pad);
        b.Store(R(recAddr), R(h), 4);
        b.Store(R(recAddr), R(b.Emit(Opcode.StackPointer, b.Reg(IrType.I32)).Dest!), 8);
        b.Store(R(recAddr), R(b.Emit(Opcode.FramePointer, b.Reg(IrType.I32)).Dest!), 12);
        b.Jump(body);
        b.SetBlock(body);
        VReg z = b.Binary(Opcode.Eq, f.Params[0], 0);
        Block thr = f.NewBlock("throw");
        Block ok = f.NewBlock("ok");
        b.Branch(z, thr, ok);
        b.SetBlock(thr);
        b.Emit(Opcode.Unwind, null, R(recAddr), I(13));
        b.SetBlock(ok);
        VReg o2;
        if ((Target.X86.X86Profile.Features & X86Feature.I486) != 0)
        {
            VReg old = b.Emit(Opcode.AtomicAdd, b.Reg(IrType.I32), new SymOperand("counter"), I(1)).Dest!;
            o2 = b.Emit(Opcode.AtomicOr, b.Reg(IrType.I32), new SymOperand("counter"), R(old)).Dest!;
        }
        else
        {
            // A 386 HAS NEITHER XADD NOR CMPXCHG, and the emitted-code audit
            // refuses both under --cpu=386 (EmittedInstructionAudit): there
            // the counter is worked on in plain loads and stores, which this
            // test's one thread cannot tell from the atomic ones.
            VReg old = b.Load(IrType.I32, new SymOperand("counter"));
            b.Store(new SymOperand("counter"), R(b.Binary(Opcode.Add, old, 1)));
            o2 = b.Load(IrType.I32, new SymOperand("counter"));
            b.Store(new SymOperand("counter"), R(b.Binary(Opcode.Or, o2, old)));
        }
        b.Emit(Opcode.Fence, null);
        b.Ret(R(o2));
        b.SetBlock(pad);
        VReg exc = b.Call("__exception", IrType.I32)!;
        VReg neg = b.Unary(Opcode.Neg, exc);
        b.Ret(R(neg));
    }
}
