#nullable enable
using System.Buffers.Binary;
using Corsac.Lang.Ir;

namespace Corsac.Lang.Elf;

/// <summary>
/// The dynamic half of the linker: shared objects out, and executables
/// that name a shared object and let the system loader finish the link.
///
/// The image of a shared object, which is the executable's layout with the
/// loader's tables in the read-only class (Linker.AssignAddresses: each class
/// begins a page of the file and of memory):
///
///   0x0000  ELF header, program headers                \
///           .interp (executables only)                 |  PT_LOAD R
///           .hash, .dynsym, .dynstr, .rel.dyn, .rel.plt |
///           .rodata                                    /
///   next page  .plt, .text                             -  PT_LOAD R E
///   next page
///           .data.rel.ro, .data.rel.ro.imports         \  (PT_GNU_RELRO,
///           .got  (three reserved words, then a slot    |   to a page)
///                  per symbol reached indirectly)       |  PT_LOAD RW
///           .dynamic                                   |
///           the strings, numbers, .data, .bss          /
///
/// Two decisions are worth naming, because they are choices and not the
/// only possibility:
///
///   * **Binding is eager.** DT_BIND_NOW, and a PLT entry is one indirect
///     jump through its GOT slot rather than the usual push-and-jump pair
///     with a resolver stub. The loader fills every slot before the first
///     instruction runs, so the lazy path is dead code we do not emit.
///   * **Defined symbols bind to their own definition**, what GNU ld calls
///     -Bsymbolic: a call inside the library to a function the library
///     exports is a direct call, and a GOT slot for a name this object
///     defines is filled at link time. Interposing on a COR-C# library's
///     internals is not a thing we want to support, and the alternative
///     costs an indirection on every call between two library functions.
/// </summary>
public static partial class Linker
{
    /// <summary>The first three GOT words the ABI reserves: _DYNAMIC, and two for a lazy resolver we do not use.</summary>
    private const int ReservedGotWords = 3;

    /// <summary>One indirect jump and two no-ops: the PLT entry an eagerly bound object needs.</summary>
    private const int PltEntrySize = 8;

    /// <summary>
    /// Link a shared object. Undefined symbols are left for the loader, so
    /// a library may call back into its consumer; everything the objects
    /// define and export appears in .dynsym.
    /// </summary>
    public static byte[] LinkShared(IEnumerable<(string Name, ObjectFile Object)> objects, string soname, IEnumerable<string>? needed = null, string? runPath = null, ulong loadAddress = 0, IEnumerable<string>? libraries = null, bool? longMode = null, byte[]? contract = null)
    {
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(soname);
        List<(string Name, ObjectFile Object)> inputs = objects.ToList();
        // ITS EXPORTS ITS PUBLIC SURFACE, as its units say (PublicApi), and no
        // caller's to widen.
        Dyn dyn = new() { Shared = true, Soname = soname, Withheld = PublicApi.Withheld(inputs.Select(i => i.Object)), Contract = contract };
        if (needed is not null)
        {
            // A LIBRARY NEEDS ITS OWN RUNPATH. DT_RUNPATH is used for the
            // direct dependencies of the object that carries it and for
            // nothing further -- unlike the DT_RPATH it replaced -- so an
            // executable's runpath does not help the loader find what one of
            // ITS libraries names. Every image says where its own were found.
            HashSet<string> where = new(StringComparer.Ordinal);
            foreach (string lib in needed)
            {
                dyn.Needed.Add(SoName(lib));
                string? dir = Path.GetDirectoryName(Path.GetFullPath(lib));
                if (!string.IsNullOrEmpty(dir))
                {
                    where.Add(dir);
                }
            }
            dyn.RunPath = runPath ?? (where.Count == 0 ? null : string.Join(':', where));
        }
        // A shared object is ET_DYN and loads wherever the kernel puts it,
        // so every address in it is an offset from zero -- unless it was
        // given a PREFERRED address. Then its addresses are laid out from
        // there, and a loader that finds that range free maps it with no
        // bias at all: nothing to relocate, and its pages stay the file
        // cache's, shared by every process. A loader that cannot relocates
        // it as before, by the difference. What Windows does with a base
        // address and prelink did on Linux.
        dyn.Libraries.AddRange(libraries ?? needed ?? Array.Empty<string>());
        InsideOrItself(inputs.Select(i => i.Object), ExportedBy(dyn.Libraries));
        return LinkDynamic(inputs, dyn, null, loadAddress, longMode);
    }

    /// <summary>
    /// Link a dynamically linked executable: the objects, plus the shared
    /// libraries whose names go in DT_NEEDED and whose symbols the loader
    /// supplies. The executable's own code stays non-PIC.
    /// </summary>
    public static byte[] Link(IEnumerable<(string Name, ObjectFile Object)> objects, string entrySymbol, IEnumerable<string> sharedLibs, string? runPath = null, ulong loadAddress = DefaultLoadAddress, ProgramInfo? program = null, IEnumerable<string>? libraries = null, bool? longMode = null, byte[]? contract = null)
    {
        _program = program;
        ArgumentNullException.ThrowIfNull(sharedLibs);
        ArgumentNullException.ThrowIfNull(entrySymbol);
        Dyn dyn = new() { Shared = false, Interpreter = Elf.DefaultInterpreter, Contract = contract };
        HashSet<string> runPaths = new(StringComparer.Ordinal);
        foreach (string lib in sharedLibs)
        {
            dyn.Needed.Add(SoName(lib));
            string? dir = Path.GetDirectoryName(Path.GetFullPath(lib));
            if (!string.IsNullOrEmpty(dir))
            {
                runPaths.Add(dir);
            }
        }
        // The libraries are in a build directory, not on the loader's search
        // path, and a program that will not run without LD_LIBRARY_PATH set
        // by hand is not a program anyone can use.
        dyn.RunPath = runPath ?? (runPaths.Count == 0 ? null : string.Join(':', runPaths));
        dyn.Libraries.AddRange(libraries ?? sharedLibs);
        List<(string Name, ObjectFile Object)> inputs = objects.ToList();
        InsideOrItself(inputs.Select(i => i.Object), ExportedBy(dyn.Libraries));
        return LinkDynamic(inputs, dyn, entrySymbol, loadAddress, longMode);
    }

    /// <summary>
    /// What a library calls itself: its DT_SONAME if it has one, else the
    /// file's name, which is what the loader will look for.
    /// </summary>
    private static string SoName(string path)
    {
        try
        {
            string? name = ElfReader.SoNameOf(File.ReadAllBytes(path));
            if (name is not null)
            {
                return name;
            }
        }
        catch (IOException)
        {
            // Not readable here is not fatal: the name on disk is still the
            // name the loader will be given, and it may exist by then.
        }
        catch (ElfFormatException)
        {
        }
        return Path.GetFileName(path);
    }

