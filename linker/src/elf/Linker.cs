#nullable enable
using System.Buffers.Binary;
using Corsac.Lang.Ir;

namespace Corsac.Lang.Elf;

/// <summary>
/// The static linker: several objects in, one ET_EXEC out, laid out the way
/// GNU ld lays out a non-PIE i386 executable so gdb, objdump and the
/// kernel are all on familiar ground.
///
/// The link is five phases with no shared mutable state between them
/// beyond <see cref="Layout"/>: merge sections, resolve symbols, assign
/// addresses, apply relocations, emit. The dynamic-linking milestone adds
/// to each -- .dynsym/.plt/.got as more output sections, PT_INTERP and
/// PT_DYNAMIC as more program headers, GOT and PLT relocations as more
/// cases in <see cref="Relocate"/> -- without reordering them.
///
/// Memory image, W^X: each class of protection a PT_LOAD of its own, each
/// beginning on a page of the file and of memory alike -- no file page holds
/// two classes, so nothing of one is ever mapped with another's rights, as
/// GNU ld's -z separate-code keeps them apart; in LLD's order, read-only
/// first (GNU ld puts .rodata after the text):
///
///   0x08048000  ELF header, program headers      \  PT_LOAD R
///               (dynamic tables), .rodata         /
///   next page   (.plt), .text                    -   PT_LOAD R E
///   next page   (.data.rel.ro, .got, .dynamic:      \  PT_LOAD RW
///               PT_GNU_RELRO, ending on a page)    |
///               numbers, the strings, .data, .bss  /   (memsz > filesz)
///   not loaded  .corsac.meta and other notes, .symtab, .strtab, .shstrtab
///
/// A KERNEL (a link given --paddr) is text first: its first PT_LOAD is R E
/// at the base, the ELF and program headers in the file and in no segment
/// (its loader reads them there), then R, then RW, each class on a
/// --class-align boundary (2 MiB keeps a 64-bit kernel's large pages whole
/// across the permissions, as Linux's X86_ALIGN_RODATA and Windows' Pad
/// sections do). A flat image keeps one run with no padding at all.
/// </summary>
public static partial class Linker
{
    /// <summary>--data-align: where the writable segment may start (its address a multiple of this); 0 for the next page.</summary>
    public static ulong WritableAlign { get; set; }

    /// <summary>--class-align: a kernel's every class of protection (text, read-only data, data) starts on a multiple of this; 0 for a page.</summary>
    public static ulong ClassAlign { get; set; }

    /// <summary>Managed shared-library initializer entry point.</summary>
    public const string SharedInitName = Elf.SharedInitName;
    public const uint DefaultLoadAddress = 0x08048000;

    /// <summary>
    /// What a CORSAC program carries beyond its code (docs/software/GUI-EXECUTABLE.md
    /// in the OS repository): the subsystem, a resource segment and the icon
    /// that represents it. Written as a PT_NOTE named CORSAC, type 1, and a
    /// read-only PT_LOAD for the resources when there are any.
    /// </summary>
    public sealed class ProgramInfo
    {
        public const uint Console = 0, Graphical = 1, Service = 2;
        public uint Subsystem { get; set; } = Console;
        public uint InterfaceMajor { get; set; } = 0;
        public uint InterfaceMinor { get; set; } = 0;
        public uint Flags { get; set; }
        public uint IconResource { get; set; }
        public byte[]? Resources { get; set; }
    }

    public static byte[] Link(IEnumerable<ObjectFile> objects, string entrySymbol, uint loadAddress = DefaultLoadAddress)
    {
        ArgumentNullException.ThrowIfNull(objects);
        List<(string, ObjectFile)> named = new();
        int n = 0;
        foreach (ObjectFile o in objects)
        {
            n++;
            named.Add(($"object {n}", o));
        }
        return Link(named, entrySymbol, loadAddress);
    }

    /// <summary>
    /// Link objects that have names -- file names, usually -- so an error
    /// can say which one it means.
    /// </summary>
    public static byte[] Link(IEnumerable<(string Name, ObjectFile Object)> objects, string entrySymbol, ulong loadAddress = DefaultLoadAddress, ulong? physicalAddress = null, ProgramInfo? program = null, bool? longMode = null)
        => LinkImage(objects, entrySymbol, loadAddress, physicalAddress, program, longMode).ToArray();

    /// <summary>
    /// The same link, written straight to a file a chunk at a time: the image
    /// is never one array, which a 32-bit link of a large program cannot have.
    /// </summary>
    public static void LinkTo(string path, IEnumerable<(string Name, ObjectFile Object)> objects, string entrySymbol, ulong loadAddress = DefaultLoadAddress, ulong? physicalAddress = null, ProgramInfo? program = null, bool? longMode = null)
    {
        ElfBuffer image = LinkImage(objects, entrySymbol, loadAddress, physicalAddress, program, longMode);
        using FileStream file = new(path, FileMode.Create, FileAccess.Write);
        image.WriteTo(file);
    }

    /// <summary>
    /// Whether a link may take its input sections' bytes rather than copy
    /// them (Section.HandOver), leaving the objects unfit to link again: set
    /// by the one command that links a program once and writes it out.
    /// </summary>
    public static bool ReleaseSections { get; set; }

    private static ElfBuffer LinkImage(IEnumerable<(string Name, ObjectFile Object)> objects, string entrySymbol, ulong loadAddress, ulong? physicalAddress, ProgramInfo? program, bool? longMode)
    {
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(entrySymbol);
        _program = program;
        if (loadAddress % Elf.PageSize != 0)
        {
            throw new ArgumentException($"load address 0x{loadAddress:x} is not page-aligned", nameof(loadAddress));
        }
        // The link address is where the code will RUN; the physical address
        // is where a loader with no paging on yet has to PUT it. They differ
        // for a higher-half kernel and for nothing else, and the difference
        // is one constant subtracted from every loaded segment's p_vaddr.
        if (physicalAddress is { } phys)
        {
            if (phys % Elf.PageSize != 0)
            {
                throw new ArgumentException($"physical address 0x{phys:x} is not page-aligned", nameof(physicalAddress));
            }
            if (phys > loadAddress)
            {
                throw new ArgumentException($"physical address 0x{phys:x} is above the link address 0x{loadAddress:x}", nameof(physicalAddress));
            }
        }

        List<Input> inputs = new();
        foreach ((string name, ObjectFile o) in objects)
        {
            inputs.Add(new Input(name, o));
        }
        if (inputs.Count == 0)
        {
            throw new LinkException(new[] { "nothing to link" });
        }
        InsideOrItself(inputs.Select(i => i.Object));

        // A PROGRAM THAT CALLS INTO C IS A DYNAMIC ONE, whether or not it
        // links a library of ours: the loader has to map the C library and
        // run its initialisers before the program starts.
        if (inputs.Any(i => i.Object.Sections.Any(s => s.Name == NativeLibraries.SectionName)))
        {
            if (physicalAddress is not null)
            {
                throw new LinkException(new[] { "a program that calls into C is loaded by ld-linux; it has no physical address" });
            }
            ElfBuffer dynamic = new();
            dynamic.Bytes(Link(inputs.Select(i => (i.Name, i.Object)).ToList(), entrySymbol, Array.Empty<string>(), program: program, longMode: longMode));
            return dynamic;
        }

        TargetContract.Validate(inputs.Select(i => (i.Name, i.Object)));
        RefuseWindowsObjects(inputs.Select(i => (i.Name, i.Object)));
        ManagedLayoutContract.Validate(inputs.Select(i => (i.Name, i.Object)));
        Corsac.Lang.Lto.DefinitionCoalescer.Run(inputs.Select(i => (i.Name, i.Object)).ToArray());
        // The copies chosen, each object's descriptors packed (DescriptorPacker).
        Corsac.Lang.Lto.DescriptorPacker.Run(inputs.Select(i => i.Object));
        List<string> errors = new();
        // LONG MODE, from what the objects say they are: an x86-64 image is
        // ELF64, loads at 0x400000 by default and relocates with the x86-64
        // types. TargetContract.Validate has already refused a mixture.
        bool isLongMode = longMode ?? inputs.Any(i => TargetContract.IsLongMode(i.Object));
        if (ProgramInitializers(inputs, isLongMode) is ObjectFile programInit) inputs.Add(new Input("the program's initialisers", programInit));
        // THE STATICS THE LINK LAID DOWN MADE (Preinit): every candidate's
        // storage and flag, defined by no unit.
        if (Corsac.Lang.Lto.Preinit.Lay(inputs.Select(i => i.Object), isLongMode) is ObjectFile preinitialised) inputs.Add(new Input("the statics laid down", preinitialised));
        if (isLongMode && loadAddress == DefaultLoadAddress)
        {
            loadAddress = Elf.DefaultLoadAddress64;
        }
        // A KERNEL'S CLASSES ON THE BOUNDARY IN PHYSICAL MEMORY TOO
        // (--class-align): only where the base and the physical address lie
        // a multiple of it apart. Asked here, of the base the link has --
        // long mode's default once settled above, not i386's -- and of every
        // caller, the command's and the API's. The first class lies at the
        // base as given: whether that is on the boundary is the kernel's
        // choice of base, and the later classes are aligned from it.
        if (ClassAlign != 0 && physicalAddress is { } physical && (loadAddress - physical) % ClassAlign != 0)
        {
            throw new LinkException(new[] { $"--class-align 0x{ClassAlign:x}: the base 0x{loadAddress:x} and --paddr 0x{physical:x} must lie a multiple of it apart, or a class aligned in its addresses is not in physical memory" });
        }
        Layout layout = new(loadAddress) { LoadBias = loadAddress - (physicalAddress ?? loadAddress), LongMode = isLongMode, Kernel = physicalAddress is not null };
        layout.ArrangeStatic();
        AddManagedMetadata(inputs, layout, errors);
        Merge(inputs, layout, errors);
        Resolve(inputs, layout, errors);
        ResolveManagedMetadata(layout, errors);
        Place(layout, AssignAddresses);
        BelowFourGigabytes(layout);
        DefineLinkerSymbols(layout);
        Relocate(inputs, layout, errors);

        if (!layout.Globals.TryGetValue(entrySymbol, out Definition entry))
        {
            errors.Add($"entry symbol '{entrySymbol}' is not defined by any object");
        }
        if (errors.Count != 0)
        {
            throw new LinkException(errors);
        }
        // Where the loader jumps. With a load bias the image is entered
        // before anything has built a mapping -- that is what the bias means
        // -- so the entry has to be the PHYSICAL address of the entry symbol,
        // the same choice multiboot's entry_addr makes and for the same
        // reason. Without a bias the two are the same address anyway.
        return layout.LongMode
            ? Emit64(inputs, layout, entry.Address - layout.LoadBias)
            : Emit(inputs, layout, checked((uint)(entry.Address - layout.LoadBias)), Elf.TypeExec);
    }

