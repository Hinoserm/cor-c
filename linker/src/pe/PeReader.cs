#nullable enable
using System.Buffers.Binary;
using System.Text;

namespace Corsac.Lang.Pe;

/// <summary>
/// What a PE32 or PE32+ DLL exports, by name: the export directory's name
/// table, read through the section table. Enough for a compile against a
/// runtime DLL (--windows --dynamic, either width), which needs only the
/// names the DLL defines, as a compile against a shared object needs only
/// its dynamic symbols (ElfReader.ExportsOf).
/// </summary>
public static class PeReader
{
    /// <summary>Whether the bytes are a PE image: "MZ", then "PE\0\0" where e_lfanew says.</summary>
    public static bool IsPe(byte[] bytes)
        => bytes.Length > 0x40 && bytes[0] == 'M' && bytes[1] == 'Z'
            && BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0x3C)) is int pe && pe > 0 && pe + 4 <= bytes.Length
            && bytes[pe] == 'P' && bytes[pe + 1] == 'E' && bytes[pe + 2] == 0 && bytes[pe + 3] == 0;

    /// <summary>
    /// The image's word in bytes by its optional header's magic: 4 for PE32
    /// (0x10B), 8 for PE32+ (0x20B). Anything else is refused by name.
    /// </summary>
    public static int WordBytes(byte[] bytes)
    {
        if (!IsPe(bytes)) throw new InvalidDataException("not a PE image");
        int optional = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0x3C)) + 4 + PeFormat.CoffHeaderBytes;
        if (optional + 2 > bytes.Length) throw new InvalidDataException("not a PE image: no optional header");
        return BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(optional)) switch
        {
            PeFormat.Pe32Magic => 4,
            PeFormat.Pe32PlusMagic => 8,
            ushort magic => throw new InvalidDataException($"not a PE32 or PE32+ image (optional header magic 0x{magic:x})"),
        };
    }

    /// <summary>
    /// The `count` bytes at the address a DLL exports `name` at, from the
    /// file; null when it exports no such name or the bytes are not in the file.
    /// </summary>
    public static byte[]? ExportedBytes(byte[] bytes, string name, int count) => Whole(() => ExportedBytesIn(bytes, name, count));

    /// <summary>
    /// A DLL's tables read whole, or InvalidDataException: a file cut short
    /// runs the reader off its bytes, and only this reader's parsing is
    /// wrapped (as ElfReader.Whole), so callers catch its own exception alone.
    /// </summary>
    private static T Whole<T>(Func<T> read)
    {
        try { return read(); }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentOutOfRangeException or OverflowException)
        {
            throw new InvalidDataException("PE image cut short or out of range: " + e.Message);
        }
    }

    private static byte[]? ExportedBytesIn(byte[] bytes, string name, int count)
    {
        if (!IsPe(bytes)) throw new InvalidDataException("not a PE image");
        int pe = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0x3C));
        int coff = pe + 4;
        int sections = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(coff + 2));
        int optionalBytes = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(coff + 16));
        int optional = coff + PeFormat.CoffHeaderBytes;
        int directories = WordBytes(bytes) == 8 ? 112 : 96;
        uint exportRva = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(optional + directories));
        if (exportRva == 0) return null;
        int table = optional + optionalBytes;
        int? FileOffset(uint rva, int length)
        {
            for (int i = 0; i < sections; i++)
            {
                int s = table + i * PeFormat.SectionHeaderBytes;
                uint virtualSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(s + 8));
                uint address = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(s + 12));
                uint rawSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(s + 16));
                uint raw = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(s + 20));
                if (rva >= address && rva + (uint)length <= address + Math.Min(virtualSize, rawSize)) return checked((int)(raw + (rva - address)));
            }
            return null;
        }
        int directory = FileOffset(exportRva, 40) ?? throw new InvalidDataException("the export directory is in no section");
        int count2 = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(directory + 24));
        int functions = FileOffset(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(directory + 28)), 4) ?? throw new InvalidDataException("the export address table is in no section");
        int names = FileOffset(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(directory + 32)), 4) ?? throw new InvalidDataException("the export name table is in no section");
        int ordinals = FileOffset(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(directory + 36)), 2) ?? throw new InvalidDataException("the export ordinal table is in no section");
        for (int i = 0; i < count2; i++)
        {
            int at = FileOffset(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(names + i * 4)), 1) ?? throw new InvalidDataException("an export's name is in no section");
            int end = Array.IndexOf(bytes, (byte)0, at);
            if (Encoding.ASCII.GetString(bytes, at, end - at) != name) continue;
            int ordinal = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(ordinals + i * 2));
            uint rva = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(functions + ordinal * 4));
            return FileOffset(rva, count) is int where ? bytes.AsSpan(where, count).ToArray() : null;
        }
        return null;
    }

    /// <summary>The names the DLL exports, in the export directory's order (sorted, as Windows wants).</summary>
    public static List<string> ExportsOf(byte[] bytes) => Whole(() => ExportsIn(bytes));

    private static List<string> ExportsIn(byte[] bytes)
    {
        if (!IsPe(bytes)) throw new InvalidDataException("not a PE image");
        int pe = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0x3C));
        int coff = pe + 4;
        int sections = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(coff + 2));
        int optionalBytes = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(coff + 16));
        int optional = coff + PeFormat.CoffHeaderBytes;
        // The data directories begin 96 bytes into PE32's optional header and
        // 112 into PE32+'s (its ImageBase and four stack and heap sizes are
        // eight bytes, BaseOfData gone); the export directory is the first.
        int directories = WordBytes(bytes) == 8 ? 112 : 96;
        uint exportRva = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(optional + directories));
        List<string> names = new();
        if (exportRva == 0) return names;
        int table = optional + optionalBytes;
        int FileOffset(uint rva)
        {
            for (int i = 0; i < sections; i++)
            {
                int s = table + i * PeFormat.SectionHeaderBytes;
                uint virtualSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(s + 8));
                uint address = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(s + 12));
                uint raw = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(s + 20));
                if (rva >= address && rva < address + virtualSize) return checked((int)(raw + (rva - address)));
            }
            throw new InvalidDataException($"RVA 0x{rva:x} is in no section");
        }
        int directory = FileOffset(exportRva);
        int count = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(directory + 24));
        int nameTable = FileOffset(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(directory + 32)));
        for (int i = 0; i < count; i++)
        {
            int at = FileOffset(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(nameTable + i * 4)));
            int end = Array.IndexOf(bytes, (byte)0, at);
            names.Add(Encoding.ASCII.GetString(bytes, at, end - at));
        }
        return names;
    }
}