    private static byte[] LinkDynamic(IEnumerable<(string Name, ObjectFile Object)> objects, Dyn dyn, string? entrySymbol, ulong loadAddress, bool? longMode)
    {
        // THE LIBRARIES AGREE WITH THE OBJECTS (LibraryContract): their
        // layout and slot encoding; and a shared image exports its own.
        List<(string Name, ObjectFile Object)> given = objects.ToList();
        // An explicit contract (taken before the units' were stripped) is the
        // units'; one the units still carry must say the same.
        byte[]? carried = LibraryContract.Of(given);
        if (dyn.Contract is not null && carried is not null && !carried.AsSpan().SequenceEqual(dyn.Contract))
            throw new LinkException(new[] { "the contract handed to the link is not the one its objects carry" });
        byte[]? contract = dyn.Contract ?? carried;
        if (dyn.Libraries.Count > 0) LibraryContract.Agree(contract, given, dyn.Libraries, pe: false);
        if (dyn.Shared && !dyn.Module && LibraryContract.Carrier(contract) is { } carrier) given.Add(carrier);
        objects = given;
        List<Input> inputs = new();
        foreach ((string name, ObjectFile o) in objects)
        {
            inputs.Add(new Input(name, o));
        }
        if (inputs.Count == 0)
        {
            throw new LinkException(new[] { "nothing to link" });
        }

        // AN x86-64 IMAGE: the ELF64 tables, the x86-64 loader's name and
        // relocation types, and an executable laid out where ld puts one.
        bool isLongMode = longMode ?? inputs.Any(input => TargetContract.IsLongMode(input.Object));
        if (isLongMode)
        {
            dyn.UseLongMode();
            if (!dyn.Shared && loadAddress == DefaultLoadAddress)
            {
                loadAddress = Elf.DefaultLoadAddress64;
            }
        }
        List<string> errors = new();
        foreach (string soname in NativeNeeded(inputs, isLongMode, errors))
        {
            if (!dyn.Needed.Contains(soname))
            {
                dyn.Needed.Add(soname);
            }
        }
        if (dyn.Shared && Initializers(inputs, isLongMode) is ObjectFile initializers)
        {
            inputs.Add(new Input("the initialisers", initializers));
            dyn.InitName = ModuleInitName;
        }
        else if (!dyn.Shared && ProgramInitializers(inputs, isLongMode) is ObjectFile programInit) inputs.Add(new Input("the program's initialisers", programInit));
        Layout layout = new(loadAddress) { Dyn = dyn, LongMode = isLongMode };
        TargetContract.Validate(inputs.Select(input => (input.Name, input.Object)));
        RefuseWindowsObjects(inputs.Select(input => (input.Name, input.Object)));
        ManagedLayoutContract.Validate(inputs.Select(input => (input.Name, input.Object)));
        Corsac.Lang.Lto.DefinitionCoalescer.Run(inputs.Select(input => (input.Name, input.Object)).ToArray());
        // The copies chosen, each object's descriptors packed (DescriptorPacker).
        Corsac.Lang.Lto.DescriptorPacker.Run(inputs.Select(input => input.Object));
        // THE STATICS THE LINK LAID DOWN MADE (Preinit): every candidate's
        // storage and flag, defined by no unit. After the units' copies are
        // coalesced, as a program's link does: laying them down renames a
        // unit's own definition of what it defines again, and a copy two
        // units certified alike was then nowhere the coalescer looked for it
        // -- every shared library's link failed on EmptyArray<T>'s flag
        // ("Coalescing definition integrity mismatch").
        if (Corsac.Lang.Lto.Preinit.Lay(inputs.Select(i => i.Object), isLongMode) is ObjectFile preinitialised) inputs.Add(new Input("the statics laid down", preinitialised));
        AddManagedMetadata(inputs, layout, errors);
        layout.RelroInputs = RelocatedReadOnly(inputs, dyn);
        Merge(inputs, layout, errors);
        Resolve(inputs, layout, errors);
        ResolveManagedMetadata(layout, errors);
        // Before the scan, because the scan decides what the LOADER has to
        // find and these are names this link defines itself -- even though
        // what they are worth is not known until the sections have addresses.
        ReserveLinkerSymbols(layout);
        foreach (string name in DynamicSymbols)
        {
            if (layout.Globals.TryAdd(name, new Definition("the linker", null, 0, null)))
            {
                layout.GlobalOrder.Add(name);
                layout.NotExported.Add(name);
            }
        }
        ScanDynamic(inputs, layout, dyn, errors);
        // NO LOAD-TIME WRITE INTO TEXT, but for a binder that writes it while
        // it is writable and not yet executable, then maps it executable
        // (--relocated-text), as FreeBSD's rtld relocates text since its
        // commit 613a08cf (review D27953) and Linux writes module text
        // (execmem_alloc_rw). A loader that relocates text by making it
        // writable AND executable (glibc's DT_TEXTREL) is never asked: LLD's
        // -z text, Android since API 23 and Fedora's binutils (Red Hat bug
        // 2428281) refuse the same. The code generator never asks it of its
        // own code.
        if (dyn.TextRel && !dyn.DirectCalls)
            errors.Add($"{dyn.TextRelFirst} needs its address written into text when the image is loaded (a text relocation), which no page may take while executable: compile that object position-independent (or, for a kernel module whose binder writes its text before mapping it executable, link it --relocated-text)");
        if (errors.Count != 0)
        {
            throw new LinkException(errors);
        }
        OrderForGnuHash(dyn);
        Prebind(dyn);
        Arrange(layout, dyn);
        Place(layout, AssignAddresses);
        // A BASE THE IMAGE CAN HAVE: any for x86-64, the image below four
        // gigabytes for i386. Narrowed to 32 bits on the way here, an x86-64
        // shared object asked for above them stopped the link with an
        // OverflowException.
        BelowFourGigabytes(layout);
        DefineLinkerSymbols(layout);
        DefineDynamicSymbols(layout, dyn);
        Relocate(inputs, layout, errors);
        FillDynamic(layout, dyn, errors);

        ulong entry = 0;
        if (entrySymbol is not null)
        {
            if (!layout.Globals.TryGetValue(entrySymbol, out Definition e))
            {
                errors.Add($"entry symbol '{entrySymbol}' is not defined by any object");
            }
            else
            {
                entry = e.Address;
            }
        }
        if (errors.Count != 0)
        {
            throw new LinkException(errors);
        }
        return (layout.LongMode
            ? Emit64(inputs, layout, entry, dyn.Shared ? Elf.TypeDyn : Elf.TypeExec)
            : Emit(inputs, layout, checked((uint)entry), dyn.Shared ? Elf.TypeDyn : Elf.TypeExec)).ToArray();
    }

    // ---- the state a dynamic link carries -------------------------------

    private sealed class Dyn
    {
        public bool Shared { get; init; }
        /// <summary>
        /// THE RELOCATIONS ON PAGES OF THEIR OWN (a kernel module): .rel.dyn
        /// starts a page and .rodata, after .rel.plt, the page after their
        /// end, all in the read-only class, so that
        /// the binder, done with them, gives those pages back -- read once,
        /// at load, they were the largest part of a resident module after
        /// its code (the GUI module's 0.9 MB, the NT module's 1.5 MB).
        /// </summary>
        public bool PageRelocations { get; init; }
        /// <summary>
        /// A kernel module (Linker.LinkModule): it agrees with its kernel by
        /// the kernel's exports (AgreeWithKernel) and exports no contract of
        /// its own -- the kernel binds modules by their exported names.
        /// </summary>
        public bool Module { get; init; }
        /// <summary>The objects' native ABI contract where the caller took it before stripping the units' (ObjectLinkCommand); else read from them.</summary>
        public byte[]? Contract { get; init; }
        public string? Soname { get; init; }

        /// <summary>
        /// WHAT THE IMAGE'S UNITS WITHHOLD (PublicApi.Withheld, read from the
        /// units themselves): what C# lets no other assembly name -- internal,
        /// private -- defined here and never in .dynsym, as a kernel's table
        /// leaves it out. A shared library's exports are its public surface,
        /// as a kernel's are, and nothing asks for more.
        /// </summary>
        public IReadOnlySet<string> Withheld { get; init; } = EmptyNames;

        /// <summary>
        /// What DT_INIT names: the compiler's __corsac_init, or for a module
        /// with initialisers of its own the function its link makes to call
        /// that and then them (LinkModule).
        /// </summary>
        public string InitName { get; set; } = Elf.SharedInitName;
        public string? Interpreter { get; set; }

        /// <summary>
        /// ELF64 for x86-64: eight-byte GOT slots and addresses, RELA
        /// relocations (24 bytes, the addend in the entry), 24-byte symbols
        /// and 16-byte dynamic entries. The hash table keeps 4-byte words.
        /// </summary>
        public bool LongMode { get; private set; }
        public int Word => LongMode ? 8 : 4;
        public int RelocationSize => LongMode ? Elf64Object.RelaSize : Elf.RelSize;
        public int SymbolSize => LongMode ? Elf.Symbol64Size : Elf.SymbolSize;
        public int DynamicEntrySize => LongMode ? 16 : 8;

        public void UseLongMode()
        {
            LongMode = true;
            if (Interpreter is not null) Interpreter = Elf.DefaultInterpreter64;
            DynSym.Align = 8; DynSym.EntSize = (uint)Elf.Symbol64Size;
            RelDyn.Name = ".rela.dyn"; RelDyn.Align = 8; RelDyn.EntSize = (uint)Elf64Object.RelaSize; RelDyn.TypeOverride = Elf.ShtRela;
            RelPlt.Name = ".rela.plt"; RelPlt.Align = 8; RelPlt.EntSize = (uint)Elf64Object.RelaSize; RelPlt.TypeOverride = Elf.ShtRela;
            Plt.Align = 16;
            Got.Align = 8; Got.EntSize = 8;
            Dynamic.Align = 8; Dynamic.EntSize = 16;
        }
        public string? RunPath { get; set; }
        public List<string> Needed { get; } = new();