    /// <summary>
    /// A flat binary and what a loader has to be told about it.
    ///
    /// There is no header in the bytes -- a boot image is loaded at an
    /// address and jumped to, and anything in front of the first instruction
    /// would have to be stepped over -- so everything a loader needs is
    /// here instead, and whoever writes the image out records it.
    /// </summary>
    public sealed record FlatImage(
        byte[] Bytes,
        ulong Base,
        ulong Entry,
        uint TextSize,
        uint ReadOnlySize,
        uint DataSize,
        uint BssSize)
    {
        /// <summary>Bytes of memory the image occupies once .bss is zeroed.</summary>
        public uint MemorySize => (uint)Bytes.Length + BssSize;
    }

    /// <summary>
    /// The same link, with no ELF around it: .text, .rodata and .data laid
    /// out contiguously from <paramref name="baseAddress"/>, and .bss after
    /// them with no bytes in the file.
    ///
    /// This is what a machine with no loader can be given. Nothing zeroes
    /// .bss for us, so its size is reported and whatever put the image in
    /// memory has to clear that many bytes past the end; nothing maps the
    /// pieces separately either, so there is no page gap and no alignment
    /// beyond what the sections themselves ask for.
    ///
    /// The entry is required to be the first byte of the image. A loader
    /// that has just copied an image to an address knows that address and
    /// nothing else, so the alternative is a header, and a header in a flat
    /// binary is a thing the processor would try to execute. The driver puts
    /// the entry function first for this reason.
    /// </summary>
    public static FlatImage LinkFlat(IEnumerable<(string Name, ObjectFile Object)> objects, string entrySymbol, ulong baseAddress, bool? longMode = null, string? mapPath = null)
    {
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(entrySymbol);

        List<Input> inputs = new();
        foreach ((string name, ObjectFile o) in objects)
        {
            inputs.Add(new Input(name, o));
        }
        if (inputs.Count == 0)
        {
            throw new LinkException(new[] { "nothing to link" });
        }
        InsideOrItself(inputs.Select(i => i.Object));

        TargetContract.Validate(inputs.Select(i => (i.Name, i.Object)));
        RefuseWindowsObjects(inputs.Select(i => (i.Name, i.Object)));
        ManagedLayoutContract.Validate(inputs.Select(i => (i.Name, i.Object)));
        Corsac.Lang.Lto.DefinitionCoalescer.Run(inputs.Select(i => (i.Name, i.Object)).ToArray());
        // The copies chosen, each object's descriptors packed (DescriptorPacker).
        Corsac.Lang.Lto.DescriptorPacker.Run(inputs.Select(i => i.Object));
        List<string> errors = new();
        // A long-mode image is flat the same way: its eight-byte addresses
        // relocate as R_X86_64_64 and its code RIP-relative, all within the
        // run from the base.
        Layout layout = new(baseAddress) { LongMode = longMode ?? inputs.Any(i => TargetContract.IsLongMode(i.Object)) };
        if (ProgramInitializers(inputs, layout.LongMode) is ObjectFile programInit) inputs.Add(new Input("the program's initialisers", programInit));
        // THE STATICS THE LINK LAID DOWN MADE (Preinit): every candidate's
        // storage and flag, defined by no unit.
        if (Corsac.Lang.Lto.Preinit.Lay(inputs.Select(i => i.Object), layout.LongMode) is ObjectFile preinitialised) inputs.Add(new Input("the statics laid down", preinitialised));
        layout.ArrangeStatic();
        AddManagedMetadata(inputs, layout, errors);
        Merge(inputs, layout, errors);
        Resolve(inputs, layout, errors);
        ResolveManagedMetadata(layout, errors);
        Place(layout, AssignFlatAddresses);
        BelowFourGigabytes(layout);
        DefineLinkerSymbols(layout);
        Relocate(inputs, layout, errors);

        if (!layout.Globals.TryGetValue(entrySymbol, out Definition entry))
        {
            errors.Add($"entry symbol '{entrySymbol}' is not defined by any object");
        }
        if (errors.Count != 0)
        {
            throw new LinkException(errors);
        }
        if (entry.Address != baseAddress)
        {
            throw new LinkException(new[]
            {
                $"'{entrySymbol}' is at 0x{entry.Address:x} but a flat image is entered at its first byte, 0x{baseAddress:x}",
            });
        }
        if (mapPath is not null) WriteMap(layout, inputs, mapPath);

        // .bss carries no bytes, so the file ends where the last section with
        // bytes does: .data, or the numbers ahead of it, or the constants.
        ulong last = layout.Text.Size;
        foreach (OutputSection s in new[] { layout.ReadOnlyData, layout.Objects, layout.Numbers, layout.Data })
        {
            if (s.Size != 0) last = Math.Max(last, s.Addr + s.Size - baseAddress);
        }
        uint size = checked((uint)last);
        byte[] image = new byte[size];
        foreach (OutputSection s in new[] { layout.Text, layout.ReadOnlyData, layout.Objects, layout.Numbers, layout.Data })
        {
            if (s.Size == 0)
            {
                continue;
            }
            if (s.Content is not null)
            {
                Array.Copy(s.Content, 0, image, checked((long)(s.Addr - baseAddress)), s.Content.Length);
                continue;
            }
            foreach (Placed part in s.Parts)
            {
                part.Bytes.CopyTo(image, checked((int)(s.Addr - baseAddress + part.Offset)));
                part.Bytes.Clear();
            }
        }

        // Startup zeroes from the first byte after the file, so its range
        // includes any alignment gap before the BSS section itself.
        uint zeroBytes = checked((uint)(layout.Bss.Size == 0 ? 0
            : checked(layout.Bss.Addr + layout.Bss.Size - baseAddress - size)));
        return new FlatImage(image, baseAddress, entry.Address,
                             layout.Text.Size, layout.ReadOnlyData.Size, layout.Objects.Size + layout.Numbers.Size + layout.Data.Size, zeroBytes);
    }

    /// <summary>
    /// AN ELF IMAGE HAS NO TEB: an object compiled for Windows (--dll) finds
    /// its thread block through FS in one, and is linked only into a PE image
    /// (Linker.LinkPe).
    /// </summary>
    internal static void RefuseWindowsObjects(IEnumerable<(string Name, ObjectFile Object)> inputs)
    {
        foreach ((string name, ObjectFile o) in inputs)
        {
            if (TargetContract.IsWindows(o))
            {
                throw new LinkException(new[] { $"{name} was compiled for Windows; it links only into a Windows image" });
            }
        }
    }

    /// <summary>
    /// Every section's address, from the base up, as `assign` gives them. The
    /// arithmetic is checked, and an image that does not fit -- a long-mode
    /// base so near the top that its sections would wrap past 2^64 -- is the
    /// link's error, said as one: it died of an OverflowException.
    /// </summary>
    private static void Place(Layout layout, Action<Layout> assign)
    {
        try
        {
            assign(layout);
        }
        catch (OverflowException)
        {
            throw new LinkException(new[] { $"the image based at 0x{layout.LoadAddress:x} does not fit below the top of the address space" });
        }
    }

