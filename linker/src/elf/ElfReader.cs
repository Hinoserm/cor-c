#nullable enable
using System.Buffers.Binary;
using Corsac.Lang.Ir;

namespace Corsac.Lang.Elf;

/// <summary>
/// Reads a relocatable ELF32 i386 object -- ours, or one from gcc/as --
/// into the in-memory form the linker consumes. The inverse of
/// <see cref="ElfWriter"/>: what it wrote reads back to an object that
/// writes to the same bytes.
///
/// What it refuses, it refuses loudly: an unknown relocation type, a
/// common symbol, an absolute symbol, an allocated section of a type we do
/// not lay out. Silently dropping any of those would produce an executable
/// that is wrong in a way nobody would find quickly.
/// </summary>
public static class ElfReader
{
    /// <summary>
    /// A linked image's dynamic tables, read through its section headers
    /// from either class: an i386 image (ELF32) or an x86-64 one (ELF64).
    /// Everything this reads is a file a linker wrote -- this one or GNU ld
    /// -- and section headers are the simpler road to the same tables than
    /// PT_DYNAMIC.
    /// </summary>
    private sealed class DynamicView
    {
        public readonly List<(string Name, ushort Shndx, ulong Value)> Symbols = new();
        public readonly List<(long Tag, ulong Value)> Entries = new();
        public ReadOnlyMemory<byte> Strings = ReadOnlyMemory<byte>.Empty;
        public ulong LowAddress = ulong.MaxValue;
        /// <summary>Each PT_LOAD: its file offset, address and file size.</summary>
        public readonly List<(ulong Offset, ulong Address, ulong FileSize)> Loads = new();
        public bool HasDynamic;

        public string Text(ulong at, string what) => StringTable.Read(Strings.Span, checked((uint)at), what);