        public OutputSection Interp { get; } = new(".interp", SectionKind.ReadOnlyData) { Align = 1 };
        public OutputSection Hash { get; } = new(".hash", SectionKind.ReadOnlyData) { Align = 4, EntSize = 4, TypeOverride = Elf.ShtHash, LinkTo = ".dynsym" };
        /// <summary>
        /// A SHARED IMAGE'S EXPORTS FOUND AS A KERNEL'S ARE (SymbolHashes): the
        /// GNU hash over them, and beside each its name's 64-bit hash and its
        /// value (DT_CORSAC_NAMES64), through which a loader binds a name
        /// reading neither a symbol nor a string -- a module's to the modules
        /// that import from it, a library's to its programs.
        /// </summary>
        public OutputSection GnuHash { get; } = new(".gnu.hash", SectionKind.ReadOnlyData) { Align = 8, TypeOverride = Elf.ShtGnuHash, LinkTo = ".dynsym" };
        public OutputSection Names64 { get; } = new(".corsac.names64", SectionKind.ReadOnlyData) { Align = 8 };
        public OutputSection DynSym { get; } = new(".dynsym", SectionKind.ReadOnlyData) { Align = 4, EntSize = (uint)Elf.SymbolSize, TypeOverride = Elf.ShtDynSym, LinkTo = ".dynstr" };
        public OutputSection DynStr { get; } = new(".dynstr", SectionKind.ReadOnlyData) { Align = 1, TypeOverride = Elf.ShtStrTab };
        public OutputSection RelDyn { get; } = new(".rel.dyn", SectionKind.ReadOnlyData) { Align = 4, EntSize = (uint)Elf.RelSize, TypeOverride = Elf.ShtRel, LinkTo = ".dynsym" };
        public OutputSection RelPlt { get; } = new(".rel.plt", SectionKind.ReadOnlyData) { Align = 4, EntSize = (uint)Elf.RelSize, TypeOverride = Elf.ShtRel, LinkTo = ".dynsym" };
        public OutputSection Plt { get; } = new(".plt", SectionKind.Code) { Align = 4 };
        public OutputSection Got { get; } = new(".got", SectionKind.Data) { Align = 4, EntSize = 4 };
        public OutputSection Dynamic { get; } = new(".dynamic", SectionKind.Data) { Align = 4, EntSize = 8, TypeOverride = Elf.ShtDynamic, LinkTo = ".dynstr" };

        /// <summary>Dynamic symbols in table order; index 0 is the null entry.</summary>
        public List<DynSymbol> Symbols { get; } = new() { new DynSymbol("", null) };
        public Dictionary<string, int> SymbolIndex { get; } = new(StringComparer.Ordinal);

        /// <summary>A shared image's first export in .dynsym: its imports before, its exports from here in the GNU hash's order (OrderForGnuHash).</summary>
        public int FirstExport { get; set; } = 1;

        /// <summary>Symbols with a GOT slot, in slot order after the reserved words.</summary>
        public List<string> GotOrder { get; } = new();
        public Dictionary<string, int> GotSlot { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// What each slot's symbol resolved to HERE, or absent when only the
        /// loader can say. Kept from the scan rather than looked up again
        /// when the slots are filled, because a name may be LOCAL to one of
        /// the objects -- the frame table, a jump table -- and a local
        /// definition is in no global table to find it in.
        /// </summary>
        public Dictionary<string, Definition> GotDefinition { get; } = new(StringComparer.Ordinal);

        /// <summary>Symbols with a PLT entry, in entry order.</summary>
        public List<string> PltOrder { get; } = new();
        public Dictionary<string, int> PltEntry { get; } = new(StringComparer.Ordinal);

        /// <summary>Relocations the loader performs, recorded before their addresses are known.</summary>
        public List<DynReloc> Relocations { get; } = new();

        /// <summary>Set when a relocation lands in a section the loader will have to make writable.</summary>
        public bool TextRel { get; set; }
        /// <summary>The first such relocation, said when the link refuses it (LinkDynamic).</summary>
        public string? TextRelFirst { get; set; }
        /// <summary>
        /// A call to a name this image does not define goes straight to it, a
        /// PC-relative word the loader fixes (R_386_PC32 in the text; on
        /// x86-64 R_X86_64_PC32, for a datum `[rip + name]` too), not
        /// through a PLT entry or a GOT slot: a module linked
        /// --relocated-text, whose binder writes its text (Linker.LinkModule),
        /// and its metadata's references to the kernel in .data.rel.ro
        /// (ScanMetaRef). (An i386 shared object's -- a plain module's among
        /// them -- metadata naming another image's function is such a PC32
        /// without it: LoaderWritesMeta.)
        /// </summary>
        public bool DirectCalls { get; set; }

        /// <summary>Every shared library on the command line, by path: the closure prebinding resolves against.</summary>
        public List<string> Libraries { get; } = new();

        /// <summary>Imported names resolved at link time to an address in a library at its preferred place.</summary>
        public Dictionary<string, uint> Prebound { get; } = new(StringComparer.Ordinal);

        /// <summary>The checksum of this image's exports, and, when every import was prebound, the sum of the closure's.</summary>
        public uint Checksum { get; set; }
        public uint? PreboundChecksum { get; set; }

        public bool Imports(string name) => SymbolIndex.TryGetValue(name, out int i) && Symbols[i].Definition is null;
    }

    private static readonly IReadOnlySet<string> EmptyNames = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// A SHARED IMAGE'S .dynsym IN THE GNU HASH'S ORDER: its imports first,
    /// then its exports by bucket (SymbolHashes.GnuOrder), as a kernel's table
    /// lies; numbered so before any relocation takes a symbol's number.
    /// </summary>
    private static void OrderForGnuHash(Dyn dyn)
    {
        if (!dyn.Shared) return;
        List<DynSymbol> imports = dyn.Symbols.Skip(1).Where(s => s.Definition is null).ToList();
        List<DynSymbol> exports = dyn.Symbols.Skip(1).Where(s => s.Definition is not null).ToList();
        int[] order = SymbolHashes.GnuOrder(exports.Select(s => s.Name).ToList());
        dyn.Symbols.RemoveRange(1, dyn.Symbols.Count - 1);
        dyn.Symbols.AddRange(imports);
        dyn.Symbols.AddRange(order.Select(i => exports[i]));
        dyn.SymbolIndex.Clear();
        for (int i = 1; i < dyn.Symbols.Count; i++) dyn.SymbolIndex[dyn.Symbols[i].Name] = i;
        dyn.FirstExport = 1 + imports.Count;
    }

    /// <summary>A name an image defines for itself alone (ScanDynamic).</summary>
    private static bool OwnAndUnbound(string name)
        => name.StartsWith("str_", StringComparison.Ordinal) || name.StartsWith("__corsac_unit", StringComparison.Ordinal)
        || name.StartsWith("__corsac_frame", StringComparison.Ordinal) || name.StartsWith("__corsac_stackmaps", StringComparison.Ordinal);

    /// <summary>A symbol in .dynsym: exported when it has a definition, imported when it does not.</summary>
    private sealed record DynSymbol(string Name, Definition? Definition)
    {
        public Symbol? Symbol => Definition?.Symbol;
    }

    /// <summary>
    /// A relocation for the loader. The place is a section and an offset
    /// rather than an address because these are decided before addresses
    /// are, and the GOT ones name a slot rather than a place at all.
    /// </summary>
    /// <remarks>
    /// Addend: a long-mode PC-relative one's (R_X86_64_PC32 in relocated
    /// text), whose place is four bytes and left zero, so the RELA entry
    /// takes its addend from here rather than from the place, as every other
    /// kind's does. Metadata: a metadata word the loader writes
    /// (ScanMetaRef), which Linker.LinkModule's check accepts in any module.
    /// </remarks>
    private sealed record DynReloc(OutputSection Section, uint Offset, string Symbol, RelocKind Kind, bool InPlt, long Addend = 0, bool Metadata = false);

    // ---- what needs a GOT slot, a PLT entry, or the loader's help -------