    /// <summary>
    /// AN I386 IMAGE IS BELOW FOUR GIGABYTES, all of it. Its addresses are 32
    /// bits wide, in its code's absolute references and in ELF32's headers
    /// alike, so an image its base puts above them, or one that runs past
    /// their top, is refused as soon as its sections have addresses: before
    /// a relocation wraps an address into its field, or a header's
    /// narrowing overflows.
    /// </summary>
    private static void BelowFourGigabytes(Layout layout)
    {
        if (layout.LongMode)
        {
            return;
        }
        if (layout.LoadAddress > uint.MaxValue)
        {
            throw new LinkException(new[] { $"the base 0x{layout.LoadAddress:x} is above four gigabytes; an i386 image cannot be there" });
        }
        ulong end = layout.LoadAddress;
        foreach (OutputSection s in layout.All())
        {
            if (s.IsAllocated && s.Size != 0)
            {
                end = Math.Max(end, s.Addr + s.Size);
            }
        }
        // AT four gigabytes too: the end is a 32-bit address the image names
        // (_end), and 2^32 is 0 there -- the stub's .bss length underflowed
        // and its clear ran from __bss_start round through the wrap.
        if (end >= 1UL << 32)
        {
            throw new LinkException(new[] { $"the image runs from 0x{layout.LoadAddress:x} to 0x{end:x}, up to or past four gigabytes; an i386 image cannot be there" });
        }
    }

    /// <summary>
    /// Addresses for a flat image: everything in one run from the base, each
    /// section no more aligned than it asks to be. No headers, because there
    /// are none; no page-sized gap between the read-only and writable
    /// groups, because nothing is going to give them different permissions.
    /// </summary>
    private static void AssignFlatAddresses(Layout layout)
    {
        layout.HeaderBytes = 0;
        ulong at = layout.LoadAddress;
        // The old single run: the entry first (a flat image is entered at its
        // first byte), no class padded -- stage 2's bytes are budgeted.
        foreach (OutputSection s in layout.Executable.Concat(layout.ReadOnly).Concat(layout.Writable))
        {
            if (s.Size == 0)
            {
                continue;
            }
            at = Elf.AlignUp(at, s.Align);
            s.Addr = at;
            s.FileOffset = checked((uint)(at - layout.LoadAddress));
            at = checked(at + s.Size);
        }
        // A note section is not loaded and has no address; it has no place in
        // a flat image at all, and is dropped rather than appended.
        foreach (OutputSection n in layout.Notes)
        {
            n.Addr = 0;
            n.FileOffset = 0;
        }
        layout.FileEnd = checked((uint)(at - layout.LoadAddress));
    }

    // ---- The model -------------------------------------------------------

    private sealed class Input
    {
        public string Name { get; }
        public ObjectFile Object { get; }
        public List<Placed> Placed { get; } = new();
        /// <summary>Names visible only from this object's relocations: its local symbols and its section names.</summary>
        public Dictionary<string, Definition> Locals { get; } = new();

        public Input(string name, ObjectFile obj)
        {
            Name = name;
            Object = obj;
        }
    }

    /// <summary>An input section placed within an output section.</summary>
    private sealed class Placed
    {
        public Section Section { get; }
        public OutputSection Output { get; }
        public uint Offset { get; }
        /// <summary>
        /// The section's bytes as this link relocates them: its own chunks,
        /// taken (ReleaseSections), or a copy in chunks of its own. Never one
        /// array: a large unit's .text is megabytes, and placing it as one
        /// asked a capped 32-bit heap for that much in a single run.
        /// </summary>
        public ChunkedBytes Bytes { get; }

        public Placed(Section section, OutputSection output, uint offset)
        {
            Section = section;
            Output = output;
            Offset = offset;
            Bytes = ReleaseSections ? section.HandOver() : section.Bytes.Clone();
        }
    }

    private sealed class OutputSection
    {
        public string Name { get; set; }
        public SectionKind Kind { get; }

        /// <summary>
        /// Bytes the linker itself produced -- a PLT, a hash table, the
        /// dynamic array -- rather than bytes merged from an input. A
        /// synthetic section has no parts and is sized by this array, which
        /// is allocated when the section's size is known and filled once
        /// addresses are.
        /// </summary>
        public byte[]? Content { get; set; }

        /// <summary>SHT_ for the section header, when it is not the one the kind implies.</summary>
        public uint? TypeOverride { get; set; }
        public uint EntSize { get; set; }
        /// <summary>The section this one links to, by name; resolved at emit.</summary>
        public string? LinkTo { get; set; }
        public uint Align { get; set; } = 1;
        public uint Size { get; set; }
        public ulong Addr { get; set; }
        public uint FileOffset { get; set; }
        /// <summary>Index in the output's section header table; 0 until emitted.</summary>
        public int Index { get; set; }
        public List<Placed> Parts { get; } = new();

        public bool IsAllocated => Kind != SectionKind.Note;
        public bool HasBytes => Kind != SectionKind.Uninitialised;

        public OutputSection(string name, SectionKind kind)
        {
            Name = name;
            Kind = kind;
        }
    }

    /// <summary>
    /// Where a name resolves to. A null section is an absolute value, used
    /// for the symbols the linker itself defines.
    /// </summary>
    /// <summary>
    /// WHAT THE IMAGE IS MADE OF: every defined global, largest first, with
    /// its address, its section and its size -- the distance to the next
    /// symbol in the same section, so padding counts to what comes before it.
    /// For seeing what a size limit is being spent on.
    /// </summary>
    /// <summary>
    /// Every symbol of the image, largest first: globals and each object's own
    /// locals (a string, a type's tables), each sized to the next symbol of
    /// its section, so what a local holds is not counted to the global before it.
    /// </summary>
    private static void WriteMap(Layout layout, IEnumerable<Input> inputs, string path)
    {
        var placed = layout.Globals
            .Where(g => g.Value.Section is not null)
            .Select(g => (Name: g.Key, g.Value.Section, g.Value.Address))
            .Concat(inputs.SelectMany(input => input.Locals
                .Where(l => l.Value.Section is not null && l.Value.Symbol is not null)
                .Select(l => (Name: l.Key, l.Value.Section, l.Value.Address))))
            .OrderBy(g => g.Address).ToList();
        List<(ulong Size, string Line)> lines = new();
        for (int i = 0; i < placed.Count; i++)
        {
            var g = placed[i];
            ulong end = g.Section!.Addr + g.Section.Size;
            for (int j = i + 1; j < placed.Count; j++)
            {
                if (ReferenceEquals(placed[j].Section, g.Section) && placed[j].Address > g.Address) { end = placed[j].Address; break; }
            }
            ulong size = end - g.Address;
            lines.Add((size, $"{size,8} 0x{g.Address:x8} {g.Section.Name,-8} {g.Name}"));
        }
        File.WriteAllLines(path, lines.OrderByDescending(l => l.Size).Select(l => l.Line));
    }

    private readonly record struct Definition(string Object, OutputSection? Section, ulong Offset, Symbol? Symbol)
    {
        public ulong Address => (Section?.Addr ?? 0) + Offset;
    }

    [ThreadStatic] private static ProgramInfo? _program;

    /// <summary>The CORSAC note's descriptor, 32 bytes, per GUI-EXECUTABLE.md.</summary>
    private static byte[] CorsacNote(ProgramInfo info, uint resourcesAddr, uint resourcesSize)
    {
        byte[] name = System.Text.Encoding.ASCII.GetBytes("CORSAC\0");
        byte[] desc = new byte[32];
        void U32(int at, uint v) { desc[at] = (byte)v; desc[at + 1] = (byte)(v >> 8); desc[at + 2] = (byte)(v >> 16); desc[at + 3] = (byte)(v >> 24); }
        U32(0, 0); U32(4, info.Subsystem); U32(8, info.InterfaceMajor); U32(12, info.InterfaceMinor);
        U32(16, resourcesAddr); U32(20, resourcesSize); U32(24, info.Flags); U32(28, info.IconResource);
        byte[] note = new byte[12 + 8 + 32];
        void H(int at, uint v) { note[at] = (byte)v; note[at + 1] = (byte)(v >> 8); note[at + 2] = (byte)(v >> 16); note[at + 3] = (byte)(v >> 24); }
        H(0, (uint)name.Length); H(4, (uint)desc.Length); H(8, 1);
        Array.Copy(name, 0, note, 12, name.Length);
        Array.Copy(desc, 0, note, 20, desc.Length);
        return note;
    }

    private sealed class Layout
    {
        public List<(Input Input, string Alias, Symbol Symbol)> MetadataBindings { get; } = new();
        public ulong LoadAddress { get; }

        /// <summary>
        /// How far the link address runs ahead of the load address, so that
        /// a segment's p_paddr can differ from its p_vaddr. Zero for every
        /// hosted program; 0xC0000000 for a kernel linked high and loaded low.
        /// </summary>
        public ulong LoadBias { get; set; }
        public OutputSection Text { get; } = new(".text", SectionKind.Code);
        public OutputSection ReadOnlyData { get; } = new(".rodata", SectionKind.ReadOnlyData);
        public OutputSection Data { get; } = new(".data", SectionKind.Data);
        public OutputSection RelocatedConstants { get; } = new(".data.rel.ro", SectionKind.Data);
        /// <summary>
        /// The loader-written constants that name another image -- a
        /// descriptor's runtime type, a vtable's imported interface -- apart from
        /// the rest, and after them: the loader writes these words at every
        /// start, which makes each page they are on the process's own, and
        /// scattered among the others they made most of a library's
        /// constants private in every process. Together, they are a few pages.
        /// </summary>
        public OutputSection RelocatedImports { get; } = new(".data.rel.ro.imports", SectionKind.Data);

