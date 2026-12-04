#nullable enable
using System.Buffers.Binary;
using System.Text;
using Corsac.Lang.Ir;

namespace Corsac.Lang.Elf;

/// <summary>
/// The parts of the ELF32 specification and the i386 psABI this toolchain
/// uses, and nothing else. Anything not here is refused by the reader
/// rather than half-understood.
/// </summary>
internal static class Elf
{
    public const int HeaderSize = 52;
    // ELF64: the header, a program header, a section header and a symbol.
    public const int Header64Size = 64;
    public const int ProgramHeader64Size = 56;
    public const int SectionHeader64Size = 64;
    public const int Symbol64Size = 24;
    public const byte Class64 = 2;
    public const ushort MachineX86_64 = 62;
    /// <summary>Where a non-PIE x86-64 executable is loaded, as GNU ld puts it.</summary>
    public const uint DefaultLoadAddress64 = 0x400000;
    public const int ProgramHeaderSize = 32;
    public const int SectionHeaderSize = 40;
    public const int SymbolSize = 16;
    public const int RelSize = 8;
    /// <summary>An ELF32 RELA entry: a metadata section's (DescriptorLayout), whose words hold their distances.</summary>
    public const int RelaSize = 12;

    public static ReadOnlySpan<byte> Magic => "ELF"u8;

    public const byte Class32 = 1;
    public const byte Data2Lsb = 1;
    public const byte VersionCurrent = 1;
    public const byte OsAbiSysV = 0;

    public const ushort TypeRel = 1;
    public const ushort TypeExec = 2;
    public const ushort TypeDyn = 3;
    public const ushort MachineI386 = 3;

    public const uint ShtNull = 0;
    public const uint ShtProgBits = 1;
    public const uint ShtSymTab = 2;
    public const uint ShtStrTab = 3;
    public const uint ShtRela = 4;
    public const uint ShtNote = 7;
    public const uint ShtNoBits = 8;
    public const uint ShtRel = 9;
    public const uint ShtHash = 5;
    public const uint ShtDynamic = 6;
    public const uint ShtDynSym = 11;
    public const uint ShtGnuHash = 0x6ffffff6;

    public const uint ShfWrite = 1;
    public const uint ShfAlloc = 2;
    public const uint ShfExecInstr = 4;
    public const uint ShfInfoLink = 0x40;

    public const ushort ShnUndef = 0;
    public const ushort ShnLoReserve = 0xff00;
    public const ushort ShnAbs = 0xfff1;
    public const ushort ShnCommon = 0xfff2;

    public const byte StbLocal = 0;
    public const byte StbGlobal = 1;
    public const byte StbWeak = 2;

    public const byte SttNoType = 0;
    public const byte SttObject = 1;
    public const byte SttFunc = 2;
    public const byte SttSection = 3;
    public const byte SttFile = 4;

    public const uint PtLoad = 1;
    public const uint PtDynamic = 2;
    public const uint PtInterp = 3;
    public const uint PtNote = 4;
    public const uint PtGnuStack = 0x6474e551;
    /// <summary>The run a loader makes read-only once it has bound the image (GNU's -z relro): .data.rel.ro, .got, .dynamic.</summary>
    public const uint PtGnuRelro = 0x6474e552;

    /// <summary>
    /// The dynamic array tags this linker writes. Everything the system
    /// loader needs to find the symbol table, the relocations and the
    /// libraries, and nothing about lazy binding: every PLT slot is
    /// resolved at load time (DT_BIND_NOW), which costs a little startup
    /// and saves a resolver stub in every object we emit.
    /// </summary>
    public const int DtNull = 0;
    public const int DtNeeded = 1;
    public const int DtPltRelSz = 2;
    public const int DtPltGot = 3;
    public const int DtHash = 4;
    public const int DtStrTab = 5;
    public const int DtSymTab = 6;
    public const int DtStrSz = 10;
    public const int DtSymEnt = 11;
    public const int DtInit = 12;

    /// <summary>
    /// The function DT_INIT points at in a COR-C# shared object: the one
    /// the code generator writes for every library, which tells the runtime
    /// where this image's statics and frame table are. Named here rather
    /// than in the lowering because the linker has to look it up and the
    /// linker is below the lowering.
    /// </summary>
    public const string SharedInitName = "__corsac_init";
    public const int DtDebug = 21;
    public const int DtInitArray = 25;
    public const int DtInitArraySz = 27;
    public const int DtSoName = 14;