    private static void ScanDynamic(List<Input> inputs, Layout layout, Dyn dyn, List<string> errors)
    {
        // Everything defined and global is exported from a library; an
        // executable exports nothing, so the loader only has to find what it
        // imports.
        if (dyn.Shared)
        {
            foreach (string name in layout.GlobalOrder)
            {
                // NOR WHAT IS THIS IMAGE'S OWN AND NOTHING BINDS TO: a literal
                // named by its text, coalesced across this link's units
                // (Lowering.SharedLiterals), and the units' frame and
                // stack-map tables. In a kernel module, resident for good,
                // each was a name in .dynstr and an entry in .dynsym and
                // .hash for nothing. (Its initialisers stay: DT_INIT names
                // one.)
                if (layout.NotExported.Contains(name) || OwnAndUnbound(name) || dyn.Withheld.Contains(name))
                {
                    continue;
                }
                AddDynSymbol(dyn, name, layout.Globals[name]);
            }
        }

        // A CALL THROUGH THE GOT TO WHAT THIS LINK DEFINES IS A DIRECT CALL:
        // a unit compiled on its own calls another unit's function through
        // its GOT slot (`call [got + f@GOT]`, Pic), not knowing the two end
        // in one image; here they do, and the six bytes are `nop ; call f`
        // -- a direct call the K6 decodes short where the indirect one is
        // vector decoded (AMD 21924), and no GOT slot. 94,547 of them over a
        // kernel's userland libraries and programs. A jump through the slot
        // (a tail call) likewise; a load of the slot (a function's address
        // taken) is left as it is.
        if (!dyn.LongMode)
        {
            foreach (Input input in inputs)
                foreach (Placed p in input.Placed)
                {
                    var relocs = p.Section.Relocs;
                    for (int j = 0; j < relocs.Count; j++)
                    {
                        Relocation r = relocs[j];
                        if (r.Kind != RelocKind.Got32 || r.Offset < 2 || Lookup(input, layout, r.Symbol) is null) continue;
                        // THE PLACED COPY, which the link relocates and writes:
                        // the section's own bytes may be handed over already.
                        byte op = p.Bytes[r.Offset - 2], modrm = p.Bytes[r.Offset - 1];
                        int reg = (modrm >> 3) & 7;
                        if (op != 0xFF || modrm >> 6 != 2 || (modrm & 7) == 4 || reg is not (2 or 4)) continue;
                        byte call = (byte)(reg == 2 ? 0xE8 : 0xE9);
                        p.Bytes[r.Offset - 2] = 0x90;
                        p.Bytes[r.Offset - 1] = call;
                        // The section's own list is what the link relocates
                        // by, and it changes: the section's own bytes, when
                        // the placed ones are a copy (no ReleaseSections),
                        // change with it, so the object stays one whole.
                        if (p.Section.HandedOver is null)
                        {
                            p.Section.Bytes[r.Offset - 2] = 0x90;
                            p.Section.Bytes[r.Offset - 1] = call;
                        }
                        relocs[j] = new Relocation(r.Offset, r.Symbol, r.Addend - 4, RelocKind.Rel32);
                    }
                }
        }

        foreach (Input input in inputs)
        {
            foreach (Placed p in input.Placed)
            {
                foreach (Relocation r in p.Section.Relocs)
                {
                    Definition? d = Lookup(input, layout, r.Symbol);
                    if (d is null)
                    {
                        // Unresolved here means the loader must resolve it.
                        AddDynSymbol(dyn, r.Symbol, null);
                    }
                    string where = $"{input.Name} ({p.Section.Name}+0x{r.Offset:x})";
                    if (r.Kind == RelocKind.MetaRef)
                    {
                        ScanMetaRef(dyn, p, r, d, where, errors);
                        continue;
                    }
                    if (dyn.LongMode)
                    {
                        ScanLongMode(dyn, p, r, d, where, errors);
                        continue;
                    }
                    switch (r.Kind)
                    {
                        case RelocKind.Abs32:
                            // Undefined, the loader binds the name; defined in
                            // a shared object, the address is right for a load
                            // at zero and wrong everywhere else, so the loader
                            // adds the base (NeedsLoaderWrite).
                            if (NeedsLoaderWrite(dyn, r.Kind, d is not null))
                            {
                                NeedDynReloc(dyn, p, r, d is null ? RelocKind.Abs32 : RelocKind.Relative, where);
                            }
                            break;
                        case RelocKind.Rel32:
                        case RelocKind.Plt32:
                            if (NeedsLoaderWrite(dyn, r.Kind, d is not null))
                            {
                                NeedDynReloc(dyn, p, r, RelocKind.Rel32, where);
                            }
                            else if (d is null)
                            {
                                NeedPlt(dyn, r.Symbol);
                            }
                            break;
                        case RelocKind.Got32:
                            NeedGot(dyn, r.Symbol, d);
                            break;
                        case RelocKind.GotAddr:
                            // A SLOT'S ABSOLUTE ADDRESS is an executable's: a
                            // shared object moves, and the word in its text
                            // would be wrong anywhere but at 0.
                            if (dyn.Shared)
                            {
                                errors.Add($"'{r.Symbol}' is reached from {where} by its GOT slot's absolute address, as an executable's object is: compile it --pic to link it into a shared object");
                                break;
                            }
                            NeedGot(dyn, r.Symbol, d);
                            break;
                        case RelocKind.GotOff:
                            if (d is null)
                            {
                                errors.Add($"'{r.Symbol}' is reached from {where} as if this object defined it, and it does not");
                            }
                            break;
                        case RelocKind.GotPc:
                            break;
                        default:
                            errors.Add($"{r.Kind} relocation against '{r.Symbol}' from {where} is not one this linker produces");
                            break;
                    }
                }
            }
        }
    }

    /// <summary>
    /// A METADATA REFERENCE (RelocKind.MetaRef), both targets. A name this
    /// link defines is a constant distance, the loader's business never. One
    /// it does not: an identity field reaches it through its GOT slot (the
    /// reference then says so, bit 0), a code field through its PLT entry,
    /// and a same-image field is the compiler's mistake. An image whose
    /// binder writes its words where they lie (DirectCalls: a kernel
    /// module, its kernel within the module window) has neither GOT nor PLT
    /// for the kernel: the binder writes the distance, a PC-relative word
    /// whose addend is the word's distance past its anchor, so every field
    /// to the kernel is direct.
    /// </summary>
    private static void ScanMetaRef(Dyn dyn, Placed p, Relocation r, Definition? d, string where, List<string> errors)
    {
        if (d is not null) return;
        int pending = p.Bytes.ReadInt32(r.Offset);
        if ((pending & 3) == 3)
        {
            errors.Add($"a metadata word of no field kind at {where}");
            return;
        }
        if (LoaderWritesMeta(dyn, pending))
        {
            // RELA: the entry's addend is the target's offset plus the word's
            // distance; REL keeps the same sum in the word (DynamicValue).
            NeedDynReloc(dyn, p, r, RelocKind.Rel32, where, r.Addend + DescriptorLayout.DistanceOf(pending), metadata: true);
            return;
        }
        if (r.Addend != 0)
        {
            errors.Add($"'{r.Symbol}'+{r.Addend} is named from {where}: an imported name is reached through its slot or stub, which holds the name alone");
            return;
        }
        switch (DescriptorLayout.KindOf(pending))
        {
            case DescriptorLayout.FieldKind.Identity:
                NeedGot(dyn, r.Symbol, null);
                break;
            case DescriptorLayout.FieldKind.Code:
                NeedPlt(dyn, r.Symbol);
                break;
            default:
                errors.Add($"'{r.Symbol}' is named from {where}, a metadata field whose target is always its own image's, and this link does not define it");
                break;
        }
    }

    /// <summary>
    /// WHETHER THE LOADER WRITES A METADATA WORD NAMING ANOTHER IMAGE: every
    /// kind in an image whose binder writes its words where they lie
    /// (DirectCalls: a module, its kernel in reach); and a function named
    /// from an i386 shared object's metadata, whose PLT entry jumps through
    /// EBX (`jmp [ebx + slot]`) and so serves only a caller whose EBX is this
    /// object's GOT -- a vtable slot is called from any image -- while a
    /// PC-relative word, which i386 wraps, always reaches: R_386_PC32, the
    /// loader's (glibc's elf_machine_rel, the kernel's binder). Long mode's
    /// PLT entries are RIP-relative and serve every caller.
    /// </summary>
    private static bool LoaderWritesMeta(Dyn dyn, int pending)
        => dyn.DirectCalls || !dyn.LongMode && dyn.Shared && (pending & 3) == (int)DescriptorLayout.FieldKind.Code;

    /// <summary>
    /// The x86-64 cases. Code reaches everything RIP-relative, so a place in
    /// the text is never the loader's business: what this link defines is a
    /// PC-relative displacement whichever address the image loads at, what
    /// it does not is reached through a GOT slot (GOTPCREL) or a PLT entry,
    /// and only addresses held in DATA need the loader.
    /// </summary>
    private static void ScanLongMode(Dyn dyn, Placed p, Relocation r, Definition? d, string where, List<string> errors)
    {
        switch (r.Kind)
        {
            case RelocKind.Abs64:
                if (NeedsLoaderWrite(dyn, r.Kind, d is not null))
                {
                    NeedDynReloc(dyn, p, r, d is null ? RelocKind.Abs64 : RelocKind.Relative, where);
                }
                break;
            case RelocKind.Abs32:
            case RelocKind.Abs32S:
                // A 32-bit absolute address: sound in an executable, which
                // loads where it was linked, and nowhere else.
                if (d is null || dyn.Shared)
                {
                    errors.Add($"'{r.Symbol}' is reached by a 32-bit absolute address from {where}, which a {(dyn.Shared ? "shared object" : "program")} cannot relocate");
                }
                break;
            // RELOCATED TEXT (DirectCalls: a kernel module linked
            // --relocated-text): a call or a datum of the kernel's is reached
            // where it is, an R_X86_64_PC32 the binder fixes in the text --
            // never PLT32, there being no PLT. The link holds each such name
            // to an address in the kernel's image (Linker.LinkModule); that
            // the module lands within 2 GB of it is the binder's to check,
            // its kernel choosing the window (corsac86's is, as Linux's).
            case RelocKind.Rel32:
            case RelocKind.Plt32:
                if (NeedsLoaderWrite(dyn, r.Kind, d is not null))
                {
                    NeedDynReloc(dyn, p, r, RelocKind.Rel32, where, r.Addend);
                }
                else if (d is null && r.Kind == RelocKind.Plt32)
                {
                    NeedPlt(dyn, r.Symbol);
                }
                else if (d is null)
                {
                    errors.Add($"'{r.Symbol}' is reached PC-relative from {where}, but a shared object defines it: it needs its GOT slot");
                }
                break;
            case RelocKind.GotPcRel:
                // Defined here after all: the load becomes a lea of the
                // symbol itself (Relocate), and no slot is made.
                if (d is null || !RelaxableGotLoad(p, r))
                {
                    NeedGot(dyn, r.Symbol, d);
                }
                break;
            default:
                errors.Add($"{r.Kind} relocation against '{r.Symbol}' from {where} is not one this linker produces for x86-64");
                break;
        }
    }