        /// <summary>
        /// Writable data that holds no reference -- a static array of numbers --
        /// ahead of .data and so outside __data_start.._end, the statics the
        /// collector reads as roots: read there, its words looked like
        /// addresses and kept whatever the heap held at them.
        /// </summary>
        public OutputSection Numbers { get; } = new(".data.corsac.numbers", SectionKind.Data);

        /// <summary>
        /// THE IMAGE'S OBJECTS (Section.ObjectsName: its strings), together,
        /// writable for a lock's header word and outside the roots, beside
        /// the numbers: in a moving image every one holds a word the loader
        /// writes, and spread among the number tables those writes made the
        /// tables' pages private in every process too.
        /// </summary>
        public OutputSection Objects { get; } = new(Section.ObjectsName, SectionKind.Data);
        public OutputSection Bss { get; } = new(".bss", SectionKind.Uninitialised);
        public List<OutputSection> Notes { get; } = new();
        /// <summary>Loadable sections the linker made itself, after the loaded classes (R, R E, RW): the resources.</summary>
        public List<OutputSection> Extra { get; } = new();

        public Dictionary<string, Definition> Globals { get; } = new();
        /// <summary>Globals in definition order, so the output symbol table is deterministic.</summary>
        public List<string> GlobalOrder { get; } = new();

        /// <summary>
        /// Names the linker itself defines and a shared object does NOT
        /// export. `__data_start` and `_end` describe ONE image, and a
        /// library whose copy could be interposed by the executable's would
        /// scan the executable's statics and never its own.
        /// </summary>
        public HashSet<string> NotExported { get; } = new(StringComparer.Ordinal);

        /// <summary>
        /// The read-only and read-write classes (with Executable, the third),
        /// each in address order, the classes in Classes()'s order. The
        /// static link fills them with .rodata, .text and the writable data;
        /// a dynamic one adds the loader's tables to the read-only class, the
        /// PLT to the executable one and the relocated run to the writable.
        /// </summary>
        public List<OutputSection> ReadOnly { get; } = new();
        /// <summary>The executable class: .plt, .text (and a PE image's import thunks).</summary>
        public List<OutputSection> Executable { get; } = new();
        public List<OutputSection> Writable { get; } = new();

        /// <summary>A kernel's image (a link given --paddr): text first, its headers in no segment (AssignAddresses).</summary>
        public bool Kernel { get; init; }

        /// <summary>The last section of the writable class's relocated run (.dynamic): PT_GNU_RELRO ends on the page after it; null where there is none.</summary>
        public OutputSection? RelroEnd { get; set; }

        /// <summary>The loaded classes in address order: R, R E, RW -- a kernel's R E, R, RW.</summary>
        public IEnumerable<List<OutputSection>> Classes()
        {
            if (Kernel) { yield return Executable; yield return ReadOnly; }
            else { yield return ReadOnly; yield return Executable; }
            yield return Writable;
        }

        /// <summary>The dynamic-linking state, or null for a static link.</summary>
        public Dyn? Dyn { get; set; }

        /// <summary>A dynamic link's read-only input sections that hold a load-time address (RelocatedReadOnly): placed in .data.rel.ro.</summary>
        public HashSet<Section>? RelroInputs { get; set; }

        public List<ProgramHeader> Segments { get; } = new();
        public uint HeaderBytes { get; set; }
        /// <summary>An x86-64 image: ELF64 headers and the x86-64 relocation types.</summary>
        public bool LongMode { get; init; }
        /// <summary>Where the last laid-out byte of section content is; the tables go after it.</summary>
        public uint FileEnd { get; set; }

        public Layout(ulong loadAddress)
        {
            LoadAddress = loadAddress;
        }

        /// <summary>All output sections in file and address order, empty ones included.</summary>
        public IEnumerable<OutputSection> All()
        {
            foreach (List<OutputSection> loaded in Classes())
                foreach (OutputSection s in loaded)
                {
                    yield return s;
                }
            foreach (OutputSection s in Extra)
            {
                yield return s;
            }
            foreach (OutputSection n in Notes)
            {
                yield return n;
            }
        }

        /// <summary>The default arrangement: code and constants, then data and zeroes.</summary>
        public void ArrangeStatic()
        {
            Executable.Add(Text);
            ReadOnly.Add(ReadOnlyData);
            Writable.Add(Objects);
            Writable.Add(Numbers);
            Writable.Add(Data);
            Writable.Add(Bss);
        }

        public OutputSection For(Section s)
        {
            if (Dyn is not null && RelroInputs is not null && RelroInputs.Contains(s))
                return RelocatedConstants;
            // A static link resolves these addresses before execution. A
            // dynamic link keeps loader-writable constants ahead of .data,
            // outside __data_start.._end (the conservative static roots).
            if (s.Kind == SectionKind.Data && s.Name == ".data.rel.ro.import")
                return Dyn is null ? ReadOnlyData : RelocatedImports;
            if (s.Kind == SectionKind.Data && (s.Name == ".data.rel.ro"
                || s.Name.StartsWith(".data.rel.ro.", StringComparison.Ordinal)))
                return Dyn is null ? ReadOnlyData : RelocatedConstants;
            // THE IMAGE'S OBJECTS (Section.ObjectsName), together beside the
            // numbers: writable, for a lock writes their headers, and outside
            // the roots, for they name nothing but the image's own.
            if (s.Kind == SectionKind.Data && s.Name == Section.ObjectsName)
                return Objects;
            if (s.Kind == SectionKind.Data && s.Name == ".data.corsac.numbers")
                return Numbers;
            switch (s.Kind)
            {
                case SectionKind.Code:
                    return Text;
                case SectionKind.ReadOnlyData:
                    return ReadOnlyData;
                case SectionKind.Data:
                    return Data;
                case SectionKind.Uninitialised:
                    return Bss;
                case SectionKind.Note:
                    foreach (OutputSection n in Notes)
                    {
                        if (n.Name == s.Name)
                        {
                            return n;
                        }
                    }
                    OutputSection made = new(s.Name, SectionKind.Note);
                    Notes.Add(made);
                    return made;
                default:
                    throw new ArgumentOutOfRangeException(nameof(s), s.Kind, null);
            }
        }
    }

    // ---- Phase 1: merge sections ----------------------------------------

    /// <summary>
    /// THE CONTRACTS A LINK CONSUMES: the native ABI, the code-generation
    /// contract and the managed layouts, which say what an input was built
    /// for so that the link can refuse a mixture (TargetContract.Validate,
    /// ManagedLayoutContract.Validate, X86CodeGenerationContract.ValidateTarget).
    /// Every link checks them before it lays anything out, and that is all
    /// they are for: nothing reads them from a linked image -- a module's
    /// link takes the kernel's from the kernel's .corsac.exports
    /// (KernelExports.Table) -- and one copy per input laid end to end is no
    /// contract at all. The layouts alone were most of a small program's file.
    /// </summary>
    public static bool ConsumedContract(string sectionName)
        => sectionName is TargetContract.SectionName or X86CodeGenerationContract.SectionName or ManagedLayoutContract.SectionName;

    /// <summary>
    /// Allocated sections merge by kind, whatever they were called, so
    /// gcc's .text.startup and .rodata.str1.1 land where they belong. Notes
    /// merge by name: .corsac.meta must not be mixed with .comment.
    /// </summary>
    private static void Merge(List<Input> inputs, Layout layout, List<string> errors)
    {
        foreach (Input input in inputs)
        {
            foreach (Section s in input.Object.Sections)
            {
                // A CHECKED CONTRACT STAYS BEHIND (ConsumedContract): passed
                // over, not taken out, so the input is as fit to be validated
                // and linked again as it was before this link.
                // And a unit's public surface, read by whoever links it (PublicApi),
                // and the native names it calls (NativeLibraries.ReadSymbols).
                if (s.Kind == SectionKind.Note && (ConsumedContract(s.Name) || s.Name is PublicApi.SectionName or NativeLibraries.SymbolsSectionName))
                {
                    continue;
                }
                if (s.Align <= 0 || (s.Align & (s.Align - 1)) != 0)
                {
                    errors.Add($"section '{s.Name}' in {input.Name} has alignment {s.Align}, which is not a power of two");
                    continue;
                }
                if ((uint)s.Align > Elf.PageSize)
                {
                    errors.Add($"section '{s.Name}' in {input.Name} wants alignment {s.Align}, more than a page");
                    continue;
                }
                OutputSection output = layout.For(s);
                uint align = (uint)s.Align;
                output.Align = Math.Max(output.Align, align);
                output.Size = Elf.AlignUp(output.Size, align);
                Placed placed = new(s, output, output.Size);
                output.Parts.Add(placed);
                input.Placed.Add(placed);
                output.Size = checked(output.Size + (uint)s.Size);
            }
        }
    }

