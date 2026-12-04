#nullable enable
using System.Buffers.Binary;
using Corsac.Lang.Ir;
using Corsac.Lang.Lto;

namespace Corsac.Lang.Elf;

/// <summary>
/// A KERNEL MODULE: a shared object that carries no runtime of its own and is
/// linked against the kernel's exports (KernelExports), as a program is
/// linked against libSystem.so (docs/software/DRIVERS.md in the OS
/// repository, "Modules").
///
///   0x0000  ELF header, program headers                \
///           .hash, .dynsym, .dynstr                    |  PT_LOAD R
///   page    .rel.dyn (pages of its own: given back)    |
///   page    .rodata                                    /
///   page    .text                                      -  PT_LOAD R E
///   page    .data.rel.ro (descriptors)                 \  PT_GNU_RELRO
///           .data.rel.ro.imports, .got, .dynamic       |  (sealed after
///   page    the strings (writable: a lock), numbers    |  binding) -- RW
///           .data, .bss                                /
///           .corsac.modinfo   name, ring, aliases, dependencies
///
/// It is a shared object as any library is, so the kernel's binder
/// (elfload.cor) binds it with what it binds a program's libraries with, and
/// it asks nothing of that binder that a library does not:
///
///   - the relocations a library has -- on i386 REL, R_386_RELATIVE for its
///     own addresses, R_386_32 for a kernel address held in its data,
///     R_386_GLOB_DAT for a GOT slot; on x86-64 RELA, R_X86_64_RELATIVE,
///     R_X86_64_64, GLOB_DAT and JUMP_SLOT -- and never a COPY, a TLS
///     relocation, or one in its text: a link that would need any of them
///     fails here rather than at insmod. EXCEPT A MODULE LINKED
///     --relocated-text, whose text holds R_386_PC32 or R_X86_64_PC32 (with
///     R_386_32 and R_386_RELATIVE on i386) for each kernel name it reaches,
///     with DT_TEXTREL, for a binder that writes its text, and whose metadata
///     (DescriptorLayout) holds the same PC32 for each kernel name a
///     descriptor or table of it names, in .data.rel.ro, the binder's to
///     write as any relocated constant (Dynamic.ScanMetaRef). AND ON i386,
///     ANY MODULE: a vtable slot naming a kernel function is an R_386_PC32 in
///     .data.rel.ro (no PLT entry serves a slot: Dynamic.LoaderWritesMeta),
///     written by Bind before the kernel seals the module;
///   - SysV DT_HASH, and one DT_INIT: __corsac_init, which hands the module's
///     statics (__data_start to _end) to the collector as roots and its
///     frame and stack-map directory (__corsac_units) to the stack walker,
///     through the kernel's own Runtime.BeginImage -- or, when the module has
///     [ModuleInitializer] methods, a function this link writes that calls
///     __corsac_init and then each of them, so a driver registers itself
///     with its statics already roots;
///   - DT_NEEDED for another module it imports from, never for the kernel,
///     which is always there.
///
/// Every name it imports must be one the kernel (its .corsac.exports) or a
/// module it depends on exports. A name neither has would be "undefined
/// symbol" at insmod, on the machine; here it is the build failing. A name
/// says what it was compiled against, so that is the whole check: no stamp,
/// no build of the kernel's in particular.
/// </summary>
public static partial class Linker
{
    /// <summary>The function a shared object's link writes when it has initialisers: __corsac_init, then each of them (Initializers).</summary>
    public const string ModuleInitName = "__corsac_module_init";