    /// <summary>`mov r64, [rip + disp32]`: REX.W, 8B, ModRM with mod 00 and r/m 101 -- the form a GOT load relaxes from.</summary>
    private static bool RelaxableGotLoad(Placed p, Relocation r)
    {
        return r.Offset >= 3 && r.Addend == -4
            && p.Bytes[r.Offset - 2] == 0x8B
            && (p.Bytes[r.Offset - 1] & 0xC7) == 0x05
            && (p.Bytes[r.Offset - 3] & 0xF8) == 0x48;
    }

    /// <summary>
    /// BINDING AT LINK TIME WHAT THE LOADER WOULD BIND AT EVERY EXEC. Every
    /// library this image needs, and every library those need, is read;
    /// when all of them were laid out at preferred addresses, each import
    /// is looked up in that closure in the loader's own order -- the
    /// needed list, breadth first -- and its address remembered, to be
    /// written into the GOT slot the loader would otherwise fill. The sum
    /// of the closure's checksums goes into the image, so a loader can tell
    /// that the libraries it mapped are the ones this was bound against
    /// and skip the binding; a different library, or one it had to put
    /// elsewhere, and it binds as it always did. Prelink did this for a
    /// whole Linux system; Windows does it for every DLL.
    /// </summary>
    private static void Prebind(Dyn dyn)
    {
        if (dyn.Libraries.Count == 0) return;
        Dictionary<string, ElfReader.SharedImageInfo> byName = new(StringComparer.Ordinal);
        foreach (string path in dyn.Libraries)
        {
            ElfReader.SharedImageInfo info;
            try { info = ElfReader.ReadSharedImage(File.ReadAllBytes(path)); }
            catch (IOException) { return; }
            catch (ElfFormatException) { return; }
            byName.TryAdd(info.Soname ?? Path.GetFileName(path), info);
            byName.TryAdd(Path.GetFileName(path), info);
        }
        List<ElfReader.SharedImageInfo> closure = new();
        HashSet<string> seen = new(StringComparer.Ordinal);
        Queue<string> pending = new(dyn.Needed);
        while (pending.Count > 0)
        {
            string name = pending.Dequeue();
            if (!seen.Add(name)) continue;
            if (!byName.TryGetValue(name, out ElfReader.SharedImageInfo? info)) return;      // a library not given: nothing is certain
            if (info.LowAddress == 0 || info.Checksum == 0) return;                          // not laid out at a preferred address
            closure.Add(info);
            foreach (string next in info.Needed) pending.Enqueue(next);
        }
        uint sum = 0;
        foreach (ElfReader.SharedImageInfo info in closure) sum = unchecked(sum + info.Checksum);

        bool complete = true;
        foreach (DynSymbol s in dyn.Symbols)
        {
            if (s.Name.Length == 0 || s.Definition is not null) continue;
            uint address = 0;
            bool found = false;
            foreach (ElfReader.SharedImageInfo info in closure)
            {
                if (info.Exports.TryGetValue(s.Name, out address)) { found = true; break; }
            }
            if (found) dyn.Prebound[s.Name] = address; else complete = false;
        }
        if (complete && closure.Count > 0) dyn.PreboundChecksum = sum;
    }

    /// <summary>FNV-1a over an image's exported names and addresses: what DT_CORSAC_CHECKSUM holds.</summary>
    private static uint ExportChecksum(List<DynSymbol> symbols)
    {
        uint h = 2166136261;
        void Mix(byte b) { h = unchecked((h ^ b) * 16777619); }
        foreach (DynSymbol s in symbols)
        {
            if (s.Name.Length == 0 || s.Definition is null) continue;
            foreach (byte b in System.Text.Encoding.UTF8.GetBytes(s.Name)) Mix(b);
            uint a = unchecked((uint)s.Definition.Value.Address);
            Mix((byte)a); Mix((byte)(a >> 8)); Mix((byte)(a >> 16)); Mix((byte)(a >> 24));
        }
        return h == 0 ? 1u : h;
    }

    private static void AddDynSymbol(Dyn dyn, string name, Definition? definition)
    {
        if (name.Length == 0 || name == "_GLOBAL_OFFSET_TABLE_")
        {
            return;
        }
        if (dyn.SymbolIndex.ContainsKey(name))
        {
            return;
        }
        dyn.SymbolIndex[name] = dyn.Symbols.Count;
        dyn.Symbols.Add(new DynSymbol(name, definition));
    }

    private static void NeedGot(Dyn dyn, string name, Definition? d)
    {
        if (dyn.GotSlot.ContainsKey(name))
        {
            return;
        }
        dyn.GotSlot[name] = dyn.GotOrder.Count;
        dyn.GotOrder.Add(name);
        if (d is not null)
        {
            dyn.GotDefinition[name] = d.Value;
        }
        if (d is null)
        {
            // Filled by the loader from the symbol table.
            dyn.Relocations.Add(new DynReloc(dyn.Got, 0, name, RelocKind.GlobData, false));
        }
        else if (dyn.Shared)
        {
            // Bound here to this object's own definition; the loader only
            // has to add the base it chose.
            dyn.Relocations.Add(new DynReloc(dyn.Got, 0, name, RelocKind.Relative, false));
        }
    }

    private static void NeedPlt(Dyn dyn, string name)
    {
        if (dyn.PltEntry.ContainsKey(name))
        {
            return;
        }
        dyn.PltEntry[name] = dyn.PltOrder.Count;
        dyn.PltOrder.Add(name);
        // A PLT entry jumps through a GOT slot the loader fills, which is a
        // JUMP_SLOT relocation and not the GLOB_DAT a plain GOT slot gets.
        if (!dyn.GotSlot.ContainsKey(name))
        {
            dyn.GotSlot[name] = dyn.GotOrder.Count;
            dyn.GotOrder.Add(name);
        }
        dyn.Relocations.RemoveAll(x => x.Symbol == name && x.Section == dyn.Got && !x.InPlt);
        dyn.Relocations.Add(new DynReloc(dyn.Got, 0, name, RelocKind.JumpSlot, true));
    }

    /// <summary>
    /// READ-ONLY DATA THAT HOLDS A LOAD-TIME ADDRESS, by input section: each
    /// goes to .data.rel.ro (Layout.For), where the loader writes it and
    /// PT_GNU_RELRO seals it once bound, and never into the read-only class,
    /// which is mapped read-only and shared and is never written. GCC makes
    /// the same move at compile time under -fPIC, Go's linker by naming
    /// (Go commit 2c2cbb69, golang.org/issue/10914); done here, a foreign object built without it links with
    /// W^X kept, no DT_TEXTREL and no refusal. Asked as ScanDynamic asks it,
    /// before any section is placed: an absolute word (R_386_32, or
    /// R_X86_64_64 in long mode) whose name no input defines, or any such
    /// word in a shared object, which loads anywhere; and in relocated text's
    /// image (DirectCalls) a PC-relative word to a name it does not define.
    /// A name the linker itself defines (_end, _DYNAMIC) counts as no
    /// input's: that section moves too, harmlessly -- moving more than
    /// needed costs a shared page, moving less a refusal.
    /// </summary>
    private static HashSet<Section> RelocatedReadOnly(List<Input> inputs, Dyn dyn)
    {
        HashSet<string> global = new(StringComparer.Ordinal);
        foreach (Input input in inputs)
            foreach (Symbol sym in input.Object.Symbols)
                if (sym.IsDefined && sym.Global) global.Add(sym.Name);
        HashSet<Section> moved = new(ReferenceEqualityComparer.Instance);
        foreach (Input input in inputs)
        {
            // This input's own names, made only once one of its read-only
            // sections relocates anything: a kernel-sized link's objects
            // mostly have none.
            HashSet<string>? own = null;
            foreach (Section s in input.Object.Sections)
            {
                if (s.Kind != SectionKind.ReadOnlyData || s.Relocs.Count == 0) continue;
                if (own is null)
                {
                    own = new(StringComparer.Ordinal);
                    foreach (Symbol sym in input.Object.Symbols)
                        if (sym.IsDefined) own.Add(sym.Name);
                    foreach (Section named in input.Object.Sections) own.Add(named.Name);
                }
                foreach (Relocation r in s.Relocs)
                {
                    bool defined = own.Contains(r.Symbol) || global.Contains(r.Symbol);
                    if (NeedsLoaderWrite(dyn, r.Kind, defined) || r.Kind == RelocKind.MetaRef && !defined && LoaderWritesMeta(dyn, Pending(s, r)))
                    {
                        moved.Add(s);
                        break;
                    }
                }
            }
        }
        return moved;
    }