    // ---- Phase 2: resolve symbols ---------------------------------------

    private static void Resolve(List<Input> inputs, Layout layout, List<string> errors)
    {
        foreach (Input input in inputs)
        {
            foreach (Symbol sym in input.Object.Symbols)
            {
                if (!sym.IsDefined)
                {
                    if (!sym.Global)
                    {
                        errors.Add($"local symbol '{sym.Name}' in {input.Name} is undefined");
                    }
                    // An undefined global is a request, not a definition;
                    // it matters only if a relocation actually uses it.
                    continue;
                }
                Placed? placed = null;
                foreach (Placed p in input.Placed)
                {
                    if (ReferenceEquals(p.Section, sym.Section))
                    {
                        placed = p;
                        break;
                    }
                }
                if (placed is null)
                {
                    errors.Add($"symbol '{sym.Name}' in {input.Name} is in section '{sym.Section!.Name}', which that object does not contain");
                    continue;
                }
                if (sym.Offset < 0 || sym.Offset > placed.Section.Size)
                {
                    errors.Add($"symbol '{sym.Name}' in {input.Name} is at 0x{sym.Offset:x}, outside '{placed.Section.Name}'");
                    continue;
                }
                Definition def = new(input.Name, placed.Output, checked(placed.Offset + (uint)sym.Offset), sym);
                if (!sym.Global)
                {
                    if (!input.Locals.TryAdd(sym.Name, def))
                    {
                        errors.Add($"{input.Name} defines local symbol '{sym.Name}' twice");
                    }
                    continue;
                }
                if (layout.Globals.TryGetValue(sym.Name, out Definition other))
                {
                    // A LAYOUT NAME (LayoutNames) -- a closed instantiation's,
                    // defined by each unit that made it: the name is the
                    // layout, so one is all the others, and the first is kept.
                    if (sym.Section!.Name == LayoutNames.DefinedSection && other.Symbol?.Section?.Name == LayoutNames.DefinedSection) continue;
                    errors.Add($"symbol '{sym.Name}' is defined in both {other.Object} and {input.Name}");
                    continue;
                }
                layout.Globals[sym.Name] = def;
                layout.GlobalOrder.Add(sym.Name);
            }

            // Section names are implicit locals at the section's start; a
            // real symbol of the same name wins, which is why this is last.
            foreach (Placed p in input.Placed)
            {
                input.Locals.TryAdd(p.Section.Name, new Definition(input.Name, p.Output, p.Offset, null));
            }
        }
    }

    private static Definition? Lookup(Input input, Layout layout, string name)
    {
        if (input.Locals.TryGetValue(name, out Definition local))
        {
            return local;
        }
        if (layout.Globals.TryGetValue(name, out Definition global))
        {
            return global;
        }
        return null;
    }

    // ---- Phase 3: addresses ---------------------------------------------

    private static void AssignAddresses(Layout layout)
    {
        bool kernel = layout.Kernel;
        ulong page = Elf.PageSize;
        static bool Loaded(List<OutputSection> sections) => sections.Any(s => s.Size != 0);
        // R holds the headers in every image but a kernel's, so it is always
        // there; a kernel's has one only with read-only data.
        bool hasR = !kernel || Loaded(layout.ReadOnly);
        bool hasX = Loaded(layout.Executable);
        bool hasRw = Loaded(layout.Writable);
        // THE RELOCATED RUN of the writable class -- .data.rel.ro, its
        // imports, .got, .dynamic, all final once the loader has bound them
        // -- under PT_GNU_RELRO, which a loader makes read-only after binding.
        List<OutputSection> relroRun = layout.RelroEnd is null ? new()
            : layout.Writable.Take(layout.Writable.IndexOf(layout.RelroEnd) + 1).ToList();
        bool relro = hasRw && relroRun.Any(s => s.Size != 0);
        // A PT_LOAD a class, PT_GNU_STACK so the kernel maps the stack
        // non-executable, PT_GNU_RELRO, and the two the dynamic linker needs
        // when there is one.
        int segmentCount = (hasR ? 1 : 0) + (hasX ? 1 : 0) + (hasRw ? 1 : 0) + 1 + (relro ? 1 : 0);
        // The CORSAC program note has a program header of its own, and the
        // resources are a loadable segment; both are known before layout.
        if (_program is not null)
        {
            segmentCount++;
            if (_program.Resources is { Length: > 0 }) segmentCount++;
        }
        if (layout.Dyn is not null)
        {
            segmentCount++;
            if (layout.Dyn.Interpreter is not null)
            {
                segmentCount++;
            }
        }
        layout.HeaderBytes = layout.LongMode
            ? (uint)(Elf.Header64Size + segmentCount * Elf.ProgramHeader64Size)
            : (uint)(Elf.HeaderSize + segmentCount * Elf.ProgramHeaderSize);

        // The headers at file offset 0: mapped with the read-only class, which
        // starts there (ld and gdb expect them mapped) -- or, in a kernel, in
        // no segment at all, its text at the base on the file's next page.
        uint off = layout.HeaderBytes;
        ulong addr = checked(layout.LoadAddress + off);
        if (kernel)
        {
            off = checked((uint)Elf.AlignUp(off, page));
            addr = layout.LoadAddress;
        }
        ulong classAlign = kernel && ClassAlign > page ? ClassAlign : page;
        bool first = true;
        foreach (List<OutputSection> sections in layout.Classes())
        {
            bool writable = sections == layout.Writable, executable = sections == layout.Executable;
            if (!(writable ? hasRw : executable ? hasX : hasR)) continue;
            uint classOffset;
            ulong classAddr;
            if (first && !kernel)
            {
                // The read-only class from the very first byte, headers included.
                classOffset = 0;
                classAddr = layout.LoadAddress;
            }
            else if (first)
            {
                classOffset = off;
                classAddr = addr;
            }
            else
            {
                // A CLASS BEGINS A PAGE OF THE FILE AND OF MEMORY: the file
                // padded, so no page of it holds two classes and nothing is
                // mapped with another class's rights. Its address on a
                // --class-align boundary in a kernel, the writable class's on
                // --data-align's too (large pages, read-only and writable
                // sharing none).
                off = checked((uint)Elf.AlignUp(off, page));
                ulong align = classAlign;
                if (writable && WritableAlign > align) align = WritableAlign;
                addr = Elf.AlignUp(addr, align);
                classOffset = off;
                classAddr = addr;
            }
            first = false;
            uint fileEnd = off;
            ulong relroEndAddr = 0;
            foreach (OutputSection s in sections)
            {
                if (s.Size == 0)
                {
                    continue;
                }
                // (Offset and address are congruent modulo a page, so each
                // alignment moves them alike.)
                addr = Elf.AlignUp(addr, s.Align);
                off = checked((uint)Elf.AlignUp(off, s.Align));
                s.Addr = addr;
                s.FileOffset = off;
                addr = checked(addr + s.Size);
                if (s.HasBytes)
                {
                    off = checked(off + s.Size);
                    fileEnd = off;
                }
                if (writable && relro && relroRun.Contains(s) && s == relroRun.Last(r => r.Size != 0))
                {
                    // The relocated run ends on a page: what follows it stays writable.
                    addr = Elf.AlignUp(addr, page);
                    off = checked((uint)Elf.AlignUp(off, page));
                    fileEnd = off;
                    relroEndAddr = addr;
                }
            }
            off = fileEnd;
            uint flags = writable ? Elf.PfR | Elf.PfW : executable ? Elf.PfR | Elf.PfX : Elf.PfR;
            layout.Segments.Add(new ProgramHeader(Elf.PtLoad, classOffset, classAddr, fileEnd - classOffset, checked((uint)(addr - classAddr)), flags, Elf.PageSize));
            if (writable && relro)
                layout.Segments.Add(new ProgramHeader(Elf.PtGnuRelro, classOffset, classAddr, checked((uint)(relroEndAddr - classAddr)), checked((uint)(relroEndAddr - classAddr)), Elf.PfR, 1));
        }
        // The first address past everything loaded, the zeroes included.
        ulong loadedEnd = addr;

        // A CORSAC program's resources: their own read-only, non-executable
        // PT_LOAD, page aligned, so the running program reaches them by
        // address and an external reader finds them through the note.
        uint resourcesAddr = 0, resourcesSize = 0;
        if (_program is { Resources: { Length: > 0 } resources })
        {
            // A page of the file and of memory of their own, past everything
            // loaded -- the writable class's zeroes included, so above _end
            // (.bss's end): a program's break starts past them all.
            off = Elf.AlignUp(off, Elf.PageSize);
            ulong at = Elf.AlignUp(loadedEnd, Elf.PageSize);
            OutputSection res = new(".corsac.resources", SectionKind.ReadOnlyData) { Content = resources, Size = (uint)resources.Length, Align = Elf.PageSize, Addr = at, FileOffset = off };
            layout.Extra.Add(res);
            layout.Segments.Add(new ProgramHeader(Elf.PtLoad, off, at, res.Size, res.Size, Elf.PfR, Elf.PageSize));
            resourcesAddr = checked((uint)at); resourcesSize = res.Size;
            off = checked(off + res.Size);
        }
        if (_program is { } info)
        {
            byte[] bytes = CorsacNote(info, resourcesAddr, resourcesSize);
            OutputSection note = new(".note.corsac", SectionKind.Note) { Content = bytes, Size = (uint)bytes.Length, Align = 4 };
            layout.Notes.Add(note);
        }

        layout.Segments.Add(new ProgramHeader(Elf.PtGnuStack, 0, 0, 0, 0, Elf.PfR | Elf.PfW, 16));
        AddDynamicSegments(layout);

        foreach (OutputSection n in layout.Notes)
        {
            off = Elf.AlignUp(off, n.Align);
            n.FileOffset = off;
            off = checked(off + n.Size);
            // Only our own note gets a program header: a reader that has
            // only the program headers, which is every reader of a stripped
            // file, finds it through PT_NOTE. Input notes stay as they were.
            if (n.Name == ".note.corsac")
            {
                layout.Segments.Add(new ProgramHeader(Elf.PtNote, n.FileOffset, 0, n.Size, 0, Elf.PfR, n.Align));
            }
        }
        layout.FileEnd = off;
    }