    /// <summary>
    /// THE MODULE WAS BUILT FOR THIS KERNEL'S MACHINE: the same pointer size,
    /// calling convention and thread-block model as the kernel's units (a
    /// module compiled without --tls-gs reads its thread block from a word the
    /// kernel never sets), and no instruction the kernel's processor lacks.
    /// Asked before the contracts are taken out of the objects.
    /// </summary>
    public static void AgreeWithKernel(IEnumerable<(string Name, ObjectFile Object)> inputs, KernelExports kernel)
    {
        List<string> errors = new();
        foreach ((string name, ObjectFile obj) in inputs)
        {
            Section? contract = obj.Sections.FirstOrDefault(section => section.Name == TargetContract.SectionName);
            if (contract is null || kernel.Abi is null) continue;
            byte[] mine = contract.Content(), theirs = kernel.Abi;
            if (mine.Length != TargetContract.Size || theirs.Length != TargetContract.Size || !theirs.AsSpan(0, 4).SequenceEqual("CABI"u8))
                throw new ElfFormatException(name + ": unsupported native ABI contract");
            if (TargetContract.VersionFault(theirs) is string old) throw new ElfFormatException(kernel.Name + "'s exports: " + old);
            if (!mine.AsSpan(8, 12).SequenceEqual(theirs.AsSpan(8, 12)))
                errors.Add(name + ": not built for the kernel's machine (" + kernel.Name + ")");
            uint tls = BinaryPrimitives.ReadUInt32LittleEndian(mine.AsSpan(20)), kernelTls = BinaryPrimitives.ReadUInt32LittleEndian(theirs.AsSpan(20));
            if (tls != TargetContract.NoTlsClaim && kernelTls != TargetContract.NoTlsClaim && tls != kernelTls)
                errors.Add(name + ": finds its thread block other than " + kernel.Name + " does (compile it as the kernel was: --tls-gs or not)");
            if (tls != TargetContract.NoTlsClaim && kernelTls != TargetContract.NoTlsClaim && TargetContract.MadeWithStoreSequences(mine) != TargetContract.MadeWithStoreSequences(theirs))
                errors.Add(name + ": stores references " + (TargetContract.MadeWithStoreSequences(mine) ? "through" : "without") + " the store sequences, which "
                    + kernel.Name + " does " + (TargetContract.MadeWithStoreSequences(theirs) ? "through" : "without") + " (compile it as the kernel was: --store-sequences or not)");
            // The kernel dispatches through a module's slots and the module
            // through the kernel's: one encoding (DescriptorLayout.SlotBytes).
            if (tls != TargetContract.NoTlsClaim && kernelTls != TargetContract.NoTlsClaim && TargetContract.MadeWithAbsoluteSlots(mine) != TargetContract.MadeWithAbsoluteSlots(theirs))
                errors.Add(name + ": its vtable slots are " + (TargetContract.MadeWithAbsoluteSlots(mine) ? "absolute" : "relative") + ", and "
                    + kernel.Name + "'s " + (TargetContract.MadeWithAbsoluteSlots(theirs) ? "absolute" : "relative") + " (compile it as the kernel was: --absolute-slots or not)");
        }
        if (errors.Count != 0) throw new LinkException(errors);
        if (kernel.Contract is { } target) X86CodeGenerationContract.ValidateTarget(inputs, target);
    }