    /// <summary>
    /// WHETHER A RELOCATION OF THIS KIND IS THE LOADER'S TO WRITE: the one
    /// rule ScanDynamic (and ScanLongMode) applies to place it and
    /// RelocatedReadOnly applies beforehand to keep it out of the read-only
    /// class. An absolute word -- R_386_32, or R_X86_64_64 in long mode --
    /// whose name no input defines (the loader binds it) or any such word in
    /// a shared object (the loader adds the base); a PC-relative word to a
    /// name no input defines in an image whose binder writes its text
    /// (DirectCalls). A 32-bit absolute word in long mode is refused by the
    /// scan, not written.
    /// </summary>
    private static bool NeedsLoaderWrite(Dyn dyn, RelocKind kind, bool defined)
        => kind == (dyn.LongMode ? RelocKind.Abs64 : RelocKind.Abs32) ? !defined || dyn.Shared
         : kind is RelocKind.Rel32 or RelocKind.Plt32 && !defined && dyn.DirectCalls;

    /// <summary>A metadata word's pending distance and kind, read where the section is (its bytes, or its file).</summary>
    private static int Pending(Section s, Relocation r)
    {
        Span<byte> word = stackalloc byte[4];
        if (!s.ReadAt(r.Offset, word)) return 0;
        return System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(word);
    }

    private static void NeedDynReloc(Dyn dyn, Placed p, Relocation r, RelocKind kind, string where, long addend = 0, bool metadata = false)
    {
        // A LOAD-TIME WRITE INTO TEXT (DT_TEXTREL). Read-only data never
        // asks: what of it holds an address the loader writes was placed in
        // .data.rel.ro by Merge (RelocatedReadOnly), as GCC places it under
        // -fPIC. Text is refused by LinkDynamic but where its binder writes
        // it before it is executable (DirectCalls, --relocated-text).
        if (p.Output.Kind is SectionKind.Code or SectionKind.ReadOnlyData)
        {
            dyn.TextRel = true;
            dyn.TextRelFirst ??= $"'{r.Symbol}' at {where}";
        }
        dyn.Relocations.Add(new DynReloc(p.Output, checked(p.Offset + (uint)r.Offset), r.Symbol, kind, false, addend, metadata));
    }

    // ---- sizes, then addresses ------------------------------------------

    private static void Arrange(Layout layout, Dyn dyn)
    {
        int syms = dyn.Symbols.Count;
        StringTable str = new();
        foreach (DynSymbol s in dyn.Symbols)
        {
            str.Add(s.Name);
        }
        foreach (string n in dyn.Needed)
        {
            str.Add(n);
        }
        if (dyn.Soname is not null)
        {
            str.Add(dyn.Soname);
        }
        if (dyn.RunPath is not null)
        {
            str.Add(dyn.RunPath);
        }
        dyn.DynStr.Content = str.ToArray();
        dyn.DynStr.Size = (uint)dyn.DynStr.Content.Length;

        dyn.DynSym.Size = (uint)(syms * dyn.SymbolSize);
        int buckets = Math.Max(1, syms | 1);
        dyn.Hash.Size = (uint)((2 + buckets + syms) * 4);
        if (dyn.Shared)
        {
            int exports = syms - dyn.FirstExport;
            dyn.GnuHash.Size = (uint)SymbolHashes.GnuSize(exports, dyn.LongMode);
            dyn.Names64.Size = (uint)(16 * exports);
        }

        int plt = 0;
        int rel = 0;
        foreach (DynReloc r in dyn.Relocations)
        {
            if (r.InPlt)
            {
                plt++;
            }
            else
            {
                rel++;
            }
        }
        dyn.RelPlt.Size = (uint)(plt * dyn.RelocationSize);
        dyn.RelDyn.Size = (uint)(rel * dyn.RelocationSize);
        dyn.Plt.Size = (uint)(dyn.PltOrder.Count * PltEntrySize);
        dyn.Got.Size = (uint)((ReservedGotWords + dyn.GotOrder.Count) * dyn.Word);
        dyn.Dynamic.Size = (uint)(DynamicEntries(layout, dyn).Count * dyn.DynamicEntrySize);

        if (dyn.Interpreter is not null)
        {
            dyn.Interp.Content = System.Text.Encoding.ASCII.GetBytes(dyn.Interpreter + "\0");
            dyn.Interp.Size = (uint)dyn.Interp.Content.Length;
            layout.ReadOnly.Add(dyn.Interp);
        }
        if (dyn.PageRelocations)
        {
            // The relocation tables on pages of their own in the read-only
            // class: they start one, and what follows them (.rodata) starts
            // the next (the binder gives their whole pages back).
            dyn.RelDyn.Align = Math.Max(dyn.RelDyn.Align, 4096);
            layout.ReadOnlyData.Align = Math.Max(layout.ReadOnlyData.Align, 4096);
        }
        layout.ReadOnly.Add(dyn.Hash);
        if (dyn.Shared)
        {
            layout.ReadOnly.Add(dyn.GnuHash);
            layout.ReadOnly.Add(dyn.Names64);
        }
        layout.ReadOnly.Add(dyn.DynSym);
        layout.ReadOnly.Add(dyn.DynStr);
        layout.ReadOnly.Add(dyn.RelDyn);
        layout.ReadOnly.Add(dyn.RelPlt);
        layout.ReadOnly.Add(layout.ReadOnlyData);
        layout.Executable.Add(dyn.Plt);
        layout.Executable.Add(layout.Text);
        // THE RELOCATED RUN FIRST, ending on a page (PT_GNU_RELRO, which a
        // loader seals once it has bound the image: nothing writes these after
        // the binding, DT_INIT included); then what stays writable -- the
        // strings beside the run's loader writes, the numbers after them, so
        // the number tables meet a loader write at one end only.
        layout.Writable.Add(layout.RelocatedConstants);
        layout.Writable.Add(layout.RelocatedImports);
        layout.Writable.Add(dyn.Got);
        layout.Writable.Add(dyn.Dynamic);
        layout.RelroEnd = dyn.Dynamic;
        layout.Writable.Add(layout.Objects);
        layout.Writable.Add(layout.Numbers);
        layout.Writable.Add(layout.Data);
        layout.Writable.Add(layout.Bss);
    }

    /// <summary>PT_INTERP and PT_DYNAMIC, once the sections they point at have addresses.</summary>
    private static void AddDynamicSegments(Layout layout)
    {
        Dyn? dyn = layout.Dyn;
        if (dyn is null)
        {
            return;
        }
        if (dyn.Interpreter is not null)
        {
            layout.Segments.Add(new ProgramHeader(Elf.PtInterp, dyn.Interp.FileOffset, dyn.Interp.Addr, dyn.Interp.Size, dyn.Interp.Size, Elf.PfR, 1));
        }
        layout.Segments.Add(new ProgramHeader(Elf.PtDynamic, dyn.Dynamic.FileOffset, dyn.Dynamic.Addr, dyn.Dynamic.Size, dyn.Dynamic.Size, Elf.PfR | Elf.PfW, (uint)dyn.Word));
    }

    /// <summary>The two names a dynamic image defines for itself, needed before any relocation is applied.</summary>
    private static void DefineDynamicSymbols(Layout layout, Dyn dyn)
    {
        foreach ((string name, OutputSection section) in new[] { ("_GLOBAL_OFFSET_TABLE_", dyn.Got), ("_DYNAMIC", dyn.Dynamic) })
        {
            if (layout.Globals.TryAdd(name, new Definition("the linker", section, 0, null)))
            {
                layout.GlobalOrder.Add(name);
            }
            else if (layout.NotExported.Contains(name))
            {
                // Reserved before the sections had addresses; this is where it is.
                layout.Globals[name] = new Definition("the linker", section, 0, null);
            }
        }
    }