        public static DynamicView Read(byte[] bytes)
        {
            ArgumentNullException.ThrowIfNull(bytes);
            ReadOnlySpan<byte> f = bytes;
            if (f.Length < Elf.HeaderSize || !f[..4].SequenceEqual(Elf.Magic) || f[5] != Elf.Data2Lsb
                || (f[4] != Elf.Class32 && f[4] != Elf.Class64))
            {
                throw new ElfFormatException("not a little-endian ELF file");
            }
            bool wide = f[4] == Elf.Class64;
            if (wide && f.Length < Elf.Header64Size) throw new ElfFormatException("ELF64 header is truncated");
            ulong Word(int at) => wide ? BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(at)) : BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at));
            ulong phoff = wide ? Word(32) : Word(28);
            ulong shoff = wide ? Word(40) : Word(32);
            int phent = wide ? Elf.ProgramHeader64Size : Elf.ProgramHeaderSize;
            int shent = wide ? Elf.SectionHeader64Size : Elf.SectionHeaderSize;
            ushort phnum = BinaryPrimitives.ReadUInt16LittleEndian(f[(wide ? 56 : 44)..]);
            ushort shnum = BinaryPrimitives.ReadUInt16LittleEndian(f[(wide ? 60 : 48)..]);
            DynamicView view = new();
            for (int i = 0; i < phnum; i++)
            {
                int at = checked((int)phoff + i * phent);
                if (at + phent > f.Length) break;
                if (BinaryPrimitives.ReadUInt32LittleEndian(f[at..]) != Elf.PtLoad) continue;
                ulong vaddr = wide ? Word(at + 16) : Word(at + 8);
                view.LowAddress = Math.Min(view.LowAddress, vaddr);
                view.Loads.Add((wide ? Word(at + 8) : Word(at + 4), vaddr, wide ? Word(at + 32) : Word(at + 16)));
            }
            if (view.LowAddress == ulong.MaxValue) view.LowAddress = 0;

            // (type, offset, size, link) of every section.
            List<(uint Type, ulong Offset, ulong Size, uint Link)> sections = new();
            for (int i = 0; i < shnum && shoff != 0; i++)
            {
                int at = checked((int)shoff + i * shent);
                if (at + shent > f.Length) throw new ElfFormatException("section headers run past the end of the file");
                uint type = BinaryPrimitives.ReadUInt32LittleEndian(f[(at + 4)..]);
                sections.Add(wide
                    ? (type, Word(at + 24), Word(at + 32), BinaryPrimitives.ReadUInt32LittleEndian(f[(at + 40)..]))
                    : (type, Word(at + 16), Word(at + 20), BinaryPrimitives.ReadUInt32LittleEndian(f[(at + 24)..])));
            }
            ReadOnlySpan<byte> Content((uint Type, ulong Offset, ulong Size, uint Link) s)
            {
                if (s.Offset + s.Size > (ulong)bytes.Length) throw new ElfFormatException("a section runs past the end of the file");
                return bytes.AsSpan((int)s.Offset, (int)s.Size);
            }
            int dynsym = sections.FindIndex(s => s.Type == Elf.ShtDynSym);
            int dynamic = sections.FindIndex(s => s.Type == Elf.ShtDynamic);
            int strings = dynsym >= 0 ? (int)sections[dynsym].Link : dynamic >= 0 ? (int)sections[dynamic].Link : 0;
            if (strings > 0 && strings < sections.Count) view.Strings = Content(sections[strings]).ToArray();
            if (dynsym >= 0 && strings > 0)
            {
                ReadOnlySpan<byte> table = Content(sections[dynsym]);
                int size = wide ? Elf.Symbol64Size : Elf.SymbolSize;
                for (int at = 0; at + size <= table.Length; at += size)
                {
                    uint name = BinaryPrimitives.ReadUInt32LittleEndian(table[at..]);
                    ushort shndx = BinaryPrimitives.ReadUInt16LittleEndian(table[(at + (wide ? 6 : 14))..]);
                    ulong value = wide ? BinaryPrimitives.ReadUInt64LittleEndian(table[(at + 8)..]) : BinaryPrimitives.ReadUInt32LittleEndian(table[(at + 4)..]);
                    if (name == 0) continue;
                    view.Symbols.Add((view.Text(name, ".dynsym"), shndx, value));
                }
            }
            if (dynamic >= 0)
            {
                view.HasDynamic = true;
                ReadOnlySpan<byte> table = Content(sections[dynamic]);
                int size = wide ? 16 : 8;
                for (int at = 0; at + size <= table.Length; at += size)
                {
                    long tag = wide ? BinaryPrimitives.ReadInt64LittleEndian(table[at..]) : BinaryPrimitives.ReadInt32LittleEndian(table[at..]);
                    ulong value = wide ? BinaryPrimitives.ReadUInt64LittleEndian(table[(at + 8)..]) : BinaryPrimitives.ReadUInt32LittleEndian(table[(at + 4)..]);
                    if (tag == Elf.DtNull) break;
                    view.Entries.Add((tag, value));
                }
            }
            return view;
        }
    }

    /// <summary>
    /// The name a shared object calls itself: its DT_SONAME, or null if it
    /// has none or is not a shared object at all. A stripped-to-the-segments
    /// library answers null and the caller falls back to the file name,
    /// which is what the loader would have looked for anyway.
    /// </summary>
    public static string? SoNameOf(byte[] bytes) => Whole(() => SoNameIn(bytes));

    private static string? SoNameIn(byte[] bytes)
    {
        DynamicView view = DynamicView.Read(bytes);
        foreach ((long tag, ulong value) in view.Entries)
        {
            if (tag == Elf.DtSoName) return view.Text(value, "DT_SONAME");
        }
        return null;
    }

    /// <summary>
    /// Every name a shared object DEFINES, out of its .dynsym: what a
    /// consumer must not compile a second copy of, and what it may leave
    /// for the loader to supply.
    /// </summary>
    public static List<string> ExportsOf(byte[] bytes) => Whole(() => DynamicNames(bytes, defined: true));

    /// <summary>Names the dynamic loader must resolve from other images.</summary>
    public static List<string> ImportsOf(byte[] bytes) => Whole(() => DynamicNames(bytes, defined: false));

    /// <summary>
    /// A shared object's dynamic parts read whole, or ElfFormatException: a
    /// file cut short runs the reader off the end of its bytes (an index or a
    /// slice out of range), and an offset past what a word holds overflows a
    /// checked conversion. Callers catch the reader's own exception alone;
    /// they once caught the first two as well, and with them any fault of
    /// any code they called, taken for a bad file. What is wrapped here is
    /// only this reader's parsing of bytes -- though the image the linker has
    /// just written is read through it too (ObjectLinkCommand), so a bad
    /// offset of its own making is reported as a bad ELF, naming the fault.
    /// </summary>
    private static T Whole<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentOutOfRangeException or OverflowException)
        {
            throw new ElfFormatException("ELF image cut short or out of range: " + e.Message);
        }
    }

    /// <summary>
    /// What a linked shared object says about itself, for prebinding: its
    /// soname, the libraries it needs, its checksum tag, the lowest address
    /// it was laid out at, and every symbol it exports with its address.
    /// </summary>
    public sealed record SharedImageInfo(string? Soname, List<string> Needed, uint Checksum, uint LowAddress, Dictionary<string, uint> Exports);

    public static SharedImageInfo ReadSharedImage(byte[] bytes) => Whole(() => SharedImageIn(bytes));

    /// <summary>Whether a shared object is one this toolchain linked (DT_CORSAC_IMAGE).</summary>
    public static bool IsCorsacImage(byte[] bytes) => Whole(() => DynamicView.Read(bytes).Entries.Any(e => e.Tag == Elf.DtCorsacImage));

    /// <summary>
    /// The `count` bytes at the address a shared object exports `name` at,
    /// from the file (a PT_LOAD's bytes); null when it exports no such name
    /// or the bytes are not in the file.
    /// </summary>
    public static byte[]? ExportedBytes(byte[] bytes, string name, int count) => Whole(() =>
    {
        DynamicView view = DynamicView.Read(bytes);
        foreach ((string symbol, ushort shndx, ulong value) in view.Symbols)
        {
            if (symbol != name || shndx == Elf.ShnUndef) continue;
            foreach ((ulong offset, ulong address, ulong size) in view.Loads)
                if (value >= address && value + (ulong)count <= address + size)
                    return bytes.AsSpan(checked((int)(offset + (value - address))), count).ToArray();
        }
        return (byte[]?)null;
    });

    private static SharedImageInfo SharedImageIn(byte[] bytes)
    {
        DynamicView view = DynamicView.Read(bytes);
        Dictionary<string, uint> exports = new(StringComparer.Ordinal);
        foreach ((string name, ushort shndx, ulong value) in view.Symbols)
        {
            if (shndx != Elf.ShnUndef && value <= uint.MaxValue) exports.TryAdd(name, (uint)value);
        }
        List<string> needed = new();
        string? soname = null;
        uint checksum = 0;
        foreach ((long tag, ulong value) in view.Entries)
        {
            if (tag == Elf.DtNeeded) needed.Add(view.Text(value, ".dynstr"));
            else if (tag == Elf.DtSoName) soname = view.Text(value, ".dynstr");
            else if (tag == Elf.DtCorsacChecksum) checksum = (uint)value;
        }
        // An image laid out above 4 GiB has no preferred address prebinding can use.
        uint low = view.LowAddress <= uint.MaxValue ? (uint)view.LowAddress : 0;
        return new SharedImageInfo(soname, needed, checksum, low, exports);
    }

    private static List<string> DynamicNames(byte[] bytes, bool defined)
    {
        List<string> names = new();
        foreach ((string name, ushort shndx, _) in DynamicView.Read(bytes).Symbols)
        {
            if ((shndx != Elf.ShnUndef) == defined) names.Add(name);
        }
        return names;
    }

    /// <summary>The file ReadObjectFile is reading, on this thread: its IR sections are left there.</summary>
    [ThreadStatic] internal static string? BackingPath;
    /// <summary>And the handle it reads through, which the sections it leaves there keep (Section.Backing).</summary>
    [ThreadStatic] internal static Microsoft.Win32.SafeHandles.SafeFileHandle? BackingHandle;
    /// <summary>Whether a section took BackingHandle, which then stays open with it.</summary>
    [ThreadStatic] internal static bool BackingTaken;

    /// <summary>A read for what a unit backend needs of its input (ReadObjectMetadata): no code, no data, no relocations of either.</summary>
    [ThreadStatic] private static bool MetadataOnly;

    /// <summary>
    /// WHAT A UNIT BACKEND READS OF ITS INPUT: the symbols, the notes and the
    /// IR, left in the file (ReadObjectFile with leaveInFile), and none of the
    /// code or data or their relocations -- the backend makes those again
    /// from the IR, and a unit holding the class library carried millions of
    /// relocations it never looked at, held in memory beside everything else.
    /// Each code and data section is there, its size and no bytes, for the
    /// symbols naming it.
    /// </summary>
    public static ObjectFile ReadObjectMetadata(string path)
    {
        MetadataOnly = true;
        try
        {
            ObjectFile obj = ReadObjectFile(path, leaveInFile: true);
            obj.NativeOmitted = true;
            return obj;
        }
        finally { MetadataOnly = false; }
    }

    /// <summary>
    /// WHAT A LINK LEAVES IN THE FILE: a unit's IR, and the notes the link
    /// reads once or twice and takes out before the image is laid out -- the
    /// lifetime and region hints, the managed layouts, the coalescing
    /// contract, the interrupt checks' facts. Held in memory, the compiler's
    /// own link kept 170 MB of notes, half of what its objects took, from
    /// the first phase to the last -- and 512 MB more of interrupt facts,
    /// for a program with no interrupt handler. AND THE CODE AND DATA, which
    /// a link reads in a few places before it lays them out (Section.Bytes
    /// brings one in, Section.ReadAt reads a word where it is): held from the
    /// first phase, they were 175 MB of the compiler's own link.
    /// </summary>
    internal static bool LeftInFile(string name, SectionKind kind)
        => kind is SectionKind.Code or SectionKind.ReadOnlyData or SectionKind.Data || name is Corsac.Lang.Lto.IrArchive.SectionName or Corsac.Lang.Lto.LifetimeHints.SectionName or Corsac.Lang.Lto.HeapRecords.SectionName
            or Corsac.Lang.Lto.RegionHints.SectionName or Corsac.Lang.Lto.ArgumentHints.SectionName or ManagedLayoutContract.SectionName
            or Corsac.Lang.Lto.CoalescingContract.SectionName or Corsac.Lang.Lto.InterruptNotes.SectionName or Corsac.Lang.Lto.X87Notes.SectionName;

    /// <summary>
    /// An object read from a file that stays where it is while the object is
    /// used: its IR archive is not copied into memory but read from the file
    /// a record at a time, and the object knows its file (SourcePath), so a
    /// link hands the file itself to the backend rather than a copy.
    /// </summary>
    public static ObjectFile ReadObjectFile(string path) => ReadObjectFile(path, leaveInFile: true);

    /// <summary>
    /// An object read from its file by position, a section at a time and
    /// each section straight into its chunks: the file is never one array.
    /// File.ReadAllBytes of a large unit's object -- its code, its notes and
    /// its IR, tens of megabytes -- was one contiguous request, and a copy of
    /// every section held beside it. With `leaveInFile` the IR and the notes
    /// a link reads and drops stay in the file (LeftInFile); without it the
    /// file may go once this returns (a backend's output).
    /// </summary>
    public static ObjectFile ReadObjectFile(string path, bool leaveInFile)
    {
        string full = Path.GetFullPath(path);
        // KEPT OPEN BY WHAT IS LEFT IN THE FILE: its sections read through
        // this handle (Section.Backing), the bytes their offsets came from,
        // and it closes when they are gone. Closed here when nothing is left.
        // FileShare.Delete: a new object is put in its place by a rename
        // (ElfWriter.WriteObjectFile), which an open handle must not refuse.
        Microsoft.Win32.SafeHandles.SafeFileHandle handle = File.OpenHandle(full, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        BackingPath = leaveInFile ? full : null;
        BackingHandle = leaveInFile ? handle : null;
        BackingTaken = false;
        bool read = false;
        try
        {
            FileSource source = new(handle, RandomAccess.GetLength(handle));
            if (source.Length >= Elf.HeaderSize)
            {
                ReadOnlySpan<byte> ident = source.Read(0, 6, "ELF header");
                // x86-64 objects are read whole (Elf64Object), and what a link
                // leaves in the file is left there all the same: the array goes
                // when the read is done.
                if (ident[..4].SequenceEqual(Elf.Magic) && ident[4] == Elf.Class64 && ident[5] == Elf.Data2Lsb)
                {
                    byte[] whole = new byte[source.Length];
                    for (int done = 0; done < whole.Length;)
                    {
                        int got = RandomAccess.Read(handle, whole.AsSpan(done), done);
                        if (got <= 0) throw new ElfFormatException("the object ended while it was read");
                        done += got;
                    }
                    ObjectFile whole64 = WithSource(ReadObject(whole), leaveInFile ? full : null);
                    read = true;
                    return whole64;
                }
            }
            ObjectFile obj = WithSource(ReadObject32(source), leaveInFile ? full : null);
            read = true;
            return obj;
        }
        finally
        {
            // Closed now unless a section left in the file took it.
            if (!read || !BackingTaken) handle.Dispose();
            BackingPath = null;
            BackingHandle = null;
            BackingTaken = false;
        }
    }

    private static ObjectFile WithSource(ObjectFile obj, string? path)
    {
        if (path is not null) obj.SourcePath = path;
        return obj;
    }

    public static ObjectFile ReadObject(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ReadOnlySpan<byte> f = bytes;

        if (f.Length < Elf.HeaderSize || !f[..4].SequenceEqual(Elf.Magic))
        {
            throw new ElfFormatException("not an ELF file");
        }
        if (f[4] == Elf.Class64 && f[5] == Elf.Data2Lsb)
        {
            return Elf64Object.Read(bytes);
        }
        return ReadObject32(new ArraySource(bytes));
    }

    /// <summary>Where an object's bytes come from: an array in memory, or its file read by position.</summary>
    private abstract class ObjectSource
    {
        public abstract long Length { get; }

        /// <summary>[offset, offset + size), checked against the end; a file's is a new array of that size.</summary>
        public abstract ReadOnlySpan<byte> Read(uint offset, uint size, string what);

        /// <summary>[offset, offset + size) appended to a section's chunks.</summary>
        public abstract void ReadInto(ChunkedBytes into, uint offset, uint size, string what);

        public void Check(uint offset, uint size, string what)
        {
            if ((ulong)offset + size > (ulong)Length)
            {
                throw new ElfFormatException($"{what}: 0x{offset:x}+0x{size:x} is past the end of the file ({Length} bytes)");
            }
        }
    }

    private sealed class ArraySource : ObjectSource
    {
        private readonly byte[] _bytes;
        public ArraySource(byte[] bytes) { _bytes = bytes; }
        public override long Length => _bytes.Length;
        public override ReadOnlySpan<byte> Read(uint offset, uint size, string what)
        {
            Check(offset, size, what);
            return new ReadOnlySpan<byte>(_bytes, (int)offset, (int)size);
        }
        public override void ReadInto(ChunkedBytes into, uint offset, uint size, string what) => into.AddRange(Read(offset, size, what));
    }

    private sealed class FileSource : ObjectSource
    {
        private readonly Microsoft.Win32.SafeHandles.SafeFileHandle _file;
        private readonly long _length;
        public FileSource(Microsoft.Win32.SafeHandles.SafeFileHandle file, long length) { _file = file; _length = length; }
        public override long Length => _length;
        public override ReadOnlySpan<byte> Read(uint offset, uint size, string what)
        {
            Check(offset, size, what);
            byte[] read = new byte[size];
            int done = 0;
            while (done < read.Length)
            {
                int got = RandomAccess.Read(_file, read.AsSpan(done), (long)offset + done);
                if (got <= 0) throw new ElfFormatException($"{what}: the file ends early");
                done += got;
            }
            return read;
        }
        public override void ReadInto(ChunkedBytes into, uint offset, uint size, string what)
        {
            Check(offset, size, what);
            into.AddFromFile(_file, offset, checked((int)size));
        }
    }

    /// <summary>
    /// TABLES READ A PIECE AT A TIME: a large unit's symbol table and its
    /// .rel.text are megabytes, and read whole each was one array of it.
    /// </summary>
    private const int TablePiece = 64 * 1024;

    private static ObjectFile ReadObject32(ObjectSource src)
    {
        if (src.Length < Elf.HeaderSize)
        {
            throw new ElfFormatException("not an ELF file");
        }
        ReadOnlySpan<byte> f = src.Read(0, (uint)Elf.HeaderSize, "ELF header");
        if (!f[..4].SequenceEqual(Elf.Magic))
        {
            throw new ElfFormatException("not an ELF file");
        }
        if (f[4] != Elf.Class32)
        {
            throw new ElfFormatException("not a 32-bit ELF file");
        }
        if (f[5] != Elf.Data2Lsb)
        {
            throw new ElfFormatException("not a little-endian ELF file");
        }
        ushort type = BinaryPrimitives.ReadUInt16LittleEndian(f[16..]);
        if (type != Elf.TypeRel)
        {
            throw new ElfFormatException($"not a relocatable object (e_type = {type})");
        }
        ushort machine = BinaryPrimitives.ReadUInt16LittleEndian(f[18..]);
        if (machine != Elf.MachineI386)
        {
            throw new ElfFormatException($"not an i386 object (e_machine = {machine})");
        }
        uint shoff = BinaryPrimitives.ReadUInt32LittleEndian(f[32..]);
        ushort shentsize = BinaryPrimitives.ReadUInt16LittleEndian(f[46..]);
        ushort shnum = BinaryPrimitives.ReadUInt16LittleEndian(f[48..]);
        ushort shstrndx = BinaryPrimitives.ReadUInt16LittleEndian(f[50..]);
        if (shnum == 0)
        {
            throw new ElfFormatException("object has no section headers");
        }
        if (shentsize != Elf.SectionHeaderSize)
        {
            throw new ElfFormatException($"section header entry size is {shentsize}, expected {Elf.SectionHeaderSize}");
        }

        SectionHeader[] sh = new SectionHeader[shnum];
        for (int i = 0; i < shnum; i++)
        {
            src.Check(shoff + (uint)(i * Elf.SectionHeaderSize), Elf.SectionHeaderSize, $"section header {i}");
        }
        ReadOnlySpan<byte> headerTable = src.Read(shoff, (uint)(shnum * Elf.SectionHeaderSize), "section header 0");
        for (int i = 0; i < shnum; i++)
        {
            sh[i] = SectionHeader.Read(headerTable.Slice(i * Elf.SectionHeaderSize, Elf.SectionHeaderSize));
        }
        if (shstrndx >= shnum || sh[shstrndx].Type != Elf.ShtStrTab)
        {
            throw new ElfFormatException("section name string table is missing");
        }
        ReadOnlySpan<byte> shstr = Content(src, sh[shstrndx], "section name table");
        string[] names = new string[shnum];
        for (int i = 0; i < shnum; i++)
        {
            names[i] = StringTable.Read(shstr, sh[i].Name, $"section {i}");
        }

        ObjectFile obj = new();
        Section?[] bySh = new Section?[shnum];
        HashSet<string> seen = new();
        for (int i = 1; i < shnum; i++)
        {
            SectionHeader h = sh[i];
            if (names[i] == Elf.GnuStackNote)
            {
                continue;
            }
            SectionKind? kind = Classify(h, names[i]);
            if (kind is null)
            {
                continue;
            }
            if (!seen.Add(names[i]))
            {
                throw new ElfFormatException($"two sections are named '{names[i]}'");
            }
            Section s = new(names[i], kind.Value) { Align = h.AddrAlign == 0 ? 1 : checked((int)h.AddrAlign) };
            if (h.Type == Elf.ShtNoBits)
            {
                s.ZeroBytes = checked((int)h.Size);
            }
            else
            {
                // A unit's IR stays in its file when the file is known: a link
                // reads it a record at a time (IrArchive). So do the notes a
                // link reads and drops, and its code and data until they are
                // laid out (LeftInFile). A read for metadata keeps no bytes.
                if (MetadataOnly && kind.Value != SectionKind.Note && !LayoutNames.IsSection(names[i]))
                {
                    // Its size and no bytes, for the symbols in it.
                    src.Check(h.Offset, h.Size, $"section '{names[i]}'");
                    s.SizeOnly(checked((int)h.Size));
                }
                else if (ElfReader.BackingPath is string backing && LeftInFile(names[i], kind.Value))
                {
                    src.Check(h.Offset, h.Size, $"section '{names[i]}'");
                    s.FileBacked = (backing, (long)h.Offset, checked((int)h.Size));
                }
                else src.ReadInto(s.Bytes, h.Offset, h.Size, $"section '{names[i]}'");
            }
            obj.Sections.Add(s);
            bySh[i] = s;
        }

        int symtabIndex = -1;
        for (int i = 1; i < shnum; i++)
        {
            if (sh[i].Type != Elf.ShtSymTab)
            {
                continue;
            }
            if (symtabIndex >= 0)
            {
                throw new ElfFormatException("object has more than one symbol table");
            }
            symtabIndex = i;
        }

        // Symbols. Section symbols are not given back as symbols: a section's
        // name stands for its start, and relocations against them use it.
        SymbolEntry[] syms = Array.Empty<SymbolEntry>();
        string[] symNames = Array.Empty<string>();
        Section?[] sectionSym = Array.Empty<Section?>();
        if (symtabIndex >= 0)
        {
            SectionHeader h = sh[symtabIndex];
            if (h.EntSize != Elf.SymbolSize)
            {
                throw new ElfFormatException($"symbol entry size is {h.EntSize}, expected {Elf.SymbolSize}");
            }
            if (h.Link >= shnum || sh[h.Link].Type != Elf.ShtStrTab)
            {
                throw new ElfFormatException("symbol table has no string table");
            }
            // The names in chunks and the table a piece at a time: both are
            // megabytes in a large unit (TablePiece).
            ChunkedBytes strtab = new();
            if (sh[h.Link].Type != Elf.ShtNoBits) src.ReadInto(strtab, sh[h.Link].Offset, sh[h.Link].Size, "symbol string table");
            src.Check(h.Offset, h.Size, "symbol table");
            int count = (int)(h.Size / Elf.SymbolSize);
            int perPiece = TablePiece / Elf.SymbolSize, pieceAt = -1;
            ReadOnlySpan<byte> table = default;
            syms = new SymbolEntry[count];
            symNames = new string[count];
            sectionSym = new Section?[count];
            HashSet<string> symbolNames = new();
            for (int j = 1; j < count; j++)
            {
                if (j / perPiece != pieceAt)
                {
                    pieceAt = j / perPiece;
                    int first = pieceAt * perPiece, n = Math.Min(perPiece, count - first);
                    table = src.Read(h.Offset + (uint)(first * Elf.SymbolSize), (uint)(n * Elf.SymbolSize), "symbol table");
                }
                SymbolEntry e = SymbolEntry.Read(table[((j - pieceAt * perPiece) * Elf.SymbolSize)..]);
                syms[j] = e;
                symNames[j] = StringTable.Read(strtab, e.Name, $"symbol {j}");
                if (e.Type == Elf.SttSection)
                {
                    if (e.Shndx < shnum)
                    {
                        sectionSym[j] = bySh[e.Shndx];
                    }
                    continue;
                }
                if (e.Type == Elf.SttFile || symNames[j].Length == 0)
                {
                    continue;
                }
                string name = symNames[j];
                Section? section;
                switch (e.Shndx)
                {
                    case Elf.ShnUndef:
                        if (e.Bind == Elf.StbLocal)
                        {
                            throw new ElfFormatException($"local symbol '{name}' is undefined");
                        }
                        section = null;
                        break;
                    case Elf.ShnAbs:
                        throw new ElfFormatException($"symbol '{name}' is absolute, which the object model cannot express");
                    case Elf.ShnCommon:
                        throw new ElfFormatException($"symbol '{name}' is a common symbol; compile with -fno-common");
                    default:
                        if (e.Shndx >= Elf.ShnLoReserve)
                        {
                            throw new ElfFormatException($"symbol '{name}' has reserved section index 0x{e.Shndx:x}");
                        }
                        if (e.Shndx >= shnum || bySh[e.Shndx] is null)
                        {
                            throw new ElfFormatException($"symbol '{name}' is in section '{(e.Shndx < shnum ? names[e.Shndx] : "?")}', which cannot be linked");
                        }
                        section = bySh[e.Shndx];
                        break;
                }
                if (!symbolNames.Add(name))
                {
                    throw new ElfFormatException($"two symbols are named '{name}'");
                }
                // Weak is not modelled; a weak definition is taken as a
                // strong one, which is right until two objects supply it.
                obj.Symbols.Add(new Symbol
                {
                    Name = name,
                    Section = section,
                    Offset = (long)e.Value,
                    Size = e.Size,
                    IsFunction = e.Type == Elf.SttFunc,
                    Global = e.Bind != Elf.StbLocal,
                });
            }
        }

        for (int i = 1; i < shnum; i++)
        {
            SectionHeader h = sh[i];
            // RELA ONLY FOR A METADATA SECTION (DescriptorLayout), whose
            // words hold their distances past their anchors until the link
            // and so cannot hold an addend as well; every other i386
            // relocation is REL.
            bool rela = h.Type == Elf.ShtRela;
            if (!rela && h.Type != Elf.ShtRel)
            {
                continue;
            }
            if (h.Info >= shnum)
            {
                throw new ElfFormatException($"'{names[i]}' relocates section {h.Info}, which does not exist");
            }
            Section? target = bySh[h.Info];
            if (target is null || MetadataOnly && target.Kind != SectionKind.Note && !LayoutNames.IsSection(target.Name))
            {
                // Relocations for a section we dropped (a .group, say) go with
                // it, and a metadata read's code and data have none -- but
                // for a unit's layout names (LayoutNames), which are data the
                // backend does not make again: it hands them on as they are,
                // the words a module's unit imports its kernel's layouts by
                // and their relocations with them. Read without, a module's
                // unit made again by its link imported no layout at all.
                continue;
            }
            if ((int)h.Link != symtabIndex)
            {
                throw new ElfFormatException($"'{names[i]}' uses symbol table {h.Link}, not the object's");
            }
            if (rela && !DescriptorLayout.IsMetadataSection(target.Name))
            {
                throw new ElfFormatException($"section '{names[i]}' is RELA; i386 objects use REL but for metadata sections");
            }
            int entrySize = rela ? Elf.RelaSize : Elf.RelSize;
            if (h.EntSize != entrySize)
            {
                throw new ElfFormatException($"'{names[i]}' has entry size {h.EntSize}, expected {entrySize}");
            }
            if (target.Kind == SectionKind.Uninitialised)
            {
                throw new ElfFormatException($"'{names[i]}' relocates '{target.Name}', which has no contents");
            }
            src.Check(h.Offset, h.Size, $"'{names[i]}'");
            int count = (int)(h.Size / entrySize);
            int perPiece = TablePiece / entrySize, pieceAt = -1;
            ReadOnlySpan<byte> table = default;
            // Sized once from the table: a link reads every object's relocations
            // and keeps them, and grown by doubling they kept up to twice their size.
            target.Relocs.EnsureCapacity(target.Relocs.Count + count);
            // THE WORDS THE ADDENDS SIT IN, of a section left in its file: read
            // here for the table and let go, so the section stays where it is
            // until the image is laid out (LeftInFile). Loaded for its addends,
            // every unit's code and data came into memory as it was read.
            // A window of it at a time, not one array the size of its code:
            // relocations come in order of offset, near enough.
            byte[]? window = !rela && target.FileBacked is not null && count > 0 ? new byte[64 * 1024] : null;
            long windowAt = -1;
            int windowLength = 0;
            int targetSize = target.Size;
            byte At(long offset)
            {
                if (offset < windowAt || offset >= windowAt + windowLength)
                {
                    windowAt = Math.Max(0, offset - 16);
                    windowLength = (int)Math.Min(window!.Length, targetSize - windowAt);
                    if (!target.ReadAt(windowAt, window.AsSpan(0, windowLength))) throw new ElfFormatException($"section '{target.Name}' ended early in its file");
                }
                return window![offset - windowAt];
            }
            for (int j = 0; j < count; j++)
            {
                if (j / perPiece != pieceAt)
                {
                    pieceAt = j / perPiece;
                    int first = pieceAt * perPiece, n = Math.Min(perPiece, count - first);
                    table = src.Read(h.Offset + (uint)(first * entrySize), (uint)(n * entrySize), $"'{names[i]}'");
                }
                int entry = (j - pieceAt * perPiece) * entrySize;
                uint offset = BinaryPrimitives.ReadUInt32LittleEndian(table[entry..]);
                uint info = BinaryPrimitives.ReadUInt32LittleEndian(table[(entry + 4)..]);
                int symIdx = (int)(info >> 8);
                byte rtype = (byte)(info & 0xff);
                RelocKind? kind = Elf.RelocKindOf(rtype);
                if (kind is null)
                {
                    throw new ElfFormatException($"unsupported relocation type {rtype} in '{target.Name}' at 0x{offset:x}");
                }
                if (offset + 4 > (uint)targetSize)
                {
                    throw new ElfFormatException($"relocation at 0x{offset:x} is outside '{target.Name}' ({targetSize} bytes)");
                }
                string symbol;
                if (symIdx == 0)
                {
                    if (kind != RelocKind.Relative)
                    {
                        throw new ElfFormatException($"relocation in '{target.Name}' at 0x{offset:x} names no symbol");
                    }
                    symbol = "";
                }
                else if (symIdx >= syms.Length)
                {
                    throw new ElfFormatException($"relocation in '{target.Name}' at 0x{offset:x} names symbol {symIdx}, which does not exist");
                }
                else if (syms[symIdx].Type == Elf.SttSection)
                {
                    symbol = sectionSym[symIdx]?.Name
                        ?? throw new ElfFormatException($"relocation in '{target.Name}' at 0x{offset:x} is against a section that cannot be linked");
                }
                else
                {
                    symbol = symNames[symIdx];
                    if (symbol.Length == 0)
                    {
                        throw new ElfFormatException($"relocation in '{target.Name}' at 0x{offset:x} is against an unnamed symbol");
                    }
                }
                // REL: the addend is whatever sits in the word; RELA (a
                // metadata section's): the entry's, the word pending.
                int addend = rela ? BinaryPrimitives.ReadInt32LittleEndian(table[(entry + 8)..])
                    : window is not null ? At(offset) | At(offset + 1) << 8 | At(offset + 2) << 16 | At(offset + 3) << 24 : target.Bytes.ReadInt32((int)offset);
                // R_386_GOT32X IS GotAddr ONLY WITH NO BASE REGISTER: a ModRM
                // of mod 00, rm 101 before the word (an absolute disp32).
                // With a base -- `call *foo@GOT(%ebx)`, what an assembler
                // writes for PIC -- it is the slot's offset from the GOT, as
                // R_386_GOT32 is. This toolchain writes GOT32X only without
                // (Imports: a slot load or call, no index). The one byte read
                // is taken for a ModRM; a SIB with no base and scale 1 passes
                // too and is base-less as well, but one scaled is read as a
                // base: no assembler writes GOT32X so.
                if (kind == RelocKind.GotAddr && (offset == 0 || ((window is not null ? At(offset - 1) : target.Bytes[(int)offset - 1]) & 0xC7) != 0x05))
                {
                    kind = RelocKind.Got32;
                }
                // A PC-relative word in a metadata section is a metadata
                // reference, its addend's low bits its field's kind (DescriptorLayout).
                if (kind == RelocKind.Rel32 && DescriptorLayout.IsMetadataSection(target.Name))
                {
                    if (!rela) throw new ElfFormatException($"metadata reference in '{target.Name}' at 0x{offset:x} in a REL table: a metadata section's are RELA");
                    kind = RelocKind.MetaRef;
                }

                target.Relocs.Add(Relocation.Read(offset, symbol, addend, kind.Value, target.Name));
            }
        }

        return obj;
    }

    /// <summary>
    /// What an input section is to us, or null to drop it. Allocated
    /// sections of a type we cannot lay out are an error, because dropping
    /// one (an .init_array, say) would change what the program does.
    /// </summary>
    private static SectionKind? Classify(in SectionHeader h, string name)
    {
        bool alloc = (h.Flags & Elf.ShfAlloc) != 0;
        if (h.Type == Elf.ShtNoBits)
        {
            return alloc ? SectionKind.Uninitialised : null;
        }
        if (h.Type != Elf.ShtProgBits && h.Type != Elf.ShtNote)
        {
            if (alloc)
            {
                throw new ElfFormatException($"section '{name}' is allocated but of type {h.Type}, which cannot be linked");
            }
            return null;
        }
        if (!alloc)
        {
            return SectionKind.Note;
        }
        if ((h.Flags & Elf.ShfExecInstr) != 0)
        {
            return SectionKind.Code;
        }
        if ((h.Flags & Elf.ShfWrite) != 0)
        {
            return SectionKind.Data;
        }
        return SectionKind.ReadOnlyData;
    }

    private static ReadOnlySpan<byte> Content(ObjectSource src, in SectionHeader h, string what)
    {
        if (h.Type == Elf.ShtNoBits)
        {
            return ReadOnlySpan<byte>.Empty;
        }
        return src.Read(h.Offset, h.Size, what);
    }

    private static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> f, uint offset, uint size, string what)
    {
        if ((ulong)offset + size > (ulong)f.Length)
        {
            throw new ElfFormatException($"{what}: 0x{offset:x}+0x{size:x} is past the end of the file ({f.Length} bytes)");
        }
        return f.Slice((int)offset, (int)size);
    }
}