    /// <summary>
    /// Link <paramref name="objects"/> as a module of <paramref name="kernel"/>
    /// called <paramref name="fileName"/>, importing from the kernel and from
    /// <paramref name="dependencies"/> (other modules' files).
    /// </summary>
    /// <param name="relocatedText">
    /// THE MODULE'S TEXT RELOCATED AT LOAD (--relocated-text), its units
    /// compiled with no GOT. On i386 no position-independent code: a static
    /// by its absolute address, a call into the kernel a plain rel32 the
    /// binder fixes (R_386_PC32), no GOT register and no call/pop to find one.
    /// On x86-64 every kernel name in the text is reached RIP-relative, a
    /// call `call rel32` and a datum `[rip + name]`, each an R_X86_64_PC32
    /// (RELA, the place zero) the binder fixes, as Linux's and FreeBSD's
    /// module loaders do; sound for a name that is an address in the
    /// kernel's image, checked so here, the binder refusing one out of
    /// reach of where it put the module. The kernel's
    /// binder applies them (modules.cor Bind), as a ring-1 module's does
    /// (os/gui/guimodules.cor).
    /// </param>
    public static byte[] LinkModule(IEnumerable<(string Name, ObjectFile Object)> objects, string fileName, KernelExports kernel, IReadOnlyList<string>? dependencies = null,
        bool relocatedText = false)
    {
        List<(string Name, ObjectFile Object)> inputs = objects.ToList();
        // Its exports its public surface, as its units say, read before the
        // notes are taken out (PublicApi).
        IReadOnlySet<string> withheld = PublicApi.Withheld(inputs.Select(input => input.Object));
        AgreeWithKernel(inputs, kernel);
        // A MODULE'S UNIT SAYS SO (KernelExports.ModuleUnitSection), for its
        // making again; the module is held to the kernel by the names it
        // imports alone, so the mark goes no further.
        foreach ((string _, ObjectFile obj) in inputs) obj.Sections.RemoveAll(section => section.Name == KernelExports.ModuleUnitSection);
        // WHAT ITS UNITS ASSUMED OF THE KERNEL, bound here if no link before
        // this did (ObjectLinkCommand, which has the link's own to add): a
        // module compiled and linked in one step comes straight here.
        if (Corsac.Lang.Lto.KernelAssumptions.Bind(inputs, kernel) is string unsaid) throw new LinkException(new[] { unsaid });
        List<string> said = ModuleInfo.Take(inputs, ModuleInfo.SectionName);
        // Consumed: what remains of them is the module's modinfo.
        foreach (var input in inputs)
            input.Object.Sections.RemoveAll(section => ConsumedContract(section.Name) || section.Name == UsesNotes.SectionName || section.Name == X87Notes.SectionName);

        // A MODULE IT DEPENDS ON is held to nothing but its exports, as the
        // kernel is: what this one imports from it binds, or the link fails.
        Dictionary<string, HashSet<string>> theirs = new(StringComparer.Ordinal);
        foreach (string dependency in dependencies ?? Array.Empty<string>())
            theirs[dependency] = new HashSet<string>(ElfReader.ExportsOf(File.ReadAllBytes(dependency)), StringComparer.Ordinal);
        // A CALL TO THE KERNEL'S OR A DEPENDENCY'S $inside COPY that neither
        // exports now is to the method itself (InsideOrItself).
        InsideOrItself(inputs.Select(input => input.Object), name => kernel.Names.Contains(name) || theirs.Values.Any(exports => exports.Contains(name)));

        // WHAT IT NEEDS OF ITS DEPENDENCIES: the ones that define a name it
        // does not, as a program's DT_NEEDED is worked out (Driver.Needed).
        HashSet<string> defined = new(inputs.SelectMany(input => input.Object.Symbols).Where(s => s.IsDefined).Select(s => s.Name), StringComparer.Ordinal);
        HashSet<string> undefined = new(inputs.SelectMany(input => input.Object.Symbols).Where(s => !s.IsDefined && !defined.Contains(s.Name)).Select(s => s.Name), StringComparer.Ordinal);
        List<string> needed = theirs.Where(pair => pair.Value.Overlaps(undefined)).Select(pair => pair.Key).ToList();

        // THE MODULE'S OWN NAME AND RING FIRST, then what its source said,
        // then a dependency the link found that the source did not name.
        string name = ModuleInfo.NameOf(fileName);
        string[] rings = said.Where(entry => entry.StartsWith("ring=", StringComparison.Ordinal)).ToArray();
        if (rings.Length > 1)
            throw new LinkException(new[] { "one image of a module is for one ring, and its units were compiled for " + string.Join(", ", rings) });
        List<string> entries = new() { "name=" + name };
        entries.AddRange(rings);
        entries.AddRange(said.Where(entry => !entry.StartsWith("ring=", StringComparison.Ordinal) && !entry.StartsWith("name=", StringComparison.Ordinal)));
        foreach (string dependency in needed)
        {
            string depends = "depends=" + ModuleInfo.NameOf(SoName(dependency));
            if (!entries.Contains(depends)) entries.Add(depends);
        }
        ObjectFile own = new();
        own.Sections.Add(ModuleInfo.Note(ModuleInfo.SectionName, entries));

        // Its exports its public surface, as a kernel's and a library's are.
        Dyn dyn = new() { Shared = true, Soname = Path.GetFileName(fileName), DirectCalls = relocatedText, PageRelocations = true, Module = true, Withheld = withheld };
        foreach (string dependency in needed) dyn.Needed.Add(SoName(dependency));
        inputs.Add(("the module's link", own));

        byte[] image = LinkDynamic(inputs, dyn, null, 0, kernel.LongMode);

        // WHAT THE KERNEL'S BINDER WILL BE ASKED TO DO, checked now.
        List<string> errors = new();
        // (A text relocation without --relocated-text is refused by the link
        // itself, LinkDynamic, as every image's is.)
        HashSet<string> outOfReach = new(StringComparer.Ordinal);
        foreach (DynReloc r in dyn.Relocations)
        {
            // A PC32 THE BINDER WRITES: in relocated text (--relocated-text),
            // or, in any module, a metadata word naming a kernel function --
            // an i386 vtable slot, which no PLT entry can serve (its `jmp
            // [ebx + slot]` wants the caller's EBX; Dynamic.LoaderWritesMeta):
            // in the module's RELRO data, written by Bind before the seal.
            // The binder applies R_386_PC32 / R_X86_64_PC32 at any place.
            if (r.Kind is not (RelocKind.Relative or RelocKind.Abs32 or RelocKind.Abs64 or RelocKind.GlobData or RelocKind.JumpSlot)
                && !(r.Kind == RelocKind.Rel32 && (relocatedText || r.Metadata)))
                errors.Add($"'{r.Symbol}' needs a {r.Kind} relocation, which the kernel's binder does not apply");
            // NOTHING IS WRITTEN IN THE READ-ONLY CLASS: its pages are mapped
            // read-only once bound (W^X), relocated text's .text alone being
            // written in place (DT_TEXTREL).
            if (r.Section.Kind == SectionKind.ReadOnlyData)
                errors.Add($"'{r.Symbol}' would be relocated in {r.Section.Name}, the module's read-only class, which its binder never writes");
            // A KERNEL NAME REACHED PC-RELATIVE FROM A LONG-MODE MODULE is an
            // address in the kernel's image: a value that is none -- a
            // layout's absolute one -- means nothing as a distance, and data
            // holds it whole (R_X86_64_64). Whether the image is in reach of
            // where the module loads is the binder's to say (its overflow
            // refusal, as glibc's), the window being its kernel's choice:
            // corsac86's lies within 2 GB of its image, as Linux's does. A
            // depended-on module's name is in that window itself.
            if (kernel.LongMode && r.Kind == RelocKind.Rel32 && kernel.Values.TryGetValue(r.Symbol, out ulong value)
                && !kernel.Holds(value) && outOfReach.Add(r.Symbol))
                errors.Add($"'{r.Symbol}' is reached PC-relative from the module's {(r.Section.Kind == SectionKind.Code ? "text" : "metadata")}, and {kernel.Name} has it at 0x{value:x}, no address in any of its loaded segments: it may be reached only through data");
        }
        foreach (DynSymbol s in dyn.Symbols)
        {
            if (s.Name.Length == 0 || s.Definition is not null || kernel.Names.Contains(s.Name)) continue;
            if (theirs.Values.Any(exports => exports.Contains(s.Name))) continue;
            // A FIELD SITE is the module's own, defined by its link from the
            // lifetime hints its units carry (IrLinkOptimizer.DefineFieldSites);
            // one still imported here came from a unit written without them.
            if (s.Name.StartsWith("__corsac_field$", StringComparison.Ordinal))
            {
                errors.Add("'" + s.Name + "' is a field site of this module, and no unit's lifetime hints define it: a unit names it and was written without its hints (compile it again)");
                continue;
            }
            errors.Add(LayoutNames.Describe(s.Name) is string layout
                ? "compiled against " + layout + " as '" + s.Name + "', which neither " + kernel.Name + " nor a module this one depends on has now: compile the module again"
                : "'" + s.Name + "' is imported, and neither " + kernel.Name + " nor a module this one depends on exports it"
                    // A kernel linked --exports withholds what is not public.
                    + " (a kernel exports its public surface: a public member of a public type)");
        }
        if (errors.Count != 0) throw new LinkException(errors);
        return image;
    }