    /// <summary>
    /// Two tags of this system's own, in the range ELF reserves for an
    /// operating system. CHECKSUM is written into every shared object: a
    /// hash of its exported names and their addresses. PREBOUND is written
    /// into an image whose imports were all resolved at link time against
    /// libraries laid out at preferred addresses: the sum of those
    /// libraries' checksums. A loader that maps every library at its
    /// preferred address and finds the sum unchanged has nothing to bind.
    /// </summary>
    public const int DtCorsacChecksum = 0x60000C01;
    public const int DtCorsacPrebound = 0x60000C02;
    /// <summary>
    /// And where a kernel's export table (KernelExports) holds the native
    /// contract and the processor its units were built for, and how many
    /// bytes: what a module's link holds the module's units to. A loader
    /// needs none of them and passes them by.
    /// </summary>
    public const int DtCorsacAbi = 0x60000C03, DtCorsacAbiSz = 0x60000C04, DtCorsacCpu = 0x60000C05, DtCorsacCpuSz = 0x60000C06;
    /// <summary>
    /// And where it holds the kernel's link identity (KernelExports.LinkId):
    /// thirty-two bytes, the same as the running kernel's own copy, or the
    /// file is another link's than the kernel running.
    /// </summary>
    public const int DtCorsacLinkId = 0x60000C07;
    /// <summary>
    /// And where its names are as numbers (KernelExports.Table): beside each
    /// symbol, from the first, its name's 64-bit hash (FnvName) and its value,
    /// sixteen bytes, so a loader finds a name through the GNU hash without a
    /// page of the symbols or their strings.
    /// </summary>
    public const int DtCorsacNames64 = 0x60000C08;
    /// <summary>
    /// And in every image this linker writes with a dynamic array --
    /// program, shared object, module; not a kernel's export table, which
    /// no loader maps -- whatever else it carries: that it
    /// is COR-C#'s, the format's version its value (0 until a release). The
    /// CORSAC kernel binds an image that has a tag of this range itself and
    /// hands any other program asking for /lib/ld-linux.so.2 to glibc's
    /// loader; a program had none of them, and would have gone there.
    /// </summary>
    public const int DtCorsacImage = 0x60000C09;

    public const int DtRel = 17;
    public const int DtRelSz = 18;
    public const int DtRelEnt = 19;
    public const int DtPltRel = 20;
    public const int DtTextRel = 22;
    public const int DtJmpRel = 23;
    public const int DtBindNow = 24;
    public const int DtRunPath = 29;
    public const int DtFlags = 30;
    public const int DtFlags1 = 0x6ffffffb;

    public const uint DfBindNow = 0x8;
    public const uint DfTextRel = 0x4;
    public const uint DfSymbolic = 0x2;
    public const uint Df1Now = 0x1;

    /// <summary>The program interpreter a dynamically linked i386 Linux program names.</summary>
    public const string DefaultInterpreter = "/lib/ld-linux.so.2";
    /// <summary>The x86-64 loader, where every long-mode Linux distribution puts it.</summary>
    public const string DefaultInterpreter64 = "/lib64/ld-linux-x86-64.so.2";
    public const int DtRela = 7;
    public const int DtRelaSz = 8;
    public const int DtRelaEnt = 9;

    /// <summary>The GNU hash table (DT_GNU_HASH): a bloom filter and each symbol's hash beside it, so a lookup compares a name only where the hashes agree.</summary>
    public const int DtGnuHash = 0x6ffffef5;

    /// <summary>The GNU hash of a symbol name (dl_new_hash): h = h * 33 + c from 5381, over its UTF-8.</summary>
    public static uint GnuHashName(string name)
    {
        uint h = 5381;
        foreach (byte c in Encoding.UTF8.GetBytes(name)) h = unchecked(h * 33 + c);
        return h;
    }

    /// <summary>A name's FNV-1a 64-bit hash over its UTF-8: what DT_CORSAC_NAMES64 holds, independent of the GNU hash.</summary>
    public static ulong FnvName(string name)
    {
        ulong h = 0xcbf29ce484222325;
        foreach (byte c in Encoding.UTF8.GetBytes(name)) h = unchecked((h ^ c) * 0x100000001b3);
        return h;
    }

    /// <summary>The SysV hash of a symbol name, as the ELF specification defines it.</summary>
    public static uint HashName(string name)
    {
        uint h = 0;
        foreach (byte c in Encoding.UTF8.GetBytes(name))
        {
            h = (h << 4) + c;
            uint g = h & 0xf0000000;
            if (g != 0)
            {
                h ^= g >> 24;
            }
            h &= ~g;
        }
        return h;
    }

    public const uint PfX = 1;
    public const uint PfW = 2;
    public const uint PfR = 4;

    /// <summary>The i386 page: what PT_LOAD segments must be aligned to.</summary>
    public const uint PageSize = 4096;