    // ---- relocation, with somewhere to put what cannot be done here ----

    private static bool DynamicValue(Input input, Layout layout, Placed p, Relocation r, long place, string where, List<string> errors, out long value)
    {
        Dyn dyn = layout.Dyn!;
        value = 0;
        Definition? d = Lookup(input, layout, r.Symbol);
        long gotBase = (long)dyn.Got.Addr;
        switch (r.Kind)
        {
            case RelocKind.Abs64:
                // As Abs32: the address here, the addend for an import --
                // and in RELA the loader writes the entry's addend, not this.
                value = d is null ? r.Addend : (long)d.Value.Address + r.Addend;
                return true;
            case RelocKind.GotPcRel:
                if (d is not null && RelaxableGotLoad(p, r))
                {
                    // mov r, [rip + slot]  ->  lea r, [rip + symbol]
                    p.Bytes[r.Offset - 2] = 0x8D;
                    value = (long)d.Value.Address + r.Addend - place;
                    return true;
                }
                value = (long)GotAddress(dyn, r.Symbol) + r.Addend - place;
                return true;
            case RelocKind.Abs32:
            case RelocKind.Abs32S:
                // An imported symbol's address is not known until load, and
                // the loader adds it to whatever is in the word. Left as the
                // addend even when the import was prebound: the loader ADDS
                // to this word, so a value written here would be counted
                // twice the day it has to bind after all. Only GOT slots,
                // which the loader SETS, are prebound; the few of these an
                // image has are bound at every exec.
                value = d is null ? r.Addend : (long)d.Value.Address + r.Addend;
                return true;
            case RelocKind.Rel32:
            case RelocKind.Plt32:
                if (d is not null)
                {
                    value = (long)d.Value.Address + r.Addend - place;
                    return true;
                }
                // A direct reference the loader fixes: REL (i386) keeps the
                // addend in the word, and the loader adds the symbol less the
                // place; RELA (x86-64) keeps it in the entry (DynReloc.Addend)
                // and the place is zero, as Linux's module loader requires of
                // a place it writes.
                if (dyn.DirectCalls)
                {
                    value = dyn.LongMode ? 0 : r.Addend;
                    return true;
                }
                value = (long)PltAddress(dyn, r.Symbol) + r.Addend - place;
                return true;
            case RelocKind.MetaRef:
            {
                // The target's (or its slot's, or its stub's) address less
                // the word's anchor (Linker.MetaValue).
                int pending = p.Bytes.ReadInt32(r.Offset);
                if (d is null && LoaderWritesMeta(dyn, pending))
                {
                    // The binder adds the kernel's name less the place: REL
                    // keeps the target's offset and the word's distance in
                    // the word, RELA in the entry (ScanMetaRef).
                    value = dyn.LongMode ? 0 : r.Addend + DescriptorLayout.DistanceOf(pending);
                    return true;
                }
                long target;
                if (d is not null) target = (long)d.Value.Address + r.Addend;
                else if ((pending & 3) == (int)DescriptorLayout.FieldKind.Identity) target = (long)GotAddress(dyn, r.Symbol) + 1;
                else if ((pending & 3) == (int)DescriptorLayout.FieldKind.Code) target = (long)PltAddress(dyn, r.Symbol);
                else
                {
                    errors.Add($"undefined symbol '{r.Symbol}' referenced from {where}");
                    return false;
                }
                if (!MetaValue(p, r, target, place, dyn.LongMode, where, errors, out int meant)) return false;
                value = meant;
                return true;
            }
            case RelocKind.Got32:
                // The slot's offset from the GOT base: what GOT-relative code adds.
                value = (ReservedGotWords + dyn.GotSlot[r.Symbol]) * dyn.Word + r.Addend;
                return true;
            case RelocKind.GotAddr:
                // The slot itself, at the address this link gave it.
                value = (long)GotAddress(dyn, r.Symbol) + r.Addend;
                return true;
            case RelocKind.GotOff:
                if (d is null)
                {
                    errors.Add($"undefined symbol '{r.Symbol}' referenced from {where}");
                    return false;
                }
                value = (long)d.Value.Address + r.Addend - gotBase;
                return true;
            case RelocKind.GotPc:
                value = gotBase + r.Addend - place;
                return true;
            default:
                errors.Add($"{r.Kind} relocation against '{r.Symbol}' from {where} is not one this linker produces");
                return false;
        }
    }

    private static ulong PltAddress(Dyn dyn, string symbol)
    {
        return dyn.Plt.Addr + (uint)(dyn.PltEntry[symbol] * PltEntrySize);
    }

    // ---- the tables themselves ------------------------------------------

    private static void FillDynamic(Layout layout, Dyn dyn, List<string> errors)
    {
        Present(layout);

        StringTable str = new();
        List<SymbolEntry> entries = new();
        foreach (DynSymbol s in dyn.Symbols)
        {
            if (s.Name.Length == 0)
            {
                entries.Add(default);
                continue;
            }
            Definition? d = s.Definition;
            byte type = d?.Symbol is null ? Elf.SttNoType : Elf.SymbolType(d.Value.Symbol!);
            uint size = d?.Symbol is null ? 0 : (uint)Math.Clamp(d.Value.Symbol!.Size, 0, uint.MaxValue);
            ushort shndx = d is null || d.Value.Section is null || d.Value.Section.Index == 0 ? Elf.ShnUndef : (ushort)d.Value.Section.Index;
            entries.Add(new SymbolEntry(str.Add(s.Name), d?.Address ?? 0, size, SymbolEntry.MakeInfo(Elf.StbGlobal, type), 0, shndx));
        }

        ElfBuffer sym = new();
        foreach (SymbolEntry e in entries)
        {
            if (dyn.LongMode)
            {
                sym.U32(e.Name);
                sym.U8(e.Info);
                sym.U8(e.Other);
                sym.U16(e.Shndx);
                sym.U64(e.Value);
                sym.U64(e.Size);
            }
            else
            {
                e.WriteTo(sym);
            }
        }
        dyn.DynSym.Content = sym.ToArray();
        dyn.Checksum = ExportChecksum(dyn.Symbols);

        dyn.Hash.Content = Hash(dyn);
        if (dyn.Shared)
        {
            List<DynSymbol> exported = dyn.Symbols.Skip(dyn.FirstExport).ToList();
            dyn.GnuHash.Content = SymbolHashes.Gnu(exported.Select(s => s.Name).ToList(), dyn.FirstExport, dyn.LongMode);
            dyn.Names64.Content = SymbolHashes.Names64(exported.Select(s => (s.Name, (ulong)(s.Definition?.Address ?? 0))).ToList());
        }

        // The GOT: the reserved words, then one slot per symbol, holding
        // this object's own definition where there is one and zero where
        // the loader will write.
        ElfBuffer got = new();
        void Slot(ulong value)
        {
            if (dyn.LongMode) got.U64(value); else got.U32(checked((uint)value));
        }
        Slot(dyn.Dynamic.Addr);
        Slot(0);
        Slot(0);
        foreach (string name in dyn.GotOrder)
        {
            // The global table first, because the linker's own symbols were
            // RESERVED before the sections had addresses and are only worth
            // anything there; then what the scan resolved, which is the only
            // place a name local to an object can be found.
            if (!layout.Globals.TryGetValue(name, out Definition d) && !dyn.GotDefinition.TryGetValue(name, out d))
            {
                // An import: the address prebinding found for it, or zero for the loader.
                Slot(dyn.Prebound.TryGetValue(name, out uint bound) ? bound : 0);
                continue;
            }
            Slot(!dyn.Imports(name) && !dyn.PltEntry.ContainsKey(name) ? d.Address
                  : dyn.Prebound.TryGetValue(name, out uint prebound) ? prebound : 0);
        }
        dyn.Got.Content = got.ToArray();

        ElfBuffer plt = new();
        foreach (string name in dyn.PltOrder)
        {
            ulong slot = GotAddress(dyn, name);
            if (dyn.LongMode)
            {
                // jmp [rip + disp32]: RIP-relative, so the same stub in a
                // program and in a library, wherever either is loaded.
                ulong entry = PltAddress(dyn, name);
                plt.U8(0xFF);
                plt.U8(0x25);
                plt.U32(unchecked((uint)(slot - (entry + 6))));
            }
            else if (dyn.Shared)
            {
                // jmp *disp32(%ebx): the caller's EBX is this object's GOT,
                // which is the whole reason PIC reserves it.
                plt.U8(0xFF);
                plt.U8(0xA3);
                plt.U32(checked((uint)(slot - dyn.Got.Addr)));
            }
            else
            {
                // jmp *disp32: an executable knows where its own GOT is.
                plt.U8(0xFF);
                plt.U8(0x25);
                plt.U32(checked((uint)slot));
            }
            plt.U8(0x90);
            plt.U8(0x90);
        }
        dyn.Plt.Content = plt.ToArray();

        ElfBuffer relDyn = new();
        ElfBuffer relPlt = new();
        foreach (DynReloc r in dyn.Relocations)
        {
            ulong at = r.Section == dyn.Got ? GotAddress(dyn, r.Symbol) : r.Section.Addr + r.Offset;
            uint index = r.Kind == RelocKind.Relative ? 0 : (uint)dyn.SymbolIndex.GetValueOrDefault(r.Symbol, 0);
            if (index == 0 && r.Kind != RelocKind.Relative)
            {
                errors.Add($"'{r.Symbol}' needs a dynamic relocation and is not in the dynamic symbol table");
                continue;
            }
            ElfBuffer into = r.InPlt ? relPlt : relDyn;
            if (dyn.LongMode)
            {
                // RELA: the loader writes S + A (or B + A), and A is here.
                // A GOT slot's import is bound whole (no addend); every
                // other place holds, from Relocate, the value the addend is.
                long addend = r.Kind is RelocKind.GlobData or RelocKind.JumpSlot ? 0
                    : r.Kind == RelocKind.Rel32 ? r.Addend
                    : r.Section == dyn.Got ? BinaryPrimitives.ReadInt64LittleEndian(dyn.Got.Content.AsSpan((int)(at - dyn.Got.Addr)))
                    : PlacedWord64(r.Section, r.Offset);
                into.U64(at);
                into.U64(((ulong)index << 32) | Elf64Object.DynamicTypeOf(r.Kind));
                into.U64(unchecked((ulong)addend));
                continue;
            }
            into.U32(checked((uint)at));
            into.U32((index << 8) | Elf.RelocType(r.Kind));
        }
        dyn.RelDyn.Content = relDyn.ToArray();
        dyn.RelPlt.Content = relPlt.ToArray();

        ElfBuffer dynamic = new();
        foreach ((int tag, ulong value) in DynamicEntries(layout, dyn))
        {
            if (dyn.LongMode)
            {
                dynamic.U64(unchecked((ulong)(long)tag));
                dynamic.U64(value);
            }
            else
            {
                dynamic.U32(unchecked((uint)tag));
                dynamic.U32(checked((uint)value));
            }
        }
        dyn.Dynamic.Content = dynamic.ToArray();

        // Every one of these was sized before addresses were assigned; a
        // disagreement now is a layout bug and not something to paper over.
        foreach (OutputSection s in new[] { dyn.DynSym, dyn.DynStr, dyn.Hash, dyn.Got, dyn.Plt, dyn.RelDyn, dyn.RelPlt, dyn.Dynamic })
        {
            if (s.Content is not null && s.Content.Length != s.Size)
            {
                errors.Add($"{s.Name}: reserved {s.Size} bytes and produced {s.Content.Length}");
            }
        }
    }