    /// <summary>
    /// [ModuleInitializer] METHODS, which C# runs when the assembly that
    /// holds them is loaded. Each unit names its own in a note
    /// (ModuleInfo.InitializerSection); a shared object with any gets a
    /// function of the link's making, which DT_INIT names instead of
    /// __corsac_init: a direct call to __corsac_init, so the image's statics
    /// are roots before an initialiser stores in one, then to each of them
    /// in link order, and a return. Every callee is this image's own, so each
    /// call is resolved here and none is left to the binder. In long mode the
    /// stack is kept sixteen-byte aligned across the calls, as the System V
    /// ABI has it. Null when no unit has one.
    /// </summary>
    private static ObjectFile? Initializers(List<Input> inputs, bool longMode)
    {
        List<string> initializers = InitializersDefined(inputs, out HashSet<string> defined);
        if (initializers.Count == 0) return null;
        List<string> calls = new();
        if (defined.Contains(Elf.SharedInitName)) calls.Add(Elf.SharedInitName);
        calls.AddRange(initializers);
        return CallStub(ModuleInitName, calls, longMode);
    }

    /// <summary>The function a program's entry calls before Main: each module initialiser, or nothing (ProgramInitializers).</summary>
    public const string ProgramInitName = "__corsac_program_init";

    /// <summary>
    /// [ModuleInitializer] METHODS IN A PROGRAM, which C# runs before any of
    /// their module's code, and so before Main: a function of the link's
    /// making that the entry stub calls whether or not any unit has one
    /// (Lowering.EmitRunMain) -- a call to each in link order and a return,
    /// or the return alone. No __corsac_init first, as a shared object's has
    /// (Initializers): a program's start has made its statics roots already.
    ///
    /// ONLY WHERE SOMETHING CALLS IT: a program whose entry is its own -- a
    /// freestanding image's _start -- names no such function, and was given
    /// one all the same, a return and the padding to the next function in
    /// every flat image. Null then.
    /// </summary>
    private static ObjectFile? ProgramInitializers(List<Input> inputs, bool longMode)
        => inputs.Any(input => input.Object.Sections.Any(section => section.Relocs.Any(r => r.Symbol == ProgramInitName)))
            ? CallStub(ProgramInitName, InitializersDefined(inputs, out _), longMode)
            : null;