    /// <summary>
    /// The symbols the linker provides, before any address exists
    /// (DefineLinkerSymbols gives their values): the collector scans statics
    /// from __data_start to _end; a kernel maps its classes by
    /// [__text_start, _etext), [__start_rodata, __end_rodata) and
    /// [_sdata, _end). Each is absolute rather than section-relative because
    /// the section it names may be empty and not emitted at all. A dynamic link has to
    /// know that this object will define them before it decides what the
    /// loader must resolve, and that decision is made two phases earlier
    /// than their values are.
    /// </summary>
    private static readonly string[] LinkerSymbols =
    {
        "__text_start", "_etext", "__data_start", "_edata", "__bss_start", "_end",
        "__start_rodata", "__end_rodata", "_sdata",
    };

    /// <summary>
    /// The two a dynamic link defines for itself, reserved with the rest so
    /// that code may NAME them: the entry stub hands its own `_DYNAMIC` to
    /// the runtime, which is how a program finds the loader's link map.
    /// </summary>
    private static readonly string[] DynamicSymbols = { "_DYNAMIC", "_GLOBAL_OFFSET_TABLE_" };

    private static void ReserveLinkerSymbols(Layout layout)
    {
        foreach (string name in LinkerSymbols)
        {
            if (layout.Globals.TryAdd(name, new Definition("the linker", null, 0, null)))
            {
                layout.GlobalOrder.Add(name);
                layout.NotExported.Add(name);
            }
        }
    }

    private static void DefineLinkerSymbols(Layout layout)
    {
        // THE EXECUTABLE CLASS WHOLE: .text, and a dynamic image's .plt
        // before it, which a mapping by [__text_start, _etext) left in no
        // range of rights at all.
        ulong textStart = layout.Text.Size != 0 ? layout.Text.Addr : layout.LoadAddress;
        ulong textEnd = textStart + layout.Text.Size;
        bool anyText = false;
        foreach (OutputSection o in layout.Executable)
        {
            if (o.Size == 0) continue;
            if (!anyText || o.Addr < textStart) textStart = o.Addr;
            if (!anyText || o.Addr + o.Size > textEnd) textEnd = o.Addr + o.Size;
            anyText = true;
        }
        // With no .data, the RW segment begins at .bss; with neither, the
        // statics range is empty and the collector scans nothing -- empty AT
        // THE IMAGE'S END, which _end is: the last loaded byte, past the
        // read-only class and whatever of the writable one (the numbers, the
        // image's objects) holds no statics. Empty at the end of text, it
        // put _end below two classes a kernel's span is measured over.
        ulong imageEnd = textEnd;
        foreach (OutputSection o in layout.Executable.Concat(layout.ReadOnly).Concat(layout.Writable))
            if (o.Size != 0 && o.Addr + o.Size > imageEnd) imageEnd = o.Addr + o.Size;
        ulong dataStart = layout.Data.Size != 0 ? layout.Data.Addr : layout.Bss.Size != 0 ? layout.Bss.Addr : imageEnd;
        ulong dataEnd = layout.Data.Size != 0 ? layout.Data.Addr + layout.Data.Size : dataStart;
        ulong bssStart = layout.Bss.Size != 0 ? layout.Bss.Addr : dataEnd;
        ulong end = layout.Bss.Size != 0 ? layout.Bss.Addr + layout.Bss.Size : dataEnd;
        // THE CLASSES' BOUNDS, for a kernel that maps each with its own
        // rights (W^X): the read-only class's first section's byte and the
        // byte past its last, the writable class's first byte. They bound
        // the sections: in an image that is no kernel, the R PT_LOAD begins
        // with the ELF and program headers, below __start_rodata -- Linux's names
        // (include/asm-generic/sections.h: [__start_rodata, __end_rodata)
        // the read-only data, _sdata the start of data). __data_start is
        // not the writable class's start: the image's objects and numbers
        // come first, outside the statics range. A class with nothing in it
        // is empty where the next begins: no read-only class is
        // [_sdata, _sdata), no writable one begins at _end.
        ulong writableStart = end;
        foreach (OutputSection o in layout.Writable)
            if (o.Size != 0 && o.Addr < writableStart) writableStart = o.Addr;
        ulong readOnlyStart = writableStart, readOnlyEnd = writableStart;
        bool anyReadOnly = false;
        foreach (OutputSection o in layout.ReadOnly)
        {
            if (o.Size == 0) continue;
            if (!anyReadOnly || o.Addr < readOnlyStart) readOnlyStart = o.Addr;
            if (!anyReadOnly || o.Addr + o.Size > readOnlyEnd) readOnlyEnd = o.Addr + o.Size;
            anyReadOnly = true;
        }
        (string Name, ulong Value)[] provided =
        {
            ("__text_start", textStart),
            ("_etext", textEnd),
            ("__data_start", dataStart),
            ("_edata", dataEnd),
            ("__bss_start", bssStart),
            ("_end", end),
            ("__start_rodata", readOnlyStart),
            ("__end_rodata", readOnlyEnd),
            ("_sdata", writableStart),
        };
        foreach ((string name, ulong value) in provided)
        {
            if (layout.Globals.TryAdd(name, new Definition("the linker", null, value, null)))
            {
                layout.GlobalOrder.Add(name);
            }
            else if (layout.NotExported.Contains(name))
            {
                // Reserved before the addresses existed; this is the value.
                layout.Globals[name] = new Definition("the linker", null, value, null);
            }
        }
    }

    // ---- Phase 4: relocations -------------------------------------------

