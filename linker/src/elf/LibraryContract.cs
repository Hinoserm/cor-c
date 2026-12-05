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
/// the relative metadata: refused, to be linked again.
/// </summary>
public static class LibraryContract
{
    /// <summary>The exported name the contract's bytes lie at.</summary>
    public const string Symbol = "__corsac_abi";

    /// <summary>
    /// The contract the objects' compiled units carry, or null for none: an
    /// assembled stub's (NoTlsClaim, flags 0) claims nothing, as
    /// TargetContract.Validate and the kernel's exports read it.
    /// </summary>
    public static byte[]? Of(IEnumerable<(string Name, ObjectFile Object)> inputs)
    {
        foreach ((_, ObjectFile o) in inputs)
            foreach (Section s in o.Sections)
                if (s.Name == TargetContract.SectionName && s.Bytes.Count == TargetContract.Size)
                {
                    byte[] bytes = s.Bytes.ToArray();
                    if (System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(20)) != TargetContract.NoTlsClaim) return bytes;
                }
        return null;
    }

    /// <summary>
    /// The object a shared link adds to export its contract: `__corsac_abi`,
    /// the contract's bytes in read-only data. Null when the inputs carry none.
    /// </summary>
    public static (string Name, ObjectFile Object)? Carrier(IEnumerable<(string Name, ObjectFile Object)> inputs)
    {
        if (Of(inputs) is not byte[] contract) return null;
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
    /// contract: its layout version and its slot encoding. A library offered
    /// and not used -- every file of a library directory is offered -- says
    /// nothing of the image. Ours: a shared object by DT_CORSAC_IMAGE; a DLL
    /// by the managed names it exports (a runtime DLL's every global is one).
    /// Any other -- a C library, a system DLL -- is left alone.
    /// </summary>
    public static void Agree(IEnumerable<(string Name, ObjectFile Object)> inputs, IEnumerable<string> libraries, bool pe)
    {
        List<(string Name, ObjectFile Object)> given = inputs.ToList();
        if (Of(given) is not byte[] mine) return;
        bool myAbsolute = TargetContract.MadeWithAbsoluteSlots(mine);
        HashSet<string> defined = new(given.SelectMany(i => i.Object.Symbols).Where(s => s.IsDefined).Select(s => s.Name), StringComparer.Ordinal);
        HashSet<string> undefined = new(given.SelectMany(i => i.Object.Symbols).Where(s => !s.IsDefined && !defined.Contains(s.Name)).Select(s => s.Name), StringComparer.Ordinal);
        List<string> errors = new();
        foreach (string path in libraries.Distinct(StringComparer.Ordinal))
        {
            string name = Path.GetFileName(path);
            byte[]? theirs;
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                List<string> exported = pe ? PeReader.ExportsOf(bytes) : ElfReader.ExportsOf(bytes);
                if (!exported.Any(undefined.Contains)) continue;
                if (pe ? !exported.Any(Managed) : !ElfReader.IsCorsacImage(bytes)) continue;
                theirs = pe ? PeReader.ExportedBytes(bytes, Symbol, TargetContract.Size) : ElfReader.ExportedBytes(bytes, Symbol, TargetContract.Size);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or ElfFormatException or IndexOutOfRangeException or ArgumentOutOfRangeException or OverflowException)
            {
                errors.Add(name + ": not a library this link can read (" + e.Message + ")");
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
            bool absolute = TargetContract.MadeWithAbsoluteSlots(theirs);
            if (absolute != myAbsolute)
                errors.Add(name + ": its vtable slots are " + (absolute ? "absolute" : "relative") + ", and this image's "
                    + (myAbsolute ? "absolute" : "relative") + " (build the library and the image both with --absolute-slots, or neither)");
        }
        if (errors.Count != 0) throw new LinkException(errors);
    }

    /// <summary>A managed name this toolchain gives a method or a type (m_, t_): what only a DLL of ours exports.</summary>
    static bool Managed(string name) => name.StartsWith("m_", StringComparison.Ordinal) || name.StartsWith("t_", StringComparison.Ordinal);
}
