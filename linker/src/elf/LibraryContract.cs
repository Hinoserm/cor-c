using System.Buffers.Binary;
using Corsac.Lang.Ir;
using Corsac.Lang.Pe;

namespace Corsac.Lang.Elf;

/// <summary>
/// A SHARED IMAGE'S CONTRACT, AGREED WITH THE IMAGES LINKED OVER IT. A shared
/// object or a runtime DLL this toolchain links exports its units' native ABI
/// contract (TargetContract, the .corsac.abi bytes a link consumes) as
/// read-only data under one name, `__corsac_abi`; a link over such a library
/// reads it back from the library's file and refuses the library whose
/// metadata layout (the contract's version) or slot encoding
/// (--absolute-slots) is not its objects': a program built with one layout
/// over a runtime built with another linked cleanly and read the runtime's
/// descriptors as garbage at its first type test. A library of ours that
/// exports no contract was linked before it was carried, and is older than
/// the relative metadata: refused, to be linked again. An assembled stub's
/// contract (NoTlsClaim) claims nothing, on either side.
/// </summary>
public static class LibraryContract
{
    /// <summary>The exported name the contract's bytes lie at.</summary>
    public const string Symbol = "__corsac_abi";

    /// <summary>
    /// The contract the objects carry: their compiled units', or where there
    /// are none an assembled stub's (NoTlsClaim, which claims nothing), or
    /// null for none at all. A stub's is read past, as TargetContract.Validate
    /// and the kernel's exports read it, while a unit's is there.
    /// </summary>
    public static byte[]? Of(IEnumerable<(string Name, ObjectFile Object)> inputs)
    {
        byte[]? stub = null;
        foreach ((_, ObjectFile o) in inputs)
            foreach (Section s in o.Sections)
                if (s.Name == TargetContract.SectionName && s.Bytes.Count == TargetContract.Size)
                {
                    byte[] bytes = s.Bytes.ToArray();
                    if (!ClaimsNothing(bytes)) return bytes;
                    stub ??= bytes;
                }
        return stub;
    }

    /// <summary>An assembled stub's contract: it makes no claim of a thread block, a store barrier or a slot encoding.</summary>
    public static bool ClaimsNothing(byte[] contract) => BinaryPrimitives.ReadUInt32LittleEndian(contract.AsSpan(20)) == TargetContract.NoTlsClaim;

    /// <summary>
    /// The object a shared link adds to export its contract: `__corsac_abi`,
    /// the contract's bytes in read-only data. Null for no contract.
    /// </summary>
    public static (string Name, ObjectFile Object)? Carrier(byte[]? contract)
    {
        if (contract is null) return null;
        ObjectFile carrier = new();
        Section data = new(".rodata.corsac.abi", SectionKind.ReadOnlyData) { Align = 4 };
        data.Bytes.AddRange(contract);
        carrier.Sections.Add(data);
        carrier.Symbols.Add(new Symbol { Name = Symbol, Section = data, Offset = 0, Size = contract.Length, Global = true });
        return ("the image's contract", carrier);
    }

    /// <summary>
    /// The libraries a link is over, each it USES (one exporting a name the
    /// objects leave undefined) and that is ours held to the objects'
    /// contract `mine`: its layout version and its slot encoding. A library
    /// offered and not used -- every file of a library directory is offered --
    /// says nothing of the image. Ours: a shared object by DT_CORSAC_IMAGE; a
    /// DLL by the contract it exports, or (one older than the contract) by a
    /// method or type name of ours the link takes from it (Managed). Any other --
    /// a C library, a system DLL, an ordinary DLL's [DllExport]s -- is left
    /// alone. An image or a library whose contract claims nothing (assembly
    /// alone) agrees with anything.
    /// </summary>
    public static void Agree(byte[]? mine, IEnumerable<(string Name, ObjectFile Object)> inputs, IEnumerable<string> libraries, bool pe)
    {
        if (mine is null || ClaimsNothing(mine)) return;
        bool myAbsolute = TargetContract.MadeWithAbsoluteSlots(mine);
        List<(string Name, ObjectFile Object)> given = inputs.ToList();
        HashSet<string> defined = new(given.SelectMany(i => i.Object.Symbols).Where(s => s.IsDefined).Select(s => s.Name), StringComparer.Ordinal);
        HashSet<string> undefined = new(given.SelectMany(i => i.Object.Symbols).Where(s => !s.IsDefined && !defined.Contains(s.Name)).Select(s => s.Name), StringComparer.Ordinal);
        List<string> errors = new();
        foreach (string path in libraries.Distinct(StringComparer.Ordinal))
        {
            string name = Path.GetFileName(path);
            byte[] bytes;
            try { bytes = File.ReadAllBytes(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                errors.Add(name + ": " + e.Message);
                continue;
            }
            byte[]? theirs;
            try
            {
                List<string> exported = pe ? PeReader.ExportsOf(bytes) : ElfReader.ExportsOf(bytes);
                List<string> used = exported.Where(undefined.Contains).ToList();
                if (used.Count == 0) continue;
                // Ours: a DLL exporting a contract, or one the link takes a
                // managed name from (one older than the contract).
                if (pe ? !exported.Contains(Symbol) && !used.Any(Managed) : !ElfReader.IsCorsacImage(bytes)) continue;
                theirs = pe ? PeReader.ExportedBytes(bytes, Symbol, TargetContract.Size) : ElfReader.ExportedBytes(bytes, Symbol, TargetContract.Size);
            }
            catch (Exception e) when (e is InvalidDataException or ElfFormatException)
            {
                errors.Add(name + ": not a " + (pe ? "DLL" : "shared object") + " this link can read (" + e.Message + ")");
                continue;
            }
            if (theirs is null)
            {
                errors.Add(name + ": linked before the relative metadata (it exports no " + Symbol + "): build it again with this toolchain");
                continue;
            }
            if (!theirs.AsSpan(0, 4).SequenceEqual("CABI"u8))
            {
                errors.Add(name + ": its " + Symbol + " is no native ABI contract");
                continue;
            }
            if (TargetContract.VersionFault(theirs) is string old)
            {
                errors.Add(name + ": " + old);
                continue;
            }
            if (ClaimsNothing(theirs)) continue;
            bool absolute = TargetContract.MadeWithAbsoluteSlots(theirs);
            if (absolute != myAbsolute)
                errors.Add(name + ": its vtable slots are " + (absolute ? "absolute" : "relative") + ", and this image's "
                    + (myAbsolute ? "absolute" : "relative") + " (build the library and the image both with --absolute-slots, or neither)");
        }
        if (errors.Count != 0) throw new LinkException(errors);
    }

    /// <summary>
    /// A method's or a class's name as this toolchain gives them (Lowering:
    /// m_, mx_, mc_, t_), by which an older DLL of ours -- one exporting no
    /// contract -- is known; every DLL of ours made since exports its
    /// contract. Not the one-letter prefixes of the other tables (i_, q_,
    /// b_, v_, z_): a C library's own names begin so (zlib's z_deflate), and
    /// a foreign DLL taken for ours would be refused.
    /// </summary>
    static bool Managed(string name)
        => name.StartsWith("m_", StringComparison.Ordinal) || name.StartsWith("mx_", StringComparison.Ordinal)
        || name.StartsWith("mc_", StringComparison.Ordinal) || name.StartsWith("t_", StringComparison.Ordinal);
}