    private static void Relocate(List<Input> inputs, Layout layout, List<string> errors)
    {
        foreach (Input input in inputs)
        {
            foreach (Placed p in input.Placed)
            {
                foreach (Relocation r in p.Section.Relocs)
                {
                    string where = $"{input.Name} ({p.Section.Name}+0x{r.Offset:x})";
                    if (p.Section.Kind == SectionKind.Uninitialised)
                    {
                        errors.Add($"relocation in a section with no contents: {where}");
                        continue;
                    }
                    int fieldBytes = r.Kind == RelocKind.Abs64 ? 8 : 4;
                    if (r.Offset < 0 || r.Offset + fieldBytes > p.Bytes.Count)
                    {
                        errors.Add($"relocation outside its section: {where}");
                        continue;
                    }
                    long value;
                    long place = (long)(p.Output.Addr + p.Offset + (uint)r.Offset);
                    if (r.Kind == RelocKind.MetaRef && layout.Dyn is null)
                    {
                        // A METADATA REFERENCE in an image of one: its target is
                        // here or nowhere (DescriptorLayout), its distance from
                        // the word's anchor, which is the place less the word's
                        // pending distance past it.
                        Definition? meta = Lookup(input, layout, r.Symbol);
                        if (meta is null)
                        {
                            errors.Add($"undefined symbol '{r.Symbol}' referenced from {where}");
                            continue;
                        }
                        if (!MetaValue(p, r, (long)meta.Value.Address + r.Addend, place, layout.LongMode, where, errors, out int meant)) continue;
                        p.Bytes.WriteInt32(r.Offset, meant);
                        continue;
                    }
                    if (layout.Dyn is not null)
                    {
                        if (!DynamicValue(input, layout, p, r, place, where, errors, out value))
                        {
                            continue;
                        }
                        if (layout.LongMode)
                        {
                            // Eight bytes for an address in data; a 32-bit
                            // field otherwise, unsigned only for Abs32.
                            if (r.Kind == RelocKind.Abs64)
                            {
                                p.Bytes.WriteInt64(r.Offset, value);
                                continue;
                            }
                            bool fits64 = r.Kind == RelocKind.Abs32
                                ? value >= 0 && value <= uint.MaxValue
                                : value >= int.MinValue && value <= int.MaxValue;
                            if (!fits64)
                            {
                                errors.Add($"relocation overflow: '{r.Symbol}' from {where} gives 0x{value:x}");
                                continue;
                            }
                            p.Bytes.WriteUInt32(r.Offset, unchecked((uint)value));
                            continue;
                        }
                    }
                    else if (layout.LongMode)
                    {
                        // R_X86_64_64, R_X86_64_32, R_X86_64_PC32 and
                        // R_X86_64_PLT32 -- the last a direct call in a
                        // static link, as on i386. No wrapping: a 32-bit
                        // absolute address in the small model is a real
                        // address below 4 GiB, and one that is not is an
                        // overflow to report, not a sum to reduce.
                        Definition? d = Lookup(input, layout, r.Symbol);
                        if (d is null)
                        {
                            errors.Add($"undefined symbol '{r.Symbol}' referenced from {where}");
                            continue;
                        }
                        value = (long)d.Value.Address + r.Addend;
                        switch (r.Kind)
                        {
                            case RelocKind.Abs64:
                                p.Bytes.WriteInt64(r.Offset, value);
                                continue;
                            case RelocKind.Abs32:
                                if (value < 0 || value > uint.MaxValue)
                                {
                                    errors.Add($"relocation overflow: '{r.Symbol}' is not below 4 GiB for {where}");
                                    continue;
                                }
                                p.Bytes.WriteUInt32(r.Offset, (uint)value);
                                continue;
                            case RelocKind.Abs32S:
                                // Sign-extended: the bottom 2 GiB or the top 2 GiB.
                                if (value < int.MinValue || value > int.MaxValue)
                                {
                                    errors.Add($"relocation overflow: '{r.Symbol}' is neither in the bottom nor the top 2 GiB, for {where}'s sign-extended field");
                                    continue;
                                }
                                p.Bytes.WriteInt32(r.Offset, (int)value);
                                continue;
                            case RelocKind.Rel32:
                            case RelocKind.Plt32:
                                value -= place;
                                if (value < int.MinValue || value > int.MaxValue)
                                {
                                    errors.Add($"relocation overflow: '{r.Symbol}' is out of reach of {where}");
                                    continue;
                                }
                                p.Bytes.WriteInt32(r.Offset, (int)value);
                                continue;
                            default:
                                errors.Add($"{r.Kind} relocation against '{r.Symbol}' from {where} has no x86-64 static form");
                                continue;
                        }
                    }
                    else
                    {
                        switch (r.Kind)
                        {
                            case RelocKind.Abs32:
                            case RelocKind.Rel32:
                            case RelocKind.Plt32:
                            {
                                Definition? d = Lookup(input, layout, r.Symbol);
                                if (d is null)
                                {
                                    errors.Add($"undefined symbol '{r.Symbol}' referenced from {where}");
                                    continue;
                                }
                                // Statically, a PLT call is a direct call: there
                                // is no other object for the PLT to reach.
                                value = (long)d.Value.Address + r.Addend;
                                if (r.Kind != RelocKind.Abs32)
                                {
                                    value -= place;
                                }
                                break;
                            }
                            default:
                                errors.Add($"{r.Kind} relocation against '{r.Symbol}' from {where} needs a GOT, which a static link does not build");
                                continue;
                        }
                    }
                    // R_386_32 is a 32-bit addition, and it wraps like one.
                    // A kernel linked at 0xC0100000 whose entry stub wants a
                    // physical address writes `label - 0xC0000000`, which
                    // reaches the assembler as the label plus a large positive
                    // addend; the sum is over 4 GiB and comes back round to
                    // the address that was meant. The instruction holding it
                    // will do exactly this, so the linker does it too.
                    if (r.Kind == RelocKind.Abs32)
                    {
                        value = unchecked((uint)value);
                    }
                    bool fits = r.Kind == RelocKind.Abs32
                        ? value >= 0 && value <= uint.MaxValue
                        : value >= int.MinValue && value <= int.MaxValue;
                    if (!fits)
                    {
                        errors.Add($"relocation overflow: '{r.Symbol}'{(r.Addend >= 0 ? "+" : "")}{r.Addend} from {where} gives 0x{value:x}");
                        continue;
                    }
                    p.Bytes.WriteUInt32(r.Offset, unchecked((uint)value));
                }
            }
        }
    }

    /// <summary>
    /// A METADATA REFERENCE'S VALUE: `target` (the symbol plus its addend, or
    /// the slot or stub that stands for it, plus 1 for a slot) less the
    /// word's anchor, which is the place less the word's pending distance
    /// past it (DescriptorLayout.Pending). An i386 image wraps, as the add
    /// that reads it does; a long-mode one refuses what a 32-bit word cannot
    /// reach.
    /// </summary>
    private static bool MetaValue(Placed p, Relocation r, long target, long place, bool longMode, string where, List<string> errors, out int meant)
    {
        meant = 0;
        int pending = p.Bytes.ReadInt32(r.Offset);
        if ((pending & 3) == 3)
        {
            errors.Add($"a metadata word of no field kind at {where}");
            return false;
        }
        long value = target + DescriptorLayout.DistanceOf(pending) - place;
        if (!longMode)
        {
            meant = unchecked((int)value);
            return true;
        }
        if (value < int.MinValue || value > int.MaxValue)
        {
            errors.Add($"relocation overflow: '{r.Symbol}' is out of a 32-bit metadata reference's reach of {where}");
            return false;
        }
        meant = (int)value;
        return true;
    }

    // ---- Phase 5: emit ---------------------------------------------------

    private static ElfBuffer Emit(List<Input> inputs, Layout layout, uint entry, ushort fileType)
    {
        List<OutputSection> present = Present(layout);

        StringTable strtab = new();
        ChunkedList<SymbolEntry> symbols = BuildSymbolTable(inputs, layout, present, strtab);

        StringTable shstrtab = new();
        List<SectionHeader> headers = new() { default };
        foreach (OutputSection s in present)
        {
            (uint type, uint flags) = Elf.SectionTypeAndFlags(s.Kind);
            uint link = 0;
            if (s.LinkTo is not null)
            {
                foreach (OutputSection t in present)
                {
                    if (t.Name == s.LinkTo)
                    {
                        link = (uint)t.Index;
                    }
                }
            }
            // sh_info of .dynsym is the index of its first global, which for
            // a table with only the null symbol local is always one.
            uint info = s.Name == ".dynsym" ? 1u : 0u;
            headers.Add(new SectionHeader(shstrtab.Add(s.Name), s.TypeOverride ?? type, flags, checked((uint)s.Addr), s.FileOffset, s.Size, link, info, s.Align, s.EntSize));
        }
        uint symtabName = shstrtab.Add(".symtab");
        uint strtabName = shstrtab.Add(".strtab");
        uint shstrtabName = shstrtab.Add(".shstrtab");

        ElfBuffer b = new();
        Elf.WriteHeader(b, fileType, entry, Elf.HeaderSize, 0, (ushort)layout.Segments.Count, 0, 0);
        foreach (ProgramHeader ph in layout.Segments)
        {
            ph.WriteTo(b, layout.LoadBias);
        }
        foreach (OutputSection s in present)
        {
            if (!s.HasBytes)
            {
                continue;
            }
            b.PadTo(s.FileOffset);
            if (s.Content is not null)
            {
                b.Bytes(s.Content);
                continue;
            }
            foreach (Placed p in s.Parts)
            {
                b.PadTo(s.FileOffset + p.Offset);
                b.Take(p.Bytes);
            }
        }
        b.PadTo(layout.FileEnd);

        int firstGlobal = 0;
        for (int i = 0; i < symbols.Count; i++)
        {
            if (symbols[i].Bind == Elf.StbLocal)
            {
                firstGlobal = i + 1;
            }
        }
        {
            uint at = b.AlignTo(4);
            foreach (SymbolEntry e in symbols)
            {
                e.WriteTo(b);
            }
            headers.Add(new SectionHeader(symtabName, Elf.ShtSymTab, 0, 0, at, (uint)(symbols.Count * Elf.SymbolSize), (uint)(headers.Count + 1), (uint)firstGlobal, 4, Elf.SymbolSize));
        }
        {
            headers.Add(new SectionHeader(strtabName, Elf.ShtStrTab, 0, 0, (uint)b.Length, (uint)strtab.Length, 0, 0, 1, 0));
            strtab.WriteTo(b);
        }
        {
            byte[] bytes = shstrtab.ToArray();
            headers.Add(new SectionHeader(shstrtabName, Elf.ShtStrTab, 0, 0, (uint)b.Length, (uint)bytes.Length, 0, 0, 1, 0));
            b.Bytes(bytes);
        }
        uint shoff = b.AlignTo(4);
        foreach (SectionHeader h in headers)
        {
            h.WriteTo(b);
        }

        // THE HEADER'S LAST FIELDS PATCHED INTO THE CHUNKS, and the image
        // handed back as them: flattened into one array it was a request for
        // the whole image's size in one run of a 32-bit address space, which
        // the native link of the compiler itself could not get.
        b.PatchU32(32, shoff);
        b.PatchU16(48, (ushort)headers.Count);
        b.PatchU16(50, (ushort)(headers.Count - 1));
        return b;
    }