    /// <summary>
    /// GNU ld takes a missing .note.GNU-stack as a request for an executable
    /// stack and warns about it; an empty one says "no thanks". Written by
    /// the object writer and dropped by the reader, so a round trip is exact.
    /// </summary>
    public const string GnuStackNote = ".note.GNU-stack";

    public static ulong AlignUp(ulong value, ulong align)
    {
        if (align <= 1)
        {
            return value;
        }
        return checked((value + align - 1) / align * align);
    }

    public static uint AlignUp(uint value, uint align)
    {
        if (align <= 1)
        {
            return value;
        }
        return checked((value + align - 1) / align * align);
    }

    /// <summary>
    /// How a section of a given kind is described in a section header. The
    /// reader inverts this from the flags alone, which is why the note kind
    /// is "anything not allocated" rather than SHT_NOTE.
    /// </summary>
    public static (uint Type, uint Flags) SectionTypeAndFlags(SectionKind kind)
    {
        switch (kind)
        {
            case SectionKind.Code:
                return (ShtProgBits, ShfAlloc | ShfExecInstr);
            case SectionKind.ReadOnlyData:
                return (ShtProgBits, ShfAlloc);
            case SectionKind.Data:
                return (ShtProgBits, ShfAlloc | ShfWrite);
            case SectionKind.Uninitialised:
                return (ShtNoBits, ShfAlloc | ShfWrite);
            case SectionKind.Note:
                return (ShtProgBits, 0);
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    /// <summary>The symbol type a symbol is recorded with.</summary>
    public static byte SymbolType(Symbol symbol)
    {
        if (symbol.IsFunction)
        {
            return SttFunc;
        }
        if (symbol.IsDefined && symbol.Size > 0)
        {
            return SttObject;
        }
        return SttNoType;
    }

    /// <summary>
    /// The i386 psABI relocation numbers. The reader and writer are total
    /// over <see cref="RelocKind"/> so a dynamic object round-trips even
    /// before the linker knows what to do with a GOT.
    /// </summary>
    public static byte RelocType(RelocKind kind)
    {
        switch (kind)
        {
            case RelocKind.Abs32:
                return 1;
            case RelocKind.Rel32:
            // A metadata reference is R_386_PC32 in a metadata section (DescriptorLayout).
            case RelocKind.MetaRef:
                return 2;
            case RelocKind.Got32:
                return 3;
            case RelocKind.Plt32:
                return 4;
            case RelocKind.GlobData:
                return 6;
            case RelocKind.JumpSlot:
                return 7;
            case RelocKind.Relative:
                return 8;
            case RelocKind.GotOff:
                return 9;
            case RelocKind.GotPc:
                return 10;
            // R_386_GOT32X on an instruction with no base register: the
            // absolute address of the symbol's GOT slot (i386 psABI, the
            // GOT32X note), which is what GotAddr is -- a non-position-
            // independent executable's object reaching a library's names.
            // This toolchain writes it only so; the PIC slot offset from a
            // base register is Got32.
            case RelocKind.GotAddr:
                return 43;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    public static RelocKind? RelocKindOf(byte type)
    {
        switch (type)
        {
            case 1:
                return RelocKind.Abs32;
            case 2:
                return RelocKind.Rel32;
            case 3:
                return RelocKind.Got32;
            case 4:
                return RelocKind.Plt32;
            case 6:
                return RelocKind.GlobData;
            case 7:
                return RelocKind.JumpSlot;
            case 8:
                return RelocKind.Relative;
            case 9:
                return RelocKind.GotOff;
            case 10:
                return RelocKind.GotPc;
            case 43:
                return RelocKind.GotAddr;
            default:
                return null;
        }
    }

    public static void WriteHeader(ElfBuffer b, ushort type, uint entry, uint phoff, uint shoff, ushort phnum, ushort shnum, ushort shstrndx)
    {
        b.Bytes(Magic);
        b.U8(Class32);
        b.U8(Data2Lsb);
        b.U8(VersionCurrent);
        b.U8(OsAbiSysV);
        b.U8(0);
        b.Zeros(7);
        b.U16(type);
        b.U16(MachineI386);
        b.U32(VersionCurrent);
        b.U32(entry);
        b.U32(phoff);
        b.U32(shoff);
        b.U32(0);
        b.U16(HeaderSize);
        // as and ld leave e_phentsize zero in an object with no program
        // headers; matching them keeps `cmp` against their output honest.
        b.U16(phnum == 0 ? (ushort)0 : (ushort)ProgramHeaderSize);
        b.U16(phnum);
        b.U16(SectionHeaderSize);
        b.U16(shnum);
        b.U16(shstrndx);
    }
}