    /// <summary>The initialisers every unit names (taken from the inputs), each one some object defines.</summary>
    private static List<string> InitializersDefined(List<Input> inputs, out HashSet<string> defined)
    {
        List<string> initializers = ModuleInfo.Take(inputs.Select(input => (input.Name, input.Object)), ModuleInfo.InitializerSection);
        defined = new(inputs.SelectMany(input => input.Object.Symbols).Where(s => s.IsDefined).Select(s => s.Name), StringComparer.Ordinal);
        foreach (string initializer in initializers)
            if (!defined.Contains(initializer))
                throw new LinkException(new[] { "module initializer '" + initializer + "' is not defined by any object" });
        return initializers;
    }

    /// <summary>A function named `name` that calls each of `calls` in turn and returns, the stack kept sixteen-byte aligned in long mode.</summary>
    private static ObjectFile CallStub(string name, List<string> calls, bool longMode)
    {
        ObjectFile stub = new();
        Section text = new(".text", SectionKind.Code) { Align = 16 };
        if (longMode) text.Bytes.AddRange(new byte[] { 0x48, 0x83, 0xEC, 0x08 });          // sub rsp, 8
        foreach (string call in calls)
        {
            text.Bytes.Add(0xE8);                                                            // call rel32
            text.Relocs.Add(new Relocation(text.Bytes.Count, call, -4, RelocKind.Rel32));
            text.Bytes.AddRange(new byte[4]);
        }
        if (longMode) text.Bytes.AddRange(new byte[] { 0x48, 0x83, 0xC4, 0x08 });          // add rsp, 8
        text.Bytes.Add(0xC3);                                                                // ret
        stub.Sections.Add(text);
        stub.Symbols.Add(new Symbol { Name = name, Section = text, Offset = 0, Size = text.Bytes.Count, IsFunction = true });
        return stub;
    }
}