    /// <summary>
    /// The same image as ELF64 for x86-64: the header, program headers,
    /// section headers and symbols at their 64-bit sizes, everything else --
    /// the layout, the section contents, the tables' order -- as Emit writes it.
    /// </summary>
    private static ElfBuffer Emit64(List<Input> inputs, Layout layout, ulong entry, ushort fileType = Elf.TypeExec)
    {
        List<OutputSection> present = Present(layout);

        StringTable strtab = new();
        ChunkedList<SymbolEntry> symbols = BuildSymbolTable(inputs, layout, present, strtab);

        StringTable shstrtab = new();
        List<(uint Name, uint Type, ulong Flags, ulong Addr, ulong Offset, ulong Size, uint Link, uint Info, ulong Align, ulong EntSize)> headers = new() { default };
        foreach (OutputSection s in present)
        {
            (uint type, uint flags) = Elf.SectionTypeAndFlags(s.Kind);
            uint link = 0;
            if (s.LinkTo is not null)
            {
                foreach (OutputSection t in present)
                {
                    if (t.Name == s.LinkTo)
                    {
                        link = (uint)t.Index;
                    }
                }
            }
            // sh_info of .dynsym is the index of its first global; the RELA
            // tables' is the section they apply to, which for .rela.plt is
            // the GOT and for .rela.dyn is several, so none.
            uint info = s.Name == ".dynsym" ? 1u : 0u;
            headers.Add((shstrtab.Add(s.Name), s.TypeOverride ?? type, flags, s.Addr, s.FileOffset, s.Size, link, info, s.Align, s.EntSize));
        }
        uint symtabName = shstrtab.Add(".symtab");
        uint strtabName = shstrtab.Add(".strtab");
        uint shstrtabName = shstrtab.Add(".shstrtab");

        ElfBuffer b = new();
        b.Bytes(Elf.Magic);
        b.U8(Elf.Class64);
        b.U8(Elf.Data2Lsb);
        b.U8(Elf.VersionCurrent);
        b.U8(Elf.OsAbiSysV);
        b.U8(0);
        b.Zeros(7);
        b.U16(fileType);
        b.U16(Elf.MachineX86_64);
        b.U32(Elf.VersionCurrent);
        b.U64(entry);
        b.U64(Elf.Header64Size);          // e_phoff
        b.U64(0);                         // e_shoff, patched below
        b.U32(0);                         // e_flags
        b.U16(Elf.Header64Size);
        b.U16(Elf.ProgramHeader64Size);
        b.U16((ushort)layout.Segments.Count);
        b.U16(Elf.SectionHeader64Size);
        b.U16(0);                         // e_shnum, patched below
        b.U16(0);                         // e_shstrndx, patched below
        foreach (ProgramHeader ph in layout.Segments)
        {
            b.U32(ph.Type);
            b.U32(ph.Flags);
            b.U64(ph.Offset);
            b.U64(ph.VAddr);
            b.U64(ph.Type == Elf.PtLoad ? ph.VAddr - layout.LoadBias : ph.VAddr);
            b.U64(ph.FileSize);
            b.U64(ph.MemSize);
            b.U64(ph.Align);
        }
        foreach (OutputSection s in present)
        {
            if (!s.HasBytes)
            {
                continue;
            }
            b.PadTo(s.FileOffset);
            if (s.Content is not null)
            {
                b.Bytes(s.Content);
                continue;
            }
            foreach (Placed p in s.Parts)
            {
                b.PadTo(s.FileOffset + p.Offset);
                b.Take(p.Bytes);
            }
        }
        b.PadTo(layout.FileEnd);

        int firstGlobal = 0;
        for (int i = 0; i < symbols.Count; i++)
        {
            if (symbols[i].Bind == Elf.StbLocal)
            {
                firstGlobal = i + 1;
            }
        }
        {
            uint at = b.AlignTo(8);
            foreach (SymbolEntry e in symbols)
            {
                b.U32(e.Name);
                b.U8(e.Info);
                b.U8(e.Other);
                b.U16(e.Shndx);
                b.U64(e.Value);
                b.U64(e.Size);
            }
            headers.Add((symtabName, Elf.ShtSymTab, 0, 0, at, (ulong)(symbols.Count * Elf.Symbol64Size), (uint)(headers.Count + 1), (uint)firstGlobal, 8, Elf.Symbol64Size));
        }
        {
            headers.Add((strtabName, Elf.ShtStrTab, 0, 0, (ulong)b.Length, (ulong)strtab.Length, 0, 0, 1, 0));
            strtab.WriteTo(b);
        }
        {
            byte[] bytes = shstrtab.ToArray();
            headers.Add((shstrtabName, Elf.ShtStrTab, 0, 0, (ulong)b.Length, (ulong)bytes.Length, 0, 0, 1, 0));
            b.Bytes(bytes);
        }
        uint shoff = b.AlignTo(8);
        foreach (var h in headers)
        {
            b.U32(h.Name);
            b.U32(h.Type);
            b.U64(h.Flags);
            b.U64(h.Addr);
            b.U64(h.Offset);
            b.U64(h.Size);
            b.U32(h.Link);
            b.U32(h.Info);
            b.U64(h.Align);
            b.U64(h.EntSize);
        }

        b.PatchU64(40, shoff);
        b.PatchU16(60, (ushort)headers.Count);
        b.PatchU16(62, (ushort)(headers.Count - 1));
        return b;
    }

    /// <summary>
    /// The sections that will be in the output, numbered as they will be.
    /// Called before the dynamic tables are filled, since a dynamic symbol
    /// names the section it is defined in, and again by the emitter.
    /// </summary>
    private static List<OutputSection> Present(Layout layout)
    {
        List<OutputSection> present = new();
        foreach (OutputSection s in layout.All())
        {
            if (s.Size != 0)
            {
                s.Index = present.Count + 1;
                present.Add(s);
            }
        }
        return present;
    }

    /// <summary>
    /// The executable's symbol table, for gdb and nm: every object's locals
    /// (a static function is still a function one wants to see in a
    /// backtrace), then the globals. Nothing here is needed to run.
    /// </summary>
    // A whole program's symbols, and their names in strtab: chunks, not a
    // doubling list and an array copied out of one at the end.
    private static ChunkedList<SymbolEntry> BuildSymbolTable(List<Input> inputs, Layout layout, List<OutputSection> present, StringTable strtab)
    {
        ChunkedList<SymbolEntry> symbols = new() { default };
        foreach (OutputSection s in present)
        {
            symbols.Add(new SymbolEntry(0, s.Addr, 0, SymbolEntry.MakeInfo(Elf.StbLocal, Elf.SttSection), 0, (ushort)s.Index));
        }
        foreach (Input input in inputs)
        {
            foreach (Symbol sym in input.Object.Symbols)
            {
                if (sym.Global || !input.Locals.TryGetValue(sym.Name, out Definition d) || d.Symbol is null)
                {
                    continue;
                }
                // AN EXECUTABLE NAMES ITS CODE, NOT EVERY CONSTANT: a local
                // string, table or literal is found by address and nothing
                // reads its name -- faults are named by the frame tables -- and
                // they were half the compiler's symbol table. Functions, type
                // descriptors and the runtime's own tables stay. So does a
                // local VARIABLE, in data or bss: a C file's static counter is
                // what one looks for in a debugger, and the compiler's objects
                // hold a few dozen of them against ten thousand constants.
                // (A literal is a constant though it lies in writable pages,
                // with the image's objects: its input section says so,
                // Section.ContentsReadOnly.)
                if (!sym.IsFunction && !KeepsLocalName(sym.Name)
                    && (d.Section?.Kind is not (SectionKind.Data or SectionKind.Uninitialised) || sym.Section?.ContentsReadOnly == true))
                {
                    continue;
                }
                symbols.Add(Entry(sym.Name, d, Elf.StbLocal, strtab));
            }
        }
        foreach (string name in layout.GlobalOrder)
        {
            symbols.Add(Entry(name, layout.Globals[name], Elf.StbGlobal, strtab));
        }
        return symbols;
    }

    private static SymbolEntry Entry(string name, Definition d, byte bind, StringTable strtab)
    {
        byte type = d.Symbol is null ? Elf.SttNoType : Elf.SymbolType(d.Symbol);
        uint size = d.Symbol is null ? 0 : (uint)Math.Clamp(d.Symbol.Size, 0, uint.MaxValue);
        // A symbol in an empty (hence unemitted) section has nowhere to point but ABS.
        ushort shndx = d.Section is null || d.Section.Index == 0 ? Elf.ShnAbs : (ushort)d.Section.Index;
        return new SymbolEntry(strtab.Add(name), d.Address, size, SymbolEntry.MakeInfo(bind, type), 0, shndx);
    }

    /// <summary>A local data symbol an executable's table keeps: a type's descriptor or interface table, or the runtime's own.</summary>
    private static bool KeepsLocalName(string name)
        => name.StartsWith("__", StringComparison.Ordinal)
           || name.Length > 2 && name[1] == '_' && name[0] is 't' or 'i' or 'q' or 'v' or 'b';
}