    /// <summary>The eight bytes at an offset in a merged section, as Relocate left them.</summary>
    private static long PlacedWord64(OutputSection section, uint offset)
    {
        foreach (Placed part in section.Parts)
        {
            if (offset >= part.Offset && offset + 8 <= part.Offset + (uint)part.Bytes.Count)
            {
                return part.Bytes.ReadInt64((int)(offset - part.Offset));
            }
        }
        throw new InvalidOperationException($"{section.Name}+0x{offset:x} is in no part of the section");
    }

    private static ulong GotAddress(Dyn dyn, string symbol)
    {
        return dyn.Got.Addr + (uint)((ReservedGotWords + dyn.GotSlot[symbol]) * dyn.Word);
    }

    /// <summary>The SysV hash table: buckets into chains, as the loader walks them.</summary>
    private static byte[] Hash(Dyn dyn)
    {
        int n = dyn.Symbols.Count;
        int buckets = Math.Max(1, n | 1);
        uint[] bucket = new uint[buckets];
        uint[] chain = new uint[n];
        for (int i = n - 1; i >= 1; i--)
        {
            int b = (int)(Elf.HashName(dyn.Symbols[i].Name) % (uint)buckets);
            chain[i] = bucket[b];
            bucket[b] = (uint)i;
        }
        ElfBuffer b2 = new();
        b2.U32((uint)buckets);
        b2.U32((uint)n);
        foreach (uint v in bucket)
        {
            b2.U32(v);
        }
        foreach (uint v in chain)
        {
            b2.U32(v);
        }
        return b2.ToArray();
    }

    /// <summary>
    /// The dynamic array. Called twice: once to count the entries before
    /// addresses exist, once to write them, which is why it reads addresses
    /// that are zero the first time and never depends on them for its length.
    /// </summary>
    private static List<(int Tag, ulong Value)> DynamicEntries(Layout layout, Dyn dyn)
    {
        StringTable str = new();
        foreach (DynSymbol s in dyn.Symbols)
        {
            str.Add(s.Name);
        }

        List<(int, ulong)> d = new();
        foreach (string n in dyn.Needed)
        {
            d.Add((Elf.DtNeeded, str.Add(n)));
        }
        if (dyn.Soname is not null)
        {
            d.Add((Elf.DtSoName, str.Add(dyn.Soname)));
        }
        if (dyn.RunPath is not null)
        {
            d.Add((Elf.DtRunPath, str.Add(dyn.RunPath)));
        }
        // WHAT THE LOADER CALLS BEFORE ANYTHING USES THIS LIBRARY. The
        // compiler puts one function of its own in every shared object (see
        // Lowering.EmitSharedInit): it hands this image's statics to the
        // collector and its frame table to the stack walker, neither of
        // which the runtime could find from the other side of the boundary.
        if (dyn.Shared && layout.Globals.TryGetValue(dyn.InitName, out Definition init))
        {
            d.Add((Elf.DtInit, init.Address));
        }
        d.Add((Elf.DtHash, dyn.Hash.Addr));
        if (dyn.Shared)
        {
            d.Add((Elf.DtGnuHash, dyn.GnuHash.Addr));
            d.Add((Elf.DtCorsacNames64, dyn.Names64.Addr));
        }
        d.Add((Elf.DtStrTab, dyn.DynStr.Addr));
        d.Add((Elf.DtSymTab, dyn.DynSym.Addr));
        d.Add((Elf.DtStrSz, dyn.DynStr.Size));
        d.Add((Elf.DtSymEnt, (uint)dyn.SymbolSize));
        if (dyn.RelDyn.Size != 0)
        {
            d.Add((dyn.LongMode ? Elf.DtRela : Elf.DtRel, dyn.RelDyn.Addr));
            d.Add((dyn.LongMode ? Elf.DtRelaSz : Elf.DtRelSz, dyn.RelDyn.Size));
            d.Add((dyn.LongMode ? Elf.DtRelaEnt : Elf.DtRelEnt, (uint)dyn.RelocationSize));
        }
        if (dyn.RelPlt.Size != 0)
        {
            d.Add((Elf.DtPltGot, dyn.Got.Addr));
            d.Add((Elf.DtPltRelSz, dyn.RelPlt.Size));
            d.Add((Elf.DtPltRel, (ulong)(dyn.LongMode ? Elf.DtRela : Elf.DtRel)));
            d.Add((Elf.DtJmpRel, dyn.RelPlt.Addr));
        }
        if (dyn.TextRel)
        {
            d.Add((Elf.DtTextRel, 0));
        }
        if (!dyn.Shared)
        {
            // WHERE THE LOADER PUTS THE LINK MAP. The loader writes the
            // address of its r_debug here, and the program's startup walks
            // the chain to run each library's initialiser -- which is what a
            // loader living in a kernel cannot do for it, since it cannot
            // call into the program's own privilege level. It is also where
            // a debugger looks, so nothing bespoke is invented.
            d.Add((Elf.DtDebug, 0));
        }
        // Eager binding, and this object's own definitions win: see the
        // class comment for why both.
        d.Add((Elf.DtBindNow, 0));
        d.Add((Elf.DtCorsacImage, 0));
        if (dyn.Shared) d.Add((Elf.DtCorsacChecksum, dyn.Checksum));
        if (dyn.PreboundChecksum is uint prebound) d.Add((Elf.DtCorsacPrebound, prebound));
        uint flags = Elf.DfBindNow | Elf.DfSymbolic | (dyn.TextRel ? Elf.DfTextRel : 0);
        d.Add((Elf.DtFlags, flags));
        d.Add((Elf.DtFlags1, Elf.Df1Now));
        d.Add((Elf.DtNull, 0));
        return d;
    }
}
